use super::*;
use crate::store::{Capture, Payload};
fn store() -> Result<Store> {
    let s = Store::open(Path::new(":memory:"))?;
    s.db.execute_batch(include_str!("schema.sql"))?;
    Ok(s)
}

#[test]
fn credentials_and_paths() -> Result<()> {
    let s = store()?;
    let mut f = Form {
        version: 1,
        endpoint: "https://example.org/dav".into(),
        directory: "共享/v1".into(),
        user: "test".into(),
        password: "private".into(),
    };
    f.save(&s)?;
    let secret: Vec<u8> =
        s.db.query_row("SELECT secret FROM dav_config", [], |r| r.get(0))?;
    assert_ne!(secret, b"private");
    f.password.clear();
    assert_eq!(f.credentials(&s.db)?.2, "private");
    s.db.execute("UPDATE dav_config SET automatic=1", [])?;
    f.save(&s)?;
    assert!(View::load(&s)?.automatic);
    f.directory = "new".into();
    assert!(f.credentials(&s.db).is_err());
    for endpoint in [
        "http://host",
        "https://u:p@host",
        "https://host/?x=1",
        "https://host/#frag",
    ] {
        assert!(http::root(endpoint, "clip").is_err());
    }
    assert!(http::root("https://host", "../escape").is_err());
    let root = http::root("https://host", "clip")?;
    for href in [
        "https://other/clip/streams/",
        "/outside/",
        "/clip/streams/../",
        "/clip/streams/a/b/",
    ] {
        let xml = format!(
            r#"<multistatus xmlns="DAV:"><response><href>{href}</href></response></multistatus>"#
        );
        assert!(http::listing(&root, xml.as_bytes()).is_err());
    }
    assert!(http::listing(&root,br#"<!DOCTYPE r [<!ENTITY x SYSTEM "file:///invalid">]><multistatus xmlns="DAV:">&x;</multistatus>"#).is_err());
    Ok(())
}

#[test]
fn vectors_and_atomic_cursor() -> Result<()> {
    let cases: Vec<Value> =
        serde_json::from_str(include_str!("../../../../protocol/fixtures/webdav.v1.json"))?;
    let s = store()?;
    let id = init(&s.db)?;
    let dav = Dav::new(
        &s.db,
        "https://localhost/".parse()?,
        "test".into(),
        "test".into(),
    )?;
    let repo = "a".repeat(32);
    let writer = "b".repeat(32);
    for case in &cases {
        assert_eq!(
            dav.receive(&repo, &writer, &id, 1, &serde_json::to_vec(&case["batch"])?)
                .is_ok(),
            case["valid"],
            "{}",
            case["name"]
        );
    }
    let mut broken = cases[0]["batch"].clone();
    broken["seq"] = 2.into();
    let mut event = broken["records"][0].clone();
    event["event"]["opId"] = random(16).into();
    event["event"]["seq"] = 2.into();
    broken["records"].as_array_mut().unwrap().insert(0, event);
    broken["records"][1]["event"]["favorite"] = true.into();
    assert!(
        dav.receive(&repo, &writer, &id, 2, &serde_json::to_vec(&broken)?)
            .is_err()
    );
    assert_eq!(
        s.db.query_row(
            "SELECT seq,(SELECT count(*) FROM r_event) FROM dav_cursor",
            [],
            |r| Ok((r.get::<_, i64>(0)?, r.get::<_, i64>(1)?))
        )?,
        (1, 1)
    );
    assert_eq!(batch_path("w", 257), "streams/w/batches/1/257.json");
    Ok(())
}

#[tokio::test(flavor = "current_thread")]
#[ignore = "run test-webdav.ps1 against the isolated HTTPS fixture"]
async fn interop() -> Result<()> {
    let info: Value = serde_json::from_slice(&std::fs::read(std::env::var("CLIP_DAV_FIXTURE")?)?)?;
    let make = || -> Result<reqwest::Client> {
        let cert = reqwest::Certificate::from_der(&bytes(field(&info, "certificate")?)?)?;
        Ok(Dav::builder()
            .no_proxy()
            .add_root_certificate(cert)
            .build()?)
    };
    let root: reqwest::Url = field(&info, "root")?.parse()?;
    ensure!(root.host_str() == Some("127.0.0.1"));
    let a = store()?;
    let b = store()?;
    let one = init(&a.db)?;
    let two = init(&b.db)?;
    let mut x = Dav::new(&a.db, root.clone(), "test".into(), "secret".into())?;
    let mut y = Dav::new(&b.db, root, "test".into(), "secret".into())?;
    x.client = make()?;
    y.client = make()?;
    x.probe().await?;
    let mut fresh = Dav::new(
        &a.db,
        x.root.join("empty/nested/")?,
        "test".into(),
        "secret".into(),
    )?;
    fresh.client = make()?;
    fresh.sync(&one, |_| {}).await?;
    assert!(fresh.writers().await?.is_empty());
    let text = "Rust 🦀\r\n".repeat(32000);
    let id = a.capture(Capture::text(text.clone()), "test")?;
    a.toggle(id)?;
    assert_eq!(x.sync(&one, |_| {}).await?, 0);
    assert!(replica::id(&a.db, &hash("dotnet cloud 跨语言\r\n"))?.is_some());
    assert!(replica::id(&a.db, &hash("Android cloud 跨语言\r\n"))?.is_some());
    assert!(
        a.db.query_row(
            "SELECT count(*) FROM history JOIN content USING(digest) WHERE png IS NOT NULL",
            [],
            |r| r.get::<_, usize>(0)
        )? >= 3
    );
    let repo = x.library().await?;
    // Simulate interruption after head MOVE and before committing local progress.
    let data = x.get(&batch_path(&one, 1)).await?.unwrap();
    a.db.execute(
        "UPDATE dav_publish SET frozen=?,stop=position,position=0,seq=0",
        [data],
    )?;
    assert_eq!(init(&a.db)?, one);
    x.sync(&one, |_| {}).await?;
    assert_eq!(x.head(&repo, &one).await?, 1);
    y.pull(&repo, &one, &two, &|_| {}).await?;
    replica::append_from(
        &b.db,
        &hash(&text),
        0,
        text.len(),
        &text.as_bytes()[..CHUNK],
        "WebDAV",
    )?;
    assert_eq!(y.sync(&two, |_| {}).await?, 0);
    let other = replica::id(&b.db, &hash(&text))?.unwrap();
    assert!(b.item(other)?.favorite);
    assert!(matches!(b.payload(other)?,Payload::Text(t) if t==text));
    // The original desktop test replica relays events with the Rust origin unchanged.
    let desktop = "3".repeat(32);
    let mut seen = false;
    for _ in 0..20 {
        let seq = x.head(&repo, &desktop).await?;
        if seq > 0 {
            let bytes = x.get(&batch_path(&desktop, seq)).await?.unwrap();
            let batch: Batch = serde_json::from_value(parse(&bytes)?)?;
            if batch
                .records
                .iter()
                .any(|r| r.event["originDeviceId"] == one)
            {
                seen = true;
                break;
            }
        }
        tokio::time::sleep(Duration::from_millis(150)).await;
    }
    assert!(seen);
    b.dismiss(&[other], true)?;
    y.sync(&two, |_| {}).await?;
    x.sync(&one, |_| {}).await?;
    assert!(replica::id(&a.db, &hash(&text))?.is_none());
    let form = Form {
        version: 1,
        endpoint: x.root.join("../../")?.to_string(),
        directory: "clipboard/v1/".into(),
        user: "test".into(),
        password: "secret".into(),
    };
    form.save(&a)?;
    migration::run(&x, &form, &one, None, |_| {}).await?;
    b.capture(Capture::text("late v1 copy".into()), "test")?;
    y.sync(&two, |_| {}).await?;
    assert!(matches!(
        migration::run(&x, &form, &one, Some("packed/v2/".into()), |_| {})
            .await
            .unwrap_err()
            .downcast_ref(),
        Some(Failure::Migration)
    ));
    assert_eq!(View::load(&a)?.version, 1);
    tokio::time::sleep(Duration::from_millis(1000)).await;
    migration::run(&x, &form, &one, None, |_| {}).await?;
    migration::run(&x, &form, &one, Some("packed/v2/".into()), |_| {}).await?;
    assert_eq!(View::load(&a)?.version, 2);
    let c = store()?;
    let three = init(&c.db)?;
    let mut packed = Dav::new(
        &c.db,
        x.root.join("../../packed/v2/")?,
        "test".into(),
        "secret".into(),
    )?;
    packed.client = make()?;
    assert!(matches!(
        packed.library().await.unwrap_err().downcast_ref(),
        Some(Failure::Version)
    ));
    packed.version = 2;
    assert_eq!(packed.sync(&three, |_| {}).await?, 0);
    assert!(!packed.capability().await?);
    assert!(replica::id(&c.db, &hash("Android cloud 跨语言\r\n"))?.is_some());
    assert!(replica::id(&c.db, &hash(&text))?.is_none());
    assert!(replica::id(&c.db, &hash("late v1 copy"))?.is_some());
    assert!(
        c.db.query_row(
            "SELECT count(*) FROM history JOIN content USING(digest) WHERE png IS NOT NULL",
            [],
            |r| r.get::<_, usize>(0)
        )? >= 3
    );
    a.db.execute("UPDATE dav_library SET repo='changed'", [])?;
    assert!(matches!(
        x.library().await.unwrap_err().downcast_ref(),
        Some(Failure::Library)
    ));
    Ok(())
}
