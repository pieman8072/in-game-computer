using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using IngameComputer.Browser;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace IngameComputer
{
    /// <summary>
    /// Checks the mod against the live game on a real server. Enabled by "SelfTestOnStart" in
    /// ModConfig/ingamecomputer.json (CI writes it). Writes ModData/ingamecomputer/selftest.txt with one PASS/FAIL line
    /// per check and a final DONE line. The browser itself is client-only; CI tests it separately (harness/).
    /// </summary>
    public class SelfTest
    {
        private const string M = IngameComputerModSystem.ModId;
        private readonly ICoreServerAPI sapi;
        private readonly ILogger log;
        private readonly List<string> lines = new List<string>();
        private int passed, failed;
        private bool finished;

        public SelfTest(ICoreServerAPI sapi, ILogger log)
        {
            this.sapi = sapi;
            this.log = log;
        }

        public void Schedule()
        {
            sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () =>
            {
                Guard("registry checks", RunRegistryTests);
                Guard("lang", CheckLang);
                Guard("recipes", CheckRecipes);
                Guard("browser helper", CheckHelpers);
                Guard("address rules", CheckUrlRules);
                Guard("settings files", CheckSettingsFiles);
                Guard("facing", CheckFacing);
                Guard("key map", CheckKeyMap);
                StartWorldTests();
                sapi.Event.RegisterCallback(_ =>
                {
                    if (!finished) { Fail("world tests", "did not finish within 60 s"); Finish(); }
                }, 60000);
            });
        }

        // ---------------- registries ----------------

        private void RunRegistryTests()
        {
            foreach (string side in new[] { "north", "east", "south", "west" })
            {
                Block b = sapi.World.GetBlock(new AssetLocation(M, "computer-" + side));
                Check($"block computer-{side} registered", b != null && b.Id != 0, "missing");
                if (b == null) continue;
                Check($"computer-{side} uses BlockComputer", b is BlockComputer, b.GetType().FullName);
                Check($"computer-{side} has the computer block entity", b.EntityClass == "ingamecomputer.Computer", b.EntityClass ?? "null");
                if (b is BlockComputer bc) Check($"computer-{side} faces {side}", bc.Facing.Code == side, bc.Facing.Code);
                bool inTab = b.CreativeInventoryTabs?.Contains(M) == true;
                Check($"computer-{side} {(side == "north" ? "is" : "is not")} in the mod's creative tab", inTab == (side == "north"),
                    string.Join(",", b.CreativeInventoryTabs ?? new string[0]));
            }
            foreach (string side in new[] { "north", "east", "south", "west" })
            {
                Block b = sapi.World.GetBlock(new AssetLocation(M, "screen-" + side));
                Check($"block screen-{side} registered", b != null && b.Id != 0, "missing");
                if (b == null) continue;
                Check($"screen-{side} uses BlockScreen", b is BlockScreen, b.GetType().FullName);
                Check($"screen-{side} has the screen block entity", b.EntityClass == "ingamecomputer.Screen", b.EntityClass ?? "null");
                if (b is BlockScreen bs) Check($"screen-{side} faces {side}", bs.Facing.Code == side, bs.Facing.Code);
                // The panel is a thin plate on the side away from where it faces.
                Cuboidf box = b.SelectionBoxes?.FirstOrDefault();
                BlockFacing f = BlockFacing.FromCode(side);
                bool thin = box != null && Math.Abs((box.X2 - box.X1) * Math.Abs(f.Normali.X) + (box.Z2 - box.Z1) * Math.Abs(f.Normali.Z) - 0.125f) < 1e-3;
                double frontEdge = box == null ? 0 : (f.Normali.X + f.Normali.Z > 0 ? (f.Axis == EnumAxis.X ? box.X2 : box.Z2) : (f.Axis == EnumAxis.X ? box.X1 : box.Z1));
                double want = f.Normali.X + f.Normali.Z > 0 ? 0.125 : 0.875;
                Check($"screen-{side} selection box is a thin plate at the back", thin && Math.Abs(frontEdge - want) < 1e-3, box?.ToString() ?? "none");
            }
            Type screenBe = sapi.ClassRegistry.GetBlockEntity("ingamecomputer.Screen");
            Check("screen block entity class registered", screenBe == typeof(BlockEntityScreen), screenBe?.FullName ?? "null");
            Type beType = sapi.ClassRegistry.GetBlockEntity("ingamecomputer.Computer");
            Check("block entity class registered", beType == typeof(BlockEntityComputer), beType?.FullName ?? "null");
            Check("shape exists", sapi.Assets.Exists(new AssetLocation(M, "shapes/block/computer.json")), "asset missing");
        }

        private void CheckLang()
        {
            foreach (string k in new[] { "blockhelp-use", "gui-title", "gui-home", "gui-go",
                         "gui-sounds", "gui-urlhint", "status-disabled", "status-starting", "status-loading", "sounds-title",
                         "sounds-play", "sounds-search", "sounds-none", "error-badurl", "error-blocked" })
            {
                string full = M + ":" + k;
                Check($"lang '{k}' translated", Lang.Get(full, "x", "x") != full, "missing");
            }
            // The creative menu looks the tab name up without a domain, i.e. as game:tabname-<code>.
            string tab = Lang.Get("tabname-" + M);
            Check("creative tab name translated", tab == "In-Game Computer", tab);
            string count = Lang.Get(M + ":sounds-count", 3, 10);
            Check("sounds count text", count.Contains("3") && count.Contains("10"), count);
            string info = Lang.Get(M + ":info-showing", "example.com");
            Check("block info text", info.Contains("example.com"), info);
            string vol = Lang.Get(M + ":info-volume", 80);
            Check("volume info text", vol.Contains("80"), vol);
            Block b = sapi.World.GetBlock(new AssetLocation(M, "computer-east"));
            string name = b?.GetHeldItemName(new ItemStack(b)) ?? "";
            Check("block name translated", name.Length > 0 && !name.Contains(":"), name);
            Block sb = sapi.World.GetBlock(new AssetLocation(M, "screen-east"));
            string sname = sb?.GetHeldItemName(new ItemStack(sb)) ?? "";
            Check("touch screen name translated", sname == "Touch screen", sname);
            foreach (string k in new[] { "blockhelp-touch", "blockhelp-open", "info-screen-notrect", "settings-detail",
                         "safety-title", "safety-intro", "safety-ask", "safety-safe", "safety-safe-servers", "safety-single", "safety-short",
                         "error-notallowed", "engine-heldback", "error-toofar", "error-settings", "error-toolong", "error-badlink",
                         "settings-unreadable", "settings-kept", "settings-notsaved", "settings-allowed-notsaved" })
                Check($"lang '{k}' translated", Lang.Get(M + ":" + k, "x", "x") != M + ":" + k, "missing");
            string size = Lang.Get(M + ":info-screen-size", 3, 2);
            Check("screen size text", size.Contains("3") && size.Contains("2"), size);
        }

        private void CheckRecipes()
        {
            IEnumerable recipes = Member(sapi.World, "GridRecipes") as IEnumerable;
            if (recipes == null)
            {
                foreach (string n in new[] { "RecipeRegistry", "Recipes" })
                {
                    object reg = Member(sapi.World, n) ?? Member(sapi, n);
                    if (Member(reg, "GridRecipes") is IEnumerable r) { recipes = r; break; }
                }
            }
            if (recipes == null) { Fail("crafting recipes loaded", "grid recipe list not found"); return; }
            object ours = null;
            int total = 0;
            foreach (object r in recipes)
            {
                total++;
                object output = Member(r, "Output");
                string code = Member(output, "Code")?.ToString() ?? "";
                if (code.StartsWith(M + ":computer")) { ours = r; break; }
            }
            object screenRecipe = null;
            foreach (object r in recipes)
            {
                object output = Member(r, "Output");
                if ((Member(output, "Code")?.ToString() ?? "").StartsWith(M + ":screen")) { screenRecipe = r; break; }
            }
            Check("touch screen recipe loaded", screenRecipe != null, "missing");
            if (screenRecipe != null)
            {
                object q = Member(Member(screenRecipe, "Output"), "Quantity") ?? Member(Member(screenRecipe, "Output"), "StackSize");
                Check("touch screen recipe makes 2", q != null && Convert.ToInt32(q) == 2, q?.ToString() ?? "null");
            }
            Check("computer recipe loaded", ours != null, $"not among {total} grid recipes");
            if (ours == null) return;
            // Every ingredient must name a real block or item, or the recipe can never be crafted.
            var ingredients = new List<object>();
            if (Member(ours, "ResolvedIngredients") is IEnumerable resolved)
                foreach (object o in resolved) if (o != null) ingredients.Add(o);
            if (ingredients.Count == 0 && Member(ours, "Ingredients") is IDictionary ings)
                foreach (DictionaryEntry e in ings) ingredients.Add(e.Value);
            Check("computer recipe has 9 ingredients", ingredients.Count == 9, ingredients.Count.ToString());
            foreach (object ing in ingredients.Distinct())
            {
                string code = Member(ing, "Code")?.ToString() ?? "";
                var loc = new AssetLocation(code);
                bool exists = loc.Path.Contains('*')
                    ? sapi.World.SearchItems(loc).Length + sapi.World.SearchBlocks(loc).Length > 0
                    : sapi.World.GetItem(loc) != null || (sapi.World.GetBlock(loc)?.Id ?? 0) != 0;
                Check($"recipe ingredient {code} exists", exists, "no such block or item");
            }
        }

        // ---------------- client-only parts that can still be checked here ----------------

        private void CheckHelpers()
        {
            Assembly asm = typeof(SelfTest).Assembly;
            foreach (string rid in new[] { "win-x64", "linux-x64" })
            {
                string res = "ingamecomputer.cefhelper-" + rid + ".zip";
                using Stream s = asm.GetManifestResourceStream(res);
                Check($"browser helper for {rid} is in the DLL", s != null, "resources: " + string.Join(", ", asm.GetManifestResourceNames()));
                if (s == null) continue;
                using var zip = new ZipArchive(s, ZipArchiveMode.Read);
                var names = zip.Entries.Select(e => e.FullName).ToList();
                string exe = rid.StartsWith("win") ? "IngameComputer.CefHelper.exe" : "IngameComputer.CefHelper";
                foreach (string f in new[] { exe, "IngameComputer.CefHelper.dll", "IngameComputer.CefHelper.runtimeconfig.json" })
                    Check($"helper {rid} contains {f}", names.Contains(f), string.Join(", ", names));
                Check($"helper {rid} entries use forward slashes", names.All(n => !n.Contains('\\')), string.Join(", ", names));
            }
            Check("engine package address",
                CefEnvironment.PackageUrl("Robust.Natives.Cef.linux-x64", "154.0.34")
                    == "https://api.nuget.org/v3-flatcontainer/robust.natives.cef.linux-x64/154.0.34/robust.natives.cef.linux-x64.154.0.34.nupkg",
                CefEnvironment.PackageUrl("Robust.Natives.Cef.linux-x64", "154.0.34"));
            foreach (string rid in new[] { "win-x64", "linux-x64" })
            {
                EnginePackage[] packages = CefEnvironment.PackagesFor(rid);
                Check($"engine for {rid}: one package of the pinned version", packages.Length == 1 && packages[0].Version == CefEnvironment.CefVersion,
                    string.Join(", ", packages.Select(p => p.Id + " " + p.Version)));
                foreach (EnginePackage p in packages)
                {
                    byte[] hash = null;
                    try { hash = Convert.FromBase64String(p.Sha512); } catch (FormatException) { }
                    Check($"engine package {p.Id} has a size and a SHA-512 pinned", p.Size > 50_000_000 && hash != null && hash.Length == 64, $"{p.Size} bytes, hash '{p.Sha512}'");
                }
            }
            Check("no engine for other platforms (nothing is downloaded there)", CefEnvironment.PackagesFor("osx-arm64").Length == 0, "");
            Check("DNS presets: normal DNS has no DoH address", CefEnvironment.DnsTemplate("") == null && CefEnvironment.DnsTemplate("nonsense") == null, "");
            Check("DNS presets: AdGuard", CefEnvironment.DnsTemplate("adguard") == "https://dns.adguard-dns.com/dns-query", CefEnvironment.DnsTemplate("adguard"));
            Check("DNS presets: every preset but the first has an https address",
                CefEnvironment.DnsPresets.Skip(1).All(d => d.url != null && d.url.StartsWith("https://")), "");
            Check("DNS: a custom https address is used as is", CefEnvironment.DnsTemplate("https://dns.example/dns-query") == "https://dns.example/dns-query", "");
            Check("Firefox version is current (from the date)", CefEnvironment.FirefoxVersion >= 158, CefEnvironment.FirefoxVersion.ToString());
        }

        private void CheckUrlRules()
        {
            void Url(string input, string expected)
            {
                string got = UrlRules.Normalize(input);
                Check($"address '{input}' -> {expected ?? "refused"}", got == expected, got ?? "refused");
            }
            Url("example.com", "https://example.com/");
            Url("https://www.youtube.com/watch?v=x", "https://www.youtube.com/watch?v=x");
            Url("http://localhost:8080/a", "http://localhost:8080/a");
            Url("localhost:8080", "https://localhost:8080/");
            Url("vintage story wiki", "https://duckduckgo.com/?q=vintage%20story%20wiki");
            Url("javascript:alert(1)", null);
            Url("file:///etc/passwd", null);
            Url("chrome://settings", null);
            Url("data:text/html,hi", null);
            Url("", null);
            Url(new string('a', 3000) + ".com", null);
            Url("about:blank", "about:blank");
            var blocked = new List<string> { "Example.com" };
            Check("blocked host", BlockEntityComputer.IsBlocked("https://example.com/x", blocked), "not blocked");
            Check("blocked subdomain", BlockEntityComputer.IsBlocked("https://www.example.com/", blocked), "not blocked");
            Check("other host not blocked", !BlockEntityComputer.IsBlocked("https://notexample.com/", blocked), "blocked");
            Check("a block list entry may be written as an address", BlockEntityComputer.IsBlocked("https://example.com/", new List<string> { "https://Example.com/page" }), "not blocked");
            Check("a full-width spelling of a blocked host is still blocked",
                BlockEntityComputer.IsBlocked(UrlRules.Normalize("https://\uFF45\uFF58\uFF41\uFF4D\uFF50\uFF4C\uFF45.com/"), blocked), UrlRules.Normalize("https://\uFF45\uFF58\uFF41\uFF4D\uFF50\uFF4C\uFF45.com/") ?? "refused");
            Check("the part before @ doesn't make an address an allowed site",
                !BlockEntityComputer.IsAllowed(UrlRules.Normalize("https://youtube.com@evil.example/"), new List<string> { "youtube.com" }), "allowed");

            // The rules every player's game applies by itself to what a server sends (also run by the CI browser test).
            SafetyChecks.Run(Check);
        }

        /// <summary>The settings files go through the game's own loader here.</summary>
        private void CheckSettingsFiles()
        {
            string file = M + "-selftest.json", path = Path.Combine(GamePaths.ModConfig, file);
            T Load<T>(string text, out bool unreadable) where T : class, new()
            {
                File.WriteAllText(path, text);
                return IngameComputerModSystem.LoadConfig(sapi, log, file, () => new T(), out unreadable);
            }
            try
            {
                if (File.Exists(path)) File.Delete(path);
                var made = IngameComputerModSystem.LoadConfig(sapi, log, file, () => new ClientConfig(), out bool bad);
                Check("a missing settings file is made with the defaults", !bad && File.Exists(path) && made.TrustedHosts.Length == 3, bad ? "unreadable" : "not made");

                made.TrustedHosts = new[] { "wikipedia.org" };
                sapi.StoreModConfig(made, file);
                made = IngameComputerModSystem.LoadConfig(sapi, log, file, () => new ClientConfig(), out bad);
                Check("sites taken off the trusted list stay off it after a restart", !bad && made.TrustedHosts.SequenceEqual(new[] { "wikipedia.org" }), string.Join(", ", made.TrustedHosts));
                Check("an emptied trusted list stays empty", Load<ClientConfig>("{ \"TrustedHosts\": [] }", out _).TrustedHosts.Length == 0, "");
                Check("a file from before there was a list gets the default one", Load<ClientConfig>("{ \"FrameRate\": 15 }", out _).TrustedHosts.Length == 3, "");
                Info("the game's loader " + (Load<ListProbe>("{ \"Sites\": [\"b\"] }", out _).Sites.Count == 2 ? "adds a file's entries to" : "replaces") + " a list that has default entries");

                const string server = "{ \"HomePage\": \"https://a.example/\" \"AllowedHosts\": [\"youtube.com\"] }";
                Load<ServerConfig>(server, out bad);
                Check("a server file with a typing mistake is noticed and left as it is", bad && File.ReadAllText(path) == server, File.ReadAllText(path));
                const string client = "{ \"EnableBrowser\": false, \"SafeMode\": true \"TrustedHosts\": [] }";
                var careful = Load<ClientConfig>(client, out bad);
                careful.BeCareful(File.ReadAllText(path));
                Check("so is a player's, and nothing they turned off is on", bad && File.ReadAllText(path) == client && !careful.EnableBrowser && careful.SafeMode && careful.TrustedHosts.Length == 0,
                    $"browser {careful.EnableBrowser}, safe mode {careful.SafeMode}, trusted {careful.TrustedHosts.Length}");
            }
            finally { try { File.Delete(path); } catch (Exception) { } }
        }

        private class ListProbe { public List<string> Sites { get; set; } = new List<string> { "a" }; }

        private void CheckFacing()
        {
            var pos = new BlockPos(10, 5, 10);
            void F(double x, double z, string want)
            {
                string got = BlockComputer.FacingTowards(new Vec3d(x, 5, z), pos).Code;
                Check($"screen placed with the player at ({x},{z}) faces {want}", got == want, got);
            }
            F(10.5, 5, "north");
            F(10.5, 16, "south");
            F(16, 10.6, "east");
            F(3, 10.4, "west");
            Check("screen picture faces north at 180 deg", ScreenGeometry.RotY(BlockFacing.NORTH) == 180, ScreenGeometry.RotY(BlockFacing.NORTH).ToString());
            ScreenLayout.PixelSize(32, 2, 360, out int bw, out int bh);
            Check("very wide walls are capped at 2560 pixels", bw == 2560 && bh == 160, $"{bw}x{bh}");
            Check("screen right: north -> west", ScreenLayout.Right(BlockFacing.NORTH).X == -1, "");
            Check("screen right: east -> north", ScreenLayout.Right(BlockFacing.EAST).Z == -1, "");
            Vec3d c = ScreenGeometry.Center(pos, BlockFacing.NORTH);
            Check("screen centre is in front of the north face", c.Z < 10.5 && c.Z > 10.3 && Math.Abs(c.X - 10.5) < 1e-6, c.ToString());
        }

        private void CheckKeyMap()
        {
            Check("key A -> VK 0x41", KeyMap.ToVirtualKey(83) == 0x41, KeyMap.ToVirtualKey(83).ToString());
            Check("key Enter -> VK 0x0D", KeyMap.ToVirtualKey(49) == 0x0D, KeyMap.ToVirtualKey(49).ToString());
            Check("key Backspace -> VK 0x08", KeyMap.ToVirtualKey(53) == 0x08, KeyMap.ToVirtualKey(53).ToString());
            Check("key F5 -> VK 0x74", KeyMap.ToVirtualKey(14) == 0x74, KeyMap.ToVirtualKey(14).ToString());
            // The numbers are copied from the game's GlKeys: make sure they still match.
            Check("GlKeys.A is 83", (int)Vintagestory.API.Client.GlKeys.A == 83, ((int)Vintagestory.API.Client.GlKeys.A).ToString());
            Check("GlKeys.Enter is 49", (int)Vintagestory.API.Client.GlKeys.Enter == 49, ((int)Vintagestory.API.Client.GlKeys.Enter).ToString());
            Check("GlKeys.Slash is 128", (int)Vintagestory.API.Client.GlKeys.Slash == 128, ((int)Vintagestory.API.Client.GlKeys.Slash).ToString());
            Check("GlKeys.F1 is 10", (int)Vintagestory.API.Client.GlKeys.F1 == 10, ((int)Vintagestory.API.Client.GlKeys.F1).ToString());
            Check("GlKeys.Keypad0 is 67", (int)Vintagestory.API.Client.GlKeys.Keypad0 == 67, ((int)Vintagestory.API.Client.GlKeys.Keypad0).ToString());
        }

        // ---------------- in the world ----------------

        private void StartWorldTests()
        {
            BlockPos spawn = sapi.World.DefaultSpawnPosition.AsBlockPos;
            if (sapi.World.BlockAccessor.GetChunkAtBlockPos(spawn) != null) { Guard("world tests", WorldTests); Finish(); return; }
            int cs = GlobalConstants.ChunkSize;
            sapi.WorldManager.LoadChunkColumnPriority(spawn.X / cs, spawn.Z / cs, new ChunkLoadOptions
            {
                OnLoaded = () => sapi.Event.EnqueueMainThreadTask(() =>
                {
                    if (finished) return;
                    Guard("world tests", WorldTests);
                    Finish();
                }, "ingamecomputer-selftest")
            });
        }

        private void WorldTests()
        {
            IWorldAccessor world = sapi.World;
            IBlockAccessor ba = world.BlockAccessor;
            BlockPos pos = world.DefaultSpawnPosition.AsBlockPos;
            pos.Y = Math.Min(ba.MapSizeY - 10, world.SeaLevel + 40);
            Block block = world.GetBlock(new AssetLocation(M, "computer-east"));
            ba.SetBlock(block.Id, pos);
            var be = ba.GetBlockEntity(pos) as BlockEntityComputer;
            Check("placed computer has its block entity", be != null, ba.GetBlockEntity(pos)?.GetType().FullName ?? "none");
            if (be == null) return;
            string home = UrlRules.Normalize(IngameComputerModSystem.Config.HomePage);
            Check("new computer shows the home page", be.Url == home, $"'{be.Url}' (home '{home}')");
            Check("block entity knows its facing", be.Facing == BlockFacing.EAST, be.Facing.Code);

            Check("typing an address", be.TrySetUrl("example.com", out _) && be.Url == "https://example.com/", be.Url);
            Check("javascript: refused", !be.TrySetUrl("javascript:alert(1)", out string r1) && r1 == "ingamecomputer:error-badurl" && be.Url == "https://example.com/", be.Url + " " + r1);
            IngameComputerModSystem.Config.BlockedHosts.Add("blocked.test");
            Check("blocked host refused", !be.TrySetUrl("https://www.blocked.test/", out string r2) && r2 == "ingamecomputer:error-blocked", r2);
            IngameComputerModSystem.Config.BlockedHosts.Remove("blocked.test");
            var allowed = IngameComputerModSystem.Config.AllowedHosts;
            allowed.Add("youtube.com");
            Check("allow-list: other sites refused", !be.TrySetUrl("https://example.org/", out string r3) && r3 == "ingamecomputer:error-notallowed", r3);
            Check("allow-list: listed site and its subdomains allowed", be.TrySetUrl("https://music.youtube.com/", out _) && be.Url == "https://music.youtube.com/", be.Url);
            Check("allow-list: a listed name before @ doesn't help another site", !be.TrySetUrl("https://youtube.com@example.org/", out string r4) && r4 == "ingamecomputer:error-notallowed", r4);
            Check("allow-list: following a link to another site changes nothing", be.Url == "https://music.youtube.com/", be.Url);
            Check("allow-list: only the site counts for an address too long to share", BlockEntityComputer.MayShow("https://www.youtube.com/", out _) && !BlockEntityComputer.MayShow("https://example.org/", out _), "");
            var elsewhere = pos.AddCopy(0, 5, 0);
            ba.SetBlock(block.Id, elsewhere);
            var fresh = ba.GetBlockEntity(elsewhere) as BlockEntityComputer;
            Check("allow-list: a new computer doesn't show a home page that isn't on it", fresh?.Url == "about:blank", fresh?.Url);
            ba.SetBlock(0, elsewhere);
            allowed.Remove("youtube.com");
            IngameComputerModSystem.SiteListsUnknown = true;
            Check("with a server file that can't be read no page can be opened", !be.TrySetUrl("https://example.org/", out string r6) && r6 == "ingamecomputer:error-settings" && be.Url == "https://music.youtube.com/", be.Url + " " + r6);
            IngameComputerModSystem.SiteListsUnknown = false;
            Vec3d At(double away) => new Vec3d(pos.X + 0.5 + away, pos.InternalY + 0.5, pos.Z + 0.5);
            Check("a computer is used from nearby", be.InReach(At(5)) && be.InReach(At(-15)) && !be.InReach(At(17)) && !be.InReach(At(1000)) && !be.InReach(null), "");
            Check("allow-list empty = everything allowed", BlockEntityComputer.IsAllowed("https://example.org/", allowed), "");
            Check("the server stores an address in its plain spelling", be.TrySetUrl("HTTPS://user@EXAMPLE.org:443/a b", out _) && be.Url == "https://example.org/a%20b", be.Url);
            Check("an address two programs could read differently is refused", !be.TrySetUrl("https://example.org\\@youtube.com/", out string r5) && r5 == "ingamecomputer:error-badurl", be.Url + " " + r5);
            Check("host match ignores www.", BlockEntityComputer.HostMatches("https://www.wikipedia.org/x", new[] { "www.wikipedia.org" }), "");
            Check("short links recognised", UrlRules.IsLinkShortener("https://bit.ly/abc") && UrlRules.IsLinkShortener("https://www.tinyurl.com/x")
                && !UrlRules.IsLinkShortener("https://www.youtube.com/") && !UrlRules.IsLinkShortener("https://notbit.ly/"), "");
            Check("host match doesn't match look-alikes", !BlockEntityComputer.HostMatches("https://notyoutube.com/", new[] { "youtube.com" }), "");
            Check("empty address = home page", be.TrySetUrl("", out _) && be.Url == home, be.Url);
            be.TrySetUrl("https://www.vintagestory.at/", out _);

            be.SetVolume(150);
            Check("volume capped at 100", be.Volume == 100, be.Volume.ToString());
            be.SetVolume(-5);
            Check("volume at least 0", be.Volume == 0, be.Volume.ToString());
            be.SetVolume(42);

            var tree = new TreeAttribute();
            be.ToTreeAttributes(tree);
            be.Url = "changed";
            be.Volume = 1;
            be.OpenedBy = "nobody";
            be.FromTreeAttributes(tree, world);
            var copy = be;
            Check("address saved and loaded", copy.Url == "https://www.vintagestory.at/", copy.Url);
            Check("volume saved and loaded", copy.Volume == 42, copy.Volume.ToString());
            Check("who opened the page saved and loaded", copy.OpenedBy == "", copy.OpenedBy);
            var old = new TreeAttribute();
            be.ToTreeAttributes(old);
            old.RemoveAttribute("igcBy");
            be.FromTreeAttributes(old, world);
            Check("a page saved before 1.3.0 counts as opened by someone unknown (asks first)", be.OpenedBy == BlockEntityComputer.UnknownOpener, be.OpenedBy);
            be.OpenedBy = "";

            var sound = new AssetLocation("game:sounds/block/anvil1.ogg");
            Check($"{sound} is playable", BlockEntityComputer.IsPlayableSound(sapi, sound), "refused");
            Check("Sounds app plays a sound", be.PlaySound(sound, "selftest"), "refused");
            Check("Sounds app is rate limited", !be.PlaySound(sound, "selftest"), "played twice at once");
            Check("non-sound path refused", !BlockEntityComputer.IsPlayableSound(sapi, new AssetLocation("game:music/x.ogg")), "accepted");
            Check("path escape refused", !BlockEntityComputer.IsPlayableSound(sapi, new AssetLocation("game:sounds/../music/x.ogg")), "accepted");
            Check("unknown mod domain refused", !BlockEntityComputer.IsPlayableSound(sapi, new AssetLocation("nosuchmod:sounds/x.ogg")), "accepted");
            Check("non-sound asset refused", !BlockEntityComputer.IsPlayableSound(sapi, new AssetLocation(M, "shapes/block/computer.json")), "accepted");

            ItemStack[] drops = block.GetDrops(world, pos, null);
            Check("breaking drops one north-facing computer", drops.Length == 1 && drops[0].Collectible.Code.Path == "computer-north",
                string.Join(",", drops.Select(d => d.Collectible.Code.ToString())));

            ba.SetBlock(0, pos);
            Check("removed computer leaves no block entity", ba.GetBlockEntity(pos) == null, "still there");

            int n = 0;
            foreach (string side in new[] { "north", "east", "south", "west" })
                ScreenWallTests(pos.AddCopy(-30 + 15 * n++, 0, 20), BlockFacing.FromCode(side));
        }

        /// <summary>A 3 x 2 wall of touch-screen panels facing <paramref name="f"/>, built from <paramref name="b0"/>.</summary>
        private void ScreenWallTests(BlockPos b0, BlockFacing f)
        {
            IWorldAccessor world = sapi.World;
            IBlockAccessor ba = world.BlockAccessor;
            Block panel = world.GetBlock(new AssetLocation(M, "screen-" + f.Code));
            Vec3i r = ScreenLayout.Right(f);
            BlockPos At(int c, int row) => b0.AddCopy(r.X * c, row, r.Z * c);
            string tag = "screen wall facing " + f.Code;

            ba.SetBlock(panel.Id, At(0, 0));
            var first = ba.GetBlockEntity(At(0, 0)) as BlockEntityScreen;
            Check($"{tag}: a panel has the screen block entity", first != null, ba.GetBlockEntity(At(0, 0))?.GetType().FullName ?? "none");
            if (first == null) return;
            first.TrySetUrl("https://example.com/wall", out _);
            for (int row = 0; row < 2; row++)
                for (int c = 0; c < 3; c++)
                    if (c != 0 || row != 0) ba.SetBlock(panel.Id, At(c, row));

            var top = ba.GetBlockEntity(At(2, 1)) as BlockEntityScreen;
            Check($"{tag}: new panels show the wall's page", top != null && top.Url == "https://example.com/wall", top?.Url);
            var g = first.Group(ba);
            Check($"{tag}: six panels join into 3 x 2", g.Valid && g.Cols == 3 && g.Rows == 2 && g.Members.Count == 6,
                $"valid {g.Valid}, {g.Cols}x{g.Rows}, {g.Members.Count} panels");
            Check($"{tag}: the bottom-left panel (seen from the front) holds the page", g.Origin.Equals(At(0, 0)), g.Origin + " vs " + At(0, 0));
            Check($"{tag}: only the bottom-left panel draws", first.GetDisplay(ba) != null && top.GetDisplay(ba) == null, "");

            top.TrySetUrl("https://example.com/other", out _);
            Check($"{tag}: changing the page on any panel changes all", first.Url == "https://example.com/other"
                && (ba.GetBlockEntity(At(1, 0)) as BlockEntityScreen)?.Url == "https://example.com/other", first.Url);
            top.SetVolume(33);
            Check($"{tag}: volume is shared", first.Volume == 33, first.Volume.ToString());

            Vec3d farEnd = At(2, 1).ToVec3d().Add(0.5 + r.X * 15, 0.5, 0.5 + r.Z * 15);
            Check($"{tag}: is used from near any of its panels", first.InReach(farEnd) && top.InReach(farEnd) && !first.InReach(farEnd.AddCopy(r.X * 5, 0, r.Z * 5)), "");

            DisplayInfo d = first.GetDisplay(ba);
            if (d != null)
            {
                ScreenLayout.PixelSize(3, 2, 360, out int pw, out int ph);
                Check($"{tag}: picture size 1080 x 720", pw == 1080 && ph == 720, $"{pw}x{ph}");
                d.ToPixel(d.Center, pw, ph, out int cx, out int cy);
                Check($"{tag}: the middle of the wall is the middle of the page", Math.Abs(cx - pw / 2) <= 1 && Math.Abs(cy - ph / 2) <= 1, $"{cx},{cy}");
                // The viewer's top-left corner of the wall.
                Vec3d tl = d.Center.AddCopy(-r.X * (d.Width / 2 - 0.01), d.Height / 2 - 0.01, -r.Z * (d.Width / 2 - 0.01));
                bool inside = d.ToPixel(tl, pw, ph, out int lx, out int ly);
                Check($"{tag}: the top-left corner is the page's top-left", inside && lx < 10 && ly < 10, $"{lx},{ly}");
                // A real hit on the bottom-left panel's front face, a quarter in from its left edge.
                Vec3d face = At(0, 0).ToVec3d().Add(0.5, 0.5, 0.5).Add(-f.Normalf.X * (6 / 16.0), 0, -f.Normalf.Z * (6 / 16.0))
                    .Add(-r.X * 0.25, 0, -r.Z * 0.25);
                d.ToPixel(face, pw, ph, out int fx, out int fy);
                Check($"{tag}: touching the bottom-left panel hits the page's lower left", fx < pw / 3 && fy > ph / 2, $"{fx},{fy}");
            }

            // A panel sticking out: no longer a rectangle, no picture; it takes the wall's page.
            ba.SetBlock(panel.Id, At(3, 0));
            var extra = ba.GetBlockEntity(At(3, 0)) as BlockEntityScreen;
            Check($"{tag}: a seventh panel copies the page", extra?.Url == "https://example.com/other", extra?.Url);
            Check($"{tag}: 7 panels are not a rectangle", !first.Group(ba).Valid && first.GetDisplay(ba) == null, "");
            ba.SetBlock(panel.Id, At(3, 1));
            Check($"{tag}: 8 panels make 4 x 2 again", first.Group(ba).Valid && first.Group(ba).Cols == 4, "");

            // A panel facing another way doesn't join.
            Block other = world.GetBlock(new AssetLocation(M, "screen-" + f.Opposite.Code));
            ba.SetBlock(other.Id, At(0, 2));
            Check($"{tag}: a panel facing the other way stays separate", first.Group(ba).Members.Count == 8, first.Group(ba).Members.Count.ToString());

            ItemStack[] drops = panel.GetDrops(world, At(0, 0), null);
            Check($"{tag}: a panel drops a screen", drops.Length == 1 && drops[0].Collectible.Code.Path == "screen-north",
                string.Join(",", drops.Select(x => x.Collectible.Code.ToString())));

            for (int row = 0; row < 3; row++)
                for (int c = 0; c < 4; c++) ba.SetBlock(0, At(c, row));
        }

        // ---------------- helpers ----------------

        private static object Member(object obj, string name)
        {
            if (obj == null) return null;
            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                PropertyInfo p = t.GetProperty(name, F);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj);
                FieldInfo f = t.GetField(name, F);
                if (f != null) return f.GetValue(obj);
            }
            foreach (Type i in obj.GetType().GetInterfaces())
            {
                PropertyInfo p = i.GetProperty(name);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj);
            }
            return null;
        }

        private void Guard(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { Fail(what, "exception: " + e); }
        }

        private void Check(string name, bool ok, string detail)
        {
            if (ok) { passed++; Add("PASS " + name); }
            else Fail(name, detail);
        }

        private void Fail(string name, string detail)
        {
            failed++;
            Add($"FAIL {name}: {detail}");
        }

        private void Info(string text) => Add("INFO " + text);

        private void Add(string line)
        {
            lines.Add(line);
            log.Notification("[selftest] {0}", line);     // (a line may hold braces)
        }

        private void Finish()
        {
            if (finished) return;
            finished = true;
            Add($"DONE {passed} passed, {failed} failed (game {GameVersion.OverallVersion})");
            try
            {
                string dir = Path.Combine(GamePaths.DataPath, "ModData", M);
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "selftest.txt"), lines);
            }
            catch (Exception e)
            {
                log.Error("[selftest] could not write selftest.txt: {0}", e);
            }
        }
    }
}
