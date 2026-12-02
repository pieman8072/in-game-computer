using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace IngameComputer
{
    public class IngameComputerModSystem : ModSystem
    {
        public const string ModId = "ingamecomputer";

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
        }

        public override void StartServerSide(ICoreServerAPI sapi)
        {
            base.StartServerSide(sapi);
            Config = LoadConfig(sapi, ModId + ".json", () => new ServerConfig());

            if (Config.SelfTestOnStart)
            {
                Mod.Logger.Notification("SelfTestOnStart is on: the self-test will run once the world is loaded.");
                new SelfTest(sapi, Mod.Logger).Schedule();
            }
        }

        public override void StartClientSide(ICoreClientAPI capi)
        {
            base.StartClientSide(capi);
            ClientSettings = LoadConfig(capi, ModId + "-client.json", () => new ClientConfig());
            Screens = new ScreenManager(capi, Mod);
        }

        private T LoadConfig<T>(ICoreAPI api, string file, Func<T> make) where T : class
        {
            T config = null;
            try { config = api.LoadModConfig<T>(file); }
            catch (Exception e) { Mod.Logger.Warning("Could not read ModConfig/{0}, using the defaults: {1}", file, e.Message); }
            if (config == null)
            {
                config = make();
                try { api.StoreModConfig(config, file); } catch (Exception) { }
            }
            return config;
        }

        public override void Dispose()
        {
            Screens?.Dispose();
            Screens = null;
            Config = new ServerConfig();
            ClientSettings = new ClientConfig();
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

        /// <summary>At most this many screens run a browser at once (the nearest ones).</summary>
        public int MaxActiveScreens { get; set; } = 4;

        public int ScreenWidth { get; set; } = 1280;
        public int ScreenHeight { get; set; } = 720;
        public int FrameRate { get; set; } = 30;

        /// <summary>Play web page sound from the computer in the world (fades with distance). Off = from your speakers, only near the screen.</summary>
        public bool InWorldSound { get; set; } = true;

        /// <summary>Distance (blocks) at which a computer's sound has faded out completely.</summary>
        public float SoundRange { get; set; } = 24f;

        /// <summary>Overall loudness of web page sound, 0..1.</summary>
        public float Volume { get; set; } = 1f;
    }
}
