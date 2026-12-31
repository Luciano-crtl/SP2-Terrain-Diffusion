using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SP2TerrainDiffusion.Ground;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // The models of the game that stand in villages and cities: petrol stations, factories, cranes, silos. The server says where (yards.py), Houses which
    // of them are in view and how high they stand. Each kind is copied out of its prefab once and mended; the copies come one a frame, the nearest first.
    internal static class Things
    {
        private sealed class Kind
        {
            public readonly string Name;
            public readonly float Width, Depth, Turn;     // as in yards.py; degrees that make its front look along +z
            public readonly bool Big, Open;               // stands on a level base of ours; much air in it: no boxes to fly into where it has no collision of its own
            public GamePieces.Piece Piece;
            public GameObject Template;
            public Vector3 Size;
            public bool Failed;
            public Vector3? Top;                          // its highest place, once found

            public Kind(string name, float width, float depth, bool big = true, float turn = 0f, bool open = false)
            {
                Name = name;
                Width = width;
                Depth = depth;
                Big = big;
                Turn = turn;
                Open = open;
            }
        }

        private static readonly Kind[] Kinds =      // in the order of yards.THINGS
        {
            new Kind("Petrol station", 23f, 36f), new Kind("Shipping container", 8.6f, 3f, false), new Kind("Parking garage", 57f, 69f), new Kind("Tower crane", 9f, 55.7f, open: true),
            new Kind("Building site, tall", 44.7f, 53.1f, open: true), new Kind("Building site, low", 47f, 55.8f, open: true), new Kind("Statue", 8.6f, 7.2f),
            new Kind("Works, two halls", 67.6f, 34.2f), new Kind("Works, tower", 40f, 30.4f), new Kind("Works, long hall", 43.6f, 70f), new Kind("Works, raised roof", 49.6f, 27.4f),
            new Kind("Works, brick", 33.1f, 26.9f), new Kind("Workshop", 29.9f, 16.1f), new Kind("Weaving shed", 29.3f, 36.8f), new Kind("Works, two houses", 24.6f, 47.2f), new Kind("Warehouse, flat", 41.7f, 81.2f),
            new Kind("Grain silo", 9.1f, 11.7f), new Kind("Chimney, 60 m", 9.8f, 9.5f), new Kind("Tank, 25 m", 25.4f, 25.4f), new Kind("Tank, 17 m", 16.9f, 16.9f),
            new Kind("Mine headframe", 52.6f, 57.4f, open: true), new Kind("Fire lookout, tall", 6.2f, 6.2f, open: true), new Kind("Lighthouse, short", 8.8f, 9.5f),
        };

        private const int First = (int)Villages.What.Thing;

        private static Kind Of(Villages.What what) => (int)what >= First && (int)what - First < Kinds.Length ? Kinds[(int)what - First] : null;

        public static bool Big(Villages.What what) => Of(what)?.Big ?? false;

        public static string Named(Villages.What what) => Of(what)?.Name ?? "";

        // One that should stand, as Houses sees it.
        public struct Place
        {
            public Villages.House House;
            public float Floor;
        }

        private sealed class Stand
        {
            public Place Place;
            public Kind Kind;
            public GameObject Root, Glow;
            public Collider[] Solid;
            public bool Meets, Wanted;        // Meets: aircraft do
            public float Distance;
        }

        private const float Look = 0.5f, Leave = 1.15f;
        private static readonly Dictionary<Vector2, Stand> stands = new Dictionary<Vector2, Stand>();
        private static readonly List<Vector2> gone = new List<Vector2>();
        private static readonly Dictionary<string, GameObject> prefabs = new Dictionary<string, GameObject>();
        private static readonly List<Place> places = new List<Place>();
        private static GameObject staging;
        private static ResourceRequest request;
        private static string asked;
        private static float nextLook;
        private static bool stopped;
        private static int put;
        private static double worstMs;

        public static string Status => stopped ? "stopped by an error (see the log)" : !TdConfig.PiecesEnabled.Value ? "off" : stands.Values.Count(s => s.Root != null) + " standing";

        // ---- every frame --------------------------------------------------------------------------------------------------------------------------------

        public static void Tick(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            if (stopped) return;
            try
            {
                if (!TdConfig.PiecesEnabled.Value || !TdConfig.BuildingsEnabled.Value)
                {
                    if (stands.Count > 0) Drop();
                    return;
                }
                if (Time.unscaledTime >= nextLook)
                {
                    nextLook = Time.unscaledTime + Look;
                    Survey(ground, camera, aircraft);
                }
                if (stands.Count > 0) PutNext(ground, aircraft);
            }
            catch (Exception e)
            {
                Log.Error("[THINGS] the pieces stopped: " + e);
                Drop();
                stopped = true;
            }
        }

        // m from which one is seen: some hundred times its size, not farther than the houses.
        private static float Range(Kind k) => Mathf.Min(TdConfig.BuildingsKm.Value * 1000f, Mathf.Clamp(90f * Mathf.Max(k.Width, k.Depth), 700f, 6000f) * TdConfig.PieceDetail.Value);

        private static void Survey(Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            places.Clear();
            Houses.Pieces(places);
            foreach (Stand s in stands.Values) s.Wanted = false;
            foreach (Place p in places)
            {
                Kind k = Of(p.House.Kind);
                if (k == null || k.Failed) continue;
                Vector2 key = new Vector2(p.House.X, p.House.Z);
                float d = Mathf.Max(0f, Vector2.Distance(key, camera) - 0.5f * Mathf.Max(k.Width, k.Depth)), range = Range(k);
                if (stands.TryGetValue(key, out Stand s) && s.Kind == k)
                {
                    s.Wanted = d < range * Leave;
                    s.Distance = d;
                    if (p.Floor != s.Place.Floor)
                    {
                        s.Place = p;
                        if (s.Root != null && !Under(s, aircraft)) Settle(s, ground);      // finer ground came
                    }
                }
                else if (d < range)
                {
                    if (s != null) Remove(key);
                    stands[key] = new Stand { Place = p, Kind = k, Distance = d, Wanted = true };
                }
            }
            gone.Clear();
            foreach (KeyValuePair<Vector2, Stand> kv in stands)
                if (!kv.Value.Wanted) gone.Add(kv.Key);
            foreach (Vector2 k in gone) Remove(k);
            foreach (Stand s in stands.Values)
            {
                Shine(s);
                if (s.Root == null || s.Meets || Under(s, aircraft)) continue;
                foreach (Collider c in s.Solid) c.enabled = true;
                s.Meets = true;
            }
        }

        // Lamps after dark: red ones on what is tall, white ones where people work through the night.
        private static void Shine(Stand s)
        {
            string name = s.Kind.Name;
            bool tall = name == "Tower crane" || name == "Chimney, 60 m" || name == "Mine headframe" || name == "Building site, tall", light = name.StartsWith("Lighthouse"), pumps = name == "Petrol station", works = name.StartsWith("Work") || name == "Warehouse, flat" || name == "Parking garage";
            bool now = s.Root != null && (tall || light || pumps || works) && StreetLights.Dark && TdConfig.LightsEnabled.Value && Airports.Lamp != null;
            if (now && s.Glow == null)
            {
                float w = 0.5f * s.Kind.Width, d = 0.5f * s.Kind.Depth;
                List<KeyValuePair<Vector3, Color32>> at = new List<KeyValuePair<Vector3, Color32>>();
                if (tall || light) at.Add(new KeyValuePair<Vector3, Color32>(Top(s) + new Vector3(0f, light ? -1.5f : 0.5f, 0f), light ? StreetLights.Pale : StreetLights.Red));
                if (pumps)
                    foreach (float a in new[] { -0.5f, 0.5f })
                        foreach (float b in new[] { 0.1f, 0.7f }) at.Add(new KeyValuePair<Vector3, Color32>(new Vector3(a * w, 4.3f, b * d), StreetLights.Cool));
                if (works)
                    foreach (float a in new[] { -0.6f, 0.6f }) at.Add(new KeyValuePair<Vector3, Color32>(new Vector3(a * w, 5f, d + 0.6f), StreetLights.Cool));
                s.Glow = Airports.Lamps(s.Root.transform, "Lamps", at.ToArray(), tall ? 1.4f : light ? 3f : 0.8f, tall || light ? 2.5f : 1.6f);
            }
            else if (!now && s.Glow != null)
            {
                UnityEngine.Object.Destroy(s.Glow);
                s.Glow = null;
            }
        }

        // The highest place of a model, from its foot: felt from above, for few of its meshes can be read.
        private static Vector3 Top(Stand s)
        {
            Kind k = s.Kind;
            if (k.Top.HasValue) return k.Top.Value;
            Vector3 best = new Vector3(0f, k.Size.y, 0f);
            if (!s.Meets || s.Solid.Length == 0) return best;
            float high = float.MinValue;
            for (float a = -0.5f * k.Width; a <= 0.5f * k.Width; a += 1f)
            for (float b = -0.5f * k.Depth; b <= 0.5f * k.Depth; b += 1f)
            {
                Ray down = new Ray(s.Root.transform.TransformPoint(new Vector3(a, k.Size.y + 5f, b)), Vector3.down);
                foreach (Collider c in s.Solid)
                {
                    if (!c.Raycast(down, out RaycastHit hit, k.Size.y + 5f)) continue;
                    Vector3 p = s.Root.transform.InverseTransformPoint(hit.point);
                    if (p.y <= high) continue;
                    high = p.y;
                    best = p;
                }
            }
            k.Top = best;
            return best;
        }

        // Chimneys that smoke (Houses.Vents).
        public static void Vents(Vector2 camera, float range, List<Vector4> into)
        {
            foreach (Stand s in stands.Values)
                if (s.Root != null && s.Distance < range && s.Kind.Name == "Chimney, 60 m") into.Add(new Vector4(s.Place.House.X, s.Place.Floor + s.Kind.Size.y, s.Place.House.Z, 5f));
        }

        // The player's aircraft is where it stands: nothing solid may appear or move there.
        private static bool Under(Stand s, Vector3? aircraft)
        {
            return aircraft.HasValue && aircraft.Value.y < s.Place.Floor + s.Kind.Size.y + 30f && s.Place.House.Distance(aircraft.Value.x, aircraft.Value.z) < Houses.Reach() + 3f;
        }

        private static void PutNext(Streamer ground, Vector3? aircraft)
        {
            if (request != null)
            {
                if (!request.isDone) return;
                prefabs[asked] = request.asset as GameObject;
                request = null;
            }
            Stand next = null;
            foreach (Stand s in stands.Values)
                if (s.Root == null && !s.Kind.Failed && (next == null || s.Distance < next.Distance)) next = s;
            if (next == null) return;
            Kind k = next.Kind;
            if (k.Template == null)
            {
                k.Piece = k.Piece ?? GamePieces.Named(k.Name);
                if (!prefabs.TryGetValue(k.Piece.Path, out GameObject prefab))
                {
                    asked = k.Piece.Path;
                    request = Resources.LoadAsync<GameObject>(asked);
                    return;
                }
                Prepare(k, prefab);
                return;                       // the copy next frame
            }
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            next.Root = UnityEngine.Object.Instantiate(k.Template, TdFlight.Root.transform, false);
            next.Root.name = "SP2TD " + k.Name;
            next.Solid = next.Root.GetComponentsInChildren<Collider>(true).Where(c => !c.isTrigger).ToArray();
            if (Under(next, aircraft))
                foreach (Collider c in next.Solid) c.enabled = false;
            else next.Meets = true;
            Settle(next, ground);
            next.Root.SetActive(true);
            put++;
            worstMs = Math.Max(worstMs, clock.Elapsed.TotalMilliseconds);
            if (put % 50 == 0) Log.Info("[THINGS] " + put + " pieces put up, the slowest " + N((float)worstMs) + " ms");
        }

        private static void Settle(Stand s, Streamer ground)
        {
            Villages.House h = s.Place.House;
            float y = s.Place.Floor + 0.01f;
            Quaternion turn = Quaternion.Euler(0f, h.Heading * Mathf.Rad2Deg, 0f);
            if (!s.Kind.Big && ground.Field is StreamField field)
            {
                // On the ground as it slopes.
                float a = 0.45f * h.Width, b = 0.45f * h.Depth;
                float right = Ground(field, h, a, 0f), left = Ground(field, h, -a, 0f), front = Ground(field, h, 0f, b), back = Ground(field, h, 0f, -b);
                if (!float.IsNaN(right + left + front + back))
                {
                    y = Mathf.Max(0.5f * (right + left), 0.5f * (front + back)) + 0.05f;
                    Vector3 across = turn * new Vector3(2f * a, right - left, 0f), along = turn * new Vector3(0f, front - back, 2f * b);
                    turn = Quaternion.LookRotation(along, Vector3.Cross(along, across));
                }
            }
            s.Root.transform.localPosition = new Vector3(h.X, y, h.Z);
            s.Root.transform.localRotation = turn;
        }

        private static float Ground(StreamField field, Villages.House h, float a, float b) => field.Highest(h.X + a * h.CosH + b * h.SinH, h.Z - a * h.SinH + b * h.CosH);

        // ---- the models -----------------------------------------------------------------------------------------------------------------------------------

        private static void Prepare(Kind k, GameObject prefab)
        {
            List<string> notes = new List<string>();
            GameObject holder = null;
            try
            {
                if (staging == null)
                {
                    staging = new GameObject("SP2TD pieces, waiting");      // off, and near the origin: exact sizes
                    staging.SetActive(false);
                }
                if (prefab == null) throw new InvalidOperationException("nothing at " + k.Piece.Path);
                Transform from = GamePieces.Find(prefab, k.Piece.Child) ?? throw new InvalidOperationException("no child " + k.Piece.Child);
                holder = new GameObject(k.Name);
                holder.SetActive(false);
                holder.transform.SetParent(staging.transform, false);
                GameObject inside = new GameObject("Turned");
                inside.transform.SetParent(holder.transform, false);
                GamePieces.Copy(from, inside.transform, k.Piece, out Vector3 size, notes);
                Material plain = Airports.Surfaces()?[2];
                List<string> bad = GamePieces.Mend(holder, plain);
                if (bad.Count > 0) notes.Add("material(s) that don't draw: " + string.Join(", ", bad));
                float turn = k.Turn;
                if (Mathf.Abs(size.x - k.Width) + Mathf.Abs(size.z - k.Depth) > Mathf.Abs(size.x - k.Depth) + Mathf.Abs(size.z - k.Width) + 0.5f)
                {
                    turn += 90f;
                    size = new Vector3(size.z, size.y, size.x);
                }
                inside.transform.localRotation = Quaternion.Euler(0f, turn, 0f);
                if (size.x > k.Width * 1.1f + 1f || size.z > k.Depth * 1.1f + 1f) notes.Add("SIZE " + N(size.x) + " x " + N(size.z) + " m, planned " + N(k.Width) + " x " + N(k.Depth));
                k.Size = size;
                foreach (ParticleSystem p in holder.GetComponentsInChildren<ParticleSystem>(true)) p.gameObject.SetActive(false);
                int own = holder.GetComponentsInChildren<Collider>(true).Count(c => !c.isTrigger), boxes = 0, whole = 0;
                if (own == 0) Harden(holder, k.Open, ref whole, ref boxes);
                k.Template = holder;
                Log.Info("[THINGS] " + k.Name + ": " + N(size.x) + " x " + N(size.z) + " x " + N(size.y) + " m, " + (own > 0 ? own + " collider(s)" : "no collision of its own: " + whole + " mesh(es), " + boxes + " box(es)") +
                         (notes.Count > 0 ? "; " + string.Join("; ", notes) : ""));
            }
            catch (Exception e)
            {
                k.Failed = true;
                if (holder != null) UnityEngine.Object.Destroy(holder);
                Log.Warn("[THINGS] " + k.Name + " can't be put up: " + e.Message);
            }
        }

        // Something to fly into, from what is seen from nearby.
        private static void Harden(GameObject holder, bool open, ref int whole, ref int boxes)
        {
            HashSet<Renderer> coarse = new HashSet<Renderer>();
            foreach (LODGroup g in holder.GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] levels = g.GetLODs();
                for (int l = 1; l < levels.Length; l++)
                    foreach (Renderer r in levels[l].renderers) coarse.Add(r);
                if (levels.Length > 0)
                    foreach (Renderer r in levels[0].renderers) coarse.Remove(r);
            }
            foreach (MeshFilter f in holder.GetComponentsInChildren<MeshFilter>(true))
            {
                Renderer r = f.GetComponent<Renderer>();
                if (f.sharedMesh == null || r == null || !r.enabled || coarse.Contains(r)) continue;
                if (f.sharedMesh.isReadable)
                {
                    f.gameObject.AddComponent<MeshCollider>().sharedMesh = f.sharedMesh;
                    whole++;
                }
                else if (!open)
                {
                    BoxCollider box = f.gameObject.AddComponent<BoxCollider>();
                    box.center = f.sharedMesh.bounds.center;
                    box.size = f.sharedMesh.bounds.size;
                    boxes++;
                }
                else continue;
                f.gameObject.layer = GamePieces.StructureLayer;
            }
        }

        private static string N(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

        // ---- for the lights, the smoke and the self-test -----------------------------------------------------------------------------------------------------

        // Height of the model over its floor; 0 until it was made.
        public static float High(Villages.What what) => Of(what)?.Size.y ?? 0f;

        public sealed class Shown
        {
            public string Name;
            public Villages.House House;
            public float Floor, Distance;
            public GameObject Root;
            public bool Solid;
        }

        public static List<Shown> All() => stands.Values.Where(s => s.Root != null).OrderBy(s => s.Distance).Select(s => new Shown
        {
            Name = s.Kind.Name, House = s.Place.House, Floor = s.Place.Floor, Distance = s.Distance, Root = s.Root, Solid = s.Meets && s.Solid.Length > 0,
        }).ToList();

        public static bool Busy => TdConfig.PiecesEnabled.Value && !stopped && stands.Values.Any(s => s.Root == null && !s.Kind.Failed);

        // ---- going away -----------------------------------------------------------------------------------------------------------------------------------

        private static void Remove(Vector2 key)
        {
            if (stands[key].Root != null) UnityEngine.Object.Destroy(stands[key].Root);
            stands.Remove(key);
        }

        private static void Drop()
        {
            foreach (Vector2 k in stands.Keys.ToList()) Remove(k);
            nextLook = 0f;
        }

        // The flight ended or the plugin is going away.
        public static void Clear()
        {
            Drop();
            if (staging != null) UnityEngine.Object.Destroy(staging);
            staging = null;
            foreach (Kind k in Kinds)
            {
                k.Template = null;
                k.Failed = false;
                k.Top = null;
            }
            prefabs.Clear();
            request = null;
            stopped = false;
            put = 0;
            worstMs = 0.0;
        }
    }
}
