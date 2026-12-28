"""WOLF v3 二进制游标。

格式语义以历史 `rust-oracle` 分支的 wolf-format 参考实现为准；主分支只维护本实现，
不再同步 Rust 代码。字符串规则：t_str 是 u32 小端字节长度（含结尾 NUL）+ 载荷。
"""
from __future__ import annotations

import struct


class WolfEof(Exception):
    """读取越界。带上偏移，方便定位损坏的输入文件。"""


class Reader:
    __slots__ = ("buf", "pos", "warnings", "encoding", "strict_decode", "fallback_encoding")

    def __init__(
        self,
        buf: bytes,
        pos: int = 0,
        encoding: str = "utf-8",
        strict_decode: bool = False,
        fallback_encoding: str | None = None,
    ) -> None:
        self.buf = buf
        self.pos = pos
        self.warnings: list = []
        self.encoding = encoding
        self.strict_decode = strict_decode
        self.fallback_encoding = fallback_encoding

# 位置。
    def remaining(self) -> int:
        return len(self.buf) - self.pos

    def at_end(self) -> bool:
        return self.pos == len(self.buf)

    def take(self, n: int) -> bytes:
        if n < 0 or self.remaining() < n:
            raise WolfEof(f"eof at {self.pos}: want {n}, have {self.remaining()}")
        out = self.buf[self.pos : self.pos + n]
        self.pos += n
        return out

    def skip(self, n: int) -> None:
        if n < 0 or self.remaining() < n:
            raise WolfEof(f"eof at {self.pos}: want {n}, have {self.remaining()}")
        self.pos += n

# 整数（全部小端，无填充）。
    def u8(self) -> int:
        return self.take(1)[0]

    def u16(self) -> int:
        return struct.unpack("<H", self.take(2))[0]

    def u32(self) -> int:
        return struct.unpack("<I", self.take(4))[0]

    def i32(self) -> int:
        return struct.unpack("<i", self.take(4))[0]

    def u64(self) -> int:
        return struct.unpack("<Q", self.take(8))[0]

    def check_count(self, n: int, min_bytes: int, label: str = "count") -> int:
        if n < 0 or (min_bytes > 0 and n > self.remaining() // min_bytes):
            raise WolfEof(
                f"eof at {self.pos}: {label} count {n} exceeds remaining {self.remaining()}"
            )
        return n

    def u32_array(self, n: int) -> list:
        self.check_count(n, 4, "u32_array")
        return list(struct.unpack("<%dI" % n, self.take(4 * n))) if n else []

    def i32_array(self, n: int) -> list:
        self.check_count(n, 4, "i32_array")
        return list(struct.unpack("<%di" % n, self.take(4 * n))) if n else []

    def t_u32_array(self) -> list:
        return self.u32_array(self.u32())

    def t_i32_array(self) -> list:
        n = self.i32()
        return [] if n <= 0 else self.i32_array(n)

# 字符串。
    def t_str_bytes(self) -> bytes:
        n = self.u32()
        if n == 0:
            return b""
        raw = self.take(n)
        return raw[:-1] if raw[-1:] == b"\x00" else raw

    def t_str(self) -> str:
        start_pos = self.pos
        return self.decode(self.t_str_bytes(), start_pos=start_pos)

    def decode(self, raw: bytes, start_pos: int | None = None) -> str:
        pos = self.pos if start_pos is None else start_pos
        try:
            return raw.decode(self.encoding)
        except UnicodeDecodeError:
            if self.fallback_encoding and not self.strict_decode:
                try:
                    decoded = raw.decode(self.fallback_encoding)
                    self.warnings.append({"kind": "utf8_decode", "pos": pos, "bytes": len(raw), "encoding": self.fallback_encoding})
                    return decoded
                except UnicodeDecodeError:
                    pass
            if self.strict_decode:
                raise
            self.warnings.append({"kind": "utf8_decode", "pos": pos, "bytes": len(raw)})
            return raw.decode(self.encoding, "replace")

    def t_str_array(self) -> list:
        n = self.check_count(self.u32(), 4, "t_str_array")
        return [self.t_str() for _ in range(n)]
