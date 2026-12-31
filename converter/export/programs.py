"""导出 programs.json 和可按事件、地图随机访问的 programs.lwsbin。"""
from __future__ import annotations

import os
import struct
import tempfile

from .. import schema
from ..parse import commonevent, mps

MAP_SUFFIX = ".mps"
_HEADER = struct.Struct("<8s5I4Q")
_COMMON_INDEX = struct.Struct("<iQI4iI")
_MAP_INDEX = struct.Struct("<iQI")
_ROUTE_FIELDS = ("animation_frequency", "behavior_options", "move_frequency",
                 "move_route_mode", "move_speed", "route_options")


def _i32(value: int) -> int:
    return (value + 0x80000000) % 0x100000000 - 0x80000000


def _condition(event: dict) -> tuple[int, int, int, int]:
    fields = event.get("run_condition_op_var_val") or []
    if len(fields) < 4:
        return 0, 0, 0, 0
    trigger, operator, variable, value = fields[:4]
    return _i32(trigger), _i32(variable), _i32(operator), _i32(value)


class _Payload:
    """All variable-width fields use unsigned LEB128 over raw 32-bit words."""

    def __init__(self) -> None:
        self.ids: dict[str, int] = {}
        self.data = bytearray()

    def intern(self, value: str) -> int:
        return self.ids.setdefault(value, len(self.ids))

    def word(self, value: int) -> None:
        if not -0x80000000 <= value <= 0xffffffff:
            raise ValueError("program word outside 32-bit range")
        value &= 0xffffffff
        while value >= 128:
            self.data.append((value & 127) | 128)
            value >>= 7
        self.data.append(value)

    def words(self, values: list) -> None:
        self.word(len(values))
        for value in values:
            self.word(value)

    def strings(self, values: list) -> None:
        self.word(len(values))
        for value in values:
            self.word(self.intern(value or ""))

    def arguments(self, args: dict | None) -> None:
        self.word(int(args is not None))
        if args is None:
            return
        self.word(args.get("num", 0))
        self.word(args.get("str", 0))
        self.strings(args.get("names", []))
        self.words(args.get("defaults", []))
        self.words(args.get("special_spec", []))
        for key, write in (("string_pages", self.strings), ("value_pages", self.words)):
            pages = args.get(key, [])
            self.word(len(pages))
            for page in pages:
                write(page)

    def route(self, route: dict) -> None:
        for key in _ROUTE_FIELDS:
            self.word(route.get(key, 0))
        commands = route.get("commands", [])
        self.word(len(commands))
        for command in commands:
            self.word(command.get("kind", 0))
            self.words(command.get("u32_args", []))
            self.words(command.get("u8_args", []))

    def program(self, event: dict, self_base: int) -> None:
        self.word(event.get("return_value_id", schema.NO_RETURN_VALUE))
        self.word(event.get("self_base", self_base))
        slots = event.get("slots", [])
        self.word(len(slots))
        for slot in slots:
            self.word(slot["op"])
            self.word(slot.get("branch_depth", 0))
            params = slot.get("params", [])
            route = slot.get("move_route")
            self.word((len(params) << 1) | int(route is not None))
            for param in params:
                self.word(param)
            self.strings(slot.get("strings", []))
            if route is not None:
                self.route(route)

    def map(self, entry: dict) -> None:
        self.word(self.intern(entry.get("name") or ""))
        for key in ("width", "height", "tileset_id"):
            self.word(entry.get(key, 0))
        events = entry.get("events", [])
        self.word(len(events))
        for event in events:
            self.word(event["id"])
            title = event.get("title")
            self.word(self.intern(title or ""))
            self.word(self.intern(title if title is not None else event.get("event_name") or ""))
            for field in _condition(event):
                self.word(field)
            self.word(event.get("page_count", 1))
            self.word(event.get("page", 0))
            self.word(event.get("x", 0))
            self.word(event.get("y", 0))
            self.word(self.intern(event.get("graphic") or ""))
            self.word(event.get("trigger", 0))
            self.word(event.get("direction", 2))
            for key in ("features", "collision_width", "collision_height"):
                self.word(event.get(key, 0))
            self.word(event.get("stats", {}).get("real_instructions", 0))
            conditions = event.get("trigger_conditions", [])[:4]
            self.word(len(conditions))
            for condition in conditions:
                self.word(int(condition.get("enabled") is True))
                for key in ("operator_code", "variable", "value"):
                    self.word(condition.get(key, 0))
            self.program(event, schema.MAP_SELF_BASE)


def encode_lwsbin(doc: dict) -> bytes:
    """Index offsets are absolute. Map ordinal i owns string ID i for file lookup."""
    return b"".join(_encode_lwsbin_parts(doc))


def _encode_lwsbin_parts(doc: dict) -> tuple[bytes, bytearray, bytearray, bytearray]:
    """Build lwsbin segments without materializing a second contiguous buffer."""
    payload = _Payload()
    maps = sorted(doc.get("maps", []), key=lambda m: m["id"])
    events = sorted(doc.get("common_events", []), key=lambda e: e["id"])
    for entries in (events, maps):
        if len({entry["id"] for entry in entries}) != len(entries):
            raise ValueError("duplicate program index id")
    for i, entry in enumerate(maps):
        if payload.intern(entry.get("file") or "") != i:
            raise ValueError("duplicate map filename")

    common_index = []
    for event in events:
        start = len(payload.data)
        title_id = payload.intern(event.get("title") or "")
        payload.arguments(event.get("args"))
        payload.program(event, schema.COMMON_SELF_BASE)
        common_index.append((event["id"], start, len(payload.data) - start, *_condition(event), title_id))
    map_index = []
    for entry in maps:
        start = len(payload.data)
        payload.map(entry)
        map_index.append((entry["id"], start, len(payload.data) - start))

    pool = bytearray()
    for value in payload.ids:
        raw = value.encode("utf-8")
        pool.extend(struct.pack("<I", len(raw)))
        pool.extend(raw)
    common_at = _HEADER.size + len(pool)
    maps_at = common_at + len(common_index) * _COMMON_INDEX.size
    data_at = maps_at + len(map_index) * _MAP_INDEX.size
    header = _HEADER.pack(b"LWSBIN01", 1, 0, len(payload.ids), len(events), len(maps),
                          _HEADER.size, common_at, maps_at, data_at)
    index = bytearray()
    for layout, rows in ((_COMMON_INDEX, common_index), (_MAP_INDEX, map_index)):
        for pid, start, *fields in rows:
            index.extend(layout.pack(pid, data_at + start, *fields))
    return header, pool, index, payload.data


def write_lwsbin(doc: dict, path: str) -> None:
    parts = _encode_lwsbin_parts(doc)
    directory = os.path.dirname(os.path.abspath(path))
    fd, name = tempfile.mkstemp(dir=directory)
    try:
        with os.fdopen(fd, "wb") as out:
            for part in parts:
                out.write(part)
            out.flush()
            os.fsync(out.fileno())
        os.replace(name, path)
    finally:
        if os.path.exists(name):
            os.unlink(name)


def _map_id(name: str, index: int) -> int:
    stem = os.path.splitext(name)[0]
    digits = "".join(ch for ch in stem if ch.isdigit())
    return int(digits) if digits else 1000 + index


def _merge_unknown_opcodes(totals: dict[int, int], source: dict | None) -> None:
    if not source:
        return
    for op, count in source.items():
        key = int(op)
        totals[key] = totals.get(key, 0) + count


def build(root: str) -> tuple:
    warnings = []
    ce = commonevent.load(os.path.join(root, "BasicData", "CommonEvent.dat"))
    warnings += [{"where": "CommonEvent.dat", **w} for w in ce.get("warnings", [])]
    unknown_opcodes: dict[int, int] = {}
    _merge_unknown_opcodes(unknown_opcodes, ce.get("unknown_opcodes"))

    maps = []
    seen_map_ids: dict[int, str] = {}
    map_dir = os.path.join(root, "MapData")
    names = sorted(n for n in os.listdir(map_dir) if n.lower().endswith(MAP_SUFFIX))
    for i, name in enumerate(names):
        mid = _map_id(name, i)
        if mid in seen_map_ids:
            raise ValueError(f"duplicate map id {mid} for {seen_map_ids[mid]!r} and {name!r}")
        seen_map_ids[mid] = name
        m = mps.load_map(os.path.join(map_dir, name), mid)
        warnings += [{"where": name, **w} for w in m.get("warnings", [])]
        _merge_unknown_opcodes(unknown_opcodes, m.get("unknown_opcodes"))
        maps.append({
            "id": m["id"], "name": m["name"], "file": m["file"],
            "width": m["width"], "height": m["height"],
            "tileset_id": m["tileset_id"], "event_count": m.get("event_count"),
            "page_count": m.get("page_count"), "events": m["events"],
        })

    ce_progs = ce["events"]
    map_progs = [ev for m in maps for ev in m["events"]]
    ce_stats = schema.count_slots(ce_progs)
    map_stats = schema.count_slots(map_progs)
    ops = schema.opcode_histogram(ce_progs + map_progs)

    doc = schema.envelope(schema.SCHEMA_PROGRAMS)
    doc.update({
        "common_events": ce_progs,
        "maps": maps,
        "totals": {
            "common_events": ce_stats["events"], "map_events": map_stats["events"],
            "maps": len(maps), "slots": ce_stats["slots"] + map_stats["slots"],
            "blank_slots": ce_stats["blank_slots"] + map_stats["blank_slots"],
            "real_instructions": ce_stats["real_instructions"] + map_stats["real_instructions"],
            "distinct_opcodes": len(ops),
        },
        "opcode_histogram": {str(k): ops[k] for k in sorted(ops)},
        "unknown_opcodes": {str(k): unknown_opcodes[k] for k in sorted(unknown_opcodes)},
    })
    return doc, warnings


def run(args) -> int:
    doc, warnings = build(args.root)
    info = schema.write_artifact(doc, os.path.join(args.out, args.programs_name), args.programs_name)
    if args.programs_name.lower().endswith(".json"):
        write_lwsbin(doc, os.path.join(args.out, args.programs_name[:-5] + ".lwsbin"))
    os.makedirs(args.reports, exist_ok=True)
    if warnings:
        schema.write_artifact({"schema": "wolf.warnings", "schema_version": 1,
                               "items": warnings},
                              os.path.join(args.reports, "conversion_warnings.json"),
                              "conversion_warnings.json")
    import json
    print(json.dumps({"written": info, "totals": doc["totals"],
                      "warnings": len(warnings)}, ensure_ascii=False))
    return 0
