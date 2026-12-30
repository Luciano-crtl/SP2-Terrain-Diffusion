using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // Ground height at an absolute position (metres). Must be safe to call from any thread.
    internal interface IHeightField
    {
        float Height(float x, float z);

        string Describe { get; }
    }

    // The generator's raw output, read from the world's block files (written by the server, server/sp2td/blocks.py):
    // a block is 513² float32 samples Spacing apart (30 m x the world's horizontal scale), little-endian, row-major with the north row
    // first. Block (bi, bj) starts at native pixel (bi*512 - 256, bj*512 - 256); pixel (i, j) is at X = j*Spacing, Z = -i*Spacing.
    // Neighbouring blocks share their edge row/column. Blocks on disk are only used when blocks\key.json is this world's (seed and
    // generation key: P6 settings and reserved zones), re-checked every second (the server rewrites it when it opens the world).
    // Blocks come from disk on first use (any thread) or from the server (Put); a missing block reads as MissingHeight.
    internal sealed class BlockTerrain : IHeightField
    {
        public const int Block = 512;
        public const int Samples = Block + 1;
        public const float NativeSpacing = 30f;

        // Metres between samples in the current world (30 m x its horizontal scale). Set when a flight with generated ground begins.
        public static float Spacing { get; private set; } = NativeSpacing;

        public static void UseScale(float horizontalScale)
        {
            Spacing = NativeSpacing * Mathf.Clamp(horizontalScale, 0.25f, 4f);
        }
        public const string Format = "raw1";
        public const float MissingHeight = -30f;   // under the sea: the wind sees sea level, and no tile is built over it

        private static readonly float[] Absent = new float[0];

        private readonly string folder, worldFolder, genKey;
        private readonly ConcurrentDictionary<long, float[]> blocks = new ConcurrentDictionary<long, float[]>();
        private volatile bool diskOk;
        private long diskCheckedAt = long.MinValue;

        public int Seed { get; }

        public BlockTerrain(string worldFolder, int seed, string genKey)
        {
            this.worldFolder = worldFolder;
            folder = Path.Combine(worldFolder, "blocks");
            Seed = seed;
            this.genKey = genKey;
        }

        // The blocks on disk belong to this world as it is now (any thread; reads key.json at most once a second).
        public bool DiskOk()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = System.Threading.Interlocked.Read(ref diskCheckedAt);
            if (last == long.MinValue || now - last > System.Diagnostics.Stopwatch.Frequency)
            {
                string why = KeyProblem(worldFolder, Seed, genKey);
                bool ok = why == null;
                if (ok != diskOk || (last == long.MinValue && !ok))
                    Log.Info(ok ? "[STREAM] the blocks on disk match this world" : "[STREAM] blocks on disk not used: " + why);
                diskOk = ok;
                System.Threading.Interlocked.Exchange(ref diskCheckedAt, now);
            }
            return diskOk;
        }

        public string Describe => "generated blocks (seed " + Seed + ", " + Loaded + " in memory)";

        public int Loaded
        {
            get
            {
                int n = 0;
                foreach (KeyValuePair<long, float[]> kv in blocks)
                    if (kv.Value.Length > 0) n++;
                return n;
            }
        }

        // Null when the folder's blocks were made for this seed in this format (and, when genKey is given, these world settings and
        // reserved zones); otherwise why not.
        public static string KeyProblem(string worldFolder, int seed, string genKey)
        {
            string path = Path.Combine(worldFolder, "blocks", "key.json");
            if (!File.Exists(path)) return "no blocks yet";
            try
            {
                object key = MiniJson.Parse(File.ReadAllText(path));
                if (MiniJson.Str(key, "format", "") != Format) return "blocks of another format (" + MiniJson.Str(key, "format", "?") + ")";
                if ((int)MiniJson.Num(key, "block", 0) != Block) return "blocks of another size";
                if ((long)MiniJson.Num(key, "seed", long.MinValue) != seed) return "blocks of another seed";
                if (!string.IsNullOrEmpty(genKey) && MiniJson.Str(key, "client", "") != genKey) return "blocks of other world settings";
                return null;
            }
            catch (Exception e)
            {
                return "unreadable key.json (" + e.Message + ")";
            }
        }

        private static long Key(int bi, int bj)
        {
            return ((long)bi << 32) ^ (uint)bj;
        }

        public string PathOf(int bi, int bj)
        {
            return Path.Combine(folder, "b_" + bi + "_" + bj + ".f32");
        }

        // The block holding the sample cell around (x, z).
        public static void BlockOf(float x, float z, out int bi, out int bj)
        {
            int i = Mathf.FloorToInt(-z / Spacing);
            int j = Mathf.FloorToInt(x / Spacing);
            bi = FloorDiv(i + Block / 2, Block);
            bj = FloorDiv(j + Block / 2, Block);
        }

        private static int FloorDiv(int a, int b)
        {
            int q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) q--;
            return q;
        }

        // Loaded, or loadable from disk now.
        public bool Has(int bi, int bj)
        {
            return Get(bi, bj) != null;
        }

        // Forget a block that was missing so the next look reads the disk again (the server just wrote it).
        public void Forget(int bi, int bj)
        {
            float[] old;
            if (blocks.TryGetValue(Key(bi, bj), out old) && old.Length == 0) blocks.TryRemove(Key(bi, bj), out old);
        }

        public bool Put(int bi, int bj, byte[] data)
        {
            float[] values = Decode(data);
            if (values == null) return false;
            blocks[Key(bi, bj)] = values;
            return true;
        }

        private float[] Get(int bi, int bj)
        {
            long key = Key(bi, bj);
            float[] values;
            if (!blocks.TryGetValue(key, out values))
            {
                if (!DiskOk()) return null;   // stale blocks of other settings: not even remembered as missing
                values = Absent;
                try
                {
                    string path = PathOf(bi, bj);
                    if (File.Exists(path))
                    {
                        byte[] data = Buffers.ReadFile(path);
                        values = Decode(data) ?? Absent;
                        Buffers.ReturnBytes(data);
                    }
                }
                catch (Exception e)
                {
                    Log.Warn("[GROUND] reading block (" + bi + "," + bj + "): " + e.Message);
                }
                values = blocks.GetOrAdd(key, values);
            }
            return values.Length > 0 ? values : null;
        }

        // Worker threads: the block as the disk has it now, whatever is in memory. Null when it can't be read.
        public float[] ReadDisk(int bi, int bj)
        {
            try
            {
                string path = PathOf(bi, bj);
                return DiskOk() && File.Exists(path) ? Decode(File.ReadAllBytes(path)) : null;
            }
            catch (Exception e)
            {
                Log.Warn("[GROUND] reading block (" + bi + "," + bj + ") again: " + e.Message);
                return null;
            }
        }

        // Memory only (main thread safe): null when not loaded.
        public float[] Peek(int bi, int bj)
        {
            float[] values;
            return blocks.TryGetValue(Key(bi, bj), out values) && values.Length > 0 ? values : null;
        }

        // Memory, else disk (worker threads: reads a megabyte).
        public float[] GetIfOnDisk(int bi, int bj)
        {
            return Get(bi, bj);
        }

        public void PutValues(int bi, int bj, float[] values)
        {
            if (values != null && values.Length == Samples * Samples) blocks[Key(bi, bj)] = values;
        }

        public static float[] DecodeBytes(byte[] data)
        {
            return Decode(data);
        }

        // Keeps the blocks within keepRadius blocks of (bi, bj); forgets misses too, so a block written since is read again.
        public int TrimFar(int bi, int bj, int keepRadius)
        {
            int dropped = 0;
            foreach (long key in blocks.Keys)
            {
                int ki = (int)(key >> 32);
                int kj = (int)(uint)key;
                float[] v;
                if ((Math.Abs(ki - bi) > keepRadius || Math.Abs(kj - bj) > keepRadius) && blocks.TryRemove(key, out v) && v.Length > 0) dropped++;
            }
            return dropped;
        }

        // Bilinear on loaded blocks only; NaN where the block is not in memory.
        public float HeightInMemory(float x, float z, bool drawn = false)
        {
            double fi = -z / (double)Spacing;
            double fj = x / (double)Spacing;
            int i = (int)Math.Floor(fi);
            int j = (int)Math.Floor(fj);
            int bi = FloorDiv(i + Block / 2, Block);
            int bj = FloorDiv(j + Block / 2, Block);
            float[] b = Peek(bi, bj);
            if (b == null) return float.NaN;
            int li = i - (bi * Block - Block / 2);
            int lj = j - (bj * Block - Block / 2);
            float ti = (float)(fi - i);
            float tj = (float)(fj - j);
            int k = li * Samples + lj;
            if (drawn)   // the two triangles Unity makes of a square, split from its south-west to its north-east corner
                return ti + tj < 1f ? b[k] + (b[k + 1] - b[k]) * tj + (b[k + Samples] - b[k]) * ti
                                    : b[k + Samples + 1] + (b[k + Samples] - b[k + Samples + 1]) * (1f - tj) + (b[k + 1] - b[k + Samples + 1]) * (1f - ti);
            float top = b[k] + (b[k + 1] - b[k]) * tj;
            float bottom = b[k + Samples] + (b[k + Samples + 1] - b[k + Samples]) * tj;
            return top + (bottom - top) * ti;
        }

        private static float[] Decode(byte[] data)
        {
            if (data == null || data.Length != Samples * Samples * 4) return null;
            float[] values = new float[Samples * Samples];
            if (BitConverter.IsLittleEndian)
            {
                Buffer.BlockCopy(data, 0, values, 0, data.Length);
            }
            else
            {
                for (int k = 0; k < values.Length; k++)
                {
                    Array.Reverse(data, k * 4, 4);
                    values[k] = BitConverter.ToSingle(data, k * 4);
                }
            }
            return values;
        }

        // Bilinear between the four samples around (x, z).
        public float Height(float x, float z)
        {
            double fi = -z / (double)Spacing;
            double fj = x / (double)Spacing;
            int i = (int)Math.Floor(fi);
            int j = (int)Math.Floor(fj);
            int bi = FloorDiv(i + Block / 2, Block);
            int bj = FloorDiv(j + Block / 2, Block);
            float[] b = Get(bi, bj);
            if (b == null) return MissingHeight;
            int li = i - (bi * Block - Block / 2);   // 0..511: li + 1 is still inside the block (shared edge)
            int lj = j - (bj * Block - Block / 2);
            float ti = (float)(fi - i);
            float tj = (float)(fj - j);
            int k = li * Samples + lj;
            float top = b[k] + (b[k + 1] - b[k]) * tj;
            float bottom = b[k + Samples] + (b[k + Samples + 1] - b[k + Samples]) * tj;
            return top + (bottom - top) * ti;
        }

        // Blocks needed to sample the rectangle [x0, x1] x [z0, z1] that are not there.
        public void Missing(float x0, float z0, float x1, float z1, List<Vector2Int> into)
        {
            int bi0, bj0, bi1, bj1;
            BlockOf(x0, z1, out bi0, out bj0);   // north-west corner: smallest i, smallest j
            BlockOf(x1, z0, out bi1, out bj1);   // south-east corner
            for (int bi = bi0; bi <= bi1; bi++)
            for (int bj = bj0; bj <= bj1; bj++)
                if (!Has(bi, bj))
                {
                    Vector2Int b = new Vector2Int(bi, bj);
                    if (!into.Contains(b)) into.Add(b);
                }
        }
    }

    // Where a generated world starts: <world folder>\spawn.json, written by the server once it found flat land near the origin.
    internal sealed class SpawnInfo
    {
        public float X, Z, Height, Heading, Slope;
        public bool Water;
        public string Kind = "";

        // Null when there is none for this seed (not found yet, or made for another seed).
        public static SpawnInfo Read(WorldDefinition world, out string why)
        {
            string folder = WorldStore.FolderOf(world.Id);
            string path = Path.Combine(folder, "spawn.json");
            why = BlockTerrain.KeyProblem(folder, world.Seed, Addons.ReservedZones.GenerationKey(world));
            if (why != null) return null;
            if (!File.Exists(path))
            {
                why = "no start point found yet";
                return null;
            }
            try
            {
                object s = MiniJson.Parse(File.ReadAllText(path));
                if ((long)MiniJson.Num(s, "seed", long.MinValue) != world.Seed)
                {
                    why = "the start point is of another seed";
                    return null;
                }
                return new SpawnInfo
                {
                    X = (float)MiniJson.Num(s, "x"),
                    Z = (float)MiniJson.Num(s, "z"),
                    Height = (float)MiniJson.Num(s, "height"),
                    Heading = (float)MiniJson.Num(s, "heading"),
                    Slope = (float)MiniJson.Num(s, "slope"),
                    Water = MiniJson.Bool(s, "water"),
                    Kind = MiniJson.Str(s, "kind"),
                };
            }
            catch (Exception e)
            {
                why = "unreadable spawn.json (" + e.Message + ")";
                return null;
            }
        }

        public string Text => "(" + (X / 1000f).ToString("0.0") + ", " + (Z / 1000f).ToString("0.0") + ") km, " + Height.ToString("0") + " m, " +
                              (Water ? "over water" : "slope " + (Slope * 100f).ToString("0.0") + "%") + ", heading " + Heading.ToString("0");
    }
}
