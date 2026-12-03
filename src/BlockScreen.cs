using System.Linq;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace IngameComputer
{
    /// <summary>
    /// A touch-screen panel: a thin plate at the back of its block. Panels facing the same way that fill a rectangle
    /// in one plane join into one big screen. Right-click touches the page (a click there); sneak + right-click opens
    /// the computer window for the whole screen.
    /// </summary>
    public class BlockScreen : BlockComputer
    {
        public override bool TryPlaceBlock(IWorldAccessor world, IPlayer byPlayer, ItemStack itemstack, BlockSelection blockSel, ref string failureCode)
        {
            if (!CanPlaceBlock(world, byPlayer, blockSel, ref failureCode)) return false;
            // Placed against another panel's side: face the same way, so walls are easy to extend.
            BlockFacing face = null;
            if (blockSel.Face != null)
            {
                BlockPos against = blockSel.Position.AddCopy(blockSel.Face.Opposite);
                if (world.BlockAccessor.GetBlock(against) is BlockScreen other && other.Facing.Axis != blockSel.Face.Axis)
                    face = other.Facing;
            }
            if (face == null)
            {
                Vec3d viewer = byPlayer?.Entity?.Pos?.XYZ ?? blockSel.Position.ToVec3d().Add(0.5, 0, -1);
                face = FacingTowards(viewer, blockSel.Position);
            }
            Block oriented = world.GetBlock(CodeWithVariant("side", face.Code));
            if (oriented == null) return false;
            return oriented.DoPlaceBlock(world, byPlayer, blockSel, itemstack);
        }

        public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
        {
            if (!(world.BlockAccessor.GetBlockEntity(blockSel.Position) is BlockEntityScreen be))
                return base.OnBlockInteractStart(world, byPlayer, blockSel);
            if (world.Side == EnumAppSide.Client)
            {
                var ctl = byPlayer?.Entity?.Controls;
                bool sneak = ctl != null && (ctl.ShiftKey || ctl.Sneak);
                IngameComputerModSystem.Screens?.TouchOrOpen(be, blockSel, sneak);
            }
            return true;
        }

        public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
        {
            return new[]
            {
                new WorldInteraction { ActionLangCode = "ingamecomputer:blockhelp-touch", MouseButton = EnumMouseButton.Right },
                new WorldInteraction { ActionLangCode = "ingamecomputer:blockhelp-open", MouseButton = EnumMouseButton.Right, HotKeyCode = "shift" },
            }.Append(GetBaseHelp(world, selection, forPlayer));
        }

        private WorldInteraction[] GetBaseHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
        {
            // Skip BlockComputer's "use computer" line.
            return (base.GetPlacedBlockInteractionHelp(world, selection, forPlayer) ?? new WorldInteraction[0])
                .Where(w => w.ActionLangCode != "ingamecomputer:blockhelp-use").ToArray();
        }
    }
}
