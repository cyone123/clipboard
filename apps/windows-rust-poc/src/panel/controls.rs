use super::*;
use gpui_kit::{
    base::motion::{Transition, transition},
    component::tooltip::Tooltip,
};

pub(super) fn smooth_step(t: f32) -> f32 {
    t * t * (3. - 2. * t)
}

// Interpolate premultiplied colors so the translucent control fill doesn't
// turn into an opaque gray flash on its way to the accent.
fn mix_fill(from: Hsla, to: Hsla, t: f32) -> Hsla {
    let alpha = from.a * (1. - t) + to.a * t;
    if alpha == 0. {
        return transparent_black();
    }
    from.blend(to.alpha(to.a * t / alpha)).alpha(alpha)
}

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
        let sample = |key: String, target: bool, ms, w: &mut Window, cx: &mut App| {
            let end = if target { 1f32 } else { 0. };
            if p.motion {
                transition(
                    key,
                    end,
                    Transition::new(Duration::from_millis(ms)).ease(smooth_step),
                    w,
                    cx,
                )
            } else {
                end
            }
        };
        let t = sample(
            format!("hover-{id}"),
            hover,
            if hover { 83 } else { 133 },
            w,
            cx,
        );
        let active = sample(
            format!("active-{id}"),
            selected,
            if selected { 167 } else { 183 },
            w,
            cx,
        );
        let base = if subtle {
            transparent_black()
        } else {
            p.control
        };
        let hovered = if subtle || p.contrast {
            p.hover
        } else {
            p.control.alpha(p.control.a + (1. - p.control.a) * 0.035)
        };
        let rest = mix_fill(base, hovered, t);
        let fill = mix_fill(rest, p.accent.opacity(1. - 0.065 * t), active);
        let ink = smooth_step(((active - 0.32) / 0.32).clamp(0., 1.));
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
            .text_color(mix_fill(p.text, p.on_accent, ink))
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
                } else if subtle {
                    p.pressed
                } else {
                    base.opacity(0.72)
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

#[cfg(test)]
mod tests {
    use super::{Hsla, Rgba, mix_fill, rgb, smooth_step, white};

    #[test]
    fn translucent_button_keeps_accent_during_transition() {
        let rest = white().alpha(0.065);
        let blue = Hsla::from(rgb(0x4cc2ff));
        assert_eq!(mix_fill(rest, blue, 0.), rest);
        assert_eq!(mix_fill(rest, blue, 1.), blue);
        let mid = Rgba::from(mix_fill(rest, blue, 0.5));
        assert!((mid.a - 0.5325).abs() < 0.001);
        assert!(mid.r < 0.36 && mid.b > 0.99);
    }

    #[test]
    fn easing_starts_and_finishes_gently() {
        assert_eq!(smooth_step(0.), 0.);
        assert!(smooth_step(0.1) < 0.04);
        assert_eq!(smooth_step(0.5), 0.5);
        assert!(smooth_step(0.9) > 0.96);
        assert_eq!(smooth_step(1.), 1.);
    }
}
