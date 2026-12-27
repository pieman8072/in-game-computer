using System;
using System.Collections.Generic;
using System.Linq;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace IngameComputer
{
    /// <summary>
    /// Browser safety choices. Shown once about 45 s after the first world load (so it doesn't add to the busy start),
    /// and from Settings > Safety. Choices are this player's own (client config); in single player the world's
    /// allowed websites can be set too.
    /// </summary>
    public class GuiDialogComputerSafety : GuiDialog
    {
        private readonly ScreenManager manager;
        private readonly bool firstTime;
        private bool ask, safe, safeServers, trustSingle, noShort;

        public override string ToggleKeyCombinationCode => null;
        public override EnumDialogType DialogType => EnumDialogType.Dialog;

        public GuiDialogComputerSafety(ICoreClientAPI capi, ScreenManager manager, bool firstTime) : base(capi)
        {
            this.manager = manager;
            this.firstTime = firstTime;
            var cfg = IngameComputerModSystem.ClientSettings;
            ask = cfg.AskBeforeOthersPages;
            safe = cfg.SafeMode;
            safeServers = cfg.SafeModeOnServers;
            trustSingle = cfg.TrustAllInSinglePlayer;
            noShort = cfg.BlockLinkShorteners;
            Compose();
        }

        private static string L(string key, params object[] args) => Lang.Get("ingamecomputer:" + key, args);

        private void Compose()
        {
            var cfg = IngameComputerModSystem.ClientSettings;
            bool single = capi.IsSinglePlayer;
            const double w = 560, gap = 10;
            CairoFont text = CairoFont.WhiteSmallText();
            CairoFont help = CairoFont.WhiteDetailText();
            double y = GuiStyle.TitleBarHeight + 6;
            ElementBounds Next(double h) { var b = ElementBounds.Fixed(0, y, w, h); y += h; return b; }
            (ElementBounds sw, ElementBounds label) Switch(string key)
            {
                double h = TextHeight(text, L(key), w - 40);
                var sw = ElementBounds.Fixed(0, y, 30, 30);
                var lb = ElementBounds.Fixed(40, y + 2, w - 40, h);
                y += Math.Max(30, h) + gap;
                return (sw, lb);
            }

            var intro = Next(TextHeight(help, L("safety-intro"), w)); y += gap;
            var (askSw, askLabel) = Switch("safety-ask");
            var (safeSrvSw, safeSrvLabel) = Switch("safety-safe-servers");
            var (safeSw, safeLabel) = Switch("safety-safe");
            var (shortSw, shortLabel) = Switch("safety-short");
            var (spSw, spLabel) = Switch("safety-single");
            var trustedLabel = Next(TextHeight(text, L("safety-trusted"), w)); var trusted = Next(30); y += gap;
            var allowedLabel = Next(single ? TextHeight(text, L("safety-allowed"), w) : TextHeight(help, L("safety-allowed-server"), w)); ElementBounds allowed = single ? Next(30) : null; y += gap;
            var save = ElementBounds.Fixed(0, y, 160, 30); y += 30;

            var children = new List<ElementBounds> { intro, askSw, askLabel, safeSrvSw, safeSrvLabel, safeSw, safeLabel, shortSw, shortLabel, spSw, spLabel, trustedLabel, trusted, allowedLabel, save };
            if (allowed != null) children.Add(allowed);
            ElementBounds bg = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bg.BothSizing = ElementSizing.FitToChildren;
            bg.WithChildren(children.ToArray());
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

            var c = capi.Gui.CreateCompo("ingamecomputer-safety", dialogBounds)
                .AddShadedDialogBG(bg)
                .AddDialogTitleBar(L("safety-title"), () => TryClose())
                .BeginChildElements(bg)
                    .AddStaticText(L("safety-intro"), help, intro)
                    .AddSwitch(on => ask = on, askSw, "ask")
                    .AddStaticText(L("safety-ask"), text, askLabel)
                    .AddSwitch(on => safeServers = on, safeSrvSw, "safeservers")
                    .AddStaticText(L("safety-safe-servers"), text, safeSrvLabel)
                    .AddSwitch(on => safe = on, safeSw, "safe")
                    .AddStaticText(L("safety-safe"), text, safeLabel)
                    .AddSwitch(on => noShort = on, shortSw, "short")
                    .AddStaticText(L("safety-short"), text, shortLabel)
                    .AddSwitch(on => trustSingle = on, spSw, "single")
                    .AddStaticText(L("safety-single"), text, spLabel)
                    .AddStaticText(L("safety-trusted"), text, trustedLabel)
                    .AddTextInput(trusted, _ => { }, help, "trusted")
                    .AddStaticText(single ? L("safety-allowed") : L("safety-allowed-server"), single ? text : help, allowedLabel);
            if (allowed != null) c.AddTextInput(allowed, _ => { }, help, "allowed");
            SingleComposer = c
                    .AddSmallButton(L("safety-save"), OnSave, save, EnumButtonStyle.Normal, "save")
                .EndChildElements()
                .Compose();

            SingleComposer.GetSwitch("ask").SetValue(ask);
            SingleComposer.GetSwitch("safe").SetValue(safe);
            SingleComposer.GetSwitch("safeservers").SetValue(safeServers);
            SingleComposer.GetSwitch("single").SetValue(trustSingle);
            SingleComposer.GetSwitch("short").SetValue(noShort);
            SingleComposer.GetTextInput("trusted").SetValue(string.Join(", ", cfg.TrustedHosts ?? new string[0]));
            if (allowed != null)
                SingleComposer.GetTextInput("allowed").SetValue(string.Join(", ", IngameComputerModSystem.Config?.AllowedHosts ?? new List<string>()));
        }

        /// <summary>Height (unscaled GUI units) that <paramref name="text"/> needs when wrapped to <paramref name="width"/>.</summary>
        private double TextHeight(CairoFont font, string text, double width)
        {
            try
            {
                double h = capi.Gui.Text.GetMultilineTextHeight(font, text, GuiElement.scaled(width)) / RuntimeEnv.GUIScale;
                return Math.Ceiling(h * 1.08) + 2;
            }
            catch { return 22 * Math.Ceiling(text.Length / (width / 8.0)); }
        }

        private static List<string> Hosts(string text) =>
            (text ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(h => UrlRules.Host(h.Contains("://") ? h : "https://" + h))
                .Where(h => h.Length > 0)
                .Distinct()
                .ToList();

        private bool OnSave()
        {
            var cfg = IngameComputerModSystem.ClientSettings;
            cfg.AskBeforeOthersPages = ask;
            cfg.SafeMode = safe;
            cfg.SafeModeOnServers = safeServers;
            cfg.TrustAllInSinglePlayer = trustSingle;
            cfg.BlockLinkShorteners = noShort;
            cfg.TrustedHosts = Hosts(SingleComposer.GetTextInput("trusted").GetText()).ToArray();
            cfg.SafetyChosen = true;
            IngameComputerModSystem.SaveClientSettings(capi);

            if (capi.IsSinglePlayer && SingleComposer.GetTextInput("allowed") is GuiElementTextInput allowedInput)
                SaveAllowedHosts(Hosts(allowedInput.GetText()));

            manager.SafetyChanged(); // takes effect now, safe mode included (pages reload in new processes)
            TryClose();
            return true;
        }

        /// <summary>Single player: the world's server is this game, so its allow-list can be set here.</summary>
        private void SaveAllowedHosts(List<string> hosts)
        {
            try
            {
                // Read the file fresh so nothing else in it changes.
                var server = capi.LoadModConfig<ServerConfig>(IngameComputerModSystem.ModId + ".json") ?? new ServerConfig();
                server.AllowedHosts = hosts;
                capi.StoreModConfig(server, IngameComputerModSystem.ModId + ".json");
                // In single player the server part of the mod runs in this same game: apply it right away.
                if (IngameComputerModSystem.Config != null) IngameComputerModSystem.Config.AllowedHosts = new List<string>(hosts);
            }
            catch (Exception e)
            {
                capi.Logger.Warning("[ingamecomputer] Could not save the allowed websites: {0}", e.Message);
                capi.ShowChatMessage(Lang.Get("ingamecomputer:settings-allowed-notsaved", IngameComputerModSystem.ServerConfigFile));
            }
        }

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            // Closed without saving the first time: keep the defaults, don't ask again.
            if (firstTime && !IngameComputerModSystem.ClientSettings.SafetyChosen)
            {
                IngameComputerModSystem.ClientSettings.SafetyChosen = true;
                IngameComputerModSystem.SaveClientSettings(capi);
            }
        }
    }
}
