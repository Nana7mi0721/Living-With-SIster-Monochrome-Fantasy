use std::time::Duration;

use lwsmf_render::{
    AtlasEntry, Batch, BlendMode, DrawList, DrawQuad, PreferredBackend, RenderError, Renderer,
    SdfRect, TextDraw, UploadBudget,
};

fn quad(entry: AtlasEntry, dst_rect: [f32; 4]) -> DrawQuad {
    DrawQuad {
        atlas_page: entry.atlas_page,
        src_uv: entry.src_uv,
        dst_rect,
        ..Default::default()
    }
}

fn renderer() -> Option<Renderer> {
    match Renderer::new(PreferredBackend::Auto) {
        Ok(renderer) => {
            eprintln!(
                "offscreen adapter: {:?}",
                renderer.adapter().get_info().backend
            );
            Some(renderer)
        }
        Err(RenderError::NoAdapter) => {
            eprintln!("no compatible adapter; skipping GPU pixels");
            None
        }
        Err(error) => panic!("GPU initialization failed: {error}"),
    }
}

#[test]
fn empty_and_invalid_frames_do_not_sample_missing_pages() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    let mut list = DrawList::new();
    for width in [0, u32::MAX] {
        assert!(matches!(
            renderer.render_offscreen_rgba8(width, 5, &list),
            Err(RenderError::InvalidSize)
        ));
    }
    let clear = renderer.render_offscreen_rgba8(3, 5, &list).unwrap();
    assert!(clear.as_raw().iter().all(|channel| *channel == 0));
    list.push(DrawQuad {
        atlas_page: 99,
        scissor: Some([1, 1, 0, 5]),
        ..Default::default()
    });
    assert_eq!(renderer.render_offscreen_rgba8(3, 5, &list).unwrap(), clear);
    list.push(DrawQuad {
        atlas_page: 42,
        ..Default::default()
    });
    assert!(matches!(
        renderer.render_offscreen_rgba8(3, 5, &list),
        Err(RenderError::MissingPage(42))
    ));
}

#[test]
fn native_astc_sampling_requires_device_support() {
    use lwsmf_format::astc::WolfAstcHeader;
    use lwsmf_render::AtlasError;
    let Some(mut renderer) = renderer() else {
        return;
    };
    let supported = renderer
        .adapter()
        .features()
        .contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC);
    eprintln!("native ASTC available: {supported}");
    let solid_red = [
        0xfc, 0xfd, 255, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 0, 255, 255,
    ];
    for block_size in [4, 6] {
        let header = WolfAstcHeader {
            width: 3,
            height: 3,
            block_size,
            flags: 1,
        };
        let entry = renderer.atlas_mut().insert_astc(header, &solid_red);
        if supported {
            let mut list = DrawList::new();
            list.push(quad(entry.unwrap(), [0.0, 0.0, 3.0, 3.0]));
            let image = renderer.render_offscreen_rgba8(3, 3, &list).unwrap();
            assert!(image.pixels().all(|pixel| pixel.0 == [255, 0, 0, 255]));
        } else {
            assert_eq!(entry, Err(AtlasError::UnsupportedAstc));
        }
    }
}

#[test]
fn batches_merge_only_adjacent_compatible_quads_after_stable_sort() {
    let mut list = DrawList::new();
    list.push(DrawQuad {
        z_order: -20,
        overlay: true,
        ..Default::default()
    });
    list.push(DrawQuad {
        z_order: 5,
        ..Default::default()
    });
    list.push(DrawQuad::default());
    list.push(SdfRect {
        z_order: 5,
        ..Default::default()
    });
    list.push(DrawQuad {
        z_order: 5,
        ..Default::default()
    });
    list.push(DrawQuad {
        z_order: 5,
        atlas_page: 1,
        ..Default::default()
    });
    list.push(DrawQuad {
        z_order: 5,
        atlas_page: 1,
        blend: BlendMode::Add,
        ..Default::default()
    });
    list.push(DrawQuad {
        z_order: 5,
        atlas_page: 1,
        blend: BlendMode::Add,
        scissor: Some([0; 4]),
        ..Default::default()
    });
    list.push(TextDraw {
        z_order: 6,
        ..Default::default()
    });
    list.push(DrawQuad {
        z_order: 7,
        ..Default::default()
    });
    let batches = list.batches();
    assert_eq!(batches.len(), 9);
    assert!(
        matches!(&batches[0], Batch::Quads(group) if group.len() == 2 && group[0].z_order == 0)
    );
    assert!(matches!(&batches[1], Batch::Rect(_)));
    assert!(matches!(&batches[6], Batch::Text(_)));
    assert!(matches!(&batches[8], Batch::Quads(group) if group[0].overlay));
}

#[test]
fn moved_atlas_never_reuses_bindings_from_an_old_device() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    let entry = renderer
        .atlas_mut()
        .insert_rgba8(1, 1, &[64, 128, 255, 255])
        .unwrap();
    let mut list = DrawList::new();
    list.push(quad(entry, [0.0, 0.0, 3.0, 3.0]));
    let before = renderer.render_offscreen_rgba8(3, 3, &list).unwrap();
    let detached = std::mem::take(renderer.atlas_mut());
    renderer.recreate_device().unwrap();
    *renderer.atlas_mut() = detached;
    assert_eq!(
        renderer.render_offscreen_rgba8(3, 3, &list).unwrap(),
        before
    );
    assert_eq!(renderer.atlas().revision(), 1);
}

#[test]
fn half_alpha_white_over_black_applies_coverage_once() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    let white = renderer
        .atlas_mut()
        .insert_rgba8(2048, 1, &vec![255; 2048 * 4])
        .unwrap();
    let mut list = DrawList::new();
    list.push(SdfRect {
        rect: [0.0, 0.0, 8.0, 8.0],
        fill_color: [0.0, 0.0, 0.0, 1.0],
        ..Default::default()
    });
    list.push(DrawQuad {
        tint: [1.0, 1.0, 1.0, 0.5],
        ..quad(white, [0.0, 0.0, 8.0, 8.0])
    });
    let image = renderer.render_offscreen_rgba8(8, 8, &list).unwrap();
    assert!(image
        .pixels()
        .all(|pixel| matches!(pixel.0, [128, 128, 128, 255] | [127, 127, 127, 255])));
    eprintln!("half-alpha white over black: {:?}", image.get_pixel(4, 4).0);
}

#[test]
fn blends_and_multiple_pages_survive_device_recreation_pixel_for_pixel() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    let atlas = renderer.atlas_mut();
    let base = atlas
        .insert_rgba8(1024, 1024, &[128, 96, 64, 255].repeat(1024 * 1024))
        .unwrap();
    let source = atlas.insert_rgba8(1, 1, &[64, 32, 16, 255]).unwrap();
    let revision = atlas.revision();
    assert_ne!(base.atlas_page, source.atlas_page);
    assert_eq!(
        renderer
            .upload_pending(UploadBudget {
                limit: Duration::ZERO
            })
            .unwrap(),
        1
    );
    assert_eq!(renderer.atlas().pending_uploads(), 1);
    let mut list = DrawList::new();
    for (index, blend) in [
        BlendMode::Normal,
        BlendMode::Add,
        BlendMode::Sub,
        BlendMode::Mul,
    ]
    .into_iter()
    .enumerate()
    {
        list.push(DrawQuad {
            blend,
            ..quad(source, [index as f32 * 8.0, 0.0, 8.0, 8.0])
        });
    }
    list.push(DrawQuad {
        z_order: -1,
        ..quad(base, [0.0, 0.0, 37.0, 11.0])
    });
    let before = renderer.render_offscreen_rgba8(37, 11, &list).unwrap();
    assert_eq!(before.get_pixel(2, 4).0, [64, 32, 16, 255]);
    assert_eq!(before.get_pixel(10, 4).0, [192, 128, 80, 255]);
    assert_eq!(before.get_pixel(18, 4).0, [64, 64, 48, 255]);
    assert_eq!(before.get_pixel(26, 4).0, [32, 12, 4, 255]);
    assert_eq!(before.get_pixel(36, 10).0, [128, 96, 64, 255]);
    assert_eq!(renderer.atlas().pending_uploads(), 0);
    renderer.recreate_device().unwrap();
    assert_eq!(renderer.atlas().revision(), revision);
    assert_eq!(renderer.atlas().pending_uploads(), 2);
    let after = renderer.render_offscreen_rgba8(37, 11, &list).unwrap();
    assert_eq!(before, after);
    assert_eq!(renderer.atlas().pending_uploads(), 0);
    eprintln!("four blends and post-recreation pixel equality verified");
}

#[test]
fn sdf_scissor_and_native_overlay_follow_game_z_and_scale() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    renderer.set_base_scale(2.0);
    let white = renderer.atlas_mut().insert_rgba8(1, 1, &[255; 4]).unwrap();
    let mut list = DrawList::new();
    list.push(DrawQuad {
        overlay: true,
        z_order: i32::MIN,
        tint: [0.0, 0.0, 1.0, 1.0],
        scissor: Some([10, 10, 3, 3]),
        ..quad(white, [8.0, 8.0, 8.0, 8.0])
    });
    list.push(SdfRect {
        rect: [1.0, 1.0, 12.0, 12.0],
        corner_radius: 4.0,
        fill_color: [1.0, 0.0, 0.0, 1.0],
        border_color: [0.0, 1.0, 0.0, 1.0],
        border_width: 1.5,
        z_order: 100,
        scissor: Some([0, 0, 10, u32::MAX]),
        overlay: false,
    });
    list.push(DrawQuad {
        scissor: Some([u32::MAX - 1, 0, 10, 10]),
        ..quad(white, [0.0, 0.0, 20.0, 20.0])
    });
    let image = renderer.render_offscreen_rgba8(31, 29, &list).unwrap();
    assert_eq!(image.get_pixel(2, 2).0, [0; 4]);
    assert_eq!(image.get_pixel(3, 13).0, [0, 255, 0, 255]);
    assert_eq!(image.get_pixel(9, 11).0, [255, 0, 0, 255]);
    assert_eq!(image.get_pixel(11, 11).0, [0, 0, 255, 255]);
    assert_eq!(image.get_pixel(13, 11).0, [255, 0, 0, 255]);
    assert_eq!(image.get_pixel(19, 13).0, [255, 0, 0, 255]);
    assert_eq!(image.get_pixel(20, 13).0, [0; 4]);
    assert!(image.pixels().any(|pixel| (1..255).contains(&pixel[3])));
}

#[test]
fn packed_uv_rotation_tint_and_incremental_upload_are_visible() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    let atlas = renderer.atlas_mut();
    let red = atlas.insert_rgba8(1, 1, &[255, 0, 0, 255]).unwrap();
    let mut list = DrawList::new();
    list.push(quad(red, [0.0, 0.0, 4.0, 4.0]));
    renderer.render_offscreen_rgba8(13, 13, &list).unwrap();
    let white = renderer.atlas_mut().insert_rgba8(2, 2, &[255; 16]).unwrap();
    assert_eq!(renderer.atlas().dirty_region(0), Some([1, 0, 2, 2]));
    list.push(DrawQuad {
        rotation_rad: std::f32::consts::FRAC_PI_2,
        pivot: [0.0; 2],
        tint: [0.0, 1.0, 0.0, 128.0 / 255.0],
        ..quad(white, [10.0, 2.0, 8.0, 3.0])
    });
    let image = renderer.render_offscreen_rgba8(13, 13, &list).unwrap();
    assert_eq!(image.get_pixel(1, 1).0, [255, 0, 0, 255]);
    assert_eq!(image.get_pixel(8, 8).0, [0, 255, 0, 128]);
    assert_eq!(image.get_pixel(11, 3).0, [0; 4]);
    renderer.atlas_mut().clear_preserving_revision();
    assert_eq!(renderer.atlas().dirty_region(0), Some([0, 0, 3, 2]));
    assert_eq!(
        renderer.render_offscreen_rgba8(13, 13, &list).unwrap(),
        image
    );
}

#[test]
fn glyphon_draws_interleaved_text_with_clipping_and_reuses_shaping() {
    let Some(mut renderer) = renderer() else {
        return;
    };
    let mut list = DrawList::new();
    let orange = [255, 128, 32, 255];
    renderer
        .text_cache_mut()
        .set_palette(vec![[255; 4], orange]);
    let text = TextDraw {
        text: r"\E\c[1]Hello".into(),
        default_color: [255, 0, 0, 255],
        scissor: Some([0, 0, 24, 32]),
        ..Default::default()
    };
    list.push(text.clone());
    list.push(SdfRect {
        rect: [24.0, 0.0, 4.0, 32.0],
        fill_color: [0.0, 1.0, 0.0, 1.0],
        ..Default::default()
    });
    list.push(TextDraw {
        position: [40.0, 0.0],
        scissor: None,
        ..text
    });
    let image = renderer.render_offscreen_rgba8(120, 32, &list).unwrap();
    assert!(image
        .enumerate_pixels()
        .any(|(column, _, pixel)| column < 24 && pixel[0] > 128));
    assert!(image
        .enumerate_pixels()
        .any(|(column, _, pixel)| column > 40 && pixel[0] > 128));
    assert!(image
        .enumerate_pixels()
        .all(|(column, _, pixel)| !(28..40).contains(&column) || pixel[3] == 0));
    assert_eq!(image.get_pixel(25, 8).0, [0, 255, 0, 255]);
    assert!(image.pixels().any(|pixel| pixel.0 == orange));
    assert!(image
        .pixels()
        .any(|pixel| pixel[3] > 0 && pixel[0] == 0 && pixel[1] == 0));
    assert_eq!(renderer.text_cache().cache_hits(), 1);
    renderer.handle_device_lost().unwrap();
    assert_eq!(
        renderer.render_offscreen_rgba8(120, 32, &list).unwrap(),
        image
    );
    assert_eq!(renderer.text_cache().cache_hits(), 3);
    assert_eq!(renderer.text_cache().cache_misses(), 1);
}
