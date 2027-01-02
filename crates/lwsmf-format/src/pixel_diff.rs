//! Tolerance filters the difference mask, not the measured RGBA channel errors.

use crate::{Error, Result};
use image::{Pixel, Rgba, RgbaImage};

pub const DELTA_DEFAULT_TOLERANCE: u8 = 0;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PixelDiffReport {
    pub width: u32,
    pub height: u32,
    pub total_pixels: u64,
    pub differing_pixels: u64,
    pub max_channel_delta: u8,
    /// Mean over all four channels of every pixel, or zero for an empty image.
    pub mean_abs_error: f64,
    /// Tight `[min_x, min_y, width, height]` enclosing pixels outside tolerance.
    pub diff_bounds: Option<[u32; 4]>,
}

fn matching_dimensions(expected: &RgbaImage, actual: &RgbaImage) -> Result<(u32, u32)> {
    let (width, height) = actual.dimensions();
    if expected.dimensions() != (width, height) {
        return Err(Error::Dimensions { width, height });
    }
    Ok((width, height))
}

fn pixel_error(expected: &Rgba<u8>, actual: &Rgba<u8>) -> (u8, u16) {
    let mut peak = 0;
    let mut sum = 0;
    for (&reference, &sample) in expected.0.iter().zip(&actual.0) {
        let delta = reference.abs_diff(sample);
        peak = peak.max(delta);
        sum += u16::from(delta);
    }
    (peak, sum)
}

pub fn compare_rgba8(
    expected: &RgbaImage,
    actual: &RgbaImage,
    channel_tolerance: u8,
) -> Result<PixelDiffReport> {
    let (width, height) = matching_dimensions(expected, actual)?;
    let total_pixels = u64::from(width) * u64::from(height);
    let mut differing_pixels = 0;
    let mut max_channel_delta = 0;
    let mut total_error = 0u128;
    let (mut min_x, mut min_y, mut max_x, mut max_y) = (width, height, 0, 0);

    for ((column, row, reference), sample) in expected.enumerate_pixels().zip(actual.pixels()) {
        let (peak, sum) = pixel_error(reference, sample);
        max_channel_delta = max_channel_delta.max(peak);
        total_error += u128::from(sum);
        if peak > channel_tolerance {
            differing_pixels += 1;
            min_x = min_x.min(column);
            min_y = min_y.min(row);
            max_x = max_x.max(column);
            max_y = max_y.max(row);
        }
    }

    let mean_abs_error = if total_pixels == 0 {
        0.0
    } else {
        total_error as f64 / (total_pixels as f64 * 4.0)
    };
    let diff_bounds = (differing_pixels != 0)
        .then(|| [min_x, min_y, max_x - min_x + 1, max_y - min_y + 1]);
    Ok(PixelDiffReport {
        width,
        height,
        total_pixels,
        differing_pixels,
        max_channel_delta,
        mean_abs_error,
        diff_bounds,
    })
}

/// Draw differences over an opaque, quarter-brightness grayscale reference.
pub fn render_diff_heatmap(
    expected: &RgbaImage,
    actual: &RgbaImage,
    channel_tolerance: u8,
) -> Result<RgbaImage> {
    let (width, height) = matching_dimensions(expected, actual)?;
    Ok(RgbaImage::from_fn(width, height, |column, row| {
        let reference = expected.get_pixel(column, row);
        let (peak, _) = pixel_error(reference, actual.get_pixel(column, row));
        if peak > channel_tolerance {
            Rgba([255, 0, 255, 255])
        } else {
            let gray = reference.to_luma()[0] / 4;
            Rgba([gray, gray, gray, 255])
        }
    }))
}
