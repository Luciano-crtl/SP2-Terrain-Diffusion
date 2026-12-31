using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // The airfields the server chose near the flight (server/sp2td/civ/airfields.py) and the ground it levelled for them. The plan of a region comes
    // some time after its first blocks, so ground that is on screen already may change: it is read again, unless an aircraft is low over it.
    internal static class Airfields
    {
        internal sealed class Field
        {
            public string Id, Name, Kind;
            public float X, Z, Height, Grade, Heading, Length, Width, Half;   // the middle of the runway; grade up along the heading (degrees)
            public int Side, Free;      // the apron: 1 to the right of the heading; free approach over the end it points to (1), the other (2)
            public bool Paved;
            public Vector2 Along;       // unit vector of the heading (x, z)
            public float[][] Level;     // the level ground: u0, u1, v0, v1 along the runway and to its right
            public float Reach;         // of the ground changed for it, from the middle
            public float Clear;         // of the trees held low for it (Clearance)
            public AirportPlan Plan;    // what stands on it

            public float HeightAt(float x, float z) => Height + Grade * ((x - X) * Along.x + (z - Z) * Along.y);

            // The place `along` m up the heading from the runway's middle and `right` m to its right.
            public Vector2 At(float along, float right) => new Vector2(X + along * Along.x + right * Along.y, Z + along * Along.y - right * Along.x);

            // To the runway's middle line.
            public float Distance(float x, float z)
            {
                float dx = x - X, dz = z - Z, u = dx * Along.x + dz * Along.y;
                return (new Vector2(dx, dz) - Mathf.Clamp(u, -0.5f * Length, 0.5f * Length) * Along).magnitude;
            }

            // To its level ground; 0 on it.
            public float Beside(float x, float z)
            {
                float dx = x - X, dz = z - Z, u = dx * Along.x + dz * Along.y, v = dx * Along.y - dz * Along.x, least = float.MaxValue;
                foreach (float[] r in Level)
                {
                    float a = Mathf.Max(0f, Mathf.Max(r[0] - u, u - r[1])), b = Mathf.Max(0f, Mathf.Max(r[2] - v, v - r[3]));
                    least = Mathf.Min(least, a * a + b * b);
                }
                return Mathf.Sqrt(least);
            }

            // On its pavement or under a building, or closer to one than `margin`.
            public bool Built(float x, float z, float margin)
            {
                float dx = x - X, dz = z - Z, u = dx * Along.x + dz * Along.y, v = dx * Along.y - dz * Along.x;
                foreach (AirportPlan.Slab s in Plan.Slabs)
                    if (v > s.Area.X0 - margin && v < s.Area.X1 + margin && u > s.Area.Z0 - margin && u < s.Area.Z1 + margin) return true;
                foreach (AirportPlan.Item i in Plan.Items)
                    if (Mathf.Abs(v - i.X) < 0.5f * i.SizeX + margin && Mathf.Abs(u - i.Z) < 0.5f * i.SizeZ + margin) return true;
                return false;
            }

            public bool On(float x, float z)
            {
                float dx = x - X, dz = z - Z;
                if (dx * dx + dz * dz > Reach * Reach) return false;
                float u = dx * Along.x + dz * Along.y, v = dx * Along.y - dz * Along.x;
                foreach (float[] r in Level)
                    if (u >= r[0] && u <= r[1] && v >= r[2] && v <= r[3]) return true;
                return false;
            }
        }

        private const float LookEvery = 5f, LowOver = 150f, Beside = 600f, RoadBeside = 100f;
        private static readonly Field[] None = new Field[0];

        public static volatile Field[] All = None;    // replaced as a whole: read by the workers
        public static int Version { get; private set; }

        private static string world = "", run = "";   // run: this opening of the world on the server
        private static Task<ServerReply> asking;
        private static float nextAsk;
        private static int seen;
        private static readonly HashSet<Vector2Int> blocks = new HashSet<Vector2Int>(), units = new HashSet<Vector2Int>(), water = new HashSet<Vector2Int>();   // changed on the disk, old in memory

        public static Field At(float x, float z)
        {
            foreach (Field f in All)
                if (f.On(x, z)) return f;
            return null;
        }

        public static bool Level(float x, float z) => At(x, z) != null;

        // Those that hold trees low somewhere in the square; null: none.
        public static Field[] Near(float xMin, float zMin, float size)
        {
            List<Field> near = null;
            foreach (Field f in All)
            {
                float dx = Mathf.Max(0f, Mathf.Max(xMin - f.X, f.X - xMin - size)), dz = Mathf.Max(0f, Mathf.Max(zMin - f.Z, f.Z - zMin - size));
                if (dx * dx + dz * dz < f.Clear * f.Clear) (near ?? (near = new List<Field>())).Add(f);
            }
            return near?.ToArray();
        }

        // Whether level ground lies in the square.
        public static bool Touches(float xMin, float zMin, float size)
        {
            foreach (Field f in All)
            {
                float dx = Mathf.Max(0f, Mathf.Max(xMin - f.X, f.X - xMin - size)), dz = Mathf.Max(0f, Mathf.Max(zMin - f.Z, f.Z - zMin - size));
                if (dx * dx + dz * dz < f.Reach * f.Reach) return true;
            }
            return false;
        }

        public static void Clear()
        {
            world = "";
            All = None;
            Version++;
            asking = null;
            seen = 0;
            run = "";
            nextAsk = 0f;
            blocks.Clear();
            units.Clear();
            water.Clear();
        }

        // The world's airfields as the last flight knew them, before the server answers.
        public static void Open(WorldDefinition w)
        {
            if (w.Id == world) return;
            Clear();
            world = w.Id;
            kept = null;
            Field[] known = Remembered(w);
            if (known.Length == 0) return;
            All = known;
            Version++;
            Log.Info("[AIR] " + known.Length + " airfield(s) remembered from the last flight");
        }

        // ---- the list on the disk: which airfields a flight may start from is asked before the server runs ----

        private static string kept;   // the plan the file on the disk is of

        private static string FileOf(string id) => System.IO.Path.Combine(WorldStore.FolderOf(id), "airfields.json");

        // Which plan the blocks on the disk are levelled for (server/sp2td/blocks.py); another one: other airfields.
        private static string PlanOf(string id)
        {
            string path = System.IO.Path.Combine(WorldStore.FolderOf(id), "blocks", "air.txt");
            return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path).Trim() : "";
        }

        public static Field[] Remembered(WorldDefinition w)
        {
            if (w.AirportDensity <= 0f) return None;
            try
            {
                string path = FileOf(w.Id);
                if (!System.IO.File.Exists(path)) return None;
                object json = MiniJson.Parse(System.IO.File.ReadAllText(path));
                string plan = PlanOf(w.Id);
                if (plan.Length == 0 || MiniJson.Str(json, "plan") != plan) return None;
                return MiniJson.Arr(json, "fields").Select(One).ToArray();
            }
            catch (Exception e)
            {
                Log.Warn("[AIR] reading the airfields of the last flight: " + e.Message);
                return None;
            }
        }

        private static void Remember(string id, List<object> fields)
        {
            try
            {
                string path = FileOf(id), plan = PlanOf(id);
                if (plan.Length == 0) return;
                string text = Json.Write(new Dictionary<string, object> { { "plan", plan }, { "fields", fields } });
                System.IO.File.WriteAllText(path + ".tmp", text);
                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                System.IO.File.Move(path + ".tmp", path);
            }
            catch (Exception e)
            {
                Log.Warn("[AIR] keeping the airfields for the next flight: " + e.Message);
            }
        }

        private static bool Same(Field a, Field b)
        {
            return a.Id == b.Id && a.Kind == b.Kind && a.X == b.X && a.Z == b.Z && a.Height == b.Height && a.Heading == b.Heading && a.Side == b.Side && a.Free == b.Free &&
                   a.Grade == b.Grade && a.Length == b.Length && a.Width == b.Width;
        }

        public static void Tick(WorldDefinition w, Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            Open(w);
            float now = Time.unscaledTime;
            if (asking != null && asking.IsCompleted)
            {
                ServerReply reply = asking.Result;
                asking = null;
                try
                {
                    if (reply.Ok) Read(reply.Json(), ground);
                }
                catch (Exception e)
                {
                    Log.Warn("[AIR] reading the airfields: " + e.Message);
                }
            }
            if (asking == null && now >= nextAsk)
            {
                nextAsk = now + LookEvery;
                if (w.AirportDensity <= 0f && w.RoadDensity <= 0f && w.VillageDensity <= 0f)
                    nextAsk = float.MaxValue;
                else if (!Pregen.WorldOpenOnServer(w.Id))
                    Pregen.Request(w);   // a flight over ground that is all on the disk has not opened it
                else
                    asking = ServerApi.Get("/airfields" + ServerApi.Query("world", w.Id, "since", seen, "x", Mathf.Round(camera.x), "z", Mathf.Round(camera.y)), 10f);
            }
            if (blocks.Count == 0 && units.Count == 0 && water.Count == 0 || Roads.Reading) return;
            if (aircraft.HasValue)
            {
                Vector3 p = aircraft.Value;
                foreach (Field f in All)
                    if (new Vector2(p.x - f.X, p.z - f.Z).magnitude < f.Reach + Beside && p.y - ground.Field.Height(p.x, p.z) < LowOver) return;   // later
                if (Roads.Touches(p.x - RoadBeside, p.z - RoadBeside, 2f * RoadBeside) && p.y - ground.Field.Height(p.x, p.z) < LowOver) return;
            }
            Log.Info("[AIR] ground levelled for airfields and roads read again: " + blocks.Count + " block(s), " + units.Count + " fine unit(s)" +
                     (water.Count > 0 ? "; other water in " + water.Count + " block(s)" : ""));
            RoadWater.Changed();
            ground.ReadAgain(blocks, units);
            TdFlight.WaterAgain(water, units);
            blocks.Clear();
            units.Clear();
            water.Clear();
        }

        private static void Read(object json, Streamer ground)
        {
            int version = (int)MiniJson.Num(json, "version");
            string from = MiniJson.Str(json, "run");
            if (run.Length > 0 && from != run)
            {
                run = from;
                seen = 0;   // the server opened the world again: ask from the start
                nextAsk = 0f;
                return;
            }
            run = from;
            seen = version;
            Pairs(MiniJson.Arr(json, "blocks"), blocks);
            Pairs(MiniJson.Arr(json, "fine"), units);
            Pairs(MiniJson.Arr(json, "water"), water);
            List<object> files = MiniJson.Arr(json, "roads");
            List<object> villages = MiniJson.Arr(json, "villages");
            if (files != null && villages != null)
                Roads.Offer(world, MiniJson.Str(json, "folder"), files.Select(f => (string)((List<object>)f)[2]).ToList(), villages.Select(f => (string)((List<object>)f)[2]).ToList(),
                            (MiniJson.Arr(json, "farms") ?? new List<object>()).Select(f => (string)((List<object>)f)[2]).ToList());
            List<object> list = MiniJson.Arr(json, "fields");
            if (list == null) return;
            // One that did not change stays the same object: what is built on it stands.
            Field[] now = list.Select(One).Select(f => All.FirstOrDefault(a => Same(a, f)) ?? f).ToArray();
            string plan = PlanOf(world);
            if (plan != kept)
            {
                Remember(world, list);
                kept = plan;
            }
            if (now.SequenceEqual(All)) return;
            Remember(world, list);
            Field[] changed = now.Except(All).Concat(All.Except(now)).ToArray();
            All = now;
            Version++;
            ground.Repaint(changed);
            CultureInfo inv = CultureInfo.InvariantCulture;
            Log.Info("[AIR] " + now.Length + " airfield(s): " + string.Join("; ", now.Select(f => f.Name + " (" + f.Kind + ", " + (f.X / 1000f).ToString("0.0", inv) + ", " +
                                                                                                      (f.Z / 1000f).ToString("0.0", inv) + " km)")));
        }

        private static void Pairs(List<object> from, HashSet<Vector2Int> into)
        {
            if (from == null) return;
            foreach (object o in from)
                if (o is List<object> p && p.Count == 2) into.Add(new Vector2Int((int)(double)p[0], (int)(double)p[1]));
        }

        private static Field One(object o)
        {
            float N(string key) => (float)MiniJson.Num(o, key);
            float rad = N("heading") * Mathf.Deg2Rad;
            Field f = new Field
            {
                Id = MiniJson.Str(o, "id"), Name = MiniJson.Str(o, "name"), Kind = MiniJson.Str(o, "kind"), X = N("x"), Z = N("z"), Height = N("height"),
                Grade = N("grade"), Heading = N("heading"), Length = N("length"), Width = N("width"), Half = N("half"), Side = (int)N("side"), Free = (int)N("free"),
                Paved = MiniJson.Bool(o, "paved"), Along = new Vector2(Mathf.Sin(rad), Mathf.Cos(rad)),
                Level = MiniJson.Arr(o, "rects").Select(r => ((List<object>)r).Select(v => (float)(double)v).ToArray()).ToArray(),
            };
            f.Clear = Clearance.Reach(f);
            f.Plan = AirportPlan.Of(f.Kind, f.Length, f.Width, f.Side, f.Free, f.Heading, Airports.Seed(f.Id));
            f.Reach = f.Level.Max(r => new Vector2(Mathf.Max(-r[0], r[1]), Mathf.Max(-r[2], r[3])).magnitude);
            return f;
        }
    }
}
