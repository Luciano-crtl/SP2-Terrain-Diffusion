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

            public float HeightAt(float x, float z) => Height + Grade * ((x - X) * Along.x + (z - Z) * Along.y);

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

        private const float LookEvery = 5f, LowOver = 150f, Beside = 600f;
        private static readonly Field[] None = new Field[0];

        public static volatile Field[] All = None;    // replaced as a whole: read by the workers
        public static int Version { get; private set; }

        private static string world = "", run = "";   // run: this opening of the world on the server
        private static Task<ServerReply> asking;
        private static float nextAsk;
        private static int seen;
        private static readonly HashSet<Vector2Int> blocks = new HashSet<Vector2Int>(), units = new HashSet<Vector2Int>();   // changed on the disk, old in memory

        public static bool Level(float x, float z)
        {
            foreach (Field f in All)
                if (f.On(x, z)) return true;
            return false;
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
        }

        public static void Tick(WorldDefinition w, Streamer ground, Vector2 camera, Vector3? aircraft)
        {
            if (w.Id != world)
            {
                Clear();
                world = w.Id;
            }
            float now = Time.unscaledTime;
            if (asking != null && asking.IsCompleted)
            {
                ServerReply reply = asking.Result;
                asking = null;
                try
                {
                    if (reply.Ok) Read(reply.Json());
                }
                catch (Exception e)
                {
                    Log.Warn("[AIR] reading the airfields: " + e.Message);
                }
            }
            if (asking == null && now >= nextAsk)
            {
                nextAsk = now + LookEvery;
                if (w.AirportDensity <= 0f)
                    nextAsk = float.MaxValue;
                else if (!Pregen.WorldOpenOnServer(w.Id))
                    Pregen.Request(w);   // a flight over ground that is all on the disk has not opened it
                else
                    asking = ServerApi.Get("/airfields" + ServerApi.Query("world", w.Id, "since", seen, "x", Mathf.Round(camera.x), "z", Mathf.Round(camera.y)), 10f);
            }
            if (blocks.Count == 0 && units.Count == 0) return;
            if (aircraft.HasValue)
            {
                Vector3 p = aircraft.Value;
                foreach (Field f in All)
                    if (new Vector2(p.x - f.X, p.z - f.Z).magnitude < f.Reach + Beside && p.y - ground.Field.Height(p.x, p.z) < LowOver) return;   // later
            }
            Log.Info("[AIR] ground levelled for airfields read again: " + blocks.Count + " block(s), " + units.Count + " fine unit(s)");
            ground.ReadAgain(blocks, units);
            blocks.Clear();
            units.Clear();
        }

        private static void Read(object json)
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
            List<object> list = MiniJson.Arr(json, "fields");
            if (list == null) return;
            Field[] now = list.Select(One).ToArray();
            if (now.Select(f => f.Id).SequenceEqual(All.Select(f => f.Id))) return;
            All = now;
            Version++;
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
            f.Reach = f.Level.Max(r => new Vector2(Mathf.Max(-r[0], r[1]), Mathf.Max(-r[2], r[3])).magnitude);
            return f;
        }
    }
}
