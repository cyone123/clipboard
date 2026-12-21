mod controls;
mod dav;
mod files;
mod history;
mod lan;
mod settings;
mod storage;
use crate::{
    Command,
    appearance::{Material, Options, Palette},
    store::{Filter, Item, Store},
};
use async_channel::Sender;
use controls::*;
use gpui_kit::{
    component::{
        checkbox::Checkbox,
        input::{Input, InputEvent, InputState},
        scroll::Scrollbar,
    },
    prelude::*,
    *,
};
use std::{
    collections::BTreeSet,
    rc::Rc,
    time::{Duration, Instant},
};

#[derive(Clone, Copy, PartialEq)]
enum Popup {
    Filter,
    Menu(i64),
    Preview(i64),
    Delete,
    ClearQueue,
    Choice(&'static str),
}

#[derive(Default)]
struct Filters {
    kind: usize,
    hide_stars: bool,
    date: String,
    since: Option<i64>,
}
#[derive(Default)]
struct Selection {
    multi: bool,
    ids: BTreeSet<i64>,
    anchor: Option<usize>,
}

pub struct Panel {
    db: Rc<Store>,
    tx: Sender<Command>,
    hotkey: bool,
    input: Entity<InputState>,
    date: Entity<InputState>,
    more: bool,
    focus: FocusHandle,
    switch_focus: FocusHandle,
    overlay_focus: FocusHandle,
    exiting: Vec<i64>,
    tab: Filter,
    filters: Filters,
    ids: Vec<i64>,
    scroll: ListState,
    dav_version: u8,
    migration_dir: Option<Entity<InputState>>,
    dav_fields: Option<[Entity<InputState>; 4]>,
    transfer: Option<files::Page>,
    pub picking: bool,
    lan_fields: Option<(Entity<InputState>, Entity<InputState>)>,
    confirm_lan: Option<String>,
    pub cloud: crate::dav::View,
    pub network: crate::lan::View,
    storage: Option<storage::Editor>,
    settings: bool,
    release: bool,
    expanded: bool,
    popup: Option<Popup>,
    menu_at: Point<Pixels>,
    selection: Selection,
    queue: Vec<i64>,
    undo: Vec<i64>,
    pending: Vec<i64>,
    pub palette: Palette,
    options: Options,
    epoch: usize,
    leaving: bool,
    page_epoch: usize,
    hover: Option<SharedString>,
    hovered_row: Option<i64>,
    list_started: Option<Instant>,
    list_direction: i8,
    star: Option<i64>,
    inserted: Vec<i64>,
    shift: Option<(usize, f32)>,
    change: usize,
    error: Option<String>,
}

impl Panel {
    pub fn new(
        db: Rc<Store>,
        tx: Sender<Command>,
        hotkey: bool,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> Self {
        let options = Options::load(&db);
        let palette = Palette::apply(options, window, cx);
        let input = cx.new(|cx| InputState::new(window, cx).placeholder("搜索剪贴板历史"));
        cx.subscribe(&input, |this, _, event: &InputEvent, cx| match event {
            InputEvent::Change => this.refresh(true, cx),
            InputEvent::PressEnter { .. }
                if this.popup.is_none() && !this.settings && !this.selection.multi =>
            {
                if let Some(i) = this.selection.anchor {
                    let _ = this.tx.try_send(Command::Write(this.ids[i], true));
                }
            }
            _ => cx.notify(),
        })
        .detach();
        input.update(cx, |s, cx| s.focus(window, cx));
        let date = cx.new(|cx| InputState::new(window, cx).placeholder("YYYY-MM-DD，留空不限"));
        let release = db.enabled("release").unwrap_or(false);
        let queue = db.queue().unwrap_or_default();
        let mut this = Self {
            db,
            tx,
            hotkey,
            input,
            date,
            more: false,
            focus: cx.focus_handle(),
            switch_focus: cx.focus_handle(),
            overlay_focus: cx.focus_handle(),
            exiting: Vec::new(),
            tab: Filter::History,
            filters: Filters::default(),
            ids: vec![],
            scroll: ListState::new(0, ListAlignment::Top, px(40.)),
            cloud: Default::default(),
            dav_version: 2,
            migration_dir: None,
            dav_fields: None,
            transfer: None,
            picking: false,
            lan_fields: None,
            confirm_lan: None,
            network: Default::default(),
            storage: None,
            settings: false,
            release,
            expanded: false,
            popup: None,
            menu_at: Point::default(),
            selection: Selection::default(),
            queue,
            undo: vec![],
            pending: vec![],
            palette,
            options,
            epoch: 0,
            leaving: false,
            page_epoch: 0,
            hover: None,
            hovered_row: None,
            list_started: None,
            list_direction: 0,
            star: None,
            inserted: vec![],
            shift: None,
            change: 0,
            error: None,
        };
        this.refresh(true, cx);
        this
    }

    // Render both 收藏 commands in the same frame to catch duplicate accessibility IDs.
    pub fn check_multi_select(&mut self, cx: &mut Context<Self>) {
        self.selection.multi = true;
        self.selection.ids.extend(&self.ids[..2]);
        cx.notify();
    }

    pub fn check_lan(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.network.enabled = true;
        self.network.addresses = "https://127.0.0.1:47381/".into();
        self.network
            .peers
            .push(("a".repeat(32), "Test".into(), true));
        self.open_lan(w, cx);
    }

    pub fn appearance(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.palette = Palette::apply(self.options, w, cx);
        cx.notify();
    }
    pub fn appear(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.leaving = false;
        self.epoch += 1;
        self.appearance(w, cx);
        self.close(w, cx);
    }
    pub fn disappear(&mut self, cx: &mut Context<Self>) {
        self.leaving = true;
        self.shift = None;
        self.inserted.clear();
        self.star = None;
        self.popup = None;
        self.hover = None;
        self.hovered_row = None;
        cx.notify();
    }
    fn close(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        self.popup = None;
        self.hover = None;
        self.hovered_row = None;
        if self.settings || self.tab == Filter::Queue || self.selection.multi {
            self.focus.focus(w, cx);
        } else {
            self.input.update(cx, |s, cx| s.focus(w, cx));
        }
        cx.notify();
    }
    fn open(&mut self, popup: Popup, w: &mut Window, cx: &mut Context<Self>) {
        if popup == Popup::Filter {
            self.date
                .update(cx, |s, cx| s.set_value(self.filters.date.clone(), w, cx));
        }
        self.popup = Some(popup);
        self.hover = None;
        self.hovered_row = None;
        self.overlay_focus.focus(w, cx);
        cx.notify();
    }
    fn navigate(&mut self, settings: bool, w: &mut Window, cx: &mut Context<Self>) {
        self.storage = None;
        self.settings = settings;
        self.migration_dir = None;
        self.dav_fields = None;
        self.transfer = None;
        self.lan_fields = None;
        self.confirm_lan = None;
        self.hover = None;
        self.hovered_row = None;
        self.page_epoch += 1;
        self.close(w, cx);
    }
    pub fn synced(&mut self, cx: &mut Context<Self>) {
        let selected = std::mem::take(&mut self.selection.ids);
        let multi = self.selection.multi;
        self.refresh(false, cx);
        if multi {
            self.selection.multi = true;
            self.selection.ids = selected
                .into_iter()
                .filter(|id| self.ids.contains(id))
                .collect();
        }
    }

    pub fn recorded(&mut self, id: i64, cx: &mut Context<Self>) {
        if self.tab == Filter::Queue {
            return;
        }
        let multi = self.selection.multi;
        let selected = std::mem::take(&mut self.selection.ids);
        let at_top = self.scroll.logical_scroll_top().item_ix == 0;
        self.refresh(!multi && at_top, cx);
        if multi {
            self.selection.multi = true;
            self.selection.ids = selected
                .into_iter()
                .filter(|id| self.ids.contains(id))
                .collect();
        }
        if self.ids.first() == Some(&id) && at_top && !self.settings && self.palette.motion {
            self.inserted = vec![id];
            self.animate_rows(cx);
        }
    }

    pub fn status(&mut self, message: String, cx: &mut Context<Self>) {
        self.error = Some(message.clone());
        cx.notify();
        cx.spawn(async move |view, cx| {
            cx.background_executor().timer(Duration::from_secs(3)).await;
            let _ = view.update(cx, |p, cx| {
                if p.error.as_ref() == Some(&message) {
                    p.error = None;
                    cx.notify();
                }
            });
        })
        .detach();
    }

    fn output(&mut self, id: i64, paste: bool, w: &mut Window, cx: &mut Context<Self>) {
        if self.popup.is_some() {
            self.close(w, cx);
        }
        let _ = self.tx.try_send(Command::Write(id, paste));
    }

    const PAGE: usize = 100;
    fn page(&self, after: Option<i64>, count: usize, cx: &App) -> rusqlite::Result<Vec<i64>> {
        let f = &self.filters;
        self.db.search(
            self.tab,
            &self.input.read(cx).value(),
            f.kind,
            f.hide_stars,
            f.since,
            (after, count + 1),
        )
    }
    fn older(&mut self, cx: &mut Context<Self>) {
        if !self.more {
            return;
        }
        let Ok(mut next) = self.page(self.ids.last().copied(), Self::PAGE, cx) else {
            self.status("无法读取更早记录".into(), cx);
            return;
        };
        self.more = next.len() > Self::PAGE;
        next.truncate(Self::PAGE);
        let top = self.scroll.logical_scroll_top();
        let old_len = self.ids.len();
        let existing: BTreeSet<_> = self.ids.iter().copied().collect();
        self.ids
            .extend(next.into_iter().filter(|id| !existing.contains(id)));
        self.scroll.splice(
            old_len..old_len + 1,
            self.ids.len() - old_len + usize::from(self.more),
        );
        self.scroll.scroll_to(top);
        cx.notify();
    }
    fn refresh(&mut self, reset: bool, cx: &mut Context<Self>) {
        let count = if reset {
            Self::PAGE
        } else {
            Self::PAGE.max(self.ids.len())
        };
        let rows = if self.tab == Filter::Queue {
            Ok(self.queue.clone())
        } else {
            self.page(None, count, cx)
        };
        match rows {
            Ok(mut ids) => {
                self.more = self.tab != Filter::Queue && ids.len() > count;
                if self.more {
                    ids.truncate(count);
                }
                let top = self.scroll.logical_scroll_top();
                let current = self.selection.anchor.and_then(|i| self.ids.get(i)).copied();
                self.ids = ids;
                self.hovered_row = None;
                self.scroll
                    .reset_with_uniform_height(self.ids.len() + usize::from(self.more), px(106.));
                if reset && !self.ids.is_empty() {
                    self.scroll.scroll_to_reveal_item(0);
                }
                if !reset && top.item_ix < self.ids.len() {
                    self.scroll.scroll_to(top);
                }
                let anchor = if reset {
                    None
                } else {
                    current.and_then(|id| self.ids.iter().position(|&value| value == id))
                };
                self.selection = Selection {
                    anchor: anchor.or_else(|| (!self.ids.is_empty()).then_some(0)),
                    ..Default::default()
                };
                self.exiting.clear();
                self.inserted.clear();
                self.shift = None;
                self.star = None;
                self.error = None;
            }
            Err(e) => self.error = Some(e.to_string()),
        }
        cx.notify();
    }
    fn key(&mut self, event: &KeyDownEvent, w: &mut Window, cx: &mut Context<Self>) {
        let key = event.keystroke.key.as_str();
        if key == "escape" {
            if self.popup.is_some() {
                self.close(w, cx);
            } else if self.settings {
                self.navigate(self.storage.is_some(), w, cx);
            } else if self.selection.multi {
                self.selection.toggle_multi();
                cx.notify();
            } else {
                let _ = self.tx.try_send(Command::Hide);
            }
            cx.stop_propagation();
        } else if self.popup.is_none() && !self.settings && !self.ids.is_empty() {
            match key {
                "delete" if !self.input.read(cx).focus_handle(cx).is_focused(w) => {
                    let ids = if self.selection.multi {
                        self.selection.ids.iter().copied().collect::<Vec<_>>()
                    } else {
                        self.selection
                            .anchor
                            .and_then(|i| self.ids.get(i))
                            .copied()
                            .into_iter()
                            .collect()
                    };
                    if !ids.is_empty() {
                        self.confirm_remove(ids, w, cx);
                    }
                }
                "up" | "down" if !self.selection.multi => {
                    self.focus.focus(w, cx);
                    if key == "down"
                        && self.selection.anchor == Some(self.ids.len() - 1)
                        && self.more
                    {
                        self.older(cx);
                    }
                    let idx = match (self.selection.anchor, key) {
                        (Some(i), "up") => i.saturating_sub(1),
                        (Some(i), _) => (i + 1).min(self.ids.len() - 1),
                        _ => 0,
                    };
                    self.selection.anchor = Some(idx);
                    self.scroll.scroll_to_reveal_item(idx);
                    cx.notify();
                }
                "enter" if !self.selection.multi && self.focus.is_focused(w) => {
                    if let Some(i) = self.selection.anchor {
                        self.output(self.ids[i], true, w, cx);
                    }
                }
                _ => return,
            }
            cx.stop_propagation();
        }
    }

    fn heading(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        bar()
            .h(px(48.))
            .gap(px(12.))
            .flex_shrink_0()
            .child(
                bar()
                    .flex_1()
                    .h_full()
                    .gap(px(12.))
                    .when(self.popup.is_none(), |d| {
                        d.window_control_area(WindowControlArea::Drag)
                    })
                    .child(
                        bar()
                            .size(px(34.))
                            .rounded(px(10.))
                            .justify_center()
                            .bg(p.accent)
                            .text_color(p.on_accent)
                            .child(glyph("\u{e8c8}").text_size(px(18.))),
                    )
                    .child(heading("Clip")),
            )
            .child(
                self.tool("close", "\u{e711}", "隐藏窗口", w, cx)
                    .hover(|s| s.bg(rgb(0xc42b1c)).text_color(white()))
                    .on_click(cx.listener(|this, _, _, _| {
                        let _ = this.tx.try_send(Command::Hide);
                    })),
            )
    }
}

impl Render for Panel {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let p = self.palette;
        let page = if self.transfer.is_some() {
            self.file_page(w, cx)
        } else if self.storage.is_some() {
            self.storage_page(w, cx)
        } else if self.dav_fields.is_some() {
            self.dav_page(w, cx)
        } else if self.lan_fields.is_some() {
            self.lan_page(w, cx)
        } else if self.settings {
            self.preferences(w, cx)
        } else {
            self.history(w, cx)
        };
        let dx = if self.settings { 24. } else { -24. };
        let page = if p.motion && self.page_epoch > 0 {
            page.with_animation(
                ("page", self.page_epoch),
                animation(if self.settings { 250 } else { 167 }),
                move |d, t| d.relative().left(px(dx * (1. - t))).opacity(t),
            )
            .into_any_element()
        } else {
            page.into_any_element()
        };
        let shell = stack()
            .size_full()
            .gap(px(16.))
            .px(px(24.))
            .pt(px(6.))
            .pb(px(16.))
            .child(self.heading(w, cx))
            .child(page)
            .when_some(self.error.clone(), |s, e| {
                s.child(div().text_size(px(12.)).text_color(p.danger).child(e))
            });
        let leaving = self.leaving;
        let shell = if p.motion {
            shell
                .with_animation(
                    ("panel", self.epoch * 2 + leaving as usize),
                    animation(if leaving { 83 } else { 167 }),
                    move |d, t| {
                        let a = if leaving { 1. - t } else { t };
                        d.opacity(a).relative().top(px((1. - a) * 8.))
                    },
                )
                .into_any_element()
        } else {
            shell.into_any_element()
        };
        div()
            .relative()
            .size_full()
            .overflow_hidden()
            .bg(p.surface)
            .text_color(p.text)
            .font_family("Segoe UI Variable Text")
            .text_size(px(14.))
            .track_focus(&self.focus)
            .on_key_down(cx.listener(Self::key))
            .child(shell)
            .when_some(self.popup, |d, popup| d.child(self.overlay(popup, w, cx)))
    }
}
