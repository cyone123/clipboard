use super::*;
#[cfg(test)]
#[path = "tests.rs"]
mod tests;
#[path = "v2.rs"]
mod v2;
use serde::{Deserialize, Serialize};

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Library {
    protocol_version: u8,
    repository_id: String,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Head {
    protocol_version: u8,
    repository_id: String,
    writer_id: String,
    seq: u64,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Record {
    event: Value,
    payload_available: bool,
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Batch {
    protocol_version: u8,
    repository_id: String,
    writer_id: String,
    seq: u64,
    records: Vec<Record>,
}

fn batch_path(writer: &str, seq: u64) -> String {
    format!("streams/{writer}/batches/{}/{seq}.json", (seq - 1) / 256)
}
fn head_path(writer: &str) -> String {
    format!("streams/{writer}/head.json")
}

pub(super) fn init(db: &Connection) -> Result<String> {
    if db.query_row(
        "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='dav_insert')",
        [],
        |r| r.get::<_, bool>(0),
    )? {
        return crate::lan::Identity::device_id(db);
    }
    let tx = db.unchecked_transaction()?;
    tx.execute_batch(include_str!("../lan/schema.sql"))?;
    // Stable local log positions survive VACUUM, independently of origin sequence.
    tx.execute_batch(
        "CREATE TABLE IF NOT EXISTS dav_log(position INTEGER PRIMARY KEY,op TEXT UNIQUE);
        INSERT INTO dav_log(op) SELECT op FROM r_event ORDER BY rowid;
        CREATE TRIGGER IF NOT EXISTS dav_insert AFTER INSERT ON r_event
        BEGIN INSERT INTO dav_log(op) VALUES(NEW.op); END;",
    )?;
    let writer = crate::lan::Identity::device_id(&tx)?;
    tx.commit()?;
    Ok(writer)
}

impl Dav<'_> {
    pub(super) fn check_writers(&self, repo: &str, writers: &[String]) -> Result<()> {
        let mut q = self
            .db
            .prepare("SELECT writer FROM dav_cursor WHERE repo=? AND seq>0")?;
        for w in q.query_map([self.scope(repo)], |r| r.get::<_, String>(0))? {
            if !writers.contains(&w?) {
                return Err(Failure::Broken.into());
            }
        }
        Ok(())
    }
    pub(super) async fn library(&self) -> Result<String> {
        self.open_library(true).await
    }
    pub(super) async fn open_library(&self, create: bool) -> Result<String> {
        const META: &str = "metadata/protocol.json";
        let known: Option<String> = self
            .db
            .query_row(
                "SELECT repo FROM dav_library WHERE account=?",
                [&self.account],
                |r| r.get(0),
            )
            .optional()?;
        let bytes = match self.get(META).await? {
            Some(bytes) => bytes,
            None => {
                if !create || known.is_some() {
                    return Err(Failure::Library.into());
                }
                self.initialize().await?;
                if self.version == 2 {
                    // Persist the initialization intent before creating metadata/.
                    // A stopped upload can then resume without treating it as a foreign root.
                    let pending: Option<String> = self
                        .db
                        .query_row(
                            "SELECT candidate FROM dav2_init WHERE account=?",
                            [&self.account],
                            |r| r.get(0),
                        )
                        .optional()?;
                    let repository_id = if let Some(id) = pending {
                        id
                    } else {
                        self.require_empty().await?;
                        let id = random(16);
                        self.db.execute(
                            "INSERT INTO dav2_init VALUES(?,?)",
                            params![self.account, id],
                        )?;
                        id
                    };
                    let data = serde_json::to_vec(&Library {
                        protocol_version: 2,
                        repository_id,
                    })?;
                    let direct = self.capability().await?;
                    match self.immutable(META, data.clone(), direct, None).await {
                        Ok(()) => data,
                        Err(error) if !fatal(&error) => self.get(META).await?.ok_or(error)?,
                        Err(error) => return Err(error),
                    }
                } else {
                    let candidate = Library {
                        protocol_version: 1,
                        repository_id: random(16),
                    };
                    let published = self
                        .publish(META, serde_json::to_vec(&candidate)?, false)
                        .await;
                    match self.get(META).await? {
                        Some(bytes) => bytes,
                        None => {
                            published?;
                            bail!("metadata")
                        }
                    }
                }
            }
        };
        let lib: Library = serde_json::from_value(parse(&bytes)?)?;
        let repo = lib.repository_id;
        if lib.protocol_version != self.version {
            return Err(Failure::Version.into());
        }
        if !valid(&repo, 32) || known.is_some_and(|s| s != repo) {
            return Err(Failure::Library.into());
        }
        self.db.execute(
            "INSERT OR IGNORE INTO dav_library(account,repo) VALUES(?,?)",
            params![self.account, repo],
        )?;
        self.db.execute(
            "INSERT OR IGNORE INTO dav_profile VALUES(?,?,?)",
            params![self.account, self.version, self.quota],
        )?;
        self.db
            .execute("DELETE FROM dav2_init WHERE account=?", [&self.account])?;
        Ok(repo)
    }

    pub(super) async fn head(&self, repo: &str, writer: &str) -> Result<u64> {
        Ok(self.head_bytes(repo, writer).await?.0)
    }
    pub(super) async fn head_bytes(
        &self,
        repo: &str,
        writer: &str,
    ) -> Result<(u64, Option<Vec<u8>>)> {
        let Some(data) = self.get(&head_path(writer)).await? else {
            return Ok((0, None));
        };
        let h: Head = serde_json::from_value(parse(&data)?)?;
        ensure!(
            h.protocol_version == self.version
                && h.repository_id == repo
                && h.writer_id == writer
                && h.seq <= LIMIT
        );
        Ok((h.seq, Some(data)))
    }

    fn receive(&self, repo: &str, writer: &str, local: &str, seq: u64, data: &[u8]) -> Result<()> {
        ensure!(data.len() <= CHUNK);
        if self.version == 2 {
            return self.receive_v2(repo, writer, local, seq, data);
        }
        let b: Batch = serde_json::from_value(parse(data)?)?;
        ensure!(
            b.protocol_version == 1
                && b.repository_id == repo
                && b.writer_id == writer
                && b.seq == seq
                && (1..=64).contains(&b.records.len())
        );
        let events: Vec<_> = b.records.into_iter().map(|r| r.event).collect();
        let tx = rusqlite::Transaction::new_unchecked(
            self.db,
            rusqlite::TransactionBehavior::Immediate,
        )?;
        replica::merge_in(&tx, local, &events)?;
        tx.execute(
            "INSERT OR REPLACE INTO dav_cursor VALUES(?,?,?)",
            params![repo, writer, seq],
        )?;
        tx.commit()?;
        Ok(())
    }

    pub(super) async fn pull(
        &self,
        repo: &str,
        writer: &str,
        local: &str,
        progress: &impl Fn(String),
    ) -> Result<()> {
        let head = self.head(repo, writer).await?;
        let read: u64 = self
            .db
            .query_row(
                "SELECT seq FROM dav_cursor WHERE repo=? AND writer=?",
                params![self.scope(repo), writer],
                |r| r.get(0),
            )
            .optional()?
            .unwrap_or(0);
        ensure!(head >= read);
        for seq in read + 1..=head {
            progress(format!("正在接收历史 · 批次 {seq}/{head}"));
            let data = self
                .get(&batch_path(writer, seq))
                .await?
                .context("missing batch")?;
            self.receive(repo, writer, local, seq, &data)?;
        }
        Ok(())
    }
    fn ack(&self, repo: &str, digest: &str) -> Result<()> {
        self.db.execute(
            "INSERT OR IGNORE INTO dav_ack VALUES(?,?)",
            params![repo, digest],
        )?;
        Ok(())
    }
    async fn upload(&self, repo: &str, c: &Change) -> Result<bool> {
        if c.kind != "upsert" || c.byte_size > MAX_IMAGE {
            return Ok(false);
        }
        let digest = c.digest();
        if self.db.query_row(
            "SELECT EXISTS(SELECT 1 FROM dav_ack WHERE repo=? AND hash=?)",
            params![repo, digest],
            |r| r.get::<_, bool>(0),
        )? {
            return Ok(true);
        }
        let mut bytes = Vec::with_capacity(c.byte_size);
        while bytes.len() < c.byte_size {
            let Some(part) = replica::read(self.db, digest, bytes.len() as u64, CHUNK)? else {
                return Ok(false);
            };
            bytes.extend_from_slice(&part);
        }
        if bytes.len() != c.byte_size || hash(&bytes) != digest {
            return Ok(false);
        }
        if let Err(e) = self.publish(&blob(digest), bytes, false).await {
            if matches!(e.downcast_ref::<Failure>(), Some(Failure::Http(413 | 415))) {
                return Ok(false);
            }
            return Err(e);
        }
        self.ack(repo, digest)?;
        Ok(true)
    }
    async fn freeze(
        &self,
        repo: &str,
        writer: &str,
        seq: u64,
        position: i64,
    ) -> Result<Option<(Vec<u8>, i64)>> {
        let entries=self.db.prepare("SELECT position,event FROM dav_log JOIN r_event USING(op) WHERE position>? ORDER BY position LIMIT 64")?
            .query_map([position],|r|Ok((r.get::<_,i64>(0)?,r.get::<_,String>(1)?)))?.collect::<rusqlite::Result<Vec<_>>>()?;
        if entries.is_empty() {
            return Ok(None);
        }
        ensure!(seq <= LIMIT);
        let mut b = Batch {
            protocol_version: 1,
            repository_id: repo.into(),
            writer_id: writer.into(),
            seq,
            records: vec![],
        };
        let mut size = serde_json::to_vec(&b)?.len();
        let mut end = position;
        for (pos, s) in entries {
            let c: Change = serde_json::from_str(&s)?;
            let mut record = Record {
                event: serde_json::from_str(&s)?,
                payload_available: false,
            };
            size += serde_json::to_vec(&record)?.len() + 1;
            if size > CHUNK {
                break;
            }
            record.payload_available = self.upload(repo, &c).await?;
            b.records.push(record);
            end = pos;
        }
        ensure!(end > position);
        let data = serde_json::to_vec(&b)?;
        self.db.execute(
            "UPDATE dav_publish SET frozen=?,stop=? WHERE repo=?",
            params![data, end, repo],
        )?;
        Ok(Some((data, end)))
    }
    async fn push(&self, repo: &str, writer: &str, progress: &impl Fn(String)) -> Result<()> {
        self.db
            .execute("INSERT OR IGNORE INTO dav_publish(repo) VALUES(?)", [repo])?;
        let mut head = self.head(repo, writer).await?;
        loop {
            let (published, position, frozen, stop): (u64, i64, Option<Vec<u8>>, Option<i64>) =
                self.db.query_row(
                    "SELECT seq,position,frozen,stop FROM dav_publish WHERE repo=?",
                    [repo],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
                )?;
            let seq = published + 1;
            let (data, end) = if let Some(bytes) = frozen {
                ensure!(head == published || head == seq);
                (bytes, stop.context("pending")?)
            } else {
                ensure!(head == published);
                let Some(pair) = self.freeze(repo, writer, seq, position).await? else {
                    break;
                };
                pair
            };
            progress(format!("正在发布历史 · 批次 {seq}"));
            self.publish(&batch_path(writer, seq), data, false).await?;
            let next = Head {
                protocol_version: 1,
                repository_id: repo.into(),
                writer_id: writer.into(),
                seq,
            };
            self.publish(&head_path(writer), serde_json::to_vec(&next)?, true)
                .await?;
            self.db.execute(
                "UPDATE dav_publish SET seq=?,position=?,frozen=NULL,stop=NULL WHERE repo=?",
                params![seq, end, repo],
            )?;
            head = seq;
        }
        Ok(())
    }
    pub(super) async fn bodies(&self, repo: &str) -> Result<usize> {
        let mut failed = 0;
        let mut after = 0;
        self.db.execute(
            "DELETE FROM dav_retry WHERE repo=? AND hash NOT IN (SELECT hash FROM r_missing)",
            [repo],
        )?;
        loop {
            let rows=self.db.prepare("SELECT rowid,asset FROM r_missing WHERE rowid>? AND rejected=0 ORDER BY rowid LIMIT 32")?
                .query_map([after],|r|Ok((r.get::<_,i64>(0)?,r.get::<_,String>(1)?)))?.collect::<rusqlite::Result<Vec<_>>>()?;
            if rows.is_empty() {
                break;
            }
            for (row, data) in rows {
                after = row;
                let asset: Change = serde_json::from_str(&data)?;
                if self.version==2 && self.db.query_row("SELECT EXISTS(SELECT 1 FROM dav_retry WHERE repo=? AND hash=? AND until>unixepoch())",params![repo,asset.digest()],|r|r.get::<_,bool>(0))?{failed+=1;continue}
                match self.download(&asset).await {
                    Ok(()) => self.ack(repo, asset.digest())?,
                    Err(e) if fatal(&e) => return Err(e),
                    Err(_error) => {
                        if self.version == 2 {
                            self.db.execute(
                                "INSERT OR REPLACE INTO dav_retry VALUES(?,?,unixepoch()+900)",
                                params![repo, asset.digest()],
                            )?;
                        }
                        #[cfg(test)]
                        eprintln!(
                            "fixture payload {:?} {}x{}: {_error:?}",
                            asset.mime, asset.width, asset.height
                        );
                        failed += 1;
                    }
                }
            }
        }
        Ok(failed)
    }
    async fn repair(&self, repo: &str) -> Result<usize> {
        let mut after = String::new();
        let mut failed = 0;
        loop {
            let rows=self.db.prepare("SELECT content,asset FROM r_life WHERE content>? AND dead=0 AND asset IS NOT NULL
                AND NOT EXISTS(SELECT 1 FROM dav_ack WHERE repo=? AND hash=substr(content,instr(content,':')+1))
                GROUP BY content ORDER BY content LIMIT 32")?.query_map(params![after,repo],|r|Ok((r.get::<_,String>(0)?,r.get::<_,String>(1)?)))?.collect::<rusqlite::Result<Vec<_>>>()?;
            if rows.is_empty() {
                break;
            }
            for (content, s) in rows {
                after = content;
                let c: Change = serde_json::from_str(&s)?;
                if replica::id(self.db, c.digest())?.is_some() && !self.upload(repo, &c).await? {
                    failed += 1
                }
            }
        }
        Ok(failed)
    }
    pub async fn sync(&self, local: &str, progress: impl Fn(String)) -> Result<usize> {
        replica::merge(self.db, local, &[])?;
        progress("正在核对同步库".into());
        let repo = self.library().await?;
        if self.version == 2 {
            self.capability().await?;
        }
        self.ensure_dir("streams").await?;
        let writers = self.writers().await?;
        ensure!(writers.len() < 256 || writers.iter().any(|w| w == local));
        self.check_writers(&repo, &writers)?;
        let mut broken = false;
        for w in writers.iter().filter(|s| *s != local) {
            if let Err(e) = self.pull(&repo, w, local, &progress).await {
                if fatal(&e) {
                    return Err(e);
                }
                broken = true;
            }
        }
        progress("正在补齐文本和图片".into());
        let failed = self.bodies(&self.scope(&repo)).await?;
        replica::merge(self.db, local, &[])?;
        progress("正在检查本机记录".into());
        let unavailable = if self.version == 2 {
            self.push_v2(&repo, local, &progress).await?;
            self.repair_v2(&repo).await?
        } else {
            self.push(&repo, local, &progress).await?;
            self.repair(&repo).await?
        };
        if broken {
            return Err(Failure::Broken.into());
        }
        self.db.execute(
            "UPDATE dav_library SET last=unixepoch() WHERE account=?",
            [&self.account],
        )?;
        Ok(failed + unavailable)
    }
}
fn fatal(e: &anyhow::Error) -> bool {
    e.is::<reqwest::Error>()
        || e.is::<rusqlite::Error>()
        || matches!(
            e.downcast_ref::<Failure>(),
            Some(
                Failure::Server(_, _)
                    | Failure::Pause(_)
                    | Failure::Budget(_)
                    | Failure::Http(401 | 403 | 500..=599)
            )
        )
}
