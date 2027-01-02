#![forbid(unsafe_code)]

//! Headless verification and inspection CLI for LWSMF.

use clap::{Parser, Subcommand};
use image::{codecs::png::PngEncoder, ImageEncoder, RgbaImage};
use lwsmf_format::common::redact;
use lwsmf_format::database::GameDatabase;
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_game::route_driver::{self, RouteReport};
use lwsmf_vfs::atomic_io;
use std::path::{Path, PathBuf};
use std::process::ExitCode;

mod capture;
mod diff_image;
mod save_cmd;
mod verify;

type CliResult<T = ()> = Result<T, Box<dyn std::error::Error>>;

#[derive(Debug, Parser)]
#[command(
    name = "lwsmf-cli",
    version,
    about = "LWSMF headless asset and runtime verifier"
)]
struct Cli {
    #[command(subcommand)]
    command: Commands,
}

#[derive(Debug, Subcommand)]
enum Commands {
    /// Render scripted game frames or a synthetic scene to PNGs.
    Capture(capture::Options),
    /// Compare RGBA pixels in two PNGs against independent tolerances.
    DiffImage(diff_image::Options),
    /// Identify and validate a save, printing a JSON report.
    ProbeSave {
        #[arg(long = "in")]
        input: PathBuf,
    },
    /// Import a save and atomically export it in another format.
    ConvertSave(save_cmd::Convert),
    /// Trace scripted title, new game and bedroom frames.
    Route {
        #[arg(long)]
        game_data: PathBuf,
        #[arg(long)]
        out: PathBuf,
        #[arg(long, default_value_t = 1500)]
        frames: u32,
    },
    /// Drive the daytime and battle events through day five.
    RouteFull {
        #[arg(long)]
        game_data: PathBuf,
        #[arg(long)]
        out: PathBuf,
        #[arg(long)]
        live_semantics: bool,
    },
    /// Inspect a media.pak container and verify entry headers/CRCs.
    InspectPak {
        /// Path to media.pak
        path: PathBuf,
        /// Decode standard and delta images to RGBA8 in addition to checking headers.
        #[arg(long)]
        decode_all: bool,
    },
    /// Dump summary metadata from database.json / database.json.br.
    DumpDb {
        /// Path to database.json (or .json.br)
        path: PathBuf,
        /// Directory containing optional editor project labels.
        #[arg(long)]
        project_dir: Option<PathBuf>,
    },
    /// Verify the manifest, database, programs and optional media pack.
    VerifyAssets {
        /// Path to game_data directory
        #[arg(long)]
        game_data: PathBuf,
        /// Optional path to media.pak
        #[arg(long)]
        media_pak: Option<PathBuf>,
        /// Mod directory or ZIP; repeat in highest-priority-first order.
        #[arg(long)]
        mod_path: Vec<PathBuf>,
        /// Verify enabled mods from this directory after explicit paths.
        #[arg(long)]
        mods_dir: Option<PathBuf>,
    },
}

fn file_parts(path: &Path) -> CliResult<(&Path, &Path)> {
    let parent = path
        .parent()
        .filter(|dir| !dir.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let name = path.file_name().ok_or("missing file name")?;
    Ok((parent, Path::new(name)))
}

fn write_output(path: &Path, bytes: &[u8]) -> CliResult {
    let (parent, name) = file_parts(path)?;
    std::fs::create_dir_all(parent).map_err(|_| "cannot create output directory")?;
    atomic_io::write_bytes(parent, name, bytes).map_err(|_| "cannot publish output file")?;
    Ok(())
}

fn encode_png(image: &RgbaImage) -> CliResult<Vec<u8>> {
    let mut bytes = Vec::new();
    PngEncoder::new(&mut bytes).write_image(
        image.as_raw(),
        image.width(),
        image.height(),
        image::ExtendedColorType::Rgba8,
    )?;
    Ok(bytes)
}

fn inspect(path: &Path, decode_all: bool) -> lwsmf_format::Result<()> {
    let summary = MediaPakReader::open(path)?.inspect(decode_all)?;
    println!(
        "pak entries={} bytes={} images={} deltas={} astc={} decoded={} sha256={}",
        summary.entries,
        summary.bytes,
        summary.images,
        summary.deltas,
        summary.astc,
        summary.decoded,
        summary.sha256
    );
    Ok(())
}

fn dump(database: &GameDatabase) {
    for (name, tables) in database.containers() {
        let rows: usize = tables.iter().map(|table| table.rows.len()).sum();
        let fields: usize = tables.iter().map(|table| table.fields.len()).sum();
        let mut samples = tables.iter().filter_map(|table| table.labels.as_ref());
        let sample = samples.find(|labels| !labels.name.is_empty());
        let title = sample.map_or("-", |labels| redact(&labels.name));
        let field = sample
            .and_then(|labels| labels.fields.iter().find(|label| !label.is_empty()))
            .map_or("-", |label| redact(label));
        println!(
            "{name} tables={} rows={rows} fields={fields} sample={title:?}/{field:?}",
            tables.len()
        );
    }
}

fn print_route(report: RouteReport) {
    println!(
        "wolf.route frames={} steps={} map={} rounds={} turns={} save_load=ok",
        report.frames, report.total_steps, report.map_id, report.rounds, report.turn_starts
    );
}

fn run(command: Commands) -> CliResult {
    match command {
        Commands::Capture(options) => capture::run(options)?,
        Commands::DiffImage(options) => diff_image::run(options)?,
        Commands::ProbeSave { input } => save_cmd::probe(&input)?,
        Commands::ConvertSave(options) => save_cmd::convert(options)?,
        Commands::Route {
            game_data,
            out,
            frames,
        } => print_route(route_driver::route(&game_data, &out, frames)?),
        Commands::RouteFull {
            game_data,
            out,
            live_semantics,
        } => print_route(route_driver::route_full(&game_data, &out, live_semantics)?),
        Commands::InspectPak { path, decode_all } => inspect(&path, decode_all)?,
        Commands::DumpDb { path, project_dir } => {
            let database = GameDatabase::load(path, project_dir.as_deref())?;
            database.validate()?;
            dump(&database);
        }
        Commands::VerifyAssets {
            game_data,
            media_pak,
            mod_path,
            mods_dir,
        } => {
            verify::game_data(&game_data)?;
            if let Some(path) = media_pak {
                inspect(&path, false)?;
            }
            if !mod_path.is_empty() || mods_dir.is_some() {
                verify::mods(&mod_path, mods_dir.as_deref())?;
            }
            println!("assets verified");
        }
    }
    Ok(())
}

fn main() -> ExitCode {
    let cli = match Cli::try_parse() {
        Ok(cli) => cli,
        Err(error) if error.kind() == clap::error::ErrorKind::DisplayVersion => {
            println!(
                "lwsmf-cli {} (format {}, vfs {}, vm {}, game {}, render {}, save {})",
                env!("CARGO_PKG_VERSION"),
                lwsmf_format::version(),
                lwsmf_vfs::version(),
                lwsmf_vm::version(),
                lwsmf_game::version(),
                lwsmf_render::version(),
                lwsmf_save::version()
            );
            return ExitCode::SUCCESS;
        }
        Err(error) if !error.use_stderr() => error.exit(),
        Err(_) => {
            eprintln!("invalid command or arguments; see lwsmf-cli --help");
            return ExitCode::from(2);
        }
    };
    match run(cli.command) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("error: {}", redact(&error.to_string()));
            ExitCode::FAILURE
        }
    }
}
