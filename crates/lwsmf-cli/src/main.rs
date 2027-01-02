#![forbid(unsafe_code)]

//! Headless verification and inspection CLI for LWSMF.

use clap::{Parser, Subcommand};

#[derive(Debug, Parser)]
#[command(name = "lwsmf-cli", version, about = "LWSMF headless asset and runtime verifier")]
struct Cli {
    #[command(subcommand)]
    command: Commands,
}

#[derive(Debug, Subcommand)]
enum Commands {
    /// Inspect a media.pak container and verify entry headers/CRCs.
    InspectPak {
        /// Path to media.pak
        path: std::path::PathBuf,
    },
    /// Dump summary metadata from database.json / database.json.br.
    DumpDb {
        /// Path to database.json (or .json.br)
        path: std::path::PathBuf,
    },
    /// Verify retail game_data, media.pak, and optional mod packages.
    VerifyAssets {
        /// Path to game_data directory
        #[arg(long)]
        game_data: std::path::PathBuf,
        /// Optional path to media.pak
        #[arg(long)]
        media_pak: Option<std::path::PathBuf>,
    },
}

fn main() {
    let cli = Cli::parse();
    match cli.command {
        Commands::InspectPak { path } => {
            eprintln!("inspect-pak not yet implemented: {}", path.display());
            std::process::exit(2);
        }
        Commands::DumpDb { path } => {
            eprintln!("dump-db not yet implemented: {}", path.display());
            std::process::exit(2);
        }
        Commands::VerifyAssets { .. } => {
            eprintln!("verify-assets not yet implemented");
            std::process::exit(2);
        }
    }
}
