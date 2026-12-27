using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace IngameComputer
{
    public class IngameComputerModSystem : ModSystem
    {
        public const string ModId = "ingamecomputer";
        public const string ClientConfigFile = ModId + "-client.json", ServerConfigFile = ModId + ".json";

        /// <summary>The client's file has a typing mistake: careful settings are in use, and the file is still as the player left it.</summary>
        public static bool ClientFileUnreadable { get; private set; }

        /// <summary>The server's file has a typing mistake and may hold a list of allowed or blocked websites: until it
        /// can be read, no computer changes its page.</summary>
        public static bool SiteListsUnknown { get; internal set; }

        /// <summary>Server: how often each player may change something.</summary>
        internal static PacketLimit Limit { get; private set; } = new PacketLimit();

        public static void SaveClientSettings(ICoreClientAPI capi)
        {
            try
            {
                if (ClientFileUnreadable)
                {
                    // The player's own file is still there, only not readable: keep it before writing over it.
                    string copy = SettingsFile.KeepCopy(Path.Combine(GamePaths.ModConfig, ClientConfigFile));
                    ClientFileUnreadable = false;
                    if (copy != null) capi.ShowChatMessage(Lang.Get("ingamecomputer:settings-kept", Path.GetFileName(copy)));
                }
                capi.StoreModConfig(ClientSettings, ClientConfigFile);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[ingamecomputer] Could not save the client settings: {0}", e.Message);
                if (ClientFileUnreadable) capi.ShowChatMessage(Lang.Get("ingamecomputer:settings-notsaved"));
            }
        }

        /// <summary>Server settings (ModConfig/ingamecomputer.json).</summary>
        public static ServerConfig Config { get; private set; } = new ServerConfig();

        /// <summary>Client settings (ModConfig/ingamecomputer-client.json).</summary>
        public static ClientConfig ClientSettings { get; private set; } = new ClientConfig();

        /// <summary>The client's screens, browsers and in-world sound. Null on the server.</summary>
        public static ScreenManager Screens { get; private set; }

        public override void Start(ICoreAPI api)
        {
            base.Start(api);
            api.RegisterBlockClass("ingamecomputer.Computer", typeof(BlockComputer));
            api.RegisterBlockEntityClass("ingamecomputer.Computer", typeof(BlockEntityComputer));
            api.RegisterBlockClass("ingamecomputer.Screen", typeof(BlockScreen));
            api.RegisterBlockEntityClass("ingamecomputer.Screen", typeof(BlockEntityScreen));
        }

        public override void StartServerSide(ICoreServerAPI sapi)
        {
            base.StartServerSide(sapi);
            Config = LoadConfig(sapi, Mod.Logger, ServerConfigFile, () => new ServerConfig(), out bool unreadable);
            SiteListsUnknown = unreadable && !SettingsFile.HasNoSiteLists(ReadText(ServerConfigFile));
            if (SiteListsUnknown)
                Mod.Logger.Error("ModConfig/{0} has a typing mistake, so the allowed and blocked websites in it are unknown. Computers don't change pages until it is fixed and the server restarted.", ServerConfigFile);

            if (Config.SelfTestOnStart)
            {
                Mod.Logger.Notification("SelfTestOnStart is on: the self-test will run once the world is loaded.");
                new SelfTest(sapi, Mod.Logger).Schedule();
            }
        }

        public override void StartClientSide(ICoreClientAPI capi)
        {
            base.StartClientSide(capi);
            ClientSettings = LoadConfig(capi, Mod.Logger, ClientConfigFile, () => new ClientConfig(), out bool unreadable);
            ClientSettings.TrustedHosts = ClientSettings.TrustedHosts?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            ClientFileUnreadable = unreadable;
            if (unreadable)
            {
                ClientSettings.BeCareful(ReadText(ClientConfigFile));
                capi.Event.LevelFinalize += () => capi.ShowChatMessage(Lang.Get("ingamecomputer:settings-unreadable", ClientConfigFile));
            }
            Screens = new ScreenManager(capi, Mod);

            capi.ChatCommands.Create("igc")
                .WithDescription("In-Game Computer settings")
                .BeginSubCommand("useragent")
                    .WithDescription("Let the browser say it is Firefox (may get past Google's sign-in block) or normal. Restart the game afterwards.")
                    .WithArgs(capi.ChatCommands.Parsers.OptionalWordRange("mode", "normal", "firefox"))
                    .HandleWith(args =>
                    {
                        var cfg = ClientSettings;
                        string now = string.Equals(cfg.UserAgent, "firefox", StringComparison.OrdinalIgnoreCase) ? "firefox" : "normal";
                        if (args.Parsers[0].IsMissing)
                        {
                            string running = Browser.CefEnvironment.State != Browser.EngineState.Ready ? "the browser hasn't started yet"
                                : Browser.CefEnvironment.FirefoxMode ? "the running browser says it is Firefox " + Browser.CefEnvironment.FirefoxVersion
                                : "the running browser says it is Chrome";
                            return TextCommandResult.Success($"Saved setting: '{now}' ({running}). Use .igc useragent firefox or .igc useragent normal, then restart the game.");
                        }
                        string mode = (string)args[0];
                        cfg.UserAgent = mode == "firefox" ? "firefox" : "";
                        SaveClientSettings(capi);
                        return TextCommandResult.Success(mode == "firefox"
                            ? "The browser will say it is Firefox after you restart the game (for Google sign-in). If sites misbehave, use .igc useragent normal"
                            : "The browser will use its normal user agent after you restart the game.");
                    })
                .EndSubCommand();
        }

        internal static T LoadConfig<T>(ICoreAPICommon api, ILogger log, string file, Func<T> make, out bool unreadable) where T : class
        {
            T config = null;
            unreadable = false;
            try { config = api.LoadModConfig<T>(file); }
            catch (Exception e) { unreadable = true; log.Warning("Could not read ModConfig/{0}, using the defaults: {1}", file, e.Message); }
            if (config == null)
            {
                config = make();
                if (!unreadable) try { api.StoreModConfig(config, file); } catch (Exception) { }
            }
            return config;
        }

        /// <summary>The text of a settings file, or null if it can't be read at all.</summary>
        private static string ReadText(string file)
        {
            try { return File.ReadAllText(Path.Combine(GamePaths.ModConfig, file)); } catch (Exception) { return null; }
        }

        public override void Dispose()
        {
            Screens?.Dispose();
            Screens = null;
            Config = new ServerConfig();
            ClientSettings = new ClientConfig();
            ClientFileUnreadable = SiteListsUnknown = false;
            Limit = new PacketLimit();
            base.Dispose();
        }
    }

    /// <summary>ModConfig/ingamecomputer.json on the server (and in single player).</summary>
    public class ServerConfig
    {
        /// <summary>Page a newly placed computer shows, and what the Home button opens.</summary>
        public string HomePage { get; set; } = "https://duckduckgo.com/";

        /// <summary>Where address-bar text that isn't an address gets searched (the text is appended).</summary>
        public string SearchUrl { get; set; } = "https://duckduckgo.com/?q=";

        /// <summary>Hosts no computer may show (e.g. "example.com" also blocks www.example.com).</summary>
        public List<string> BlockedHosts { get; set; } = new List<string>();

        /// <summary>
        /// If not empty, computers may only show these sites (e.g. "youtube.com" also allows music.youtube.com).
        /// For servers with players you don't know: pages one player opens load on everyone nearby.
        /// </summary>
        public List<string> AllowedHosts { get; set; } = new List<string>();

        /// <summary>How far (blocks) sounds played from the Sounds app carry.</summary>
        public float SoundRange { get; set; } = 24f;

        /// <summary>Run the self-test after the world loads (only CI turns this on).</summary>
        public bool SelfTestOnStart { get; set; } = false;
    }

    /// <summary>ModConfig/ingamecomputer-client.json on each player's computer.</summary>
    public class ClientConfig
    {
        /// <summary>Turn the web browser off completely (screens stay dark, nothing is downloaded).</summary>
        public bool EnableBrowser { get; set; } = true;

        /// <summary>Screens further away than this (blocks) are switched off on your side.</summary>
        public float ScreenRange { get; set; } = 24f;

        // ---- safety (asked once, ~45 s after the first world load; also under Settings > Safety)

        /// <summary>The safety prompt was answered.</summary>
        public bool SafetyChosen { get; set; } = false;

        /// <summary>Pages you didn't open yourself in this game session wait for you to click them before they load
        /// (trusted sites load straight away). Addresses on your own network never load unless you typed them.</summary>
        public bool AskBeforeOthersPages { get; set; } = true;

        /// <summary>
        /// Settings to use when the player's file can't be read: nothing may be allowed that they had turned off, so
        /// where <paramref name="text"/> (the file, null if unknown) leaves a doubt, the careful choice counts.
        /// </summary>
        public void BeCareful(string text)
        {
            TrustedHosts = new string[0];
            if (!SettingsFile.IsOnly(text, nameof(EnableBrowser), "true\\b")) EnableBrowser = false;
            if (!SettingsFile.IsOnly(text, nameof(TrustAllInSinglePlayer), "true\\b")) TrustAllInSinglePlayer = false;
            if (!SettingsFile.IsOnly(text, nameof(SafeMode), "false\\b")) SafeMode = true;
        }

        /// <summary>Sites that always load, even when another player opened them. An array on purpose: the game's
        /// loader adds a file's entries to a list that isn't empty, which brought removed sites back.</summary>
        public string[] TrustedHosts { get; set; } = { "youtube.com", "duckduckgo.com", "wikipedia.org" };

        /// <summary>Safe mode everywhere, single player included: Chromium runs JavaScript without its JIT compiler
        /// (slower, no WebAssembly, far fewer ways to attack it).</summary>
        public bool SafeMode { get; set; } = false;

        /// <summary>Safe mode whenever other players can put pages on your screens: on a server, or in a single-player
        /// world you opened to others. On unless you turn it off.</summary>
        public bool SafeModeOnServers { get; set; } = true;

        /// <summary>Refuse short links (bit.ly, tinyurl...): they hide where a link really goes.</summary>
        public bool BlockLinkShorteners { get; set; } = true;

        /// <summary>In single player everything loads without asking (not while the world is open to other players).</summary>
        public bool TrustAllInSinglePlayer { get; set; } = true;

        /// <summary>Screens keep running after you walk away (video keeps playing, sound fades out) until their chunk
        /// unloads or nearer screens need the slot. Off: they stop beyond ScreenRange and start over when you come back.</summary>
        public bool KeepRunning { get; set; } = true;

        /// <summary>At most this many screens run a browser at once (the nearest ones).</summary>
        public int MaxActiveScreens { get; set; } = 4;

        public int ScreenWidth { get; set; } = 1280;
        public int ScreenHeight { get; set; } = 720;
        public int FrameRate { get; set; } = 30;

        /// <summary>
        /// Page zoom in percent (text and buttons on web pages), like Ctrl +/- in a browser. 0 = automatic: grows with the
        /// picture size so pages look the same at 1440p as at 720p, just sharper.
        /// </summary>
        public int PageZoom { get; set; } = 0;

        /// <summary>Picture pixels per block on walls of touch-screen panels (walls bigger than 2560 x 1440 get fewer).</summary>
        public int ScreenPixelsPerBlock { get; set; } = 360;

        /// <summary>Play web page sound from the computer in the world (fades with distance). Off = from your speakers, only near the screen.</summary>
        public bool InWorldSound { get; set; } = true;

        /// <summary>Distance (blocks) at which a computer's sound has faded out completely.</summary>
        public float SoundRange { get; set; } = 24f;

        /// <summary>Overall loudness of web page sound, 0..1.</summary>
        public float Volume { get; set; } = 1f;

        /// <summary>
        /// "firefox" = the browser says it is Firefox, which sometimes gets past Google's block on signing in from embedded
        /// browsers. "" = normal. Takes effect after restarting the game. Command: .igc useragent firefox|normal
        /// </summary>
        public string UserAgent { get; set; } = "";

        /// <summary>
        /// Encrypted DNS for the in-game browser: "" (your PC's DNS), "cloudflare", "cloudflare-malware",
        /// "cloudflare-family", "adguard" (blocks ads + trackers) or your own https:// DNS-over-HTTPS address.
        /// Changes right away from the computer's Settings window.
        /// </summary>
        public string Dns { get; set; } = "";
    }
}
