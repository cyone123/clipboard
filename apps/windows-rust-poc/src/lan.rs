use crate::Command;
use async_channel::Sender;
use std::{
    io::{self, BufRead, BufReader, Write},
    process::{Child, Stdio},
};
use windows_sys::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;

#[derive(Default)]
pub struct Lan(Option<Child>);

impl Lan {
    pub fn start(&mut self, show: bool, tx: Sender<Command>) -> io::Result<()> {
        if let Some(child) = &mut self.0
            && child.try_wait()?.is_some()
        {
            self.0 = None;
        }
        if self.0.is_none() {
            let folder = std::env::current_exe()?.with_file_name("sync");
            let mut child = std::process::Command::new(folder.join("Clip.Sync.exe"))
                .current_dir(folder)
                .arg("--host")
                .stdin(Stdio::piped())
                .stdout(Stdio::piped())
                .spawn()?;
            let output = child.stdout.take().unwrap();
            std::thread::spawn(move || {
                for line in BufReader::new(output).lines().map_while(Result::ok) {
                    let command = match line.as_str() {
                        "refresh" => Command::Synced,
                        "error" => Command::Status("LAN 启动失败，请检查同步设置和端口".into()),
                        line => match line.strip_prefix("live ").and_then(|s| s.parse().ok()) {
                            Some(id) => Command::Live(id),
                            None => continue,
                        },
                    };
                    if tx.try_send(command).is_err() {
                        break;
                    }
                }
            });
            self.0 = Some(child);
        }
        if show {
            let child = self.0.as_mut().unwrap();
            unsafe {
                AllowSetForegroundWindow(child.id());
            }
            child.stdin.as_mut().unwrap().write_all(b"open\n")?;
        }
        Ok(())
    }

    pub fn stop(mut self) {
        if let Some(mut child) = self.0.take() {
            drop(child.stdin.take());
            let _ = child.wait();
        }
    }
}
