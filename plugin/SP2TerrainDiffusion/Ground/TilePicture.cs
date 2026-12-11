using System;
using System.Collections.Generic;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    internal enum TileState
    {
        Shown,      // in place
        Leaving,    // in place until what replaces it is ready
        Building,   // its data is here: being computed or put in place
        Missing,    // waits for the generator
    }

    internal struct TileInfo
    {
        public int Level;
        public float X, Z, Size;   // south-west corner and edge (m)
        public TileState State;
    }

    // A piece of ground asked of the generator.
    internal struct PieceInfo
    {
        public float X, Z, Size;
    }

    // The flight panel's picture of the tiles around the camera, north up. Only numbers: it runs on a worker thread.
    internal static class TilePicture
    {
        // One colour per level, from the finest (yellow) to the coarsest (violet). The panel writes the names of the levels in them.
        public static readonly Color32[] Levels =
        {
            new Color32(253, 231, 80, 255), new Color32(181, 222, 60, 255), new Color32(109, 205, 89, 255), new Color32(38, 173, 129, 255),
            new Color32(40, 158, 190, 255), new Color32(82, 132, 214, 255), new Color32(124, 112, 208, 255), new Color32(158, 108, 186, 255),
        };

        public static readonly Color32 Asked = new Color32(255, 150, 50, 255);
        private static readonly Color32 Nothing = new Color32(16, 19, 24, 255);
        private static readonly Color32 White = new Color32(255, 255, 255, 255);

        public static string Hex(Color32 c) => "#" + c.r.ToString("X2") + c.g.ToString("X2") + c.b.ToString("X2");

        // width x height pixels, row 0 = south; metres: how wide the picture is. forward: where the aircraft points (x, z).
        public static Color32[] Paint(List<TileInfo> tiles, List<PieceInfo> asked, Vector2 centre, Vector2 forward, float metres, int width, int height)
        {
            Canvas c = new Canvas { P = Buffers.Rent<Color32>(width * height), W = width, H = height };
            for (int k = 0; k < c.P.Length; k++) c.P[k] = Nothing;
            float px = metres / width;
            float x0 = centre.x - metres / 2f, z0 = centre.y - height * px / 2f;

            tiles.Sort((a, b) => b.Level.CompareTo(a.Level));   // finer ones over the coarser ones they replace
            foreach (TileInfo t in tiles)
            {
                if (t.State == TileState.Building || t.State == TileState.Missing) continue;
                Color32 colour = Levels[t.Level - DetailDistances.Finest];
                c.Box((t.X - x0) / px, (t.Z - z0) / px, t.Size / px, Scale(colour, 0.72f), Scale(colour, 0.42f), 1, false);
            }
            foreach (TileInfo t in tiles)
            {
                if (t.State != TileState.Building && t.State != TileState.Missing) continue;
                Color32 colour = Levels[t.Level - DetailDistances.Finest];
                bool missing = t.State == TileState.Missing;
                c.Box((t.X - x0) / px, (t.Z - z0) / px, t.Size / px, Scale(colour, missing ? 0.45f : 0.8f), missing ? Scale(colour, 0.6f) : White, 1, true);
            }
            foreach (PieceInfo p in asked)
                c.Box((p.X - x0) / px, (p.Z - z0) / px, p.Size / px, null, Asked, 2, false);

            c.Arrow(width / 2f, height / 2f, forward.sqrMagnitude > 1e-6f ? forward.normalized : new Vector2(0f, 1f), 11f);
            return c.P;
        }

        private static Color32 Scale(Color32 c, float k) => new Color32((byte)(c.r * k), (byte)(c.g * k), (byte)(c.b * k), 255);

        private sealed class Canvas
        {
            public Color32[] P;
            public int W, H;

            // A square with a border; hatched: only every few diagonal lines are filled, what is below shows between them.
            public void Box(float x, float z, float size, Color32? fill, Color32 border, int thick, bool hatched)
            {
                int a0 = Mathf.RoundToInt(x), a1 = Mathf.RoundToInt(x + size) - 1, b0 = Mathf.RoundToInt(z), b1 = Mathf.RoundToInt(z + size) - 1;
                if (a1 < a0) a1 = a0;
                if (b1 < b0) b1 = b0;
                bool edge = a1 - a0 >= 3 * thick;   // smaller ones would be all border
                for (int b = Math.Max(b0, 0); b <= Math.Min(b1, H - 1); b++)
                for (int a = Math.Max(a0, 0); a <= Math.Min(a1, W - 1); a++)
                {
                    bool onEdge = edge && (a - a0 < thick || a1 - a < thick || b - b0 < thick || b1 - b < thick);
                    if (onEdge) P[b * W + a] = border;
                    else if (fill.HasValue && (!hatched || (a + b) % 6 < 2)) P[b * W + a] = fill.Value;
                    else if (!fill.HasValue && !edge) P[b * W + a] = border;
                }
            }

            public void Arrow(float x, float y, Vector2 d, float r)
            {
                Vector2 side = new Vector2(-d.y, d.x);
                for (int b = Math.Max(0, (int)(y - r - 2)); b <= Math.Min(H - 1, (int)(y + r + 2)); b++)
                for (int a = Math.Max(0, (int)(x - r - 2)); a <= Math.Min(W - 1, (int)(x + r + 2)); a++)
                {
                    Vector2 p = new Vector2(a - x, b - y);
                    float along = Vector2.Dot(p, d) / r, across = Mathf.Abs(Vector2.Dot(p, side)) / r;   // along: -1 tail, 1 tip
                    float half = (1f - along) * 0.32f;
                    if (along < -0.85f || along > 1f || across > half + 0.14f) continue;
                    P[b * W + a] = across <= half - 0.04f && along > -0.7f ? White : new Color32(0, 0, 0, 255);
                }
            }
        }
    }
}
