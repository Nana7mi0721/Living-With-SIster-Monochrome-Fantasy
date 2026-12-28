"""Oracle Trace Diff tool.

Compares two execution traces against the trace record contract asserted in
converter/tests/test_oracle_trace.py.
Validates step alignment, variables, and side effects.
Exits 0 on identical match, 1 on divergence, 2 on malformed or unreadable input.
"""

from __future__ import annotations

import argparse
import gzip
import json
import os
import sys
import tempfile
import zlib
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any, Dict, List, Optional


@dataclass
class Divergence:
    step: int
    field: str
    expected: Any
    actual: Any
    context_expected: List[Dict[str, Any]] = field(default_factory=list)
    context_actual: List[Dict[str, Any]] = field(default_factory=list)


@dataclass
class TraceDiffResult:
    ok: bool
    total_expected: int
    total_actual: int
    matched_steps: int
    divergence: Optional[Divergence] = None
    header_diff: Optional[str] = None


def _parse_jsonl_lines(handle: Any, path: Path) -> Dict[str, Any]:
    header: Optional[Dict[str, Any]] = None
    steps: List[Dict[str, Any]] = []
    for lineno, raw_line in enumerate(handle, 1):
        stripped = raw_line.strip()
        if not stripped:
            continue
        try:
            obj = json.loads(stripped)
        except (json.JSONDecodeError, UnicodeDecodeError) as exc:
            raise ValueError(f"Invalid JSON in {path} at line {lineno}: {exc}") from exc
        if header is None:
            if not isinstance(obj, dict):
                raise ValueError(f"Expected JSON object header in {path} at line {lineno}")
            header = dict(obj)
        else:
            if not isinstance(obj, dict):
                raise ValueError(f"Expected JSON object step in {path} at line {lineno}")
            steps.append(obj)
    if header is None:
        raise ValueError(f"Empty JSONL trace file: {path}")
    header["steps"] = steps
    return header


def load_trace(path: Path) -> Dict[str, Any]:
    """Load a trace object from .json, .json.gz / .gz, or .jsonl."""
    trace_path = Path(path)
    suffixes = [s.lower() for s in trace_path.suffixes]
    is_gzip = bool(suffixes) and suffixes[-1] == ".gz"
    is_jsonl = (
        (len(suffixes) >= 2 and suffixes[-2:] == [".jsonl", ".gz"])
        or (bool(suffixes) and suffixes[-1] == ".jsonl")
    )

    try:
        if is_gzip:
            with gzip.open(trace_path, "rt", encoding="utf-8") as handle:
                if is_jsonl:
                    return _parse_jsonl_lines(handle, trace_path)
                data = json.load(handle)
        else:
            with open(trace_path, "r", encoding="utf-8") as handle:
                if is_jsonl:
                    return _parse_jsonl_lines(handle, trace_path)
                data = json.load(handle)
    except (json.JSONDecodeError, UnicodeDecodeError) as exc:
        raise ValueError(f"Invalid JSON in {trace_path}: {exc}") from exc
    except (gzip.BadGzipFile, EOFError, zlib.error) as exc:
        raise ValueError(f"Invalid gzip stream in {trace_path}: {exc}") from exc

    if not isinstance(data, dict):
        raise ValueError(f"Trace root in {trace_path} must be a JSON object")
    return data


def build_summary_payload(res: TraceDiffResult) -> Dict[str, Any]:
    """Build a deterministic summary dictionary with no paths or timestamps."""
    return {
        "ok": res.ok,
        "total_expected": res.total_expected,
        "total_actual": res.total_actual,
        "matched_steps": res.matched_steps,
        "header_diff": res.header_diff,
        "divergence": asdict(res.divergence) if res.divergence else None,
    }


def write_summary_json(path: Path, res: TraceDiffResult) -> None:
    """Atomically write a canonical deterministic JSON summary (UTF-8 LF)."""
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    payload = (
        json.dumps(
            build_summary_payload(res),
            sort_keys=True,
            indent=2,
            ensure_ascii=False,
        )
        + "\n"
    )
    raw_bytes = payload.encode("utf-8")

    tmp_path: Optional[Path] = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="wb",
            dir=target.parent,
            prefix=f".{target.name}.",
            suffix=".tmp",
            delete=False,
        ) as tmp_file:
            tmp_path = Path(tmp_file.name)
            tmp_file.write(raw_bytes)
            tmp_file.flush()
            os.fsync(tmp_file.fileno())
        os.replace(tmp_path, target)
    except BaseException:
        if tmp_path is not None and tmp_path.exists():
            try:
                tmp_path.unlink()
            except OSError:
                pass
        raise


def normalize_effects(effects: List[Dict[str, Any]]) -> List[Dict[str, Any]]:
    """Keep the full effect payload: a missing key and an empty string are distinct.

    This must stay aligned with oracle/diff_route.py so the single-event and route
    oracles enforce the same effect contract.
    """
    return [dict(eff) for eff in effects]


def diff_traces(base_data: Dict[str, Any], target_data: Dict[str, Any]) -> TraceDiffResult:
    """Compare two trace dictionaries field by field under the trace record contract."""
    # 1. Header validations
    if base_data.get("schema") != "wolf.trace" or target_data.get("schema") != "wolf.trace":
        return TraceDiffResult(
            ok=False,
            total_expected=0,
            total_actual=0,
            matched_steps=0,
            header_diff=f"Invalid schema: base={base_data.get('schema')}, target={target_data.get('schema')}",
        )

    if base_data.get("schema_version") != target_data.get("schema_version"):
        return TraceDiffResult(
            ok=False,
            total_expected=0,
            total_actual=0,
            matched_steps=0,
            header_diff=f"Schema version mismatch: base={base_data.get('schema_version')}, target={target_data.get('schema_version')}",
        )

    if base_data.get("event_id") != target_data.get("event_id"):
        return TraceDiffResult(
            ok=False,
            total_expected=0,
            total_actual=0,
            matched_steps=0,
            header_diff=f"Event ID mismatch: base={base_data.get('event_id')}, target={target_data.get('event_id')}",
        )

    base_steps: List[Dict[str, Any]] = base_data.get("steps", [])
    target_steps: List[Dict[str, Any]] = target_data.get("steps", [])

    total_expected = len(base_steps)
    total_actual = len(target_steps)
    matched_steps = 0

    max_steps = max(total_expected, total_actual)
    for i in range(max_steps):
        if i >= total_expected:
            div = Divergence(
                step=i + 1,
                field="length",
                expected="<end of steps>",
                actual=f"extra step pc={target_steps[i].get('pc')} op={target_steps[i].get('op')}",
            )
            return TraceDiffResult(
                ok=False,
                total_expected=total_expected,
                total_actual=total_actual,
                matched_steps=matched_steps,
                divergence=div,
            )

        if i >= total_actual:
            div = Divergence(
                step=i + 1,
                field="length",
                expected=f"step pc={base_steps[i].get('pc')} op={base_steps[i].get('op')}",
                actual="<truncated / end of steps>",
            )
            return TraceDiffResult(
                ok=False,
                total_expected=total_expected,
                total_actual=total_actual,
                matched_steps=matched_steps,
                divergence=div,
            )

        b_step = base_steps[i]
        t_step = target_steps[i]

        # Check step identity
        for key in ["frame", "map_id", "event_id", "pc", "op"]:
            bv = b_step.get(key)
            tv = t_step.get(key)
            if type(bv) is not type(tv) and (isinstance(bv, bool) or isinstance(tv, bool)):
                mismatch = True
            else:
                mismatch = bv != tv
            if mismatch:
                ctx_start = max(0, i - 5)
                ctx_end = min(total_expected, i + 6)
                div = Divergence(
                    step=i + 1,
                    field=key,
                    expected=bv,
                    actual=tv,
                    context_expected=base_steps[ctx_start:ctx_end],
                    context_actual=target_steps[max(0, i - 5) : min(total_actual, i + 6)],
                )
                return TraceDiffResult(
                    ok=False,
                    total_expected=total_expected,
                    total_actual=total_actual,
                    matched_steps=matched_steps,
                    divergence=div,
                )

        # Check vars (string addr -> int32 value) without conflating bool and int.
        def _norm_vars(raw_vars: dict) -> dict:
            out = {}
            for k, v in raw_vars.items():
                if isinstance(v, bool):
                    out[str(k)] = ("bool", v)
                elif isinstance(v, int):
                    out[str(k)] = v
                else:
                    try:
                        out[str(k)] = int(v)
                    except (TypeError, ValueError):
                        out[str(k)] = v
            return out

        b_vars = _norm_vars(b_step.get("vars", {}))
        t_vars = _norm_vars(t_step.get("vars", {}))
        if b_vars != t_vars:
            ctx_start = max(0, i - 5)
            ctx_end = min(total_expected, i + 6)
            div = Divergence(
                step=i + 1,
                field="vars",
                expected=b_vars,
                actual=t_vars,
                context_expected=base_steps[ctx_start:ctx_end],
                context_actual=target_steps[max(0, i - 5) : min(total_actual, i + 6)],
            )
            return TraceDiffResult(
                ok=False,
                total_expected=total_expected,
                total_actual=total_actual,
                matched_steps=matched_steps,
                divergence=div,
            )

        # Check string vars (address -> string value)
        b_strs = {str(k): str(v) for k, v in b_step.get("str_vars", {}).items()}
        t_strs = {str(k): str(v) for k, v in t_step.get("str_vars", {}).items()}
        if b_strs != t_strs:
            ctx_start = max(0, i - 5)
            ctx_end = min(total_expected, i + 6)
            div = Divergence(
                step=i + 1,
                field="str_vars",
                expected=b_strs,
                actual=t_strs,
                context_expected=base_steps[ctx_start:ctx_end],
                context_actual=target_steps[max(0, i - 5) : min(total_actual, i + 6)],
            )
            return TraceDiffResult(
                ok=False,
                total_expected=total_expected,
                total_actual=total_actual,
                matched_steps=matched_steps,
                divergence=div,
            )

        # Check effects
        b_eff = normalize_effects(b_step.get("effects", []))
        t_eff = normalize_effects(t_step.get("effects", []))
        if b_eff != t_eff:
            ctx_start = max(0, i - 5)
            ctx_end = min(total_expected, i + 6)
            div = Divergence(
                step=i + 1,
                field="effects",
                expected=b_eff,
                actual=t_eff,
                context_expected=base_steps[ctx_start:ctx_end],
                context_actual=target_steps[max(0, i - 5) : min(total_actual, i + 6)],
            )
            return TraceDiffResult(
                ok=False,
                total_expected=total_expected,
                total_actual=total_actual,
                matched_steps=matched_steps,
                divergence=div,
            )

        matched_steps += 1

    return TraceDiffResult(
        ok=True,
        total_expected=total_expected,
        total_actual=total_actual,
        matched_steps=matched_steps,
    )


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Diff two Wolf trace files field by field")
    parser.add_argument("base", type=Path, help="Base/Reference trace file (.json, .json.gz, .gz, .jsonl)")
    parser.add_argument("target", type=Path, help="Target trace file (.json, .json.gz, .gz, .jsonl)")
    parser.add_argument("--report", type=Path, default=None, help="Path to write JSON diff report")
    parser.add_argument(
        "--summary-json",
        type=Path,
        default=None,
        help="Path to atomically write canonical deterministic JSON summary",
    )
    args = parser.parse_args(argv)

    if not args.base.exists():
        print(f"Error: base file not found: {args.base}", file=sys.stderr)
        return 2
    if not args.target.exists():
        print(f"Error: target file not found: {args.target}", file=sys.stderr)
        return 2

    try:
        base_data = load_trace(args.base)
    except (OSError, ValueError) as exc:
        print(f"Error: failed to load base trace {args.base}: {exc}", file=sys.stderr)
        return 2

    try:
        target_data = load_trace(args.target)
    except (OSError, ValueError) as exc:
        print(f"Error: failed to load target trace {args.target}: {exc}", file=sys.stderr)
        return 2

    res = diff_traces(base_data, target_data)

    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        report_data = {
            "ok": res.ok,
            "base": str(args.base),
            "target": str(args.target),
            "total_expected": res.total_expected,
            "total_actual": res.total_actual,
            "matched_steps": res.matched_steps,
            "header_diff": res.header_diff,
            "divergence": asdict(res.divergence) if res.divergence else None,
        }
        import os
        import tempfile
        fd, tmp_name = tempfile.mkstemp(prefix=f".{args.report.name}.", suffix=".tmp", dir=str(args.report.parent))
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as f:
                json.dump(report_data, f, indent=2, ensure_ascii=False)
            os.replace(tmp_name, args.report)
        except Exception:
            if os.path.exists(tmp_name):
                os.unlink(tmp_name)
            raise

    if args.summary_json:
        write_summary_json(args.summary_json, res)

    if res.ok:
        print(f"TRACE_DIFF_OK: {res.matched_steps}/{res.total_expected} steps matched 100% (event_id={base_data.get('event_id')})")
        return 0
    else:
        print("TRACE_DIFF_FAIL: Trace divergence detected!", file=sys.stderr)
        if res.header_diff:
            print(f"  Header mismatch: {res.header_diff}", file=sys.stderr)
        if res.divergence:
            d = res.divergence
            print(f"  Divergence at Step #{d.step} on field '{d.field}':", file=sys.stderr)
            print(f"    Expected: {d.expected}", file=sys.stderr)
            print(f"    Actual:   {d.actual}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
