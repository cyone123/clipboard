use super::*;
#[test]
fn vectors() -> Result<()> {
    let fixtures: Vec<Value> = serde_json::from_str(include_str!(
        "../../../../../protocol/fixtures/file-transfer.v2.json"
    ))?;
    for v in fixtures {
        let result = (|| -> Result<Value> {
            let entries = serde_json::from_value::<Vec<Item>>(v["items"].clone())?
                .into_iter()
                .map(Entry::new)
                .collect::<Vec<_>>();
            disk::validate(&entries, &random(16), None)
        })();
        assert_eq!(result.is_ok(), v["valid"], "{}", v["name"]);
        if let Ok(summary) = result {
            assert_eq!(summary["digest"], v["digest"])
        }
    }
    Ok(())
}
#[test]
fn manifest_and_recovery() -> Result<()> {
    let db = Connection::open_in_memory()?;
    let mut files = Files::load(&db)?;
    let peer = random(16);
    let id = random(16);
    let entries = (0..129)
        .map(|i| {
            Entry::new(Item {
                id: random(16),
                kind: "file".into(),
                path: format!("{i}"),
                size: Some(i),
            })
        })
        .collect::<Vec<_>>();
    let summary = disk::validate(&entries, &id, None)?;
    let source = Job::new(
        id.clone(),
        peer.clone(),
        true,
        false,
        Some(summary.clone()),
        entries,
    );
    let mut job = wire::incoming(&peer, true, summary, false)?;
    let first = source.page(0, false, "")?;
    job.put_page(&first)?;
    job.put_page(&first)?;
    assert!(job.commit().is_err());
    let mut wrong = first.clone();
    wrong["items"][0]["size"] = json!(500);
    assert!(job.put_page(&wrong).is_err());
    job.put_page(&source.page(1, false, "")?)?;
    job.commit()?;
    files.insert(&db, job)?;
    let loaded = Files::load(&db)?;
    assert_eq!(loaded.jobs[&id].state, "interrupted");
    assert_eq!(loaded.jobs[&id].entries.len(), 129);
    Ok(())
}
#[tokio::test(flavor = "current_thread")]
async fn safe_publish_and_retry() -> Result<()> {
    let dir = std::env::temp_dir().join(format!("clip-incoming-{}", random(16)));
    fs::create_dir(&dir)?;
    fs::write(dir.join("a.txt"), "old")?;
    let input = scan(vec![dir.join("a.txt")])?;
    let mut job = Job::new(random(16), random(16), false, false, None, input);
    disk::prepare(&mut job, &dir, &HashMap::new())?;
    let path = job.entries[0].local.as_ref().unwrap();
    assert_ne!(path, &dir.join("a.txt"));
    let temp = disk::Temp::new(path)?;
    let partial = temp.path.clone();
    fs::write(path, "concurrent")?;
    assert!(temp.publish().is_err());
    assert!(!partial.exists());
    assert_eq!(fs::read_to_string(path)?, "concurrent");
    let mut old = scan(vec![dir.clone()])?;
    let pending = old
        .iter()
        .find(|e| e.item.path.ends_with("/a.txt"))
        .unwrap()
        .item
        .path
        .clone();
    for e in &mut old {
        if e.item.path != pending {
            e.state = "saved".into()
        }
    }
    assert_eq!(disk::retry(old)?.len(), 2);
    fs::remove_dir_all(dir)?;
    Ok(())
}

#[test]
fn checkpoint_recovers_only_published_items() -> Result<()> {
    let db = Connection::open_in_memory()?;
    let mut files = Files::load(&db)?;
    let entries = (0..3)
        .map(|i| {
            Entry::new(Item {
                id: random(16),
                kind: "file".into(),
                path: format!("{i}"),
                size: Some(0),
            })
        })
        .collect::<Vec<_>>();
    let id = random(16);
    let summary = disk::validate(&entries, &id, None)?;
    let mut j = Job::new(id.clone(), random(16), false, true, Some(summary), entries);
    j.set("accepted");
    files.insert(&db, j)?;
    let j = files.jobs.get_mut(&id).unwrap();
    j.begin(0)?;
    j.begin(1)?;
    assert!(j.begin(2).is_err());
    j.finish(0, hash([]));
    j.journal(&db, 0)?;
    let restored = Files::load(&db)?;
    let recovered = &restored.jobs[&id];
    assert_eq!(recovered.state, "interrupted");
    assert!(recovered.entries[0].receipt);
    assert_eq!(recovered.entries[0].state, "saved");
    assert_eq!(recovered.entries[1].state, "failed");
    j.set("cancelled");
    assert!(j.begin(2).is_err());
    assert_eq!(j.entries[0].state, "saved");
    Ok(())
}

#[test]
fn retry_counts_and_failure_context() -> Result<()> {
    let db = Connection::open_in_memory()?;
    let mut files = Files::load(&db)?;
    let peer = random(16);
    let mut previous: Option<String> = None;
    for attempt in 0..3 {
        let id = random(16);
        let entries = vec![Entry::new(Item {
            id: random(16),
            kind: "file".into(),
            path: "sample".into(),
            size: Some(128),
        })];
        let summary = disk::validate(&entries, &id, previous.as_deref())?;
        let mut job = Job::new(
            id.clone(),
            peer.clone(),
            true,
            false,
            Some(summary),
            entries,
        );
        job.manual_resumes = 2;
        job.entries[0].issue = Some("文件校验失败".into());
        job.set("failed");
        files.insert(&db, job)?;
        let view = files.view();
        let row = view.rows.iter().find(|row| row.id == id).unwrap();
        assert_eq!(row.retries, attempt);
        assert_eq!(row.manual_resumes, 2);
        assert_eq!(row.issue.as_deref(), Some("sample · 文件校验失败"));
        previous = Some(id);
    }
    Ok(())
}
