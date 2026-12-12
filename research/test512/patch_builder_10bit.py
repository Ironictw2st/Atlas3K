#!/usr/bin/env python3
"""Patch YOUR OWN COPY of CA's map-data builder DLL for 10-bit area keys (region | area << 10).

    python patch_builder_10bit.py <path to a COPY of tooldatabuilder.modder.x64.dll>

CA's 3K map-data builder (assembly_kit binaries, tooldatabuilder.modder.x64.dll, 7,304,704 bytes) packs every area key
as u16 region | area << 9 and so stops at 511 regions. These 29 byte changes turn its masks 0x1ff -> 0x3ff,
0xfe00 -> 0xfc00 and shifts 9 -> 10, so it writes the 10-bit layout the Script Extender reads with map_region_bits=10.

Never patch the DLL inside your real Assembly Kit: put the copy in a shadow kit (see docs/REGION_LIMIT_HANDOFF.md) and
point MapDataBuilder.x64.exe's akit_path at that. The script checks the file size and every original byte first and
refuses on any mismatch (another kit build); a file that is already patched is reported and left alone.
"""
import sys
from pathlib import Path

SIZE = 7_304_704
# (file offset, original byte, new byte)
PATCH = [
    (0x006d886, 0xfe, 0xfc), (0x006de8a, 0x01, 0x03), (0x006de90, 0xfe, 0xfc), (0x006e03b, 0x01, 0x03),
    (0x006e055, 0xfe, 0xfc), (0x006e42d, 0x01, 0x03), (0x006e471, 0xfe, 0xfc), (0x006e671, 0x01, 0x03),
    (0x006e6c7, 0x09, 0x0a), (0x006e77d, 0x01, 0x03), (0x006e821, 0x01, 0x03), (0x006e8cc, 0x09, 0x0a),
    (0x006e8cf, 0x01, 0x03), (0x006e95d, 0x09, 0x0a), (0x006e960, 0x01, 0x03), (0x006ede7, 0x01, 0x03),
    (0x006eeef, 0x01, 0x03), (0x006fb7c, 0x01, 0x03), (0x006fc83, 0x01, 0x03), (0x006ff08, 0x01, 0x03),
    (0x00701e7, 0x01, 0x03), (0x00706a0, 0x01, 0x03), (0x0070b75, 0x01, 0x03), (0x0070b95, 0xfe, 0xfc),
    (0x0070d09, 0x01, 0x03), (0x0070d8d, 0x09, 0x0a), (0x007100e, 0x01, 0x03), (0x0071014, 0xfe, 0xfc),
    (0x007153a, 0xfe, 0xfc),
]
assert len(PATCH) == 29


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    p = Path(sys.argv[1])
    if "assembly_kit" in p.resolve().as_posix().lower().split("/"):
        print("note: this path is inside a folder named assembly_kit - make sure it is a COPY in a shadow kit")
    b = bytearray(p.read_bytes())
    if len(b) != SIZE:
        sys.exit(f"refused: {p} is {len(b):,} bytes, expected {SIZE:,} (a different kit build; the offsets would not match)")
    if all(b[o] == new for o, _, new in PATCH):
        print("already patched; nothing changed")
        return
    bad = [(o, b[o], old) for o, old, _ in PATCH if b[o] != old]
    if bad:
        sys.exit("refused: unexpected bytes at " + ", ".join(f"0x{o:07x} (is {v:02x}, expected {e:02x})" for o, v, e in bad))
    for o, _, new in PATCH:
        b[o] = new
    p.write_bytes(b)
    print(f"patched 29 bytes in {p}")


if __name__ == "__main__":
    main()
