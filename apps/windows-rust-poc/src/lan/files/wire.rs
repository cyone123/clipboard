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
            return Ok(if batch {
                json!({"version":2,"send":true,"receive":true,"pageSize":128,"maxEntries":10000})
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
        let stream = Transfer::begin(state, id, i, heartbeat)?;
        if download {
            return stream.download();
        }
        let (temp, hash, _) = stream.write(body).await?;
        stream.publish(temp, hash)?;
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

pub struct Transfer {
    state: Shared,
    id: String,
    i: usize,
    heartbeat: Rc<Cell<Instant>>,
    size: Option<u64>,
    limit: u64,
}
impl Transfer {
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
        })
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
    fn download(self) -> Result<Response<Payload>> {
        let file = {
            let mut n = self.state.borrow_mut();
            let j = n.files.jobs.get_mut(&self.id).unwrap();
            if j.batch() {
                disk::source(&j.entries[self.i])?
            } else {
                j.file.take().context("source")?
            }
        };
        let size = self.size.context("size")?;
        let file = tokio::fs::File::from_std(file);
        if size == 0 {
            self.state
                .borrow_mut()
                .files
                .jobs
                .get_mut(&self.id)
                .unwrap()
                .finish(self.i, hash([]));
            return response(200)
                .header("Content-Length", 0)
                .body(full(Full::default()))
                .map_err(Into::into);
        }
        let data = futures::stream::try_unfold(
            (self, file, Sha256::new(), 0u64),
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
            .header("Content-Length", size)
            .body(Box::pin(StreamBody::new(data)) as Payload)?)
    }
    pub async fn write(&self, mut body: Incoming) -> Result<(disk::Temp, String, u64)> {
        let (mut tmp, cancelled) = {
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
            (tmp, n.files.jobs[&self.id].cancelled.clone())
        };
        let mut h = Sha256::new();
        let mut pos = 0u64;
        loop {
            let frame = tokio::select! {
                _=cancelled.notified()=>bail!("cancelled"),
                f=tokio::time::timeout(Duration::from_secs(60),body.frame())=>f?
            };
            let Some(frame) = frame else { break };
            if let Ok(data) = frame?.into_data() {
                for bytes in data.chunks(65536) {
                    pos = pos.checked_add(bytes.len() as u64).context("size")?;
                    self.progress(pos)?;
                    tmp.file.as_mut().unwrap().write_all(bytes).await?;
                    h.update(bytes);
                }
            }
        }
        ensure!(self.size.is_none_or(|n| n == pos));
        tmp.file.as_mut().unwrap().flush().await?;
        Ok((tmp, hex::encode(h.finalize()), pos))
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
            j.entries[self.i].state = "failed".into();
            j.entries[self.i].receipt = j.remote;
            j.aggregate();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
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
