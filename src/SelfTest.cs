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
                Check($"lang '{k}' translated", Lang.Get(full) != full, "missing");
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
            Check("CEF package url",
                CefEnvironment.PackageUrl("cef.redist.linux64", CefEnvironment.CefVersion)
                    == "https://api.nuget.org/v3-flatcontainer/cef.redist.linux64/120.1.8/cef.redist.linux64.120.1.8.nupkg",
                CefEnvironment.PackageUrl("cef.redist.linux64", CefEnvironment.CefVersion));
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
            Url("example.com", "https://example.com");
            Url("https://www.youtube.com/watch?v=x", "https://www.youtube.com/watch?v=x");
            Url("http://localhost:8080/a", "http://localhost:8080/a");
            Url("localhost:8080", "https://localhost:8080");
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
        }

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

            Check("typing an address", be.TrySetUrl("example.com", out _) && be.Url == "https://example.com", be.Url);
            Check("javascript: refused", !be.TrySetUrl("javascript:alert(1)", out string r1) && r1 == "ingamecomputer:error-badurl" && be.Url == "https://example.com", be.Url + " " + r1);
            IngameComputerModSystem.Config.BlockedHosts.Add("blocked.test");
            Check("blocked host refused", !be.TrySetUrl("https://www.blocked.test/", out string r2) && r2 == "ingamecomputer:error-blocked", r2);
            IngameComputerModSystem.Config.BlockedHosts.Remove("blocked.test");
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
            be.FromTreeAttributes(tree, world);
            var copy = be;
            Check("address saved and loaded", copy.Url == "https://www.vintagestory.at/", copy.Url);
            Check("volume saved and loaded", copy.Volume == 42, copy.Volume.ToString());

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
            log.Notification("[selftest] " + line);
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
