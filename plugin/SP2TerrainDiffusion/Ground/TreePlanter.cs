using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using SP2TerrainDiffusion.Water;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // Where the trees of a square of ground stand: a function of the world (the same trees every time), worked out on worker threads. No Unity
    // objects here.
    internal sealed class TreePlanter
    {
        public const float CellSize = 480f;      // m
        public const float CoverSize = 96f;      // m: the squares of grass and flowers

        internal struct Tree
        {
            public float X, Y, Z, Turn, Size;    // absolute m; radians; 0..1 in the model's range of sizes
            public byte Kind;                    // TreeKind
            public byte Pick;                    // which model of that kind
        }

        internal sealed class Cell
        {
            public Tree[] Trees;
            public bool Fine, Climate;           // made on the 7.5 m ground; its climate was known
        }

        private readonly Biomes biomes;
        private readonly IHeightField ground;
        private readonly string blocks;
        private readonly Civil.RoadWater rivers;
        private readonly Func<Tree, float> tall;    // m of a tree over the ground, as it is drawn
        private readonly ConcurrentDictionary<long, float[]> levels = new ConcurrentDictionary<long, float[]>();   // water of the blocks; empty: only the sea

        public TreePlanter(Biomes biomes, IHeightField ground, string worldFolder, Func<Tree, float> tall)
        {
            this.tall = tall;
            this.biomes = biomes;
            this.ground = ground;
            blocks = Path.Combine(worldFolder, "blocks");
            rivers = new Civil.RoadWater(blocks);
        }

        // Square (a, b): x from a * CellSize, z from b * CellSize. perHectare: trees in a closed wood.
        public Cell Plant(int a, int b, float perHectare)
        {
            Cell cell = new Cell { Climate = true };
            Biomes.Reader climate = new Biomes.Reader(biomes);
            List<Tree> trees = new List<Tree>();
            int n = Mathf.Clamp(Mathf.RoundToInt(CellSize / (100f / Mathf.Sqrt(Mathf.Max(perHectare, 1f)))), 2, 120);
            float step = CellSize / n;
            Civil.Airfields.Field[] fields = Civil.Airfields.Near(a * CellSize, b * CellSize, CellSize);
            float strict = Mathf.Clamp(TdConfig.TreeClearance.Value, 0f, 3f);
            if (strict <= 0f) fields = null;
            Civil.Villages villages = Civil.Villages.Known;
            Civil.Farms farms = Civil.Farms.Shown;
            bool farmed = farms.Touches(a * CellSize - 2f, b * CellSize - 2f, CellSize + 4f);
            if (farmed) Farmland(farms, a, b, perHectare, fields, strict, trees);
            if (!Town(villages, a, b, climate, fields, strict, trees))
            {
                cell.Climate = false;
                cell.Trees = new Tree[0];
                return cell;
            }
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                long gx = (long)a * n + i, gz = (long)b * n + j;
                float luck = RiverCurrent.Hash(gx, gz, 81);
                float x = (a * CellSize) + (i + 0.1f + 0.8f * RiverCurrent.Hash(gx, gz, 82)) * step, z = (b * CellSize) + (j + 0.1f + 0.8f * RiverCurrent.Hash(gx, gz, 83)) * step;
                float h = ground.Height(x, z);
                if (!(h > 1.5f) || Civil.Airfields.Level(x, z) || Civil.Roads.On(x, z, 4f) || Civil.Roads.Net.OnPad(x, z) || villages.UnderLine(x, z)) continue;
                // Some trees in the gardens, the wood around them.
                float house = villages.Distance(x, z);
                if (house < 5f || house < Civil.Villages.Far && RiverCurrent.Hash(gx, gz, 106) > 0.12f + 0.88f * Biomes.Smooth(18f, Civil.Villages.Far, house)) continue;
                // Nothing wild in the fields; between them hedges of what grows there.
                float inside = -Civil.Farms.Beyond;
                Civil.Farms.Field sown = farmed ? farms.At(x, z, out inside) : null;
                if (sown != null && inside > -1.5f)
                {
                    if (!Wild(sown, x, z, h)) continue;
                    inside = -20f;
                }
                float sx = (ground.Height(x + 6f, z) - ground.Height(x - 6f, z)) / 12f, sz = (ground.Height(x, z + 6f) - ground.Height(x, z - 6f)) / 12f;
                float slope = Mathf.Sqrt(sx * sx + sz * sz);
                Biomes.Climate c;
                if (!climate.At(x, z, sx, sz, out c))
                {
                    cell.Climate = false;
                    cell.Trees = new Tree[0];
                    return cell;
                }
                Growth g = Biomes.Grow(c, h);
                // Closed woods where most of the land is wooded, loose ones where it is dry; a few trees alone in the open grass.
                // Beside rivers and lakes the ground is wet whatever the rain: woods along the banks.
                float above = h - WaterAt(x, z);
                if (above < 0.5f) continue;
                if (above < h - 0.01f && above < 7f && g.Temp > 4f)
                {
                    float bank = 0.8f * (1f - Biomes.Smooth(4f, 7f, above)) * (1f - g.Snow);
                    if (bank > g.Trees)
                    {
                        g.Trees = bank;
                        g.Dry = Mathf.Min(g.Dry, 0.9f);
                    }
                }
                // Rocks on steep and bare ground, a few anywhere.
                if (RiverCurrent.Hash(gx, gz, 89) < (0.004f + 0.05f * Biomes.Smooth(0.3f, 0.9f, slope) + 0.02f * (1f - g.Grass)) * Mathf.Clamp(perHectare / 40f, 0.25f, 2f))
                {
                    Tree stone = new Tree
                    {
                        X = x, Y = h, Z = z, Turn = RiverCurrent.Hash(gx, gz, 90) * 6.2831853f, Size = RiverCurrent.Hash(gx, gz, 91), Kind = (byte)TreeKind.Rock,
                        Pick = (byte)(RiverCurrent.Hash(gx, gz, 87) * 255.99f),
                    };
                    if (fields == null || tall(stone) * strict <= Civil.Clearance.Room(fields, x, z, h)) trees.Add(stone);
                    continue;
                }
                float chance = Mathf.Max(Biomes.Wooded(x, z, g.Trees) * (0.3f + 0.7f * Mathf.Min(g.Trees * 1.5f, 1f)), 0.035f * Mathf.Min(g.Trees * 4f, 1f));
                if (inside > -14f) chance = Mathf.Max(chance, 0.3f * Mathf.Min(1f, 1.5f * g.Trees) * (Biomes.Wooded(x + 900f, z, 0.5f) > 0.5f ? 1f : 0.25f));
                // Bushes between the trees, down to the semi-desert.
                bool shrub = luck >= chance;
                float bushes = chance + 0.07f * g.Grass * Biomes.Smooth(0.7f, 1.6f, g.Dry);
                bool cactus = shrub && luck >= bushes;
                // Cacti where it is warm and dry, hardly any in the barest deserts.
                if (cactus && luck >= bushes + 0.05f * Biomes.Smooth(1.8f, 3.2f, g.Dry) * (1f - 0.9f * Biomes.Smooth(10f, 25f, g.Dry)) * Biomes.Smooth(11f, 17f, g.Temp)) continue;
                if (RiverCurrent.Hash(gx, gz, 88) < Biomes.Smooth(0.6f, 1.1f, slope)) continue;
                TreeKind kind = cactus ? TreeKind.Cactus : shrub ? TreeKind.Bush : KindAt(g, c, RiverCurrent.Hash(gx, gz, 84), h);
                if (kind == TreeKind.Bush) kind = ShrubAt(g, Biomes.Wooded(x, z, g.Trees), RiverCurrent.Hash(gx, gz, 92));
                // Smaller towards the limits of where trees grow.
                float size = RiverCurrent.Hash(gx, gz, 85) * (0.35f + 0.65f * Mathf.Min(g.Trees * 1.4f, 1f));
                Tree tree = new Tree
                {
                    X = x, Y = h - 0.15f - 0.5f * Mathf.Min(slope, 1f), Z = z, Turn = RiverCurrent.Hash(gx, gz, 86) * 6.2831853f, Size = size, Kind = (byte)kind,
                    Pick = (byte)(RiverCurrent.Hash(gx, gz, 87) * 255.99f),
                };
                if (fields != null && !Fits(ref tree, Civil.Clearance.Room(fields, x, z, h), strict, RiverCurrent.Hash(gx, gz, 103), RiverCurrent.Hash(gx, gz, 104))) continue;
                trees.Add(tree);
            }
            cell.Trees = trees.ToArray();
            return cell;
        }

        // ---- in the towns --------------------------------------------------------------------------------------------------------------------------------

        // The trees along streets, in parks, gardens and graveyards. False: the climate is not known yet.
        private bool Town(Civil.Villages villages, int a, int b, Biomes.Reader climate, Civil.Airfields.Field[] fields, float strict, List<Tree> trees)
        {
            List<Civil.Streets.Tree> all = Civil.Streets.Trees(Civil.Roads.Net, villages, a * CellSize, b * CellSize, CellSize);
            if (all == null) return true;
            foreach (Civil.Streets.Tree t in all)
            {
                float h = ground.Height(t.X, t.Z);
                bool street = t.Where == Civil.Streets.Place.Street;
                if (!(h > 0.6f) || h - WaterAt(t.X, t.Z) < 0.4f || Civil.Airfields.Level(t.X, t.Z) || villages.Clear(t.X, t.Z) < (street ? 1.4f : 2f)) continue;
                if (street ? t.Road - h > 1.5f : Civil.Roads.Paved(t.X, t.Z, 1f)) continue;       // on a bridge; in the way
                if (!climate.At(t.X, t.Z, 0f, 0f, out Biomes.Climate c)) return false;
                Growth g = Biomes.Grow(c, h);
                if (g.Temp < -3f) continue;
                TreeKind kind = Chosen(g, c, t, h);
                Tree tree = new Tree { X = t.X, Y = h - 0.12f, Z = t.Z, Turn = 6.2831853f * t.Other, Size = t.Size, Kind = (byte)kind, Pick = (byte)((street ? t.Luck : t.Other) * 255.99f) };
                if (kind == TreeKind.Palm) tree.Pick = 0;       // single ones
                if (fields != null && !Fits(ref tree, Civil.Clearance.Room(fields, t.X, t.Z, h), strict, t.Other, t.Luck)) continue;
                trees.Add(tree);
            }
            return true;
        }

        private static TreeKind Chosen(Growth g, Biomes.Climate c, Civil.Streets.Tree t, float h)
        {
            float luck = t.Luck;
            bool hot = g.Temp > 19f, dry = g.Dry > 1.5f && g.Temp > 12f;
            switch (t.Where)
            {
                case Civil.Streets.Place.Street:
                    if (g.Temp < 2f) return TreeKind.Conifer;
                    if (hot) return luck < 0.6f ? TreeKind.Palm : TreeKind.Broadleaf;
                    if (dry) return luck < 0.35f ? TreeKind.Palm : luck < 0.6f ? TreeKind.Olive : TreeKind.Broadleaf;
                    return g.Temp > 10f && luck < 0.2f ? TreeKind.Cypress : TreeKind.Broadleaf;
                case Civil.Streets.Place.Garden:
                    if (g.Temp < 3f) return TreeKind.Conifer;
                    if (hot) return luck < 0.5f ? TreeKind.Palm : TreeKind.Fruit;
                    if (dry) return luck < 0.6f ? TreeKind.Olive : TreeKind.Cypress;
                    return luck < 0.5f ? TreeKind.Fruit : luck < 0.85f ? TreeKind.Broadleaf : TreeKind.Conifer;
                case Civil.Streets.Place.Graves:
                    return g.Temp > 9f ? TreeKind.Cypress : TreeKind.Conifer;
                default:
                    TreeKind k = KindAt(g, c, 0.89f * luck, h);
                    return k == TreeKind.Bush || k == TreeKind.Dead || k == TreeKind.Jungle || k == TreeKind.Gnarled ? TreeKind.Broadleaf : k;
            }
        }

        // ---- farmland --------------------------------------------------------------------------------------------------------------------------------

        // What stands in the fields of the square: trees in rows, cattle and their troughs, bales.
        private void Farmland(Civil.Farms farms, int a, int b, float perHectare, Civil.Airfields.Field[] fields, float strict, List<Tree> trees)
        {
            float x0 = a * CellSize, z0 = b * CellSize;
            List<Civil.Farms.Field> all = farms.In(x0, z0, CellSize);
            if (all == null) return;
            foreach (Civil.Farms.Field f in all)
                switch (f.Crop)
                {
                    case Civil.Crop.Orchard: case Civil.Crop.Olives: case Civil.Crop.Palms:
                        Orchard(farms, f, x0, z0, perHectare, fields, strict, trees);
                        break;
                    case Civil.Crop.Pasture:
                        Cattle(farms, f, x0, z0, trees);
                        break;
                    case Civil.Crop.Hay:
                        Bales(farms, f, x0, z0, trees);
                        break;
                }
        }

        private static int Seed(Civil.Farms.Field f) => (int)(f.Luck * 1e6f);

        // Its row and place in the row, from the field's middle: the same whichever square asks.
        private void Orchard(Civil.Farms farms, Civil.Farms.Field f, float x0, float z0, float perHectare, Civil.Airfields.Field[] fields, float strict, List<Tree> trees)
        {
            const float rows = Civil.Farms.Trees;
            float along = perHectare >= 90f ? 8f : perHectare >= 45f ? 11f : 16f;
            int every = perHectare >= 45f ? 1 : 2, seed = Seed(f);
            TreeKind kind = f.Crop == Civil.Crop.Orchard ? TreeKind.Fruit : f.Crop == Civil.Crop.Olives ? TreeKind.Olive : TreeKind.Palm;
            f.Row(x0 + 0.5f * CellSize, z0 + 0.5f * CellSize, out float ca, out float cr);
            float reach = 0.71f * CellSize;
            for (int r = Mathf.CeilToInt(Mathf.Max(cr - reach, -f.Radius) / rows - 0.5f); r <= Mathf.Min(cr + reach, f.Radius) / rows - 0.5f; r++)
            {
                if (every > 1 && (r & 1) != 0) continue;
                for (int k = Mathf.CeilToInt(Mathf.Max(ca - reach, -f.Radius) / along); k <= Mathf.Min(ca + reach, f.Radius) / along; k++)
                {
                    f.Place((k + 0.5f * ((r / every) & 1)) * along, (r + 0.5f) * rows, out float x, out float z);
                    if (x < x0 || z < z0 || x >= x0 + CellSize || z >= z0 + CellSize || f.Depth(x, z) < 3f) continue;
                    long kr = r + 100000L * seed;
                    if (RiverCurrent.Hash(k, kr, 151) > 0.95f || !Open(f, x, z, 4f, out float h)) continue;
                    Tree t = new Tree { X = x + RiverCurrent.Hash(k, kr, 152) - 0.5f, Y = h - 0.05f, Z = z + RiverCurrent.Hash(k, kr, 153) - 0.5f, Turn = RiverCurrent.Hash(k, kr, 154) * 6.2831853f,
                                        Size = 0.25f + 0.5f * f.Luck + 0.25f * RiverCurrent.Hash(k, kr, 155), Kind = (byte)kind, Pick = (byte)(RiverCurrent.Hash(k, kr, 156) * 255.99f) };
                    if (kind == TreeKind.Palm) t.Pick = 0;       // single ones
                    if (fields != null && !Fits(ref t, Civil.Clearance.Room(fields, x, z, h), strict, RiverCurrent.Hash(k, kr, 157), RiverCurrent.Hash(k, kr, 158))) continue;
                    trees.Add(t);
                }
            }
        }

        // Dry, without road or house, and nearly level.
        private bool Open(Civil.Farms.Field f, float x, float z, float room, out float h)
        {
            h = ground.Height(x, z);
            return h > 1f && !Civil.Roads.On(x, z, room) && Civil.Villages.Known.Distance(x, z) > room + 2f && !Civil.Airfields.Level(x, z) && h - WaterAt(x, z) > 0.6f && !Wild(f, x, z, h);
        }

        // Ground in a field that is not farmed: beside a river, or too steep for what grows there (as in FieldMesh).
        private bool Wild(Civil.Farms.Field f, float x, float z, float h)
        {
            if (Bank(x, z, h)) return true;
            float sx = (ground.Height(x + 15f, z) - ground.Height(x - 15f, z)) / 30f, sz = (ground.Height(x, z + 15f) - ground.Height(x, z - 15f)) / 30f, most = Civil.Farms.Steep[(int)f.Crop];
            return sx * sx + sz * sz > most * most;
        }

        // The strip along a river that no field takes: wild plants stand there.
        private bool Bank(float x, float z, float h)
        {
            float w = ground is StreamField f ? f.FineWater(x, z) : float.NaN;
            return float.IsNaN(w) ? rivers.FromRivers(x, z) < Civil.Fields.BankRoom : h - w < 0.4f;
        }

        // A herd or two, most of it grazing the same way.
        private void Cattle(Civil.Farms farms, Civil.Farms.Field f, float x0, float z0, List<Tree> trees)
        {
            int seed = Seed(f);
            float H(int k, int salt) => RiverCurrent.Hash(k, seed, salt);
            bool Mine(float x, float z) => x >= x0 && z >= z0 && x < x0 + CellSize && z < z0 + CellSize;
            int count = Mathf.Clamp(Mathf.RoundToInt(f.Area / 10000f * (0.4f + 0.6f * H(0, 161))), 4, 60);
            if (H(1, 161) > 0.9f) count = 0;            // empty now
            int herds = 1 + count / 25;
            int hide = Mathf.Min((int)(H(2, 161) * Civil.FarmThings.Hides), Civil.FarmThings.Hides - 1);
            const int models = Civil.FarmThings.Hides * Civil.FarmThings.Poses;
            for (int k = 0; k < count; k++)
            {
                int herd = k % herds;
                float ang = 6.2831853f * H(herd, 162), far = 0.55f * f.Radius * H(herd, 163), wide = Mathf.Min(0.3f * f.Radius, 14f + 3.5f * Mathf.Sqrt(count / (float)herds));
                float u = 6.2831853f * H(k, 164), d = wide * Mathf.Sqrt(H(k, 165)) * (H(k, 166) > 0.85f ? 2f : 1f);
                float x = f.X + far * Mathf.Cos(ang) + d * Mathf.Cos(u), z = f.Z + far * Mathf.Sin(ang) + d * Mathf.Sin(u);
                if (!Mine(x, z) || f.Depth(x, z) < 4f || !Open(f, x, z, 3f, out float h)) continue;
                int pose = H(k, 167) < 0.65f ? 1 : 0, own = H(k, 168) < 0.12f ? (hide + 1) % Civil.FarmThings.Hides : hide;
                trees.Add(new Tree { X = x, Y = h - 0.03f, Z = z, Turn = 6.2831853f * H(herd, 169) + 2.6f * (H(k, 170) - 0.5f), Size = H(k, 171), Kind = (byte)TreeKind.Cow,
                                     Pick = (byte)((own * Civil.FarmThings.Poses + pose + 0.5f) * 256f / models) });
            }
            // The trough beside the fence.
            if (f.Px == null) return;
            int side = Mathf.Min((int)(H(3, 161) * f.Px.Length), f.Px.Length - 1), next = (side + 1) % f.Px.Length;
            float ux = f.Px[next] - f.Px[side], uz = f.Pz[next] - f.Pz[side], l = Mathf.Sqrt(ux * ux + uz * uz), tx = f.X + 0.5f * (f.Px[side] + f.Px[next]) - uz / l * 3f, tz = f.Z + 0.5f * (f.Pz[side] + f.Pz[next]) + ux / l * 3f;
            if (Mine(tx, tz) && f.Depth(tx, tz) > 1f && Open(f, tx, tz, 2f, out float y)) trees.Add(new Tree { X = tx, Y = y - 0.05f, Z = tz, Turn = Mathf.Atan2(ux, uz), Kind = (byte)TreeKind.Trough });
        }

        // Round bales left in lines on most mown fields.
        private void Bales(Civil.Farms farms, Civil.Farms.Field f, float x0, float z0, List<Tree> trees)
        {
            int seed = Seed(f);
            if (f.Luck < 0.3f) return;
            const float rows = 24f, along = 38f;
            f.Row(x0 + 0.5f * CellSize, z0 + 0.5f * CellSize, out float ca, out float cr);
            float reach = 0.71f * CellSize;
            for (int r = Mathf.CeilToInt(Mathf.Max(cr - reach, -f.Radius) / rows); r <= Mathf.Min(cr + reach, f.Radius) / rows; r++)
            for (int k = Mathf.CeilToInt(Mathf.Max(ca - reach, -f.Radius) / along); k <= Mathf.Min(ca + reach, f.Radius) / along; k++)
            {
                long kr = r + 100000L * seed;
                f.Place((k + 0.8f * (RiverCurrent.Hash(k, kr, 172) - 0.5f)) * along, r * rows + 1.5f, out float x, out float z);
                if (x < x0 || z < z0 || x >= x0 + CellSize || z >= z0 + CellSize || f.Depth(x, z) < 5f || !Open(f, x, z, 3f, out float h)) continue;
                trees.Add(new Tree { X = x, Y = h - 0.03f, Z = z, Turn = Mathf.Atan2(f.SinH, f.CosH) + 0.5f * (RiverCurrent.Hash(k, kr, 173) - 0.5f), Size = RiverCurrent.Hash(k, kr, 174), Kind = (byte)TreeKind.Bale });
            }
        }

        // The plants of a crop near the camera, and how far apart its rows are (0: sown without rows to be seen). False: nothing of its own stands there.
        private static bool Standing(Civil.Crop crop, out TreeKind kind, out float rows)
        {
            rows = 0f;
            kind = TreeKind.Tuft;
            switch (crop)
            {
                case Civil.Crop.Wheat: kind = TreeKind.WheatPlant; return true;
                case Civil.Crop.Rice: kind = TreeKind.RicePlant; return true;
                case Civil.Crop.Rapeseed: kind = TreeKind.RapePlant; return true;
                case Civil.Crop.Maize: kind = TreeKind.MaizePlant; rows = 24f / 32f; return true;
                case Civil.Crop.Sunflowers: kind = TreeKind.SunflowerPlant; rows = 24f / 32f; return true;
                case Civil.Crop.Soy: kind = TreeKind.SoyPlant; rows = 0.5f; return true;
                case Civil.Crop.Cotton: kind = TreeKind.CottonPlant; rows = 24f / 26f; return true;
                case Civil.Crop.Vegetables: kind = TreeKind.VegetablePlant; rows = 1.5f; return true;
                case Civil.Crop.Cane: kind = TreeKind.CanePlant; rows = 1.5f; return true;
                case Civil.Crop.Bananas: kind = TreeKind.BananaRow; rows = 3f; return true;
                default: return false;
            }
        }

        // Under the surfaces an airfield keeps free: the tree as it is, a young one, or a bush in its place. False: nothing.
        private bool Fits(ref Tree t, float room, float strict, float luck, float other)
        {
            if (room >= Civil.Clearance.Free) return true;
            float counts = Civil.Clearance.Counts(1f, t.X, t.Z, luck) * strict;
            if (tall(t) * counts <= room) return true;
            t.Size *= 0.6f * other;
            if (other > 0.35f && tall(t) * counts <= room) return true;
            if (other > 0.45f) return false;
            t.Kind = (byte)TreeKind.Bush;
            t.Size = other;
            return tall(t) * counts <= room;
        }

        // What grows low between the trees: bananas in the hot rain forest, ferns under humid woods, agaves where it is dry and warm.
        private static TreeKind ShrubAt(Growth g, float wooded, float luck)
        {
            if (g.Temp > 20f && g.Dry < 0.9f && luck < 0.4f) return TreeKind.Banana;
            if (g.Temp > 4f && g.Dry < 0.9f && wooded > 0.5f && luck < 0.75f) return TreeKind.Fern;
            if (g.Temp > 12f && g.Dry > 1.8f && luck < 0.45f) return TreeKind.DesertPlant;
            return TreeKind.Bush;
        }

        // Grass, reeds and flowers of square (a, b) of CoverSize: perSquareMetre where the ground is all grass.
        public Cell PlantCover(int a, int b, float perSquareMetre)
        {
            Cell cell = new Cell { Climate = true };
            Biomes.Reader climate = new Biomes.Reader(biomes);
            List<Tree> cover = new List<Tree>();
            int n = Mathf.Clamp(Mathf.RoundToInt(CoverSize * Mathf.Sqrt(Mathf.Max(perSquareMetre, 0.01f))), 2, 400);
            float step = CoverSize / n;
            Civil.Airfields.Field[] fields = Civil.Airfields.Near(a * CoverSize, b * CoverSize, CoverSize);
            if (TdConfig.TreeClearance.Value <= 0f) fields = null;
            Civil.Villages villages = Civil.Villages.Known;
            Civil.Farms farms = Civil.Farms.Shown;
            bool farmed = farms.Touches(a * CoverSize - 2f, b * CoverSize - 2f, CoverSize + 4f);
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                long gx = (long)a * n + i, gz = (long)b * n + j;
                float x = a * CoverSize + (i + RiverCurrent.Hash(gx, gz, 93)) * step, z = b * CoverSize + (j + RiverCurrent.Hash(gx, gz, 94)) * step;
                float h = ground.Height(x, z);
                if (!(h > 0.6f) || Civil.Roads.On(x, z, 0.8f) || Civil.Roads.Paved(x, z, 0.3f) || villages.Distance(x, z) < 0.4f) continue;
                float shorter = 1f;
                bool bare = false, picked = false;     // picked: the farmer took the stones away
                if (farmed)
                {
                    Civil.Farms.Field f = farms.At(x, z, out float inside);
                    if (f != null && inside > -0.3f && !Wild(f, x, z, h))
                    {
                        if (Standing(f.Crop, out TreeKind plant, out float rows))
                        {
                            Sown(f, plant, rows, x, z, gx, gz, perSquareMetre, cover);
                            continue;
                        }
                        if (f.Crop == Civil.Crop.Ploughed || f.Crop == Civil.Crop.Vines) continue;
                        shorter = f.Crop == Civil.Crop.Hay ? 0f : 0.35f;       // mown or grazed
                        bare = true;
                        picked = f.Crop != Civil.Crop.Pasture;
                    }
                }
                Civil.Airfields.Field field = Civil.Airfields.At(x, z);   // mown grass there, up to the pavement
                if (field != null && field.Built(x, z, 0.7f)) continue;
                float sx = (ground.Height(x + 3f, z) - ground.Height(x - 3f, z)) / 6f, sz = (ground.Height(x, z + 3f) - ground.Height(x, z - 3f)) / 6f;
                Biomes.Climate c;
                if (!climate.At(x, z, sx, sz, out c))
                {
                    cell.Climate = false;
                    cell.Trees = new Tree[0];
                    return cell;
                }
                Growth g = Biomes.Grow(c, h);
                float above = h - WaterAt(x, z), luck = RiverCurrent.Hash(gx, gz, 95), kind = RiverCurrent.Hash(gx, gz, 96);
                if (above < 0.15f) continue;
                // Small stones, more of them on bare and steep ground.
                if (!picked && RiverCurrent.Hash(gx, gz, 105) < 0.012f + 0.03f * (1f - g.Grass) + 0.03f * Biomes.Smooth(0.3f, 0.9f, Mathf.Sqrt(sx * sx + sz * sz)))
                {
                    if (field == null || !field.Built(x, z, 8f))
                        cover.Add(new Tree { X = x, Y = h, Z = z, Turn = RiverCurrent.Hash(gx, gz, 99) * 6.2831853f, Size = Mathf.Pow(RiverCurrent.Hash(gx, gz, 100), 2f), Kind = (byte)TreeKind.Pebble });
                    continue;
                }
                float wooded = Biomes.Wooded(x, z, g.Trees);
                if (fields != null) wooded *= Civil.Clearance.Wood(Civil.Clearance.Room(fields, x, z, h), x, z);
                // Reeds at the water's edge, thinning out up to 1.3 m above it.
                bool shore = above < h - 0.01f && g.Temp > 3f && RiverCurrent.Hash(gx, gz, 102) < 1f - Biomes.Smooth(0.3f, 1.3f, above);
                // Grass thins out under closed woods; patches of it, not an even lawn.
                float chance = shore ? 0.8f : g.Grass * (1f - 0.75f * wooded) * (0.35f + 0.65f * RiverCurrent.Noise(x / 23.0, z / 23.0, 97));
                if (luck >= chance) continue;
                TreeKind what = shore ? TreeKind.Reed
                    : g.Temp > 4f && g.Temp < 24f && g.Dry < 1.5f && kind < 0.14f * RiverCurrent.Noise(x / 40.0, z / 40.0, 98) * 2f ? TreeKind.Flower
                    : kind > 0.96f && field == null && !bare ? TreeKind.Shrub : TreeKind.Tuft;
                cover.Add(new Tree
                {
                    X = x, Y = h - (field == null && shorter == 1f ? 0.05f : 0.3f), Z = z, Turn = RiverCurrent.Hash(gx, gz, 99) * 6.2831853f, Size = RiverCurrent.Hash(gx, gz, 100) * (0.4f + 0.6f * Mathf.Min(g.Grass * 1.3f, 1f)) * shorter,
                    Kind = (byte)what, Pick = (byte)(RiverCurrent.Hash(gx, gz, 101) * 255.99f),
                });
            }
            cell.Trees = cover.ToArray();
            return cell;
        }

        // Two plants (or bunches of them) for a tuft of grass, in the rows of the picture on the ground.
        private void Sown(Civil.Farms.Field f, TreeKind plant, float rows, float x, float z, long gx, long gz, float perSquareMetre, List<Tree> cover)
        {
            bool banana = plant == TreeKind.BananaRow;
            for (int n = 0; n < 2; n++)
            {
                if (banana && (n > 0 || RiverCurrent.Hash(gx, gz, 181) * perSquareMetre > 0.08f)) return;
                f.Row(x + 1.4f * n * (RiverCurrent.Hash(gx, gz, 182) - 0.5f), z + 1.4f * n * (RiverCurrent.Hash(gx, gz, 183) - 0.5f), out float along, out float across);
                if (rows > 0f) across = (Mathf.Floor(across / rows) + 0.5f) * rows + 0.08f * (RiverCurrent.Hash(gx, gz, 184 + n) - 0.5f);
                f.Place(along, across, out float px, out float pz);
                if (f.Depth(px, pz) < (banana ? 1.5f : 0.35f) || Civil.Roads.On(px, pz, 3.4f) || Civil.Villages.Known.Distance(px, pz) < 7.4f || Civil.Airfields.Level(px, pz)) continue;
                float h = ground.Height(px, pz);
                if (h - WaterAt(px, pz) < 0.6f || Bank(px, pz, h)) continue;
                cover.Add(new Tree { X = px, Y = h - 0.05f, Z = pz, Turn = RiverCurrent.Hash(gx, gz, 186 + n) * 6.2831853f, Size = 0.35f * f.Luck + 0.65f * RiverCurrent.Hash(gx, gz, 188 + n), Kind = (byte)plant });
            }
        }

        private static TreeKind KindAt(Growth g, Biomes.Climate c, float luck, float h)
        {
            if (luck > 0.985f) return TreeKind.Dead;
            if (luck > 0.9f) return TreeKind.Bush;
            luck /= 0.9f;
            // Mangroves along hot shores; the same great trees stand out of the rain forest here and there.
            if (g.Temp > 19f && g.Dry < 2f && h < 5f && luck < 0.45f) return TreeKind.Jungle;
            if (g.Temp > 20f && g.Dry < 0.8f && luck > 0.97f) return TreeKind.Jungle;
            if (g.Temp > 20f && h < 40f && g.Dry < 2f && luck < 0.35f) return TreeKind.Palm;
            // Flat-topped trees in the hot grasslands, some old gnarled ones among them.
            float savanna = 0.8f * Biomes.Smooth(0.9f, 1.3f, g.Dry) * Biomes.Smooth(15f, 19f, g.Temp);
            if (luck < savanna) return luck < 0.12f * savanna ? TreeKind.Gnarled : TreeKind.Umbrella;
            // Narrow upright trees where it is mild and a little dry.
            if (g.Temp > 10f && g.Temp < 18f && g.Dry > 0.8f && g.Dry < 1.8f && luck > 0.85f) return TreeKind.Cypress;
            // Conifers where it is cold, and some in dry mild places.
            float conifers = 1f - Biomes.Smooth(3f, 13f, g.Temp);
            conifers = Mathf.Max(conifers, 0.35f * Biomes.Smooth(1f, 1.8f, g.Dry) * (1f - Biomes.Smooth(14f, 19f, g.Temp)));
            return luck < conifers ? TreeKind.Conifer : TreeKind.Broadleaf;
        }

        // ---- water (the blocks' 30 m levels with every river) ----

        private float WaterAt(float x, float z)
        {
            int bi, bj;
            BlockTerrain.BlockOf(x, z, out bi, out bj);
            long key = ((long)bi << 32) ^ (uint)bj;
            float[] w;
            if (!levels.TryGetValue(key, out w)) w = levels.GetOrAdd(key, ReadLevels(bi, bj));
            if (w.Length == 0) return 0f;
            float s = BlockTerrain.Spacing, row = -z / s - (bi * BlockTerrain.Block - BlockTerrain.Block / 2), col = x / s - (bj * BlockTerrain.Block - BlockTerrain.Block / 2);
            int i = Mathf.Clamp((int)row, 0, BlockTerrain.Block - 1), j = Mathf.Clamp((int)col, 0, BlockTerrain.Block - 1), k = i * BlockTerrain.Samples + j;
            float a = row - i, b = col - j;
            float top = w[k] + (w[k + 1] - w[k]) * b, low = w[k + BlockTerrain.Samples] + (w[k + BlockTerrain.Samples + 1] - w[k + BlockTerrain.Samples]) * b;
            return top + (low - top) * a;
        }

        private float[] ReadLevels(int bi, int bj)
        {
            try
            {
                foreach (string kind in new[] { "w_", "v_" })
                {
                    string path = Path.Combine(blocks, kind + bi + "_" + bj + ".f32");
                    if (!File.Exists(path)) continue;
                    byte[] data = Buffers.ReadFile(path);
                    int n = BlockTerrain.Samples * BlockTerrain.Samples;
                    float[] w = data.Length == n * 4 ? new float[n] : new float[0];
                    if (w.Length > 0) Buffer.BlockCopy(data, 0, w, 0, data.Length);
                    Buffers.ReturnBytes(data);
                    return w;
                }
            }
            catch (Exception e)
            {
                Log.Warn("[TREES] reading the water of block (" + bi + "," + bj + "): " + e.Message);
            }
            return new float[0];
        }

        // Keeps the water of the blocks near p.
        public void Trim(Vector2 p, float radius)
        {
            float size = BlockTerrain.Block * BlockTerrain.Spacing;
            foreach (long key in levels.Keys)
            {
                float x = (int)(uint)key * size, z = -(int)(key >> 32) * size;
                float[] gone;
                if (Mathf.Abs(x - p.x) > radius + size || Mathf.Abs(z - p.y) > radius + size) levels.TryRemove(key, out gone);
            }
        }
    }
}
