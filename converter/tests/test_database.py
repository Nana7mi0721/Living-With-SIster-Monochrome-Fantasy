"""Database row layout and allocation limits."""
from __future__ import annotations

import struct
import tempfile
import unittest
from pathlib import Path

from converter.parse import database


def _table(fields, row_count, payload=b""):
    return (
        database.DB_TYPE_SEPARATOR
        + struct.pack("<II", 0, len(fields))
        + struct.pack(f"<{len(fields)}I", *fields)
        + struct.pack("<I", row_count)
        + payload
    )


def _parse(*tables):
    data = (
        database.DB_MAGIC + b"\x55" + database.DB_MAGIC_TYPE + bytes([database.DB_VERSION])
        + struct.pack("<I", len(tables)) + b"".join(tables) + bytes([database.DB_FOOTER])
    )
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "SysDatabase.dat"
        path.write_bytes(data)
        parsed, _ = database.parse_database_file(path)
    return parsed["types"]


class TestDatabaseRows(unittest.TestCase):
    def test_zero_field_tables_accept_retail_row_counts(self):
        counts = [800, 200, 95]
        tables = _parse(*(_table([], count) for count in counts))
        self.assertEqual([t["row_count"] for t in tables], counts)
        self.assertEqual(sum(t["row_count"] for t in tables), 1_095)

    def test_zero_field_and_numeric_tables_share_total_row_limit(self):
        full = [_table([], 4_096)] * 48
        numeric = _table([1000], 1, struct.pack("<i", 7))
        tables = _parse(*full, _table([], 3_391), numeric)
        self.assertEqual(sum(t["row_count"] for t in tables), 200_000)
        with self.assertRaisesRegex(ValueError, "total rows"):
            _parse(*full, _table([], 3_392), numeric)

    def test_per_table_row_limits_precede_allocation(self):
        for fields, limit in (([], 4_096), ([0], 65_536)):
            with self.subTest(fields=fields):
                with self.assertRaisesRegex(ValueError, f"per-type limit {limit}"):
                    _parse(_table(fields, limit + 1))

    def test_absent_columns_preserve_numeric_and_string_alignment(self):
        payload = (
            struct.pack("<iiiI", -7, 42, 9, 2) + b"a\x00"
            + struct.pack("<iiiI", 8, -3, 5, 2) + b"b\x00"
        )
        table, = _parse(_table([0, 2000, 1001, 999], 2, payload))
        self.assertEqual([f["kind"] for f in table["fields"]], ["absent", "str", "num", "absent"])
        self.assertEqual(table["rows"], [
            {"numbers": [-7, 42, 9], "strings": ["a"]},
            {"numbers": [8, -3, 5], "strings": ["b"]},
        ])

    def test_absent_only_table_requires_four_bytes_per_row(self):
        with self.assertRaisesRegex(ValueError, "row_count.*exceeds remaining"):
            _parse(_table([0], 65_536))
        with self.assertRaisesRegex(ValueError, "row_count.*exceeds remaining"):
            _parse(_table([999, 1000], 1, struct.pack("<i", 3)))

    def test_absent_columns_count_towards_total_cells_before_payload_read(self):
        first = _table([0], 1, struct.pack("<i", 1))
        with self.assertRaisesRegex(ValueError, "total cells"):
            _parse(first, _table([0] * 80, 50_000))
