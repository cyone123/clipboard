use super::*;
#[cfg(test)]
#[path = "packed_tests.rs"]
mod tests;

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Pack {
    protocol_version: u8,
    repository_id: String,
    writer_id: String,
    seq: u64,
    records: Vec<Entry>,
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Entry {
    event: Value,
    payload: Payload,
}
#[derive(Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "lowercase", deny_unknown_fields)]
enum Payload {
    Inline { text: String },
    Blob {},
    Missing {},
    None {},
}

impl Pack {
    fn decode(data: &[u8], repo: &str, writer: &str, seq: u64) -> Result<Self> {
        ensure!(
            data.len() <= CHUNK
                && valid(repo, 32)
                && valid(writer, 32)
                && (1..=LIMIT).contains(&seq)
        );
        let p: Self = serde_json::from_value(parse(data)?)?;
        ensure!(
            p.protocol_version == 2
                && p.repository_id == repo
                && p.writer_id == writer
                && p.seq == seq
                && (1..=64).contains(&p.records.len())
        );
        for row in &p.records {
            let c = Change::read(row.event.clone())?;
            match &row.payload {
                Payload::Inline { text } => ensure!(
                    c.kind == "upsert"
                        && c.content_id.starts_with("text:")
                        && text.len() == c.byte_size
                        && hash(text) == c.digest()
                ),
                Payload::Blob {} | Payload::Missing {} => ensure!(c.kind == "upsert"),
                Payload::None {} => ensure!(c.kind != "upsert"),
            }
        }
        Ok(p)
    }
}

struct Pending {
    data: Vec<u8>,
    head: Vec<u8>,
    stop: i64,
}

impl Dav<'_> {
    pub(super) fn receive_v2(
        &self,
        repo: &str,
        writer: &str,
        local: &str,
        seq: u64,
        data: &[u8],
    ) -> Result<()> {
        let pack = Pack::decode(data, repo, writer, seq)?;
        let (events, payloads): (Vec<_>, Vec<_>) = pack
            .records
            .into_iter()
            .map(|r| (r.event, r.payload))
            .unzip();
        let tx = rusqlite::Transaction::new_unchecked(
            self.db,
            rusqlite::TransactionBehavior::Immediate,
        )?;
        replica::merge_in(&tx, local, &events)?;
        for (event, payload) in events.into_iter().zip(payloads) {
            if let Payload::Inline { text } = payload {
                replica::inline(&tx, &Change::read(event)?, text)?;
            }
        }
        tx.execute(
            "INSERT OR REPLACE INTO dav_cursor VALUES(?,?,?)",
            params![self.scope(repo), writer, seq],
        )?;
        tx.commit()?;
        Ok(())
    }

    fn payload(&self, c: &Change) -> Result<Payload> {
        if c.kind != "upsert" {
            return Ok(Payload::None {});
        }
        if c.byte_size > MAX_IMAGE || replica::id(self.db, c.digest())?.is_none() {
            return Ok(Payload::Missing {});
        }
        if c.content_id.starts_with("text:") && c.byte_size < CHUNK {
            let Some(bytes) = replica::read(self.db, c.digest(), 0, CHUNK)? else {
                return Ok(Payload::Missing {});
            };
            ensure!(bytes.len() == c.byte_size && hash(&bytes) == c.digest());
            return Ok(Payload::Inline {
                text: String::from_utf8(bytes)?,
            });
        }
        Ok(Payload::Blob {})
    }

    fn freeze_v2(
        &self,
        repo: &str,
        writer: &str,
        seq: u64,
        position: i64,
        direct: bool,
    ) -> Result<Option<Pending>> {
        let tx = rusqlite::Transaction::new_unchecked(
            self.db,
            rusqlite::TransactionBehavior::Immediate,
        )?;
        let entries=tx.prepare("SELECT position,event FROM dav_log JOIN r_event USING(op) WHERE position>? ORDER BY position LIMIT 64")?
            .query_map([position],|r|Ok((r.get::<_,i64>(0)?,r.get::<_,String>(1)?)))?.collect::<rusqlite::Result<Vec<_>>>()?;
        if entries.is_empty() {
            return Ok(None);
        }
        ensure!(seq <= LIMIT);
        let mut pack = Pack {
            protocol_version: 2,
            repository_id: repo.into(),
            writer_id: writer.into(),
            seq,
            records: vec![],
        };
        let mut size = serde_json::to_vec(&pack)?.len();
        let mut stop = position;
        let mut pinned = 0;
        let mut cost = if direct { 5 } else { 6 };
        let budget = self.remaining()?;
        for (pos, s) in entries {
            let event: Value = serde_json::from_str(&s)?;
            let c = Change::read(event.clone())?;
            let mut row = Entry {
                event,
                payload: self.payload(&c)?,
            };
            let mut extra = serde_json::to_vec(&row)?.len() + usize::from(!pack.records.is_empty());
            if size + extra > CHUNK {
                if !pack.records.is_empty() {
                    break;
                }
                ensure!(matches!(row.payload, Payload::Inline { .. }));
                row.payload = Payload::Blob {};
                extra = serde_json::to_vec(&row)?.len();
                ensure!(size + extra <= CHUNK);
            }
            if matches!(row.payload, Payload::Blob {}) && !self.confirmed(repo, c.digest())? {
                let next = cost + if direct { 2 } else { 3 };
                if !pack.records.is_empty() && (next > budget || pinned + c.byte_size > MAX_IMAGE) {
                    break;
                }
                // A deletion during upload must not make the frozen batch unrecoverable.
                let n=tx.execute("INSERT OR IGNORE INTO dav2_pin SELECT ?1,?2,?3,coalesce(o.data,CAST(h.body AS BLOB),h.png)
                    FROM history h LEFT JOIN r_original o USING(digest) WHERE h.digest=?4 AND removed=0",
                    params![repo,writer,c.digest(),hex::decode(c.digest())?])?;
                if n > 0 {
                    cost = next;
                    pinned += c.byte_size
                }
            }
            size += extra;
            stop = pos;
            pack.records.push(row);
        }
        let data = serde_json::to_vec(&pack)?;
        ensure!(data.len() == size);
        let head = serde_json::to_vec(&Head {
            protocol_version: 2,
            repository_id: repo.into(),
            writer_id: writer.into(),
            seq,
        })?;
        ensure!(tx.execute("UPDATE dav2_out SET frozen=?,checksum=?,head=?,stop=? WHERE repo=? AND writer=? AND seq=? AND frozen IS NULL",
            params![data,hash(&data),head,stop,repo,writer,seq-1])?==1);
        tx.commit()?;
        Ok(Some(Pending { data, head, stop }))
    }
    fn confirmed(&self, repo: &str, digest: &str) -> Result<bool> {
        Ok(self.db.query_row(
            "SELECT EXISTS(SELECT 1 FROM dav_ack WHERE repo=? AND hash=?)",
            params![self.scope(repo), digest],
            |r| r.get(0),
        )?)
    }
    fn finish(&self, repo: &str, writer: &str, seq: u64, stop: i64, p: &Pack) -> Result<()> {
        let tx = self.db.unchecked_transaction()?;
        for r in &p.records {
            if matches!(r.payload, Payload::Missing {}) {
                let c = Change::read(r.event.clone())?;
                tx.execute(
                    "INSERT OR IGNORE INTO dav2_repair VALUES(?,?,?)",
                    params![repo, c.digest(), r.event.to_string()],
                )?;
            }
        }
        tx.execute(
            "DELETE FROM dav2_pin WHERE repo=? AND writer=?",
            params![repo, writer],
        )?;
        ensure!(tx.execute("UPDATE dav2_out SET seq=?,position=?,frozen=NULL,head=NULL,checksum=NULL,stop=NULL WHERE repo=? AND writer=? AND seq=?",
            params![seq,stop,repo,writer,seq-1])?==1);
        tx.commit()?;
        Ok(())
    }
    pub(super) async fn push_v2(
        &self,
        repo: &str,
        writer: &str,
        progress: &impl Fn(String),
    ) -> Result<()> {
        let direct = self.capability().await?;
        self.db.execute(
            "INSERT OR IGNORE INTO dav2_out(repo,writer) VALUES(?,?)",
            params![repo, writer],
        )?;
        let (mut remote, mut previous) = self.head_bytes(repo, writer).await?;
        loop {
            let (published,pos,frozen):(u64,i64,Option<Pending>)=self.db.query_row(
                "SELECT seq,position,frozen,head,stop,checksum FROM dav2_out WHERE repo=? AND writer=?",params![repo,writer],|r|{
                let bytes:Option<Vec<u8>>=r.get(2)?;
                let pending=if let Some(data)=bytes{
                    if hash(&data)!=r.get::<_,String>(5)?{return Err(rusqlite::Error::InvalidQuery)}
                    Some(Pending{data,head:r.get(3)?,stop:r.get(4)?})
                }else{None};
                Ok((r.get(0)?,r.get(1)?,pending))
            })?;
            let seq = published + 1;
            let resume = frozen.is_some();
            ensure!(remote == published || (resume && remote == seq));
            let pending = match frozen {
                Some(p) => p,
                None => match self.freeze_v2(repo, writer, seq, pos, direct)? {
                    Some(p) => p,
                    None => break,
                },
            };
            let pack = Pack::decode(&pending.data, repo, writer, seq)?;
            let head: Head = serde_json::from_slice(&pending.head)?;
            ensure!(
                head.seq == seq
                    && head.protocol_version == 2
                    && head.writer_id == writer
                    && head.repository_id == repo
            );
            progress(format!(
                "正在发布 v2 · 第 {seq} 批 · {} 条",
                pack.records.len()
            ));
            let path = batch_path(writer, seq);
            let existing = if resume {
                self.matches(&path, pending.data.len(), &hash(&pending.data))
                    .await?
            } else {
                false
            };
            if remote == seq {
                ensure!(existing)
            } else {
                if !existing {
                    for r in &pack.records {
                        if !matches!(r.payload, Payload::Blob {}) {
                            continue;
                        }
                        let c = Change::read(r.event.clone())?;
                        if self.confirmed(repo, c.digest())? {
                            continue;
                        }
                        let digest = c.digest();
                        let bytes: Vec<u8> = self.db.query_row(
                            "SELECT data FROM dav2_pin WHERE repo=? AND writer=? AND hash=?",
                            params![repo, writer, digest],
                            |r| r.get(0),
                        )?;
                        ensure!(bytes.len() == c.byte_size && hash(&bytes) == digest);
                        if !resume || !self.matches(&blob(digest), bytes.len(), digest).await? {
                            self.immutable(&blob(digest), bytes, direct, None).await?;
                        }
                        self.ack(&self.scope(repo), digest)?;
                    }
                    self.ensure_dir(path.rsplit_once('/').unwrap().0).await?;
                    self.reserve(if direct { 5 } else { 6 })?;
                    self.immutable(&path, pending.data, direct, Some((repo, writer, published)))
                        .await?;
                }
                self.reserve(3)?;
                self.replace_head(
                    &head_path(writer),
                    pending.head.clone(),
                    previous.as_deref(),
                )
                .await?;
            }
            self.finish(repo, writer, seq, pending.stop, &pack)?;
            previous = Some(pending.head);
            remote = seq;
        }
        Ok(())
    }
    pub(super) async fn repair_v2(&self, repo: &str) -> Result<usize> {
        self.db.execute("DELETE FROM dav2_repair WHERE repo=? AND NOT EXISTS(SELECT 1 FROM r_life WHERE content IN ('text:'||hash,'image:'||hash) AND dead=0 AND asset IS NOT NULL)",[repo])?;
        let mut after = String::new();
        let mut failed = 0;
        loop {
            let next:Option<(String,String)>=self.db.query_row("SELECT hash,event FROM dav2_repair WHERE repo=? AND hash>? ORDER BY hash LIMIT 1",params![repo,after],|r|Ok((r.get(0)?,r.get(1)?))).optional()?;
            let Some((digest, event)) = next else { break };
            after = digest.clone();
            let c: Change = serde_json::from_str(&event)?;
            if !self.confirmed(repo, &digest)? {
                if c.byte_size > MAX_IMAGE || replica::id(self.db, &digest)?.is_none() {
                    continue;
                }
                let mut data = Vec::with_capacity(c.byte_size);
                while data.len() < c.byte_size {
                    let Some(part) = replica::read(self.db, &digest, data.len() as u64, CHUNK)?
                    else {
                        break;
                    };
                    data.extend(part);
                }
                if data.len() != c.byte_size || hash(&data) != digest {
                    failed += 1;
                    continue;
                }
                self.immutable(&blob(&digest), data, self.capability().await?, None)
                    .await?;
                self.ack(&self.scope(repo), &digest)?;
            }
            self.db.execute(
                "DELETE FROM dav2_repair WHERE repo=? AND hash=?",
                params![repo, digest],
            )?;
        }
        Ok(failed)
    }
}
