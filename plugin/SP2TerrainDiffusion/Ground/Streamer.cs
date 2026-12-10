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
    // Seams: a tile next to a coarser one takes, along that side, the coarser tile's own edge (its vertices linearly interpolated, as
    // the coarser tile draws it), so the two meet without T-junction cracks. When the neighbour changes the tile is redrawn; when only
    // its sides change, only its four edge lines are written (no splat, same vertical range).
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
            public int[] Stitch;     // per side (N, S, W, E): the coarser level stitched to, -1 = none
            public bool SeamOnly;   // redrawn only because a side changed
        }

        private sealed class Tile
        {
            public Node Key;
            public GameObject Go;
            public Terrain Terrain;
            public TerrainData Data;
            public bool UsedLatent;
            public bool Registered;
            public int[] Stitch;
            public float BaseY, SizeY;
            public Mesh Skirt;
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
        private readonly HashSet<Node> seamRebuild = new HashSet<Node>();   // only the sides changed
        private readonly Stack<Tile>[] pool = new Stack<Tile>[MaxLevel + 1];
        private readonly Dictionary<long, Request> fullRequests = new Dictionary<long, Request>();
        private readonly Dictionary<long, Request> lowRequests = new Dictionary<long, Request>();

        private Vector2 pos, lastPos, velocity;
        private float lastPosTime = -1f, nextSelect, nextTrim, nextServerAsk, nextStats;
        private bool started;

        // ---- stats ----
        private int built, rebuilt, removed, created, fullGen, fullDisk, lowGen, lowFromFull, lowLatent, failedRequests, seamRedraws;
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

        // The 30 m tile (i, j) (block (i / 2, j / 2)'s quadrant) is on screen.
        public bool IsFinestShown(int i, int j) => shown.ContainsKey(new Node(0, i, j));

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
            Task<Prepared>[] jobs = nodes.Select(n => Task.Run(() => Prepare(n, null, false))).ToArray();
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

        // The 30 m tiles within radius of p, built now (a teleport is about to put the aircraft on them). Their blocks must be in memory or
        // on disk; false when one is missing. The rest of the view streams in as usual.
        public bool BuildAround(Vector2 p, float radius)
        {
            Stopwatch clock = Stopwatch.StartNew();
            started = true;
            pos = lastPos = p;
            velocity = Vector2.zero;
            Select();
            List<Node> nodes = desired.Where(n => n.L == 0 && n.Distance(p) <= radius && !shown.ContainsKey(n)).ToList();
            Task<Prepared>[] jobs = nodes.Select(n => Task.Run(() => Prepare(n, null, false))).ToArray();
            Task.WaitAll(jobs);
            bool all = true;
            foreach (Task<Prepared> job in jobs)
            {
                if (job.Result.Normalized == null)
                {
                    all = false;
                    continue;
                }
                waiting.Remove(job.Result.Key);
                Apply(job.Result);
            }
            Terrain.SetConnectivityDirty();
            Physics.SyncTransforms();
            Log.Info("[STREAM] " + nodes.Count + " tiles built around (" + (p.x / 1000f).ToString("0.0") + ", " + (p.y / 1000f).ToString("0.0") + ") km in " +
                     clock.Elapsed.TotalMilliseconds.ToString("0") + " ms" + (all ? "" : "; some blocks are missing"));
            return all;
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
                CheckSeams();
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
            IEnumerable<Node> todo = desired.Where(n => (!shown.ContainsKey(n) || rebuild.Contains(n) || seamRebuild.Contains(n)) && !preparing.ContainsKey(n) &&
                                                        !waiting.ContainsKey(n) && !ready.Any(r => r.Key.Equals(n)))
                .OrderBy(n => n.Distance(pos) + n.L * 500f);
            foreach (Node n in todo)
            {
                if (preparing.Count >= max) break;
                Node key = n;
                Tile cur;
                bool isShown = shown.TryGetValue(key, out cur);
                int[] stitch = StitchFor(key, isShown ? cur.Stitch : null);
                bool seamOnly = isShown && !rebuild.Contains(key) && seamRebuild.Contains(key);
                preparing[key] = Task.Run(() => Prepare(key, stitch, seamOnly));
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

        private Prepared Prepare(Node n, int[] stitch, bool seamOnly)
        {
            Stopwatch clock = Stopwatch.StartNew();
            Prepared r = new Prepared { Key = n, SeamOnly = seamOnly };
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

            // Sea floor clamp, the hybrid mask, the vertical range (from the tile's own heights, padded, so stitching its sides does not
            // change it and a side-only redraw can keep the rest of the heightmap).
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
            float pad = 2f + 0.1f * (max - min);
            r.BaseY = min - pad;
            r.SizeY = max - min + 2f * pad;
            r.Stitch = new[] { -1, -1, -1, -1 };
            if (stitch != null)
                for (int s = 0; s < 4; s++)
                    if (stitch[s] > n.L && StitchSide(n, h, s, stitch[s], floor)) r.Stitch[s] = stitch[s];
            for (int zr = 0; zr < res; zr += res - 1)   // stitched edges beyond the padded range widen it
            for (int xc = 0; xc < res; xc++)
            {
                Widen(r, h[zr, xc]);
                Widen(r, h[xc, zr]);
            }
            if (splat != null && !seamOnly)
                r.Alpha = splat.Paint(h, n.Size, n.L == 0 ? Mathf.Clamp(TdConfig.AlphamapNear.Value, 16, 512) : Mathf.Clamp(TdConfig.AlphamapFar.Value, 16, 256));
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
            if (replacing && r.SeamOnly && !rebuild.Contains(n) && t.BaseY == r.BaseY && t.SizeY == r.SizeY)
            {
                // Only the sides changed: write the four edge lines.
                seamRebuild.Remove(n);
                ApplyEdges(t.Data, r.Normalized);
                UpdateSkirt(t, n, r.Normalized, r.SizeY);
                t.Stitch = r.Stitch;
                seamRedraws++;
                return;
            }
            if (replacing)
            {
                if (!r.SeamOnly) rebuild.Remove(n);   // new data asked for meanwhile: that redraw still comes
                seamRebuild.Remove(n);
                rebuilt++;
                if (n.L >= 1) MarkStitchedTo(n);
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
            UpdateSkirt(t, n, r.Normalized, r.SizeY);
            t.UsedLatent = r.UsedLatent;
            t.Stitch = r.Stitch;
            t.BaseY = r.BaseY;
            t.SizeY = r.SizeY;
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
            seamRebuild.Remove(t.Key);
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
            if (t.Skirt != null) UnityEngine.Object.Destroy(t.Skirt);
        }

        // ---- skirts ---------------------------------------------------------------------------------------------------------------
        // Unity simplifies each terrain's mesh in the distance (pixel error) and keeps the edges watertight only between connected
        // terrains of the same group, so where a tile meets one of another level the two meshes drop different edge vertices and small
        // holes open along the seam even though the heightmaps match. A vertical strip hanging from each edge (no collider) hides them.

        private static Material skirtMaterial;

        private void UpdateSkirt(Tile t, Node n, float[,] hn, float sizeY)
        {
            float depth = TdConfig.SkirtDepth.Value;
            Transform old = t.Go.transform.Find("Skirt");
            if (depth <= 0f)
            {
                if (old != null) old.gameObject.SetActive(false);
                return;
            }
            if (skirtMaterial == null)
            {
                // A lit shader that multiplies vertex colours (ground or snow per vertex); else plain Lit in the ground colour.
                string used = "Universal Render Pipeline/Particles/Simple Lit";
                Shader shader = Shader.Find(used);
                if (shader == null) shader = Shader.Find(used = "Universal Render Pipeline/Lit");
                if (shader == null) return;
                skirtMaterial = new Material(shader) { name = "SP2TD skirt" };
                skirtMaterial.SetColor("_BaseColor", used.Contains("Particles") ? Color.white : TdConfig.SkirtColor.Value);
                skirtMaterial.SetFloat("_Smoothness", 0f);
                skirtMaterial.SetFloat("_Cull", 0f);
                Log.Info("[STREAM] tile edge skirts drawn with " + used);
            }
            GameObject go;
            if (old == null)
            {
                go = new GameObject("Skirt");
                go.layer = t.Go.layer;
                go.transform.SetParent(t.Go.transform, false);
                t.Skirt = new Mesh { name = "SP2TD skirt" };
                go.AddComponent<MeshFilter>().sharedMesh = t.Skirt;
                MeshRenderer mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = skirtMaterial;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
            else
            {
                go = old.gameObject;
                go.SetActive(true);
            }
            int res = hn.GetLength(0);
            float sp = n.Size / (res - 1);
            int perSide = res;
            Vector3[] v = new Vector3[4 * perSide * 2];
            Color[] col = new Color[v.Length];
            Color ground = TdConfig.SkirtColor.Value, snowColour = new Color(0.9f, 0.92f, 0.95f, 1f);
            float baseY = t.Go.transform.localPosition.y, snowLine = TdConfig.SnowLine.Value;
            int[] tri = new int[4 * (perSide - 1) * 12];
            int vi = 0, ti = 0;
            for (int s = 0; s < 4; s++)
            {
                int start = vi;
                for (int k = 0; k < perSide; k++)
                {
                    int zr = s == 0 ? res - 1 : s == 1 ? 0 : k;
                    int xc = s == 2 ? 0 : s == 3 ? res - 1 : k;
                    float y = hn[zr, xc] * sizeY;
                    Vector3 top = new Vector3(xc * sp, y, zr * sp);
                    Color c = Color.Lerp(ground, snowColour, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(snowLine - 150f, snowLine + 150f, baseY + y)));
                    col[vi] = c;
                    v[vi++] = top;
                    col[vi] = c;
                    v[vi++] = new Vector3(top.x, y - depth, top.z);
                }
                for (int k = 0; k < perSide - 1; k++)
                {
                    int a = start + 2 * k, b = a + 1, c = a + 2, d = a + 3;
                    // both faces: the strip is seen from either side
                    tri[ti++] = a; tri[ti++] = c; tri[ti++] = b;
                    tri[ti++] = b; tri[ti++] = c; tri[ti++] = d;
                    tri[ti++] = a; tri[ti++] = b; tri[ti++] = c;
                    tri[ti++] = b; tri[ti++] = d; tri[ti++] = c;
                }
            }
            Mesh m = t.Skirt;
            m.Clear();
            m.vertices = v;
            m.triangles = tri;
            m.colors = col;
            // Normals up: lit like the ground around it (the two faces' own normals would cancel out to black).
            Vector3[] up = new Vector3[v.Length];
            for (int i = 0; i < up.Length; i++) up[i] = Vector3.up;
            m.normals = up;
            m.RecalculateBounds();
        }

        // ---- seams between levels -----------------------------------------------------------------------------------------------

        private const int North = 0, South = 1, West = 2, East = 3;

        // The level-l node holding native point (row, col).
        private static Node NodeAt(int level, int row, int col)
        {
            int size = 256 << level;
            return new Node(level, LowGridStore.FloorDiv(row + 256, size), LowGridStore.FloorDiv(col + 256, size));
        }

        // A native point just across side s of n, in the middle of that side.
        private static void Across(Node n, int s, out int row, out int col)
        {
            int half = n.N / 2;
            row = s == North ? n.Row0 - 1 : s == South ? n.Row0 + n.N + 1 : n.Row0 + half;
            col = s == West ? n.Col0 - 1 : s == East ? n.Col0 + n.N + 1 : n.Col0 + half;
        }

        // Per side: the coarser level n is stitched to. A wanted coarser neighbour once it is drawn; until then the one already
        // stitched to while it is still drawn (no crack while the neighbours change); else none.
        private int[] StitchFor(Node n, int[] applied)
        {
            int[] st = { -1, -1, -1, -1 };
            for (int s = 0; s < 4; s++)
            {
                int row, col;
                Across(n, s, out row, out col);
                for (int m = n.L + 1; m <= MaxLevel; m++)
                    if (desired.Contains(NodeAt(m, row, col)))
                    {
                        if (shown.ContainsKey(NodeAt(m, row, col))) st[s] = m;
                        break;
                    }
                if (st[s] < 0 && applied != null && applied[s] > n.L && shown.ContainsKey(NodeAt(applied[s], row, col))) st[s] = applied[s];
            }
            return st;
        }

        // Drawn tiles whose sides no longer match their neighbours are redrawn.
        private void CheckSeams()
        {
            foreach (KeyValuePair<Node, Tile> kv in shown)
            {
                Node n = kv.Key;
                if (!desired.Contains(n) || preparing.ContainsKey(n) || rebuild.Contains(n) || seamRebuild.Contains(n)) continue;
                int[] want = StitchFor(n, kv.Value.Stitch);
                int[] have = kv.Value.Stitch;
                for (int s = 0; s < 4; s++)
                    if (have == null || want[s] != have[s])
                    {
                        seamRebuild.Add(n);
                        break;
                    }
            }
        }

        // A coarser tile was redrawn (new data): the finer tiles stitched to it follow.
        private void MarkStitchedTo(Node c)
        {
            foreach (KeyValuePair<Node, Tile> kv in shown)
            {
                int[] st = kv.Value.Stitch;
                if (kv.Key.L >= c.L || st == null || !desired.Contains(kv.Key)) continue;
                for (int s = 0; s < 4; s++)
                {
                    if (st[s] != c.L) continue;
                    int row, col;
                    Across(kv.Key, s, out row, out col);
                    if (NodeAt(c.L, row, col).Equals(c)) seamRebuild.Add(kv.Key);
                }
            }
        }

        // Side s of n (heights h, row 0 = south) set to the level-`level` tile's edge: its vertices every 4 << level native px,
        // computed as that tile computes them (its low grid sample, sea floor clamp, hybrid mask), linearly interpolated. False when
        // a low grid it needs is not loaded (the side stays as it is).
        private bool StitchSide(Node n, float[,] h, int s, int level, float floor)
        {
            int row, col;
            Across(n, s, out row, out col);
            Node c = NodeAt(level, row, col);
            int res = n.Res, step = n.Step, cs = 4 << level;
            bool alongCols = s == North || s == South;
            int fixedPos = s == North ? n.Row0 : s == South ? n.Row0 + n.N : s == West ? n.Col0 : n.Col0 + n.N;
            int start = alongCols ? n.Col0 : n.Row0;
            float[] line = new float[res];
            int prevPos = int.MinValue;
            float prevA = 0f, prevB = 0f;
            for (int k = 0; k < res; k++)
            {
                int p = start + k * step;
                int a = LowGridStore.FloorDiv(p + 256, cs) * cs - 256;
                if (a != prevPos)
                {
                    float va, vb = 0f;
                    if (!CoarseVertex(c, alongCols ? fixedPos : a, alongCols ? a : fixedPos, floor, out va)) return false;
                    if (p != a && !CoarseVertex(c, alongCols ? fixedPos : a + cs, alongCols ? a + cs : fixedPos, floor, out vb)) return false;
                    prevPos = a;
                    prevA = va;
                    prevB = vb;
                }
                float t = (p - a) / (float)cs;
                line[k] = t == 0f ? prevA : prevA + (prevB - prevA) * t;
            }
            for (int k = 0; k < res; k++)
            {
                if (s == North) h[res - 1, k] = line[k];
                else if (s == South) h[0, k] = line[k];
                else if (s == West) h[res - 1 - k, 0] = line[k];
                else h[res - 1 - k, res - 1] = line[k];
            }
            return true;
        }

        // The height of tile c (level >= 1) at its vertex on native (row, col), exactly as Prepare makes it.
        private bool CoarseVertex(Node c, int row, int col, float floor, out float v)
        {
            v = 0f;
            int nb = 1 << (c.L - 1);
            int rr = row - c.Row0, cc = col - c.Col0;
            if (rr < 0 || cc < 0 || rr > c.N || cc > c.N) return false;
            int a = Math.Min(rr / Native, nb - 1), b = Math.Min(cc / Native, nb - 1);
            LowGridStore.Grid g = lows.Load(c.I * nb + a, c.J * nb + b, full);
            if (g == null) return false;
            int li = (rr - a * Native) / LowGridStore.Step, lj = (cc - b * Native) / LowGridStore.Step;
            v = Mathf.Max(g.Values[li * LowGridStore.Samples + lj], floor);
            if (mask != null) v = mask.Apply(col * BlockTerrain.Spacing, -row * BlockTerrain.Spacing, v);
            return true;
        }

        private static void Widen(Prepared r, float v)
        {
            if (v < r.BaseY)
            {
                r.SizeY += r.BaseY - v + 1f;
                r.BaseY = v - 1f;
            }
            if (v > r.BaseY + r.SizeY) r.SizeY = v - r.BaseY + 1f;
        }

        // The four edge lines of a normalized heightmap (row 0 = south).
        private static void ApplyEdges(TerrainData data, float[,] hn)
        {
            int res = hn.GetLength(0);
            float[,] row = new float[1, res];
            float[,] colm = new float[res, 1];
            for (int k = 0; k < res; k++) row[0, k] = hn[0, k];
            data.SetHeights(0, 0, row);
            for (int k = 0; k < res; k++) row[0, k] = hn[res - 1, k];
            data.SetHeights(0, res - 1, row);
            for (int k = 0; k < res; k++) colm[k, 0] = hn[k, 0];
            data.SetHeights(0, 0, colm);
            for (int k = 0; k < res; k++) colm[k, 0] = hn[k, res - 1];
            data.SetHeights(res - 1, 0, colm);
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
                     ", ready " + ready.Count + "); built " + built + ", redrawn " + rebuilt + ", seams redrawn " + seamRedraws + ", removed " + removed + ", new objects " + created +
                     ", pooled " + pooled + "; main-thread apply avg " + (applyCount > 0 ? applyMs / applyCount : 0).ToString("0.0") + " ms, max " +
                     applyMax.ToString("0.0") + " ms; tick max " + tickMax.ToString("0.0") + " ms, hitches>16ms " + hitches + "; prepare avg " +
                     (prepCount > 0 ? prepMs / prepCount : 0).ToString("0") + " ms off-thread; data: blocks " + fullGen + " generated / " + fullDisk +
                     " disk, low grids " + lowGen + " generated / " + lowLatent + " cached / " + lowFromFull + " from blocks" +
                     (failedRequests > 0 ? ", " + failedRequests + " failed" : "") + "; memory " + full.Loaded + " blocks, " + lows.Count +
                     " low grids; at (" + (pos.x / 1000f).ToString("0.0") + ", " + (pos.y / 1000f).ToString("0.0") + ") km, " +
                     velocity.magnitude.ToString("0") + " m/s");
            built = rebuilt = removed = created = fullGen = fullDisk = lowGen = lowFromFull = lowLatent = failedRequests = seamRedraws = 0;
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
