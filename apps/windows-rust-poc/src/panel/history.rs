use super::*;
impl Panel {
    pub(super) fn animate_rows(&mut self, cx: &mut Context<Self>) {
        self.change += 1;
        let change = self.change;
        if self.palette.motion {
            cx.spawn(async move |view, cx| {
                cx.background_executor()
                    .timer(Duration::from_millis(200))
                    .await;
                let _ = view.update(cx, |this, cx| {
                    if this.change == change {
                        this.inserted.clear();
                        this.shift = None;
                        this.star = None;
                        cx.notify();
                    }
                });
            })
            .detach();
        }
        cx.notify();
    }

    fn choose_row(
        &mut self,
        id: i64,
        idx: usize,
        event: &ClickEvent,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let mods = event.modifiers();
        let sel = &mut self.selection;
        if sel.multi || mods.control || mods.shift {
            sel.multi = true;
            if mods.shift {
                let start = sel.anchor.unwrap_or(idx);
                if !mods.control {
                    sel.ids.clear();
                }
                sel.ids.extend(&self.ids[start.min(idx)..=start.max(idx)]);
            } else {
                if !sel.ids.remove(&id) {
                    sel.ids.insert(id);
                }
                sel.anchor = Some(idx);
            }
            cx.notify();
        } else {
            self.open(Popup::Preview(id), w, cx);
        }
    }

    pub(super) fn enqueue(&mut self, ids: Vec<i64>, w: &mut Window, cx: &mut Context<Self>) {
        for id in &ids {
            if !self.queue.contains(id) {
                self.queue.push(*id);
            }
        }
        self.tab = Filter::Queue;
        self.refresh(true, cx);
        if let Some(i) = self.queue.iter().position(|id| ids.contains(id)) {
            self.scroll.scroll_to_reveal_item(i);
        }
        self.inserted = ids;
        self.animate_rows(cx);
        self.close(w, cx);
    }

    pub(super) fn remove(&mut self, ids: Vec<i64>, cx: &mut Context<Self>) {
        let first = self.ids.iter().position(|i| ids.contains(i)).unwrap_or(0);
        let height = self
            .ids
            .get(first)
            .and_then(|id| self.db.item(*id).ok())
            .map_or(108., |r| if r.picture.is_some() { 188. } else { 108. });
        if self.tab != Filter::Queue {
            if let Err(e) = self.db.dismiss(&ids, true) {
                self.error = Some(e.to_string());
                cx.notify();
                return;
            }
            self.undo = ids.clone();
        }
        self.selection = Selection::default();
        self.queue.retain(|id| !ids.contains(id));
        // Commit immediately. Keep just the old list keys for the exit frames.
        // Any intervening search or navigation invalidates this presentation.
        if self.palette.motion && self.tab != Filter::Queue {
            self.exiting = ids;
            self.change += 1;
            let generation = self.change;
            cx.spawn(async move |view, cx| {
                cx.background_executor()
                    .timer(Duration::from_millis(83))
                    .await;
                let _ = view.update(cx, |this, cx| {
                    if this.change == generation && !this.exiting.is_empty() {
                        this.refresh(false, cx);
                        this.shift = Some((first, height));
                        this.animate_rows(cx);
                    }
                });
            })
            .detach();
            cx.notify();
        } else {
            self.refresh(false, cx);
            if self.palette.motion {
                self.shift = Some((first, height));
                self.animate_rows(cx);
            }
        }
    }
    fn undo_remove(&mut self, cx: &mut Context<Self>) {
        if let Err(e) = self.db.dismiss(&self.undo, false) {
            self.error = Some(e.to_string());
            cx.notify();
            return;
        }
        self.refresh(false, cx);
        self.inserted = std::mem::take(&mut self.undo);
        self.animate_rows(cx);
    }
    pub(super) fn confirm_remove(&mut self, ids: Vec<i64>, w: &mut Window, cx: &mut Context<Self>) {
        self.pending = ids;
        self.open(Popup::Delete, w, cx);
    }
    fn favorite(&mut self, id: i64, cx: &mut Context<Self>) {
        if let Err(e) = self.db.toggle(id) {
            self.error = Some(e.to_string());
            cx.notify();
            return;
        }
        if self.tab == Filter::Favorites || self.filters.hide_stars {
            let index = self.ids.iter().position(|x| *x == id).unwrap_or_default();
            self.refresh(false, cx);
            self.shift = Some((index, 108.));
        } else {
            self.star = Some(id);
        }
        self.animate_rows(cx);
    }
    fn reorder(&mut self, idx: usize, up: bool, cx: &mut Context<Self>) {
        let to = if up {
            idx.saturating_sub(1)
        } else {
            (idx + 1).min(self.queue.len() - 1)
        };
        self.queue.swap(idx, to);
        self.refresh(false, cx);
        self.scroll.scroll_to_reveal_item(to);
        self.inserted = vec![self.queue[to]];
        self.animate_rows(cx);
    }

    fn row(&self, item: Item, idx: usize, cx: &mut Context<Self>) -> AnyElement {
        let p = self.palette;
        let Item {
            id,
            title,
            source,
            picture,
            favorite,
        } = item;
        let key = id as usize;
        let mins = (5000 - id) * 3;
        let time = match mins {
            0 => "刚刚".into(),
            1..60 => format!("{mins} 分钟前"),
            60..1440 => format!("{} 小时前", mins / 60),
            _ => format!("{} 天前", mins / 1440),
        };
        let queued = self.tab == Filter::Queue;
        let selected = self.selection.ids.contains(&id);
        let height = if picture.is_some() { 188. } else { 108. };
        let mut body = stack().flex_1().min_w_0().gap(px(16.));
        body = match picture {
            Some(i) => body.child(
                div()
                    .w(px(192.))
                    .h(px(120.))
                    .rounded(px(6.))
                    .overflow_hidden()
                    .child(
                        img(self.photos[i].clone())
                            .size_full()
                            .object_fit(ObjectFit::Cover),
                    ),
            ),
            None => body.child(
                div()
                    .h(px(40.))
                    .line_height(px(20.))
                    .overflow_hidden()
                    .line_clamp(2)
                    .child(title.clone()),
            ),
        };
        let detail = if queued {
            format!("第 {} 项 · {source}", idx + 1)
        } else if picture.is_some() {
            format!("图片 · {source}")
        } else {
            format!("文本 · {source}")
        };
        body = body.child(
            bar()
                .justify_between()
                .text_size(px(11.))
                .text_color(p.muted)
                .child(detail)
                .child(time),
        );
        let actions = if queued {
            bar()
                .gap(px(1.))
                .when(idx > 0, |d| {
                    d.child(
                        tip(icon_button(("up", key), "\u{e70e}", p), "上移").on_click(
                            cx.listener(move |this, _, _, cx| this.reorder(idx, true, cx)),
                        ),
                    )
                })
                .when(idx + 1 < self.ids.len(), |d| {
                    d.child(
                        tip(icon_button(("down", key), "\u{e70d}", p), "下移").on_click(
                            cx.listener(move |this, _, _, cx| this.reorder(idx, false, cx)),
                        ),
                    )
                })
                .child(
                    tip(icon_button(("remove", key), "\u{e711}", p), "移出队列")
                        .on_click(cx.listener(move |this, _, _, cx| this.remove(vec![id], cx))),
                )
        } else {
            let star = tip(
                icon_button(
                    ("star", key),
                    if favorite { "\u{e735}" } else { "\u{e734}" },
                    p,
                ),
                if favorite { "取消收藏" } else { "收藏" },
            )
            .when(favorite, |d| d.text_color(p.link))
            .on_click(cx.listener(move |this, _, _, cx| this.favorite(id, cx)));
            let star = if p.motion && self.star == Some(id) {
                star.with_animation(("pulse", self.change), animation(167), |d, t| {
                    d.relative()
                        .top(px(-3. * (t * std::f32::consts::PI).sin()))
                        .opacity(0.6 + t * 0.4)
                })
                .into_any_element()
            } else {
                star.into_any_element()
            };
            stack().gap(px(8.)).child(star).child(
                tip(icon_button(("delete", key), "\u{e74d}", p), "删除记录")
                    .text_color(p.danger)
                    .on_click(
                        cx.listener(move |this, _, w, cx| this.confirm_remove(vec![id], w, cx)),
                    ),
            )
        };
        let fill = if selected && p.contrast {
            p.accent
        } else if selected {
            p.card
                .blend(p.accent.opacity(0.15))
                .alpha(p.card.a.max(0.22))
        } else {
            p.card
        };
        let card = bar()
            .id(("row", key))
            .w_full()
            .h(px(height - 8.))
            .pl(px(14.))
            .pr(px(19.))
            .gap(px(16.))
            .bg(fill)
            .rounded(px(10.))
            .border_1()
            .border_color(if selected || self.selection.anchor == Some(idx) {
                p.link
            } else {
                p.line
            })
            .hover(move |s| s.bg(fill.blend(p.hover)))
            .active(move |s| s.bg(fill.blend(p.pressed)))
            .on_mouse_down(
                MouseButton::Right,
                cx.listener(move |this, e: &MouseDownEvent, w, cx| {
                    this.menu_at = e.position;
                    this.open(Popup::Menu(id), w, cx);
                }),
            )
            .child(
                bar()
                    .id(("content", key))
                    .role(Role::Button)
                    .aria_label(title)
                    .flex_1()
                    .min_w_0()
                    .h_full()
                    .cursor_pointer()
                    .when(self.selection.multi, |d| {
                        d.child(
                            glyph(if selected { "\u{e73a}" } else { "\u{e739}" })
                                .text_color(p.link),
                        )
                    })
                    .child(body)
                    .on_click(
                        cx.listener(move |this, e, w, cx| this.choose_row(id, idx, e, w, cx)),
                    ),
            )
            .child(actions);
        let wrapper = div().w_full().h(px(height)).child(card);
        if self.exiting.contains(&id) {
            wrapper
                .with_animation(("exit", key), animation(83), |d, t| d.opacity(1. - t))
                .into_any_element()
        } else if p.motion && self.inserted.contains(&id) {
            wrapper
                .with_animation(
                    SharedString::from(format!("insert-{id}-{}", self.change)),
                    animation(167),
                    |d, t| d.relative().top(px(-12. * (1. - t))).opacity(t),
                )
                .into_any_element()
        } else if let Some((_, dy)) = self.shift.filter(|(from, _)| p.motion && idx >= *from) {
            wrapper
                .with_animation(
                    SharedString::from(format!("move-{id}-{}", self.change)),
                    animation(167),
                    move |d, t| d.relative().top(px(dy * (1. - t))).opacity(0.5 + t * 0.5),
                )
                .into_any_element()
        } else {
            wrapper.into_any_element()
        }
    }

    fn footer(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let mut footer = bar().h(px(34.)).flex_shrink_0();
        if self.tab == Filter::Queue {
            footer = footer
                .child(
                    div()
                        .text_color(self.palette.muted)
                        .child(format!("共 {} 项", self.ids.len())),
                )
                .when(!self.queue.is_empty(), |s| {
                    s.child(self.button("清空队列", "", false, w, cx).on_click(
                        cx.listener(|this, _, w, cx| this.open(Popup::ClearQueue, w, cx)),
                    ))
                });
        } else {
            footer = footer.child(
                self.button(
                    if self.selection.multi {
                        "取消"
                    } else {
                        "多选"
                    },
                    "\u{e762}",
                    self.selection.multi,
                    w,
                    cx,
                )
                .on_click(cx.listener(|this, _, _, cx| {
                    this.selection = Selection {
                        multi: !this.selection.multi,
                        ..Default::default()
                    };
                    cx.notify();
                })),
            );
            if !self.selection.ids.is_empty() {
                footer = footer
                    .child(
                        self.button("删除", "", false, w, cx)
                            .text_color(self.palette.danger)
                            .on_click(cx.listener(|this, _, w, cx| {
                                this.confirm_remove(
                                    this.selection.ids.iter().copied().collect(),
                                    w,
                                    cx,
                                )
                            })),
                    )
                    .child(
                        self.base_button("batch-favorite", false, false, w, cx)
                            .child("收藏")
                            .on_click(cx.listener(|this, _, _, cx| {
                                for id in &this.selection.ids {
                                    if let Err(e) = this.db.mark(*id) {
                                        this.error = Some(e.to_string());
                                        cx.notify();
                                        return;
                                    }
                                }
                                this.refresh(false, cx);
                            })),
                    )
                    .child(
                        self.button("加入队列", "", false, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| {
                                let ids = this
                                    .ids
                                    .iter()
                                    .copied()
                                    .filter(|id| this.selection.ids.contains(id))
                                    .collect();
                                this.enqueue(ids, w, cx);
                            })),
                    );
            } else if !self.undo.is_empty() {
                footer = footer.child(
                    self.button("撤销删除", "\u{e7a7}", false, w, cx)
                        .on_click(cx.listener(|this, _, _, cx| this.undo_remove(cx))),
                );
            }
        }
        footer
            .child(div().flex_1())
            .when(self.selection.ids.is_empty(), |d| {
                d.child(
                    div()
                        .text_size(px(11.))
                        .text_color(self.palette.muted)
                        .child(if self.hotkey {
                            "模拟数据"
                        } else {
                            "快捷键不可用"
                        }),
                )
            })
            .child(
                self.tool("settings", "\u{e713}", "设置", w, cx)
                    .on_click(cx.listener(|this, _, w, cx| this.navigate(true, w, cx))),
            )
    }

    pub(super) fn history(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let mut tabs = bar().flex_shrink_0();
        for (tab, label, icon) in [
            (Filter::History, "历史", "\u{e81c}"),
            (Filter::Favorites, "收藏", "\u{e734}"),
            (Filter::Queue, "队列", "\u{e8fd}"),
        ] {
            tabs = tabs.child(self.button(label, icon, self.tab == tab, w, cx).on_click(
                cx.listener(move |this, _, w, cx| {
                    this.tab = tab;
                    this.refresh(true, cx);
                    this.close(w, cx);
                }),
            ));
        }
        let queue = self.tab == Filter::Queue;
        let filtered = self.filters.kind != 0
            || self.filters.days != 0
            || (self.filters.hide_stars && self.tab == Filter::History);
        if !queue {
            tabs = tabs.child(div().flex_1()).child(
                self.button("筛选", "\u{e71c}", filtered, w, cx)
                    .on_click(cx.listener(|this, _, w, cx| this.open(Popup::Filter, w, cx))),
            );
        }
        let view = cx.entity().downgrade();
        let records = list(self.scroll.clone(), move |idx, _, cx| {
            view.update(cx, |this, cx| {
                let Some(&id) = this.ids.get(idx) else {
                    return div().into_any_element();
                };
                match this.db.item(id) {
                    Ok(item) => this.row(item, idx, cx),
                    Err(e) => div().child(e.to_string()).into_any_element(),
                }
            })
            .unwrap_or_else(|_| div().into_any_element())
        })
        .size_full();
        let body = if self.ids.is_empty() {
            stack()
                .flex_1()
                .justify_center()
                .items_center()
                .gap(px(12.))
                .text_color(self.palette.muted)
                .child(glyph(if queue { "\u{e8fd}" } else { "\u{e721}" }).text_size(px(32.)))
                .child(if queue {
                    "暂无队列内容"
                } else {
                    "没有匹配的记录"
                })
                .when(queue, |d| {
                    d.child(
                        div()
                            .text_size(px(12.))
                            .child("右键单击历史记录，选择「加入队列」。"),
                    )
                })
        } else {
            div()
                .relative()
                .flex_1()
                .min_h_0()
                .overflow_hidden()
                .child(records)
                .when(!self.exiting.is_empty(), |d| {
                    d.child(div().absolute().inset_0().occlude())
                })
                .child(
                    div()
                        .absolute()
                        .inset_0()
                        .child(Scrollbar::vertical(&self.scroll)),
                )
        };
        stack()
            .flex_1()
            .min_h_0()
            .gap(px(16.))
            .child(tabs)
            .when(!queue, |s| s.child(self.search(w, cx)))
            .child(body)
            .when(!self.selection.ids.is_empty(), |d| {
                d.child(
                    div()
                        .text_size(px(12.))
                        .text_color(self.palette.muted)
                        .child(format!("已选择 {} 项", self.selection.ids.len())),
                )
            })
            .child(self.footer(w, cx))
    }
}
