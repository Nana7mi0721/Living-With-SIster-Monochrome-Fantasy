use crate::{encode_png, file_parts, write_output, CliResult};
use image::{ImageFormat, ImageReader, Limits, RgbaImage};
use lwsmf_format::pixel_diff::{compare_rgba8, render_diff_heatmap, DELTA_DEFAULT_TOLERANCE};
use lwsmf_vfs::regular_io;
use std::io::BufReader;
use std::path::{Path, PathBuf};

#[derive(Debug, clap::Args)]
pub struct Options {
    #[arg(long)]
    actual: PathBuf,
    #[arg(long)]
    expected: PathBuf,
    #[arg(long, default_value_t = 2.0)]
    max_mean_abs: f64,
    #[arg(long, default_value_t = 16)]
    max_channel_delta: u8,
    /// Maximum fraction of pixels with any changed channel, including alpha.
    #[arg(long, default_value_t = 0.01)]
    max_diff_ratio: f64,
    #[arg(long)]
    out_diff: Option<PathBuf>,
}

fn read_png(path: &Path) -> CliResult<RgbaImage> {
    let (parent, name) = file_parts(path)?;
    let file = regular_io::open_read(parent, name).map_err(|_| "cannot open input PNG")?;
    let mut reader = ImageReader::with_format(BufReader::new(file), ImageFormat::Png);
    let mut limits = Limits::default();
    limits.max_image_width = Some(8192);
    limits.max_image_height = Some(8192);
    reader.limits(limits);
    Ok(reader
        .decode()
        .map_err(|_| "invalid input PNG")?
        .into_rgba8())
}

pub fn run(options: Options) -> CliResult {
    if !options.max_mean_abs.is_finite()
        || options.max_mean_abs < 0.0
        || !(0.0..=1.0).contains(&options.max_diff_ratio)
    {
        return Err("invalid image comparison thresholds".into());
    }
    let expected = read_png(&options.expected)?;
    let actual = read_png(&options.actual)?;
    if expected.dimensions() != actual.dimensions() {
        println!(
            "diff.image pass=false reason=dimensions expected={}x{} actual={}x{}",
            expected.width(),
            expected.height(),
            actual.width(),
            actual.height()
        );
        return Err("image dimensions mismatch".into());
    }
    let report = compare_rgba8(&expected, &actual, DELTA_DEFAULT_TOLERANCE)?;
    let ratio = report.differing_pixels as f64 / report.total_pixels as f64;
    let pass = report.mean_abs_error <= options.max_mean_abs
        && report.max_channel_delta <= options.max_channel_delta
        && ratio <= options.max_diff_ratio;
    println!(
        "diff.image pass={pass} mean_abs={:.6} max_delta={} diff_ratio={ratio:.8}",
        report.mean_abs_error, report.max_channel_delta
    );
    if let Some(path) = options.out_diff {
        let heatmap = render_diff_heatmap(&expected, &actual, DELTA_DEFAULT_TOLERANCE)?;
        write_output(&path, &encode_png(&heatmap)?)?;
    }
    if !pass {
        return Err("image comparison thresholds exceeded".into());
    }
    Ok(())
}
