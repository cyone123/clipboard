use super::*;
use crate::store::{Capture, Payload as Body};
use http_body_util::{BodyExt, Full};
use hyper::{
    Request, Response,
    body::{Bytes, Incoming},
    service::service_fn,
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
};
use tokio_rustls::{TlsAcceptor, rustls};

fn store() -> Result<Store> {
    let s = Store::open(Path::new(":memory:"))?;
    s.db.execute_batch(include_str!("schema.sql"))?;
    Ok(s)
}
fn client(s: &Store) -> Result<Dav<'_>> {
    let mut d = Dav::new(
        &s.db,
        "https://localhost/v2/".parse()?,
        "test".into(),
        "pw".into(),
    )?;
    d.version = 2;
    Ok(d)
}
#[test]
fn vectors_and_transaction() -> Result<()> {
    let s = store()?;
    let local = init(&s.db)?;
    let d = client(&s)?;
    let repo = "a".repeat(32);
    let writer = "b".repeat(32);
    let cases: Vec<Value> =
        serde_json::from_str(include_str!("../../../../protocol/fixtures/webdav.v2.json"))?;
    for case in &cases {
        let data = serde_json::to_vec(&case["batch"])?;
        assert_eq!(
            Pack::decode(&data, &repo, &writer, 1).is_ok(),
            case["valid"],
            "{}",
            case["name"]
        );
    }
    let data = serde_json::to_vec(&cases[0]["batch"])?;
    s.db.execute_batch("CREATE TRIGGER reject_cursor BEFORE INSERT ON dav_cursor BEGIN SELECT RAISE(ABORT,'test');END;")?;
    assert!(d.receive(&repo, &writer, &local, 1, &data).is_err());
    assert_eq!(
        s.db.query_row(
            "SELECT (SELECT count(*) FROM history)+(SELECT count(*) FROM r_event)",
            [],
            |r| r.get::<_, i64>(0)
        )?,
        0
    );
    s.db.execute_batch("DROP TRIGGER reject_cursor")?;
    d.receive(&repo, &writer, &local, 1, &data)?;
    d.receive(&repo, &writer, &local, 1, &data)?;
    assert_eq!(
        s.db.query_row("SELECT count(*) FROM history", [], |r| r.get::<_, usize>(0))?,
        1
    );
    assert_eq!(
        s.db.query_row("SELECT body FROM content", [], |r| r.get::<_, String>(0))?,
        cases[0]["batch"]["records"][0]["payload"]["text"]
    );
    assert!(replica::missing(&s.db)?.is_empty());
    Ok(())
}

#[test]
fn byte_and_record_boundaries() -> Result<()> {
    let s = store()?;
    let w = init(&s.db)?;
    let d = client(&s)?;
    let repo = random(16);
    for i in 0..65 {
        s.capture(Capture::text(format!("行 {i}\r\n🦀")), "test")?;
    }
    s.capture(Capture::text("\n".repeat(CHUNK / 2)), "test")?;
    replica::merge(&s.db, &w, &[])?;
    s.db.execute(
        "INSERT INTO dav2_out(repo,writer) VALUES(?,?)",
        params![repo, w],
    )?;
    let mut pos = 0;
    for (i, count) in [64, 1, 1].into_iter().enumerate() {
        let seq = i as u64 + 1;
        let frozen = d.freeze_v2(&repo, &w, seq, pos)?.unwrap();
        let pack = Pack::decode(&frozen.data, &repo, &w, seq)?;
        assert_eq!(pack.records.len(), count);
        if i == 2 {
            assert!(matches!(pack.records[0].payload, Payload::Blob {}))
        }
        pos = frozen.stop;
        d.finish(&repo, &w, seq, pos, &pack)?;
    }
    Ok(())
}

#[test]
fn legacy_counts_are_ignored_but_server_cooldown_is_shared() -> Result<()> {
    let s = store()?;
    let endpoint = "https://dav.jianguoyun.com/dav/";
    s.db.execute(
        "INSERT INTO dav_config VALUES(1,?,'clipboard/v1/','test',X'','profile',0,0)",
        [endpoint],
    )?;
    assert_eq!(View::load(&s)?.version, 1);
    let v1 = Dav::new(
        &s.db,
        http::root(endpoint, "clipboard/v1/")?,
        "test".into(),
        "test".into(),
    )?;
    let v2 = Dav::new(
        &s.db,
        http::root(endpoint, "clipboard/v2/")?,
        "test".into(),
        "test".into(),
    )?;
    assert_eq!(v1.quota, v2.quota);
    s.db.execute(
        "INSERT INTO dav_gate VALUES(?,unixepoch(),240,0)",
        [&v1.quota],
    )?;
    v1.check_cooldown()?;
    v2.check_cooldown()?;
    s.db.execute(
        "UPDATE dav_gate SET until=unixepoch()+60 WHERE account=?",
        [&v1.quota],
    )?;
    assert!(matches!(
        v2.check_cooldown().unwrap_err().downcast_ref(),
        Some(Failure::Pause(_))
    ));
    Ok(())
}

#[derive(Default)]
struct Server {
    files: HashMap<String, Bytes>,
    fail_head: bool,
    ignore_condition: bool,
    conflict: bool,
    reject: u16,
}
type Shared = Arc<Mutex<Server>>;
async fn respond(
    req: Request<Incoming>,
    state: Shared,
) -> Result<Response<Full<Bytes>>, std::convert::Infallible> {
    let (p, b) = req.into_parts();
    let data = b.collect().await.unwrap().to_bytes();
    let path = p.uri.path().to_owned();
    let mut s = state.lock().unwrap();
    let mut out = Bytes::new();
    let code = if s.reject > 0 {
        std::mem::take(&mut s.reject)
    } else {
        match p.method.as_str() {
            "GET" => {
                if let Some(bytes) = s.files.get(&path) {
                    out = bytes.clone();
                    200
                } else {
                    404
                }
            }
            "PUT"
                if !s.ignore_condition
                    && p.headers.contains_key("if-none-match")
                    && s.files.contains_key(&path) =>
            {
                412
            }
            "PUT"
                if s.conflict
                    && s.files.contains_key(&path)
                    && !p.headers.contains_key("if-none-match")
                    && p.headers.get("if-match").and_then(|v| v.to_str().ok())
                        != Some("provider-tag") =>
            {
                412
            }
            "PUT" => {
                s.files.insert(path, data);
                201
            }
            "DELETE" => {
                s.files.remove(&path);
                204
            }
            "MKCOL" => 201,
            "PROPFIND" => {
                // Model a provider exposing its unquoted ETag only for an empty Depth: 0 request.
                if data.is_empty() && p.headers.get("depth").is_some_and(|v| v == "0") {
                    out=Bytes::from_static(br#"<multistatus xmlns="DAV:"><response><propstat><prop><getetag>provider-tag</getetag></prop></propstat></response></multistatus>"#);
                } else {
                    out = Bytes::from_static(br#"<multistatus xmlns="DAV:"/>"#);
                }
                207
            }
            "MOVE" => {
                let dest = reqwest::Url::parse(p.headers["destination"].to_str().unwrap())
                    .unwrap()
                    .path()
                    .to_owned();
                if p.headers["overwrite"] == "F" && s.files.contains_key(&dest) {
                    412
                } else if s.conflict && s.files.contains_key(&dest) {
                    409
                } else {
                    let content = s.files.remove(&path).unwrap();
                    s.files.insert(dest.clone(), content);
                    if dest.ends_with("head.json") && std::mem::take(&mut s.fail_head) {
                        500
                    } else {
                        201
                    }
                }
            }
            _ => 405,
        }
    };
    Ok(Response::builder()
        .status(code)
        .body(Full::new(out))
        .unwrap())
}

async fn server() -> Result<(reqwest::Url, reqwest::Client, Shared)> {
    let cert = rcgen::generate_simple_self_signed(vec!["127.0.0.1".into()])?;
    let client = Dav::builder()
        .no_proxy()
        .add_root_certificate(reqwest::Certificate::from_der(cert.cert.der())?)
        .build()?;
    #[allow(deprecated)]
    let tls = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::ring::default_provider(),
    ))
    .with_safe_default_protocol_versions()?
    .with_no_client_auth()
    .with_single_cert(
        vec![cert.cert.der().clone()],
        rustls::pki_types::PrivatePkcs8KeyDer::from(cert.key_pair.serialize_der()).into(),
    )?;
    let tls = TlsAcceptor::from(Arc::new(tls));
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await?;
    let root = format!("https://{}/v2/", listener.local_addr()?).parse()?;
    let state = Shared::default();
    let shared = state.clone();
    tokio::spawn(async move {
        while let Ok((tcp, _)) = listener.accept().await {
            let tls = tls.clone();
            let state = shared.clone();
            tokio::spawn(async move {
                if let Ok(io) = tls.accept(tcp).await {
                    let _ = hyper::server::conn::http1::Builder::new()
                        .serve_connection(
                            hyper_util::rt::TokioIo::new(io),
                            service_fn(move |r| respond(r, state.clone())),
                        )
                        .await;
                }
            });
        }
    });
    Ok((root, client, state))
}

#[tokio::test(flavor = "current_thread")]
async fn publication_budget_and_recovery() -> Result<()> {
    let (root, http, state) = server().await?;
    let a = store()?;
    let b = store()?;
    let w = init(&a.db)?;
    let other = init(&b.db)?;
    let repo = random(16);
    let mut d = Dav::new(&a.db, root.clone(), "test".into(), "pw".into())?;
    d.client = http.clone();
    d.version = 2;
    let mut reader = Dav::new(&b.db, root, "test".into(), "pw".into())?;
    reader.client = http;
    reader.version = 2;
    assert!(d.capability().await?);
    d.ensure_dir(&format!("streams/{w}/batches/0")).await?;
    for i in 0..64 {
        a.capture(Capture::text(format!("item {i}")), "test")?;
    }
    replica::merge(&a.db, &w, &[])?;
    d.requests.set(0);
    d.push_v2(&repo, &w, &|_| {}).await?;
    assert_eq!(
        d.requests.get(),
        1 + 5,
        "head lookup plus five publish requests"
    );
    assert_eq!(state.lock().unwrap().files.len(), 2);
    reader.pull(&repo, &w, &other, &|_| {}).await?;
    let id = replica::id(&b.db, &hash("item 6"))?.unwrap();
    assert!(matches!(b.payload(id)?,Body::Text(t) if t=="item 6"));
    let long = "🦀".repeat(70000);
    a.capture(Capture::text(long.clone()), "test")?;
    replica::merge(&a.db, &w, &[])?;
    state.lock().unwrap().fail_head = true;
    assert!(d.push_v2(&repo, &w, &|_| {}).await.is_err());
    d.requests.set(0);
    d.push_v2(&repo, &w, &|_| {}).await?;
    assert_eq!(d.requests.get(), 2, "read head and frozen batch only");
    reader.pull(&repo, &w, &other, &|_| {}).await?;
    assert_eq!(reader.bodies(&reader.scope(&repo)).await?, 0);
    assert!(replica::id(&b.db, &hash(long))?.is_some());
    state.lock().unwrap().ignore_condition = true;
    d.probe().await?;
    assert!(!d.capability().await?);
    a.capture(Capture::text("fallback".into()), "test")?;
    replica::merge(&a.db, &w, &[])?;
    d.requests.set(0);
    d.push_v2(&repo, &w, &|_| {}).await?;
    assert_eq!(d.requests.get(), 1 + 6);
    state.lock().unwrap().conflict = true;
    d.probe().await?;
    a.capture(Capture::text("conditional".into()), "test")?;
    replica::merge(&a.db, &w, &[])?;
    d.push_v2(&repo, &w, &|_| {}).await?;
    assert_eq!(d.head(&repo, &w).await?, 4);
    let result = d
        .replace_head(&head_path(&w), b"unexpected".to_vec(), Some(b"stale"))
        .await;
    assert!(matches!(
        result.unwrap_err().downcast_ref(),
        Some(Failure::Conflict)
    ));
    assert_eq!(d.head(&repo, &w).await?, 4);
    let path = blob(&hash("shared"));
    d.immutable(&path, b"shared".to_vec(), false, None).await?;
    d.immutable(&path, b"shared".to_vec(), false, None).await?;
    assert!(
        d.immutable(&path, b"changed".to_vec(), false, None)
            .await
            .is_err()
    );
    assert_eq!(d.get(&path).await?.unwrap(), b"shared");
    for code in [429, 503] {
        a.db.execute("DELETE FROM dav_gate", [])?;
        state.lock().unwrap().reject = code;
        assert!(matches!(
            d.get("test").await.unwrap_err().downcast_ref(),
            Some(Failure::Server(_, _))
        ));
        assert!(d.get("test").await.is_err());
    }
    Ok(())
}

#[tokio::test(flavor = "current_thread")]
async fn resume_legacy_png_pin_and_recover_jpeg() -> Result<()> {
    use std::{fs, io::Cursor};
    let dir = std::env::temp_dir().join(format!("clip-v2-{}", random(16)));
    fs::create_dir(&dir)?;
    fs::create_dir(dir.join("blobs"))?;
    let db_path = dir.join("history.sqlite3");
    let img = image::DynamicImage::new_rgb8(4, 3);
    let encode = |fmt| -> Result<Vec<u8>> {
        let mut out = Cursor::new(Vec::new());
        img.write_to(&mut out, fmt)?;
        Ok(out.into_inner())
    };
    let jpeg = encode(image::ImageFormat::Jpeg)?;
    let png = encode(image::ImageFormat::Png)?;
    let digest = hash(&jpeg);
    let original = dir.join("blobs").join(&digest);
    fs::write(&original, &jpeg)?;
    let (root, http, _) = server().await?;
    let repo = random(16);
    let writer = {
        let a = Store::open(&db_path)?;
        a.db.execute_batch(include_str!("schema.sql"))?;
        let w = init(&a.db)?;
        let mut d = client(&a)?;
        d.root = root.clone();
        d.client = http.clone();
        for i in 0..64 {
            a.capture(Capture::text(format!("first {i}")), "test")?;
        }
        replica::merge(&a.db, &w, &[])?;
        d.push_v2(&repo, &w, &|_| {}).await?;
        for i in 0..33 {
            a.capture(Capture::text(format!("second {i}")), "test")?;
        }
        a.db.execute(
            "INSERT INTO content(digest,png) VALUES(?,?)",
            params![hex::decode(&digest)?, png],
        )?;
        a.db.execute("INSERT INTO history(digest,title,source,detail,captured,revision) VALUES(?,'legacy','test','',1,98)",[hex::decode(&digest)?])?;
        for i in 0..30 {
            a.capture(Capture::text(format!("after {i}")), "test")?;
        }
        replica::merge(&a.db, &w, &[])?;
        let frozen = d.freeze_v2(&repo, &w, 2, 64)?.unwrap();
        let pack = Pack::decode(&frozen.data, &repo, &w, 2)?;
        assert_eq!(pack.records.len(), 64);
        let mut correct = Change::read(pack.records[33].event.clone())?;
        assert_eq!(correct.mime.as_deref(), Some("image/png"));
        correct.origin_device_id = random(16);
        correct.seq = 1;
        correct.logical_counter += 100;
        correct.op_id = random(16);
        correct.lifecycles = vec![random(16)];
        correct.mime = Some("image/jpeg".into());
        correct.byte_size = jpeg.len();
        replica::merge(&a.db, &w, &[serde_json::to_value(correct)?])?;
        w
    };
    {
        let a = Store::open(&db_path)?;
        let mut d = client(&a)?;
        d.root = root.clone();
        d.client = http.clone();
        d.push_v2(&repo, &writer, &|_| {}).await?;
        assert_eq!(d.head(&repo, &writer).await?, 3);
        let second = d.get(&batch_path(&writer, 2)).await?.unwrap();
        let pack = Pack::decode(&second, &repo, &writer, 2)?;
        assert!(matches!(pack.records[33].payload, Payload::Missing {}));
        assert_eq!(d.repair_v2(&repo).await?, 0);
        assert_eq!(d.get(&blob(&digest)).await?.unwrap(), jpeg);
        assert_eq!(replica::read(&a.db, &digest, 0, CHUNK)?.unwrap(), jpeg);
        let b = store()?;
        let other = init(&b.db)?;
        let mut reader = client(&b)?;
        reader.root = root;
        reader.client = http;
        reader.pull(&repo, &writer, &other, &|_| {}).await?;
        assert_eq!(reader.bodies(&reader.scope(&repo)).await?, 0);
        assert_eq!(replica::read(&b.db, &digest, 0, CHUNK)?.unwrap(), jpeg);
        assert!(replica::id(&b.db, &hash("after 29"))?.is_some());
    }
    fs::remove_file(original)?;
    fs::remove_file(db_path)?;
    fs::remove_dir(dir.join("blobs"))?;
    fs::remove_dir(dir)?;
    Ok(())
}

#[tokio::test(flavor = "current_thread")]
async fn invalid_body_never_blocks_later_records() -> Result<()> {
    let a = store()?;
    let writer = init(&a.db)?;
    let repo = random(16);
    let bad = "x".repeat(CHUNK + 1);
    let id = a.capture(Capture::text(bad.clone()), "test")?;
    a.capture(Capture::text("next".into()), "test")?;
    replica::merge(&a.db, &writer, &[])?;
    a.db.execute(
        "UPDATE content SET body='broken' WHERE digest=(SELECT digest FROM history WHERE id=?)",
        [id],
    )?;
    let (root, http, _) = server().await?;
    let mut d = client(&a)?;
    d.root = root;
    d.client = http;
    d.push_v2(&repo, &writer, &|_| {}).await?;
    let data = d.get(&batch_path(&writer, 1)).await?.unwrap();
    let pack = Pack::decode(&data, &repo, &writer, 1)?;
    assert!(matches!(pack.records[0].payload, Payload::Missing {}));
    assert!(matches!(&pack.records[1].payload,Payload::Inline{text} if text=="next"));
    assert!(d.get(&blob(&hash(&bad))).await?.is_none());
    assert_eq!(d.repair_v2(&repo).await?, 1);
    a.db.execute(
        "UPDATE content SET body=? WHERE digest=(SELECT digest FROM history WHERE id=?)",
        params![bad, id],
    )?;
    assert_eq!(d.repair_v2(&repo).await?, 0);
    assert!(
        d.matches(&blob(&hash(&bad)), bad.len(), &hash(&bad))
            .await?
    );
    assert_eq!(d.get(&batch_path(&writer, 1)).await?.unwrap(), data);
    Ok(())
}
