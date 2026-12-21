use super::*;
use image::{GenericImageView, ImageDecoder, ImageFormat, ImageReader};
use std::collections::{BTreeMap, HashSet};
use std::io::Cursor;

pub type Cursors = BTreeMap<String, u64>;
pub fn cursors(db: &Connection) -> Result<Cursors> {
    Ok(db
        .prepare("SELECT origin,cursor FROM r_clock")?
        .query_map([], |r| Ok((r.get(0)?, r.get(1)?)))?
        .collect::<rusqlite::Result<_>>()?)
}
pub fn changes(db: &Connection, seen: &Cursors) -> Result<Vec<Value>> {
    ensure!(seen.len() <= 256 && seen.keys().all(|k| valid(k, 32)));
    let mut out = vec![];
    let mut size = 0;
    // Seek directly to each peer cursor instead of scanning the entire log at idle.
    let mut q = db.prepare_cached(
        "SELECT event FROM r_event WHERE origin=? AND seq>? ORDER BY seq LIMIT 64",
    )?;
    for (origin, _) in cursors(db)? {
        let after = seen.get(&origin).copied().unwrap_or(0);
        for row in q.query_map(params![origin, after], |r| r.get::<_, String>(0))? {
            let s = row?;
            size += s.len();
            if size > CHUNK || out.len() == 64 {
                return Ok(out);
            }
            out.push(serde_json::from_str(&s)?);
        }
    }
    Ok(out)
}
pub fn missing(db: &Connection) -> Result<Vec<Change>> {
    let mut result = vec![];
    for s in db
        .prepare("SELECT asset FROM r_missing WHERE rejected=0 LIMIT 64")?
        .query_map([], |r| r.get::<_, String>(0))?
    {
        result.push(serde_json::from_str(&s?)?);
    }
    Ok(result)
}

fn apply(db: &Connection, c: &Change) -> Result<bool> {
    c.check()?;
    let serialized = serde_json::to_string(c)?;
    let inserted = db.execute(
        "INSERT OR IGNORE INTO r_event VALUES(?,?,?,?)",
        params![c.op_id, c.origin_device_id, c.seq, serialized],
    )?;
    if inserted == 0 {
        let old: String =
            db.query_row("SELECT event FROM r_event WHERE op=?", [&c.op_id], |r| {
                r.get(0)
            })?;
        ensure!(old == serialized, "conflicting event");
        return Ok(false);
    }
    let origin = &c.origin_device_id;
    db.execute("INSERT OR IGNORE INTO r_clock VALUES(?,0)", [origin])?;
    let mut cursor: u64 =
        db.query_row("SELECT cursor FROM r_clock WHERE origin=?", [origin], |r| {
            r.get(0)
        })?;
    if c.seq == cursor + 1 {
        let mut q = db.prepare("SELECT seq FROM r_event WHERE origin=? AND seq>? ORDER BY seq")?;
        for seq in q.query_map(params![origin, cursor], |r| r.get::<_, u64>(0))? {
            if seq? != cursor + 1 {
                break;
            }
            cursor += 1;
        }
        db.execute(
            "UPDATE r_clock SET cursor=? WHERE origin=?",
            params![cursor, origin],
        )?;
    }
    db.execute(
        "UPDATE preferences SET enabled=max(enabled,?) WHERE name='logical'",
        [c.logical_counter],
    )?;
    for life in &c.lifecycles {
        db.execute(
            "INSERT OR IGNORE INTO r_life(content,life) VALUES(?,?)",
            params![c.content_id, life],
        )?;
        db.execute("UPDATE r_life SET dead=max(dead,?),at=max(at,?),asset=coalesce(asset,?) WHERE content=? AND life=?",
            params![c.kind=="delete",c.copied_at,(c.kind=="upsert").then_some(&serialized),c.content_id,life])?;
        if matches!(c.kind.as_str(), "upsert" | "favorite") {
            db.execute("UPDATE r_life SET star=?1,counter=?2,device=?3 WHERE content=?4 AND life=?5 AND (counter,device)<(?2,?3)",
                params![c.favorite,c.logical_counter,origin,c.content_id,life])?;
        }
    }
    Ok(true)
}
fn projection(db: &Connection, content: &str) -> Result<Option<(Change, bool, u64)>> {
    let r=db.query_row("SELECT asset,star,max(at) OVER() FROM r_life WHERE content=? AND dead=0 AND asset IS NOT NULL ORDER BY counter DESC,device DESC,life LIMIT 1",
        [content],|r|Ok((r.get::<_,String>(0)?,r.get(1)?,r.get(2)?))).optional()?;
    r.map(|(s, f, t)| Ok((serde_json::from_str(&s)?, f, t)))
        .transpose()
}
pub fn id(db: &Connection, hash: &str) -> Result<Option<i64>> {
    Ok(db
        .query_row(
            "SELECT id FROM history WHERE digest=? AND removed=0",
            [hex::decode(hash)?],
            |r| r.get(0),
        )
        .optional()?)
}

// Local edits are journaled by triggers in the same transaction as the edit.
// Drain them before applying network events so deletes only observe known lives.
fn drain(db: &Connection, origin: &str) -> Result<Option<Change>> {
    let mut latest = None;
    let mut q = db.prepare("SELECT digest,op,at,star,kind FROM r_pending ORDER BY id")?;
    let mut rows = q.query([])?;
    while let Some(r) = rows.next()? {
        let digest: Vec<u8> = r.get(0)?;
        let op: String = r.get(1)?;
        let at: u64 = r.get(2)?;
        let ty: String = r.get(4)?;
        let hash = hex::encode(&digest);
        let content = format!("{ty}:{hash}");
        let mut lives = db
            .prepare("SELECT life FROM r_life WHERE content=? AND dead=0 AND asset IS NOT NULL")?
            .query_map([&content], |r| r.get::<_, String>(0))?
            .collect::<rusqlite::Result<Vec<_>>>()?;
        let capture = matches!(op.as_str(), "copy" | "restore" | "seed");
        let upsert = capture && lives.is_empty();
        let mut size = 0;
        let (mut w, mut h) = (0, 0);
        let mut mime = None;
        if upsert {
            let Some(data)=db.query_row("SELECT coalesce(o.data,CAST(body AS BLOB),png) FROM history JOIN content USING(digest) LEFT JOIN r_original o USING(digest) WHERE digest=? AND removed=0",[&digest],|r|r.get::<_,Vec<u8>>(0)).optional()? else{continue};
            size = data.len();
            if ty == "image" {
                if size > MAX_IMAGE {
                    continue;
                }
                let reader = ImageReader::new(Cursor::new(&data)).with_guessed_format()?;
                mime = reader.format().map(|f| f.to_mime_type().to_string());
                (w, h) = reader.into_dimensions()?;
                if w as u64 * h as u64 > 40000000 {
                    continue;
                }
            } else {
                if size > 1048576 {
                    continue;
                }
                mime = Some("text/plain".into());
            }
            lives.push(random(16));
        }
        for group in lives.chunks(256) {
            let seq = db.query_row(
                "SELECT coalesce(max(seq),0)+1 FROM r_event WHERE origin=?",
                [origin],
                |r| r.get(0),
            )?;
            let counter = db.query_row(
                "SELECT enabled+1 FROM preferences WHERE name='logical'",
                [],
                |r| r.get(0),
            )?;
            let change = Change {
                protocol_version: 1,
                op_id: random(16),
                origin_device_id: origin.into(),
                seq,
                logical_counter: counter,
                kind: if upsert {
                    "upsert".into()
                } else if capture {
                    "touch".into()
                } else {
                    op.clone()
                },
                content_id: content.clone(),
                lifecycles: group.to_vec(),
                copied_at: if capture { at } else { 0 },
                favorite: r.get(3)?,
                payload_hash: upsert.then_some(hash.clone()),
                byte_size: size,
                mime: mime.clone(),
                width: w,
                height: h,
                representation: (upsert && ty == "image").then(|| "original".into()),
            };
            apply(db, &change)?;
        }
        if capture || op == "delete" {
            db.execute("DELETE FROM r_missing WHERE hash=?", [&hash])?;
        }
        if op == "copy" {
            latest = projection(db, &content)?.map(|x| x.0);
        }
    }
    drop(rows);
    db.execute("DELETE FROM r_pending", [])?;
    Ok(latest)
}

pub fn merge(db: &Connection, origin: &str, incoming: &[Value]) -> Result<(Option<Change>, bool)> {
    if incoming.is_empty()
        && !db.query_row("SELECT EXISTS(SELECT 1 FROM r_pending)", [], |r| {
            r.get::<_, bool>(0)
        })?
    {
        return Ok((None, false));
    }
    let tx = rusqlite::Transaction::new_unchecked(db, rusqlite::TransactionBehavior::Immediate)?;
    let result = merge_in(&tx, origin, incoming)?;
    tx.commit()?;
    Ok(result)
}

// WebDAV commits its stream cursor in this same transaction.
pub fn merge_in(
    tx: &rusqlite::Transaction<'_>,
    origin: &str,
    incoming: &[Value],
) -> Result<(Option<Change>, bool)> {
    ensure!(incoming.len() <= 64);
    let local = drain(tx, origin)?;
    let mut changed = HashSet::new();
    let mut size = 0;
    for v in incoming {
        size += v.to_string().len();
        ensure!(size <= CHUNK);
        let c = Change::read(v.clone())?;
        ensure!(
            c.origin_device_id != origin || c.seq <= cursors(tx)?.get(origin).copied().unwrap_or(0)
        );
        if apply(tx, &c)? {
            changed.insert(c.content_id);
        }
    }
    ensure!(cursors(tx)?.len() <= 256);
    tx.execute("INSERT INTO r_import VALUES(1)", [])?;
    for content in &changed {
        let hash = content.split_once(':').unwrap().1;
        let digest = hex::decode(hash)?;
        if let Some((asset, star, at)) = projection(tx, content)? {
            if id(tx, hash)?.is_some() {
                tx.execute(
                    "UPDATE history SET favorite=?1,
                        revision=iif(captured*1000+millis<?2,(SELECT max(revision)+1 FROM history),revision),
                        captured=?2/1000,millis=?2%1000 WHERE digest=?3",
                    params![star,at,digest],
                )?;
            } else {
                if !star
                    && tx.query_row(
                        "SELECT EXISTS(SELECT 1 FROM local_evicted WHERE digest=?)",
                        [&digest],
                        |r| r.get::<_, bool>(0),
                    )?
                {
                    continue;
                }
                tx.execute("INSERT INTO r_missing(hash,asset,rejected) VALUES(?,?,?) ON CONFLICT(hash) DO UPDATE SET asset=excluded.asset",
                    params![hash,serde_json::to_string(&asset)?,asset.byte_size>MAX_IMAGE])?;
            }
        } else {
            tx.execute("DELETE FROM r_missing WHERE hash=?", [hash])?;
            tx.execute(
                "DELETE FROM history WHERE digest=? AND removed=0",
                [&digest],
            )?;
            tx.execute("DELETE FROM r_original WHERE digest=? AND NOT EXISTS(SELECT 1 FROM history WHERE digest=?)",params![digest,digest])?;
        }
    }
    tx.execute("DELETE FROM r_import", [])?;
    Ok((local, !changed.is_empty()))
}

pub fn read(db: &Connection, digest: &str, offset: u64, count: usize) -> Result<Option<Vec<u8>>> {
    ensure!(valid(digest, 64) && (1..=CHUNK).contains(&count));
    // Do not copy an entire PNG into SQLite scratch space for each 256 KiB request.
    let Some((row,column,original))=db.query_row(
        "SELECT c.rowid, iif(c.body IS NULL,'png','body'), o.rowid
         FROM history h JOIN content c USING(digest) LEFT JOIN r_original o USING(digest)
         WHERE digest=?1 AND removed=0 AND EXISTS(
           SELECT 1 FROM r_life WHERE content IN ('text:'||?2,'image:'||?2) AND dead=0 AND asset IS NOT NULL)",
        params![hex::decode(digest)?,digest],|r|Ok((r.get::<_,i64>(0)?,r.get::<_,String>(1)?,r.get::<_,Option<i64>>(2)?))).optional()? else{return Ok(None)};
    let blob = if let Some(original) = original {
        db.blob_open("main", "r_original", "data", original, true)?
    } else {
        db.blob_open("main", "content", &column, row, true)?
    };
    let start = offset as usize;
    if start >= blob.len() {
        return Ok(None);
    }
    let mut data = vec![0; count.min(blob.len() - start)];
    blob.read_at_exact(&mut data, start)?;
    Ok(Some(data))
}
pub fn offset(db: &Connection, digest: &str) -> Result<Option<usize>> {
    Ok(db
        .query_row(
            "SELECT received FROM r_missing WHERE hash=? AND rejected=0",
            [digest],
            |r| r.get(0),
        )
        .optional()?)
}
pub fn append(
    db: &Connection,
    digest: &str,
    start: usize,
    total: usize,
    data: &[u8],
) -> Result<bool> {
    append_from(db, digest, start, total, data, "局域网")
}

pub fn append_from(
    db: &Connection,
    digest: &str,
    start: usize,
    total: usize,
    data: &[u8],
    source: &str,
) -> Result<bool> {
    ensure!(
        valid(digest, 64)
            && !data.is_empty()
            && data.len() <= CHUNK
            && total <= MAX_IMAGE
            && start + data.len() <= total
    );
    let (row, s): (i64, String) = db.query_row(
        "SELECT rowid,asset FROM r_missing WHERE hash=? AND received=? AND rejected=0",
        params![digest, start],
        |r| Ok((r.get(0)?, r.get(1)?)),
    )?;
    let c: Change = serde_json::from_str(&s)?;
    ensure!(c.byte_size == total);
    if start == 0 && c.content_id.starts_with("image:") {
        crate::retention::image_check(db, total).map_err(anyhow::Error::msg)?;
    }
    let end = start + data.len();
    let tx = db.unchecked_transaction()?;
    if start == 0 {
        tx.execute(
            "UPDATE r_missing SET partial=zeroblob(?) WHERE rowid=?",
            params![total, row],
        )?;
    }
    let mut blob = tx.blob_open("main", "r_missing", "partial", row, false)?;
    blob.write_at(data, start)?;
    if end < total {
        blob.close()?;
        tx.execute(
            "UPDATE r_missing SET received=? WHERE rowid=?",
            params![end, row],
        )?;
        tx.commit()?;
        return Ok(false);
    }
    // Keep the last offset replayable if the process exits during decode.
    let mut raw = vec![0; total];
    blob.read_at_exact(&mut raw, 0)?;
    blob.close()?;
    tx.commit()?;
    ensure!(hash(&raw) == digest);
    let mut original = None;
    let (title, detail, body, thumb, png) = if c.content_id.starts_with("text:") {
        let text = String::from_utf8(raw)?;
        (
            text.chars()
                .take(200)
                .collect::<String>()
                .replace(['\n', '\r'], " "),
            format!("{} 字符", text.encode_utf16().count()),
            Some(text),
            None,
            None,
        )
    } else {
        let fmt = image::guess_format(&raw)?;
        ensure!(Some(fmt.to_mime_type()) == c.mime.as_deref());
        let mut decoder = ImageReader::with_format(Cursor::new(&raw), fmt).into_decoder()?;
        let (width, height) = decoder.dimensions();
        // Android ImageDecoder can report dimensions after applying EXIF rotation.
        let expected = (c.width, c.height);
        ensure!(expected == (width, height) || expected == (height, width));
        let orientation = decoder.orientation()?;
        let mut img = image::DynamicImage::from_decoder(decoder)?;
        img.apply_orientation(orientation);
        ensure!(expected == (width, height) || expected == img.dimensions());
        let mut thumb = Cursor::new(Vec::new());
        img.thumbnail(384, 240)
            .write_to(&mut thumb, ImageFormat::Png)?;
        let png = if fmt == ImageFormat::Png {
            raw
        } else {
            let mut out = Cursor::new(Vec::new());
            img.write_to(&mut out, ImageFormat::Png)?;
            original = Some(raw);
            out.into_inner()
        };
        (
            "图片".into(),
            format!("{} × {} · {}", c.width, c.height, fmt.to_mime_type()),
            None,
            Some(thumb.into_inner()),
            Some(png),
        )
    };
    let tx = db.unchecked_transaction()?;
    install(&tx, &c, source, title, detail, body, thumb, png, original)?;
    tx.commit()?;
    Ok(true)
}

pub fn inline(tx: &rusqlite::Transaction<'_>, c: &Change, text: String) -> Result<()> {
    if offset(tx, c.digest())?.is_none() {
        return Ok(());
    }
    let title = text
        .chars()
        .take(200)
        .collect::<String>()
        .replace(['\n', '\r'], " ");
    let detail = format!("{} 字符", text.encode_utf16().count());
    install(tx, c, "WebDAV", title, detail, Some(text), None, None, None)
}

fn install(
    tx: &rusqlite::Transaction<'_>,
    c: &Change,
    source: &str,
    title: String,
    detail: String,
    body: Option<String>,
    thumb: Option<Vec<u8>>,
    png: Option<Vec<u8>>,
    original: Option<Vec<u8>>,
) -> Result<()> {
    let digest = c.digest();
    let key = hex::decode(digest)?;
    if let Some(data) = original {
        tx.execute(
            "INSERT OR REPLACE INTO r_original VALUES(?,?)",
            params![key, data],
        )?;
    }
    let (_, star, at) = projection(tx, &c.content_id)?.context("deleted")?;
    tx.execute("INSERT INTO r_import VALUES(1)", [])?;
    tx.execute(
        "INSERT OR IGNORE INTO content(digest,body,thumb,png) VALUES(?,?,?,?)",
        params![key, body, thumb, png],
    )?;
    tx.execute("INSERT INTO history(digest,title,source,detail,captured,millis,revision,favorite)
        VALUES(?,?,?,?,?,?,(SELECT coalesce(max(revision),0)+1 FROM history),?)
        ON CONFLICT(digest) DO UPDATE SET removed=0,favorite=excluded.favorite,captured=excluded.captured,millis=excluded.millis,revision=excluded.revision WHERE removed=1",
        params![key,title,source,detail,at/1000,at%1000,star])?;
    tx.execute("DELETE FROM r_import", [])?;
    tx.execute("DELETE FROM r_missing WHERE hash=?", [digest])?;
    Ok(())
}
