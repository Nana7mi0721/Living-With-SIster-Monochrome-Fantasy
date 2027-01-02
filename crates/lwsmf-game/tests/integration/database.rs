use lwsmf_format::database::GameDatabase as Tables;
use lwsmf_game::{database::*, session_host::SessionHost};
use lwsmf_vm::{DbContainer::*, DbDirection, DbOp, DbValue, Host};
use std::{cell::Cell, rc::Rc};

fn database() -> GameDatabase {
    GameDatabase::new(Tables::parse(br#"{"cdata":{"types":[{"fields":[{"index":0,"kind":"num"},{"index":0,"kind":"str"}],"rows":[{"numbers":[7],"strings":["label"]},{"numbers":[0],"strings":[""]}]}]}}"#).unwrap())
}

fn write(row: i32, column: i32, op: u8, value: i32) -> DbOp {
    DbOp {
        container: CData,
        direction: DbDirection::Write,
        op,
        db_type: 0,
        data_id: row,
        item_id: column,
        flags: 0,
        destination: None,
        source: Some(DbValue::Num(value)),
        type_label: None,
        field_label: None,
    }
}

#[test]
fn sentinels_take_priority_and_clear_masks_base_data() {
    let mut db = database();
    assert_eq!(
        db.number(CData, 0, ROW_COUNT_QUERY, FIRST_EMPTY_COLUMN),
        Some(2)
    );
    assert_eq!(db.number(CData, 0, 0, FIRST_EMPTY_COLUMN), Some(1));
    db.execute(&write(ROW_COUNT_SET, 0, 0, 8));
    assert_eq!(db.row_count(CData, 0), 8);
    db.execute(&write(0, ROW_CLEAR_COLUMN, 0, 0));
    assert_eq!(db.first_empty(CData, 0), 0);
    assert_eq!(db.db_text(0, 0, 0, 1), "");
    db.set(CData, 0, 4, 1, DbValue::Str("temp".into()));
    let saved = db.snapshot_overlays();
    db.set_row_count(CData, 0, 2);
    db.set_row_count(CData, 0, 8);
    assert_eq!(db.db_text(0, 0, 4, 1), "0");
    db.restore_overlays(saved);
    assert_eq!(db.db_text(0, 0, 4, 1), "temp");
    db.clear_overlays();
    assert_eq!(db.db_text(0, 0, 0, 1), "label");
    assert_eq!(db.read(CData, 0, 99, 0), None);
    assert_eq!(db.number(CData, 0, EXTENSION_ROW_BASE, 0), Some(0));
}

#[test]
fn database_writes_preserve_types_and_wrapping_arithmetic() {
    let mut db = database();
    assert!(!db.set(CData, 0, 0, 1, DbValue::Num(23)));
    assert!(!db.set(CData, 0, 0, 0, DbValue::Str("wrong".into())));
    assert!(db.set(CData, 0, 0, 0, DbValue::Str(" 12 ".into())));
    for (op, value, expected) in [
        (1, 4, 16),
        (2, 1, 15),
        (3, 2, 30),
        (4, 0, 30),
        (5, 8, 6),
        (6, 10, 10),
        (7, 5, 5),
        (0, i32::MAX, i32::MAX),
        (1, 1, i32::MIN),
        (4, -1, i32::MIN),
    ] {
        assert_eq!(db.execute(&write(0, 0, op, value)), None);
        assert_eq!(db.number(CData, 0, 0, 0), Some(expected));
    }
    assert!(!db.set(CData, 0, 1, MAX_COLUMN_INDEX + 1, DbValue::Num(1)));
    assert!(db.set(
        CData,
        0,
        1,
        1,
        DbValue::Str("😀".repeat(MAX_OVERLAY_TEXT_CHARS / 2 + 1))
    ));
    assert_eq!(
        db.db_text(0, 0, 1, 1).encode_utf16().count(),
        MAX_OVERLAY_TEXT_CHARS
    );
}

#[test]
fn first_empty_obeys_scan_budget() {
    let mut db = database();
    db.set_row_count(CData, 0, i32::MAX);
    for row in 0..300 {
        db.set(CData, 0, row, 0, DbValue::Num(1));
    }
    let charged = Rc::new(Cell::new(0));
    let hook = charged.clone();
    db.step_budget_charge = Some(Rc::new(move |cost| {
        hook.set(cost);
        false
    }));
    assert_eq!(db.first_empty(CData, 0), MAX_ROW_COUNT);
    assert_eq!(charged.get(), 256);
}

#[test]
fn text_queries_distinguish_containers_engine_defaults_and_seeded_cells() {
    let mut host = SessionHost::new(database());
    assert_eq!(host.db_text(0, 18, 97, 0), "32");
    assert_eq!(host.db_text(0, 18, 98, 0), "24");
    assert_eq!(host.db_text(2, 18, 0, 24), "SystemFile/WindowBase.png");
    host.world
        .database
        .set(Sys, 0, 1, 0, DbValue::Str("test.mps".into()));
    assert_eq!(host.db_text(1, 0, 1, 0), "test.mps");
    assert_eq!(host.db_text(0, 0, 1, 0), "0");
    assert_eq!(host.world.database.seed_battle(2, 3), 34);
    assert_eq!(host.db_text(0, 18, 69, 0), "3");
    assert_eq!(host.db_text(0, 19, 1, 0), "防御");
}
