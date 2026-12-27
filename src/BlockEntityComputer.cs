using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace IngameComputer
{
    /// <summary>
    /// Saves and syncs what a computer shows: the page address and its loudness. The server decides (every player's
    /// screen loads the same address); each client runs its own browser for it (see <see cref="ScreenManager"/>).
    /// </summary>
    public class BlockEntityComputer : BlockEntity
    {
        public const int PacketNavigate = 1001, PacketVolume = 1002, PacketSound = 1003;
        /// <summary>Client: may this site be shown here at all? (For a page whose address is too long to share.) Only a refusal is answered.</summary>
        public const int PacketCheckSite = 1004;
        /// <summary>Server: the address in this packet, which this player sent, was refused.</summary>
        public const int PacketRefused = 1005;

        /// <summary>How far away (blocks) a player may be to use a computer, or a wall's nearest panel.</summary>
        public const double UseRange = 16;

        public string Url = "";
        /// <summary>
        /// Name of the player who opened the current page ("" for the home page / unknown). For showing only ("X opened
        /// ..."): clients decide what loads from their own records, never from this.
        /// </summary>
        public string OpenedBy = "";
        /// <summary>Saved before 1.3.0 (no record of who opened the page): treated like another player's page.</summary>
        public const string UnknownOpener = "?";
        /// <summary>0..100.</summary>
        public int Volume = 80;

        private readonly Dictionary<string, long> lastSoundMs = new Dictionary<string, long>();

        public BlockFacing Facing => (Block as BlockComputer)?.Facing ?? BlockFacing.NORTH;

        public override void Initialize(ICoreAPI api)
        {
            base.Initialize(api);
            if (api.Side == EnumAppSide.Client) IngameComputerModSystem.Screens?.Register(this);
        }

        public override void OnBlockPlaced(ItemStack byItemStack = null)
        {
            base.OnBlockPlaced(byItemStack);
            if (Api?.Side == EnumAppSide.Server && string.IsNullOrEmpty(Url))
            {
                string home = UrlRules.Normalize(IngameComputerModSystem.Config.HomePage);
                Url = MayShow(home, out _) ? home : "about:blank";
                MarkDirty();
            }
        }

        public override void OnBlockRemoved()
        {
            base.OnBlockRemoved();
            if (Api?.Side == EnumAppSide.Client) IngameComputerModSystem.Screens?.Unregister(Pos);
        }

        public override void OnBlockUnloaded()
        {
            base.OnBlockUnloaded();
            if (Api?.Side == EnumAppSide.Client) IngameComputerModSystem.Screens?.Unregister(Pos);
        }

        /// <summary>Client: open the browser window for this computer.</summary>
        public void OpenScreen() => IngameComputerModSystem.Screens?.OpenDialog(this);

        // ------------------------------------------------------------------ saving / syncing

        public override void ToTreeAttributes(ITreeAttribute tree)
        {
            base.ToTreeAttributes(tree);
            tree.SetString("igcUrl", Url ?? "");
            tree.SetInt("igcVolume", Volume);
            tree.SetString("igcBy", OpenedBy ?? "");
        }

        public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldAccessForResolve)
        {
            base.FromTreeAttributes(tree, worldAccessForResolve);
            Url = tree.GetString("igcUrl", "") ?? "";
            Volume = GameMath.Clamp(tree.GetInt("igcVolume", 80), 0, 100);
            OpenedBy = tree.HasAttribute("igcBy") ? tree.GetString("igcBy", "") ?? "" : UnknownOpener;
            if (Api?.Side == EnumAppSide.Client) IngameComputerModSystem.Screens?.OnServerUpdate(this);
        }

        // ------------------------------------------------------------------ server rules (player-free, self-tested)

        /// <summary>
        /// Server: set the page from address-bar text. Empty text means the home page. Returns false (with a lang key in
        /// <paramref name="reason"/>) for things a shared screen must not open. The address is stored in its canonical
        /// spelling (<see cref="UrlRules.Canonical"/>), and the block and allow lists are checked against that.
        /// Clients check every address again themselves; this is the server keeping its own world tidy.
        /// </summary>
        public virtual bool TrySetUrl(string text, out string reason)
        {
            ServerConfig cfg = IngameComputerModSystem.Config;
            string url = string.IsNullOrWhiteSpace(text)
                ? UrlRules.Normalize(cfg.HomePage, cfg.SearchUrl)
                : UrlRules.Normalize(text, cfg.SearchUrl);
            if (!MayShow(url, out reason)) return false;
            Url = url;
            MarkDirty(); // also for the same page: it answers whoever asked for it, and syncs who opened it
            return true;
        }

        /// <summary>Server: may computers show this address (canonical, or null for none)? If not, <paramref name="reason"/> is a lang key.</summary>
        public static bool MayShow(string url, out string reason)
        {
            ServerConfig cfg = IngameComputerModSystem.Config;
            if (url == null) reason = "ingamecomputer:error-badurl";
            else if (IngameComputerModSystem.SiteListsUnknown) reason = "ingamecomputer:error-settings";
            else if (IsBlocked(url, cfg.BlockedHosts)) reason = "ingamecomputer:error-blocked";
            else if (!IsAllowed(url, cfg.AllowedHosts)) reason = "ingamecomputer:error-notallowed";
            else reason = null;
            return reason == null;
        }

        /// <summary>True if the server has no allow-list, or the site is on it.</summary>
        public static bool IsAllowed(string url, List<string> allowedHosts)
        {
            if (allowedHosts == null || allowedHosts.Count(h => !string.IsNullOrWhiteSpace(h)) == 0) return true;
            return HostMatches(url, allowedHosts);
        }

        /// <summary>The address's host is one of <paramref name="hosts"/> or below one ("youtube.com" matches music.youtube.com).</summary>
        public static bool HostMatches(string url, IEnumerable<string> hosts)
        {
            string host = UrlRules.Host(url);
            if (host.Length == 0 || hosts == null) return false;
            foreach (string b in hosts)
            {
                string h = UrlRules.HostEntry(b);
                if (h.StartsWith("www.")) h = h.Substring(4);
                if (h.Length == 0) continue;
                if (host == h || host.EndsWith("." + h)) return true;
            }
            return false;
        }

        public static bool IsBlocked(string url, List<string> blockedHosts)
        {
            string host = UrlRules.Host(url);
            if (host.Length == 0 || blockedHosts == null) return false;
            foreach (string b in blockedHosts)
            {
                string h = UrlRules.HostEntry(b);
                if (h.Length == 0) continue;
                if (host == h || host.EndsWith("." + h)) return true;
            }
            return false;
        }

        public virtual void SetVolume(int volume)
        {
            int v = GameMath.Clamp(volume, 0, 100);
            if (v == Volume) return;
            Volume = v;
            MarkDirty(); // the block looks the same: no need to redraw it
        }

        /// <summary>
        /// Only game sound files (sounds/....ogg) may be played from the Sounds app. A dedicated server has no sound
        /// files, so only the client can check the file exists; the server checks the name.
        /// </summary>
        public static bool IsPlayableSound(ICoreAPI api, AssetLocation loc)
        {
            if (loc == null || loc.Path == null || loc.Domain == null) return false;
            if (!loc.Path.StartsWith("sounds/") || !loc.Path.EndsWith(".ogg") || loc.Path.Contains("..")) return false;
            if (loc.Domain != "game" && !api.ModLoader.IsModEnabled(loc.Domain)) return false;
            return api.Side == EnumAppSide.Server || api.Assets.Exists(loc);
        }

        /// <summary>Server: play a game sound from this computer for everyone nearby. False if refused.</summary>
        public bool PlaySound(AssetLocation loc, string byPlayerUid)
        {
            if (!IsPlayableSound(Api, loc)) return false;
            long now = Api.World.ElapsedMilliseconds;
            string key = byPlayerUid ?? "";
            if (lastSoundMs.TryGetValue(key, out long last) && now - last < 250) return false;
            lastSoundMs[key] = now;
            Api.World.PlaySoundAt(loc, Pos.X + 0.5, Pos.InternalY + 0.5, Pos.Z + 0.5, null, false,
                IngameComputerModSystem.Config.SoundRange, Volume / 100f);
            return true;
        }

        public override void OnReceivedClientPacket(IPlayer fromPlayer, int packetid, byte[] data)
        {
            base.OnReceivedClientPacket(fromPlayer, packetid, data);
            if (packetid != PacketNavigate && packetid != PacketVolume && packetid != PacketSound && packetid != PacketCheckSite) return;
            if (fromPlayer == null || !IngameComputerModSystem.Limit.Allow(fromPlayer.PlayerUID, Api.World.ElapsedMilliseconds)) return;
            string text = data == null ? "" : Encoding.UTF8.GetString(data);
            bool page = packetid == PacketNavigate || packetid == PacketCheckSite;
            if (!InReach(fromPlayer.Entity?.Pos.XYZ))
            {
                Refuse(fromPlayer, page ? text : null, "ingamecomputer:error-toofar");
                return;
            }
            if (!Api.World.Claims.TryAccess(fromPlayer, Pos, EnumBlockAccessFlags.Use)) // (tells the player itself)
            {
                Refuse(fromPlayer, page ? text : null, null);
                return;
            }
            switch (packetid)
            {
                case PacketNavigate:
                    if (text.Length > UrlRules.MaxLength) text = text.Substring(0, UrlRules.MaxLength);
                    // Who opened it goes out in the same update as the address, for the notice other players see
                    // ("X opened ..."). Their games decide by their own records whether it loads, not by this name.
                    string prevBy = OpenedBy;
                    OpenedBy = fromPlayer.PlayerName ?? "";
                    if (!TrySetUrl(text, out string reason))
                    {
                        OpenedBy = prevBy;
                        Refuse(fromPlayer, text, reason);
                    }
                    break;
                case PacketCheckSite:
                    if (!MayShow(UrlRules.Canonical(text), out string why)) Refuse(fromPlayer, text, why);
                    break;
                case PacketVolume:
                    if (int.TryParse(text, out int v)) SetVolume(v);
                    break;
                case PacketSound:
                    if (text.Length < 300) PlaySound(new AssetLocation(text), fromPlayer.PlayerUID);
                    break;
            }
        }

        /// <summary>Server: tell a player why something was refused. With <paramref name="text"/> (the address they sent)
        /// their game also puts their screen back to what everyone else sees.</summary>
        private void Refuse(IPlayer toPlayer, string text, string reason)
        {
            if (!(toPlayer is IServerPlayer player)) return;
            if (reason != null) player.SendIngameError("ingamecomputer-url", Lang.GetL(player.LanguageCode ?? "en", reason));
            if (text != null) (Api as ICoreServerAPI)?.Network.SendBlockEntityPacket(player, Pos, PacketRefused, Encoding.UTF8.GetBytes(text));
        }

        public override void OnReceivedServerPacket(int packetid, byte[] data)
        {
            base.OnReceivedServerPacket(packetid, data);
            if (packetid == PacketRefused) IngameComputerModSystem.Screens?.OnServerRefused(this, data == null ? "" : Encoding.UTF8.GetString(data));
        }

        /// <summary>Is a player at <paramref name="at"/> near enough to use this computer?</summary>
        public bool InReach(Vec3d at) => at != null && DistanceTo(at) <= UseRange;

        protected virtual double DistanceTo(Vec3d at) => Distance(Pos, at);

        protected static double Distance(BlockPos pos, Vec3d at) => new Vec3d(pos.X + 0.5, pos.InternalY + 0.5, pos.Z + 0.5).DistanceTo(at);

        /// <summary>Client: the picture this block entity drives, or null (a panel that isn't the wall's bottom-left one).</summary>
        public virtual DisplayInfo GetDisplay(IBlockAccessor ba) => DisplayInfo.ForComputer(this);

        public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
        {
            base.GetBlockInfo(forPlayer, dsc);
            string host = UrlRules.Host(Url);
            if (host.Length > 0) dsc.AppendLine(Lang.Get("ingamecomputer:info-showing", host));
            dsc.AppendLine(Lang.Get("ingamecomputer:info-volume", Volume));
        }
    }
}
