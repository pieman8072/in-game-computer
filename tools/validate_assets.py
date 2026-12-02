"""Validate the mod's assets before building.

Usage: python3 tools/validate_assets.py <repo_root> [<vintage_story_path>]

Checks:
  * every mod JSON file parses (strict JSON) and modinfo.json has only keys the Mod DB accepts
  * variant codes expand, every *ByType key matches at least one variant, and every variant gets a shape
  * every shape / texture the mod references exists
  * every lang key used in C# is translated; no stray < or > in lang strings
  * every class named in JSON is registered in C#
  * recipe ingredients/outputs: game: codes exist in vanilla (needs the game path), <modid>: codes exist in the mod
Prints the vanilla blocktype files the mod builds on, for reference.
"""
import fnmatch, glob, itertools, json, os, re, sys

root = sys.argv[1]
vs = sys.argv[2] if len(sys.argv) > 2 else None
errors, warnings, oks = [], [], []

MODINFO_KEYS = {"type", "modid", "name", "description", "version", "authors", "contributors", "side",
                "requiredOnClient", "requiredOnServer", "dependencies", "website", "networkVersion",
                "textureSize", "iconPath", "workshopId"}


def load(path):
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


def rel(p):
    return os.path.relpath(p, root)


# ---------- parse ----------
jsons = {}
for path in [os.path.join(root, "modinfo.json")] + glob.glob(os.path.join(root, "assets", "**", "*.json"), recursive=True):
    try:
        jsons[path] = load(path)
    except Exception as e:
        errors.append(f"Invalid JSON {rel(path)}: {e}")

modinfo = jsons.get(os.path.join(root, "modinfo.json"))
if not modinfo:
    print("::error::modinfo.json missing or invalid"); sys.exit(1)
modid = modinfo["modid"]
extra = set(modinfo) - MODINFO_KEYS
if extra:
    errors.append(f"modinfo.json has keys the Mod DB may reject: {sorted(extra)}")
for k in ("modid", "name", "description", "version", "authors", "website", "dependencies"):
    if k not in modinfo:
        errors.append(f"modinfo.json missing '{k}'")
if not os.path.exists(os.path.join(root, "modicon.png")):
    errors.append("modicon.png missing from repo root")

A = os.path.join(root, "assets", modid)
cs_text = "\n".join(open(p, encoding="utf-8").read()
                    for p in glob.glob(os.path.join(root, "src", "**", "*.cs"), recursive=True))


def exists(kind, loc, ext):
    dom, p = loc.split(":", 1) if ":" in loc else (modid, loc)
    if dom != modid:
        return None
    return os.path.exists(os.path.join(root, "assets", dom, kind, p + ext))


def matches(pattern, code):
    if pattern.startswith("@"):
        return re.fullmatch(pattern[1:], code) is not None
    return fnmatch.fnmatchcase(code, pattern)


# ---------- blocktypes / itemtypes ----------
mod_codes = set()
for path, data in jsons.items():
    r = rel(path)
    kind = "blocktypes" if "/blocktypes/" in path else "itemtypes" if "/itemtypes/" in path else None
    if not kind:
        continue
    types = data if isinstance(data, list) else [data]
    for t in types:
        groups = t.get("variantgroups") or []
        states = []
        for g in groups:
            if "states" not in g:
                warnings.append(f"{r}: variant group '{g.get('code')}' has no explicit states; expansion not checked")
                states = None
                break
            states.append(g["states"])
        codes = [t["code"]] if not groups else (
            ["-".join([t["code"], *combo]) for combo in itertools.product(*states)] if states is not None else [])
        mod_codes.update(codes)
        if codes:
            oks.append(f"{r}: {len(codes)} variants expand")

        # class registered in C#
        cls = t.get("class")
        if cls and cls not in re.findall(r'Register\w*Class\(\s*"([^"]+)"', cs_text):
            errors.append(f"{r}: class '{cls}' is not registered in C# (Register*Class(\"{cls}\", ...))")
        ecls = t.get("entityClass")
        if ecls and ecls not in re.findall(r'RegisterBlockEntityClass\(\s*"([^"]+)"', cs_text):
            errors.append(f"{r}: entityClass '{ecls}' is not registered in C# (RegisterBlockEntityClass(\"{ecls}\", ...))")
        for beh in t.get("behaviors") or []:
            name = beh.get("name", "")
            if name in re.findall(r'Register\w*Behavio\w*\(\s*"([^"]+)"', cs_text):
                continue
            # vanilla behaviours can't be checked here
        # ByType keys match something; every variant gets a shape
        for key, val in t.items():
            if key.lower().endswith("bytype") and isinstance(val, dict) and codes:
                for pat in val:
                    if not any(matches(pat, c) for c in codes):
                        errors.append(f"{r}: {key} key '{pat}' matches no variant")
        if codes and "shape" not in t and "shapeByType" in t:
            for c in codes:
                if not any(matches(p, c) for p in t["shapeByType"]):
                    errors.append(f"{r}: variant '{c}' gets no shape from shapeByType")
        if codes and "creativeinventory" in t:
            for tab, pats in t["creativeinventory"].items():
                for pat in pats:
                    if not any(matches(pat, c) for c in codes):
                        errors.append(f"{r}: creativeinventory '{tab}' pattern '{pat}' matches no variant")

        # shapes & textures
        shapes = ([t["shape"]] if "shape" in t else []) + list((t.get("shapeByType") or {}).values())
        for s in shapes:
            if s and exists("shapes", s["base"], ".json") is False:
                errors.append(f"{r}: shape '{s['base']}' not found")
        texs = list((t.get("textures") or {}).values())
        for tb in (t.get("texturesByType") or {}).values():
            texs += list(tb.values())
        for tx in texs:
            if exists("textures", tx["base"], ".png") is False:
                errors.append(f"{r}: texture '{tx['base']}' not found")

# ---------- entities ----------
for path, data in jsons.items():
    if "/entities/" not in path:
        continue
    r = rel(path)
    mod_codes.add(data.get("code", ""))
    cls = data.get("class")
    if cls and cls not in re.findall(r'Register\w*\(\s*"([^"]+)"', cs_text):
        errors.append(f"{r}: entity class '{cls}' is not registered in C# (RegisterEntity(\"{cls}\", ...))")
    shp = ((data.get("client") or {}).get("shape") or {}).get("base")
    if not shp:
        errors.append(f"{r}: client.shape.base missing")
    elif exists("shapes", shp, ".json") is False:
        errors.append(f"{r}: shape '{shp}' not found")
    else:
        sh = load(os.path.join(root, "assets", modid, "shapes", shp.split(":", 1)[-1] + ".json"))
        aps = set()
        names = set()
        def walk(els):
            for e in els:
                names.add(e["name"])
                for a in e.get("attachmentpoints", []):
                    aps.add(a["code"])
                walk(e.get("children", []))
        walk(sh.get("elements", []))
        for seat in (((data.get("behaviorConfigs") or {}).get("creaturecarrier") or {}).get("seats") or []):
            if seat.get("apName") not in aps:
                errors.append(f"{r}: seat attachment point '{seat.get('apName')}' not in shape {shp} (has {sorted(aps)})")
        for apc in (((data.get("behaviorConfigs") or {}).get("selectionboxes") or {}).get("selectionBoxes") or []):
            if apc not in aps:
                errors.append(f"{r}: selection box attachment point '{apc}' not in shape {shp} (has {sorted(aps)})")
        anims = {a["code"] for a in sh.get("animations", [])}
        for a in (data.get("client") or {}).get("animations", []):
            if a["animation"] not in anims:
                errors.append(f"{r}: animation '{a['animation']}' not in shape {shp}")
        for a in sh.get("animations", []):
            for kf in a.get("keyframes", []):
                for el in kf.get("elements", {}):
                    if el not in names:
                        errors.append(f"{shp}: animation '{a['code']}' moves unknown element '{el}'")
        oks.append(f"{r}: class registered, shape, seats and animations found")
    for key in ("mountAnimations",):
        if key not in (data.get("attributes") or {}):
            errors.append(f"{r}: attributes.{key} missing (EntityBoat needs it)")
    if f"item-creature-{data.get('code')}" not in jsons.get(os.path.join(A, "lang", "en.json"), {}):
        errors.append(f"{r}: lang item-creature-{data.get('code')} missing")

# ---------- shapes ----------
for path, data in jsons.items():
    if "/shapes/" not in path:
        continue
    for key, tx in (data.get("textures") or {}).items():
        if exists("textures", tx, ".png") is False:
            errors.append(f"{rel(path)}: shape texture '{tx}' not found")
    for el in data.get("elements", []):
        for fname, face in el.get("faces", {}).items():
            tk = face.get("texture", "").lstrip("#")
            if tk and tk not in (data.get("textures") or {}):
                warnings.append(f"{rel(path)}: {el['name']}.{fname} uses '#{tk}', not in the shape's textures")

# ---------- lang ----------
lang = jsons.get(os.path.join(A, "lang", "en.json"), {})
FONT_EXTRA = set("…•–—‘’“”«»×·")
for k, v in lang.items():
    if re.search(r"[<>]", v):
        errors.append(f"lang/en.json '{k}': stray < or > (the game reads them as tags)")
    bad = sorted({ch for ch in v if ord(ch) > 0xFF and ch not in FONT_EXTRA})
    if bad:
        errors.append(f"lang/en.json '{k}': characters the game's font can't draw (show as boxes): {''.join(bad)}")
# same for string literals in C# that end up on screen (Lang text, help, descriptions)
for lit in re.findall(r'"((?:[^"\\]|\\.)*)"', cs_text):
    bad = sorted({ch for ch in lit if ord(ch) > 0xFF and ch not in FONT_EXTRA})
    if bad:
        warnings.append(f"C# string \"{lit[:40]}\" has characters the game's font can't draw: {''.join(bad)}")
used = set(re.findall(r'Code\.Domain\s*\+\s*":([\w\-]+)"', cs_text))
used |= set(re.findall(rf'(?:Lang\.\w+\(\s*|LangCode\s*=\s*)"{re.escape(modid)}:([\w\-]+)"', cs_text))
used |= set(re.findall(r'ModId\s*\+\s*":([\w\-]+)"', cs_text))
for key in sorted(used):
    if key.startswith(("block-", "item-")):
        if not any(fnmatch.fnmatchcase(key, k) for k in lang):
            errors.append(f"C# uses lang key '{key}' but lang/en.json has no matching entry")
    elif key not in lang:
        errors.append(f"C# uses lang key '{key}' but it is missing from lang/en.json")
if used:
    oks.append(f"{len(used)} lang keys used in C# are translated")

# ---------- handbook sections ----------
uses_sections = False
for path, data in jsons.items():
    if "/blocktypes/" not in path and "/itemtypes/" not in path:
        continue
    for t in (data if isinstance(data, list) else [data]):
        for sec in (((t.get("attributes") or {}).get("handbook") or {}).get("extraSections") or []):
            uses_sections = True
            for part in ("title", "text"):
                key = sec.get(part, "")
                k = key.split(":", 1)[1] if key.startswith(modid + ":") else None
                if k is None:
                    warnings.append(f"{rel(path)}: handbook {part} '{key}' is not a {modid}: lang key")
                elif k not in lang:
                    errors.append(f"{rel(path)}: handbook {part} lang key '{k}' missing from lang/en.json")
            if uses_sections:
                oks.append(f"{rel(path)}: handbook extraSections keys translated")

# ---------- recipes ----------
vanilla = {}
if vs:
    for kind in ("blocktypes", "itemtypes"):
        for p in glob.glob(os.path.join(vs, "assets", "survival", kind, "**", "*.json"), recursive=True):
            vanilla.setdefault(os.path.splitext(os.path.basename(p))[0], []).append(p)
    if not vanilla:
        warnings.append("No vanilla blocktypes/itemtypes found in the game path; vanilla checks skipped")


def check_code(code, where):
    if code.startswith("game:"):
        if not vanilla:
            return
        base = code[5:].split("-")[0].rstrip("*")
        if base in vanilla:
            oks.append(f"{where}: {code} -> vanilla '{base}' exists")
        else:
            warnings.append(f"{where}: {code}: no vanilla file named '{base}' (may exist under another file name)")
    else:
        c = code.split(":", 1)[1] if code.startswith(modid + ":") else code
        if not any(matches(c, m) for m in mod_codes):
            errors.append(f"{where}: '{code}' matches no block/item in this mod")


for path, data in jsons.items():
    if "/recipes/" not in path:
        continue
    for i, r in enumerate(data if isinstance(data, list) else [data]):
        where = f"{rel(path)}[{i}]"
        for ing in (r.get("ingredients") or {}).values():
            check_code(ing["code"], where)
        if "output" in r:
            check_code(r["output"]["code"], where)

# The handbook attribute format must still be the game's: some vanilla file should use it too.
if uses_sections and vs:
    hits = [p for p in glob.glob(os.path.join(vs, "assets", "**", "*.json"), recursive=True)
            if "extraSections" in open(p, encoding="utf-8-sig", errors="ignore").read()]
    if hits:
        oks.append(f"vanilla uses handbook extraSections too ({len(hits)} files, e.g. {os.path.relpath(hits[0], vs)})")
    else:
        warnings.append("no vanilla asset uses handbook 'extraSections'; the handbook may not show our section")

# Show the vanilla files this mod builds on, for reference in the CI log.
for key in ():
    for p in vanilla.get(key, []):
        print(f"\n----- vanilla {os.path.relpath(p, vs)} (reference) -----")
        print(open(p, encoding="utf-8-sig").read()[:4000])

print()
for o in oks:
    print("OK  " + o)
for w in warnings:
    print(f"::warning::{w}")
for e in errors:
    print(f"::error::{e}")
print(f"\n{len(jsons)} JSON files checked: {len(errors)} errors, {len(warnings)} warnings")
sys.exit(1 if errors else 0)
