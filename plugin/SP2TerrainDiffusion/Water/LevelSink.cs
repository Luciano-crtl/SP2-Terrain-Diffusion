using System;
using SP2TerrainDiffusion.Ground;

namespace SP2TerrainDiffusion.Water
{
    // The server keeps the water's level under dry ground up to 1.2 km from the water, some decimetres to 2 m below the surface. That is too little: waves, the far
    // ground drawn with fewer triangles and the coarser far tiles all go lower, and the water shows on fields and mountainsides. So the level goes down with
    // the distance from the water before it is given to Crest. Only numbers, for a worker.
    internal static class LevelSink
    {
        public const float First = 0.5f, Most = 60f;     // m

        // levels: n x n floats as bytes; ground: the same samples, from byte `skip` on. step: m between samples; slope: m the level falls per m.
        // The samples of every square with water in it stay as they are, so no shore moves.
        public static void Apply(byte[] levels, byte[] ground, int skip, int n, float step, float slope)
        {
            if (slope <= 0f) return;
            int all = n * n;
            float[] level = Buffers.Rent<float>(all), h = Buffers.Rent<float>(all), far = Buffers.Rent<float>(all);
            Buffer.BlockCopy(levels, 0, level, 0, all * 4);
            Buffer.BlockCopy(ground, skip, h, 0, all * 4);
            const float none = 1e6f, slant = 1.41421356f;
            bool any = false;
            for (int k = 0; k < all; k++)
            {
                bool wet = level[k] > h[k];
                far[k] = wet ? 0f : none;
                any |= wet;
            }
            if (any)
            {
                for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    int k = r * n + c;
                    float d = far[k];
                    if (c > 0) d = Math.Min(d, far[k - 1] + 1f);
                    if (r > 0)
                    {
                        d = Math.Min(d, far[k - n] + 1f);
                        if (c > 0) d = Math.Min(d, far[k - n - 1] + slant);
                        if (c < n - 1) d = Math.Min(d, far[k - n + 1] + slant);
                    }
                    far[k] = d;
                }
                for (int r = n - 1; r >= 0; r--)
                for (int c = n - 1; c >= 0; c--)
                {
                    int k = r * n + c;
                    float d = far[k];
                    if (c < n - 1) d = Math.Min(d, far[k + 1] + 1f);
                    if (r < n - 1)
                    {
                        d = Math.Min(d, far[k + n] + 1f);
                        if (c < n - 1) d = Math.Min(d, far[k + n + 1] + slant);
                        if (c > 0) d = Math.Min(d, far[k + n - 1] + slant);
                    }
                    far[k] = d;
                }
            }
            for (int k = 0; k < all; k++)
                if (far[k] > 1.5f) level[k] -= Math.Min(First + (far[k] - 2f) * step * slope, Most);
            Buffer.BlockCopy(level, 0, levels, 0, all * 4);
            Buffers.Return(level);
            Buffers.Return(h);
            Buffers.Return(far);
        }
    }
}
