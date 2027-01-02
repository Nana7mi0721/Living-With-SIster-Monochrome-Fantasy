//! Both primitives use one instanced strip and output premultiplied color.

use bytemuck::{Pod, Zeroable};

use crate::{BlendMode, DrawQuad, SdfRect};

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
pub(crate) struct Instance {
    rect: [f32; 4],
    params: [f32; 4],
    color: [f32; 4],
    extra: [f32; 4],
    to_clip: [f32; 2],
}

impl Instance {
    pub fn quad(quad: &DrawQuad, to_clip: [f32; 2]) -> Self {
        let (sin, cos) = quad.rotation_rad.sin_cos();
        Self {
            rect: quad.dst_rect,
            params: quad.src_uv,
            color: quad.tint,
            extra: [quad.pivot[0], quad.pivot[1], sin, cos],
            to_clip,
        }
    }

    pub fn rect(rect: &SdfRect, to_clip: [f32; 2]) -> Self {
        Self {
            rect: rect.rect,
            params: [rect.corner_radius, rect.border_width, 0.0, 0.0],
            color: rect.fill_color,
            extra: rect.border_color,
            to_clip,
        }
    }
}

const SHADER: &str = r#"
struct Input {
    @builtin(vertex_index) index: u32,
    @location(0) rect: vec4f,
    @location(1) params: vec4f,
    @location(2) color: vec4f,
    @location(3) extra: vec4f,
    @location(4) to_clip: vec2f,
}

struct Quad {
    @builtin(position) position: vec4f,
    @location(0) uv: vec2f,
    @location(1) @interpolate(flat) color: vec4f,
}

struct Rounded {
    @builtin(position) position: vec4f,
    @location(0) local: vec2f,
    @location(1) @interpolate(flat) half_size: vec2f,
    @location(2) @interpolate(flat) shape: vec2f,
    @location(3) @interpolate(flat) fill: vec4f,
    @location(4) @interpolate(flat) border: vec4f,
}

@group(0) @binding(0) var page: texture_2d<f32>;
@group(0) @binding(1) var page_sampler: sampler;

fn corner(index: u32) -> vec2f {
    return vec2f(f32(index & 1u), f32(index >> 1u));
}

fn project(pixel: vec2f, to_clip: vec2f) -> vec4f {
    return vec4f(pixel * to_clip + vec2f(-1.0, 1.0), 0.0, 1.0);
}

fn premultiply(color: vec4f) -> vec4f {
    return vec4f(color.rgb * color.a, color.a);
}

@vertex fn quad_vs(input: Input) -> Quad {
    let point = corner(input.index);
    let pivot = input.extra.xy;
    let rotation = mat2x2f(input.extra.wz, vec2f(-input.extra.z, input.extra.w));
    let pixel = input.rect.xy + pivot * input.rect.zw + rotation * ((point - pivot) * input.rect.zw);
    return Quad(project(pixel, input.to_clip), input.params.xy + point * input.params.zw, input.color);
}

@fragment fn quad_fs(input: Quad) -> @location(0) vec4f {
    return premultiply(textureSample(page, page_sampler, input.uv) * input.color);
}

@vertex fn rect_vs(input: Input) -> Rounded {
    let point = corner(input.index);
    let pixel = input.rect.xy + point * input.rect.zw;
    return Rounded(project(pixel, input.to_clip), (point - 0.5) * input.rect.zw,
        input.rect.zw * 0.5, input.params.xy, input.color, input.extra);
}

@fragment fn rect_fs(input: Rounded) -> @location(0) vec4f {
    let radius = clamp(input.shape.x, 0.0, min(input.half_size.x, input.half_size.y));
    let delta = abs(input.local) - input.half_size + radius;
    let distance = length(max(delta, vec2f(0.0))) + min(max(delta.x, delta.y), 0.0) - radius;
    let aa = max(fwidth(distance), 0.0001);
    let outer = clamp(0.5 - distance / aa, 0.0, 1.0);
    let inner = clamp(0.5 - (distance + max(input.shape.y, 0.0)) / aa, 0.0, 1.0);
    return inner * premultiply(input.fill) + (outer - inner) * premultiply(input.border);
}
"#;

fn blend(mode: BlendMode) -> wgpu::BlendState {
    use wgpu::{BlendComponent, BlendFactor, BlendOperation};
    let over = BlendComponent {
        src_factor: BlendFactor::One,
        dst_factor: BlendFactor::OneMinusSrcAlpha,
        operation: BlendOperation::Add,
    };
    let color = match mode {
        BlendMode::Normal => over,
        BlendMode::Add | BlendMode::Sub => BlendComponent {
            src_factor: BlendFactor::One,
            dst_factor: BlendFactor::One,
            operation: if mode == BlendMode::Add {
                BlendOperation::Add
            } else {
                BlendOperation::ReverseSubtract
            },
        },
        BlendMode::Mul => BlendComponent {
            src_factor: BlendFactor::Dst,
            ..over
        },
    };
    wgpu::BlendState { color, alpha: over }
}

pub(crate) struct Pipelines {
    pub quads: [wgpu::RenderPipeline; 4],
    pub rect: wgpu::RenderPipeline,
}

impl Pipelines {
    pub fn new(
        device: &wgpu::Device,
        page_layout: &wgpu::BindGroupLayout,
        format: wgpu::TextureFormat,
    ) -> Self {
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("2D primitives"),
            source: wgpu::ShaderSource::Wgsl(SHADER.into()),
        });
        let textured = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("quad layout"),
            bind_group_layouts: &[page_layout],
            push_constant_ranges: &[],
        });
        let create = |vertex, fragment, layout, mode| {
            device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
                label: Some(vertex),
                layout,
                vertex: wgpu::VertexState {
                    module: &module,
                    entry_point: Some(vertex),
                    compilation_options: Default::default(),
                    buffers: &[wgpu::VertexBufferLayout {
                        array_stride: size_of::<Instance>() as u64,
                        step_mode: wgpu::VertexStepMode::Instance,
                        attributes: &wgpu::vertex_attr_array![0 => Float32x4, 1 => Float32x4, 2 => Float32x4, 3 => Float32x4, 4 => Float32x2],
                    }],
                },
                primitive: wgpu::PrimitiveState { topology: wgpu::PrimitiveTopology::TriangleStrip, ..Default::default() },
                depth_stencil: None,
                multisample: Default::default(),
                fragment: Some(wgpu::FragmentState {
                    module: &module,
                    entry_point: Some(fragment),
                    compilation_options: Default::default(),
                    targets: &[Some(wgpu::ColorTargetState {
                        format,
                        blend: Some(blend(mode)),
                        write_mask: wgpu::ColorWrites::ALL,
                    })],
                }),
                multiview: None,
                cache: None,
            })
        };
        let quads = [
            BlendMode::Normal,
            BlendMode::Add,
            BlendMode::Sub,
            BlendMode::Mul,
        ]
        .map(|mode| create("quad_vs", "quad_fs", Some(&textured), mode));
        let rect = create("rect_vs", "rect_fs", None, BlendMode::Normal);
        Self { quads, rect }
    }
}
