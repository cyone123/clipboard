use rusqlite::{Connection, Result, params};
use std::path::Path;

pub struct Store {
    db: Connection,
    sample_epoch: i64,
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
    pub picture: Option<usize>,
    pub favorite: bool,
}

const SAMPLES: &[(&str, &str)] = &[
    ("周五下午三点，在 2 号会议室讨论新版本的交互细节。", "微信"),
    ("山间日落", "照片"),
    (
        "https://learn.microsoft.com/windows/apps/design/",
        "Microsoft Edge",
    ),
    ("cargo build --release --locked", "Windows 终端"),
    ("采购清单：咖啡豆、滤纸、燕麦奶、柠檬", "记事本"),
    ("海岸晨光", "截图工具"),
    ("每周进度 · 完成搜索、收藏和窗口管理", "飞书"),
    (
        "SELECT id, title FROM history ORDER BY id DESC",
        "Visual Studio Code",
    ),
    ("高山湖畔", "照片"),
    ("明早 08:20 出发，记得带上相机和充电器。", "微信"),
    ("#0067C0", "画图"),
    ("设计稿评审意见已整理到共享文档，欢迎补充。", "Teams"),
];

impl Store {
    pub fn open(path: &Path) -> Result<Self> {
        let mut db = Connection::open(path)?;
        let tx = db.transaction()?;
        tx.execute_batch("CREATE TABLE IF NOT EXISTS history(
            id INTEGER PRIMARY KEY, title TEXT NOT NULL, source TEXT NOT NULL,
            picture INTEGER, favorite INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS dismissed(id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS preferences(name TEXT PRIMARY KEY, enabled INTEGER NOT NULL);")?;
        if !tx.query_row("SELECT EXISTS(SELECT 1 FROM history)", [], |r| {
            r.get::<_, bool>(0)
        })? {
            let mut add = tx.prepare("INSERT INTO history VALUES (?1, ?2, ?3, ?4, ?5)")?;
            for n in 0..5000usize {
                let (title, source) = SAMPLES[n % SAMPLES.len()];
                let picture = match n % SAMPLES.len() {
                    1 => Some(0),
                    5 => Some(1),
                    8 => Some(2),
                    _ => None,
                };
                let id = 5000 - n;
                let title = if n < SAMPLES.len() {
                    title.to_owned()
                } else {
                    format!("{title} · {id:04}")
                };
                add.execute(params![id, title, source, picture, n % 7 == 0])?;
            }
        }
        tx.commit()?;
        // Keep simulated capture times stable across redraws and page switches.
        let sample_epoch = db.query_row("SELECT unixepoch()", [], |r| r.get(0))?;
        Ok(Self { db, sample_epoch })
    }

    // Keep only keys in the list. Read the visible records through a cached statement.
    pub fn search(
        &self,
        filter: Filter,
        query: &str,
        kind: usize,
        hide_stars: bool,
        days: usize,
    ) -> Result<Vec<i64>> {
        let mut stmt = self.db.prepare_cached(
            "SELECT id FROM history
            WHERE id NOT IN (SELECT id FROM dismissed) AND (?1=0 OR favorite) AND (?2=0 OR (?2=1 AND picture IS NULL) OR (?2=2 AND picture IS NOT NULL))
            AND (?4=0 OR NOT favorite) AND (?5=0 OR id>5000-480*?5)
            AND (?3='' OR instr(lower(title),?3)>0 OR instr(lower(source),?3)>0)
            ORDER BY id DESC",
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
        self.db
            .prepare_cached(
                "SELECT title, source, picture, favorite,
                strftime('%m-%d %H:%M', ?2 - (5000-id)*180, 'unixepoch', 'localtime')
                FROM history WHERE id=?1",
            )?
            .query_row([id, self.sample_epoch], |r| {
                Ok(Item {
                    id,
                    title: r.get(0)?,
                    source: r.get(1)?,
                    picture: r.get(2)?,
                    favorite: r.get(3)?,
                    time: r.get(4)?,
                })
            })
    }

    pub fn dismiss(&self, ids: &[i64], removed: bool) -> Result<()> {
        let tx = self.db.unchecked_transaction()?;
        for id in ids {
            tx.execute(
                if removed {
                    "INSERT OR IGNORE INTO dismissed VALUES (?)"
                } else {
                    "DELETE FROM dismissed WHERE id=?"
                },
                [id],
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
    fn filtered_history_and_undo() -> Result<()> {
        let db = Store::open(Path::new(":memory:"))?;
        assert_eq!(db.search(Filter::History, "", 0, false, 1)?.len(), 480);
        assert_eq!(db.search(Filter::History, "", 1, false, 0)?.len(), 3750);
        assert!(!db.search(Filter::History, "", 0, true, 0)?.contains(&5000));
        let ids = [5000, 4999];
        db.mark(4999)?;
        db.dismiss(&ids, true)?;
        assert_eq!(db.search(Filter::History, "", 0, false, 0)?.len(), 4998);
        assert!(
            !db.search(Filter::Favorites, "", 0, false, 0)?
                .contains(&4999)
        );
        db.dismiss(&ids, false)?;
        assert_eq!(db.search(Filter::Favorites, "", 2, false, 0)?[0], 4999);
        db.save_option("theme", 2)?;
        assert_eq!(db.option("theme", 0, 3), 2);
        Ok(())
    }

    #[test]
    fn fixture_and_filters() -> Result<()> {
        let db = Store::open(Path::new(":memory:"))?;
        let ids = db.search(Filter::History, "", 0, false, 0)?;
        assert_eq!((ids.len(), ids[0], ids[4999]), (5000, 5000, 1));
        assert_eq!(db.search(Filter::History, "", 2, false, 0)?.len(), 1250);
        assert_eq!(
            db.search(Filter::History, "山间日落", 0, false, 0)?[0],
            4999
        );
        assert_eq!(db.search(Filter::History, "CARGO", 0, false, 0)?[0], 4997);
        assert!(
            db.search(Filter::History, "no match!", 0, false, 0)?
                .is_empty()
        );
        db.toggle(4999)?;
        assert_eq!(db.search(Filter::Favorites, "照片", 0, false, 0)?[0], 4999);
        db.set("release", true)?;
        assert!(db.enabled("release")?);
        Ok(())
    }
}
