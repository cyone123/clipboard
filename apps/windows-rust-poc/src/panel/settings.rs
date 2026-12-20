use super::*;
use gpui_kit::base::FocusTrapElement;

fn choices(key: &str) -> &'static [&'static str] {
    match key {
        "theme" => &["跟随系统", "浅色", "深色"],
        "material" => &["亚克力", "云母", "云母 Alt", "纯色"],
        "motion" => &["跟随系统", "开启", "关闭"],
        _ => unreachable!(),
    }
}
pub(super) fn group(p: Palette) -> Div {
    stack()
        .rounded(px(10.))
        .border_1()
        .border_color(p.line)
        .bg(p.card)
        .px(px(16.))
        .flex_shrink_0()
}
fn description(title: &'static str, hint: impl Into<SharedString>, p: Palette) -> Div {
    stack().flex_1().gap(px(4.)).child(title).child(
        div()
            .text_color(p.muted)
            .text_size(px(12.))
            .child(hint.into()),
    )
}
fn separator(p: Palette) -> Div {
    div().h(px(1.)).bg(p.line).w_full()
}
fn menu_item(
    id: &'static str,
    label: &'static str,
    icon: &'static str,
    p: Palette,
) -> Stateful<Div> {
    bar()
        .id(id)
        .focusable()
        .tab_stop(true)
        .role(Role::Button)
        .aria_label(label)
        .h(px(36.))
        .px(px(10.))
        .gap(px(12.))
        .border_1()
        .border_color(transparent_black())
        .focus_visible(move |s| s.border_color(p.text))
        .rounded(px(5.))
        .cursor_pointer()
        .hover(move |s| s.bg(p.hover))
        .active(move |s| s.bg(p.pressed))
        .child(glyph(icon).w(px(16.)))
        .child(label)
}
impl Panel {
    fn selected(&self, key: &str) -> usize {
        match key {
            "theme" => self.options.theme,
            "material" => self.options.material,
            "motion" => self.options.motion,
            _ => unreachable!(),
        }
    }

    pub(super) fn preferences(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        let mut appearance = group(p);
        for (key, icon, title) in [
            ("theme", "\u{e790}", "应用主题"),
            ("material", "\u{e91b}", "窗口材质"),
            ("motion", "\u{e7fc}", "动画效果"),
        ] {
            let value = choices(key)[self.selected(key)];
            if key != "theme" {
                appearance = appearance.child(separator(p));
            }
            appearance = appearance.child(
                bar()
                    .h(px(58.))
                    .gap(px(12.))
                    .child(glyph(icon).text_size(px(16.)))
                    .child(div().flex_1().child(title))
                    .child(
                        self.base_button(key, false, false, w, cx)
                            .child(value)
                            .w(px(146.))
                            .justify_between()
                            .aria_label(title)
                            .child(glyph("\u{e70d}").text_size(px(11.)))
                            .on_click(cx.listener(move |this, e: &ClickEvent, w, cx| {
                                this.menu_at = e.position();
                                this.open(Popup::Choice(key), w, cx);
                            })),
                    ),
            );
        }
        let status = if p.contrast {
            "系统高对比度已启用，使用纯色且关闭动画。".to_owned()
        } else if p.actual != Material::ALL[self.options.material] {
            "当前系统未启用该材质，已回退到纯色。".to_owned()
        } else {
            format!(
                "当前使用{}背景，动画已{}。",
                p.actual.label(),
                if p.motion { "开启" } else { "关闭" }
            )
        };
        let expand = self.expanded;
        let details = stack()
            .gap(px(5.))
            .pb(px(14.))
            .text_size(px(12.))
            .text_color(p.muted)
            .child(if self.hotkey {
                "显示或隐藏窗口     Ctrl + Alt + B"
            } else {
                "快捷键已占用，请使用托盘图标。"
            })
            .child("默认仅在本机保存，可选择局域网或 WebDAV 同步。")
            .child("单击或按 Enter 粘贴，右键可复制、预览。");
        let details = if p.motion {
            details
                .with_animation("expand", animation(167), |s, t| {
                    s.opacity(t).h(px(80. * t)).overflow_hidden()
                })
                .into_any_element()
        } else {
            details.into_any_element()
        };
        let on = self.release;
        let thumb = base::motion::transition(
            "switch-thumb",
            if on { 1f32 } else { 0. },
            base::motion::Transition::new(Duration::from_millis(167)),
            w,
            cx,
        );
        let listener = cx.listener(|this, &value: &bool, _, cx| {
            match this.db.set("release", value) {
                Ok(()) => this.release = value,
                Err(e) => this.error = Some(e.to_string()),
            }
            cx.notify();
        });
        let switch = base::Switch::new("release")
            .checked(on)
            .accessibility_label("隐藏时释放窗口")
            .track_focus(&self.switch_focus)
            .tab_stop(true)
            .on_change(move |next, _, w, cx| listener(&next, w, cx))
            .child(
                bar()
                    .relative()
                    .w(px(40.))
                    .h(px(20.))
                    .rounded(px(10.))
                    .border_1()
                    .border_color(if on { p.accent } else { p.muted })
                    .bg(p.accent.alpha(thumb))
                    .hover(move |s| s.bg(if on { p.accent.opacity(0.88) } else { p.hover }))
                    .cursor_pointer()
                    .child(
                        div()
                            .absolute()
                            .left(px(3. + thumb * 20.))
                            .top(px(3.))
                            .size(px(12.))
                            .rounded(px(6.))
                            .bg(if on { p.on_accent } else { p.muted }),
                    ),
            );
        let behavior = group(p)
            .child(
                bar()
                    .py(px(14.))
                    .child(description(
                        "隐藏时释放窗口",
                        "下次打开时重建窗口并清空临时队列。",
                        p,
                    ))
                    .child(switch),
            )
            .child(separator(p))
            .child(
                bar()
                    .id("expand")
                    .h(px(46.))
                    .focusable()
                    .tab_stop(true)
                    .cursor_pointer()
                    .justify_between()
                    .hover(move |s| s.text_color(p.link))
                    .child("快捷键与原型说明")
                    .child(glyph(if expand { "\u{e70e}" } else { "\u{e70d}" }))
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.expanded = !this.expanded;
                        cx.notify();
                    })),
            )
            .when(expand, |s| s.child(details));
        stack()
            .flex_1()
            .min_h_0()
            .gap(px(12.))
            .child(
                bar()
                    .child(
                        self.tool("back", "\u{e72b}", "返回历史", w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.navigate(false, w, cx))),
                    )
                    .child(heading("偏好设置")),
            )
            .child(
                stack()
                    .id("settings-scroll")
                    .flex_1()
                    .min_h_0()
                    .overflow_y_scroll()
                    .gap(px(10.))
                    .child(div().font_weight(FontWeight::SEMIBOLD).child("外观"))
                    .child(appearance)
                    .child(div().text_size(px(12.)).text_color(p.muted).child(status))
                    .child(
                        div()
                            .mt(px(6.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .child("窗口与快捷键"),
                    )
                    .child(behavior)
                    .child(
                        self.button("历史记录与存储", "", false, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.open_storage(w, cx))),
                    )
                    .child(
                        self.button("同步设置", "\u{e895}", false, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.open_lan(w, cx))),
                    ),
            )
            .child(
                bar()
                    .justify_end()
                    .child(
                        self.button("退出原型", "", false, w, cx)
                            .on_click(cx.listener(|this, _, _, _| {
                                let _ = this.tx.try_send(Command::Quit);
                            })),
                    ),
            )
    }

    fn filter_menu(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let mut kinds = bar();
        for (i, name) in ["全部", "文本", "图片"].into_iter().enumerate() {
            kinds = kinds.child(
                self.button(name, "", self.filters.kind == i, w, cx)
                    .flex_1()
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.filters.kind = i;
                        this.refresh(true, cx);
                    })),
            );
        }
        stack()
            .w(px(290.))
            .p(px(16.))
            .gap(px(12.))
            .child(heading("筛选"))
            .child("内容类型")
            .child(kinds)
            .child("起始日期（含本地当天）")
            .child(Input::new(&self.date).w_full())
            .when(self.tab == Filter::History, |d| {
                d.child(
                    Checkbox::new("hide-favorites")
                        .checked(self.filters.hide_stars)
                        .label("不看已收藏")
                        .on_change(cx.listener(|this, &value, _, cx| {
                            this.filters.hide_stars = value;
                            this.refresh(true, cx);
                        })),
                )
            })
            .child(
                bar()
                    .child(self.button("重置筛选", "", false, w, cx).flex_1().on_click(
                        cx.listener(|this, _, w, cx| {
                            this.filters = Filters::default();
                            this.date.update(cx, |s, cx| s.set_value("", w, cx));
                            this.refresh(true, cx);
                        }),
                    ))
                    .child(
                        self.button("完成", "", true, w, cx)
                            .flex_1()
                            .on_click(cx.listener(|this, _, w, cx| {
                                let date = this.date.read(cx).value().trim().to_string();
                                let since = this.db.midnight(&date).ok().flatten();
                                if !date.is_empty() && since.is_none() {
                                    this.status("请输入有效日期，如 2026-01-31".into(), cx);
                                    return;
                                }
                                if this.filters.since != since {
                                    this.filters.date = date;
                                    this.filters.since = since;
                                    this.refresh(true, cx);
                                }
                                this.close(w, cx)
                            })),
                    ),
            )
    }

    fn confirmation(&self, clear: bool, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        stack()
            .w(px(366.))
            .child(
                stack()
                    .p(px(24.))
                    .gap(px(12.))
                    .child(heading(if clear {
                        "清空队列？"
                    } else {
                        "确认移除？"
                    }))
                    .child(if clear {
                        "只清空队列快照，保留历史记录。".into()
                    } else {
                        if self.tab == Filter::Queue {
                            format!("从队列移除 {} 项，保留历史记录。", self.pending.len())
                        } else {
                            format!("将删除选中的 {} 条记录。", self.pending.len())
                        }
                    }),
            )
            .child(separator(p))
            .child(
                bar()
                    .p(px(20.))
                    .bg(p.control)
                    .child(
                        self.base_button("abort", false, false, w, cx)
                            .child("取消")
                            .flex_1()
                            .on_click(cx.listener(|this, _, w, cx| this.close(w, cx))),
                    )
                    .child(
                        self.button(if clear { "清空" } else { "确认删除" }, "", true, w, cx)
                            .flex_1()
                            .on_click(cx.listener(move |this, _, w, cx| {
                                if clear {
                                    if let Err(e) = this.db.set_queue(&[]) {
                                        this.status(e.to_string(), cx);
                                        return;
                                    }
                                    this.queue.clear();
                                    this.refresh(true, cx);
                                } else {
                                    let ids = std::mem::take(&mut this.pending);
                                    this.remove(ids, cx);
                                }
                                this.close(w, cx);
                            })),
                    ),
            )
    }

    pub(super) fn overlay(
        &self,
        popup: Popup,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let p = self.palette;
        let modal = matches!(popup, Popup::Preview(_) | Popup::Delete | Popup::ClearQueue);
        let mut layer = div()
            .absolute()
            .inset_0()
            .flex()
            .items_center()
            .justify_center()
            .child(
                div()
                    .id("scrim")
                    .absolute()
                    .inset_0()
                    .occlude()
                    .when(modal, |d| d.bg(black().alpha(0.32)))
                    .on_click(cx.listener(|this, _, w, cx| this.close(w, cx))),
            );
        let content = match popup {
            Popup::Filter => self.filter_menu(w, cx),
            Popup::Choice(key) => {
                let mut menu = stack().w(px(158.)).p(px(4.));
                for (idx, label) in choices(key).iter().copied().enumerate() {
                    let selected = idx == self.selected(key);
                    menu = menu.child(
                        menu_item(label, label, if selected { "\u{e73e}" } else { "" }, p)
                            .when(selected, |d| d.bg(p.hover).text_color(p.link))
                            .on_click(cx.listener(move |this, _, w, cx| {
                                match this.db.save_option(key, idx) {
                                    Ok(()) => {
                                        this.options = Options::load(&this.db);
                                        this.appearance(w, cx);
                                    }
                                    Err(e) => this.error = Some(e.to_string()),
                                }
                                this.close(w, cx);
                            })),
                    );
                }
                menu
            }
            Popup::Menu(id) => stack()
                .w(px(174.))
                .p(px(4.))
                .child(
                    menu_item("copy", "复制", "\u{e8c8}", p)
                        .on_click(cx.listener(move |this, _, w, cx| this.output(id, false, w, cx))),
                )
                .child(
                    menu_item("paste", "粘贴", "\u{e77f}", p)
                        .on_click(cx.listener(move |this, _, w, cx| this.output(id, true, w, cx))),
                )
                .child(menu_item("preview", "预览", "\u{e890}", p).on_click(
                    cx.listener(move |this, _, w, cx| this.open(Popup::Preview(id), w, cx)),
                ))
                .when(self.tab != Filter::Queue, |d| {
                    d.child(
                        menu_item("enqueue", "加入队列", "\u{e8fd}", p).on_click(
                            cx.listener(move |this, _, w, cx| this.enqueue(vec![id], w, cx)),
                        ),
                    )
                })
                .child(separator(p))
                .child(
                    menu_item(
                        "discard",
                        if self.tab == Filter::Queue {
                            "移出队列"
                        } else {
                            "删除"
                        },
                        "\u{e74d}",
                        p,
                    )
                    .text_color(p.danger)
                    .on_click(cx.listener(move |this, _, w, cx| {
                        if this.tab == Filter::Queue {
                            this.remove(vec![id], cx);
                            this.close(w, cx);
                        } else {
                            this.confirm_remove(vec![id], w, cx);
                        }
                    })),
                ),
            Popup::Preview(id) => {
                let mut content = stack()
                    .w(px(394.))
                    .p(px(22.))
                    .gap(px(14.))
                    .child(heading("预览"));
                if let Ok(item) = self.db.item(id) {
                    let image = item.picture.is_some();
                    if let Some(i) = item.picture {
                        let picture = img(i).size_full().object_fit(ObjectFit::Contain);
                        let picture = if p.motion {
                            picture
                                .with_animation("zoom", animation(167), |image, t| {
                                    image.h(px(200. + t * 16.))
                                })
                                .into_any_element()
                        } else {
                            picture.into_any_element()
                        };
                        content = content.child(bar().h(px(216.)).child(picture));
                    }
                    let text = if image {
                        item.detail
                    } else if let Ok(crate::store::Payload::Text(text)) = self.db.payload(id) {
                        text
                    } else {
                        item.title
                    };
                    content = content
                        .child(
                            div()
                                .id("preview-body")
                                .max_h(px(210.).min(w.viewport_size().height - px(408.)))
                                .overflow_y_scroll()
                                .child(text),
                        )
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(p.muted)
                                .child(item.source),
                        );
                }
                content.child(
                    bar()
                        .justify_end()
                        .child(
                            self.button("关闭", "", false, w, cx)
                                .on_click(cx.listener(|this, _, w, cx| this.close(w, cx))),
                        )
                        .child(self.button("复制", "", false, w, cx).on_click(
                            cx.listener(move |this, _, w, cx| this.output(id, false, w, cx)),
                        ))
                        .child(self.button("粘贴", "", true, w, cx).on_click(
                            cx.listener(move |this, _, w, cx| this.output(id, true, w, cx)),
                        )),
                )
            }
            Popup::Delete | Popup::ClearQueue => {
                self.confirmation(popup == Popup::ClearQueue, w, cx)
            }
        };
        let viewport = w.viewport_size();
        let mut surface = content
            .occlude()
            .rounded(px(8.))
            .overflow_hidden()
            .bg(p.popup)
            .border_1()
            .border_color(p.line)
            .shadow_lg();
        surface = match popup {
            Popup::Filter => surface.absolute().top(px(116.)).right(px(24.)),
            Popup::Menu(_) => surface
                .absolute()
                .left(self.menu_at.x.min(viewport.width - px(184.)))
                .top(self.menu_at.y.min(viewport.height - px(204.))),
            Popup::Choice(_) => surface
                .absolute()
                .right(px(35.))
                .top((self.menu_at.y + px(15.)).min(viewport.height - px(174.))),
            _ => surface,
        };
        if p.motion {
            layer = layer.child(surface.with_animation(
                if modal {
                    "dialog-enter"
                } else {
                    "flyout-enter"
                },
                animation(167),
                move |d, t| {
                    d.opacity(t)
                        .when(modal, |s| s.relative().top(px(12. * (1. - t))))
                        .when(!modal, |s| s.mt(px(-6. * (1. - t))))
                },
            ));
        } else {
            layer = layer.child(surface);
        }
        layer
            .track_focus(&self.overlay_focus)
            .focus_trap("clip-overlay", &self.overlay_focus)
    }
}
