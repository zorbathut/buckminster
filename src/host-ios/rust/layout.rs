//! UIKit's units turned into the engine's. Nothing here calls UIKit, so it is tested where the engine builds.

use buckminster_windowing::metrics::Insets;
use buckminster_windowing::phone::Layout;

/// How far a safe area lies in from each edge, in points.
#[derive(Clone, Copy)]
pub struct PointInsets {
    pub left: f64,
    pub top: f64,
    pub right: f64,
    pub bottom: f64,
}

/// From UIKit's units: sizes in points, and the pixels in one.
pub fn layout_from_points(width: f64, height: f64, safe_area: PointInsets, scale: f64) -> Layout {
    // Up, so a pixel the system covers in part is outside the safe area.
    let inset = |points: f64| (points * scale).ceil() as u32;
    Layout {
        width: (width * scale).round() as u32,
        height: (height * scale).round() as u32,
        scale: scale as f32,
        safe_area: Insets {
            left: inset(safe_area.left),
            top: inset(safe_area.top),
            right: inset(safe_area.right),
            bottom: inset(safe_area.bottom),
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn a_layout_is_in_physical_pixels() {
        let none = PointInsets {
            left: 0.0,
            top: 0.0,
            right: 0.0,
            bottom: 0.0,
        };
        assert_eq!(
            layout_from_points(402.0, 874.0, none, 3.0),
            Layout {
                width: 1206,
                height: 2622,
                scale: 3.0,
                safe_area: Insets::default(),
            }
        );
        let notch = PointInsets { top: 62.1, ..none };
        let layout = layout_from_points(402.0, 874.0, notch, 3.0);
        assert_eq!(layout.safe_area.top, 187);
    }
}
