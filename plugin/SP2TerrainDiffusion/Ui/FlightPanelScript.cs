using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Assets.Scripts.Flight;
using Assets.Scripts.Flight.UI;
using Assets.Scripts.UI;
using Assets.Scripts.UI.Controls;
using Jundroo.Juicy.Widgets;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.UI;

namespace SP2TerrainDiffusion.Ui
{
    // The flight panel: a picture of the tiles around the camera, what the generator is making, and a slider for how far each level of detail
    // reaches. Doesn't block the game: you keep flying while it is open.
    public class FlightPanelScript : PanelDialogScript
    {
        private const float RefreshInterval = 0.5f;
        private const int PictureHeight = 300;
        private static readonly float[] Widths = { 8f, 40f, 0f };   // km the picture shows; 0 = everything

        private static int picked = 1;   // which of them, kept between openings

        private Widget content;
        private PanelBuilder builder;
        private readonly List<Action> refreshers = new List<Action>();
        private float nextRefresh;
        private bool rebuildRequested, visible = true;
        private Streamer builtFor;       // the ground the rows were made for (null: none yet)
        private int builtPreset;         // the preset its button shows as picked
        private int builtDistances;      // DetailDistances.Version the sliders show
        private readonly Dictionary<int, SliderControl> sliders = new Dictionary<int, SliderControl>();
        private readonly Dictionary<int, TMPro.TMP_Text> labels = new Dictionary<int, TMPro.TMP_Text>();

        private RawImage picture;
        private Texture2D texture;
        private Task<Color32[]> painting;   // a worker paints, the next refresh shows it
        private int paintWidth, paintHeight;
        private readonly int[] inPlace = new int[DetailDistances.Coarsest - DetailDistances.Finest + 1];
        private readonly List<TileInfo> tiles = new List<TileInfo>();

        private int frames;
        private float framesFrom;

        public override bool IsModal => false;

        public override void OnWidgetInitialized(Widget widget)
        {
            base.OnWidgetInitialized(widget);
            widget.FindWidget("sp2td-flight-close-button").Clicked += (Widget w) => Close();
            content = widget.FindWidget("sp2td-flight-content");
            BuildContent();
        }

        private void BuildContent()
        {
            foreach (Widget child in content.Widgets.ToList()) child.Destroy();
            refreshers.Clear();
            sliders.Clear();
            labels.Clear();
            picture = null;
            painting = null;
            builder = new PanelBuilder(content);
            builtFor = TdFlight.Ground;
            builtDistances = DetailDistances.Version;
            framesFrom = Time.unscaledTime;
            frames = 0;
            try
            {
                if (builtFor == null)
                {
                    builder.Note("", "This flight has no generated ground. Pick a world in the main menu: FLY > WORLDS.", 60);
                }
                else
                {
                    BuildPicture();
                    BuildPresets();
                    BuildGenerator();
                    BuildDistances();
                    BuildTrees();
                    BuildAirports();
                    BuildPieces();
                }
            }
            catch (Exception e)
            {
                Log.Error("[UI] couldn't build the flight panel: " + e);
            }
            Refresh();
        }

        // ---- the tiles ---------------------------------------------------------------------------------------------------------

        private void BuildPicture()
        {
            builder.Header("Tiles around you");
            Widget row = content.Context.CreateWidget(new XElement("Row", new XAttribute("height", PictureHeight)), content, content.Stylesheet);
            GameObject go = new GameObject("SP2TD tiles", typeof(RectTransform));
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(row.transform, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            picture = go.AddComponent<RawImage>();
            picture.raycastTarget = false;
            picture.color = texture != null ? Color.white : new Color(0.06f, 0.07f, 0.09f);
            picture.texture = texture;

            builder.Buttons(Widths.Select((km, k) => new KeyValuePair<string, Action>(km > 0f ? km.ToString("0") + " km" : "Everything", () =>
            {
                picked = k;
                rebuildRequested = true;
            })).ToList(), picked);
            builder.Text("Striped", "waits for the generator");
            builder.Text("Striped, white frame", "its data is here, being drawn");
            Coloured(builder.Text("<color=" + TilePicture.Hex(TilePicture.Asked) + ">Orange frame</color>", "asked of the generator now").Widget);
            Live("In place", () =>
            {
                int there = tiles.Count(t => t.State == TileState.Shown);
                return there + " of " + builtFor.Wanted + " tiles" + (builtFor.Building > 0 ? ", " + builtFor.Building + " being drawn" : "");
            }, "Tiles of ground wanted around you with the distances below, and how many are there.");
            Live("Still to come", () =>
            {
                List<string> parts = new List<string>();
                if (builtFor.MissingBlocks > 0) parts.Add(Count(builtFor.MissingBlocks, "block"));
                if (builtFor.MissingFine > 0) parts.Add(builtFor.MissingFine + " of fine ground");
                if (builtFor.MissingLow > 0) parts.Add(builtFor.MissingLow + " distant");
                return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
            }, "Ground around you and where you are heading that the generator has not delivered yet: blocks of 15 km, pieces of 4 km of the " +
               "fine ground, and the coarse ground in the distance.");
        }

        private static string Count(int n, string what) => n + " " + what + (n == 1 ? "" : "s");

        private void Paint()
        {
            if (picture == null) return;
            if (painting != null)
            {
                if (!painting.IsCompleted) return;
                Task<Color32[]> done = painting;
                painting = null;
                if (done.IsFaulted) Log.Warn("[UI] tile picture: " + done.Exception.GetBaseException().Message);
                else
                {
                    if (texture == null || texture.width != paintWidth || texture.height != paintHeight)
                    {
                        if (texture != null) Destroy(texture);
                        texture = new Texture2D(paintWidth, paintHeight, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
                    }
                    texture.SetPixels32(done.Result);
                    texture.Apply(false);
                    Buffers.Return(done.Result);
                    picture.texture = texture;
                    picture.color = Color.white;
                }
            }
            Rect r = picture.rectTransform.rect;
            Vector2 at;
            if (r.width < 50f || r.height < 50f || !TdFlight.CameraPosition(out at)) return;
            int width = Mathf.Clamp(Mathf.RoundToInt(r.width), 64, 800), height = Mathf.Clamp(Mathf.RoundToInt(r.height), 64, 600);
            paintWidth = width;
            paintHeight = height;
            List<TileInfo> list = new List<TileInfo>(tiles);
            List<PieceInfo> asked = new List<PieceInfo>();
            builtFor.Asked(asked);
            // Everything: the circle of ground fits the picture's height.
            float metres = Widths[picked] > 0f ? Widths[picked] * 1000f : DetailDistances.Km(DetailDistances.Coarsest) * 2100f * width / height;
            Vector2 forward = Forward();
            painting = Task.Run(() => TilePicture.Paint(list, asked, at, forward, metres, width, height));
        }

        private static Vector2 Forward()
        {
            FlightScenePlayer player = FlightSceneScript.Instance != null ? FlightSceneScript.Instance.LocalPlayer : null;
            Transform body = player != null && player.Aircraft != null ? player.Aircraft.OrientedCenterOfMassRigidBodies : null;
            if (body == null && Camera.main != null) body = Camera.main.transform;
            return body != null ? new Vector2(body.forward.x, body.forward.z) : Vector2.up;
        }

        // ---- the presets -------------------------------------------------------------------------------------------------------

        private void BuildPresets()
        {
            builder.Header("Performance");
            int current = builtPreset = Presets.Current();
            builder.Buttons(Presets.Names.Select((name, k) => new KeyValuePair<string, Action>(name, () =>
            {
                Presets.Apply(k);
                rebuildRequested = true;
            })).ToList(), current);
            Live("Preset", () => Presets.CurrentName(), "Sets every distance and density below at once. Custom = you changed one of them. " +
                 "Worlds are not generated again. The grass changes from the next flight.");
        }

        // ---- the generator -----------------------------------------------------------------------------------------------------

        private void BuildGenerator()
        {
            builder.Header("Generator");
            Live("State", () =>
            {
                if (ServerProcess.State == ServerProcess.Phase.Off) return "not running";
                bool slow = ServerProcess.IsUp && MiniJson.Bool(ServerProcess.Health, "slowMemory");
                return ServerProcess.Message + (slow ? ", SLOW: graphics memory full" : "");
            }, "The program that makes the ground; it starts when something is missing. SLOW: other programs fill the graphics card's memory, " +
               "close some of them.");
            Live("Graphics card", () => Running("gpu"), "What the neural network is making.");
            Live("Processor", () => Running("cpu"), "Rivers, rock relief and files of what the graphics card finished.");
            Live("Queue", () =>
            {
                Dictionary<string, object> a = Activity();
                if (a == null) return "-";
                int flight = (int)MiniJson.Num(a, "flight"), start = (int)MiniJson.Num(a, "start"), map = (int)MiniJson.Num(a, "map");
                if (flight + start + map == 0) return "empty";
                return "flight " + flight + ", start area " + start + ", map " + map;
            }, "What waits for the graphics card, in this order: the ground around you, the area around the start, the world map.");
            Live("River plan", () =>
            {
                List<object> p = MiniJson.Arr(Activity(), "planning");
                return p != null && p.Count == 2 ? Convert.ToInt32(p[0]) + " of " + Convert.ToInt32(p[1]) + " pieces" : "-";
            }, "The rivers are planned over a large area before its first block can be made.");
            Live("Start area", () => Pregen.ShortStatus(TdFlight.World != null ? TdFlight.World.Id : null));
            Live("Made so far", () =>
            {
                Dictionary<string, object> s = MiniJson.Obj(ServerProcess.Health, "stats");
                double n = MiniJson.Num(s, "generated"), fine = MiniJson.Num(s, "fine");
                if (n + fine < 1) return "nothing";
                double each = n < 1 ? 0 : (MiniJson.Num(s, "generateSeconds") + MiniJson.Num(s, "finishSeconds")) / n;
                return n.ToString("0") + " blocks" + (n < 1 ? "" : " (" + each.ToString("0.0", CultureInfo.InvariantCulture) + " s each)") +
                       (fine > 0 ? ", " + fine.ToString("0") + " fine" : "");
            }, "Since the generator started.");
        }

        private static Dictionary<string, object> Activity()
        {
            return ServerProcess.IsUp ? MiniJson.Obj(ServerProcess.Health, "activity") : null;
        }

        private static string Running(string half)
        {
            List<object> running = MiniJson.Arr(Activity(), "running");
            if (running == null) return "-";
            List<string> parts = new List<string>();
            foreach (object job in running)
                if (MiniJson.Str(job, "on") == half)
                    parts.Add(Name(MiniJson.Str(job, "kind"), (int)MiniJson.Num(job, "a"), (int)MiniJson.Num(job, "b")) + ", " +
                              MiniJson.Num(job, "seconds").ToString("0") + " s");
            if (parts.Count == 0) return "idle";
            return parts[0] + (parts.Count > 1 ? " (+" + (parts.Count - 1) + ")" : "");
        }

        private static string Name(string kind, int a, int b)
        {
            switch (kind)
            {
                case "block": return "block " + Away(new Vector2(b, -a) * (512f * BlockTerrain.Spacing));
                case "lowres": return "distant ground " + Away(new Vector2(b, -a) * (512f * BlockTerrain.Spacing));
                case "fine": return "fine ground " + Away(new Vector2(b * 128f - 192f, 192f - a * 128f) * BlockTerrain.Spacing);
                case "region": return "river plan";
                case "hydro": return "climate and rivers";
                case "mapcoarse": return "world map";
                case "open": return "opening the world";
                default: return kind;
            }
        }

        private static string Away(Vector2 centre)
        {
            Vector2 at;
            return TdFlight.CameraPosition(out at) ? (Vector2.Distance(at, centre) / 1000f).ToString("0") + " km away" : "";
        }

        // ---- the distances -----------------------------------------------------------------------------------------------------

        private void BuildDistances()
        {
            builder.Header("Advanced: detail distances");
            WorldDefinition world = TdFlight.World;
            int finest = Streamer.FinestOf(world);
            for (int l = finest; l <= DetailDistances.Coarsest; l++)
            {
                int level = l;
                SliderControl slider = builder.Slider(LabelOf(level), TipOf(level), DetailDistances.Min(level), DetailDistances.Max(level), 0,
                    DetailDistances.Km(level), "km", x => x.ToString(level <= 0 ? "0.##" : "0.#", CultureInfo.InvariantCulture), x => { }, x =>
                    {
                        float step = level < -2 ? 0.05f : level < 1 ? 0.1f : 1f;
                        DetailDistances.Set(level, Mathf.Round(x / step) * step, finest);
                        builtDistances = 0;   // the sliders show the rounded values, and the ones that had to follow
                    });
                sliders[level] = slider;
                TMPro.TMP_Text label = Coloured(slider.Widget);
                if (label != null) labels[level] = label;
            }
            if (world.UsesFineGround && world.Hydrology)
                builder.Toggle("Finer ground around rivers", "Ground of " + Metres(DetailDistances.Step(-3)) + " and " + Metres(DetailDistances.Step(-4)) +
                               " beside the rivers close to you.", TdConfig.RiverGround.Value, x =>
                {
                    TdConfig.RiverGround.Value = x;
                    rebuildRequested = true;
                });
            if (world.Hydrology)
                builder.Slider("Rivers and lakes", "How far from you the water of rivers and lakes is drawn. Narrow rivers also need the " +
                               Metres(DetailDistances.Step(0)) + " ground.", 2f, 40f, 0, TdConfig.WaterRadiusKm.Value, "km",
                    x => x.ToString("0.#", CultureInfo.InvariantCulture), x => { }, x => TdConfig.WaterRadiusKm.Value = Mathf.Round(x));
            Live("Frame", () =>
            {
                float seconds = Time.unscaledTime - framesFrom;
                double average, worst;
                builtFor.TakeCost(out average, out worst);
                string fps = seconds > 0.1f && frames > 0 ? (frames / seconds).ToString("0") + " FPS" : "-";
                frames = 0;
                framesFrom = Time.unscaledTime;
                return fps + ", tiles " + average.ToString("0.0", CultureInfo.InvariantCulture) + " ms (worst " +
                       worst.ToString("0", CultureInfo.InvariantCulture) + ")";
            }, "Frames a second, and how long the game's main thread worked on the tiles in each of them.");
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Default distances", () =>
                {
                    DetailDistances.Reset();
                    TdConfig.WaterRadiusKm.Value = (float)TdConfig.WaterRadiusKm.DefaultValue;
                    rebuildRequested = true;
                }),
            });
        }

        // Lets the label of a row have colours in its text.
        private static TMPro.TMP_Text Coloured(Widget row)
        {
            TextWidget label = row.FindWidget<TextWidget>("label-text");
            if (label == null || label.TextMeshPro == null) return null;
            label.TextMeshPro.richText = true;
            return label.TextMeshPro;
        }

        private void BuildTrees()
        {
            builder.Header("Advanced: trees and grass");
            builder.Toggle("Trees", "The game's own trees, where the climate lets them grow. They have no collisions yet.", TdConfig.TreesEnabled.Value,
                           x => TdConfig.TreesEnabled.Value = x);
            builder.Slider("Distance", "How far from you trees are drawn. Twice as far = four times as many.", 0.5f, 10f, 0, TdConfig.TreeDistanceKm.Value, "km",
                x => x.ToString("0.#", CultureInfo.InvariantCulture), x => { }, x => TdConfig.TreeDistanceKm.Value = Mathf.Round(x * 2f) / 2f);
            builder.Slider("Density", "Trees on a hectare (100 x 100 m) of closed wood.", 10f, 300f, 0, TdConfig.TreesPerHectare.Value, "/ha",
                x => x.ToString("0", CultureInfo.InvariantCulture), x => { }, x => TdConfig.TreesPerHectare.Value = Mathf.Round(x / 10f) * 10f);
            builder.Toggle("Grass and flowers", "Tufts of the game's terrain grass, reeds by the water and flowers near you. Changes from the next flight.",
                           TdConfig.GroundCover.Value, x => TdConfig.GroundCover.Value = x);
            builder.Slider("Grass", "Tufts on a square metre of all-grass ground.", 0.05f, 2f, 0, TdConfig.CoverPerM2.Value, "/m²",
                x => x.ToString("0.00", CultureInfo.InvariantCulture), x => { }, x => TdConfig.CoverPerM2.Value = Mathf.Round(x * 20f) / 20f);
            Live("Planted", () =>
            {
                TreeStreamer t = TdFlight.Trees;
                if (t == null) return TdConfig.TreesEnabled.Value ? "not possible here (see the log)" : "off";
                return t.Trees.ToString("#,0", CultureInfo.InvariantCulture) + " trees, " + t.Cover.ToString("#,0", CultureInfo.InvariantCulture) + " tufts" +
                       (t.Waiting > 0 ? ", planting" : "");
            });
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Show / hide the game's plant models", TreeShow.Toggle),
            });
        }

        private void BuildAirports()
        {
            builder.Header("Airports");
            builder.Toggle("Airports", "Runways, buildings and lights on the ground levelled for them. On the map (Civilization) a right click on one takes you there.",
                           TdConfig.AirportsEnabled.Value, x => TdConfig.AirportsEnabled.Value = x);
            Live("Airports", () => Civil.Airports.Status);
            builder.Toggle("Roads and railways", "Between towns, villages, works and ports, on the ground levelled for them.", TdConfig.RoadsEnabled.Value, x => TdConfig.RoadsEnabled.Value = x);
            Live("Roads", () => Civil.Roads.Status);
            builder.Toggle("Buildings", "Houses and other buildings of the villages and cities.", TdConfig.BuildingsEnabled.Value, x => TdConfig.BuildingsEnabled.Value = x);
            builder.Slider("Buildings seen from", "How far from you the houses and buildings of villages and cities stand.", 1f, 15f, 0, TdConfig.BuildingsKm.Value, "km",
                x => x.ToString("0", CultureInfo.InvariantCulture), x => { }, x => TdConfig.BuildingsKm.Value = Mathf.Round(x));
            Live("Buildings", () => Civil.Houses.Status);
            builder.Toggle("Factories, cranes, silos", "The game's own models among the houses and outside the towns: petrol stations, factories, silos, power plants, wind farms, ports.", TdConfig.PiecesEnabled.Value, x => TdConfig.PiecesEnabled.Value = x);
            builder.Slider("Large works seen from", "Power plants, wind farms, refineries, ports and dams: at most this far, and each as far as its size asks.", 2f, 40f, 0, TdConfig.SiteKm.Value, "km",
                x => x.ToString("0", CultureInfo.InvariantCulture), x => { }, x => TdConfig.SiteKm.Value = Mathf.Round(x));
            Live("Models", () => Civil.Things.Status);
            builder.Toggle("Lamp posts and wires", "Along the streets of cities and villages.", TdConfig.StreetsEnabled.Value, x => TdConfig.StreetsEnabled.Value = x);
            builder.Toggle("Lights at night", "Street lamps and lit windows after dark.", TdConfig.LightsEnabled.Value, x => TdConfig.LightsEnabled.Value = x);
            builder.Toggle("Smoke", "Over some chimneys, carried by the wind.", TdConfig.SmokeEnabled.Value, x => TdConfig.SmokeEnabled.Value = x);
            builder.Toggle("Farms", "Fields, vineyards, orchards and pastures. Their dirt roads and farmhouses are among the roads and buildings.", TdConfig.FarmsEnabled.Value, x => TdConfig.FarmsEnabled.Value = x);
            Live("Farms", () => Civil.Fields.Status);
        }

        private void BuildPieces()
        {
            builder.Header("Trial: airport pieces");
            builder.Note("", "A test runway and the game's airport buildings on a slab in front of you, to see which work away from their islands. Look towards open, " +
                             "flat ground first. Trees are hidden meanwhile.");
            Live("Pieces", () => Civil.PieceShow.Status);
            builder.Buttons(new List<KeyValuePair<string, Action>>
            {
                new KeyValuePair<string, Action>("Show / hide", Civil.PieceShow.Toggle),
                new KeyValuePair<string, Action>("Put me on the runway", Civil.PieceShow.GoToRunway),
            });
        }

        private static string Metres(float m) => m.ToString("0.#", CultureInfo.InvariantCulture) + " m";

        private string LabelOf(int level)
        {
            int k = level - DetailDistances.Finest;
            return "<color=" + TilePicture.Hex(TilePicture.Levels[k]) + ">" + Metres(DetailDistances.Step(level)) + "</color>" +
                   (inPlace[k] > 0 ? "  " + Count(inPlace[k], "tile") : "");
        }

        private static string TipOf(int level)
        {
            string within = "Ground with a point every " + Metres(DetailDistances.Step(level)) + ", up to this far from you. ";
            switch (level)
            {
                case -4:
                case -3: return within + "Only beside rivers; your height above the ground counts too.";
                case -2: return within + "Your height above the ground counts too.";
                case -1: return within + "Your height above the ground counts too. Farther = more for the generator to make. The ground under a low " +
                                "aircraft keeps its level.";
                case 0: return within + "Farther = more blocks for the generator to make (the slowest part) and more work for the game.";
                case 3: return within + "Beyond it no ground is drawn.";
                default: return within;
            }
        }

        // ---- live rows ---------------------------------------------------------------------------------------------------------

        private void Live(string label, Func<string> getText, string tooltip = null)
        {
            TextControl row = builder.Text(label, "", tooltip);
            refreshers.Add(() =>
            {
                string text = getText();
                if (row.ValueText.Text != text) row.ValueText.Text = text;
            });
        }

        private void Refresh()
        {
            nextRefresh = Time.unscaledTime + RefreshInterval;
            if (builtFor == null) return;
            try
            {
                ServerProcess.WatchUntil = Time.unscaledTime + 3f;
                tiles.Clear();
                builtFor.Tiles(tiles);
                Array.Clear(inPlace, 0, inPlace.Length);
                foreach (TileInfo t in tiles)
                    if (t.State == TileState.Shown || t.State == TileState.Leaving) inPlace[t.Level - DetailDistances.Finest]++;
                Paint();
                if (Presets.Current() != builtPreset) rebuildRequested = true;
                foreach (KeyValuePair<int, TMPro.TMP_Text> kv in labels)
                {
                    string text = LabelOf(kv.Key);
                    if (kv.Value != null && kv.Value.text != text) kv.Value.text = text;
                }
            }
            catch (Exception e)
            {
                Log.Warn("[UI] flight panel: " + e.Message);
            }
            foreach (Action refresh in refreshers)
            {
                try
                {
                    refresh();
                }
                catch (Exception e)
                {
                    Log.Warn("[UI] flight panel refresh failed: " + e.Message);
                }
            }
        }

        protected void Update()
        {
            frames++;
            UpdateVisibility();
            // Never rebuild inside a click (it would destroy the control being clicked): clicks only ask, and it happens here.
            if (rebuildRequested || builtFor != TdFlight.Ground)
            {
                rebuildRequested = false;
                BuildContent();
                return;
            }
            if (builtDistances != DetailDistances.Version)
            {
                builtDistances = DetailDistances.Version;
                foreach (KeyValuePair<int, SliderControl> kv in sliders) kv.Value.SetValue(DetailDistances.Km(kv.Key));
            }
            if (visible && Time.unscaledTime >= nextRefresh) Refresh();
        }

        // Hidden together with the rest of the flight's interface (clean screenshots).
        private void UpdateVisibility()
        {
            FlightUIScript ui = FlightSceneScript.Instance != null ? FlightSceneScript.Instance.FlightUI : null;
            bool show = ui == null || ui.Visible;
            if (show == visible) return;
            visible = show;
            CanvasGroup group = Widget.gameObject.GetComponent<CanvasGroup>();
            if (group == null) group = Widget.gameObject.AddComponent<CanvasGroup>();
            group.alpha = show ? 1f : 0f;
            group.interactable = group.blocksRaycasts = show;
        }

        protected void OnDestroy()
        {
            if (texture != null) Destroy(texture);
        }
    }
}
