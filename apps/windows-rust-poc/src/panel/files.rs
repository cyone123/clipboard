use super::{settings::group, *};
use crate::lan::{
    Action as Lan,
    files::{self, Action, Entry, Row},
};
#[derive(Default)]
pub(super) struct Page {
    entries: Vec<Entry>,
    peer: String,
    retry: Option<String>,
    detail: Option<String>,
    page: usize,
    more: usize,
    roots: usize,
}
fn size(n: u64) -> String {
    if n < 1024 {
        return format!("{n} B");
    }
    let (div, unit) = if n >= 1 << 30 {
        (1 << 30, "GiB")
    } else if n >= 1 << 20 {
        (1 << 20, "MiB")
    } else {
        (1024, "KiB")
    };
    format!("{:.1} {unit}", n as f64 / div as f64)
}
fn label(state: &str) -> &'static str {
    match state {
        "pending" => "待接受",
        "accepted" => "已接受",
        "transferring" => "传输中",
        "delivered" => "等待保存回执",
        "saved" => "已保存",
        "cancelled" => "已取消",
        "rejected" => "已拒绝",
        "failed" => "失败",
        "expired" => "已过期",
        "partial" => "部分完成",
        "interrupted" => "已中断",
        _ => "准备中",
    }
}
fn hint(p: Palette, s: impl Into<SharedString>) -> Div {
    div().text_size(px(12.)).text_color(p.muted).child(s.into())
}

impl Panel {
    pub fn check_files(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.open_files(w, cx);
        for i in 0..3 {
            self.network.files.rows.push(Row {
                id: i.to_string(),
                peer: "a".repeat(32),
                out: i == 1,
                state: if i == 1 { "accepted" } else { "pending" }.into(),
                name: "传输测试".into(),
                count: 4,
                total: 4096,
                bytes: 512,
                ..Default::default()
            });
        }
    }
    pub(super) fn open_files(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.navigate(true, w, cx);
        self.transfer = Some(Page::default());
        self.error = None;
        self.file_cmd(Action::Clear);
    }
    fn file_cmd(&self, action: Action) {
        let _ = self.tx.try_send(Command::Lan(Lan::File(action)));
    }
    pub fn file_retry(
        &mut self,
        peer: String,
        id: String,
        entries: Vec<Entry>,
        cx: &mut Context<Self>,
    ) {
        if self.transfer.is_some() {
            self.transfer = Some(Page {
                peer,
                entries,
                retry: Some(id),
                ..Default::default()
            });
            cx.notify();
        }
    }
    fn choose_files(&mut self, folders: bool, accept: Option<String>, cx: &mut Context<Self>) {
        if self.picking {
            return;
        }
        self.picking = true;
        self.error = None;
        self.file_cmd(Action::Clear);
        let dialog = cx.prompt_for_paths(PathPromptOptions {
            files: !folders,
            directories: folders,
            multiple: accept.is_none(),
            prompt: Some(
                if accept.is_some() {
                    "选择保存目录"
                } else {
                    "添加到传输"
                }
                .into(),
            ),
        });
        cx.spawn(async move |view, cx| {
            let paths = dialog.await;
            let result = match paths {
                Ok(Ok(Some(paths))) if !paths.is_empty() => {
                    if let Some(id) = accept {
                        let _ = view.update(cx, |this, cx| {
                            this.file_cmd(Action::Accept(id, paths[0].clone()));
                            this.picking = false;
                            cx.notify();
                        });
                        return;
                    }
                    cx.background_executor()
                        .spawn(async move { files::scan(paths) })
                        .await
                        .map_err(|e| e.to_string())
                }
                Ok(Ok(_)) => Ok(Vec::new()),
                _ => Err("无法打开系统文件选择器".into()),
            };
            let _ =
                view.update(cx, |this, cx| {
                    this.picking = false;
                    if let Some(page) = &mut this.transfer {
                        match result {
                            Ok(items) if !items.is_empty() => {
                                if items.len() + page.entries.len() > 10000 {
                                    this.error = Some("每次最多 10000 项".into())
                                } else if items.iter().filter(|e| !e.item.path.contains('/')).any(
                                    |e| page.entries.iter().any(|old| old.item.path == e.item.path),
                                ) {
                                    this.error = Some("有同名项目，请移除后重新选择".into())
                                } else {
                                    page.entries.extend(items);
                                    page.detail = None;
                                    if page.peer.is_empty()
                                        && let Some(peer) = this
                                            .network
                                            .peers
                                            .iter()
                                            .find(|p| p.2)
                                            .or_else(|| this.network.peers.first())
                                    {
                                        page.peer = peer.0.clone()
                                    }
                                }
                            }
                            Err(e) => this.error = Some(e.into()),
                            _ => {}
                        }
                    }
                    cx.notify();
                });
        })
        .detach();
        cx.notify();
    }
    fn file_card(&self, r: &Row, index: usize, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        let peer = self
            .network
            .peers
            .iter()
            .find(|x| x.0 == r.peer)
            .map_or("已移除设备", |x| x.1.as_str());
        let page = self.transfer.as_ref().unwrap();
        let expanded = page.detail.as_ref() == Some(&r.id);
        let id = r.id.clone();
        let key = id.clone();
        let mut card = group(p)
            .py(px(12.))
            .gap(px(7.))
            .child(
                bar()
                    .child(glyph(if r.out { "\u{e898}" } else { "\u{e896}" }).text_color(p.link))
                    .child(div().flex_1().min_w_0().truncate().child(r.name.clone()))
                    .child(
                        div()
                            .text_size(px(12.))
                            .text_color(if matches!(r.state.as_str(), "failed" | "partial") {
                                p.danger
                            } else {
                                p.link
                            })
                            .child(label(&r.state)),
                    ),
            )
            .child(hint(
                p,
                format!(
                    "{} {peer}  ·  {}/{} 项  ·  {} / {}",
                    if r.out { "发往" } else { "来自" },
                    r.done,
                    r.count,
                    size(r.bytes),
                    size(r.total)
                ),
            ));
        if matches!(r.state.as_str(), "accepted" | "transferring" | "delivered") {
            let ratio = if r.total == 0 {
                r.done as f32 / r.count as f32
            } else {
                r.bytes as f32 / r.total as f32
            };
            card = card
                .child(
                    div().h(px(4.)).rounded(px(2.)).bg(p.line).child(
                        div()
                            .h_full()
                            .rounded(px(2.))
                            .bg(p.accent)
                            .w(relative(ratio.min(1.))),
                    ),
                )
                .child(hint(p, format!("{}/s", size(r.speed))));
        }
        if r.retries > 0 || r.manual_resumes > 0 {
            card = card.child(hint(
                p,
                format!("重试 {} 次 · 手动继续 {} 次", r.retries, r.manual_resumes),
            ));
        }
        if let Some(issue) = &r.issue {
            card = card.child(hint(p, issue.clone()));
        }
        let mut actions = bar()
            .child(
                self.button(if expanded { "收起" } else { "明细" }, "", false, w, cx)
                    .on_click(cx.listener(move |this, _, _, cx| {
                        let page = this.transfer.as_mut().unwrap();
                        page.detail = (!expanded).then(|| key.clone());
                        page.page = 0;
                        this.file_cmd(Action::Inspect(
                            if expanded { String::new() } else { key.clone() },
                            0,
                        ));
                        cx.notify();
                    })),
            )
            .child(div().flex_1());
        if !r.out && r.state == "pending" {
            let key = id.clone();
            actions = actions
                .child(self.button("拒绝", "", false, w, cx).on_click(
                    cx.listener(move |this, _, _, _| this.file_cmd(Action::Reject(key.clone()))),
                ))
                .child(
                    self.button("接受并保存…", "", true, w, cx)
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.choose_files(true, Some(id.clone()), cx)
                        })),
                );
        } else if !files::terminal(&r.state) {
            actions = actions.child(self.button("取消传输", "", false, w, cx).on_click(
                cx.listener(move |this, _, _, _| this.file_cmd(Action::Cancel(id.clone()))),
            ));
        } else if r.out && r.state != "saved" {
            actions = actions.child(self.button("重试未成功项", "", false, w, cx).on_click(
                cx.listener(move |this, _, _, _| this.file_cmd(Action::Retry(id.clone()))),
            ));
        } else if let Some(dir) = r.folder.clone() {
            actions = actions.child(
                self.button("打开目录", "", false, w, cx)
                    .on_click(cx.listener(move |_, _, _, cx| cx.open_with_system(&dir))),
            );
        }
        if expanded {
            for (path, state, bytes) in &self.network.files.details {
                card = card.child(
                    bar()
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .text_size(px(12.))
                                .child(path.clone()),
                        )
                        .child(hint(
                            p,
                            format!(
                                "{} · {}",
                                bytes.map(size).unwrap_or_else(|| "—".into()),
                                label(state)
                            ),
                        )),
                );
            }
            if r.count > 20 {
                let mut nav = bar().child(hint(
                    p,
                    format!("{}/{} 页", page.page + 1, r.count.div_ceil(20)),
                ));
                for (text, next) in [
                    ("上一页", page.page.checked_sub(1)),
                    (
                        "下一页",
                        (page.page + 1 < r.count.div_ceil(20)).then_some(page.page + 1),
                    ),
                ] {
                    if let Some(next) = next {
                        let key = r.id.clone();
                        nav = nav.child(self.button(text, "", false, w, cx).on_click(cx.listener(
                            move |this, _, _, cx| {
                                this.transfer.as_mut().unwrap().page = next;
                                this.file_cmd(Action::Inspect(key.clone(), next));
                                cx.notify();
                            },
                        )));
                    }
                }
                card = card.child(nav);
            }
        }
        card.child(div().id(("transfer-actions", index)).child(actions))
    }
    pub(super) fn file_page(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        let page = self.transfer.as_ref().unwrap();
        let mut body = stack()
            .id("files-scroll")
            .flex_1()
            .min_h_0()
            .overflow_y_scroll()
            .gap(px(10.));
        let title = bar()
            .child(
                self.tool("file-back", "\u{e72b}", "返回历史", w, cx)
                    .on_click(cx.listener(|this, _, w, cx| this.navigate(false, w, cx))),
            )
            .child(heading("文件传输"));
        if !self.network.enabled || self.network.peers.is_empty() {
            body = body.child(
                group(p)
                    .py(px(16.))
                    .gap(px(12.))
                    .child("开启局域网同步，并与接收设备配对后即可传输。")
                    .child(
                        self.button("同步设置", "\u{e895}", true, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.open_lan(w, cx))),
                    ),
            );
        } else if page.retry.is_none() && !self.picking {
            body = body.child(
                bar()
                    .child(
                        self.button("添加文件", "\u{e710}", page.entries.is_empty(), w, cx)
                            .on_click(
                                cx.listener(|this, _, _, cx| this.choose_files(false, None, cx)),
                            ),
                    )
                    .child(
                        self.button("添加文件夹", "\u{e8b7}", false, w, cx)
                            .on_click(
                                cx.listener(|this, _, _, cx| this.choose_files(true, None, cx)),
                            ),
                    ),
            );
        }
        if self.picking {
            body = body.child(hint(p, "正在选择并整理文件…"))
        }
        if !self.network.files.error.is_empty() {
            body = body.child(
                div()
                    .text_color(p.danger)
                    .child(self.network.files.error.clone()),
            )
        }
        if !page.entries.is_empty() {
            let total = page.entries.iter().filter_map(|e| e.item.size).sum::<u64>();
            let mut draft = group(p).py(px(14.)).gap(px(9.)).child(format!(
                "已选择 {} 项 · {}",
                page.entries.len(),
                size(total)
            ));
            if page.retry.is_some() {
                draft = draft.child(hint(p, "请核对当前源文件和大小，确认后创建新邀请。"))
            }
            let roots = page
                .entries
                .iter()
                .filter(|e| !e.item.path.contains('/'))
                .collect::<Vec<_>>();
            for (i, e) in roots.iter().enumerate().skip(page.roots * 8).take(8) {
                let path = e.item.path.clone();
                draft = draft.child(
                    bar()
                        .child(hint(p, path.clone()).flex_1().min_w_0().truncate())
                        .child(hint(
                            p,
                            e.item.size.map(size).unwrap_or_else(|| "文件夹".into()),
                        ))
                        .when(page.retry.is_none(), |d| {
                            d.child(
                                tip(icon_button(("drop-root", i), "\u{e711}", p), "移除").on_click(
                                    cx.listener(move |this, _, _, cx| {
                                        let page = this.transfer.as_mut().unwrap();
                                        page.entries.retain(|e| {
                                            e.item.path.split('/').next() != Some(path.as_str())
                                        });
                                        page.roots = 0;
                                        cx.notify();
                                    }),
                                ),
                            )
                        }),
                );
            }
            if roots.len() > 8 {
                let next = (page.roots + 1) % roots.len().div_ceil(8);
                draft = draft.child(
                    bar()
                        .child(hint(
                            p,
                            format!("{}/{} 页", page.roots + 1, roots.len().div_ceil(8)),
                        ))
                        .child(
                            self.button("切换清单页", "", false, w, cx)
                                .on_click(cx.listener(move |this, _, _, cx| {
                                    this.transfer.as_mut().unwrap().roots = next;
                                    cx.notify()
                                })),
                        ),
                );
            }
            draft = draft.child("选择接收设备");
            for (i, (id, name, online)) in self.network.peers.iter().enumerate() {
                if page.retry.is_some() && *id != page.peer {
                    continue;
                }
                let key = id.clone();
                let selected = page.peer == *id;
                draft = draft.child(
                    bar()
                        .id(("transfer-peer", i))
                        .cursor_pointer()
                        .rounded(px(6.))
                        .px(px(10.))
                        .h(px(36.))
                        .bg(if selected { p.hover } else { p.control })
                        .hover(move |s| s.bg(p.hover))
                        .child(
                            glyph(if selected { "\u{e73e}" } else { "\u{e7f4}" })
                                .text_color(p.link),
                        )
                        .child(div().flex_1().min_w_0().truncate().child(name.clone()))
                        .child(hint(p, if *online { "在线" } else { "等待连接" }))
                        .on_click(cx.listener(move |this, _, _, cx| {
                            this.transfer.as_mut().unwrap().peer = key.clone();
                            cx.notify()
                        })),
                );
            }
            let batch =
                page.entries.len() != 1 || page.entries[0].item.kind != "file" || total > 1 << 30;
            let ready = !batch || self.network.files.caps.get(&page.peer) == Some(&true);
            if !ready {
                draft = draft.child(hint(
                    p,
                    if self.network.files.caps.get(&page.peer) == Some(&false) {
                        "对方仅支持单文件，请升级 Clip"
                    } else {
                        "等待对方连接并确认批量传输能力"
                    },
                ))
            }
            draft = draft.child(
                bar()
                    .justify_end()
                    .child(self.button("取消", "", false, w, cx).on_click(cx.listener(
                        |this, _, _, cx| {
                            this.transfer = Some(Page::default());
                            cx.notify()
                        },
                    )))
                    .when(ready && !self.picking, |d| {
                        d.child(
                            self.button("发送邀请", "", true, w, cx)
                                .on_click(cx.listener(|this, _, _, cx| {
                                    let draft = this.transfer.take().unwrap();
                                    this.transfer = Some(Page::default());
                                    this.file_cmd(Action::Send(
                                        draft.peer,
                                        draft.entries,
                                        draft.retry,
                                    ));
                                    cx.notify();
                                })),
                        )
                    }),
            );
            body = body.child(draft);
        }
        if self.network.enabled && self.network.files.rows.is_empty() {
            body = body.child(hint(p, "暂无传输记录。对方接受邀请后才会开始发送。"));
        }
        for (i, r) in self
            .network
            .files
            .rows
            .iter()
            .take(20 + page.more)
            .enumerate()
        {
            body = body.child(self.file_card(r, i, w, cx));
        }
        if self.network.files.rows.len() > 20 + page.more {
            body = body.child(
                self.button("查看更多传输", "", false, w, cx)
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.transfer.as_mut().unwrap().more += 20;
                        cx.notify()
                    })),
            );
        }
        stack()
            .flex_1()
            .min_h_0()
            .gap(px(12.))
            .child(title)
            .child(body)
    }
}
