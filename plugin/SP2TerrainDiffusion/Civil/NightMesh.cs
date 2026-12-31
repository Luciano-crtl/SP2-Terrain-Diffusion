using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What a square of buildings looks like after dark: lit windows over the dark ones of its walls, and the lamps' light on the fronts of the streets.
    // Only numbers; Houses shows it at night.
    internal sealed partial class HouseMesh
    {
        public sealed class Night
        {
            public readonly List<float> Vertices = new List<float>(), Uvs = new List<float>();     // 3 and 2 a corner: first come, whichever they are of
            public readonly List<int> Panes = new List<int>(), Wash = new List<int>(), Ground = new List<int>();       // triangles of the windows, of the light on walls and on the ground
            public readonly List<Habit> Habits = new List<Habit>();                                // of each window in Panes (6 corners of triangles): when it goes dark
            public readonly List<float> Lamps = new List<float>(), Reds = new List<float>();       // 3 each: the lanterns of squares and parks; warnings to aircraft
        }

        public enum Habit : byte { Always, Home, Work }

        // Which windows are lit first and longest is drawn anew each night: one is lit while the part of windows with light (StreetLights.Awake) is over this.
        public const float Evening = 0.7f;        // the part of all that may be lit that is so in the evening
        public static float Turn(Habit habit, int place, int night)
        {
            if (habit == Habit.Always) return -1f;
            float r = Water.RiverCurrent.Hash(place, night, 500);
            return habit == Habit.Home ? r / Evening : r < 0.2f ? 0.4f * r : 0.35f + 0.8f * r;     // most shops and offices are dark before the homes are, some never
        }

        public Night AtNight = new Night();       // whoever shows the mesh keeps it

        // The pictures of lit windows, Across x Down of them (StreetLights.Pane draws them).
        public const int PanesAcross = 4, PanesDown = 2;
        public enum Pane { Plain, Curtains, Blinds, Office, Dim, Screen, Shop, Shelves }

        // Where the pictures of the game's walls have their windows: u0, v0, u1, v1 of each, from below.
        private static readonly float[][][] Glazed = Openings();

        private static float[][][] Openings()
        {
            float[][][] all = new float[Parts][][];
            all[(int)Part.ChalkFront] = all[(int)Part.OchreFront] = new[] { new[] { 0.085f, 0.435f, 0.145f, 0.69f }, new[] { 0.51f, 0.435f, 0.565f, 0.69f }, new[] { 0.895f, 0.435f, 0.95f, 0.69f } };
            all[(int)Part.Chalk] = all[(int)Part.Ochre] = new[] { new[] { 0.097f, 0.075f, 0.155f, 0.63f }, new[] { 0.345f, 0.075f, 0.402f, 0.63f }, new[] { 0.597f, 0.075f, 0.653f, 0.63f }, new[] { 0.845f, 0.075f, 0.902f, 0.63f } };
            all[(int)Part.StoneFront] = all[(int)Part.ClayFront] = new[] { new[] { 0.04f, 0.455f, 0.1f, 0.665f }, new[] { 0.235f, 0.455f, 0.295f, 0.665f }, new[] { 0.668f, 0.455f, 0.727f, 0.665f } };
            all[(int)Part.Stone] = all[(int)Part.Clay] = new[] { new[] { 0.08f, 0.185f, 0.168f, 0.58f }, new[] { 0.455f, 0.185f, 0.543f, 0.58f }, new[] { 0.832f, 0.185f, 0.92f, 0.58f } };
            all[(int)Part.Flats] = new[] { new[] { 0.395f, 0.055f, 0.605f, 0.402f }, new[] { 0.395f, 0.57f, 0.605f, 0.914f } };
            all[(int)Part.Arches] = new[] { new[] { 0.141f, 0.102f, 0.27f, 0.35f }, new[] { 0.434f, 0.102f, 0.566f, 0.35f }, new[] { 0.73f, 0.102f, 0.859f, 0.35f }, new[] { 0.141f, 0.57f, 0.27f, 0.77f }, new[] { 0.434f, 0.57f, 0.566f, 0.77f }, new[] { 0.73f, 0.57f, 0.859f, 0.77f } };
            all[(int)Part.Offices] = new[] { new[] { 0.297f, 0.305f, 0.695f, 0.703f } };
            all[(int)Part.Stucco] = new[] { new[] { 0.345f, 0.25f, 0.655f, 0.765f } };
            all[(int)Part.Villa] = new[] { new[] { 0.125f, 0.065f, 0.248f, 0.31f }, new[] { 0.437f, 0.065f, 0.562f, 0.31f }, new[] { 0.752f, 0.065f, 0.875f, 0.31f }, new[] { 0.21f, 0.59f, 0.348f, 0.755f }, new[] { 0.655f, 0.59f, 0.798f, 0.755f } };
            all[(int)Part.Brick] = new[] { new[] { 0.125f, 0.065f, 0.248f, 0.31f }, new[] { 0.437f, 0.065f, 0.562f, 0.31f }, new[] { 0.752f, 0.065f, 0.875f, 0.31f }, new[] { 0.2f, 0.59f, 0.328f, 0.808f }, new[] { 0.658f, 0.59f, 0.788f, 0.808f } };
            List<float[]> glass = new List<float[]>();
            foreach (float[] row in new[] { new[] { 0.015f, 0.415f }, new[] { 0.48f, 0.695f }, new[] { 0.757f, 0.98f } })
                foreach (float u in new[] { 0.02f, 0.25f, 0.525f, 0.755f }) glass.Add(new[] { u, row[0], u + 0.224f, row[1] });
            all[(int)Part.Glass] = glass.ToArray();
            all[(int)Part.ShopFlats] = new[] { new[] { 0.352f, 0.015f, 0.648f, 0.615f } };
            all[(int)Part.ShopDoor] = new[] { new[] { 0.422f, 0.335f, 0.472f, 0.445f }, new[] { 0.528f, 0.335f, 0.578f, 0.445f } };
            all[(int)Part.ShopOffices] = new[] { new[] { 0.09f, 0.005f, 0.92f, 0.645f }, new[] { 0.28f, 0.815f, 0.71f, 0.945f } };
            all[(int)Part.ShopVilla] = all[(int)Part.ShopBrick] = new[] { new[] { 0.447f, 0.415f, 0.56f, 0.785f }, new[] { 0.757f, 0.415f, 0.87f, 0.785f } };
            all[(int)Part.Lobby] = new[] { new[] { 0.02f, 0.02f, 0.475f, 0.45f }, new[] { 0.525f, 0.02f, 0.69f, 0.45f } };
            return all;
        }

        private int own, seen;       // the building's own number, and how many windows it has had
        private float lively;        // the part of its windows that have light on some nights
        private float street;        // m: so far up lamps light the front

        private void Dusk(Villages.House h)
        {
            own = (int)(h.Luck * 1e6f);
            seen = 0;
            street = 9.5f;
            lively = h.Kind == Villages.What.Block ? 0.72f : h.Kind == Villages.What.House ? 0.7f : h.Kind == Villages.What.Hall ? 0.55f : 0.2f;
            if (h.Kind == Villages.What.House && Chance(-1) < 0.16f) lively *= 0.12f;     // nobody is home
        }

        private float Chance(int k) => Water.RiverCurrent.Hash(own, k, 480);

        // The windows of a piece of wall just made: c holds its corners.
        private void Panes(Part p, float u0, float v0, float u1, float v1)
        {
            float[][] all = Glazed[(int)p];
            if (all == null || !(u1 > u0) || !(v1 > v0)) return;
            bool shop = p >= Part.ShopFlats && p <= Part.Lobby;
            for (int i = (int)Math.Floor(u0); i < u1; i++)
            for (int j = (int)Math.Floor(v0); j < v1; j++)
                foreach (float[] r in all)
                {
                    float a = i + r[0], b = i + r[2], e = j + r[1], f = j + r[3];
                    if (a < u0 - 0.004f || b > u1 + 0.004f || e < v0 - 0.004f || f > v1 + 0.004f) continue;
                    Lit((a - u0) / (u1 - u0), (e - v0) / (v1 - v0), (b - u0) / (u1 - u0), (f - v0) / (v1 - v0), shop, p == Part.Glass || p == Part.Lobby || p == Part.Offices);
                }
        }

        // A window with light, or not: a part (0..1) of the face in c.
        private void Lit(float s0, float t0, float s1, float t1, bool shop, bool office)
        {
            int k = 3 * seen++;
            if (Chance(k) >= (shop ? 0.85f : lively)) return;
            float which = Chance(k + 1);
            Pane pane = shop && !office ? which < 0.5f ? Pane.Shop : Pane.Shelves
                : office ? which < 0.6f ? Pane.Office : which < 0.8f ? Pane.Plain : Pane.Blinds
                : which < 0.3f ? Pane.Plain : which < 0.62f ? Pane.Curtains : which < 0.75f ? Pane.Blinds : which < 0.92f ? Pane.Dim : which < 0.97f ? Pane.Screen : Pane.Office;
            float column = (int)pane % PanesAcross, row = (int)pane / PanesAcross;
            const float rim = 0.012f;
            float u0 = (column + rim) / PanesAcross, u1 = (column + 1f - rim) / PanesAcross, v0 = (row + rim) / PanesDown, v1 = (row + 1f - rim) / PanesDown;
            if (Chance(k + 2) < 0.5f)
            {
                float t = u0;
                u0 = u1;
                u1 = t;
            }
            if (Quad(AtNight.Panes, s0, t0, s1, t1, 0.05f, u0, v0, u1, v1)) AtNight.Habits.Add(shop || office ? Habit.Work : Habit.Home);
        }

        // A lantern in a park or on a square, and its light on the ground, `radius` m around it (0: none).
        private void Lantern(float a, float b, float high, float radius)
        {
            if (far) return;
            float y = On(a, b);
            Post(a, b, y - 0.3f, y + high, 0.1f, Tint.Dark);
            Chest(new Box(a, b, 0.17f, 0.17f), y + high, y + high + 0.32f, Tint.Cream);
            Chest(new Box(a, b, 0.24f, 0.24f), y + high + 0.32f, y + high + 0.38f, Tint.Dark);
            for (int side = 0; side < 4; side++)          // its glass, lit
            {
                At(new Box(a, b, 0.17f, 0.17f), side, 0f, 0f, out float ea, out float eb, out float ta, out float tb, out float na, out float nb);
                P(ea, y + high, eb, 0);
                P(ea + 0.34f * ta, y + high, eb + 0.34f * tb, 1);
                P(ea + 0.34f * ta, y + high + 0.32f, eb + 0.34f * tb, 2);
                P(ea, y + high + 0.32f, eb, 3);
                if (Quad(AtNight.Panes, 0.05f, 0.05f, 0.95f, 0.95f, 0.01f, 0.03f, 0.35f, 0.09f, 0.45f)) AtNight.Habits.Add(Habit.Always);
            }
            P(a, y + high + 0.16f, b, 0);
            for (int k = 0; k < 3; k++) AtNight.Lamps.Add(c[k]);
            if (radius > 0f) Sheet(new Box(a, b, radius, radius), 2.5f, Fine(false) + 0.08f, Part.Slabs, 1f, true);
        }

        // Light on a building's front from the lamps of its street, `high` m of it above the floor.
        private void Wash(Villages.Place p, float foot, float high)
        {
            if (far || p.Farm || house.Setback > 14f || house.Kind != Villages.What.Block && house.Kind != Villages.What.House && house.Kind != Villages.What.Hall) return;
            Box box = new Box(0f, 0f, 0.5f * house.Width, 0.5f * house.Depth);
            float w = house.Width, y0 = Math.Max(foot, -2f), y1 = Math.Min(high, street), middle = Math.Min(2.6f, 0.4f * y1), reach = Math.Max(y1, 6f) - middle;
            int n = Math.Max(1, (int)Math.Round(w / 13f));
            bool bright = p.City && house.Setback < 9f;
            for (int k = 0; k < n; k++)
            {
                At(box, 0, w * k / n, 0f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                float wide = w / n, from = bright ? 0f : 0.5f;
                P(a, y0, b, 0);
                P(a + ta * wide, y0, b + tb * wide, 1);
                P(a + ta * wide, y1, b + tb * wide, 2);
                P(a, y1, b, 3);
                Quad(AtNight.Wash, 0f, 0f, 1f, 1f, 0.03f, from + 0.005f, 0.5f + 0.5f * (y0 - middle) / reach, from + 0.495f, 0.5f + 0.5f * (y1 - middle) / reach);
            }
        }

        private bool Quad(List<int> to, float s0, float t0, float s1, float t1, float proud, float u0, float v0, float u1, float v1)
        {
            float ex = c[3] - c[0], ey = c[4] - c[1], ez = c[5] - c[2], fx = c[9] - c[0], fy = c[10] - c[1], fz = c[11] - c[2];
            float nx = fy * ez - fz * ey, ny = fz * ex - fx * ez, nz = fx * ey - fy * ex, l = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (!(l > 1e-6f)) return false;
            l = proud / l;
            int n = AtNight.Vertices.Count / 3;
            for (int k = 0; k < 4; k++)
            {
                float s = k == 0 || k == 3 ? s0 : s1, t = k < 2 ? t0 : t1;
                AtNight.Vertices.Add(c[0] + s * ex + t * fx + l * nx);
                AtNight.Vertices.Add(c[1] + s * ey + t * fy + l * ny);
                AtNight.Vertices.Add(c[2] + s * ez + t * fz + l * nz);
                AtNight.Uvs.Add(k == 0 || k == 3 ? u0 : u1);
                AtNight.Uvs.Add(k < 2 ? v0 : v1);
            }
            for (int k = 0; k < 6; k++) to.Add(n + Order[k]);
            return true;
        }
    }
}
