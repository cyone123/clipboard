use super::*;
use gpui_kit::base::motion::{Transition, transition};

impl Selection {
    pub(super) fn toggle_multi(&mut self) {
        self.multi = !self.multi;
        self.ids.clear();
    }

    fn selected(&self, id: i64, idx: usize) -> bool {
        if self.multi {
            self.ids.contains(&id)
        } else {
            self.anchor == Some(idx)
        }
    }
}

// One clock for the viewport. Recycling a row after scrolling must not replay the entrance.
fn entrance(ms: f32, idx: usize, direction: i8) -> (f32, f32, f32) {
    let initial = direction == 0;
    let delay = idx.min(5) as f32 * if initial { 24. } else { 12. };
    let t = ((ms - delay) / if initial { 250. } else { 200. }).clamp(0., 1.);
    let remaining = (1. - t).powi(3);
    (
        direction as f32 * 18. * remaining,
        if initial { 22. * remaining } else { 0. },
        1. - (1. - t).powi(2),
    )
}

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
        self.focus.focus(w, cx);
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
            sel.anchor = Some(idx);
            self.output(id, true, w, cx);
        }
    }

    pub(super) fn enqueue(&mut self, ids: Vec<i64>, w: &mut Window, cx: &mut Context<Self>) {
        let ids = match self
            .db
            .enqueue(&ids)
            .and_then(|keys| Ok((keys, self.db.queue()?)))
        {
            Ok((keys, queue)) => {
                self.queue = queue;
                keys
            }
            Err(e) => {
                self.status(e.to_string(), cx);
                return;
            }
        };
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
            .map_or(106., |r| if r.picture.is_some() { 186. } else { 106. });
        if self.tab != Filter::Queue {
            if let Err(e) = self.db.dismiss(&ids, true) {
                self.error = Some(e.to_string());
                cx.notify();
                return;
            }
            self.undo = ids.clone();
        }
        self.selection = Selection::default();
        if self.tab == Filter::Queue {
            let remaining: Vec<_> = self
                .queue
                .iter()
                .copied()
                .filter(|id| !ids.contains(id))
                .collect();
            if let Err(e) = self.db.set_queue(&remaining) {
                self.status(e.to_string(), cx);
                return;
            }
            self.queue = remaining;
        }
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
        let dropped = match self.db.toggle(id) {
            Ok(n) => n,
            Err(e) => {
                self.status(e.to_string(), cx);
                return;
            }
        };
        if dropped > 0 {
            self.synced(cx);
        } else if self.tab == Filter::Favorites || self.filters.hide_stars {
            let index = self.ids.iter().position(|x| *x == id).unwrap_or_default();
            self.refresh(false, cx);
            self.shift = Some((index, 106.));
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
        if let Err(e) = self.db.set_queue(&self.queue) {
            self.queue.swap(idx, to);
            self.status(e.to_string(), cx);
            return;
        }
        self.refresh(false, cx);
        self.scroll.scroll_to_reveal_item(to);
        self.inserted = vec![self.queue[to]];
        self.animate_rows(cx);
    }

    fn row(&self, item: Item, idx: usize, w: &mut Window, cx: &mut Context<Self>) -> AnyElement {
        let p = self.palette;
        let Item {
            id,
            title,
            source,
            detail,
            time,
            picture,
            favorite,
        } = item;
        let key = id as usize;
        let queued = self.tab == Filter::Queue;
        let selected = self.selection.selected(id, idx);
        let height = if picture.is_some() { 186. } else { 106. };
        let mut body = stack().flex_1().min_w_0().gap(px(16.));
        body = match picture {
            Some(i) => body.child(
                div()
                    .w(px(192.))
                    .h(px(120.))
                    .rounded(px(6.))
                    .overflow_hidden()
                    .child(img(i).size_full().object_fit(ObjectFit::Cover)),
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
        } else {
            detail
        };
        body = body.child(
            bar()
                .justify_between()
                .text_size(px(11.))
                .text_color(p.muted)
                .child(detail)
                .child(
                    div()
                        .opacity(if p.contrast { 1. } else { 0.74 })
                        .child(time),
                ),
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
        let over = self.hovered_row == Some(id);
        let hover = transition(
            format!("over-{id}"),
            over as u8 as f32,
            Transition::new(Duration::from_millis(if over { 83 } else { 133 })),
            w,
            cx,
        );
        let motion = if selected {
            Transition::new(Duration::from_millis(167))
        } else {
            Transition::new(Duration::from_millis(233)).ease(smooth_step)
        };
        let mark = transition(format!("mark-{id}"), selected as u8 as f32, motion, w, cx);
        let card_height = height - 12.;
        // Keep the stroke legible during contraction, then fade the last segment.
        let indicator = 4. + (card_height - 40.) * mark;
        let ink = smooth_step((mark / 0.6).min(1.));
        let card = bar()
            .id(("row", key))
            .relative()
            .w_full()
            .h(px(card_height))
            .pl(px(10.))
            .pr(px(15.))
            .gap(px(16.))
            .bg(p.card)
            .rounded(px(10.))
            .when(p.contrast, |d| {
                d.border_1()
                    .border_color(if selected || over { p.accent } else { p.line })
            })
            .on_hover(cx.listener(move |this, &over, _, cx| {
                if over {
                    this.hovered_row = Some(id);
                } else if this.hovered_row == Some(id) {
                    this.hovered_row = None;
                }
                cx.notify();
            }))
            .active(move |s| s.bg(p.pressed))
            .when(!p.contrast, |d| {
                d.child(
                    div()
                        .absolute()
                        .inset_0()
                        .rounded(px(10.))
                        .bg(p.hover.opacity(hover * 0.85 + mark * 0.15)),
                )
            })
            .when(mark > 0., |d| {
                d.child(
                    div()
                        .absolute()
                        .left_0()
                        .top(px((card_height - indicator) / 2.))
                        .w(px(3.))
                        .h(px(indicator))
                        .rounded(px(1.5))
                        .bg(p.accent.opacity(ink)),
                )
            })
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
                    .child(body)
                    .on_click(
                        cx.listener(move |this, e, w, cx| this.choose_row(id, idx, e, w, cx)),
                    ),
            )
            .child(actions);
        let wrapper = div()
            .w_full()
            .h(px(height))
            .px(px(4.))
            .pt(px(3.))
            .child(card);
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
            let label = if self.selection.multi {
                "取消"
            } else {
                "多选"
            };
            footer = footer.child(
                self.base_button("multi-select", self.selection.multi, false, w, cx)
                    .aria_label(label)
                    .child(glyph("\u{e762}").text_size(px(12.)))
                    .child(label)
                    .on_click(cx.listener(|this, _, w, cx| {
                        this.focus.focus(w, cx);
                        this.selection.toggle_multi();
                        cx.notify();
                    })),
            );
            if !self.selection.ids.is_empty() {
                let all_starred = self.tab == Filter::Favorites
                    || self.db.all_starred(&self.selection.ids).unwrap_or(false);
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
                            .child(if all_starred {
                                "取消收藏"
                            } else {
                                "收藏"
                            })
                            .on_click(cx.listener(move |this, _, _, cx| {
                                if let Err(e) = this
                                    .db
                                    .favorite_selection(&this.selection.ids, !all_starred)
                                {
                                    this.status(e.to_string(), cx);
                                    return;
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
            .when(!self.selection.ids.is_empty(), |d| {
                d.child(
                    div()
                        .text_size(px(12.))
                        .text_color(self.palette.muted)
                        .child(format!("{} 项", self.selection.ids.len())),
                )
            })
            .when(
                self.tab != Filter::Queue
                    && !self.selection.multi
                    && (self.ids.len() > Self::PAGE
                        || self.scroll.logical_scroll_top().item_ix > 0),
                |d| {
                    d.child(
                        self.button("返回最近", "", false, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| {
                                this.refresh(true, cx);
                                this.focus.focus(w, cx)
                            })),
                    )
                },
            )
            .when(
                self.selection.ids.is_empty()
                    && self.scroll.logical_scroll_top().item_ix == 0
                    && self.ids.len() <= Self::PAGE,
                |d| {
                    d.child(
                        div()
                            .text_size(px(11.))
                            .text_color(self.palette.muted)
                            .child(if self.hotkey {
                                "正在监听"
                            } else {
                                "快捷键不可用"
                            }),
                    )
                },
            )
            .child(
                self.tool("files", "\u{e8b7}", "文件传输", w, cx)
                    .when(
                        self.network
                            .files
                            .rows
                            .iter()
                            .any(|r| !r.out && r.state == "pending"),
                        |d| d.text_color(self.palette.link).bg(self.palette.hover),
                    )
                    .on_click(cx.listener(|this, _, w, cx| this.open_files(w, cx))),
            )
            .child(
                self.tool("lan", "\u{e895}", "同步设置", w, cx)
                    .when(self.network.enabled || self.cloud.enabled, |d| {
                        d.text_color(self.palette.link)
                    })
                    .on_click(cx.listener(|this, _, w, cx| this.open_lan(w, cx))),
            )
            .child(
                self.tool("settings", "\u{e713}", "设置", w, cx)
                    .on_click(cx.listener(|this, _, w, cx| this.navigate(true, w, cx))),
            )
    }

    pub(super) fn history(&mut self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let mut tabs = bar().flex_shrink_0();
        for (tab, label, icon) in [
            (Filter::History, "历史", "\u{e81c}"),
            (Filter::Favorites, "收藏", "\u{e734}"),
            (Filter::Queue, "队列", "\u{e8fd}"),
        ] {
            tabs = tabs.child(self.button(label, icon, self.tab == tab, w, cx).on_click(
                cx.listener(move |this, _, w, cx| {
                    if this.tab == tab {
                        return;
                    }
                    this.list_direction = if tab as u8 > this.tab as u8 { 1 } else { -1 };
                    this.list_started = None;
                    this.tab = tab;
                    this.refresh(true, cx);
                    this.close(w, cx);
                }),
            ));
        }
        let queue = self.tab == Filter::Queue;
        let count = usize::from(self.filters.kind != 0)
            + usize::from(self.filters.since.is_some())
            + usize::from(self.filters.hide_stars && self.tab == Filter::History);
        if !queue {
            tabs = tabs.child(div().flex_1()).child(
                self.button(
                    ["筛选", "筛选 1", "筛选 2", "筛选 3"][count],
                    "\u{e71c}",
                    count > 0,
                    w,
                    cx,
                )
                .on_click(cx.listener(|this, _, w, cx| this.open(Popup::Filter, w, cx))),
            );
        }
        let elapsed = self
            .list_started
            .get_or_insert_with(Instant::now)
            .elapsed()
            .as_secs_f32()
            * 1000.;
        let direction = self.list_direction;
        let entering = self.palette.motion && elapsed < if direction == 0 { 370. } else { 260. };
        if entering {
            w.request_animation_frame();
        }
        let view = cx.entity().downgrade();
        let records = list(self.scroll.clone(), move |idx, w, cx| {
            view.update(cx, |this, cx| {
                if this.more && idx == this.ids.len() {
                    return bar()
                        .justify_center()
                        .py(px(12.))
                        .child(
                            this.button("加载更早记录", "", false, w, cx)
                                .on_click(cx.listener(|this, _, w, cx| {
                                    this.older(cx);
                                    this.focus.focus(w, cx)
                                })),
                        )
                        .into_any_element();
                }
                let Some(&id) = this.ids.get(idx) else {
                    return div().into_any_element();
                };
                match this.db.item(id) {
                    Ok(item) => {
                        let row = this.row(item, idx, w, cx);
                        if entering {
                            let (x, y, opacity) = entrance(elapsed, idx, direction);
                            div()
                                .relative()
                                .left(px(x))
                                .top(px(y))
                                .opacity(opacity)
                                .child(row)
                                .into_any_element()
                        } else {
                            row
                        }
                    }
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
                    "暂无匹配记录，复制文本或图片后查看"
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
            .child(
                div()
                    .flex_1()
                    .min_h_0()
                    .flex()
                    .flex_col()
                    .pt(px(14.))
                    .child(body),
            )
            .child(self.footer(w, cx))
    }
}

#[cfg(test)]
mod tests {
    use super::{Selection, entrance};
    #[test]
    fn multi_selection_does_not_leave_a_phantom_anchor() {
        let mut sel = Selection {
            anchor: Some(0),
            ..Default::default()
        };
        assert!(sel.selected(17, 0));
        sel.toggle_multi();
        assert!(!sel.selected(17, 0));
        sel.ids.insert(18);
        assert!(sel.selected(18, 1));
        sel.ids.remove(&18);
        assert!(!sel.selected(18, 1));
        sel.toggle_multi();
        assert!(sel.selected(17, 0));
    }

    #[test]
    fn entrance_staggers_and_settles() {
        assert!(entrance(40., 0, 0).2 > entrance(40., 2, 0).2);
        assert_eq!(entrance(50., 0, 1).0, -entrance(50., 0, -1).0);
        for (ms, dir) in [(370., 0), (260., 1), (260., -1)] {
            assert_eq!(entrance(ms, 4999, dir), (0., 0., 1.));
        }
    }
}
