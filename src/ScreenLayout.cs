using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace IngameComputer
{
    /// <summary>
    /// What one browser picture is drawn on: a computer's monitor, or a whole wall of joined screen panels.
    /// </summary>
    public sealed class DisplayInfo
    {
        /// <summary>The block entity that holds the page (a computer, or the bottom-left panel of a wall).</summary>
        public BlockEntityComputer Owner;
        public BlockPos Origin;
        public BlockFacing Facing;
        /// <summary>Panels across and up; 0 for a computer.</summary>
        public int Cols, Rows;
        /// <summary>Centre of the picture in the world, and its size in blocks.</summary>
        public Vec3d Center;
        public float Width, Height;
        /// <summary>Panel positions of a wall (null for a computer), for touch and hover.</summary>
        public HashSet<BlockPos> Members;

        public bool IsWall => Cols > 0;
        /// <summary>Changes when the picture needs another size (a new browser).</summary>
        public string SizeKey => IsWall ? Cols + "x" + Rows : "computer";

        public static DisplayInfo ForComputer(BlockEntityComputer be)
        {
            BlockFacing f = be.Facing;
            return new DisplayInfo
            {
                Owner = be, Origin = be.Pos, Facing = f,
                Center = ScreenGeometry.Center(be.Pos, f),
                Width = ScreenGeometry.Width, Height = ScreenGeometry.Height,
            };
        }

        /// <summary>Picture pixel size for this display.</summary>
        public void PixelSize(ClientConfig cfg, out int w, out int h)
        {
            if (!IsWall)
            {
                w = GameMath.Clamp(cfg.ScreenWidth, 320, 2560);
                h = GameMath.Clamp(cfg.ScreenHeight, 180, 1440);
                return;
            }
            ScreenLayout.PixelSize(Cols, Rows, cfg.ScreenPixelsPerBlock, out w, out h);
        }

        /// <summary>
        /// Page zoom for this display: the setting, or (0 = automatic) as much as the picture is bigger than the
        /// default (720 pixels high for a computer, 360 per block for walls), so pages look the same, only sharper.
        /// </summary>
        public double Zoom(ClientConfig cfg)
        {
            if (cfg.PageZoom > 0) return GameMath.Clamp(cfg.PageZoom, 25, 500) / 100.0;
            PixelSize(cfg, out int w, out int h);
            double auto = IsWall ? h / (Rows * 360.0) : h / 720.0;
            return GameMath.Clamp(auto, 0.5, 4.0);
        }

        /// <summary>
        /// Page pixel under a world point on the picture (false if it's outside). Works for every facing: "right" is
        /// the viewer's right when looking at the screen.
        /// </summary>
        public bool ToPixel(Vec3d hit, int pixW, int pixH, out int px, out int py)
        {
            Vec3i r = ScreenLayout.Right(Facing);
            double dx = hit.X - Center.X, dy = hit.Y - Center.Y, dz = hit.Z - Center.Z;
            double u = (dx * r.X + dz * r.Z) / Width + 0.5;
            double v = 0.5 - dy / Height;
            px = (int)Math.Floor(u * pixW);
            py = (int)Math.Floor(v * pixH);
            bool inside = u >= 0 && u < 1 && v >= 0 && v < 1;
            px = GameMath.Clamp(px, 0, pixW - 1);
            py = GameMath.Clamp(py, 0, pixH - 1);
            return inside;
        }
    }

    /// <summary>A connected group of same-facing screen panels in one plane.</summary>
    public sealed class ScreenGroup
    {
        public BlockFacing Facing;
        public readonly List<BlockPos> Members = new List<BlockPos>();
        /// <summary>Bottom-left panel as seen from the front: it holds the page.</summary>
        public BlockPos Origin;
        public int Cols, Rows;
        /// <summary>The panels fill a rectangle (and it isn't too big): only then is it one display.</summary>
        public bool IsRectangle;
        public bool TooBig;
        public bool Valid => IsRectangle && !TooBig;
    }

    public static class ScreenLayout
    {
        public const int MaxSide = 32;
        public const int MaxPanels = MaxSide * MaxSide;
        /// <summary>Largest picture a wall gets (bigger walls get fewer pixels per block).</summary>
        public const int MaxPixelW = 2560, MaxPixelH = 1440;
        /// <summary>The picture leaves this much dark border at the wall's outer edges (blocks).</summary>
        public const float Border = 1f / 16f;
        /// <summary>Where the picture sits relative to the block centre, along the way the panel faces (the panel is a
        /// 2/16 thick plate at the back of its block, front face 6/16 behind the centre).</summary>
        public const float Front = -6f / 16f + 0.004f;

        /// <summary>The viewer's right when looking at a screen that faces <paramref name="facing"/>.</summary>
        public static Vec3i Right(BlockFacing facing)
        {
            switch (facing.Code)
            {
                case "north": return new Vec3i(-1, 0, 0);
                case "south": return new Vec3i(1, 0, 0);
                case "east": return new Vec3i(0, 0, -1);
                default: return new Vec3i(0, 0, 1); // west
            }
        }

        /// <summary>How far right a block is (in the screen's plane).</summary>
        public static int Column(BlockPos p, BlockFacing facing)
        {
            Vec3i r = Right(facing);
            return p.X * r.X + p.Z * r.Z;
        }

        /// <summary>Depth along the facing: panels only join when they're in the same plane.</summary>
        public static int Depth(BlockPos p, BlockFacing facing) => p.X * facing.Normali.X + p.Z * facing.Normali.Z;

        public static void PixelSize(int cols, int rows, int perBlock, out int w, out int h)
        {
            double ppb = GameMath.Clamp(perBlock, 64, 1024);
            double pw = cols * ppb, ph = rows * ppb;
            double scale = Math.Min(1.0, Math.Min(MaxPixelW / pw, MaxPixelH / ph));
            w = Math.Max(64, (int)Math.Round(pw * scale));
            h = Math.Max(64, (int)Math.Round(ph * scale));
        }

        /// <summary>Is there a screen panel facing <paramref name="facing"/> at <paramref name="p"/>?</summary>
        public static bool IsPanel(IBlockAccessor ba, BlockPos p, BlockFacing facing)
        {
            return ba.GetBlock(p) is BlockScreen s && s.Facing == facing;
        }

        /// <summary>All panels joined to the one at <paramref name="start"/> (same facing, same plane, touching sideways or up/down).</summary>
        public static ScreenGroup Find(IBlockAccessor ba, BlockPos start, BlockFacing facing)
        {
            var g = new ScreenGroup { Facing = facing };
            Vec3i r = Right(facing);
            var seen = new HashSet<BlockPos> { start.Copy() };
            var todo = new Queue<BlockPos>();
            todo.Enqueue(start.Copy());
            var steps = new[] { new Vec3i(r.X, 0, r.Z), new Vec3i(-r.X, 0, -r.Z), new Vec3i(0, 1, 0), new Vec3i(0, -1, 0) };
            while (todo.Count > 0)
            {
                BlockPos p = todo.Dequeue();
                g.Members.Add(p);
                if (g.Members.Count > MaxPanels) { g.TooBig = true; break; }
                foreach (Vec3i s in steps)
                {
                    BlockPos n = p.AddCopy(s.X, s.Y, s.Z);
                    if (seen.Contains(n) || !IsPanel(ba, n, facing)) continue;
                    seen.Add(n);
                    todo.Enqueue(n);
                }
            }

            int minC = int.MaxValue, maxC = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
            foreach (BlockPos p in g.Members)
            {
                int c = Column(p, facing);
                minC = Math.Min(minC, c); maxC = Math.Max(maxC, c);
                minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
            }
            g.Cols = maxC - minC + 1;
            g.Rows = maxY - minY + 1;
            if (g.Cols > MaxSide || g.Rows > MaxSide) g.TooBig = true;
            g.IsRectangle = !g.TooBig && g.Members.Count == g.Cols * g.Rows;
            foreach (BlockPos p in g.Members)
            {
                if (Column(p, facing) == minC && p.Y == minY) { g.Origin = p; break; }
            }
            return g;
        }

        /// <summary>The display of a valid group whose origin holds <paramref name="owner"/>.</summary>
        public static DisplayInfo Display(ScreenGroup g, BlockEntityComputer owner)
        {
            BlockFacing f = g.Facing;
            Vec3i r = Right(f);
            BlockPos o = g.Origin;
            // Middle of the rectangle of block centres, then onto the panels' front face.
            double cx = o.X + 0.5 + r.X * (g.Cols - 1) / 2.0 + f.Normalf.X * Front;
            double cz = o.Z + 0.5 + r.Z * (g.Cols - 1) / 2.0 + f.Normalf.Z * Front;
            double cy = o.InternalY + 0.5 + (g.Rows - 1) / 2.0;
            return new DisplayInfo
            {
                Owner = owner, Origin = o.Copy(), Facing = f, Cols = g.Cols, Rows = g.Rows,
                Center = new Vec3d(cx, cy, cz),
                Width = g.Cols - 2 * Border, Height = g.Rows - 2 * Border,
                Members = new HashSet<BlockPos>(g.Members),
            };
        }
    }
}
