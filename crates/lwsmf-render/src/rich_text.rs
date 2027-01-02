//! Cache metrics are quantized before shaping. Line pitch participates in the
//! text hash; position, clip, Z and pass are paint-only. A hash hit still checks
//! the source so a collision cannot substitute another string.

use std::collections::HashMap;
use std::hash::{DefaultHasher, Hash, Hasher};

use glyphon::{Attrs, Buffer, Color, FontSystem, Metrics, Shaping};

use crate::TextDraw;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SpanKind {
    Text,
    Gauge,
    Newline,
}

#[derive(Clone, Debug, PartialEq)]
pub struct TextSpan {
    pub text: String,
    pub font_size: f32,
    pub color_index: Option<u32>,
    pub outline: bool,
    pub kind: SpanKind,
}

fn numeric_escape(source: &str) -> Option<(u32, &str)> {
    let source = source.strip_prefix('[')?;
    let end = source.bytes().position(|byte| !byte.is_ascii_digit())?;
    let (number, rest) = source.split_at(end);
    Some((number.parse().ok()?, rest.strip_prefix(']')?))
}

pub fn parse_rich_text(mut source: &str, default_size: f32) -> Vec<TextSpan> {
    let mut spans: Vec<TextSpan> = Vec::new();
    let mut font_size = default_size;
    let mut color_index = None;
    let mut outline = false;
    while let Some(mut character) = source.chars().next() {
        source = &source[character.len_utf8()..];
        if character == '\\' {
            match source.as_bytes().first() {
                Some(b'c' | b'f') => {
                    if let Some((value, rest)) = numeric_escape(&source[1..]) {
                        if source.starts_with('c') {
                            color_index = Some(value);
                        } else {
                            font_size = value.clamp(1, 96) as f32;
                        }
                        source = rest;
                        continue;
                    }
                }
                Some(b'E') => {
                    outline = !outline;
                    source = &source[1..];
                    continue;
                }
                Some(b'\\') => source = &source[1..],
                Some(b'n') => {
                    character = '\n';
                    source = &source[1..];
                }
                _ => {}
            }
        }
        if character == '\r' {
            character = '\n';
            source = source.strip_prefix('\n').unwrap_or(source);
        }
        let kind = match character {
            '\n' => SpanKind::Newline,
            '■' | '□' | '★' | '☆' => SpanKind::Gauge,
            _ => SpanKind::Text,
        };
        if let Some(last) = spans.last_mut() {
            if kind != SpanKind::Newline
                && last.kind == kind
                && last.font_size == font_size
                && last.color_index == color_index
                && last.outline == outline
            {
                last.text.push(character);
                continue;
            }
        }
        spans.push(TextSpan {
            text: character.to_string(),
            font_size,
            color_index,
            outline,
            kind,
        });
    }
    spans
}

#[derive(Clone, Copy, Hash, PartialEq, Eq)]
struct CacheKey {
    text_hash: u64,
    font_size_tenths: u32,
    max_width_px: u32,
    color_key: [u8; 4],
}

impl CacheKey {
    fn new(draw: &TextDraw, pitch: f32) -> Self {
        let mut hash = DefaultHasher::new();
        draw.text.hash(&mut hash);
        pitch.to_bits().hash(&mut hash);
        Self {
            text_hash: hash.finish(),
            font_size_tenths: ((draw.font_size * 10.0).round() as u32).clamp(10, 960),
            max_width_px: draw.max_width.round() as u32,
            color_key: draw.default_color,
        }
    }
}

pub(crate) struct ShapedText {
    pub buffer: Buffer,
    pub outline: Option<Buffer>,
    source: String,
    pitch: f32,
    last_use: u64,
}

pub struct RichTextCache {
    fonts: FontSystem,
    palette: Vec<[u8; 4]>,
    entries: HashMap<CacheKey, ShapedText>,
    capacity: usize,
    hits: u64,
    misses: u64,
}

impl RichTextCache {
    pub fn new(capacity: usize) -> Self {
        Self {
            fonts: FontSystem::new(),
            palette: vec![
                [255; 4],
                [255, 64, 64, 255],
                [64, 255, 64, 255],
                [64, 128, 255, 255],
            ],
            entries: HashMap::new(),
            capacity: capacity.max(1),
            hits: 0,
            misses: 0,
        }
    }

    pub fn load_font_bytes(&mut self, bytes: impl AsRef<[u8]> + Send + Sync + 'static) {
        self.fonts
            .db_mut()
            .load_font_source(glyphon::fontdb::Source::Binary(std::sync::Arc::new(bytes)));
        self.entries.clear();
    }

    /// Supply the game's indexed colors before shaping. Unmapped indices inherit the default.
    pub fn set_palette(&mut self, colors: Vec<[u8; 4]>) {
        if self.palette != colors {
            self.palette = colors;
            self.entries.clear();
        }
    }

    pub fn cache_hits(&self) -> u64 {
        self.hits
    }

    pub fn cache_misses(&self) -> u64 {
        self.misses
    }

    pub fn shape(&mut self, draw: &TextDraw) -> &Buffer {
        &self.buffers(draw).1.buffer
    }

    pub(crate) fn buffers(&mut self, draw: &TextDraw) -> (&mut FontSystem, &ShapedText) {
        let pitch = if draw.line_height_factor.is_finite() {
            draw.line_height_factor.clamp(0.1, 8.0)
        } else {
            1.2
        };
        let key = CacheKey::new(draw, pitch);
        let now = self.hits + self.misses + 1;
        if self
            .entries
            .get(&key)
            .is_some_and(|entry| entry.source == draw.text && entry.pitch == pitch)
        {
            self.hits += 1;
        } else {
            self.misses += 1;
            if self.entries.len() >= self.capacity {
                let oldest = *self
                    .entries
                    .iter()
                    .min_by_key(|(_, entry)| entry.last_use)
                    .unwrap()
                    .0;
                self.entries.remove(&oldest);
            }
            let size = key.font_size_tenths as f32 / 10.0;
            let spans = parse_rich_text(&draw.text, size);
            let mut shape_layer = |outline: bool| {
                let mut buffer = Buffer::new(&mut self.fonts, Metrics::new(size, size * pitch));
                let width = (key.max_width_px > 0).then_some(key.max_width_px as f32);
                buffer.set_size(&mut self.fonts, width, None);
                let styled = spans.iter().map(|span| {
                    let [red, green, blue, alpha] = span
                        .color_index
                        .and_then(|index| self.palette.get(index as usize).copied())
                        .unwrap_or(key.color_key);
                    let color = if outline {
                        Color::rgba(0, 0, 0, if span.outline { alpha } else { 0 })
                    } else {
                        Color::rgba(red, green, blue, alpha)
                    };
                    let metrics = Metrics::new(span.font_size, span.font_size * pitch);
                    (
                        span.text.as_str(),
                        Attrs::new().color(color).metrics(metrics),
                    )
                });
                buffer.set_rich_text(&mut self.fonts, styled, Attrs::new(), Shaping::Advanced);
                buffer
            };
            let buffer = shape_layer(false);
            let outline = spans
                .iter()
                .any(|span| span.outline)
                .then(|| shape_layer(true));
            self.entries.insert(
                key,
                ShapedText {
                    buffer,
                    outline,
                    source: draw.text.clone(),
                    pitch,
                    last_use: now,
                },
            );
        }
        let entry = self.entries.get_mut(&key).unwrap();
        entry.last_use = now;
        (&mut self.fonts, entry)
    }
}
