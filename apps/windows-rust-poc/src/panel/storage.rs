use super::{settings::group, *};
use crate::retention::{FIELDS, MIB, Usage};
use gpui_kit::component::input::NumberInput;

pub(super) struct Editor {
    fields: [Entity<InputState>; 4],
    usage: Usage,
    budget: usize,
}
impl Panel {
    pub(super) fn open_storage(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let Ok(usage) = self.db.usage() else {
            self.status("无法读取存储统计".into(), cx);
            return;
        };
        let values = self.db.limits();
        let fields = std::array::from_fn(|i| {
            cx.new(|cx| {
                InputState::new(w, cx)
                    .default_value(values[i].to_string())
                    .min(if i == 3 { 0. } else { 1. })
                    .max(FIELDS[i].2 as f64)
            })
        });
        self.navigate(true, w, cx);
        self.storage = Some(Editor {
            fields,
            usage,
            budget: values[1],
        });
    }
    fn save_storage(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let editor = self.storage.as_ref().unwrap();
        let mut values = [0; 4];
        for (i, field) in editor.fields.iter().enumerate() {
            let min = usize::from(i != 3);
            let max = FIELDS[i].2;
            let Some(v) = field
                .read(cx)
                .value()
                .parse()
                .ok()
                .filter(|v| (min..=max).contains(v))
            else {
                self.status(format!("第 {} 项请输入 {min} 至 {max} 的整数", i + 1), cx);
                return;
            };
            values[i] = v;
        }
        if self.db.apply_limits(values).is_err() {
            self.status("保存失败，原设置已保留".into(), cx);
            return;
        }
        self.navigate(true, w, cx);
        self.refresh(true, cx);
        self.status("已保存，已按新规则清理非收藏历史".into(), cx);
    }
    pub(super) fn storage_page(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        let editor = self.storage.as_ref().unwrap();
        let u = &editor.usage;
        let mib = |n: u64| format!("{:.1} MiB", n as f64 / MIB as f64);
        let small = |s: String| div().text_color(p.muted).text_size(px(12.)).child(s);
        let mut stats = group(p)
            .gap(px(7.))
            .py(px(12.))
            .child(format!("历史 {} 条 · 收藏 {} 条", u.count, u.stars))
            .child(small(format!(
                "历史图片 {}，含收藏 {}",
                mib(u.images),
                mib(u.pinned)
            )))
            .child(small(format!(
                "队列图片 {}（可能与历史共用）",
                mib(u.queued)
            )))
            .child(small(format!(
                "数据库已用 {}，磁盘可用 {}",
                mib(u.total),
                u.free.map(mib).unwrap_or_else(|| "未知".into())
            )));
        if u.pinned > editor.budget as u64 * MIB {
            stats = stats.child(
                div()
                    .text_color(p.danger)
                    .child("收藏已超图片预算，新图片可能无法保留。"),
            );
        }
        if u.free.is_some_and(|v| v < 100 * MIB) {
            stats = stats.child(
                div()
                    .text_color(p.danger)
                    .child("可用空间不足 100 MiB，已暂停保存新图片。"),
            );
        }
        let mut limits = group(p).gap(px(10.)).py(px(12.));
        for (label, field) in [
            "非收藏条数",
            "图片总量（MiB）",
            "单图上限（MiB）",
            "保留天数（0 不限）",
        ]
        .into_iter()
        .zip(&editor.fields)
        {
            limits = limits.child(
                bar()
                    .child(div().flex_1().child(label))
                    .child(div().w(px(148.)).child(NumberInput::new(field))),
            );
        }
        let mut days = bar();
        for (label, v) in [("不限", "0"), ("7 天", "7"), ("30 天", "30")] {
            days = days.child(
                self.button(label, "", false, w, cx)
                    .flex_1()
                    .on_click(cx.listener(move |this, _, w, cx| {
                        this.storage.as_ref().unwrap().fields[3]
                            .update(cx, |s, cx| s.set_value(v, w, cx));
                    })),
            );
        }
        stack()
            .min_h_0()
            .flex_1()
            .gap(px(12.))
            .child(
                bar()
                    .child(
                        self.tool("storage-back", "\u{e72b}", "返回设置", w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.navigate(true, w, cx))),
                    )
                    .child(heading("历史记录与存储")),
            )
            .child(
                stack()
                    .id("storage-scroll")
                    .flex_1()
                    .min_h_0()
                    .overflow_y_scroll()
                    .gap(px(10.))
                    .child(stats)
                    .child(limits.child(days))
                    .child(small(
                        "可自定义保留天数。按最近复制时间清理本机历史，保留收藏和队列快照。".into(),
                    )),
            )
            .child(
                bar()
                    .justify_end()
                    .child(
                        self.button("取消", "", false, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.navigate(true, w, cx))),
                    )
                    .child(
                        self.button("保存", "", true, w, cx)
                            .on_click(cx.listener(|this, _, w, cx| this.save_storage(w, cx))),
                    ),
            )
    }
}
