"""Decode 0x12346F68 ZoneNpcSpawnNotify frames from a pcapng capture.

Prints the raw protobuf fields of every NPC spawn so the real citizen values can be
compared with what the server sends. No values are invented: this only reads frames.
"""
from __future__ import annotations

import struct
import sys
from pathlib import Path

PORT = 11000
LEN_XOR = 0xB06C4A01
SPAWN_OPCODE = 0x12346F68


def read_payloads(pcapng: Path):
    data = pcapng.read_bytes()
    pos = 0
    while pos + 12 <= len(data):
        block_type, block_len = struct.unpack_from("<II", data, pos)
        if block_len < 12 or pos + block_len > len(data):
            break
        if block_type == 6:
            cap_len = struct.unpack_from("<I", data, pos + 20)[0]
            frame = data[pos + 28 : pos + 28 + cap_len]
            tcp = _tcp_payload(frame)
            if tcp is not None:
                yield tcp
        pos += block_len


def _tcp_payload(frame: bytes):
    if len(frame) < 34 or frame[12:14] != b"\x08\x00":
        return None
    ihl = (frame[14] & 0x0F) * 4
    if frame[23] != 6:
        return None
    src_port, dst_port = struct.unpack_from(">HH", frame, 14 + ihl)
    if PORT not in (src_port, dst_port):
        return None
    tcp_off = (frame[14 + ihl + 12] >> 4) * 4
    start = 14 + ihl + tcp_off
    return frame[start:] if start < len(frame) else None


def read_varint(buf: bytes, pos: int):
    shift = 0
    value = 0
    while pos < len(buf):
        byte = buf[pos]
        pos += 1
        value |= (byte & 0x7F) << shift
        if not byte & 0x80:
            return value, pos
        shift += 7
    raise ValueError("truncated varint")


def decode_fields(buf: bytes):
    fields = {}
    pos = 0
    while pos < len(buf):
        key, pos = read_varint(buf, pos)
        field_no, wire = key >> 3, key & 7
        if wire == 0:
            value, pos = read_varint(buf, pos)
        elif wire == 2:
            length, pos = read_varint(buf, pos)
            value = buf[pos : pos + length]
            pos += length
        elif wire == 5:
            value = struct.unpack_from("<f", buf, pos)[0]
            pos += 4
        elif wire == 1:
            value = struct.unpack_from("<d", buf, pos)[0]
            pos += 8
        else:
            break
        fields.setdefault(field_no, []).append(value)
    return fields


def main() -> int:
    capture = Path(sys.argv[1])
    only_template = int(sys.argv[2]) if len(sys.argv) > 2 else None
    rows = []
    for payload in read_payloads(capture):
        pos = 0
        while pos + 8 <= len(payload):
            declared = struct.unpack_from("<I", payload, pos)[0] ^ LEN_XOR
            if declared <= 0 or pos + 4 + declared > len(payload):
                break
            body = payload[pos + 4 : pos + 4 + declared]
            opcode = struct.unpack_from("<I", body, 0)[0]
            message = body[4:]
            pos += 4 + declared
            if opcode != SPAWN_OPCODE:
                continue
            fields = decode_fields(message)
            template = fields.get(4, [0])[0]
            rows.append((fields, template))

    print(f"npc spawn frames: {len(rows)}")
    if not rows:
        return 0

    unknown = [t for _, t in rows]
    print(f"templates: {len(set(unknown))} distinct")

    seen = set()
    for fields, template in rows:
        if only_template is not None and template != only_template:
            continue
        key = (template, tuple(sorted((k, str(v)) for k, v in fields.items() if k not in (1, 2, 3))))
        if key in seen:
            continue
        seen.add(key)
        summary = {k: (v[0] if len(v) == 1 else v) for k, v in fields.items() if k not in (1, 2, 3, 12)}
        print(f"  template={template} fields={summary}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
