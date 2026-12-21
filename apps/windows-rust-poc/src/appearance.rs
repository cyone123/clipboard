use crate::{native, store::Store};
use gpui_kit::{
    component::{Theme, ThemeMode},
    *,
};
use native_theme::{Contrast, MotionPreference, Scheme};
use windows_sys::{
    Win32::{
        Foundation::HWND,
        Graphics::Dwm::*,
        System::Registry::*,
        UI::WindowsAndMessaging::{GWL_EXSTYLE, GetWindowLongW, WS_EX_NOREDIRECTIONBITMAP},
    },
    core::w,
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum Material {
    Solid = 1,
    Mica = 2,
    Acrylic = 3,
    Alt = 4,
}
impl Material {
    pub const ALL: [Self; 4] = [Self::Acrylic, Self::Mica, Self::Alt, Self::Solid];
    pub fn label(self) -> &'static str {
        match self {
            Self::Solid => "纯色",
            Self::Acrylic => "亚克力",
            Self::Mica => "云母",
            Self::Alt => "云母 Alt",
        }
    }
}

#[derive(Clone, Copy, Default)]
pub struct Options {
    pub theme: usize,
    pub material: usize,
    pub motion: usize,
}
impl Options {
    pub fn load(db: &Store) -> Self {
        Self {
            theme: db.option(
                "theme",
                if db.enabled("dark").unwrap_or(false) {
                    2
                } else {
                    0
                },
                3,
            ),
            material: db.option("material", 0, 4),
            motion: db.option("motion", 0, 3),
        }
    }
}

#[derive(Clone, Copy)]
pub struct Palette {
    pub surface: Hsla,
    pub card: Hsla,
    pub popup: Hsla,
    pub control: Hsla,
    pub hover: Hsla,
    pub pressed: Hsla,
    pub line: Hsla,
    pub text: Hsla,
    pub muted: Hsla,
    pub accent: Hsla,
    pub on_accent: Hsla,
    pub link: Hsla,
    pub danger: Hsla,
    pub actual: Material,
    pub motion: bool,
    pub contrast: bool,
}

fn color(c: native_theme::Color) -> Hsla {
    Rgba {
        r: c.r,
        g: c.g,
        b: c.b,
        a: c.a,
    }
    .into()
}

fn transparency_enabled() -> bool {
    let mut enabled = 1u32;
    unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            w!("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"),
            w!("EnableTransparency"),
            RRF_RT_REG_DWORD,
            std::ptr::null_mut(),
            (&mut enabled as *mut u32).cast(),
            &mut 4,
        );
    }
    enabled != 0
}

fn attribute(hwnd: HWND, key: u32, value: u32) -> bool {
    unsafe { DwmSetWindowAttribute(hwnd, key, (&value as *const u32).cast(), 4) >= 0 }
}

fn backdrop(window: &Window, requested: Material, dark: bool) -> Material {
    let hwnd = native::hwnd(window);
    attribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE as u32, dark as u32);
    // GPUI's Blurred path uses an older accent policy. Use the DWM system
    // backdrop for all three materials and a premultiplied GPUI surface.
    let composition =
        unsafe { GetWindowLongW(hwnd, GWL_EXSTYLE) as u32 & WS_EX_NOREDIRECTIONBITMAP != 0 };
    if requested != Material::Solid && composition {
        window.set_background_appearance(match requested {
            Material::Alt => WindowBackgroundAppearance::MicaAltBackdrop,
            _ => WindowBackgroundAppearance::MicaBackdrop,
        });
        if attribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE as u32, requested as u32) {
            return requested;
        }
    }
    attribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE as u32, DWMSBT_NONE as u32);
    window.set_background_appearance(WindowBackgroundAppearance::Opaque);
    Material::Solid
}

fn effective(opt: Options, high: bool, transparent: bool, system_motion: bool) -> (Material, bool) {
    let material = if high || !transparent {
        Material::Solid
    } else {
        Material::ALL[opt.material]
    };
    let motion = !high
        && match opt.motion {
            1 => true,
            2 => false,
            _ => system_motion,
        };
    (material, motion)
}

impl Palette {
    pub fn apply(opt: Options, window: &mut Window, cx: &mut App) -> Self {
        let system = native_theme::Theme::from_system_or_default();
        let mut context = system.context().clone();
        let contrast = context.contrast == Contrast::High;
        if !contrast {
            context.scheme = match opt.theme {
                1 => Scheme::Light,
                2 => Scheme::Dark,
                _ => context.scheme,
            };
        }
        let dark = context.scheme == Scheme::Dark;
        let (material, motion) = effective(
            opt,
            contrast,
            !context.reduced_transparency && transparency_enabled(),
            context.motion == MotionPreference::Full,
        );
        let actual = backdrop(window, material, dark);
        let roles = system.resolve(&context).colors;
        let text = color(roles.window.foreground.unwrap());
        let muted = color(roles.window.foreground_muted.unwrap());
        let mut accent = color(roles.accent.fill);
        // Keep dark-theme accents readable even for a dark system highlight.
        if dark && !contrast {
            accent.l = accent.l.max(0.65);
            // Lift the green channel of Windows blue toward the WinUI dark accent.
            // Fade the correction out for adjacent system hues.
            let blue = (1. - (accent.h * 360. - 207.).abs() / 18.).max(0.) * accent.s;
            accent.h -= blue * 9. / 360.;
            accent.l += blue * 0.008 * (1. - accent.l);
        }
        let on_accent = color(roles.accent.foreground);
        let link = if dark && !contrast {
            accent
        } else {
            color(roles.accent.standalone.unwrap_or(roles.accent.fill))
        };
        let base = color(roles.window.background.unwrap()).alpha(1.);
        let ink = if dark { white() } else { black() };
        let neutral = if dark { rgb(0x202020) } else { rgb(0xf3f3f3) };
        let surface = if contrast {
            base
        } else if dark && actual == Material::Acrylic {
            // Cool, dark tint over DWM while retaining the desktop blur.
            rgba(0x10182080).into()
        } else {
            Hsla::from(neutral).alpha(match actual {
                Material::Solid => 1.,
                Material::Acrylic => 0.30,
                _ => 0.06,
            })
        };
        let card = if contrast {
            base
        } else {
            roles
                .card
                .background
                .map(color)
                .unwrap_or(white())
                .alpha(if dark { 0.052 } else { 0.70 })
        };
        let line = if contrast {
            text
        } else {
            black().alpha(if dark { 0.25 } else { 0.085 })
        };
        let control = if contrast {
            base
        } else {
            white().alpha(if dark { 0.065 } else { 0.78 })
        };
        let popup = if contrast {
            base
        } else if dark {
            rgb(0x2c2c2c).into()
        } else {
            rgb(0xf9f9f9).into()
        };
        let hover = if contrast { base } else { ink.alpha(0.055) };
        let pressed = if contrast { base } else { ink.alpha(0.10) };
        Theme::change(
            if dark {
                ThemeMode::Dark
            } else {
                ThemeMode::Light
            },
            Some(window),
            cx,
        );
        Theme::update(cx, |theme| {
            theme.background = popup;
            theme.primary = accent;
            theme.primary_foreground = on_accent;
            theme.foreground = text;
            theme.muted_foreground = muted;
            theme.ring = accent;
            theme.font_family = "Segoe UI Variable Text".into();
        });
        cx.set_reduce_motion(!motion);
        Self {
            surface,
            card,
            popup,
            control,
            hover,
            pressed,
            line,
            text,
            muted,
            accent,
            on_accent,
            link,
            danger: if contrast {
                text
            } else if dark {
                rgb(0xff99a4).into()
            } else {
                rgb(0xc42b1c).into()
            },
            actual,
            motion,
            contrast,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{Material, Options, effective};
    #[test]
    fn accessibility_and_user_choices() {
        let mut opt = Options::default();
        assert_eq!(effective(opt, false, true, true), (Material::Acrylic, true));
        assert_eq!(
            effective(opt, false, false, false),
            (Material::Solid, false)
        );
        opt.material = 2;
        opt.motion = 1;
        assert_eq!(effective(opt, false, true, false), (Material::Alt, true));
        assert_eq!(effective(opt, true, true, true), (Material::Solid, false));
        opt.motion = 2;
        assert!(!effective(opt, false, true, true).1);
    }
}
