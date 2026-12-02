using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace IngameComputer
{
    /// <summary>
    /// The Sounds app: search every game sound (vanilla and installed mods) and play it from the computer for
    /// everyone nearby. The server checks the sound exists and plays it at the computer.
    /// </summary>
    public class GuiDialogComputerSounds : GuiDialog
    {
        private const int MaxShown = 200;
        private readonly ScreenManager manager;
        private readonly BlockEntityComputer be;
        private readonly List<string> all;
        private string selected;

        public override string ToggleKeyCombinationCode => null;

        public GuiDialogComputerSounds(ICoreClientAPI capi, ScreenManager manager, BlockEntityComputer be) : base(capi)
        {
            this.manager = manager;
            this.be = be;
            all = capi.Assets.GetLocations("sounds/")
                .Where(l => l.Path.EndsWith(".ogg"))
                .Select(l => l.ToString())
                .Distinct()
                .OrderBy(s => s)
                .ToList();
            Compose();
        }

        public static string Pretty(string loc)
        {
            // "game:sounds/block/anvil1.ogg" -> "block/anvil1" (other mods keep their domain)
            string domain = loc.Contains(':') ? loc.Substring(0, loc.IndexOf(':')) : "game";
            string path = loc.Substring(loc.IndexOf(':') + 1);
            if (path.StartsWith("sounds/")) path = path.Substring(7);
            if (path.EndsWith(".ogg")) path = path.Substring(0, path.Length - 4);
            return domain == "game" ? path : domain + ": " + path;
        }

        private void Compose()
        {
            double top = GuiStyle.TitleBarHeight + 6;
            ElementBounds search = ElementBounds.Fixed(0, top, 360, 28);
            ElementBounds list = ElementBounds.Fixed(0, top + 36, 360, 28);
            ElementBounds play = ElementBounds.Fixed(0, top + 74, 120, 28);
            ElementBounds count = ElementBounds.Fixed(130, top + 78, 230, 20);
            ElementBounds bg = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bg.BothSizing = ElementSizing.FitToChildren;
            bg.WithChildren(search, list, play, count);
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.RightMiddle)
                .WithFixedAlignmentOffset(-GuiStyle.DialogToScreenPadding, 0);

            var (values, names) = Filter("");
            selected = values.FirstOrDefault();
            SingleComposer = capi.Gui.CreateCompo("ingamecomputer-sounds", dialogBounds)
                .AddShadedDialogBG(bg)
                .AddDialogTitleBar(Lang.Get("ingamecomputer:sounds-title"), () => TryClose())
                .BeginChildElements(bg)
                    .AddTextInput(search, OnSearch, CairoFont.WhiteSmallText(), "search")
                    .AddDropDown(values, names, 0, (code, sel) => selected = code, list, "list")
                    .AddSmallButton(Lang.Get("ingamecomputer:sounds-play"), Play, play, EnumButtonStyle.Normal, "play")
                    .AddDynamicText("", CairoFont.WhiteDetailText(), count, "count")
                .EndChildElements()
                .Compose();
            SingleComposer.GetTextInput("search").SetPlaceHolderText(Lang.Get("ingamecomputer:sounds-search"));
            UpdateCount(values.Length);
        }

        private (string[] values, string[] names) Filter(string text)
        {
            string t = (text ?? "").Trim().ToLowerInvariant();
            var hits = all.Where(s => t.Length == 0 || s.ToLowerInvariant().Contains(t)).Take(MaxShown).ToArray();
            if (hits.Length == 0) return (new[] { "" }, new[] { Lang.Get("ingamecomputer:sounds-none") });
            return (hits, hits.Select(Pretty).ToArray());
        }

        private void OnSearch(string text)
        {
            var (values, names) = Filter(text);
            SingleComposer.GetDropDown("list").SetList(values, names);
            SingleComposer.GetDropDown("list").SetSelectedIndex(0);
            selected = values[0];
            UpdateCount(values[0].Length == 0 ? 0 : values.Length);
        }

        private void UpdateCount(int shown)
        {
            SingleComposer.GetDynamicText("count").SetNewText(Lang.Get("ingamecomputer:sounds-count", shown, all.Count));
        }

        private bool Play()
        {
            if (!string.IsNullOrEmpty(selected)) manager.Send(be.Pos, BlockEntityComputer.PacketSound, selected);
            return true;
        }
    }
}
