#![forbid(unsafe_code)]

//! Headless verification and inspection CLI for LWSMF.

use clap::{Parser, Subcommand};
use lwsmf_format::common::redact;
use lwsmf_format::database::GameDatabase;
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_format::Result;
use lwsmf_game::route_driver::{self, RouteReport};
use std::path::{Path, PathBuf};
use std::process::ExitCode;

mod verify;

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

fn inspect(path: &Path, decode_all: bool) -> Result<()> {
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

fn run(command: Commands) -> std::result::Result<(), Box<dyn std::error::Error>> {
    match command {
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
                "lwsmf-cli {} (format {}, vfs {}, vm {}, game {})",
                env!("CARGO_PKG_VERSION"),
                lwsmf_format::version(),
                lwsmf_vfs::version(),
                lwsmf_vm::version(),
                lwsmf_game::version()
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
            eprintln!("error: {error}");
            ExitCode::FAILURE
        }
    }
}
