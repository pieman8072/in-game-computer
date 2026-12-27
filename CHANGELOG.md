# Changelog

All notable changes to In-Game Computer. Each section becomes the GitHub release notes and the Mod DB changelog.

## [1.3.6] - 2026-12-27

### Security
- **A page that jumps to an unknown site by itself now asks first, also while you have the window open.** Links you click still go anywhere, and sign-in pages may still forward for a few seconds after you clicked or typed.
- **A click can no longer allow a page you haven't seen.** When someone opened another page just as you clicked, that click could allow the new site. The question now has to be on the screen for a second first, and only a left click in the window (or a touch on the front of a wall) answers it.
- **Names that lead to your home network are caught.** An ordinary looking name can be set to lead to your router or your own PC. The name of every page you didn't open yourself is now looked up before anything is asked of it; if it leads to your network, or can't be looked up within 4 seconds, the page isn't opened.
- **Settings files with a typing mistake are handled carefully.** Your file is never replaced without keeping a copy (`.bak`), and nothing you had switched off comes on: until the file is fixed no site is trusted. If a server's file can't be read and may hold allowed or blocked websites, computers there don't change pages until it is fixed (the server log says so).
- Computers can only be used from up to 16 blocks away, and the window closes when you go further. The server also limits how fast one player can change pages and volume.

### Fixed
- After "This page could not be opened", pressing Go on the same address, Home or the reload button tries again. The reload after a DNS change does too.
- Sites you removed from the trusted list no longer come back when you restart the game.
- Searches with a colon in them, like `site:reddit.com vintage story`, are searched for instead of refused.
- Links and sign-in pages with very long addresses open. Such a page stays on your own screen, because it is too long to share.
- When a server doesn't allow a page you followed a link to, your screen goes back to the page everyone else sees.
- Two quick page changes on a server no longer throw you back to the first page.
- Leaving the world while the browser engine is downloading no longer leaves it stuck. If the download fails or stops, open the computer again to retry.
- Signing in to a site and quitting the game right away keeps the login.
- When page sound goes to your speakers, a computer at volume 0 or out of range stays silent. It could be heard again as soon as it opened another page.
- New computers no longer show the home page on servers that don't allow it. They start empty.
- Dragging the volume slider no longer redraws the computer or wall for everyone at every step.
- Screens of different sizes on the same site no longer keep changing each other's text size: they share the size of the one you use.
- A browser helper with missing or damaged files is unpacked again.

## [1.3.5] - 2026-12-24

### Fixed
- **Browser identity "Firefox" hides the browser's real name again.** In 1.3.4 the browser said it was Firefox in one place (its User-Agent) but still named itself Chromium in a second place websites can read (Chromium's "client hints"), because the newer Chromium no longer has the switch that turned those off. A site that compares the two can tell, and that may be enough for Google's sign-in to refuse the browser. The hints are now taken off every request and hidden from page scripts, as they were before 1.3.4.

## [1.3.4] - 2026-12-24

A security update. Nothing about how you use the computers changes, apart from a few more pages asking before they load.

### Security
- **Your game now decides by itself which pages load.** Until now a page loaded without asking when the server said that you had opened it, or that nobody had (the home page), and a modified server could say that about any page. Now a page loads without asking only if you asked for that exact address yourself since you started the game (typed it, pressed Home, or browsed there from such a page), if its site is on your trusted list, or if you already allowed its site with a click. The name in "Player opened site" is still shown, but nothing is decided by it any more.
- **Only web pages can load.** Your game checks every address the server sends, and only `http://` and `https://` addresses reach the browser. Anything else (files on your PC, the browser's internal pages, links that start other programs) shows "This address can't be shown". Before, only the server checked this.
- **Addresses on your own PC or home network never load because someone else picked them** (`localhost`, `192.168.x.x`, your router and the like), not even with a click: they load when you type them yourself or put them on your trusted list. A page you didn't open can't send your browser there by itself either (redirects, scripts). And pages from the internet can't fetch things from a program on your PC or a device on your network, or show one in a frame.
- **Newer browser engine: Chromium 154** (October 2026) instead of 120 (December 2023), which brings almost three years of security fixes. The mod downloads it once (about 175 MB on Windows, 135 MB on Linux) and removes the old one. **Screens stay dark after updating until you open a computer once:** that starts the download.
- **The engine download is checked.** The file must have exactly the size and SHA-512 fingerprint built into the mod; if not, nothing is installed.
- **Safe mode is now on by default whenever other players can put pages on your screens**: on servers, and in single-player worlds you opened to other players (Open to LAN). It's the new **Safe mode on servers** switch under Settings, Safety. In safe mode JavaScript runs without its JIT compiler, which many real attacks on Chromium rely on. Pages are a bit slower and sites that need WebAssembly (some browser games and emulators) don't work; turn the switch off on servers where you trust everyone.
- Safe mode now switches right away, without restarting the game: the pages that are open reload.
- Websites asking for your location, notifications, clipboard, camera, microphone or similar are always told no, and downloads never start. There is nobody to ask on a screen in a game.

### Changed
- Pages that are on a computer from before you started the game ask before loading again, even if you put them there yourself (your game can no longer take the server's word for that). One click allows that site until you close the game; sites on your trusted list load as before. In single player everything still loads without asking, unless the world is open to other players.
- If the game closed unexpectedly while the browser was starting, screens don't start it by themselves the next time; opening a computer does. This keeps a browser that crashes the game from doing it on every world load.
- Two games running at once on one PC no longer share one browser profile: the second one gets its own (`profile-2`), with its own logins.
- **You'll have to log in to websites again after this update.** Chromium 154 can't read logins saved by a browser as old as 120. Other things sites saved on your PC are kept.

### Fixed
- A server's `BlockedHosts` and `AllowedHosts` could be sidestepped by spelling an address in an unusual way (for example with full-width letters). Addresses are now stored and compared in one plain spelling.

## [1.3.3] - 2026-12-09

### Fixed
- The computer window's page stopped updating when the screen itself was behind you or far away (frames were only copied for screens in view). The window now always gets new frames.
- Looking away from a touch-screen wall and back at the same spot didn't move the page's pointer again.
- A page waiting for your OK didn't load when you then opened the same address yourself (only who opened it changed, not the address). Opening the address a screen already shows now also records you as the one who opened it.

## [1.3.2] - 2026-12-03

### Fixed
- Long labels in the Settings and Safety windows ran into the next row. Each label now gets the room its wrapped text needs (also with other GUI scales and languages), and the Settings window is a bit wider.

## [1.3.1] - 2026-12-03

### Fixed
- Pages set on computers before 1.3.0 have no record of who opened them; they now count as opened by someone else (they ask first) instead of loading like the server's home page.

## [1.3.0] - 2026-12-03

### Added
- **Browser safety.** The computers run a real Chromium browser (version 120, without Chromium's usual sandbox) on every nearby player's PC, so on servers with people you don't know, a harmful page opened by someone else could attack your PC. About 45 seconds after you first load a world (so it doesn't slow the start), a **safety window** asks how careful to be. It's also under Settings, **Safety...**:
  - **Ask before loading pages other players open** (on by default). Their pages show "Player opened site: click to load" until you click the page or right-click the screen. Your own pages, the server's home page and trusted sites load straight away. Every page change is checked too, so a trusted page can't redirect you somewhere else without asking.
  - **Trusted sites** that always load (default: youtube.com, duckduckgo.com, wikipedia.org).
  - **Block short links** (bit.ly, tinyurl and the like; on by default): they hide where a link really goes.
  - **Safe mode**: JavaScript runs without its JIT compiler. Pages are slower, but most real attacks on Chromium stop working. Needs a game restart.
  - **In single player, trust everything** (on by default).
  - **Allowed websites**: in single player you can set the websites this world allows. Server owners: `AllowedHosts` in `ModConfig/ingamecomputer.json` (empty = all).
- The server remembers who opened each page, so screens can say who did.

### Changed
- Screens start at most one new browser every half second, so placing lots of computers doesn't stall the game.

## [1.2.1] - 2026-12-03

### Added
- **Screens keep playing when you walk away** (Settings, on by default): a running browser no longer closes when you leave its range; the video carries on and its sound fades out. It stops when its chunk unloads or nearer screens need its slot. Far-away or out-of-view screens don't spend time updating their picture.
- **Most browsers running at once** in Settings (1 to 12, default 4; also `MaxActiveScreens` in the client config). The farthest ones stop first.
- **Page zoom** in Settings (text and buttons on websites, like Ctrl +/- in a browser): Automatic, or 50 % to 300 %. Automatic is the new default: it grows with the picture size, so at 2560 x 1440 pages look like they do at 720p, just much sharper, instead of tiny text.

## [1.2.0] - 2026-12-03

### Added
- **Touch screen panels you can join into a big screen.** Place panels next to each other on a wall (facing the same way, filling a rectangle, up to 32 x 32) and they become one big screen running one browser. Each panel is a thin plate, so they sit flat against a wall.
  - Right-click the screen to touch the page (a click right where you point). Looking at it moves the page's pointer, so hover menus and video controls work.
  - Sneak + right-click opens the computer window for the whole screen (address bar, keyboard, scrolling, volume, Sounds, Settings).
  - New panels show what the wall already shows; changing the page or volume on any panel changes the whole wall.
  - Looking at a panel tells you the screen's size, or that the panels don't fill a rectangle yet.
  - Recipe: glass, a copper ingot and an iron plate (in a column) make 2 panels.
- Settings: **picture detail** for touch-screen walls (pixels per block). Walls bigger than 2560 x 1440 pixels share them out.

### Changed
- The window's page area takes the shape of the screen it shows (wide or tall walls aren't squashed into 16:9).

## [1.1.0] - 2026-12-03

### Added
- **Settings button** in the computer window. It opens your own browser settings beside it (they're for you only and saved on your PC):
  - **DNS:** your PC's normal DNS, Cloudflare, Cloudflare blocking malware, Cloudflare blocking malware + adult sites, or **AdGuard, which blocks most ads and trackers** (not YouTube ads). Encrypted, only for the in-game browser, and it switches right away.
  - **Browser identity:** normal or Firefox (can help with Google sign-in; needs a game restart).
  - **Picture size** (720p up to 1440p) and **frame rate** (15, 30 or 60 fps), applied right away.
  - **Page sound from the screen in the world** on or off.
- `"Dns"` in `ModConfig/ingamecomputer-client.json` also takes your own DNS-over-HTTPS address.

### Changed
- README: a Privacy section on what is and isn't shared with the server and other players.

## [1.0.13] - 2026-12-03

### Fixed
- **Computer sound stopped for good after changing sound settings** (e.g. turning directional audio off and on). The game restarts its sound system then; the computer's in-world sound now notices and starts again.

## [1.0.12] - 2026-12-03

### Fixed
- **Video and sound out of sync.** In-world page sound could fall up to a second behind the picture (every game hitch added delay that never went away). The sound queue is now kept to about a tenth of a second and late sound is skipped, so sound catches up with the video by itself.

## [1.0.11] - 2026-12-03

### Changed
- Firefox mode now claims the current Firefox version (worked out from the date) instead of a fixed, ageing one, so sites don't see an out-of-date browser.
- `.igc useragent` on its own now also says what the running browser claims to be, so you can tell whether a restart is still needed.

## [1.0.10] - 2026-12-02

### Added
- **Firefox mode for Google sign-in.** Google refuses sign-ins from browsers built into other programs ("This browser or app may not be secure"). Type `.igc useragent firefox` in chat and restart the game: the browser then tells websites it is Firefox, which sometimes gets past that block. Google can still detect it, so it may not work. `.igc useragent normal` switches back. Also in `ModConfig/ingamecomputer-client.json` as `"UserAgent": "firefox"`.

### Changed
- Notes for future development (repo only).

## [1.0.9] - 2026-12-02

### Fixed
- **Websites still crashed on some Windows PCs.** The page helper program had a newer Windows security feature (CET shadow stacks) switched on, which Chromium's page renderer doesn't support; on CPUs that have it (e.g. Ryzen 5000 and newer) every page crashed. It's now switched off for the helper, like in Chrome itself.

### Changed
- If a browser helper process crashes, the client log now says how (its exit code).

## [1.0.8] - 2026-12-02

### Fixed
- **Websites crashed and froze on Windows.** The part of Chromium that runs a page kept crashing on real websites (the client log showed "page renderer ... stopped (ProcessCrashed)" every second), so pages froze and didn't react to clicks or typing. Its helper program now gets the memory for deep JavaScript that Chrome itself gives it.

## [1.0.7] - 2026-12-02

### Fixed
- **Pages still froze in game.** A computer's page could restart a few seconds after you came near it, and the second start froze on its first picture. The page no longer restarts when the game briefly reloads the area, and if the browser part that draws a page ever stops, the page reloads by itself (and says so in the client log).

## [1.0.6] - 2026-12-02

### Fixed
- **Pages froze with Windows display scaling.** With display scaling above 100 % (125 %, 150 %...), Chromium drew the page bigger than the screen expected and every new picture was thrown away, so only the first one or two ever showed. Pages now draw at the screen's own size, and a picture of another size is scaled to fit instead of being dropped.
- **A computer's page sometimes restarted** a few seconds after you came near it. The screen now keeps its page when the game reloads the computer's data.

## [1.0.5] - 2026-12-02

### Fixed
- **Pages still froze in game on Windows.** Chromium thought its screen was hidden behind the game window and stopped drawing it, so clicks, typing and videos didn't show until a new page loaded. It now always draws.
- **Mirrored picture on the computer in the world.** The page on the monitor was flipped left to right.

## [1.0.4] - 2026-12-02

### Fixed
- **Pages froze after loading.** Clicks and typing reached the page, but the screen only updated when a new page loaded, so typing into a search box, hovering, menus and videos never showed. The screen now updates continuously.

## [1.0.3] - 2026-12-02

### Fixed
- **Sound from the screen.** On Windows the mod picked the wrong file when looking for the game's sound system, so page sound fell back to your speakers. It now finds the right one, so sound comes from the computer and fades with distance.

### Changed
- **Clicks on the page are written to the client log** (the first few each time the window opens), to track down why clicks on websites don't work for some players.

## [1.0.2] - 2026-12-02

### Fixed
- **Clicking and typing on websites.** The page in the computer's window didn't react to the mouse or keyboard. It is now a proper part of the window: click into the page and it takes your clicks, scrolling and typing (click the address bar to type there instead).

## [1.0.1] - 2026-12-02

### Fixed
- **Blank white screen.** Pages loaded (their title showed under the window) but the screen stayed white, in the window and in the world, so there was nothing to click. Each new picture of the page is now written straight into the screen's texture.
- **Creative menu tab name.** The mod's tab showed "tabname-ingamecomputer" instead of "In-Game Computer".

## [1.0.0] - 2026-12-02

### Added
- **Computer block with a real web browser.** Place it and its screen shows a live web page in the world (Chromium, the engine inside Chrome). Everyone nearby sees the same page.
- **Use it full size.** Right-click the computer to open its window: address bar (type an address or a search), back, forward, reload and home buttons, and the live page. Click into the page to use your mouse and keyboard on it; Escape closes the window.
- **Sound from the screen.** Videos and music play from the computer itself: louder as you walk closer, quieter as you walk away, and from the screen's direction. Each computer has its own volume slider.
- **Sounds app.** The Sounds button lists every sound in the game (and in your other mods). Pick one and press Play to play it from the computer for everyone nearby.
- **Downloads the browser engine on first use.** The first time you open a computer, the mod downloads Chromium (about 100-150 MB, only once) and shows progress in the window.
- **Server settings** in `ModConfig/ingamecomputer.json`: home page, search site, blocked websites and how far the Sounds app carries. **Your own settings** in `ModConfig/ingamecomputer-client.json`: turn the browser off, screen range, how many screens run at once, picture size, frame rate and volume.
- Crafted from 3 glass, 2 copper ingots, a rusty gear and 3 iron plates. Also in the creative menu under its own In-Game Computer tab.
