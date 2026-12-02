using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace IngameComputer
{
    /// <summary>
    /// The computer: a monitor on a stand with a keyboard. Variant "side" = the direction the screen faces.
    /// Placed facing the player; right-click opens the browser window.
    /// </summary>
    public class BlockComputer : Block
    {
        public BlockFacing Facing => BlockFacing.FromCode(Variant["side"]) ?? BlockFacing.NORTH;

        /// <summary>Which way a screen placed at <paramref name="pos"/> should face to look at someone standing at <paramref name="viewer"/>.</summary>
        public static BlockFacing FacingTowards(Vec3d viewer, BlockPos pos)
        {
            double dx = viewer.X - (pos.X + 0.5);
            double dz = viewer.Z - (pos.Z + 0.5);
            if (System.Math.Abs(dx) > System.Math.Abs(dz)) return dx > 0 ? BlockFacing.EAST : BlockFacing.WEST;
            return dz > 0 ? BlockFacing.SOUTH : BlockFacing.NORTH;
        }

        public override bool TryPlaceBlock(IWorldAccessor world, IPlayer byPlayer, ItemStack itemstack, BlockSelection blockSel, ref string failureCode)
        {
            if (!CanPlaceBlock(world, byPlayer, blockSel, ref failureCode)) return false;
            Vec3d viewer = byPlayer?.Entity?.Pos?.XYZ ?? blockSel.Position.ToVec3d().Add(0.5, 0, -1);
            BlockFacing face = FacingTowards(viewer, blockSel.Position);
            Block oriented = world.GetBlock(CodeWithVariant("side", face.Code));
            if (oriented == null) return false;
            return oriented.DoPlaceBlock(world, byPlayer, blockSel, itemstack);
        }

        public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
        {
            if (world.BlockAccessor.GetBlockEntity(blockSel.Position) is BlockEntityComputer be)
            {
                if (world.Side == EnumAppSide.Client) be.OpenScreen();
                return true;
            }
            return base.OnBlockInteractStart(world, byPlayer, blockSel);
        }

        public override ItemStack OnPickBlock(IWorldAccessor world, BlockPos pos)
        {
            Block north = world.GetBlock(CodeWithVariant("side", "north"));
            return new ItemStack(north ?? this);
        }

        public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1f)
        {
            return new[] { OnPickBlock(world, pos) };
        }

        public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer)
        {
            return new[]
            {
                new WorldInteraction { ActionLangCode = "ingamecomputer:blockhelp-use", MouseButton = EnumMouseButton.Right }
            }.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
        }
    }
}
