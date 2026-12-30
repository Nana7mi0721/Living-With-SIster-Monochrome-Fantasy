"""导出 save_import.json（读原版 8 个零售存档）。"""
from __future__ import annotations

import json
import os
import sys

from .. import schema
from ..reader import Reader as BaseReader, WolfEof

MIN_SAVE_BYTES = 0x15

NOT_RECOVERABLE = [
    "event_instances",
    "pc",
    "call_stack",
    "wait",
    "audio_phase",
]


def decrypt(data: bytes) -> bytes:
    if len(data) < MIN_SAVE_BYTES:
        raise ValueError(f"save file too short: {len(data)} < {MIN_SAVE_BYTES}")
    buf = bytearray(data)
    seeds = [buf[0], buf[3], buf[9]]
    for pass_idx, step in enumerate([1, 2, 5]):
        state = seeds[pass_idx]
        at = 0x14
        while at < len(buf):
            state = (state * 214013 + 2531011) & 0xFFFFFFFF
            rand = (state >> 16) & 0x7FFF
            buf[at] ^= (rand >> 12) & 0xFF
            at += step
    return bytes(buf)


class Reader(BaseReader):
    def mem_data(self, size: int) -> bytes:
        n = self.u8() if size == 1 else (self.u16() if size == 2 else self.u32())
        return self.take(n)

    def mem_data_str(self, size: int) -> str:
        raw = self.mem_data(size)
        try:
            return raw.removesuffix(b"\x00").decode(self.encoding)
        except UnicodeDecodeError as exc:
            offset = self.pos - len(raw) + exc.start
            raise ValueError(f"invalid {self.encoding} save string at 0x{offset:X}: {exc.reason}") from exc


def _check_count(r: Reader, count: int, min_bytes: int, label: str) -> None:
    r.check_count(count, min_bytes, label)


def skip_object(r: Reader):
    r.u32(); r.u32(); r.u32(); r.u32(); r.u8(); r.u32()
    r.mem_data(2)
    for _ in range(4): r.u16()
    r.u8(); r.u8()
    for _ in range(2):
        for _ in range(6): r.u8()
        c = r.u32()
        _check_count(r, c, 3, "route")
        for _ in range(c):
            r.u8()
            n1 = r.u8(); r.skip(n1 * 4)
            n2 = r.u8(); r.skip(n2)
    for _ in range(6): r.u16()
    for _ in range(3): r.u8()
    c = r.u32()
    if c < 0x80000000:
        _check_count(r, c, 4, "object vars")
        for _ in range(c): r.u32()
    r.u8(); r.u8()
    for _ in range(4): r.u32()
    r.u32()
    for _ in range(3): r.u32()
    raw = r.u16()
    c = raw if raw < 0x8000 else 0
    _check_count(r, c, 2, "object strings")
    for _ in range(c): r.mem_data(2)
    r.u32(); r.u8(); r.u32(); r.u32()
    r.u32(); r.u32()


def import_save_file(path: str, slot_index: int) -> dict:
    with open(path, "rb") as f:
        raw = f.read()
    if len(raw) < MIN_SAVE_BYTES:
        raise ValueError(f"save file too short: {len(raw)} < {MIN_SAVE_BYTES}")
    dec = decrypt(raw)

    stored_chk = raw[2]
    computed_chk = sum(dec[0x14:]) & 0xFF
    checksum_ok = (stored_chk == computed_chk)
    if not checksum_ok:
        print(
            f"warning: checksum mismatch in {os.path.basename(path)} (slot {slot_index}): "
            f"stored=0x{stored_chk:02X} computed=0x{computed_chk:02X}",
            file=sys.stderr,
        )

    r = Reader(dec, 0x15, encoding="utf-8" if raw[6] == 0x55 else "cp932")
    _save_name = r.mem_data_str(2)
    file_version = r.u16()

    # Part1
    r.u32(); r.u32(); r.u32()
    mw, mh = r.u32(), r.u32()
    sent = r.u32()
    if sent != 0xFFFFFFFF:
        r.pos -= 4
        cells = mw * mh * 3
        if cells > r.remaining() // 4:
            raise WolfEof(f"eof at {r.pos}: map cells {cells} exceed remaining {r.remaining()}")
        for _ in range(cells): r.u32()
    chip_image = r.mem_data_str(4)
    for _ in range(31): r.mem_data(4)
    vars2_c = r.u32()
    _check_count(r, vars2_c, 4, "vars2")
    switches = {}
    for i in range(vars2_c):
        val = r.u32()
        if val != 0:
            switches[str(i)] = True

    obj_c = r.u32()
    _check_count(r, obj_c, 4, "objects")
    for _ in range(obj_c): skip_object(r)
    for _ in range(11): r.u32()
    vars3_c = r.u32()
    _check_count(r, vars3_c, 4, "vars3")
    for _ in range(vars3_c): r.u32()

    # Part2
    r.u8(); r.u8()
    vars3_21 = [r.u32() for _ in range(19)]
    play_time_seconds = vars3_21[0]
    play_time_frames = min(play_time_seconds * 60, 0xFFFFFFFF)
    sys3 = vars3_21[9]
    sys4 = vars3_21[10]

    for _ in range(3): r.u16()
    r.u32()
    for _ in range(3): r.u16()
    for _ in range(9): r.u32()
    r.u8(); r.u16()
    r.u32(); r.u32()
    for _ in range(4): r.u16()
    for _ in range(3): r.u32()
    r.u8(); r.u32(); r.u32(); r.u32()

    r.u32(); r.u32(); r.u8()
    c = r.u32(); _check_count(r, c, 4, "part2 list")
    for _ in range(c):
        r.mem_data(4)
    c = r.u32(); _check_count(r, c, 4, "part2 u32s")
    r.skip(c * 4)
    for _ in range(5): r.u32()
    for _ in range(6): r.u32()
    r.u16()
    r.mem_data(2); r.mem_data(2)
    r.u32()
    for _ in range(3): r.u32()
    r.mem_data(2); r.skip(12)
    r.mem_data(2); r.skip(12)
    r.mem_data(2); r.mem_data(2); r.u8()
    r.u8()
    for _ in range(3): r.mem_data(2)
    for _ in range(5): r.u32()
    r.u32(); r.u32()
    r.u32(); r.u32()
    for _ in range(4): r.u32()
    r.u8(); r.u8()
    for _ in range(4): r.u32()
    for _ in range(24): r.u32()
    for _ in range(4): r.u32()
    r.mem_data(4)
    c = r.u32()
    _check_count(r, c, 4, "part2 strings")
    for _ in range(c):
        r.mem_data(4)

    # SavePart2.h version trailer: 0x8D appends 272 B, 0x8E appends 276 B
    # (aligned with C# LegacySaveImporter; never Part1 bitmap length).
    part2_trailer = b""
    if file_version >= 0x008E:
        part2_trailer = r.take(276)
    elif file_version >= 0x008D:
        part2_trailer = r.take(272)

    # Part3
    r.u32()
    v2 = r.u32()
    _check_count(r, v2, 4, "part3 v2")
    for _ in range(v2):
        gc = r.u32()
        _check_count(r, gc, 1, "part3 gc")
        for _ in range(gc):
            per = r.u8(); r.skip(per * 4)
    v3 = r.u32()
    _check_count(r, v3, 4, "part3 v3")
    normal_vars = {}
    for row_idx in range(v3):
        rc = r.u32()
        _check_count(r, rc, 4, "part3 rc")
        words = [r.i32() for _ in range(rc)]
        if row_idx == 0:
            normal_vars = {str(j): words[j] for j in range(len(words))}
    v4 = r.u32()
    _check_count(r, v4, 4, "part3 v4")
    for _ in range(v4):
        r.mem_data(4)
    v5 = r.u32()
    _check_count(r, v5, 1, "part3 v5")
    for _ in range(v5):
        lc = r.u8(); r.skip(lc * 4)
    v6 = r.u32()
    _check_count(r, v6, 1, "part3 v6")
    for _ in range(v6):
        sc = r.u8()
        for _ in range(sc):
            r.mem_data(4)

    # Part4
    skip_object(r)
    p4_c = r.u32()
    _check_count(r, p4_c, 4, "part4 objects")
    for _ in range(p4_c):
        skip_object(r)
    r.u8(); r.u8()
    p4_v2 = r.u32()
    _check_count(r, p4_v2, 4, "part4 v2")
    r.skip(p4_v2 * 4)
    p4_v3 = r.u32()
    _check_count(r, p4_v3, 8, "part4 v3")
    r.skip(p4_v3 * 8)

    # Part5
    p5_v1 = r.u16()
    pics = []
    if (p5_v1 & 0x8000) == 0:
        _check_count(r, p5_v1, 16, "part5 pics")
        for _ in range(p5_v1):
            pic_id = r.u32()
            r.u8(); r.u8(); r.u16()
            is_text = r.u8()
            is_win = r.u8()
            pic_name = r.mem_data_str(2)
            for _ in range(12): r.u32()
            for _ in range(6): r.u32()
            for _ in range(18): r.u32()
            r.u8(); r.u8(); r.u8()
            for _ in range(4): r.u32()
            for _ in range(4): r.u32()
            for _ in range(4): r.u32()
            for _ in range(5): r.u32()
            for _ in range(6): r.u32()
            for _ in range(6): r.u32()
            for _ in range(3): r.u32()
            for _ in range(21): r.u32()
            for _ in range(5): r.u32()
            sub_count = r.u32()
            _check_count(r, sub_count, 4, "part5 sub")
            for _ in range(sub_count):
                slen = r.u32()
                _check_count(r, slen, 4, "part5 slen")
                r.skip(slen * 4)
            for _ in range(7): r.u32()
            pics.append({
                "id": pic_id if pic_id < 0x80000000 else pic_id - 0x100000000,
                "is_text": is_text == 1,
                "is_window": is_win == 1,
                "name": pic_name,
            })

    # VarDB
    r.u8()
    t_count = r.u32()
    _check_count(r, t_count, 8, "VarDB tables")
    db_overrides = []
    for t in range(t_count):
        unk = r.i32()
        dis = 0; fc = 0; cnt = unk
        if unk <= -1:
            if unk <= -2: dis = r.i32()
            fc = r.u32()
            cnt = fc
        if cnt > r.remaining() // 4:
            raise WolfEof(f"eof at {r.pos}: VarDB field count {cnt} exceeds remaining {r.remaining()}")
        cfg = [r.u32() for _ in range(cnt)] if cnt > 0 else []
        row_count = r.u32()
        if not cfg:
            if row_count > 1:
                raise ValueError(f"VarDB table {t}: empty cfg cannot instantiate {row_count} rows")
            if row_count == 1:
                db_overrides.append(t)
            continue
        num_cols = sum(1 for def_val in cfg if def_val < 2000)
        str_cols = sum(1 for def_val in cfg if def_val >= 2000)
        min_row_bytes = num_cols * 4 + str_cols * 4
        if min_row_bytes > 0 and row_count > r.remaining() // min_row_bytes:
            raise ValueError(f"VarDB table {t}: row_count={row_count} exceeds remaining {r.remaining()}")
        if row_count > 0:
            db_overrides.append(t)
        for _ in range(row_count):
            for def_val in cfg:
                if def_val < 2000: r.i32()
            for def_val in cfg:
                if def_val >= 2000: r.mem_data(4)

    # Part7
    p7_v1 = r.u8()
    if p7_v1 == 1:
        c = r.u32()
        _check_count(r, c, 2, "part7")
        for _ in range(c):
            tag = r.u8()
            if tag < 0xFA: r.u8()
            else: r.u32()

    end_byte = r.u8()
    if end_byte != 0x19:
        raise ValueError(f"Bad end byte 0x{end_byte:02X}")
    if not r.at_end():
        raise ValueError(f"Unexpected trailing bytes after 0x19 terminator: {r.remaining()}")

    secs = play_time_seconds
    s = secs % 60
    m = (secs // 60) % 60
    h = secs // 3600

    return {
        "index": slot_index,
        "file": os.path.basename(path),
        "bytes": len(raw),
        "checksum_ok": checksum_ok,
        "recovered": {
            "variables": normal_vars,
            "switches": switches,
            "pictures": pics,
            "play_time": {
                "frames": play_time_frames,
                "seconds": secs,
                "formatted": f"{h:02d}:{m:02d}:{s:02d}",
            },
            "map": {
                "width": mw,
                "height": mh,
                "chip_image": chip_image,
                "objects_count": obj_c,
            },
            "choice_anchor": [sys3, sys4],
            "database_overrides": db_overrides,
        },
        "not_recoverable": NOT_RECOVERABLE,
    }


DEFAULT_SAVE_DIR = os.path.join("work", "retail_backup", "Save")


def resolve_save_dir(args) -> str:
    explicit = getattr(args, "save_dir", None)
    if explicit:
        return explicit
    root = getattr(args, "root", None)
    if root:
        under_root = os.path.join(root, "work", "retail_backup", "Save")
        if os.path.isdir(under_root):
            return under_root
        norm_root = os.path.normpath(root)
        if os.path.basename(norm_root).lower() == "all":
            work_dir = os.path.dirname(norm_root)
            if os.path.basename(work_dir).lower() == "work":
                repo_dir = os.path.dirname(work_dir)
                return os.path.join(repo_dir, "work", "retail_backup", "Save") if repo_dir else DEFAULT_SAVE_DIR
    return DEFAULT_SAVE_DIR


def run(args) -> int:
    save_dir = resolve_save_dir(args)
    if not os.path.isdir(save_dir):
        print(f"error: save directory not found: {save_dir}", file=sys.stderr)
        return 2
    slots = []
    for slot in range(1, 9):
        p = os.path.join(save_dir, f"SaveData{slot:02d}.sav")
        if os.path.isfile(p):
            slots.append(import_save_file(p, slot))

    report = schema.envelope(schema.SCHEMA_SAVE_IMPORT)
    report["slots"] = slots
    os.makedirs(args.reports, exist_ok=True)
    report_path = os.path.join(args.reports, "save_import.json")
    info = schema.write_artifact(report, report_path, "save_import.json")
    print(json.dumps({"written": info, "slots": len(slots)}, ensure_ascii=False))
    if not slots or any(not s.get("checksum_ok", False) for s in slots):
        return 1
    return 0
