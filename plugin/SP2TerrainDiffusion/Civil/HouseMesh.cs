using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // The buildings of one square (Villages.Square) as one mesh: walls out of the game's facades, roofs by the climate, doors, steps, a base down to the
    // ground. What stands on is the ground in memory, not the plan: the floor goes just over the highest ground under the building, and a building that
    // would need too high a base, or stand in water, is left out. Only numbers, so workers build it and it runs outside the game.
    //
    // Near, each part has its material (Houses.Materials); far, one mesh of plain walls and roofs with a colour at each vertex.
    internal sealed partial class HouseMesh
    {
        // By material. "Front" is the storey with the door.
        public enum Part
        {
            ChalkFront, Chalk, OchreFront, Ochre, StoneFront, Stone, ClayFront, Clay, Stucco, BoardsRed, BoardsWhite, BoardsYellow, BoardsBlue, Planks, SheetWhite, SheetGrey, SheetBlue,
            Flats, Arches, Offices, Villa, Brick, Glass, ShopFlats, ShopDoor, ShopOffices, ShopVilla, ShopBrick, Lobby,
            Tiles, Shingles, RoofRed, RoofGrey, RoofGreen, Gravel, Rim, Base, Gate, Beam,
            Earth, Slabs, Lawn, LawnDark, Leaves, Beds, Straw, Bark, Panels, Paint,      // of YardMesh.cs and SiteMesh.cs; Paint: small things in flat colours (Tint)
        }

        public const int Parts = (int)Part.Paint + 1;

        // sRGB colour of each part seen from far away: the mean of its picture times its tint.
        public static readonly float[] Colours =
        {
            0.80f, 0.78f, 0.74f, 0.80f, 0.79f, 0.76f, 0.78f, 0.66f, 0.46f, 0.80f, 0.68f, 0.48f, 0.48f, 0.44f, 0.42f, 0.48f, 0.45f, 0.43f, 0.66f, 0.45f, 0.36f, 0.66f, 0.46f, 0.38f,
            0.62f, 0.64f, 0.68f, 0.48f, 0.17f, 0.13f, 0.74f, 0.74f, 0.71f, 0.66f, 0.54f, 0.28f, 0.34f, 0.42f, 0.50f, 0.38f, 0.31f, 0.25f, 0.80f, 0.80f, 0.78f, 0.46f, 0.48f, 0.50f, 0.30f, 0.42f, 0.56f,
            0.70f, 0.66f, 0.60f, 0.62f, 0.54f, 0.62f, 0.62f, 0.60f, 0.58f, 0.50f, 0.43f, 0.42f, 0.44f, 0.36f, 0.35f, 0.38f, 0.46f, 0.52f, 0.62f, 0.62f, 0.60f, 0.62f, 0.56f, 0.50f, 0.44f, 0.48f, 0.52f,
            0.48f, 0.42f, 0.42f, 0.46f, 0.40f, 0.40f, 0.36f, 0.44f, 0.50f,
            0.60f, 0.30f, 0.18f, 0.30f, 0.31f, 0.33f, 0.50f, 0.20f, 0.17f, 0.42f, 0.43f, 0.45f, 0.24f, 0.34f, 0.28f, 0.40f, 0.36f, 0.32f, 0.66f, 0.60f, 0.55f, 0.47f, 0.43f, 0.41f, 0.56f, 0.55f, 0.53f, 0.34f, 0.28f, 0.24f,
            0.47f, 0.40f, 0.31f, 0.62f, 0.61f, 0.58f, 0.33f, 0.43f, 0.19f, 0.27f, 0.37f, 0.16f, 0.20f, 0.29f, 0.12f, 0.36f, 0.33f, 0.20f, 0.74f, 0.62f, 0.34f, 0.35f, 0.27f, 0.20f, 0.13f, 0.18f, 0.30f, 0.80f, 0.80f, 0.80f,
        };

        public struct Stood
        {
            public int House;            // in the square
            public float Floor, Low, High, Eaves;    // m: the lowest and highest ground under it, where its walls end
            public string Out;           // why it was left out, or null
        }

        // One vertex after the other, around the square's middle: place 3, normal 3, then near tangent 4, uv 2, the building's own numbers 2 (they pick the
        // hue of its walls and its lit windows), far uv 2 into a picture with one dot per part, in the order of Colours, then of TintColours. Every face has its own vertices.
        public const int NearWidth = 14, FarWidth = 8;
        public readonly List<float> Data = new List<float>();
        public int Width => far ? FarWidth : NearWidth;
        public readonly List<int>[] Triangles = new List<int>[Parts];     // far: all in the first
        public readonly List<int> Indices = new List<int>();              // the same, part after part
        // What lies on the ground: apart, because it has to rise with the distance.
        public readonly List<float> FlatData = new List<float>();
        public readonly List<int>[] FlatTriangles = new List<int>[Parts];
        public readonly List<int> FlatIndices = new List<int>();
        private bool lying;
        public readonly float[] Low = new float[3], High = new float[3];  // the box around it all
        public readonly List<float> SolidVertices = new List<float>();    // what aircraft meet
        public readonly List<int> SolidTriangles = new List<int>();
        public readonly List<Stood> Stands = new List<Stood>();
        public int Count;                // buildings standing

        private const float Storey = 2.95f, Sunk = 0.5f, Over = 0.2f;    // m: a floor's height, the base under the lowest ground, the floor over the highest
        private bool far;
        private Villages.House house;
        private float ox, oz, oy, sin, cos, seedA, seedB, floorAt;
        private uint dice;
        private Func<double, double, float> highest, lowest;
        private Villages.House[] around;

        private HouseMesh()
        {
            for (int k = 0; k < Parts; k++)
            {
                Triangles[k] = new List<int>();
                FlatTriangles[k] = new List<int>();
            }
        }

        private static readonly ConcurrentBag<HouseMesh> spare = new ConcurrentBag<HouseMesh>();

        // Its lists serve another square: once, when nobody reads them any more.
        public void Recycle()
        {
            Data.Clear();
            Indices.Clear();
            foreach (List<int> l in Triangles) l.Clear();
            FlatData.Clear();
            FlatIndices.Clear();
            foreach (List<int> l in FlatTriangles) l.Clear();
            lying = false;
            SolidVertices.Clear();
            SolidTriangles.Clear();
            Stands.Clear();
            Vents.Clear();
            AtNight = new Night();
            Count = 0;
            highest = lowest = water = null;
            around = null;
            if (spare.Count < 6) spare.Add(this);
        }


        public const string Afar = "far";       // Stood.Out: not looked at yet

        // `lowest` and `highest`: the ground in memory (NaN: none), `water`: its level where there is some, else negative infinity. Null while ground is missing.
        // `plan`: no ground is there yet, only what goes by the plan is wanted (a dam seen from far away).
        public static HouseMesh Build(Villages.Square square, bool far, Func<double, double, float> lowest, Func<double, double, float> highest, Func<double, double, float> water, bool plan = false)
        {
            if (!spare.TryTake(out HouseMesh m)) m = new HouseMesh();
            m.far = far;
            m.highest = highest;
            m.lowest = lowest;
            m.water = water;
            m.around = square.Beside ?? square.Houses;
            for (int k = 0; k < square.Houses.Length; k++)
            {
                Villages.House h = square.Houses[k];
                if (plan && h.Kind != Villages.What.Dam)
                {
                    m.Stands.Add(new Stood { House = k, Out = Afar });
                    continue;
                }
                if (m.Outside(h, square, k)) continue;
                if (square.Places[k].Function == "port" && (h.Kind >= Villages.What.Thing || h.Kind == Villages.What.Stacks))       // on the quay, wherever the ground is
                {
                    if (h.Kind == Villages.What.Stacks)
                    {
                        m.Set(h, square, h.Floor + Over);
                        m.Stacks(-Over - 0.1f);
                    }
                    m.Stands.Add(new Stood { House = k, Floor = h.Floor, Low = h.Floor, High = h.Floor, Eaves = h.Floor });
                    continue;
                }
                float low = float.MaxValue, high = float.MinValue;
                bool wet = false;
                int looked = 0, under = 0;
                int na = 1 + (int)Math.Ceiling(h.Width / 5f), nb = 1 + (int)Math.Ceiling(h.Depth / 5f);
                for (int i = 0; i <= na; i++)
                for (int j = 0; j <= nb; j++)
                {
                    float a = h.Width * ((float)i / na - 0.5f), b = h.Depth * ((float)j / nb - 0.5f);
                    double x = h.X + a * h.CosH + b * h.SinH, z = h.Z - a * h.SinH + b * h.CosH;
                    float l = lowest(x, z), t = highest(x, z);
                    if (float.IsNaN(l) || float.IsNaN(t))
                    {
                        m.Recycle();
                        return null;
                    }
                    low = Math.Min(low, l);
                    high = Math.Max(high, t);
                    if (!h.Cover && (i == 0 || i == na) && (j == 0 || j == nb)) wet |= water(x, z) > l - 0.3f;
                    looked++;
                    if (h.Cover && water(x, z) > l) under++;
                }
                m.damp = under > 0;
                wet |= under > looked / 4;
                Stood s = new Stood { House = k, Low = low, High = high, Floor = high + Over };
                float most = h.Cover ? 1e9f : h.Kind >= Villages.What.Logs && h.Kind < Villages.What.Thing ? Fall(h.Kind) : h.Kind == Villages.What.Block && h.Floors > 3 || h.Kind == Villages.What.Depot ? 6f : h.Kind == Villages.What.House || h.Kind == Villages.What.Barn ? 3.5f : 4.5f;
                if (wet) s.Out = "water";
                else if (high - low > most) s.Out = "steep";
                else
                {
                    m.Set(h, square, s.Floor);
                    s.Eaves = s.Floor;
                    if (h.Kind >= Villages.What.Thing)
                    {
                        if (Things.Big(h.Kind)) m.Base(low - s.Floor - Sunk);
                    }
                    else if (h.Building)
                    {
                        s.Eaves += m.Raise(square.Places[k], low - s.Floor - Sunk);
                        m.Wash(square.Places[k], low - s.Floor - Sunk, s.Eaves - s.Floor);
                        if (h.Kind == Villages.What.House || h.Kind == Villages.What.Block) m.Garden(square.Places[k]);
                        m.Count++;
                    }
                    else m.Other(square.Places[k], low - s.Floor - Sunk);
                }
                m.Stands.Add(s);
            }
            foreach (List<int> l in m.Triangles) m.Indices.AddRange(l);
            foreach (List<int> l in m.FlatTriangles) m.FlatIndices.AddRange(l);
            for (int c = 0; c < 3; c++)
            {
                m.Low[c] = float.MaxValue;
                m.High[c] = float.MinValue;
                foreach (List<float> data in new[] { m.Data, m.FlatData })
                    for (int k = c; k < data.Count; k += m.Width)
                    {
                        m.Low[c] = Math.Min(m.Low[c], data[k]);
                        m.High[c] = Math.Max(m.High[c], data[k]);
                    }
            }
            return m;
        }

        private void Set(Villages.House h, Villages.Square square, float floor)
        {
            house = h;
            ox = h.X - square.X;
            oz = h.Z - square.Z;
            oy = floor - square.Y;
            floorAt = floor;
            sin = h.SinH;
            cos = h.CosH;
            dice = (uint)BitConverter.ToInt32(BitConverter.GetBytes(h.X * 31.7f + h.Z), 0) ^ (uint)(h.Luck * 1e6f);
            seedA = Roll() * 499f;
            seedB = Roll() * 499f;
            hasDoor = false;
            flat = float.NegativeInfinity;
            Dusk(h);
        }

        // The next of this building's random numbers, 0..1: the same near and far, so far may not skip any that near takes.
        private float Roll()
        {
            dice += 0x9E3779B9u;
            uint v = dice;
            v = (v ^ (v >> 16)) * 0x85EBCA6Bu;
            v = (v ^ (v >> 13)) * 0xC2B2AE35u;
            return ((v ^ (v >> 16)) & 0xFFFFFF) / 16777216f;
        }

        // ---- the kinds of building --------------------------------------------------------------------------------------------------------------

        // What a place builds with: its climate and what it lives on.
        private struct Style
        {
            public Part Wall, Roof;
            public float Pitch;          // m up per m
            public bool Flat;
        }

        private Style Choose(Villages.Place p)
        {
            uint own = (uint)(int)(p.X * 0.13) * 2654435761u ^ (uint)(int)(p.Z * 0.17);     // the place's taste
            float taste = (own >> 7 & 1023) / 1023f, r = Roll(), q = Roll();
            Style s = new Style();
            bool cold = p.Temp < 7f, hot = p.Temp > 17f, dry = p.Dry > 1.7f && p.Temp > 12f;
            Part[] walls;
            if (dry) walls = new[] { Part.Ochre, Part.Clay, Part.Chalk };
            else if (p.Function == "logging" || p.Temp > 21f && !p.City) walls = new[] { Part.Planks, Part.Planks, taste < 0.5f ? Part.BoardsRed : Part.BoardsYellow };
            else if (cold) walls = taste < 0.5f ? new[] { Part.BoardsRed, Part.BoardsWhite, Part.BoardsYellow } : new[] { Part.BoardsWhite, Part.BoardsBlue, Part.Stone };
            else if (p.Function == "fishing") walls = new[] { Part.Chalk, Part.BoardsBlue, Part.BoardsWhite, Part.BoardsRed };
            else if (p.Function == "mining" || p.Function == "quarrying") walls = new[] { Part.Stone, Part.Stone, Part.Chalk };
            else walls = taste < 0.33f ? new[] { Part.Chalk, Part.Ochre, Part.Stucco } : taste < 0.66f ? new[] { Part.Stone, Part.Chalk, Part.Clay } : new[] { Part.Chalk, Part.Clay, Part.Stucco };
            s.Wall = walls[(int)(r * r * walls.Length)];         // the first is the usual one
            s.Flat = dry && q < 0.8f;
            s.Pitch = cold ? 0.95f : hot ? 0.42f : 0.62f;
            bool timber = s.Wall >= Part.BoardsRed && s.Wall <= Part.Planks;
            s.Roof = cold || timber && !hot ? q < 0.7f ? Part.Shingles : q < 0.85f ? Part.RoofRed : Part.RoofGreen
                : timber ? q < 0.6f ? Part.RoofGrey : Part.RoofRed
                : p.Function == "mining" || p.Function == "quarrying" ? q < 0.7f ? Part.Shingles : Part.Tiles : q < 0.88f ? Part.Tiles : Part.Shingles;
            return s;
        }

        // The building, its floor at 0 and its base down to `foot`. Returns the height of its eaves.
        private float Raise(Villages.Place p, float foot)
        {
            Style s = Choose(p);
            switch (house.Kind)
            {
                case Villages.What.Barn: return Barn(p, s, foot);
                case Villages.What.Hall: return Roll() < 0.62f ? Chapel(p, s, foot) : p.City || house.Floors > 2 ? Tall(p, foot, 3) : Home(p, s, foot, 2);
                case Villages.What.Work: return Shed(p, foot, 5.6f, 0.24f, 1);
                case Villages.What.Depot: return Shed(p, foot, 7.6f, 0.14f, Math.Max(2, (int)(house.Width / 10f)));
                case Villages.What.Block: return house.Floors <= 3 && Roll() < 0.4f ? Home(p, s, foot, house.Floors) : Tall(p, foot, house.Floors);
                default: return Home(p, s, foot, Math.Max(1, house.Floors));
            }
        }

        // A rectangle of the plan: its middle and half its size, across the front (A) and front to back (B, the front is +).
        private struct Box
        {
            public float A, B, HA, HB;
            public Box(float a, float b, float ha, float hb)
            {
                A = a;
                B = b;
                HA = ha;
                HB = hb;
            }
        }

        private float Home(Villages.Place p, Style s, float foot, int floors)
        {
            float w = house.Width, d = house.Depth, annexe = Roll(), side = Roll(), chimney = Roll(), door = Roll();
            bool behind = floors < 3 && d > 7.8f && annexe < 0.42f;
            float main = behind ? d * 0.68f : d, top = floors * Storey;
            Box box = new Box(0f, 0.5f * (d - main), 0.5f * w, 0.5f * main);
            Ground(box, foot);
            Solid(box, foot, top);
            Storeys(box, s.Wall, floors, door);
            if (s.Flat)
            {
                Terrace(box, top, 0.55f);
                if (chimney < 0.7f) RoofTank((side - 0.5f) * box.HA, box.B - 0.5f * box.HB, top + 0.05f, door);
            }
            else
            {
                bool along = w >= main;
                Gable(box, top, s.Pitch, along, 0.45f, 0.35f, s.Roof, Plain(s.Wall));
                if (p.Temp < 19f && chimney < 0.75f)
                {
                    float ridge = top + Math.Min(box.HA, box.HB) * s.Pitch, off = (chimney - 0.37f) * (along ? box.HA : box.HB) * 1.6f;
                    Box c = along ? new Box(off, box.B - 0.5f, 0.35f, 0.35f) : new Box(0.5f, box.B + off, 0.35f, 0.35f);
                    if (!far) Block(c, ridge - 1.4f, ridge + 0.8f, Part.Base, 2.5f, true);
                    if (p.Temp < 13f && annexe * 7f % 1f < (p.Temp < 6f ? 0.6f : 0.3f)) Vent(c.A, ridge + 0.9f, c.B, 1f);
                }
            }
            if (behind)
            {
                float aw = w * (0.45f + 0.4f * side);
                Box low = new Box((side < 0.5f ? -0.5f : 0.5f) * (w - aw), -0.5f * main, 0.5f * aw, 0.5f * (d - main));
                Ground(low, foot);
                LeanTo(low, foot, 2.9f, 2.2f, s, Plain(s.Wall));
            }
            return top;
        }

        private float Barn(Villages.Place p, Style s, float foot)
        {
            float look = Roll(), tank = Roll(), size = Roll();
            Part wall = p.Temp < 9f || look < 0.35f ? Part.BoardsRed : look < 0.75f ? Part.Planks : p.Dry > 1.7f ? Part.Ochre : Part.SheetGrey;
            Part roof = look * 7f % 1f < 0.5f ? Part.RoofGrey : wall == Part.SheetGrey ? Part.RoofGreen : Part.RoofRed;
            Box box = new Box(0f, 0f, 0.5f * house.Width, 0.5f * house.Depth);
            float top = 3.7f;
            Ground(box, foot);
            Solid(box, foot, top);
            Walls(box, wall, 0f, top);
            Gable(box, top, 0.62f, false, 0.5f, 0.5f, roof, wall);
            if (!far)
            {
                Opening(box, 0, box.HA, 3.2f, 3.3f, 0f, Part.Gate);
                Ramp(box, 0, box.HA, 3.2f);
                Window(box, 0, box.HA, 4.6f, 1.1f, 1.1f, true);
                for (int k = 0; k < 3; k++)
                {
                    Window(box, 1, 2.4f + k * (2f * box.HB - 4.8f) / 2f, 1.6f, 0.9f, 0.9f, true);
                    Window(box, 3, 2.4f + k * (2f * box.HB - 4.8f) / 2f, 1.6f, 0.9f, 0.9f, true);
                }
            }
            if (p.Function == "farming" && tank < 0.4f && house.LotWidth > house.Width + 14f)   // a silo beside it
            {
                float a = box.HA + 3.2f, b = -0.4f * box.HB, h = Local(a, b);
                if (!float.IsNaN(h) && Math.Abs(h) < 1.8f)
                {
                    Drum(a, b, 1.9f, h - 0.8f, 7.5f + 2f * size, Part.SheetGrey, true);
                }
            }
            return top;
        }

        // A nave with a tower in front.
        private float Chapel(Villages.Place p, Style s, float foot)
        {
            float extra = Roll();
            Part wall = s.Wall == Part.Planks || s.Wall == Part.BoardsRed || s.Wall == Part.BoardsBlue || s.Wall == Part.BoardsYellow ? Part.BoardsWhite : s.Wall == Part.Clay || s.Wall == Part.Ochre ? Part.Chalk : s.Wall;
            wall = Plain(wall);
            float t = Math.Min(2.6f, 0.16f * house.Width + 0.6f), top = house.Width > 15f ? 7.5f : 5.2f, d = house.Depth - 2f * t + 0.6f;
            Box nave = new Box(0f, -0.5f * (house.Depth - d), 0.5f * house.Width - 1f, 0.5f * d), tower = new Box(0f, 0.5f * house.Depth - t, t, t);
            float tall = top + nave.HA * Math.Max(0.6f, s.Pitch) + 1.5f + 2.5f * extra;
            Ground(nave, foot);
            Ground(tower, foot);
            Solid(nave, foot, top);
            Solid(tower, foot, tall);
            Blank(nave, wall, 0f, top);
            Blank(tower, wall, 0f, tall);
            Gable(nave, top, Math.Max(0.6f, s.Pitch), false, 0.35f, 0.3f, s.Roof, wall);
            Hip(tower, tall, s.Pitch > 0.8f ? 3.2f : 1.3f, 0.25f, 99f, s.Roof, s.Roof);
            if (!far)
            {
                Leaf(tower, 0, t, 1.9f, 2.9f);
                Steps(tower, 0, t, 2.2f);
                for (int side = 0; side < 4; side++) if (side != 2) Tracery(tower, side, t, tall - 2.6f, 1f, 1.8f);
                int n = Math.Max(2, (int)(2f * nave.HB / 4f));
                for (int k = 0; k < n; k++)
                {
                    float at = (k + 0.5f) * 2f * nave.HB / n;
                    Tracery(nave, 1, at, 1.3f, 1.3f, 0.52f * top);
                    Tracery(nave, 3, at, 1.3f, 1.3f, 0.52f * top);
                }
            }
            return top;
        }

        // Workshops and warehouses.
        private float Shed(Villages.Place p, float foot, float top, float pitch, int gates)
        {
            float look = Roll(), stack = Roll(), cover = Roll();
            Part wall = p.Function == "logging" && house.Kind == Villages.What.Work ? Part.Planks : look < 0.4f ? Part.SheetWhite : look < 0.75f ? Part.SheetGrey : Part.SheetBlue;
            Part roof = cover < 0.6f ? Part.RoofGrey : cover < 0.8f ? Part.RoofGreen : Part.RoofRed;
            Box box = new Box(0f, 0f, 0.5f * house.Width, 0.5f * house.Depth);
            Ground(box, foot);
            Solid(box, foot, top);
            Walls(box, wall, 0f, top);
            Gable(box, top, pitch, true, 0.4f, 0.3f, roof, wall);
            if (!far)
            {
                float w = 2f * box.HA, gate = house.Kind == Villages.What.Depot ? 4.6f : 3.8f, h = house.Kind == Villages.What.Depot ? 5f : 4f;
                for (int g = 0; g < gates; g++)
                {
                    float at = (g + 0.5f) * w / gates;
                    Opening(box, 0, at, gate, h, 0f, Part.Gate);
                    Ramp(box, 0, at, gate);
                }
                float beside = gates == 1 ? 0.5f * w + 0.5f * gate + 1.6f : 0.75f;    // a door for people
                Door(box, 0, beside);
                Steps(box, 0, beside, 1.7f);
                for (int side = 0; side < 4; side++)
                {
                    float length = side % 2 == 0 ? w : 2f * box.HB;
                    int n = (int)(length / 4f);
                    for (int k = 0; k < n; k++)
                    {
                        float at = (k + 0.5f) * length / n;
                        if (side != 0 || top - 1.5f > h + 0.3f) Window(box, side, at, top - 1.6f, 1.6f, 0.9f, false);
                        else if (Math.Abs(at - 0.5f * w) > 0.5f * gate + 3.4f) Window(box, side, at, 1.2f, 1.5f, 1.3f, false);
                    }
                }
            }
            if ((p.Function == "mining" || p.Function == "quarrying") && stack < 0.6f)
            {
                Drum(-box.HA + 1.6f, -box.HB + 1.6f, 0.9f, 0.5f * top, top + 6f + 8f * stack, Part.Base, false);
                Vent(-box.HA + 1.6f, top + 6.2f + 8f * stack, -box.HB + 1.6f, 3f);
            }
            return top;
        }

        // Floors From..To of a building in steps, how far along the front its middle is and half its size, as parts of the whole's half width and half depth.
        public struct Tier
        {
            public int From, To;
            public float A, Wide, Deep;
        }

        // High buildings stand in steps: a slimmer tower on a wide foot, sometimes a still slimmer top; of the others some have their last floors set back.
        public static Tier[] Tiers(Villages.House h)
        {
            int n = Math.Max(1, h.Floors), own = (int)(h.Luck * 1e6f);
            float R(int k) => Water.RiverCurrent.Hash(own, k, 490);
            Tier all = new Tier { To = n, Wide = 1f, Deep = 1f };
            if (h.Kind != Villages.What.Block || n < 8 || Math.Min(h.Width, h.Depth) < 15f || n < TowerFrom && R(0) >= 0.35f) return new[] { all };
            bool tower = n >= TowerFrom;
            all.To = tower ? 3 + (int)(2.99f * R(1)) : n - 2 - (int)(1.99f * R(1));
            Tier next = new Tier { From = all.To, To = n, Wide = 0.68f + 0.16f * R(2), Deep = 0.74f + 0.12f * R(3) };
            next.A = (1f - next.Wide) * 0.7f * (2f * R(4) - 1f);
            if (n < 18 || R(5) >= 0.6f) return new[] { all, next };
            next.To = n - 3 - (int)(3.99f * R(6));
            return new[] { all, next, new Tier { From = next.To, To = n, A = next.A, Wide = 0.74f * next.Wide, Deep = 0.78f * next.Deep } };
        }

        public const int TowerFrom = 15;           // floors
        public const float TownStorey = 3.2f;      // m

        // Town buildings: a storey of shops and doors, then rows of windows.
        private float Tall(Villages.Place p, float foot, int floors)
        {
            float r = Roll(), pitch = Roll(), extra = Roll();
            Part wall = floors >= 8 ? r < 0.4f ? Part.Glass : r < 0.75f ? Part.Offices : Part.Flats : floors >= 5 ? r < 0.35f ? Part.Offices : r < 0.6f ? Part.Flats : r < 0.8f ? Part.Arches : Part.Stucco
                : r < 0.25f ? Part.Arches : r < 0.45f ? Part.Villa : r < 0.65f ? Part.Brick : r < 0.85f ? Part.Stucco : Part.Flats, above = wall;
            if (floors >= TowerFrom) wall = wall == Part.Glass ? Part.Offices : wall == Part.Flats ? Part.Arches : Part.Stucco;       // the tower's foot is another building than the tower
            float street = wall == Part.Villa || wall == Part.Brick ? 3.7f : wall == Part.Offices || wall == Part.Stucco || wall == Part.Glass ? 4.4f : 4.2f, storey = TownStorey;
            if (wall == Part.Flats || wall == Part.Arches || wall == Part.Offices || wall == Part.Stucco) this.street = street - 0.1f;
            Box whole = new Box(0f, 0f, 0.5f * house.Width, 0.5f * house.Depth), box = whole;
            Ground(box, foot);
            float top = 0f;
            Tier[] tiers = floors == house.Floors ? Tiers(house) : new[] { new Tier { To = floors, Wide = 1f, Deep = 1f } };
            foreach (Tier t in tiers)
            {
                if (t.From > 0) Terrace(box, top, 0.9f);
                box = new Box(t.A * whole.HA, 0f, t.Wide * whole.HA, t.Deep * whole.HB);
                float low = top;
                top = street + storey * (t.To - 1) + ((wall == Part.Villa || wall == Part.Brick) && floors > 1 ? 0.6f : 0f);
                Part face = t.From > 0 ? above : wall;
                Solid(box, t.From > 0 ? low : foot, top);
                if (far)
                {
                    Walls(box, face, low, top);
                    continue;
                }
                for (int side = 0; side < 4; side++)
                {
                    float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB, y = low;
                    if (t.From == 0)
                    {
                        Shops(box, side, length, wall, street);
                        y = street;
                    }
                    int first = Math.Max(t.From, 1);
                    for (int f = 1; f <= t.To - first; f++)
                    {
                        float v0 = 0f, v1 = 1f, tile = 2.6f, high = storey;
                        if (face == Part.Flats || face == Part.Arches)
                        {
                            tile = face == Part.Flats ? 3.6f : 4.6f;
                            v0 = f % 2 == 1 ? 0f : 0.5f;
                            v1 = v0 + 0.5f;
                        }
                        else if (face == Part.Villa || face == Part.Brick)
                        {
                            tile = 5.6f;
                            if (f == floors - 1)
                            {
                                v0 = 0.4f;
                                high += 0.6f;
                            }
                            else v1 = 0.4f;
                        }
                        else if (face == Part.Glass)
                        {
                            tile = 9f;
                            v0 = f % 3 == 1 ? 0f : f % 3 == 2 ? 0.45f : 0.725f;
                            v1 = f % 3 == 1 ? 0.45f : f % 3 == 2 ? 0.725f : 1f;
                        }
                        int n = Math.Max(1, (int)Math.Round(length / tile));
                        Strip(face, box, side, 0f, length, y, y + high, 0f, n, v0, v1, 0f);
                        y += high;
                    }
                }
            }
            bool roofed = floors <= 5 && wall != Part.Offices && wall != Part.Glass && p.Dry < 1.7f;
            if (roofed) Hip(box, top, 0.4f + 0.2f * pitch, 0.5f, 4f, pitch * 5f % 1f < 0.7f || p.Temp > 14f ? Part.Tiles : Part.Shingles, Part.Gravel);
            else
            {
                Terrace(box, top, 0.9f);
                Box hut = new Box((extra - 0.5f) * box.HA, -0.3f * box.HB, Math.Min(2.2f, 0.4f * box.HA), Math.Min(1.8f, 0.4f * box.HB));
                Block(hut, top, top + 2.7f, Part.Rim, 4f, true);
                if (!far && floors > 6) Block(new Box(-0.5f * box.HA, 0.3f * box.HB, 1.4f, 1f), top, top + 1.5f, Part.RoofGrey, 2f, true);
                if (!far && p.Temp > 16f)
                    for (int t = 0; t < 1 + (int)(3f * pitch); t++) RoofTank(0.55f * box.HA - 1.5f * t, -0.75f * box.HB, top + 0.05f, r);
                if (!far && floors > 3 && r * 9f % 1f < 0.6f)       // an aerial
                {
                    float up = top + 2.7f;
                    Post(hut.A, hut.B, up, up + 3f + 4f * extra, 0.07f, Tint.Steel);
                    for (int e = 0; e < 4; e++) Bar(hut.A - 0.7f + 0.1f * e, up + 2.8f + 4f * extra - 0.3f * e, hut.B, hut.A + 0.7f - 0.1f * e, up + 2.8f + 4f * extra - 0.3f * e, hut.B, 0.03f, Tint.Steel);
                }
            }
            return top;
        }

        private void Shops(Box box, int side, float length, Part wall, float street)
        {
            Part shop = wall == Part.Offices || wall == Part.Stucco ? Part.ShopOffices : wall == Part.Villa ? Part.ShopVilla : wall == Part.Brick ? Part.ShopBrick : wall == Part.Glass ? Part.Lobby : Part.ShopFlats;
            float tile = shop == Part.ShopOffices ? 2.6f : shop == Part.ShopVilla || shop == Part.ShopBrick ? 5.6f : shop == Part.Lobby ? 9f : 4f;
            float v0 = shop == Part.ShopVilla || shop == Part.ShopBrick ? 0.385f : 0f, v1 = shop == Part.Lobby ? 0.47f : 1f;
            int n = Math.Max(1, (int)Math.Round(length / tile));
            float w = length / n;
            if (shop == Part.ShopFlats && side == 0)       // the door is a tile of its own
            {
                int at = n / 2;
                if (at > 0) Strip(shop, box, side, 0f, at * w, 0f, street, 0f, at, v0, v1, 0f);
                Strip(Part.ShopDoor, box, side, at * w, (at + 1) * w, 0f, street, 0f, 1f, 0f, 1f, 0f);
                if (at + 1 < n) Strip(shop, box, side, (at + 1) * w, length, 0f, street, 0f, n - at - 1, v0, v1, 0f);
                Awnings(box, length, street, (at + 0.5f) * w);
                Steps(box, side, (at + 0.5f) * w, 1.9f);
                return;
            }
            Strip(shop, box, side, 0f, length, 0f, street, 0f, n, v0, v1, 0f);
            if (side != 0) return;
            if (shop != Part.Lobby) Awnings(box, length, street);
            if (shop == Part.ShopOffices)
            {
                float at = (n / 2 + 0.5f) * w;
                Leaf(box, side, at, 2f, 3.1f);
                Steps(box, side, at, 2.4f);
            }
            else for (int k = 0; k < n; k++) Steps(box, side, (k + (shop == Part.Lobby ? 0.80f : 0.186f)) * w, shop == Part.Lobby ? 2.4f : 1.7f);
        }

        // ---- walls --------------------------------------------------------------------------------------------------------------------------------

        private static Part Plain(Part p) => p == Part.ChalkFront || p == Part.OchreFront || p == Part.StoneFront || p == Part.ClayFront ? p + 1 : p;

        // Where the 12 m of a cottage's picture have a window or a door (0..1): no corner of a house may cut one.
        private static readonly float[][] Busy =
        {
            new[] { 0.075f, 0.159f, 0.328f, 0.458f, 0.497f, 0.582f, 0.88f, 0.996f },      // Street_C_01, the door is the second
            new[] { 0.084f, 0.168f, 0.333f, 0.418f, 0.582f, 0.667f, 0.832f, 0.916f, 0.982f, 0.996f },
            new[] { 0.027f, 0.115f, 0.221f, 0.309f, 0.41f, 0.591f, 0.652f, 0.741f },      // Street_C_02, the third
            new[] { 0.062f, 0.188f, 0.438f, 0.562f, 0.812f, 0.938f },
        };

        private static readonly ConcurrentDictionary<int, KeyValuePair<float, float>> fits = new ConcurrentDictionary<int, KeyValuePair<float, float>>();

        // The piece of such a picture (from, to) that suits a wall: little stretched, its corners between windows, its door (front) well inside.
        private static KeyValuePair<float, float> Fit(int picture, float length, bool door)
        {
            int cut = (int)Math.Round(length * 20f), key = picture + 4 * (cut * 2 + (door ? 1 : 0));
            length = cut / 20f;            // the same whoever asks first
            if (fits.TryGetValue(key, out KeyValuePair<float, float> known)) return known;
            float[] busy = Busy[picture];
            float middle = door ? picture == 0 ? 0.393f : 0.5f : 0f, best = float.MaxValue, from = door ? middle - length / 24f : 0f, span = length / 12f;
            for (int stretch = -6; stretch <= 6; stretch++)
            {
                float width = length / 12f * (1f + 0.035f * stretch);
                for (int k = 0; k < 120; k++)
                {
                    float u0 = k / 120f, u1 = u0 + width;
                    if (door)
                    {
                        u0 = middle - width * (0.2f + 0.6f * k / 119f);
                        u1 = u0 + width;
                    }
                    if (Near(busy, u0) || Near(busy, u1)) continue;
                    float first = Next(busy, u0, 1), last = Next(busy, u1, -1);
                    float cost = Math.Abs(stretch) * 0.035f + 0.6f * Math.Abs(first - last) + (door ? 0.25f * Math.Abs(middle - 0.5f * (u0 + u1)) : 0f);
                    if (first + last > width) cost += 1f;       // a bare wall
                    if (cost >= best) continue;
                    best = cost;
                    from = u0;
                    span = width;
                }
            }
            return fits[key] = new KeyValuePair<float, float>(from, from + span);
        }

        private static bool Near(float[] busy, float u)
        {
            u -= (float)Math.Floor(u);
            for (int k = 0; k < busy.Length; k += 2)
                if (u > busy[k] - 0.014f && u < busy[k + 1] + 0.014f) return true;
            return false;
        }

        // How far the next window is from u, that way.
        private static float Next(float[] busy, float u, int way)
        {
            float best = 9f;
            for (int turn = -2; turn <= 3; turn++)
                for (int k = 0; k < busy.Length; k++)
                {
                    float d = way * (busy[k] + turn - u);
                    if (d > 0f) best = Math.Min(best, d);
                }
            return best;
        }

        // The storeys of a home, with the door on the first.
        private void Storeys(Box box, Part wall, int floors, float where)
        {
            if (far)
            {
                Walls(box, wall, 0f, floors * Storey);
                return;
            }
            float w = 2f * box.HA, at = w * (where < 0.4f ? 0.5f : where < 0.7f ? 0.3f : 0.7f);
            bool cottage = wall <= Part.Clay, timber = wall >= Part.BoardsRed && wall <= Part.Planks;
            if (cottage)
            {
                int picture = wall == Part.Chalk || wall == Part.Ochre ? 0 : 2;
                for (int side = 0; side < 4; side++)
                {
                    float length = side % 2 == 0 ? w : 2f * box.HB;
                    for (int f = 0; f < floors; f++)
                    {
                        bool door = side == 0 && f == 0;
                        KeyValuePair<float, float> u = Fit(picture + (door ? 0 : 1), length, door);
                        Strip(door ? wall - 1 : wall, box, side, 0f, length, f * Storey, (f + 1) * Storey, u.Key, u.Value, 0f, 1f, 0f);
                        if (!door) continue;
                        for (float d = (float)Math.Floor(u.Key) + (picture == 0 ? 0.393f : 0.5f); d < u.Value; d += 1f)     // a long wall has the picture's door more than once
                        {
                            at = length * (d - u.Key) / (u.Value - u.Key);
                            if (at > 0.5f && at < length - 0.5f) Steps(box, 0, at, picture == 0 ? 1.8f : 2.2f);
                        }
                    }
                }
                return;
            }
            if (!timber)                     // stucco, one window a tile; the door on bare wall
            {
                for (int side = 0; side < 4; side++)
                {
                    float length = side % 2 == 0 ? w : 2f * box.HB;
                    int n = Math.Max(1, (int)Math.Round(length / 2.75f));
                    float tile = length / n;
                    for (int f = 0; f < floors; f++)
                    {
                        int hole = side == 0 && f == 0 ? Math.Min(n - 1, (int)(at / tile)) : -1;
                        if (hole != 0) Strip(wall, box, side, 0f, (hole < 0 ? n : hole) * tile, f * Storey, (f + 1) * Storey, 0f, hole < 0 ? n : hole, 0f, 1f, 0f);
                        if (hole < 0) continue;
                        Strip(wall, box, side, hole * tile, (hole + 1) * tile, f * Storey, (f + 1) * Storey, 0.02f, 0.21f, 0f, 1f, 0f);
                        if (hole + 1 < n) Strip(wall, box, side, (hole + 1) * tile, length, f * Storey, (f + 1) * Storey, 0f, n - hole - 1, 0f, 1f, 0f);
                        at = (hole + 0.5f) * tile;
                    }
                }
                Door(box, 0, at);
                Steps(box, 0, at, 1.8f);
                return;
            }
            Walls(box, wall, 0f, floors * Storey);
            Door(box, 0, at);
            Steps(box, 0, at, 1.8f);
            bool trim = wall != Part.Planks && wall != Part.BoardsWhite;
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? w : 2f * box.HB;
                int n = Math.Max(1, (int)Math.Round((length - 0.6f) / 2.9f));
                for (int f = 0; f < floors; f++)
                    for (int k = 0; k < n; k++)
                    {
                        float s = (k + 0.5f) * length / n;
                        if (side == 0 && f == 0 && Math.Abs(s - at) < 1.7f) continue;
                        Window(box, side, s, f * Storey + 0.95f, 1.15f, 1.25f, trim);
                    }
                if (!trim) continue;           // white boards at the corners
                float high = floors * Storey;
                Strip(Part.ChalkFront, box, side, 0f, 0.16f, 0f, high, 0.2f, 0.21f, 0.4f, 0.8f, 0.025f);
                Strip(Part.ChalkFront, box, side, length - 0.16f, length, 0f, high, 0.2f, 0.21f, 0.4f, 0.8f, 0.025f);
            }
        }

        // Boards and sheets go on for ever; of a picture with windows only its bare patch is used for walls without any.
        private static bool Endless(Part p) => p >= Part.BoardsRed && p <= Part.SheetBlue || p == Part.Base || p >= Part.RoofRed && p <= Part.RoofGreen;

        private static float Metres(Part p) => p == Part.Planks ? 2f : p >= Part.BoardsRed && p <= Part.BoardsBlue ? 2.4f : p == Part.Base ? 2.5f : 4f;

        private void Walls(Box box, Part p, float y0, float y1)
        {
            if (Endless(p) || far)
                for (int side = 0; side < 4; side++)
                {
                    float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB, m = Metres(p);
                    Strip(p, box, side, 0f, length, y0, y1, 0f, length / m, y0 / m, y1 / m, 0f);
                }
            else Blank(box, p, y0, y1);
        }

        private void Blank(Box box, Part p, float y0, float y1)
        {
            if (Endless(p) || far)
            {
                Walls(box, p, y0, y1);
                return;
            }
            Patch(p, out float u0, out float u1, out float v0, out float v1);
            for (int side = 0; side < 4; side++) Strip(p, box, side, 0f, side % 2 == 0 ? 2f * box.HA : 2f * box.HB, y0, y1, u0, u1, v0, v1, 0f);
        }

        // Where a picture shows bare wall.
        private static void Patch(Part p, out float u0, out float u1, out float v0, out float v1)
        {
            bool grey = p == Part.Stone || p == Part.Clay;
            u0 = p == Part.Stucco ? 0.02f : grey ? 0.21f : 0.19f;
            u1 = p == Part.Stucco ? 0.21f : grey ? 0.41f : 0.31f;
            v0 = grey ? 0.15f : 0.3f;
            v1 = grey ? 0.75f : 0.95f;
        }

        private void Ground(Box box, float foot)
        {
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Strip(Part.Base, box, side, 0f, length, foot, 0f, 0f, length / 2.5f, foot / 2.5f, 0f, 0f);
            }
        }

        // ---- doors, windows, steps ------------------------------------------------------------------------------------------------------------------

        private void Door(Box box, int side, float at) => Strip(Part.ChalkFront, box, side, at - 0.72f, at + 0.72f, 0f, 2.45f, 0.331f, 0.455f, 0.09f, 0.985f, 0.03f);

        // The arched double door of the town houses.
        private void Leaf(Box box, int side, float at, float width, float high) => Strip(Part.ShopDoor, box, side, at - 0.5f * width, at + 0.5f * width, 0f, high, 0.388f, 0.612f, 0.01f, 0.67f, 0.05f);

        private void Window(Box box, int side, float at, float y, float width, float high, bool frame)
        {
            if (frame) Strip(Part.ChalkFront, box, side, at - 0.5f * width - 0.13f, at + 0.5f * width + 0.13f, y - 0.13f, y + high + 0.13f, 0.2f, 0.3f, 0.4f, 0.8f, 0.02f);
            int cell = (int)(Roll() * 60f);        // which of them are lit goes by the tile
            Strip(Part.Offices, box, side, at - 0.5f * width, at + 0.5f * width, y, y + high, cell + 0.288f, cell + 0.712f, 0.29f, 0.717f, 0.04f);
            if (!far) Lit(0.05f, 0.05f, 0.95f, 0.95f, false, false);
        }

        private void Tracery(Box box, int side, float at, float y, float width, float high)
        {
            Strip(Part.Stucco, box, side, at - 0.5f * width, at + 0.5f * width, y, y + high, 0.27f, 0.735f, 0.21f, 0.94f, 0.03f);
            if (!far) Lit(0.06f, 0.04f, 0.94f, 0.9f, false, false);
        }

        private void Opening(Box box, int side, float at, float width, float high, float y, Part p) => Strip(p, box, side, at - 0.5f * width, at + 0.5f * width, y, y + high, 0f, width / 3f, 0f, high / 3f, 0.05f);

        // Height of the ground over the floor at a place of the plan.
        // The lowest ground under the four corners of what is built out from a wall, so that its sides reach it.
        private float Under(float a, float b, float ta, float tb, float na, float nb, float half, float reach)
        {
            float low = float.MaxValue;
            for (int k = 0; k < 9; k++)
            {
                float s = (k % 3 - 1) * half, o = k / 3 * 0.5f * reach, pa = a + ta * s + na * o, pb = b + tb * s + nb * o;
                float h = lowest(house.X + pa * cos + pb * sin, house.Z - pa * sin + pb * cos) - floorAt;
                if (h < low) low = h;
            }
            return Math.Max(low, -9f);
        }

        // m out from a wall that are free of other buildings, `most` at most.
        private float Free(float a, float b, float ta, float tb, float na, float nb, float half, float most)
        {
            for (float o = 1f; o <= most; o += 0.5f)
                for (int k = -1; k <= 1; k++)
                {
                    float pa = a + ta * k * half + na * o, pb = b + tb * k * half + nb * o, x = house.X + pa * cos + pb * sin, z = house.Z - pa * sin + pb * cos;
                    foreach (Villages.House h in around)
                        if ((h.X != house.X || h.Z != house.Z) && Math.Abs(h.X - x) < 60f && Math.Abs(h.Z - z) < 60f && h.Distance(x, z) < 1f) return o - 1f;
                }
            return most;
        }

        private float Local(float a, float b) => highest(house.X + a * cos + b * sin, house.Z - a * sin + b * cos) - floorAt;

        // From a door down to the ground.
        private void Steps(Box box, int side, float at, float width)
        {
            At(box, side, at, 1f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
            if (side == 0 && !hasDoor)
            {
                hasDoor = true;
                doorA = a;
                doorB = b - 1f;
            }
            float drop = -Local(a, b);
            if (!(drop > 0.16f) || drop > 4f) return;
            int n = Math.Min(16, (int)Math.Ceiling(drop / 0.19f));
            At(box, side, at, 0f, out a, out b, out ta, out tb, out na, out nb);
            float bottom = Math.Min(-drop, Under(a, b, ta, tb, na, nb, 0.5f * width, 0.55f + 0.29f * n)) - 0.3f, run = 0.55f + 0.29f * n, wide = 0.5f * width;
            P(a - ta * wide + na * run, -drop, b - tb * wide + nb * run, 0);       // what one walks on: a slope
            P(a + ta * wide + na * run, -drop, b + tb * wide + nb * run, 1);
            P(a + ta * wide, 0f, b + tb * wide, 2);
            P(a - ta * wide, 0f, b - tb * wide, 3);
            Hard();
            for (int k = 0; k < n; k++)
            {
                float y = -0.02f - k * drop / n, near = k == 0 ? 0f : 0.55f + 0.29f * k, reach = 0.55f + 0.29f * (k + 1), h = wide, down = bottom;
                float[] c = { a - ta * h, b - tb * h, a + ta * h, b + tb * h };      // left and right, at the wall
                P(c[0] + na * reach, y, c[1] + nb * reach, 0);
                P(c[2] + na * reach, y, c[3] + nb * reach, 1);
                P(c[2] + na * near, y, c[3] + nb * near, 2);
                P(c[0] + na * near, y, c[1] + nb * near, 3);
                Face(Part.Base, 0f, 0f, width / 2.5f, 0.2f);
                P(c[0] + na * reach, k == n - 1 ? down : y - drop / n, c[1] + nb * reach, 0);
                P(c[2] + na * reach, k == n - 1 ? down : y - drop / n, c[3] + nb * reach, 1);
                P(c[2] + na * reach, y, c[3] + nb * reach, 2);
                P(c[0] + na * reach, y, c[1] + nb * reach, 3);
                Face(Part.Base, 0f, 0f, width / 2.5f, 0.1f);
                for (int edge = 0; edge < 2; edge++)
                {
                    float ea = c[2 * edge], eb = c[2 * edge + 1], f0 = edge == 0 ? near : reach, f1 = edge == 0 ? reach : near;
                    P(ea + na * f0, down, eb + nb * f0, 0);
                    P(ea + na * f1, down, eb + nb * f1, 1);
                    P(ea + na * f1, y, eb + nb * f1, 2);
                    P(ea + na * f0, y, eb + nb * f0, 3);
                    Face(Part.Base, 0f, 0f, 0.2f, 0.4f);
                }
            }
        }

        // From a gate down to the ground.
        private void Ramp(Box box, int side, float at, float width)
        {
            At(box, side, at, 3f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
            float drop = -Local(a, b);
            if (!(drop > 0.05f) || drop > 4f) return;
            At(box, side, at, 0f, out a, out b, out ta, out tb, out na, out nb);
            float reach = Math.Max(2f, 4f * drop), free = Free(a, b, ta, tb, na, nb, 0.5f * width + 0.2f, reach);
            if (free < reach && free < Math.Max(1.5f, 2f * drop)) return;      // another building stands there
            reach = free;
            At(box, side, at, reach, out a, out b, out ta, out tb, out na, out nb);
            drop = -Local(a, b);
            if (!(drop > 0.02f) || drop > 5f) return;
            At(box, side, at, 0f, out a, out b, out ta, out tb, out na, out nb);
            float h = 0.5f * width + 0.2f, end = -drop - 0.1f, y = Math.Min(end, Under(a, b, ta, tb, na, nb, h, reach) - 0.2f);
            P(a - ta * h + na * reach, end, b - tb * h + nb * reach, 0);
            P(a + ta * h + na * reach, end, b + tb * h + nb * reach, 1);
            P(a + ta * h, -0.02f, b + tb * h, 2);
            P(a - ta * h, -0.02f, b - tb * h, 3);
            Hard();
            Face(Part.Rim, 0f, 0f, width / 4f, reach / 4f);
            P(a - ta * h, y, b - tb * h, 0);
            P(a - ta * h + na * reach, y, b - tb * h + nb * reach, 1);
            P(a - ta * h + na * reach, end, b - tb * h + nb * reach, 2);
            P(a - ta * h, -0.02f, b - tb * h, 3);
            Face(Part.Base, 0f, 0f, 1f, 0.4f);
            P(a + ta * h + na * reach, y, b + tb * h + nb * reach, 0);
            P(a + ta * h, y, b + tb * h, 1);
            P(a + ta * h, -0.02f, b + tb * h, 2);
            P(a + ta * h + na * reach, end, b + tb * h + nb * reach, 3);
            Face(Part.Base, 0f, 0f, 1f, 0.4f);
            if (end - y < 0.02f) return;
            P(a - ta * h + na * reach, y, b - tb * h + nb * reach, 0);
            P(a + ta * h + na * reach, y, b + tb * h + nb * reach, 1);
            P(a + ta * h + na * reach, end, b + tb * h + nb * reach, 2);
            P(a - ta * h + na * reach, end, b - tb * h + nb * reach, 3);
            Face(Part.Base, 0f, 0f, 1f, 0.2f);
        }

        // ---- roofs ------------------------------------------------------------------------------------------------------------------------------------

        private const float Thick = 0.16f;

        private static float RoofMetres(Part p) => p == Part.Shingles ? 2.6f : 4f;

        private void Gable(Box box, float top, float pitch, bool alongA, float eaves, float ends, Part roof, Part wall)
        {
            float half = alongA ? box.HB : box.HA, ridge = top + half * pitch;
            float slope = (float)Math.Sqrt(1f + pitch * pitch) * (half + eaves), m = RoofMetres(roof);
            for (int k = 0; k < 2; k++)
            {
                int side = (alongA ? 0 : 1) + 2 * k;
                float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                At(box, side, -ends, eaves, out float a0, out float b0, out float ta, out float tb, out float na, out float nb);
                At(box, side, length + ends, eaves, out float a1, out float b1, out ta, out tb, out na, out nb);
                float back = half + eaves, low = top - eaves * pitch;
                float[] c = { a0, b0, a1, b1, a1 - na * back, b1 - nb * back, a0 - na * back, b0 - nb * back };
                Slab(c, new[] { low, low, ridge, ridge }, roof, (length + 2f * ends) / m, slope / m);
                // The wall under the ends of the ridge.
                int end = (alongA ? 1 : 0) + 2 * k;
                float width = end % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                At(box, end, 0f, 0f, out a0, out b0, out ta, out tb, out na, out nb);
                P(a0, top, b0, 0);
                P(a0 + ta * width, top, b0 + tb * width, 1);
                P(a0 + 0.5f * ta * width, ridge, b0 + 0.5f * tb * width, 2);
                P(a0 + 0.5f * ta * width, ridge, b0 + 0.5f * tb * width, 3);
                Hard();
                float u0, u1, v0, v1;
                if (Endless(wall))
                {
                    float w = Metres(wall);
                    u0 = 0f;
                    u1 = width / w;
                    v0 = top / w;
                    v1 = ridge / w;
                }
                else Patch(wall, out u0, out u1, out v0, out v1);
                float mid = 0.5f * (u0 + u1);
                Face(wall, u0, v0, u1, v0, mid, v1, mid, v1);
            }
        }

        // One slope: seen from above and from below, with its edges.
        private void Slab(float[] c, float[] y, Part roof, float u, float v)
        {
            float t = far ? 0f : Thick;
            for (int k = 0; k < 4; k++) P(c[2 * k], y[k] + t, c[2 * k + 1], k);
            Hard();
            Face(roof, 0f, 0f, u, v);
            if (far) return;
            for (int k = 0; k < 4; k++) P(c[2 * (3 - k)], y[3 - k], c[2 * (3 - k) + 1], k);
            Face(Part.Beam, 0f, 0f, 1f, 1f);
            for (int e = 0; e < 4; e++)
            {
                if (e == 2) continue;            // the ridge
                int f = (e + 1) % 4;
                P(c[2 * e], y[e], c[2 * e + 1], 0);
                P(c[2 * f], y[f], c[2 * f + 1], 1);
                P(c[2 * f], y[f] + t, c[2 * f + 1], 2);
                P(c[2 * e], y[e] + t, c[2 * e + 1], 3);
                Face(Part.Beam, 0f, 0f, 2f, 0.1f);
            }
        }

        // Four slopes; at most `most` m of them inwards, then a flat top.
        private void Hip(Box box, float top, float pitch, float eaves, float most, Part roof, Part flat)
        {
            float run = Math.Min(Math.Min(box.HA, box.HB), most), m = RoofMetres(roof), low = top - eaves * pitch, ridge = top + run * pitch, t = far ? 0f : Thick;
            float slope = (float)Math.Sqrt(1f + pitch * pitch) * (run + eaves);
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                At(box, side, -eaves, eaves, out float a0, out float b0, out float ta, out float tb, out float na, out float nb);
                float full = length + 2f * eaves, cut = run + eaves;
                float a1 = a0 + ta * full, b1 = b0 + tb * full;
                P(a0, low + t, b0, 0);
                P(a1, low + t, b1, 1);
                P(a1 - (na + ta) * cut, ridge + t, b1 - (nb + tb) * cut, 2);
                P(a0 - (na - ta) * cut, ridge + t, b0 - (nb - tb) * cut, 3);
                Hard();
                Face(roof, 0f, 0f, full / m, 0f, (full - cut) / m, slope / m, cut / m, slope / m);
                if (far) continue;
                P(a0, low, b0, 0);
                P(a1, low, b1, 1);
                P(a1, low + t, b1, 2);
                P(a0, low + t, b0, 3);
                Face(Part.Beam, 0f, 0f, 2f, 0.1f);
            }
            if (!far) Level(new Box(box.A, box.B, box.HA + eaves, box.HB + eaves), low, false, Part.Beam, 4f);
            if (run < Math.Min(box.HA, box.HB) - 0.01f)
            {
                Level(new Box(box.A, box.B, box.HA - run, box.HB - run), ridge + t, true, flat, 4f);
                Hard();
            }
        }

        private void LeanTo(Box box, float foot, float high, float low, Style s, Part wall)
        {
            Solid(box, foot, low);
            Blank(box, wall, 0f, low);
            if (!far) Window(box, 2, box.HA, 0.9f, 0.9f, 0.9f, false);
            // The slope falls to the back.
            At(box, 2, -0.2f, 0.35f, out float a0, out float b0, out float ta, out float tb, out float na, out float nb);
            float full = 2f * box.HA + 0.4f, deep = 2f * box.HB + 0.35f, pitch = (high - low) / (2f * box.HB), edge = low - 0.35f * pitch;
            float a1 = a0 + ta * full, b1 = b0 + tb * full;
            Slab(new[] { a0, b0, a1, b1, a1 - na * deep, b1 - nb * deep, a0 - na * deep, b0 - nb * deep }, new[] { edge, edge, high, high }, s.Flat ? Part.RoofGrey : s.Roof, full / 4f, deep / 4f);
            Patch(wall, out float u0, out float u1, out float v0, out float v1);
            for (int side = 1; side < 4; side += 2)
            {
                At(box, side, 0f, 0f, out a0, out b0, out ta, out tb, out na, out nb);
                float width = 2f * box.HB;
                float left = side == 1 ? low : high, right = side == 1 ? high : low;
                P(a0, low, b0, 0);
                P(a0 + ta * width, low, b0 + tb * width, 1);
                P(a0 + ta * width, right, b0 + tb * width, 2);
                P(a0, left, b0, 3);
                if (Endless(wall)) Face(wall, 0f, 0f, width / 2.4f, 0.3f);
                else Face(wall, u0, v0, u1, v1);
            }
        }

        // A flat roof behind a low wall.
        private void Terrace(Box box, float top, float wall)
        {
            const float T = 0.3f;
            Box inner = new Box(box.A, box.B, box.HA - T, box.HB - T);
            Level(inner, top + 0.05f, true, Part.Gravel, 4f);
            P(box.A - box.HA, top + 0.05f, box.B - box.HB, 0);      // what one lands on reaches the walls
            P(box.A + box.HA, top + 0.05f, box.B - box.HB, 1);
            P(box.A + box.HA, top + 0.05f, box.B + box.HB, 2);
            P(box.A - box.HA, top + 0.05f, box.B + box.HB, 3);
            Hard();
            Solid(box, top, top + wall);
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Strip(Part.Rim, box, side, 0f, length, top, top + wall, 0f, length / 4f, 0f, 1f, 0f);
                if (far) continue;
                At(box, side, 0f, 0f, out float a0, out float b0, out float ta, out float tb, out float na, out float nb);
                P(a0, top + wall, b0, 0);
                P(a0 + ta * length, top + wall, b0 + tb * length, 1);
                P(a0 + ta * (length - T) - na * T, top + wall, b0 + tb * (length - T) - nb * T, 2);
                P(a0 + ta * T - na * T, top + wall, b0 + tb * T - nb * T, 3);
                Face(Part.Rim, 0f, 0.5f, length / 4f, 0.7f);
                P(a0 + ta * (length - T) - na * T, top, b0 + tb * (length - T) - nb * T, 0);
                P(a0 + ta * T - na * T, top, b0 + tb * T - nb * T, 1);
                P(a0 + ta * T - na * T, top + wall, b0 + tb * T - nb * T, 2);
                P(a0 + ta * (length - T) - na * T, top + wall, b0 + tb * (length - T) - nb * T, 3);
                Face(Part.Rim, 0f, 0f, length / 4f, 1f);
            }
        }

        // ---- plain shapes -------------------------------------------------------------------------------------------------------------------------------

        private void Block(Box box, float y0, float y1, Part p, float metres, bool solid)
        {
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                Strip(p, box, side, 0f, length, y0, y1, 0f, length / metres, 0f, (y1 - y0) / metres, 0f);
            }
            Level(box, y1, true, p, metres);
            if (!solid) return;
            Hard();
            Solid(box, y0, y1);
        }

        private void Level(Box box, float y, bool up, Part p, float metres)
        {
            P(box.A - box.HA, y, box.B - box.HB, up ? 0 : 1);
            P(box.A + box.HA, y, box.B - box.HB, up ? 1 : 0);
            P(box.A + box.HA, y, box.B + box.HB, up ? 2 : 3);
            P(box.A - box.HA, y, box.B + box.HB, up ? 3 : 2);
            Face(p, 0f, 0f, 2f * box.HA / metres, 2f * box.HB / metres);
        }

        // A round tank or a chimney stack.
        private void Drum(float a, float b, float radius, float y0, float y1, Part p, bool cone)
        {
            int n = far ? 6 : 14;
            float m = Metres(p);
            for (int k = 0; k < n; k++)
            {
                double t0 = 2.0 * Math.PI * k / n, t1 = 2.0 * Math.PI * (k + 1) / n;
                float a0 = a + radius * (float)Math.Cos(t0), b0 = b + radius * (float)Math.Sin(t0), a1 = a + radius * (float)Math.Cos(t1), b1 = b + radius * (float)Math.Sin(t1), w = 2f * (float)Math.PI * radius / m;
                P(a0, y0, b0, 0);
                P(a1, y0, b1, 1);
                P(a1, y1, b1, 2);
                P(a0, y1, b0, 3);
                Hard();
                Face(p, w * k / n, 0f, w * (k + 1) / n, (y1 - y0) / m);
                P(a0, y1, b0, 0);
                P(a1, y1, b1, 1);
                P(a, y1 + (cone ? 0.6f * radius : 0f), b, 2);
                P(a, y1 + (cone ? 0.6f * radius : 0f), b, 3);
                Hard();
                Face(cone ? Part.RoofGrey : p, 0f, 0f, 0.3f, 0f, 0.15f, 0.4f, 0.15f, 0.4f);
            }
        }

        // ---- faces --------------------------------------------------------------------------------------------------------------------------------------------

        // A place on a side of the box (0 the front, 1 +A, 2 the back, 3 -A), `along` m from its left end as seen from outside, `off` m out from the wall;
        // t = to the right, n = outwards.
        private static void At(Box box, int side, float along, float off, out float a, out float b, out float ta, out float tb, out float na, out float nb)
        {
            na = side == 1 ? 1f : side == 3 ? -1f : 0f;
            nb = side == 0 ? 1f : side == 2 ? -1f : 0f;
            ta = -nb;
            tb = na;
            float half = side % 2 == 0 ? box.HA : box.HB, out0 = side % 2 == 0 ? box.HB : box.HA;
            a = box.A + na * (out0 + off) + ta * (along - half);
            b = box.B + nb * (out0 + off) + tb * (along - half);
        }

        // A piece of a side, s0..s1 m from its left end.
        private void Strip(Part p, Box box, int side, float s0, float s1, float y0, float y1, float u0, float u1, float v0, float v1, float proud)
        {
            if (far && proud > 0f) return;
            At(box, side, s0, proud, out float a, out float b, out float ta, out float tb, out float na, out float nb);
            float w = s1 - s0;
            P(a, y0, b, 0);
            P(a + ta * w, y0, b + tb * w, 1);
            P(a + ta * w, y1, b + tb * w, 2);
            P(a, y1, b, 3);
            Face(p, u0, v0, u1, v1);
        }

        private void Solid(Box box, float y0, float y1)
        {
            if (far) return;
            for (int side = 0; side < 4; side++)
            {
                At(box, side, 0f, 0f, out float a, out float b, out float ta, out float tb, out float na, out float nb);
                float w = side % 2 == 0 ? 2f * box.HA : 2f * box.HB;
                P(a, y0, b, 0);
                P(a + ta * w, y0, b + tb * w, 1);
                P(a + ta * w, y1, b + tb * w, 2);
                P(a, y1, b, 3);
                Hard();
            }
        }

        private readonly float[] c = new float[12], uv = new float[8];

        // Corner k of the next face: 0 lower left, 1 lower right, 2 upper right, 3 upper left, seen from outside. Heights over the floor.
        private void P(float a, float y, float b, int k)
        {
            c[3 * k] = ox + a * cos + b * sin;
            c[3 * k + 1] = oy + y;
            c[3 * k + 2] = oz - a * sin + b * cos;
        }

        private void Hard()
        {
            if (far) return;
            int n = SolidVertices.Count / 3;
            SolidVertices.AddRange(c);
            foreach (int k in Order) SolidTriangles.Add(n + k);
        }

        private static readonly int[] Order = { 0, 3, 2, 0, 2, 1 };

        private void Face(Part p, float u0, float v0, float u1, float v1)
        {
            Face(p, u0, v0, u1, v0, u1, v1, u0, v1);
            if (!far && !lying) Panes(p, u0, v0, u1, v1);
        }

        private void Face(Part p, float u0, float v0, float u1, float v1, float u2, float v2, float u3, float v3)
        {
            float ex = c[3] - c[0], ey = c[4] - c[1], ez = c[5] - c[2], fx = c[9] - c[0], fy = c[10] - c[1], fz = c[11] - c[2];
            float nx = fy * ez - fz * ey, ny = fz * ex - fx * ez, nz = fx * ey - fy * ex, l = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (!(l > 1e-6f)) return;
            nx /= l;
            ny /= l;
            nz /= l;
            List<float> data = lying ? FlatData : Data;
            int n = data.Count / Width;
            List<int> to = (lying ? FlatTriangles : Triangles)[far ? 0 : (int)p];
            for (int k = 0; k < 6; k++) to.Add(n + Order[k]);
            if (far)
            {
                for (int k = 0; k < 4; k++)
                {
                    Corner(data, k, nx, ny, nz);
                    data.Add(((p == Part.Paint ? Parts + tint : (int)p) + 0.5f) / Dots);
                    data.Add(0.5f);
                }
                return;
            }
            uv[0] = u0;
            uv[1] = v0;
            uv[2] = u1;
            uv[3] = v1;
            uv[4] = u2;
            uv[5] = v2;
            uv[6] = u3;
            uv[7] = v3;
            // The way u grows, for the relief of the pictures.
            float du1 = u1 - u0, dv1 = v1 - v0, du2 = u3 - u0, dv2 = v3 - v0, det = du1 * dv2 - dv1 * du2;
            float tx = ex, ty = ey, tz = ez, w = -1f;
            if (Math.Abs(det) > 1e-9f)
            {
                tx = (ex * dv2 - fx * dv1) / det;
                ty = (ey * dv2 - fy * dv1) / det;
                tz = (ez * dv2 - fz * dv1) / det;
                float bx = (fx * du1 - ex * du2) / det, by = (fy * du1 - ey * du2) / det, bz = (fz * du1 - ez * du2) / det;
                w = (ny * tz - nz * ty) * bx + (nz * tx - nx * tz) * by + (nx * ty - ny * tx) * bz < 0f ? -1f : 1f;
            }
            l = (float)Math.Sqrt(tx * tx + ty * ty + tz * tz);
            if (!(l > 1e-9f)) l = 1f;
            for (int k = 0; k < 4; k++)
            {
                Corner(data, k, nx, ny, nz);
                data.Add(tx / l);
                data.Add(ty / l);
                data.Add(tz / l);
                data.Add(w);
                data.Add(uv[2 * k]);
                data.Add(uv[2 * k + 1]);
                data.Add(seedA);
                data.Add(seedB);
            }
        }

        private void Corner(List<float> data, int k, float nx, float ny, float nz)
        {
            data.Add(c[3 * k]);
            data.Add(c[3 * k + 1]);
            data.Add(c[3 * k + 2]);
            data.Add(nx);
            data.Add(ny);
            data.Add(nz);
        }
    }
}
