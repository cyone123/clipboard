use crate::store::Store;
use rusqlite::{Connection, Result};
use std::{os::windows::ffi::OsStrExt, path::Path, ptr::null_mut};
use windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;

pub const MIB: u64 = 1024 * 1024;
pub const FIELDS: [(&str, usize, usize); 4] = [
    ("history_limit", 5000, 100000),
    ("image_budget", 1024, 102400),
    ("single_image", 25, 100),
    ("retention", 0, 36500),
];
pub fn available(db: &Connection) -> Option<u64> {
    let dir = Path::new(db.path()?).parent()?;
    let path: Vec<u16> = dir.as_os_str().encode_wide().chain([0]).collect();
    let mut bytes = 0;
    (unsafe { GetDiskFreeSpaceExW(path.as_ptr(), &mut bytes, null_mut(), null_mut()) } != 0)
        .then_some(bytes)
}
pub fn image_check(db: &Connection, size: usize) -> std::result::Result<(), String> {
    let limit = db
        .query_row(
            "SELECT enabled FROM preferences WHERE name='single_image'",
            [],
            |r| r.get::<_, u64>(0),
        )
        .unwrap_or(25);
    if size as u64 > limit * MIB {
        return Err(format!("图片超过单图 {limit} MiB 上限"));
    }
    if available(db).is_some_and(|free| free < (100 * MIB).max(size as u64 * 3)) {
        return Err("磁盘空间不足，未保存新图片".into());
    }
    Ok(())
}
pub struct Usage {
    pub count: usize,
    pub stars: usize,
    pub images: u64,
    pub pinned: u64,
    pub queued: u64,
    pub total: u64,
    pub free: Option<u64>,
}
impl Store {
    pub fn limits(&self) -> [usize; 4] {
        FIELDS.map(|(key, default, max)| self.option(key, default, max + 1))
    }
    pub fn usage(&self) -> Result<Usage> {
        let (count, stars, images, pinned) = self.db.query_row(
            "SELECT count(*),count(*) FILTER(WHERE favorite),coalesce(sum(length(png)),0),
             coalesce(sum(length(png)) FILTER(WHERE favorite),0)
             FROM history JOIN content USING(digest) WHERE removed=0",
            [],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
        )?;
        let queued = self.db.query_row(
            "SELECT coalesce(sum(length(png)),0) FROM snapshots JOIN content USING(digest)",
            [],
            |r| r.get(0),
        )?;
        let total=self.db.query_row("SELECT (page_count-freelist_count)*page_size FROM pragma_page_count,pragma_freelist_count,pragma_page_size",[],|r|r.get(0))?;
        Ok(Usage {
            count,
            stars,
            images,
            pinned,
            queued,
            total,
            free: available(&self.db),
        })
    }
    pub fn apply_limits(&self, values: [usize; 4]) -> Result<()> {
        let tx = self.db.unchecked_transaction()?;
        for ((key, _, max), value) in FIELDS.into_iter().zip(values) {
            if value > max || value == 0 && key != "retention" {
                return Err(rusqlite::Error::InvalidQuery);
            }
            self.save_option(key, value)?;
        }
        self.trim_in()?;
        tx.commit()
    }
    pub fn trim(&self) -> Result<usize> {
        let tx = rusqlite::Transaction::new_unchecked(
            &self.db,
            rusqlite::TransactionBehavior::Immediate,
        )?;
        let count = self.trim_in()?;
        tx.commit()?;
        Ok(count)
    }
    pub fn trim_in(&self) -> Result<usize> {
        let [limit, budget, _, days] = self.limits();
        // Eviction is local. Never turn it into a synchronized delete or erase undo entries.
        self.db.execute_batch(
            "CREATE TEMP TABLE IF NOT EXISTS expired(id INTEGER PRIMARY KEY); DELETE FROM expired;",
        )?;
        if days > 0 {
            self.db.execute("INSERT INTO expired SELECT id FROM history WHERE favorite=0 AND removed=0 AND captured*1000+millis < (unixepoch('subsec')-86400*?)*1000",[days])?;
        }
        self.db.execute("INSERT OR IGNORE INTO expired SELECT id FROM history WHERE favorite=0 AND removed=0 ORDER BY captured DESC,millis DESC,revision DESC,id DESC LIMIT -1 OFFSET ?",[limit])?;
        self.db.execute("INSERT INTO expired SELECT id FROM (
            SELECT id,favorite,sum(length(png)) OVER(ORDER BY favorite DESC,captured DESC,millis DESC,revision DESC,id DESC) AS used
            FROM history JOIN content USING(digest) WHERE removed=0 AND png IS NOT NULL AND id NOT IN expired
            ) WHERE favorite=0 AND used>?",[budget as u64*MIB])?;
        self.db.execute(
            "INSERT OR IGNORE INTO local_evicted SELECT digest FROM history WHERE id IN expired",
            [],
        )?;
        self.db
            .execute("DELETE FROM history WHERE id IN expired", [])
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::store::{Capture, Payload};
    #[test]
    fn unpin_can_evict_a_different_record() -> Result<()> {
        let s = Store::open(Path::new(":memory:"))?;
        s.apply_limits([1, 1024, 25, 0])?;
        let first = s.capture(Capture::text("first".into()), "test")?;
        let second = s.capture(Capture::text("second".into()), "test")?;
        assert!(s.payload(first).is_err());
        s.toggle(second)?;
        let third = s.capture(Capture::text("third".into()), "test")?;
        s.db.execute("UPDATE history SET captured=1 WHERE id=?", [third])?;
        assert_eq!(s.toggle(second)?, 1);
        assert!(s.payload(third).is_err() && s.payload(second).is_ok());
        Ok(())
    }
    #[test]
    fn retention_and_pins() -> Result<()> {
        let s = Store::open(Path::new(":memory:"))?;
        let copy = |v: &str| s.capture(Capture::text(v.into()), "app");
        assert_eq!(s.limits(), [5000, 1024, 25, 0]);
        let old = copy("old")?;
        let renewed = copy("renewed")?;
        let pinned = copy("star")?;
        s.mark(pinned)?;
        s.db.execute("UPDATE history SET captured=unixepoch()-86400*9", [])?;
        assert_eq!(copy("renewed")?, renewed);
        s.apply_limits([5000, 1, 25, 7])?;
        assert!(s.payload(old).is_err() && s.payload(renewed).is_ok() && s.payload(pinned).is_ok());
        let image = |n| {
            s.capture(
                Capture {
                    data: Payload::Png(vec![n; 1100000]),
                    detail: String::new(),
                    thumb: Some(vec![]),
                },
                "app",
            )
        };
        s.apply_limits([5000, 4, 25, 7])?;
        let star = image(1)?;
        s.mark(star)?;
        let queued = image(2)?;
        let snap = s.enqueue(&[queued])?[0];
        s.db.execute_batch(include_str!("lan/schema.sql"))?;
        s.db.execute("DELETE FROM r_pending", [])?;
        s.apply_limits([1, 1, 25, 7])?;
        assert!(s.payload(queued).is_err() && s.payload(snap).is_ok() && s.payload(star).is_ok());
        assert!(s.usage()?.pinned > MIB);
        assert_eq!(
            s.db.query_row("SELECT count(*) FROM r_pending", [], |r| r
                .get::<_, usize>(0))?,
            0
        );
        Ok(())
    }
}
