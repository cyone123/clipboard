use crate::store::{Capture, Payload};
use image::{
    DynamicImage, ImageDecoder, ImageFormat,
    codecs::{bmp::BmpDecoder, png::PngDecoder},
};
use std::{
    io::{self, Cursor},
    ptr, thread,
    time::Duration,
};
use windows_sys::{
    Win32::{
        Foundation::*,
        System::{DataExchange::*, Memory::*, Threading::*},
        UI::WindowsAndMessaging::*,
    },
    core::w,
};

const TEXT: u32 = 13;
const DIB: u32 = 8;
const DIBV5: u32 = 17;
const MAX_IMAGE: usize = 160 * 1024 * 1024;

struct Open;
impl Open {
    fn acquire(hwnd: HWND) -> io::Result<Self> {
        for delay in [0, 5, 10, 20, 40, 80] {
            if delay > 0 {
                thread::sleep(Duration::from_millis(delay));
            }
            if unsafe { OpenClipboard(hwnd) } != 0 {
                return Ok(Self);
            }
        }
        Err(io::Error::last_os_error())
    }
    fn bytes(&self, format: u32, max: usize) -> Option<Vec<u8>> {
        unsafe {
            let h = GetClipboardData(format);
            if h.is_null() {
                return None;
            }
            let len = GlobalSize(h);
            if len == 0 || len > max {
                return None;
            }
            let p = GlobalLock(h);
            if p.is_null() {
                return None;
            }
            let data = std::slice::from_raw_parts(p.cast::<u8>(), len).to_vec();
            GlobalUnlock(h);
            Some(data)
        }
    }
    fn put(&self, format: u32, bytes: &[u8]) -> io::Result<()> {
        unsafe {
            let h = GlobalAlloc(GMEM_MOVEABLE, bytes.len());
            if h.is_null() {
                return Err(io::Error::last_os_error());
            }
            let p = GlobalLock(h);
            if !p.is_null() {
                ptr::copy_nonoverlapping(bytes.as_ptr(), p.cast(), bytes.len());
                GlobalUnlock(h);
                if !SetClipboardData(format, h).is_null() {
                    return Ok(());
                }
            }
            let error = io::Error::last_os_error();
            GlobalFree(h);
            Err(error)
        }
    }
}
impl Drop for Open {
    fn drop(&mut self) {
        unsafe {
            CloseClipboard();
        }
    }
}

fn source_name(owner: HWND) -> String {
    unsafe {
        let mut pid = 0;
        GetWindowThreadProcessId(owner, &mut pid);
        let process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if !process.is_null() {
            let mut buf = [0u16; 1024];
            let mut len = buf.len() as u32;
            let ok = QueryFullProcessImageNameW(process, 0, buf.as_mut_ptr(), &mut len);
            CloseHandle(process);
            if ok != 0 {
                let name = String::from_utf16_lossy(&buf[..len as usize]);
                return name
                    .rsplit('\\')
                    .next()
                    .unwrap()
                    .trim_end_matches(".exe")
                    .to_owned();
            }
        }
    }
    "Windows".into()
}

fn decode(mut decoder: impl ImageDecoder) -> image::ImageResult<DynamicImage> {
    let (w, h) = decoder.dimensions();
    if u64::from(w) * u64::from(h) > 40_000_000 {
        return Err(image::ImageError::Limits(
            image::error::LimitError::from_kind(image::error::LimitErrorKind::DimensionError),
        ));
    }
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(16384);
    limits.max_image_height = Some(16384);
    limits.max_alloc = Some(192 * 1024 * 1024);
    decoder.set_limits(limits)?;
    DynamicImage::from_decoder(decoder)
}
fn encode(img: &DynamicImage, format: ImageFormat) -> image::ImageResult<Vec<u8>> {
    let mut buf = Cursor::new(Vec::new());
    img.write_to(&mut buf, format)?;
    Ok(buf.into_inner())
}
fn picture(bytes: Vec<u8>, dib: bool) -> image::ImageResult<Capture> {
    let img = if dib {
        decode(BmpDecoder::new_without_file_header(Cursor::new(&bytes))?)?
    } else {
        decode(PngDecoder::new(Cursor::new(&bytes))?)?
    };
    let png = if dib {
        encode(&img, ImageFormat::Png)?
    } else {
        bytes
    };
    let thumb = encode(&img.thumbnail(384, 240), ImageFormat::Png)?;
    let detail = format!(
        "{} × {} · PNG · {:.1} KB",
        img.width(),
        img.height(),
        png.len() as f32 / 1024.
    );
    Ok(Capture {
        data: Payload::Png(png),
        thumb: Some(thumb),
        detail,
    })
}
fn png_format() -> u32 {
    unsafe { RegisterClipboardFormatW(w!("PNG")) }
}

pub fn read(hwnd: HWND) -> io::Result<Option<(Capture, String)>> {
    let open = Open::acquire(hwnd)?;
    let owner = unsafe { GetClipboardOwner() };
    if owner == hwnd {
        return Ok(None);
    }
    let exclude =
        unsafe { RegisterClipboardFormatW(w!("ExcludeClipboardContentFromMonitorProcessing")) };
    let allow = unsafe { RegisterClipboardFormatW(w!("CanIncludeInClipboardHistory")) };
    if unsafe { IsClipboardFormatAvailable(exclude) != 0 }
        || (unsafe { IsClipboardFormatAvailable(allow) != 0 }
            && !open
                .bytes(allow, 64)
                .is_some_and(|b| b.starts_with(&1u32.to_le_bytes())))
    {
        return Ok(None);
    }
    let source = source_name(owner);
    for format in [
        png_format(),
        unsafe { RegisterClipboardFormatW(w!("image/png")) },
        DIBV5,
        DIB,
    ] {
        let dib = format == DIB || format == DIBV5;
        let ceiling = if dib { MAX_IMAGE } else { 100 * 1024 * 1024 };
        if let Some(bytes) = open.bytes(format, ceiling) {
            drop(open);
            return picture(bytes, dib)
                .map(|c| Some((c, source)))
                .map_err(io::Error::other);
        }
    }
    let Some(bytes) = open.bytes(TEXT, 16 * 1024 * 1024) else {
        return Ok(None);
    };
    drop(open);
    let wide: Vec<_> = bytes
        .chunks_exact(2)
        .map(|v| u16::from_le_bytes([v[0], v[1]]))
        .take_while(|&v| v != 0)
        .collect();
    let text = String::from_utf16_lossy(&wide);
    Ok((!text.trim().is_empty()).then(|| (Capture::text(text), source)))
}

pub fn write(hwnd: HWND, payload: Payload) -> io::Result<u32> {
    // Prepare every representation before taking the system clipboard lock.
    let formats = match payload {
        Payload::Text(text) => vec![(
            TEXT,
            text.encode_utf16()
                .chain([0])
                .flat_map(u16::to_le_bytes)
                .collect(),
        )],
        Payload::Png(png) => {
            let img = decode(PngDecoder::new(Cursor::new(&png)).map_err(io::Error::other)?)
                .map_err(io::Error::other)?;
            let mut bmp = encode(&DynamicImage::ImageRgb8(img.into_rgb8()), ImageFormat::Bmp)
                .map_err(io::Error::other)?;
            bmp.drain(..14);
            vec![(png_format(), png), (DIB, bmp)]
        }
    };
    let open = Open::acquire(hwnd)?;
    if unsafe { EmptyClipboard() } == 0 {
        return Err(io::Error::last_os_error());
    }
    for (format, bytes) in formats {
        open.put(format, &bytes)?;
    }
    drop(open);
    Ok(unsafe { GetClipboardSequenceNumber() })
}

pub fn owns(hwnd: HWND, seq: u32) -> bool {
    unsafe { GetClipboardOwner() == hwnd && GetClipboardSequenceNumber() == seq }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows_sys::Win32::System::StationsAndDesktops::*;

    // A separate process and a private window station keep this off WinSta0's clipboard.
    #[test]
    fn isolated_windows_clipboard() {
        const CHILD: &str = "CLIP_TEST_PRIVATE_STATION";
        if std::env::var_os(CHILD).is_none() {
            let result = std::process::Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    "clipboard::tests::isolated_windows_clipboard",
                    "--nocapture",
                ])
                .env(CHILD, "1")
                .output()
                .unwrap();
            assert!(
                result.status.success(),
                "{}",
                String::from_utf8_lossy(&result.stderr)
            );
            return;
        }
        unsafe {
            let original = GetProcessWindowStation();
            let name: Vec<u16> = format!("ClipTest-{}", std::process::id())
                .encode_utf16()
                .chain([0])
                .collect();
            let station = CreateWindowStationW(name.as_ptr(), 0, GENERIC_ALL, ptr::null());
            assert!(!station.is_null(), "{:?}", io::Error::last_os_error());
            assert_ne!(station, original);
            assert_ne!(SetProcessWindowStation(station), 0);
            let desktop = CreateDesktopW(
                w!("ClipTest"),
                ptr::null(),
                ptr::null(),
                0,
                GENERIC_ALL,
                ptr::null(),
            );
            assert!(!desktop.is_null(), "{:?}", io::Error::last_os_error());
            assert_ne!(SetThreadDesktop(desktop), 0);
            assert_eq!(GetProcessWindowStation(), station);
            assert_eq!(GetThreadDesktop(GetCurrentThreadId()), desktop);
            let window = || {
                CreateWindowExW(
                    0,
                    w!("STATIC"),
                    ptr::null(),
                    0,
                    0,
                    0,
                    0,
                    0,
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null(),
                )
            };
            let a = window();
            let b = window();
            assert!(!a.is_null() && !b.is_null());
            assert_ne!(AddClipboardFormatListener(b), 0);
            let text = "  第一行\r\n🦀\t  ";
            let seq = write(a, Payload::Text(text.into())).unwrap();
            assert!(owns(a, seq));
            let mut msg = MSG::default();
            for _ in 0..30 {
                if PeekMessageW(
                    &mut msg,
                    b,
                    WM_CLIPBOARDUPDATE,
                    WM_CLIPBOARDUPDATE,
                    PM_REMOVE,
                ) != 0
                {
                    break;
                }
                thread::sleep(Duration::from_millis(10));
            }
            assert_eq!(msg.message, WM_CLIPBOARDUPDATE);
            assert!(read(a).unwrap().is_none());
            let (capture, _) = read(b).unwrap().unwrap();
            assert!(matches!(capture.data,Payload::Text(ref t) if t==text));
            let open = Open::acquire(a).unwrap();
            assert_ne!(EmptyClipboard(), 0);
            open.put(TEXT, &[65, 0, 0, 0]).unwrap();
            open.put(
                RegisterClipboardFormatW(w!("CanIncludeInClipboardHistory")),
                &0u32.to_le_bytes(),
            )
            .unwrap();
            drop(open);
            assert!(read(b).unwrap().is_none());
            let img = DynamicImage::ImageRgb8(image::RgbImage::from_pixel(
                17,
                9,
                image::Rgb([0, 128, 200]),
            ));
            let png = encode(&img, ImageFormat::Png).unwrap();
            write(b, Payload::Png(png.clone())).unwrap();
            let (capture, _) = read(a).unwrap().unwrap();
            let db = crate::Store::open(std::path::Path::new(":memory:")).unwrap();
            let id = db.capture(capture, "Test").unwrap();
            assert!(db.item(id).unwrap().picture.is_some());
            assert!(matches!(db.payload(id).unwrap(),Payload::Png(t) if t==png));
            let dib = Open::acquire(a).unwrap().bytes(DIB, MAX_IMAGE).unwrap();
            let capture = picture(dib, true).unwrap();
            assert!(capture.detail.starts_with("17 × 9"));
            // Capture on the real worker thread, reopen the file, write back,
            // then let a native multiline EDIT control consume the clipboard.
            let path = std::env::temp_dir().join(format!(
                "clip-test-{}-{}.sqlite3",
                std::process::id(),
                seq
            ));
            let mut run = |job| {
                let (jobs, rx) = async_channel::unbounded();
                let (tx, results) = async_channel::unbounded();
                let store = crate::Store::open(&path).unwrap();
                jobs.try_send(job).unwrap();
                drop(jobs);
                let owner = b as usize;
                let worker = thread::spawn(move || crate::worker(store, owner, rx, tx));
                for _ in 0..500 {
                    if worker.is_finished() {
                        break;
                    }
                    // Process synchronous ownership messages sent by EmptyClipboard.
                    PeekMessageW(&mut msg, ptr::null_mut(), 0, 0, PM_NOREMOVE);
                    thread::sleep(Duration::from_millis(5));
                }
                assert!(worker.is_finished());
                worker.join().unwrap();
                results.try_recv().unwrap()
            };
            let seq = write(a, Payload::Text(text.into())).unwrap();
            let crate::Command::Recorded(id) = run(crate::Job::Read(seq)) else {
                panic!("no record")
            };
            write(a, Payload::Text("替换内容".into())).unwrap();
            let crate::Command::Written(Ok(seq)) = run(crate::Job::Write(id)) else {
                panic!("no write")
            };
            assert!(owns(b, seq));
            let edit = CreateWindowExW(
                0,
                w!("EDIT"),
                ptr::null(),
                ES_MULTILINE as u32,
                0,
                0,
                320,
                120,
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null(),
            );
            assert!(!edit.is_null());
            SendMessageW(edit, WM_PASTE, 0, 0);
            let mut buf = [0u16; 128];
            let n = GetWindowTextW(edit, buf.as_mut_ptr(), 128);
            assert_eq!(String::from_utf16_lossy(&buf[..n as usize]), text);
            DestroyWindow(edit);
            std::fs::remove_file(path).unwrap();
            RemoveClipboardFormatListener(b);
            DestroyWindow(a);
            DestroyWindow(b);
        }
    }
}
