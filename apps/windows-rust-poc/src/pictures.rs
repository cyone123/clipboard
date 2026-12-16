use gpui_kit::{Image, ImageFormat};
use image::{Rgb, RgbImage};
use std::{io::Cursor, sync::Arc};

// Three deterministic PNG fixtures. Rows share the encoded image and GPUI asset key.
pub fn landscapes() -> Vec<Arc<Image>> {
    [
        ([112, 95, 168], [255, 173, 117], [70, 46, 100]),
        ([34, 144, 200], [255, 224, 159], [12, 83, 119]),
        ([58, 115, 163], [198, 234, 211], [16, 77, 75]),
    ]
    .into_iter()
    .enumerate()
    .map(|(i, (sky, horizon, rock))| {
        let photo = RgbImage::from_fn(320, 200, |x, y| {
            let x = x as f32;
            let y = y as f32;
            let sun = 220. - i as f32 * 54.;
            let ridge =
                |shift: f32| ((x + shift) * 0.032).sin() * 18. + ((x + shift) * 0.092).sin() * 5.;
            if y > 143. {
                mix(
                    horizon,
                    rock,
                    0.22 + (y - 143.) / 100. + 0.06 * (y * 8. + x * 0.05).sin(),
                )
            } else if y > 126. + ridge(sun) {
                Rgb(rock)
            } else if y > 93. + ridge(sun + 85.) {
                mix(rock, horizon, 0.4)
            } else if (x - sun).powi(2) + (y - 57.).powi(2) < 400. {
                Rgb([255, 249, 221])
            } else {
                mix(sky, horizon, (y / 120.).min(1.))
            }
        });
        let mut png = Cursor::new(Vec::new());
        photo.write_to(&mut png, image::ImageFormat::Png).unwrap();
        Arc::new(Image::from_bytes(ImageFormat::Png, png.into_inner()))
    })
    .collect()
}

fn mix(a: [u8; 3], b: [u8; 3], t: f32) -> Rgb<u8> {
    Rgb(std::array::from_fn(|k| {
        (a[k] as f32 * (1. - t) + b[k] as f32 * t) as u8
    }))
}
