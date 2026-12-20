use super::*;

impl Dav<'_> {
    // The root itself is inspected only before initializing an unknown library.
    pub async fn require_empty(&self) -> Result<()> {
        let r = self
            .send(self.request("PROPFIND", "")?.header("Depth", "1"), &[])
            .await?;
        let xml = body(r, 1048576).await?;
        let doc = roxmltree::Document::parse(std::str::from_utf8(&xml)?)?;
        ensure!(doc.root_element().has_tag_name(("DAV:", "multistatus")));
        let mut rows = doc
            .root_element()
            .children()
            .filter(|n| n.has_tag_name(("DAV:", "response")));
        let row = rows.next().context("root")?;
        let href = row
            .children()
            .find(|n| n.has_tag_name(("DAV:", "href")))
            .and_then(|n| n.text())
            .context("href")?;
        if rows.next().is_some()
            || self.root.join(href)?.as_str().trim_end_matches('/')
                != self.root.as_str().trim_end_matches('/')
        {
            return Err(Failure::Library.into());
        }
        Ok(())
    }

    async fn move_file(&self, from: &str, to: &str, replace: bool) -> Result<bool> {
        let r = self
            .send(
                self.request("MOVE", from)?
                    .header("Destination", self.root.join(to)?.as_str())
                    .header("Overwrite", if replace { "T" } else { "F" }),
                if replace { &[] } else { &[409, 412] },
            )
            .await?;
        Ok(r.status().is_success())
    }
    async fn remove_tmp(&self, path: &str) -> Result<()> {
        self.send(self.request("DELETE", path)?, &[404]).await?;
        Ok(())
    }
    pub async fn capability(&self) -> Result<bool> {
        if let Some(direct) = self
            .db
            .query_row(
                "SELECT direct FROM dav_cap WHERE account=?",
                [&self.account],
                |r| r.get(0),
            )
            .optional()?
        {
            return Ok(direct);
        }
        self.probe_v2().await
    }
    pub(super) async fn probe_v2(&self) -> Result<bool> {
        self.db
            .execute("DELETE FROM dav_cap WHERE account=?", [&self.account])?;
        self.reserve(14)?;
        let a = format!("probe-{}.tmp", random(16));
        let b = format!("probe-{}.tmp", random(16));
        let result = async {
            self.send(self.request("PUT", &a)?.body("original"), &[])
                .await?;
            let code = self
                .send(
                    self.request("PUT", &a)?
                        .header("If-None-Match", "*")
                        .body("changed"),
                    &[400, 405, 409, 412, 501],
                )
                .await?
                .status();
            let current = self.get(&a).await?.context("probe")?;
            let direct = code == 412 && current == b"original";
            ensure!(current == b"original" || current == b"changed");
            self.send(self.request("PUT", &b)?.body("other"), &[])
                .await?;
            if self.move_file(&b, &a, false).await?
                || self.get(&a).await?.as_ref() != Some(&current)
            {
                return Err(Failure::Unsupported.into());
            }
            match self.move_file(&b, &a, true).await {
                Ok(true) => {}
                Err(e) if matches!(e.downcast_ref::<Failure>(), Some(Failure::Http(409))) => {
                    self.conditional_replace(&a, &current, b"other").await?;
                    self.remove_tmp(&b).await?;
                }
                Err(e) => return Err(e),
                _ => return Err(Failure::Unsupported.into()),
            }
            ensure!(self.get(&a).await?.as_deref() == Some(&b"other"[..]));
            Ok(direct)
        }
        .await;
        let cleaned = self.remove_tmp(&a).await;
        if result.is_err() {
            let _ = self.remove_tmp(&b).await;
        }
        let direct = result?;
        cleaned?;
        self.db.execute(
            "INSERT OR REPLACE INTO dav_cap VALUES(?,?)",
            params![self.account, direct],
        )?;
        Ok(direct)
    }

    async fn staged(&self, path: &str, data: Vec<u8>, replace: bool) -> Result<()> {
        let tmp = format!("{path}.{}.tmp", random(16));
        let digest = hash(&data);
        let len = data.len();
        self.send(self.request("PUT", &tmp)?.body(data), &[])
            .await?;
        let result = async {
            ensure!(self.matches(&tmp, len, &digest).await?);
            if !self.move_file(&tmp, path, replace).await? {
                self.remove_tmp(&tmp).await?;
                ensure!(self.matches(path, len, &digest).await?);
            }
            Ok(())
        }
        .await;
        if result.is_err() {
            let _ = self.remove_tmp(&tmp).await;
        }
        result
    }
    // Some providers reject MOVE onto an existing Head. A conditional update
    // is safe only while the previous bytes and the provider's tag still agree.
    async fn conditional_replace(&self, path: &str, previous: &[u8], next: &[u8]) -> Result<()> {
        let r = self
            .send(
                self.request("PROPFIND", path)?
                    .header("Depth", "0")
                    .header("Content-Type", "application/xml")
                    .body(r#"<propfind xmlns="DAV:"><prop><getetag/></prop></propfind>"#),
                &[],
            )
            .await?;
        let xml = body(r, CHUNK).await?;
        let doc = roxmltree::Document::parse(std::str::from_utf8(&xml)?)?;
        let tag = doc
            .descendants()
            .find(|n| n.has_tag_name(("DAV:", "getetag")))
            .and_then(|n| n.text())
            .unwrap_or("")
            .trim();
        let current = self.get(path).await?.ok_or(Failure::Conflict)?;
        if current == next {
            return Ok(());
        }
        if current != previous
            || tag.is_empty()
            || tag.starts_with("W/")
            || tag.contains(['*', ',', '\n', '\r'])
        {
            return Err(Failure::Conflict.into());
        }
        self.send(
            self.request("PUT", path)?
                .header("If-Match", tag)
                .body(next.to_vec()),
            &[],
        )
        .await?;
        ensure!(self.matches(path, next.len(), &hash(next)).await?);
        Ok(())
    }
    pub async fn replace_head(
        &self,
        path: &str,
        data: Vec<u8>,
        previous: Option<&[u8]>,
    ) -> Result<()> {
        match self.staged(path, data.clone(), true).await {
            Err(e)
                if matches!(e.downcast_ref::<Failure>(), Some(Failure::Http(409)))
                    && previous.is_some() =>
            {
                self.conditional_replace(path, previous.unwrap(), &data)
                    .await
            }
            result => result,
        }
    }

    pub async fn immutable(
        &self,
        path: &str,
        data: Vec<u8>,
        direct: bool,
        owner: Option<(&str, &str, u64)>,
    ) -> Result<()> {
        self.ensure_dir(path.rsplit_once('/').context("directory")?.0)
            .await?;
        if !direct {
            return self.staged(path, data, false).await;
        }
        let digest = hash(&data);
        let len = data.len();
        let data = Bytes::from(data);
        let response = self
            .send(
                self.request("PUT", path)?
                    .header("If-None-Match", "*")
                    .body(data.clone()),
                &[412],
            )
            .await?;
        let tag = response
            .headers()
            .get("etag")
            .and_then(|s| s.to_str().ok())
            .filter(|s| s.starts_with('"') && s.ends_with('"') && response.status() == 201);
        let checked = self.matches(path, len, &digest).await;
        match checked {
            Ok(true) => return Ok(()),
            Err(e) if e.is::<Failure>() || e.is::<reqwest::Error>() => return Err(e),
            _ => {}
        }
        // Only this attempt's newly created, uncommitted batch can be repaired.
        if let (Some((repo, writer, previous)), Some(tag)) = (owner, tag)
            && self.head(repo, writer).await? == previous
        {
            self.send(
                self.request("PUT", path)?
                    .header("If-Match", tag)
                    .body(data),
                &[],
            )
            .await?;
            if self.matches(path, len, &digest).await? {
                return Ok(());
            }
        }
        Err(Failure::Conflict.into())
    }
}
