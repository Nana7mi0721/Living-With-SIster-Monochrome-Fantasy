use lwsmf_render::{parse_rich_text, RichTextCache, SpanKind, TextDraw};

#[test]
fn escapes_split_styled_unicode_gauges_and_line_breaks() {
    let spans = parse_rich_text("始\\c[2]blue\\f[32]太\\E■□★☆\r\nend\\E!", 18.0);
    assert_eq!(spans.len(), 7);
    assert_eq!(spans[0].text, "始");
    assert_eq!(spans[0].color_index, None);
    assert_eq!(spans[1].text, "blue");
    assert_eq!(spans[1].color_index, Some(2));
    assert_eq!(spans[1].font_size, 18.0);
    assert_eq!(spans[2].font_size, 32.0);
    assert_eq!(spans[3].kind, SpanKind::Gauge);
    assert_eq!(spans[3].text, "■□★☆");
    assert!(spans[3].outline);
    assert_eq!(spans[4].kind, SpanKind::Newline);
    assert_eq!(spans[4].text, "\n");
    assert_eq!(spans[5].color_index, Some(2));
    assert_eq!(spans[5].font_size, 32.0);
    assert!(spans[5].outline);
    assert!(!spans[6].outline);
}

#[test]
fn malformed_escapes_are_literal_and_sizes_are_bounded() {
    let spans = parse_rich_text(r"\c[bad]\\E\f[0]a\f[999]b\n\n", 16.0);
    assert_eq!(spans[0].text, r"\c[bad]\E");
    assert_eq!(spans[1].font_size, 1.0);
    assert_eq!(spans[2].font_size, 96.0);
    assert_eq!(spans[3].kind, SpanKind::Newline);
    assert_eq!(spans[4].kind, SpanKind::Newline);
    assert!(parse_rich_text("", 20.0).is_empty());
}

#[test]
fn cache_reuses_the_shaped_buffer_across_paint_changes_not_metric_changes() {
    let mut cache = RichTextCache::new(8);
    let mut draw = TextDraw {
        text: "Hello\\c[1]red\n\\f[28]world".into(),
        ..Default::default()
    };
    let shaped = cache.shape(&draw);
    assert_eq!(shaped.layout_runs().count(), 2);
    assert!(shaped
        .layout_runs()
        .flat_map(|run| run.glyphs)
        .any(|glyph| glyph.font_size == 28.0));
    let first = std::ptr::from_ref(shaped);
    draw.position = [10.0, 12.0];
    draw.z_order = -5;
    draw.overlay = true;
    draw.scissor = Some([0, 0, 100, 100]);
    draw.font_size += 0.01;
    for _ in 0..5 {
        assert_eq!(std::ptr::from_ref(cache.shape(&draw)), first);
    }
    assert_eq!((cache.cache_hits(), cache.cache_misses()), (5, 1));
    draw.font_size += 1.0;
    cache.shape(&draw);
    draw.max_width = 50.0;
    cache.shape(&draw);
    draw.default_color = [10, 20, 30, 40];
    cache.shape(&draw);
    draw.line_height_factor = 1.5;
    cache.shape(&draw);
    cache.set_palette(vec![[0; 4], [64; 4]]);
    let shaped = cache.shape(&draw);
    assert!(shaped
        .layout_runs()
        .flat_map(|run| run.glyphs)
        .any(|glyph| glyph.color_opt == Some(glyphon::Color::rgba(64, 64, 64, 64))));
    assert_eq!((cache.cache_hits(), cache.cache_misses()), (5, 6));
}

#[test]
fn least_recently_used_entry_is_evicted_at_capacity() {
    let mut cache = RichTextCache::new(2);
    for text in ["first", "second", "first", "third", "first", "second"] {
        cache.shape(&TextDraw {
            text: text.into(),
            ..Default::default()
        });
    }
    assert_eq!(cache.cache_hits(), 2);
    assert_eq!(cache.cache_misses(), 4);
}

#[test]
fn empty_and_format_only_runs_do_not_create_visible_glyphs() {
    let mut cache = RichTextCache::new(1);
    for text in ["", r"\f[28]\E\c[2]", "\n\n"] {
        let draw = TextDraw {
            text: text.into(),
            ..Default::default()
        };
        assert!(cache
            .shape(&draw)
            .layout_runs()
            .all(|run| run.glyphs.is_empty()));
    }
}
