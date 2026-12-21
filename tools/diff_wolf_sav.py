#!/usr/bin/env python3
"""Read-only WOLF RPG Editor .sav decryptor and structural diff diagnostic tool."""

from __future__ import annotations

import argparse
import json
import os
import struct
import sys
from pathlib import Path
from typing import Any

CRYPT_START = 0x14
START_BYTE = 0x19
END_BYTE = 0x19


def decrypt_wolf(raw: bytes) -> bytes:
    if len(raw) <= CRYPT_START:
        raise ValueError(f"Save too small: {len(raw)} bytes")
    buf = bytearray(raw)
    seeds = (buf[0], buf[3], buf[9])
    steps = (1, 2, 5)
    for seed, step in zip(seeds, steps):
        state = seed
        at = CRYPT_START
        n = len(buf)
        while at < n:
            state = (state * 214013 + 2531011) & 0xFFFFFFFF
            rnd = (state >> 16) & 0x7FFF
            buf[at] ^= (rnd >> 12) & 0xFF
            at += step
    return bytes(buf)


class Reader:
    def __init__(self, buf: bytes, pos: int = 0, is_utf8: bool = True) -> None:
        self.buf = buf
        self.pos = pos
        self.is_utf8 = is_utf8

    @property
    def remaining(self) -> int:
        return len(self.buf) - self.pos

    def u8(self) -> int:
        v = self.buf[self.pos]
        self.pos += 1
        return v

    def u16(self) -> int:
        v = struct.unpack_from("<H", self.buf, self.pos)[0]
        self.pos += 2
        return v

    def u32(self) -> int:
        v = struct.unpack_from("<I", self.buf, self.pos)[0]
        self.pos += 4
        return v

    def i32(self) -> int:
        v = struct.unpack_from("<i", self.buf, self.pos)[0]
        self.pos += 4
        return v

    def u64(self) -> int:
        v = struct.unpack_from("<Q", self.buf, self.pos)[0]
        self.pos += 8
        return v

    def read_bytes(self, n: int) -> bytes:
        if n < 0 or self.pos + n > len(self.buf):
            raise ValueError(f"read_bytes({n}) out of bounds at 0x{self.pos:X} (rem={self.remaining})")
        out = self.buf[self.pos : self.pos + n]
        self.pos += n
        return out

    def memdata(self, width: int) -> bytes:
        if width == 1:
            n = self.u8()
        elif width == 2:
            n = self.u16()
        elif width == 4:
            n = self.u32()
        else:
            raise ValueError(f"Invalid width {width}")
        return self.read_bytes(n)

    def decode_str(self, raw: bytes) -> tuple[str, str]:
        if not raw:
            return "", "empty"
        body = raw[:-1] if raw[-1] == 0 else raw
        if not body:
            return "", "nul"
        if self.is_utf8:
            try:
                return body.decode("utf-8"), "utf-8"
            except UnicodeDecodeError:
                return body.decode("cp932", errors="replace"), "utf8-invalid/cp932-fallback"
        try:
            return body.decode("cp932"), "cp932"
        except UnicodeDecodeError:
            return body.decode("utf-8", errors="replace"), "cp932-invalid/utf8-fallback"

    def memstr(self, width: int) -> tuple[str, bytes, str]:
        raw = self.memdata(width)
        text, enc = self.decode_str(raw)
        return text, raw, enc


def signed_count(raw_u32: int) -> int:
    val = struct.unpack("<i", struct.pack("<I", raw_u32))[0]
    return val if val > 0 else 0


def read_object(r: Reader) -> dict[str, Any]:
    start = r.pos
    vars1_4 = [r.u32() for _ in range(4)]
    var5 = r.u8()
    var6 = r.u32()
    md1_str, md1_raw, _ = r.memstr(2)
    vars7_10 = [r.u16() for _ in range(4)]
    var11 = r.u8()
    var12 = r.u8()
    sub_counts = []
    for _ in range(2):
        _sp_head = r.read_bytes(6)
        c = r.u32()
        sub_counts.append(c)
        for _ in range(c):
            r.u8()
            n1 = r.u8()
            for _ in range(n1):
                r.u32()
            n2 = r.u8()
            r.read_bytes(n2)
    vars13_18 = [r.u16() for _ in range(6)]
    vars19_21 = [r.u8() for _ in range(3)]
    c1 = r.u32()
    c1_vals = []
    if c1 < 0x80000000:
        c1_vals = [r.u32() for _ in range(c1)]
    var23 = r.u8()
    var24 = r.u8()
    vars25_28 = [r.u32() for _ in range(4)]
    var29 = r.u32()
    vars30_32 = [r.u32() for _ in range(3)]
    raw_str_cnt = r.u16()
    str_cnt = raw_str_cnt if raw_str_cnt < 0x8000 else 0
    obj_strs = [r.memstr(2)[0] for _ in range(str_cnt)]
    tail = [r.u32(), r.u8(), r.u32(), r.u32(), r.u32(), r.u32()]
    return {
        "byte_len": r.pos - start,
        "vars1_4": vars1_4,
        "var5": var5,
        "var6": var6,
        "md1": md1_str,
        "md1_len": len(md1_raw),
        "vars7_10": vars7_10,
        "var11_12": [var11, var12],
        "sub_counts": sub_counts,
        "vars13_18": vars13_18,
        "vars19_21": vars19_21,
        "c1_raw": c1,
        "c1_len": len(c1_vals),
        "var23_24": [var23, var24],
        "vars25_28": vars25_28,
        "var29": var29,
        "vars30_32": vars30_32,
        "str_cnt_raw": raw_str_cnt,
        "obj_strs": obj_strs,
        "tail": tail,
    }


def parse_sav(path: Path) -> dict[str, Any]:
    raw = path.read_bytes()
    dec = decrypt_wolf(raw)
    header = raw[:CRYPT_START]
    stored_cksum = raw[2]
    computed_cksum = sum(dec[CRYPT_START:]) & 0xFF
    is_utf8 = header[6] == 0x55

    r = Reader(dec, CRYPT_START, is_utf8=is_utf8)
    start_b = r.u8()
    title_str, title_raw, title_enc = r.memstr(2)
    file_ver = r.u16()

    # Part1
    p1_start = r.pos
    p1_pre3 = [r.u32(), r.u32(), r.u32()]
    map_w = r.u32()
    map_h = r.u32()
    sentinel = r.u32()
    has_map_snapshot = sentinel != 0xFFFFFFFF
    map_cells = 0
    if has_map_snapshot:
        r.pos -= 4
        map_cells = map_w * map_h * 3
        r.read_bytes(map_cells * 4)
    chip_str, chip_raw, chip_enc = r.memstr(4)
    auto_tiles = [r.memdata(4) for _ in range(31)]
    auto_tiles_nonempty = [i for i, b in enumerate(auto_tiles) if len(b) > 0]
    bitmap_cnt = signed_count(r.u32())
    bitmap_words = [r.u32() for _ in range(bitmap_cnt)]
    obj_cnt = signed_count(r.u32())
    p1_objects = [read_object(r) for _ in range(obj_cnt)]
    p1_tail11 = [r.u32() for _ in range(11)]
    p1_vars3_cnt = signed_count(r.u32())
    p1_vars3 = [r.u32() for _ in range(p1_vars3_cnt)]
    p1_len = r.pos - p1_start

    # Part2
    p2_start = r.pos
    p2_b01 = [r.u8(), r.u8()]
    p2_vars3_21 = [r.u32() for _ in range(19)]
    p2_vars22_24 = [r.u16() for _ in range(3)]
    p2_var25 = r.u32()
    p2_vars26_28 = [r.u16() for _ in range(3)]
    p2_vars29_37 = [r.u32() for _ in range(9)]
    p2_var38 = r.u8()
    p2_var39 = r.u16()
    p2_vars40_41 = [r.u32(), r.u32()]
    p2_vars42_45 = [r.u16() for _ in range(4)]
    p2_vars46_48 = [r.u32() for _ in range(3)]
    p2_var49 = r.u8()
    p2_vars51_53 = [r.u32(), r.u32(), r.u32()]
    # block 100
    p2_b100_head = [r.u32(), r.u32(), r.u8()]
    b100_c1 = signed_count(r.u32())
    b100_mds = [r.memstr(4)[0] for _ in range(b100_c1)]
    b100_c2 = signed_count(r.u32())
    b100_v2 = [r.u32() for _ in range(b100_c2)]
    p2_vars59_63 = [r.u32() for _ in range(5)]
    p2_vars64_69 = [r.u32() for _ in range(6)]
    p2_var70 = r.u16()
    p2_md1_2 = [r.memstr(2)[0], r.memstr(2)[0]]
    p2_var71 = r.u32()
    p2_vars72_74 = [r.u32() for _ in range(3)]
    bgm1_str, bgm1_raw, bgm1_enc = r.memstr(2)
    bgm1_meta = [r.i32(), r.i32(), r.i32()]
    bgm2_str, bgm2_raw, bgm2_enc = r.memstr(2)
    bgm2_meta = [r.i32(), r.i32(), r.i32()]
    p2_b109_md = [r.memstr(2)[0], r.memstr(2)[0], r.u8()]
    p2_var82 = r.u8()
    p2_mds7_9 = [r.memstr(2)[0] for _ in range(3)]
    p2_vars83_87 = [r.u32() for _ in range(5)]
    p2_vars88_89 = [r.u32(), r.u32()]
    p2_vars90_91 = [r.u32(), r.u32()]
    p2_vars92_95 = [r.u32() for _ in range(4)]
    p2_var96_97 = [r.u8(), r.u8()]
    p2_b137_a = [r.u32() for _ in range(4)]
    p2_b137_b = [r.u32() for _ in range(24)]
    p2_b8a = [r.u32() for _ in range(4)]
    p2_md10_str, p2_md10_raw, _ = r.memstr(4)
    p2_mds2_cnt = signed_count(r.u32())
    p2_mds2 = [r.memstr(4)[0] for _ in range(p2_mds2_cnt)]
    trailer = b""
    if file_ver >= 0x008D:
        tlen = 276 if file_ver >= 0x008E else 272
        trailer = r.read_bytes(tlen)
    p2_len = r.pos - p2_start

    # Part3
    p3_start = r.pos
    p3_u0 = r.u32()
    map_ev_groups = signed_count(r.u32())
    map_ev_summary = []
    for g in range(map_ev_groups):
        gc = signed_count(r.u32())
        pers = []
        nonzero_ev = 0
        for _ in range(gc):
            per = r.u8()
            pers.append(per)
            vals = [r.i32() for _ in range(per)]
            if any(v != 0 for v in vals):
                nonzero_ev += 1
        if gc > 0:
            map_ev_summary.append({"group": g, "events": gc, "per_set": sorted(set(pers)), "nonzero": nonzero_ev})
    var_rows = signed_count(r.u32())
    var_row_lens = []
    normal_vars: list[int] = []
    for i in range(var_rows):
        rc = signed_count(r.u32())
        var_row_lens.append(rc)
        vals = [r.i32() for _ in range(rc)]
        if i == 0:
            normal_vars = vals
    str_var_cnt = signed_count(r.u32())
    str_vars_info = []
    str_vars_nonempty = []
    for i in range(str_var_cnt):
        s, raw_s, enc = r.memstr(4)
        str_vars_info.append((len(raw_s), enc))
        if s:
            str_vars_nonempty.append((i, s, raw_s.hex(), enc))
    cself_num_groups = signed_count(r.u32())
    cself_num_lens = set()
    cself_num_nonzero = 0
    for _ in range(cself_num_groups):
        lc = r.u8()
        cself_num_lens.add(lc)
        vals = [r.i32() for _ in range(lc)]
        if any(v != 0 for v in vals):
            cself_num_nonzero += 1
    cself_str_groups = signed_count(r.u32())
    cself_str_lens = set()
    cself_str_nonempty = 0
    for _ in range(cself_str_groups):
        sc = r.u8()
        cself_str_lens.add(sc)
        for _ in range(sc):
            s, _, _ = r.memstr(4)
            if s:
                cself_str_nonempty += 1
    p3_len = r.pos - p3_start

    # Part4
    p4_start = r.pos
    p4_player = read_object(r)
    p4_obj_cnt = signed_count(r.u32())
    p4_objs = [read_object(r) for _ in range(p4_obj_cnt)]
    p4_b23 = [r.u8(), r.u8()]
    p4_v2_cnt = signed_count(r.u32())
    p4_v2 = [r.u32() for _ in range(p4_v2_cnt)]
    p4_v3_cnt = signed_count(r.u32())
    p4_v3 = [r.u64() for _ in range(p4_v3_cnt)]
    p4_len = r.pos - p4_start

    # Part5
    p5_start = r.pos
    p5_raw_cnt = r.u16()
    pics = []
    if (p5_raw_cnt & 0x8000) == 0:
        for _ in range(p5_raw_cnt):
            pic_id = r.u32()
            b1, b2 = r.u8(), r.u8()
            anchor = r.u16()
            is_text = r.u8()
            is_win = r.u8()
            name_str, name_raw, name_enc = r.memstr(2)
            vars7_18 = [r.i32() for _ in range(12)]
            vals1 = [r.i32() for _ in range(6)]
            vars19_36 = [r.u32() for _ in range(18)]
            var37_39 = [r.u8(), r.u8(), r.u8()]
            vals2 = [r.u32() for _ in range(4)]
            vals3 = [r.u32() for _ in range(4)]
            vars40_43 = [r.u32() for _ in range(4)]
            vars44_48 = [r.u32() for _ in range(5)]
            vars49_54 = [r.u32() for _ in range(6)]
            vars55_60 = [r.u32() for _ in range(6)]
            vars61_63 = [r.u32() for _ in range(3)]
            vars64_84 = [r.u32() for _ in range(21)]
            vars85_89 = [r.u32() for _ in range(5)]
            sub_cnt = signed_count(r.u32())
            for _ in range(sub_cnt):
                slen = signed_count(r.u32())
                for _ in range(slen):
                    r.u32()
            vars91_97 = [r.u32() for _ in range(7)]
            pics.append({
                "id": pic_id,
                "b1_b2": [b1, b2],
                "anchor": anchor,
                "is_text": is_text,
                "is_win": is_win,
                "name": name_str,
                "name_raw_len": len(name_raw),
                "name_enc": name_enc,
                "vars7_18": vars7_18,
                "vals1": vals1,
                "var37_39": var37_39,
                "sub_cnt": sub_cnt,
                "vars19_36_nz": [(idx, v) for idx, v in enumerate(vars19_36) if v != 0],
                "vals2_nz": [(idx, v) for idx, v in enumerate(vals2) if v != 0],
                "vals3_nz": [(idx, v) for idx, v in enumerate(vals3) if v != 0],
                "vars40_43_nz": [(idx, v) for idx, v in enumerate(vars40_43) if v != 0],
                "vars44_48_nz": [(idx, v) for idx, v in enumerate(vars44_48) if v != 0],
                "vars49_54_nz": [(idx, v) for idx, v in enumerate(vars49_54) if v != 0],
                "vars55_60_nz": [(idx, v) for idx, v in enumerate(vars55_60) if v != 0],
                "vars61_63_nz": [(idx, v) for idx, v in enumerate(vars61_63) if v != 0],
                "vars64_84_nz": [(idx, v) for idx, v in enumerate(vars64_84) if v != 0],
                "vars85_89_nz": [(idx, v) for idx, v in enumerate(vars85_89) if v != 0],
                "vars91_97_nz": [(idx, v) for idx, v in enumerate(vars91_97) if v != 0],
            })
    p5_len = r.pos - p5_start

    # VarDb
    vdb_start = r.pos
    vdb_tag = r.u8()
    type_cnt = r.u32()
    tables = []
    for t in range(type_cnt):
        unk = r.i32()
        unk2 = None
        if unk <= -1:
            if unk <= -2:
                unk2 = r.i32()
            fc = r.u32()
        else:
            fc = unk
        cfg = [r.u32() for _ in range(fc)]
        rc = r.u32()
        num_nz = 0
        str_ne = 0
        sample_strs = []
        for row in range(rc):
            for k, c in enumerate(cfg):
                if c < 2000:
                    v = r.i32()
                    if v != 0:
                        num_nz += 1
            for k, c in enumerate(cfg):
                if c >= 2000:
                    s, raw_s, enc = r.memstr(4)
                    if s:
                        str_ne += 1
                        if len(sample_strs) < 2:
                            sample_strs.append((row, k, s, enc))
        tables.append({
            "type": t,
            "unk": unk,
            "unk2": unk2,
            "field_count": fc,
            "row_count": rc,
            "cfg": cfg,
            "num_nonzero": num_nz,
            "str_nonempty": str_ne,
            "sample_strs": sample_strs,
        })
    vdb_len = r.pos - vdb_start

    # Part7
    p7_start = r.pos
    p7_gate = r.u8()
    p7_items = []
    if p7_gate == 1:
        p7_cnt = signed_count(r.u32())
        for _ in range(p7_cnt):
            tag = r.u8()
            val = r.u8() if tag < 0xFA else r.u32()
            p7_items.append((tag, val))
    end_b = r.u8()
    trailing = r.remaining

    return {
        "file_bytes": len(raw),
        "header": {
            "hex": header.hex(),
            "seeds": [header[0], header[3], header[9]],
            "utf8_flag_byte6": f"0x{header[6]:02X}",
            "is_utf8": is_utf8,
            "stored_checksum": f"0x{stored_cksum:02X}",
            "computed_checksum": f"0x{computed_cksum:02X}",
            "checksum_ok": stored_cksum == computed_cksum,
            "other_nonzero": [(i, f"0x{b:02X}") for i, b in enumerate(header) if i not in (0, 2, 3, 6, 9) and b != 0],
            "start_byte": f"0x{start_b:02X}",
            "title": title_str,
            "title_raw_hex": title_raw.hex(),
            "title_enc": title_enc,
            "file_version": f"0x{file_ver:04X}",
            "file_version_int": file_ver,
        },
        "part1": {
            "byte_len": p1_len,
            "pre3": p1_pre3,
            "map_w": map_w,
            "map_h": map_h,
            "sentinel": f"0x{sentinel:08X}",
            "has_map_snapshot": has_map_snapshot,
            "map_cells": map_cells,
            "chip_image": chip_str,
            "chip_raw_len": len(chip_raw),
            "auto_tiles_nonempty": auto_tiles_nonempty,
            "bitmap_count": bitmap_cnt,
            "bitmap_nonzero_count": sum(1 for w in bitmap_words if w != 0),
            "bitmap_sample_nz": [(i, f"0x{w:08X}") for i, w in enumerate(bitmap_words) if w != 0][:10],
            "objects_count": obj_cnt,
            "objects_sample": p1_objects[:3],
            "tail11": p1_tail11,
            "vars3_count": p1_vars3_cnt,
            "vars3_sample": p1_vars3[:10],
        },
        "part2": {
            "byte_len": p2_len,
            "b01": p2_b01,
            "vars3_21": p2_vars3_21,
            "vars22_24": p2_vars22_24,
            "var25": p2_var25,
            "vars26_28": p2_vars26_28,
            "vars29_37": p2_vars29_37,
            "var38": p2_var38,
            "var39": p2_var39,
            "vars40_41": p2_vars40_41,
            "vars42_45": p2_vars42_45,
            "vars46_48": p2_vars46_48,
            "var49": p2_var49,
            "vars51_53": p2_vars51_53,
            "b100_head": p2_b100_head,
            "b100_c1": b100_c1,
            "b100_mds": b100_mds,
            "b100_c2": b100_c2,
            "b100_v2": b100_v2,
            "vars59_63": p2_vars59_63,
            "vars64_69": p2_vars64_69,
            "var70": p2_var70,
            "md1_2": p2_md1_2,
            "var71": p2_var71,
            "vars72_74": p2_vars72_74,
            "bgm1": {"path": bgm1_str, "raw_len": len(bgm1_raw), "enc": bgm1_enc, "meta": bgm1_meta},
            "bgm2": {"path": bgm2_str, "raw_len": len(bgm2_raw), "enc": bgm2_enc, "meta": bgm2_meta},
            "b109_md": p2_b109_md,
            "var82": p2_var82,
            "mds7_9": p2_mds7_9,
            "vars83_87": p2_vars83_87,
            "vars88_89": p2_vars88_89,
            "vars90_91": p2_vars90_91,
            "vars92_95": p2_vars92_95,
            "var96_97": p2_var96_97,
            "b137_a": p2_b137_a,
            "b137_b": p2_b137_b,
            "b8a": p2_b8a,
            "md10": p2_md10_str,
            "mds2_cnt": p2_mds2_cnt,
            "mds2": p2_mds2,
            "trailer_len": len(trailer),
            "trailer_summary": summarize_bytes(trailer),
        },
        "part3": {
            "byte_len": p3_len,
            "u0": p3_u0,
            "map_event_groups": map_ev_groups,
            "map_event_summary": map_ev_summary,
            "var_rows": var_rows,
            "var_row_lens": var_row_lens,
            "normal_vars_nonzero": sum(1 for v in normal_vars if v != 0),
            "str_var_count": str_var_cnt,
            "str_var_empty_raw_lens": sorted(set(l for l, e in str_vars_info if e in ("empty", "nul"))),
            "str_vars_nonempty": str_vars_nonempty[:15],
            "cself_num_groups": cself_num_groups,
            "cself_num_lens": sorted(cself_num_lens),
            "cself_num_nonzero_groups": cself_num_nonzero,
            "cself_str_groups": cself_str_groups,
            "cself_str_lens": sorted(cself_str_lens),
            "cself_str_nonempty": cself_str_nonempty,
        },
        "part4": {
            "byte_len": p4_len,
            "player": p4_player,
            "objects_count": p4_obj_cnt,
            "b23": p4_b23,
            "v2_count": p4_v2_cnt,
            "v2_sample": p4_v2[:10],
            "v3_count": p4_v3_cnt,
            "v3_sample": p4_v3[:10],
        },
        "part5": {
            "byte_len": p5_len,
            "raw_count": p5_raw_cnt,
            "pictures_count": len(pics),
            "pictures_sample": pics[:5],
        },
        "vardb": {
            "byte_len": vdb_len,
            "tag": f"0x{vdb_tag:02X}",
            "type_count": type_cnt,
            "tables": tables,
        },
        "part7": {
            "gate": p7_gate,
            "items_count": len(p7_items),
            "items_sample": p7_items[:10],
            "end_byte": f"0x{end_b:02X}",
            "trailing_bytes": trailing,
        },
    }


def summarize_bytes(b: bytes) -> dict[str, Any]:
    if not b:
        return {"len": 0}
    runs: list[tuple[int, int, str]] = []
    i = 0
    while i < len(b):
        j = i + 1
        while j < len(b) and b[j] == b[i]:
            j += 1
        if j - i >= 4 or len(runs) < 12:
            runs.append((i, j - i, f"0x{b[i]:02X}"))
        i = j
    return {
        "len": len(b),
        "head16": b[:16].hex(),
        "tail16": b[-16:].hex(),
        "runs_preview": runs[:15],
    }


def print_diff(label_a: str, a: dict[str, Any], label_b: str, b: dict[str, Any]) -> None:
    print(f"================ DIFF: {label_a} vs {label_b} ================")
    print(f"Size: {a['file_bytes']} B vs {b['file_bytes']} B (delta {b['file_bytes'] - a['file_bytes']:+d} B)")

    for section in ("header", "part1", "part2", "part3", "part4", "part5", "part7"):
        sa, sb = a[section], b[section]
        diffs = []
        for k in sa.keys():
            if sa[k] != sb.get(k):
                diffs.append((k, sa[k], sb.get(k)))
        print(f"\n--- [{section}] ({len(diffs)} differing fields) ---")
        for k, va, vb in diffs:
            print(f"  {k}:")
            print(f"    A ({label_a}): {va}")
            print(f"    B ({label_b}): {vb}")

    va, vb = a["vardb"], b["vardb"]
    print(f"\n--- [vardb] ---")
    print(f"  tag: {va['tag']} vs {vb['tag']}, byte_len: {va['byte_len']} vs {vb['byte_len']}, type_count: {va['type_count']} vs {vb['type_count']}")
    max_t = max(va["type_count"], vb["type_count"])
    for t in range(max_t):
        ta = va["tables"][t] if t < len(va["tables"]) else None
        tb = vb["tables"][t] if t < len(vb["tables"]) else None
        if ta is None or tb is None:
            print(f"  table[{t:2d}]: A={'MISSING' if ta is None else (ta['field_count'], ta['row_count'])} | B={'MISSING' if tb is None else (tb['field_count'], tb['row_count'])}")
        else:
            same_schema = (ta["unk"] == tb["unk"] and ta["unk2"] == tb["unk2"]
                           and ta["field_count"] == tb["field_count"]
                           and ta["row_count"] == tb["row_count"]
                           and ta["cfg"] == tb["cfg"])
            if not same_schema or ta["num_nonzero"] != tb["num_nonzero"] or ta["str_nonempty"] != tb["str_nonempty"]:
                print(
                    f"  table[{t:2d}]: "
                    f"A(unk={ta['unk']}/{ta['unk2']}, fc={ta['field_count']}, rc={ta['row_count']}, nz={ta['num_nonzero']}, str={ta['str_nonempty']}, cfg={ta['cfg'][:6]}) | "
                    f"B(unk={tb['unk']}/{tb['unk2']}, fc={tb['field_count']}, rc={tb['row_count']}, nz={tb['num_nonzero']}, str={tb['str_nonempty']}, cfg={tb['cfg'][:6]})"
                )


def main() -> int:
    parser = argparse.ArgumentParser(description="Inspect or diff decrypted WOLF RPG .sav binary layouts.")
    parser.add_argument("file_a", type=Path, help="Primary .sav file (e.g., real retail .sav)")
    parser.add_argument("file_b", type=Path, nargs="?", help="Optional second .sav file to diff against")
    parser.add_argument("--json", action="store_true", help="Emit full JSON structure for file_a")
    args = parser.parse_args()

    parsed_a = parse_sav(args.file_a)
    if args.file_b is None:
        if args.json:
            print(json.dumps(parsed_a, ensure_ascii=False, indent=2))
        else:
            print(json.dumps({k: v for k, v in parsed_a.items() if k != "vardb"}, ensure_ascii=False, indent=2))
            vdb = parsed_a["vardb"]
            print(f"\n[vardb] tag={vdb['tag']} byte_len={vdb['byte_len']} type_count={vdb['type_count']}")
            for t in vdb["tables"]:
                print(f"  t={t['type']:2d}: unk={t['unk']}/{t['unk2']} fc={t['field_count']:2d} rc={t['row_count']:4d} nz={t['num_nonzero']:4d} str={t['str_nonempty']:3d} cfg={t['cfg']}")
        return 0

    parsed_b = parse_sav(args.file_b)
    print_diff(args.file_a.name, parsed_a, args.file_b.name, parsed_b)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
