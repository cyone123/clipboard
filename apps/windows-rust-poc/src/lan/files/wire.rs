use super::*;
use http_body_util::{BodyExt, Full, Limited, StreamBody};
use hyper::{
    Request, Response,
    body::{Body, Bytes, Frame, Incoming},
};
use std::{cell::Cell, pin::Pin};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
pub type Payload = Pin<Box<dyn Body<Data = Bytes, Error = anyhow::Error>>>;
pub fn full(b: Full<Bytes>) -> Payload {
    Box::pin(b.map_err(|never| match never {}))
}
fn response(code: u16) -> hyper::http::response::Builder {
    Response::builder()
        .status(code)
        .header("Cache-Control", "no-store")
}
pub fn empty(code: u16) -> Response<Payload> {
    response(code).body(full(Full::default())).unwrap()
}
#[derive(Debug)]
struct Denied;
impl std::fmt::Display for Denied {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("forbidden")
    }
}
impl std::error::Error for Denied {}
fn permit(ok: bool) -> Result<()> {
    if !ok {
        return Err(Denied.into());
    }
    Ok(())
}

pub fn incoming(peer: &str, batch: bool, body: Value, remote: bool) -> Result<Job> {
    let id = field(&body, "id")?.to_string();
    ensure!(valid(&id, 32));
    if batch {
        ensure!(
            valid(field(&body, "digest")?, 64)
                && (1..=10000).contains(&number(&body, "count")?)
                && body.as_object().is_some_and(|o| o.len() == 9)
        );
        let mut job = Job::new(id, peer.into(), false, remote, Some(body), vec![]);
        job.state = "staging".into();
        Ok(job)
    } else {
        let name = field(&body, "name")?;
        ensure!(
            (1..=255).contains(&name.encode_utf16().count())
                && !matches!(name, "." | "..")
                && !name
                    .chars()
                    .any(|c| c.is_control() || matches!(c, '/' | '\\' | ':'))
        );
        let size = serde_json::from_value::<Option<u64>>(body["size"].clone())?;
        ensure!(
            size.is_none_or(|n| n <= LIMIT_FILE)
                && body.get("size").is_some()
                && body.as_object().unwrap().len() == 3
        );
        let e = Entry::new(Item {
            id: id.clone(),
            kind: "file".into(),
            path: name.into(),
            size,
        });
        Ok(Job::new(id, peer.into(), false, remote, None, vec![e]))
    }
}
impl Job {
    fn check_resume(&self, i: usize, pos: u64, expected: Option<&str>) -> Result<()> {
        let e = &self.entries[i];
        ensure!(self.batch() && self.state == "accepted" && pos <= e.item.size.context("size")?);
        if self.out {
            ensure!(
                expected.is_none()
                    && pos <= e.bytes
                    && matches!(e.state.as_str(), "pending" | "delivered")
            );
        } else {
            let hash = expected.context("source digest")?;
            ensure!(hash.len() == 64 && hash.bytes().all(|b| b.is_ascii_hexdigit()));
            ensure!(e.state == "pending");
            if let Some(c) = self.checkpoints.get(&i) {
                ensure!(pos == c.bytes && hash == c.expected);
            } else {
                ensure!(pos == 0)
            }
        }
        Ok(())
    }

    pub(super) fn put_page(&mut self, v: &Value) -> Result<()> {
        let summary = self.summary.as_ref().context("batch")?;
        ensure!(
            v.as_object().is_some_and(|o| o.len() == 4)
                && v["id"] == self.id
                && v["digest"] == summary["digest"]
        );
        let page = number(v, "index")? as usize;
        let count = number(summary, "count")? as usize;
        ensure!(page < count.div_ceil(128));
        let items: Vec<Item> = serde_json::from_value(v["items"].clone())?;
        ensure!(items.len() == (count - page * 128).min(128));
        if self.state != "staging" {
            ensure!(self.page(page, false, "")? == *v)
        } else if let Some(old) = self.pages.get(&page) {
            ensure!(*old == items)
        } else {
            let used = self
                .pages
                .values()
                .flatten()
                .map(|i| i.path.len() + 40)
                .sum::<usize>();
            ensure!(
                used + items.iter().map(|i| i.path.len() + 40).sum::<usize>() <= 8 * 1024 * 1024
            );
            self.pages.insert(page, items);
        }
        Ok(())
    }
    pub(super) fn commit(&mut self) -> Result<()> {
        if self.state != "staging" {
            return Ok(());
        }
        let s = self.summary.as_ref().context("summary")?;
        let count = number(s, "count")? as usize;
        ensure!(self.pages.len() == count.div_ceil(128));
        let entries = (0..self.pages.len())
            .flat_map(|i| self.pages[&i].iter().cloned().map(Entry::new))
            .collect::<Vec<_>>();
        ensure!(disk::validate(&entries, &self.id, s["retryOf"].as_str())? == *s);
        self.pages.clear();
        self.entries = entries;
        self.set("pending");
        Ok(())
    }
    fn entry(&self, b: &Value) -> Result<usize> {
        if !self.batch() {
            return Ok(0);
        }
        let id = field(b, "entry")?;
        self.entries
            .iter()
            .position(|e| e.item.id == id)
            .context("entry")
    }
}

impl Node {
    fn control_file(&mut self, peer: &Hello, batch: bool, action: &str, b: Value) -> Result<Value> {
        let p = &peer.device_id;
        let local = &self.id.hello.device_id;
        let f = &mut self.files;
        if action == "capabilities" {
            if batch {
                if b["resume"] == true {
                    f.resume_peers.insert(p.clone());
                } else {
                    f.resume_peers.remove(p);
                }
            }
            return Ok(if batch {
                json!({"version":2,"send":true,"receive":true,"pageSize":128,"maxEntries":10000,"resume":true})
            } else {
                json!({"version":1,"limit":LIMIT_FILE})
            });
        }
        if action == "list" {
            if batch {
                ensure!(b["send"] == true && b["receive"] == true)
            }
            let list = f
                .jobs
                .values()
                .filter(|j| {
                    !j.remote && &j.peer == p && j.batch() == batch && !j.entries.is_empty()
                })
                .map(|j| j.status(local))
                .collect::<Vec<_>>();
            return Ok(if batch {
                json!(list)
            } else {
                json!({"revision":f.revision,"transfers":list})
            });
        }
        let id = if batch || action == "offer" {
            field(&b, "id")?
        } else {
            b.as_str().context("id")?
        }
        .to_string();
        if action == "offer" {
            ensure!(peer.listen_port == 0);
            if let Some(j) = f.jobs.get(&id) {
                permit(!j.remote && !j.out && &j.peer == p)?;
                ensure!(
                    batch == j.batch()
                        && if batch {
                            j.summary.as_ref() == Some(&b)
                        } else {
                            j.file_info() == b
                        }
                );
            } else {
                f.insert(&self.db, incoming(p, batch, b, false)?)?
            }
            return Ok(f.jobs[&id].status(local));
        }
        let j = f.jobs.get_mut(&id).ok_or(Denied)?;
        permit(!j.remote && &j.peer == p)?;
        ensure!(j.batch() == batch);
        if let Some(s) = &j.summary {
            ensure!(s["digest"] == b["digest"])
        }
        match action {
            "manifest-put" if batch => {
                permit(!j.out)?;
                j.put_page(&b)?
            }
            "commit" if batch => {
                permit(!j.out)?;
                j.commit()?
            }
            "manifest" | "details" if batch => {
                ensure!(j.state != "staging");
                return j.page(
                    b.get("index")
                        .map(|_| number(&b, "index"))
                        .transpose()?
                        .unwrap_or(0) as usize,
                    action == "details",
                    local,
                );
            }
            "accept" | "reject" => {
                permit(j.out)?;
                if j.state == "pending" {
                    j.resumable = batch && f.resume_peers.contains(p);
                    j.set(if action == "accept" {
                        "accepted"
                    } else {
                        "rejected"
                    })
                } else {
                    ensure!(
                        action == "accept" && j.state == "accepted"
                            || action == "reject" && j.state == "rejected"
                    )
                }
            }
            "cancel" => j.set("cancelled"),
            "fail" => j.set("failed"),
            "entry-fail" if batch => {
                ensure!(j.state == "accepted");
                let i = j.entry(&b)?;
                ensure!(j.entries[i].state != "saved");
                j.checkpoints.remove(&i);
                j.entries[i].issue = Some(
                    match b["error"].as_str() {
                        Some("source-changed") => "对方源文件已变化或授权失效",
                        Some("integrity") => "文件长度或 SHA-256 校验失败",
                        Some("storage-full") => "对方存储空间不足",
                        Some("file-access") => "对方无法读写文件或目录",
                        Some("connection") => "对方连接中断",
                        _ => "对方报告文件传输失败",
                    }
                    .into(),
                );
                j.entries[i].state = "failed".into();
                j.aggregate();
            }
            "finish" if batch => ensure!(terminal(&j.state)),
            "saved" => {
                permit(j.out)?;
                let i = j.entry(&b)?;
                let e = &mut j.entries[i];
                if e.item.kind == "directory" {
                    ensure!(
                        matches!(e.state.as_str(), "pending" | "saved")
                            && !matches!(
                                j.state.as_str(),
                                "pending" | "rejected" | "cancelled" | "expired"
                            )
                            && b["hash"].is_null()
                            && b["bytes"] == 0
                    )
                } else {
                    ensure!(matches!(e.state.as_str(), "delivered" | "saved"))
                }
                if batch {
                    ensure!(b["bytes"] == e.bytes && b["hash"].as_str() == e.hash.as_deref())
                }
                if e.state != "saved" {
                    e.state = "saved".into();
                    j.aggregate();
                    j.journal(&self.db, i)?;
                }
            }
            _ => bail!("action"),
        }
        if terminal(&j.state) || action == "commit" {
            j.save(&self.db)?;
        }
        if !batch {
            f.revision = random(16)
        }
        Ok(j.status(local))
    }
}

pub(crate) async fn serve(
    state: Shared,
    req: Request<Incoming>,
    heartbeat: Rc<Cell<Instant>>,
) -> Response<Payload> {
    match handle(state, req, heartbeat).await {
        Ok(r) => r,
        Err(e) => empty(if e.is::<Denied>() { 403 } else { 400 }),
    }
}
async fn handle(
    state: Shared,
    req: Request<Incoming>,
    heartbeat: Rc<Cell<Instant>>,
) -> Result<Response<Payload>> {
    let (parts, mut body) = req.into_parts();
    let Some((version, action)) = parts
        .uri
        .path()
        .strip_prefix("/file-transfer/")
        .and_then(|p| p.split_once('/'))
    else {
        return Ok(empty(404));
    };
    let batch = version == "v2";
    if !matches!(version, "v1" | "v2")
        || !(matches!(
            action,
            "capabilities"
                | "list"
                | "offer"
                | "accept"
                | "reject"
                | "saved"
                | "cancel"
                | "fail"
                | "download"
                | "upload"
        ) || batch
            && matches!(
                action,
                "manifest-put" | "manifest" | "commit" | "details" | "entry-fail" | "finish"
            ))
    {
        return Ok(empty(404));
    }
    let binary = matches!(action, "download" | "upload");
    ensure!(
        parts.method
            == match action {
                "download" => "GET",
                "upload" => "PUT",
                _ => "POST",
            }
    );
    let signed = if binary {
        parse(&bytes(
            parts.headers.get("X-Clip-Proof").ok_or(Denied)?.to_str()?,
        )?)?
    } else {
        parse(
            &Limited::new(&mut body, if batch { 1048576 } else { 16384 })
                .collect()
                .await
                .map_err(|_| anyhow!("request"))?
                .to_bytes(),
        )?
    };
    ensure!(
        field(&signed, "body")?.len()
            <= if action == "manifest-put" {
                CHUNK
            } else {
                2 * CHUNK
            }
    );
    let (peer, b) = {
        let mut n = state.borrow_mut();
        let (device, b) = n
            .authenticate(&format!("file-{version}-{action}"), &signed)
            .map_err(|_| Denied)?;
        let peer = n.peer(&device)?;
        if peer.listen_port == 0 {
            n.files.caps.insert(
                device,
                batch
                    || parts
                        .headers
                        .get("X-Clip-File-Versions")
                        .is_some_and(|v| v == "1,2"),
            );
        }
        (peer, b)
    };
    if binary {
        let id = field(&b, "id")?.to_owned();
        let download = action == "download";
        let i = {
            let n = state.borrow();
            let j = n.files.jobs.get(&id).ok_or(Denied)?;
            permit(!j.remote && j.peer == peer.device_id && j.out == download)?;
            ensure!(
                batch == j.batch()
                    && if batch {
                        j.summary.as_ref().unwrap()["digest"] == b["digest"]
                    } else {
                        j.file_info() == b
                    }
            );
            let i = j.entry(&b)?;
            ensure!(j.entries[i].item.kind == "file");
            if !download && j.entries[i].state == "saved" {
                return Ok(empty(204));
            }
            i
        };
        let offset = if batch && b.get("offset").is_some() {
            Some(number(&b, "offset")?)
        } else {
            None
        };
        if offset.is_none() {
            ensure!(!state.borrow().files.jobs[&id].checkpoints.contains_key(&i));
        }
        let mut stream = if let Some(pos) = offset {
            let digest = if download {
                None
            } else {
                Some(field(&b, "hash")?.to_owned())
            };
            let stream = Transfer::resume(state, id, i, heartbeat, pos, digest)?;
            if let Some(count) = b["manualResumes"]
                .as_u64()
                .and_then(|n| u32::try_from(n).ok())
            {
                let mut n = stream.state.borrow_mut();
                let job = n.files.jobs.get_mut(&stream.id).unwrap();
                // Both concurrent streams can report the same tap.
                job.manual_resumes = job.manual_resumes.max(count);
            }
            stream
        } else {
            Transfer::begin(state, id, i, heartbeat)?
        };
        if download {
            return stream.download(offset.unwrap_or(0)).await;
        }
        let (temp, hash, _) = stream.write(body).await.inspect_err(|error| {
            stream.report(error, "接收中断，文件尚未写完");
        })?;
        if stream
            .expected
            .as_ref()
            .is_some_and(|expected| *expected != hash)
        {
            stream.issue("完整文件 SHA-256 校验失败");
            bail!("source hash mismatch");
        }
        stream
            .publish(temp, hash)
            .inspect_err(|error| stream.report(error, "无法保存接收文件"))?;
        return Ok(empty(204));
    }
    if !batch && action == "list" {
        let start = Instant::now();
        while b["revision"] == state.borrow().files.revision
            && start.elapsed() < Duration::from_secs(24)
        {
            tokio::time::sleep(Duration::from_millis(200)).await;
        }
    }
    let mut n = state.borrow_mut();
    n.peer(&peer.device_id).map_err(|_| Denied)?;
    let v = n.control_file(&peer, batch, action, b)?;
    Ok(response(200)
        .header("Content-Type", "application/json")
        .body(full(Full::new(Bytes::from(serde_json::to_vec(&v)?))))?)
}

pub(super) struct Checkpoint {
    temp: disk::Temp,
    digest: Sha256,
    expected: String,
    bytes: u64,
}

pub struct Transfer {
    resumable: bool,
    expected: Option<String>,
    checkpoint: Option<Checkpoint>,
    state: Shared,
    id: String,
    i: usize,
    heartbeat: Rc<Cell<Instant>>,
    size: Option<u64>,
    limit: u64,
}
impl Transfer {
    fn resume(
        state: Shared,
        id: String,
        i: usize,
        heartbeat: Rc<Cell<Instant>>,
        pos: u64,
        expected: Option<String>,
    ) -> Result<Self> {
        {
            let mut n = state.borrow_mut();
            let j = n.files.jobs.get_mut(&id).context("job")?;
            j.check_resume(i, pos, expected.as_deref())?;
            if j.entries[i].state == "delivered" {
                j.entries[i].state = "pending".into();
            }
        }
        let mut s = Self::begin(state, id, i, heartbeat)?;
        s.resumable = true;
        s.expected = expected;
        {
            let mut n = s.state.borrow_mut();
            let j = n.files.jobs.get_mut(&s.id).unwrap();
            j.resumable = true;
            s.checkpoint = j.checkpoints.remove(&i);
        }
        Ok(s)
    }

    pub fn begin(
        state: Shared,
        id: String,
        i: usize,
        heartbeat: Rc<Cell<Instant>>,
    ) -> Result<Self> {
        let (size, limit) = {
            let mut n = state.borrow_mut();
            let j = n.files.jobs.get_mut(&id).context("job")?;
            j.begin(i)?;
            (
                j.entries[i].item.size,
                if j.batch() {
                    i64::MAX as u64
                } else {
                    LIMIT_FILE
                },
            )
        };
        Ok(Self {
            state,
            id,
            i,
            heartbeat,
            size,
            limit,
            resumable: false,
            expected: None,
            checkpoint: None,
        })
    }
    fn issue(&self, message: &str) {
        if let Some(j) = self.state.borrow_mut().files.jobs.get_mut(&self.id) {
            j.entries[self.i].issue = Some(message.into());
        }
    }

    fn report(&self, error: &anyhow::Error, fallback: &str) {
        let reason = if let Some(io) = error.downcast_ref::<std::io::Error>() {
            match io.kind() {
                std::io::ErrorKind::PermissionDenied => "保存目录不可写或文件被占用",
                std::io::ErrorKind::StorageFull => "接收端磁盘空间不足",
                std::io::ErrorKind::AlreadyExists => "目标文件已存在",
                _ => "接收文件写入失败",
            }
        } else if error.is::<tokio::time::error::Elapsed>() {
            "等待对方发送数据超时"
        } else {
            fallback
        };
        self.issue(reason);
    }

    fn progress(&self, n: u64) -> Result<()> {
        ensure!(n <= self.size.unwrap_or(self.limit));
        let mut node = self.state.borrow_mut();
        let j = node.files.jobs.get_mut(&self.id).context("job")?;
        ensure!(!terminal(&j.state) && j.entries[self.i].state == "transferring");
        j.entries[self.i].bytes = n;
        j.activity = now();
        self.heartbeat.set(Instant::now());
        Ok(())
    }
    async fn download(self, offset: u64) -> Result<Response<Payload>> {
        let file = {
            let mut n = self.state.borrow_mut();
            let j = n.files.jobs.get_mut(&self.id).unwrap();
            if j.batch() {
                disk::source(&j.entries[self.i]).inspect_err(|_| {
                    j.entries[self.i].issue = Some("源文件已变化、被占用或无法读取".into());
                })?
            } else {
                j.file.take().context("source")?
            }
        };
        let size = self.size.context("size")?;
        let mut file = tokio::fs::File::from_std(file);
        let mut digest = Sha256::new();
        let mut pos = 0;
        if offset > 0 {
            let mut buf = vec![0; 65536];
            while pos < offset {
                let chunk = &mut buf[..(offset - pos).min(65536) as usize];
                file.read_exact(chunk).await?;
                digest.update(&*chunk);
                pos += chunk.len() as u64;
                self.heartbeat.set(Instant::now());
            }
        }
        self.progress(offset)?;
        if size == offset {
            self.state
                .borrow_mut()
                .files
                .jobs
                .get_mut(&self.id)
                .unwrap()
                .finish(self.i, hex::encode(digest.finalize()));
            return response(200)
                .header("Content-Length", 0)
                .body(full(Full::default()))
                .map_err(Into::into);
        }
        let data = futures::stream::try_unfold(
            (self, file, digest, offset),
            move |(s, mut f, mut digest, pos)| async move {
                if pos == size {
                    return Ok::<_, anyhow::Error>(None);
                }
                s.progress(pos)?;
                let mut buf = vec![0; (size - pos).min(65536) as usize];
                f.read_exact(&mut buf).await?;
                let end = pos + buf.len() as u64;
                s.progress(end)?;
                digest.update(&buf);
                if end == size {
                    s.state
                        .borrow_mut()
                        .files
                        .jobs
                        .get_mut(&s.id)
                        .unwrap()
                        .finish(s.i, hex::encode(digest.finalize_reset()));
                }
                Ok(Some((Frame::data(Bytes::from(buf)), (s, f, digest, end))))
            },
        );
        Ok(response(200)
            .header("Content-Type", "application/octet-stream")
            .header("Content-Length", size - offset)
            .body(Box::pin(StreamBody::new(data)) as Payload)?)
    }
    pub async fn write<B: Body<Data = Bytes> + Unpin>(
        &mut self,
        mut body: B,
    ) -> Result<(disk::Temp, String, u64)>
    where
        B::Error: Into<anyhow::Error>,
    {
        if self.checkpoint.is_none() {
            let n = self.state.borrow();
            let tmp = disk::Temp::new(
                n.files.jobs[&self.id].entries[self.i]
                    .local
                    .as_deref()
                    .context("destination")?,
            )?;
            n.db.execute(
                "INSERT INTO ft_partial VALUES(?)",
                [tmp.path.to_string_lossy()],
            )?;
            self.checkpoint = Some(Checkpoint {
                temp: tmp,
                digest: Sha256::new(),
                expected: self.expected.clone().unwrap_or_default(),
                bytes: 0,
            });
        }
        let cancelled = self.state.borrow().files.jobs[&self.id].cancelled.clone();
        let mut pos = self.checkpoint.as_ref().unwrap().bytes;
        // A cancelled async write may have reached disk before the checkpoint advanced.
        if self.resumable {
            use tokio::io::AsyncSeekExt;
            let f = self
                .checkpoint
                .as_mut()
                .unwrap()
                .temp
                .file
                .as_mut()
                .unwrap();
            f.set_len(pos).await?;
            f.seek(std::io::SeekFrom::Start(pos)).await?;
        }
        loop {
            let frame = tokio::select! {
                _=cancelled.notified()=>bail!("cancelled"),
                f=tokio::time::timeout(Duration::from_secs(60),body.frame())=>f?
            };
            let Some(frame) = frame else { break };
            if let Ok(data) = frame.map_err(Into::into)?.into_data() {
                for bytes in data.chunks(65536) {
                    pos = pos.checked_add(bytes.len() as u64).context("size")?;
                    self.progress(pos)?;
                    let c = self.checkpoint.as_mut().unwrap();
                    c.temp.file.as_mut().unwrap().write_all(bytes).await?;
                    c.digest.update(bytes);
                    c.bytes = pos;
                }
            }
        }
        ensure!(self.size.is_none_or(|n| n == pos));
        self.checkpoint
            .as_mut()
            .unwrap()
            .temp
            .file
            .as_mut()
            .unwrap()
            .flush()
            .await?;
        let c = self.checkpoint.take().unwrap();
        Ok((c.temp, hex::encode(c.digest.finalize()), pos))
    }
    pub fn publish(&self, temp: disk::Temp, hash: String) -> Result<()> {
        let mut n = self.state.borrow_mut();
        let Node { db, files, .. } = &mut *n;
        let j = files.jobs.get_mut(&self.id).context("job")?;
        ensure!(!terminal(&j.state) && j.entries[self.i].state == "transferring");
        let path = temp.path.clone();
        temp.publish()?;
        j.finish(self.i, hash);
        if !j.batch() {
            files.revision = random(16)
        }
        j.journal(db, self.i)?;
        db.execute(
            "DELETE FROM ft_partial WHERE path=?",
            [path.to_string_lossy()],
        )?;
        Ok(())
    }
}
impl Drop for Transfer {
    fn drop(&mut self) {
        if let Ok(mut n) = self.state.try_borrow_mut()
            && let Some(j) = n.files.jobs.get_mut(&self.id)
            && j.entries[self.i].state == "transferring"
        {
            if j.entries[self.i].issue.is_none() {
                j.entries[self.i].issue = Some("文件流中断或对方已断开连接".into());
            }
            if self.resumable && j.state == "accepted" && (j.out || self.checkpoint.is_some()) {
                if let Some(c) = self.checkpoint.take() {
                    j.entries[self.i].bytes = c.bytes;
                    j.checkpoints.insert(self.i, c);
                }
                j.entries[self.i].state = "pending".into();
                j.activity = now();
                return;
            }
            j.entries[self.i].state = "failed".into();
            j.entries[self.i].receipt = j.remote;
            j.aggregate();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test(flavor = "current_thread")]
    async fn resume_only_committed_prefix() -> Result<()> {
        let db = crate::store::Store::open(Path::new(":memory:"))?.db;
        let mut n = Node::new(db, 47381, async_channel::unbounded().0)?;
        let id = random(16);
        let path = std::env::temp_dir().join(format!("clip-test-{id}"));
        let mut e = Entry::new(Item {
            id: random(16),
            kind: "file".into(),
            path: "a".into(),
            size: Some(6),
        });
        e.local = Some(path.clone());
        let mut j = Job::new(
            id.clone(),
            random(16),
            false,
            false,
            Some(json!({})),
            vec![e],
        );
        j.set("accepted");
        n.files.jobs.insert(id.clone(), j);
        let state = Rc::new(RefCell::new(n));
        let digest = hash(b"abcdef");
        let resume = |pos, d| {
            Transfer::resume(
                state.clone(),
                id.clone(),
                0,
                Rc::new(Cell::new(Instant::now())),
                pos,
                Some(d),
            )
        };
        let mut first = resume(0, digest.clone())?;
        assert!(
            first
                .write(Full::new(Bytes::from_static(b"abc")))
                .await
                .is_err()
        );
        drop(first);
        assert!(!path.exists());
        assert!(resume(2, digest.clone()).is_err());
        assert!(resume(3, hash(b"xxxxxx")).is_err());
        let mut second = resume(3, digest.clone())?;
        let (tmp, h, len) = second.write(Full::new(Bytes::from_static(b"def"))).await?;
        assert_eq!((h.clone(), len), (digest, 6));
        second.publish(tmp, h)?;
        assert_eq!(fs::read(&path)?, b"abcdef");
        fs::remove_file(path)?;
        Ok(())
    }

    #[tokio::test(flavor = "current_thread")]
    async fn download_resumes_at_receiver_offset_and_hashes_entire_source() -> Result<()> {
        let db = crate::store::Store::open(Path::new(":memory:"))?.db;
        let mut n = Node::new(db, 47381, async_channel::unbounded().0)?;
        let id = random(16);
        let path = std::env::temp_dir().join(format!("clip-test-{id}"));
        fs::write(&path, b"abcdef")?;
        let entries = disk::scan(vec![path.clone()])?;
        let mut j = Job::new(
            id.clone(),
            random(16),
            true,
            false,
            Some(json!({})),
            entries,
        );
        j.set("accepted");
        n.files.jobs.insert(id.clone(), j);
        let state = Rc::new(RefCell::new(n));
        let resume = |pos| {
            Transfer::resume(
                state.clone(),
                id.clone(),
                0,
                Rc::new(Cell::new(Instant::now())),
                pos,
                None,
            )
        };
        assert!(resume(1).is_err());
        let first = resume(0)?;
        first.progress(4)?;
        drop(first);
        assert!(resume(5).is_err());
        for pos in [3, 6] {
            let response = resume(pos)?.download(pos).await?;
            let suffix = response.into_body().collect().await?.to_bytes();
            assert_eq!(suffix.as_ref(), &b"abcdef"[pos as usize..]);
            let n = state.borrow();
            let e = &n.files.jobs[&id].entries[0];
            assert_eq!(e.state, "delivered");
            assert_eq!(e.hash, Some(hash(b"abcdef")));
        }
        fs::remove_file(path)?;
        Ok(())
    }

    #[test]
    fn reject_cross_peer_and_replayed_decisions() -> Result<()> {
        let db = crate::store::Store::open(Path::new(":memory:"))?.db;
        let mut n = Node::new(db, 47381, async_channel::unbounded().0)?;
        let mut a = n.id.hello.clone();
        a.device_id = random(16);
        a.listen_port = 0;
        let mut b = a.clone();
        b.device_id = random(16);
        let id = random(16);
        let offer = json!({"id":id,"name":"one","size":42});
        let result = n.control_file(&a, false, "offer", offer.clone())?;
        assert_eq!(n.control_file(&a, false, "offer", offer.clone())?, result);
        assert!(n.control_file(&b, false, "offer", offer).is_err());
        assert!(n.control_file(&a, false, "accept", json!(id)).is_err());
        assert!(n.control_file(&b, false, "cancel", json!(id)).is_err());
        assert_eq!(
            n.control_file(&b, false, "list", json!({}))?["transfers"],
            json!([])
        );
        n.files.jobs.get_mut(&id).unwrap().set("rejected");
        assert_eq!(
            n.control_file(&a, false, "cancel", json!(id))?["state"],
            "rejected"
        );
        Ok(())
    }
}
