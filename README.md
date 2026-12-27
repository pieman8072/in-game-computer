# In-Game Computer

A computer for Vintage Story with a **real web browser** on its screen, in the spirit of the WebDisplays mod for Minecraft.

- **A live screen in the world.** Place a computer and its monitor shows a real website. Everyone near it sees the same page.
- **Use it full size.** Right-click the computer to open its window: type an address (or anything to search for), use back, forward, reload and home, and click into the page to use it with your mouse and keyboard. Escape closes the window.
- **Sound comes from the computer.** Videos and music play from the screen's position: walk away and it fades, turn around and it moves to your other ear. Each computer has its own volume.
- **Sounds app.** Press **Sounds** to search every sound in the game (and your other mods) and play it from the computer for everyone nearby.

## Getting a computer
Craft it from 3 glass (top row), copper ingot, rusty gear, copper ingot (middle row) and 3 iron plates (bottom row), or take it from the creative menu (In-Game Computer tab). It turns to face you when you place it.

## Touch screens
Touch screen panels join into one big screen: place them next to each other on a wall, facing the same way, so they fill a rectangle (up to 32 x 32 panels).
- Right-click the screen to touch the page right where you point; looking at it moves the page's pointer.
- Sneak + right-click opens the window for the whole screen (address bar, keyboard, scrolling, volume, Sounds, Settings).
- The whole wall shows one page and plays its sound; changing it on any panel changes all of them.
- Recipe: glass, a copper ingot and an iron plate in a column make 2 panels.

## The first time
The browser is Chromium, the engine inside Google Chrome. It is too big to ship inside the mod, so **the first time you open a computer the mod downloads it** (about 175 MB on Windows, 135 MB on Linux, from nuget.org, only once) and shows progress in the window. The download must match the size and SHA-512 fingerprint built into the mod, or nothing is installed. After that, screens start on their own when you walk up to them. When a mod update brings a newer engine, it is downloaded the same way the next time you open a computer, and the old one is removed.

Works on **64-bit Windows and Linux**. Not on macOS yet. Needs the .NET 10 runtime Vintage Story 1.22 already needs.

## Good to know
- Each player's game runs its own copy of the page: everyone sees the same address, but not the same scroll position or video time. The page follows whoever uses the computer.
- Logins and cookies are kept on your own computer only; see **Privacy** below.
- Chromium here has the free codecs only: YouTube and most sites work; a few sites that need H.264 video (e.g. Twitch) may not play.
- You can use a computer or wall from up to 16 blocks away.
- Addresses longer than 2048 characters (some sign-in pages) open on your own screen only; the others keep seeing the page before it.
- Screens more than 24 blocks away switch off, and at most 4 run at once (nearest first). Both can be changed.

## Safety: read this before using it on a public server
The computers run a real Chromium browser (version 154, without Chromium's usual sandbox) on every nearby player's PC. A page one player opens is offered to everyone nearby, so a harmful website opened by someone you don't know could attack your PC through a browser bug. The server only ever tells your game an address; **your game decides by itself what to do with it**:
- **Only web pages load** (`http://` and `https://`). Files on your PC, the browser's internal pages and links that start other programs are refused, whatever a server sends.
- **Ask before loading pages you didn't open** (on by default): a page loads without asking only if you asked for that address yourself since you started the game (typed it, pressed Home, or browsed there from such a page), if its site is on your trusted list, or if you already allowed its site with a click. Everything else waits until you click it (the question must have been on the screen for a second), and every page change by a script or redirect is checked the same way. While you use a screen, links you click go anywhere, and a page may forward you for a few seconds after a click, as sign-in pages do. The name in "Player opened site" is only shown; nothing is decided by it.
- **Addresses on your own PC or home network** (`localhost`, `192.168.x.x`, your router and the like) never load because someone else picked them, not even with a click. They load when you type them yourself or put them on your trusted list. The name of a page you didn't open is looked up first (at most 4 seconds; the screen keeps what it shows meanwhile), and the page isn't opened if the name leads to your network or can't be looked up. A name that changes where it leads in the very moment after that check can't be caught. Pages from the internet also can't fetch things from, or show in a frame, a program on your PC or a device on your network.
- **Safe mode on servers** (on by default): whenever other players can put pages on your screens (a server, or a single-player world you opened to other players with Open to LAN), JavaScript runs without its JIT compiler, which many real attacks on Chromium rely on. Pages are a bit slower and sites that need WebAssembly don't work; turn it off on servers where you trust everyone. **Safe mode** (off by default) does the same everywhere, single player included. Both switch right away.
- **Block short links** (on by default) and **trusted sites** (default: youtube.com, duckduckgo.com, wikipedia.org).
- Websites asking for your location, notifications, clipboard, camera or microphone are always told no, and downloads never start.
- In single player everything is trusted by default (not while the world is open to other players).
- **Server owners** can allow only certain websites: `AllowedHosts` in `ModConfig/ingamecomputer.json` (e.g. `["youtube.com"]`), or block some with `BlockedHosts`. Set `HomePage` to an allowed site too, or new computers start empty. If the file has a typing mistake and may hold such a list, computers don't change pages until it is fixed (see the server log). These keep your world tidy; players' games don't rely on them.

You choose these in a window that appears about 45 seconds after you first load a world, and later under Settings, **Safety...**. None of this makes an unknown website safe: it limits who can put one in front of you and what it can reach. On a server you don't trust, keep the defaults, or turn the browser off (`EnableBrowser: false`).

## Privacy: what is and isn't shared

**Shared with the server and every player near the computer:**
- The web address the computer is on (the full address, including anything after `?` or `#`).
- The computer's volume, and sounds played from the Sounds app.
- The server saves the address and volume with the world.

**Never leaves your own PC:**
- Your logins, cookies, passwords you type, site data and browsing history. They're kept in `VintagestoryData/ingamecomputer/profile` on your PC. The server and other players never get them.
- What the page looks like for you. Each player's game loads the address with its own browser, so if you're logged in to a site, other players load the same address and see it logged out, or logged in as themselves.
- What you type into a page, your scrolling and your clicks. Only the address changes when a click opens a new page.

**Good to know:**
- Your logins work on every computer, in every world and on every server you play on, because there's one profile per PC. To log out of everything, close the game and delete the `profile` folder.
- A few sites put private things in the address itself (for example password-reset links, private share links or one-time codes). Don't open those on a computer other players are near: they'd get the same address.
- The mod downloads the Chromium browser engine once, from nuget.org. Websites you visit see your own internet connection, like any browser.

## Settings
The **Settings** button in the computer window changes your own browser settings (DNS with optional ad blocking, browser identity, picture size, frame rate, in-world sound). They're also in the files below.

**Server** (`ModConfig/ingamecomputer.json`):
- `AllowedHosts`: if not empty, computers may only show these sites (and their subdomains).
- `HomePage`: what new computers and the Home button open (default DuckDuckGo). With `AllowedHosts`, pick a site that is on it.
- `SearchUrl`: where address-bar text that isn't an address is searched.
- `BlockedHosts`: websites no computer may open, e.g. `["example.com"]` (also blocks `www.example.com`).
- `SoundRange`: how far the Sounds app carries (blocks).

**Your game** (`ModConfig/ingamecomputer-client.json`):
- `EnableBrowser`: `false` turns the browser off completely (screens stay dark, nothing is downloaded).
- `ScreenRange`, `MaxActiveScreens`: how far away and how many screens run a browser at once.
- `ScreenWidth`, `ScreenHeight`, `FrameRate`: picture size and smoothness (default 1280 x 720 at 30 fps).
- `KeepRunning`: `true` (default) keeps a running screen playing after you walk away (sound fades out); `false` stops it beyond `ScreenRange`.
- `PageZoom`: text and button size on websites in percent; `0` (default) grows it with the picture size.
- `ScreenPixelsPerBlock`: picture detail on touch-screen walls (default 360; walls bigger than 2560 x 1440 pixels get less).
- `InWorldSound`: `true` plays page sound from the screen in the world; `false` plays it through your speakers (muted when you're far away).
- `SoundRange`, `Volume`: how far page sound carries and how loud it is overall.
- `Dns`: `""` (your PC's DNS), `"cloudflare"`, `"cloudflare-malware"`, `"cloudflare-family"`, `"adguard"` (blocks ads and trackers) or your own `https://` DNS-over-HTTPS address.
- Safety: `AskBeforeOthersPages`, `TrustedHosts`, `BlockLinkShorteners`, `SafeModeOnServers`, `SafeMode`, `TrustAllInSinglePlayer` (see **Safety** above).
- `UserAgent`: `"firefox"` makes the browser say it is Firefox, which sometimes gets past Google's sign-in block for embedded browsers (or type `.igc useragent firefox` in chat). Restart the game after changing it.

If one of these files has a typing mistake, the mod uses careful settings and tells you (the server in its log). Your file stays as it is; if you change a setting in the game before fixing it, the old file is kept as `.bak`.

## Installing
Drop the zip, still zipped, into the `Mods` folder on the server and on every player's game.

## If something goes wrong
Keep the **Vintage Doctor** mod installed while testing. Press **Ctrl+Shift+D** or run `/doctor mod ingamecomputer`, then **Copy this for a report**. The browser engine writes its own log to `VintagestoryData/ingamecomputer/chromium.log`.

## Credits
- Browser engine: [Chromium Embedded Framework](https://github.com/chromiumembedded/cef) (BSD licence), downloaded at first use: on Windows the package the CefSharp project publishes on nuget.org, on Linux the one Space Wizards Federation publishes there.
- .NET bindings: [CefGlue](https://github.com/space-wizards/cefglue) by Xilium, in the version Space Wizards Federation keeps up to date for Space Station 14 (MIT licence, see `LICENSE-CefGlue.txt` in the mod zip).
- Inspired by WebDisplays for Minecraft (ideas only; no code or art from it).
