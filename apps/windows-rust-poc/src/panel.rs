use crate::{
    Command, pictures,
    store::{Filter, Item, Store},
};
use async_channel::Sender;
use gpui_kit::{
    component::{
        ActiveTheme, Theme, ThemeMode,
        input::{Input, InputEvent, InputState},
        switch::Switch,
    },
    prelude::*,
    *,
};
use std::{rc::Rc, sync::Arc};

#[derive(Clone, Copy)]
struct Palette {
    surface: Hsla,
    card: Hsla,
    hover: Hsla,
    line: Hsla,
    text: Hsla,
    muted: Hsla,
    accent: Hsla,
    tint: Hsla,
}

impl Palette {
    fn new(dark: bool) -> Self {
        let color = |light, dark_value| rgb(if dark { dark_value } else { light }).into();
        Self {
            surface: color(0xf3f5f8, 0x202124),
            card: color(0xffffff, 0x2b2c30),
            hover: color(0xe8edf3, 0x383a40),
            line: color(0xe1e5ea, 0x414348),
            text: color(0x1b1c20, 0xf4f5f6),
            muted: color(0x616871, 0xb5bbc5),
            accent: color(0x0067c0, 0x68c5ff),
            tint: color(0xe0effe, 0x173e57),
        }
    }
}

fn glyph(icon: &'static str) -> Div {
    div()
        .font_family("Segoe Fluent Icons")
        .text_size(px(16.))
        .child(icon)
}

fn bar() -> Div {
    div().flex().items_center().gap(px(8.))
}
fn stack() -> Div {
    div().flex().flex_col()
}
fn tool(id: &'static str, icon: &'static str, p: Palette) -> Stateful<Div> {
    bar()
        .id(id)
        .size(px(32.))
        .justify_center()
        .rounded(px(5.))
        .cursor_pointer()
        .hover(move |s| s.bg(p.hover))
        .child(glyph(icon))
}

pub struct Panel {
    db: Rc<Store>,
    tx: Sender<Command>,
    hotkey: bool,
    input: Entity<InputState>,
    filter: Filter,
    ids: Vec<i64>,
    scroll: UniformListScrollHandle,
    photos: Vec<Arc<Image>>,
    settings: bool,
    preview: Option<Item>,
    release: bool,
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
        let input = cx.new(|cx| InputState::new(window, cx).placeholder("搜索历史记录或来源应用"));
        cx.subscribe(&input, |this, _, event: &InputEvent, cx| {
            if matches!(event, InputEvent::Change) {
                this.refresh(true, cx);
            }
        })
        .detach();
        input.update(cx, |s, cx| s.focus(window, cx));
        let release = db.enabled("release").unwrap_or(false);
        let mut this = Self {
            db,
            tx,
            hotkey,
            input,
            filter: Filter::History,
            ids: vec![],
            scroll: UniformListScrollHandle::new(),
            photos: pictures::landscapes(),
            settings: false,
            preview: None,
            release,
            error: None,
        };
        this.refresh(false, cx);
        this
    }

    fn refresh(&mut self, reset: bool, cx: &mut Context<Self>) {
        let query = self.input.read(cx).value();
        match self.db.search(self.filter, &query) {
            Ok(ids) => {
                self.ids = ids;
                self.error = None;
            }
            Err(e) => self.error = Some(e.to_string()),
        }
        if reset {
            self.scroll.scroll_to_item(0, ScrollStrategy::Top);
        }
        cx.notify();
    }

    fn back(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        self.settings = false;
        self.preview = None;
        self.input.update(cx, |s, cx| s.focus(window, cx));
        cx.notify();
    }

    fn heading(&self, p: Palette, cx: &mut Context<Self>) -> Div {
        let sub = self.settings || self.preview.is_some();
        let title = if self.settings {
            "设置"
        } else if sub {
            "预览"
        } else {
            "Clip"
        };
        bar()
            .h(px(44.))
            .flex_shrink_0()
            .when(sub, |d| {
                d.child(
                    tool("back", "\u{e72b}", p)
                        .on_click(cx.listener(|this, _, w, cx| this.back(w, cx))),
                )
            })
            .when(!sub, |d| {
                d.child(glyph("\u{e77f}").text_color(p.accent).text_size(px(20.)))
            })
            .child(
                bar()
                    .flex_1()
                    .h_full()
                    .on_mouse_down(MouseButton::Left, |_, w, _| w.start_window_move())
                    .child(
                        div()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_size(px(18.))
                            .child(title),
                    ),
            )
            .when(!sub, |d| {
                d.child(
                    tool("settings", "\u{e713}", p).on_click(cx.listener(|this, _, _, cx| {
                        this.settings = true;
                        cx.notify();
                    })),
                )
            })
            .child(
                tool("hide", "\u{e711}", p).on_click(cx.listener(|this, _, _, _| {
                    let _ = this.tx.try_send(Command::Hide);
                })),
            )
    }

    fn history(&self, p: Palette, cx: &mut Context<Self>) -> Div {
        let mut tabs = bar().gap(px(4.)).flex_shrink_0();
        for (filter, label, icon) in [
            (Filter::History, "历史", "\u{e81c}"),
            (Filter::Favorites, "收藏", "\u{e734}"),
            (Filter::Images, "图片", "\u{eb9f}"),
        ] {
            let selected = self.filter == filter;
            tabs = tabs.child(
                bar()
                    .id(label)
                    .px(px(12.))
                    .h(px(32.))
                    .rounded(px(6.))
                    .cursor_pointer()
                    .hover(move |s| s.bg(p.hover))
                    .when(selected, |s| s.bg(p.tint).text_color(p.accent))
                    .child(glyph(icon).text_size(px(14.)))
                    .child(label)
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.filter = filter;
                        this.refresh(true, cx);
                    })),
            );
        }
        let view = cx.entity();
        let list = uniform_list("records", self.ids.len(), move |range, _, cx| {
            view.update(cx, |panel, cx| {
                range
                    .map(|i| match panel.db.item(panel.ids[i]) {
                        Ok(item) => panel.row(item, p, cx),
                        Err(e) => div().h(px(76.)).child(e.to_string()),
                    })
                    .collect()
            })
        })
        .track_scroll(&self.scroll)
        .size_full();
        stack()
            .flex_1()
            .min_h_0()
            .gap(px(12.))
            .child(
                Input::new(&self.input)
                    .cleanable(true)
                    .prefix(glyph("\u{e721}").text_color(p.muted)),
            )
            .child(
                tabs.child(div().flex_1()).child(
                    div()
                        .text_color(p.muted)
                        .text_size(px(12.))
                        .child(format!("{} 条", self.ids.len())),
                ),
            )
            .child(stack().flex_1().min_h_0().when_else(
                self.ids.is_empty(),
                |s| {
                    s.justify_center()
                        .items_center()
                        .text_color(p.muted)
                        .child("没有匹配的记录")
                },
                |s| s.child(list),
            ))
    }

    fn row(&self, item: Item, p: Palette, cx: &mut Context<Self>) -> Div {
        let Item {
            id,
            title,
            source,
            picture,
            favorite,
        } = item;
        let minutes = (5000 - id) * 3;
        let time = match minutes {
            0 => "刚刚".into(),
            1..60 => format!("{minutes} 分钟前"),
            60..1440 => format!("{} 小时前", minutes / 60),
            _ => format!("{} 天前", minutes / 1440),
        };
        let thumb = div()
            .w(px(62.))
            .h(px(44.))
            .rounded(px(5.))
            .overflow_hidden()
            .flex_shrink_0();
        let thumb = match picture {
            Some(i) => thumb.child(
                img(self.photos[i].clone())
                    .size_full()
                    .object_fit(ObjectFit::Cover),
            ),
            None => thumb
                .flex()
                .items_center()
                .justify_center()
                .bg(p.tint)
                .text_color(p.accent)
                .child(
                    glyph(if title.starts_with("https") {
                        "\u{e71b}"
                    } else {
                        "\u{e8a5}"
                    })
                    .text_size(px(21.)),
                ),
        };
        div().h(px(76.)).w_full().pb(px(6.)).child(
            bar()
                .size_full()
                .gap(px(6.))
                .px(px(10.))
                .rounded(px(8.))
                .border_1()
                .border_color(p.line)
                .bg(p.card)
                .hover(move |s| s.bg(p.hover))
                .child(
                    bar()
                        .id(("preview", id as usize))
                        .flex_1()
                        .min_w_0()
                        .h_full()
                        .gap(px(12.))
                        .cursor_pointer()
                        .child(thumb)
                        .child(
                            stack()
                                .flex_1()
                                .min_w_0()
                                .gap(px(5.))
                                .child(div().truncate().child(title))
                                .child(
                                    bar()
                                        .text_size(px(12.))
                                        .text_color(p.muted)
                                        .child(source)
                                        .child("·")
                                        .child(time),
                                ),
                        )
                        .on_click(cx.listener(move |this, _, _, cx| {
                            match this.db.item(id) {
                                Ok(item) => this.preview = Some(item),
                                Err(e) => this.error = Some(e.to_string()),
                            }
                            cx.notify();
                        })),
                )
                .child(
                    bar()
                        .id(("star", id as usize))
                        .size(px(30.))
                        .justify_center()
                        .rounded(px(5.))
                        .cursor_pointer()
                        .hover(move |s| s.bg(p.card))
                        .text_color(if favorite { p.accent } else { p.muted })
                        .child(glyph(if favorite { "\u{e735}" } else { "\u{e734}" }))
                        .on_click(cx.listener(move |this, _, _, cx| match this.db.toggle(id) {
                            Ok(()) => this.refresh(false, cx),
                            Err(e) => {
                                this.error = Some(e.to_string());
                                cx.notify();
                            }
                        })),
                ),
        )
    }

    fn preferences(&self, p: Palette, cx: &mut Context<Self>) -> Div {
        let mut page = stack().gap(px(10.)).pt(px(8.)).flex_1();
        for (key, title, hint, value) in [
            (
                "dark",
                "深色模式",
                "切换窗口和控件配色",
                cx.theme().is_dark(),
            ),
            (
                "release",
                "隐藏时释放窗口",
                "重新唤出时创建新窗口，清空搜索条件",
                self.release,
            ),
        ] {
            page = page.child(
                bar()
                    .bg(p.card)
                    .border_1()
                    .border_color(p.line)
                    .rounded(px(8.))
                    .p(px(16.))
                    .child(
                        stack()
                            .flex_1()
                            .gap(px(5.))
                            .child(title)
                            .child(div().text_size(px(12.)).text_color(p.muted).child(hint)),
                    )
                    .child(Switch::new(key).checked(value).on_change(cx.listener(
                        move |this, &value, w, cx| {
                            if let Err(e) = this.db.set(key, value) {
                                this.error = Some(e.to_string());
                            } else if key == "dark" {
                                Theme::change(
                                    if value {
                                        ThemeMode::Dark
                                    } else {
                                        ThemeMode::Light
                                    },
                                    Some(w),
                                    cx,
                                );
                            } else {
                                this.release = value;
                            }
                            cx.notify();
                        },
                    ))),
            );
        }
        page.child(
            div()
                .mt(px(12.))
                .text_color(p.muted)
                .child("原型使用 5000 条本地示例，不监听系统剪贴板。"),
        )
        .child(
            div()
                .text_color(p.muted)
                .child("右键单击托盘图标可释放窗口或退出。"),
        )
        .child(div().flex_1())
        .child(
            bar()
                .id("quit")
                .justify_center()
                .rounded(px(6.))
                .bg(p.card)
                .border_1()
                .border_color(p.line)
                .h(px(36.))
                .hover(move |s| s.bg(p.hover))
                .cursor_pointer()
                .child("退出原型")
                .on_click(cx.listener(|this, _, _, _| {
                    let _ = this.tx.try_send(Command::Quit);
                })),
        )
    }
}

impl Render for Panel {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let p = Palette::new(cx.theme().is_dark());
        let body = if self.settings {
            self.preferences(p, cx)
        } else if let Some(item) = &self.preview {
            stack()
                .flex_1()
                .p(px(16.))
                .gap(px(12.))
                .bg(p.card)
                .rounded(px(8.))
                .when_some(item.picture, |s, i| {
                    s.child(
                        img(self.photos[i].clone())
                            .w_full()
                            .h(px(252.))
                            .object_fit(ObjectFit::Contain),
                    )
                })
                .child(item.title.clone())
                .child(div().text_color(p.muted).child(item.source.clone()))
        } else {
            self.history(p, cx)
        };
        stack()
            .size_full()
            .bg(p.surface)
            .text_color(p.text)
            .font_family("Segoe UI Variable Text")
            .text_size(px(14.))
            .px(px(16.))
            .py(px(8.))
            .gap(px(10.))
            .child(self.heading(p, cx))
            .child(body)
            .when_some(self.error.clone(), |d, e| {
                d.child(div().text_color(rgb(0xc42b1c)).child(e))
            })
            .child(
                bar()
                    .justify_between()
                    .text_size(px(12.))
                    .text_color(p.muted)
                    .child("Clip  ·  模拟数据")
                    .child(if self.hotkey {
                        "Ctrl + Alt + B   显示 / 隐藏"
                    } else {
                        "快捷键不可用，请使用托盘"
                    }),
            )
            .on_key_down(cx.listener(|this, e: &KeyDownEvent, w, cx| {
                if e.keystroke.key == "escape" {
                    if this.settings || this.preview.is_some() {
                        this.back(w, cx);
                    } else {
                        let _ = this.tx.try_send(Command::Hide);
                    }
                }
            }))
    }
}
