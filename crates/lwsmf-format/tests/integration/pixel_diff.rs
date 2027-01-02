use image::{Rgba, RgbaImage};
use lwsmf_format::pixel_diff::{
    compare_rgba8, render_diff_heatmap, PixelDiffReport, DELTA_DEFAULT_TOLERANCE,
};
use lwsmf_format::Error;

#[test]
fn identical_images_have_zero_error_and_no_bounds() {
    let image = RgbaImage::from_pixel(3, 2, Rgba([20, 40, 80, 120]));
    assert_eq!(DELTA_DEFAULT_TOLERANCE, 0);
    assert_eq!(
        compare_rgba8(&image, &image, DELTA_DEFAULT_TOLERANCE).unwrap(),
        PixelDiffReport {
            width: 3,
            height: 2,
            total_pixels: 6,
            differing_pixels: 0,
            max_channel_delta: 0,
            mean_abs_error: 0.0,
            diff_bounds: None,
        }
    );
}

#[test]
fn empty_images_have_a_finite_mean() {
    let empty = RgbaImage::new(0, 2);
    let report = compare_rgba8(&empty, &empty, 0).unwrap();
    assert_eq!(report.total_pixels, 0);
    assert_eq!(report.mean_abs_error, 0.0);
    assert_eq!(report.diff_bounds, None);
}

#[test]
fn single_alpha_change_contributes_to_the_full_image_mean() {
    let expected = RgbaImage::from_pixel(2, 2, Rgba([1, 2, 3, 255]));
    let mut actual = expected.clone();
    actual.get_pixel_mut(1, 0)[3] = 0;
    let report = compare_rgba8(&expected, &actual, DELTA_DEFAULT_TOLERANCE).unwrap();
    assert_eq!(report.differing_pixels, 1);
    assert_eq!(report.max_channel_delta, 255);
    assert_eq!(report.mean_abs_error, 255.0 / 16.0);
    assert_eq!(report.diff_bounds, Some([1, 0, 1, 1]));
}

#[test]
fn tolerance_is_inclusive_without_filtering_raw_metrics() {
    let expected = RgbaImage::new(1, 1);
    let actual = RgbaImage::from_pixel(1, 1, Rgba([7, 6, 5, 0]));
    let strict = compare_rgba8(&expected, &actual, 6).unwrap();
    let tolerant = compare_rgba8(&expected, &actual, 7).unwrap();
    assert_eq!(strict.differing_pixels, 1);
    assert_eq!(tolerant.differing_pixels, 0);
    assert_eq!(tolerant.diff_bounds, None);
    assert_eq!(tolerant.max_channel_delta, 7);
    assert_eq!(tolerant.mean_abs_error, 4.5);
    assert_eq!(tolerant.mean_abs_error, strict.mean_abs_error);
}

#[test]
fn both_operations_reject_different_shapes_even_with_equal_pixel_counts() {
    let expected = RgbaImage::new(2, 3);
    let actual = RgbaImage::new(3, 2);
    assert!(matches!(
        compare_rgba8(&expected, &actual, 255),
        Err(Error::Dimensions {
            width: 3,
            height: 2
        })
    ));
    assert!(matches!(
        render_diff_heatmap(&expected, &actual, 255),
        Err(Error::Dimensions {
            width: 3,
            height: 2
        })
    ));
}

#[test]
fn bounds_enclose_only_pixels_above_tolerance() {
    let expected = RgbaImage::new(8, 6);
    let mut actual = expected.clone();
    actual.put_pixel(0, 0, Rgba([3; 4]));
    actual.put_pixel(6, 2, Rgba([255; 4]));
    actual.put_pixel(2, 5, Rgba([0, 4, 0, 0]));
    let report = compare_rgba8(&expected, &actual, 3).unwrap();
    assert_eq!(report.differing_pixels, 2);
    assert_eq!(report.diff_bounds, Some([2, 2, 5, 4]));
}

#[test]
fn heatmap_marks_only_outliers_over_dimmed_reference_pixels() {
    let expected = RgbaImage::from_pixel(3, 1, Rgba([120, 120, 120, 0]));
    let mut actual = expected.clone();
    actual.put_pixel(1, 0, Rgba([128, 128, 128, 0]));
    actual.get_pixel_mut(2, 0)[3] = 9;
    let heatmap = render_diff_heatmap(&expected, &actual, 8).unwrap();
    assert_eq!(heatmap.dimensions(), (3, 1));
    assert_eq!(heatmap[(0, 0)], Rgba([30, 30, 30, 255]));
    assert_eq!(heatmap[(1, 0)], Rgba([30, 30, 30, 255]));
    assert_eq!(heatmap[(2, 0)], Rgba([255, 0, 255, 255]));
}
