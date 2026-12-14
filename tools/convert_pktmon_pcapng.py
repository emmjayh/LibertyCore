"""Convert a pktmon pcapng file into standard Ethernet-II pcapng frames.

pktmon writes each packet with a 10-byte prefix and an 802.3/SNAP header, so the
LibertyCore reader cannot find the IP header. This script rewrites every packet as
dest-MAC + src-MAC + 0x0800 + IPv4 payload, keeping the original timestamps.
"""
from __future__ import annotations

import struct
import sys
from pathlib import Path

SNAP = b"\xaa\xaa\x03\x00\x00\x00\x08\x00"
PREFIX_LEN = 10


def convert(src: Path, dst: Path) -> tuple[int, int]:
    data = src.read_bytes()
    out = bytearray()
    kept = 0
    total = 0

    # Section Header Block
    shb_body = struct.pack("<IHHq", 0x1A2B3C4D, 1, 0, -1)
    out += _block(0x0A0D0D0A, shb_body)
    # Interface Description Block: Ethernet, snaplen 65535
    out += _block(0x00000001, struct.pack("<HHI", 1, 0, 65535))

    pos = 0
    while pos + 12 <= len(data):
        block_type, block_len = struct.unpack_from("<II", data, pos)
        if block_len < 12 or pos + block_len > len(data):
            break
        if block_type == 0x00000006:  # Enhanced Packet Block
            ts_high, ts_low = struct.unpack_from("<II", data, pos + 12)
            cap_len = struct.unpack_from("<I", data, pos + 20)[0]
            frame = data[pos + 28 : pos + 28 + cap_len]
            total += 1
            converted = _to_ethernet(frame)
            if converted is not None:
                kept += 1
                ts = (ts_high << 32) | ts_low
                body = struct.pack("<IIIII", 0, ts >> 32, ts & 0xFFFFFFFF, len(converted), len(converted))
                body += converted
                body += b"\x00" * ((4 - len(converted) % 4) % 4)
                out += _block(0x00000006, body)
        pos += block_len

    dst.write_bytes(bytes(out))
    return total, kept


def _to_ethernet(frame: bytes) -> bytes | None:
    if len(frame) < PREFIX_LEN + 14:
        return None
    snap_at = frame.find(SNAP, PREFIX_LEN)
    if snap_at >= PREFIX_LEN + 14:
        dest = frame[snap_at - 14 : snap_at - 8]
        src = frame[snap_at - 8 : snap_at - 2]
        ip = frame[snap_at + len(SNAP) :]
    elif frame[PREFIX_LEN + 12 : PREFIX_LEN + 14] == b"\x08\x00":
        dest = frame[PREFIX_LEN : PREFIX_LEN + 6]
        src = frame[PREFIX_LEN + 6 : PREFIX_LEN + 12]
        ip = frame[PREFIX_LEN + 14 :]
    else:
        return None
    if not ip or (ip[0] >> 4) != 4:
        return None
    return dest + src + b"\x08\x00" + ip


def _block(block_type: int, body: bytes) -> bytes:
    total = 12 + len(body)
    return struct.pack("<II", block_type, total) + body + struct.pack("<I", total)


if __name__ == "__main__":
    source = Path(sys.argv[1])
    target = Path(sys.argv[2])
    total_packets, kept_packets = convert(source, target)
    print(f"packets={total_packets} written={kept_packets} -> {target}")
