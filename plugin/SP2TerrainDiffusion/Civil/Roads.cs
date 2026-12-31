using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Civil
{
    // The roads in the flight: stretches of RoadMesh near the camera, on the bed the server levelled for them. A stretch is made by a worker from the
    // ground in memory and made again when finer ground arrives, so it never lies under it. Only those near the camera have something for the wheels.
    internal static class Roads
    {
        private const float Look = 0.5f, Leave = 1.15f, WheelsKm = 1.5f;
        private const int Workers = 2;

        private sealed class Stretch
        {
            public int Chunk;
            public GameObject Root, Seen, Wheels, Posts, Pools, Glow, Inside, Rails;
            public Mesh Mesh, PostMesh, PoolMesh, RailMesh;
            public RoadMesh Made;
            public Task<RoadMesh> Making;
            public double Ground = double.NaN, MakingFrom;   // what the ground was like that it is made for
            public float Distance, NotBefore;
            public int Refused;
        }

        public static volatile RoadNet Net = RoadNet.Empty;    // replaced as a whole: read by the workers
        public static volatile Cutter.Cut[] Cuts = new Cutter.Cut[0];     // of the tunnels on screen, where the ground must be open: as Net
        public static int Version { get; private set; }
        public static bool Reading => reading != null && !stopped;

        private static readonly Dictionary<int, Stretch> stretches = new Dictionary<int, Stretch>();
        private static readonly List<int> gone = new List<int>();
        private sealed class Civics
        {
            public RoadNet Net;
            public Villages Villages;
            public Farms Farms;
        }

        private static Task<Civics> reading;
        private static string known = "";
        private static Material[] materials, own;     // the airports' surfaces; those by RoadMesh part
        private static readonly List<Material> made = new List<Material>();
        private static float nextLook;
        private static bool stopped, told, moved;    // moved: tunnels may have come or gone
        private static int seen = -1, built;
        private static double worstMs;

        public static string Status
        {
            get
            {
                if (stopped) return "stopped by an error (see the log)";
                if (!TdConfig.RoadsEnabled.Value) return "off";
                return N(Net.Km) + " km known, " + stretches.Values.Count(s => s.Root != null) + " stretches in view; " + Villages.Known.Places.Count(p => !p.Farm) + " villages";
            }
        }

        // ---- the roads known ----------------------------------------------------------------------------------------------------------------

        // The server's files of roads, of the villages along them and of the farmland (Airfields asks for them).
        public static void Offer(string world, string folder, List<string> files, List<string> villages, List<string> farms)
        {
            files.Sort(StringComparer.Ordinal);
            villages.Sort(StringComparer.Ordinal);
            farms.Sort(StringComparer.Ordinal);
            string now = folder + "|" + string.Join("|", files) + "|" + string.Join("|", villages) + "|" + string.Join("|", farms);
            if (now == known || reading != null || stopped) return;
            known = now;
            string dir = Path.Combine(WorldStore.FolderOf(world), "civ", folder);
            float spacing = BlockTerrain.Spacing, square = 32f * spacing;    // within one tile of 7.5 m ground
            reading = Task.Run(() =>
            {
                Civics c = new Civics
                {
                    Net = new RoadNet(files.SelectMany(f => RoadNet.Read(File.ReadAllBytes(Path.Combine(dir, f)))).ToList(), spacing),
                    Farms = new Farms(farms.SelectMany(f => Farms.Read(File.ReadAllBytes(Path.Combine(dir, f)))).ToList(), square),
                };
                c.Villages = new Villages(villages.SelectMany(f => Villages.Read(File.ReadAllBytes(Path.Combine(dir, f)))).Concat(c.Farms.Farmsteads()).ToList());
                Streets.Dress(c.Net, c.Villages);
                return c;
            });
        }

        private static Villages painted = Villages.Empty;    // whose pits the ground's colours show

        private static void Collect()
        {
            if (reading == null || !reading.IsCompleted) return;
            Task<Civics> job = reading;
            reading = null;
            if (job.IsFaulted)
            {
                Log.Warn("[ROADS] reading the roads: " + job.Exception.GetBaseException().Message);
                known = "";   // the next answer of the server asks again
                return;
            }
            RoadNet old = Net;
            Net = job.Result.Net;
            Villages.Known = job.Result.Villages;
            Farms.Known = job.Result.Farms;
            Version++;
            Keep(old);
            Log.Info("[ROADS] " + Net.Ways.Count + " road(s), " + N(Net.Km) + " km, " + Net.Chunks.Count + " stretches; " + Villages.Known.Places.Count(p => !p.Farm) + " village(s) with " + Villages.Known.Count + " building(s) laid out; " + Farms.Known.Estates.Count + " farm(s), " + N(Farms.Known.Km2) + " km2 in " + Farms.Known.Count + " field(s)");
        }

        // Another region's roads came: the stretches that stand go on standing, under their new numbers.
        private static void Keep(RoadNet old)
        {
            Dictionary<Vector4, int> now = new Dictionary<Vector4, int>();
            for (int k = 0; k < Net.Chunks.Count; k++) now[Place(Net.Chunks[k])] = k;
            List<Stretch> all = stretches.Values.ToList();
            stretches.Clear();
            foreach (Stretch s in all)
            {
                if (now.TryGetValue(Place(old.Chunks[s.Chunk]), out int k) && !stretches.ContainsKey(k) && Alike(Net.Ways[Net.Chunks[k].Way], old.Ways[old.Chunks[s.Chunk].Way]))
                {
                    if (Net.Chunks[k].Meets != old.Chunks[s.Chunk].Meets) s.Ground = double.NaN;   // it meets another road now: made again
                    s.Making = null;
                    s.Chunk = k;
                    stretches[k] = s;
                }
                else Free(s);
            }
            nextLook = 0f;
        }

        private static bool Alike(RoadNet.Way a, RoadNet.Way b) => a.Kind == b.Kind && a.Main == b.Main && a.Tube == b.Tube && a.Half == b.Half;

        private static Vector4 Place(RoadNet.Chunk c) => new Vector4(c.X, c.Y, c.Z, c.To - c.From);

        // The road at the place or less than `beside` m from its edge.
        public static bool On(float x, float z, float beside) => Net.Near(x, z, beside);

        // The same, its pavements too.
        public static bool Paved(float x, float z, float beside) => Net.Near(x, z, beside, true);

        public static bool Touches(float xMin, float zMin, float size) => Net.Touches(xMin, zMin, size);

        // ---- every frame ----------------------------------------------------------------------------------------------------------------------

        public static void Tick(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            if (stopped) return;
            try
            {
                Collect();
                if (!TdConfig.RoadsEnabled.Value)
                {
                    if (stretches.Count > 0) Drop();
                    Open(ground);
                    seen = -1;
                    return;
                }
                if (Net.Chunks.Count == 0) return;
                Material[] now = Airports.Surfaces();
                if (now != null && !RailArt.Ready()) now = null;
                if (now != materials)
                {
                    Drop();
                    materials = now;
                    if (now != null) Mix();
                }
                if (materials == null)
                {
                    Open(ground);
                    return;
                }
                if (seen != Version)
                {
                    seen = Version;
                    ground.Sharpen();
                    ground.RoadsChanged();
                    ground.PitsChanged(painted, Villages.Known);
                    painted = Villages.Known;
                }
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + Look;
                    Survey(ground, camera, aircraft);
                }
                Put();
                Open(ground);
                if (Camera.main != null) Lift(Camera.main);
            }
            catch (Exception e)
            {
                Log.Error("[ROADS] the roads stopped: " + e);
                Drop();
                stopped = true;
                Open(ground);
            }
        }

        // The ground is opened for the tunnels that are on screen, and closed again where one is not any more.
        private static void Open(Streamer ground)
        {
            if (!moved) return;
            moved = false;
            Cutter.Cut[] old = Cuts, now = stretches.Values.Where(s => s.Root != null && s.Root.activeSelf).SelectMany(s => s.Made.Cuts).ToArray();
            List<Cutter.Cut> changed = now.Where(c => !old.Any(c.Same)).Concat(old.Where(c => !now.Any(c.Same))).ToList();
            if (changed.Count == 0) return;
            Cuts = now;
            ground.CutsChanged(changed);
        }

        // The surfaces by RoadMesh part.
        private static void Mix()
        {
            Unmix();
            Material concrete = materials[2], grass = GamePieces.Earth(concrete, "Grass_Dry_7"), lining = new Material(concrete) { name = "SP2TD tunnel wall" };
            lining.SetColor("_BaseColor", concrete.GetColor("_BaseColor") * new Color(0.62f, 0.62f, 0.6f, 1f));
            made.Add(lining);
            if (grass != null) made.Add(grass);
            own = new Material[RoadMesh.Parts];
            own[RoadMesh.Dark] = materials[0];
            own[RoadMesh.White] = materials[4];
            own[RoadMesh.Yellow] = materials[5];
            own[RoadMesh.Dirt] = materials[3];
            own[RoadMesh.Concrete] = concrete;
            own[RoadMesh.Grass] = grass != null ? grass : materials[3];
            own[RoadMesh.Lining] = lining;
            own[RoadMesh.Ballast] = RailArt.Ballast;
            own[RoadMesh.Track] = RailArt.Track;
        }

        private static void Unmix()
        {
            foreach (Material m in made)
                if (m != null) UnityEngine.Object.Destroy(m);
            made.Clear();
            own = null;
        }

        private static void Survey(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            float far = TdConfig.RoadsKm.Value * 1000f;
            bool tunnels = TdConfig.TunnelsEnabled.Value;
            RoadNet net = Net;
            StreamField field = ground.Field as StreamField;
            if (field == null) return;
            for (int k = 0; k < net.Chunks.Count; k++)
            {
                RoadNet.Chunk c = net.Chunks[k];
                if (!tunnels && net.Ways[c.Way].Tube)
                {
                    if (stretches.ContainsKey(k)) Remove(k);
                    continue;
                }
                float dx = c.X - camera.x, dz = c.Z - camera.y, d = Mathf.Max(0f, Mathf.Sqrt(dx * dx + dz * dz) - 0.5f * RoadNet.ChunkLength);
                if (stretches.TryGetValue(k, out Stretch s))
                {
                    s.Distance = d;
                    if (d > far * Leave) Remove(k);
                }
                else if (d < far) stretches[k] = new Stretch { Chunk = k, Distance = d };
            }
            int making = stretches.Values.Count(s => s.Making != null);
            foreach (Stretch s in stretches.Values.OrderBy(s => s.Distance))
            {
                RoadNet.Chunk c = net.Chunks[s.Chunk];
                bool drawn = s.Root != null && Drawn(ground, net, c);
                if (s.Root != null && s.Root.activeSelf != drawn)
                {
                    s.Root.SetActive(drawn);
                    moved |= s.Made.Cuts.Count > 0;
                }
                if (s.Root != null)
                {
                    Tyres(s);
                    Extras(s);
                }
                if (s.Making != null || making >= Workers || Time.unscaledTime < s.NotBefore) continue;
                double like = Like(field, net, c);
                if (like.Equals(s.Ground)) continue;       // NaN too: no ground there yet
                if (double.IsNaN(like)) continue;
                // Not under an aircraft that stands on it.
                if (s.Root != null && aircraft.HasValue && new Vector2(aircraft.Value.x - c.X, aircraft.Value.z - c.Z).magnitude < RoadNet.ChunkLength &&
                    aircraft.Value.y - field.Height(aircraft.Value.x, aircraft.Value.z) < 30f) continue;
                s.MakingFrom = like;
                RoadWater water = Water(ground);
                bool settled = s.Refused >= 4;
                s.Making = Task.Run(() => RoadMesh.Build(net, c, field.Lowest, field.Highest, water.Level, settled));
                making++;
            }
        }

        // The road at this place or less than `beside` m from its edge, standing now with its wheels' surface; its ground must be drawn already.
        // x and z move to its middle line when it is a bridge there: an aircraft beside it would end up in the river. NaN: no road, or it can't be.
        public static float StandNow(Streamer ground, ref float x, ref float z, float beside)
        {
            StreamField field = ground.Field as StreamField;
            if (stopped || !TdConfig.RoadsEnabled.Value || materials == null || field == null || !Net.Near(x, z, beside)) return float.NaN;
            float best = float.NaN, off = float.MaxValue, bx = x, bz = z;
            for (int k = 0; k < Net.Chunks.Count; k++)
            {
                RoadNet.Chunk c = Net.Chunks[k];
                if ((c.X - x) * (c.X - x) + (c.Z - z) * (c.Z - z) > RoadNet.ChunkLength * RoadNet.ChunkLength) continue;
                RoadNet.Way way = Net.Ways[c.Way];
                if (way.Tube) continue;      // the ground over it was meant
                way.Project(x, z, 0.5f * (c.From + c.To), 0.5f * (c.To - c.From), out float s, out float right);
                way.At(s, out double px, out double pz, out float y, out float dx, out float dz);
                float d = Mathf.Sqrt((float)((px - x) * (px - x) + (pz - z) * (pz - z)));
                float half = way.HalfAt(s);
                if (s < c.From - 1f || s > c.To + 1f || d > half + beside) continue;
                if (!stretches.TryGetValue(k, out Stretch t)) stretches[k] = t = new Stretch { Chunk = k };
                t.Distance = 0f;
                if (t.Root == null)
                {
                    double like = Like(field, Net, c);
                    RoadMesh m = double.IsNaN(like) ? null : RoadMesh.Build(Net, c, field.Lowest, field.Highest, Water(ground).Level, true);
                    if (m == null) continue;
                    t.Making = null;
                    t.Ground = like;
                    Show(t, m);
                }
                t.Root.SetActive(true);
                Tyres(t);
                bool bridge = t.Made.BridgeAt(s);
                float at = t.Made.HeightAt((float)(px - c.X), (float)(pz - c.Z)) + c.Y;
                if (float.IsNaN(at) || d >= off || !bridge && d > half) continue;
                off = d;
                best = at;
                bx = bridge ? (float)px : x;
                bz = bridge ? (float)pz : z;
            }
            x = bx;
            z = bz;
            if (!float.IsNaN(best)) Physics.SyncTransforms();
            return best;
        }

        // The ground is on screen at 30 m or finer all along: coarser, it may be metres off.
        private static bool Drawn(Streamer ground, RoadNet net, RoadNet.Chunk c)
        {
            for (int k = 0; k <= 2; k++)
            {
                net.Ways[c.Way].At(Mathf.Lerp(c.From, c.To, 0.5f * k), out double x, out double z, out float y, out float dx, out float dz);
                if (float.IsNaN(ground.DrawnHeight((float)x, (float)z))) return false;
            }
            return true;
        }

        // A number that changes when other ground is in memory under the stretch; NaN where there is none.
        private static double Like(StreamField field, RoadNet net, RoadNet.Chunk c)
        {
            double sum = 0.0;
            RoadNet.Way way = net.Ways[c.Way];
            for (int k = 0; k <= 8; k++)
            {
                way.At(Mathf.Lerp(c.From, c.To, k / 8f), out double x, out double z, out float y, out float dx, out float dz);
                sum = 1.7 * sum + field.Lowest(x, z) + 3.1 * field.Highest(x, z);
            }
            // The ground past its ends counts too (the next stretch must agree), but may be missing.
            for (int k = -2; k <= 2; k++)
            {
                float s = k < 0 ? c.From + 230f * k : c.To + 230f * k;
                if (k == 0 || s < 0f || s > way.Length) continue;
                way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                float h = field.Highest(x, z);
                sum = 1.7 * sum + (float.IsNaN(h) ? -1.0 : h);
            }
            // So does the ground of the roads it meets, whose heights it takes.
            for (int k = 0; k < 2; k++)
            {
                RoadNet.Joint j = k == 0 ? c.From < 60f ? way.Start : null : c.To > way.Length - 60f ? way.End : null;
                if (j == null) continue;
                if (j.Through != null) sum = 1.7 * sum + Beyond(field, j.Through, j.At);
                foreach (KeyValuePair<RoadNet.Way, bool> arm in j.Arms) sum = 1.7 * sum + Beyond(field, arm.Key, arm.Value ? 0f : arm.Key.Length);
            }
            return sum;
        }

        private static double Beyond(StreamField field, RoadNet.Way way, float at)
        {
            double sum = 0.0;
            for (int k = -2; k <= 2; k++)
            {
                way.At(Mathf.Clamp(at + 110f * k, 0f, way.Length), out double x, out double z, out float y, out float dx, out float dz);
                float h = field.Highest(x, z);
                sum = 1.7 * sum + (float.IsNaN(h) ? -1.0 : h);
            }
            return sum;
        }

        private static RoadWater waters;

        private static RoadWater Water(Streamer ground)
        {
            string folder = Path.Combine(WorldStore.FolderOf(TdFlight.World.Id), "blocks");
            if (waters == null || waters.Folder != folder) waters = new RoadWater(folder);
            return waters;
        }

        // One finished stretch a frame.
        private static int slow;     // stretches told of in the log

        private static void Put()
        {
            foreach (Stretch s in stretches.Values)
            {
                if (s.Making == null || !s.Making.IsCompleted) continue;
                Task<RoadMesh> job = s.Making;
                s.Making = null;
                s.Ground = s.MakingFrom;
                if (job.IsFaulted) throw job.Exception.GetBaseException();
                RoadMesh m = job.Result;
                if (m == null)       // its ground is not levelled yet, or not all there
                {
                    s.Ground = double.NaN;
                    s.NotBefore = Time.unscaledTime + 3f;
                    s.Refused++;
                    Free(s);
                    continue;
                }
                System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                Show(s, m);
                double took = clock.Elapsed.TotalMilliseconds;
                worstMs = Math.Max(worstMs, took);
                if (took > 20.0 && slow++ < 10)
                    Log.Info("[ROADS] a slow stretch: " + s.Root?.name + ", " + took.ToString("0.0", CultureInfo.InvariantCulture) + " ms, " + m.Triangles.Sum(t => t.Count) / 3 + " triangles, " + N(m.TunnelLength) + " m of tunnel, " + N(m.DeckLength) + " m of deck");
                built++;
                if (!told || built % 200 == 0)
                {
                    told = true;
                    Log.Info("[ROADS] " + built + " stretch(es) built, the slowest " + worstMs.ToString("0.0", CultureInfo.InvariantCulture) + " ms on the main thread; this one: " +
                             m.Triangles.Sum(t => t.Count) / 3 + " triangles, over its plan by up to " + N(m.HighestLift) + " m, " + N(m.DeckLength) + " m of deck");
                }
                return;
            }
        }

        private static void Show(Stretch s, RoadMesh m)
        {
            RoadNet.Chunk c = Net.Chunks[s.Chunk];
            bool active = s.Root != null && s.Root.activeSelf;    // a new one: when the ground on screen there is known to be fine enough
            if (s.Root == null) nextLook = 0f;
            Free(s);
            s.Made = m;
            moved |= m.Cuts.Count > 0;
            s.Root = new GameObject("SP2TD road " + c.Way + "/" + c.Index);
            s.Root.transform.SetParent(TdFlight.Root.transform, false);
            s.Root.transform.localPosition = new Vector3(c.X, c.Y, c.Z);
            s.Root.SetActive(active);
            Mesh mesh = s.Mesh = new Mesh { name = "SP2TD road", indexFormat = m.Vertices.Count / 3 > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(Points(m.Vertices));
            mesh.SetUVs(0, Pairs(m.Uvs));
            int[] used = Enumerable.Range(0, RoadMesh.Parts).Where(k => m.Triangles[k].Count > 0).ToArray();
            mesh.subMeshCount = used.Length;
            for (int k = 0; k < used.Length; k++) mesh.SetTriangles(m.Triangles[used[k]], k);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.UploadMeshData(true);
            s.Seen = new GameObject("Surface");
            s.Seen.transform.SetParent(s.Root.transform, false);
            s.Seen.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = s.Seen.AddComponent<MeshRenderer>();
            r.sharedMaterials = used.Select(k => own[k]).ToArray();
            r.shadowCastingMode = m.DeckLength > 0f || m.TunnelLength > 0f ? ShadowCastingMode.On : ShadowCastingMode.Off;
            Tyres(s);
            Extras(s);
        }

        // The posts and wires beside it, near the camera; the light of its lamps on the ground, near and after dark.
        private static void Extras(Stretch s)
        {
            RoadMesh m = s.Made;
            bool near = TdConfig.StreetsEnabled.Value && s.Distance < TdConfig.StreetsKm.Value * 1000f && m.PostVertices.Count > 0 && Houses.PostMaterials != null;
            if (near && s.Posts == null)
            {
                Mesh mesh = s.PostMesh = new Mesh { name = "SP2TD posts", indexFormat = m.PostVertices.Count / 3 > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                mesh.SetVertices(Points(m.PostVertices));
                int[] used = Enumerable.Range(0, RoadMesh.StreetParts).Where(k => m.PostTriangles[k].Count > 0).ToArray();
                mesh.subMeshCount = used.Length;
                for (int k = 0; k < used.Length; k++) mesh.SetTriangles(m.PostTriangles[used[k]], k);
                mesh.RecalculateNormals();
                mesh.UploadMeshData(true);
                s.Posts = Child(s, "Posts", mesh, used.Select(k => Houses.PostMaterials[k]).ToArray(), ShadowCastingMode.On);
            }
            else if (!near && s.Posts != null)
            {
                UnityEngine.Object.Destroy(s.PostMesh);
                UnityEngine.Object.Destroy(s.Posts);
                s.PostMesh = null;
                s.Posts = null;
            }
            bool close = s.Distance < TdConfig.StreetsKm.Value * 1000f && m.RailVertices.Count > 0;
            if (close && s.Rails == null)
            {
                Mesh mesh = s.RailMesh = new Mesh { name = "SP2TD rails", indexFormat = m.RailVertices.Count / 3 > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                mesh.SetVertices(Points(m.RailVertices));
                mesh.SetUVs(0, Pairs(m.RailUvs));
                mesh.SetTriangles(m.RailTriangles, 0);
                mesh.RecalculateNormals();
                mesh.RecalculateTangents();
                mesh.UploadMeshData(true);
                s.Rails = Child(s, "Rails", mesh, new[] { RailArt.Planks }, ShadowCastingMode.Off);
                s.Rails.transform.SetParent(s.Seen.transform, false);     // rises with the bed
            }
            else if (!close && s.Rails != null)
            {
                UnityEngine.Object.Destroy(s.RailMesh);
                UnityEngine.Object.Destroy(s.Rails);
                s.RailMesh = null;
                s.Rails = null;
            }
            // Those in a tunnel burn by day as well.
            bool inside = TdConfig.LightsEnabled.Value && m.TunnelLamps.Count > 0 && s.Distance < TdConfig.StreetsKm.Value * 1500f && Airports.Lamp != null;
            if (inside && s.Inside == null)
            {
                KeyValuePair<Vector3, Color32>[] at = new KeyValuePair<Vector3, Color32>[m.TunnelLamps.Count / 3];
                for (int k = 0; k < at.Length; k++)
                    at[k] = new KeyValuePair<Vector3, Color32>(new Vector3(m.TunnelLamps[3 * k], m.TunnelLamps[3 * k + 1], m.TunnelLamps[3 * k + 2]), StreetLights.Pale);
                s.Inside = Airports.Lamps(s.Root.transform, "Tunnel lamps", at, 0.5f, 1f);
            }
            else if (!inside && s.Inside != null)
            {
                UnityEngine.Object.Destroy(s.Inside);
                s.Inside = null;
            }
            bool shine = TdConfig.LightsEnabled.Value && StreetLights.Dark && m.Lamps.Count > 0;
            bool glow = shine && s.Distance < TdConfig.LightsKm.Value * 1000f && Airports.Lamp != null;
            if (glow && s.Glow == null)
            {
                KeyValuePair<Vector3, Color32>[] at = new KeyValuePair<Vector3, Color32>[m.Lamps.Count / 4];
                RoadNet.Way way = Net.Ways[Net.Chunks[s.Chunk].Way];
                for (int k = 0; k < at.Length; k++)
                    at[k] = new KeyValuePair<Vector3, Color32>(new Vector3(m.Lamps[4 * k], m.Lamps[4 * k + 1], m.Lamps[4 * k + 2]), way.Posts[(int)m.Lamps[4 * k + 3]].Wood ? StreetLights.Pale : StreetLights.Sodium);
                s.Glow = Airports.Lamps(s.Root.transform, "Lamps", at, 0.55f, 1.6f);
            }
            else if (!glow && s.Glow != null)
            {
                UnityEngine.Object.Destroy(s.Glow);
                s.Glow = null;
            }
            bool lit = shine && TdConfig.LightsBright.Value > 0f && s.Distance < TdConfig.StreetsKm.Value * 1500f && StreetLights.Pool != null;
            if (lit && s.Pools == null)
            {
                Mesh mesh = s.PoolMesh = new Mesh { name = "SP2TD light of lamps", indexFormat = m.PoolVertices.Count / 3 > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                mesh.SetVertices(Points(m.PoolVertices));
                mesh.SetUVs(0, Pairs(m.PoolUvs));
                mesh.SetTriangles(m.PoolTriangles, 0);
                mesh.SetNormals(Enumerable.Repeat(Vector3.up, m.PoolVertices.Count / 3).ToArray());
                mesh.SetColors(Enumerable.Repeat((Color32)Color.white, m.PoolVertices.Count / 3).ToArray());
                mesh.UploadMeshData(true);
                s.Pools = Child(s, "Light of lamps", mesh, new[] { StreetLights.Pool }, ShadowCastingMode.Off);
                s.Pools.transform.SetParent(s.Seen.transform, false);     // rises with the road
            }
            else if (!lit && s.Pools != null)
            {
                UnityEngine.Object.Destroy(s.PoolMesh);
                UnityEngine.Object.Destroy(s.Pools);
                s.PoolMesh = null;
                s.Pools = null;
            }
        }

        private static GameObject Child(Stretch s, string name, Mesh mesh, Material[] with, ShadowCastingMode shadows)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(s.Root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer r = go.AddComponent<MeshRenderer>();
            r.sharedMaterials = with;
            r.shadowCastingMode = shadows;
            return go;
        }

        // What the wheels meet, only where an aircraft may soon be.
        private static void Tyres(Stretch s)
        {
            bool near = s.Distance < WheelsKm * 1000f;
            if (near && s.Wheels == null)
            {
                Mesh mesh = new Mesh { name = "SP2TD road collider" };
                mesh.SetVertices(Points(s.Made.WheelVertices));
                mesh.SetTriangles(s.Made.WheelTriangles, 0);
                s.Wheels = new GameObject("Wheels");
                s.Wheels.transform.SetParent(s.Root.transform, false);
                s.Wheels.layer = GamePieces.RoadLayer;
                if (!Net.Ways[Net.Chunks[s.Chunk].Way].Main) s.Wheels.tag = "dirt";   // the wheels' dust and grip
                s.Wheels.AddComponent<MeshCollider>().sharedMesh = mesh;
            }
            else if (!near && s.Wheels != null && s.Distance > WheelsKm * 1000f * Leave) DropWheels(s);
        }

        private static void DropWheels(Stretch s)
        {
            if (s.Wheels == null) return;
            UnityEngine.Object.Destroy(s.Wheels.GetComponent<MeshCollider>().sharedMesh);
            UnityEngine.Object.Destroy(s.Wheels);
            s.Wheels = null;
        }

        private static Vector3[] Points(List<float> v)
        {
            Vector3[] p = new Vector3[v.Count / 3];
            for (int k = 0; k < p.Length; k++) p[k] = new Vector3(v[3 * k], v[3 * k + 1], v[3 * k + 2]);
            return p;
        }

        private static Vector2[] Pairs(List<float> v)
        {
            Vector2[] p = new Vector2[v.Count / 2];
            for (int k = 0; k < p.Length; k++) p[k] = new Vector2(v[2 * k], v[2 * k + 1]);
            return p;
        }

        // Unity draws far ground with an error of some of a pixel, which would hide the road: what is seen of it rises by as much.
        public static void Lift(Camera eye)
        {
            float pixel = 2f * Mathf.Tan(eye.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1, Screen.height) * TdConfig.RoadPixelError.Value;
            Vector3 at = eye.transform.position;
            foreach (Stretch s in stretches.Values)
            {
                if (s.Seen == null) continue;
                float up = Mathf.Max(0f, (at - s.Root.transform.position).magnitude - 0.5f * RoadNet.ChunkLength - 150f) * pixel;
                if (Mathf.Abs(s.Seen.transform.localPosition.y - up) > 0.02f) s.Seen.transform.localPosition = new Vector3(0f, up, 0f);
            }
        }

        // ---- for the self-test -----------------------------------------------------------------------------------------------------------------

        // The stretches standing with something for the wheels, nearest first: chunk and mesh.
        public static List<KeyValuePair<RoadNet.Chunk, RoadMesh>> Standing()
        {
            return stretches.Values.Where(s => s.Root != null && s.Root.activeSelf && s.Wheels != null).OrderBy(s => s.Distance)
                .Select(s => new KeyValuePair<RoadNet.Chunk, RoadMesh>(Net.Chunks[s.Chunk], s.Made)).ToList();
        }

        // All that are on screen, and what is seen of them.
        public static List<KeyValuePair<RoadNet.Chunk, RoadMesh>> Shown()
        {
            return stretches.Values.Where(s => s.Root != null && s.Root.activeSelf).OrderBy(s => s.Distance).Select(s => new KeyValuePair<RoadNet.Chunk, RoadMesh>(Net.Chunks[s.Chunk], s.Made)).ToList();
        }

        public static List<Renderer> Pictures() => stretches.Values.Where(s => s.Seen != null).Select(s => s.Seen.GetComponent<Renderer>()).Where(r => r != null).ToList();

        public static bool Busy => stretches.Values.Any(s => s.Making != null);

        // ---- going away --------------------------------------------------------------------------------------------------------------------------

        private static void Free(Stretch s)
        {
            moved |= s.Made != null && s.Made.Cuts.Count > 0;
            DropWheels(s);
            foreach (Mesh m in new[] { s.Mesh, s.PostMesh, s.PoolMesh, s.RailMesh })
                if (m != null) UnityEngine.Object.Destroy(m);
            if (s.Root != null) UnityEngine.Object.Destroy(s.Root);
            s.Mesh = s.PostMesh = s.PoolMesh = s.RailMesh = null;
            s.Root = s.Seen = s.Posts = s.Pools = s.Glow = s.Inside = s.Rails = null;
            s.Made = null;
        }

        private static void Remove(int k)
        {
            Free(stretches[k]);
            stretches.Remove(k);
        }

        private static void Drop()
        {
            foreach (Stretch s in stretches.Values) Free(s);
            stretches.Clear();
            nextLook = 0f;
        }

        // The flight ended or the plugin is going away.
        public static void Clear()
        {
            Drop();
            Cuts = new Cutter.Cut[0];
            moved = false;
            Unmix();
            RailArt.Clear();
            Net = RoadNet.Empty;
            Villages.Known = Villages.Empty;
            painted = Villages.Empty;
            Farms.Known = Farms.Empty;
            Version++;
            reading = null;
            known = "";
            materials = null;
            stopped = told = false;
            seen = -1;
            built = 0;
            worstMs = 0.0;
            waters = null;
        }

        private static string N(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
