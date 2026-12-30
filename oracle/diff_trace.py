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
    invalid_input: bool = False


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
            if "steps" in obj:
                raise ValueError(f"JSONL header must not contain steps at line {lineno}")
            header = obj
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


def validate_document(data: dict, schema: str) -> None:
    if not isinstance(data, dict) or data.get("schema") != schema:
        raise ValueError(f"Invalid schema: expected {schema}")
    if type(data.get("schema_version")) is not int or data["schema_version"] != 1:
        raise ValueError("Expected schema_version 1")
    route = schema == "wolf.route"
    if route:
        if not isinstance(data.get("route"), str) or not data["route"].strip():
            raise ValueError("Expected a non-empty route name")
        if type(data.get("frames")) is not int or data["frames"] <= 0:
            raise ValueError("Expected a positive frames count")
    else:
        if type(data.get("event_id")) is not int or type(data.get("seed")) is not int:
            raise ValueError("Expected integer event_id and seed")
        if not isinstance(data.get("event_name"), str):
            raise ValueError("Expected a string event_name")

    steps = data.get("steps")
    if not isinstance(steps, list) or not steps:
        raise ValueError("Expected a non-empty steps array")
    if type(data.get("total_steps")) is not int or data["total_steps"] != len(steps):
        raise ValueError(f"total_steps must equal the number of steps ({len(steps)})")

    for index, step in enumerate(steps, 1):
        if not isinstance(step, dict):
            raise ValueError(f"Step {index} must be an object")
        if type(step.get("step")) is not int or step["step"] != index:
            raise ValueError(f"Expected step number {index}")
        for key in ("frame", "event_id", "pc", "op"):
            if type(step.get(key)) is not int:
                raise ValueError(f"Step {index} must have an integer {key}")
        if (route or "map_id" in step) and type(step.get("map_id")) is not int:
            raise ValueError(f"Step {index} must have an integer map_id")
        numbers = step.get("vars")
        if not isinstance(numbers, dict) or any(type(v) is not int for v in numbers.values()):
            raise ValueError(f"Step {index} vars must map addresses to integers")
        strings = step.get("str_vars", {})
        if not isinstance(strings, dict) or any(not isinstance(v, str) for v in strings.values()):
            raise ValueError(f"Step {index} str_vars must map addresses to strings")
        effects = step.get("effects")
        if not isinstance(effects, list):
            raise ValueError(f"Step {index} effects must be an array")
        for effect in effects:
            if not isinstance(effect, dict) or not isinstance(effect.get("kind"), str) or not effect["kind"]:
                raise ValueError(f"Step {index} effects must be objects with a kind")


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


def diff_traces(base_data: Dict[str, Any], target_data: Dict[str, Any]) -> TraceDiffResult:
    """Compare two trace dictionaries field by field under the trace record contract."""
    try:
        validate_document(base_data, "wolf.trace")
        validate_document(target_data, "wolf.trace")
    except ValueError as exc:
        return TraceDiffResult(False, 0, 0, 0, header_diff=str(exc), invalid_input=True)

    if base_data["event_id"] != target_data["event_id"]:
        return TraceDiffResult(
            ok=False,
            total_expected=0,
            total_actual=0,
            matched_steps=0,
            header_diff=f"Event ID mismatch: base={base_data.get('event_id')}, target={target_data.get('event_id')}",
        )

    base_steps = base_data["steps"]
    target_steps = target_data["steps"]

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
            if bv != tv:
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

        b_vars = b_step["vars"]
        t_vars = t_step["vars"]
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
        b_strs = b_step.get("str_vars", {})
        t_strs = t_step.get("str_vars", {})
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
        b_eff = b_step["effects"]
        t_eff = t_step["effects"]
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
    if res.invalid_input:
        print(f"Error: invalid trace: {res.header_diff}", file=sys.stderr)
        return 2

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
