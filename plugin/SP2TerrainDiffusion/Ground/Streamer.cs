using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Assets.Scripts;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // P5: streams the generated ground around the camera as a quadtree of terrain tiles aligned to the server's blocks.
    //   L0  7.68 km  257² samples = the block's own 30 m samples, with collision
    //   L1 15.36 km  65² (240 m)   = one block's low grid
    //   L2 30.72 km  65² (480 m), L3 61.44 km 65² (960 m), from the low grids of 4 and 16 blocks
    // A tile splits into its 4 children closer than Streaming/SplitDistancesKm. Nothing leaves before what replaces it is in place (a
    // parent stays until all its wanted children are built, children stay until their wanted parent is), so there are no holes where
    // ground was. Heights and splat are computed on worker threads; the main thread only puts finished tiles in place, within a time
    // budget per frame, reusing pooled tiles. Data comes from disk or, when missing, from the server (/block, /lowres).
    internal sealed class Streamer
    {
        public const int MaxLevel = 3;
        private const int Native = BlockTerrain.Block;   // 512

        private struct Node : IEquatable<Node>
        {
            public readonly int L, I, J;

            public Node(int l, int i, int j)
            {
                L = l;
                I = i;
                J = j;
            }

            public int N => 256 << L;              // native px per edge
            public int Row0 => I * N - 256;         // north edge (native row)
            public int Col0 => J * N - 256;         // west edge
            public int Res => L == 0 ? 257 : 65;
            public int Step => N / (Res - 1);
            public float Size => N * BlockTerrain.Spacing;
            public float XMin => Col0 * BlockTerrain.Spacing;
            public float ZMin => -(Row0 + N) * BlockTerrain.Spacing;
            public Node Parent => new Node(L + 1, LowGridStore.FloorDiv(I, 2), LowGridStore.FloorDiv(J, 2));

            public bool Equals(Node o) => L == o.L && I == o.I && J == o.J;
            public override bool Equals(object o) => o is Node n && Equals(n);
            public override int GetHashCode() => (L * 73856093) ^ (I * 19349663) ^ (J * 83492791);
            public override string ToString() => "L" + L + "(" + I + "," + J + ")";

            public bool Inside(Node outer)
            {
                if (L >= outer.L) return false;
                int shift = outer.L - L;
                return (I >> shift) == outer.I && (J >> shift) == outer.J;
            }

            public float Distance(Vector2 p)
            {
                float dx = Mathf.Max(0f, Mathf.Max(XMin - p.x, p.x - (XMin + Size)));
                float dz = Mathf.Max(0f, Mathf.Max(ZMin - p.y, p.y - (ZMin + Size)));
                return Mathf.Sqrt(dx * dx + dz * dz);
            }
        }

        private sealed class Prepared
        {
            public Node Key;
            public float[,] Normalized;
            public float[,,] Alpha;
            public float BaseY, SizeY, Min, Max;
            public List<long> MissingFull, MissingLow;
            public bool UsedLatent;
            public double Ms;
        }

        private sealed class Tile
        {
            public Node Key;
            public GameObject Go;
            public Terrain Terrain;
            public TerrainData Data;
            public bool UsedLatent;
            public bool Registered;
        }

        private sealed class Request
        {
            public Task<ServerReply> Task;
            public float RetryAt;
            public float Distance;
        }

        // ---- state ----
        private readonly WorldDefinition world;
        private readonly BlockTerrain full;
        private readonly LowGridStore lows;
        private readonly HybridMask mask;
        private readonly GameObject root;
        private readonly Splat splat;
        private readonly float[] split = new float[MaxLevel + 1];

        private readonly Dictionary<Node, Tile> shown = new Dictionary<Node, Tile>();
        private readonly HashSet<Node> desired = new HashSet<Node>();
        private readonly Dictionary<Node, Task<Prepared>> preparing = new Dictionary<Node, Task<Prepared>>();
        private readonly Dictionary<Node, Prepared> waiting = new Dictionary<Node, Prepared>();   // missing data
        private readonly List<Prepared> ready = new List<Prepared>();
        private readonly HashSet<Node> rebuild = new HashSet<Node>();
        private readonly Stack<Tile>[] pool = new Stack<Tile>[MaxLevel + 1];
        private readonly Dictionary<long, Request> fullRequests = new Dictionary<long, Request>();
        private readonly Dictionary<long, Request> lowRequests = new Dictionary<long, Request>();

        private Vector2 pos, lastPos, velocity;
        private float lastPosTime = -1f, nextSelect, nextTrim, nextServerAsk, nextStats;
        private bool started;

        // ---- stats ----
        private int built, rebuilt, removed, created, fullGen, fullDisk, lowGen, lowFromFull, lowLatent, failedRequests;
        private double applyMs, applyMax, tickMax, prepMs;
        private int applyCount, prepCount, hitches;

        public IHeightField Field { get; }

        public Streamer(WorldDefinition world, GameObject root, HybridMask mask)
        {
            this.world = world;
            this.root = root;
            this.mask = mask;
            string folder = WorldStore.FolderOf(world.Id);
            full = new BlockTerrain(folder, world.Seed, Addons.ReservedZones.GenerationKey(world));
            lows = new LowGridStore(folder);
            Field = new StreamField(full, lows, mask);
            splat = Splat.Create();
            for (int l = 0; l <= MaxLevel; l++) pool[l] = new Stack<Tile>();
            float[] defaults = { 6f, 20f, 45f };
            string[] parts = (TdConfig.SplitDistancesKm.Value ?? "").Split(',');
            for (int l = 1; l <= MaxLevel; l++)
            {
                float km;
                split[l] = (l - 1 < parts.Length && float.TryParse(parts[l - 1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out km)
                    ? km : defaults[l - 1]) * 1000f;
            }
            if (splat != null) Log.Info("[STREAM] splat layers: " + splat.Describe());
        }

        public BlockTerrain Full => full;

        public int Shown => shown.Count;

        // ---- start --------------------------------------------------------------------------------------------------------------

        // First selection around p (absolute x/z). sync: everything whose data is on disk is built now (the aircraft is about to be
        // placed on it); the rest streams in.
        public void Start(Vector2 p, bool sync)
        {
            started = true;
            pos = lastPos = p;
            Select();
            if (!sync) return;
            Stopwatch clock = Stopwatch.StartNew();
            List<Node> nodes = desired.OrderBy(n => n.Distance(pos)).ToList();
            Task<Prepared>[] jobs = nodes.Select(n => Task.Run(() => Prepare(n))).ToArray();
            Task.WaitAll(jobs);
            double prep = clock.Elapsed.TotalMilliseconds;
            int done = 0, missing = 0;
            foreach (Task<Prepared> job in jobs)
            {
                Prepared r = job.Result;
                if (r.Normalized == null)
                {
                    waiting[r.Key] = r;
                    missing++;
                    continue;
                }
                Apply(r);
                done++;
            }
            Terrain.SetConnectivityDirty();
            Physics.SyncTransforms();
            Log.Info("[STREAM] start at (" + (p.x / 1000f).ToString("0.0") + ", " + (p.y / 1000f).ToString("0.0") + ") km: " + done + " of " + nodes.Count +
                     " tiles built in " + clock.Elapsed.TotalMilliseconds.ToString("0") + " ms (data and heights " + prep.ToString("0") + " ms on " +
                     Environment.ProcessorCount + " threads)" + (missing > 0 ? "; " + missing + " wait for the server" : "") + "; " + LevelText());
            built = 0;
            applyMs = applyMax = 0;
            applyCount = 0;
        }

        // ---- per frame ----------------------------------------------------------------------------------------------------------

        public void Tick(Vector2 camera)
        {
            Stopwatch clock = Stopwatch.StartNew();
            float now = Time.unscaledTime;
            if (lastPosTime > 0f && now > lastPosTime)
            {
                Vector2 v = (camera - lastPos) / (now - lastPosTime);
                if (v.magnitude < 3000f) velocity = Vector2.Lerp(velocity, v, 0.2f);   // ignore teleports
            }
            lastPos = camera;
            lastPosTime = now;
            pos = camera;
            if (!started) Start(camera, false);

            CollectPrepared();
            CollectRequests(now);
            if (now >= nextSelect)
            {
                nextSelect = now + 0.2f;
                Select();
                Retire();
                StartPrepares();
                PlanRequests(now);
            }
            ApplyReady(clock);
            if (now >= nextTrim)
            {
                nextTrim = now + 5f;
                Trim();
            }

            double ms = clock.Elapsed.TotalMilliseconds;
            if (ms > tickMax) tickMax = ms;
            if (ms > 16.0) hitches++;
            Stats(now);
        }

        // The quadtree leaves wanted around the camera.
        private void Select()
        {
            desired.Clear();
            float view = Mathf.Max(5f, TdConfig.ViewDistanceKm.Value) * 1000f;
            float topSize = new Node(MaxLevel, 0, 0).Size;
            int nTop = 256 << MaxLevel;
            // Native coordinates of the camera, then the top-level nodes covering the view circle.
            float pi = -pos.y / BlockTerrain.Spacing, pj = pos.x / BlockTerrain.Spacing;
            float rn = view / BlockTerrain.Spacing;
            int i0 = Mathf.FloorToInt((pi - rn + 256f) / nTop), i1 = Mathf.FloorToInt((pi + rn + 256f) / nTop);
            int j0 = Mathf.FloorToInt((pj - rn + 256f) / nTop), j1 = Mathf.FloorToInt((pj + rn + 256f) / nTop);
            for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
                Visit(new Node(MaxLevel, i, j), view);
        }

        private void Visit(Node n, float view)
        {
            float d = n.Distance(pos);
            if (d > view) return;
            if (n.L > 0 && d < split[n.L])
            {
                int ci = n.I * 2, cj = n.J * 2;
                Visit(new Node(n.L - 1, ci, cj), view);
                Visit(new Node(n.L - 1, ci, cj + 1), view);
                Visit(new Node(n.L - 1, ci + 1, cj), view);
                Visit(new Node(n.L - 1, ci + 1, cj + 1), view);
                return;
            }
            desired.Add(n);
        }

        // Tiles no longer wanted go once what covers their ground is in place.
        private void Retire()
        {
            List<Node> drop = null;
            foreach (Node x in shown.Keys)
            {
                if (desired.Contains(x)) continue;
                bool go;
                Node? cover = null;
                for (Node a = x.Parent; a.L <= MaxLevel; a = a.Parent)
                    if (desired.Contains(a))
                    {
                        cover = a;
                        break;
                    }
                if (cover.HasValue)
                {
                    go = shown.ContainsKey(cover.Value);
                }
                else
                {
                    go = true;   // out of view, unless finer wanted tiles inside it are still missing
                    foreach (Node d in desired)
                        if (d.Inside(x) && !shown.ContainsKey(d))
                        {
                            go = false;
                            break;
                        }
                }
                if (go) (drop ?? (drop = new List<Node>())).Add(x);
            }
            if (drop == null) return;
            foreach (Node x in drop)
            {
                Hide(shown[x]);
                shown.Remove(x);
                removed++;
            }
            Terrain.SetConnectivityDirty();
        }

        private void StartPrepares()
        {
            int max = Mathf.Max(1, TdConfig.MaxParallelPrepares.Value);
            if (preparing.Count >= max) return;
            // Nearest first; finer before coarser at the same distance.
            IEnumerable<Node> todo = desired.Where(n => (!shown.ContainsKey(n) || rebuild.Contains(n)) && !preparing.ContainsKey(n) &&
                                                        !waiting.ContainsKey(n) && !ready.Any(r => r.Key.Equals(n)))
                .OrderBy(n => n.Distance(pos) + n.L * 500f);
            foreach (Node n in todo)
            {
                if (preparing.Count >= max) break;
                Node key = n;
                preparing[key] = Task.Run(() => Prepare(key));
            }
        }

        private void CollectPrepared()
        {
            List<Node> finished = null;
            foreach (KeyValuePair<Node, Task<Prepared>> kv in preparing)
                if (kv.Value.IsCompleted) (finished ?? (finished = new List<Node>())).Add(kv.Key);
            if (finished == null) return;
            foreach (Node n in finished)
            {
                Task<Prepared> job = preparing[n];
                preparing.Remove(n);
                if (job.IsFaulted)
                {
                    Log.Error("[STREAM] preparing " + n + " failed: " + job.Exception.GetBaseException());
                    continue;
                }
                Prepared r = job.Result;
                prepMs += r.Ms;
                prepCount++;
                if (r.Normalized == null) waiting[n] = r;
                else ready.Add(r);
            }
        }

        // Puts finished tiles in place: at least one a frame, more while under the budget.
        private void ApplyReady(Stopwatch tick)
        {
            if (ready.Count == 0) return;
            float budget = Mathf.Max(0.5f, TdConfig.MainThreadBudgetMs.Value);
            bool any = false;
            ready.Sort((a, b) => (a.Key.Distance(pos) + a.Key.L * 500f).CompareTo(b.Key.Distance(pos) + b.Key.L * 500f));
            while (ready.Count > 0 && (!any || tick.Elapsed.TotalMilliseconds < budget))
            {
                Prepared r = ready[0];
                ready.RemoveAt(0);
                if (!desired.Contains(r.Key) && !shown.ContainsKey(r.Key)) continue;   // flew past it
                Stopwatch clock = Stopwatch.StartNew();
                Apply(r);
                double ms = clock.Elapsed.TotalMilliseconds;
                applyMs += ms;
                applyCount++;
                if (ms > applyMax) applyMax = ms;
                any = true;
            }
            if (any) Terrain.SetConnectivityDirty();
        }

        // ---- worker side: data and heights ---------------------------------------------------------------------------------------

        private static long BlockKey(int bi, int bj) => ((long)bi << 32) ^ (uint)bj;

        private static void BlockOfKey(long key, out int bi, out int bj)
        {
            bi = (int)(key >> 32);
            bj = (int)(uint)key;
        }

        private Prepared Prepare(Node n)
        {
            Stopwatch clock = Stopwatch.StartNew();
            Prepared r = new Prepared { Key = n };
            int res = n.Res;
            float[,] h = new float[res, res];
            float floor = TdConfig.SeaFloorClamp.Value;

            if (n.L == 0)
            {
                int bi = LowGridStore.FloorDiv(n.I, 2), bj = LowGridStore.FloorDiv(n.J, 2);
                float[] block = full.GetIfOnDisk(bi, bj);
                if (block == null)
                {
                    r.MissingFull = new List<long> { BlockKey(bi, bj) };
                    r.Ms = clock.Elapsed.TotalMilliseconds;
                    return r;
                }
                int li0 = n.Row0 - (bi * Native - Native / 2);
                int lj0 = n.Col0 - (bj * Native - Native / 2);
                for (int zr = 0; zr < res; zr++)
                {
                    int row = (li0 + (res - 1 - zr)) * BlockTerrain.Samples + lj0;   // heights row 0 = south edge
                    for (int xc = 0; xc < res; xc++) h[zr, xc] = block[row + xc];
                }
            }
            else
            {
                int nb = 1 << (n.L - 1);
                int bi0 = n.I * nb, bj0 = n.J * nb;
                LowGridStore.Grid[,] grids = new LowGridStore.Grid[nb, nb];
                for (int a = 0; a < nb; a++)
                for (int b = 0; b < nb; b++)
                {
                    LowGridStore.Grid g = lows.Load(bi0 + a, bj0 + b, full);
                    if (g == null) (r.MissingLow ?? (r.MissingLow = new List<long>())).Add(BlockKey(bi0 + a, bj0 + b));
                    else if (!g.FromFull) r.UsedLatent = true;
                    grids[a, b] = g;
                }
                if (r.MissingLow != null)
                {
                    r.Ms = clock.Elapsed.TotalMilliseconds;
                    return r;
                }
                int step = n.Step;
                for (int zr = 0; zr < res; zr++)
                {
                    int rr = (res - 1 - zr) * step;
                    int a = Math.Min(rr / Native, nb - 1);
                    int li = (rr - a * Native) / LowGridStore.Step;
                    for (int xc = 0; xc < res; xc++)
                    {
                        int cc = xc * step;
                        int b = Math.Min(cc / Native, nb - 1);
                        int lj = (cc - b * Native) / LowGridStore.Step;
                        h[zr, xc] = grids[a, b].Values[li * LowGridStore.Samples + lj];
                    }
                }
            }

            // Sea floor clamp, the hybrid mask, the vertical range.
            float spacing = n.Size / (res - 1);
            float min = float.MaxValue, max = float.MinValue;
            for (int zr = 0; zr < res; zr++)
            for (int xc = 0; xc < res; xc++)
            {
                float v = Mathf.Max(h[zr, xc], floor);
                if (mask != null) v = mask.Apply(n.XMin + xc * spacing, n.ZMin + zr * spacing, v);
                h[zr, xc] = v;
                if (v < min) min = v;
                if (v > max) max = v;
            }
            if (splat != null)
                r.Alpha = splat.Paint(h, n.Size, n.L == 0 ? Mathf.Clamp(TdConfig.AlphamapNear.Value, 16, 512) : Mathf.Clamp(TdConfig.AlphamapFar.Value, 16, 256));
            r.BaseY = min - 1f;
            r.SizeY = Mathf.Max(2f, max - min + 2f);
            r.Min = min;
            r.Max = max;
            for (int zr = 0; zr < res; zr++)
            for (int xc = 0; xc < res; xc++)
                h[zr, xc] = (h[zr, xc] - r.BaseY) / r.SizeY;
            r.Normalized = h;
            r.Ms = clock.Elapsed.TotalMilliseconds;
            return r;
        }

        // ---- main thread: tiles -------------------------------------------------------------------------------------------------

        private void Apply(Prepared r)
        {
            Node n = r.Key;
            Tile t;
            bool replacing = shown.TryGetValue(n, out t);
            if (replacing)
            {
                rebuild.Remove(n);
                rebuilt++;
            }
            else
            {
                t = pool[n.L].Count > 0 ? pool[n.L].Pop() : Create(n.L, r.Alpha != null ? r.Alpha.GetLength(0) : 16);
                t.Key = n;
                built++;
            }
            if (t.Registered)
            {
                GameTerrainRegistry.Remove(t.Terrain);
                t.Registered = false;
            }
            t.Data.size = new Vector3(n.Size, r.SizeY, n.Size);
            t.Data.SetHeights(0, 0, r.Normalized);
            if (r.Alpha != null) t.Data.SetAlphamaps(0, 0, r.Alpha);
            t.Go.name = "SP2TD " + n;
            t.Go.transform.localPosition = new Vector3(n.XMin, r.BaseY, n.ZMin);
            t.UsedLatent = r.UsedLatent;
            if (!t.Go.activeSelf) t.Go.SetActive(true);
            // The game's terrain list: the tiles with collision and the next ring (the AI looks ahead several km). Not over the vanilla
            // islands, whose own terrain must answer "height above ground" there.
            if (n.L <= 1 && (mask == null || !mask.Overlaps(n.XMin, n.ZMin, n.Size)))
            {
                GameTerrainRegistry.Add(t.Terrain);
                t.Registered = true;
            }
            shown[n] = t;
        }

        private Tile Create(int level, int alphaRes)
        {
            Node probe = new Node(level, 0, 0);
            TerrainData td = new TerrainData();
            td.name = "SP2TD_L" + level;
            td.heightmapResolution = probe.Res;   // before size: setting the resolution resets the size
            td.size = new Vector3(probe.Size, 100f, probe.Size);
            TerrainLayer[] layers = TerrainLook.Layers;
            if (layers != null && splat != null)
            {
                td.terrainLayers = layers;
                td.alphamapResolution = alphaRes;
            }
            GameObject go = Terrain.CreateTerrainGameObject(td);
            go.SetActive(false);
            go.layer = TdFlight.GroundLayer;
            go.transform.SetParent(root.transform, false);
            Terrain terrain = go.GetComponent<Terrain>();
            if (layers != null && splat != null) TerrainLook.Apply(terrain);
            else TdFlight.PlainMaterial(terrain);
            terrain.allowAutoConnect = true;
            terrain.groupingID = 7300 + level;
            if (level > 0)
            {
                terrain.heightmapPixelError = Mathf.Max(terrain.heightmapPixelError, TdConfig.FarPixelError.Value);
                terrain.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                TerrainCollider collider = go.GetComponent<TerrainCollider>();
                if (collider != null) collider.enabled = false;
            }
            created++;
            return new Tile { Go = go, Terrain = terrain, Data = td };
        }

        private void Hide(Tile t)
        {
            if (t.Registered)
            {
                GameTerrainRegistry.Remove(t.Terrain);
                t.Registered = false;
            }
            if (pool[t.Key.L].Count < Mathf.Max(0, TdConfig.PoolPerLevel.Value))
            {
                t.Go.SetActive(false);
                pool[t.Key.L].Push(t);
                return;
            }
            UnityEngine.Object.Destroy(t.Go);
            UnityEngine.Object.Destroy(t.Data);
        }

        // ---- server requests ----------------------------------------------------------------------------------------------------

        private void PlanRequests(float now)
        {
            // Tiles nobody wants any more stop waiting (they are prepared afresh if wanted again).
            List<Node> stale = null;
            foreach (Node n in waiting.Keys)
                if (!desired.Contains(n)) (stale ?? (stale = new List<Node>())).Add(n);
            if (stale != null) foreach (Node n in stale) waiting.Remove(n);

            // What the waiting tiles miss.
            Dictionary<long, float> wantFull = new Dictionary<long, float>();
            Dictionary<long, float> wantLow = new Dictionary<long, float>();
            foreach (Prepared w in waiting.Values)
            {
                if (!desired.Contains(w.Key)) continue;
                float d = w.Key.Distance(pos);
                if (w.MissingFull != null) foreach (long k in w.MissingFull) Want(wantFull, k, d);
                if (w.MissingLow != null) foreach (long k in w.MissingLow) Want(wantLow, k, d + 2000f);
            }
            // Prefetch: detailed blocks where the aircraft is heading.
            Vector2 ahead = pos + velocity * Mathf.Max(0f, TdConfig.PrefetchSeconds.Value);
            float reach = split[1] + 2000f;
            foreach (Vector2 p in new[] { pos, ahead })
            {
                int pi = Mathf.FloorToInt(-p.y / BlockTerrain.Spacing), pj = Mathf.FloorToInt(p.x / BlockTerrain.Spacing);
                int cbi = LowGridStore.FloorDiv(pi + Native / 2, Native), cbj = LowGridStore.FloorDiv(pj + Native / 2, Native);
                for (int bi = cbi - 1; bi <= cbi + 1; bi++)
                for (int bj = cbj - 1; bj <= cbj + 1; bj++)
                {
                    Node block = new Node(1, bi, bj);
                    float d = block.Distance(p);
                    if (d < reach && full.Peek(bi, bj) == null) Want(wantFull, BlockKey(bi, bj), d + 4000f + (p == pos ? 0f : 3000f));
                }
            }

            int max = Mathf.Max(1, TdConfig.MaxRequests.Value);
            int inFlight = fullRequests.Values.Count(r => r.Task != null) + lowRequests.Values.Count(r => r.Task != null);
            if (inFlight >= max) return;
            bool open = Pregen.WorldOpenOnServer(world.Id);
            if (!open)
            {
                if ((wantFull.Count > 0 || wantLow.Count > 0) && now >= nextServerAsk)
                {
                    nextServerAsk = now + 2f;
                    Pregen.Request(world);   // same world: keeps what is running; else starts the server and opens the world
                }
                return;
            }
            foreach (var kv in wantFull.Select(x => new { x.Key, x.Value, Full = true })
                         .Concat(wantLow.Select(x => new { x.Key, x.Value, Full = false }))
                         .OrderBy(x => x.Value))
            {
                if (inFlight >= max) break;
                Dictionary<long, Request> table = kv.Full ? fullRequests : lowRequests;
                Request req;
                if (table.TryGetValue(kv.Key, out req) && (req.Task != null || now < req.RetryAt)) continue;
                int bi, bj;
                BlockOfKey(kv.Key, out bi, out bj);
                req = new Request { Distance = kv.Value };
                req.Task = ServerApi.Get((kv.Full ? "/block" : "/lowres") + ServerApi.Query("world", world.Id, "bi", bi, "bj", bj, "wait", 1,
                    "order", Mathf.Round(kv.Value)), TdConfig.BlockRequestTimeout.Value + 5f);
                table[kv.Key] = req;
                inFlight++;
            }
        }

        private static void Want(Dictionary<long, float> want, long key, float d)
        {
            float old;
            if (!want.TryGetValue(key, out old) || d < old) want[key] = d;
        }

        private void CollectRequests(float now)
        {
            Collect(fullRequests, true, now);
            Collect(lowRequests, false, now);
        }

        private void Collect(Dictionary<long, Request> table, bool isFull, float now)
        {
            List<long> done = null;
            foreach (KeyValuePair<long, Request> kv in table)
            {
                Request req = kv.Value;
                if (req.Task == null || !req.Task.IsCompleted) continue;
                ServerReply reply = req.Task.Result;
                req.Task = null;
                int bi, bj;
                BlockOfKey(kv.Key, out bi, out bj);
                bool ok = false;
                if (reply.Ok)
                {
                    if (isFull)
                    {
                        float[] values = BlockTerrain.DecodeBytes(reply.Body);
                        if (values != null)
                        {
                            full.PutValues(bi, bj, values);
                            LowGridStore.Grid before = lows.Peek(bi, bj);
                            lows.FromFull(bi, bj, values);
                            if (before != null && !before.FromFull) MarkLatentTilesForRebuild(bi, bj);
                            ok = true;
                            if (reply.Source == "disk") fullDisk++;
                            else fullGen++;
                            Log.Info("[NET] block (" + bi + "," + bj + ") " + Seconds(reply.Ms) + " " + (reply.Source == "disk" ? "hit (disk)" : "miss (generated)") +
                                     ", " + (req.Distance / 1000f).ToString("0.0") + " km away");
                        }
                    }
                    else
                    {
                        ok = lows.Put(bi, bj, reply.Body, reply.Source == "full") != null;
                        if (ok)
                        {
                            if (reply.Source == "full") lowFromFull++;
                            else if (reply.Source == "generated") lowGen++;
                            else lowLatent++;
                            if (reply.Source == "generated")
                                Log.Info("[NET] low grid (" + bi + "," + bj + ") " + Seconds(reply.Ms) + " generated from latents, " +
                                         (req.Distance / 1000f).ToString("0.0") + " km away");
                        }
                    }
                }
                if (ok)
                {
                    (done ?? (done = new List<long>())).Add(kv.Key);
                    Release(kv.Key, isFull);
                }
                else
                {
                    failedRequests++;
                    req.RetryAt = now + 10f;
                    Log.Warn("[NET] " + (isFull ? "block" : "low grid") + " (" + bi + "," + bj + ") failed after " + Seconds(reply.Ms) + ": " +
                             (reply.Ok ? "wrong size (" + reply.Body.Length + " bytes)" : reply.Describe()) + "; retrying in 10 s");
                }
            }
            if (done != null) foreach (long k in done) table.Remove(k);
        }

        // Data arrived: the tiles that waited for it are prepared again.
        private void Release(long key, bool isFull)
        {
            List<Node> again = null;
            foreach (Prepared w in waiting.Values)
            {
                List<long> list = isFull ? w.MissingFull : w.MissingLow;
                if (list != null && list.Contains(key)) (again ?? (again = new List<Node>())).Add(w.Key);
            }
            if (again != null) foreach (Node n in again) waiting.Remove(n);
            // A detailed block also completes the low grid of the coarser tiles.
            if (isFull)
            {
                List<Node> lowWaiters = null;
                foreach (Prepared w in waiting.Values)
                    if (w.MissingLow != null && w.MissingLow.Contains(key)) (lowWaiters ?? (lowWaiters = new List<Node>())).Add(w.Key);
                if (lowWaiters != null) foreach (Node n in lowWaiters) waiting.Remove(n);
            }
        }

        // The 15 km tile of a block drawn from the latent estimate is redrawn from the block's own samples.
        private void MarkLatentTilesForRebuild(int bi, int bj)
        {
            Node n = new Node(1, bi, bj);
            Tile t;
            if (shown.TryGetValue(n, out t) && t.UsedLatent && desired.Contains(n)) rebuild.Add(n);
        }

        private void Trim()
        {
            int pi = Mathf.FloorToInt(-pos.y / BlockTerrain.Spacing), pj = Mathf.FloorToInt(pos.x / BlockTerrain.Spacing);
            int bi = LowGridStore.FloorDiv(pi + Native / 2, Native), bj = LowGridStore.FloorDiv(pj + Native / 2, Native);
            full.TrimFar(bi, bj, Mathf.Max(1, TdConfig.KeepBlocksRadius.Value));
            lows.TrimFar(bi, bj, Mathf.CeilToInt(TdConfig.ViewDistanceKm.Value * 1000f / new Node(1, 0, 0).Size) + 4);
        }

        // ---- stats & end --------------------------------------------------------------------------------------------------------

        private static string Seconds(double ms)
        {
            return ms >= 1000 ? (ms / 1000).ToString("0.0") + " s" : ms.ToString("0") + " ms";
        }

        private string LevelText()
        {
            int[] count = new int[MaxLevel + 1];
            foreach (Node n in shown.Keys) count[n.L]++;
            return "tiles L0 " + count[0] + " / L1 " + count[1] + " / L2 " + count[2] + " / L3 " + count[3];
        }

        private void Stats(float now)
        {
            float every = TdConfig.StatsSeconds.Value;
            if (every <= 0f) return;
            if (nextStats <= 0f) nextStats = now + every;
            if (now < nextStats) return;
            nextStats = now + every;
            int pooled = pool.Sum(p => p.Count);
            Log.Info("[STREAM] " + LevelText() + " (wanted " + desired.Count + ", preparing " + preparing.Count + ", waiting for data " + waiting.Count +
                     ", ready " + ready.Count + "); built " + built + ", redrawn " + rebuilt + ", removed " + removed + ", new objects " + created +
                     ", pooled " + pooled + "; main-thread apply avg " + (applyCount > 0 ? applyMs / applyCount : 0).ToString("0.0") + " ms, max " +
                     applyMax.ToString("0.0") + " ms; tick max " + tickMax.ToString("0.0") + " ms, hitches>16ms " + hitches + "; prepare avg " +
                     (prepCount > 0 ? prepMs / prepCount : 0).ToString("0") + " ms off-thread; data: blocks " + fullGen + " generated / " + fullDisk +
                     " disk, low grids " + lowGen + " generated / " + lowLatent + " cached / " + lowFromFull + " from blocks" +
                     (failedRequests > 0 ? ", " + failedRequests + " failed" : "") + "; memory " + full.Loaded + " blocks, " + lows.Count +
                     " low grids; at (" + (pos.x / 1000f).ToString("0.0") + ", " + (pos.y / 1000f).ToString("0.0") + ") km, " +
                     velocity.magnitude.ToString("0") + " m/s");
            built = rebuilt = removed = created = fullGen = fullDisk = lowGen = lowFromFull = lowLatent = failedRequests = 0;
            applyMs = applyMax = tickMax = prepMs = 0;
            applyCount = prepCount = hitches = 0;
        }

        public int Dispose()
        {
            int n = 0;
            foreach (Tile t in shown.Values.Concat(pool.SelectMany(p => p)))
            {
                if (t.Registered) GameTerrainRegistry.Remove(t.Terrain);
                if (t.Data != null) UnityEngine.Object.Destroy(t.Data);
                if (t.Go != null) UnityEngine.Object.Destroy(t.Go);
                n++;
            }
            shown.Clear();
            foreach (Stack<Tile> p in pool) p.Clear();
            preparing.Clear();
            waiting.Clear();
            ready.Clear();
            fullRequests.Clear();
            lowRequests.Clear();
            return n;
        }
    }
}
