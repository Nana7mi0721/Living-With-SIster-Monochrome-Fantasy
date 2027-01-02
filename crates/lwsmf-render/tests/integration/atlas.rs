use std::time::Duration;

use lwsmf_format::astc::{expected_payload_bytes, WolfAstcHeader};
use lwsmf_render::{AtlasError, PagedAtlas, UploadBudget, MAX_PAGE_DIM};
use wgpu::{AstcBlock, AstcChannel, Features, TextureFormat};

#[test]
fn shelves_fill_rows_then_pages_without_moving_old_uvs() {
    let mut atlas = PagedAtlas::default();
    assert_eq!(MAX_PAGE_DIM, 1024);
    let pixels = vec![255; 512 * 512 * 4];
    for index in 0..5 {
        let entry = atlas.insert_rgba8(512, 512, &pixels).unwrap();
        assert_eq!(entry.atlas_page, index / 4);
        assert_eq!(
            entry.rect,
            [index % 2 * 512, (index / 2) % 2 * 512, 512, 512]
        );
        assert_eq!(entry.src_uv, entry.rect.map(|dim| dim as f32 / 1024.0));
    }
    assert_eq!(atlas.revision(), 5);
    assert_eq!(atlas.page_count(), 2);
    assert_eq!(atlas.pending_uploads(), 2);
    assert_eq!(atlas.dirty_region(0), Some([0, 0, 1024, 1024]));
    assert_eq!(atlas.dirty_region(1), Some([0, 0, 512, 512]));
    assert_eq!(atlas.page_format(1), Some(TextureFormat::Rgba8Unorm));
    atlas.clear_preserving_revision();
    atlas.clear_preserving_revision();
    assert_eq!(atlas.revision(), 5);
    assert_eq!(atlas.pending_uploads(), 2);
    assert_eq!(
        atlas.insert_rgba8(512, 512, &pixels).unwrap().rect,
        [512, 0, 512, 512]
    );
    assert_eq!(atlas.dirty_region(1), Some([0, 0, 1024, 512]));
}

#[test]
fn wide_strips_use_exact_dedicated_pages_with_device_limits() {
    let mut atlas = PagedAtlas::with_limits(Features::empty(), 2048);
    let strip = atlas
        .insert_rgba8(2048, 64, &vec![255; 2048 * 64 * 4])
        .unwrap();
    assert_eq!(strip.rect, [0, 0, 2048, 64]);
    assert_eq!(strip.src_uv, [0.0, 0.0, 1.0, 1.0]);
    assert_ne!(
        atlas.insert_rgba8(1, 1, &[255; 4]).unwrap().atlas_page,
        strip.atlas_page
    );
    for (width, height) in [(0, 64), (2049, 64), (64, 2049)] {
        assert_eq!(
            atlas.insert_rgba8(width, height, &[]),
            Err(AtlasError::InvalidSize)
        );
    }
    assert_eq!(
        atlas.insert_rgba8(2048, 64, &[0; 4]),
        Err(AtlasError::InvalidPayload)
    );
    atlas.clear_preserving_revision();
    assert_eq!(atlas.dirty_region(strip.atlas_page), Some(strip.rect));
    let mut desktop = PagedAtlas::with_limits(Features::TEXTURE_COMPRESSION_ASTC, 16384);
    assert!(desktop.insert_rgba8(9216, 1, &vec![0; 9216 * 4]).is_ok());
    let header = WolfAstcHeader {
        width: 8193,
        height: 4,
        block_size: 4,
        flags: 0,
    };
    assert_eq!(
        desktop.insert_astc(header, &[]),
        Err(AtlasError::InvalidSize)
    );
    assert_eq!(
        atlas.insert_astc(
            WolfAstcHeader {
                width: 2048,
                block_size: 6,
                ..header
            },
            &[]
        ),
        Err(AtlasError::InvalidSize)
    );
}

#[test]
fn invalid_entries_never_mutate_the_atlas() {
    let mut atlas = PagedAtlas::with_limits(Features::empty(), MAX_PAGE_DIM);
    for (width, height) in [(0, 1), (1025, 1), (1, 1025), (u32::MAX, u32::MAX)] {
        assert_eq!(
            atlas.insert_rgba8(width, height, &[]),
            Err(AtlasError::InvalidSize)
        );
    }
    assert_eq!(
        atlas.insert_rgba8(1, 1, &[0; 3]),
        Err(AtlasError::InvalidPayload)
    );
    assert_eq!(
        atlas.insert_rgba8(1, 1, &[0; 5]),
        Err(AtlasError::InvalidPayload)
    );
    let header = WolfAstcHeader {
        width: 3,
        height: 3,
        block_size: 4,
        flags: 0,
    };
    assert_eq!(
        atlas.insert_astc(header, &[0; 16]),
        Err(AtlasError::UnsupportedAstc)
    );
    assert_eq!(
        atlas.insert_astc(header, &[0; 15]),
        Err(AtlasError::InvalidPayload)
    );
    assert_eq!(
        atlas.insert_astc(
            WolfAstcHeader {
                block_size: 8,
                ..header
            },
            &[]
        ),
        Err(AtlasError::InvalidPayload)
    );
    assert_eq!(
        atlas.insert_astc(WolfAstcHeader { flags: 4, ..header }, &[0; 16]),
        Err(AtlasError::InvalidPayload)
    );
    assert_eq!(atlas.revision(), 0);
    assert_eq!(atlas.page_count(), 0);
    assert_eq!(atlas.pending_uploads(), 0);
}

#[test]
fn block_pages_route_header_color_space_and_pad_only_physical_extent() {
    let mut atlas = PagedAtlas::new(Features::TEXTURE_COMPRESSION_ASTC);
    atlas.insert_rgba8(1, 1, &[0; 4]).unwrap();
    for (block_size, flags, block, channel, padded) in [
        (4, 1, AstcBlock::B4x4, AstcChannel::Unorm, [8, 12]),
        (6, 2, AstcBlock::B6x6, AstcChannel::UnormSrgb, [12, 12]),
    ] {
        let header = WolfAstcHeader {
            width: 7,
            height: 9,
            block_size,
            flags,
        };
        let blocks = vec![0; expected_payload_bytes(7, 9, block_size)];
        let entry = atlas.insert_astc(header, &blocks).unwrap();
        assert_eq!(entry.atlas_page, u32::from(flags));
        assert_eq!(
            atlas.page_format(entry.atlas_page),
            Some(TextureFormat::Astc { block, channel })
        );
        assert_eq!(
            entry.src_uv,
            [0.0, 0.0, 7.0 / padded[0] as f32, 9.0 / padded[1] as f32]
        );
        assert_eq!(
            atlas.dirty_region(entry.atlas_page),
            Some([0, 0, padded[0], padded[1]])
        );
    }
    assert_eq!(atlas.insert_rgba8(2, 1, &[0; 8]).unwrap().atlas_page, 0);
    atlas.clear_preserving_revision();
    assert_eq!(atlas.pending_uploads(), 3);
    assert_eq!(atlas.dirty_region(2), Some([0, 0, 12, 12]));
}

#[test]
fn upload_deadline_is_exclusive_but_first_pending_page_never_starves() {
    let budget = UploadBudget::default();
    assert_eq!(budget.limit, Duration::from_micros(1500));
    assert!(budget.permits(Duration::from_micros(1499), 1, 2));
    assert!(!budget.permits(Duration::from_micros(1500), 1, 2));
    assert!(!budget.permits(Duration::ZERO, 0, 0));
    assert!(budget.permits(Duration::MAX, 1, 0));
    let zero = UploadBudget {
        limit: Duration::ZERO,
    };
    assert!(zero.permits(Duration::MAX, 10, 0));
    assert!(!zero.permits(Duration::ZERO, 10, 1));
}
