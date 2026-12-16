"""Build tools/data/noticeboard_products.json from a captured S2C 0x1234677B Noticeboard payload.

The Solisium Noticeboard / Special Shop catalog is server-authored (absent from FModel exports), so this
table is decoded from a raw port 11000 payload exported with:

    dotnet run --project tests/LibertyCore.World.Tests -- --export-op 0x1234677B captures/chatnoticeboard.pcapng <outDir>

Field numbers mirror ZoneNoticeboardProduct in schemas/world.proto (verified captures/chatnoticeboard.pcapng [2370]).
"""
from __future__ import annotations

import argparse
from pathlib import Path
from typing import Any

from table_utils import resolve_repo_root, write_json_table

DEFAULT_INPUT = Path("captures") / "noticeboard_1234677B_chatnoticeboard_2370.bin"


def _varint(buf: bytes, i: int) -> tuple[int, int]:
    result = shift = 0
    while True:
        b = buf[i]
        i += 1
        result |= (b & 0x7F) << shift
        shift += 7
        if b < 0x80:
            return result, i


def _fields(buf: bytes) -> list[tuple[int, int | bytes]]:
    """Decode one protobuf message level into (field_number, value) pairs (varint or length-delimited only)."""
    out: list[tuple[int, int | bytes]] = []
    i = 0
    while i < len(buf):
        tag, i = _varint(buf, i)
        field, wire = tag >> 3, tag & 7
        if wire == 0:
            val, i = _varint(buf, i)
            out.append((field, val))
        elif wire == 2:
            n, i = _varint(buf, i)
            out.append((field, buf[i:i + n]))
            i += n
        elif wire == 1:
            i += 8
        elif wire == 5:
            i += 4
        else:
            raise ValueError(f"unsupported wire type {wire} for field {field}")
    return out


def _first(fields: list[tuple[int, int | bytes]], num: int, default: Any = 0) -> Any:
    return next((v for f, v in fields if f == num), default)


def _timestamp(raw: Any) -> int:
    return int(_first(_fields(raw), 1)) if isinstance(raw, bytes) else 0


def decode_product(raw: bytes) -> dict[str, Any]:
    f = _fields(raw)
    record: dict[str, Any] = {
        "product_id": int(_first(f, 1)),
        "items": [
            {"item_id": int(_first(sub, 1)), "count": int(_first(sub, 2))}
            for sub in (_fields(v) for n, v in f if n == 4 and isinstance(v, bytes))
        ],
        "time_8_unix": _timestamp(_first(f, 8, None)),
        "time_9_unix": _timestamp(_first(f, 9, None)),
        "time_10_unix": _timestamp(_first(f, 10, None)),
        "prices": [
            {
                "kind": int(_first(sub, 1)),
                "value": int(_first(sub, 2)),
                "flag": int(_first(sub, 3)),
                "currency_guid": int(_first(sub, 4)),
            }
            for sub in (_fields(v) for n, v in f if n == 11 and isinstance(v, bytes))
        ],
        "limit": None,
        "cost": None,
        "stock": None,
    }

    limit_raw = _first(f, 12, None)
    if isinstance(limit_raw, bytes):
        lf = _fields(limit_raw)
        record["limit"] = {"kind": int(_first(lf, 1)), "value": int(_first(lf, 2))}

    cost_raw = _first(f, 13, None)
    if isinstance(cost_raw, bytes):
        cf = _fields(cost_raw)
        record["cost"] = {"currency_guid": int(_first(cf, 1)), "amount": int(_first(cf, 2))}

    stock_raw = _first(f, 14, None)
    if isinstance(stock_raw, bytes):
        sf = _fields(stock_raw)
        counter = _fields(_first(sf, 3, b""))
        stock: dict[str, Any] = {
            "kind": int(_first(sf, 1)),
            "counter_flag": int(_first(counter, 1)),
            "remaining": int(_first(counter, 2)),
            "maximum": int(_first(counter, 3)),
            "reset": None,
        }
        reset_raw = _first(sf, 4, None)
        if isinstance(reset_raw, bytes):
            rf = _fields(reset_raw)
            stock["reset"] = {
                "reset_type": int(_first(rf, 1)),
                "next_reset_unix": _timestamp(_first(rf, 4, None)),
            }
        record["stock"] = stock

    return record


def build_noticeboard(repo_root: Path, input_path: Path | None = None) -> int:
    src = input_path or (repo_root / DEFAULT_INPUT)
    out_path = repo_root / "tools" / "data" / "noticeboard_products.json"
    if not src.exists():
        # Keep the previously committed table when the raw capture export is unavailable.
        return 0

    top = _fields(src.read_bytes())
    products = [decode_product(v) for n, v in top if n == 2 and isinstance(v, bytes)]
    return write_json_table(
        out_path,
        "noticeboard_products",
        products,  # retail wire order preserved (the client lists products in payload order)
        extra_meta={
            "source": src.relative_to(repo_root).as_posix() if src.is_relative_to(repo_root) else src.name,
            "filter_tag": str(_first(top, 5, b"None").decode("utf-8")),
        },
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Build tools/data/noticeboard_products.json from a raw 0x1234677B payload")
    parser.add_argument("--repo-root", type=Path, default=resolve_repo_root())
    parser.add_argument("--input", type=Path, default=None)
    args = parser.parse_args()
    count = build_noticeboard(args.repo_root, args.input)
    print(f"noticeboard_products.json: {count} products")


if __name__ == "__main__":
    main()
