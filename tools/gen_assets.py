"""Generate the mod's assets: blocktype, shape, textures, lang, recipe and modicon.png.

Usage: python3 tools/gen_assets.py <repo_root>
Edit this file, not the generated JSON/PNG. The screen geometry here must match ScreenGeometry in src/ScreenManager.cs.
"""
import json, os, random, sys

from PIL import Image, ImageDraw

root = sys.argv[1] if len(sys.argv) > 1 else "."
M = "ingamecomputer"
A = os.path.join(root, "assets", M)


def write(rel, data):
    p = os.path.join(A, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, indent=2, ensure_ascii=False)
        f.write("\n")


# ---------------------------------------------------------------- shape (screen faces north)
# Screen picture (drawn by ScreenManager): 14 x 7.875 wide, centred at y = 8.4375, just in front of z = 6.9.
def face(tex, w, h, rot=0):
    f = {"texture": "#" + tex, "uv": [0, 0, min(16, round(w, 3)), min(16, round(h, 3))]}
    if rot:
        f["rotation"] = rot
    return f


def box(name, frm, to, tex, overrides=None):
    dx, dy, dz = (to[i] - frm[i] for i in range(3))
    faces = {
        "north": face(tex, dx, dy), "south": face(tex, dx, dy),
        "east": face(tex, dz, dy), "west": face(tex, dz, dy),
        "up": face(tex, dx, dz), "down": face(tex, dx, dz),
    }
    for k, v in (overrides or {}).items():
        faces[k] = v
    return {"name": name, "from": frm, "to": to, "faces": faces}


shape = {
    "editor": {"allAngles": False, "entityTextureMode": False},
    "textureWidth": 16, "textureHeight": 16,
    "textures": {
        "case": f"{M}:block/case",
        "screen": f"{M}:block/screen",
        "keys": f"{M}:block/keys",
        "stand": f"{M}:block/stand",
        "led": f"{M}:block/led",
    },
    "elements": [
        box("StandBase", [5, 0, 8.5], [11, 0.6, 12.5], "stand"),
        box("StandNeck", [7.25, 0.6, 9.5], [8.75, 4.5, 10.5], "stand"),
        box("Bezel", [0.5, 4, 7], [15.5, 12.875, 8.5], "case"),
        box("Back", [2.5, 5, 8.5], [13.5, 12, 10], "case"),
        box("Screen", [1, 4.5, 6.9], [15, 12.375, 7], "case", {"north": face("screen", 14, 7.875)}),
        box("Led", [14, 4.1, 6.95], [14.6, 4.35, 7], "led"),
        box("Keyboard", [2.5, 0, 2], [13.5, 0.6, 5.5], "case", {"up": face("keys", 11, 3.5)}),
    ],
}
write("shapes/block/computer.json", shape)

# ---------------------------------------------------------------- blocktype
sides = ["north", "east", "south", "west"]
rot = {"north": 0, "east": 270, "south": 180, "west": 90}  # vanilla convention for north-facing models
write("blocktypes/computer.json", {
    "code": "computer",
    "class": f"{M}.Computer",
    "entityClass": f"{M}.Computer",
    "variantgroups": [{"code": "side", "states": sides}],
    "creativeinventory": {"general": ["computer-north"], "decorative": ["computer-north"], M: ["computer-north"]},
    "shapeByType": {f"*-{s}": {"base": f"{M}:block/computer", "rotateY": rot[s]} for s in sides},
    "drawtype": "json",
    "blockmaterial": "Metal",
    "resistance": 1.5,
    "lightAbsorption": 0,
    "sidesolid": {"all": False},
    "sideopaque": {"all": False},
    "emitsideao": {"all": False},
    "collisionSelectionBox": {"x1": 0, "y1": 0, "z1": 0, "x2": 1, "y2": 0.8125, "z2": 1},
    "maxStackSize": 4,
    "guiTransform": {"rotation": {"x": -20, "y": 35, "z": 0}, "origin": {"x": 0.5, "y": 0.4, "z": 0.5}, "scale": 1.25},
    "groundTransform": {"origin": {"x": 0.5, "y": 0, "z": 0.5}, "scale": 2.2},
    "tpHandTransform": {"translation": {"x": -0.9, "y": -0.3, "z": -0.6}, "rotation": {"x": 0, "y": -30, "z": -70}, "scale": 0.6},
})

# ---------------------------------------------------------------- touch-screen panel (faces north, plate at the back)
# ScreenLayout.Front in src/ScreenLayout.cs: front face at z = 14 (6/16 behind the block centre).
write("shapes/block/screen.json", {
    "editor": {"allAngles": False, "entityTextureMode": False},
    "textureWidth": 16, "textureHeight": 16,
    "textures": {"case": f"{M}:block/case", "screen": f"{M}:block/screen"},
    "elements": [
        box("Panel", [0, 0, 14], [16, 16, 16], "case", {"north": face("screen", 16, 16)}),
    ],
})
panel_box = {
    "north": {"x1": 0, "y1": 0, "z1": 0.875, "x2": 1, "y2": 1, "z2": 1},
    "south": {"x1": 0, "y1": 0, "z1": 0, "x2": 1, "y2": 1, "z2": 0.125},
    "east": {"x1": 0, "y1": 0, "z1": 0, "x2": 0.125, "y2": 1, "z2": 1},
    "west": {"x1": 0.875, "y1": 0, "z1": 0, "x2": 1, "y2": 1, "z2": 1},
}
write("blocktypes/screen.json", {
    "code": "screen",
    "class": f"{M}.Screen",
    "entityClass": f"{M}.Screen",
    "variantgroups": [{"code": "side", "states": sides}],
    "creativeinventory": {"general": ["screen-north"], "decorative": ["screen-north"], M: ["screen-north"]},
    "shapeByType": {f"*-{s}": {"base": f"{M}:block/screen", "rotateY": rot[s]} for s in sides},
    "drawtype": "json",
    "blockmaterial": "Metal",
    "resistance": 1.5,
    "lightAbsorption": 0,
    "sidesolid": {"all": False},
    "sideopaque": {"all": False},
    "emitsideao": {"all": False},
    "collisionSelectionBoxByType": {f"*-{s}": panel_box[s] for s in sides},
    "maxStackSize": 64,
    "guiTransform": {"rotation": {"x": -20, "y": 215, "z": 0}, "origin": {"x": 0.5, "y": 0.5, "z": 0.5}, "scale": 1.1},
    "groundTransform": {"origin": {"x": 0.5, "y": 0, "z": 0.5}, "scale": 2.2},
    "tpHandTransform": {"translation": {"x": -0.9, "y": -0.3, "z": -0.6}, "rotation": {"x": 0, "y": -30, "z": -70}, "scale": 0.6},
})

# ---------------------------------------------------------------- recipe
write("recipes/grid/computer.json", [{
    "ingredientPattern": "GGG,CRC,PPP",
    "ingredients": {
        "G": {"type": "block", "code": "game:glass-plain"},
        "C": {"type": "item", "code": "game:ingot-copper"},
        "R": {"type": "item", "code": "game:gear-rusty"},
        "P": {"type": "item", "code": "game:metalplate-iron"},
    },
    "width": 3, "height": 3,
    "output": {"type": "block", "code": f"{M}:computer-north", "quantity": 1},
}])

write("recipes/grid/screen.json", [{
    "ingredientPattern": "G,C,P",
    "ingredients": {
        "G": {"type": "block", "code": "game:glass-plain"},
        "C": {"type": "item", "code": "game:ingot-copper"},
        "P": {"type": "item", "code": "game:metalplate-iron"},
    },
    "width": 1, "height": 3,
    "output": {"type": "block", "code": f"{M}:screen-north", "quantity": 2},
}])

# ---------------------------------------------------------------- lang
write("lang/en.json", {
    "block-computer-*": "Computer",
    "blockdesc-computer-*": "A screen with a real web browser. Right-click to use it: everyone nearby sees the page and hears its sound coming from the screen.",
    # creative inventory tab (the game looks tab names up as game:tabname-<tab code>)
    "game:tabname-ingamecomputer": "In-Game Computer",
    "blockhelp-use": "Use computer",
    "block-screen-*": "Touch screen",
    "blockdesc-screen-*": "A thin screen panel. Place panels next to each other (facing the same way, filling a rectangle) to make one big screen. Right-click to touch the page, sneak + right-click to open its window.",
    "blockhelp-touch": "Touch",
    "blockhelp-open": "Open window",
    "info-screen-size": "Screen: {0} x {1} panels",
    "info-screen-notrect": "Screen panels must fill a rectangle to work as one screen",
    "info-screen-toobig": "Too big: at most {0} panels across and up",
    "settings-zoom": "Page zoom (text and buttons on websites)",
    "settings-zoom-auto": "Automatic (bigger with a bigger picture)",
    "settings-detail": "Touch screen walls: picture detail",
    "settings-detail-px": "{0} pixels per block",
    "gui-title": "Computer",
    "gui-home": "Home",
    "gui-go": "Go",
    "gui-sounds": "Sounds",
    "gui-urlhint": "Type an address or search",
    "gui-settings": "Settings",
    "settings-title": "Browser settings (just you)",
    "settings-dns": "DNS (how website names are looked up)",
    "settings-dns-help": "Encrypted, for the in-game browser only. AdGuard blocks most ads and trackers (not YouTube ads).",
    "settings-dns-custom": "Custom: {0}",
    "settings-dns-now": "DNS now: {0}",
    "settings-ua": "Browser identity",
    "settings-ua-normal": "Normal (Chrome)",
    "settings-ua-firefox": "Firefox (can help with Google sign-in)",
    "settings-ua-help": "What websites are told you use. Needs a game restart.",
    "settings-size": "Picture size (bigger is sharper but slower)",
    "settings-rate": "Frame rate",
    "settings-sound": "Sound comes from the screen",
    "settings-max": "Most browsers running at once (each uses memory and CPU)",
    "settings-keep": "Keep playing when you walk away",
    "settings-safety": "Safety...",
    "safety-title": "In-Game Computer: browser safety",
    "safety-intro": "The computers run a real web browser on your PC (Chromium, without its usual sandbox). Pages other players open on a computer load in your game too, so on servers with people you don't know a harmful website could attack your PC. Choose how careful to be; you can change this later under Settings, Safety.",
    "safety-ask": "Ask before loading pages you didn't open yourself, or that pages jump to by themselves (recommended on servers). Pages you open in this game session and the sites below load straight away. Addresses on your own network (your router, localhost) only ever load when you type them yourself.",
    "safety-safe-servers": "Safe mode when you play with others (recommended): pages run JavaScript without its JIT compiler. They are slower and a few sites that need WebAssembly won't work, but many real attacks on the browser stop working.",
    "safety-safe": "Safe mode in single player too.",
    "safety-short": "Block short links (bit.ly, tinyurl and the like): they hide where a link really goes.",
    "safety-single": "In single player, trust everything (no asking). Not while the world is open to other players.",
    "safety-trusted": "Always load these sites (comma separated):",
    "safety-allowed": "Websites allowed on this world (comma separated, empty = all):",
    "safety-allowed-server": "Server owners can limit which websites computers may show with AllowedHosts in ModConfig/ingamecomputer.json.",
    "safety-save": "Save",
    "error-notallowed": "This server only allows certain websites on computers",
    "error-toofar": "You are too far away from this computer",
    "error-settings": "The computer settings of this world or server have a typing mistake, so pages can't be changed until that is fixed",
    "error-toolong": "That address is too long to open on a computer",
    "error-badlink": "That link can't be opened: its address is broken or far too long",
    "settings-unreadable": "In-Game Computer: ModConfig/{0} has a typing mistake, so careful settings are used for now. Your file was not changed: fix it, then join the world again.",
    "settings-kept": "In-Game Computer: your old settings file could not be read. It was kept as {0} before the new settings were saved.",
    "settings-notsaved": "In-Game Computer: the settings were not saved, because your old settings file could not be copied first.",
    "settings-allowed-notsaved": "In-Game Computer: the allowed websites were not saved. Check ModConfig/{0} for a typing mistake.",
    "settings-restart": "Restart the game to change the browser identity.",
    "status-disabled": "The web browser is turned off (EnableBrowser in ModConfig/ingamecomputer-client.json)",
    "status-starting": "Starting the screen...",
    "status-loading": "Loading...",
    "sounds-title": "Sounds",
    "sounds-play": "Play",
    "sounds-search": "Search sounds",
    "sounds-none": "No sounds match",
    "sounds-count": "{0} shown of {1} sounds",
    "error-badurl": "That address can't be opened on a computer",
    "error-blocked": "This server doesn't allow that website",
    "info-showing": "Showing: {0}",
    "info-volume": "Volume: {0}%",
    "engine-heldback": "In-Game Computer: the web browser did not finish starting last time, so screens stay off for now. Open a computer to try again.",
})

# ---------------------------------------------------------------- textures
rng = random.Random(8072)


def noisy(path, base, amount, size=32, draw=None):
    img = Image.new("RGBA", (size, size))
    px = img.load()
    for y in range(size):
        for x in range(size):
            n = rng.randint(-amount, amount)
            px[x, y] = tuple(max(0, min(255, c + n)) for c in base) + (255,)
    if draw:
        draw(img)
    p = os.path.join(A, "textures", path)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    img.save(p)


noisy("block/case.png", (52, 55, 60), 4)
noisy("block/stand.png", (120, 124, 130), 6)


def screen(img):
    d = ImageDraw.Draw(img)
    for y in range(32):
        for x in range(32):
            r, g, b, a = img.getpixel((x, y))
            glare = max(0, 18 - abs((x - y) - 6) * 3)
            img.putpixel((x, y), (min(255, r + glare), min(255, g + glare), min(255, b + glare), 255))


noisy("block/screen.png", (14, 18, 26), 2, draw=screen)


def keys(img):
    d = ImageDraw.Draw(img)
    for row in range(4):
        for col in range(10):
            x0, y0 = 1 + col * 3, 2 + row * 7
            d.rectangle([x0, y0, x0 + 1, y0 + 4], fill=(196, 200, 206, 255))
    d.rectangle([7, 23, 24, 28], fill=(196, 200, 206, 255))


noisy("block/keys.png", (40, 42, 46), 3, draw=keys)
noisy("block/led.png", (60, 220, 90), 10)

# ---------------------------------------------------------------- mod icon
icon = Image.new("RGBA", (128, 128), (0, 0, 0, 0))
d = ImageDraw.Draw(icon)
d.rounded_rectangle([6, 14, 122, 90], radius=8, fill=(48, 52, 58, 255))
d.rectangle([14, 21, 114, 82], fill=(24, 70, 140, 255))
# a little web page: header bar, title, text lines and a play button
d.rectangle([14, 21, 114, 31], fill=(235, 238, 242, 255))
d.ellipse([18, 23, 24, 29], fill=(220, 80, 70, 255))
d.rounded_rectangle([28, 24, 108, 28], radius=2, fill=(190, 196, 205, 255))
for i, w in enumerate([70, 55, 64]):
    d.rectangle([22, 40 + i * 9, 22 + w, 44 + i * 9], fill=(170, 200, 240, 255))
d.ellipse([82, 52, 106, 76], fill=(240, 240, 240, 255))
d.polygon([(90, 57), (90, 71), (101, 64)], fill=(220, 60, 60, 255))
d.rectangle([56, 90, 72, 104], fill=(110, 114, 120, 255))
d.rounded_rectangle([38, 104, 90, 112], radius=3, fill=(110, 114, 120, 255))
# sound waves
for r in (10, 18):
    d.arc([112 - r, 40 - r, 112 + r, 40 + r], -40, 40, fill=(250, 210, 80, 255), width=3)
icon.save(os.path.join(root, "modicon.png"))
print("assets generated")
