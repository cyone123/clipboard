mod engine;
mod http;
mod migration;
use self::http::Dav;
use crate::{
    Command, Store,
    lan::{protect, protocol::*, replica},
};
use anyhow::{Context, Result, anyhow, bail, ensure};
use async_channel::Sender;
use rusqlite::{Connection, OptionalExtension, params};
use serde_json::Value;
use std::{
    path::Path,
    time::{Duration, SystemTime, UNIX_EPOCH},
};

fn now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs() as i64
}
fn blob(hash: &str) -> String {
    format!("blobs/{}/{hash}", &hash[..2])
}

#[derive(Debug)]
enum Failure {
    Http(u16),
    Pause(i64),
    Server(u16, i64),
    Budget(i64),
    Version,
    Unsupported,
    Conflict,
    Migration,
    Library,
    Broken,
    Config,
    Password,
}
impl std::fmt::Display for Failure {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Config => write!(f, "请检查 HTTPS 地址、同步目录和用户名"),
            Self::Password => write!(f, "请填写应用密码，修改账号或目录后需重新输入"),
            Self::Http(401 | 403) => write!(f, "账号、应用密码或目录权限无效，请检查后重试"),
            Self::Http(n) => write!(f, "WebDAV 返回 HTTP {n}，请检查服务地址和权限"),
            Self::Budget(s) => write!(f, "本机请求预算不足，{} 分钟后重试", (s + 59) / 60),
            Self::Version => write!(f, "协议版本不匹配，请切换目录或升级其他设备"),
            Self::Unsupported => write!(f, "服务未提供可靠的禁止覆盖功能，已暂停写入"),
            Self::Migration => write!(f, "旧库已变化或迁移条件不满足，请重新检查 v1"),
            Self::Conflict => write!(f, "远端内容冲突，已暂停以保护现有数据"),
            Self::Pause(s) => write!(f, "服务冷却中，{} 分钟后重试", (s + 59) / 60),
            Self::Server(code, s) => write!(
                f,
                "{}（HTTP {code}），{} 分钟后重试",
                if *code == 429 {
                    "服务限流"
                } else {
                    "服务暂不可用"
                },
                (s + 59) / 60
            ),
            Self::Library => write!(f, "同步库标识已变化或丢失，请恢复原库或改用新目录"),
            Self::Broken => write!(f, "部分设备日志缺失或损坏，已保留进度，可重试"),
        }
    }
}
impl std::error::Error for Failure {}
fn message(e: &anyhow::Error) -> String {
    if let Some(f) = e.downcast_ref::<Failure>() {
        f.to_string()
    } else if e.is::<reqwest::Error>() {
        "连接失败，请检查网络、地址和 HTTPS 证书".into()
    } else if e.is::<rusqlite::Error>() {
        "无法访问本机历史数据库".into()
    } else {
        "同步库或内容校验失败，请检查远端目录后重试".into()
    }
}

#[derive(Default, Clone)]
pub struct View {
    pub endpoint: String,
    pub directory: String,
    pub user: String,
    pub enabled: bool,
    pub automatic: bool,
    pub busy: bool,
    pub status: String,
    pub last: String,
    pub version: u8,
    pub prepared: Option<usize>,
    pub target: Option<String>,
    pub usage: String,
}
impl View {
    fn load(store: &Store) -> Result<Self> {
        store.db.execute_batch(include_str!("schema.sql"))?;
        let db = &store.db;
        let mut v=db.query_row("SELECT endpoint,directory,user,automatic,coalesce(datetime(nullif(last,0),'unixepoch','localtime'),'尚未同步'),coalesce(version,1),missing,target
            FROM dav_config c LEFT JOIN dav_library USING(account) LEFT JOIN dav_profile USING(account)
            LEFT JOIN dav_migration ON source=c.account",[],|r|Ok(Self{
            endpoint:r.get(0)?,directory:r.get(1)?,user:r.get(2)?,automatic:r.get(3)?,last:r.get(4)?,version:r.get(5)?,prepared:r.get(6)?,target:r.get(7)?,..Self::default()
        })).optional()?.unwrap_or_else(||Self{endpoint:"https://dav.jianguoyun.com/dav/".into(),directory:"clipboard/v2/".into(),version:2,..Self::default()});
        if !v.user.is_empty() {
            let root = http::root(&v.endpoint, &v.directory)?;
            let quota = http::quota_key(&root, &v.user);
            if root.host_str() == Some("dav.jianguoyun.com") {
                let used:i64=db.query_row("SELECT count FROM dav_gate WHERE account=? AND unixepoch()-start BETWEEN 0 AND 1799",[quota],|r|r.get(0)).optional()?.unwrap_or(0);
                v.usage = format!("本机预算 {used}/240 · 30 分钟");
            }
            if v.version == 2
                && db.query_row(
                    "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='dav_log')",
                    [],
                    |r| r.get::<_, bool>(0),
                )?
            {
                let pending:i64=db.query_row("SELECT (SELECT count(*) FROM r_pending)+(SELECT count(*) FROM dav_log WHERE position>coalesce((SELECT position FROM dav2_out JOIN dav_library USING(repo) JOIN dav_config USING(account) JOIN r_identity ON id=writer),0))",[],|r|r.get(0))?;
                if !v.usage.is_empty() {
                    v.usage.push_str(" · ");
                }
                v.usage.push_str(&format!("待发布 {pending} 条"));
            }
        }
        v.enabled = store.enabled("dav_enabled")?;
        v.status = if v.enabled {
            "WebDAV 已开启"
        } else {
            "WebDAV 已关闭"
        }
        .into();
        Ok(v)
    }
}
pub struct Form {
    pub version: u8,
    pub endpoint: String,
    pub directory: String,
    pub user: String,
    pub password: String,
}
impl std::fmt::Debug for Form {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("WebDAV 配置")
    }
}
impl Form {
    fn credentials(&self, db: &Connection) -> Result<(reqwest::Url, String, String)> {
        let root = http::root(&self.endpoint, &self.directory).map_err(|_| Failure::Config)?;
        let user = self.user.trim();
        if user.is_empty() || user.contains(':') {
            return Err(Failure::Config.into());
        }
        let account = hash(format!("{root}\n{user}"));
        let pass = if self.password.is_empty() {
            let secret: Vec<u8> = db
                .query_row(
                    "SELECT secret FROM dav_config WHERE account=?",
                    [&account],
                    |r| r.get(0),
                )
                .map_err(|_| Failure::Password)?;
            String::from_utf8(protect(&secret, false).map_err(|_| Failure::Password)?)?
        } else {
            self.password.clone()
        };
        Ok((root, account, pass))
    }
    fn save(&self, store: &Store) -> Result<()> {
        self.persist(&store.db)
    }
    fn persist(&self, db: &Connection) -> Result<()> {
        let (_, account, pass) = self.credentials(db)?;
        let secret = protect(pass.as_bytes(), true)?;
        let tx = db.unchecked_transaction()?;
        let previous:Option<u8>=tx.query_row("SELECT coalesce(version,1) FROM dav_library LEFT JOIN dav_profile USING(account) WHERE account=?1",[&account],|r|r.get(0)).optional()?;
        if previous.is_some_and(|v| v != self.version) {
            return Err(Failure::Version.into());
        }
        let quota = http::quota_key(
            &http::root(&self.endpoint, &self.directory)?,
            self.user.trim(),
        );
        tx.execute(
            "INSERT OR REPLACE INTO dav_profile VALUES(?,?,?)",
            params![account, self.version, quota],
        )?;
        tx.execute("INSERT OR REPLACE INTO dav_config VALUES(1,?,?,?,?,?,coalesce((SELECT automatic FROM dav_config WHERE account=?5),0),0)",
            params![self.endpoint.trim(),self.directory,self.user.trim(),secret,account])?;
        tx.execute(
            "INSERT OR REPLACE INTO preferences VALUES('lan_enabled',0),('dav_enabled',1)",
            [],
        )?;
        tx.commit()?;
        Ok(())
    }
}

#[derive(Debug)]
pub enum Action {
    Save(Form),
    Prepare,
    Migrate(String),
    Probe(Form),
    Sync,
    Cancel,
    Disable,
    Automatic(bool),
    Tick,
    Progress(String),
    Finished(String),
}
pub struct Service {
    pub view: View,
    idle_ticks: u8,
    job: Option<(Sender<()>, std::thread::JoinHandle<()>)>,
}
impl Service {
    pub fn new(store: &Store) -> Self {
        Self {
            idle_ticks: 0,
            view: View::load(store).unwrap_or_default(),
            job: None,
        }
    }
    pub fn stop(&mut self) {
        if let Some((cancel, thread)) = self.job.take() {
            let _ = cancel.try_send(());
            let _ = thread.join();
        }
    }
    pub fn act(&mut self, action: Action, store: &Store, path: &Path, tx: Sender<Command>) {
        if let Err(e) = self.handle(action, store, path, tx) {
            self.view.status = message(&e)
        }
    }
    fn handle(
        &mut self,
        action: Action,
        store: &Store,
        path: &Path,
        tx: Sender<Command>,
    ) -> Result<()> {
        let mut migration = None;
        let probe = match action {
            Action::Progress(s) => {
                self.view.status = s;
                return Ok(());
            }
            Action::Finished(status) => {
                self.stop();
                self.view = View::load(store)?;
                self.view.status = status;
                if self.view.enabled && self.view.version == 2 && self.view.automatic {
                    self.idle_ticks = 2;
                }
                return Ok(());
            }
            Action::Cancel => {
                if let Some((cancel, _)) = &mut self.job {
                    let _ = cancel.try_send(());
                }
                return Ok(());
            }
            _ if self.job.is_some() => return Ok(()),
            Action::Disable => {
                store.set("dav_enabled", false)?;
                self.view = View::load(store)?;
                return Ok(());
            }
            Action::Prepare | Action::Migrate(_) => {
                if !self.view.enabled || self.view.version != 1 {
                    return Err(Failure::Migration.into());
                }
                migration = Some(if let Action::Migrate(directory) = action {
                    Some(directory)
                } else {
                    None
                });
                store.db.execute("UPDATE dav_config SET automatic=0", [])?;
                self.view.automatic = false;
                None
            }
            Action::Save(form) => {
                if self.view.enabled && self.view.version != form.version {
                    return Err(Failure::Migration.into());
                }
                form.save(store)?;
                self.view = View::load(store)?;
                self.view.status = "已保存 · 点击立即同步".into();
                if !self.view.automatic {
                    return Ok(());
                }
                None
            }
            Action::Automatic(enabled) => {
                self.idle_ticks = 0;
                store
                    .db
                    .execute("UPDATE dav_config SET automatic=?", [enabled])?;
                self.view.automatic = enabled;
                if !enabled {
                    return Ok(());
                }
                None
            }
            Action::Tick => {
                if self.view.enabled && self.view.automatic && self.view.version==2 && self.idle_ticks>0 &&
                    store.db.query_row("SELECT NOT EXISTS(SELECT 1 FROM r_pending) AND NOT EXISTS(SELECT 1 FROM r_missing) AND NOT EXISTS(
                        SELECT 1 FROM dav_log WHERE position>coalesce((SELECT position FROM dav2_out JOIN dav_library USING(repo) JOIN dav_config USING(account) JOIN r_identity ON id=writer),0))",[],|r|r.get::<_,bool>(0)).unwrap_or(false){
                    self.idle_ticks-=1;
                    return Ok(())
                }
                if !self.view.enabled
                    || !self.view.automatic
                    || store
                        .db
                        .query_row("SELECT blocked FROM dav_config", [], |r| {
                            r.get::<_, bool>(0)
                        })?
                {
                    return Ok(());
                }
                None
            }
            Action::Probe(form) => Some(form),
            Action::Sync => None,
        };
        if probe.is_none() && !self.view.enabled {
            return Ok(());
        }
        let path = path.to_owned();
        let (cancel, rx) = async_channel::bounded(1);
        let thread = std::thread::Builder::new()
            .name("clip-webdav".into())
            .spawn(move || {
                let report = |a| {
                    let _ = tx.try_send(Command::Dav(Box::new(a)));
                };
                let result = tokio::runtime::Builder::new_current_thread()
                    .enable_all()
                    .build()
                    .map_err(anyhow::Error::from)
                    .and_then(|rt| {
                        rt.block_on(async {
                            tokio::select! {
                                _=rx.recv()=>Ok("已取消 · 已完成的进度已保留".into()),
                                r=run(&path,probe,migration,|s|report(Action::Progress(s)))=>r
                            }
                        })
                    });
                let _ = tx.try_send(Command::Synced);
                report(Action::Finished(result.unwrap_or_else(|e| message(&e))));
            })?;
        self.job = Some((cancel, thread));
        self.view.busy = true;
        self.view.status = "正在连接 WebDAV".into();
        Ok(())
    }
}

async fn run(
    path: &Path,
    probe: Option<Form>,
    migration: Option<Option<String>>,
    progress: impl Fn(String),
) -> Result<String> {
    let db = Connection::open(path)?;
    db.busy_timeout(Duration::from_secs(3))?;
    let testing = probe.is_some();
    let form = match probe {
        Some(f) => f,
        None => db.query_row("SELECT endpoint,directory,user,coalesce(version,1) FROM dav_config LEFT JOIN dav_profile USING(account)", [], |r| {
            Ok(Form {
                version:r.get(3)?,
                endpoint: r.get(0)?,
                directory: r.get(1)?,
                user: r.get(2)?,
                password: String::new(),
            })
        })?,
    };
    let (root, _, password) = form.credentials(&db)?;
    let mut dav = Dav::new(&db, root, form.user.trim().into(), password)?;
    dav.version = form.version;
    if !testing && migration.is_none() && dav.version == 1 {
        db.execute(
            "UPDATE dav_migration SET snapshot=NULL,missing=NULL WHERE source=?",
            [&dav.account],
        )?;
    }
    if testing {
        dav.probe().await?;
        if dav.version == 2 {
            return Ok(if dav.capability().await? {
                "v2 测试通过 · 支持直接上传"
            } else {
                "v2 测试通过 · 使用安全移动模式"
            }
            .into());
        }
        return Ok("连接测试通过 · 未交换历史".into());
    }
    let writer = engine::init(&db)?;
    if let Some(target) = migration {
        return migration::run(&dav, &form, &writer, target, progress).await;
    }
    let result = dav.sync(&writer, progress).await;
    let blocked = result.as_ref().is_err_and(|e| {
        !matches!(
            e.downcast_ref::<Failure>(),
            Some(
                Failure::Server(_, _)
                    | Failure::Pause(_)
                    | Failure::Budget(_)
                    | Failure::Http(500..=599)
            )
        ) && !e.is::<reqwest::Error>()
    });
    db.execute("UPDATE dav_config SET blocked=?", [blocked])?;
    let n = result?;
    Ok(if n == 0 {
        "同步完成 · 历史已交换".into()
    } else {
        format!("历史已交换 · {n} 份正文待重试")
    })
}
