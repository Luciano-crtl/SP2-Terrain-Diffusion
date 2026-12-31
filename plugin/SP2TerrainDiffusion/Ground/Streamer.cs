using System;
using System.Collections.Concurrent;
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
    // Worlds with TerrainSR have two more levels near the camera, with collision, from the 7.5 m units of FineStore (/fine):
    //   L-1  3.84 km  257² (15 m) = one unit, every 2nd sample;  L-2  1.92 km  257² (7.5 m) = a quarter of a unit
    // A 30 m tile only splits into them once its four units are in memory, and not while the aircraft is low over it.
    // Around rivers right at the camera there are two levels more, made here from the L-2 ground and the rivers' curves (RiverDetail):
    //   L-3  0.96 km  257² (3.75 m);  L-4  0.48 km  257² (1.9 m). Only tiles with a river in or beside them split that far.
    // Seams: a tile next to a coarser one takes, along that side, the coarser tile's own edge (its vertices linearly interpolated, as
    // the coarser tile draws it), so the two meet without T-junction cracks. When the neighbour changes the tile is redrawn; when only
    // its sides change, only its four edge lines are written (no splat, same vertical range).
    internal sealed class Streamer
    {
        public const int MaxLevel = 3;
        private const int FinestLevel = -4;
        private const int Q = 16;         // node edges are counted in 16ths of a native px (the 1.9 m samples)
        private const int FineQ = Q / FineStore.Sub;            // 4: of them between two of a fine unit's 7.5 m samples
        private const int HalfQ = BlockTerrain.Block / 2 * Q;   // 4096: the grid of nodes starts this far before native px 0
        private const int NoStitch = -99;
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

            public int NQ => 256 << (L + 4);        // 16ths of a px per edge
            public int Row0Q => I * NQ - HalfQ;     // north edge
            public int Col0Q => J * NQ - HalfQ;     // west edge
            public int N => NQ / Q;                 // native px per edge
            public int Row0 => Row0Q / Q;           // L0 and coarser: native row of the north edge
            public int Col0 => Col0Q / Q;
            public int Res => L <= 0 ? 257 : 65;
            public int StepQ => NQ / (Res - 1);
            public int Step => StepQ / Q;           // L0 and coarser
            public float Size => NQ * (BlockTerrain.Spacing / Q);
            public float XMin => Col0Q * (BlockTerrain.Spacing / Q);
            public float ZMin => -(Row0Q + NQ) * (BlockTerrain.Spacing / Q);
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
            public bool NoClimate;   // painted without the climate of a part of it
            public Splat.SnowLines Snow;
            public double Ms;
            public int[] Stitch;     // per side (N, S, W, E): the coarser level stitched to, or NoStitch
            public bool SeamOnly;   // redrawn only because a side changed
            public RiverDetail.Result Detail;   // L-3 and L-4
            public Cutter.Lid Lid;   // where a tunnel opens the ground
        }

        private sealed class Tile
        {
            public Node Key;
            public GameObject Go;
            public Terrain Terrain;
            public TerrainData Data;
            public bool UsedLatent;
            public bool NoClimate;
            public float SnowLine;   // where the snow starts here (m), for the strips at its edges
            public bool Registered;
            public int[] Stitch;
            public float BaseY, SizeY, PixelError;
            public Mesh Skirt;
            public RiverDetail.Result Detail;
            public CutGround Cut;
        }

        // The water of a tile finer than 7.5 m, for WaterStreamer.
        internal struct DetailTile
        {
            public RiverDetail.Result Data;
            public float X, Z, Step;     // its centre, the distance between its samples (m)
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
        private readonly Biomes biomes;
        private int climateSeen;           // Biomes.Version the tiles on screen were checked against
        private readonly float[] split = new float[MaxLevel + 1];
        private readonly float[] fineSplit = new float[4];   // L0 -> L-1, L-1 -> L-2, L-2 -> L-3, L-3 -> L-4
        private int finest;                // the finest level this world uses: -4, or -2 without the rivers' own ground
        private int distancesRead;         // DetailDistances.Version the distances above are from
        private readonly ConcurrentDictionary<Node, RiverDetail.Result> details = new ConcurrentDictionary<Node, RiverDetail.Result>();
        private readonly Dictionary<long, Task> riverReads = new Dictionary<long, Task>();
        private readonly FineStore fine;   // null without TerrainSR
        private const float FineMargin = 1500f;   // units are asked for this much before they are needed (m)
        private readonly Dictionary<long, Task<bool>> fineReads = new Dictionary<long, Task<bool>>();   // looks on the disk
        private readonly HashSet<long> fineToMake = new HashSet<long>();   // not on the disk

        private readonly Dictionary<Node, Tile> shown = new Dictionary<Node, Tile>();
        private readonly HashSet<Node> desired = new HashSet<Node>();
        private readonly Dictionary<Node, Task<Prepared>> preparing = new Dictionary<Node, Task<Prepared>>();
        private readonly Dictionary<Node, Prepared> waiting = new Dictionary<Node, Prepared>();   // missing data
        private readonly List<Prepared> ready = new List<Prepared>();
        private readonly HashSet<Node> rebuild = new HashSet<Node>();
        private readonly HashSet<Node> seamRebuild = new HashSet<Node>();   // only the sides changed
        private readonly Stack<Tile>[] pool = new Stack<Tile>[MaxLevel - FinestLevel + 1];   // index: level - FinestLevel
        private readonly Dictionary<long, Request> fullRequests = new Dictionary<long, Request>();
        private readonly Dictionary<long, Request> lowRequests = new Dictionary<long, Request>();
        private readonly Dictionary<long, Request> fineRequests = new Dictionary<long, Request>();

        private Vector2 pos, lastPos, velocity;
        private float lastPosTime = -1f, nextSelect, nextTrim, nextServerAsk, nextStats;
        private bool started;
        private float above;               // the camera's height over the ground: fine tiles count it as distance
        private Vector2? lowAircraft;      // where the aircraft is while it is close to the ground

        // A second place to have fine ground ready at (the destination of a teleport).
        public Vector2? FineFocus;

        // ---- stats ----
        private int built, rebuilt, removed, created, fullGen, fullDisk, lowGen, lowFromFull, lowLatent, failedRequests, seamRedraws, fineMade, fineDisk;
        private double applyMs, applyMax, tickMax, prepMs;
        private int applyCount, prepCount, hitches, hitchesCollecting, collectionsSeen = -1;

        public IHeightField Field { get; }

        public Streamer(WorldDefinition world, GameObject root, HybridMask mask)
        {
            this.world = world;
            this.root = root;
            this.mask = mask;
            string folder = WorldStore.FolderOf(world.Id);
            full = new BlockTerrain(folder, world.Seed, Addons.ReservedZones.GenerationKey(world));
            lows = new LowGridStore(folder);
            fine = world.UsesFineGround ? new FineStore(folder, full, world.RiverSize, world.VerticalExaggeration) : null;
            ReadDistances();
            Field = new StreamField(full, lows, mask, fine);
            splat = Splat.Create();
            biomes = new Biomes(world, full);
            for (int l = 0; l < pool.Length; l++) pool[l] = new Stack<Tile>();
            if (splat != null) Log.Info("[STREAM] splat layers: " + splat.Describe());
            if (fine != null)
                Log.Info("[STREAM] TerrainSR: 15 m ground within " + (fineSplit[0] / 1000f).ToString("0.#", CultureInfo.InvariantCulture) + " km, 7.5 m within " +
                         (fineSplit[1] / 1000f).ToString("0.#", CultureInfo.InvariantCulture) + " km" + (finest < -2
                             ? "; around rivers 3.8 m within " + (fineSplit[2] / 1000f).ToString("0.##", CultureInfo.InvariantCulture) + " km, 1.9 m within " +
                               (fineSplit[3] / 1000f).ToString("0.##", CultureInfo.InvariantCulture) + " km" : ""));
        }

        public BlockTerrain Full => full;

        public Biomes Climate => biomes;

        // The settings' distances: at the start and when one changed (the flight panel).
        private void ReadDistances()
        {
            if (distancesRead == DetailDistances.Version) return;
            bool first = distancesRead == 0;
            distancesRead = DetailDistances.Version;
            for (int k = 0; k < 4; k++) fineSplit[k] = DetailDistances.Km(-1 - k) * 1000f;
            for (int l = 1; l <= MaxLevel; l++) split[l] = DetailDistances.Km(l - 1) * 1000f;
            finest = FinestOf(world);
            if (!first)
                Log.Info("[STREAM] detail distances now (km): " + string.Join(" / ", Enumerable.Range(DetailDistances.Finest, 8).Where(l => l >= finest)
                    .Select(l => DetailDistances.Step(l).ToString("0.#", CultureInfo.InvariantCulture) + " m " +
                                 DetailDistances.Km(l).ToString("0.##", CultureInfo.InvariantCulture))));
        }

        // The finest level a world uses with the settings of now.
        public static int FinestOf(WorldDefinition world)
        {
            return !world.UsesFineGround ? 0 : world.Hydrology && TdConfig.RiverGround.Value ? FinestLevel : -2;
        }

        // ---- for the flight panel ----

        public int Finest => finest;
        public int Wanted => desired.Count;
        public int Building => preparing.Count + ready.Count;
        // Everything wanted at 30 m or finer is drawn as it should be (coarser ground far away may still be missing).
        public bool Settled => Building == 0 && readAgain.Count == 0 && desired.Count > 0 && desired.All(n => n.L > 0 || shown.ContainsKey(n) && !rebuild.Contains(n));
        public int MissingBlocks { get; private set; }     // still to come from the generator: 15 km blocks of 30 m ground,
        public int MissingLow { get; private set; }        // their low-resolution grids,
        public int MissingFine { get; private set; }       // pieces of 7.5 m ground

        private double costMs, costWorst;
        private int costFrames;

        // Main-thread milliseconds a frame since the last call.
        public void TakeCost(out double average, out double worst)
        {
            average = costFrames > 0 ? costMs / costFrames : 0;
            worst = costWorst;
            costMs = costWorst = 0;
            costFrames = 0;
        }

        // Wanted tiles that are not in place yet, and every tile that is.
        public void Tiles(List<TileInfo> into)
        {
            foreach (Node n in shown.Keys) into.Add(Info(n, desired.Contains(n) ? TileState.Shown : TileState.Leaving));
            foreach (Node n in desired)
                if (!shown.ContainsKey(n)) into.Add(Info(n, waiting.ContainsKey(n) ? TileState.Missing : TileState.Building));
        }

        private static TileInfo Info(Node n, TileState state)
        {
            return new TileInfo { Level = n.L, X = n.XMin, Z = n.ZMin, Size = n.Size, State = state };
        }

        // The pieces of ground asked of the generator right now.
        public void Asked(List<PieceInfo> into)
        {
            foreach (Dictionary<long, Request> table in new[] { fullRequests, lowRequests, fineRequests })
                foreach (KeyValuePair<long, Request> kv in table)
                {
                    if (kv.Value.Task == null) continue;
                    int i, j;
                    BlockOfKey(kv.Key, out i, out j);
                    Node n = new Node(table == fineRequests ? -1 : 1, i, j);
                    into.Add(new PieceInfo { X = n.XMin, Z = n.ZMin, Size = n.Size });
                }
        }

        public int Shown => shown.Count;

        // Height of the ground as drawn at (x, z), NaN where it is coarser than 30 m.
        public float DrawnHeight(float x, float z)
        {
            float q = Q / BlockTerrain.Spacing;
            for (int l = finest; l <= 0; l++)
            {
                int nq = new Node(l, 0, 0).NQ;
                Node n = new Node(l, Mathf.FloorToInt((-z * q + HalfQ) / nq), Mathf.FloorToInt((x * q + HalfQ) / nq));
                if (shown.TryGetValue(n, out Tile t)) return t.BaseY + t.Data.GetInterpolatedHeight((x - n.XMin) / n.Size, (z - n.ZMin) / n.Size);
            }
            return float.NaN;
        }

        public const int NotDrawn = int.MaxValue;

        // The level of the tile on screen at (x, z), NotDrawn where it is coarser than 30 m.
        public int DrawnLevel(float x, float z)
        {
            float q = Q / BlockTerrain.Spacing;
            for (int l = finest; l <= 0; l++)
            {
                int nq = new Node(l, 0, 0).NQ;
                if (shown.ContainsKey(new Node(l, Mathf.FloorToInt((-z * q + HalfQ) / nq), Mathf.FloorToInt((x * q + HalfQ) / nq)))) return l;
            }
            return NotDrawn;
        }

        // Tiles with an airfield, a road or a field are drawn closer to their heights, or the ground would stand through the pavement far away.
        public void Sharpen()
        {
            foreach (Tile t in shown.Values) Sharpen(t);
        }

        private void Sharpen(Tile t)
        {
            if (t.Key.L > 0) return;
            float error = t.PixelError;
            if (TdConfig.RoadsEnabled.Value && Civil.Roads.Touches(t.Key.XMin, t.Key.ZMin, t.Key.Size)) error = Mathf.Min(TdConfig.RoadPixelError.Value, error);
            else if (Civil.Farms.Shown.Touches(t.Key.XMin, t.Key.ZMin, t.Key.Size) || Civil.Villages.Known.Touches(t.Key.XMin, t.Key.ZMin, t.Key.Size)) error = Mathf.Min(TdConfig.RoadPixelError.Value, error);
            if (Civil.Airfields.Touches(t.Key.XMin, t.Key.ZMin, t.Key.Size)) error = Mathf.Min(TdConfig.AirportPixelError.Value, error);
            if (t.Terrain.heightmapPixelError != error) t.Terrain.heightmapPixelError = error;
        }

        // The ground of the 30 m tile (i, j) (block (i / 2, j / 2)'s quadrant) is on screen at 30 m or finer.
        public bool IsFinestShown(int i, int j) => Covered(new Node(0, i, j));

        private bool Covered(Node n)
        {
            if (shown.ContainsKey(n)) return true;
            if (fine == null || n.L <= FinestLevel) return false;
            return Covered(new Node(n.L - 1, n.I * 2, n.J * 2)) && Covered(new Node(n.L - 1, n.I * 2, n.J * 2 + 1)) &&
                   Covered(new Node(n.L - 1, n.I * 2 + 1, n.J * 2)) && Covered(new Node(n.L - 1, n.I * 2 + 1, n.J * 2 + 1));
        }

        // The same for a fine unit (128 px) at 15 m or finer.
        public bool IsFineShown(int u, int v) => fine != null && Covered(new Node(-1, u, v));

        // The fine units in memory (none without TerrainSR).
        public void FineUnits(HashSet<long> into)
        {
            if (fine != null) fine.Keys(into);
        }

        // The tiles finer than 7.5 m on screen, with their water.
        public void DetailTiles(List<DetailTile> into)
        {
            foreach (KeyValuePair<Node, Tile> kv in shown)
            {
                RiverDetail.Result d = kv.Value.Detail;
                if (kv.Key.L >= -2 || d == null || d.Levels == null) continue;
                Node n = kv.Key;
                into.Add(new DetailTile { Data = d, X = n.XMin + n.Size / 2f, Z = n.ZMin + n.Size / 2f, Step = n.Size / (n.Res - 1) });
            }
        }

        public bool HasFineUnit(int u, int v) => fine != null && fine.Has(u, v);

        // Fine ground is there for every 30 m tile within radius of p (always true without TerrainSR).
        public bool FineReady(Vector2 p, float radius)
        {
            if (fine == null) return true;
            foreach (Node n in TilesNear(p, radius))
                if (!HasFine(n)) return false;
            return true;
        }

        // The four units of a 30 m tile are in memory.
        private bool HasFine(Node n)
        {
            return fine.Has(n.I * 2, n.J * 2) && fine.Has(n.I * 2, n.J * 2 + 1) && fine.Has(n.I * 2 + 1, n.J * 2) && fine.Has(n.I * 2 + 1, n.J * 2 + 1);
        }

        // The 30 m tiles within radius of p.
        private static List<Node> TilesNear(Vector2 p, float radius)
        {
            List<Node> list = new List<Node>();
            float size = new Node(0, 0, 0).Size, half = Native / 2 * BlockTerrain.Spacing;
            int i0 = Mathf.FloorToInt((-p.y - radius + half) / size), i1 = Mathf.FloorToInt((-p.y + radius + half) / size);
            int j0 = Mathf.FloorToInt((p.x - radius + half) / size), j1 = Mathf.FloorToInt((p.x + radius + half) / size);
            for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
            {
                Node n = new Node(0, i, j);
                if (n.Distance(p) <= radius) list.Add(n);
            }
            return list;
        }

        // What the disk has of the fine ground around p, into memory now (worker threads, waited for).
        private void LoadFineNow(Vector2 p)
        {
            if (fine == null) return;
            List<Task> jobs = new List<Task>();
            foreach (Node n in TilesNear(p, fineSplit[0]))
                for (int k = 0; k < 4; k++)
                {
                    int u = n.I * 2 + k / 2, v = n.J * 2 + k % 2;
                    bool rivers = finest < -2 && new Node(-1, u, v).Distance(p) < fineSplit[2];
                    if (!fine.Has(u, v) || rivers)
                        jobs.Add(Task.Run(() =>
                        {
                            if (fine.Load(u, v) && rivers) fine.LoadRivers(u, v);
                        }));
                }
            Task.WaitAll(jobs.ToArray());
        }

        // ---- start --------------------------------------------------------------------------------------------------------------

        // First selection around p (absolute x/z). sync: everything whose data is on disk is built now (the aircraft is about to be
        // placed on it); the rest streams in.
        public void Start(Vector2 p, bool sync)
        {
            started = true;
            pos = lastPos = p;
            if (sync)
            {
                above = 0f;
                LoadFineNow(p);
                biomes.LoadNow(p, DetailDistances.Km(MaxLevel) * 1000f + 10000f);
            }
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
                Recycle(r);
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

        // The 30 m (or finer) tiles within radius of p, built now (a teleport is about to put the aircraft on them). Their blocks must be in memory or
        // on disk; false when one is missing. The rest of the view streams in as usual.
        public bool BuildAround(Vector2 p, float radius)
        {
            Stopwatch clock = Stopwatch.StartNew();
            started = true;
            pos = lastPos = p;
            velocity = Vector2.zero;
            above = 0f;
            lowAircraft = null;
            LoadFineNow(p);
            biomes.LoadNow(p, radius + 10000f);
            Select();
            List<Node> nodes = desired.Where(n => n.L <= 0 && n.Distance(p) <= radius && !shown.ContainsKey(n)).ToList();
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
                Recycle(job.Result);
            }
            Terrain.SetConnectivityDirty();
            Physics.SyncTransforms();
            Log.Info("[STREAM] " + nodes.Count + " tiles built around (" + (p.x / 1000f).ToString("0.0") + ", " + (p.y / 1000f).ToString("0.0") + ") km in " +
                     clock.Elapsed.TotalMilliseconds.ToString("0") + " ms" + (all ? "" : "; some blocks are missing"));
            return all;
        }

        // ---- per frame ----------------------------------------------------------------------------------------------------------

        // cameraY: height above the sea. aircraft: the player's aircraft (absolute), null when there is none.
        public void Tick(Vector2 camera, float cameraY, Vector3? aircraft)
        {
            Stopwatch clock = Stopwatch.StartNew();
            int collections = GC.CollectionCount(0);
            if (collectionsSeen < 0) collectionsSeen = collections;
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

            biomes.Tick(camera, DetailDistances.Km(MaxLevel) * 1000f + 10000f, now);
            if (biomes.Version != climateSeen)
            {
                climateSeen = biomes.Version;
                foreach (KeyValuePair<Node, Tile> kv in shown)
                    if (kv.Value.NoClimate) rebuild.Add(kv.Key);
            }
            CollectPrepared();
            CollectRequests(now);
            CollectReadAgain();
            if (now >= nextSelect)
            {
                nextSelect = now + 0.2f;
                if (fine != null)
                {
                    above = Mathf.Max(0f, cameraY - Mathf.Max(0f, Field.Height(camera.x, camera.y)));
                    lowAircraft = null;
                    if (aircraft.HasValue && aircraft.Value.y - Field.Height(aircraft.Value.x, aircraft.Value.z) < TdConfig.FineHoldHeight.Value)
                        lowAircraft = new Vector2(aircraft.Value.x, aircraft.Value.z);
                }
                Select();
                Retire();
                CheckSeams();
                StartPrepares();
                PlanRequests(now);
            }
            ApplyReady(clock);
            if (Civil.Roads.Cuts.Length > 0)
                foreach (Tile t in shown.Values) t.Cut.Look();
            if (now >= nextTrim)
            {
                nextTrim = now + 5f;
                Trim();
            }

            double ms = clock.Elapsed.TotalMilliseconds;
            if (ms > tickMax) tickMax = ms;
            if (ms > costWorst) costWorst = ms;
            costMs += ms;
            costFrames++;
            if (ms > 16.0)
            {
                hitches++;
                if (GC.CollectionCount(0) != collections) hitchesCollecting++;
            }
            Stats(now);
        }

        // The quadtree leaves wanted around the camera.
        private void Select()
        {
            ReadDistances();
            desired.Clear();
            float view = DetailDistances.Km(MaxLevel) * 1000f;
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
            if (n.L > 0 ? d < split[n.L] : SplitsFine(n, d))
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

        // A 30 m or 15 m tile closer than its distance (a little farther once it is split, so it doesn't go back and forth).
        private bool SplitsFine(Node n, float d)
        {
            if (fine == null || n.L <= finest) return false;
            bool whole = shown.ContainsKey(n);
            float limit = fineSplit[-n.L] * (whole ? 1f : 1.15f);
            if (d * d + above * above >= limit * limit) return false;
            if (n.L <= -2)
            {
                if (!HasRiver(n) || Civil.Airfields.Touches(n.XMin, n.ZMin, n.Size)) return false;   // the finest ground is rough
                return !(whole && lowAircraft.HasValue && n.Distance(lowAircraft.Value) < 150f);   // as below
            }
            if (n.L < 0) return true;   // the same unit as its parent's
            if (!HasFine(n)) return false;
            // Not under an aircraft on or near the ground: the new surface may be metres higher.
            return !(whole && lowAircraft.HasValue && n.Distance(lowAircraft.Value) < 200f);
        }

        // The fine unit a tile of L-1 or finer lies in.
        private static void UnitOf(Node n, out int u, out int v)
        {
            int per = 1 << (-1 - n.L);
            u = LowGridStore.FloorDiv(n.I, per);
            v = LowGridStore.FloorDiv(n.J, per);
        }

        // A river in or right beside the tile. Its unit's rivers are read the first time one asks (until then: no).
        private bool HasRiver(Node n)
        {
            int u, v;
            UnitOf(n, out u, out v);
            RiverDetail.Rivers r = fine.PeekRivers(u, v);
            if (r == null)
            {
                long key = FineStore.Key(u, v);
                Task reading;
                if (!riverReads.TryGetValue(key, out reading) || reading.IsCompleted)
                    riverReads[key] = Task.Run(() => fine.LoadRivers(u, v));
                return false;
            }
            if (r.Lines.Count == 0 || fine.Peek(u, v) == null) return false;
            float m = BlockTerrain.Spacing / Q;
            return r.Touches((n.Col0Q - (v * FineStore.Unit * Q - HalfQ)) * m, (n.Row0Q - (u * FineStore.Unit * Q - HalfQ)) * m, n.Size, 25f);
        }

        // The ground of an L-3 or L-4 tile (any thread; kept while it is in use). Null when its unit is no longer in memory.
        private RiverDetail.Result DetailOf(Node n)
        {
            RiverDetail.Result r;
            if (details.TryGetValue(n, out r)) return r;
            int u, v;
            UnitOf(n, out u, out v);
            float[] unit = fine.Peek(u, v);
            RiverDetail.Rivers rivers = fine.PeekRivers(u, v);
            if (unit == null || rivers == null) return null;
            int row0 = u * FineStore.Unit * Q - HalfQ, col0 = v * FineStore.Unit * Q - HalfQ;
            double m = BlockTerrain.Spacing / (double)Q;
            r = RiverDetail.Make(unit, FineStore.Samples, rivers, (n.Row0Q - row0) / FineQ, (n.Col0Q - col0) / FineQ, FineQ / n.StepQ,
                                 BlockTerrain.Spacing / FineStore.Sub, col0 * m, -row0 * m, Civil.Roads.Net, Civil.Farms.Shown, Civil.Villages.Known);
            details[n] = r;
            return r;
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

        // ---- ground that changed on the disk --------------------------------------------------------------------------------------

        private readonly Dictionary<long, Task<float[]>> readAgain = new Dictionary<long, Task<float[]>>();
        private readonly HashSet<Node> again = new HashSet<Node>();   // being prepared from the old ground

        public int GroundVersion { get; private set; }   // goes up when such ground is in memory

        // Blocks and fine units the server wrote anew: their tiles follow. The old ground stays until the new one is read.
        public void ReadAgain(IEnumerable<Vector2Int> blocks, IEnumerable<Vector2Int> units)
        {
            foreach (Vector2Int k in units)
            {
                if (fine == null) break;
                fine.Drop(k.x, k.y);
                Node unit = new Node(-1, k.x, k.y);
                foreach (Node n in details.Keys.Where(n => n.Inside(unit)).ToList())
                {
                    RiverDetail.Result gone;
                    details.TryRemove(n, out gone);   // not recycled: a worker may read it
                }
                Redraw(n => n.Equals(unit) || n.Inside(unit));
            }
            foreach (Vector2Int k in blocks)
            {
                if (full.Peek(k.x, k.y) == null && lows.Peek(k.x, k.y) == null) continue;
                int bi = k.x, bj = k.y;
                readAgain[BlockKey(bi, bj)] = Task.Run(() => full.ReadDisk(bi, bj));
            }
        }

        // The ground's colours where other airfields hold the woods low now.
        public void Repaint(Civil.Airfields.Field[] fields)
        {
            Redraw(n => n.L <= 1 && fields.Any(f =>
            {
                float dx = Mathf.Max(0f, Mathf.Max(n.XMin - f.X, f.X - n.XMin - n.Size)), dz = Mathf.Max(0f, Mathf.Max(n.ZMin - f.Z, f.Z - n.ZMin - n.Size));
                return dx * dx + dz * dz < f.Clear * f.Clear;
            }));
        }

        // Open pits came or went: their bare earth.
        public void PitsChanged(Civil.Villages old, Civil.Villages now)
        {
            if (old.PitCount == 0 && now.PitCount == 0) return;
            Redraw(n => n.L <= 2 && (old.Pits(n.XMin, n.ZMin, n.Size) != null) != (now.Pits(n.XMin, n.ZMin, n.Size) != null));
        }

        // Fields came or went: their colours, and the finest ground around rivers, level under them.
        public void FarmsChanged(Civil.Farms old, Civil.Farms now)
        {
            Func<Node, bool> on = n => old.Touches(n.XMin, n.ZMin, n.Size) != now.Touches(n.XMin, n.ZMin, n.Size) || old.Count != now.Count && now.Touches(n.XMin, n.ZMin, n.Size);
            Flatten(n => on(n));
            Redraw(n => n.L <= 2 && on(n));
            Sharpen();
        }

        // Tunnels came or went, or lie otherwise: the ground they open, and the strips at the edges they pass under.
        public void CutsChanged(IList<Cutter.Cut> cuts)
        {
            Redraw(n => cuts.Any(c => c.Touches(n.XMin, n.ZMin, n.Size) &&
                                      (n.L <= 0 || c.MinX < n.XMin || c.MinZ < n.ZMin || c.MaxX > n.XMin + n.Size || c.MaxZ > n.ZMin + n.Size)));
        }

        // Roads came: the finest river ground made without them is rough where they lie.
        public void RoadsChanged() => Flatten(n => Civil.Roads.Touches(n.XMin, n.ZMin, n.Size));

        private void Flatten(Func<Node, bool> where)
        {
            List<Node> old = details.Keys.Where(where).ToList();
            if (old.Count == 0) return;
            foreach (Node n in old) details.TryRemove(n, out _);   // not recycled: a worker may read it
            HashSet<Node> which = new HashSet<Node>(old);
            Redraw(which.Contains);
        }

        private void CollectReadAgain()
        {
            if (readAgain.Count == 0) return;
            foreach (KeyValuePair<long, Task<float[]>> kv in readAgain.Where(x => x.Value.IsCompleted).ToList())
            {
                readAgain.Remove(kv.Key);
                float[] values = kv.Value.IsFaulted ? null : kv.Value.Result;
                if (values == null) continue;
                int bi, bj;
                BlockOfKey(kv.Key, out bi, out bj);
                full.PutValues(bi, bj, values);
                lows.FromFull(bi, bj, values);
                Node block = new Node(1, bi, bj);
                Redraw(n => n.L >= 0 && (n.Equals(block) || n.Inside(block) || block.Inside(n)));
                GroundVersion++;
            }
        }

        private void Redraw(Func<Node, bool> which)
        {
            foreach (Node n in shown.Keys)
                if (which(n)) rebuild.Add(n);
            foreach (Node n in preparing.Keys.Concat(ready.Select(r => r.Key)))
                if (which(n)) again.Add(n);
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

        // The heights and texture of a tile that was put in place (or is not needed any more) serve the next one.
        private static void Recycle(Prepared r)
        {
            Buffers.Return(r.Normalized);
            Buffers.Return(r.Alpha);
            r.Normalized = null;
            r.Alpha = null;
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
                if (!desired.Contains(r.Key) && !shown.ContainsKey(r.Key))   // flew past it
                {
                    Recycle(r);
                    continue;
                }
                Stopwatch clock = Stopwatch.StartNew();
                Apply(r);
                if (again.Remove(r.Key)) rebuild.Add(r.Key);
                Recycle(r);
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
            float[,] h = Buffers.RentGrid(res);   // every sample is written below
            float floor = TdConfig.SeaFloorClamp.Value;

            if (n.L < -2)
            {
                r.Detail = fine == null ? null : DetailOf(n);
                if (r.Detail == null)   // dropped meanwhile: the next selection goes without it
                {
                    Buffers.Return(h);
                    r.Ms = clock.Elapsed.TotalMilliseconds;
                    return r;
                }
                for (int zr = 0; zr < res; zr++)
                {
                    int row = (res - 1 - zr) * RiverDetail.N;
                    for (int xc = 0; xc < res; xc++) h[zr, xc] = r.Detail.Heights[row + xc];
                }
            }
            else if (n.L < 0)
            {
                int stride = n.L == -1 ? 2 : 1, samples = n.L == -1 ? FineStore.Half : FineStore.Samples;
                int u, v;
                UnitOf(n, out u, out v);
                float[] unit = fine == null ? null : n.L == -1 ? fine.PeekHalf(u, v) : fine.Peek(u, v);
                if (unit == null)   // dropped meanwhile: the next selection goes without it
                {
                    Buffers.Return(h);
                    r.Ms = clock.Elapsed.TotalMilliseconds;
                    return r;
                }
                int oi = (n.Row0Q - (u * FineStore.Unit * Q - HalfQ)) / FineQ, oj = (n.Col0Q - (v * FineStore.Unit * Q - HalfQ)) / FineQ;
                for (int zr = 0; zr < res; zr++)
                {
                    int row = (oi / stride + res - 1 - zr) * samples + oj / stride;
                    for (int xc = 0; xc < res; xc++) h[zr, xc] = unit[row + xc];
                }
            }
            else if (n.L == 0)
            {
                int bi = LowGridStore.FloorDiv(n.I, 2), bj = LowGridStore.FloorDiv(n.J, 2);
                float[] block = full.GetIfOnDisk(bi, bj);
                if (block == null)
                {
                    r.MissingFull = new List<long> { BlockKey(bi, bj) };
                    Buffers.Return(h);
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
                    Buffers.Return(h);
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
            r.Stitch = new[] { NoStitch, NoStitch, NoStitch, NoStitch };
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
            {
                r.Alpha = splat.Paint(h, n.Size, n.L <= 0 ? Mathf.Clamp(TdConfig.AlphamapNear.Value, 16, 512) : Mathf.Clamp(TdConfig.AlphamapFar.Value, 16, 256),
                                      r.Detail != null ? r.Detail.Bed : null, TdConfig.Biomes.Value && biomes != null ? new Biomes.Reader(biomes) : null,
                                      n.XMin, n.ZMin, out r.Snow);
                r.NoClimate = !r.Snow.Complete;
            }
            r.Min = min;
            r.Max = max;
            for (int zr = 0; zr < res; zr++)
            for (int xc = 0; xc < res; xc++)
                h[zr, xc] = (h[zr, xc] - r.BaseY) / r.SizeY;
            r.Normalized = h;
            Cutter.Cut[] cuts = Civil.Roads.Cuts;
            if (n.L <= 0 && cuts.Length > 0) r.Lid = Cutter.Make(h, n.XMin, n.ZMin, n.Size, r.BaseY, r.SizeY, cuts);
            r.Ms = clock.Elapsed.TotalMilliseconds;
            return r;
        }

        // ---- main thread: tiles -------------------------------------------------------------------------------------------------

        private void Apply(Prepared r)
        {
            Node n = r.Key;
            Tile t;
            bool replacing = shown.TryGetValue(n, out t);
            if (replacing && r.SeamOnly && !rebuild.Contains(n) && t.BaseY == r.BaseY && t.SizeY == r.SizeY && r.Lid == null && !t.Cut.Open)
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
                if (n.L > FinestLevel) MarkStitchedTo(n);
            }
            else
            {
                t = pool[n.L - FinestLevel].Count > 0 ? pool[n.L - FinestLevel].Pop() : Create(n.L, r.Alpha != null ? r.Alpha.GetLength(0) : 16);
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
            t.Cut.Set(r.Lid);
            if (r.Alpha != null)
            {
                t.Data.SetAlphamaps(0, 0, r.Alpha);
                TerrainLook.SetSnow(t.Terrain, r.Snow.From);
                t.SnowLine = r.Snow.Middle;
            }
            t.Go.name = "SP2TD " + n;
            t.Go.transform.localPosition = new Vector3(n.XMin, r.BaseY, n.ZMin);
            UpdateSkirt(t, n, r.Normalized, r.SizeY);
            t.UsedLatent = r.UsedLatent;
            t.NoClimate = r.NoClimate;
            t.Detail = r.Detail;
            t.Stitch = r.Stitch;
            t.BaseY = r.BaseY;
            t.SizeY = r.SizeY;
            Sharpen(t);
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
            td.enableHolesTextureCompression = false;   // it would be compressed again at every change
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
            return new Tile { Go = go, Terrain = terrain, Data = td, PixelError = terrain.heightmapPixelError, Cut = new CutGround(terrain) };
        }

        private void Hide(Tile t)
        {
            seamRebuild.Remove(t.Key);
            if (t.Registered)
            {
                GameTerrainRegistry.Remove(t.Terrain);
                t.Registered = false;
            }
            Stack<Tile> spare = pool[t.Key.L - FinestLevel];
            if (spare.Count < Mathf.Max(0, TdConfig.PoolPerLevel.Value))
            {
                t.Go.SetActive(false);
                spare.Push(t);
                return;
            }
            UnityEngine.Object.Destroy(t.Go);
            UnityEngine.Object.Destroy(t.Data);
            if (t.Skirt != null) UnityEngine.Object.Destroy(t.Skirt);
            t.Cut.Destroy();
        }

        // ---- skirts ---------------------------------------------------------------------------------------------------------------
        // Unity simplifies each terrain's mesh in the distance (pixel error) and keeps the edges watertight only between connected
        // terrains of the same group, so where a tile meets one of another level the two meshes drop different edge vertices and small
        // holes open along the seam even though the heightmaps match. A vertical strip hanging from each edge (no collider) hides them.

        private static Material skirtMaterial;
        private static readonly Dictionary<int, SkirtArrays> skirtArrays = new Dictionary<int, SkirtArrays>();   // by the tile's samples a side

        // Filled again for every strip; the triangles and normals never change.
        private sealed class SkirtArrays
        {
            public readonly Vector3[] Vertices, Normals;
            public readonly Color[] Colors;
            public readonly int[] Triangles;

            public SkirtArrays(int perSide)
            {
                Vertices = new Vector3[4 * perSide * 2];
                Colors = new Color[Vertices.Length];
                // Normals up: lit like the ground around it (the two faces' own normals would cancel out to black).
                Normals = new Vector3[Vertices.Length];
                for (int i = 0; i < Normals.Length; i++) Normals[i] = Vector3.up;
                Triangles = new int[4 * (perSide - 1) * 12];
                int ti = 0;
                for (int s = 0; s < 4; s++)
                    for (int k = 0; k < perSide - 1; k++)
                    {
                        int a = s * perSide * 2 + 2 * k, b = a + 1, c = a + 2, d = a + 3;
                        // both faces: the strip is seen from either side
                        Triangles[ti++] = a; Triangles[ti++] = c; Triangles[ti++] = b;
                        Triangles[ti++] = b; Triangles[ti++] = c; Triangles[ti++] = d;
                        Triangles[ti++] = a; Triangles[ti++] = b; Triangles[ti++] = c;
                        Triangles[ti++] = b; Triangles[ti++] = d; Triangles[ti++] = c;
                    }
            }
        }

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
            SkirtArrays arrays;
            if (!skirtArrays.TryGetValue(res, out arrays)) skirtArrays[res] = arrays = new SkirtArrays(res);
            Vector3[] v = arrays.Vertices;
            Color[] col = arrays.Colors;
            Color ground = TdConfig.SkirtColor.Value, snowColour = new Color(0.9f, 0.92f, 0.95f, 1f);
            if (QualitySettings.activeColorSpace == ColorSpace.Linear)   // unlike a material's colour, vertex colours are not converted
            {
                ground = ground.linear;
                snowColour = snowColour.linear;
            }
            float baseY = t.Go.transform.localPosition.y, snowLine = t.SnowLine;
            // Not down into a tunnel.
            List<Cutter.Cut> under = null;
            foreach (Cutter.Cut c in Civil.Roads.Cuts)
                if (c.Touches(n.XMin - sp, n.ZMin - sp, n.Size + 2f * sp)) (under ?? (under = new List<Cutter.Cut>())).Add(c);
            float[] deep = new float[perSide], px = under != null ? new float[perSide] : null, pz = under != null ? new float[perSide] : null, ph = under != null ? new float[perSide] : null;
            int vi = 0;
            for (int s = 0; s < 4; s++)
            {
                for (int k = 0; k < perSide; k++) deep[k] = depth;
                if (under != null)
                {
                    for (int k = 0; k < perSide; k++)
                    {
                        int zr = s == 0 ? res - 1 : s == 1 ? 0 : k, xc = s == 2 ? 0 : s == 3 ? res - 1 : k;
                        px[k] = n.XMin + xc * sp;
                        pz[k] = n.ZMin + zr * sp;
                        ph[k] = baseY + hn[zr, xc] * sizeY;
                    }
                    Cutter.Depths(px, pz, ph, sp, under, deep);
                }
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
                    v[vi++] = new Vector3(top.x, y - deep[k], top.z);
                }
            }
            Mesh m = t.Skirt;
            if (m.vertexCount != v.Length)
            {
                m.Clear();
                m.vertices = v;
                m.triangles = arrays.Triangles;
                m.normals = arrays.Normals;
            }
            else m.vertices = v;
            m.colors = col;
            m.RecalculateBounds();
        }

        // ---- seams between levels -----------------------------------------------------------------------------------------------

        private const int North = 0, South = 1, West = 2, East = 3;

        // Points here are in 16ths of a native px. The level-l node holding point (row, col).
        private static Node NodeAt(int level, int row, int col)
        {
            int size = 256 << (level + 4);
            return new Node(level, LowGridStore.FloorDiv(row + HalfQ, size), LowGridStore.FloorDiv(col + HalfQ, size));
        }

        // A point just across side s of n, in the middle of that side.
        private static void Across(Node n, int s, out int row, out int col)
        {
            int half = n.NQ / 2;
            row = s == North ? n.Row0Q - 1 : s == South ? n.Row0Q + n.NQ + 1 : n.Row0Q + half;
            col = s == West ? n.Col0Q - 1 : s == East ? n.Col0Q + n.NQ + 1 : n.Col0Q + half;
        }

        // Per side: the coarser level n is stitched to. A wanted coarser neighbour once it is drawn; until then the one already
        // stitched to while it is still drawn (no crack while the neighbours change); else none.
        private int[] StitchFor(Node n, int[] applied)
        {
            int[] st = { NoStitch, NoStitch, NoStitch, NoStitch };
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
                if (st[s] == NoStitch && applied != null && applied[s] > n.L && shown.ContainsKey(NodeAt(applied[s], row, col))) st[s] = applied[s];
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

        // Side s of n (heights h, row 0 = south) set to the level-`level` tile's edge: its vertices every StepQ 16ths of a px,
        // computed as that tile computes them (its sample, sea floor clamp, hybrid mask), linearly interpolated. False when
        // data it needs is not loaded (the side stays as it is).
        private bool StitchSide(Node n, float[,] h, int s, int level, float floor)
        {
            int row, col;
            Across(n, s, out row, out col);
            Node c = NodeAt(level, row, col);
            int res = n.Res, step = n.StepQ, cs = c.StepQ;
            bool alongCols = s == North || s == South;
            int fixedPos = s == North ? n.Row0Q : s == South ? n.Row0Q + n.NQ : s == West ? n.Col0Q : n.Col0Q + n.NQ;
            int start = alongCols ? n.Col0Q : n.Row0Q;
            float[] line = new float[res];
            int prevPos = int.MinValue;
            float prevA = 0f, prevB = 0f;
            for (int k = 0; k < res; k++)
            {
                int p = start + k * step;
                int a = LowGridStore.FloorDiv(p + HalfQ, cs) * cs - HalfQ;
                if (a != prevPos)
                {
                    float va, vb = 0f;
                    if (!CoarseVertex(c, alongCols ? fixedPos : a, alongCols ? a : fixedPos, floor, out va)) return false;
                    // The next vertex too, also when p is on this one: the points after it use both.
                    if (k < res - 1 && !CoarseVertex(c, alongCols ? fixedPos : a + cs, alongCols ? a + cs : fixedPos, floor, out vb)) return false;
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

        // The height of tile c at its vertex on (row, col), in 16ths of a px, exactly as Prepare makes it.
        private bool CoarseVertex(Node c, int row, int col, float floor, out float v)
        {
            v = 0f;
            int rr = row - c.Row0Q, cc = col - c.Col0Q;
            if (rr < 0 || cc < 0 || rr > c.NQ || cc > c.NQ) return false;
            if (c.L < -2)
            {
                RiverDetail.Result d = fine == null ? null : DetailOf(c);
                if (d == null) return false;
                v = d.Heights[rr / c.StepQ * RiverDetail.N + cc / c.StepQ];
            }
            else if (c.L < 0)   // its unit
            {
                int u, w;
                UnitOf(c, out u, out w);
                float[] unit = fine == null ? null : c.L == -1 ? fine.PeekHalf(u, w) : fine.Peek(u, w);
                if (unit == null) return false;
                int samples = c.L == -1 ? FineStore.Half : FineStore.Samples;
                int oi = (c.Row0Q - (u * FineStore.Unit * Q - HalfQ)) / c.StepQ, oj = (c.Col0Q - (w * FineStore.Unit * Q - HalfQ)) / c.StepQ;
                v = unit[(oi + rr / c.StepQ) * samples + oj + cc / c.StepQ];
            }
            else if (c.L == 0)
            {
                int bi = LowGridStore.FloorDiv(c.I, 2), bj = LowGridStore.FloorDiv(c.J, 2);
                float[] block = full.GetIfOnDisk(bi, bj);
                if (block == null) return false;
                v = block[((c.I - bi * 2) * 256 + rr / Q) * BlockTerrain.Samples + (c.J - bj * 2) * 256 + cc / Q];
            }
            else
            {
                rr /= Q;
                cc /= Q;
                int nb = 1 << (c.L - 1);
                int a = Math.Min(rr / Native, nb - 1), b = Math.Min(cc / Native, nb - 1);
                LowGridStore.Grid g = lows.Load(c.I * nb + a, c.J * nb + b, full);
                if (g == null) return false;
                int li = (rr - a * Native) / LowGridStore.Step, lj = (cc - b * Native) / LowGridStore.Step;
                v = g.Values[li * LowGridStore.Samples + lj];
            }
            v = Mathf.Max(v, floor);
            if (mask != null) v = mask.Apply(col * (BlockTerrain.Spacing / Q), -row * (BlockTerrain.Spacing / Q), v);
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

            Dictionary<long, float> wantFine = WantFine(ahead);
            MissingBlocks = wantFull.Count;
            MissingLow = wantLow.Count;
            MissingFine = wantFine.Count;

            int max = Mathf.Max(1, TdConfig.MaxRequests.Value);
            int inFlight = fullRequests.Values.Count(r => r.Task != null) + lowRequests.Values.Count(r => r.Task != null) +
                           fineRequests.Values.Count(r => r.Task != null);
            if (inFlight >= max) return;
            bool open = Pregen.WorldOpenOnServer(world.Id);
            if (!open)
            {
                if ((wantFull.Count > 0 || wantLow.Count > 0 || wantFine.Count > 0) && now >= nextServerAsk)
                {
                    nextServerAsk = now + 2f;
                    Pregen.Request(world);   // same world: keeps what is running; else starts the server and opens the world
                }
                return;
            }
            foreach (var kv in wantFull.Select(x => new { x.Key, x.Value, Kind = Data.Full })
                         .Concat(wantLow.Select(x => new { x.Key, x.Value, Kind = Data.Low }))
                         .Concat(wantFine.Select(x => new { x.Key, x.Value, Kind = Data.Fine }))
                         .OrderBy(x => x.Value))
            {
                if (inFlight >= max) break;
                Dictionary<long, Request> table = kv.Kind == Data.Full ? fullRequests : kv.Kind == Data.Low ? lowRequests : fineRequests;
                Request req;
                if (table.TryGetValue(kv.Key, out req) && (req.Task != null || now < req.RetryAt)) continue;
                int bi, bj;
                BlockOfKey(kv.Key, out bi, out bj);
                req = new Request { Distance = kv.Value };
                bool unit = kv.Kind == Data.Fine;
                req.Task = ServerApi.Get((unit ? "/fine" : kv.Kind == Data.Full ? "/block" : "/lowres") + ServerApi.Query("world", world.Id,
                    unit ? "u" : "bi", bi, unit ? "v" : "bj", bj, "wait", 1, "order", Mathf.Round(kv.Value)), TdConfig.BlockRequestTimeout.Value + 5f);
                table[kv.Key] = req;
                inFlight++;
            }
        }

        private enum Data { Full, Low, Fine }

        // The fine units missing around the camera, where it is heading and the teleport's destination, which the disk doesn't have: looks
        // there first (worker threads).
        private Dictionary<long, float> WantFine(Vector2 ahead)
        {
            Dictionary<long, float> missing = new Dictionary<long, float>();
            if (fine == null) return missing;
            List<long> done = null;
            foreach (KeyValuePair<long, Task<bool>> kv in fineReads)
                if (kv.Value.IsCompleted) (done ?? (done = new List<long>())).Add(kv.Key);
            if (done != null)
                foreach (long k in done)
                {
                    if (!fineReads[k].IsFaulted && fineReads[k].Result) fineDisk++;
                    else fineToMake.Add(k);
                    fineReads.Remove(k);
                }

            float reach = Mathf.Sqrt(Mathf.Max(0f, fineSplit[0] * fineSplit[0] - above * above));
            if (reach > 0f)
            {
                WantFineAt(pos, reach + FineMargin, 2500f, missing);
                WantFineAt(ahead, reach + FineMargin, 4000f, missing);
            }
            if (FineFocus.HasValue) WantFineAt(FineFocus.Value, 1000f, 0f, missing);
            fineToMake.RemoveWhere(k => !missing.ContainsKey(k));
            foreach (long k in missing.OrderBy(x => x.Value).Select(x => x.Key).ToList())
            {
                if (fineToMake.Contains(k)) continue;
                missing.Remove(k);
                if (fineReads.ContainsKey(k) || fineReads.Count >= 4) continue;
                int u, v;
                BlockOfKey(k, out u, out v);
                fineReads[k] = Task.Run(() => fine.Load(u, v));
            }
            return missing;
        }

        // Whole 30 m tiles: they take their fine ground all at once. later: added to the distance, so the blocks in view come first.
        private void WantFineAt(Vector2 p, float radius, float later, Dictionary<long, float> missing)
        {
            foreach (Node n in TilesNear(p, radius))
                for (int k = 0; k < 4; k++)
                {
                    int u = n.I * 2 + k / 2, v = n.J * 2 + k % 2;
                    if (!fine.Has(u, v)) Want(missing, FineStore.Key(u, v), new Node(-1, u, v).Distance(p) + later);
                }
        }

        private static void Want(Dictionary<long, float> want, long key, float d)
        {
            float old;
            if (!want.TryGetValue(key, out old) || d < old) want[key] = d;
        }

        private void CollectRequests(float now)
        {
            Collect(fullRequests, Data.Full, now);
            Collect(lowRequests, Data.Low, now);
            Collect(fineRequests, Data.Fine, now);
        }

        private void Collect(Dictionary<long, Request> table, Data kind, float now)
        {
            bool isFull = kind == Data.Full;
            List<long> done = null;
            foreach (KeyValuePair<long, Request> kv in table)
            {
                Request req = kv.Value;
                if (req.Task == null || !req.Task.IsCompleted) continue;
                ServerReply reply = req.Task.Result;
                req.Task = null;
                int bi, bj;
                BlockOfKey(kv.Key, out bi, out bj);
                int bytes = reply.Body.Length;
                bool ok = false;
                if (reply.Ok)
                {
                    if (kind == Data.Fine)
                    {
                        ok = fine != null && fine.Put(bi, bj, reply.Body);
                        if (ok && ++fineMade <= 3)
                            Log.Info("[NET] fine ground (" + bi + "," + bj + ") " + Seconds(reply.Ms) + " (" + reply.Source + "), " +
                                     (req.Distance / 1000f).ToString("0.0") + " km away");
                    }
                    else if (isFull)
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
                string problem = ok ? null : reply.Ok ? "wrong size (" + bytes + " bytes)" : reply.Describe();
                reply.Release();   // the stores above copied it
                if (ok)
                {
                    (done ?? (done = new List<long>())).Add(kv.Key);
                    if (kind != Data.Fine) Release(kv.Key, isFull);
                }
                else
                {
                    failedRequests++;
                    req.RetryAt = now + 10f;
                    Log.Warn("[NET] " + (kind == Data.Fine ? "fine ground" : isFull ? "block" : "low grid") + " (" + bi + "," + bj + ") failed after " + Seconds(reply.Ms) + ": " +
                             problem + "; retrying in 10 s");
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
            if (fine != null)
            {
                float keep = fineSplit[0] * 1.15f + FineMargin + 2000f;
                Vector2 ahead = pos + velocity * Mathf.Max(0f, TdConfig.PrefetchSeconds.Value);
                fine.Trim((u, v) =>
                {
                    Node n = new Node(-1, u, v).Parent;
                    return n.Distance(pos) < keep || n.Distance(ahead) < keep || (FineFocus.HasValue && n.Distance(FineFocus.Value) < keep);
                });
            }
            bool idle = preparing.Count == 0 && ready.Count == 0;   // no worker or finished tile can still hold one
            foreach (Node n in details.Keys)
                if (!desired.Contains(n) && !shown.ContainsKey(n))
                {
                    RiverDetail.Result gone;
                    if (details.TryRemove(n, out gone) && idle) gone.Recycle();
                }
            foreach (long key in riverReads.Where(x => x.Value.IsCompleted).Select(x => x.Key).ToList()) riverReads.Remove(key);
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
            int[] count = new int[MaxLevel - FinestLevel + 1];
            foreach (Node n in shown.Keys) count[n.L - FinestLevel]++;
            return "tiles " + (finest < -2 ? "1.9 m " + count[0] + " / 3.8 m " + count[1] + " / " : "") +
                   (fine != null ? "7.5 m " + count[2] + " / 15 m " + count[3] + " / " : "") + "L0 " + count[4] + " / L1 " + count[5] + " / L2 " +
                   count[6] + " / L3 " + count[7];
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
                     ", pooled " + pooled + ", snow height kept on " + TerrainLook.SnowCheck() + "; main-thread apply avg " + (applyCount > 0 ? applyMs / applyCount : 0).ToString("0.0") + " ms, max " +
                     applyMax.ToString("0.0") + " ms; tick max " + tickMax.ToString("0.0") + " ms, hitches>16ms " + hitches + " (" + hitchesCollecting +
                     " in a garbage collection; " + (GC.CollectionCount(0) - collectionsSeen) + " collection(s) in all); prepare avg " +
                     (prepCount > 0 ? prepMs / prepCount : 0).ToString("0") + " ms off-thread; data: blocks " + fullGen + " generated / " + fullDisk +
                     " disk, low grids " + lowGen + " generated / " + lowLatent + " cached / " + lowFromFull + " from blocks" +
                     (fine != null ? ", fine units " + fineMade + " from the server / " + fineDisk + " disk" : "") +
                     (failedRequests > 0 ? ", " + failedRequests + " failed" : "") + "; memory " + full.Loaded + " blocks, " + lows.Count +
                     " low grids" + (fine != null ? ", " + fine.Count + " fine units" : "") + "; at (" + (pos.x / 1000f).ToString("0.0") + ", " + (pos.y / 1000f).ToString("0.0") + ") km, " +
                     velocity.magnitude.ToString("0") + " m/s");
            built = rebuilt = removed = created = fullGen = fullDisk = lowGen = lowFromFull = lowLatent = failedRequests = seamRedraws = fineMade = fineDisk = 0;
            applyMs = applyMax = tickMax = prepMs = 0;
            applyCount = prepCount = hitches = hitchesCollecting = 0;
            collectionsSeen = GC.CollectionCount(0);
        }

        public int Dispose()
        {
            int n = 0;
            foreach (Tile t in shown.Values.Concat(pool.SelectMany(p => p)))
            {
                if (t.Registered) GameTerrainRegistry.Remove(t.Terrain);
                if (t.Data != null) UnityEngine.Object.Destroy(t.Data);
                if (t.Go != null) UnityEngine.Object.Destroy(t.Go);
                t.Cut.Destroy();
                n++;
            }
            shown.Clear();
            foreach (Stack<Tile> p in pool) p.Clear();
            preparing.Clear();
            waiting.Clear();
            ready.Clear();
            fullRequests.Clear();
            lowRequests.Clear();
            fineRequests.Clear();
            fineReads.Clear();
            fineToMake.Clear();
            riverReads.Clear();
            details.Clear();
            return n;
        }
    }
}
