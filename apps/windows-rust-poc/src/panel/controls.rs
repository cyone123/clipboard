use super::*;
use gpui_kit::{
    base::motion::{Transition, transition},
    component::tooltip::Tooltip,
};

pub fn glyph(icon: &'static str) -> Div {
    div()
        .font_family("Segoe Fluent Icons")
        .text_size(px(14.))
        .child(icon)
}
pub fn bar() -> Div {
    div().flex().items_center().gap(px(8.))
}
pub fn stack() -> Div {
    div().flex().flex_col()
}
pub fn heading(title: impl Into<SharedString>) -> Div {
    div()
        .font_weight(FontWeight::SEMIBOLD)
        .text_size(px(18.))
        .child(title.into())
}
pub fn animation(ms: u64) -> Animation {
    Animation::new(Duration::from_millis(ms)).with_easing(|x| 1. - (1. - x).powi(3))
}
pub fn tip(d: Stateful<Div>, name: &'static str) -> Stateful<Div> {
    d.aria_label(name)
        .tooltip(move |w, cx| Tooltip::new(name).build(w, cx))
}
pub fn icon_button(id: impl Into<ElementId>, icon: &'static str, p: Palette) -> Stateful<Div> {
    bar()
        .id(id)
        .role(Role::Button)
        .focusable()
        .tab_stop(true)
        .size(px(30.))
        .justify_center()
        .rounded(px(4.))
        .cursor_pointer()
        .border_1()
        .border_color(transparent_black())
        .hover(move |s| s.bg(p.hover))
        .active(move |s| s.bg(p.pressed))
        .focus_visible(move |s| s.border_color(p.text))
        .child(glyph(icon))
}

impl Panel {
    pub(super) fn base_button(
        &self,
        id: &'static str,
        selected: bool,
        subtle: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> Stateful<Div> {
        let p = self.palette;
        let hover = self.hover.as_deref() == Some(id);
        let sample = |id: String, target: bool, w: &mut Window, cx: &mut App| {
            let end = if target { 1f32 } else { 0. };
            if p.motion {
                transition(id, end, Transition::new(Duration::from_millis(83)), w, cx)
            } else {
                end
            }
        };
        let t = sample(format!("hover-{id}"), hover, w, cx);
        let active = sample(format!("active-{id}"), selected, w, cx);
        let base = if subtle {
            transparent_black()
        } else {
            p.control
        };
        let rest = if subtle {
            p.hover.opacity(t)
        } else {
            base.blend(p.hover.opacity(t))
        };
        let fill = rest
            .blend(p.accent.alpha(active))
            .alpha(rest.a + (1. - rest.a) * active - 0.08 * t * active);
        bar()
            .id(id)
            .role(Role::Button)
            .focusable()
            .tab_stop(true)
            .h(px(34.))
            .px(px(9.))
            .gap(px(4.))
            .justify_center()
            .rounded(px(4.))
            .border_1()
            .border_color(if subtle { transparent_black() } else { p.line })
            .bg(fill)
            .text_color(if selected { p.on_accent } else { p.text })
            .cursor_pointer()
            .on_hover(cx.listener(move |this, &over, _, cx| {
                if over {
                    this.hover = Some(id.into());
                } else if this.hover.as_deref() == Some(id) {
                    this.hover = None;
                }
                cx.notify();
            }))
            .active(move |s| {
                s.bg(if selected {
                    p.accent.opacity(0.8)
                } else {
                    base.blend(p.pressed)
                })
            })
            .focus_visible(move |s| s.border_color(p.text))
    }
    pub(super) fn tool(
        &self,
        id: &'static str,
        icon: &'static str,
        label: &'static str,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> Stateful<Div> {
        tip(
            self.base_button(id, false, true, w, cx)
                .w(px(34.))
                .child(glyph(icon)),
            label,
        )
    }
    pub(super) fn button(
        &self,
        label: &'static str,
        icon: &'static str,
        selected: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> Stateful<Div> {
        self.base_button(label, selected, false, w, cx)
            .aria_label(label)
            .when(!icon.is_empty(), |d| {
                d.child(glyph(icon).text_size(px(12.)))
            })
            .child(label)
    }
    pub(super) fn search(&self, w: &mut Window, cx: &mut Context<Self>) -> Div {
        let p = self.palette;
        let focused = self.input.focus_handle(cx).is_focused(w);
        let t = if p.motion {
            transition(
                "search-focus",
                if focused { 1f32 } else { 0. },
                Transition::new(Duration::from_millis(83)),
                w,
                cx,
            )
        } else {
            focused as u8 as f32
        };
        bar()
            .h(px(34.))
            .relative()
            .flex_shrink_0()
            .rounded(px(4.))
            .overflow_hidden()
            .bg(if focused { p.popup } else { p.control })
            .border_1()
            .border_color(p.line)
            .child(
                Input::new(&self.input)
                    .appearance(false)
                    .bordered(false)
                    .focus_bordered(false)
                    .cleanable(true)
                    .suffix(glyph("\u{e721}").text_color(p.muted))
                    .w_full(),
            )
            .child(
                div()
                    .absolute()
                    .bottom_0()
                    .left_0()
                    .right_0()
                    .h(px(1. + t))
                    .bg(p.muted.opacity(0.72).blend(p.link.alpha(t))),
            )
    }
}
