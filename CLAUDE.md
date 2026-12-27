# In-Game Computer: notes for Claude sessions

Follows the project's `claude/mod-workflow.md`. Mod id `ingamecomputer`, repo `pieman8072/in-game-computer` (private).
A computer block whose screen runs a real Chromium browser (like WebDisplays + MCEF for Minecraft).

## Layout
- `src/Browser/` (**no Vintage Story references**, also compiled into the helper and the CI browser test):
  - `CefEnvironment.cs`: the one CEF runtime per process. `Begin()` downloads the engine package for `CefVersion`
    (154.0.34 = Chromium 154) from nuget.org into `VintagestoryData/ingamecomputer/cef-<ver>-<rid>/`
    (`PackagesFor(rid)`: Windows `chromiumembeddedframework.runtime.win-x64`, Linux `Robust.Natives.Cef.linux-x64`; each
    pinned by size and SHA-512, checked before anything is unpacked), removes older `cef-*` folders, unpacks the
    helper (`InstallHelper`: put together in a temp folder, `.complete` lists every file with its size), then waits in
    `Starting` until `StartWhenReady()` initialises CEF **on the game's main thread** (called every tick by whichever
    `ScreenManager` is alive: the world that started the download may be gone). CEF can't be started
    twice in a process: it is never shut down on world leave. `CanRetry` is true only for failures before
    `chromiumTouched`; opening a computer retries those (`Begin(again: true)`). Logins: no clean shutdown, so
    `SaveLoginsSoon` flushes the cookie store 2 s after page loads, `SaveLogins` when leaving a world. `MultiThreadedMessageLoop = true` (no pumping),
    `NoSandbox`, `DisableSignalHandlers` (Linux: the .NET runtime needs its own SIGSEGV/SIGCHLD handlers).
    - Chromium allows one running browser per profile folder: `LockProfile` takes `profile`, else `profile-2`... (two
      games on one PC), held with `in-use.lock`. Inside it Chromium always uses `Default`, whatever `CachePath`
      names. `MigrateOldProfile` (first start after CEF 120): renames the old `default` where the file system tells
      the two apart (Linux), so site data carries over. **Logins did not survive 120 -> 154**: Chromium only upgrades
      cookie databases one version back (`DoMigrateDatabaseSchema` in `sqlite_persistent_cookie_store.cc` handles
      v23 -> v24 only; older ones are emptied). Copying the old cookie key (`os_crypt.encrypted_key`, in the old
      engine's `LocalPrefs.json`, now `Local State`) was tried and makes no difference. Expect the same for big
      version jumps; small ones keep logins.
    - Crash guard: `engine-starting.txt` is written before `CefRuntime.Initialize` and removed after 20 s, on normal
      exit, or when starting throws. Still there at the next start = the process died while the engine started;
      `ScreenManager.HeldBackAfterCrash` then doesn't auto-start it (opening a computer still does).
    - Safe mode (`--js-flags=--jitless`) is a start-up flag of each page (renderer) process, added per launch in
      `OnChildLaunch`. Switching while running (`SetSafeMode`): a number in `<profile>/page-generation.txt` goes up;
      every page process got `--igc-page-file`/`--igc-page-gen` and ends itself when the number differs (helper
      `FollowPages`, polls every 250 ms; this also catches Chromium's spare renderer). `OnRenderProcessTerminated`
      reloads; new browsers and reloads wait `PageHoldMs` (750 ms) so they don't start in a process that is leaving.
      Chromium's task manager (`CefTaskManager`) was tried first: it only lists processes while it is being watched
      (a new one starts empty), and watching it costs CPU every second.
    - Flags in `CefFlags`: no GPU (software compositing so Chromium never touches the game's GL context), autoplay
      without a gesture, `no-zygote` on Linux (every child runs the helper's `Main`). `UserAgentMode` "firefox" (client
      config `UserAgent`, `.igc useragent`): a Google sign-in workaround (Google blocks CEF); CI's Windows harness runs
      in it. It is the Firefox UA string **plus hiding Chromium's client hints**, which name Chromium whatever the UA
      says. `--disable-features=UserAgentClientHint` did that up to CEF 120; the feature is gone (1.3.4 shipped with
      the hints showing). Now: `WebBrowser.NoClientHints` (a `CefResourceRequestHandler`, Firefox mode only) removes
      the `Sec-CH-UA*` request headers; the helper gets `--igc-identity=firefox` and deletes
      `Navigator.prototype.userAgentData` in `OnContextCreated` (every page and frame); `UACHOverrideBlank` is enabled
      so what neither reaches (workers, service-worker requests) has empty hints instead of "Chromium".
    - Preferences set in `OnContextInitialized` (UI thread): DNS over HTTPS (`dns_over_https.mode/templates`, live
      switchable; harness checks AdGuard blocks an ad server) and `net.network_prediction_options` = 2. CEF attaches
      all of Chrome's tab helpers to off-screen browsers, and the loading predictor opened a connection to an address
      before `OnBeforeBrowse` could refuse it.
    - `libcef` is resolved with `NativeLibrary.SetDllImportResolver` on our assembly (CefGlue is compiled into our
      DLL), which also routes our OpenAL imports (`NativeResolvers.Extra`). Only one resolver per assembly is allowed.
  - `WebBrowser.cs`: one off-screen browser. `OnPaint` copies BGRA into `int[]` (popups composited on top);
    `TakeFrame` hands it to the game. JS dialogs and context menus are suppressed; load errors show a data: error
    page. `AudioCapture` turns CEF's planar float PCM into 16-bit stereo chunks (max ~1 s queued). Chromium unmutes a browser
    at every new page (`SoundContentSettingObserver`), so `StayMuted` repeats the mute after each. Setting a
    `CefAudioHandler` makes CEF stop playing to the speakers itself. What it refuses by itself, whatever the caller
    checked: addresses that aren't `UrlRules.IsBrowsable` (in `LoadUrl`, the first URL, `OnBeforeBrowse`,
    `OnBeforePopup`), downloads (`CanDownload` false), every permission prompt (`CefPermissionHandler`: also the
    local-network permission, which is how Chromium 154 stops a public page fetching from localhost/LAN), and frames
    on a public page that point at a local address (`UrlRules.IsLocalWebAddress`). New-window links load in the same
    browser, posted as a UI task rather than from inside `OnBeforePopup` (the Linux test failed once the old way;
    whether that or the test's click timing was the cause was not pinned down).
  - `UrlRules.cs`: `Canonical` (the one strict spelling of an http/https address: IDN and number tricks resolved, no
    user@, max 2048), `Normalize` (address-bar text to address or search), `Loadable`/`IsBrowsable`, `Host`,
    `IsLocalAddress` (loopback, private, link-local, CGNAT, single-label and router names; unparseable = local).
    `PageGate.cs`: the client's own decision what loads (`Judge` for an address from the server: Load / Ask /
    LocalOnly / Refuse; `MayNavigate` for page changes; own requests, trusted list, sites approved by click, `Alone`).
    `HostCheck.cs` (1.3.6): looks up the name of every main-page request that isn't the player's own or trusted, in
    `WebBrowser.PageRequests.OnBeforeResourceLoad` (`ContinueAsync`: the request is held, no thread waits, redirects
    come by again). Local or unknown (error, 4 s) = cancelled, `ScreenPage.NotOpened` shows a notice.
    `ScreenPage.cs` (1.3.6, was in `ScreenSession`): which page a screen shows; talks to `IPageBrowser`, so the
    checks run it with a made-up browser. Holds the notices (`NoticePage` sets its own title once painted; clicks count
    after 1 s of drawn frames), `SentAddresses` (the server repeats our own addresses: never load those again),
    `ClickWindow` (forwarding after a real click: 10 s per step, 30 s in all).
    `ScreenRules.cs`: `PacketLimit` (server, per player), `SharedZoom` (one zoom per site, the screen in use decides).
    `SettingsFile.cs`: what may be assumed about a settings file that doesn't parse. In doubt: the careful answer.
    `SafetyChecks.cs` / `ScreenChecks.cs`: pure-logic checks of all these, run by the server self-test and the CI harness.
  - `KeyMap.cs`: GlKeys numbers to Windows VK codes (CEF wants VK on all platforms); Enter also sends Char '\r'.
- `helper/`: the CEF subprocess (`IngameComputer.CefHelper`), framework-dependent net10.0, built for win-x64 and
  linux-x64 by `tools/build_helpers.sh`, zipped and **embedded in the mod DLL** (`ingamecomputer.cefhelper-<rid>.zip`),
  unpacked to `VintagestoryData/ingamecomputer/helper/<asm version>-<mvid>/`. The game passes `--igc-cef-dir` and
  `--igc-parent` (its pid: the helper leaves 3 s after the game does) to every child via `OnBeforeChildProcessLaunch`.
  Windows: `DOTNET_ROOT` is set from the game's runtime dir so the helper finds .NET (VS 1.22 is framework-dependent
  on .NET 10 too).
- `external/cefglue/` (git-ignored): CefGlue sources (MIT) from **space-wizards/cefglue** (the Space Station 14 fork,
  kept current with CEF; OutSystems/CefGlue stopped at CEF 120) at a pinned commit, fetched by
  `tools/fetch_cefglue.sh`, each file prefixed with `#pragma warning disable`. Run it before any local build.
  The script also reorders function tables: Chromium puts functions added later (`added=` in its headers) at the end of
  a class's table, this generator doesn't, and every call behind one lands a slot off (`ResolveHost` ended the process:
  "Cannot wrap struct with invalid base.size"). A crash with that message = suspect the tables first.
- VS side: `BlockComputer` (variant `side` = way the screen faces, placed facing the player, `FacingTowards`),
  `BlockEntityComputer` (server owns `Url` + `Volume`, BE packets 1001 navigate / 1002 volume / 1003 play sound /
  1004 is this site allowed (page too long to share) / 1005 server to client: refused, put the screen back;
  rate, distance (`UseRange`) and claims checked, `TrySetUrl` applies `UrlRules` + `MayShow`; `MarkDirty()` without redraw), `ScreenManager` (client: sessions for the nearest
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
- Safety (1.3.0, redone in 1.3.4): **the client trusts nothing the server says except the address itself.** The
  server stores `OpenedBy` (shown in notices only) and applies `AllowedHosts`/`BlockedHosts` to canonical addresses.
  Client: `ScreenManager.Gate` (`PageGate`) decides. `ScreenPage.PageFor` loads a server URL or a data: notice
  (`PendingUrl` for Ask notices, click/touch = `ScreenPage.Click`; LocalOnly and Refuse notices can't be clicked away);
  `RequestPage` (typed address, Home) records the canonical address it expects back as the player's own, and
  `ScreenPage.Moved` records where an own page browses to; `MayNavigate` runs in CEF `OnBeforeBrowse` (redirects too,
  CEF UI thread: only thread-safe reads). `Alone` = single player, not `capi.OpenedToLan`, `TrustAllInSinglePlayer`.
  Safe mode = `Cfg.SafeMode || (Cfg.SafeModeOnServers && !alone)`, re-evaluated every update (`SyncSafety`).
  `GuiDialogComputerSafety` opens 45 s after the first `LevelFinalize`.
- Screen geometry (`ScreenGeometry`) must match `tools/gen_assets.py` (model faces north, screen 14 x 7.875 px,
  centre y 8.4375, front at z 6.9). Matrixf rotation for the +Z quad: S 0, E 90, N 180, W 270.
- `assets/` and `modicon.png` are **generated**: edit `tools/gen_assets.py`, run `python3 tools/gen_assets.py .`.

## CI (`build.yml`)
- `build`: fetch CefGlue, build helpers, build mod (`-warnaserror`), zip checks, server test + self-test (`src/SelfTest.cs`)
  with Vintage Doctor.
- `browser` (ubuntu under xvfb + windows): builds `harness/BrowserTest` (src/Browser + CefGlue), downloads CEF exactly
  like the mod (cached), starts it with the real helper and checks painting/BGRA, typing, backspace, Enter, click,
  wheel scroll, captured sound, target=_blank, example.com, error page, a second browser, the page gate end to end,
  live safe-mode switching, refused non-web addresses, what a public page can reach on this PC and on the runner's
  private address (fetch, picture, WebSocket, frame), a second game on the same data folder (run with the other
  identity, so Firefox mode and normal mode are both tried on both platforms), who the browser says it is to scripts,
  workers and servers, YouTube opening without a page-process crash in both safe-mode settings; screenshots
  `screen-<rid>.png`, `screen-youtube-*.png`. Linux runs in safe mode, Windows in Firefox mode.
  - YouTube never *plays* in CI: it tells data-centre machines to sign in ("confirm you're not a bot"), whatever the
    browser. Playback is reported as INFO only; the user's game is the only real test.
  - Identity checks must run on a page Chromium counts as a secure context (the harness's `http://127.0.0.1` server):
    a `data:` page has no `navigator.userAgentData` and gets no `Sec-CH-UA` headers in any mode, so a test there
    passes whatever happens (how the 1.3.4 regression got through). The normal-mode run asserts the hints are
    visible to the test page.
- **Upgrade test**: on branches named `ci/upgrade*` the browser job first builds and runs release `UPGRADE_FROM`'s
  harness on the same data folder (`tools/upgrade_plant.py` makes it leave a cookie and site data on example.com),
  then the new one: the new engine must start on the old profile, remove the old engine folder, and it reports what
  example.com still has. Push such a branch whenever `CefVersion` changes; results in `upgrade-*.txt`.
- `publish`: merges all results to `ci-results-<branch>`, releases (tag v<version>) only if both jobs passed.
- Not testable in CI: anything drawn in the game (in-world quad, window, the Safety window), OpenAL output in the game,
  VS key/mouse events, real multiplayer (the notices other players get), `ScreenManager`/`ScreenSession` logic beyond
  compiling (keep page logic in `ScreenPage`, which is tested).
- Settings lists with default entries must be arrays, not `List<>`: Newtonsoft adds a file's entries to a filled list
  (the self-test prints what the game's loader does).

## Changing the engine version
1. `tools/fetch_cefglue.sh`: new `COMMIT` of space-wizards/cefglue (its `CefGlue/Interop/version.g.cs` names the CEF
   version it is generated for; libcef refuses any other API hash).
2. `CefEnvironment.CefVersion` and the two `EnginePackage` lines: size and SHA-512 from NuGet's catalog entry of
   the exact package version (`packageSize`, `packageHash`), not from a download made in CI. Both packages must
   exist for that version (Space Wizards publish theirs later than CefSharp).
3. `CEF_VERSION` in `build.yml` (cache key), `UPGRADE_FROM` = the last release, README/CHANGELOG.
4. Push `work/...` for the normal run and `ci/upgrade-...` for the upgrade test. Fix what the compiler says about
   changed handler signatures (they move between CEF versions).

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
