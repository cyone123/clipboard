use super::*;
#[path = "publication.rs"]
mod publication;
use hyper::body::Bytes;
use reqwest::{Client, Method, RequestBuilder, Response, Url};
use sha2::{Digest, Sha256};
use std::{cell::RefCell, collections::HashSet, time::SystemTime};

pub fn root(endpoint: &str, directory: &str) -> Result<Url> {
    let mut url = Url::parse(endpoint.trim())?;
    ensure!(
        url.scheme() == "https"
            && url.username().is_empty()
            && url.password().is_none()
            && url.query().is_none()
            && url.fragment().is_none()
    );
    let mut path = url.path_segments_mut().map_err(|_| anyhow!("path"))?;
    path.pop_if_empty();
    for part in directory.trim_matches('/').split('/') {
        ensure!(!part.trim().is_empty() && !matches!(part, "." | "..") && !part.contains('\\'));
        path.push(part);
    }
    path.push("");
    drop(path);
    Ok(url)
}

pub fn quota_key(url: &Url, user: &str) -> String {
    hash(format!("{}\n{}", url.origin().ascii_serialization(), user))
}
pub struct Dav<'a> {
    pub db: &'a Connection,
    pub version: u8,
    pub quota: String,
    #[cfg(test)]
    pub requests: std::cell::Cell<usize>,
    pub root: Url,
    pub client: Client,
    pub account: String,
    user: String,
    password: String,
    dirs: RefCell<HashSet<String>>,
}

impl<'a> Dav<'a> {
    pub fn new(db: &'a Connection, root: Url, user: String, password: String) -> Result<Self> {
        let client = Self::builder().build()?;
        let account = hash(format!("{root}\n{user}"));
        let quota = quota_key(&root, &user);
        // Carry the existing directory's window forward when upgrading.
        db.execute("INSERT OR IGNORE INTO dav_gate SELECT ?1,start,count,until FROM dav_gate WHERE account=?2",params![quota,account])?;
        Ok(Self {
            db,
            version: 1,
            quota,
            #[cfg(test)]
            requests: std::cell::Cell::new(0),
            root,
            client,
            account,
            user,
            password,
            dirs: RefCell::default(),
        })
    }
    pub fn builder() -> reqwest::ClientBuilder {
        Client::builder()
            .https_only(true)
            .redirect(reqwest::redirect::Policy::none())
            .min_tls_version(reqwest::tls::Version::TLS_1_2)
            .timeout(Duration::from_secs(60))
    }
    fn request(&self, method: &str, path: &str) -> Result<RequestBuilder> {
        let url = self.root.join(path)?;
        ensure!(url.as_str().starts_with(self.root.as_str()));
        Ok(self
            .client
            .request(Method::from_bytes(method.as_bytes())?, url))
    }
    pub fn scope(&self, repo: &str) -> String {
        if self.version == 2 {
            format!("v2:{repo}")
        } else {
            repo.into()
        }
    }
    pub fn remaining(&self) -> Result<i64> {
        if self.root.host_str() != Some("dav.jianguoyun.com") {
            return Ok(i64::MAX);
        }
        Ok(self.db.query_row("SELECT 240-count FROM dav_gate WHERE account=? AND unixepoch()-start BETWEEN 0 AND 1799",[&self.quota],|r|r.get(0)).optional()?.unwrap_or(240))
    }
    pub fn reserve(&self, needed: i64) -> Result<()> {
        if self.remaining()? < needed {
            let seconds = self.db.query_row(
                "SELECT start+1800-unixepoch() FROM dav_gate WHERE account=?",
                [&self.quota],
                |r| r.get(0),
            )?;
            return Err(Failure::Budget(seconds).into());
        }
        Ok(())
    }
    fn gate(&self) -> Result<()> {
        let (start, count, until): (i64, i64, i64) = self
            .db
            .query_row(
                "SELECT start,count,until FROM dav_gate WHERE account=?",
                [&self.quota],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()?
            .unwrap_or_default();
        let now = now();
        if until > now {
            return Err(Failure::Pause(until - now).into());
        }
        if self.root.host_str() == Some("dav.jianguoyun.com") {
            let (start, count) = if (0..1800).contains(&(now - start)) {
                (start, count)
            } else {
                (now, 0)
            };
            if count >= 240 {
                return Err(Failure::Budget(start + 1800 - now).into());
            }
            self.db.execute(
                "INSERT OR REPLACE INTO dav_gate VALUES(?,?,?,0)",
                params![self.quota, start, count + 1],
            )?;
        }
        Ok(())
    }
    async fn send(&self, b: RequestBuilder, allowed: &[u16]) -> Result<Response> {
        self.gate()?;
        #[cfg(test)]
        self.requests.set(self.requests.get() + 1);
        let r = b
            .basic_auth(&self.user, Some(&self.password))
            .header("Cache-Control", "no-cache")
            .send()
            .await?;
        let code = r.status().as_u16();
        if matches!(code, 429 | 503) {
            let wait = r
                .headers()
                .get("retry-after")
                .and_then(|v| v.to_str().ok())
                .and_then(|s| {
                    s.parse::<u64>().ok().or_else(|| {
                        Some(
                            httpdate::parse_http_date(s)
                                .ok()?
                                .duration_since(SystemTime::now())
                                .unwrap_or_default()
                                .as_secs(),
                        )
                    })
                })
                .unwrap_or(1800)
                .clamp(1, 86400) as i64;
            self.db.execute("INSERT INTO dav_gate VALUES(?,0,0,?) ON CONFLICT(account) DO UPDATE SET until=excluded.until",params![self.quota,now()+wait])?;
            return Err(Failure::Server(code, wait).into());
        }
        if !r.status().is_success() && !allowed.contains(&code) {
            if matches!(code, 404 | 409) && self.version == 2 {
                self.db
                    .execute("DELETE FROM dav_dirs WHERE account=?", [&self.account])?;
                self.dirs.borrow_mut().clear();
            }
            return Err(Failure::Http(code).into());
        }
        Ok(r)
    }
    pub async fn get(&self, path: &str) -> Result<Option<Vec<u8>>> {
        let r = self.send(self.request("GET", path)?, &[404]).await?;
        if r.status() == 404 {
            return Ok(None);
        }
        Ok(Some(body(r, CHUNK).await?))
    }
    async fn mkdir(&self, url: Url) -> Result<()> {
        let r = self
            .send(
                self.client
                    .request(Method::from_bytes(b"MKCOL")?, url.clone()),
                &[405],
            )
            .await?;
        if r.status() == 405 {
            self.send(
                self.client
                    .request(Method::from_bytes(b"PROPFIND")?, url)
                    .header("Depth", "0"),
                &[],
            )
            .await?;
        }
        Ok(())
    }
    pub async fn initialize(&self) -> Result<()> {
        // Avoid MKCOL on the provider's read-only account ancestors.
        let mut url = self.root.clone();
        let mut missing = vec![];
        while url.path() != "/" {
            let r = self
                .send(
                    self.client
                        .request(Method::from_bytes(b"PROPFIND")?, url.clone())
                        .header("Depth", "0"),
                    &[404],
                )
                .await?;
            if r.status() != 404 {
                break;
            }
            missing.push(url.clone());
            url = url.join("../")?;
        }
        for url in missing.into_iter().rev() {
            self.mkdir(url).await?
        }
        Ok(())
    }
    pub async fn ensure_dir(&self, dir: &str) -> Result<()> {
        let mut path = String::new();
        for part in dir.split('/') {
            path.push_str(part);
            path.push('/');
            if !self.dirs.borrow().contains(&path) {
                if self.version != 2
                    || !self.db.query_row(
                        "SELECT EXISTS(SELECT 1 FROM dav_dirs WHERE account=? AND path=?)",
                        params![self.account, path],
                        |r| r.get::<_, bool>(0),
                    )?
                {
                    self.mkdir(self.root.join(&path)?).await?;
                    if self.version == 2 {
                        self.db.execute(
                            "INSERT OR IGNORE INTO dav_dirs VALUES(?,?)",
                            params![self.account, path],
                        )?;
                    }
                }
                self.dirs.borrow_mut().insert(path.clone());
            }
        }
        Ok(())
    }
    pub async fn writers(&self) -> Result<Vec<String>> {
        let r = self
            .send(
                self.request("PROPFIND", "streams/")?.header("Depth", "1"),
                &[],
            )
            .await?;
        listing(&self.root, &body(r, 1048576).await?)
    }
    pub async fn matches(&self, path: &str, len: usize, digest: &str) -> Result<bool> {
        let mut r = self.send(self.request("GET", path)?, &[404]).await?;
        if r.status() == 404 {
            return Ok(false);
        }
        let mut h = Sha256::new();
        let mut received = 0;
        while let Some(chunk) = r.chunk().await? {
            received += chunk.len();
            ensure!(received <= len);
            h.update(chunk);
        }
        ensure!(received == len && hex::encode(h.finalize()) == digest);
        Ok(true)
    }
    pub async fn publish(&self, path: &str, data: Vec<u8>, replace: bool) -> Result<()> {
        let len = data.len();
        let digest = hash(&data);
        if !replace && self.matches(path, len, &digest).await? {
            return Ok(());
        }
        if let Some((dir, _)) = path.rsplit_once('/') {
            self.ensure_dir(dir).await?
        }
        let tmp = format!("{path}.{}.tmp", random(16));
        self.send(self.request("PUT", &tmp)?.body(Bytes::from(data)), &[])
            .await?;
        let result = async {
            ensure!(self.matches(&tmp, len, &digest).await?);
            self.send(
                self.request("MOVE", &tmp)?
                    .header("Destination", self.root.join(path)?.as_str())
                    .header("Overwrite", if replace { "T" } else { "F" }),
                if replace { &[] } else { &[409, 412] },
            )
            .await?;
            ensure!(self.matches(path, len, &digest).await?);
            Ok(())
        }
        .await;
        if result.is_err() {
            let _ = self.send(self.request("DELETE", &tmp)?, &[404]).await;
        }
        result
    }
    pub async fn probe(&self) -> Result<()> {
        if self.version == 2 {
            self.initialize().await?;
            self.probe_v2().await?;
            return Ok(());
        }
        self.initialize().await?;
        let path = format!("clip-probe-{}.tmp", random(16));
        self.publish(&path, b"Clip WebDAV".to_vec(), false).await?;
        self.send(self.request("DELETE", &path)?, &[]).await?;
        Ok(())
    }
    pub async fn download(&self, asset: &Change) -> Result<()> {
        let digest = asset.digest();
        let total = asset.byte_size;
        let mut start = replica::offset(self.db, digest)?.context("offset")?;
        let mut get = self.request("GET", &blob(digest))?;
        if start > 0 {
            get = get.header("Range", format!("bytes={start}-{}", total - 1));
        }
        let mut r = self.send(get, &[]).await?;
        if r.status() == 206 {
            ensure!(
                r.headers()
                    .get("content-range")
                    .and_then(|h| h.to_str().ok())
                    == Some(format!("bytes {start}-{}/{total}", total - 1).as_str())
            );
        } else {
            ensure!(r.status() == 200);
            if start > 0 {
                reset(self.db, digest)?;
                start = 0
            }
        }
        let mut buf = Vec::with_capacity(CHUNK.min(total - start));
        while let Some(chunk) = r.chunk().await? {
            ensure!(start + buf.len() + chunk.len() <= total);
            let mut bytes = &chunk[..];
            while !bytes.is_empty() {
                let n = bytes.len().min(CHUNK - buf.len());
                buf.extend_from_slice(&bytes[..n]);
                bytes = &bytes[n..];
                if buf.len() == CHUNK && start + CHUNK < total {
                    replica::append_from(self.db, digest, start, total, &buf, "WebDAV")?;
                    start += CHUNK;
                    buf.clear();
                }
            }
        }
        ensure!(start + buf.len() == total);
        if let Err(e) = replica::append_from(self.db, digest, start, total, &buf, "WebDAV") {
            reset(self.db, digest)?;
            return Err(e);
        }
        Ok(())
    }
}
fn reset(db: &Connection, digest: &str) -> Result<()> {
    db.execute(
        "UPDATE r_missing SET received=0,partial=X'' WHERE hash=?",
        [digest],
    )?;
    Ok(())
}
async fn body(mut r: Response, limit: usize) -> Result<Vec<u8>> {
    let mut data = vec![];
    while let Some(chunk) = r.chunk().await? {
        ensure!(data.len() + chunk.len() <= limit);
        data.extend_from_slice(&chunk)
    }
    Ok(data)
}
pub(super) fn listing(root: &Url, bytes: &[u8]) -> Result<Vec<String>> {
    const DAV: &str = "DAV:";
    let doc = roxmltree::Document::parse(std::str::from_utf8(bytes)?)?;
    ensure!(doc.root_element().has_tag_name((DAV, "multistatus")));
    let parent = root.join("streams/")?;
    let mut ids = vec![];
    for row in doc
        .root_element()
        .children()
        .filter(|n| n.has_tag_name((DAV, "response")))
    {
        let href = row
            .children()
            .find(|n| n.has_tag_name((DAV, "href")))
            .and_then(|h| h.text())
            .context("href")?;
        let url = root.join(href)?;
        ensure!(
            url.origin() == root.origin()
                && url.username().is_empty()
                && url.password().is_none()
                && url.query().is_none()
                && url.fragment().is_none()
        );
        let path = url.path().trim_end_matches('/');
        if path == parent.path().trim_end_matches('/') {
            continue;
        }
        let id = path
            .strip_prefix(parent.path())
            .context("outside streams")?;
        ensure!(
            valid(id, 32)
                && ids.len() < 256
                && row
                    .children()
                    .filter(|n| n.has_tag_name((DAV, "propstat")))
                    .any(|p| p.children().any(|s| s.has_tag_name((DAV, "status"))
                        && s.text()
                            .is_some_and(|t| t.split_whitespace().nth(1) == Some("200")))
                        && p.descendants().any(|n| n.has_tag_name((DAV, "collection"))))
        );
        ids.push(id.to_owned());
    }
    Ok(ids)
}
