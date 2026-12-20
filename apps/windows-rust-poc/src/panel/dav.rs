use super::{settings::group, *};
use crate::dav::{Action, Form};

impl Panel {
    pub fn open_dav(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.navigate(true, w, cx);
        let v = &self.cloud;
        self.dav_fields = Some([
            cx.new(|cx| {
                InputState::new(w, cx)
                    .default_value(v.endpoint.clone())
                    .placeholder("https://…/dav/")
            }),
            cx.new(|cx| {
                InputState::new(w, cx)
                    .default_value(v.directory.clone())
                    .placeholder("clipboard/v1/")
            }),
            cx.new(|cx| {
                InputState::new(w, cx)
                    .default_value(v.user.clone())
                    .placeholder("用户名或邮箱")
            }),
            cx.new(|cx| {
                InputState::new(w, cx)
                    .masked(true)
                    .placeholder(if v.user.is_empty() {
                        "输入应用密码"
                    } else {
                        "留空沿用同一账号和目录的密码"
                    })
            }),
        ]);
    }
    fn send_dav(&self, a: Action) {
        let _ = self.tx.try_send(Command::Dav(Box::new(a)));
    }
    fn form(&self, cx: &App) -> Form {
        let [endpoint, directory, user, password] = self
            .dav_fields
            .as_ref()
            .unwrap()
            .each_ref()
            .map(|e| e.read(cx).value().to_string());
        Form {
            endpoint,
            directory,
            user,
            password,
        }
    }
    pub(super) fn dav_page(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let v = &self.cloud;
        let p = self.palette;
        let muted = |s: String| div().text_size(px(12.)).text_color(p.muted).child(s);
        let title = bar()
            .child(
                self.tool("dav-back", "\u{e72b}", "返回历史", w, cx)
                    .on_click(cx.listener(|this, _, w, cx| this.navigate(false, w, cx))),
            )
            .child(heading("WebDAV 同步"))
            .child(div().flex_1())
            .when(!v.enabled && !v.busy, |d| {
                d.child(
                    self.button("局域网", "", false, w, cx)
                        .on_click(cx.listener(|this, _, w, cx| this.open_lan(w, cx))),
                )
            });
        let mut state = group(p).py(px(12.)).gap(px(9.)).child(
            bar()
                .child(glyph("\u{e753}").text_color(p.link))
                .child(div().flex_1().child(v.status.clone())),
        );
        if v.enabled {
            state = state.child(muted(format!("上次同步  {}", v.last)));
        }
        if v.busy {
            state = state.child(
                self.button("取消操作", "", false, w, cx)
                    .on_click(cx.listener(|this, _, _, _| this.send_dav(Action::Cancel))),
            );
        } else if v.enabled {
            state = state
                .child(
                    Checkbox::new("dav-auto")
                        .checked(v.automatic)
                        .label("每 5 分钟自动同步")
                        .on_change(cx.listener(|this, &enabled, _, _| {
                            this.send_dav(Action::Automatic(enabled))
                        })),
                )
                .child(
                    bar()
                        .child(
                            self.button("立即同步", "\u{e895}", true, w, cx)
                                .on_click(cx.listener(|this, _, _, _| this.send_dav(Action::Sync))),
                        )
                        .child(div().flex_1())
                        .child(
                            self.button("关闭同步", "", false, w, cx).on_click(
                                cx.listener(|this, _, _, _| this.send_dav(Action::Disable)),
                            ),
                        ),
                );
        }
        let mut fields = group(p).py(px(12.)).gap(px(9.));
        for (label, input) in ["服务地址", "同步目录", "账号", "应用密码"]
            .into_iter()
            .zip(self.dav_fields.as_ref().unwrap())
        {
            fields = fields.child(
                bar()
                    .child(div().w(px(68.)).child(label))
                    .child(div().flex_1().min_w_0().child(Input::new(input))),
            );
        }
        if !v.busy {
            fields = fields.child(
                bar()
                    .justify_end()
                    .child(self.button("测试连接", "", false, w, cx).on_click(
                        cx.listener(|this, _, _, cx| this.send_dav(Action::Probe(this.form(cx)))),
                    ))
                    .child(
                        self.button(
                            if v.enabled {
                                "保存配置"
                            } else {
                                "保存并开启"
                            },
                            "",
                            !v.enabled,
                            w,
                            cx,
                        )
                        .on_click(cx.listener(|this, _, w, cx| {
                            this.send_dav(Action::Save(this.form(cx)));
                            this.dav_fields.as_ref().unwrap()[3]
                                .update(cx, |s, cx| s.set_value("", w, cx));
                        })),
                    ),
            );
        }
        stack().flex_1().min_h_0().gap(px(12.)).child(title)
            .child(stack().id("dav-scroll").flex_1().min_h_0().overflow_y_scroll().gap(px(10.))
                .child(state).child(fields)
                .child(muted("同步已有和新增的文本、图片、收藏和删除。云端内容未端到端加密，请使用可信服务。".into()))
                .child(muted("立即同步使用已保存配置。关闭 WebDAV 后可切换到局域网。".into())))
    }
}
