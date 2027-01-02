use crate::assets::AssetCache;
use lwsmf_audio::{self as audio, AudioEngine};
use lwsmf_game::GameSession;
use lwsmf_render::{BlendMode, DrawList, DrawQuad, PagedAtlas, SdfRect, TextDraw};
use lwsmf_vm::{PictureCmd, SoundCmd};

#[derive(Clone, Copy, Debug)]
pub struct Viewport {
    pub size: [u32; 2],
    pub scale: f32,
    pub offset: [f32; 2],
}
impl Viewport {
    pub fn new(width: u32, height: u32) -> Self {
        let scale = (width.max(1) as f32 / 1024.).min(height.max(1) as f32 / 576.);
        Self {
            size: [width, height],
            scale,
            offset: [
                (width as f32 - 1024. * scale) * 0.5,
                (height as f32 - 576. * scale) * 0.5,
            ],
        }
    }
    pub fn virtual_point(self, point: [f32; 2]) -> Option<[f32; 2]> {
        let result = [
            (point[0] - self.offset[0]) / self.scale,
            (point[1] - self.offset[1]) / self.scale,
        ];
        ((0.0..1024.).contains(&result[0]) && (0.0..576.).contains(&result[1])).then_some(result)
    }
    pub fn physical(self, point: [f32; 2]) -> [f32; 2] {
        [
            point[0] * self.scale + self.offset[0],
            point[1] * self.scale + self.offset[1],
        ]
    }
}

#[derive(Default)]
pub struct SceneBridge {
    audio: [Option<SoundCmd>; 3],
    pub choice: usize,
}
impl SceneBridge {
    pub fn sync_audio(
        &mut self,
        session: &GameSession,
        assets: &mut AssetCache,
        engine: &mut AudioEngine,
    ) {
        use audio::SoundChannel::{Bgm, Bgs, Se};
        for (index, channel) in [Bgm, Bgs, Se].into_iter().enumerate() {
            let current = &session.world().audio[index];
            if self.audio[index] == *current {
                continue;
            }
            self.audio[index].clone_from(current);
            let Some(cmd) = current else {
                engine.mixer().stop(channel, 0);
                continue;
            };
            let mut sound = audio::SoundCmd::play(channel, cmd.file.clone());
            sound.volume = cmd.volume.clamp(0, 100) as u8;
            sound.tempo = cmd.tempo.clamp(1, 400) as u16;
            sound.fade_frames = cmd.frames.max(0) as u32;
            sound.loop_point = if channel == Se || cmd.loop_point < 0 {
                audio::LoopPoint::Once
            } else {
                audio::LoopPoint::GameFrame(cmd.loop_point as u32)
            };
            if !assets
                .audio(&cmd.file)
                .is_ok_and(|bytes| engine.apply(&sound, Some(bytes)).is_ok())
            {
                engine.mixer().stop(channel, 0);
            }
        }
    }
    pub fn draw(
        &self,
        session: &GameSession,
        view: Viewport,
        assets: &mut AssetCache,
        atlas: &mut PagedAtlas,
        list: &mut DrawList,
    ) {
        let world = session.world();
        let [left, top] = view.offset.map(|pixel| pixel / view.scale);
        let clip = Some([left.round() as u32, top.round() as u32, 1024, 576]);
        list.push(SdfRect {
            rect: [left, top, 1024., 576.],
            fill_color: [0.045, 0.08, 0.13, 1.],
            z_order: i32::MIN,
            ..Default::default()
        });
        if let Some(map) = &world.map {
            let tile =
                (1024. / map.map.width.max(1) as f32).min(576. / map.map.height.max(1) as f32);
            for (column, row, leader) in map
                .events
                .iter()
                .filter(|event| event.active.is_some())
                .map(|event| (event.x, event.y, false))
                .chain([(world.leader.0, world.leader.1, true)])
            {
                list.push(SdfRect {
                    rect: [
                        left + column as f32 * tile,
                        top + row as f32 * tile,
                        tile,
                        tile,
                    ],
                    corner_radius: tile * 0.3,
                    fill_color: if leader {
                        [0.25, 0.93, 0.84, 1.]
                    } else {
                        [0.3, 0.45, 0.62, 1.]
                    },
                    scissor: clip,
                    z_order: i32::MIN + 1,
                    ..Default::default()
                });
            }
        }
        for cmd in world.pictures.iter().filter(|cmd| !cmd.file.is_empty()) {
            let _ = assets.load(&cmd.file, atlas);
        }
        for cmd in world.pictures.iter() {
            let field = |index, default| {
                world
                    .pictures
                    .query(cmd.number, index, (0, 0))
                    .unwrap_or(default) as f32
            };
            let scale = field(2, 100).abs() / 100.;
            let pivot = pivot(cmd);
            let point = [left + field(0, 0), top + field(1, 0)];
            let entry = assets.lookup(&cmd.file);
            let dim = |index: usize| {
                entry.map_or_else(
                    || cmd.args.get(index + 1).copied().unwrap_or_default().max(0) as f32,
                    |image| image.rect[index + 2] as f32,
                ) * scale
            };
            let (width, height) = (dim(0), dim(1));
            let rect = [
                point[0] - width * pivot[0],
                point[1] - height * pivot[1],
                width,
                height,
            ];
            if let Some(entry) = entry {
                list.push(DrawQuad {
                    dst_rect: rect,
                    src_uv: entry.src_uv,
                    atlas_page: entry.atlas_page,
                    z_order: cmd.number,
                    pivot,
                    rotation_rad: field(4, 0).to_radians(),
                    blend: match cmd.blend_mode {
                        1 => BlendMode::Add,
                        2 => BlendMode::Sub,
                        3 => BlendMode::Mul,
                        _ => BlendMode::Normal,
                    },
                    scissor: clip,
                    ..Default::default()
                });
            } else if cmd.file.is_empty() && matches!(cmd.kind, 2 | 4) && width > 0. && height > 0.
            {
                list.push(SdfRect {
                    rect,
                    fill_color: [0.09, 0.14, 0.22, 0.94],
                    corner_radius: 6.,
                    z_order: cmd.number,
                    scissor: clip,
                    ..Default::default()
                });
            }
            if !cmd.text.is_empty() {
                list.push(TextDraw {
                    text: cmd.text.clone(),
                    position: [rect[0], rect[1]],
                    max_width: if width > 2. { width } else { 1024. },
                    font_size: 20. * scale.clamp(0.1, 8.),
                    z_order: cmd.number,
                    scissor: clip,
                    ..Default::default()
                });
            }
        }
        let dialogue = &world.dialogue;
        if dialogue.message.is_some() || !dialogue.choices.is_empty() {
            let mut lines = vec![dialogue.message.clone().unwrap_or_default()];
            lines.extend(dialogue.choices.iter().enumerate().map(|(index, text)| {
                format!("{} {text}", if index == self.choice { ">" } else { " " })
            }));
            let height = (112. + lines.len() as f32 * 26.).min(544.);
            list.push(SdfRect {
                rect: [left + 24., top + 556. - height, 976., height],
                corner_radius: 14.,
                fill_color: [0.03, 0.06, 0.12, 0.95],
                border_width: 1.,
                border_color: [0.4, 0.83, 0.83, 1.],
                z_order: i32::MAX,
                ..Default::default()
            });
            list.push(TextDraw {
                text: lines.join("\n"),
                position: [left + 48., top + 576. - height],
                max_width: 924.,
                z_order: i32::MAX,
                scissor: clip,
                ..Default::default()
            });
        }
    }
}
fn pivot(cmd: &PictureCmd) -> [f32; 2] {
    [
        match cmd.anchor {
            1 | 5 | 6 => 0.5,
            3 | 4 => 1.,
            _ => 0.,
        },
        match cmd.anchor {
            1 => 0.5,
            2 | 4 | 6 => 1.,
            _ => 0.,
        },
    ]
}
