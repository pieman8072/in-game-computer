using System.Linq;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace IngameComputer
{
    /// <summary>
    /// A touch-screen panel. Every panel of a wall keeps the same page and volume (the server copies changes to all of
    /// them); the bottom-left panel's browser draws the picture over the whole wall.
    /// </summary>
    public class BlockEntityScreen : BlockEntityComputer
    {
        public ScreenGroup Group(IBlockAccessor ba) => ScreenLayout.Find(ba, Pos, Facing);

        public override void OnBlockPlaced(ItemStack byItemStack = null)
        {
            if (Api?.Side == EnumAppSide.Server && string.IsNullOrEmpty(Url))
            {
                // Joining a wall: show what it shows.
                var g = Group(Api.World.BlockAccessor);
                foreach (BlockPos p in g.Members)
                {
                    if (p.Equals(Pos)) continue;
                    if (Api.World.BlockAccessor.GetBlockEntity(p) is BlockEntityScreen other && !string.IsNullOrEmpty(other.Url))
                    {
                        Url = other.Url;
                        Volume = other.Volume;
                        OpenedBy = other.OpenedBy;
                        break;
                    }
                }
            }
            base.OnBlockPlaced(byItemStack);
            if (Api?.Side == EnumAppSide.Server) Propagate();
        }

        public override bool TrySetUrl(string text, out string reason)
        {
            bool ok = base.TrySetUrl(text, out reason);
            if (ok) Propagate();
            return ok;
        }

        public override void SetVolume(int volume)
        {
            base.SetVolume(volume);
            Propagate();
        }

        /// <summary>Server: give every joined panel this panel's page and volume.</summary>
        public int Propagate()
        {
            if (Api == null || Api.Side != EnumAppSide.Server) return 0;
            int changed = 0;
            foreach (BlockPos p in Group(Api.World.BlockAccessor).Members)
            {
                if (p.Equals(Pos) || !(Api.World.BlockAccessor.GetBlockEntity(p) is BlockEntityScreen other)) continue;
                if (other.Url == Url && other.Volume == Volume && other.OpenedBy == OpenedBy) continue;
                other.Url = Url;
                other.Volume = Volume;
                other.OpenedBy = OpenedBy;
                other.MarkDirty();
                changed++;
            }
            return changed;
        }

        /// <summary>To the wall's nearest panel: the one that holds the page can be 32 blocks from where someone stands.</summary>
        protected override double DistanceTo(Vec3d at) => Group(Api.World.BlockAccessor).Members.Min(p => Distance(p, at));

        public override DisplayInfo GetDisplay(IBlockAccessor ba)
        {
            var g = Group(ba);
            if (!g.Valid || !g.Origin.Equals(Pos)) return null;
            return ScreenLayout.Display(g, this);
        }

        public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
        {
            base.GetBlockInfo(forPlayer, dsc);
            if (Api == null) return;
            var g = Group(Api.World.BlockAccessor);
            if (g.TooBig) dsc.AppendLine(Lang.Get("ingamecomputer:info-screen-toobig", ScreenLayout.MaxSide));
            else if (!g.IsRectangle) dsc.AppendLine(Lang.Get("ingamecomputer:info-screen-notrect"));
            else dsc.AppendLine(Lang.Get("ingamecomputer:info-screen-size", g.Cols, g.Rows));
        }
    }
}
