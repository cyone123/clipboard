mod client;
pub mod files;
pub(crate) mod protocol;
pub(crate) mod replica;
pub(crate) use transport::{Identity, protect};
mod transport;

use crate::Command;
use anyhow::{Context, Result, anyhow, bail, ensure};
use async_channel::{Receiver, Sender};
use protocol::*;
use rusqlite::{Connection, OptionalExtension, params};
use serde_json::{Value, json};
use std::{
    cell::RefCell,
    collections::HashMap,
    net::{IpAddr, SocketAddr},
    path::Path,
    rc::Rc,
    time::{Duration, Instant},
};
use transport::Client;
type Shared = Rc<RefCell<Node>>;

#[derive(Debug, Clone)]
pub enum Action {
    File(files::Action),
    Enable(u16),
    Disable,
    Allow,
    Connect(String),
    Confirm(String),
    Cancel,
    Revoke(String),
    Receive(bool),
    Retry,
}
#[derive(Clone, Debug, Default, PartialEq)]
pub struct View {
    pub files: files::View,
    pub enabled: bool,
    pub receive: bool,
    pub status: String,
    pub addresses: String,
    pub pairing: Option<(String, String, bool)>,
    pub remaining: u64,
    pub peers: Vec<(String, String, bool)>,
    pub found: Vec<String>,
    pub missing: usize,
}
#[derive(Default)]
pub struct Service {
    task: Option<(Sender<Action>, std::thread::JoinHandle<()>)>,
}
impl Service {
    pub fn running(&self) -> bool {
        self.task
            .as_ref()
            .is_some_and(|(_, thread)| !thread.is_finished())
    }
    pub fn act(&mut self, cmd: Action, path: &Path, tx: Sender<Command>) -> Result<()> {
        match cmd {
            Action::Enable(port) => {
                ensure!(port >= 1024);
                self.stop();
                let (send, rx) = async_channel::unbounded();
                let path = path.to_owned();
                let thread =
                    std::thread::Builder::new()
                        .name("clip-lan".into())
                        .spawn(move || {
                            let result = tokio::runtime::Builder::new_current_thread()
                                .enable_all()
                                .build()
                                .map_err(anyhow::Error::from)
                                .and_then(|rt| {
                                    tokio::task::LocalSet::new()
                                        .block_on(&rt, run(&path, port, tx.clone(), rx))
                                });
                            if result.is_err() {
                                let _ = tx.try_send(Command::LanView(Box::new(View {
                                    status: "启动失败，请检查端口是否被占用及数据库权限".into(),
                                    ..Default::default()
                                })));
                            }
                        })?;
                self.task = Some((send, thread));
            }
            Action::Disable => self.stop(),
            _ => {
                if let Some((send, _)) = &self.task {
                    send.try_send(cmd).map_err(|_| anyhow!("stopped"))?
                }
            }
        }
        Ok(())
    }
    pub fn stop(&mut self) {
        if let Some((send, task)) = self.task.take() {
            drop(send);
            let _ = task.join();
        }
    }
}

struct Pair {
    peer: Hello,
    addr: Option<SocketAddr>,
    session: String,
    context: String,
    nonce: String,
    commit: Option<String>,
    code: Option<String>,
    ours: bool,
    theirs: bool,
    outgoing: bool,
}
struct Live {
    value: Value,
    expires: Instant,
    written: bool,
}
struct Node {
    clients: RefCell<HashMap<String, Client>>,
    files: files::Files,
    db: Connection,
    id: Rc<Identity>,
    notify: Sender<Command>,
    status: String,
    window: Option<Instant>,
    failures: u8,
    pair: Option<Pair>,
    attempt: Option<tokio::task::JoinHandle<()>>,
    challenges: HashMap<String, (String, Instant)>,
    contacts: HashMap<String, Instant>,
    receive: bool,
    live: Option<Live>,
    seen: HashMap<String, Instant>,
    counter: u64,
    found: HashMap<String, (String, SocketAddr)>,
    addresses: String,
}
impl Node {
    fn new(db: Connection, port: u16, notify: Sender<Command>) -> Result<Self> {
        let tx = db.unchecked_transaction()?;
        tx.execute_batch(include_str!("schema.sql"))?;
        let id = Rc::new(Identity::load(&tx, port)?);
        let receive = tx
            .query_row(
                "SELECT enabled FROM preferences WHERE name='lan_receive'",
                [],
                |r| r.get(0),
            )
            .optional()?
            .unwrap_or(false);
        tx.commit()?;
        replica::merge(&db, &id.hello.device_id, &[])?;
        Ok(Self {
            clients: RefCell::default(),
            files: files::Files::load(&db)?,
            db,
            id,
            notify,
            status: "LAN 已开启".into(),
            window: None,
            failures: 0,
            pair: None,
            attempt: None,
            challenges: HashMap::new(),
            contacts: HashMap::new(),
            receive,
            live: None,
            seen: HashMap::new(),
            counter: 0,
            found: HashMap::new(),
            addresses: String::new(),
        })
    }
    fn client(&self, peer: &Hello, addr: SocketAddr) -> Result<Client> {
        let mut clients = self.clients.borrow_mut();
        if let Some(client) = clients.get(&peer.device_id)
            && client.addr == addr
            && client.pinned(peer)
        {
            return Ok(client.clone());
        }
        let client = Client::new(addr, Some(peer.public_key.clone()))?;
        clients.insert(peer.device_id.clone(), client.clone());
        Ok(client)
    }

    fn peer(&self, id: &str) -> Result<Hello> {
        let s: String = self
            .db
            .query_row("SELECT hello FROM r_peers WHERE id=?", [id], |r| r.get(0))?;
        Ok(serde_json::from_str(&s)?)
    }
    fn peers(&self) -> Result<Vec<(Hello, Option<SocketAddr>)>> {
        let mut result = vec![];
        let mut q = self
            .db
            .prepare("SELECT hello,address FROM r_peers ORDER BY id")?;
        let mut rows = q.query([])?;
        while let Some(r) = rows.next()? {
            result.push((
                serde_json::from_str(&r.get::<_, String>(0)?)?,
                r.get::<_, Option<String>>(1)?
                    .map(|s| s.parse())
                    .transpose()?,
            ));
        }
        Ok(result)
    }
    fn save_pair(&mut self) -> Result<()> {
        let p = self.pair.as_ref().context("pair")?;
        if p.ours && p.theirs {
            ensure!(self.peers()?.len() < 16 || self.peer(&p.peer.device_id).is_ok());
            self.db.execute(
                "INSERT OR REPLACE INTO r_peers VALUES(?,?,?)",
                params![
                    p.peer.device_id,
                    serde_json::to_string(&p.peer)?,
                    p.addr.map(|a| a.to_string())
                ],
            )?;
            self.status = "配对成功，正在同步历史".into();
        }
        Ok(())
    }
    fn cancel(&mut self) {
        if let Some(t) = self.attempt.take() {
            t.abort()
        }
        self.window = None;
        self.pair = None;
    }
    fn active(&self) -> bool {
        self.failures < 5 && self.window.is_some_and(|t| Instant::now() < t)
    }
    fn allow(&mut self) {
        self.cancel();
        self.window = Some(Instant::now() + Duration::from_secs(120));
        self.failures = 0;
    }
    fn pairing(&mut self, ip: IpAddr, action: &str, v: Value) -> Result<Value> {
        if action == "pair-start" {
            ensure!(self.pair.is_none() && self.attempt.is_none());
            let peer = Hello::read(v)?;
            ensure!(peer.device_id != self.id.hello.device_id);
            let session = random(16);
            let ctx = context(&session, &self.id.hello, &peer);
            let addr = (peer.listen_port != 0).then(|| SocketAddr::new(ip, peer.listen_port));
            self.pair = Some(Pair {
                peer,
                addr,
                session: session.clone(),
                context: ctx,
                nonce: random(32),
                commit: None,
                code: None,
                ours: false,
                theirs: false,
                outgoing: false,
            });
            return Ok(json!({"sessionId":session,"server":self.id.hello}));
        }
        let p = self.pair.as_mut().context("pair")?;
        ensure!(!p.outgoing && v["nonce"] == p.session);
        let body = p.peer.verify(&self.id.hello.device_id, action, &v)?;
        ensure!(body["sessionId"] == p.session);
        let val = field(&body, "value")?;
        match action {
            "pair-commit" => {
                ensure!(p.commit.is_none() && valid(val, 64));
                p.commit = Some(val.into());
                Ok(json!({"commitment":commit(&p.context,&p.nonce)}))
            }
            "pair-reveal" => {
                ensure!(
                    p.code.is_none()
                        && valid(val, 64)
                        && p.commit.as_deref() == Some(&commit(&p.context, val))
                );
                p.code = Some(code(&p.context, &p.nonce, val));
                Ok(json!({"nonce":p.nonce}))
            }
            "pair-confirm" | "pair-status" => {
                if action == "pair-confirm" {
                    ensure!(p.code.as_deref() == Some(val));
                    p.theirs = true;
                }
                let complete = p.ours && p.theirs;
                if complete && action == "pair-confirm" {
                    self.save_pair()?
                }
                Ok(json!({"complete":complete}))
            }
            _ => bail!("action"),
        }
    }

    fn merge(&mut self, changes: &[Value]) -> Result<()> {
        let (local, changed) = replica::merge(&self.db, &self.id.hello.device_id, changes)?;
        if changed {
            let _ = self.notify.try_send(Command::Synced);
        }
        if let Some(asset) = local {
            self.counter = self.counter.max(asset.logical_counter) + 1;
            self.accept(json!({"messageId":random(16),"originDeviceId":self.id.hello.device_id,"logicalCounter":self.counter,"asset":asset,"remainingMs":15000}))?;
        }
        self.write_live()
    }
    fn accept(&mut self, v: Value) -> Result<()> {
        let message = field(&v, "messageId")?;
        let origin = field(&v, "originDeviceId")?;
        let counter = number(&v, "logicalCounter")?;
        let ms = number(&v, "remainingMs")?;
        ensure!(
            valid(message, 32)
                && valid(origin, 32)
                && counter > 0
                && (1..=15000).contains(&ms)
                && Change::read(v["asset"].clone())?.kind == "upsert"
        );
        let now = Instant::now();
        self.seen.retain(|_, t| *t > now);
        self.counter = self.counter.max(counter);
        if self.seen.contains_key(message) || self.seen.len() >= 512 {
            return Ok(());
        }
        self.seen
            .insert(message.into(), now + Duration::from_secs(15));
        if let Some(old) = &self.live {
            if (counter, origin)
                <= (
                    number(&old.value, "logicalCounter")?,
                    field(&old.value, "originDeviceId")?,
                )
            {
                return Ok(());
            }
        }
        let written = origin == self.id.hello.device_id || !self.receive;
        self.live = Some(Live {
            value: v,
            expires: now + Duration::from_millis(ms),
            written,
        });
        self.write_live()
    }
    fn write_live(&mut self) -> Result<()> {
        if let Some(m) = &mut self.live
            && !m.written
            && self.receive
            && m.expires > Instant::now()
            && let Some(id) = replica::id(&self.db, field(&m.value["asset"], "payloadHash")?)?
        {
            m.written = true;
            let _ = self.notify.try_send(Command::Live(id, m.expires));
        }
        Ok(())
    }
    fn latest(&self) -> Value {
        self.live
            .as_ref()
            .map(|m| m.value["messageId"].clone())
            .unwrap_or_default()
    }
    fn export(&self, seen: &Value) -> Value {
        if let Some(m) = &self.live
            && &m.value["messageId"] != seen
        {
            let remaining = m
                .expires
                .saturating_duration_since(Instant::now())
                .as_millis();
            if remaining > 3000 {
                let mut v = m.value.clone();
                v["remainingMs"] = json!(remaining - 3000);
                return v;
            }
        }
        Value::Null
    }
    fn ack(&self, peer: &str, digest: &str) -> Result<()> {
        ensure!(valid(digest, 64));
        self.db.execute("INSERT OR IGNORE INTO r_ack SELECT ?,? WHERE EXISTS(SELECT 1 FROM history WHERE digest=?)",params![peer,digest,hex::decode(digest)?])?;
        Ok(())
    }
    fn dispatch(&mut self, ip: IpAddr, action: &str, v: Value) -> Result<Value> {
        if action == "hello" {
            return Ok(json!(self.id.hello));
        }
        if action.starts_with("pair-") {
            ensure!(self.active());
            let result = self.pairing(ip, action, v);
            if result.is_err() {
                self.failures += 1;
            }
            return result;
        }
        let now = Instant::now();
        if action == "challenge" {
            let device = v.as_str().context("device")?;
            self.peer(device)?;
            self.challenges.retain(|_, (_, expiry)| *expiry > now);
            ensure!(self.challenges.len() < 4096);
            let token = random(32);
            self.challenges.insert(
                token.clone(),
                (device.into(), now + Duration::from_secs(120)),
            );
            return Ok(json!(token));
        }
        let (device, body) = self.authenticate(action, &v)?;
        if action == "exchange" && !self.active() {
            self.status = "LAN 已连接 · 历史已交换".into();
        }
        match action {
            "exchange" => {
                let cursors = serde_json::from_value(body["cursors"].clone())?;
                self.merge(body["changes"].as_array().context("changes")?)?;
                Ok(
                    json!({"cursors":replica::cursors(&self.db)?,"changes":replica::changes(&self.db,&cursors)?,"missing":replica::missing(&self.db)?}),
                )
            }
            "payload" => Ok(
                json!({"data":replica::read(&self.db,field(&body,"hash")?,number(&body,"offset")?,number(&body,"count")? as usize)?.map(b64)}),
            ),
            "payload-ack" => {
                self.ack(&device, body.as_str().context("hash")?)?;
                Ok(json!({}))
            }
            "upload-offset" | "upload" => {
                let digest = field(&body, "hash")?;
                let total = number(&body, "total")? as usize;
                let Some(offset) = replica::offset(&self.db, digest)? else {
                    return Ok(json!({"offset":total,"complete":true,"error":null}));
                };
                if action == "upload-offset" {
                    return Ok(json!({"offset":offset,"complete":false,"error":null}));
                }
                ensure!(offset == number(&body, "offset")? as usize);
                let data = bytes(field(&body, "data")?)?;
                match replica::append(&self.db, digest, offset, total, &data) {
                    Ok(done) => {
                        if done {
                            self.ack(&device, digest)?;
                            let _ = self.notify.try_send(Command::Synced);
                            self.write_live()?;
                        }
                        Ok(json!({"offset":offset+data.len(),"complete":done,"error":null}))
                    }
                    Err(_) => {
                        self.reject(digest)?;
                        Ok(json!({"offset":0,"complete":false,"error":"content-rejected"}))
                    }
                }
            }
            "realtime" => {
                let baseline = body["baseline"].as_bool().context("baseline")?;
                if !baseline && !body["outbound"].is_null() {
                    self.accept(body["outbound"].clone())?;
                }
                Ok(
                    json!({"latest":self.latest(),"message":if baseline{Value::Null}else{self.export(&body["seen"])}}),
                )
            }
            _ => bail!("action"),
        }
    }
    fn reject(&mut self, digest: &str) -> Result<()> {
        self.db.execute(
            "UPDATE r_missing SET partial=X'',received=0,rejected=1 WHERE hash=?",
            [digest],
        )?;
        self.status = "部分内容校验失败，可重试".into();
        Ok(())
    }
}
fn discovery(
    h: &Hello,
) -> Result<(
    mdns_sd::ServiceDaemon,
    mdns_sd::Receiver<mdns_sd::ServiceEvent>,
)> {
    const SERVICE: &str = "_clip-sync._tcp.local.";
    let name = format!("Clip-{}", &h.device_id[..8]);
    let info = mdns_sd::ServiceInfo::new(
        SERVICE,
        &name,
        &format!("{name}.local."),
        "",
        h.listen_port,
        &[("id", h.device_id.as_str()), ("v", "1")][..],
    )?
    .enable_addr_auto();
    let daemon = mdns_sd::ServiceDaemon::new()?;
    let events = match daemon.register(info).and_then(|_| daemon.browse(SERVICE)) {
        Ok(events) => events,
        Err(e) => {
            let _ = daemon.shutdown();
            return Err(e.into());
        }
    };
    Ok((daemon, events))
}
impl Node {
    fn authenticate(&mut self, action: &str, v: &Value) -> Result<(String, Value)> {
        let now = Instant::now();
        let (device, expires) = self
            .challenges
            .remove(field(v, "nonce")?)
            .context("challenge")?;
        ensure!(expires > now);
        let body = self
            .peer(&device)?
            .verify(&self.id.hello.device_id, action, v)?;
        self.contacts.insert(device.clone(), now);
        Ok((device, body))
    }
    fn view(&self) -> Result<View> {
        let active = self.active() && !self.pair.as_ref().is_some_and(|p| p.ours && p.theirs);
        Ok(View {
            files: self.files.view(),
            enabled: true,
            receive: self.receive,
            status: self.status.clone(),
            addresses: self.addresses.clone(),
            remaining: if active {
                self.window
                    .unwrap()
                    .saturating_duration_since(Instant::now())
                    .as_secs()
                    + 1
            } else {
                0
            },
            pairing: self
                .pair
                .as_ref()
                .filter(|_| active)
                .and_then(|p| p.code.clone().map(|c| (p.peer.name.clone(), c, p.ours))),
            peers: self
                .peers()?
                .into_iter()
                .map(|(h, _)| {
                    let connected = self
                        .contacts
                        .get(&h.device_id)
                        .is_some_and(|t| t.elapsed().as_secs() < 45);
                    (h.device_id, h.name, connected)
                })
                .collect(),
            found: self
                .found
                .values()
                .map(|(_, a)| format!("https://{a}/"))
                .collect(),
            missing: self
                .db
                .query_row("SELECT count(*) FROM r_missing", [], |r| r.get(0))?,
        })
    }
    fn control(&mut self, action: Action, state: Shared) -> Result<()> {
        match action {
            Action::File(cmd) => {
                if let Err(e) = self.file_action(cmd, state) {
                    self.files.error = format!("传输未完成 · {e}")
                }
            }
            Action::Allow => {
                self.allow();
                self.status = "请在另一台设备上发起配对".into();
            }
            Action::Connect(s) => {
                let addr = s
                    .trim()
                    .trim_start_matches("https://")
                    .trim_end_matches('/')
                    .parse::<SocketAddr>()?;
                ensure!(transport::local(addr.ip()));
                self.allow();
                self.status = "正在连接设备…".into();
                self.attempt = Some(tokio::task::spawn_local(async move {
                    if client::pair(state.clone(), addr).await.is_err() {
                        let mut n = state.borrow_mut();
                        n.status = "配对未完成，请核对地址并在对方设备上允许配对".into();
                        n.window = None;
                    }
                }));
            }
            Action::Confirm(sas) => {
                ensure!(self.active());
                let p = self.pair.as_mut().context("pair")?;
                ensure!(p.code.as_ref() == Some(&sas));
                p.ours = true;
                if !p.outgoing {
                    self.save_pair()?;
                }
            }
            Action::Cancel => {
                self.cancel();
                self.status = "已取消配对".into();
            }
            Action::Revoke(id) => {
                self.clients.get_mut().remove(&id);
                self.files.revoke(&self.db, &id)?;
                self.cancel();
                self.db.execute("DELETE FROM r_peers WHERE id=?", [&id])?;
                self.db.execute("DELETE FROM r_ack WHERE peer=?", [&id])?;
                self.challenges.retain(|_, (peer, _)| peer != &id);
                self.contacts.remove(&id);
                self.live = None;
                self.status = "已移除设备".into();
            }
            Action::Receive(on) => {
                self.db.execute(
                    "INSERT OR REPLACE INTO preferences VALUES('lan_receive',?)",
                    [on],
                )?;
                self.receive = on;
                self.live = None;
            }
            Action::Retry => {
                self.clients.get_mut().clear();
                self.db
                    .execute("UPDATE r_missing SET rejected=0 WHERE json_extract(asset,'$.byteSize')<=26214400", [])?;
                self.status = "正在重新连接…".into();
            }
            _ => {}
        }
        Ok(())
    }
}
async fn run(path: &Path, port: u16, tx: Sender<Command>, rx: Receiver<Action>) -> Result<()> {
    let bind = if cfg!(test) {
        std::net::Ipv4Addr::LOCALHOST
    } else {
        std::net::Ipv4Addr::UNSPECIFIED
    };
    let listener = tokio::net::TcpListener::bind((bind, port)).await?;
    let db = Connection::open(path)?;
    db.busy_timeout(Duration::from_secs(3))?;
    let mut node = Node::new(db, port, tx.clone())?;
    node.db.execute(
        "INSERT OR REPLACE INTO preferences VALUES('lan_enabled',1),('lan_port',?)",
        [port],
    )?;
    node.addresses = if_addrs::get_if_addrs()
        .unwrap_or_default()
        .into_iter()
        .map(|i| i.ip())
        .filter(|a| a.is_ipv4() && !a.is_loopback() && transport::local(*a))
        .map(|a| format!("https://{a}:{port}/"))
        .collect::<Vec<_>>()
        .join("\n");
    let mdns = if cfg!(test) {
        None
    } else {
        discovery(&node.id.hello).ok()
    };
    if mdns.is_none() {
        node.status = "设备发现不可用，可手动填写地址".into()
    }
    let state = Rc::new(RefCell::new(node));
    let mut tick = tokio::time::interval(Duration::from_millis(500));
    tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let slots = std::sync::Arc::new(tokio::sync::Semaphore::new(16));
    let mut previous = View::default();
    let mut workers: HashMap<String, tokio::task::JoinHandle<()>> = HashMap::new();
    loop {
        tokio::select! {
            action=rx.recv()=>{
                let Ok(action)=action else{break};
                if matches!(action,Action::Revoke(_)|Action::Retry|Action::Receive(_)){
                    for (_,w) in workers.drain(){w.abort();}
                }
                if state.borrow_mut().control(action,state.clone()).is_err(){state.borrow_mut().status="操作未完成，请检查局域网地址和配对状态".into();}
            }
            conn=listener.accept()=>{
                let (tcp,addr)=conn?;
                if transport::local(addr.ip()) && let Ok(permit)=slots.clone().try_acquire_owned(){
                    let s=state.clone();
                    // Keep the last four slots available for short-lived requests and streams.
                    let keep_alive=slots.available_permits() >= 4;
                    tokio::task::spawn_local(async move{
                        let _permit=permit;
                        let _=transport::serve(s,tcp,addr.ip(),keep_alive).await;
                    });
                }
                continue
            }
            _=tick.tick()=>{
                let mut n=state.borrow_mut();
                if let Some((_,events))=&mdns{
                    while let Ok(event)=events.try_recv(){
                        match event{
                            mdns_sd::ServiceEvent::ServiceResolved(info)=>{
                                if let Some(id)=info.get_property_val_str("id") && id!=n.id.hello.device_id && valid(id,32) && info.get_property_val_str("v")==Some("1")
                                && let Some(ip)=info.get_addresses().iter().find(|ip|ip.is_ipv4() && transport::local(**ip)) && n.found.len()<64{
                                    n.found.insert(info.get_fullname().into(),(id.into(),SocketAddr::new(*ip,info.get_port())));
                                }
                            }
                            mdns_sd::ServiceEvent::ServiceRemoved(_,name)=>{n.found.remove(&name);}
                            _=>{}
                        }
                    }
                }
                if n.window.is_some()&&!n.active(){
                    if !n.pair.as_ref().is_some_and(|p|p.ours&&p.theirs){n.status="配对已过期，请重新发起".into();}
                    n.cancel();
                }
                if n.merge(&[]).is_err(){n.status="更新同步记录失败，请检查可用空间".into();}
                for client in n.clients.get_mut().values() { client.reap(); }
                n.file_tick(None);
                for (h,addr) in n.peers()?{
                    if h.listen_port!=0 && addr.is_some(){ n.files.watch(state.clone(),h.device_id.clone()); }
                    if h.listen_port!=0 && n.id.hello.device_id<h.device_id && let Some(addr)=addr{
                        workers.entry(h.device_id.clone()).or_insert_with(||tokio::task::spawn_local(client::worker(state.clone(),h,addr)));
                    }
                }
            }
        }
        let view = state.borrow().view()?;
        if previous != view {
            previous = view.clone();
            let _ = tx.try_send(Command::LanView(Box::new(view)));
        }
    }
    state.borrow_mut().file_tick(Some(""));
    if let Some((daemon, _)) = mdns {
        let _ = daemon.shutdown();
    }
    Ok(())
}

#[cfg(test)]
mod tests;
