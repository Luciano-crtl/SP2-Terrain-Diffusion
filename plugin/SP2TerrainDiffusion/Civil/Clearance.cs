using System;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Water;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // How tall a tree may stand near an airfield: the obstacle limitation surfaces of real ones, over the runway's plane. A flat strip around the
    // runway; from its ends an approach (and take-off) surface that rises and widens; from the strip's and the approaches' sides a steeper one, up to
    // 45 m over the runway. A tree's top stays a margin under them. Only numbers.
    internal static class Clearance
    {
        internal struct Rule
        {
            public float Inner;      // m: width of the strip, and of the approach where it starts
            public float Before;     // m from the runway's end to there
            public float Widens;     // to each side, m per m
            public float Slope;      // m out per m up
            public float Length;     // m
            public float Side;       // m aside per m up, beside the strip and the approaches
            public float Margin;     // m between a tree's top and the surface
        }

        private const float SideTop = 45f;       // m over the runway: the side surfaces end there
        private const float Fade = 400f;         // m: past the approach's end, trees of any height come back over this much
        public const float Free = 1e6f;

        // Regional: FAR Part 77, runway with a non-precision approach. The others: ICAO Annex 14, visual approach, code number 2 (800 m and longer) and 1.
        public static Rule Of(string kind)
        {
            switch (kind)
            {
                case "regional": return new Rule { Inner = 152f, Before = 60f, Widens = 0.15f, Slope = 34f, Length = 3048f, Side = 7f, Margin = 6f };
                case "local": return new Rule { Inner = 80f, Before = 60f, Widens = 0.1f, Slope = 25f, Length = 2500f, Side = 5f, Margin = 4.5f };
                default: return new Rule { Inner = 60f, Before = 30f, Widens = 0.1f, Slope = 20f, Length = 1600f, Side = 5f, Margin = 3f };
            }
        }

        // How far from the runway's middle trees are held low.
        public static float Reach(Airfields.Field f)
        {
            Rule r = Of(f.Kind);
            float half = 0.5f * f.Length + r.Before;
            return Mathf.Max(half + (f.Free != 0 ? r.Length + Fade : 0f), half + SideTop * 1.4f * r.Side + r.Inner);
        }

        // The surface at a place, m over the sea, before the margin; Free where there is none.
        public static float Surface(Airfields.Field f, float x, float z)
        {
            Rule r = Of(f.Kind);
            float dx = x - f.X, dz = z - f.Z, u = dx * f.Along.x + dz * f.Along.y, v = Mathf.Abs(dx * f.Along.y - dz * f.Along.x);
            float half = 0.5f * f.Length, out_ = Mathf.Abs(u) - half - r.Before, lift, over = 0f;
            bool open = (f.Free & (u > 0f ? 1 : 2)) != 0;
            float plane = f.Height + f.Grade * Mathf.Clamp(u, -half, half), side;
            if (out_ > 0f && !open)
            {
                // nobody comes or goes over this end: only a side surface around it
                side = Mathf.Max(0f, v - 0.5f * r.Inner);
                lift = side = Mathf.Sqrt(out_ * out_ + side * side) / r.Side;
            }
            else
            {
                float d = Mathf.Max(0f, out_);
                side = Mathf.Max(0f, v - 0.5f * r.Inner - r.Widens * d) / r.Side;
                lift = d / r.Slope + side;
                over = Biomes.Smooth(r.Length, r.Length + Fade, d);
            }
            if (side > 0f) over = Mathf.Max(over, Biomes.Smooth(SideTop, SideTop * 1.4f, lift));
            return over >= 1f ? Free : plane + lift + 80f * over;
        }

        // How tall a plant at (x, z), on ground at `ground`, may be for these airfields. The level ground itself stays open, and what stands near it low.
        public static float Room(Airfields.Field[] fields, float x, float z, float ground)
        {
            float room = Free;
            if (fields == null) return room;
            foreach (Airfields.Field f in fields)
            {
                float dx = x - f.X, dz = z - f.Z;
                if (dx * dx + dz * dz > f.Clear * f.Clear) continue;
                float top = Surface(f, x, z);
                if (top < Free) room = Mathf.Min(room, top - ground - Of(f.Kind).Margin);
                room = Mathf.Min(room, 0.6f * f.Beside(x, z));
            }
            return room;
        }

        // The height a tree counts with: its own and up to as much again, by patches and by chance, so that a wood ends in low and lonely trees along no line.
        public static float Counts(float height, float x, float z, float luck)
        {
            float patch = 0.6f * RiverCurrent.Noise(x / 95.0, z / 95.0, 141) + 0.4f * RiverCurrent.Noise(x / 31.0, z / 31.0, 142);
            return height * (1f + 0.75f * Biomes.Smooth(0.25f, 0.75f, patch) + 0.6f * luck * luck);
        }

        // How much of a wood is left here for its floor and its shade on the grass: 0 in the open .. 1.
        public static float Wood(float room, float x, float z)
        {
            if (room > 60f) return 1f;
            return Biomes.Smooth(5f, 24f, room + 12f * (RiverCurrent.Noise(x / 60.0, z / 60.0, 143) - 0.5f));
        }
    }
}
