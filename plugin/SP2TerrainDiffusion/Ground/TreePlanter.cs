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
        private readonly Func<Tree, float> tall;    // m of a tree over the ground, as it is drawn
        private readonly ConcurrentDictionary<long, float[]> levels = new ConcurrentDictionary<long, float[]>();   // water of the blocks; empty: only the sea

        public TreePlanter(Biomes biomes, IHeightField ground, string worldFolder, Func<Tree, float> tall)
        {
            this.tall = tall;
            this.biomes = biomes;
            this.ground = ground;
            blocks = Path.Combine(worldFolder, "blocks");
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
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                long gx = (long)a * n + i, gz = (long)b * n + j;
                float luck = RiverCurrent.Hash(gx, gz, 81);
                float x = (a * CellSize) + (i + 0.1f + 0.8f * RiverCurrent.Hash(gx, gz, 82)) * step, z = (b * CellSize) + (j + 0.1f + 0.8f * RiverCurrent.Hash(gx, gz, 83)) * step;
                float h = ground.Height(x, z);
                if (!(h > 1.5f) || Civil.Airfields.Level(x, z) || Civil.Roads.On(x, z, 4f)) continue;
                // Some trees in the gardens, the wood around them.
                float house = villages.Distance(x, z);
                if (house < 5f || house < Civil.Villages.Far && RiverCurrent.Hash(gx, gz, 106) > 0.12f + 0.88f * Biomes.Smooth(18f, Civil.Villages.Far, house)) continue;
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
            for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                long gx = (long)a * n + i, gz = (long)b * n + j;
                float x = a * CoverSize + (i + RiverCurrent.Hash(gx, gz, 93)) * step, z = b * CoverSize + (j + RiverCurrent.Hash(gx, gz, 94)) * step;
                float h = ground.Height(x, z);
                if (!(h > 0.6f) || Civil.Roads.On(x, z, 0.8f) || villages.Distance(x, z) < 0.4f) continue;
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
                if (RiverCurrent.Hash(gx, gz, 105) < 0.012f + 0.03f * (1f - g.Grass) + 0.03f * Biomes.Smooth(0.3f, 0.9f, Mathf.Sqrt(sx * sx + sz * sz)))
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
                    : kind > 0.96f && field == null ? TreeKind.Shrub : TreeKind.Tuft;
                cover.Add(new Tree
                {
                    X = x, Y = h - (field == null ? 0.05f : 0.3f), Z = z, Turn = RiverCurrent.Hash(gx, gz, 99) * 6.2831853f, Size = RiverCurrent.Hash(gx, gz, 100) * (0.4f + 0.6f * Mathf.Min(g.Grass * 1.3f, 1f)),
                    Kind = (byte)what, Pick = (byte)(RiverCurrent.Hash(gx, gz, 101) * 255.99f),
                });
            }
            cell.Trees = cover.ToArray();
            return cell;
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
