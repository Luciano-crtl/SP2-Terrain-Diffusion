using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Ground;
using UnityEngine;
using WaveHarmonic.Crest;

namespace SP2TerrainDiffusion.Water
{
    // The rivers' current and foam near the camera, as Crest's Flow and Foam inputs (the same the game uses on its own rivers): the ripples and the
    // foam run downstream, faster where the river is steep, with white water on rapids. To look at only: nothing in the game drifts with it.
    //
    // Both are made here from the rivers' lines (RiverCurrent): each block's (blocks\r_bi_bj.bin) for the 30 m ground, one square per quadrant,
    // and, on fine ground (TerrainSR), each unit's curves (blocks\c_u_v.bin). A square is on while its ground is shown, like its water
    // (WaterStreamer). The game's water quality decides if they are drawn: Flow from Medium on, Foam by its own setting.
    internal sealed class FlowStreamer
    {
        private const int Block = BlockTerrain.Block;
        private const int HalfBlock = Block / 2;

        private sealed class Square
        {
            public int A, B, K;              // block and quadrant, or fine unit (K = -1)
            public Task<RiverCurrent.Result> Making;
            public RiverCurrent.Result Ready;
            public bool Done;
            public float RetryAt;
            public Texture2D Flow, Foam;
            public FlowLodInput FlowInput;
            public FoamLodInput FoamInput;
        }

        private readonly Dictionary<long, Square> blocks = new Dictionary<long, Square>();   // by quadrant (block x 2 + quadrant)
        private readonly Dictionary<long, Square> units = new Dictionary<long, Square>();
        private readonly HashSet<long> wanted = new HashSet<long>();
        private readonly List<long> drop = new List<long>();
        private readonly string folder;
        private readonly Streamer ground;
        private readonly HybridMask mask;
        private readonly Transform parent;
        private readonly RiverCurrent.Options options;
        private readonly float foamStrength;
        private float nextSelect, nextLog;
        private int made, failed, on;
        private float fastest;
        private bool logged;

        public FlowStreamer(string worldFolder, Streamer ground, HybridMask mask, Transform parent, float riverSize)
        {
            folder = Path.Combine(worldFolder, "blocks");
            this.ground = ground;
            this.mask = mask;
            this.parent = parent;
            foamStrength = Mathf.Max(0f, TdConfig.FoamStrength.Value);
            options = new RiverCurrent.Options
            {
                RiverSize = riverSize,
                Speed = TdConfig.FlowSpeed.Value,
                MaxSpeed = TdConfig.FlowMaxSpeed.Value,
                FoamFrom = TdConfig.FoamFromSlope.Value,
                FoamFull = Mathf.Max(TdConfig.FoamFullSlope.Value, TdConfig.FoamFromSlope.Value + 0.001f),
            };
        }

        public void Tick(Vector2 camera)
        {
            if (!CrestWater.HasWater || !CrestWater.LevelsOn) return;   // no rivers in the water then
            float now = Time.unscaledTime;
            if (now >= nextSelect)
            {
                nextSelect = now + 0.5f;
                Select(camera);
                Report(now);
            }
            on = 0;
            bool one = false;   // a square's textures a frame
            foreach (Square s in blocks.Values)
            {
                // Fine ground has rivers of its own: its four units take over from the quadrant.
                bool shown = ground.IsFinestShown(s.A, s.B) &&
                             !(ground.IsFineShown(s.A * 2, s.B * 2) && ground.IsFineShown(s.A * 2, s.B * 2 + 1) &&
                               ground.IsFineShown(s.A * 2 + 1, s.B * 2) && ground.IsFineShown(s.A * 2 + 1, s.B * 2 + 1));
                Show(s, shown, now, ref one);
            }
            foreach (Square s in units.Values) Show(s, ground.IsFineShown(s.A, s.B), now, ref one);
        }

        private static long Key(int a, int b) => ((long)a << 32) ^ (uint)b;

        private void Select(Vector2 camera)
        {
            float radius = TdConfig.FlowRadiusKm.Value * 1000f;
            float size = HalfBlock * BlockTerrain.Spacing;
            wanted.Clear();
            if (ground.Full.DiskOk())
            {
                // Quadrant (a, b) runs from native pixel (a * 256 - 256, b * 256 - 256).
                int ca = Mathf.FloorToInt(-camera.y / size) + 1, cb = Mathf.FloorToInt(camera.x / size) + 1, n = Mathf.CeilToInt(radius / size) + 1;
                for (int a = ca - n; a <= ca + n; a++)
                for (int b = cb - n; b <= cb + n; b++)
                {
                    float dx = Mathf.Max(0f, Mathf.Abs(camera.x - (b - 0.5f) * size) - size / 2f), dz = Mathf.Max(0f, Mathf.Abs(-camera.y - (a - 0.5f) * size) - size / 2f);
                    if (dx * dx + dz * dz > radius * radius) continue;
                    if (WaterStreamer.NearVanilla(mask, LowGridStore.FloorDiv(a, 2), LowGridStore.FloorDiv(b, 2))) continue;
                    long key = Key(a, b);
                    wanted.Add(key);
                    if (!blocks.ContainsKey(key)) blocks[key] = new Square { A = a, B = b, K = 0 };
                }
            }
            Forget(blocks);
            wanted.Clear();
            ground.FineUnits(wanted);
            foreach (long key in wanted)
            {
                if (units.ContainsKey(key)) continue;
                int u = (int)(key >> 32), v = (int)(uint)key;
                if (WaterStreamer.NearVanilla(mask, LowGridStore.FloorDiv(u, 4), LowGridStore.FloorDiv(v, 4))) continue;
                units[key] = new Square { A = u, B = v, K = -1 };
            }
            Forget(units);
        }

        // Their files on the disk are others now.
        public void Again(IEnumerable<Vector2Int> changed, IEnumerable<Vector2Int> fine)
        {
            foreach (Vector2Int k in changed)
                for (int q = 0; q < 4; q++) Drop(blocks, Key(2 * k.x + q / 2, 2 * k.y + q % 2));
            foreach (Vector2Int k in fine) Drop(units, Key(k.x, k.y));
        }

        private static void Drop(Dictionary<long, Square> squares, long key)
        {
            if (!squares.TryGetValue(key, out Square s)) return;
            Free(s);
            squares.Remove(key);
        }

        private void Forget(Dictionary<long, Square> squares)
        {
            drop.Clear();
            foreach (long key in squares.Keys)
                if (!wanted.Contains(key)) drop.Add(key);
            foreach (long key in drop)
            {
                Free(squares[key]);
                squares.Remove(key);
            }
        }

        // Made the first time its ground is shown, then switched with it.
        private void Show(Square s, bool shown, float now, ref bool one)
        {
            if (s.Making != null && s.Making.IsCompleted)
            {
                if (s.Making.IsFaulted || s.Making.IsCanceled)
                {
                    s.RetryAt = now + 10f;
                    if (failed++ < 3)
                        Log.Warn("[CURRENT] " + Name(s) + ": " + (s.Making.Exception != null ? s.Making.Exception.GetBaseException().Message : "cancelled") + "; trying again");
                }
                else
                {
                    s.Ready = s.Making.Result;
                    s.Done = s.Ready == null;   // no river there
                }
                s.Making = null;
            }
            if (shown && !s.Done && s.Ready == null && s.Making == null && now >= s.RetryAt)
            {
                string path;
                double row0, col0, east0, north0;
                int n;
                float px = BlockTerrain.Spacing, step;
                if (s.K < 0)
                {
                    path = Path.Combine(folder, "c_" + s.A + "_" + s.B + ".bin");
                    n = FineStore.Half;
                    step = px * 0.5f;
                    row0 = col0 = 0.0;   // in the unit's own px
                    north0 = -(s.A * (double)FineStore.Unit - HalfBlock) * px;
                    east0 = (s.B * (double)FineStore.Unit - HalfBlock) * px;
                }
                else
                {
                    int bi = LowGridStore.FloorDiv(s.A, 2), bj = LowGridStore.FloorDiv(s.B, 2);
                    path = Path.Combine(folder, "r_" + bi + "_" + bj + ".bin");
                    n = HalfBlock + 1;
                    step = px;
                    row0 = (s.A - bi * 2) * HalfBlock;
                    col0 = (s.B - bj * 2) * HalfBlock;
                    north0 = -(s.A * (double)HalfBlock - HalfBlock) * px;
                    east0 = (s.B * (double)HalfBlock - HalfBlock) * px;
                }
                RiverCurrent.Options o = options;
                s.Making = Task.Run(() =>
                {
                    if (!File.Exists(path)) return null;   // written before the ground it belongs to: no river
                    string error;
                    List<float[]> lines = RiverCurrent.Parse(File.ReadAllBytes(path), out error);
                    if (error != null) throw new InvalidDataException(Path.GetFileName(path) + " " + error);
                    return RiverCurrent.Make(lines, row0, col0, n, step, px, east0, north0, o);
                });
            }
            if (shown && s.Ready != null && !one)
            {
                one = true;
                Build(s);
            }
            if (s.FlowInput == null) return;
            if (shown) on++;
            if (s.FlowInput.gameObject.activeSelf != shown) s.FlowInput.gameObject.SetActive(shown);
            if (s.FoamInput != null && s.FoamInput.gameObject.activeSelf != shown) s.FoamInput.gameObject.SetActive(shown);
        }

        private static string Name(Square s) => (s.K < 0 ? "fine unit " : "quadrant ") + s.A + "," + s.B;

        private void Build(Square s)
        {
            RiverCurrent.Result r = s.Ready;
            s.Ready = null;
            s.Done = true;
            float px = BlockTerrain.Spacing, step = s.K < 0 ? px * 0.5f : px;
            float size = s.K < 0 ? FineStore.Unit : HalfBlock;
            float x = ((s.B + 0.5f) * size - HalfBlock) * px, z = -((s.A + 0.5f) * size - HalfBlock) * px;
            string name = "SP2TD current " + Name(s);
            int queue = TdConfig.WaterQueue.Value + (s.K < 0 ? 2 : 1);
            try
            {
                s.Flow = CrestWater.DataTexture(r.N, r.Flow, TextureFormat.RGHalf, name);
                s.FlowInput = CrestWater.CreateFlow(parent, name, s.Flow, x, z, r.N * step, queue);
                if (s.FlowInput == null) throw new InvalidOperationException("Crest's flow input can't be set up");
                if (r.Foam != null && foamStrength > 0f)
                {
                    s.Foam = CrestWater.DataTexture(r.N, r.Foam, TextureFormat.RHalf, name + " foam");
                    s.FoamInput = CrestWater.CreateFoam(parent, name + " foam", s.Foam, x, z, r.N * step, queue, foamStrength);
                }
                made++;
                if (r.Fastest > fastest) fastest = r.Fastest;
                if (made == 1)
                    Log.Info("[CURRENT] first river current: " + Name(s) + ", up to " + r.Fastest.ToString("0.0", CultureInfo.InvariantCulture) + " m/s" +
                             (s.Foam != null ? ", with foam" : ""));
            }
            catch (Exception e)
            {
                if (failed++ < 3) Log.Warn("[CURRENT] " + Name(s) + ": " + e.Message);
                Free(s);
            }
            r.Recycle();
        }

        private void Report(float now)
        {
            if (!logged)
            {
                logged = true;
                Log.Info("[CURRENT] current x" + options.Speed.ToString("0.##", CultureInfo.InvariantCulture) + ", foam x" +
                         foamStrength.ToString("0.##", CultureInfo.InvariantCulture) + "; Crest's " + CrestWater.DescribeFlow());
            }
            float every = TdConfig.WaterLogSeconds.Value;
            if (every <= 0f || now < nextLog) return;
            if (nextLog > 0f && made > 0)
                Log.Info("[CURRENT] current in " + on + " square(s), made " + made + (failed > 0 ? ", failed " + failed : "") + ", fastest " +
                         fastest.ToString("0.0", CultureInfo.InvariantCulture) + " m/s; " + CrestWater.DescribeFlow());
            nextLog = now + every;
        }

        private static void Free(Square s)
        {
            if (s.FlowInput != null) UnityEngine.Object.Destroy(s.FlowInput.gameObject);
            if (s.FoamInput != null) UnityEngine.Object.Destroy(s.FoamInput.gameObject);
            if (s.Flow != null) UnityEngine.Object.Destroy(s.Flow);
            if (s.Foam != null) UnityEngine.Object.Destroy(s.Foam);
            s.FlowInput = null;
            s.FoamInput = null;
            s.Flow = s.Foam = null;
        }

        public void Dispose()
        {
            foreach (Square s in blocks.Values) Free(s);
            foreach (Square s in units.Values) Free(s);
            blocks.Clear();
            units.Clear();
        }
    }
}
