//! Each interleaved text draw needs a distinct prepared vertex stream until submit.

use glyphon::{
    Cache, ColorMode, Resolution, SwashCache, TextArea, TextAtlas, TextBounds, TextRenderer,
    Viewport,
};

use crate::{RenderError, RichTextCache, TextDraw};

pub(crate) struct TextGpu {
    viewport: Viewport,
    atlas: TextAtlas,
    swash: SwashCache,
    renderers: Vec<TextRenderer>,
    next: usize,
}

impl TextGpu {
    pub fn new(device: &wgpu::Device, queue: &wgpu::Queue, format: wgpu::TextureFormat) -> Self {
        let cache = Cache::new(device);
        let color_mode = if format.is_srgb() {
            ColorMode::Accurate
        } else {
            ColorMode::Web
        };
        Self {
            viewport: Viewport::new(device, &cache),
            atlas: TextAtlas::with_color_mode(device, queue, &cache, format, color_mode),
            swash: SwashCache::new(),
            renderers: Vec::new(),
            next: 0,
        }
    }

    pub fn begin(&mut self, queue: &wgpu::Queue, [width, height]: [u32; 2]) {
        self.next = 0;
        self.atlas.trim();
        self.viewport.update(queue, Resolution { width, height });
    }

    pub fn prepare(
        &mut self,
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        cache: &mut RichTextCache,
        draw: &TextDraw,
        scale: f32,
        [left, top, width, height]: [u32; 4],
    ) -> Result<usize, RenderError> {
        if self.next == self.renderers.len() {
            self.renderers.push(TextRenderer::new(
                &mut self.atlas,
                device,
                Default::default(),
                None,
            ));
        }
        let (fonts, shaped) = cache.buffers(draw);
        let bounds = TextBounds {
            left: left as i32,
            top: top as i32,
            right: (left + width) as i32,
            bottom: (top + height) as i32,
        };
        let area = |buffer, offset: [f32; 2]| TextArea {
            buffer,
            left: draw.position[0] * scale + offset[0],
            top: draw.position[1] * scale + offset[1],
            scale,
            bounds,
            default_color: glyphon::Color::rgb(255, 255, 255),
            custom_glyphs: &[],
        };
        let mut areas = Vec::new();
        if let Some(outline) = &shaped.outline {
            for offset in [[-scale, 0.0], [scale, 0.0], [0.0, -scale], [0.0, scale]] {
                areas.push(area(outline, offset));
            }
        }
        areas.push(area(&shaped.buffer, [0.0; 2]));
        let index = self.next;
        self.renderers[index].prepare(
            device,
            queue,
            fonts,
            &mut self.atlas,
            &self.viewport,
            areas,
            &mut self.swash,
        )?;
        self.next += 1;
        Ok(index)
    }

    pub fn render<'pass>(
        &'pass self,
        index: usize,
        pass: &mut wgpu::RenderPass<'pass>,
    ) -> Result<(), RenderError> {
        self.renderers[index].render(&self.atlas, &self.viewport, pass)?;
        Ok(())
    }
}
