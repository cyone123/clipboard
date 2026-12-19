use super::*;
use tokio::time::sleep;

pub async fn pair(s: Shared, addr: SocketAddr) -> Result<()> {
    let id = s.borrow().id.clone();
    let client = Client::new(addr, None)?;
    let start = client.post("pair-start", json!(id.hello)).await?;
    let peer = Hello::read(start["server"].clone())?;
    let sid = field(&start, "sessionId")?;
    ensure!(valid(sid, 32) && peer.device_id != id.hello.device_id && client.pinned(&peer));
    let ctx = context(sid, &peer, &id.hello);
    let nonce = random(32);
    let call = async |action: &str, value: &str| -> Result<Value> {
        ensure!(s.borrow().active());
        let req = id.sign(
            &peer.device_id,
            action,
            sid,
            json!({"sessionId":sid,"value":value}),
        )?;
        client.post(action, req).await
    };
    let committed = call("pair-commit", &commit(&ctx, &nonce)).await?;
    let reveal = call("pair-reveal", &nonce).await?;
    let remote = field(&reveal, "nonce")?;
    ensure!(valid(remote, 64) && committed["commitment"] == commit(&ctx, remote));
    let sas = code(&ctx, remote, &nonce);
    s.borrow_mut().pair = Some(Pair {
        peer: peer.clone(),
        addr: Some(addr),
        session: sid.into(),
        context: ctx,
        nonce,
        commit: None,
        code: Some(sas.clone()),
        ours: false,
        theirs: false,
        outgoing: true,
    });
    while !s.borrow().pair.as_ref().is_some_and(|p| p.ours) {
        sleep(Duration::from_millis(150)).await;
    }
    let mut result = call("pair-confirm", &sas).await?;
    while result["complete"] != true {
        sleep(Duration::from_secs(1)).await;
        result = call("pair-status", "").await?;
    }
    let mut n = s.borrow_mut();
    ensure!(n.active());
    n.pair.as_mut().context("cancelled")?.theirs = true;
    n.save_pair()
}

#[derive(Default)]
pub(super) struct Progress {
    cursors: replica::Cursors,
    seen: Option<(Value, Value)>,
}

pub(super) async fn exchange(
    s: &Shared,
    client: &Client,
    peer: &Hello,
    progress: &mut Progress,
) -> Result<bool> {
    let id = s.borrow().id.clone();
    let call = async |action: &str, body: Value| client.call(&id, peer, action, body).await;
    let req = {
        let n = s.borrow();
        json!({"changes":replica::changes(&n.db,&progress.cursors)?,"cursors":replica::cursors(&n.db)?,"wait":false})
    };
    let response = call("exchange", req).await?;
    let incoming = response["changes"].as_array().context("changes")?;
    progress.cursors = serde_json::from_value(response["cursors"].clone())?;
    s.borrow_mut().merge(incoming)?;
    let requested = response["missing"].as_array().context("missing")?;
    ensure!(requested.len() <= 64);
    for value in requested {
        let asset = Change::read(value.clone())?;
        ensure!(asset.kind == "upsert");
        let hash = asset.digest();
        if replica::id(&s.borrow().db, hash)?.is_none() {
            continue;
        }
        let mut ack = call(
            "upload-offset",
            json!({"hash":hash,"offset":0,"total":asset.byte_size,"data":null}),
        )
        .await?;
        while ack["complete"] != true && ack["error"].is_null() {
            let start = number(&ack, "offset")?;
            let Some(data) = replica::read(&s.borrow().db, hash, start, CHUNK)? else {
                break;
            };
            ensure!(!data.is_empty());
            ack = call(
                "upload",
                json!({"hash":hash,"offset":start,"total":asset.byte_size,"data":b64(data)}),
            )
            .await?;
            if ack["error"].is_null() {
                ensure!(number(&ack, "offset")? > start)
            }
        }
        if ack["complete"] == true {
            s.borrow().ack(&peer.device_id, hash)?
        }
    }
    let needed = replica::missing(&s.borrow().db)?;
    for asset in needed {
        let hash = asset.digest();
        loop {
            let Some(offset) = replica::offset(&s.borrow().db, hash)? else {
                break;
            };
            let result = call(
                "payload",
                json!({"hash":hash,"offset":offset,"count":CHUNK}),
            )
            .await?;
            let Some(encoded) = result["data"].as_str() else {
                break;
            };
            let raw = bytes(encoded)?;
            let mut n = s.borrow_mut();
            if replica::offset(&n.db, hash)? != Some(offset) {
                break;
            }
            match replica::append(&n.db, hash, offset, asset.byte_size, &raw) {
                Ok(true) => {
                    let _ = n.notify.try_send(Command::Synced);
                    break;
                }
                Ok(false) => {}
                Err(_) => {
                    n.reject(hash)?;
                    break;
                }
            }
        }
        if replica::id(&s.borrow().db, hash)?.is_some() {
            call("payload-ack", json!(hash)).await?;
        }
    }
    let (local, body) = {
        let n = s.borrow();
        let (seen, outbound) = progress
            .seen
            .as_ref()
            .map(|(l, r)| (r.clone(), n.export(l)))
            .unwrap_or_default();
        (
            n.latest(),
            json!({"baseline":progress.seen.is_none(),"seen":seen,"outbound":outbound}),
        )
    };
    let result = call("realtime", body).await?;
    let mut n = s.borrow_mut();
    if progress.seen.is_some() && !result["message"].is_null() {
        n.accept(result["message"].clone())?
    }
    progress.seen = Some((local, result["latest"].clone()));
    n.contacts.insert(peer.device_id.clone(), Instant::now());
    if !n.active() {
        n.status = "LAN 已连接 · 历史已交换".into();
    }
    Ok(incoming.len() == 64 || !requested.is_empty())
}

pub async fn worker(s: Shared, peer: Hello, mut addr: SocketAddr) {
    let mut progress = Progress::default();
    let mut failures = 0usize;
    loop {
        let Ok(client) = Client::new(addr, Some(peer.public_key.clone())) else {
            return;
        };
        match exchange(&s, &client, &peer, &mut progress).await {
            Ok(more) => {
                failures = 0;
                sleep(Duration::from_millis(if more { 250 } else { 900 })).await;
            }
            Err(_) => {
                progress = Progress::default();
                let alternate = s
                    .borrow()
                    .found
                    .values()
                    .find(|(id, a)| id == &peer.device_id && *a != addr)
                    .map(|(_, a)| *a);
                if let Some(next) = alternate
                    && let Ok(c) = Client::new(next, Some(peer.public_key.clone()))
                    && let Ok(v) = c.post("hello", json!({})).await
                    && v["deviceId"] == peer.device_id
                    && v["publicKey"] == peer.public_key
                {
                    addr = next;
                    let _ = s.borrow().db.execute(
                        "UPDATE r_peers SET address=? WHERE id=?",
                        params![addr.to_string(), peer.device_id],
                    );
                }
                sleep(Duration::from_secs([1, 3, 10, 30, 60][failures.min(4)])).await;
                failures += 1;
            }
        }
    }
}
