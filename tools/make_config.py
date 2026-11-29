"""Builds config/TomorrowNeverDies.json from an autoconfigure run of the USA disc.

Every overlay gets a twin read from the PT-BR disc (`<name>_ptbr`): the fan translation patches the
game code, so both builds are recompiled and the runtime picks the one matching the inserted disc.

usage: python tools/make_config.py <autoconfigure json of the USA disc> config/TomorrowNeverDies.json
"""
import copy
import json
import sys

USA_CUE = "../disc/007 - Tomorrow Never Dies (USA).cue"
PTBR_CUE = "../disc/007 - Tomorrow Never Dies (PT-BR).cue"

src, dst = sys.argv[1], sys.argv[2]
cfg = json.load(open(src, encoding="utf-8"))
cfg["game"] = {"id": "SLUS-00975", "name": "TomorrowNeverDies", "output": "../generated"}
cfg["cue"] = USA_CUE
cfg.setdefault("pointerScan", True)
cfg["preciseAll"] = True
cfg["include"] = ["widescreen.json"]  # tools/make_widescreen_config.py  # all 3D projection feeds frame interpolation

overlays = []
for ovl in cfg["overlays"]:
    overlays.append(ovl)
    twin = copy.deepcopy(ovl)
    twin["name"] = ovl["name"] + "_ptbr"
    twin["funcMap"] = ovl["funcMap"].replace(".json", "_ptbr.json")
    twin["cue"] = PTBR_CUE
    overlays.append(twin)
cfg["overlays"] = overlays

json.dump(cfg, open(dst, "w", encoding="utf-8"), indent=2)
print(f"wrote {dst}: {len(overlays)} overlays")


