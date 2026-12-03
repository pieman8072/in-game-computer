using System;
using System.Linq;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace IngameComputer
{
    /// <summary>
    /// Your own browser settings (this PC only, saved in ModConfig/ingamecomputer-client.json): DNS, browser identity,
    /// picture size, frame rate and in-world sound. Opens beside the computer window from its Settings button.
    /// </summary>
    public class GuiDialogComputerSettings : GuiDialog
    {
        private static readonly string[] Sizes = { "1280x720", "1600x900", "1920x1080", "2560x1440" };
        private static readonly string[] Rates = { "15", "30", "60" };
        private static readonly string[] Detail = { "240", "360", "480", "640" };
        private static readonly string[] Limits = { "1", "2", "3", "4", "6", "8", "12" };
        private static readonly string[] Zooms = { "0", "50", "75", "100", "125", "150", "175", "200", "250", "300" };

        private readonly ScreenManager manager;
        private readonly long tickId;

        public override string ToggleKeyCombinationCode => null;

        public GuiDialogComputerSettings(ICoreClientAPI capi, ScreenManager manager) : base(capi)
        {
            this.manager = manager;
            Compose();
            tickId = capi.Event.RegisterGameTickListener(_ => UpdateNotes(), 500);
        }

        private static ClientConfig Cfg => IngameComputerModSystem.ClientSettings;
        private static string L(string key, params object[] args) => Lang.Get("ingamecomputer:" + key, args);

        private void Compose()
        {
            const double w = 440, box = 28, gap = 10;
            CairoFont labelFont = CairoFont.WhiteSmallText();
            CairoFont help = CairoFont.WhiteDetailText();
            ElementBounds Label(string key) => Next(TextHeight(labelFont, L(key), w));
            ElementBounds Help(string key) => Next(TextHeight(help, L(key), w));
            double y = GuiStyle.TitleBarHeight + 6;
            ElementBounds Next(double h) { var b = ElementBounds.Fixed(0, y, w, h); y += h; return b; }

            var dnsLabel = Label("settings-dns"); var dns = Next(box); var dnsHelp = Help("settings-dns-help"); y += gap;
            var uaLabel = Label("settings-ua"); var ua = Next(box); var uaHelp = Help("settings-ua-help"); y += gap;
            var zoomLabel = Label("settings-zoom"); var zoom = Next(box); y += gap;
            var sizeLabel = Label("settings-size"); var size = Next(box); y += gap;
            var rateLabel = Label("settings-rate"); var rate = Next(box); y += gap;
            var detailLabel = Label("settings-detail"); var detail = Next(box); y += gap;
            var maxLabel = Label("settings-max"); var max = Next(box); y += gap;
            var soundLabel = ElementBounds.Fixed(40, y + 4, w - 40, 22);
            var sound = ElementBounds.Fixed(0, y, 30, 30); y += 30 + gap;
            var keepLabel = ElementBounds.Fixed(40, y + 4, w - 40, 22);
            var keep = ElementBounds.Fixed(0, y, 30, 30); y += 30 + gap;
            var safetyBtn = ElementBounds.Fixed(0, y, 160, 28); y += 28 + gap;
            var notes = Next(60);

            ElementBounds bg = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bg.BothSizing = ElementSizing.FitToChildren;
            bg.WithChildren(dnsLabel, dns, dnsHelp, uaLabel, ua, uaHelp, zoomLabel, zoom, sizeLabel, size, rateLabel, rate, detailLabel, detail, maxLabel, max, soundLabel, sound, keepLabel, keep, safetyBtn, notes);
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.RightMiddle)
                .WithFixedAlignmentOffset(-GuiStyle.DialogToScreenPadding, 0);

            // DNS: presets, plus the custom address from the config file if there is one.
            var dnsCodes = CefEnvironment.DnsPresets.Select(p => p.code).ToList();
            var dnsNames = CefEnvironment.DnsPresets.Select(p => p.name).ToList();
            string curDns = Cfg.Dns ?? "";
            int dnsIndex = dnsCodes.FindIndex(c => string.Equals(c, curDns, StringComparison.OrdinalIgnoreCase));
            if (dnsIndex < 0) { dnsCodes.Add(curDns); dnsNames.Add(L("settings-dns-custom", curDns)); dnsIndex = dnsCodes.Count - 1; }

            string[] uaCodes = { "", "firefox" };
            string[] uaNames = { L("settings-ua-normal"), L("settings-ua-firefox") };
            int uaIndex = CefEnvironment.FirefoxModeFor(Cfg.UserAgent) ? 1 : 0;

            var sizes = Sizes.ToList();
            string curSize = $"{Cfg.ScreenWidth}x{Cfg.ScreenHeight}";
            if (!sizes.Contains(curSize)) sizes.Add(curSize);
            var limits = Limits.ToList();
            if (!limits.Contains(Cfg.MaxActiveScreens.ToString())) limits.Add(Cfg.MaxActiveScreens.ToString());
            var zooms = Zooms.ToList();
            if (!zooms.Contains(Cfg.PageZoom.ToString())) zooms.Add(Cfg.PageZoom.ToString());
            var details = Detail.ToList();
            if (!details.Contains(Cfg.ScreenPixelsPerBlock.ToString())) details.Add(Cfg.ScreenPixelsPerBlock.ToString());
            var rates = Rates.ToList();
            if (!rates.Contains(Cfg.FrameRate.ToString())) rates.Add(Cfg.FrameRate.ToString());

            SingleComposer = capi.Gui.CreateCompo("ingamecomputer-settings", dialogBounds)
                .AddShadedDialogBG(bg)
                .AddDialogTitleBar(L("settings-title"), () => TryClose())
                .BeginChildElements(bg)
                    .AddStaticText(L("settings-dns"), labelFont, dnsLabel)
                    .AddDropDown(dnsCodes.ToArray(), dnsNames.ToArray(), dnsIndex, OnDns, dns, "dns")
                    .AddStaticText(L("settings-dns-help"), help, dnsHelp)
                    .AddStaticText(L("settings-ua"), labelFont, uaLabel)
                    .AddDropDown(uaCodes, uaNames, uaIndex, OnUserAgent, ua, "ua")
                    .AddStaticText(L("settings-ua-help"), help, uaHelp)
                    .AddStaticText(L("settings-zoom"), labelFont, zoomLabel)
                    .AddDropDown(zooms.ToArray(), zooms.Select(z => z == "0" ? L("settings-zoom-auto") : z + " %").ToArray(), zooms.IndexOf(Cfg.PageZoom.ToString()), OnZoom, zoom, "zoom")
                    .AddStaticText(L("settings-size"), labelFont, sizeLabel)
                    .AddDropDown(sizes.ToArray(), sizes.ToArray(), sizes.IndexOf(curSize), OnSize, size, "size")
                    .AddStaticText(L("settings-rate"), labelFont, rateLabel)
                    .AddDropDown(rates.ToArray(), rates.Select(r => r + " fps").ToArray(), rates.IndexOf(Cfg.FrameRate.ToString()), OnRate, rate, "rate")
                    .AddStaticText(L("settings-detail"), labelFont, detailLabel)
                    .AddDropDown(details.ToArray(), details.Select(d => L("settings-detail-px", d)).ToArray(), details.IndexOf(Cfg.ScreenPixelsPerBlock.ToString()), OnDetail, detail, "detail")
                    .AddStaticText(L("settings-max"), labelFont, maxLabel)
                    .AddDropDown(limits.ToArray(), limits.ToArray(), limits.IndexOf(Cfg.MaxActiveScreens.ToString()), OnMax, max, "max")
                    .AddSwitch(OnSound, sound, "sound")
                    .AddStaticText(L("settings-sound"), labelFont, soundLabel)
                    .AddSwitch(OnKeep, keep, "keep")
                    .AddStaticText(L("settings-keep"), labelFont, keepLabel)
                    .AddSmallButton(L("settings-safety"), () => { manager.ShowSafety(false); return true; }, safetyBtn, EnumButtonStyle.Small, "safety")
                    .AddDynamicText("", help, notes, "notes")
                .EndChildElements()
                .Compose();
            SingleComposer.GetSwitch("sound").SetValue(Cfg.InWorldSound);
            SingleComposer.GetSwitch("keep").SetValue(Cfg.KeepRunning);
            UpdateNotes();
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

        private void Save() => IngameComputerModSystem.SaveClientSettings(capi);

        private void OnDns(string code, bool selected)
        {
            Cfg.Dns = code ?? "";
            Save();
            CefEnvironment.ApplyDns(Cfg.Dns); // takes effect right away
            manager.ReloadScreens();
            UpdateNotes();
        }

        private void OnUserAgent(string code, bool selected)
        {
            Cfg.UserAgent = code ?? "";
            Save();
            UpdateNotes();
        }

        private void OnSize(string code, bool selected)
        {
            var parts = (code ?? "").Split('x');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return;
            Cfg.ScreenWidth = w;
            Cfg.ScreenHeight = h;
            Save();
            manager.RestartScreens();
        }

        private void OnRate(string code, bool selected)
        {
            if (!int.TryParse(code, out int fps)) return;
            Cfg.FrameRate = fps;
            Save();
            manager.RestartScreens();
        }

        private void OnZoom(string code, bool selected)
        {
            if (!int.TryParse(code, out int z)) return;
            Cfg.PageZoom = z;
            Save();
            manager.ApplyZoom();
        }

        private void OnDetail(string code, bool selected)
        {
            if (!int.TryParse(code, out int ppb)) return;
            Cfg.ScreenPixelsPerBlock = ppb;
            Save();
            manager.RestartScreens();
        }

        private void OnMax(string code, bool selected)
        {
            if (!int.TryParse(code, out int n)) return;
            Cfg.MaxActiveScreens = Math.Max(1, n);
            Save(); // takes effect within half a second (the farthest screens stop first)
        }

        private void OnKeep(bool on)
        {
            Cfg.KeepRunning = on;
            Save();
        }

        private void OnSound(bool on)
        {
            Cfg.InWorldSound = on;
            Save();
            manager.RestartScreens();
        }

        private void UpdateNotes()
        {
            if (!IsOpened() || SingleComposer == null) return;
            string note = "";
            bool engineRunning = CefEnvironment.State == EngineState.Ready;
            if (engineRunning && CefEnvironment.FirefoxModeFor(Cfg.UserAgent) != CefEnvironment.FirefoxMode)
                note += L("settings-restart") + "\n";
            if (engineRunning && Cfg.SafeMode != CefEnvironment.RunningSafeMode)
                note += L("settings-restart-safe") + "\n";
            if (engineRunning && !string.IsNullOrEmpty(CefEnvironment.DnsStatus))
                note += L("settings-dns-now", CefEnvironment.DnsStatus);
            SingleComposer.GetDynamicText("notes")?.SetNewText(note.Trim());
        }

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            capi.Event.UnregisterGameTickListener(tickId);
        }
    }
}
