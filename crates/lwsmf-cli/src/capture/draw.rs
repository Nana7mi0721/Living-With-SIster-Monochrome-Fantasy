use crate::CliResult;
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_game::session_host::World;
use lwsmf_render::{AtlasEntry, BlendMode, DrawList, DrawQuad, PagedAtlas, SdfRect, TextDraw};
use lwsmf_vm::PictureCmd;
use sha2::{Digest, Sha256};
use std::collections::HashMap;

fn solid(atlas: &mut PagedAtlas) -> CliResult<DrawQuad> {
    let entry = atlas.insert_rgba8(1, 1, &[255; 4])?;
    let [left, top, width, height] = entry.src_uv;
    Ok(DrawQuad {
        atlas_page: entry.atlas_page,
        src_uv: [left + width * 0.5, top + height * 0.5, 0.0, 0.0],
        ..Default::default()
    })
}

fn window(rect: [f32; 4], z_order: i32, alpha: f32) -> SdfRect {
    SdfRect {
        rect,
        corner_radius: 14.0,
        fill_color: [0.04, 0.07, 0.16, 0.93 * alpha],
        border_width: 2.0,
        border_color: [0.74, 0.84, 1.0, alpha],
        z_order,
        ..Default::default()
    }
}

pub fn synthetic(textures: &Textures, frame: u32) -> DrawList {
    let mut list = DrawList::new();
    let white = &textures.white;
    let drift = 32.0 * (frame as f32 / 60.0).sin();
    list.push(DrawQuad {
        dst_rect: [0.0, 0.0, 1024.0, 576.0],
        tint: [0.15, 0.21, 0.42, 1.0],
        ..white.clone()
    });
    list.push(SdfRect {
        rect: [640.0 + drift, 72.0, 224.0, 224.0],
        corner_radius: 112.0,
        fill_color: [1.0, 0.76, 0.53, 1.0],
        ..Default::default()
    });
    for (left, top, blend, tint) in [
        (-150.0, 232.0, BlendMode::Add, [0.14, 0.31, 0.36, 0.9]),
        (185.0, 280.0, BlendMode::Sub, [0.08, 0.07, 0.14, 0.9]),
        (575.0, 246.0, BlendMode::Mul, [0.35, 0.61, 0.80, 1.0]),
    ] {
        list.push(DrawQuad {
            dst_rect: [left, top, 520.0, 520.0],
            rotation_rad: std::f32::consts::FRAC_PI_4,
            blend,
            tint,
            ..white.clone()
        });
    }
    list.push(window([48.0, 398.0, 928.0, 130.0], 1, 1.0));
    list.push(TextDraw {
        text: format!(r"\ENightfall\E  \c[1]■■□\c[0]\n\f[22]LWSMF    /    Frame {frame:04}"),
        position: [82.0, 419.0],
        max_width: 860.0,
        font_size: 36.0,
        z_order: 2,
        ..Default::default()
    });
    list
}

fn arg(cmd: &PictureCmd, index: usize, default: i32) -> i32 {
    match cmd.args.get(index).copied() {
        None | Some(-1_000_000) => default,
        Some(value) if value > 100_000 => value & 0xffff,
        Some(value) => value,
    }
}

fn pivot(anchor: u8) -> [f32; 2] {
    match anchor {
        1 => [0.5, 0.5],
        2 => [0.0, 1.0],
        3 => [1.0, 0.0],
        4 => [1.0, 1.0],
        5 => [0.5, 0.0],
        6 => [0.5, 1.0],
        _ => [0.0, 0.0],
    }
}

fn sprite(cmd: &PictureCmd, entry: AtlasEntry) -> DrawQuad {
    let columns = arg(cmd, 1, 1).clamp(1, entry.rect[2] as i32);
    let rows = arg(cmd, 2, 1).clamp(1, entry.rect[3] as i32);
    let cell = arg(cmd, 3, 1).clamp(1, columns * rows) - 1;
    let [left, top, width, height] = entry.src_uv;
    let cell_width = width / columns as f32;
    let cell_height = height / rows as f32;
    DrawQuad {
        atlas_page: entry.atlas_page,
        src_uv: [
            left + (cell % columns) as f32 * cell_width,
            top + (cell / columns) as f32 * cell_height,
            cell_width,
            cell_height,
        ],
        dst_rect: [
            0.0,
            0.0,
            entry.rect[2] as f32 / columns as f32,
            entry.rect[3] as f32 / rows as f32,
        ],
        ..Default::default()
    }
}

pub struct Textures {
    media: Option<MediaPakReader>,
    entries: HashMap<String, AtlasEntry>,
    white: DrawQuad,
}

impl Textures {
    pub fn new(atlas: &mut PagedAtlas, media: Option<MediaPakReader>) -> CliResult<Self> {
        Ok(Self {
            media,
            entries: HashMap::new(),
            white: solid(atlas)?,
        })
    }

    fn quad(&mut self, atlas: &mut PagedAtlas, cmd: &PictureCmd) -> CliResult<DrawQuad> {
        let Some(media) = self.media.as_mut() else {
            let hash = Sha256::digest(cmd.file.as_bytes());
            let [red, green, blue] =
                [hash[0], hash[1], hash[2]].map(|value| 0.1 + f32::from(value) / 512.0);
            return Ok(DrawQuad {
                tint: [red, green, blue, 1.0],
                dst_rect: [0.0, 0.0, 420.0, 140.0],
                ..self.white.clone()
            });
        };
        let path = &media
            .find(&cmd.file)
            .ok_or("picture missing from media pack")?
            .path;
        if let Some(&entry) = self.entries.get(path) {
            return Ok(sprite(cmd, entry));
        }
        let path = path.clone();
        let image = media.read_image(&path)?;
        let entry = atlas.insert_rgba8(image.width(), image.height(), &image)?;
        self.entries.insert(path, entry);
        Ok(sprite(cmd, entry))
    }
}

fn picture(
    list: &mut DrawList,
    atlas: &mut PagedAtlas,
    textures: &mut Textures,
    cmd: &PictureCmd,
) -> CliResult {
    let alpha = arg(cmd, 4, 255).clamp(0, 255) as u8;
    let scale_x = arg(cmd, 7, 100) as f32 / 100.0;
    let scale_y = if cmd.scale_mode == 3 {
        arg(cmd, 16, 100) as f32 / 100.0
    } else {
        scale_x
    };
    if alpha == 0 || scale_x == 0.0 || scale_y == 0.0 {
        return Ok(());
    }
    let is_window = matches!(cmd.kind, 3 | 4);
    let quad = if !is_window && !cmd.file.is_empty() {
        Some(textures.quad(atlas, cmd)?)
    } else {
        None
    };
    let (base_width, base_height) = match &quad {
        Some(image) => (image.dst_rect[2], image.dst_rect[3]),
        None => (
            arg(cmd, 1, 420).max(1) as f32,
            arg(cmd, 2, 140).max(1) as f32,
        ),
    };
    let pivot = pivot(cmd.anchor);
    let width = base_width * scale_x.abs();
    let height = base_height * scale_y.abs();
    let left = arg(cmd, 5, 512) as f32 - pivot[0] * width;
    let top = arg(cmd, 6, 288) as f32 - pivot[1] * height;
    let rect = [left, top, width, height];
    let opacity = f32::from(alpha) / 255.0;
    if is_window {
        list.push(window(rect, cmd.number, opacity));
    }
    let mut text = cmd.text.clone();
    if let Some(mut image) = quad {
        image.dst_rect = rect;
        image.pivot = pivot;
        image.z_order = cmd.number;
        image.tint[3] = opacity;
        image.rotation_rad = (arg(cmd, 8, 0) as f32 / 10.0).to_radians();
        image.blend = match cmd.blend_mode {
            1 => BlendMode::Add,
            2 => BlendMode::Sub,
            3 => BlendMode::Mul,
            _ => BlendMode::Normal,
        };
        for (axis, scale) in [scale_x, scale_y].into_iter().enumerate() {
            if scale < 0.0 {
                image.src_uv[axis] += image.src_uv[axis + 2];
                image.src_uv[axis + 2] *= -1.0;
            }
        }
        list.push(image);
        if textures.media.is_none() && text.is_empty() {
            text = format!("Picture {}", cmd.number);
        }
    }
    if !text.is_empty() {
        list.push(TextDraw {
            text,
            position: [left, top],
            max_width: width.max(24.0),
            font_size: (20.0 * scale_y.abs()).clamp(1.0, 96.0),
            default_color: [255, 255, 255, alpha],
            z_order: cmd.number,
            ..Default::default()
        });
    }
    Ok(())
}

pub fn world(
    world: &World,
    atlas: &mut PagedAtlas,
    textures: &mut Textures,
    width: u32,
    height: u32,
) -> CliResult<DrawList> {
    let mut list = DrawList::new();
    for cmd in world.pictures.values() {
        picture(&mut list, atlas, textures, cmd)?;
    }
    let dialogue = &world.dialogue;
    let lines: Vec<_> = dialogue
        .message
        .iter()
        .chain(&dialogue.choices)
        .map(String::as_str)
        .collect();
    if !lines.is_empty() {
        let (width, height) = (width as f32, height as f32);
        list.push(SdfRect {
            overlay: true,
            ..window(
                [0.04 * width, 0.68 * height, 0.92 * width, 0.28 * height],
                0,
                1.0,
            )
        });
        list.push(TextDraw {
            text: lines.join("\n"),
            position: [0.07 * width, 0.71 * height],
            max_width: 0.86 * width,
            font_size: (height / 26.0).clamp(1.0, 96.0),
            overlay: true,
            ..Default::default()
        });
    }
    Ok(list)
}
