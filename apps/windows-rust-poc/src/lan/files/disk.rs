use super::*;
use std::{
    fs::{File, OpenOptions},
    os::windows::{
        ffi::OsStrExt,
        fs::{MetadataExt, OpenOptionsExt},
    },
    ptr::null_mut,
};
use unicode_normalization::UnicodeNormalization;
use windows_sys::Win32::Storage::FileSystem::*;

pub fn validate(items: &[Entry], id: &str, retry: Option<&str>) -> Result<Value> {
    ensure!(
        (1..=10000).contains(&items.len()) && valid(id, 32) && retry.is_none_or(|s| valid(s, 32))
    );
    let mut paths = HashMap::new();
    let mut ids = HashSet::new();
    let mut roots = vec![];
    let (mut files, mut unknown, mut total, mut budget) = (0, 0, 0u64, 0);
    let mut h = Sha256::new();
    for e in items {
        let i = &e.item;
        ensure!(
            valid(&i.id, 32)
                && ids.insert(&i.id)
                && paths.insert(i.path.as_str(), i.kind.as_str()).is_none()
        );
        ensure!(i.path.encode_utf16().count() <= 4096 && unicode_normalization::is_nfc(&i.path));
        for (depth, s) in i.path.split('/').enumerate() {
            ensure!(
                depth < 32
                    && (1..=255).contains(&s.encode_utf16().count())
                    && !matches!(s, "." | "..")
                    && !s.chars().any(|c| c.is_control() || matches!(c, '\\' | ':'))
            );
        }
        if !i.path.contains('/') && roots.len() < 16 {
            roots.push(&i.path);
        }
        if i.kind == "directory" {
            ensure!(i.size.is_none())
        } else {
            ensure!(i.kind == "file");
            files += 1;
            if let Some(n) = i.size {
                total = total.checked_add(n).context("size")?;
                ensure!(total <= i64::MAX as u64)
            } else {
                unknown += 1
            }
        }
        let line = format!(
            "{}\t{}\t{}\t{}\n",
            i.id,
            i.kind,
            b64(&i.path),
            i.size.map_or_else(|| "?".into(), |n| n.to_string())
        );
        budget += line.len();
        ensure!(budget <= 8 * 1024 * 1024);
        h.update(line);
    }
    for e in items {
        if let Some((parent, _)) = e.item.path.rsplit_once('/') {
            ensure!(paths.get(parent) == Some(&"directory"))
        }
    }
    Ok(
        json!({"id":id,"digest":hex::encode(h.finalize()),"count":items.len(),"files":files,"directories":items.len()-files,"knownBytes":total,"unknownFiles":unknown,"roots":roots,"retryOf":retry}),
    )
}

fn checked(path: &Path) -> Result<fs::Metadata> {
    ensure!(path.is_absolute());
    for p in path.ancestors() {
        ensure!(
            fs::symlink_metadata(p)?.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0,
            "不能传输或写入链接、联接点"
        );
    }
    Ok(fs::metadata(path)?)
}
fn visit(path: PathBuf, name: String, entries: &mut Vec<Entry>) -> Result<()> {
    ensure!(
        entries.len() < 10000 && name.split('/').count() <= 32,
        "目录超过 32 层或 10000 项"
    );
    let m = checked(&path)?;
    let dir = m.is_dir();
    ensure!(dir || m.is_file());
    let mut e = Entry::new(Item {
        id: random(16),
        kind: if dir { "directory" } else { "file" }.into(),
        path: name.clone(),
        size: (!dir).then_some(m.len()),
    });
    e.local = Some(path.clone());
    e.modified = m.last_write_time();
    entries.push(e);
    if dir {
        for child in fs::read_dir(path)? {
            let child = child?;
            visit(
                child.path(),
                format!(
                    "{name}/{}",
                    child
                        .file_name()
                        .to_str()
                        .context("文件名无效")?
                        .nfc()
                        .collect::<String>()
                ),
                entries,
            )?;
        }
    }
    Ok(())
}
pub fn scan(paths: Vec<PathBuf>) -> Result<Vec<Entry>> {
    let mut entries = vec![];
    for path in paths {
        let name = path
            .file_name()
            .and_then(|s| s.to_str())
            .context("请选择文件或普通文件夹")?
            .nfc()
            .collect();
        visit(path, name, &mut entries)?;
    }
    validate(&entries, &random(16), None).context("存在重名、非法路径或清单过大")?;
    Ok(entries)
}
pub fn retry(old: Vec<Entry>) -> Result<Vec<Entry>> {
    let mut keep = HashSet::new();
    for e in old.iter().filter(|e| e.state != "saved") {
        let mut path = e.item.path.as_str();
        loop {
            keep.insert(path.to_owned());
            let Some((parent, _)) = path.rsplit_once('/') else {
                break;
            };
            path = parent;
        }
    }
    let mut entries = vec![];
    for e in old.into_iter().filter(|e| keep.contains(&e.item.path)) {
        let m = checked(e.local.as_deref().context("源文件已不可用")?)?;
        ensure!(m.is_dir() == (e.item.kind == "directory"));
        let mut new = Entry::new(e.item);
        new.local = e.local;
        new.modified = m.last_write_time();
        if m.is_file() {
            new.item.size = Some(m.len())
        }
        entries.push(new)
    }
    ensure!(!entries.is_empty());
    Ok(entries)
}
pub fn source(e: &Entry) -> Result<File> {
    let path = e.local.as_ref().context("source")?;
    checked(path)?;
    let f = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    let m = f.metadata()?;
    ensure!(
        m.is_file()
            && m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0
            && Some(m.len()) == e.item.size
            && m.last_write_time() == e.modified,
        "源文件已变化，请重新选择"
    );
    Ok(f)
}
fn safe(name: &str) -> String {
    let s = name.replace(['<', '>', '"', ':', '|', '?', '*'], "_");
    let s = s.trim_end_matches([' ', '.']);
    let stem = s.split('.').next().unwrap().trim_end().to_uppercase();
    if s.is_empty()
        || matches!(
            stem.as_str(),
            "NUL" | "AUX" | "PRN" | "CON" | "CONIN$" | "CONOUT$"
        )
        || ["COM", "LPT"].iter().any(|p| {
            stem.strip_prefix(p)
                .is_some_and(|n| n.chars().count() == 1 && "0123456789¹²³".contains(n))
        })
    {
        format!("_{s}")
    } else {
        s.to_owned()
    }
}
fn unique(parent: &Path, name: &str, taken: &mut HashSet<String>) -> Result<PathBuf> {
    let name = safe(name);
    for n in 0..=10000 {
        let mut s = name.clone();
        if n > 0 {
            let index = s.rfind('.').filter(|i| *i > 0).unwrap_or(s.len());
            let suffix = format!(" ({n})");
            let mut base = s[..index].to_owned();
            let ext = if s[index..].encode_utf16().count() < 128 {
                &s[index..]
            } else {
                ""
            };
            while base.encode_utf16().count() + suffix.len() + ext.encode_utf16().count() > 255 {
                base.pop();
            }
            s = format!("{base}{suffix}{ext}");
        }
        while s.encode_utf16().count() > 255 {
            s.pop();
        }
        let p = parent.join(&s);
        if !p.try_exists()? && taken.insert(p.to_string_lossy().to_uppercase()) {
            return Ok(p);
        }
    }
    bail!("无法分配保存名称")
}
pub fn prepare(job: &mut Job, dir: &Path, reuse: &HashMap<String, PathBuf>) -> Result<()> {
    ensure!(checked(dir)?.is_dir());
    let mut free = 0;
    let wide: Vec<_> = dir.as_os_str().encode_wide().chain([0]).collect();
    ensure!(
        unsafe { GetDiskFreeSpaceExW(wide.as_ptr(), &mut free, null_mut(), null_mut()) } != 0
            && free >= job.total(),
        "目标空间不足"
    );
    drop(Temp::new(&dir.join("probe"))?);
    let mut order: Vec<_> = (0..job.entries.len()).collect();
    order.sort_by_key(|&i| job.entries[i].item.path.matches('/').count());
    let mut dirs = HashMap::from([(String::new(), dir.to_owned())]);
    let mut taken = HashSet::new();
    // Resolve the complete mapping before changing the job or its directory tree.
    let mut plans = Vec::new();
    for i in order {
        let e = &job.entries[i];
        let (parent, name) = e.item.path.rsplit_once('/').unwrap_or(("", &e.item.path));
        let parent = dirs.get(parent).context("directory")?;
        let folder = e.item.kind == "directory";
        let mut create = false;
        let path = if folder
            && let Some(p) = reuse.get(&e.item.path)
            && p.parent() == Some(parent)
            && p.exists()
        {
            ensure!(checked(p)?.is_dir() && taken.insert(p.to_string_lossy().to_uppercase()));
            p.clone()
        } else {
            let p = unique(parent, name, &mut taken)?;
            create = folder;
            p
        };
        if folder {
            dirs.insert(e.item.path.clone(), path.clone());
        }
        plans.push((i, path, create));
    }
    let mut created = Vec::new();
    for (_, path, create) in &plans {
        if *create {
            if let Err(error) = fs::create_dir(path) {
                for p in created.into_iter().rev() {
                    let _ = fs::remove_dir(p);
                }
                return Err(error.into());
            }
            created.push(path);
        }
    }
    for (i, path, _) in plans {
        let e = &mut job.entries[i];
        if e.item.kind == "directory" {
            e.state = "saved".into();
        }
        e.local = Some(path);
    }
    job.folder = Some(dir.to_owned());
    Ok(())
}

pub struct Temp {
    pub file: Option<tokio::fs::File>,
    pub path: PathBuf,
    target: PathBuf,
}
impl Temp {
    pub fn new(target: &Path) -> Result<Self> {
        let dir = target.parent().context("directory")?;
        checked(dir)?;
        let path = dir.join(format!(".clip-{}.part", random(16)));
        let f = OpenOptions::new()
            .share_mode(0)
            .create_new(true)
            .write(true)
            .open(&path)?;
        Ok(Self {
            file: Some(tokio::fs::File::from_std(f)),
            path,
            target: target.to_owned(),
        })
    }
    pub fn publish(mut self) -> Result<()> {
        self.file.take();
        checked(self.target.parent().context("directory")?)?;
        // MoveFileW never replaces a file created after the invitation was accepted.
        let wide = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<u16>>();
        if unsafe { MoveFileW(wide(&self.path).as_ptr(), wide(&self.target).as_ptr()) } == 0 {
            return Err(std::io::Error::last_os_error().into());
        }
        Ok(())
    }
}
impl Drop for Temp {
    fn drop(&mut self) {
        self.file.take();
        let _ = fs::remove_file(&self.path);
    }
}
pub fn cleanup(path: &Path) {
    if let Some(name) = path
        .file_name()
        .and_then(|s| s.to_str())
        .and_then(|s| s.strip_prefix(".clip-"))
        .and_then(|s| s.strip_suffix(".part"))
        && valid(name, 32)
        && checked(path).is_ok()
    {
        let _ = fs::remove_file(path);
    }
}
