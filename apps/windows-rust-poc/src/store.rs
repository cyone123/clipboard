use rusqlite::{Connection, Result, params};
use std::path::Path;

pub struct Store(Connection);

#[derive(Clone, Copy, PartialEq, Default)]
pub enum Filter {
    #[default]
    History,
    Favorites,
    Images,
}

pub struct Item {
    pub id: i64,
    pub title: String,
    pub source: String,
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
        Ok(Self(db))
    }

    // Keep only keys in the list. Read the visible records through a cached statement.
    pub fn search(&self, filter: Filter, query: &str) -> Result<Vec<i64>> {
        let mut stmt = self.0.prepare_cached(
            "SELECT id FROM history
            WHERE (?1=0 OR favorite) AND (?2=0 OR picture IS NOT NULL)
            AND (?3='' OR instr(lower(title),?3)>0 OR instr(lower(source),?3)>0)
            ORDER BY id DESC",
        )?;
        stmt.query_map(
            params![
                filter == Filter::Favorites,
                filter == Filter::Images,
                query.trim().to_lowercase()
            ],
            |r| r.get(0),
        )?
        .collect()
    }

    pub fn item(&self, id: i64) -> Result<Item> {
        self.0
            .prepare_cached("SELECT title, source, picture, favorite FROM history WHERE id=?")?
            .query_row([id], |r| {
                Ok(Item {
                    id,
                    title: r.get(0)?,
                    source: r.get(1)?,
                    picture: r.get(2)?,
                    favorite: r.get(3)?,
                })
            })
    }

    pub fn toggle(&self, id: i64) -> Result<()> {
        self.0
            .execute("UPDATE history SET favorite=NOT favorite WHERE id=?", [id])?;
        Ok(())
    }

    pub fn enabled(&self, name: &str) -> Result<bool> {
        self.0.query_row(
            "SELECT coalesce((SELECT enabled FROM preferences WHERE name=?),0)",
            [name],
            |r| r.get(0),
        )
    }

    pub fn set(&self, name: &str, value: bool) -> Result<()> {
        self.0.execute(
            "INSERT OR REPLACE INTO preferences VALUES(?,?)",
            params![name, value],
        )?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fixture_and_filters() -> Result<()> {
        let db = Store::open(Path::new(":memory:"))?;
        let ids = db.search(Filter::History, "")?;
        assert_eq!((ids.len(), ids[0], ids[4999]), (5000, 5000, 1));
        assert_eq!(db.search(Filter::Images, "")?.len(), 1250);
        assert_eq!(db.search(Filter::Images, "山间日落")?[0], 4999);
        assert_eq!(db.search(Filter::History, "CARGO")?[0], 4997);
        assert!(db.search(Filter::History, "no match!")?.is_empty());
        db.toggle(4999)?;
        assert_eq!(db.search(Filter::Favorites, "照片")?[0], 4999);
        db.set("release", true)?;
        assert!(db.enabled("release")?);
        Ok(())
    }
}
