"""导出 programs.json（CE + 地图事件）。"""
from __future__ import annotations

import os

from .. import schema
from ..parse import commonevent, mps

MAP_SUFFIX = ".mps"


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
    ops = {}
    for p in ce_progs + map_progs:
        for s in p.get("slots") or []:
            if s.get("op"):
                ops[s["op"]] = ops.get(s["op"], 0) + 1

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
