"""Finds a function from one overlay in every other overlay by its code shape.

Instructions are compared with addresses masked out (jump targets, 16-bit immediates), so the same
routine linked at another address in another LEVELxx.EXE (or the PT-BR build) still matches.

usage: python tools/find_function.py <exes dir> <reference overlay> <address> [--json]
  <exes dir> holds the executables extracted from the discs as usa_<FILE> and ptbr_<FILE>
  (tools/extract_exes.py writes them).
"""
import difflib
import json
import os
import struct
import sys

BASE = 0x80025690
OVERLAYS = {
    'shell': 'SHELL.EXE',
    **{f'level{n:02d}': f'LEVEL{n:02d}.EXE' for n in (1, 2, 3, 5, 7, 8, 9, 10, 11, 12)},
}
FUNCMAPS = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'config', 'funcmaps')


def code(exes, overlay, variant):
    data = open(os.path.join(exes, f'{variant}_{OVERLAYS[overlay]}'), 'rb').read()
    return data[0x800:]


def shape(word):
    op = word >> 26
    if op == 0:
        return word  # R-type: registers and function are the shape
    if op in (2, 3):
        return op << 26  # j / jal: target is an address
    return word & 0xFFFF0000  # I-type: opcode + registers, immediate masked


def shapes(blob, start, size):
    off = start - BASE
    return [shape(struct.unpack_from('<I', blob, off + i)[0]) for i in range(0, size, 4)]


def funcmap(overlay, variant):
    name = overlay + ('_ptbr' if variant == 'ptbr' else '')
    return json.load(open(os.path.join(FUNCMAPS, name + '.json')))['functions']


def main():
    exes, ref, addr = sys.argv[1], sys.argv[2], int(sys.argv[3], 16)
    ref_variant = 'ptbr' if ref.endswith('_ptbr') else 'usa'
    ref_overlay = ref.removesuffix('_ptbr')
    ref_funcs = {int(f['address'], 16): f['size'] for f in funcmap(ref_overlay, ref_variant)}
    size = ref_funcs[addr]
    target = shapes(code(exes, ref_overlay, ref_variant), addr, size)

    # a candidate is a function whose first instructions have the same shape; it is accepted when most of
    # the body matches too (other builds of the engine differ by a few instructions)
    head = 24
    threshold = float(os.environ.get('MATCH', '0.85'))
    found = {}
    report = {}
    for overlay in OVERLAYS:
        for variant in ('usa', 'ptbr'):
            blob = code(exes, overlay, variant)
            name = overlay + ('_ptbr' if variant == 'ptbr' else '')
            hits = []
            best = (0.0, None, 0)
            for f in funcmap(overlay, variant):
                start = int(f['address'], 16)
                fsize = f['size']
                if not (size * 0.75 <= fsize <= size * 1.25) or start - BASE + fsize > len(blob):
                    continue
                cand = shapes(blob, start, fsize)
                matcher = difflib.SequenceMatcher(None, cand, target, autojunk=False)
                if matcher.real_quick_ratio() < threshold or matcher.quick_ratio() < threshold:
                    continue
                score = matcher.ratio()
                if score > best[0]:
                    best = (score, start, fsize)
            if best[1] is not None:
                report.setdefault(name, []).append(f'{best[1]:08X} {best[0]:.3f} ({best[2]} vs {size})')
                if best[0] >= threshold:
                    hits.append(f'{best[1]:08X}')
            found[name] = hits
    if '--report' in sys.argv:
        for name, lines in report.items():
            print(name, '|', '; '.join(lines))
    if '--json' in sys.argv:
        print(json.dumps(found))
    else:
        for name, hits in found.items():
            print(f'{name:14s} {" ".join(hits) or "-"}')


if __name__ == '__main__':
    main()
