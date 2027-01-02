use super::{session, stack};
use lwsmf_format::{media_pak::MediaPakReader, media_pak_writer::MediaPakWriter};
use lwsmf_render::{DrawList, PagedAtlas, PreferredBackend, Renderer};
use lwsmf_shell::{
    assets::AssetCache,
    overlays::{OverlayContext, OverlayKind},
    scene_bridge::{SceneBridge, Viewport},
};
use lwsmf_vfs::ModVfs;
use std::{fs, io::Cursor};

#[test]
fn offscreen_scene_letterboxes_and_composites_at_native_dpi() {
    let root = tempfile::tempdir().unwrap();
    let mut overlays = stack(root.path());
    overlays.open(OverlayKind::QuickDock).unwrap();
    let mut game = session();
    game.world_mut().dialogue.message = Some("Ready".into());
    let mut assets = AssetCache::new(ModVfs::new(), None, 4);
    let mut renderer = Renderer::new(PreferredBackend::Auto).expect("offscreen adapter");
    let view = Viewport::new(800, 650);
    assert_eq!(view.offset, [0., 100.]);
    renderer.set_base_scale(view.scale);
    let mut scene = DrawList::new();
    SceneBridge::default().draw(&game, view, &mut assets, renderer.atlas_mut(), &mut scene);
    let base = renderer.render_offscreen_rgba8(800, 650, &scene).unwrap();
    assert_eq!(base.dimensions(), (800, 650));
    assert_eq!(base.get_pixel(400, 99)[3], 0);
    assert_eq!(base.get_pixel(400, 550)[3], 0);
    assert!(base.get_pixel(400, 325)[2] > 0);
    assert_ne!(base.get_pixel(400, 325), base.get_pixel(400, 505));

    let mut capture = |dpi| {
        let mut list = scene.clone();
        overlays.draw(
            OverlayContext {
                size: view.size,
                dpi,
                ..Default::default()
            },
            &mut list,
        );
        renderer.render_offscreen_rgba8(800, 650, &list).unwrap()
    };
    let normal = capture(1.);
    let scaled = capture(1.25);
    assert!(scaled.get_pixel(400, 50)[3] > 0);
    assert_ne!(scaled.get_pixel(400, 325), base.get_pixel(400, 325));
    assert_eq!(normal.get_pixel(675, 325), normal.get_pixel(740, 325));
    assert_ne!(scaled.get_pixel(675, 325), scaled.get_pixel(740, 325));
}

#[test]
fn mod_texture_precedes_pack_and_eviction_invalidates_only_the_cold_handle() {
    let root = tempfile::tempdir().unwrap();
    let picture = root.path().join("Data/Picture");
    fs::create_dir_all(&picture).unwrap();
    image::RgbaImage::new(7, 3)
        .save(picture.join("first.png"))
        .unwrap();
    let mut mods = ModVfs::new();
    mods.mount_path(root.path(), false).unwrap();
    let mut png = Cursor::new(Vec::new());
    image::RgbaImage::new(2, 2)
        .write_to(&mut png, image::ImageFormat::Png)
        .unwrap();
    let mut writer = MediaPakWriter::new();
    for name in [
        "Picture/first.png",
        "Picture/second.png",
        "Picture/third.png",
    ] {
        writer.add_entry(name, png.get_ref()).unwrap();
    }
    let path = root.path().join("media.pak");
    fs::write(&path, writer.finish().unwrap()).unwrap();
    let mut cache = AssetCache::new(mods, Some(MediaPakReader::open(path).unwrap()), 2);
    let mut atlas = PagedAtlas::default();
    let first = cache.load("Picture/first.png", &mut atlas).unwrap();
    let second = cache.load("Picture/second.png", &mut atlas).unwrap();
    assert_eq!(cache.entry(first).unwrap().rect[2], 7);
    assert_eq!(cache.entry(second).unwrap().rect[2], 2);
    assert_eq!(cache.load("Picture/first.png", &mut atlas).unwrap(), first);
    let third = cache.load("Picture/third.png", &mut atlas).unwrap();
    assert!(cache.entry(second).is_none());
    assert!(cache.entry(first).is_some() && cache.entry(third).is_some());
    assert_eq!(atlas.page_count(), 1);
}
