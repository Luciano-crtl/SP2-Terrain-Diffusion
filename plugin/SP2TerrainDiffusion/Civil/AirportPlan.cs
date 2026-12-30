using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What stands on an airfield, by kind and side: pavement with its paint, buildings, lights. Only numbers (no Unity calls), so it also runs outside
    // the game. In the airfield's own axes: z = along the runway's heading, x = to its right, metres from the runway's middle. The server levels the
    // ground up to `half` beside the runway and an apron of (along, out) beyond it (server/sp2td/civ/airfields.py, KINDS): everything stays on that.
    internal sealed class AirportPlan
    {
        public enum Surface { Dark, Light, Concrete, Dirt }

        public sealed class Slab
        {
            public RunwayMesh.Mark Area;
            public Surface Surface;
            public List<RunwayMesh.Mark> White = new List<RunwayMesh.Mark>(), Yellow = new List<RunwayMesh.Mark>();
        }

        public sealed class Item
        {
            public string Piece;        // name in GamePieces.All, or Terminal
            public float X, Z, Turn;    // degrees about the vertical, in the airfield's axes
            public bool Tilted;         // stands square on the runway's slope (what aircraft roll into); else upright, a little sunk
            public float SizeX, SizeZ;  // room it takes, in the airfield's axes
        }

        public enum Colour { White, Green, Red, Blue }

        public struct Lamp
        {
            public float X, Z;
            public Colour Colour;
        }

        public const string Terminal = "Terminal building";
        public const float TerminalLength = 60f, TerminalDepth = 20f;

        public readonly List<Slab> Slabs = new List<Slab>();
        public readonly List<Item> Items = new List<Item>();
        public readonly List<Lamp> Lamps = new List<Lamp>();
        public readonly List<RunwayMesh.Mark> Boards = new List<RunwayMesh.Mark>();   // white boards at the edges of a dirt runway
        public float BeaconX, BeaconZ, BeaconHeight;                                  // 0 high: none

        // Numbers painted at the two ends: read by who lands along the heading, and by who lands against it.
        public static void Numbers(float heading, out int along, out int against)
        {
            along = (int)Math.Round(heading / 10.0) % 36;
            if (along <= 0) along += 36;
            against = along > 18 ? along - 18 : along + 18;
        }

        // Depth (away from the runway) and width of the pieces used, as measured in the game; their front (doors) looks to -x.
        private static void Size(string piece, out float depth, out float wide)
        {
            switch (piece)
            {
                case "Small hangar": depth = 16f; wide = 16f; break;
                case "Museum hangar": depth = 31.5f; wide = 19f; break;
                case "Large hangar": depth = 43f; wide = 73.5f; break;
                case "Fire station": depth = 16f; wide = 37.5f; break;
                case "Fuel pumps": depth = 6f; wide = 13.5f; break;
                case "Fuel tank, round": depth = wide = 16.5f; break;
                case "Guard house": depth = 10f; wide = 14.5f; break;
                case "Tower, 33 m": depth = 13.5f; wide = 12f; break;
                case "Tower, 36 m": depth = 7f; wide = 8f; break;
                case Terminal: depth = TerminalDepth; wide = TerminalLength; break;
                default: depth = wide = 2f; break;
            }
        }

        // side: the apron's, 1 = right of the heading. free: as the server says, 1 = free approach over the end the heading points to, 2 = over the
        // other. seed: picks among equal layouts.
        public static AirportPlan Of(string kind, float length, float width, int side, int free, float heading, int seed)
        {
            AirportPlan p = new AirportPlan();
            bool paved = kind == "regional" || kind == "local";
            int flip = (seed & 1) == 0 ? 1 : -1;       // which way along the runway the layout runs
            float w = width / 2f, l = length / 2f;
            Func<float, float, float, float, RunwayMesh.Mark> area = (z0, z1, out0, out1) => new RunwayMesh.Mark(side * out0, side * out1, flip * z0, flip * z1);
            Action<string, float, float, bool> put = (piece, z, front, tilted) =>
            {
                float depth, wide;
                Size(piece, out depth, out wide);
                // the front looks at the runway; the terminal's long side is its x
                float turn = piece == Terminal ? 90f : side > 0 ? 0f : 180f;
                p.Items.Add(new Item { Piece = piece, X = side * (front + depth / 2f), Z = flip * z, Turn = turn, Tilted = tilted, SizeX = depth, SizeZ = wide });
            };

            Surface surface = kind == "regional" ? Surface.Dark : kind == "local" ? Surface.Light : Surface.Dirt;
            Slab runway = new Slab { Area = new RunwayMesh.Mark(-w, w, -l, l), Surface = surface };
            if (paved)
            {
                int along, against;
                Numbers(heading, out along, out against);
                runway.White = RunwayMesh.Marks(length, width, along, against);
            }
            p.Slabs.Add(runway);

            float apronIn, apronOut, apronHalf;
            List<float> links = new List<float>();
            float link;                                // width of the way from the runway to the apron
            switch (kind)
            {
                case "regional":
                    apronIn = 70f; apronOut = 200f; apronHalf = 148f; link = 20f;
                    links.Add(-90f);
                    links.Add(90f);
                    // Where an aircraft turns round at each end.
                    foreach (int end in new[] { -1, 1 })
                        p.Slabs.Add(new Slab { Area = new RunwayMesh.Mark(side * w, side * 38f, end * (l - 60f), end * l), Surface = surface });
                    put(Terminal, 0f, 152f, false);
                    put((seed & 2) == 0 ? "Tower, 33 m" : "Tower, 36 m", 46f, 156f, false);
                    put("Large hangar", 105f, 154f, true);
                    put("Fire station", -56f, 154f, true);
                    put("Small hangar", -88f, 154f, true);
                    put("Small hangar", -107f, 154f, true);
                    put("Fuel pumps", -132f, 140f, false);
                    put("Fuel tank, round", -132f, 178f, false);
                    put("Guard house", 46f, 182f, false);
                    break;
                case "local":
                    apronIn = 55f; apronOut = 129f; apronHalf = 78f; link = 15f;
                    links.Add(0f);
                    int hangars = 2 + (seed >> 1 & 1);
                    for (int k = 0; k < hangars; k++) put("Small hangar", -66f + k * 20f, 97f, true);
                    put("Guard house", 4f, 100f, false);
                    put("Fuel pumps", 28f, 84f, false);
                    put("Museum hangar", 60f, 96f, true);
                    break;
                case "mountain":
                    apronIn = 30f; apronOut = 69f; apronHalf = 28f; link = 12f;
                    links.Add(0f);
                    put("Small hangar", -17f, 50f, true);
                    put("Fuel pumps", 18f, 54f, true);
                    break;
                default:
                    apronIn = 35f; apronOut = 80f; apronHalf = 38f; link = 12f;
                    links.Add(0f);
                    put("Small hangar", -26f, 61f, true);
                    if ((seed & 2) != 0) put("Small hangar", -7f, 61f, true);
                    put("Fuel pumps", 22f, 64f, true);
                    break;
            }
            Slab apron = new Slab { Area = area(-apronHalf, apronHalf, apronIn, apronOut), Surface = paved ? Surface.Concrete : Surface.Dirt };
            p.Slabs.Add(apron);
            foreach (float z in links)
            {
                Slab s = new Slab { Area = area(z - link / 2f, z + link / 2f, w, apronIn), Surface = surface };
                if (paved)
                {
                    s.Yellow.Add(area(z - 0.15f, z + 0.15f, w + 1f, apronIn));
                    foreach (float o in new[] { 0f, 1f })   // hold short of the runway
                        foreach (int part in new[] { -1, 1 }) s.Yellow.Add(area(z + part * 0.15f, z + part * (link / 2f - 0.5f), w + 14f + o, w + 14.3f + o));
                }
                p.Slabs.Add(s);
            }
            if (paved)
            {
                float lane = apronIn + 14f, reach = links.Count > 1 ? links[1] : apronHalf - 20f;
                foreach (float z in links) apron.Yellow.Add(area(z - 0.15f, z + 0.15f, apronIn, lane));
                apron.Yellow.Add(area(-reach, reach, lane, lane + 0.3f));
                // Stands in front of the buildings.
                float stand = kind == "regional" ? 40f : 16f, deep = kind == "regional" ? 36f : 9f;
                int n = kind == "regional" ? 2 : 1;
                for (int k = -n; k <= n; k++)
                {
                    if (Math.Abs(k * stand) > reach) continue;
                    apron.Yellow.Add(area(k * stand - 0.15f, k * stand + 0.15f, lane + 0.3f, lane + deep));
                    apron.Yellow.Add(area(k * stand - 3f, k * stand - 0.15f, lane + deep - 0.3f, lane + deep));
                    apron.Yellow.Add(area(k * stand + 0.15f, k * stand + 3f, lane + deep - 0.3f, lane + deep));
                }
            }

            // Windsock between the runway and the apron, clear of the ways; PAPI on the other side of each runway end that is landed on.
            float sock = kind == "regional" ? 45f : kind == "local" ? 38f : kind == "mountain" ? 21f : 25f;
            p.Items.Add(new Item { Piece = "Windsock", X = side * sock, Z = flip * link * (links.Count > 1 ? 0f : 1.8f), SizeX = 2f, SizeZ = 2f });
            if (paved)
            {
                float aim = length >= 1200f ? 300f : 250f;
                foreach (int way in new[] { 1, -1 })     // landing along the heading, or against it
                {
                    if ((free & (way > 0 ? 2 : 1)) == 0) continue;
                    p.Items.Add(new Item { Piece = "Approach lights (PAPI)", X = -side * (w + 5f + 15.5f), Z = way * (aim - l), Turn = way > 0 ? 0f : 180f, SizeX = 31f, SizeZ = 5f });
                }
                int steps = (int)Math.Round(length / 60f);
                for (int k = 0; k <= steps; k++)
                {
                    float z = -l + length * k / steps;
                    p.Lamps.Add(new Lamp { X = -side * (w + 1.5f), Z = z, Colour = Colour.White });
                    bool way = Math.Abs(Math.Abs(z) - l) < 60.5f && kind == "regional";      // the turning places
                    foreach (float at in links) way |= Math.Abs(z - flip * at) < link / 2f + 1f;
                    if (!way) p.Lamps.Add(new Lamp { X = side * (w + 1.5f), Z = z, Colour = Colour.White });
                }
                foreach (int end in new[] { 1, -1 })     // the end at -z is landed on along the heading
                    for (int k = 0; k < 8; k++)
                        p.Lamps.Add(new Lamp { X = -w + width * (k + 0.5f) / 8f, Z = -end * (l + 2f), Colour = (free & (end > 0 ? 2 : 1)) != 0 ? Colour.Green : Colour.Red });
                foreach (float at in links)
                    foreach (int s in new[] { -1, 1 })
                        for (float o = w + 8f; o < apronIn; o += 15f) p.Lamps.Add(new Lamp { X = side * o, Z = flip * (at + s * (link / 2f + 1f)), Colour = Colour.Blue });
                for (float z = -apronHalf; z <= apronHalf + 0.1f; z += apronHalf / 5f)
                {
                    bool way = false;
                    foreach (float at in links) way |= Math.Abs(z - at) < link / 2f + 1f;
                    if (!way) p.Lamps.Add(new Lamp { X = side * (apronIn - 1.5f), Z = flip * z, Colour = Colour.Blue });
                }
                Item top = p.Items.Find(i => i.Piece.StartsWith("Tower", StringComparison.Ordinal)) ?? p.Items.Find(i => i.Piece == "Museum hangar");
                p.BeaconX = top.X;
                p.BeaconZ = top.Z;
                p.BeaconHeight = kind == "regional" ? 38f : 12f;
            }
            else
            {
                int steps = (int)Math.Round(length / 75f);
                for (int k = 0; k <= steps; k++)
                    foreach (int s in new[] { -1, 1 })
                    {
                        float z = -l + length * k / steps;
                        if (s == side && Math.Abs(z) < link / 2f + 1f) continue;
                        p.Boards.Add(new RunwayMesh.Mark(s * (w + 1.2f), s * (w + 1.35f), z - 0.6f, z + 0.6f));
                    }
                foreach (int end in new[] { -1, 1 })
                    foreach (int s in new[] { -1, 1 }) p.Boards.Add(new RunwayMesh.Mark(s * (w - 1.8f), s * (w - 0.2f), end * (l + 1.2f), end * (l + 1.35f)));
            }
            return p;
        }
    }
}
