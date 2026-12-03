# In-Game Computer: notes for Claude sessions

Follows the project's `claude/mod-workflow.md`. Mod id `ingamecomputer`, repo `pieman8072/in-game-computer` (private).
A computer block whose screen runs a real Chromium browser (like WebDisplays + MCEF for Minecraft).

## Layout
- `src/Browser/` (**no Vintage Story references**, also compiled into the CI browser test):
  - `CefEnvironment.cs`: the one CEF runtime per process. `Begin()` downloads the CEF native package from nuget.org
    (`chromiumembeddedframework.runtime.win-x64` / `cef.redist.linux64`, version `CefVersion` = 120.1.8) into
    `VintagestoryData/ingamecomputer/cef-<ver>-<rid>/`, unpacks the helper, then initialises CEF **on the game's main
    thread** (via `EnqueueMainThreadTask`). CEF can't be started twice in a process: it is never shut down on world
    leave. `MultiThreadedMessageLoop = true` on both platforms (no pumping). Flags in `CefFlags`: no GPU (software
    compositing so Chromium never touches the game's GL context), autoplay without a gesture, CefGlue's YouTube fix. `UserAgentMode` "firefox" (client config `UserAgent`, `.igc useragent`):
    Firefox UA + `UserAgentClientHint` disabled, a Google sign-in workaround (Google blocks CEF); CI's Windows harness runs in it.
    `DnsMode`/`ApplyDns`: DNS over HTTPS via global prefs `dns_over_https.mode/templates` (CefPreferenceManager, UI thread,
    first in `OnContextInitialized`); live switchable; harness checks AdGuard blocks an ad server.
    `libcef` is resolved with `NativeLibrary.SetDllImportResolver` on our assembly (CefGlue is compiled into our DLL),
    which also routes our OpenAL imports (`NativeResolvers.Extra`). Only one resolver per assembly is allowed.
  - `WebBrowser.cs`: one off-screen browser. `OnPaint` copies BGRA into `int[]` (popups composited on top);
    `TakeFrame` hands it to the game. Popups/new windows open in the same browser; JS dialogs and context menus are
    suppressed; load errors show a data: error page. `AudioCapture` turns CEF's planar float PCM into 16-bit stereo
    chunks (max ~1 s queued). Setting a `CefAudioHandler` makes CEF stop playing to the speakers itself.
  - `KeyMap.cs`: GlKeys numbers → Windows VK codes (CEF wants VK on all platforms); Enter also sends Char '\r'.
    `UrlRules.Normalize`: address-bar text → URL (adds https://, search otherwise, refuses file:/javascript:/data:/chrome:).
- `helper/`: the CEF subprocess (`IngameComputer.CefHelper`), framework-dependent net10.0, built for win-x64 and
  linux-x64 by `tools/build_helpers.sh`, zipped and **embedded in the mod DLL** (`ingamecomputer.cefhelper-<rid>.zip`),
  unpacked to `VintagestoryData/ingamecomputer/helper/<asm version>-<mvid>/`. The game passes `--igc-cef-dir` to every
  child via `OnBeforeChildProcessLaunch`. Windows: `DOTNET_ROOT` is set from the game's runtime dir so the helper
  finds .NET (VS 1.22 is framework-dependent on .NET 10 too).
- `external/cefglue/` (git-ignored): CefGlue sources (MIT) at a pinned commit, fetched by `tools/fetch_cefglue.sh`,
  each file prefixed with `#pragma warning disable`. Run it before any local build.
- VS side: `BlockComputer` (variant `side` = way the screen faces, placed facing the player, `FacingTowards`),
  `BlockEntityComputer` (server owns `Url` + `Volume`, BE packets 1001 navigate / 1002 volume / 1003 play sound,
  claims checked, `TrySetUrl` applies `UrlRules` + `BlockedHosts`), `ScreenManager` (client: sessions for the nearest
  `MaxActiveScreens` computers within `ScreenRange`; the window's computer always; one Opaque renderer draws each
  texture on a quad with the standard shader like vanilla `BlockEntitySignRenderer`; engine auto-starts only if already
  downloaded, otherwise on first window open), `ScreenSession` (browser + `LoadedTexture` via
  `LoadOrUpdateTextureFromBgra` + `WorldAudio`), `WorldAudio` (P/Invoke into **the game's own OpenAL module** found in
  `Process.Modules`, current context check; mono mix-down so OpenAL positions it; relative source placed with the camera
  view matrix; distance fade in the gain, rolloff 0; latency capped: ~0.1 s queued in OpenAL, waiting sound beyond 0.05 s dropped, since
  Chromium syncs video as if sound plays instantly; recreated when the game's OpenAL context changes
  (toggling directional audio makes a new one; `WorldAudio.StillValid`); fallback = CEF plays to speakers, muted beyond range),
  `GuiDialogComputer` (address bar etc.; page drawn with `Render2DTexture` at z 80; mouse/keys forwarded while the page
  has focus; `CaptureAllInputs` while focused), `GuiDialogComputerSettings` (per-player client settings, saved to the client config; size/fps/sound
  restart sessions via `ScreenManager.RestartScreens`), `GuiDialogComputerSounds` (all `sounds/*.ogg` assets, dropdown of 200 matches).
- Touch screens (1.2.0): `BlockScreen : BlockComputer` (thin plate at the back, `screen-{side}`, placement copies the facing
  of a panel it's placed beside), `BlockEntityScreen : BlockEntityComputer` (server copies Url/Volume to every joined panel:
  `Propagate` from `TrySetUrl`/`SetVolume`/`OnBlockPlaced`). `ScreenLayout.Find` = flood fill of same-facing panels in one
  plane; valid only as a filled rectangle <= 32x32; origin = bottom-left seen from the front (`Right(facing)`: N -X, S +X,
  E -Z, W +Z). The client turns every computer and every valid wall into a `DisplayInfo` (centre, size,
  members); sessions are keyed by origin pos and recreated when a wall's size changes. Right-click = click at the hit
  point (`DisplayInfo.ToPixel`), sneak+right-click = window; looking at a wall = MouseMove; a touched wall reports
  address changes for 60 s.
- Only the client whose window is open on a computer (or who touched a wall lately) reports address changes; others follow.
- Safety (1.3.0): server stores `OpenedBy` (player name, set before `TrySetUrl` so it syncs with the URL; "" = home page)
  and `AllowedHosts`. Client: `ScreenManager.MayLoad` (own/server pages, trusted/approved hosts, single player, ask off)
  decides whether `ScreenSession` loads a server URL or a data: notice (`PendingUrl`, click/touch = `Approve`);
  `MayNavigate` runs in `WebBrowser.NavigationFilter` = CEF `OnBeforeBrowse` (redirects too, CEF UI thread: only
  thread-safe reads) and refuses short links (`UrlRules.LinkShorteners`). Safe mode = `--js-flags=--jitless` (CI Linux
  harness runs in it: WebAssembly disappears). `GuiDialogComputerSafety` opens 45 s after the first `LevelFinalize`.
- Screen geometry (`ScreenGeometry`) must match `tools/gen_assets.py` (model faces north, screen 14 x 7.875 px,
  centre y 8.4375, front at z 6.9). Matrixf rotation for the +Z quad: S 0, E 90, N 180, W 270.
- `assets/` and `modicon.png` are **generated**: edit `tools/gen_assets.py`, run `python3 tools/gen_assets.py .`.

## CI (`build.yml`)
- `build`: fetch CefGlue, build helpers, build mod (`-warnaserror`), zip checks, server test + self-test (`src/SelfTest.cs`)
  with Vintage Doctor.
- `browser` (ubuntu under xvfb + windows): builds `harness/BrowserTest` (src/Browser + CefGlue), downloads CEF exactly
  like the mod (cached), starts it with the real helper and checks painting/BGRA, typing, backspace, Enter, click,
  wheel scroll, captured sound, target=_blank, example.com, error page, a second browser; screenshot `screen-<rid>.png`.
- `publish`: merges all results to `ci-results-<branch>`, releases (tag v<version>) only if both jobs passed.
- Not testable in CI: anything drawn in the game (in-world quad, window), OpenAL output in the game, VS key/mouse events.

## Lessons from the first in-game tests (1.0.1 - 1.0.9, Windows, Ryzen 5950X, many mods)
- `LoadOrUpdateTextureFromBgra` on an existing texture didn't show new frames: create once with it, then
  `BindTexture2d` + `glTexSubImage2D` via P/Invoke into the game's loaded `opengl32.dll`/`libGL.so` (`GlUpload`).
- Page input: the page is a `GuiElement` (`GuiElementBrowserView`) so the composer routes mouse/keys; overriding the
  dialog's mouse handlers didn't work.
- Native module lookup must match exact native names (`openal32.dll`, `soft_oal.dll`, `libopenal.so*`): the module list
  also holds managed `OpenTK.Audio.OpenAL.dll`.
- Never `enable-begin-frame-scheduling` (only navigation repaints without an external frame clock).
- **The real freeze: the helper exe crashed as renderer (ProcessCrashed every second) on the user's PC but never on CI.**
  Fixed by `<CETCompat>false</CETCompat>` in helper/CefHelper.csproj (.NET 9+ apphosts opt into CET shadow stacks; V8
  isn't compatible; only CPUs with CET, e.g. Ryzen 5000+, crash). Also 8 MiB stack (`tools/set_stack.py`, like Chrome).
  `OnRenderProcessTerminated` logs + reloads; `ScreenManager.WatchHelpers` logs helper exit codes (Windows).
- CI runners can't reproduce CPU-feature or display-scaling issues: ask for `client-main.log`; the window logs repaint
  counts and click diagnostics.
