use rusqlite::{Connection, Result, params};
use std::path::Path;

pub struct Store {
    pub(crate) db: Connection,
}

#[derive(Clone, Copy, PartialEq, Default)]
pub enum Filter {
    #[default]
    History,
    Favorites,
    Queue,
}

#[derive(Clone)]
pub struct Item {
    pub id: i64,
    pub title: String,
    pub source: String,
    pub time: String,
    pub picture: Option<std::sync::Arc<gpui_kit::Image>>,
    pub detail: String,
    pub favorite: bool,
}

pub enum Payload {
    Text(String),
    Png(Vec<u8>),
}

pub struct Capture {
    pub data: Payload,
    pub thumb: Option<Vec<u8>>,
    pub detail: String,
}

impl Capture {
    pub fn text(text: String) -> Self {
        Self {
            detail: format!("{} 字符", text.encode_utf16().count()),
            data: Payload::Text(text),
            thumb: None,
        }
    }
}

impl Store {
    pub fn open(path: &Path) -> Result<Self> {
        let db = Connection::open(path)?;
        db.execute_batch("PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS history(
            id INTEGER PRIMARY KEY AUTOINCREMENT, digest BLOB UNIQUE NOT NULL,
            title TEXT NOT NULL, source TEXT NOT NULL, detail TEXT NOT NULL,
            captured INTEGER NOT NULL, revision INTEGER NOT NULL,
            favorite INTEGER NOT NULL DEFAULT 0, removed INTEGER NOT NULL DEFAULT 0,
            thumb BLOB, body TEXT, png BLOB);
            CREATE INDEX IF NOT EXISTS recent ON history(revision DESC);
            CREATE TABLE IF NOT EXISTS preferences(name TEXT PRIMARY KEY, enabled INTEGER NOT NULL);")?;
        // Keep captured in seconds for existing databases and recover LAN subsecond
        // precision without journaling the migration as local edits.
        let tx = db.unchecked_transaction()?;
        if !tx.query_row(
            "SELECT EXISTS(SELECT 1 FROM pragma_table_info('history') WHERE name='millis')",
            [],
            |r| r.get::<_, bool>(0),
        )? {
            tx.execute_batch("ALTER TABLE history ADD COLUMN millis INTEGER NOT NULL DEFAULT 0;")?;
            if tx.query_row(
                "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='r_new')",
                [],
                |r| r.get::<_, bool>(0),
            )? {
                tx.execute_batch(
                    "INSERT INTO r_import VALUES(1);
                    UPDATE history AS h SET millis=l.at%1000 FROM (
                        SELECT content,max(at) AS at FROM r_life
                        WHERE dead=0 AND asset IS NOT NULL GROUP BY content
                    ) AS l WHERE h.digest=unhex(substr(l.content,instr(l.content,':')+1))
                      AND h.captured=l.at/1000 AND l.at%1000<>0;
                    DELETE FROM r_import;",
                )?;
                tx.execute_batch(include_str!("lan/schema.sql"))?;
            }
            tx.execute_batch("CREATE INDEX history_copy_order ON history(captured DESC,millis DESC,revision DESC);")?;
        }
        tx.commit()?;
        Ok(Self { db })
    }

    pub fn capture(&self, capture: Capture, source: &str) -> Result<i64> {
        use sha2::{Digest, Sha256};
        let (body, png, title, digest) = match capture.data {
            Payload::Text(text) => {
                let title = text
                    .chars()
                    .take(200)
                    .collect::<String>()
                    .replace(['\r', '\n'], " ");
                let hash = Sha256::digest(text.as_bytes());
                (Some(text), None, title, hash)
            }
            Payload::Png(data) => {
                let hash = Sha256::digest(&data);
                (None, Some(data), "图片".into(), hash)
            }
        };
        self.db.query_row(
            "INSERT INTO history(digest,title,source,detail,captured,millis,revision,thumb,body,png)
            VALUES(?,?,?,?,unixepoch(),CAST(round(unixepoch('subsec')*1000) AS INTEGER)%1000,(SELECT coalesce(max(revision),0)+1 FROM history),?,?,?)
            ON CONFLICT(digest) DO UPDATE SET source=excluded.source, captured=excluded.captured,millis=excluded.millis,
            revision=excluded.revision,removed=0 RETURNING id",
            params![
                &digest[..],
                title,
                source,
                capture.detail,
                capture.thumb,
                body,
                png
            ],
            |r| r.get(0),
        )
    }

    pub fn search(
        &self,
        filter: Filter,
        query: &str,
        kind: usize,
        hide_stars: bool,
        days: usize,
    ) -> Result<Vec<i64>> {
        let mut stmt = self.db.prepare_cached(
            "SELECT id FROM history WHERE removed=0 AND (?1=0 OR favorite)
            AND (?2=0 OR (?2=1 AND thumb IS NULL) OR (?2=2 AND thumb IS NOT NULL))
            AND (?4=0 OR NOT favorite) AND (?5=0 OR captured > unixepoch()-86400*?5)
            AND (?3='' OR instr(lower(coalesce(body,title)),?3)>0 OR instr(lower(source),?3)>0)
            ORDER BY captured DESC,millis DESC,revision DESC",
        )?;
        stmt.query_map(
            params![
                filter == Filter::Favorites,
                kind,
                query.trim().to_lowercase(),
                hide_stars,
                days
            ],
            |r| r.get(0),
        )?
        .collect()
    }

    pub fn item(&self, id: i64) -> Result<Item> {
        self.db.prepare_cached("SELECT title, source, thumb, favorite, strftime('%m-%d %H:%M', captured, 'unixepoch', 'localtime'), detail FROM history WHERE id=?")?
        .query_row([id],|r| Ok(Item {
            id,title:r.get(0)?, source:r.get(1)?, favorite:r.get(3)?, time:r.get(4)?, detail:r.get(5)?,
            picture:r.get::<_,Option<Vec<u8>>>(2)?.map(|png|std::sync::Arc::new(gpui_kit::Image::from_bytes(gpui_kit::ImageFormat::Png,png)))
        }))
    }

    pub fn payload(&self, id: i64) -> Result<Payload> {
        self.db
            .prepare_cached("SELECT body,png FROM history WHERE id=? AND removed=0")?
            .query_row([id], |r| match r.get::<_, Option<String>>(0)? {
                Some(text) => Ok(Payload::Text(text)),
                None => Ok(Payload::Png(r.get(1)?)),
            })
    }

    pub fn purge(&self) -> Result<()> {
        self.db.execute("DELETE FROM history WHERE removed=1", [])?;
        Ok(())
    }

    pub fn dismiss(&self, ids: &[i64], removed: bool) -> Result<()> {
        let tx = self.db.unchecked_transaction()?;
        if removed {
            tx.execute("DELETE FROM history WHERE removed=1", [])?;
        }
        for id in ids {
            tx.execute(
                "UPDATE history SET removed=? WHERE id=?",
                params![removed, id],
            )?;
        }
        tx.commit()
    }

    pub fn mark(&self, id: i64) -> Result<()> {
        self.db
            .execute("UPDATE history SET favorite=1 WHERE id=?", [id])?;
        Ok(())
    }
    pub fn toggle(&self, id: i64) -> Result<()> {
        self.db
            .execute("UPDATE history SET favorite=NOT favorite WHERE id=?", [id])?;
        Ok(())
    }

    pub fn option(&self, key: &str, default: usize, count: usize) -> usize {
        self.db
            .query_row("SELECT enabled FROM preferences WHERE name=?", [key], |r| {
                r.get::<_, usize>(0)
            })
            .ok()
            .filter(|v| *v < count)
            .unwrap_or(default)
    }

    pub fn save_option(&self, key: &str, value: usize) -> Result<()> {
        self.db.execute(
            "INSERT OR REPLACE INTO preferences VALUES(?,?)",
            params![key, value],
        )?;
        Ok(())
    }

    pub fn enabled(&self, name: &str) -> Result<bool> {
        self.db.query_row(
            "SELECT coalesce((SELECT enabled FROM preferences WHERE name=?),0)",
            [name],
            |r| r.get(0),
        )
    }

    pub fn set(&self, name: &str, value: bool) -> Result<()> {
        self.save_option(name, value as usize)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn live_history() -> Result<()> {
        let db = Store::open(Path::new(":memory:"))?;
        let all = || db.search(Filter::History, "", 0, false, 0);
        assert!(all()?.is_empty());
        let text = format!("{}\r\n结尾🦀", "a".repeat(300));
        let a = db.capture(Capture::text(text.clone()), "记事本")?;
        db.mark(a)?;
        let b = db.capture(Capture::text("other".into()), "Browser")?;
        assert_eq!(all()?, [b, a]);
        assert_eq!(db.capture(Capture::text(text.clone()), "编辑器")?, a);
        assert_eq!(all()?, [a, b]);
        assert_eq!(db.search(Filter::Favorites, "结尾", 1, false, 1)?, [a]);
        assert_eq!(db.search(Filter::History, "browser", 0, true, 1)?, [b]);
        assert!(matches!(db.payload(a)?,Payload::Text(t) if t==text));
        assert_eq!(db.item(a)?.title.len(), 200);
        db.dismiss(&[a], true)?;
        assert!(db.payload(a).is_err());
        db.dismiss(&[a], false)?;
        assert!(db.item(a)?.favorite);
        db.dismiss(&[a], true)?;
        db.purge()?;
        assert!(db.item(a).is_err());
        Ok(())
    }
}
