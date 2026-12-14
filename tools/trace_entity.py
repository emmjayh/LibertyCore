"""List every captured world frame that mentions an entity id, in order.

Engine: hand-built protobuf tag + varint prefix match, so any frame that carries the
entity id as a field value is found, whatever its opcode.
"""
from __future__ import annotations

import struct
import sys
from pathlib import Path

PORT = 11000
LEN_XOR = 0xB06C4A01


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


def varint(value: int) -> bytes:
    out = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        if value:
            out.append(byte | 0x80)
        else:
            out.append(byte)
            return bytes(out)


def main() -> int:
    capture = Path(sys.argv[1])
    entity = int(sys.argv[2])
    needle = varint(entity)
    index = 0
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
            if needle in message:
                direction = "S2C" if opcode >> 28 else "C2S"
                print(f"[{index}] 0x{opcode:X8} {len(message)}B {message.hex()}")
            index += 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
