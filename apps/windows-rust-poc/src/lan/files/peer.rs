use super::*;
use futures::{StreamExt, stream};
use http_body_util::{BodyExt, Full, Limited};
use hyper::{
    Request,
    body::{Bytes, Incoming},
};
use hyper_util::rt::TokioIo;
use std::cell::Cell;
use tokio::time::{sleep, timeout};

struct Remote {
    client: Client,
    id: Rc<Identity>,
    hello: Hello,
}
impl Remote {
    fn new(n: &Node, peer: &str) -> Result<Self> {
        let (hello, address) = n
            .peers()?
            .into_iter()
            .find(|(p, _)| p.device_id == peer)
            .context("peer")?;
        Ok(Self {
            client: Client::new(address.context("address")?, Some(hello.public_key.clone()))?,
            id: n.id.clone(),
            hello,
        })
    }
    async fn request(
        &self,
        batch: bool,
        action: &str,
        value: Value,
    ) -> Result<(
        hyper::Response<Incoming>,
        hyper::client::conn::http1::SendRequest<Full<Bytes>>,
    )> {
        let version = if batch { "v2" } else { "v1" };
        let nonce = self
            .client
            .post("challenge", json!(self.id.hello.device_id))
            .await?;
        let proof = self.id.sign(
            &self.hello.device_id,
            &format!("file-{version}-{action}"),
            nonce.as_str().context("nonce")?,
            value,
        )?;
        let bytes = serde_json::to_vec(&proof)?;
        let addr = self.client.addr;
        let tcp = tokio::net::TcpStream::connect(addr).await?;
        let tls = self.client.tls.connect(addr.ip().into(), tcp).await?;
        let (mut sender, conn) = hyper::client::conn::http1::handshake(TokioIo::new(tls)).await?;
        tokio::task::spawn_local(async move {
            let _ = conn.await;
        });
        let uri = format!("/file-transfer/{version}/{action}");
        let req = if action == "download" {
            Request::get(uri).header("X-Clip-Proof", b64(&bytes))
        } else {
            Request::post(uri).header("Content-Type", "application/json")
        };
        let req = req
            .header("Host", addr.to_string())
            .header("X-Clip-File-Versions", "1,2")
            .body(Full::new(if action == "download" {
                Bytes::new()
            } else {
                Bytes::from(bytes)
            }))?;
        Ok((sender.send_request(req).await?, sender))
    }
    async fn call(&self, batch: bool, action: &str, value: Value) -> Result<Value> {
        timeout(Duration::from_secs(36), async {
            let (r, _connection) = self.request(batch, action, value).await?;
            if r.status() == 404 && action == "capabilities" {
                return Ok(Value::Null);
            }
            ensure!(r.status() == 200, "HTTP {}", r.status());
            let bytes = Limited::new(
                r.into_body(),
                if action == "manifest" {
                    CHUNK
                } else {
                    8 * 1024 * 1024
                },
            )
            .collect()
            .await
            .map_err(|_| anyhow!("response"))?
            .to_bytes();
            parse_json::<{ i64::MAX as u64 }>(&bytes)
        })
        .await?
    }
    async fn poll(&self, state: &Shared, batch: bool, revision: &mut Value) -> Result<()> {
        let p = &self.hello.device_id;
        if batch && !state.borrow().files.caps.contains_key(p) {
            let caps = self.call(true, "capabilities", json!({})).await?;
            state.borrow_mut().files.caps.insert(
                p.clone(),
                caps["version"] == 2 && caps["receive"] == true && caps["send"] == true,
            );
        }
        if batch && state.borrow().files.caps.get(p) == Some(&false) {
            sleep(Duration::from_secs(20)).await;
            state.borrow_mut().files.caps.remove(p);
            return Ok(());
        }
        let pending = state
            .borrow()
            .files
            .jobs
            .values()
            .filter(|j| {
                j.remote
                    && j.abort.as_ref().is_none_or(|a| a.is_finished())
                    && j.peer == *p
                    && batch == j.batch()
                    && j.entries.iter().any(|e| e.receipt)
            })
            .map(|j| j.id.clone())
            .collect::<Vec<_>>();
        for id in pending {
            let _ = self.receipts(state, &id).await;
        }
        let value = if batch {
            json!({"receive":true,"send":true})
        } else {
            json!({"revision":revision})
        };
        let result = self.call(batch, "list", value).await?;
        let rows = if batch { &result } else { &result["transfers"] }
            .as_array()
            .context("list")?;
        ensure!(rows.len() <= 256);
        for row in rows {
            if row["recipient"] != self.id.hello.device_id || row["sender"] != *p {
                continue;
            }
            let info = &row[if batch { "task" } else { "file" }];
            let id = field(info, "id")?;
            let status = field(row, "state")?;
            {
                let mut n = state.borrow_mut();
                if let Some(j) = n.files.jobs.get_mut(id) {
                    if j.remote && j.peer == *p && terminal(status) && status != "saved" {
                        j.set(status)
                    }
                    continue;
                }
            }
            if status != "pending" {
                continue;
            }
            let mut j = wire::incoming(p, batch, info.clone(), true)?;
            if batch {
                for index in 0..number(info, "count")?.div_ceil(128) {
                    let mut key = j.key(None);
                    key["index"] = json!(index);
                    j.put_page(&self.call(true, "manifest", key).await?)?;
                }
                j.commit()?;
            }
            j.expires = number(row, "expiresAt")?;
            let mut n = state.borrow_mut();
            let Node { files, db, .. } = &mut *n;
            files.insert(db, j)?;
        }
        if !batch {
            *revision = result["revision"].clone();
        }
        Ok(())
    }
    async fn receipts(&self, state: &Shared, id: &str) -> Result<()> {
        let items = {
            let n = state.borrow();
            let j = &n.files.jobs[id];
            j.entries
                .iter()
                .enumerate()
                .filter(|(_, e)| e.receipt)
                .map(|(i, _)| i)
                .collect::<Vec<_>>()
        };
        for i in items {
            let (batch, key, action) = {
                let n = state.borrow();
                let j = n.files.jobs.get(id).context("job")?;
                let e = &j.entries[i];
                if !e.receipt {
                    continue;
                }
                let mut key = j.key(Some(i));
                if j.batch() {
                    key["bytes"] = json!(e.bytes);
                    key["hash"] = json!(e.hash)
                }
                (
                    j.batch(),
                    key,
                    if e.state == "saved" {
                        "saved"
                    } else if j.batch() {
                        "entry-fail"
                    } else {
                        "fail"
                    },
                )
            };
            let result = self.request(batch, action, key);
            let (response, _connection) = timeout(Duration::from_secs(35), result).await??;
            ensure!(matches!(response.status().as_u16(), 200 | 400 | 403 | 404));
            let mut n = state.borrow_mut();
            if let Some(j) = n.files.jobs.get_mut(id) {
                j.activity = now();
                j.entries[i].receipt = false;
                j.dirty = true
            }
        }
        Ok(())
    }
    async fn file(&self, state: &Shared, id: &str, i: usize) -> Result<()> {
        let (batch, key) = {
            let n = state.borrow();
            let j = n.files.jobs.get(id).context("job")?;
            (
                j.batch(),
                if j.batch() {
                    j.key(Some(i))
                } else {
                    j.file_info()
                },
            )
        };
        let stream = wire::Transfer::begin(
            state.clone(),
            id.into(),
            i,
            Rc::new(Cell::new(Instant::now())),
        )?;
        // Kestrel can flush a zero-length response before the host has
        // committed its receipt. Closing then signals RequestAborted.
        let (r, connection) = timeout(
            Duration::from_secs(60),
            self.request(batch, "download", key.clone()),
        )
        .await??;
        ensure!(r.status() == 200);
        let (temp, hash, size) = stream.write(r.into_body()).await?;
        if batch {
            let mut query = key.clone();
            query["index"] = json!(i / 128);
            query["entry"] = Value::Null;
            // The original Windows host can finish writing HTTP before it
            // commits the digest. Poll metadata only, never redownload bytes.
            let mut page = self.call(true, "details", query.clone()).await?;
            for _ in 0..20 {
                if page["results"][i % 128]["state"] != "transferring" {
                    break;
                }
                sleep(Duration::from_millis(100)).await;
                page = self.call(true, "details", query.clone()).await?;
            }
            let detail = &page["results"][i % 128];
            ensure!(
                detail["id"] == key["entry"]
                    && detail["bytes"] == size
                    && detail["hash"] == hash
                    && detail["state"] == "delivered"
            );
        }
        stream.publish(temp, hash)?;
        if !batch {
            self.receipts(state, id).await?;
        }
        drop(connection);
        Ok(())
    }
    async fn receive(&self, state: &Shared, id: &str) -> Result<()> {
        let (batch, key, indices) = {
            let n = state.borrow();
            let j = &n.files.jobs[id];
            (
                j.batch(),
                j.key(None),
                j.entries
                    .iter()
                    .enumerate()
                    .filter_map(|(i, e)| (e.item.kind == "file").then_some(i))
                    .collect::<Vec<_>>(),
            )
        };
        let r = self.call(batch, "accept", key.clone()).await?;
        ensure!(r["state"] == "accepted");
        {
            let mut n = state.borrow_mut();
            let j = n.files.jobs.get_mut(id).context("job")?;
            ensure!(j.state == "accepted");
            for e in &mut j.entries {
                if e.item.kind == "directory" {
                    e.receipt = true
                }
            }
            if batch {
                j.aggregate();
            }
            let Node { files, db, .. } = &mut *n;
            files.jobs.get_mut(id).unwrap().save(db)?;
        }
        self.receipts(state, id).await?;
        stream::iter(indices)
            .for_each_concurrent(2, |i| async move {
                if let Err(_error) = self.file(state, id, i).await {
                    #[cfg(test)]
                    eprintln!("file {i} failed: {_error:?}");
                }
            })
            .await;
        self.receipts(state, id).await?;
        if batch {
            self.call(true, "finish", key).await?;
        }
        Ok(())
    }
}

impl Files {
    pub(crate) fn revoke(&mut self, db: &Connection, p: &str) -> Result<()> {
        if let Some(worker) = self.workers.remove(p) {
            worker.abort()
        }
        self.caps.remove(p);
        self.tick(db, Some(p))
    }
    pub(crate) fn watch(&mut self, state: Shared, peer: String) {
        if self.workers.contains_key(&peer) {
            return;
        }
        self.workers.insert(
            peer.clone(),
            tokio::task::spawn_local(async move {
                let run = async |batch| {
                    let mut revision = Value::Null;
                    loop {
                        let remote = Remote::new(&state.borrow(), &peer);
                        let Ok(remote) = remote else { break };
                        let result = remote.poll(&state, batch, &mut revision).await;
                        if result.is_err() && batch {
                            state.borrow_mut().files.caps.remove(&peer);
                        }
                        sleep(Duration::from_millis(if result.is_err() {
                            5000
                        } else if batch {
                            1000
                        } else {
                            200
                        }))
                        .await;
                    }
                };
                tokio::join!(run(true), run(false));
            }),
        );
    }
}
pub fn receive(state: Shared, id: String) -> tokio::task::AbortHandle {
    tokio::task::spawn_local(async move {
        let remote = {
            let n = state.borrow();
            Remote::new(&n, &n.files.jobs[&id].peer)
        };
        let result = match remote {
            Ok(r) => r.receive(&state, &id).await,
            Err(e) => Err(e),
        };
        if result.is_err()
            && let Some(j) = state.borrow_mut().files.jobs.get_mut(&id)
        {
            j.set("failed")
        }
    })
    .abort_handle()
}
pub fn decide(state: Shared, id: String, action: &'static str) {
    tokio::task::spawn_local(async move {
        let call = {
            let n = state.borrow();
            let Some(j) = n.files.jobs.get(&id) else {
                return;
            };
            Remote::new(&n, &j.peer).map(|r| (r, j.batch(), j.key(None)))
        };
        if let Ok((r, b, key)) = call {
            let _ = r.call(b, action, key).await;
        }
    });
}
#[cfg(test)]
pub(crate) async fn test_pull(host: Option<Shared>, client: Shared, peer: &Hello) -> Result<()> {
    let dir = std::env::temp_dir().join(format!("clip-transfer-{}", random(16)));
    let target = dir.join("save");
    fs::create_dir_all(&target)?;
    let remote = Remote::new(&client.borrow(), &peer.device_id)?;
    if let Some(host) = &host {
        let receiver = client.borrow().id.hello.device_id.clone();
        let mut n = host.borrow_mut();
        n.files.caps.insert(receiver.clone(), true);
        let folder = dir.join("资料");
        fs::create_dir_all(folder.join("空"))?;
        fs::write(folder.join("zero"), [])?;
        fs::write(folder.join("中文.txt"), "Windows → Android v2 跨语言")?;
        fs::write(folder.join("large.bin"), vec![42u8; 1024 * 1024])?;
        let file = dir.join("windows.txt");
        fs::write(&file, "Windows → Android 跨语言")?;
        for path in [file, folder] {
            n.file_action(
                Action::Send(receiver.clone(), scan(vec![path])?, None),
                host.clone(),
            )?;
        }
    }
    for batch in [false, true] {
        remote.poll(&client, batch, &mut Value::Null).await?;
        let id = client
            .borrow()
            .files
            .jobs
            .values()
            .find(|j| j.batch() == batch)
            .context("missing offer")?
            .id
            .clone();
        client
            .borrow_mut()
            .file_action(Action::Accept(id.clone(), target.clone()), client.clone())?;
        loop {
            let ready = {
                let n = client.borrow();
                let j = &n.files.jobs[&id];
                ensure!(
                    j.state != "failed" && j.state != "partial",
                    "transfer failed: {:?}",
                    j.entries.iter().map(|e| &e.state).collect::<Vec<_>>()
                );
                j.state == "saved" && !j.entries.iter().any(|e| e.receipt)
            };
            if ready {
                break;
            }
            sleep(Duration::from_millis(15)).await;
        }
        if let Some(h) = &host {
            assert_eq!(h.borrow().files.jobs[&id].state, "saved");
        }
    }
    assert_eq!(
        fs::read_to_string(target.join("windows.txt"))?,
        "Windows → Android 跨语言"
    );
    assert_eq!(
        fs::read_to_string(target.join("资料/中文.txt"))?,
        "Windows → Android v2 跨语言"
    );
    assert!(target.join("资料/空").is_dir());
    assert_eq!(fs::metadata(target.join("资料/zero"))?.len(), 0);
    if host.is_some() {
        assert_eq!(
            fs::read(target.join("资料/large.bin"))?,
            vec![42u8; 1024 * 1024]
        )
    }
    fs::remove_dir_all(dir)?;
    Ok(())
}
