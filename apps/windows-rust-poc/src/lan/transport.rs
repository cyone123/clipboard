// Clip v1 uses P-256. Select ring explicitly even if another library installs a different provider.
#[allow(deprecated)]
fn default_provider() -> rustls::crypto::CryptoProvider {
    rustls::crypto::ring::default_provider()
}
use super::*;
use http_body_util::{BodyExt, Full, Limited};
use hyper::{
    Request, Response,
    body::{Bytes, Incoming},
    service::service_fn,
};
use hyper_util::rt::TokioIo;
use ring::{
    rand::SystemRandom,
    signature::{ECDSA_P256_SHA256_ASN1_SIGNING, EcdsaKeyPair},
};
use std::{
    net::{IpAddr, SocketAddr},
    ptr::{null, null_mut},
    sync::{Arc, OnceLock},
};
use tokio::{net::TcpStream, time::timeout};
use tokio_rustls::{
    TlsAcceptor, TlsConnector,
    rustls::{
        self,
        client::danger::*,
        pki_types::{CertificateDer, PrivatePkcs8KeyDer, ServerName, UnixTime},
    },
};
use windows_sys::Win32::{Foundation::LocalFree, Security::Cryptography::*};

pub(crate) fn protect(data: &[u8], save: bool) -> Result<Vec<u8>> {
    let input = CRYPT_INTEGER_BLOB {
        pbData: data.as_ptr() as _,
        cbData: data.len() as u32,
    };
    let mut out = CRYPT_INTEGER_BLOB::default();
    unsafe {
        let ok = if save {
            CryptProtectData(
                &input,
                null(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out,
            )
        } else {
            CryptUnprotectData(
                &input,
                null_mut(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out,
            )
        };
        if ok == 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        let result = std::slice::from_raw_parts(out.pbData, out.cbData as usize).to_vec();
        LocalFree(out.pbData.cast());
        Ok(result)
    }
}
pub struct Identity {
    pub hello: Hello,
    pub tls: TlsAcceptor,
    signer: EcdsaKeyPair,
}
impl Identity {
    pub fn device_id(db: &Connection) -> Result<String> {
        db.execute_batch(
            "CREATE TABLE IF NOT EXISTS r_identity(id TEXT PRIMARY KEY,key BLOB NOT NULL)",
        )?;
        if let Some(id) = db
            .query_row("SELECT id FROM r_identity", [], |r| r.get(0))
            .optional()?
        {
            Ok(id)
        } else {
            let id = random(16);
            let der = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256)?.serialize_der();
            db.execute(
                "INSERT INTO r_identity VALUES(?,?)",
                params![id, protect(&der, true)?],
            )?;
            Ok(id)
        }
    }
    pub fn load(db: &Connection, port: u16) -> Result<Self> {
        let id = Self::device_id(db)?;
        let encrypted: Vec<u8> =
            db.query_row("SELECT key FROM r_identity WHERE id=?", [&id], |r| r.get(0))?;
        let der = protect(&encrypted, false)?;
        let key = rcgen::KeyPair::try_from(der.as_slice())?;
        let cert = rcgen::CertificateParams::new(vec!["clip.local".into()])?.self_signed(&key)?;
        let signer =
            EcdsaKeyPair::from_pkcs8(&ECDSA_P256_SHA256_ASN1_SIGNING, &der, &SystemRandom::new())
                .map_err(|_| anyhow!("identity"))?;
        let server = rustls::ServerConfig::builder_with_provider(Arc::new(default_provider()))
            .with_safe_default_protocol_versions()?
            .with_no_client_auth()
            .with_single_cert(
                vec![cert.der().clone()],
                PrivatePkcs8KeyDer::from(der).into(),
            )?;
        let hello = Hello {
            protocol_version: 1,
            device_id: id,
            name: std::env::var("COMPUTERNAME").unwrap_or("Clip".into()),
            public_key: b64(key.public_key_der()),
            listen_port: port,
        };
        Ok(Self {
            hello,
            tls: TlsAcceptor::from(Arc::new(server)),
            signer,
        })
    }
    pub fn sign(&self, target: &str, action: &str, nonce: &str, v: Value) -> Result<Value> {
        let body = v.to_string();
        let sig = self
            .signer
            .sign(
                &SystemRandom::new(),
                proof(target, action, nonce, &body).as_bytes(),
            )
            .map_err(|_| anyhow!("sign"))?;
        Ok(
            json!({"deviceId":self.hello.device_id,"body":body,"nonce":nonce,"signature":b64(sig.as_ref())}),
        )
    }
}

pub fn local(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(a) => a.is_private() || a.is_loopback() || a.is_link_local(),
        IpAddr::V6(a) => a.is_unique_local() || a.is_loopback() || a.is_unicast_link_local(),
    }
}

// Only pairing may learn the first SPKI. CertificateVerify still has to prove possession.
#[derive(Debug)]
struct Pin(OnceLock<String>);
impl ServerCertVerifier for Pin {
    fn verify_server_cert(
        &self,
        cert: &CertificateDer<'_>,
        _: &[CertificateDer<'_>],
        _: &ServerName<'_>,
        _: &[u8],
        _: UnixTime,
    ) -> std::result::Result<ServerCertVerified, rustls::Error> {
        let (_, cert) = x509_parser::parse_x509_certificate(cert.as_ref())
            .map_err(|_| rustls::Error::General("certificate".into()))?;
        let key = b64(cert.public_key().raw);
        if !cert.validity().is_valid() || self.0.get_or_init(|| key.clone()) != &key {
            return Err(rustls::Error::General("pin".into()));
        }
        Ok(ServerCertVerified::assertion())
    }
    fn verify_tls12_signature(
        &self,
        m: &[u8],
        c: &CertificateDer<'_>,
        d: &rustls::DigitallySignedStruct,
    ) -> std::result::Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls12_signature(
            m,
            c,
            d,
            &default_provider().signature_verification_algorithms,
        )
    }
    fn verify_tls13_signature(
        &self,
        m: &[u8],
        c: &CertificateDer<'_>,
        d: &rustls::DigitallySignedStruct,
    ) -> std::result::Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls13_signature(
            m,
            c,
            d,
            &default_provider().signature_verification_algorithms,
        )
    }
    fn supported_verify_schemes(&self) -> Vec<rustls::SignatureScheme> {
        vec![rustls::SignatureScheme::ECDSA_NISTP256_SHA256]
    }
}
const MAX: usize = 4 * 1024 * 1024;
async fn collect(b: Incoming) -> Result<Bytes> {
    Ok(Limited::new(b, MAX)
        .collect()
        .await
        .map_err(|_| anyhow!("body"))?
        .to_bytes())
}

type HttpSender = hyper::client::conn::http1::SendRequest<Full<Bytes>>;
const IDLE: Duration = Duration::from_secs(15);
const MAX_IDLE: usize = 3;

// A sender is exclusively checked out until the entire response has been consumed.
// Dropping an unfinished lease (timeout, cancellation, HTTP or parse error) closes it.
pub(super) struct Lease {
    sender: HttpSender,
    pool: Option<IdlePool>,
}
type IdlePool = Rc<RefCell<Vec<(Instant, HttpSender)>>>;
impl Lease {
    pub(super) fn recycle(self) {
        if let Some(pool) = self.pool {
            let mut idle = pool.borrow_mut();
            if idle.len() < MAX_IDLE && !self.sender.is_closed() {
                idle.push((Instant::now(), self.sender));
            }
        }
    }
}

#[derive(Clone)]
pub struct Client {
    idle: IdlePool,
    pub addr: SocketAddr,
    pin: Arc<Pin>,
    tls: TlsConnector,
}
impl Client {
    pub fn new(addr: SocketAddr, key: Option<String>) -> Result<Self> {
        ensure!(local(addr.ip()) && addr.port() >= 1024);
        let pin = Arc::new(Pin(OnceLock::new()));
        if let Some(k) = key {
            let _ = pin.0.set(k);
        }
        let cfg = rustls::ClientConfig::builder_with_provider(Arc::new(default_provider()))
            .with_safe_default_protocol_versions()?
            .dangerous()
            .with_custom_certificate_verifier(pin.clone())
            .with_no_client_auth();
        Ok(Self {
            addr,
            idle: Default::default(),
            pin,
            tls: TlsConnector::from(Arc::new(cfg)),
        })
    }
    pub fn pinned(&self, h: &Hello) -> bool {
        self.pin.0.get() == Some(&h.public_key)
    }
    pub(super) fn reap(&self) {
        self.idle
            .borrow_mut()
            .retain(|(at, tx)| at.elapsed() < IDLE && !tx.is_closed());
    }

    async fn checkout(&self, pooled: bool) -> Result<HttpSender> {
        if pooled {
            self.reap();
            loop {
                let next = self.idle.borrow_mut().pop();
                let Some((_, mut sender)) = next else { break };
                // Only replace a closed connection before sending a request.
                if sender.ready().await.is_ok() {
                    return Ok(sender);
                }
            }
        }
        let stream = TcpStream::connect(self.addr).await?;
        stream.set_nodelay(true)?;
        let tls = self.tls.connect(self.addr.ip().into(), stream).await?;
        let (sender, conn) = hyper::client::conn::http1::handshake(TokioIo::new(tls)).await?;
        tokio::task::spawn_local(async move {
            let _ = conn.await;
        });
        Ok(sender)
    }

    pub(super) async fn send(
        &self,
        mut req: Request<Full<Bytes>>,
        pooled: bool,
    ) -> Result<(Response<Incoming>, Lease)> {
        let mut sender = self.checkout(pooled).await?;
        if !pooled {
            req.headers_mut().insert(
                hyper::header::CONNECTION,
                hyper::header::HeaderValue::from_static("close"),
            );
        }
        let response = sender.send_request(req).await?;
        // Hyper tracks connection-close and HTTP/1.0 persistence on the sender.
        Ok((
            response,
            Lease {
                sender,
                pool: pooled.then(|| self.idle.clone()),
            },
        ))
    }

    pub async fn post(&self, action: &str, v: Value) -> Result<Value> {
        timeout(
            Duration::from_secs(if action == "realtime" { 3 } else { 10 }),
            async {
                let body = serde_json::to_vec(&v)?;
                ensure!(body.len() <= MAX);
                let req = Request::post(format!("/v1/{action}"))
                    .header("Host", self.addr.to_string())
                    .header("Content-Type", "application/json")
                    .body(Full::new(Bytes::from(body)))?;
                let (response, lease) = self.send(req, true).await?;
                ensure!(response.status() == 200);
                let result = parse(&collect(response.into_body()).await?)?;
                lease.recycle();
                Ok(result)
            },
        )
        .await?
    }
    pub async fn call(&self, id: &Identity, peer: &Hello, action: &str, v: Value) -> Result<Value> {
        let nonce = self.post("challenge", json!(id.hello.device_id)).await?;
        let n = nonce.as_str().context("nonce")?;
        ensure!(valid(n, 64));
        self.post(action, id.sign(&peer.device_id, action, n, v)?)
            .await
    }
}

async fn respond(
    state: Shared,
    ip: IpAddr,
    req: Request<Incoming>,
) -> Result<Response<Full<Bytes>>> {
    let path = req
        .uri()
        .path()
        .strip_prefix("/v1/")
        .context("path")?
        .to_owned();
    let response = Response::builder().header("Cache-Control", "no-store");
    if let Some(digest) = path.strip_prefix("blob/") {
        ensure!(req.method() == "GET" && valid(digest, 64));
        let signed = parse(&bytes(
            req.headers()
                .get("X-Clip-Proof")
                .context("proof")?
                .to_str()?,
        )?)?;
        let range = parse(field(&signed, "body")?.as_bytes())?;
        let start = number(&range, "offset")?;
        let count = number(&range, "count")?;
        ensure!(
            count > 0
                && range["hash"] == digest
                && req
                    .headers()
                    .get("Range")
                    .is_some_and(|h| h == format!("bytes={start}-{}", start + count - 1).as_str())
        );
        let v = state.borrow_mut().dispatch(ip, "payload", signed)?;
        let Some(s) = v["data"].as_str() else {
            return Ok(response.status(404).body(Full::default())?);
        };
        let data = bytes(s)?;
        ensure!(!data.is_empty());
        return Ok(response
            .status(206)
            .header("Content-Type", "application/octet-stream")
            .header(
                "Content-Range",
                format!("bytes {start}-{}/*", start + data.len() as u64 - 1),
            )
            .body(Full::new(Bytes::from(data)))?);
    }
    ensure!(req.method() == "POST");
    let v = parse(&collect(req.into_body()).await?)?;
    let out = state.borrow_mut().dispatch(ip, &path, v)?;
    let body = serde_json::to_vec(&out)?;
    ensure!(body.len() <= MAX);
    Ok(response
        .header("Content-Type", "application/json")
        .body(Full::new(Bytes::from(body)))?)
}
pub async fn serve(state: Shared, tcp: TcpStream, ip: IpAddr, keep_alive: bool) -> Result<()> {
    tcp.set_nodelay(true)?;
    let tls = state.borrow().id.tls.clone();
    let io = TokioIo::new(timeout(Duration::from_secs(15), tls.accept(tcp)).await??);
    let heartbeat = Rc::new(std::cell::Cell::new(Instant::now()));
    let beat = heartbeat.clone();
    let conn = hyper::server::conn::http1::Builder::new()
        .keep_alive(keep_alive)
        .serve_connection(
            io,
            service_fn(move |req: Request<Incoming>| {
                let s = state.clone();
                let beat = beat.clone();
                async move {
                    beat.set(Instant::now());
                    let response = if req.uri().path().starts_with("/file-transfer/") {
                        files::serve(s, req, beat.clone()).await
                    } else {
                        respond(s, ip, req)
                            .await
                            .map(|r| r.map(files::full))
                            .unwrap_or_else(|_| files::empty(400))
                    };
                    beat.set(Instant::now());
                    Ok::<_, std::convert::Infallible>(response)
                }
            }),
        );
    tokio::pin!(conn);
    loop {
        let remaining = Duration::from_secs(60).saturating_sub(heartbeat.get().elapsed());
        if remaining.is_zero() {
            bail!("idle")
        }
        if let Ok(r) = timeout(remaining, &mut conn).await {
            r?;
            return Ok(());
        }
    }
}
