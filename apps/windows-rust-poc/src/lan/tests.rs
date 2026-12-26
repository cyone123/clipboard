use super::*;
use crate::store::{Capture, Payload, Store};
use tokio::time::{sleep, timeout};
fn node(port: u16) -> Result<Shared> {
    let db = Store::open(Path::new(":memory:"))?.db;
    Ok(Rc::new(RefCell::new(Node::new(
        db,
        port,
        async_channel::unbounded().0,
    )?)))
}
fn copy(n: &Shared, text: &str) -> Result<()> {
    let mut state = n.borrow_mut();
    state.db.execute(
        "INSERT INTO content(digest,body) VALUES(?,?)",
        params![hex::decode(hash(text))?, text],
    )?;
    state.db.execute("INSERT INTO history(digest,title,source,detail,captured,revision) VALUES(?,?,'test','',unixepoch(),1)",params![hex::decode(hash(text))?,text])?;
    state.merge(&[])
}
#[test]
fn fixtures() -> Result<()> {
    let data: Value = serde_json::from_str(include_str!(
        "../../../../protocol/fixtures/changes.v1.json"
    ))?;
    for v in data.as_array().unwrap() {
        assert_eq!(
            Change::read(v["change"].clone()).is_ok(),
            v["valid"],
            "{}",
            v["name"]
        );
    }
    assert!(parse(br#"{"a":0,"a":1}"#).is_err());
    Ok(())
}
#[test]
fn history_uses_copy_time_across_out_of_order_downloads() -> Result<()> {
    use crate::store::Filter;
    let sender = Store::open(Path::new(":memory:"))?;
    let device = random(16);
    sender.capture(Capture::text("older".into()), "test")?;
    sender.capture(Capture::text("newer".into()), "test")?;
    sender.db.execute_batch(
        "UPDATE history SET captured=1700000000,
        millis=iif(title='older',123,789)",
    )?;
    sender.db.execute_batch(include_str!("schema.sql"))?;
    replica::merge(&sender.db, &device, &[])?;
    let changes = replica::changes(&sender.db, &Default::default())?;
    assert_eq!(changes[0]["copiedAt"], 1700000000123_u64);
    assert_eq!(changes[1]["copiedAt"], 1700000000789_u64);

    let store = Store::open(Path::new(":memory:"))?;
    store.db.execute_batch(include_str!("schema.sql"))?;
    let local = store.capture(Capture::text("local".into()), "test")?;
    let origin = random(16);
    replica::merge(&store.db, &origin, &changes)?;
    let download = |text: &str| -> Result<i64> {
        let digest = hash(text);
        replica::append(&store.db, &digest, 0, text.len(), text.as_bytes())?;
        Ok(replica::id(&store.db, &digest)?.unwrap())
    };
    let newer = download("newer")?;
    let older = download("older")?;
    let history = || store.search(Filter::History, "", 0, false, None, (None, 100));
    assert_eq!(history()?, [local, newer, older]);
    store.mark(older)?;
    store.mark(newer)?;
    assert_eq!(
        store.search(Filter::Favorites, "", 0, false, None, (None, 100))?,
        [newer, older]
    );
    sender.capture(Capture::text("older".into()), "test")?;
    replica::merge(&sender.db, &device, &[])?;
    let mut touch = replica::changes(&sender.db, &replica::cursors(&store.db)?)?;
    assert_eq!(touch[0]["kind"], "touch");
    touch[0]["copiedAt"] = json!(1700000000999_u64);
    replica::merge(&store.db, &origin, &touch)?;
    assert_eq!(history()?, [local, older, newer]);
    Ok(())
}

#[test]
fn legacy_lan_history_recovers_millis_without_new_events() -> Result<()> {
    let path = std::env::temp_dir().join(format!("ClipRust-{}.sqlite3", random(16)));
    {
        let store = Store::open(&path)?;
        store.capture(Capture::text("old".into()), "test")?;
        store.db.execute_batch(
            "DROP INDEX history_copy_order;
            ALTER TABLE history DROP COLUMN millis;",
        )?;
        let legacy = include_str!("schema.sql")
            .replace("+NEW.millis", "")
            .replace("+millis", "");
        store.db.execute_batch(&legacy)?;
        replica::merge(&store.db, &random(16), &[])?;
        store.db.execute("UPDATE r_life SET at=at+456", [])?;
    }
    {
        let store = Store::open(&path)?;
        let stats: (i64, i64) = store.db.query_row(
            "SELECT millis,(SELECT count(*) FROM r_pending) FROM history",
            [],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )?;
        assert_eq!(stats, (456, 0));
    }
    std::fs::remove_file(path)?;
    Ok(())
}

#[test]
fn durable_merge() -> Result<()> {
    let a = Store::open(Path::new(":memory:"))?;
    let id = a.capture(Capture::text("同步 🦀".into()), "local")?;
    let mut n = Node::new(a.db, 47381, async_channel::unbounded().0)?;
    let b = node(47382)?;
    let a = Store { db: n.db };
    a.toggle(id)?;
    a.dismiss(&[id], true)?;
    a.dismiss(&[id], false)?;
    n.db = a.db;
    n.merge(&[])?;
    let changes = replica::changes(&n.db, &Default::default())?;
    assert_eq!(changes.len(), 4);
    let mut other = b.borrow_mut();
    other.merge(&changes[2..3])?;
    assert_eq!(replica::cursors(&other.db)?[&n.id.hello.device_id], 0);
    other.merge(&changes[..2])?;
    assert!(replica::missing(&other.db)?.is_empty());
    other.merge(&changes)?;
    let c = replica::missing(&other.db)?.pop().unwrap();
    let data = replica::read(&n.db, c.digest(), 0, CHUNK)?.unwrap();
    assert!(!replica::append(
        &other.db,
        c.digest(),
        0,
        data.len(),
        &data[..2]
    )?);
    assert!(replica::append(
        &other.db,
        c.digest(),
        2,
        data.len(),
        &data[2..]
    )?);
    other.merge(&changes)?;
    assert!(replica::changes(&other.db, &replica::cursors(&n.db)?)?.is_empty());
    let id = replica::id(&other.db, c.digest())?.unwrap();
    drop(other);
    let o = Rc::try_unwrap(b).ok().unwrap().into_inner();
    let store = Store { db: o.db };
    assert!(store.item(id)?.favorite);
    assert!(matches!(store.payload(id)?,Payload::Text(t) if t=="同步 🦀"));
    Ok(())
}

async fn connect_test(external: Option<SocketAddr>) -> Result<()> {
    let b = node(47382)?;
    let a = node(47381)?;
    let addr = if let Some(addr) = external {
        addr
    } else {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await?;
        let addr = listener.local_addr()?;
        a.borrow_mut().allow();
        let s = a.clone();
        tokio::task::spawn_local(async move {
            while let Ok((tcp, addr)) = listener.accept().await {
                let n = s.clone();
                tokio::task::spawn_local(async move {
                    transport::serve(n, tcp, addr.ip(), true).await.unwrap()
                });
            }
        });
        copy(&a, "跨语言 A\r\n")?;
        addr
    };
    copy(&b, "Rust → LAN")?;
    b.borrow_mut().allow();
    let t = tokio::task::spawn_local(client::pair(b.clone(), addr));
    while !t.is_finished()
        && b.borrow()
            .pair
            .as_ref()
            .and_then(|p| p.code.as_ref())
            .is_none()
    {
        sleep(Duration::from_millis(10)).await;
    }
    if t.is_finished() {
        return t.await?;
    }
    let code = b.borrow().pair.as_ref().unwrap().code.clone().unwrap();
    assert!(b.borrow().peers()?.is_empty());
    if external.is_none() {
        assert_eq!(a.borrow().pair.as_ref().unwrap().code.as_ref(), Some(&code));
        a.borrow_mut()
            .control(Action::Confirm(code.clone()), a.clone())?;
    }
    b.borrow_mut().control(Action::Confirm(code), b.clone())?;
    t.await??;
    let peer = b.borrow().peers()?[0].0.clone();
    let c = Client::new(addr, Some(peer.public_key.clone()))?;
    let mut p = client::Progress::default();
    client::exchange(&b, &c, &peer, &mut p).await?;
    assert!(replica::id(&b.borrow().db, &hash("跨语言 A\r\n"))?.is_some());
    files::test_pull(external.is_none().then_some(a.clone()), b.clone(), &peer).await?;
    if external.is_none() {
        assert!(replica::id(&a.borrow().db, &hash("Rust → LAN"))?.is_some());
        copy(&a, "online")?;
        client::exchange(&b, &c, &peer, &mut p).await?;
        assert_eq!(b.borrow().latest(), a.borrow().latest());
        let id = b.borrow().id.clone();
        let v = c.post("challenge", json!(id.hello.device_id)).await?;
        let signed = id.sign(
            &peer.device_id,
            "payload",
            v.as_str().unwrap(),
            json!({"hash":hash("online"),"offset":0,"count":6}),
        )?;
        c.post("payload", signed.clone()).await?;
        assert!(c.post("payload", signed).await.is_err());
        a.borrow_mut()
            .control(Action::Revoke(id.hello.device_id.clone()), a.clone())?;
        assert!(
            c.post("challenge", json!(id.hello.device_id))
                .await
                .is_err()
        );
    }
    Ok(())
}
#[test]
fn https_keep_alive() -> Result<()> {
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    tokio::task::LocalSet::new().block_on(&rt, async {
        let server = node(47381)?;
        let peer = server.borrow().id.hello.clone();
        let local = node(47382)?;
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await?;
        let addr = listener.local_addr()?;
        let accepted = Rc::new(std::cell::Cell::new(0));
        let count = accepted.clone();
        tokio::task::spawn_local(async move {
            while let Ok((tcp, addr)) = listener.accept().await {
                count.set(count.get() + 1);
                tokio::task::spawn_local(transport::serve(server.clone(), tcp, addr.ip(), true));
            }
        });
        let c = local.borrow().client(&peer, addr)?;
        c.post("hello", json!({})).await?;
        let other = local.borrow().client(&peer, addr)?;
        other.post("hello", json!({})).await?;
        assert_eq!(accepted.get(), 1, "shared across workers");
        tokio::try_join!(c.post("hello", json!({})), other.post("hello", json!({})))?;
        assert_eq!(accepted.get(), 2, "simultaneous leases");
        let req = hyper::Request::post("/v1/hello")
            .header("Host", addr.to_string())
            .body(http_body_util::Full::new(hyper::body::Bytes::from_static(
                b"{}",
            )))?;
        let (reply, lease) = c.send(req, false).await?;
        assert_eq!(reply.status(), 200);
        assert_eq!(reply.headers()["connection"], "close");
        drop((reply, lease));
        c.post("hello", json!({})).await?;
        assert_eq!(
            accepted.get(),
            3,
            "dedicated socket never takes an idle lease"
        );
        let mut wrong = peer.clone();
        wrong.public_key = local.borrow().id.hello.public_key.clone();
        let changed = local.borrow().client(&wrong, addr)?;
        assert!(changed.post("hello", json!({})).await.is_err());
        assert_eq!(
            accepted.get(),
            4,
            "changed pin requires a fresh TLS handshake"
        );
        Ok(())
    })
}

#[test]
fn https_interop() -> Result<()> {
    let addr = std::env::var("CLIP_RUST_LOOPBACK")
        .ok()
        .map(|s| s.parse::<SocketAddr>())
        .transpose()?;
    ensure!(addr.is_none_or(|a| a.ip().is_loopback()));
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    tokio::task::LocalSet::new().block_on(&rt, async {
        timeout(Duration::from_secs(25), connect_test(addr)).await?
    })
}

#[test]
#[ignore = "run test-android.ps1 with the isolated Android client"]
fn android_fixture() -> Result<()> {
    let fixture = std::env::var("CLIP_INTEROP_FIXTURE")?;
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    tokio::task::LocalSet::new().block_on(&rt,async{
        let listener=tokio::net::TcpListener::bind("127.0.0.1:0").await?;
        let addr=listener.local_addr()?;
        let store=Store::open(Path::new(":memory:"))?;
        store.capture(Capture::text("跨语言 A\r\n".into()),"test")?;
        let mut pixels=vec![0;512*512*3];
        ring::rand::SecureRandom::fill(&ring::rand::SystemRandom::new(),&mut pixels).unwrap();
        let img=image::RgbImage::from_raw(512,512,pixels).unwrap();
        let mut png=std::io::Cursor::new(vec![]);
        img.write_to(&mut png,image::ImageFormat::Png)?;
        store.capture(Capture{data:Payload::Png(png.into_inner()),thumb:Some(vec![]),detail:String::new()},"test")?;
        let s=Rc::new(RefCell::new(Node::new(store.db,addr.port(),async_channel::unbounded().0)?));
        s.borrow_mut().allow();
        std::fs::write(&fixture,json!({"rust":true,"address":format!("https://{addr}/"),"hello":s.borrow().id.hello}).to_string())?;
        let test_dir=std::env::temp_dir().join(format!("clip-android-{}",random(16)));
        std::fs::create_dir(&test_dir)?;
        let mut seeded=false;
        let mut tick=tokio::time::interval(Duration::from_millis(20));
        loop{
            tokio::select!{
                conn=listener.accept()=>{
                    let (tcp,addr)=conn?;
                    let state=s.clone();
                    tokio::task::spawn_local(async move{let _=transport::serve(state,tcp,addr.ip(),true).await;});
                }
                _=tick.tick()=>{
                    let mut n=s.borrow_mut();
                    if let Some(code)=n.pair.as_ref().filter(|p|!p.ours).and_then(|p|p.code.clone()){
                        n.control(Action::Confirm(code),s.clone())?;
                    }
                    if !seeded && n.files.view().caps.contains_key(&"9".repeat(32)){
                        let source=test_dir.join("rust.txt");
                        std::fs::write(&source,"Rust → Android")?;
                        n.file_action(files::Action::Send("9".repeat(32),files::scan(vec![source])?,None),s.clone())?;
                        seeded=true;
                    }
                    for row in n.files.view().rows{
                        if !row.out && row.state=="pending"{
                            n.file_action(files::Action::Accept(row.id,test_dir.clone()),s.clone())?;
                        }
                    }
                    if !Path::new(&fixture).exists(){break}
                    ensure!(n.active());
                }
            }
        }
        drop(s);
        std::fs::remove_dir_all(test_dir)?;
        Ok(())
    })
}

#[test]
fn service_lifecycle() -> Result<()> {
    let dir = std::env::temp_dir().join(format!("ClipRust-{}", random(16)));
    std::fs::create_dir(&dir)?;
    let path = dir.join("history.sqlite3");
    let store = Store::open(&path)?;
    let addr = std::net::TcpListener::bind("127.0.0.1:0")?.local_addr()?;
    let mut service = Service::default();
    let (tx, rx) = async_channel::unbounded();
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()?;
    let mut identity = None;
    for _ in 0..2 {
        service.act(Action::Enable(addr.port()), &path, tx.clone())?;
        let cmd = rt.block_on(async { timeout(Duration::from_secs(10), rx.recv()).await })??;
        assert!(matches!(cmd,Command::LanView(v) if v.enabled));
        let device: String = store
            .db
            .query_row("SELECT id FROM r_identity", [], |r| r.get(0))?;
        if let Some(previous) = identity {
            assert_eq!(previous, device);
        }
        identity = Some(device);
        assert!(std::net::TcpListener::bind(addr).is_err());
        service.act(Action::Disable, &path, tx.clone())?;
        std::net::TcpListener::bind(addr)?;
    }
    drop(store);
    std::fs::remove_file(path)?;
    std::fs::remove_dir(dir)?;
    Ok(())
}
