//! Equal Z preserves submission order. Only consecutive compatible draws may merge.

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(usize)]
pub enum BlendMode {
    #[default]
    Normal,
    Add,
    Sub,
    Mul,
}

/// Rectangles and scissors are `[x, y, width, height]` in pass pixels; UVs use
/// the same convention normalized to the page. Pivot is a fraction of the quad.
#[derive(Clone, Debug, PartialEq)]
pub struct DrawQuad {
    pub z_order: i32,
    pub atlas_page: u32,
    pub src_uv: [f32; 4],
    pub dst_rect: [f32; 4],
    pub rotation_rad: f32,
    pub pivot: [f32; 2],
    pub tint: [f32; 4],
    pub blend: BlendMode,
    pub scissor: Option<[u32; 4]>,
    pub overlay: bool,
}

impl Default for DrawQuad {
    fn default() -> Self {
        Self {
            z_order: 0,
            atlas_page: 0,
            src_uv: [0.0, 0.0, 1.0, 1.0],
            dst_rect: [0.0; 4],
            rotation_rad: 0.0,
            pivot: [0.5; 2],
            tint: [1.0; 4],
            blend: BlendMode::Normal,
            scissor: None,
            overlay: false,
        }
    }
}

impl DrawQuad {
    fn compatible(&self, other: &Self) -> bool {
        self.overlay == other.overlay
            && self.blend == other.blend
            && self.atlas_page == other.atlas_page
            && self.scissor == other.scissor
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct SdfRect {
    pub rect: [f32; 4],
    pub corner_radius: f32,
    pub fill_color: [f32; 4],
    pub border_width: f32,
    pub border_color: [f32; 4],
    pub z_order: i32,
    pub scissor: Option<[u32; 4]>,
    pub overlay: bool,
}

#[derive(Clone, Debug, PartialEq)]
pub struct TextDraw {
    pub text: String,
    pub position: [f32; 2],
    pub max_width: f32,
    pub font_size: f32,
    pub line_height_factor: f32,
    pub default_color: [u8; 4],
    pub z_order: i32,
    pub scissor: Option<[u32; 4]>,
    pub overlay: bool,
}

impl Default for TextDraw {
    fn default() -> Self {
        Self {
            text: String::new(),
            position: [0.0; 2],
            max_width: 0.0,
            font_size: 20.0,
            line_height_factor: 1.2,
            default_color: [255; 4],
            z_order: 0,
            scissor: None,
            overlay: false,
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub enum DrawCommand {
    Quad(DrawQuad),
    Rect(SdfRect),
    Text(TextDraw),
}

impl From<DrawQuad> for DrawCommand {
    fn from(quad: DrawQuad) -> Self {
        Self::Quad(quad)
    }
}

impl From<SdfRect> for DrawCommand {
    fn from(rect: SdfRect) -> Self {
        Self::Rect(rect)
    }
}

impl From<TextDraw> for DrawCommand {
    fn from(text: TextDraw) -> Self {
        Self::Text(text)
    }
}

impl DrawCommand {
    fn order(&self) -> (bool, i32) {
        match self {
            Self::Quad(quad) => (quad.overlay, quad.z_order),
            Self::Rect(rect) => (rect.overlay, rect.z_order),
            Self::Text(text) => (text.overlay, text.z_order),
        }
    }
}

#[derive(Debug)]
pub enum Batch<'a> {
    Quads(Vec<&'a DrawQuad>),
    Rect(&'a SdfRect),
    Text(&'a TextDraw),
}

#[derive(Clone, Debug, Default)]
pub struct DrawList {
    commands: Vec<DrawCommand>,
}

impl DrawList {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn push(&mut self, command: impl Into<DrawCommand>) {
        self.commands.push(command.into());
    }

    pub fn clear(&mut self) {
        self.commands.clear();
    }

    pub fn commands(&self) -> &[DrawCommand] {
        &self.commands
    }

    pub fn batches(&self) -> Vec<Batch<'_>> {
        let mut sorted: Vec<_> = self.commands.iter().collect();
        sorted.sort_by_key(|command| command.order());
        let mut batches = Vec::new();
        for command in sorted {
            match command {
                DrawCommand::Quad(quad) => match batches.last_mut() {
                    Some(Batch::Quads(group)) if group[0].compatible(quad) => group.push(quad),
                    _ => batches.push(Batch::Quads(vec![quad])),
                },
                DrawCommand::Rect(rect) => batches.push(Batch::Rect(rect)),
                DrawCommand::Text(text) => batches.push(Batch::Text(text)),
            }
        }
        batches
    }
}
