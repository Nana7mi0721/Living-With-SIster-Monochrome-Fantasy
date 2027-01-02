use crate::{config::GraphicsBackend, Result};
use lwsmf_render::{DrawList, DrawQuad, PagedAtlas, Renderer, SdfRect, TextDraw};
use serde::Serialize;
use std::time::Instant;

#[derive(Clone, Copy, Debug, Serialize, clap::ValueEnum, PartialEq, Eq)]
#[value(rename_all = "verbatim")]
pub enum BenchScenario {
    S1,
    S2,
    S3a,
    S3b,
}
#[derive(Debug, Serialize)]
pub struct BenchMetrics {
    pub scenario: BenchScenario,
    pub gpu: bool,
    pub frames: usize,
    pub avg_ms: f64,
    pub p95_ms: f64,
    pub p99_ms: f64,
    pub one_percent_low_fps: f64,
    pub draw_batches: usize,
    pub atlas_pages: usize,
    pub score: f64,
}
pub struct ImoutoBench {
    pub scenario: BenchScenario,
    pub frames: usize,
}
impl ImoutoBench {
    pub fn new(scenario: BenchScenario) -> Self {
        Self {
            scenario,
            frames: 100,
        }
    }
    pub fn run(&self, backend: GraphicsBackend) -> Result<BenchMetrics> {
        let mut renderer = backend.candidates().find_map(|candidate| {
            std::panic::catch_unwind(|| Renderer::new(candidate))
                .ok()?
                .ok()
        });
        self.measure(renderer.as_mut())
    }
    pub fn measure(&self, mut renderer: Option<&mut Renderer>) -> Result<BenchMetrics> {
        use BenchScenario::*;
        let mut cpu = PagedAtlas::default();
        let atlas = match renderer.as_mut() {
            Some(gpu) => gpu.atlas_mut(),
            None => &mut cpu,
        };
        let pages = match self.scenario {
            S1 | S2 => 1,
            S3a => 2,
            S3b => 4,
        };
        let mut entries = Vec::new();
        for index in 0..pages {
            let dim = if pages > 1 { 528 } else { 64 };
            entries.push(atlas.insert_rgba8(
                dim,
                dim,
                &[40 + index * 30, 136, 188, 220].repeat((dim * dim) as usize),
            )?);
        }
        let atlas_pages = atlas.page_count();
        let sprites = match self.scenario {
            S1 => 32,
            S2 => 192,
            S3a => 512,
            S3b => 1024,
        };
        let mut times = Vec::new();
        let mut list = DrawList::new();
        let mut draw_batches = 0;
        for frame in 0..=self.frames.clamp(1, 10000) {
            let start = Instant::now();
            list.clear();
            for index in 0..sprites {
                let entry = entries[(index / 16) % pages as usize];
                list.push(DrawQuad {
                    dst_rect: [
                        ((index * 79 + frame * 2) % 1024) as f32,
                        ((index * 41 + frame) % 576) as f32,
                        48.,
                        48.,
                    ],
                    atlas_page: entry.atlas_page,
                    src_uv: entry.src_uv,
                    rotation_rad: (index + frame) as f32 * 0.01,
                    ..Default::default()
                });
            }
            if self.scenario != S1 {
                list.push(SdfRect {
                    rect: [32., 400., 960., 148.],
                    corner_radius: 18.,
                    fill_color: [0.05, 0.08, 0.18, 0.95],
                    overlay: true,
                    ..Default::default()
                });
                list.push(TextDraw {
                    text: format!("ImoutoBench   {:?}   /   {}", self.scenario, frame % 8),
                    position: [64., 448.],
                    max_width: 900.,
                    overlay: true,
                    ..Default::default()
                });
            }
            draw_batches = std::hint::black_box(list.batches()).len();
            if let Some(gpu) = renderer.as_mut() {
                std::hint::black_box(gpu.render_offscreen_rgba8(1024, 576, &list)?);
            }
            if frame > 0 {
                times.push((start.elapsed().as_secs_f64() * 1000.).max(0.000001));
            }
        }
        times.sort_by(f64::total_cmp);
        let frames = times.len();
        let avg_ms = times.iter().sum::<f64>() / frames as f64;
        let tail = &times[frames - frames.div_ceil(100)..];
        let percentile = |percent: usize| times[(frames * percent).div_ceil(100) - 1];
        Ok(BenchMetrics {
            scenario: self.scenario,
            gpu: renderer.is_some(),
            frames,
            avg_ms,
            p95_ms: percentile(95),
            p99_ms: percentile(99),
            one_percent_low_fps: 1000. * tail.len() as f64 / tail.iter().sum::<f64>(),
            draw_batches,
            atlas_pages,
            score: 1000. * (1000. / 60.) / avg_ms,
        })
    }
}
