use super::*;
use std::collections::BTreeMap;

// Migration reads the old library but never publishes to it.
async fn snapshot(old: &Dav<'_>, repo: &str) -> Result<BTreeMap<String, u64>> {
    let writers = old.writers().await?;
    old.check_writers(repo, &writers)?;
    let mut heads = BTreeMap::new();
    for w in writers {
        let seq = old.head(repo, &w).await?;
        heads.insert(w, seq);
    }
    Ok(heads)
}

pub(super) async fn run(
    old: &Dav<'_>,
    form: &Form,
    writer: &str,
    target: Option<String>,
    progress: impl Fn(String),
) -> Result<String> {
    ensure!(old.version == 1);
    progress("正在核对 v1 快照".into());
    let repo = old.open_library(false).await?;
    let heads = snapshot(old, &repo).await?;
    let stamp = serde_json::to_string(&(&repo, &heads))?;
    let Some(directory) = target else {
        old.db.execute(
            "UPDATE dav_migration SET snapshot=NULL,missing=NULL WHERE source=?",
            [&old.account],
        )?;
        replica::merge(old.db, writer, &[])?;
        for w in heads.keys() {
            if w != writer {
                old.pull(&repo, w, writer, &progress).await?
            }
        }
        let published: u64 = old
            .db
            .query_row("SELECT seq FROM dav_publish WHERE repo=?", [&repo], |r| {
                r.get(0)
            })
            .optional()?
            .unwrap_or(0);
        if heads.get(writer).copied().unwrap_or(0) != published {
            return Err(Failure::Migration.into());
        }
        progress("正在补齐旧库正文".into());
        old.bodies(&repo).await?;
        let missing: usize = old
            .db
            .query_row("SELECT count(*) FROM r_missing", [], |r| r.get(0))?;
        if snapshot(old, &repo).await? != heads {
            return Err(Failure::Migration.into());
        }
        old.db.execute("INSERT INTO dav_migration(source,snapshot,missing) VALUES(?,?,?) ON CONFLICT(source) DO UPDATE SET snapshot=excluded.snapshot,missing=excluded.missing",params![old.account,stamp,missing])?;
        return Ok(format!(
            "v1 已核对 · {missing} 份正文未完成 · 自动同步已暂停"
        ));
    };
    let (prior, bound): (String, Option<String>) = old
        .db
        .query_row(
            "SELECT snapshot,target FROM dav_migration WHERE source=? AND snapshot IS NOT NULL",
            [&old.account],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .optional()?
        .ok_or(Failure::Migration)?;
    if prior != stamp {
        return Err(Failure::Migration.into());
    }
    let root = http::root(&form.endpoint, &directory).map_err(|_| Failure::Config)?;
    if root.as_str().starts_with(old.root.as_str()) || old.root.as_str().starts_with(root.as_str())
    {
        return Err(Failure::Migration.into());
    }
    let (_, _, password) = form.credentials(old.db)?;
    let mut new = Dav::new(old.db, root, form.user.clone(), password.clone())?;
    new.version = 2;
    new.client = old.client.clone();
    if bound.as_deref() != Some(directory.as_str()) {
        new.initialize().await?;
        new.require_empty().await?;
        old.db.execute(
            "UPDATE dav_migration SET target=? WHERE source=?",
            params![directory, old.account],
        )?;
    }
    progress("正在打包迁移 · v1 保持不变".into());
    let pending = new.sync(writer, &progress).await?;
    if old.open_library(false).await? != repo || snapshot(old, &repo).await? != heads {
        return Err(Failure::Migration.into());
    }
    let next = Form {
        version: 2,
        endpoint: form.endpoint.clone(),
        directory,
        user: form.user.clone(),
        password,
    };
    next.persist(old.db)?;
    old.db
        .execute("DELETE FROM dav_migration WHERE source=?", [&old.account])?;
    Ok(format!("已切至 v2 · {pending} 份正文待补齐 · 旧库已保留"))
}
