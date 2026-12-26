mod disk;
#[cfg(test)]
mod tests;
#[cfg(test)]
pub(super) use peer::test_pull;
mod peer;
mod wire;
use super::*;
pub use disk::scan;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    fs,
    path::PathBuf,
    time::{SystemTime, UNIX_EPOCH},
};
pub(super) use wire::{empty, full, serve};
const LIMIT_FILE: u64 = 1 << 30;
fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}
pub fn terminal(s: &str) -> bool {
    matches!(
        s,
        "saved" | "partial" | "failed" | "cancelled" | "expired" | "rejected" | "interrupted"
    )
}
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub struct Item {
    pub id: String,
    pub kind: String,
    pub path: String,
    #[serde(deserialize_with = "Deserialize::deserialize")]
    pub size: Option<u64>,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Entry {
    pub item: Item,
    local: Option<PathBuf>,
    modified: u64,
    state: String,
    bytes: u64,
    hash: Option<String>,
    receipt: bool,
    #[serde(default)]
    issue: Option<String>,
}
impl Entry {
    fn new(item: Item) -> Self {
        Self {
            item,
            local: None,
            modified: 0,
            state: "pending".into(),
            bytes: 0,
            hash: None,
            receipt: false,
            issue: None,
        }
    }
    fn result(&self) -> Value {
        json!({"id":self.item.id,"state":self.state,"bytes":self.bytes,"hash":self.hash,"savedPath":null,"error":(self.state=="failed").then_some("传输失败")})
    }
}

#[derive(Serialize, Deserialize)]
struct Job {
    #[serde(default)]
    retries: u32,
    #[serde(default)]
    manual_resumes: u32,
    id: String,
    peer: String,
    out: bool,
    remote: bool,
    summary: Option<Value>,
    entries: Vec<Entry>,
    folder: Option<PathBuf>,
    state: String,
    expires: u64,
    #[serde(skip)]
    pages: HashMap<usize, Vec<Item>>,
    #[serde(skip)]
    file: Option<fs::File>,
    #[serde(skip)]
    activity: u64,
    #[serde(skip)]
    dirty: bool,
    #[serde(skip)]
    abort: Option<tokio::task::AbortHandle>,
    #[serde(skip)]
    cancelled: Rc<tokio::sync::Notify>,
    #[serde(skip)]
    rate: (u64, u64, u64),
    #[serde(skip)]
    resumable: bool,
    #[serde(skip)]
    checkpoints: HashMap<usize, wire::Checkpoint>,
}
impl Job {
    fn new(
        id: String,
        peer: String,
        out: bool,
        remote: bool,
        summary: Option<Value>,
        entries: Vec<Entry>,
    ) -> Self {
        Self {
            id,
            peer,
            retries: 0,
            manual_resumes: 0,
            out,
            remote,
            summary,
            entries,
            folder: None,
            state: "pending".into(),
            expires: now() + 600000,
            pages: HashMap::new(),
            file: None,
            activity: now(),
            dirty: true,
            abort: None,
            cancelled: Default::default(),
            rate: (now(), 0, 0),
            resumable: false,
            checkpoints: HashMap::new(),
        }
    }
    fn batch(&self) -> bool {
        self.summary.is_some()
    }
    fn total(&self) -> u64 {
        self.entries.iter().filter_map(|e| e.item.size).sum()
    }
    fn bytes(&self) -> u64 {
        self.entries
            .iter()
            .fold(0u64, |n, e| n.saturating_add(e.bytes))
    }
    fn file_info(&self) -> Value {
        let item = &self.entries[0].item;
        json!({"id":self.id,"name":item.path,"size":item.size})
    }
    fn key(&self, index: Option<usize>) -> Value {
        if let Some(s) = &self.summary {
            json!({"id":self.id,"digest":s["digest"],"entry":index.map(|i|&self.entries[i].item.id)})
        } else {
            json!(self.id)
        }
    }
    fn status(&self, local: &str) -> Value {
        let (sender, recipient) = if self.out {
            (local, self.peer.as_str())
        } else {
            (self.peer.as_str(), local)
        };
        let mut v = json!({"sender":sender,"recipient":recipient,"expiresAt":self.expires,"state":self.state});
        if let Some(summary) = &self.summary {
            v["task"] = summary.clone()
        } else {
            v["file"] = self.file_info();
            v["bytes"] = json!(self.entries[0].bytes)
        }
        v
    }
    fn page(&self, index: usize, details: bool, local: &str) -> Result<Value> {
        let rows = self.entries.chunks(128).nth(index).context("page")?;
        Ok(if details {
            json!({"status":self.status(local),"results":rows.iter().map(Entry::result).collect::<Vec<_>>()})
        } else {
            json!({"id":self.id,"digest":self.summary.as_ref().context("summary")?["digest"],"index":index,"items":rows.iter().map(|e|&e.item).collect::<Vec<_>>()})
        })
    }
    fn set(&mut self, state: &str) {
        if terminal(&self.state) {
            return;
        }
        self.state = state.into();
        self.activity = now();
        self.dirty = true;
        if matches!(state, "cancelled" | "expired" | "rejected" | "failed")
            && let Some(abort) = self.abort.take()
        {
            abort.abort()
        }
        if terminal(state) {
            self.cancelled.notify_waiters();
            self.file = None;
            self.pages.clear();
            self.checkpoints.clear();
            for e in &mut self.entries {
                if matches!(e.state.as_str(), "pending" | "transferring") {
                    e.state = "failed".into()
                }
            }
        }
    }
    fn aggregate(&mut self) {
        self.dirty = true;
        self.activity = now();
        if !self.batch() {
            let state = self.entries[0].state.clone();
            self.set(&state);
            return;
        }
        if self
            .entries
            .iter()
            .all(|e| matches!(e.state.as_str(), "saved" | "failed"))
        {
            let n = self.entries.iter().filter(|e| e.state == "saved").count();
            self.set(if n == 0 {
                "failed"
            } else if n == self.entries.len() {
                "saved"
            } else {
                "partial"
            });
        }
    }
    fn begin(&mut self, i: usize) -> Result<()> {
        ensure!(
            self.state == "accepted"
                && self.entries[i].item.kind == "file"
                && self.entries[i].state == "pending"
                && self
                    .entries
                    .iter()
                    .filter(|e| e.state == "transferring")
                    .count()
                    < 2
        );
        self.entries[i].issue = None;
        self.entries[i].state = "transferring".into();
        self.activity = now();
        if !self.batch() {
            self.set("transferring")
        }
        Ok(())
    }
    fn finish(&mut self, i: usize, hash: String) {
        let e = &mut self.entries[i];
        e.hash = Some(hash);
        e.state = if self.out { "delivered" } else { "saved" }.into();
        e.receipt = self.remote;
        self.aggregate();
    }
    // Journal only the completed item between checkpoints. A large batch must
    // not serialize its entire manifest for each file that reaches disk.
    fn journal(&mut self, db: &Connection, i: usize) -> Result<()> {
        if !self.batch() || terminal(&self.state) {
            return self.save(db);
        }
        db.execute(
            "INSERT OR REPLACE INTO ft_result VALUES(?,?,?)",
            params![self.id, i, serde_json::to_vec(&self.entries[i])?],
        )?;
        Ok(())
    }
    fn save(&mut self, db: &Connection) -> Result<()> {
        if self.dirty && !self.entries.is_empty() {
            let tx = db.unchecked_transaction()?;
            tx.execute("INSERT INTO ft_jobs(id,body) VALUES(?,?) ON CONFLICT(id) DO UPDATE SET body=excluded.body",params![self.id,serde_json::to_vec(self)?])?;
            tx.execute("DELETE FROM ft_result WHERE job=?", [&self.id])?;
            tx.commit()?;
            self.dirty = false;
        }
        Ok(())
    }
}
#[derive(Debug, Clone)]
pub enum Action {
    Send(String, Vec<Entry>, Option<String>),
    Accept(String, PathBuf),
    Reject(String),
    Cancel(String),
    Retry(String),
    Inspect(String, usize),
    Clear,
}
#[derive(Debug, Clone, Default, PartialEq)]
pub struct Row {
    pub id: String,
    pub peer: String,
    pub out: bool,
    pub state: String,
    pub name: String,
    pub count: usize,
    pub done: usize,
    pub total: u64,
    pub bytes: u64,
    pub speed: u64,
    pub retries: u32,
    pub manual_resumes: u32,
    pub issue: Option<String>,
    pub folder: Option<PathBuf>,
}
#[derive(Debug, Clone, PartialEq, Default)]
pub struct View {
    pub rows: Vec<Row>,
    pub details: Vec<(String, String, Option<u64>)>,
    pub error: String,
    pub caps: HashMap<String, bool>,
}
pub(super) struct Files {
    resume_peers: HashSet<String>,
    jobs: HashMap<String, Job>,
    caps: HashMap<String, bool>,
    revision: String,
    inspect: (String, usize),
    pub(super) error: String,
    workers: HashMap<String, tokio::task::JoinHandle<()>>,
}
impl Files {
    pub fn load(db: &Connection) -> Result<Self> {
        db.execute_batch(
            "CREATE TABLE IF NOT EXISTS ft_jobs(id TEXT PRIMARY KEY,body BLOB);
            CREATE TABLE IF NOT EXISTS ft_result(job TEXT,idx INTEGER,body BLOB,PRIMARY KEY(job,idx));
            CREATE TABLE IF NOT EXISTS ft_partial(path TEXT PRIMARY KEY);",
        )?;
        for row in db
            .prepare("SELECT path FROM ft_partial")?
            .query_map([], |r| r.get::<_, String>(0))?
        {
            disk::cleanup(Path::new(&row?));
        }
        db.execute("DELETE FROM ft_partial", [])?;
        let mut jobs = HashMap::new();
        let mut q = db.prepare("SELECT body FROM ft_jobs ORDER BY rowid DESC LIMIT 256")?;
        for x in q.query_map([], |r| r.get::<_, Vec<u8>>(0))? {
            let mut job: Job = serde_json::from_slice(&x?)?;
            for row in db
                .prepare("SELECT idx,body FROM ft_result WHERE job=?")?
                .query_map([&job.id], |r| {
                    Ok((r.get::<_, usize>(0)?, r.get::<_, Vec<u8>>(1)?))
                })?
            {
                let (i, body) = row?;
                job.entries[i] = serde_json::from_slice(&body)?;
            }
            if !terminal(&job.state) {
                job.set("interrupted")
            }
            jobs.insert(job.id.clone(), job);
        }
        Ok(Self {
            jobs,
            resume_peers: HashSet::new(),
            caps: HashMap::new(),
            revision: random(16),
            inspect: Default::default(),
            error: String::new(),
            workers: HashMap::new(),
        })
    }
    fn insert(&mut self, db: &Connection, mut j: Job) -> Result<()> {
        ensure!(
            !self.jobs.contains_key(&j.id)
                && self.jobs.values().filter(|x| !terminal(&x.state)).count() < 64,
            "任务数量已达上限"
        );
        if let Some(previous) = j.summary.as_ref().and_then(|s| s["retryOf"].as_str()) {
            j.retries = self
                .jobs
                .get(previous)
                .filter(|old| old.peer == j.peer && old.out == j.out)
                .map_or(1, |old| old.retries.saturating_add(1));
        }
        if self.jobs.len() >= 256 {
            let oldest = self
                .jobs
                .values()
                .filter(|x| terminal(&x.state) && !x.entries.iter().any(|e| e.receipt))
                .min_by_key(|x| x.expires)
                .context("任务已满")?
                .id
                .clone();
            db.execute("DELETE FROM ft_result WHERE job=?", [&oldest])?;
            db.execute("DELETE FROM ft_jobs WHERE id=?", [&oldest])?;
            self.jobs.remove(&oldest);
        }
        j.save(db)?;
        self.jobs.insert(j.id.clone(), j);
        self.revision = random(16);
        Ok(())
    }
    pub fn view(&self) -> View {
        let mut jobs = self
            .jobs
            .values()
            .filter(|j| !j.entries.is_empty())
            .collect::<Vec<_>>();
        jobs.sort_by_key(|j| (terminal(&j.state), std::cmp::Reverse(j.expires), &j.id));
        let rows = jobs
            .into_iter()
            .map(|j| Row {
                id: j.id.clone(),
                peer: j.peer.clone(),
                out: j.out,
                state: j.state.clone(),
                name: j.entries[0].item.path.clone(),
                done: j.entries.iter().filter(|e| e.state == "saved").count(),
                count: j.entries.len(),
                bytes: j.bytes(),
                total: j.total(),
                speed: j.rate.2,
                retries: j.retries,
                manual_resumes: j.manual_resumes,
                issue: if matches!(
                    j.state.as_str(),
                    "accepted" | "partial" | "transferring" | "failed"
                ) {
                    j.entries
                        .iter()
                        .find_map(|e| {
                            e.issue
                                .as_ref()
                                .map(|reason| format!("{} · {reason}", e.item.path))
                        })
                        .or_else(|| {
                            (j.state == "failed")
                                .then(|| "传输未完成，请检查设备连接和文件权限".into())
                        })
                } else {
                    None
                },
                folder: j.folder.clone(),
            })
            .collect();
        let details = self
            .jobs
            .get(&self.inspect.0)
            .map(|j| {
                j.entries
                    .iter()
                    .skip(self.inspect.1 * 20)
                    .take(20)
                    .map(|e| (e.item.path.clone(), e.state.clone(), e.item.size))
                    .collect()
            })
            .unwrap_or_default();
        View {
            rows,
            details,
            caps: self.caps.clone(),
            error: self.error.clone(),
        }
    }
    pub fn tick(&mut self, db: &Connection, stop: Option<&str>) -> Result<()> {
        let time = now();
        for j in self.jobs.values_mut() {
            if stop.is_some_and(|p| p.is_empty() || p == j.peer) {
                if let Some(operation) = j.abort.take() {
                    operation.abort()
                }
                j.set("cancelled")
            }
            if !terminal(&j.state) {
                if matches!(j.state.as_str(), "pending" | "staging") {
                    if time >= j.expires {
                        j.set("expired")
                    }
                } else {
                    let delivered = j.entries.iter().any(|e| e.state == "delivered")
                        && !j.entries.iter().any(|e| e.state == "transferring");
                    if time.saturating_sub(j.activity)
                        > if delivered || j.resumable {
                            86400000
                        } else {
                            60000
                        }
                    {
                        if let Some(e) = j.entries.iter_mut().find(|e| e.state != "saved") {
                            e.issue = Some("等待传输或回执超时".into());
                        }
                        j.set("failed")
                    }
                    let elapsed = time.saturating_sub(j.rate.0);
                    if elapsed >= 500 {
                        let n = j.bytes();
                        j.rate = (
                            time,
                            n,
                            n.saturating_sub(j.rate.1).saturating_mul(1000) / elapsed,
                        )
                    }
                }
            }
            if j.dirty && !j.batch() {
                self.revision = random(16)
            }
            j.save(db)?;
        }
        self.jobs
            .retain(|_, j| !j.entries.is_empty() || !terminal(&j.state));
        Ok(())
    }
}

impl Node {
    pub(super) fn file_tick(&mut self, stop: Option<&str>) {
        if self.files.tick(&self.db, stop).is_err() {
            self.files.error = "无法保存传输进度".into()
        }
    }
    pub(super) fn file_action(&mut self, action: Action, state: Shared) -> Result<()> {
        self.files.error.clear();
        match action {
            Action::Inspect(id, page) => self.files.inspect = (id, page),
            Action::Clear => {}
            Action::Send(peer, entries, retry) => {
                self.peer(&peer)?;
                let id = random(16);
                let summary = disk::validate(&entries, &id, retry.as_deref())
                    .context("请检查所选文件是否重名或超过清单限制")?;
                let single = !self.files.resume_peers.contains(&peer)
                    && entries.len() == 1
                    && (retry.is_none()
                        || retry
                            .as_ref()
                            .and_then(|id| self.files.jobs.get(id))
                            .is_some_and(|j| !j.batch()))
                    && entries[0].item.kind == "file"
                    && entries[0].item.size.is_some_and(|n| n <= LIMIT_FILE);
                let mut job = Job::new(
                    id,
                    peer.clone(),
                    true,
                    false,
                    (!single).then_some(summary),
                    entries,
                );
                if single {
                    if let Some(old) = retry.as_ref().and_then(|id| self.files.jobs.get(id)) {
                        job.retries = old.retries.saturating_add(1);
                    }
                    job.file = Some(disk::source(&job.entries[0])?)
                } else {
                    match self.files.caps.get(&peer) {
                        Some(true) => {}
                        Some(false) => bail!("对方仅支持单文件，请升级 Clip"),
                        None => bail!("等待对方连接并确认批量传输能力"),
                    }
                    for i in 0..job.entries.len().div_ceil(128) {
                        ensure!(
                            job.page(i, false, "")?.to_string().len() <= CHUNK,
                            "清单页过大，请分批发送"
                        )
                    }
                }
                self.files.insert(&self.db, job)?;
            }
            Action::Retry(id) => {
                let j = self.files.jobs.get(&id).context("任务不存在")?;
                ensure!(j.out && terminal(&j.state));
                let entries = disk::retry(j.entries.clone())?;
                let _ = self
                    .notify
                    .try_send(Command::FileRetry(j.peer.clone(), id, entries));
            }
            Action::Accept(id, dir) => {
                let j = self.files.jobs.get(&id).context("任务不存在")?;
                ensure!(
                    !j.out && j.state == "pending" && j.expires > now(),
                    "邀请已失效"
                );
                let reuse = j
                    .summary
                    .as_ref()
                    .and_then(|s| s["retryOf"].as_str())
                    .and_then(|old| self.files.jobs.get(old))
                    .filter(|old| {
                        old.peer == j.peer && !old.out && old.folder.as_ref() == Some(&dir)
                    })
                    .map(|old| {
                        old.entries
                            .iter()
                            .filter(|e| e.item.kind == "directory" && e.state == "saved")
                            .filter_map(|e| Some((e.item.path.clone(), e.local.clone()?)))
                            .collect()
                    })
                    .unwrap_or_default();
                let j = self.files.jobs.get_mut(&id).unwrap();
                disk::prepare(j, &dir, &reuse).context("请检查保存目录、写入权限和剩余空间")?;
                j.resumable = j.batch() && self.files.resume_peers.contains(&j.peer);
                j.set("accepted");
                if j.remote {
                    j.abort = Some(peer::receive(state, id.clone()));
                } else if j.batch() {
                    j.aggregate()
                }
                j.save(&self.db)?;
            }
            Action::Reject(ref id) | Action::Cancel(ref id) => {
                let j = self.files.jobs.get_mut(id).context("任务不存在")?;
                let reject = matches!(action, Action::Reject(_));
                ensure!(!reject || (!j.out && j.state == "pending"));
                if j.remote && !terminal(&j.state) {
                    peer::decide(state, id.clone(), if reject { "reject" } else { "cancel" })
                }
                j.set(if reject { "rejected" } else { "cancelled" });
                j.save(&self.db)?;
            }
        }
        self.files.revision = random(16);
        Ok(())
    }
}
