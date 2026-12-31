using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Assets.Scripts;
using Assets.Scripts.Craft;
using Assets.Scripts.Flight;
using SP2TerrainDiffusion.Civil;
using SP2TerrainDiffusion.Flow;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Maps;
using SP2TerrainDiffusion.Ui;
using SP2TerrainDiffusion.WorldMap;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace SP2TerrainDiffusion.Diagnostics
{
    // A test the game runs alone, only when it was started with "-td-autotest": flies into the current world, puts up the airport pieces, photographs
    // and measures them, and closes the game. Pictures go to <data>\autotest\<time>, numbers to the log ([AUTO] lines). Off otherwise.
    internal static class AutoTest
    {
        private const float GiveUpAfter = 900f;   // seconds for the whole run
        private const int Mask = 9441296;         // what the game looks at when it sets an aircraft down

        // The run's words: the command line's, or, in a game that stays open between runs (-td-stay), those of the file Next, which tools/autotest.sh writes.
        private static readonly string[] words = Words();
        private static readonly bool wanted = Has("-td-autotest");
        private static readonly bool stay = Environment.GetCommandLineArgs().Contains("-td-stay");
        private static string Next => System.IO.Path.Combine(WorldStore.DataRoot, "autotest", "next.txt");
        private static readonly float begun = Time.realtimeSinceStartup;
        private static float nextAsk;

        private static bool Has(string word) => words.Contains(word);

        private static string[] Words()
        {
            string[] line = Environment.GetCommandLineArgs();
            if (!line.Contains("-td-autotest")) return new string[0];
            const string Ran = "SP2TD self-test ran";
            bool again = AppDomain.CurrentDomain.GetData(Ran) != null;
            AppDomain.CurrentDomain.SetData(Ran, true);
            if (!again) return line;
            if (!System.IO.File.Exists(Next)) return new string[0];        // the plugin was loaded again by hand
            string[] next = System.IO.File.ReadAllText(Next).Split(new[] { ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            System.IO.File.Delete(Next);
            return next.Concat(new[] { "-td-autotest" }).ToArray();
        }

        // The game stays open: another run when the file asks for one, with the plugin as it is on the disk by then.
        private static void Ask()
        {
            if (!stay || Time.realtimeSinceStartup < nextAsk) return;
            nextAsk = Time.realtimeSinceStartup + 0.5f;
            if (!System.IO.File.Exists(Next)) return;
            if (System.IO.File.ReadAllText(Next).Trim() == "quit")
            {
                System.IO.File.Delete(Next);
                Application.Quit();
                return;
            }
            nextAsk = float.MaxValue;
            BepInEx.Bootstrap.Chainloader.PluginInfos["com.bepis.bepinex.scriptengine"].Instance.Invoke("ReloadPlugins", 0.1f);
        }

        private static readonly bool airportsOnly = Has("-td-airports");   // without the show of the pieces
        private static readonly bool worksOnly = Has("-td-pieces");      // the show of the pieces of villages and industry
        private static readonly bool villagesOnly = Has("-td-villages");
        private static readonly bool placesOnly = Has("-td-places");     // pictures of the game's own towns, ports and works (vanilla world)
        private static readonly bool farmsOnly = Has("-td-farms");
        private static readonly bool roadsOnly = Has("-td-roads");
        private static readonly bool coarse = Has("-td-coarse");      // roads: on coarser ground too
        private static readonly bool cost = Has("-td-cost");   // villages: the frame time without boxes, roads and trees too
        private static IEnumerator<object> run;
        private static float resumeAt, deadline;
        private static Func<bool> until;
        private static bool started, finished, timedOut;
        private static string waiting = "", part = "start of the game";
        private static float seen, worked;   // the last look at the clock, and the part of the time since that the test itself took
        private static readonly Dictionary<string, float> spent = new Dictionary<string, float>(), parts = new Dictionary<string, float>(), both = new Dictionary<string, float>();
        private static string folder;
        private static Camera eye;
        private static RenderTexture picture;
        private static Texture2D copy;
        private static Transform stage;   // the pictures' axes away from the pieces

        // Called every frame by the plugin.
        public static void Tick()
        {
            if (!wanted || finished)
            {
                Ask();
                return;
            }
            if (!started)
            {
                started = true;
                Application.runInBackground = true;
                folder = System.IO.Path.Combine(WorldStore.DataRoot, "autotest", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                Directory.CreateDirectory(folder);
                Log.Info("[AUTO] self-test: pictures in " + folder);
                run = Steps();
            }
            if (Time.realtimeSinceStartup - begun > GiveUpAfter)
            {
                Finish("gave up after " + GiveUpAfter + " s");
                return;
            }
            float clock = Time.realtimeSinceStartup;
            string teleport = Teleport.Pending ? new string(Teleport.Status.Where(c => !char.IsDigit(c)).ToArray()).Replace(" ( s)", "") : null;
            Spend(until != null ? teleport ?? waiting : "fixed pauses", Mathf.Max(clock - seen - worked, 0f));
            seen = clock;
            worked = 0f;
            float now = Time.unscaledTime;
            if (now < resumeAt) return;
            try
            {
                if (until != null)
                {
                    timedOut = now > deadline;
                    if (!timedOut && !until()) return;
                    until = null;
                }
                float before = Time.realtimeSinceStartup;
                bool more = run.MoveNext();
                worked = Time.realtimeSinceStartup - before;
                Spend("the test's own rays, boxes and pictures", worked);
                if (!more)
                {
                    Finish("complete");
                    return;
                }
                if (run.Current is float seconds) resumeAt = Time.unscaledTime + seconds;
            }
            catch (Exception e)
            {
                Log.Error("[AUTO] " + e);
                Finish("stopped by an error");
            }
        }

        private static object For(float limit, Func<bool> condition, string what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            until = condition;
            waiting = what ?? "a wait (line " + line + ")";
            deadline = Time.unscaledTime + limit;
            return null;
        }

        // Until the ground near is as fine as it will be, for this many seconds on end (TerrainSR brings its own piece by piece: longer).
        private static object Settled(float still)
        {
            if (TdFlight.World != null && TdFlight.World.UsesFineGround) still += 4f;
            float since = -1f;
            return For(45f, () =>
            {
                if (TdFlight.Ground == null || !TdFlight.Ground.Settled || Roads.Busy || Houses.Busy || Fields.Busy) since = -1f;
                else if (since < 0f) since = Time.unscaledTime;
                return since >= 0f && Time.unscaledTime - since >= still;
            }, "the ground to settle");
        }

        // Where the test's own time goes: what it waited for, and in which part of it.
        private static void Spend(string what, float seconds)
        {
            Add(spent, what, seconds);
            Add(parts, part, seconds);
            Add(both, part + ": " + what, seconds);
        }

        private static void Add(Dictionary<string, float> to, string key, float seconds)
        {
            to.TryGetValue(key, out float before);
            to[key] = before + seconds;
        }

        private static string Longest(Dictionary<string, float> of, int most) =>
            string.Join("; ", of.OrderByDescending(k => k.Value).Take(most).Where(k => k.Value >= 0.5f).Select(k => k.Key + " " + N(k.Value) + " s"));

        private static void Finish(string how)
        {
            finished = true;
            Log.Info("[AUTO] time by what it waited for: " + Longest(spent, 20));
            Log.Info("[AUTO] time by part: " + Longest(parts, 20));
            Log.Info("[AUTO] longest of all: " + Longest(both, 25));
            if (eye != null) UnityEngine.Object.Destroy(eye.gameObject);
            if (picture != null) UnityEngine.Object.Destroy(picture);
            if (copy != null) UnityEngine.Object.Destroy(copy);
            if (stage != null) UnityEngine.Object.Destroy(stage.gameObject);
            Log.Info("[AUTO] end: " + how + ", " + N(Time.realtimeSinceStartup - begun) + " s since the start of the run");
            if (!stay) Application.Quit();
        }

        private static FlightScenePlayer Player => FlightSceneScript.Instance != null ? FlightSceneScript.Instance.LocalPlayer : null;

        private static bool Ready()
        {
            FlightScenePlayer p = Player;
            return p != null && !p.IsLoadingCraft && !p.IsRepositioning && (p.Aircraft != null || p.Graphics != null) && TdFlight.IsActive && TdFlight.Field != null && TdFlight.Root != null &&
                   Camera.main != null;
        }

        private static IEnumerator<object> Steps()
        {
            WorldDefinition world = WorldStore.Current;
            if (FlightSceneScript.Instance != null && world != null)      // still in the flight of the run before
            {
                yield return For(60f, () => Ready() && TdFlight.World != null, "the player");
                if (!timedOut && TdFlight.World.Id == world.Id)
                {
                    yield return Settled(2f);
                    foreach (object o in Chosen()) yield return o;
                    yield break;
                }
                throw new InvalidOperationException("the game that is open flies in another world");
            }
            yield return For(180f, () => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "MainMenu" && Assets.Scripts.Game.Instance != null);
            if (timedOut) throw new TimeoutException("no main menu");
            yield return 3f;
            if (placesOnly)
            {
                foreach (object o in Places()) yield return o;
                yield break;
            }
            if (world == null) throw new InvalidOperationException("no world is selected");
            part = "loading the flight";
            Log.Info("[AUTO] flying into " + world.Name + " (" + world.Mode + ")");
            WorldSession.LaunchFlight();
            yield return For(240f, Ready, "the player");
            if (timedOut) throw new TimeoutException("the flight is not ready: player " + (Player != null) + ", ground " + (TdFlight.Field != null) + ", camera " + (Camera.main != null));
            yield return Settled(3f);

            part = "the first teleport";
            SpawnInfo spawn = new TdMap(world).Spawn;
            if (spawn == null) throw new InvalidOperationException("the world has no start point");
            Vector3 at = new TdMap(world).StartPoint;
            Teleport.Request(at.x, at.z, Teleport.Kind.Ground);
            yield return For(300f, () => !Teleport.Pending, "the teleport");
            if (timedOut) throw new TimeoutException("the teleport: " + Teleport.Status);
            yield return For(60f, Ready, "the player");
            yield return Settled(3f);
            FlightScenePlayer player = Player;
            Log.Info("[AUTO] player at " + P(player.GlobalPosition) + ", aircraft " + (player.Aircraft != null ? "yes" : "NO") + ", " + Teleport.Status);
            if (Mathf.Abs(player.GlobalPosition.x - at.x) > 2000f) throw new InvalidOperationException("the teleport did not work");
            foreach (object o in Chosen()) yield return o;
        }

        // The part of the test that was asked for.
        private static IEnumerable<object> Chosen()
        {
            part = "looking for places";
            FlightScenePlayer player = Player;
            Vector3 at = player.GlobalPosition;
            if (!worksOnly && !villagesOnly && !farmsOnly && !roadsOnly)
                foreach (object o in FrameTime("before the pieces")) yield return o;

            if (words.Any(w => w.StartsWith("-td-look=", StringComparison.Ordinal)))
            {
                foreach (object o in Sights()) yield return o;
                yield break;
            }
            if (worksOnly)
            {
                foreach (object o in Works()) yield return o;
                yield break;
            }
            if (villagesOnly)
            {
                foreach (object o in VillageSteps()) yield return o;
                yield break;
            }
            if (farmsOnly)
            {
                foreach (object o in FarmSteps()) yield return o;
                yield break;
            }
            if (roadsOnly)
            {
                foreach (object o in RoadSteps()) yield return o;
                yield break;
            }
            if (!airportsOnly)
                foreach (object o in Pieces()) yield return o;

            foreach (object o in Airfield()) yield return o;
        }

        // What the game's own places look like: from above, and from the ground at places picked by chance.
        private static IEnumerable<object> Places()
        {
            if (WorldStore.Current != null) throw new InvalidOperationException("this one wants the vanilla world");
            part = "loading the flight";
            WorldSession.LaunchFlight();
            yield return For(240f, () => Player != null && !Player.IsLoadingCraft && !Player.IsRepositioning && Player.Aircraft != null && Camera.main != null, "the player");
            if (timedOut) throw new TimeoutException("the flight is not ready");
            yield return 10f;
            part = "places";
            FlightSceneScript.Instance.Environment.TimeOfDay = 9.5f;
            stage = new GameObject("SP2TD stage").transform;
            Dictionary<string, Vector3> spots = new Dictionary<string, Vector3>();
            foreach (Assets.Scripts.Flight.Proximity.ProximityLoadedObject o in UnityEngine.Object.FindObjectsByType<Assets.Scripts.Flight.Proximity.ProximityLoadedObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                spots[o.Name] = o.Position + GameWorld.Instance.FloatingOriginOffset;
                Log.Info("[AUTO] place " + o.Name + " at " + P(spots[o.Name]) + ", loads at " + N(Mathf.Sqrt(o.SynchronousLoadDistanceSquared)) + " m");
            }
            System.Random luck = new System.Random(5);
            foreach (KeyValuePair<string, Vector3> spot in spots.OrderBy(q => q.Key))
            {
                string[] left = { "terrain", "thermal", "ocean", "reef", "race", "orb", "convoy", "cloud", "wind" };
                if (left.Any(w => spot.Key.ToLowerInvariant().Contains(w))) continue;
                PositionUtility.TeleportPlayer(spot.Value + Vector3.up * 700f, Vector3.zero, Vector3.forward * 90f);
                yield return 3.5f;
                Assets.Scripts.Flight.Proximity.ProximityLoader loader = Assets.Scripts.Flight.Proximity.ProximityLoader.Instance;
                GameObject made = loader.GetProximityLoadedGameObject(spot.Key);
                MeshRenderer[] drawn = made != null ? made.GetComponentsInChildren<MeshRenderer>().Where(m => m.enabled && m.bounds.size.magnitude < 900f).ToArray() : new MeshRenderer[0];
                if (drawn.Length < 3)
                {
                    Log.Info("[AUTO] " + spot.Key + ": " + (made == null ? "not loaded" : drawn.Length + " meshes"));
                    continue;
                }
                foreach (IGrouping<string, Transform> g in made.GetComponentsInChildren<Transform>().Where(t => t.childCount > 3).GroupBy(t => System.Text.RegularExpressions.Regex.Replace(t.name, @"[ _]*\(?\d+\)?$", "")).OrderBy(g => g.Key).Take(60))
                    Log.Info("[AUTO] in " + spot.Key + ": " + g.Key + " x" + g.Count());
                float x = Median(drawn.Select(m => m.bounds.center.x)), z = Median(drawn.Select(m => m.bounds.center.z)), y = Median(drawn.Select(m => m.bounds.min.y));
                float wide = Mathf.Clamp(Median(drawn.Select(m => Mathf.Abs(m.bounds.center.x - x) + Mathf.Abs(m.bounds.center.z - z))) * 1.6f, 60f, 1100f);
                Log.Info("[AUTO] " + spot.Key + ": " + drawn.Length + " meshes, about " + N(2f * wide) + " m wide");
                Vector3 c = new Vector3(x, y, z);
                string file = File(spot.Key);
                Shoot(file + "-0", c + new Vector3(-0.9f, 0.75f, -1.1f) * wide, c);
                yield return null;
                Shoot(file + "-1", c + new Vector3(0.8f, 0.3f, 0.7f) * wide, c);
                yield return null;
                for (int k = 2, tries = 0; k < 8 && tries < 60; tries++)
                {
                    MeshRenderer m = drawn[luck.Next(drawn.Length)];
                    if (m == null) continue;
                    float turn = (float)luck.NextDouble() * 6.283f, off = m.bounds.extents.magnitude * 0.6f + 22f;
                    Vector3 to = m.bounds.center, from = new Vector3(to.x + off * Mathf.Cos(turn), y + 400f, to.z + off * Mathf.Sin(turn));
                    if (!Physics.Raycast(from, Vector3.down, out RaycastHit hit, 900f, Mask, QueryTriggerInteraction.Ignore)) continue;
                    from.y = Mathf.Max(hit.point.y, y - 30f) + (k % 2 == 0 ? 3f : 14f);
                    if (hit.point.y > m.bounds.max.y + 4f || Physics.Linecast(from, Vector3.Lerp(from, to, 0.35f), Mask, QueryTriggerInteraction.Ignore)) continue;
                    to.y = Mathf.Min(to.y, from.y + off * 0.25f);
                    Shoot(file + "-" + k++, from, to);
                    yield return null;
                }
                if (drawn.Length < 150) continue;
                FlightSceneScript.Instance.Environment.TimeOfDay = 22.5f;
                yield return 2f;
                x = Median(drawn.Where(m => m != null).Select(m => m.bounds.center.x));     // the origin may have moved
                z = Median(drawn.Where(m => m != null).Select(m => m.bounds.center.z));
                y = Median(drawn.Where(m => m != null).Select(m => m.bounds.min.y));
                c = new Vector3(x, y, z);
                Shoot(file + "-8-night", c + new Vector3(-500f, 330f, -600f), c);
                yield return null;
                Shoot(file + "-9-night", c + new Vector3(120f, 45f, 140f), c);
                yield return null;
                FlightSceneScript.Instance.Environment.TimeOfDay = 9.5f;
                yield return 1f;
            }
        }

        private static float Median(IEnumerable<float> of)
        {
            float[] v = of.OrderBy(q => q).ToArray();
            return v[v.Length / 2];
        }

        private static IEnumerable<object> Works()
        {
            PieceShow.OfWorks = true;
            PieceShow.Toggle();
            yield return For(300f, () => PieceShow.IsReady || !PieceShow.IsOpen);
            if (!PieceShow.IsReady) throw new InvalidOperationException("the pieces did not go up: " + PieceShow.Status);
            yield return 5f;
            Log.Info("[AUTO] pieces: " + PieceShow.Status);
            foreach (object o in FrameTime("with the pieces")) yield return o;
            Transform root = PieceShow.Root;
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            foreach (TMPro.TextMeshPro label in root.GetComponentsInChildren<TMPro.TextMeshPro>())
                if (label.name == "label") label.gameObject.SetActive(false);
            yield return 4f;
            List<PieceShow.View> views = PieceShow.Views();
            float depth = views.Max(v => v.Box.max.z);
            Shoot("00-overview", new Vector3(0f, 260f, -220f), new Vector3(0f, 0f, depth * 0.45f));
            yield return null;
            int n = 10;
            foreach (PieceShow.View v in views)
            {
                Vector3 c = v.Box.center;
                float r = Mathf.Max(v.Box.extents.magnitude, 4f);
                Shoot(n++.ToString("00") + "-" + File(v.Name), c + new Vector3(-0.75f, 0.45f, -1f).normalized * r * 2.1f, c);
                yield return null;
                Probe(root, v);
            }
            // What the game's renderer does with lamps.
            UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset urp = UnityEngine.Rendering.Universal.UniversalRenderPipeline.asset;
            Log.Info("[AUTO] lamps: additional lights " + urp.additionalLightsRenderingMode + ", " + urp.maxAdditionalLightsCount + " for each object; " + SystemInfo.graphicsDeviceType);
            FlightSceneScript.Instance.Environment.TimeOfDay = 23f;
            yield return 4f;
            Shoot("91-night", new Vector3(-60f, 25f, -60f), new Vector3(0f, 0f, 30f));
            yield return null;
            List<GameObject> lamps = new List<GameObject>();
            for (int k = 0; k < 12; k++)
            {
                GameObject go = new GameObject("lamp");
                go.transform.SetParent(root, false);
                go.transform.localPosition = new Vector3(-90f + k * 16f, 7f, k % 2 == 0 ? 4f : 60f);
                Light l = go.AddComponent<Light>();
                l.type = LightType.Point;
                l.range = 24f;
                l.color = new Color(1f, 0.78f, 0.5f);
                l.intensity = 40f;
                lamps.Add(go);
            }
            yield return 1f;
            foreach (object o in FrameTime("with 12 lamps")) yield return o;
            Shoot("92-lamps", new Vector3(-60f, 25f, -60f), new Vector3(0f, 0f, 30f));
            yield return null;
            Shoot("93-lamps-low", new Vector3(-80f, 6f, -30f), new Vector3(-40f, 0f, 60f));
            yield return null;
            foreach (GameObject go in lamps) UnityEngine.Object.Destroy(go);
            Vector3 g = Player.GlobalPosition + new Vector3(40f, 0f, 40f);        // and with the ground
            for (int k = 0; k < 12; k++)
            {
                GameObject go = new GameObject("lamp");
                go.transform.SetParent(TdFlight.Root.transform, false);
                float x = g.x + (k % 4) * 30f, z = g.z + k / 4 * 30f;
                go.transform.localPosition = new Vector3(x, TdFlight.Field.Height(x, z) + 7f, z);
                Light l = go.AddComponent<Light>();
                l.type = LightType.Point;
                l.range = 24f;
                l.color = new Color(1f, 0.78f, 0.5f);
                l.intensity = 40f;
                lamps.Add(go);
            }
            yield return 1f;
            Vector3 from = root.InverseTransformPoint(TdFlight.Root.transform.TransformPoint(g + new Vector3(-50f, 45f, -50f))), to = root.InverseTransformPoint(TdFlight.Root.transform.TransformPoint(g + new Vector3(40f, 0f, 30f)));
            Shoot("94-lamps-ground", from, to);
            yield return null;
            foreach (GameObject go in lamps) UnityEngine.Object.Destroy(go);
            PieceShow.Toggle();
            yield return 2f;
        }

        private static IEnumerable<object> Pieces()
        {
            PieceShow.Toggle();
            yield return For(300f, () => PieceShow.IsReady || !PieceShow.IsOpen);
            if (!PieceShow.IsReady) throw new InvalidOperationException("the pieces did not go up: " + PieceShow.Status);
            yield return 5f;
            Log.Info("[AUTO] pieces: " + PieceShow.Status);
            foreach (object o in FrameTime("with the pieces")) yield return o;

            Transform root = PieceShow.Root;
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            foreach (TMPro.TextMeshPro label in root.GetComponentsInChildren<TMPro.TextMeshPro>())
                if (label.name == "label") label.gameObject.SetActive(false);
            yield return 4f;
            List<PieceShow.View> views = PieceShow.Views();
            float depth = views.Max(v => v.Box.max.z);
            Shoot("00-overview", new Vector3(0f, 260f, -220f), new Vector3(0f, 0f, depth * 0.45f));
            yield return null;
            Shoot("01-overview-back", new Vector3(0f, 200f, depth + 150f), new Vector3(0f, 0f, depth * 0.5f));
            yield return null;
            Shoot("02-runway-start", new Vector3(-315f, 12f, 35f), new Vector3(-200f, 0f, 35f));
            yield return null;
            Shoot("03-runway-end", new Vector3(315f, 12f, 35f), new Vector3(200f, 0f, 35f));
            yield return null;
            Shoot("04-runway-numbers", new Vector3(-262f, 45f, 34f), new Vector3(-250f, 0f, 35f));
            yield return null;
            Shoot("05-runway-low", new Vector3(-240f, 1.8f, 30f), new Vector3(-140f, 0f, 36f));
            yield return null;
            Shoot("06-surfaces", new Vector3(0f, 60f, -10f), new Vector3(0f, 0f, 85f));
            yield return null;
            for (int k = 0; k < 5; k++)
            {
                Shoot("07-surface-" + (k + 1), new Vector3((k - 2) * 80f - 14f, 5f, 62f), new Vector3((k - 2) * 80f + 4f, 0f, 84f));
                yield return null;
            }

            int n = 10;
            foreach (PieceShow.View v in views)
            {
                Vector3 c = v.Box.center;
                float r = Mathf.Max(v.Box.extents.magnitude, 4f);
                string name = n++.ToString("00") + "-" + File(v.Name);
                Shoot(name + "-a", c + new Vector3(-0.75f, 0.55f, -1f).normalized * r * 2.3f, c);
                yield return null;
                Shoot(name + "-b", new Vector3(c.x + r * 0.9f, 1.8f, v.Box.min.z - r * 1.5f), new Vector3(c.x, Mathf.Min(c.y, r * 0.5f), c.z));
                yield return null;
                Probe(root, v);
            }

            foreach (object o in Doors(root)) yield return o;
            foreach (object o in Runway(root)) yield return o;

            Log.Info("[AUTO] opening the flight panel");
            bool panel = false;
            try
            {
                FlightPanel.Toggle();
                panel = true;
            }
            catch (Exception e)
            {
                Log.Warn("[AUTO] the flight panel: " + e.Message);
            }
            yield return 3f;
            UnityEngine.UI.ScrollRect[] scrolls = UnityEngine.Object.FindObjectsByType<UnityEngine.UI.ScrollRect>(FindObjectsSortMode.None);
            foreach (UnityEngine.UI.ScrollRect s in scrolls) s.verticalNormalizedPosition = 0f;
            yield return 1f;
            if (panel) ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, "90-panel.png"));
            yield return 2f;

            PieceShow.Toggle();
            yield return 2f;
            Log.Info("[AUTO] pieces closed: " + (PieceShow.IsOpen || root != null ? "SOMETHING IS LEFT" : "nothing left"));
        }

        // ---- the parts -----------------------------------------------------------------------------------------------------------------

        private static IEnumerable<object> FrameTime(string what)
        {
            int from = Time.frameCount;
            float t = Time.unscaledTime, worst = 0f;
            TdFlight.Costs.Clear();
            List<float> took = new List<float>();
            yield return For(3f, () =>
            {
                worst = Mathf.Max(worst, Time.unscaledDeltaTime);
                took.Add(Time.unscaledDeltaTime);
                return false;
            }, "measuring the frame time");
            took.Sort();
            float usual = took[took.Count / 2];
            int frames = Mathf.Max(1, Time.frameCount - from);
            float each = (Time.unscaledTime - t) / frames;
            string costs = string.Join(", ", TdFlight.Costs.OrderByDescending(c => c.Value).Take(4).Select(c => c.Key + " " + N2((float)c.Value / frames)));
            Log.Info("[AUTO] frame time " + what + ": " + N(usual * 1000f) + " ms (" + N(1f / usual) + " FPS) the usual one, " + N(each * 1000f) + " on average, worst " + N(worst * 1000f) + " ms" +
                     (TdFlight.Trees != null ? "; " + TdFlight.Trees.Trees + " trees so far, " + TdFlight.Trees.Waiting + " squares being planted" : "") + "; our ms a frame: " + costs);
        }

        // What the frame time of a place goes to: it again with one thing after the other switched off.
        private static IEnumerable<object> Without(string place)
        {
            foreach (KeyValuePair<string, BepInEx.Configuration.ConfigEntry<bool>> part in new Dictionary<string, BepInEx.Configuration.ConfigEntry<bool>>
                     {
                         ["the ground under the water"] = TdConfig.WaterCalm, ["the game's pieces"] = TdConfig.PiecesEnabled, ["buildings"] = TdConfig.BuildingsEnabled, ["roads"] = TdConfig.RoadsEnabled, ["fields"] = TdConfig.FarmsEnabled, ["trees"] = TdConfig.TreesEnabled,
                     })
            {
                part.Value.Value = false;
                yield return 2f;
                foreach (object o in FrameTime(place + " without " + part.Key)) yield return o;
                part.Value.Value = true;
                yield return 2f;
            }
        }

        // What an aircraft would hit: rays from above, and level ones 1.5 m over the slab from the front.
        private static void Probe(Transform root, PieceShow.View v)
        {
            Bounds b = v.Box;
            const int Side = 7;
            int above = 0, front = 0;
            float highest = 0f;
            HashSet<int> layers = new HashSet<int>();
            for (int i = 0; i < Side; i++)
            {
                float fx = Mathf.Lerp(b.min.x, b.max.x, (i + 0.5f) / Side);
                for (int j = 0; j < Side; j++)
                {
                    Vector3 from = new Vector3(fx, b.max.y + 5f, Mathf.Lerp(b.min.z, b.max.z, (j + 0.5f) / Side));
                    if (!Physics.Raycast(root.TransformPoint(from), Vector3.down, out RaycastHit hit, b.max.y + 20f, Mask, QueryTriggerInteraction.Ignore) || !Of(hit, v.Holder)) continue;
                    above++;
                    highest = Mathf.Max(highest, root.InverseTransformPoint(hit.point).y);
                    layers.Add(hit.collider.gameObject.layer);
                }
                if (Physics.Raycast(root.TransformPoint(new Vector3(fx, 1.5f, b.min.z - 5f)), root.forward, out RaycastHit ahead, b.size.z + 5f, Mask, QueryTriggerInteraction.Ignore) && Of(ahead, v.Holder)) front++;
            }
            Log.Info("[AUTO] collision " + v.Name + ": " + above + "/" + Side * Side + " rays from above hit it (top at " + N(highest) + " of " + N(b.max.y) + " m), " + front + "/" + Side +
                     " from the front; layers " + string.Join(",", layers) + (above + front == 0 ? "; NO COLLISION" : ""));
        }

        private static bool Of(RaycastHit hit, GameObject holder) => holder != null && hit.collider.transform.IsChildOf(holder.transform);

        private static IEnumerable<object> Doors(Transform root)
        {
            HangarDoor[] doors = root.GetComponentsInChildren<HangarDoor>(true);
            Log.Info("[AUTO] doors: " + doors.Length + " trigger(s)");
            if (doors.Length == 0) yield break;
            FlightScenePlayer player = Player;
            Collider part = player.Aircraft != null ? player.Aircraft.GetComponentsInChildren<Collider>().FirstOrDefault(c => !c.isTrigger) : null;
            Dictionary<Transform, Matrix4x4> closed = Poses(root);
            List<GameObject> probes = new List<GameObject>();
            for (int k = 0; k < doors.Length; k++)
            {
                ShootDoor(root, doors[k], "70-door-" + (k + 1).ToString("00") + "-1closed", true);
                yield return null;
            }
            foreach (HangarDoor door in doors)
            {
                Collider trigger = door.GetComponents<Collider>().FirstOrDefault(c => c.isTrigger);
                if (trigger == null)
                {
                    Log.Warn("[AUTO] door " + Path(door.transform, root) + ": NO TRIGGER");
                    continue;
                }
                GameObject probe = new GameObject("SP2TD door probe");
                probe.layer = part != null ? part.gameObject.layer : 0;
                probe.transform.position = trigger.bounds.center;
                probe.AddComponent<SphereCollider>().radius = 0.5f;
                Rigidbody body = probe.AddComponent<Rigidbody>();
                body.useGravity = false;
                body.constraints = RigidbodyConstraints.FreezeAll;
                probes.Add(probe);
            }
            yield return 30f;
            Dictionary<Transform, Matrix4x4> open = Poses(root);
            Report(root, doors, closed, open, "opened");
            for (int k = 0; k < doors.Length; k++)
            {
                ShootDoor(root, doors[k], "70-door-" + (k + 1).ToString("00") + "-2open", false);
                yield return null;
            }
            foreach (GameObject probe in probes) UnityEngine.Object.Destroy(probe);
            yield return 45f;
            Dictionary<Transform, Matrix4x4> left = Poses(root);
            Report(root, doors, closed, left, "away from where they started, after leaving");
            Report(root, doors, open, left, "moved back");
            for (int k = 0; k < doors.Length; k++)
            {
                ShootDoor(root, doors[k], "70-door-" + (k + 1).ToString("00") + "-3left", false);
                yield return null;
            }
        }

        private static readonly Dictionary<HangarDoor, KeyValuePair<Vector3, Vector3>> doorViews = new Dictionary<HangarDoor, KeyValuePair<Vector3, Vector3>>();

        // Square to the door, from outside its building; the same place each time.
        private static void ShootDoor(Transform root, HangarDoor door, string name, bool first)
        {
            if (first)
            {
                Transform holder = door.transform;
                while (holder.parent != null && holder.parent != root) holder = holder.parent;
                PieceShow.View v = PieceShow.Views().FirstOrDefault(w => w.Holder == holder.gameObject);
                Bounds b = new Bounds();
                bool any = false;
                foreach (Renderer r in door.Doors.Where(d => d != null).SelectMany(d => d.GetComponentsInChildren<Renderer>()))
                {
                    Bounds l = r.bounds;
                    foreach (Vector3 q in new[] { l.min, l.max })
                    {
                        Vector3 p = root.InverseTransformPoint(q);
                        if (any) b.Encapsulate(p);
                        else b = new Bounds(p, Vector3.zero);
                        any = true;
                    }
                }
                if (!any || v == null) return;
                Vector3 side = b.size.x < b.size.z ? Vector3.right : Vector3.forward;
                if (Vector3.Dot(b.center - v.Box.center, side) < 0f) side = -side;
                float far = Mathf.Max(9f, Mathf.Max(b.size.x, b.size.z) * 1.1f);
                Vector3 from = b.center + side * far + Vector3.Cross(side, Vector3.up) * far * 0.25f;
                from.y = 3f;
                doorViews[door] = new KeyValuePair<Vector3, Vector3>(from, b.center);
                Log.Info("[AUTO] picture " + name + ": " + Path(door.transform, root));
            }
            if (doorViews.TryGetValue(door, out KeyValuePair<Vector3, Vector3> view)) Shoot(name, view.Key, view.Value);
        }

        private static Dictionary<Transform, Matrix4x4> Poses(Transform root)
        {
            return root.GetComponentsInChildren<HangarDoor>(true).SelectMany(d => d.Doors).Where(d => d != null).SelectMany(d => d.GetComponentsInChildren<Transform>(true)).Distinct()
                .ToDictionary(t => t, t => Matrix4x4.TRS(t.localPosition, t.localRotation, Vector3.one));
        }

        private static void Report(Transform root, HangarDoor[] doors, Dictionary<Transform, Matrix4x4> before, Dictionary<Transform, Matrix4x4> after, string what)
        {
            foreach (HangarDoor door in doors)
            {
                List<Transform> moved = door.Doors.Where(d => d != null).SelectMany(d => d.GetComponentsInChildren<Transform>(true)).Distinct()
                    .Where(t => before.ContainsKey(t) && after.ContainsKey(t) && Enumerable.Range(0, 16).Any(k => Mathf.Abs(before[t][k] - after[t][k]) > 0.01f)).ToList();
                float most = moved.Select(t => ((Vector3)before[t].GetColumn(3) - (Vector3)after[t].GetColumn(3)).magnitude).DefaultIfEmpty().Max();
                float turned = moved.Select(t => Quaternion.Angle(before[t].rotation, after[t].rotation)).DefaultIfEmpty().Max();
                Log.Info("[AUTO] door " + Path(door.transform, root) + ": " + moved.Count + " part(s) " + what + ", by up to " + N2(most) + " (in its parent's units), " + N(turned) + " deg");
            }
        }

        private static IEnumerable<object> Runway(Transform root)
        {
            PieceShow.GoToRunway();
            yield return 2f;
            yield return For(30f, Ready, "the player");
            yield return 8f;
            FlightScenePlayer player = Player;
            AircraftScript craft = player.Aircraft;
            float surface = root.position.y + GameWorld.Instance.FloatingOriginOffset.y + PieceShow.RunwayTop;
            Vector3 v = player.Velocity, r = player.Rotation;
            Log.Info("[AUTO] on the runway: player " + N(player.GlobalPosition.y - surface) + " m over its surface, speed " + N(v.magnitude) + " m/s, pitch " + N(Mathf.DeltaAngle(0f, r.x)) + ", heading " +
                     N(r.y) + " (runway " + N(PieceShow.RunwayHeading) + "), roll " + N(Mathf.DeltaAngle(0f, r.z)) + " deg");
            Vector3 local = root.InverseTransformPoint(player.FramePosition);
            Shoot("80-aircraft-side", local + new Vector3(2f, 5f, -22f), local);
            yield return null;
            Shoot("81-aircraft-behind", local + new Vector3(-25f, 7f, 0f), local + new Vector3(20f, 0f, 0f));
            yield return null;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, "82-screen.png"));
            yield return 1f;
            if (craft == null)
            {
                Log.Warn("[AUTO] no aircraft: no rolling test");
                yield break;
            }
            // Pushed to 20 m/s along the runway: how level does it roll?
            Vector3 from = player.GlobalPosition;
            craft.SetVelocity(root.right * 20f);
            float up = 0f, low = float.MaxValue, high = float.MinValue, begin = Time.unscaledTime;
            yield return For(8f, () =>
            {
                if (Time.unscaledTime - begin < 0.5f) return false;
                up = Mathf.Max(up, Mathf.Abs(craft.Velocity.y));
                float y = Player.GlobalPosition.y - surface;
                low = Mathf.Min(low, y);
                high = Mathf.Max(high, y);
                return false;
            });
            Vector3 moved = Player.GlobalPosition - from;
            Log.Info("[AUTO] pushed at 20 m/s: rolled " + N(moved.magnitude) + " m in 8 s, height over the surface " + N2(low) + ".." + N2(high) + " m, fastest up or down " + N2(up) + " m/s, now " +
                     N(craft.Velocity.magnitude) + " m/s");
        }

        // Stretches of road with their ground on the disk: a main one, a country one, and one with a deck; as seen, as the wheels meet them, what they cost.
        private static IEnumerable<object> RoadSteps()
        {
            yield return For(240f, () => Roads.Net.Chunks.Count > 0);
            if (timedOut)
            {
                Log.Warn("[AUTO] NO ROADS arrived: " + Roads.Status);
                yield break;
            }
            yield return Settled(6f);   // blocks levelled only now are read again
            RoadNet net = Roads.Net;
            Vector3 here = Player.GlobalPosition;
            string blocks = System.IO.Path.Combine(WorldStore.FolderOf(TdFlight.World.Id), "blocks");
            Func<RoadNet.Chunk, bool> disk = c =>
            {
                BlockTerrain.BlockOf(c.X, c.Z, out int bi, out int bj);
                return System.IO.File.Exists(System.IO.Path.Combine(blocks, "b_" + bi + "_" + bj + ".f32"));
            };
            List<RoadNet.Chunk> near = net.Chunks.Where(disk).OrderBy(c => (c.X - here.x) * (c.X - here.x) + (c.Z - here.z) * (c.Z - here.z)).ToList();
            Log.Info("[AUTO] roads: " + Roads.Status + "; " + near.Count + " stretches with their ground on the disk");
            int visit = 0;
            string[] asked = words.Where(a => a.StartsWith("-td-road=", StringComparison.Ordinal)).Select(a => a.Substring(9)).ToArray();   // way/stretch
            foreach (string a in asked)
                foreach (RoadNet.Chunk c in net.Chunks.Where(c => c.Way + "/" + c.Index == a).ToList())
                    foreach (object o in Drive(c, ++visit)) yield return o;
            if (asked.Length > 0) yield break;
            foreach (bool main in new[] { true, false })
            {
                List<RoadNet.Chunk> some = near.Where(c => net.Ways[c.Way].Main == main && c.To - c.From > 300f).ToList();
                if (some.Count == 0) Log.Warn("[AUTO] no " + (main ? "main" : "country") + " road near");
                else
                    foreach (object o in Drive(some[Math.Min(2, some.Count - 1)], ++visit)) yield return o;
            }
        }

        // Villages with their ground on the disk, one of each thing they live on: every building against the ground drawn, what an aircraft would meet of it, the streets, how it
        // looks by day and by night.
        private static IEnumerable<object> VillageSteps()
        {
            yield return For(240f, () => Villages.Known.Places.Any(v => !v.Farm));
            if (timedOut)
            {
                Log.Warn("[AUTO] NO VILLAGES arrived: " + Roads.Status);
                yield break;
            }
            yield return Settled(6f);   // blocks levelled only now are read again
            Vector3 here = Player.GlobalPosition;
            string blocks = System.IO.Path.Combine(WorldStore.FolderOf(TdFlight.World.Id), "blocks");
            Func<Villages.Place, bool> disk = v =>
            {
                BlockTerrain.BlockOf((float)v.X, (float)v.Z, out int bi, out int bj);
                return System.IO.File.Exists(System.IO.Path.Combine(blocks, "b_" + bi + "_" + bj + ".f32"));
            };
            List<Villages.Place> near = Villages.Known.Places.Where(v => !v.Farm).Where(disk).OrderBy(v => (v.X - here.x) * (v.X - here.x) + (v.Z - here.z) * (v.Z - here.z)).ToList();
            Log.Info("[AUTO] villages: " + Roads.Status + ", " + Villages.Known.Count + " buildings; " + near.Count + " with their ground on the disk");
            int visit = 0;
            string[] asked = words.Where(w => w.StartsWith("-td-at=", StringComparison.Ordinal)).SelectMany(w => w.Substring(7).Split(',')).ToArray();     // these places only
            List<Villages.Place> visits = asked.Length > 0 ? near.Where(v => asked.Contains(v.Name)).ToList()
                : near.GroupBy(v => v.City ? "city" : v.Function).Select(g => g.OrderByDescending(v => v.Houses.Length).First()).OrderByDescending(v => v.Houses.Length).Take(5).ToList();
            foreach (Villages.Place v in visits)
                foreach (object o in Stroll(v, ++visit)) yield return o;
        }

        // The tunnel nearest to a place, along its road: its mouths from the cutting before them and from above, and its inside.
        private static IEnumerable<object> Tube(string name, Vector3 near)
        {
            RoadNet.Way way = Roads.Net.Ways.Where(w => w.Tube).OrderBy(w => w.X.Zip(w.Z, (x, z) => (x - near.x) * (x - near.x) + (z - near.z) * (z - near.z)).Min()).FirstOrDefault();
            if (way == null)
            {
                Log.Warn("[AUTO] PROBLEM: no tunnel near " + name);
                yield break;
            }
            Func<float, float, Vector3> along = (s, over) =>
            {
                s = Mathf.Clamp(s, 0f, way.Length - 0.01f);
                int k = Mathf.Clamp(Array.FindLastIndex(way.S, v => v <= s), 0, way.S.Length - 2);
                float t = (s - way.S[k]) / (way.S[k + 1] - way.S[k]);
                return new Vector3((float)(way.X[k] + (way.X[k + 1] - way.X[k]) * t), Mathf.Lerp(way.Y[k], way.Y[k + 1], t) + over, (float)(way.Z[k] + (way.Z[k + 1] - way.Z[k]) * t));
            };
            Log.Info("[AUTO] tunnel " + name + ": " + N(way.Length) + " m with its cuttings, from " + P(along(0f, 0f)) + " to " + P(along(way.Length, 0f)));
            bool first = (along(0f, 0f) - near).sqrMagnitude < (along(way.Length, 0f) - near).sqrMagnitude;
            Func<float, float, Vector3> from = (s, over) => along(first ? s : way.Length - s, over);
            foreach (object o in Screen("look-" + name + "-mouth", from(2f, 4f), from(80f, 4f))) yield return o;
            foreach (object o in Screen("look-" + name + "-over", from(0f, 38f), from(70f, 2f))) yield return o;
            foreach (object o in Screen("look-" + name + "-in", from(90f, 2.5f), from(150f, 2.5f))) yield return o;
            foreach (object o in Screen("look-" + name + "-out", from(120f, 2.5f), from(20f, 3f))) yield return o;
        }

        // The railway nearest to a place: from between its rails, from beside it, from above and from far away; and what wheels meet of it.
        private static IEnumerable<object> Track(string name, Vector3 near, float back)
        {
            RoadNet.Way way = null;
            float at = 0f, best = float.MaxValue;
            foreach (RoadNet.Way w in Roads.Net.Ways.Where(w => w.Rail && !w.Tube))
                for (int k = 0; k < w.S.Length; k++)
                {
                    float d = (float)((w.X[k] - near.x) * (w.X[k] - near.x) + (w.Z[k] - near.z) * (w.Z[k] - near.z));
                    if (d >= best) continue;
                    best = d;
                    way = w;
                    at = w.S[k];
                }
            if (way == null)
            {
                Log.Warn("[AUTO] PROBLEM: no railway near " + name);
                yield break;
            }
            Func<float, float, float, Vector3> spot = (s, right, up) =>
            {
                way.At(Mathf.Clamp(s, 0f, way.Length - 0.01f), out double x, out double z, out float y, out float dx, out float dz);
                return new Vector3((float)x + right * dz, y + up, (float)z - right * dx);
            };
            if (at < back) back = -back;      // the track begins here: look from the other side
            Vector3 to = spot(at, 0f, 0.5f);
            Log.Info("[AUTO] railway " + name + ": " + N(way.Length) + " m long, " + N(Mathf.Sqrt(best)) + " m from the place asked for, at " + P(to));
            foreach (object o in Screen("look-" + name + "-rails", spot(at - back, 0f, 2.2f), to)) yield return o;
            foreach (object o in Screen("look-" + name + "-side", spot(at - 0.5f * back, 14f, 5f), to)) yield return o;
            foreach (object o in Screen("look-" + name + "-over", spot(at - 1.5f * back, 45f, 60f), to)) yield return o;
            foreach (object o in Screen("look-" + name + "-far", spot(at - 8f * back, 260f, 200f), to)) yield return o;
            Rays(Roads.Standing().Where(s => Roads.Net.Ways[s.Key.Way].Rail).ToList());
            Rays(Roads.Standing().Where(s => !Roads.Net.Ways[s.Key.Way].Rail).ToList());
        }

        // Pictures of any places, by the game's own camera: -td-look=name,x,z,radius[,heading,height];... With a heading (degrees) one picture only: from `radius` m before the
        // place on that side, `height` m over the ground. Else from three sides, from close by, from above and at night.
        private static IEnumerable<object> Sights()
        {
            // A world whose plans are of an older version gets them anew first.
            yield return For(420f, () => Villages.Known.Places.Any(v => !v.Farm), "the villages");
            yield return Settled(4f);
            Vector3 last = new Vector3(float.MaxValue, 0f, 0f);
            foreach (string s in words.Where(w => w.StartsWith("-td-look=", StringComparison.Ordinal)).SelectMany(w => w.Substring(9).Split(';')).Where(s => s.Length > 0))
            {
                string[] q = s.Split(',');
                float[] n = q.Skip(1).Select(t => float.Parse(t, CultureInfo.InvariantCulture)).ToArray();
                float r = n[2];
                part = "sight " + q[0];
                Vector3 to = new Vector3(n[0], 0f, n[1]);
                if ((to - last).magnitude > 700f)
                {
                    Teleport.Request(n[0], n[1], Teleport.Kind.Ground);
                    yield return For(300f, () => !Teleport.Pending, "the teleport");
                    if (timedOut) Log.Warn("[AUTO] PROBLEM: " + q[0] + ": " + Teleport.Status);
                    yield return For(60f, Ready, "the player");
                    yield return Settled(4f);
                    yield return For(60f, () => TdFlight.Trees != null && TdFlight.Trees.Near(n[0], n[1]), "the plants near");
                    last = to;
                }
                FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
                to = On(to, 0f);
                if (q[0].StartsWith("tube", StringComparison.Ordinal))
                {
                    foreach (object o in Tube(q[0], to)) yield return o;
                    continue;
                }
                if (q[0].StartsWith("rail", StringComparison.Ordinal))
                {
                    foreach (object o in Track(q[0], to, r)) yield return o;
                    continue;
                }
                if (n.Length > 3)
                {
                    Vector3 side = Quaternion.Euler(0f, n[3], 0f) * Vector3.forward * r, eye = On(to + side, n.Length > 4 ? n[4] : 6f);
                    foreach (object o in Screen("look-" + q[0], eye, to + Vector3.up * 5f)) yield return o;
                    continue;
                }
                for (int k = 0; k < 3; k++)
                    foreach (object o in Screen("look-" + q[0] + "-" + k, On(to + Quaternion.Euler(0f, 30f + 120f * k, 0f) * Vector3.forward * r, 0.4f * r), to + Vector3.up * 10f)) yield return o;
                foreach (object o in Screen("look-" + q[0] + "-near", On(to + Quaternion.Euler(0f, 75f, 0f) * Vector3.forward * 0.4f * r, 9f), to + Vector3.up * 8f)) yield return o;
                foreach (object o in Screen("look-" + q[0] + "-above", to + new Vector3(0f, 1.6f * r, -0.4f * r), to)) yield return o;
                FlightSceneScript.Instance.Environment.TimeOfDay = 22f;
                yield return 2f;
                foreach (object o in Screen("look-" + q[0] + "-night", On(to + Quaternion.Euler(0f, 30f, 0f) * Vector3.forward * r, 0.4f * r), to + Vector3.up * 10f)) yield return o;
                FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
                foreach (object o in FrameTime(q[0])) yield return o;
                if (cost) foreach (object o in Without(q[0])) yield return o;
                Log.Info("[AUTO] sight " + q[0] + ": ground " + N(to.y) + " m; " + Houses.Status + "; " + Roads.Status);
            }
        }

        // Fields with their ground on the disk, one of each crop as long as there is time: their sheets against the ground drawn, and pictures by the game's own camera (the plants
        // are drawn for no other).
        private static IEnumerable<object> FarmSteps()
        {
            yield return For(240f, () => Farms.Known.Count > 0 && Farms.Shown == Farms.Known);
            if (timedOut)
            {
                Log.Warn("[AUTO] NO FARMS arrived: " + Roads.Status);
                yield break;
            }
            yield return Settled(6f);
            Vector3 here = Player.GlobalPosition;
            string blocks = System.IO.Path.Combine(WorldStore.FolderOf(TdFlight.World.Id), "blocks");
            Func<Farms.Field, bool> disk = f =>
            {
                BlockTerrain.BlockOf(f.X, f.Z, out int bi, out int bj);
                return System.IO.File.Exists(System.IO.Path.Combine(blocks, "b_" + bi + "_" + bj + ".f32"));
            };
            List<Farms.Field> all = Farms.Shown.Estates.SelectMany(e => e.Fields).Where(f => f.Area > 25000f).Where(disk).ToList();
            Log.Info("[AUTO] farms: " + Fields.Status + "; " + all.Count + " larger fields with their ground on the disk: " + string.Join(", ", all.GroupBy(f => f.Crop).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count())));
            HashSet<Crop> seen = new HashSet<Crop>();
            int visit = 0;
            while (visit < 9 && Time.realtimeSinceStartup - begun < GiveUpAfter - 170f)
            {
                // The place with the most crops not seen yet around it.
                Farms.Field best = null;
                float most = 0f;
                foreach (Farms.Field f in all.Where(f => !seen.Contains(f.Crop)))
                {
                    float d = Mathf.Abs(f.X - here.x) + Mathf.Abs(f.Z - here.z), score = all.Where(o => Mathf.Abs(o.X - f.X) + Mathf.Abs(o.Z - f.Z) < 700f && !seen.Contains(o.Crop)).Select(o => o.Crop).Distinct().Count() - d / 40000f + Mathf.Min(f.Area, 200000f) / 500000f;
                    if (best != null && score <= most) continue;
                    best = f;
                    most = score;
                }
                if (best == null) break;
                visit++;
                foreach (object o in Field(best, visit, all, seen)) yield return o;
            }
            // The crops of warmer places than this world has near: the fields around the first visit bear them for the pictures.
            Crop[] others = Enum.GetValues(typeof(Crop)).Cast<Crop>().Where(c => all.All(f => f.Crop != c)).ToArray();
            if (others.Length > 0 && all.Count > 0)
            {
                Farms.Field mid = all.OrderBy(f => Mathf.Abs(f.X - 15366f) + Mathf.Abs(f.Z - 18261f)).First();
                int n = 0;
                foreach (Farms.Field f in all.OrderBy(f => (f.X - mid.X) * (f.X - mid.X) + (f.Z - mid.Z) * (f.Z - mid.Z)).Take(3 * others.Length)) f.Crop = others[n++ % others.Length];
                Farms.Known = new Farms(Farms.Known.Estates);
                Log.Info("[AUTO] trial: fields planted with " + string.Join(", ", others));
                yield return 3f;
                foreach (object o in Field(mid, visit + 1, all, seen)) yield return o;
            }
            Log.Info("[AUTO] farms: crops seen " + string.Join(", ", seen) + (all.All(f => seen.Contains(f.Crop)) ? "" : "; NOT SEEN: " + string.Join(", ", all.Select(f => f.Crop).Distinct().Where(c => !seen.Contains(c)))));
        }

        private static IEnumerable<object> Field(Farms.Field f, int visit, List<Farms.Field> all, HashSet<Crop> seen)
        {
            string tag = "f" + visit + "-";
            part = "field " + visit + ", " + f.Crop;
            Teleport.Request(f.X, f.Z, Teleport.Kind.Ground);
            yield return For(300f, () => !Teleport.Pending, "the teleport");
            yield return For(60f, Ready, "the player");
            yield return For(60f, () => Fields.All().Count > 0 && !Fields.Busy, "the fields");
            string slow = timedOut ? "; NO FIELDS STAND" : "";
            yield return Settled(3f);
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            yield return For(45f, () => TdFlight.Trees != null && TdFlight.Trees.Near(f.X, f.Z), "the plants near");
            yield return 2f;
            // The sheets against the ground on screen.
            int points = 0, under = 0, squares = 0;
            float worst = 0f, highest = 0f;
            string where = "";
            List<Fields.Shown> shown = Fields.All();
            foreach (Fields.Shown s in shown.Take(14))
            {
                FieldMesh m = Fields.Again(TdFlight.Ground, s);
                if (m == null) continue;
                squares++;
                float lift = s.Sheet != null ? s.Sheet.transform.localPosition.y : 0f;
                for (int c = 0; c < Farms.Crops; c++)
                {
                    List<float> d = m.Sheets[c].Data;
                    for (int k = 0; k < d.Count; k += FieldMesh.Width * 3)
                    {
                        if (d[k + 1] + m.Y - TdFlight.Field.Height(d[k] + s.Square.X, d[k + 2] + s.Square.Z) < -0.3f) continue;     // the foot of the sides, meant to be under it
                        float x = d[k] + s.Square.X, z = d[k + 2] + s.Square.Z, g = TdFlight.Ground.DrawnHeight(x, z), over = d[k + 1] + m.Y + lift - g;
                        if (float.IsNaN(g) || Mathf.Max(Mathf.Abs(d[k]), Mathf.Abs(d[k + 2])) > 0.4999f * s.Square.Size) continue;     // on the line to the next tile
                        points++;
                        highest = Mathf.Max(highest, over);
                        if (over >= 0f || over > -0.44f && over < -0.36f) continue;     // and those of its feet that were not told by the height
                        under++;
                        if (-over <= worst) continue;
                        worst = -over;
                        where = " at " + N(x) + ", " + N(z) + " (" + (Crop)c + ", level " + s.Level + ")";
                    }
                }
                m.Recycle();
                yield return null;
            }
            Log.Info("[AUTO] field " + visit + ": " + f.Crop + ", " + N(f.Area / 10000f) + " ha at " + N(f.X) + ", " + N(f.Z) + ": " + Teleport.Status + "; " + Fields.Status + ", " + shown.Sum(s => s.Triangles) + " triangles, levels " +
                     string.Join(" ", shown.GroupBy(s => s.Level).OrderBy(g => g.Key).Select(g => g.Key + ":" + g.Count())) + slow);
            Log.Info("[AUTO] sheets: " + points + " points of " + squares + " squares, " + under + " under the ground by up to " + N2(worst) + " m" + where + ", highest " + N2(highest) + " m" + (points == 0 || under > points / 100 ? "; PROBLEM" : ""));

            // Each crop not seen yet, near by: from a man's height, from a roof's, and low over it.
            foreach (Farms.Field g in new[] { f }.Concat(all.Where(o => Mathf.Abs(o.X - f.X) + Mathf.Abs(o.Z - f.Z) < 700f && o != f).OrderByDescending(o => o.Area)))
            {
                if (!seen.Add(g.Crop)) continue;
                string name = tag + g.Crop.ToString().ToLowerInvariant();
                Vector3 mid = new Vector3(g.X, TdFlight.Field.Height(g.X, g.Z), g.Z), along = new Vector3(g.SinH, 0f, g.CosH), side = new Vector3(g.CosH, 0f, -g.SinH);
                foreach (object o in Screen(name + "-1", On(mid - 30f * along + 12f * side, 3.4f), On(mid + 25f * along, 0.8f), 3f)) yield return o;
                foreach (object o in Screen(name + "-2", On(mid - 0.9f * g.Radius * along + 40f * side, 45f), mid)) yield return o;
            }
            foreach (KeyValuePair<TreeKind, float> k in new Dictionary<TreeKind, float> { { TreeKind.Cow, 9f }, { TreeKind.Trough, 8f }, { TreeKind.Bale, 9f } })
            {
                if (looked.Contains(k.Key) || !TdFlight.Trees.Nearest(k.Key, f.X, f.Z, out Vector3 thing)) continue;
                looked.Add(k.Key);
                foreach (object o in Screen(tag + "near-" + k.Key.ToString().ToLowerInvariant(), On(thing + new Vector3(k.Value, 0f, -0.7f * k.Value), 2.2f), thing + Vector3.up)) yield return o;
            }
            Vector3 centre = new Vector3(f.X, TdFlight.Field.Height(f.X, f.Z), f.Z);
            foreach (object o in Screen(tag + "8-300m", centre + new Vector3(-700f, 300f, -500f), centre)) yield return o;
            foreach (object o in Screen(tag + "9-1500m", centre + new Vector3(-2600f, 1500f, -1900f), centre)) yield return o;
            if (visit == 1 || visit == 3)
            {
                foreach (object o in FrameTime("among the fields")) yield return o;
                TdConfig.FarmsEnabled.Value = false;
                yield return 3f;
                yield return For(45f, () => TdFlight.Trees.Near(f.X, f.Z), "the plants near");
                foreach (object o in Screen(tag + "8-300m-without", centre + new Vector3(-700f, 300f, -500f), centre)) yield return o;
                foreach (object o in FrameTime("without the farms")) yield return o;
                TdConfig.FarmsEnabled.Value = true;
                yield return For(60f, () => Fields.All().Count > 0 && !Fields.Busy, "the fields");
                Log.Info("[AUTO] farms on again: " + Fields.Status);
            }
        }

        private static readonly HashSet<TreeKind> looked = new HashSet<TreeKind>();

        private static Vector3 On(Vector3 at, float over) => new Vector3(at.x, TdFlight.Field.Height(at.x, at.z) + over, at.z);

        // A picture by the game's camera held at a place (absolute m).
        private static IEnumerable<object> Screen(string name, Vector3 from, Vector3 to, float wait = 1.2f)
        {
            UnityEngine.Events.UnityAction hold = () =>
            {
                Camera main = Camera.main;
                if (main == null || TdFlight.Root == null) return;
                Vector3 a = TdFlight.Root.transform.TransformPoint(from), b = TdFlight.Root.transform.TransformPoint(to);
                main.transform.SetPositionAndRotation(a, Quaternion.LookRotation(b - a));
            };
            Pose rest = Resting();
            Application.onBeforeRender += hold;
            TdFlight.Eye = from;
            yield return wait;
            if (TdFlight.World.UsesFineGround) yield return Settled(1f);
            yield return For(20f, () => !Fields.Busy && TdFlight.Trees.Near(from.x, from.z), "what is seen from there");
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, name + ".png"));
            yield return 0.4f;
            Application.onBeforeRender -= hold;
            TdFlight.Eye = null;
            Rest(rest);
        }

        // The streets after dark, by the game's camera, with several strengths of the lamps' light on the ground.
        private static IEnumerable<object> Lamplight(string tag, Func<Vector3, Vector3> whole)
        {
            float was = TdConfig.LightsBright.Value;
            foreach (float bright in new[] { 1f, 1.6f })
            {
                TdConfig.LightsBright.Value = bright;
                yield return 0.7f;
                foreach (object o in Screen(tag + "9-lamps-" + N(bright), On(whole(new Vector3(0f, 0f, -45f)), 3.2f), On(whole(new Vector3(0f, 0f, 30f)), 1.5f), 0.7f)) yield return o;
                foreach (object o in Screen(tag + "9-lamps-above-" + N(bright), On(whole(new Vector3(-60f, 0f, -200f)), 70f), On(whole(new Vector3(0f, 0f, 60f)), 0f), 0.7f)) yield return o;
            }
            TdConfig.LightsBright.Value = was;
            foreach (object o in FrameTime("with lights")) yield return o;
            TdConfig.LightsBright.Value = 0f;
            yield return 1f;
            foreach (object o in FrameTime("with lamps that light nothing")) yield return o;
            TdConfig.LightsBright.Value = was;
            TdConfig.LightsEnabled.Value = false;
            yield return 1f;
            foreach (object o in FrameTime("without lights")) yield return o;
            TdConfig.LightsEnabled.Value = true;
            yield return 1f;
            foreach (object o in FrameTime("with lights again")) yield return o;
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            yield return 2f;
            foreach (object o in FrameTime("by day again")) yield return o;
        }

        private static IEnumerable<object> Stroll(Villages.Place v, int visit)
        {
            string tag = "v" + visit + "-" + (v.City ? "city" : v.Function) + "-";
            part = v.Name;
            float vx = (float)v.X, vz = (float)v.Z;
            Teleport.Request(vx, vz, Teleport.Kind.Ground);
            yield return For(300f, () => !Teleport.Pending, "the teleport");
            yield return For(60f, Ready, "the player");
            yield return For(60f, () => Roads.Standing().Count > 0 && !Roads.Busy, "the roads");
            string slow = timedOut ? "; NO STREETS STAND" : "";
            yield return Settled(3f);    // finer ground
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            yield return For(60f, () => !Houses.Busy && !Things.Busy, "the buildings and pieces");
            yield return 3f;
            Vector3 offset = GameWorld.Instance.FloatingOriginOffset;
            int ground = 1 << TdFlight.GroundLayer, walls = 1 << GamePieces.StructureLayer, met = 0, buried = 0, hollow = 0, noWall = 0, noRoof = 0, steep = 0, wet = 0, plain = 0;
            float worst = 0f, foot = 0f;
            string where = "";
            List<Houses.Shown> squares = Houses.All();
            List<Villages.House> doors = new List<Villages.House>(), samples = new List<Villages.House>();
            SortedDictionary<string, int> others = new SortedDictionary<string, int>(), missed = new SortedDictionary<string, int>();
            foreach (Houses.Shown s in squares)
                foreach (HouseMesh.Stood one in s.Stands)
                {
                    Villages.Place its = s.Square.Places[one.House];      // its region may have been read again since
                    if (its.Name != v.Name || Math.Abs(its.X - v.X) > 9.0) continue;
                    Villages.House h = s.Square.Houses[one.House];
                    if (!h.Building)
                    {
                        string named = h.Kind >= Villages.What.Thing ? Things.Named(h.Kind) : h.Kind.ToString();
                        SortedDictionary<string, int> into = one.Out == null ? others : missed;
                        if (one.Out != null) named += " (" + one.Out + ")";
                        into[named] = (into.TryGetValue(named, out int had) ? had : 0) + 1;
                        if (one.Out == null && s.Near && samples.All(d => d.Kind != h.Kind)) samples.Add(h);
                        continue;
                    }
                    if (one.Out != null)
                    {
                        if (one.Out == "water") wet++;
                        else steep++;
                        continue;
                    }
                    if (!s.Near)
                    {
                        plain++;
                        continue;
                    }
                    met++;
                    float top = float.MinValue, bottom = float.MaxValue;
                    for (int k = 0; k < 9; k++)
                    {
                        float a = (k % 3 - 1) * 0.5f * h.Width, b = (k / 3 - 1) * 0.5f * h.Depth, x = h.X + a * h.CosH + b * h.SinH, z = h.Z - a * h.SinH + b * h.CosH;
                        if (!Physics.Raycast(new Vector3(x, h.Floor + 300f, z) - offset, Vector3.down, out RaycastHit hit, 900f, ground, QueryTriggerInteraction.Ignore)) continue;
                        top = Mathf.Max(top, hit.point.y + offset.y);
                        bottom = Mathf.Min(bottom, hit.point.y + offset.y);
                    }
                    if (top < bottom) continue;
                    if (top > one.Floor) buried++;
                    if (bottom < one.Low - 0.5f) hollow++;
                    float off = Mathf.Max(top - one.Floor, one.Low - 0.5f - bottom);
                    if (off > worst) where = " at " + N(h.X) + ", " + N(h.Z);
                    worst = Mathf.Max(worst, off);
                    foot = Mathf.Max(foot, one.Floor - bottom);
                    if (!s.Solid) continue;     // the aircraft stands there: its walls wait
                    // From the street at the height of a window, and from above.
                    Vector3 front = new Vector3(h.SinH, 0f, h.CosH), mid = new Vector3(h.X, 0f, h.Z);
                    Vector3 eyes = mid + front * (0.5f * h.Depth + 6f) + new Vector3(0f, one.Floor + 1.6f, 0f) - offset;
                    if (!Physics.Raycast(eyes, -front, out RaycastHit wall, 14f, walls, QueryTriggerInteraction.Ignore)) noWall++;
                    if (!Physics.Raycast(mid + new Vector3(0f, one.Floor + 200f, 0f) - offset, Vector3.down, out RaycastHit roof, 400f, walls, QueryTriggerInteraction.Ignore) ||
                        roof.point.y + offset.y < one.Eaves - 0.5f) noRoof++;
                    if (doors.All(d => d.Kind != h.Kind) || doors.Count(d => d.Kind == h.Kind) < 2 && doors.All(d => Mathf.Abs(d.X - h.X) > 60f)) doors.Add(h);
                }
            Log.Info("[AUTO] village " + v.Name + " (" + v.Function + (v.City ? ", city" : v.Town ? ", town" : "") + ", " + v.People + " people) at " + N(vx) + ", " + N(vz) + ": " + Teleport.Status + "; " + Roads.Status + slow);
            Log.Info("[AUTO] buildings: " + Houses.Status + "; " + squares.Sum(s => s.Triangles) + " triangles. Of the " + v.Houses.Count(h => h.Building) + " of " + v.Name + ": " + met + " in full, " + plain + " plain, " + steep + " left out for the slope, " +
                     wet + " for water; " + buried + " with ground over the floor, " + hollow + " with a gap under the base, worst " + N2(worst) + " m" + where + ", highest base " + N2(foot) + " m; " + noWall + " without a wall to hit, " + noRoof +
                     " without a roof" + (Houses.Lagging().Length > 0 ? "; STILL PLAIN NEAR: " + Houses.Lagging() : "") + (met == 0 || buried + hollow + noWall + noRoof > 0 || met + plain + steep + wet < v.Houses.Count(h => h.Building) * 9 / 10 ? "; PROBLEM" : ""));
            List<string> bad = new List<string>();
            List<Things.Shown> models = Things.All();
            foreach (Things.Shown t in models)
            {
                Villages.House h = t.House;
                if (t.Distance > 1200f) continue;
                Vector3 mid = new Vector3(h.X, t.Floor, h.Z) - offset;
                float g = TdFlight.Field.Height(h.X, h.Z), high = float.MinValue;
                for (int k = 0; k < 25; k++)
                {
                    Vector3 at = mid + new Vector3(((k % 5 - 2) * 0.2f * h.Width) * h.CosH + ((k / 5 - 2) * 0.2f * h.Depth) * h.SinH, 300f, -((k % 5 - 2) * 0.2f * h.Width) * h.SinH + ((k / 5 - 2) * 0.2f * h.Depth) * h.CosH);
                    if (Physics.Raycast(at, Vector3.down, out RaycastHit roof, 400f, walls, QueryTriggerInteraction.Ignore)) high = Mathf.Max(high, roof.point.y - mid.y);
                }
                Renderer[] seen = t.Root.GetComponentsInChildren<Renderer>().Where(r => !(r is ParticleSystemRenderer)).ToArray();
                float low = seen.Length > 0 ? seen.Min(r => r.bounds.min.y) - mid.y : 0f, tall = seen.Length > 0 ? seen.Max(r => r.bounds.max.y) - mid.y : 0f;
                if (seen.Length == 0 || tall < 1f || !t.Solid || high < 1f || low < -6f || low > 0.7f || t.Floor - g > 9f || g > t.Floor + 0.1f)
                    bad.Add(t.Name + " at " + N(h.X) + ", " + N(h.Z) + ": " + seen.Length + " renderers, from " + N2(low) + " to " + N(tall) + " m over its floor, hit at " + N(high) + " m, floor " + N2(t.Floor - g) + " m over the ground" + (t.Solid ? "" : ", not solid"));
            }
            Log.Info("[AUTO] besides the buildings: " + string.Join(", ", others.Select(o => o.Value + " " + o.Key)) + (missed.Count > 0 ? "; left out: " + string.Join(", ", missed.Select(o => o.Value + " " + o.Key)) : "") + "; models " + Things.Status +
                     (bad.Count > 0 ? "; PROBLEM with " + bad.Count + ": " + string.Join("; ", bad.Take(8)) : ", all as they should be"));
            Log.Info("[AUTO] streets: " + N(Roads.Shown().Sum(r => r.Value.WalkLength)) + " m of pavement, " + Roads.Shown().Sum(r => r.Value.Lamps.Count / 4) + " lamps, " + Smoke.Count + " chimneys smoking; " + Roads.Net.Ways.Sum(w => w.Trees.Count) + " trees along the streets of the world");
            float middle = Physics.Raycast(new Vector3(vx, 9000f, vz) - offset, Vector3.down, out RaycastHit m, 20000f, ground, QueryTriggerInteraction.Ignore) ? m.point.y + offset.y : Player.GlobalPosition.y;
            stage = new GameObject("SP2TD test axes").transform;    // z along the street
            stage.SetParent(TdFlight.Root.transform, false);
            stage.localPosition = new Vector3(vx, middle, vz);
            stage.localRotation = Quaternion.Euler(0f, v.Houses.Length > 0 ? v.Houses[0].Heading * Mathf.Rad2Deg + 90f : 0f, 0f);
            Func<float, float, float, Vector3> spot = (along, right, up) => new Vector3(right, up, along);
            float wide = v.City ? 1000f : v.Town ? 520f : 260f;
            Shoot(tag + "1-map", spot(-1f, 0f, 1.6f * wide), Vector3.zero);
            yield return null;
            Shoot(tag + "2-above", spot(-wide, -0.5f * wide, 0.5f * wide), Vector3.zero);
            yield return null;
            Houses.Swap(true);
            Shoot(tag + "2-above-plain", spot(-wide, -0.5f * wide, 0.5f * wide), Vector3.zero);
            Houses.Swap(false);
            yield return null;
            Shoot(tag + "3-street", spot(-45f, 0f, 3f), spot(30f, 0f, 1f));
            yield return null;
            Shoot(tag + "4-street-back", spot(45f, 0f, 3f), spot(-30f, 0f, 1f));
            yield return null;
            foreach (Villages.House h in samples.OrderByDescending(h => h.Width * h.Depth).Take(9))
            {
                float size = Mathf.Max(h.Width, h.Depth, Things.High(h.Kind));
                Vector3 look = new Vector3(h.X, 0f, h.Z), at = look + Quaternion.Euler(0f, h.Heading * Mathf.Rad2Deg + 32f, 0f) * Vector3.forward * (0.95f * size + 8f);
                look.y = TdFlight.Field.Height(look.x, look.z) + 0.3f * Things.High(h.Kind);
                at.y = Mathf.Max(TdFlight.Field.Height(at.x, at.z), look.y) + 2.5f + 0.35f * size;
                string named = h.Kind >= Villages.What.Thing ? Things.Named(h.Kind) : h.Kind.ToString();
                Shoot(tag + "piece-" + new string(named.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant(), stage.InverseTransformPoint(at - offset), stage.InverseTransformPoint(look - offset));
                yield return null;
            }
            foreach (Villages.House h in doors.Take(6))
            {
                Vector3 look = new Vector3(h.X, 0f, h.Z), at = look + Quaternion.Euler(0f, h.Heading * Mathf.Rad2Deg + 28f, 0f) * Vector3.forward * (0.5f * h.Depth + 9f + 0.7f * h.Width + 2f * h.Floors);
                look.y = TdFlight.Field.Height(look.x, look.z) + 1.5f * h.Floors;
                at.y = TdFlight.Field.Height(at.x, at.z) + 2f + h.Floors;
                Shoot(tag + "door-" + doors.IndexOf(h) + "-" + h.Kind.ToString().ToLowerInvariant(), stage.InverseTransformPoint(at - offset), stage.InverseTransformPoint(look - offset));
                yield return null;
            }
            Measure(tag + "a", spot);
            yield return For(60f, () => TdFlight.Trees != null && TdFlight.Trees.Waiting == 0, "the trees");
            // By the game's camera: the only one that sees the plants.
            Func<Vector3, Vector3> whole = p => stage.localPosition + stage.localRotation * p;
            Villages.House highest = v.Houses.Where(h => h.Kind == Villages.What.Block).OrderByDescending(h => h.Floors).FirstOrDefault();
            if (highest.Floors >= HouseMesh.TowerFrom)
            {
                Log.Info("[AUTO] towers: " + v.Houses.Count(h => h.Kind == Villages.What.Block && h.Floors >= HouseMesh.TowerFrom) + ", the highest of " + highest.Floors + " storeys; " +
                         v.Houses.Count(h => h.Kind == Villages.What.Block && h.Floors < HouseMesh.TowerFrom && HouseMesh.Tiers(h).Length > 1) + " others with their last storeys set back");
                Vector3 mid = new Vector3(highest.X, 0f, highest.Z), front = new Vector3(highest.SinH, 0f, highest.CosH), right = new Vector3(highest.CosH, 0f, -highest.SinH);
                foreach (object o in Screen(tag + "tower-a", On(mid + 130f * front + 90f * right, 50f), On(mid, 1.5f * highest.Floors))) yield return o;
                foreach (object o in Screen(tag + "tower-b", On(mid + 45f * front - 25f * right, 2f), On(mid, 1.9f * highest.Floors))) yield return o;
                foreach (object o in Screen(tag + "tower-c", On(mid + 900f * front + 500f * right, 160f), On(mid, 20f))) yield return o;
            }
            foreach (object o in Screen(tag + "3-street-screen", On(whole(spot(-45f, 0f, 0f)), 3.2f), On(whole(spot(30f, 0f, 0f)), 1.5f))) yield return o;
            if (v.City || v.Town)
            {
                foreach (object o in Screen(tag + "3-low-screen", On(whole(spot(-160f, -60f, 0f)), 45f), On(whole(spot(60f, 0f, 0f)), 0f))) yield return o;
                Villages.House green = samples.FirstOrDefault(h => h.Kind == Villages.What.Park);
                if (green.Width > 0f) foreach (object o in Screen(tag + "park-screen", On(new Vector3(green.X - 0.7f * green.Width, 0f, green.Z - 0.7f * green.Depth), 9f), On(new Vector3(green.X, 0f, green.Z), 1f))) yield return o;
            }
            foreach (Vector3 from in new[] { spot(-0.9f * wide, -0.4f * wide, 0.45f * wide), spot(-1500f, 0f, 350f) })
            {
                UnityEngine.Events.UnityAction hold = () =>
                {
                    Camera main = Camera.main;
                    if (main == null || stage == null) return;
                    Vector3 a = stage.TransformPoint(from);
                    main.transform.SetPositionAndRotation(a, Quaternion.LookRotation(stage.position - a));
                };
                Pose rest = Resting();
                Application.onBeforeRender += hold;
                yield return 1.5f;
                ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, tag + (from.z < -1400f ? "6-far" : "5-above") + "-screen.png"));
                yield return 0.5f;
                Application.onBeforeRender -= hold;
                Rest(rest);
            }
            foreach (object o in FrameTime("in " + v.Name)) yield return o;
            if (visit == 1 || cost)
            {
                TdConfig.BuildingsEnabled.Value = false;
                yield return 2f;
                foreach (object o in FrameTime("in " + v.Name + " without buildings")) yield return o;
                TdConfig.BuildingsEnabled.Value = true;
                yield return For(30f, () => Houses.All().Count > 0 && !Houses.Busy, "the buildings");
                yield return 1f;
                if (cost) foreach (object o in FrameTime("in " + v.Name + " with buildings again")) yield return o;
                AircraftScript craft = Player.Aircraft;
                Log.Info("[AUTO] the buildings came around the aircraft: " + Houses.Status + "; " + (craft == null ? "NO AIRCRAFT left; PROBLEM" : "it stands, " + N2(Villages.Known.Distance(Player.GlobalPosition.x, Player.GlobalPosition.z)) + " m from walls, reach " + N(Houses.Reach()) + " m"));
            }
            {
                FlightSceneScript.Instance.Environment.TimeOfDay = 22f;
                yield return 3f;
                Shoot(tag + "7-night-street", spot(-45f, 0f, 4f), spot(30f, 0f, 3f));
                yield return null;
                Shoot(tag + "8-night-above", spot(-wide * 0.5f, -0.25f * wide, 0.25f * wide), Vector3.zero);
                yield return null;
                foreach (object o in Screen(tag + "7-night-street-screen", On(whole(spot(-45f, 0f, 0f)), 3.2f), On(whole(spot(30f, 0f, 0f)), 1.5f))) yield return o;
                foreach (object o in Screen(tag + "8-night-far-screen", whole(spot(-2.2f * wide, 0f, 0.5f * wide)), whole(Vector3.zero))) yield return o;
                if (visit == 1) foreach (object o in FrameTime("in " + v.Name + " at night")) yield return o;
                foreach (Villages.What kind in new[] { Villages.What.Park, Villages.What.Market, Villages.What.Pitch, Villages.What.Play })
                {
                    Villages.House h = v.Houses.Where(k => k.Kind == kind).OrderByDescending(k => k.Width * k.Depth).FirstOrDefault();
                    if (h.Width > 0f && visit <= 2) foreach (object o in Screen(tag + "9-night-" + kind.ToString().ToLowerInvariant(), On(new Vector3(h.X - 0.75f * h.Width, 0f, h.Z - 0.75f * h.Depth), 9f), On(new Vector3(h.X, 0f, h.Z), 1f), 0.8f)) yield return o;
                }
                if (highest.Floors >= HouseMesh.TowerFrom) foreach (object o in Screen(tag + "9-night-tower", On(new Vector3(highest.X + 230f * highest.SinH + 150f * highest.CosH, 0f, highest.Z + 230f * highest.CosH - 150f * highest.SinH), 70f), On(new Vector3(highest.X, 0f, highest.Z), 1.5f * highest.Floors), 0.8f)) yield return o;
                if (Has("-td-lamps")) foreach (object o in Lamplight(tag, whole)) yield return o;
                if (Has("-td-late"))
                {
                    Villages.House h = highest.Floors > 0 ? highest : v.Houses.OrderBy(k => (k.X - v.X) * (k.X - v.X) + (k.Z - v.Z) * (k.Z - v.Z)).First(k => k.Building);
                    float off = highest.Floors > 0 ? 230f : 110f;
                    Vector3 eye = On(new Vector3(h.X + off * h.SinH + 0.65f * off * h.CosH, 0f, h.Z + off * h.CosH - 0.65f * off * h.SinH), 0.3f * off), aim = On(new Vector3(h.X, 0f, h.Z), 1.5f * h.Floors);
                    int n = 0;
                    foreach (float hour in new[] { 19f, 22f, 23.5f, 1f, 3f, 5.7f, 12f, 19f, 23.5f })
                    {
                        FlightSceneScript.Instance.Environment.TimeOfDay = hour;
                        yield return 1.5f;
                        if (hour == 12f) continue;
                        foreach (object o in Screen(tag + "9-late-" + n++ + "-" + N(hour), eye, aim, 0.7f)) yield return o;
                        Log.Info("[AUTO] at " + N(hour) + " h, night " + StreetLights.Tonight + ": " + Houses.Lights() + ", " + N(100f * StreetLights.Awake) + " % awake");
                    }
                }
                FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
                yield return 1f;
            }
            if (cost && (visit == 1 || visit == 5))    // what it goes to
            {
                TdConfig.RoadsEnabled.Value = false;
                yield return 3f;
                foreach (object o in FrameTime("in " + v.Name + " without roads")) yield return o;
                TdConfig.PiecesEnabled.Value = false;
                yield return 1f;
                foreach (object o in FrameTime("in " + v.Name + " without roads and models")) yield return o;
                TdConfig.PiecesEnabled.Value = true;
                TdConfig.RoadsEnabled.Value = true;
                yield return For(60f, () => Roads.Standing().Count > 0 && !Roads.Busy, "the roads");
                bool trees = TdConfig.TreesEnabled.Value;
                TdConfig.TreesEnabled.Value = false;
                yield return 3f;
                foreach (object o in FrameTime("in " + v.Name + " without trees")) yield return o;
                TdConfig.TreesEnabled.Value = trees;
            }
            UnityEngine.Object.Destroy(stage.gameObject);
            stage = null;
        }

        private static void Rays(List<KeyValuePair<RoadNet.Chunk, RoadMesh>> standing)
        {
            Vector3 offset = GameWorld.Instance.FloatingOriginOffset;
            int rays = 0, ground = 0, nothing = 0, inside = 0;
            float off = 0f, buried = 0f;
            string where = "";
            foreach (KeyValuePair<RoadNet.Chunk, RoadMesh> s in standing)
            {
                RoadNet.Way w = Roads.Net.Ways[s.Key.Way];
                if (w.Tube) continue;      // under the ground
                for (float at = s.Key.From + 3f; at < s.Key.To - 3f; at += 7f)
                    for (int side = -1; side <= 1; side++)
                    {
                        w.At(at, out double x, out double z, out float y, out float dx, out float dz);
                        float o = side * (w.Half - 0.2f), px = (float)x + o * dz, pz = (float)z - o * dx, want = s.Value.HeightAt(px - s.Key.X, pz - s.Key.Z) + s.Key.Y;
                        if (float.IsNaN(want)) continue;
                        rays++;
                        if (!Physics.Raycast(new Vector3(px, want + 30f, pz) - offset, Vector3.down, out RaycastHit hit, 40f, Mask, QueryTriggerInteraction.Ignore)) nothing++;
                        else if (hit.collider.gameObject.layer == TdFlight.GroundLayer)
                        {
                            ground++;
                            float b = hit.point.y + offset.y - want;
                            if (b > buried)
                            {
                                buried = b;
                                where = " at " + N(px) + ", " + N(pz);
                            }
                        }
                        else if (hit.collider.gameObject.layer == GamePieces.RoadLayer) off = Mathf.Max(off, Mathf.Abs(hit.point.y + offset.y - want));
                        else inside++;
                    }
            }
            Log.Info("[AUTO] road rays: " + rays + ", " + ground + " met the ground first (by up to " + N2(buried) + " m" + where + "), " + nothing + " nothing, " + inside + " something else; off the mesh by up to " +
                     N2(off) + " m" + (ground + nothing > rays / 200 ? "; PROBLEM" : ""));
        }

        private static IEnumerable<object> Drive(RoadNet.Chunk c, int visit)
        {
            RoadNet net = Roads.Net;
            RoadNet.Way way = net.Ways[c.Way];
            string tag = "r" + visit + (way.Main ? "-main-" : "-country-");
            Teleport.Request(c.X, c.Z, Teleport.Kind.Ground);
            yield return For(300f, () => !Teleport.Pending, "the teleport");
            yield return For(60f, Ready, "the player");
            yield return For(60f, () => Roads.Standing().Any(s => s.Key.Way == c.Way && s.Key.Index == c.Index) && !Roads.Busy);
            string slow = timedOut ? "; THE STRETCH IS NOT THERE" : "";
            yield return Settled(3f);    // finer ground
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            yield return 3f;
            List<KeyValuePair<RoadNet.Chunk, RoadMesh>> standing = Roads.Standing();
            Log.Info("[AUTO] road " + c.Way + "/" + c.Index + (way.Main ? " (main)" : " (country)") + " at " + N(c.X) + ", " + N(c.Z) + ": " + Teleport.Status + "; " + Roads.Status + ", " + standing.Count +
                     " with wheels" + slow);
            if (standing.Count == 0) yield break;

            Rays(standing);

            RoadMesh mesh = standing.Where(s => s.Key.Way == c.Way && s.Key.Index == c.Index).Select(s => s.Value).FirstOrDefault();
            float mid = 0.5f * (c.From + c.To);
            way.At(mid, out double mx, out double mz, out float my, out float ax, out float az);
            float top = mesh != null ? mesh.HeightAt((float)mx - c.X, (float)mz - c.Z) + c.Y : my, heading = Mathf.Atan2(ax, az) * Mathf.Rad2Deg;
            if (float.IsNaN(top)) top = my;
            stage = new GameObject("SP2TD test axes").transform;   // z along the road
            stage.SetParent(TdFlight.Root.transform, false);
            stage.localPosition = new Vector3((float)mx, top, (float)mz);
            stage.localRotation = Quaternion.Euler(0f, heading, 0f);
            Func<float, float, float, Vector3> spot = (along, right, up) =>
            {
                way.At(mid + along, out double x, out double z, out float y, out float dx, out float dz);
                float h = mesh != null ? mesh.HeightAt((float)x - c.X, (float)z - c.Z) + c.Y : y;
                return stage.InverseTransformPoint(TdFlight.Root.transform.TransformPoint(new Vector3((float)x + right * dz, (float.IsNaN(h) ? y : h) + up, (float)z - right * dx)));
            };
            Shoot(tag + "1-driver", spot(-60f, 1f, 2f), spot(0f, 0f, 0.5f));
            yield return null;
            Shoot(tag + "2-above", spot(-120f, -60f, 70f), spot(30f, 0f, 0f));
            yield return null;
            Shoot(tag + "3-side", spot(0f, 25f, 6f), spot(0f, 0f, 0f));
            yield return null;
            Shoot(tag + "4-high", spot(-200f, -500f, 450f), spot(100f, 0f, 0f));
            yield return null;
            Shoot(tag + "5-from-2km", spot(0f, -1800f, 900f), Vector3.zero);
            yield return null;
            Shoot(tag + "6-from-4km", spot(0f, 3500f, 2000f), Vector3.zero);
            yield return null;
            KeyValuePair<RoadNet.Chunk, RoadMesh> bridge = standing.OrderByDescending(s => s.Value.DeckLength).First();
            if (bridge.Value.DeckLength > 0f)
            {
                Vector3 b = new Vector3(bridge.Key.X, bridge.Key.Y, bridge.Key.Z);
                Vector3 l = stage.InverseTransformPoint(TdFlight.Root.transform.TransformPoint(b));
                Shoot(tag + "7-deck", l + new Vector3(-180f, 90f, -120f), l);
                yield return null;
            }
            foreach (KeyValuePair<RoadNet.Joint, string> j in new[] { new KeyValuePair<RoadNet.Joint, string>(way.Start, "start"), new KeyValuePair<RoadNet.Joint, string>(way.End, "end") }
                         .Concat(way.Mouths.Select(q => new KeyValuePair<RoadNet.Joint, string>(q.Joint, "mouth"))).Where(q => q.Key != null).OrderBy(q => Math.Abs(q.Key.X - mx) + Math.Abs(q.Key.Z - mz)).Take(1))
            {
                if (Math.Abs(j.Key.X - mx) + Math.Abs(j.Key.Z - mz) > 900.0) break;
                float h = standing.Select(s => s.Value.HeightAt((float)j.Key.X - s.Key.X, (float)j.Key.Z - s.Key.Z) + s.Key.Y).Where(q => !float.IsNaN(q)).DefaultIfEmpty(top).Max();
                Vector3 l = stage.InverseTransformPoint(TdFlight.Root.transform.TransformPoint(new Vector3((float)j.Key.X, h, (float)j.Key.Z)));
                Shoot(tag + "9-meeting-" + j.Value, l + new Vector3(-28f, 22f, -30f), l);
                yield return null;
                Shoot(tag + "9-meeting-low", l + new Vector3(-9f, 2.2f, -22f), l);
                yield return null;
            }
            if (way.Start == null && c.From <= 0f)
            {
                Shoot(tag + "9-start", spot(80f - mid, 25f, 30f), spot(-mid, 0f, 0f));
                yield return null;
                Shoot(tag + "9-start-low", spot(30f - mid, 1f, 3f), spot(-mid, 0f, 0.5f));
                yield return null;
            }
            Measure(tag + "a-as-set", spot);
            yield return null;
            if (coarse)
            {
                Presets.Apply(0);
                yield return 5f;
                yield return For(60f, () => !Roads.Busy, "the roads");
                yield return Settled(3f);
                Measure(tag + "b-low", spot);
                yield return null;
                TdConfig.SplitDistancesKm.Value = "2,5,12";
                yield return 5f;
                yield return For(60f, () => !Roads.Busy, "the roads");
                yield return Settled(3f);
                Measure(tag + "c-2km", spot);
                yield return null;
                Presets.Apply(Presets.Medium);
                yield return 5f;
                yield return For(60f, () => !Roads.Busy, "the roads");
                yield return 12f;
            }
            Vector3 way3 = new Vector3(ax, 0f, az);
            Teleport.PutDown(new Vector3((float)mx, top, (float)mz), heading);
            yield return 2f;
            yield return For(30f, Ready, "the player");
            yield return 8f;
            Vector3 p = Player.GlobalPosition;
            Log.Info("[AUTO] set down on the road: " + N2(p.y - top) + " m over it, " + N2(Player.Velocity.magnitude) + " m/s, " + N(new Vector2(p.x - (float)mx, p.z - (float)mz).magnitude) + " m from its place");
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, tag + "8-screen.png"));
            yield return 1f;
            foreach (object o in FrameTime("on the road")) yield return o;
            TdConfig.RoadsEnabled.Value = false;
            yield return 3f;
            TdFlight.Sharpen();
            foreach (object o in FrameTime("without roads")) yield return o;
            TdConfig.RoadsEnabled.Value = true;
            TdFlight.Sharpen();
            yield return 6f;
            Log.Info("[AUTO] roads on again: " + Roads.Status);
            Teleport.PutDown(new Vector3((float)mx, top, (float)mz), heading);
            yield return 2f;
            yield return For(30f, Ready, "the player");
            yield return 6f;
            AircraftScript craft = Player.Aircraft;
            if (craft == null) Log.Warn("[AUTO] no aircraft: no rolling test");
            else
            {
                Vector3 from = Player.GlobalPosition;
                craft.SetVelocity(way3 * 15f);
                float low = float.MaxValue, high = float.MinValue, begin = Time.unscaledTime;
                int on = 0, all = 0;
                yield return For(6f, () =>
                {
                    if (Time.unscaledTime - begin < 0.5f) return false;
                    Vector3 q = Player.GlobalPosition;
                    all++;
                    if (!Roads.On(q.x, q.z, 0f)) return false;
                    foreach (KeyValuePair<RoadNet.Chunk, RoadMesh> s in standing)
                    {
                        float h = s.Value.HeightAt(q.x - s.Key.X, q.z - s.Key.Z) + s.Key.Y;
                        if (float.IsNaN(h) || Mathf.Abs(q.y - h) > 20f) continue;
                        on++;
                        low = Mathf.Min(low, q.y - h);
                        high = Mathf.Max(high, q.y - h);
                        break;
                    }
                    return false;
                });
                Log.Info("[AUTO] pushed at 15 m/s along the road: rolled " + N((Player.GlobalPosition - from).magnitude) + " m in 6 s, " + on + " of " + all + " frames on the road, " + N2(low) + ".." + N2(high) + " m over it");
            }
            UnityEngine.Object.Destroy(stage.gameObject);
            stage = null;
        }

        // The nearest airport whose ground is on the disk: its pavement as the wheels meet it, its buildings, its lights, and the ways to get there.
        private static IEnumerable<object> Airfield()
        {
            yield return For(240f, () => Airfields.All.Length > 0);
            if (timedOut)
            {
                Log.Warn("[AUTO] NO AIRFIELD arrived");
                yield break;
            }
            yield return 10f;   // the server's list after the remembered one
            Vector3 here = Player.GlobalPosition;
            List<Airfields.Field> near = Airfields.All.Where(a => StartLocations.OnDisk(TdFlight.World, a)).OrderBy(a => a.Distance(here.x, here.z)).ToList();
            Log.Info("[AUTO] airports: " + Airfields.All.Length + " known, " + near.Count + " with their ground on the disk: " + string.Join(", ", near.Select(a => a.Name + " (" + a.Kind + ")")));
            IReadOnlyList<Assets.Scripts.Flight.StartLocations.StartLocationData> places = FlightSceneScript.Instance.StartLocationManager.Locations;
            Log.Info("[AUTO] start locations: " + string.Join("; ", places.Select(l => l.DisplayName + " <" + l.AreaName + ">")));
            int visited = 0;
            foreach (Airfields.Field f in near.GroupBy(a => a.Kind).Select(g => g.First()).Take(3).ToList())
                foreach (object o in Visit(f, ++visited)) yield return o;

            // The game's own list of locations, to a runway that is not on screen.
            Airfields.Field back = near.FirstOrDefault();
            Assets.Scripts.Flight.StartLocations.StartLocationData to = back != null ? places.FirstOrDefault(l => l.Id.StartsWith("td-airport-" + back.Id, StringComparison.Ordinal)) ?? StartLocations.RunwaysOf(back).FirstOrDefault() : null;   // a hybrid world lists none
            if (to == null)
            {
                Log.Warn("[AUTO] NO runway to start from");
                yield break;
            }
            Teleport.Request(back, true, Teleport.Kind.Approach);
            yield return For(60f, () => !Teleport.Pending, "the teleport");
            yield return 1f;
            Log.Info("[AUTO] approach to " + back.Name + ": " + Teleport.Status + "; at " + N(Player.GlobalPosition.y - back.HeightAt(back.X, back.Z)) + " m over the runway, " +
                     N(back.Distance(Player.GlobalPosition.x, Player.GlobalPosition.z)) + " m away, " + N(Player.Velocity.magnitude) + " m/s");
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, "98-approach.png"));
            yield return 2f;
            Teleport.Request(new TdMap(TdFlight.World).StartPoint.x, new TdMap(TdFlight.World).StartPoint.z, Teleport.Kind.Ground);
            yield return For(60f, () => !Teleport.Pending, "the teleport");
            yield return For(60f, Ready, "the player");
            yield return Settled(3f);
            Assets.Scripts.Flight.PositionUtility.TeleportPlayer(new Assets.Scripts.Flight.StartLocations.StartLocation(to));
            yield return 1f;
            yield return For(60f, Ready, "the player");
            yield return 5f;
            Vector3 p = Player.GlobalPosition;
            Log.Info("[AUTO] by the game's own start " + (places.Contains(to) ? "(listed) " : "(not listed, hybrid world) ") + "to " + to.DisplayName + ": " + N2(p.y - back.HeightAt(p.x, p.z)) + " m over its plane, " + N(back.Distance(p.x, p.z)) + " m off its middle line, pavement " +
                     (Airports.RootOf(back) != null && Airports.RootOf(back).transform.Find("Pavement") != null ? "there" : "MISSING"));
        }

        private static IEnumerable<object> Visit(Airfields.Field f, int visit)
        {
            string tag = "9" + visit + "-" + f.Kind + "-";
            float half = 0.5f * f.Length;
            bool along = (f.Free & 1) != 0;
            Teleport.Request(f, along, Teleport.Kind.Runway);
            yield return For(300f, () => !Teleport.Pending, "the teleport");
            string slow = timedOut ? "NOT READY, " : "";
            yield return For(60f, Ready, "the player");
            yield return For(90f, () => Airports.IsBuilt(f));
            Log.Info("[AUTO] airport " + f.Name + " (" + f.Kind + ", " + N(f.Length) + " x " + N(f.Width) + " m, heading " + N(f.Heading) + ", grade " + (f.Grade * 100f).ToString("0.0", CultureInfo.InvariantCulture) +
                     " %): " + slow + Teleport.Status + (timedOut ? "NOT BUILT; " : "built; ") + Airports.Status);
            if (Airports.RootOf(f) == null) yield break;
            yield return 5f;
            FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
            yield return 3f;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, tag + "0-screen.png"));
            yield return 1f;
            Vector3 p = Player.GlobalPosition;
            Log.Info("[AUTO] set down: " + N2(p.y - f.HeightAt(p.x, p.z) - PavementMesh.Top) + " m over the pavement, " + N(f.Distance(p.x, p.z)) + " m off its middle line, speed " + N2(Player.Velocity.magnitude) + " m/s");
            yield return For(60f, () => TdFlight.Trees != null && TdFlight.Trees.Waiting == 0, "the trees");
            if (TdFlight.Trees != null) Log.Info("[AUTO] trees: " + TdFlight.Trees.Check(f));
            stage = new GameObject("SP2TD test axes").transform;   // x along the runway, z away from the apron's other side
            stage.SetParent(TdFlight.Root.transform, false);
            stage.localPosition = new Vector3(f.X, f.Height, f.Z);
            stage.localRotation = Quaternion.Euler(0f, f.Heading - 90f, 0f);
            AirportPlan plan = AirportPlan.Of(f.Kind, f.Length, f.Width, f.Side, f.Free, f.Heading, 0);

            // The runway, its ways and the apron as the wheels meet them.
            Vector3 offset = GameWorld.Instance.FloatingOriginOffset;
            foreach (AirportPlan.Slab s in plan.Slabs)
            {
                int rays = 0, ground = 0, other = 0;
                float worst = 0f;
                for (float z = s.Area.Z0 + 1f; z < s.Area.Z1; z += 10f)
                    for (int k = 0; k <= 4; k++)
                    {
                        float x = Mathf.Lerp(s.Area.X0 + 0.5f, s.Area.X1 - 0.5f, k / 4f);
                        Vector2 at = f.At(z, x);
                        float want = f.HeightAt(at.x, at.y) + PavementMesh.Top;
                        rays++;
                        // over the pavement by a little: buildings stand on the apron
                        if (!Physics.Raycast(new Vector3(at.x, want + 1f, at.y) - offset, Vector3.down, out RaycastHit hit, 3f, Mask, QueryTriggerInteraction.Ignore) || hit.collider.gameObject.layer == TdFlight.GroundLayer) ground++;
                        else if (hit.collider.gameObject.layer != GamePieces.RoadLayer) other++;
                        else worst = Mathf.Max(worst, Mathf.Abs(hit.point.y + offset.y - want));
                    }
                Log.Info("[AUTO] slab " + s.Surface + " " + N(s.Area.X1 - s.Area.X0) + " x " + N(s.Area.Z1 - s.Area.Z0) + " m: " + rays + " rays, " + ground + " met the ground or nothing, " + other +
                         " a building, off its plane by up to " + worst.ToString("0.000", CultureInfo.InvariantCulture) + " m" + (ground > 0 || worst > 0.02f ? "; PROBLEM" : ""));
            }
            Transform root = Airports.RootOf(f).transform;
            foreach (Transform child in root)
            {
                Renderer[] parts = child.GetComponentsInChildren<Renderer>(true);
                Log.Info("[AUTO] stands: " + child.name + " at (" + N(child.localPosition.x) + ", " + N(child.localPosition.y) + ", " + N(child.localPosition.z) + "), " + parts.Length + " part(s), " +
                         child.GetComponentsInChildren<Collider>(true).Count(c => !c.isTrigger) + " collider(s)");
            }

            // The stage's own axes: x along the runway, z to its left.
            float side = -f.Side;
            Func<float, float, float, Vector3> spot = (u, o, y) => new Vector3(u, y + f.Grade * u, side * o);
            bool small = f.Kind == "dirt" || f.Kind == "mountain";
            float deep = f.Kind == "regional" ? 175f : f.Kind == "local" ? 105f : 65f, broad = f.Kind == "regional" ? 150f : f.Kind == "local" ? 80f : 40f;
            Shoot(tag + "1-above", spot(-0.2f * half, -half * 0.9f, half * 0.9f), Vector3.zero);
            yield return null;
            Shoot(tag + "2-along", spot(-half - 250f, 0f, 45f), spot(-half + 100f, 0f, 0f));
            yield return null;
            Shoot(tag + "3-runway-low", spot(-half + 15f, 0f, 2f), spot(0f, 0f, 0f));
            yield return null;
            Shoot(tag + "4-apron", spot(-broad, 0f, broad * 0.45f), spot(0f, deep * 0.8f, 0f));
            yield return null;
            Shoot(tag + "5-apron-other", spot(broad, 0f, broad * 0.45f), spot(0f, deep * 0.8f, 0f));
            yield return null;
            Shoot(tag + "6-apron-low", spot(0f, f.Kind == "regional" ? 60f : 15f, 2.5f), spot(small ? -10f : -30f, deep, 5f));
            yield return null;
            Shoot(tag + "7-apron-low-other", spot(0f, f.Kind == "regional" ? 60f : 15f, 2.5f), spot(small ? 10f : 60f, deep, 5f));
            yield return null;
            Shoot(tag + "8-from-3km", spot(-half - 3000f, 0f, 200f), Vector3.zero);
            yield return null;
            Shoot(tag + "8-from-5km", spot(-half - 5000f, 1500f, 700f), Vector3.zero);
            yield return null;
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, tag + "9-screen.png"));
            yield return 1f;
            // The way in, by the game's own camera (ours does not draw the trees): on a slope of 6 % to the runway's near end, and from high above.
            float end = (f.Free & 2) != 0 ? -1f : 1f;
            foreach (float far in new[] { 1500f, 800f, 300f, -1f })
            {
                Vector3 from = far > 0f ? spot(end * (half + far), 0f, 12f + 0.06f * far) : spot(end * (half + 500f), 500f, 450f), to = far > 0f ? spot(end * half * 0.8f, 0f, 0f) : Vector3.zero;
                UnityEngine.Events.UnityAction hold = () =>
                {
                    Camera main = Camera.main;
                    if (main == null || stage == null) return;
                    Vector3 a = stage.TransformPoint(from);
                    main.transform.SetPositionAndRotation(a, Quaternion.LookRotation(stage.TransformPoint(to) - a));
                };
                Pose rest = Resting();
                Application.onBeforeRender += hold;
                yield return 1.5f;
                ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(folder, tag + (far > 0f ? "in-" + N(far) : "high") + "-screen.png"));
                yield return 0.5f;
                Application.onBeforeRender -= hold;
                Rest(rest);
            }
            foreach (object o in FrameTime("at " + f.Name)) yield return o;

            AircraftScript craft = Player.Aircraft;
            if (craft == null) Log.Warn("[AUTO] no aircraft: no rolling test");
            else
            {
                Vector3 way = new Vector3(f.Along.x, f.Grade, f.Along.y) * (along ? 1f : -1f);
                foreach (object o in Roll(f, craft, way * 20f, "along the runway")) yield return o;
                // Off the runway's edge onto the grass, over the ramp.
                Teleport.PutDown(On(f, 0.25f * f.Length, 0f), f.Heading - 90f * f.Side);
                yield return 2f;
                yield return For(30f, Ready, "the player");
                yield return 6f;
                craft = Player.Aircraft;
                Vector3 away = new Vector3(f.Along.y, 0f, -f.Along.x) * -f.Side;
                if (craft != null)
                    foreach (object o in Roll(f, craft, away * 8f, "off its edge")) yield return o;
            }

            if (plan.Lamps.Count > 0)
            {
                FlightSceneScript.Instance.Environment.TimeOfDay = 22f;
                yield return 6f;
                Transform lights = root.Find("Lights");
                Log.Info("[AUTO] night: dark " + FlightSceneScript.Instance.Environment.IsDarkOutside + ", lamps " + (lights != null && lights.gameObject.activeSelf
                    ? string.Join(", ", lights.GetComponentsInChildren<ParticleSystem>(true).Select(s => s.name + " " + s.particleCount)) : "NONE"));
                Shoot(tag + "n1-night-along", spot(-half - 600f, 0f, 60f), spot(0f, 0f, 0f));
                yield return null;
                Shoot(tag + "n2-night-apron", spot(-broad, 0f, broad * 0.45f), spot(0f, deep * 0.8f, 0f));
                yield return null;
                Shoot(tag + "n3-night-far", spot(-half - 5000f, 0f, 350f), Vector3.zero);
                yield return 0.5f;
                FlightSceneScript.Instance.Environment.TimeOfDay = 10.5f;
                yield return 2f;
            }
            UnityEngine.Object.Destroy(stage.gameObject);
            stage = null;
        }

        private static Vector3 On(Airfields.Field f, float along, float right)
        {
            Vector2 at = f.At(along, right);
            return new Vector3(at.x, f.HeightAt(at.x, at.y) + PavementMesh.Top, at.y);
        }

        private static IEnumerable<object> Roll(Airfields.Field f, AircraftScript craft, Vector3 velocity, string where)
        {
            Vector3 from = Player.GlobalPosition;
            craft.SetVelocity(velocity);
            float low = float.MaxValue, high = float.MinValue, begin = Time.unscaledTime;
            yield return For(8f, () =>
            {
                if (Time.unscaledTime - begin < 0.5f) return false;
                Vector3 p = Player.GlobalPosition;
                float y = p.y - f.HeightAt(p.x, p.z);
                low = Mathf.Min(low, y);
                high = Mathf.Max(high, y);
                return false;
            });
            Log.Info("[AUTO] pushed at " + N(velocity.magnitude) + " m/s " + where + ": rolled " + N((Player.GlobalPosition - from).magnitude) + " m in 8 s, height over the plane " + N2(low) + ".." + N2(high) + " m");
        }

        // ---- pictures ------------------------------------------------------------------------------------------------------------------

        // From a point of the show towards another (its own axes: x along the runway, z away from the player).
        private static void Shoot(string name, Vector3 from, Vector3 to)
        {
            Camera main = Camera.main;
            Transform root = stage != null ? stage : PieceShow.Root;
            if (main == null || root == null) return;
            if (eye == null)
            {
                eye = new GameObject("SP2TD test camera").AddComponent<Camera>();
                eye.enabled = false;
                eye.CopyFrom(main);
                eye.enabled = false;
                UniversalAdditionalCameraData ours = eye.GetUniversalAdditionalCameraData(), theirs = main.GetUniversalAdditionalCameraData();
                ours.renderPostProcessing = theirs.renderPostProcessing;
                ours.volumeLayerMask = theirs.volumeLayerMask;
                ours.renderShadows = true;
                picture = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                copy = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            }
            eye.targetTexture = picture;
            eye.fieldOfView = 55f;
            eye.nearClipPlane = 0.3f;
            eye.farClipPlane = 30000f;
            Vector3 p = root.TransformPoint(from), t = root.TransformPoint(to);
            eye.transform.SetPositionAndRotation(p, Quaternion.LookRotation(t - p));
            Vector3 absolute = p + GameWorld.Instance.FloatingOriginOffset;
            if (TdFlight.IsActive) Airports.Lift(eye, new Vector2(absolute.x, absolute.z));
            if (TdFlight.IsActive) Roads.Lift(eye);
            if (TdFlight.IsActive) Houses.Lift(eye);
            eye.Render();
            RenderTexture before = RenderTexture.active;
            RenderTexture.active = picture;
            copy.ReadPixels(new Rect(0f, 0f, 1280f, 720f), 0, 0);
            copy.Apply();
            RenderTexture.active = before;
            if (name != null) System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, name + ".jpg"), copy.EncodeToJPG(88));
        }

        // The roads on screen against the ground drawn there now, whatever its level; and how much of them is left to see through it from afar.
        private static void Measure(string tag, Func<float, float, float, Vector3> spot)
        {
            Streamer ground = TdFlight.Ground;
            int points = 0, over = 0, gaps = 0, none = 0;
            float most = 0f, gap = 0f;
            string where = "", hole = "";
            List<KeyValuePair<RoadNet.Chunk, RoadMesh>> shown = Roads.Shown();
            foreach (KeyValuePair<RoadNet.Chunk, RoadMesh> s in shown)
            {
                RoadNet.Way w = Roads.Net.Ways[s.Key.Way];
                for (float at = s.Key.From + 2f; at < s.Key.To - 2f; at += 9f)
                    for (int side = -1; side <= 1; side++)
                    {
                        w.At(at, out double x, out double z, out float y, out float dx, out float dz);
                        float o = side * (w.Half - 0.1f), px = (float)x + o * dz, pz = (float)z - o * dx, top = s.Value.HeightAt(px - s.Key.X, pz - s.Key.Z) + s.Key.Y, g = ground.DrawnHeight(px, pz);
                        if (float.IsNaN(top)) continue;
                        points++;
                        if (float.IsNaN(g))
                        {
                            none++;
                            continue;
                        }
                        if (g > top)
                        {
                            over++;
                            if (g - top > most) where = " at " + s.Key.Way + "/" + s.Key.Index + " (" + N(px) + ", " + N(pz) + ")";
                            most = Mathf.Max(most, g - top);
                        }
                        if (top - g <= 3.2f || s.Value.BridgeAt(at)) continue;     // its sides reach 0.6 m under the ground it was made for
                        gaps++;
                        if (top - g > gap) hole = " at " + s.Key.Way + "/" + s.Key.Index + " (" + N(px) + ", " + N(pz) + ")";
                        gap = Mathf.Max(gap, top - g);
                    }
            }
            Log.Info("[AUTO] " + tag + ": " + shown.Count + " stretches on the ground drawn: " + points + " points, " + over + " under it (by up to " + N2(most) + " m" + where + "), " + gaps +
                     " with a gap below (up to " + N2(gap) + " m" + hole + "), " + none + " where only coarser ground is drawn" + (over > points / 500 || gaps > 0 || none > points / 100 ? "; PROBLEM" : ""));
            string seen = "";
            Vector3[] views = { spot(-250f, 60f, 160f), spot(0f, -900f, 500f), spot(0f, -1800f, 900f), spot(0f, 3300f, 1500f), spot(0f, -30f, 400f) };
            for (int k = 0; k < views.Length; k++)
            {
                Vector3 to = k == 4 ? views[k] + new Vector3(500f, -40f, 2000f) : Vector3.zero;     // the last one looks to the horizon
                string name = tag + "-view" + (k + 1);
                Shoot(name, views[k], to);
                Color32[] with = copy.GetPixels32();
                List<Renderer> roads = Roads.Pictures().Where(r => r.enabled).ToList();
                foreach (Renderer r in roads) r.enabled = false;
                Shoot(null, views[k], to);
                int through = Changed(with, copy.GetPixels32());
                List<Terrain> tiles = Terrain.activeTerrains.Where(t => t.drawHeightmap).ToList();
                foreach (Terrain t in tiles) t.drawHeightmap = false;
                Shoot(null, views[k], to);
                with = copy.GetPixels32();
                foreach (Renderer r in roads) r.enabled = true;
                Shoot(null, views[k], to);
                int all = Changed(with, copy.GetPixels32());
                foreach (Terrain t in tiles) t.drawHeightmap = true;
                seen += (k > 0 ? ", " : "") + through + "/" + all;
            }
            Log.Info("[AUTO] " + tag + ": pixels of road seen with the ground / without it, from 0.3, 1, 2, 3.6 km and to the horizon: " + seen);
        }

        // Where the game's camera sits on what carries it: the game does not put it back by itself after a picture taken from elsewhere.
        private static Pose Resting()
        {
            Transform t = Camera.main != null ? Camera.main.transform : null;
            return t != null ? new Pose(t.localPosition, t.localRotation) : Pose.identity;
        }

        private static void Rest(Pose p)
        {
            if (Camera.main != null) Camera.main.transform.SetLocalPositionAndRotation(p.position, p.rotation);
        }

        private static int Changed(Color32[] a, Color32[] b)
        {
            int n = 0;
            for (int k = 0; k < a.Length; k++)
                if (Math.Abs(a[k].r - b[k].r) + Math.Abs(a[k].g - b[k].g) + Math.Abs(a[k].b - b[k].b) > 12) n++;
            return n;
        }

        private static string File(string name) => new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

        private static string Path(Transform t, Transform root)
        {
            string s = t.name;
            for (t = t.parent; t != null && t != root; t = t.parent) s = t.name + "/" + s;
            return s;
        }

        private static string N(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        private static string N2(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        private static string P(Vector3 v) => "(" + N(v.x) + ", " + N(v.y) + ", " + N(v.z) + ")";
    }
}
