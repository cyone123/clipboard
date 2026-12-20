mod engine;
mod http;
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
            Self::Pause(s) => write!(f, "服务限流，请在 {} 分钟后重试", (s + 59) / 60),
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
}
impl View {
    fn load(store: &Store) -> Result<Self> {
        store.db.execute_batch(include_str!("schema.sql"))?;
        let mut v=store.db.query_row("SELECT endpoint,directory,user,automatic,coalesce(datetime(nullif(last,0),'unixepoch','localtime'),'尚未同步') FROM dav_config LEFT JOIN dav_library USING(account)",[],|r|Ok(Self{
            endpoint:r.get(0)?,directory:r.get(1)?,user:r.get(2)?,automatic:r.get(3)?,last:r.get(4)?,..Self::default()
        })).optional()?.unwrap_or_else(||Self{endpoint:"https://dav.jianguoyun.com/dav/".into(),directory:"clipboard/v1/".into(),..Self::default()});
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
        let (_, account, pass) = self.credentials(&store.db)?;
        let secret = protect(pass.as_bytes(), true)?;
        let tx = store.db.unchecked_transaction()?;
        tx.execute("INSERT OR REPLACE INTO dav_config VALUES(1,?,?,?,?,?,coalesce((SELECT automatic FROM dav_config WHERE account=?5),0),0)",
            params![self.endpoint.trim(),self.directory,self.user.trim(),secret,account])?;
        store.set("lan_enabled", false)?;
        store.set("dav_enabled", true)?;
        tx.commit()?;
        Ok(())
    }
}

#[derive(Debug)]
pub enum Action {
    Save(Form),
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
    job: Option<(Sender<()>, std::thread::JoinHandle<()>)>,
}
impl Service {
    pub fn new(store: &Store) -> Self {
        Self {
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
        let probe = match action {
            Action::Progress(s) => {
                self.view.status = s;
                return Ok(());
            }
            Action::Finished(status) => {
                self.stop();
                self.view = View::load(store)?;
                self.view.status = status;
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
            Action::Save(form) => {
                form.save(store)?;
                self.view = View::load(store)?;
                self.view.status = "已保存 · 点击立即同步".into();
                if !self.view.automatic {
                    return Ok(());
                }
                None
            }
            Action::Automatic(enabled) => {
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
                                r=run(&path,probe,|s|report(Action::Progress(s)))=>r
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

async fn run(path: &Path, probe: Option<Form>, progress: impl Fn(String)) -> Result<String> {
    let db = Connection::open(path)?;
    db.busy_timeout(Duration::from_secs(3))?;
    let testing = probe.is_some();
    let form = match probe {
        Some(f) => f,
        None => db.query_row("SELECT endpoint,directory,user FROM dav_config", [], |r| {
            Ok(Form {
                endpoint: r.get(0)?,
                directory: r.get(1)?,
                user: r.get(2)?,
                password: String::new(),
            })
        })?,
    };
    let (root, _, password) = form.credentials(&db)?;
    let dav = Dav::new(&db, root, form.user.trim().into(), password)?;
    if testing {
        dav.probe().await?;
        return Ok("连接测试通过 · 未交换历史".into());
    }
    let writer = engine::init(&db)?;
    let result = dav.sync(&writer, progress).await;
    let blocked = result.as_ref().is_err_and(|e| {
        !matches!(
            e.downcast_ref::<Failure>(),
            Some(Failure::Pause(_) | Failure::Http(500..=599))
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
