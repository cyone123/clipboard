use super::settings::group;
use super::*;
use crate::lan::Action as Lan;
use gpui_kit::component::input::NumberInput;

impl Panel {
    pub(super) fn open_lan(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        if self.cloud.enabled || self.cloud.busy {
            self.open_dav(w, cx);
            return;
        }
        self.navigate(true, w, cx);
        let port = self.db.option("lan_port", 47381, 65536).to_string();
        self.lan_fields = Some((
            cx.new(|cx| {
                InputState::new(w, cx)
                    .default_value(port)
                    .min(1024.)
                    .max(65535.)
            }),
            cx.new(|cx| InputState::new(w, cx).placeholder("https://192.168.1.2:47381/")),
        ));
    }
    fn send_lan(&mut self, action: Lan, cx: &mut Context<Self>) {
        self.confirm_lan = None;
        self.error = None;
        let _ = self.tx.try_send(Command::Lan(action));
        cx.notify();
    }
    pub(super) fn lan_page(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        let n = &self.network;
        let (port, address) = self.lan_fields.as_ref().unwrap();
        let muted = |s: String| div().text_color(p.muted).text_size(px(12.)).child(s);
        let mut body = stack()
            .id("lan-scroll")
            .flex_1()
            .min_h_0()
            .overflow_y_scroll()
            .gap(px(10.));
        let status = if n.status.is_empty() {
            "同步已关闭".to_owned()
        } else {
            n.status.clone()
        };
        let mut intro = group(p).py(px(14.)).gap(px(10.)).child(
            bar()
                .child(glyph("\u{e968}").text_color(p.link))
                .child(div().flex_1().child(status)),
        );
        if !n.enabled {
            intro=intro.child(muted("与可信设备双向同步已有和新复制的文本、图片、收藏及删除。配对前请检查敏感记录。".into()))
                .child(bar().child(div().flex_1().child("本机端口")).child(div().w(px(132.)).child(NumberInput::new(port))))
                .child(self.button("开启局域网同步","",true,w,cx).on_click(cx.listener(|this,_,_,cx|{
                    let port=this.lan_fields.as_ref().unwrap().0.read(cx).value().parse::<u16>();
                    match port{
                        Ok(v) if v>=1024=>this.send_lan(Lan::Enable(v),cx),
                        _=>{this.error=Some("端口范围为 1024 至 65535".into());cx.notify();}
                    }
                })));
            body = body.child(intro).child(muted(
                "设备需连接同一局域网。若原版 Clip 占用了 47381，可改用 47382。".into(),
            ));
        } else {
            intro =
                intro
                    .child(muted(if n.addresses.is_empty() {
                        "未找到局域网地址".into()
                    } else {
                        n.addresses.clone()
                    }))
                    .child(
                        Checkbox::new("lan-write")
                            .checked(n.receive)
                            .label("实时更新本机剪贴板")
                            .on_change(cx.listener(|this, &value, _, cx| {
                                this.send_lan(Lan::Receive(value), cx)
                            })),
                    )
                    .child(muted(
                        "仅接收在线设备的新复制，历史补齐不会覆盖剪贴板。关闭局域网同步后可切换到 WebDAV。".into(),
                    ))
                    .child(
                        bar()
                            .child(self.button("重新连接", "", false, w, cx).on_click(
                                cx.listener(|this, _, _, cx| this.send_lan(Lan::Retry, cx)),
                            ))
                            .child(
                                div()
                                    .flex_1()
                                    .child(muted(format!("{} 项待补齐", n.missing))),
                            )
                            .child(self.button("关闭同步", "", false, w, cx).on_click(
                                cx.listener(|this, _, _, cx| this.send_lan(Lan::Disable, cx)),
                            )),
                    );
            body = body.child(intro);
            let mut pairing = group(p).py(px(14.)).gap(px(10.));
            if n.remaining > 0 {
                pairing = pairing.child(muted(format!("配对剩余 {} 秒", n.remaining)));
                if let Some((name, code, confirmed)) = &n.pairing {
                    let sas = code.clone();
                    pairing = pairing
                        .child(format!("请与 {name} 核对配对码"))
                        .child(
                            div()
                                .text_size(px(30.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(p.link)
                                .child(code.clone()),
                        )
                        .child(
                            bar()
                                .child(self.button("取消", "", false, w, cx).on_click(
                                    cx.listener(|this, _, _, cx| this.send_lan(Lan::Cancel, cx)),
                                ))
                                .when(!confirmed, |d| {
                                    d.child(
                                        self.button("一致，确认配对", "", true, w, cx).on_click(
                                            cx.listener(move |this, _, _, cx| {
                                                this.send_lan(Lan::Confirm(sas.clone()), cx)
                                            }),
                                        ),
                                    )
                                })
                                .when(*confirmed, |d| d.child("等待对方确认…")),
                        );
                } else {
                    pairing = pairing
                        .child(self.button("取消配对请求", "", false, w, cx).on_click(
                            cx.listener(|this, _, _, cx| this.send_lan(Lan::Cancel, cx)),
                        ));
                }
            } else {
                pairing = pairing
                    .child(
                        self.button("允许新设备配对", "\u{e710}", true, w, cx)
                            .on_click(cx.listener(|this, _, _, cx| this.send_lan(Lan::Allow, cx))),
                    )
                    .child(muted(
                        "或在对方设备上允许配对，再选择附近设备或输入地址。".into(),
                    ));
                for (i, a) in n.found.iter().enumerate() {
                    let addr = a.clone();
                    pairing = pairing.child(
                        bar()
                            .id(("nearby", i))
                            .cursor_pointer()
                            .py(px(5.))
                            .text_color(p.link)
                            .child(addr.clone())
                            .on_click(cx.listener(move |this, _, w, cx| {
                                this.lan_fields
                                    .as_ref()
                                    .unwrap()
                                    .1
                                    .update(cx, |s, cx| s.set_value(addr.clone(), w, cx))
                            })),
                    );
                }
                pairing = pairing.child(
                    bar()
                        .child(div().flex_1().min_w_0().child(Input::new(address)))
                        .child(self.button("配对", "", false, w, cx).on_click(cx.listener(
                            |this, _, _, cx| {
                                let addr = this
                                    .lan_fields
                                    .as_ref()
                                    .unwrap()
                                    .1
                                    .read(cx)
                                    .value()
                                    .to_string();
                                this.send_lan(Lan::Connect(addr), cx)
                            },
                        ))),
                );
            }
            body = body
                .child(pairing)
                .child(div().font_weight(FontWeight::SEMIBOLD).child("可信设备"));
            if n.peers.is_empty() {
                body = body.child(muted("暂无可信设备".into()))
            }
            for (i, (id, name, online)) in n.peers.iter().enumerate() {
                let peer = id.clone();
                let confirming = self.confirm_lan.as_ref() == Some(id);
                body = body.child(
                    group(p).py(px(10.)).child(
                        bar()
                            .child(stack().flex_1().min_w_0().child(name.clone()).child(muted(
                                format!(
                                    "{} · {}",
                                    if *online { "已连接" } else { "等待上线" },
                                    &id[..8]
                                ),
                            )))
                            .when(confirming, |d| {
                                d.child(self.button("取消移除", "", false, w, cx).on_click(
                                    cx.listener(|this, _, _, cx| {
                                        this.confirm_lan = None;
                                        cx.notify()
                                    }),
                                ))
                            })
                            .child(
                                bar()
                                    .id(("revoke", i))
                                    .focusable()
                                    .cursor_pointer()
                                    .rounded(px(4.))
                                    .px(px(9.))
                                    .h(px(34.))
                                    .bg(p.control)
                                    .text_color(p.danger)
                                    .hover(move |s| s.bg(p.hover))
                                    .child(if confirming { "确认移除" } else { "移除" })
                                    .on_click(cx.listener(move |this, _, _, cx| {
                                        if confirming {
                                            this.send_lan(Lan::Revoke(peer.clone()), cx)
                                        } else {
                                            this.confirm_lan = Some(peer.clone());
                                            cx.notify();
                                        }
                                    })),
                            ),
                    ),
                );
            }
        }
        stack()
            .flex_1()
            .min_h_0()
            .gap(px(12.))
            .child(
                bar()
                    .child(
                        self.tool("lan-back", "\u{e72b}", "返回历史", w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.navigate(false, w, cx))),
                    )
                    .child(heading("局域网同步"))
                    .child(div().flex_1())
                    .when(!n.enabled, |d| {
                        d.child(
                            self.button("WebDAV", "", false, w, cx)
                                .on_click(cx.listener(|this, _, w, cx| this.open_dav(w, cx))),
                        )
                    }),
            )
            .child(body)
    }
}
