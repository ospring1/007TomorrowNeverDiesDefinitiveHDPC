"""Writes config/widescreen.json and patches/widescreen/WideTerrain.Levels.g.cs: hooks on the culling
routines of every mission executable (USA and PT-BR), located by code shape from the level05 reference.

usage: python tools/make_widescreen_config.py <exes dir>
  run it after a recompilation (it reads per-level constants from generated/*.cs), then recompile again.
"""
import json
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, '..')
CONFIG = os.path.join(ROOT, 'config')
GENERATED = os.path.join(ROOT, 'generated')
LEVELS_CS = os.path.join(ROOT, 'patches', 'widescreen', 'WideTerrain.Levels.g.cs')


def locate(exes, overlay, address):
    out = subprocess.run([sys.executable, '-I', os.path.join(HERE, 'find_function.py'), exes, overlay, address, '--json'],
                         check=True, capture_output=True, text=True).stdout
    found = json.loads(out.strip().splitlines()[-1])
    result = {}
    for name, hits in sorted(found.items()):
        if len(hits) == 1:
            result[name] = hits[0]
        elif hits:
            print(f'warning: {name} has {len(hits)} matches for {overlay}:{address}, skipped')
    return result


def function_body(overlay, address):
    text = open(os.path.join(GENERATED, overlay + '.cs'), encoding='utf-8').read()
    # a hooked function keeps its body in <name>_Impl, the plain name is then only the hook wrapper
    m = None
    for suffix in ('_Impl', ''):
        m = re.search(rf'public static void func_{address}_{overlay}{suffix}\(CpuContext c, IMemory m\)\s*\{{(.*?)\n    \}}\n',
                      text, re.S)
        if m:
            break
    if not m:
        raise SystemExit(f'function {address} not found in generated/{overlay}.cs (recompile first)')
    return m.group(1)


def addr(hi, sign, lo):
    value = int(hi, 16) + (int(lo, 16) if sign == '+' else -int(lo, 16))
    return f'0x{value & 0xFFFFFFFF:08X}u'


def terrain_constants(overlay, address):
    body = function_body(overlay, address)
    screen = re.search(r'c\.V0 = 0x([0-9A-F]{8})u;\s*c\.V0 = mem\.ReadU32\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);\s*'
                       r'c\.V0 = \(uint\)\(short\)mem\.ReadU16\(\(c\.V0 \+ 0x7Cu\)\);', body)
    t1 = re.search(r'c\.T1 = 0x([0-9A-F]{8})u;', body)
    ymin = re.search(r'mem\.ReadU16\(\(c\.T1 ([+-]) 0x([0-9A-F]+)u\)\)', body)
    ymax = re.search(r'c\.V0 = 0x([0-9A-F]{8})u;\s*c\.V0 = \(uint\)\(short\)mem\.ReadU16\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);\s*'
                     r'c\.V0 = \(int\)c\.V1 < \(int\)c\.V0', body)
    if not (screen and t1 and ymin and ymax):
        raise SystemExit(f'{overlay}:{address}: terrain constants not recognised')
    return addr(*screen.groups()), addr(t1.group(1), *ymin.groups()), addr(*ymax.groups())


def global_read(body, dest, offset_sign_hex=None):
    """Address of `dest = mem.ReadU32((base +/- off))` where base was loaded with an upper-half constant."""
    lines = body.splitlines()
    for i, line in enumerate(lines):
        m = re.search(rf'c\.{dest} = mem\.ReadU32\(\(c\.(\w+) ([+-]) 0x([0-9A-F]+)u\)\);', line)
        if not m:
            continue
        reg, sign, off = m.groups()
        for j in range(i - 1, max(0, i - 12), -1):
            h = re.search(rf'c\.{reg} = 0x([0-9A-F]{{4}}0000)u;', lines[j])
            if h:
                return addr(h.group(1), sign, off)
    raise SystemExit(f'global read into {dest} not recognised')


def grid_constants(overlay, address):
    body = function_body(overlay, address)
    head = body.split('L80', 1)[0] + body  # the reads happen before the loop
    base = global_read(head, 'T1')
    lines = [l.strip() for l in head.splitlines()]
    cols = rows = None
    # cols and rows are read back to back: V0 = [hi - off]; V1 = [hi - off]
    for i in range(1, len(lines)):
        a = re.fullmatch(r'c\.V0 = mem\.ReadU32\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);', lines[i - 1])
        b = re.fullmatch(r'c\.V1 = mem\.ReadU32\(\(c\.V1 ([+-]) 0x([0-9A-F]+)u\)\);', lines[i])
        if not (a and b):
            continue
        hi = {}
        for j in range(i - 2, max(0, i - 14), -1):
            h = re.fullmatch(r'c\.(V0|V1) = 0x([0-9A-F]{4}0000)u;', lines[j])
            if h and h.group(1) not in hi:
                hi[h.group(1)] = h.group(2)
        if 'V0' in hi and 'V1' in hi:
            cols = addr(hi['V0'], *a.groups())
            rows = addr(hi['V1'], *b.groups())
            break
    if not (cols and rows):
        raise SystemExit(f'{overlay}:{address}: grid size not recognised')
    return base, cols, rows


def main():
    exes = sys.argv[1]
    patches = []

    for overlay, hit in locate(exes, 'level05', '8003B618').items():
        for mode, target in (('pre', 'TomorrowNeverDies.WideCull.Before'), ('post', 'TomorrowNeverDies.WideCull.After')):
            patches.append({'overlay': overlay, 'address': hit, 'mode': mode, 'target': target})
        print(f'objects  {overlay:14s} {hit}')

    methods = []
    constants = {}
    for overlay, hit in locate(exes, 'level05', '80078D80').items():
        screen, ymin, ymax = terrain_constants(overlay, hit)
        constants[overlay] = (screen, ymin, ymax)
        method = f'After_{overlay}'
        methods.append(f'    public static void {method}(CpuContext c, IMemory m) =>\n'
                       f'        WideTerrain.After(c, m, {screen}, {ymin}, {ymax});')
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'pre', 'target': 'TomorrowNeverDies.WideTerrain.Before'})
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'post', 'target': f'TomorrowNeverDies.WideTerrainLevels.{method}'})
        print(f'terrain  {overlay:14s} {hit} screen={screen} y=[{ymin}, {ymax}]')

    for overlay, hit in locate(exes, 'level05', '80080CB8').items():
        if overlay not in constants:
            print(f'warning: {overlay} has the grid projector but no terrain projector, skipped')
            continue
        screen, ymin, ymax = constants[overlay]
        base, cols, rows = grid_constants(overlay, hit)
        method = f'GridAfter_{overlay}'
        methods.append(f'    public static void {method}(CpuContext c, IMemory m) =>\n'
                       f'        WideTerrain.GridAfter(c, m, {base}, {cols}, {rows}, {screen}, {ymin}, {ymax});')
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'post', 'target': f'TomorrowNeverDies.WideTerrainLevels.{method}'})
        print(f'grid     {overlay:14s} {hit} base={base} cols={cols} rows={rows}')

    for overlay, hit in locate(exes, 'level05', '80075AB4').items():
        if overlay not in constants:
            print(f'warning: {overlay} has the far scenery projector but no terrain projector, skipped')
            continue
        screen, ymin, ymax = constants[overlay]
        body = [l.strip() for l in function_body(overlay, hit).splitlines()]
        base = count = None
        for i, line in enumerate(body):
            mb = re.fullmatch(r'c\.T6 = mem\.ReadU32\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);', line)
            mc = re.fullmatch(r'c\.A0 = \(uint\)\(short\)mem\.ReadU16\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);', line)
            for m_, kind in ((mb, 'base'), (mc, 'count')):
                if not m_ or (kind == 'base' and base) or (kind == 'count' and count):
                    continue
                for j in range(i - 1, max(0, i - 30), -1):
                    h = re.fullmatch(r'c\.V0 = 0x([0-9A-F]{4}0000)u;', body[j])
                    if h:
                        value = addr(h.group(1), *m_.groups())
                        if kind == 'base':
                            base = value
                        elif any('mem.WriteU16((c.SP + 0x60u), (ushort)c.A0);' == b for b in body[i:i + 40]):
                            count = value
                        break
        if not (base and count):
            print(f'warning: {overlay}:{hit} far scenery globals not recognised, skipped')
            continue
        method = f'FarAfter_{overlay}'
        methods.append(f'    public static void {method}(CpuContext c, IMemory m) =>\n'
                       f'        WideTerrain.AfterGlobals(c, m, {base}, {count}, {screen}, {ymin}, {ymax});')
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'post', 'target': f'TomorrowNeverDies.WideTerrainLevels.{method}'})
        print(f'far      {overlay:14s} {hit} base={base} count={count}')

    for overlay, hit in locate(exes, 'level05', '800813AC').items():
        if overlay not in constants:
            print(f'warning: {overlay} has the grid cell culler but no terrain projector, skipped')
            continue
        screen, ymin, ymax = constants[overlay]
        method = f'CellsAfter_{overlay}'
        methods.append(f'    public static void {method}(CpuContext c, IMemory m) =>\n'
                       f'        WideTerrain.CellsAfter(c, m, {screen}, {ymin}, {ymax});')
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'pre', 'target': 'TomorrowNeverDies.WideTerrain.CellsBefore'})
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'post', 'target': f'TomorrowNeverDies.WideTerrainLevels.{method}'})
        print(f'cells    {overlay:14s} {hit}')

    for overlay, hit in locate(exes, 'level05', '80077750').items():
        if overlay not in constants:
            print(f'warning: {overlay} has the quad culler but no terrain projector, skipped')
            continue
        screen, ymin, ymax = constants[overlay]
        method = f'QuadAfter_{overlay}'
        methods.append(f'    public static void {method}(CpuContext c, IMemory m) =>\n'
                       f'        WideTerrain.QuadAfter(c, m, {screen}, {ymin}, {ymax});')
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'pre', 'target': 'TomorrowNeverDies.WideTerrain.QuadBefore'})
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'post', 'target': f'TomorrowNeverDies.WideTerrainLevels.{method}'})
        print(f'quads    {overlay:14s} {hit}')

    # frame interpolation: the two primitive packet buffers (graphics library GsSetWorkBase)
    for overlay, hit in locate(exes, 'level05', '800B2738').items():
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'pre', 'target': 'TomorrowNeverDies.PacketIdentity.SetWorkBase'})
        print(f'workbase {overlay:14s} {hit}')

    # message box (mission objective, briefing messages): opened with x, y, w, h in 4:3 screen coordinates
    for overlay, hit in locate(exes, 'level05', '80027E88').items():
        patches.append({'overlay': overlay, 'address': hit, 'mode': 'pre', 'target': 'TomorrowNeverDies.WideSpace.MessageBox'})
        print(f'msgbox   {overlay:14s} {hit}')

    # near-polygon split routines (graphics library): cull pieces against OFX +/- [a1+4]/2
    clip_rx = re.compile(r'public static void func_([0-9A-F]{8})_(\w+?)\(CpuContext c, IMemory m\)\s*\{(.*?)\n    \}\n', re.S)
    for name in sorted(os.listdir(GENERATED)):
        overlay = name[:-3]
        if not overlay.startswith('level'):
            continue
        text = open(os.path.join(GENERATED, name), encoding='utf-8').read()
        found = []
        for fm in clip_rx.finditer(text):
            address, suffix, body = fm.groups()
            if suffix not in (overlay, overlay + '_Impl'):
                continue
            if re.search(r'ReadControl\(24\);\s*c\.V0 = mem\.ReadU32\(\(c\.A1 \+ 0x4u\)\);\s*c\.V1 = mem\.ReadU32\(\(c\.A1 \+ 0x8u\)\);', body):
                found.append(address)
        for address in sorted(set(found)):
            patches.insert(0, {'overlay': overlay, 'address': address, 'mode': 'pre', 'target': 'TomorrowNeverDies.WideSpace.ClipEnter'})
            patches.append({'overlay': overlay, 'address': address, 'mode': 'post', 'target': 'TomorrowNeverDies.WideSpace.ClipExit'})
        print(f'nearclip {overlay:14s} {" ".join(sorted(set(found)))}')

    # screen struct pointer of every mission executable (its +0x7C/+0x7E hold the screen width/height)
    screens = {}
    rx = re.compile(r'c\.V0 = 0x([0-9A-F]{4}0000)u;\s*c\.V0 = mem\.ReadU32\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);\s*'
                    r'(?:c\.\w+ = )?\(uint\)\(short\)mem\.ReadU16\(\(c\.V0 \+ 0x7Cu\)\)|'
                    r'c\.V0 = 0x([0-9A-F]{4}0000)u;\s*c\.V0 = mem\.ReadU32\(\(c\.V0 ([+-]) 0x([0-9A-F]+)u\)\);\s*'
                    r'c\.\w+ = \(uint\)\(short\)mem\.ReadU16\(\(c\.V0 \+ 0x7Cu\)\)')
    for name in sorted(os.listdir(GENERATED)):
        overlay = name[:-3]
        if not overlay.startswith('level'):
            continue
        text = open(os.path.join(GENERATED, name), encoding='utf-8').read()
        counts = {}
        for m in rx.finditer(text):
            g = m.groups()
            hi, sign, off = (g[0], g[1], g[2]) if g[0] else (g[3], g[4], g[5])
            a = addr(hi, sign, off)
            counts[a] = counts.get(a, 0) + 1
        if counts:
            screens[overlay] = max(counts, key=counts.get)
            print(f'screen   {overlay:14s} {screens[overlay]} ({counts[screens[overlay]]} readers)')

    # wide space: widen the screen struct only while the functions that test against its width (or lay out
    # the HUD with it) run; the ones comparing it with 512 to pick a detail mode are left out
    cull_hits = locate(exes, 'level05', '8003B618')
    for overlay, ptr in screens.items():
        text = open(os.path.join(GENERATED, overlay + '.cs'), encoding='utf-8').read()
        hi = f'0x{(int(ptr[2:10], 16) + 0x8000) & 0xFFFF0000:08X}u'
        lo = int(ptr[2:10], 16) - int(hi[2:10], 16)
        ptr_read = rf'c\.V0 = {hi};\s*c\.V0 = mem\.ReadU32\(\(c\.V0 {"+" if lo >= 0 else "-"} 0x{abs(lo):X}u\)\);'
        wrapped = []
        for fm in re.finditer(r'public static void (func_([0-9A-F]{8})_' + re.escape(overlay) + r'(?:_Impl)?)\(CpuContext c, IMemory m\)\s*\{(.*?)\n    \}\n',
                              text, re.S):
            name, address, body = fm.groups()
            if name.endswith('_Impl') is False and f'{name}_Impl' in text:
                continue  # the hook wrapper; its body is in _Impl
            # any register: rA = hi; rB = [rA +/- lo]; ... = [rB + 0x7C] within a few lines
            lines = [l.strip() for l in body.splitlines()]
            reads_width = False
            holders = set()  # registers holding the upper half of the pointer address (straight-line approx.)
            for i, line in enumerate(lines):
                am = re.fullmatch(r'c\.(\w+) = (.*);', line)
                pm = re.fullmatch(rf'c\.(\w+) = mem\.ReadU32\(\(c\.(\w+) {"[+]" if lo >= 0 else "-"} 0x{abs(lo):X}u\)\);', line)
                if am and not pm:
                    reg, value = am.groups()
                    if value == hi:
                        holders.add(reg)
                    elif re.fullmatch(r'c\.(\w+)', value) and value[2:] in holders:
                        holders.add(reg)
                    else:
                        holders.discard(reg)
                if not pm:
                    continue
                base_reg = pm.group(2)
                if base_reg not in holders and \
                        not any(re.fullmatch(rf'c\.{base_reg} = {hi};', lines[j]) for j in range(max(0, i - 400), i)):
                    continue
                dest = pm.group(1)
                holders.discard(dest)
                if any(re.search(rf'ReadU16\(\(c\.{dest} \+ 0x7Cu\)\)', lines[k]) for k in range(i + 1, min(len(lines), i + 12))):
                    reads_width = True
                    break
            if not reads_width:
                continue
            if re.search(r'0x7Cu\)\);\s*c\.V0 = 0x00000200u;', body):
                continue  # "is it the 512 high resolution mode" test
            # screen/draw environment and projection setup read width and height together; tiny functions
            # just hand the width to their callers (detail mode selection): both must keep seeing 512
            if re.search(r'0x7Cu\)\);\s*(?:\S+\s*){0,3}?[^\n]*0x7Eu\)\)|0x7Eu\)\);\s*[^\n]*0x7Cu\)\)', body) or len(lines) < 60:
                continue
            if re.search(r'mem\.WriteU16\(\(c\.\w+ \+ 0x7[CE]u\)', body):
                continue  # sets the video mode (writes the screen size)
            wrapped.append(address)
        if overlay in cull_hits:
            wrapped.append(cull_hits[overlay])
        for address in sorted(set(wrapped)):
            patches.insert(0, {'overlay': overlay, 'address': address, 'mode': 'pre', 'target': 'TomorrowNeverDies.WideSpace.Enter'})
            patches.append({'overlay': overlay, 'address': address, 'mode': 'post', 'target': 'TomorrowNeverDies.WideSpace.Exit'})
        print(f'widespace {overlay:14s} {len(set(wrapped))} functions: {" ".join(sorted(set(wrapped)))}')

    with open(LEVELS_CS, 'w', encoding='utf-8') as f:
        f.write('// generated by tools/make_widescreen_config.py, do not edit\n')
        f.write('using RecompOne.Runtime.Context;\nusing RecompOne.Runtime.Memory;\n\nnamespace TomorrowNeverDies;\n\n')
        f.write('public static class WideTerrainLevels\n{\n' + '\n\n'.join(methods) + '\n}\n\n')
        f.write('public static class ScreenStructs\n{\n    // overlay name -> address of the pointer to the screen struct\n')
        f.write('    public static readonly Dictionary<string, uint> Pointer = new(StringComparer.OrdinalIgnoreCase)\n    {\n')
        for overlay, a in screens.items():
            f.write(f'        ["{overlay}"] = {a},\n')
        f.write('    };\n}\n')

    path = os.path.join(CONFIG, 'widescreen.json')
    json.dump({'patches': patches}, open(path, 'w', encoding='utf-8'), indent=2)
    print(f'wrote {path}: {len(patches)} hooks, {LEVELS_CS}')


if __name__ == '__main__':
    main()
