use crate::{encode_png, write_output, CliResult};
use clap::ValueEnum;
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_game::{session_host::Phase, GameSession};
use lwsmf_render::{DrawCommand, PreferredBackend, Renderer};
use serde_json::json;
use sha2::{Digest, Sha256};
use std::path::PathBuf;

mod draw;

#[derive(Clone, Copy, Debug, Eq, Ord, PartialEq, PartialOrd, ValueEnum)]
enum Scene {
    Title,
    Bedroom,
    Status,
}

impl Scene {
    fn ready(self, session: &GameSession, frame: u32) -> bool {
        let world = session.world();
        match self {
            Self::Title => {
                world.phase == Phase::Title && (world.pictures.values().len() != 0 || frame >= 10)
            }
            Self::Bedroom => world.phase == Phase::Bedroom,
            Self::Status => {
                world.phase == Phase::Bedroom
                    && world.pictures.get(1200).is_some()
                    && world.pictures.get(1201).is_some()
            }
        }
    }
}

#[derive(Debug, clap::Args)]
pub struct Options {
    #[arg(long, required_unless_present = "synthetic_scene")]
    game_data: Option<PathBuf>,
    /// Decode packed images instead of drawing colored slot placeholders.
    #[arg(long)]
    media_pak: Option<PathBuf>,
    /// Render a self-contained test scene without game files.
    #[arg(long, conflicts_with_all = ["game_data", "media_pak"])]
    synthetic_scene: bool,
    #[arg(long)]
    out_dir: PathBuf,
    #[arg(long, value_delimiter = ',', default_value = "10,60,300", value_parser = clap::value_parser!(u32).range(0..=100_000))]
    frames: Vec<u32>,
    /// Capture the title, bedroom entry and daytime status HUD in route order.
    #[arg(long, value_delimiter = ',', value_enum, conflicts_with = "frames")]
    scenes: Vec<Scene>,
    #[arg(long, default_value_t = 1024, value_parser = clap::value_parser!(u32).range(1..=8192))]
    width: u32,
    #[arg(long, default_value_t = 576, value_parser = clap::value_parser!(u32).range(1..=8192))]
    height: u32,
    #[arg(long, default_value = "auto", value_parser = ["auto", "gl", "vulkan", "dx12", "metal"])]
    backend: String,
}

fn advance(
    session: &mut GameSession,
    frame: &mut u32,
    target: u32,
    scene: Option<Scene>,
) -> CliResult {
    let limit = if scene.is_some() { 4200 } else { target };
    while *frame < limit {
        session.host_mut().begin_input((-1, -1), [false; 3], true);
        session.advance_frame()?;
        *frame += 1;
        if session.vm.faulted() || session.vm.unhandled_opcode_count != 0 {
            return Err("invalid VM execution during capture".into());
        }
        if scene.is_some_and(|scene| scene.ready(session, *frame)) {
            return Ok(());
        }
    }
    if scene.is_some() {
        return Err("requested scene not reached".into());
    }
    Ok(())
}

pub fn run(mut options: Options) -> CliResult {
    let backend = match options.backend.as_str() {
        "auto" => PreferredBackend::Auto,
        "gl" => PreferredBackend::Gl,
        "vulkan" => PreferredBackend::Vulkan,
        "dx12" if cfg!(windows) => PreferredBackend::Dx12,
        "metal" if cfg!(target_vendor = "apple") => PreferredBackend::Metal,
        _ => return Err("unsupported graphics backend".into()),
    };
    let mut session = if let Some(dir) = options.game_data {
        let mut game = GameSession::open(dir, false)?;
        game.start_title()?;
        Some(game)
    } else {
        None
    };
    let media = options.media_pak.map(MediaPakReader::open).transpose()?;
    let requests: Vec<_> = if options.scenes.is_empty() {
        options.frames.sort_unstable();
        options.frames.dedup();
        options
            .frames
            .into_iter()
            .map(|frame| (frame, None))
            .collect()
    } else {
        options.scenes.sort_unstable();
        options.scenes.dedup();
        options
            .scenes
            .into_iter()
            .map(|scene| {
                let synthetic_frame = match scene {
                    Scene::Title => 10,
                    Scene::Bedroom => 60,
                    Scene::Status => 300,
                };
                (synthetic_frame, Some(scene))
            })
            .collect()
    };

    let (width, height) = (options.width, options.height);
    let mut renderer = Renderer::new(backend)?;
    renderer.set_base_scale((width as f32 / 1024.0).min(height as f32 / 576.0));
    let mut textures = draw::Textures::new(renderer.atlas_mut(), media)?;
    let mut frame = 0;
    let mut frames = Vec::new();
    for (target, scene) in requests {
        let (list, active) = if let Some(game) = &mut session {
            advance(game, &mut frame, target, scene)?;
            let world = game.world();
            let list = draw::world(world, renderer.atlas_mut(), &mut textures, width, height)?;
            (list, world.pictures.values().len())
        } else {
            frame = target;
            let list = draw::synthetic(&textures, frame);
            let quads = list
                .commands()
                .iter()
                .filter(|cmd| matches!(cmd, DrawCommand::Quad(_)))
                .count();
            (list, quads)
        };
        let image = renderer.render_offscreen_rgba8(width, height, &list)?;
        let visible = image.pixels().filter(|pixel| pixel[3] != 0).count();
        let ratio = visible as f64 / (f64::from(width) * f64::from(height));
        let bytes = encode_png(&image)?;
        let file = format!("frame_{frame}.png");
        write_output(&options.out_dir.join(&file), &bytes)?;
        frames.push(json!({
            "frame": frame, "file": file, "width": width, "height": height,
            "scene": scene.and_then(|scene| scene.to_possible_value()).map(|value| value.get_name().to_owned()),
            "sha256": format!("{:x}", Sha256::digest(&bytes)),
            "active_pictures": active, "non_transparent_ratio": ratio,
        }));
    }
    let manifest = json!({"width": width, "height": height, "frames": frames});
    write_output(
        &options.out_dir.join("manifest.json"),
        &serde_json::to_vec_pretty(&manifest)?,
    )?;
    println!(
        "capture frames={} width={width} height={height}",
        frames.len()
    );
    Ok(())
}
