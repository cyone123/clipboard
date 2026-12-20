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
                if tx.table_exists(None, "content")? {
                    tx.execute_batch(include_str!("lan/schema.sql"))?;
                }
            }
            tx.execute_batch("CREATE INDEX history_copy_order ON history(captured DESC,millis DESC,revision DESC);")?;
        }
        if !tx.table_exists(None, "content")? {
            let synced = tx.query_row(
                "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='r_new')",
                [],
                |r| r.get::<_, bool>(0),
            )?;
            tx.execute_batch(include_str!("content.sql"))?;
            if synced {
                tx.execute_batch("INSERT INTO r_import VALUES(1)")?;
                tx.execute_batch(include_str!("lan/schema.sql"))?;
                tx.execute_batch("DELETE FROM r_import")?;
            }
        }
        tx.execute_batch("CREATE TABLE IF NOT EXISTS local_evicted(digest BLOB PRIMARY KEY);
            CREATE TRIGGER IF NOT EXISTS clear_eviction AFTER INSERT ON history BEGIN DELETE FROM local_evicted WHERE digest=NEW.digest; END;")?;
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
        let tx = self.db.unchecked_transaction()?;
        tx.execute(
            "INSERT OR IGNORE INTO content(digest,thumb,body,png) VALUES(?,?,?,?)",
            params![&digest[..], capture.thumb, body, png],
        )?;
        let id=tx.query_row(
            "INSERT INTO history(digest,title,source,detail,captured,millis,revision)
            VALUES(?,?,?,?,unixepoch(),CAST(round(unixepoch('subsec')*1000) AS INTEGER)%1000,(SELECT coalesce(max(revision),0)+1 FROM history))
            ON CONFLICT(digest) DO UPDATE SET source=excluded.source,captured=excluded.captured,millis=excluded.millis,
            revision=excluded.revision,removed=0 RETURNING id",
            params![&digest[..],title,source,capture.detail],|r|r.get(0))?;
        self.trim_in()?;
        tx.commit()?;
        Ok(id)
    }

    // Negative keys distinguish snapshots from live history IDs in UI and worker messages.
    pub fn queue(&self) -> Result<Vec<i64>> {
        self.db
            .prepare("SELECT -id FROM snapshots ORDER BY position")?
            .query_map([], |r| r.get(0))?
            .collect()
    }
    pub fn enqueue(&self, ids: &[i64]) -> Result<Vec<i64>> {
        let tx = self.db.unchecked_transaction()?;
        let mut keys = Vec::new();
        for id in ids {
            tx.execute("INSERT OR IGNORE INTO snapshots(digest,title,source,detail,captured,position)
                SELECT digest,title,source,detail,captured,(SELECT coalesce(max(position),0)+1 FROM snapshots)
                FROM history WHERE id=? AND removed=0",[id])?;
            keys.push(tx.query_row(
                "SELECT -s.id FROM snapshots s JOIN history h USING(digest) WHERE h.id=?",
                [id],
                |r| r.get(0),
            )?);
        }
        tx.commit()?;
        Ok(keys)
    }
    pub fn set_queue(&self, ids: &[i64]) -> Result<()> {
        let tx = self.db.unchecked_transaction()?;
        tx.execute("UPDATE snapshots SET position=NULL", [])?;
        for (i, id) in ids.iter().enumerate() {
            tx.execute(
                "UPDATE snapshots SET position=? WHERE id=?",
                params![i + 1, -id],
            )?;
        }
        tx.execute("DELETE FROM snapshots WHERE position IS NULL", [])?;
        tx.commit()
    }

    // SQLite interprets an unzoned date with 'utc' as midnight in the local time zone.
    pub fn midnight(&self, date: &str) -> Result<Option<i64>> {
        self.db.query_row(
            "SELECT CASE WHEN length(?1)=10 AND date(?1,'+0 days')=?1 THEN unixepoch(?1,'utc') END",
            [date],
            |r| r.get(0),
        )
    }

    pub fn search(
        &self,
        filter: Filter,
        query: &str,
        kind: usize,
        hide_stars: bool,
        since: Option<i64>,
        page: (Option<i64>, usize),
    ) -> Result<Vec<i64>> {
        let mut stmt=self.db.prepare_cached(
            "SELECT id FROM history JOIN content USING(digest) WHERE removed=0 AND (?1=0 OR favorite)
            AND (?2=0 OR (?2=1 AND png IS NULL) OR (?2=2 AND png IS NOT NULL))
            AND (?4=0 OR NOT favorite) AND (?5 IS NULL OR captured>=?5)
            AND (?6 IS NULL OR (captured,millis,revision,id)<(SELECT captured,millis,revision,id FROM history WHERE id=?6))
            AND (?3='' OR instr(lower(coalesce(body,title)),?3)>0 OR instr(lower(source),?3)>0)
            ORDER BY captured DESC,millis DESC,revision DESC,id DESC LIMIT ?7")?;
        stmt.query_map(
            params![
                filter == Filter::Favorites,
                kind,
                query.trim().to_lowercase(),
                hide_stars && filter == Filter::History,
                since,
                page.0,
                page.1
            ],
            |r| r.get(0),
        )?
        .collect()
    }

    pub fn all_starred(&self, ids: &std::collections::BTreeSet<i64>) -> Result<bool> {
        let list = serde_json::to_string(ids).unwrap();
        self.db.query_row("SELECT NOT EXISTS(SELECT 1 FROM history WHERE id IN (SELECT value FROM json_each(?)) AND favorite=0)",[list],|r|r.get(0))
    }
    pub fn favorite_selection(
        &self,
        ids: &std::collections::BTreeSet<i64>,
        value: bool,
    ) -> Result<()> {
        let tx = self.db.unchecked_transaction()?;
        for id in ids {
            tx.execute(
                "UPDATE history SET favorite=? WHERE id=? AND removed=0 AND favorite<>?",
                params![value, id, value],
            )?;
        }
        self.trim_in()?;
        tx.commit()
    }

    pub fn item(&self, id: i64) -> Result<Item> {
        self.db.prepare_cached("SELECT title, source, thumb, favorite, strftime('%m-%d %H:%M', captured, 'unixepoch', 'localtime'), detail FROM readable WHERE id=?")?
        .query_row([id],|r| Ok(Item {
            id,title:r.get(0)?, source:r.get(1)?, favorite:r.get(3)?, time:r.get(4)?, detail:r.get(5)?,
            picture:r.get::<_,Option<Vec<u8>>>(2)?.map(|png|std::sync::Arc::new(gpui_kit::Image::from_bytes(gpui_kit::ImageFormat::Png,png)))
        }))
    }

    pub fn payload(&self, id: i64) -> Result<Payload> {
        self.db
            .prepare_cached("SELECT body,png FROM readable WHERE id=? AND removed=0")?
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
        if !removed {
            self.trim_in()?;
        }
        tx.commit()
    }

    #[cfg(test)]
    pub fn mark(&self, id: i64) -> Result<()> {
        self.db
            .execute("UPDATE history SET favorite=1 WHERE id=?", [id])?;
        Ok(())
    }
    pub fn toggle(&self, id: i64) -> Result<usize> {
        let tx = self.db.unchecked_transaction()?;
        let favorite: bool = tx.query_row(
            "UPDATE history SET favorite=NOT favorite WHERE id=? AND removed=0 RETURNING favorite",
            [id],
            |r| r.get(0),
        )?;
        let dropped = if favorite { 0 } else { self.trim_in()? };
        tx.commit()?;
        Ok(dropped)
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
    fn upgrade_and_release_snapshot() -> Result<()> {
        let path = std::env::temp_dir().join(format!(
            "clip-upgrade-{}.sqlite",
            crate::lan::protocol::random(12)
        ));
        {
            let old = Connection::open(&path)?;
            old.execute_batch("CREATE TABLE history(id INTEGER PRIMARY KEY AUTOINCREMENT,digest BLOB UNIQUE NOT NULL,
                title TEXT,source TEXT,detail TEXT,captured INTEGER,revision INTEGER,favorite INTEGER DEFAULT 0,
                removed INTEGER DEFAULT 0,thumb BLOB,body TEXT,png BLOB,millis INTEGER DEFAULT 0);
                INSERT INTO history(id,digest,title,source,detail,captured,revision,favorite,png) VALUES(42,X'AB','pic','app','image',1,2,1,X'1234');
                CREATE TABLE r_import(flag INTEGER);
                CREATE TABLE r_pending(id INTEGER PRIMARY KEY,digest BLOB,op TEXT,at INTEGER,star INTEGER,kind TEXT);
                CREATE TRIGGER r_new AFTER INSERT ON history BEGIN SELECT 1; END;")?;
        }
        let key = {
            let s = Store::open(&path)?;
            assert!(s.item(42)?.favorite);
            assert_eq!(
                s.db.query_row("SELECT count(*) FROM r_pending", [], |r| r
                    .get::<_, usize>(0))?,
                0
            );
            let key = s.enqueue(&[42])?[0];
            s.dismiss(&[42], true)?;
            s.purge()?;
            key
        };
        {
            let s = Store::open(&path)?;
            assert_eq!(s.queue()?, [key]);
            assert!(matches!(s.payload(key)?,Payload::Png(p) if p==[0x12,0x34]));
            s.set_queue(&[])?;
            assert_eq!(
                s.db.query_row("SELECT count(*) FROM content", [], |r| r.get::<_, usize>(0))?,
                0
            );
        }
        std::fs::remove_file(path).unwrap();
        Ok(())
    }

    #[test]
    fn dates_and_pages() -> Result<()> {
        let db = Store::open(Path::new(":memory:"))?;
        let midnight = db.midnight("2024-02-29")?.unwrap();
        assert_eq!(db.midnight("2025-02-29")?, None);
        assert_eq!(db.midnight("invalid")?, None);
        for i in 0..6 {
            let id = db.capture(Capture::text(format!("match {i}")), "test")?;
            db.db.execute(
                "UPDATE history SET captured=?,millis=0,revision=1,favorite=? WHERE id=?",
                params![midnight - i64::from(i == 0), i == 3, id],
            )?;
        }
        let page = |id| db.search(Filter::History, "match", 1, true, Some(midnight), (id, 2));
        assert_eq!(page(None)?, [6, 5]);
        assert_eq!(page(Some(5))?, [3, 2]);
        let selected = [5, 2].into_iter().collect();
        db.favorite_selection(&selected, true)?;
        assert!(db.all_starred(&selected)?);
        assert_eq!(page(None)?, [6, 3]);
        db.favorite_selection(&selected, false)?;
        assert!(page(Some(2))?.is_empty());
        assert_eq!(
            db.search(
                Filter::Favorites,
                "match",
                1,
                true,
                Some(midnight),
                (None, 2)
            )?,
            [4]
        );
        Ok(())
    }
    #[test]
    fn live_history() -> Result<()> {
        let db = Store::open(Path::new(":memory:"))?;
        let all = || db.search(Filter::History, "", 0, false, None, (None, 100));
        assert!(all()?.is_empty());
        let text = format!("{}\r\n结尾🦀", "a".repeat(300));
        let a = db.capture(Capture::text(text.clone()), "记事本")?;
        db.mark(a)?;
        let b = db.capture(Capture::text("other".into()), "Browser")?;
        assert_eq!(all()?, [b, a]);
        assert_eq!(db.capture(Capture::text(text.clone()), "编辑器")?, a);
        assert_eq!(all()?, [a, b]);
        assert_eq!(
            db.search(Filter::Favorites, "结尾", 1, false, None, (None, 100))?,
            [a]
        );
        assert_eq!(
            db.search(Filter::History, "browser", 0, true, None, (None, 100))?,
            [b]
        );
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
