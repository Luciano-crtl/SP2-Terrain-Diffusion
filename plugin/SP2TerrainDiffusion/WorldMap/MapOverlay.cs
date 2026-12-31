using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Assets.Scripts.Flight;
using SP2TerrainDiffusion.Backend;
using SP2TerrainDiffusion.Flow;
using SP2TerrainDiffusion.Ground;
using SP2TerrainDiffusion.Worlds;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.UI;

namespace SP2TerrainDiffusion.WorldMap
{
    // The world map (key M in flight): satellite-style tiles of the generated world, its tectonic plates, or the model input (the
    // elevation channel the coarse diffusion model is conditioned on, one colour per coarse cell), from the generator server
    // (/map/tile). The zoom picks the level of detail: at level L one map pixel is 2^L native pixels (30 m x horizontal scale at L 0).
    // The server only makes what the view needs, at its lowest priority, and puts it in the world's normal cache, so the flight is not
    // affected. While a tile is not final the coarser tile under it stays drawn and the tile is asked for again when the world's map
    // version moves. Nothing here runs while the map is closed except collecting answers already on their way.
    internal static class MapOverlay
    {
        private const int Tile = 256;
        private const int MaxLevel = 12;
        private static readonly string[] Layers = { "terrain", "plates", "input", "geology", "water", "basins", "biomes", "civ" };
        private static readonly string[] LayerNames = { "Satellite", "Plates", "Model input", "Geology", "Water", "Basins", "Biomes", "Civilization" };
        private const int InputLayer = 2;
        private const int GeologyLayer = 3;
        private const int WaterLayer = 4;
        private const int BasinLayer = 5;
        private const int BiomeLayer = 6;
        private const int CivilLayer = 7;

        // The "civ" layer: the colours of civ/draw.py on the server.
        private static readonly string[] CivilNames =
        {
            "City (square), its colour = its trade", "Farming", "Logging", "Fishing", "Mining", "Quarrying", "Trade", "Roadside stop, or a city not planned yet",
            "Motorway", "Road between cities", "Country road", "Dirt road or track", "Fields: wheat, hay, maize, vines and so on, each its colour", "Pasture", "Airport (short = dirt strip); below a place: asks for one",
            "Diamond: power (dot = nuclear, coal or a dam)", "Power line", "Refinery, oil field", "Port", "Mine", "Petrol station", "Mast, lookout, lighthouse",
            "Railway (black and white)", "Freight yard",
        };
        private static readonly Color32[] CivilColours =
        {
            new Color32(20, 20, 24, 255), new Color32(240, 208, 72, 255), new Color32(60, 160, 72, 255), new Color32(64, 170, 226, 255),
            new Color32(214, 92, 60, 255), new Color32(178, 170, 160, 255), new Color32(196, 104, 208, 255), new Color32(250, 250, 250, 255),
            new Color32(255, 120, 50, 255), new Color32(255, 170, 60, 255), new Color32(246, 236, 208, 255), new Color32(232, 214, 176, 255), new Color32(226, 196, 96, 255), new Color32(150, 176, 112, 255), new Color32(24, 26, 34, 255),
            new Color32(255, 222, 40, 255), new Color32(250, 236, 130, 255), new Color32(236, 110, 60, 255), new Color32(60, 150, 240, 255), new Color32(170, 110, 60, 255), new Color32(90, 226, 130, 255), new Color32(226, 228, 236, 255),
            new Color32(24, 26, 34, 255), new Color32(150, 154, 170, 255),
        };

        // The "biomes" layer: the names and colours of biomes.NAMES / COLOURS on the server.
        private static readonly string[] BiomeNames =
        {
            "Ice and snow", "Tundra", "Boreal forest", "Temperate forest", "Tropical forest", "Open woodland", "Savanna", "Grassland",
            "Semi-desert", "Desert",
        };
        private static readonly Color32[] BiomeColours =
        {
            new Color32(236, 241, 246, 255), new Color32(158, 166, 140, 255), new Color32(62, 104, 88, 255), new Color32(84, 142, 70, 255),
            new Color32(24, 98, 44, 255), new Color32(146, 168, 84, 255), new Color32(196, 184, 80, 255), new Color32(206, 206, 130, 255),
            new Color32(214, 184, 136, 255), new Color32(236, 212, 160, 255),
        };

        // The "water" layer: rivers and lakes (the same colours as maptiles.RIVER_RGB / LAKE_RGB on the server) over the runoff
        // (maptiles.RUNOFF_STOPS: mm a year).
        private static readonly string[] WaterNames =
        {
            "Rivers", "Seasonal rivers (dry part of the year)", "Karst rivers (partly underground)", "Lakes", "Salt lakes (no outflow)",
            "Frozen lakes", "Not computed yet",
        };
        private static readonly Color32[] WaterColours =
        {
            new Color32(38, 92, 200, 255), new Color32(125, 168, 222, 255), new Color32(150, 120, 190, 255), new Color32(44, 98, 192, 255),
            new Color32(58, 150, 168, 255), new Color32(206, 224, 238, 255), new Color32(150, 150, 150, 255),
        };
        private static readonly int[] RunoffStops = { 0, 20, 100, 300, 700, 1500, 3000 };
        private static readonly Color32[] RunoffColours =
        {
            new Color32(214, 196, 150, 255), new Color32(206, 190, 128, 255), new Color32(172, 186, 112, 255), new Color32(112, 168, 104, 255),
            new Color32(74, 150, 132, 255), new Color32(64, 118, 172, 255), new Color32(52, 80, 160, 255),
        };

        // Rock classes of the "geology" layer: the same names and colours as geology.NAMES / COLOURS on the server.
        private static readonly string[] GeologyNames =
        {
            "Unconsolidated sediments", "Siliciclastic sedimentary", "Mixed sedimentary", "Carbonate", "Evaporites",
            "Pyroclastics", "Acid volcanic", "Intermediate volcanic", "Basic volcanic", "Acid plutonic",
            "Intermediate plutonic", "Basic plutonic", "Metamorphic",
        };
        private static readonly Color32[] GeologyColours =
        {
            new Color32(246, 238, 160, 255), new Color32(232, 190, 112, 255), new Color32(196, 160, 104, 255), new Color32(118, 186, 230, 255),
            new Color32(236, 150, 212, 255), new Color32(250, 172, 120, 255), new Color32(232, 84, 76, 255), new Color32(196, 72, 120, 255),
            new Color32(130, 56, 56, 255), new Color32(240, 96, 160, 255), new Color32(176, 112, 204, 255), new Color32(112, 76, 156, 255),
            new Color32(116, 168, 108, 255),
        };

        // Bands of the "input" layer (lower bound in metres, colour): the same as maptiles.INPUT_BANDS on the server.
        private static readonly int[] InputBounds = { -99999, -7000, -6000, -5000, -4000, -3000, -2000, -1000, -200, 0, 100, 250, 500, 1000, 1500, 2000, 3000, 4000, 5000 };
        private static readonly Color32[] InputColours =
        {
            new Color32(12, 18, 58, 255), new Color32(20, 32, 92, 255), new Color32(28, 52, 128, 255), new Color32(34, 78, 160, 255),
            new Color32(44, 108, 186, 255), new Color32(62, 140, 206, 255), new Color32(92, 170, 222, 255), new Color32(130, 198, 234, 255),
            new Color32(178, 224, 242, 255), new Color32(52, 120, 66, 255), new Color32(86, 150, 74, 255), new Color32(138, 176, 88, 255),
            new Color32(196, 196, 104, 255), new Color32(220, 170, 86, 255), new Color32(198, 128, 70, 255), new Color32(166, 92, 62, 255),
            new Color32(132, 74, 70, 255), new Color32(168, 150, 150, 255), new Color32(240, 240, 244, 255),
        };

        private struct TileKey : IEquatable<TileKey>
        {
            public int Layer, Level, X, Y;

            public TileKey(int layer, int level, int x, int y)
            {
                Layer = layer;
                Level = level;
                X = x;
                Y = y;
            }

            public bool Equals(TileKey o)
            {
                return Layer == o.Layer && Level == o.Level && X == o.X && Y == o.Y;
            }

            public override bool Equals(object obj)
            {
                return obj is TileKey && Equals((TileKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((Layer * 31 + Level) * 7919 + X) * 104729 + Y;
                }
            }
        }

        private sealed class TileEntry
        {
            public Texture2D Texture;
            public bool Final;
            public int Version = -1;
            public string Quality = "";
            public Task<ServerReply> Request;
            public float NextTry;
            public float LastForced;
            public float LastUsed;
        }

        private struct Draw
        {
            public TileEntry Entry;
            public TileKey Key;
        }

        private static readonly Dictionary<TileKey, TileEntry> tiles = new Dictionary<TileKey, TileEntry>();
        private static readonly List<TileKey> requesting = new List<TileKey>();
        private static readonly List<TileKey> wanted = new List<TileKey>();
        private static readonly List<Draw> drawList = new List<Draw>();
        private static readonly HashSet<TileKey> drawnAncestors = new HashSet<TileKey>();
        private static readonly List<RawImage> pool = new List<RawImage>();

        private static GameObject root;
        private static RectTransform content;
        private static RectTransform marker;
        private static RectTransform scaleBar;
        private static Text statusText, coordText, scaleText, noticeText;
        private static GameObject legend, inputLegend, geologyLegend, waterLegend, basinLegend, biomeLegend, civilLegend;
        private static Task<ServerReply> probeRequest;
        private static long probeAsked = long.MinValue, probeShown = long.MinValue;
        private static int probeAskedMode;
        private static string probeText = "";
        private static readonly List<Image> layerButtonImages = new List<Image>();
        private static Font font;
        private static Texture2D arrowTexture;

        private static bool open;
        private static float uiScale = 1f;
        private static GameObject menu;
        private static RectTransform targetMark;
        private static int layer;
        private static double centerX, centerZ, metresPerPixel = -1.0;
        private static double spacing = 30.0;
        private static string worldId;
        private static string lastError = "";
        private static float nextEvict;
        private static CursorLockMode savedLock;
        private static bool savedVisible;
        private static string keyName;
        private static Key key = Key.M;

        public static bool IsOpen => open;

        public static void Tick()
        {
            CollectAnswers(open ? Mathf.Max(1, TdConfig.MapUploadsPerFrame.Value) : 0);
            Teleport.Tick();
            if (!TdConfig.MapEnabled.Value || FlightSceneScript.Instance == null)
            {
                if (open) Close();
                return;
            }
            Keyboard keyboard = Keyboard.current;
            if (keyboard != null && TogglePressed(keyboard) && !Typing())
            {
                if (open) Close();
                else Open();
            }
            if (!open) return;
            if (root == null)
            {
                // The flight scene was replaced under the open map.
                open = false;
                return;
            }
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            UpdateView();
        }

        public static void Shutdown()
        {
            if (open) Close();
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            ClearTiles();
            if (arrowTexture != null) UnityEngine.Object.Destroy(arrowTexture);
            arrowTexture = null;
        }

        // ---- open / close -------------------------------------------------------------------------------------------------------------

        private static void Open()
        {
            WorldDefinition world = WorldSession.ActiveWorld;
            string id = world != null ? world.Id : null;
            if (id != worldId)
            {
                ClearTiles();
                worldId = id;
            }
            spacing = BlockTerrain.Spacing > 0f ? BlockTerrain.Spacing : 30.0;
            if (root == null) Build();
            root.SetActive(true);
            open = true;
            if (!Teleport.Pending) Teleport.Cancel(null);   // forget how the last one ended
            savedLock = Cursor.lockState;
            savedVisible = Cursor.visible;
            if (metresPerPixel <= 0.0) metresPerPixel = Math.Max(1.0, TdConfig.MapStartMetresPerPixel.Value);
            CenterOnPlayer();
            Log.Info("[MAP] opened" + (id != null ? " on world '" + id + "'" : " (no generated world in this flight)"));
        }

        // The aircraft is somewhere else now: back to the flight.
        internal static void CloseAfterTeleport()
        {
            if (open) Close();
        }

        private static void Close()
        {
            open = false;
            CloseMenu();
            if (root != null) root.SetActive(false);
            // The server stops the map's queued work at once (it would expire on its own after a while).
            if (worldId != null)
                ServerApi.Post("/map/cancel", new Dictionary<string, object> { { "world", worldId } }, 5f);
            Cursor.lockState = savedLock;
            Cursor.visible = savedVisible;
        }

        private static bool TogglePressed(Keyboard keyboard)
        {
            string name = TdConfig.MapKey.Value ?? "";
            if (name != keyName)
            {
                keyName = name;
                Key parsed;
                if (Enum.TryParse(name.Trim(), true, out parsed) && parsed != Key.None) key = parsed;
                else
                {
                    key = Key.M;
                    Log.Warn("[MAP] unknown key '" + name + "' in [Map] Key: using M");
                }
            }
            KeyControl control = keyboard[key];
            return control != null && control.wasPressedThisFrame;
        }

        // A text field has the keyboard: the key is a letter being typed.
        private static bool Typing()
        {
            EventSystem events = EventSystem.current;
            GameObject selected = events != null ? events.currentSelectedGameObject : null;
            if (selected == null) return false;
            return selected.GetComponent<InputField>() != null || selected.GetComponent<TMPro.TMP_InputField>() != null;
        }

        // ---- view ---------------------------------------------------------------------------------------------------------------------

        private static int Level()
        {
            double l = Math.Log(metresPerPixel / spacing, 2.0) + TdConfig.MapDetailBias.Value;
            return Mathf.Clamp((int)Math.Floor(l), 0, MaxLevel);
        }

        private static double Span(int level)
        {
            return Tile * Math.Pow(2.0, level) * spacing;
        }

        private static bool PlayerPose(out Vector3 position, out Vector3 forward)
        {
            position = Vector3.zero;
            forward = Vector3.forward;
            FlightSceneScript scene = FlightSceneScript.Instance;
            FlightScenePlayer player = scene != null ? scene.LocalPlayer : null;
            if (player != null)
            {
                position = player.GlobalPosition;
                Transform body = player.Aircraft != null ? player.Aircraft.OrientedCenterOfMassRigidBodies : null;
                if (body != null) forward = body.forward;
                else if (Camera.main != null) forward = Camera.main.transform.forward;
                return true;
            }
            Vector2 xz;
            if (TdFlight.CameraPosition(out xz))
            {
                position = new Vector3(xz.x, 0f, xz.y);
                if (Camera.main != null) forward = Camera.main.transform.forward;
                return true;
            }
            return false;
        }

        private static void CenterOnPlayer()
        {
            Vector3 p, f;
            if (!PlayerPose(out p, out f)) return;
            centerX = p.x;
            centerZ = p.z;
        }

        internal static void Pan(Vector2 screenDelta)
        {
            centerX -= screenDelta.x * metresPerPixel;
            centerZ -= screenDelta.y * metresPerPixel;
        }

        internal static void Zoom(Vector2 screenPoint, double factor)
        {
            double minMpp = spacing / 8.0, maxMpp = Span(MaxLevel) / 64.0;
            double next = Math.Max(minMpp, Math.Min(maxMpp, metresPerPixel * factor));
            double dx = screenPoint.x - Screen.width * 0.5, dy = screenPoint.y - Screen.height * 0.5;
            // The point under the cursor stays put.
            centerX += dx * (metresPerPixel - next);
            centerZ += dy * (metresPerPixel - next);
            metresPerPixel = next;
        }

        internal static void Scroll(Vector2 screenPoint, float delta)
        {
            if (Mathf.Approximately(delta, 0f)) return;
            double step = Math.Max(1.05, TdConfig.MapZoomStep.Value);
            Zoom(screenPoint, delta > 0f ? 1.0 / step : step);
        }

        private static void UpdateView()
        {
            float now = Time.unscaledTime;
            double w = Screen.width, h = Screen.height;
            int level = Level();
            bool serverOk = worldId != null && Pregen.WorldOpenOnServer(worldId);

            // Tiles on screen at this level, nearest the centre first; the tiles three levels up come first (a few cover the view fast).
            wanted.Clear();
            int coverLevel = Math.Min(MaxLevel, level + 3);
            AddVisible(coverLevel, w, h);
            int coverCount = wanted.Count;
            int x0, x1, y0, y1;
            VisibleRange(level, w, h, out x0, out x1, out y0, out y1);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    wanted.Add(new TileKey(layer, level, x, y));
            SortByDistance(coverCount, level);

            if (serverOk)
            {
                int max = Mathf.Clamp(TdConfig.MapMaxRequests.Value, 1, 16);
                foreach (TileKey k in wanted)
                {
                    if (requesting.Count >= max) break;
                    TileEntry e = Entry(k);
                    e.LastUsed = now;
                    if (e.Request != null || now < e.NextTry) continue;
                    if (e.Texture == null) Ask(k, e, false);
                    else if (!e.Final)
                    {
                        bool force = now - e.LastForced >= Mathf.Max(2f, TdConfig.MapRefreshSeconds.Value);
                        if (force) e.LastForced = now;
                        Ask(k, e, !force);
                    }
                }
            }

            // What to draw: each visible tile, or the nearest coarser tile that has a picture (drawn under, coarsest first).
            drawList.Clear();
            drawnAncestors.Clear();
            int finals = 0, shown = 0, total = 0;
            string worst = null;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    total++;
                    TileKey k = new TileKey(layer, level, x, y);
                    TileEntry e;
                    if (tiles.TryGetValue(k, out e) && e.Texture != null)
                    {
                        e.LastUsed = now;
                        drawList.Add(new Draw { Entry = e, Key = k });
                        shown++;
                        if (e.Final) finals++;
                        if (worst == null || QualityRank(e.Quality) < QualityRank(worst)) worst = e.Quality;
                        continue;
                    }
                    for (int up = 1; level + up <= MaxLevel; up++)
                    {
                        TileKey a = new TileKey(layer, level + up, x >> up, y >> up);
                        TileEntry ae;
                        if (!tiles.TryGetValue(a, out ae) || ae.Texture == null) continue;
                        ae.LastUsed = now;
                        if (drawnAncestors.Add(a)) drawList.Add(new Draw { Entry = ae, Key = a });
                        break;
                    }
                }
            drawList.Sort((p, q) =>
            {
                if (p.Key.Level == level && q.Key.Level == level) return 0;
                return q.Key.Level.CompareTo(p.Key.Level);   // coarse first
            });
            Place(w, h);

            UpdateMarker(w, h);
            UpdateTarget(w, h);
            UpdateScale();
            UpdateTexts(level, serverOk, shown, finals, total, worst);
            if (now >= nextEvict)
            {
                nextEvict = now + 1f;
                Evict();
            }
        }

        private static void AddVisible(int level, double w, double h)
        {
            int x0, x1, y0, y1;
            VisibleRange(level, w, h, out x0, out x1, out y0, out y1);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    wanted.Add(new TileKey(layer, level, x, y));
        }

        private static void VisibleRange(int level, double w, double h, out int x0, out int x1, out int y0, out int y1)
        {
            double span = Span(level);
            double minX = centerX - w * 0.5 * metresPerPixel, maxX = centerX + w * 0.5 * metresPerPixel;
            double minZ = centerZ - h * 0.5 * metresPerPixel, maxZ = centerZ + h * 0.5 * metresPerPixel;
            x0 = (int)Math.Floor(minX / span);
            x1 = (int)Math.Floor(maxX / span);
            y0 = (int)Math.Floor(-maxZ / span);   // rows go south
            y1 = (int)Math.Floor(-minZ / span);
            // Guard against absurd views (a broken scale): never more than 40 x 40 tiles.
            if (x1 - x0 > 40) x1 = x0 + 40;
            if (y1 - y0 > 40) y1 = y0 + 40;
        }

        private static void SortByDistance(int from, int level)
        {
            double span = Span(level);
            double cx = centerX / span, cy = -centerZ / span;
            wanted.Sort(from, wanted.Count - from, Comparer<TileKey>.Create((a, b) =>
            {
                double da = (a.X + 0.5 - cx) * (a.X + 0.5 - cx) + (a.Y + 0.5 - cy) * (a.Y + 0.5 - cy);
                double db = (b.X + 0.5 - cx) * (b.X + 0.5 - cx) + (b.Y + 0.5 - cy) * (b.Y + 0.5 - cy);
                return da.CompareTo(db);
            }));
        }

        private static int QualityRank(string q)
        {
            switch (q)
            {
                case "full":
                case "input": return 3;
                case "lowres": return 2;
                case "coarse": return 1;
                default: return 0;
            }
        }

        private static void Place(double w, double h)
        {
            while (pool.Count < drawList.Count)
            {
                RectTransform rt = NewRect("tile", content);
                rt.anchorMin = rt.anchorMax = Vector2.zero;
                rt.pivot = Vector2.zero;
                RawImage image = rt.gameObject.AddComponent<RawImage>();
                image.raycastTarget = false;
                pool.Add(image);
            }
            for (int i = 0; i < pool.Count; i++)
            {
                RawImage image = pool[i];
                if (i >= drawList.Count)
                {
                    if (image.enabled) image.enabled = false;
                    continue;
                }
                Draw d = drawList[i];
                double span = Span(d.Key.Level);
                double left = w * 0.5 + (d.Key.X * span - centerX) / metresPerPixel;
                double bottom = h * 0.5 + (-(d.Key.Y + 1) * span - centerZ) / metresPerPixel;
                double size = span / metresPerPixel;
                RectTransform rt = image.rectTransform;
                rt.anchoredPosition = new Vector2((float)left, (float)bottom);
                rt.sizeDelta = new Vector2((float)size + 1f, (float)size + 1f);   // 1 px overlap hides seams
                if (image.texture != d.Entry.Texture) image.texture = d.Entry.Texture;
                rt.SetSiblingIndex(i);
                if (!image.enabled) image.enabled = true;
            }
        }

        private static void UpdateMarker(double w, double h)
        {
            Vector3 p, f;
            if (!PlayerPose(out p, out f))
            {
                marker.gameObject.SetActive(false);
                return;
            }
            double sx = w * 0.5 + (p.x - centerX) / metresPerPixel;
            double sy = h * 0.5 + (p.z - centerZ) / metresPerPixel;
            bool on = sx > -50 && sx < w + 50 && sy > -50 && sy < h + 50;
            marker.gameObject.SetActive(on);
            if (!on) return;
            marker.anchoredPosition = new Vector2((float)sx, (float)sy);
            float heading = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;   // clockwise from north
            marker.localEulerAngles = new Vector3(0f, 0f, -heading);
        }

        private static void UpdateScale()
        {
            double target = 160.0 * metresPerPixel;
            double unit = Math.Pow(10.0, Math.Floor(Math.Log10(target)));
            double nice = unit;
            foreach (double m in new[] { 1.0, 2.0, 5.0, 10.0 })
                if (m * unit <= target) nice = m * unit;
            scaleBar.sizeDelta = new Vector2((float)(nice / metresPerPixel), 4f);
            scaleText.text = nice >= 1000.0 ? (nice / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " km"
                                            : nice.ToString("0", CultureInfo.InvariantCulture) + " m";
        }

        private static void UpdateTexts(int level, bool serverOk, int shown, int finals, int total, string worst)
        {
            Mouse mouse = Mouse.current;
            if (mouse != null)
            {
                Vector2 m = mouse.position.ReadValue();
                double x = centerX + (m.x - Screen.width * 0.5) * metresPerPixel;
                double z = centerZ + (m.y - Screen.height * 0.5) * metresPerPixel;
                coordText.text = "x " + Km(x) + "   z " + Km(z) + (layer == InputLayer || layer == GeologyLayer || layer == WaterLayer || layer == BasinLayer || layer == BiomeLayer || layer == CivilLayer ? Probe(x, z, serverOk) : "");
            }
            double pixel = Math.Pow(2.0, level) * spacing;
            string detail = pixel >= 1000.0 ? (pixel / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " km"
                                            : pixel.ToString("0", CultureInfo.InvariantCulture) + " m";
            statusText.text = "Level " + level + " (" + detail + " per pixel)   tiles " + shown + "/" + total +
                              (shown > 0 ? ", " + finals + " final" : "") + (worst != null ? "   data: " + worst : "") +
                              (requesting.Count > 0 ? "   loading " + requesting.Count : "");

            string notice;
            if (Teleport.Status.Length > 0) notice = Teleport.Status;
            else if (worldId == null) notice = "This flight has no generated world: the map needs a 'Vanilla + procedural' or 'Procedural only' world.";
            else if (!serverOk) notice = "The generator server does not have this world open (yet).";
            else if (lastError.Length > 0) notice = "Server: " + lastError;
            else notice = "";
            if (noticeText.text != notice) noticeText.text = notice;
            legend.SetActive(layer == 1);
            inputLegend.SetActive(layer == InputLayer);
            geologyLegend.SetActive(layer == GeologyLayer);
            waterLegend.SetActive(layer == WaterLayer);
            basinLegend.SetActive(layer == BasinLayer);
            biomeLegend.SetActive(layer == BiomeLayer);
            civilLegend.SetActive(layer == CivilLayer);
        }

        // Value of the model input (or the rock, or the water) under the cursor: one /map/probe at a time, asked again when the cursor
        // enters another cell (the model's 7.68 km cells; 240 m squares for the rock).
        private static string Probe(double x, double z, bool serverOk)
        {
            bool rock = layer == GeologyLayer;
            int mode = rock ? 1 : layer == WaterLayer ? 2 : layer == BasinLayer ? 3 : layer == BiomeLayer ? 4 : layer == CivilLayer ? 5 : 0;
            double cell = mode == 5 ? Math.Max(8.0 * spacing, 4.0 * metresPerPixel) : (rock || mode == 4 ? 8.0 : 256.0) * spacing;
            long ci = (long)Math.Floor(-z / cell), cj = (long)Math.Floor(x / cell);
            long id = (ci * 1000003L + cj) * 6 + mode;
            if (probeRequest != null && probeRequest.IsCompleted)
            {
                ServerReply r = probeRequest.IsFaulted || probeRequest.IsCanceled ? null : probeRequest.Result;
                probeRequest = null;
                Dictionary<string, object> j = r != null && r.Ok ? r.Json() as Dictionary<string, object> : null;
                if (j != null)
                {
                    probeShown = probeAsked;
                    probeText = probeAskedMode == 1 ? "   rock: " + MiniJson.Str(j, "rock", "?")
                              : probeAskedMode == 2 ? WaterProbeText(MiniJson.Obj(j, "water"))
                              : probeAskedMode == 3 ? BasinProbeText(MiniJson.Obj(j, "water"), MiniJson.Obj(j, "basin"))
                              : probeAskedMode == 4 ? BiomeProbeText(MiniJson.Obj(j, "biome"))
                              : probeAskedMode == 5 ? CivilProbeText(MiniJson.Obj(j, "civ"))
                              : "   model input " + MiniJson.Num(j, "inputM").ToString("0", CultureInfo.InvariantCulture) + " m" +
                                " (sqrt " + MiniJson.Num(j, "modelValue").ToString("0.0", CultureInfo.InvariantCulture) + ")";
                }
            }
            if (probeRequest == null && id != probeAsked && serverOk && worldId != null)
            {
                probeAsked = id;
                probeAskedMode = mode;
                probeRequest = ServerApi.Get("/map/probe" + ServerApi.Query("world", worldId, "x", x.ToString("0.#", CultureInfo.InvariantCulture),
                                                                           "z", z.ToString("0.#", CultureInfo.InvariantCulture),
                                                                           "reach", (12.0 * metresPerPixel).ToString("0.#", CultureInfo.InvariantCulture)), 5f);
            }
            return probeShown == id ? probeText : rock ? "   rock ..." : mode == 2 ? "   water ..." : mode == 3 ? "   basin ..." : mode == 4 ? "   biome ..." : mode == 5 ? "   ..." : "   model input ...";
        }

        private static string WaterProbeText(Dictionary<string, object> w)
        {
            if (w == null) return "   water: not computed here yet";
            CultureInfo inv = CultureInfo.InvariantCulture;
            if (MiniJson.Bool(w, "sea")) return "   sea";
            string text = "   runoff " + MiniJson.Num(w, "runoffMm").ToString("0", inv) + " mm/yr (rain " + MiniJson.Num(w, "rainMm").ToString("0", inv) +
                          ", evaporation " + MiniJson.Num(w, "petMm").ToString("0", inv) + ")";
            if (MiniJson.Bool(w, "river"))
                text += "   " + (MiniJson.Bool(w, "karst") ? "karst river" : MiniJson.Bool(w, "intermittent") ? "seasonal river" : "river") + " " +
                        MiniJson.Num(w, "dischargeM3s").ToString("0.#", inv) + " m³/s";
            string lake = MiniJson.Str(w, "lake", "");
            if (lake.Length > 0)
                text += "   " + (lake == "salt" ? "salt lake" : lake == "dry" ? "salt flat" : lake == "frozen" ? "frozen lake" : "lake") + " at " +
                        MiniJson.Num(w, "lakeLevelM").ToString("0", inv) + " m";
            return text;
        }

        private static string BiomeProbeText(Dictionary<string, object> b)
        {
            if (b == null) return "   climate: not computed here yet";
            CultureInfo inv = CultureInfo.InvariantCulture;
            return "   " + MiniJson.Str(b, "name", "?") + ", " + MiniJson.Num(b, "tempC").ToString("0.#", inv) + " °C, " +
                   MiniJson.Num(b, "rainMm").ToString("0", inv) + " mm of rain, trees on " + (MiniJson.Num(b, "trees") * 100.0).ToString("0", inv) + " %";
        }

        private static string CivilProbeText(Dictionary<string, object> c)
        {
            if (c == null) return "   not planned here yet (zoom in)";
            Dictionary<string, object> field = MiniJson.Obj(c, "airfield");
            if (field != null)
            {
                CultureInfo iv = CultureInfo.InvariantCulture;
                string kind = MiniJson.Str(field, "kind", "");
                int free = (int)MiniJson.Num(field, "free", 3), number = (int)Math.Round(MiniJson.Num(field, "heading") / 10.0);
                if (number == 0) number = 36;
                int other = (number + 17) % 36 + 1;
                return "   " + MiniJson.Str(field, "name", "") + (kind == "dirt" ? " dirt strip" : kind == "mountain" ? " mountain strip" : " " + kind + " airport") +
                       ": runway " + number.ToString("00") + "/" + other.ToString("00") + ", " + MiniJson.Num(field, "length").ToString("0", iv) + " x " +
                       MiniJson.Num(field, "width").ToString("0", iv) + " m, at " + MiniJson.Num(field, "height").ToString("0", iv) + " m, slope " +
                       Math.Abs(MiniJson.Num(field, "grade") * 100.0).ToString("0.#", iv) + " %" +
                       (free == 3 ? "" : ", one way: land on " + (free == 1 ? other : number).ToString("00"));
            }
            Dictionary<string, object> site = MiniJson.Obj(c, "site");
            if (site != null)
            {
                string what = MiniJson.Str(site, "function", "");
                int count = (int)MiniJson.Num(site, "count");
                string many = what == "wind" ? count + " turbines" : what == "oil" ? count + " pumps" : what == "solar" ? count + " fields of panels" : what == "hydro" ? "about " + count + " MW" : "";
                return "   " + MiniJson.Str(site, "name", "?") + (count > 0 && many.Length > 0 ? ", " + many : "");
            }
            Dictionary<string, object> farm = MiniJson.Obj(c, "farm");
            if (farm != null)
                return "   " + MiniJson.Str(farm, "crop", "?") + ", on " + (MiniJson.Bool(farm, "giant") ? "an estate" : "a farm") + " with " + MiniJson.Num(farm, "km2").ToString("0.#", CultureInfo.InvariantCulture) + " km² of fields";
            string road = MiniJson.Str(c, "roadHere", "");
            if (road.Length > 0) return road == "motorway" ? "   motorway" : road == "rail" ? "   railway" : road == "ramp" ? "   ramp of an interchange" : road == "ring" ? "   roundabout" : road == "main" ? "   road between cities" : road == "street" ? "   street" : road == "dirt" ? "   dirt road" : road == "track" ? "   track" : "   country road";
            string name = MiniJson.Str(c, "name", "");
            if (name.Length == 0) return "   nobody lives here";
            CultureInfo inv = CultureInfo.InvariantCulture;
            string function = MiniJson.Str(c, "function", "");
            string text = "   " + name + ": " + (function == "roadside" ? "roadside stop" : MiniJson.Str(c, "tier", "") + ", " + function);
            List<object> also = MiniJson.Arr(c, "also");
            if (also != null && also.Count > 0) text += " and " + string.Join(", ", also.ConvertAll(a => a.ToString()));
            text += ", " + MiniJson.Num(c, "people").ToString("#,0", inv) + " people, at " + MiniJson.Num(c, "heightM").ToString("0", inv) + " m";
            if (!MiniJson.Bool(c, "road")) text += ", no road";
            double houses = MiniJson.Num(c, "houses");
            if (houses > 0.0) text += ", " + houses.ToString("0", inv) + " buildings laid out";
            string airport = MiniJson.Str(c, "airport", "");
            if (airport.Length > 0) text += ", wants a " + (airport == "dirt" ? "dirt strip" : airport == "mountain" ? "mountain strip" : airport + " airport");
            return text;
        }

        private static string BasinProbeText(Dictionary<string, object> water, Dictionary<string, object> basin)
        {
            if (water == null) return "   basin: not computed here yet";
            if (basin == null) return "   sea";
            CultureInfo inv = CultureInfo.InvariantCulture;
            string text = "   basin of " + (MiniJson.Bool(basin, "whole") ? "" : "at least ") + MiniJson.Num(basin, "km2").ToString("#,0", inv) + " km²";
            if (MiniJson.Bool(water, "river")) text += "   river " + MiniJson.Num(water, "dischargeM3s").ToString("0.#", inv) + " m³/s";
            return text;
        }

        private static string Km(double m)
        {
            return (m / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " km";
        }

        // ---- tiles --------------------------------------------------------------------------------------------------------------------

        private static TileEntry Entry(TileKey k)
        {
            TileEntry e;
            if (!tiles.TryGetValue(k, out e)) tiles[k] = e = new TileEntry();
            return e;
        }

        private static void Ask(TileKey k, TileEntry e, bool sinceVersion)
        {
            string query = "/map/tile" + ServerApi.Query("world", worldId, "layer", Layers[k.Layer], "level", k.Level, "tx", k.X, "ty", k.Y) +
                           (sinceVersion && e.Version >= 0 ? "&since=" + e.Version.ToString(CultureInfo.InvariantCulture) : "");
            e.Request = ServerApi.Get(query, Mathf.Max(5f, TdConfig.MapRequestTimeout.Value));
            requesting.Add(k);
        }

        private static void CollectAnswers(int uploads)
        {
            float now = Time.unscaledTime;
            for (int i = requesting.Count - 1; i >= 0; i--)
            {
                TileKey k = requesting[i];
                TileEntry e;
                if (!tiles.TryGetValue(k, out e) || e.Request == null)
                {
                    requesting.RemoveAt(i);
                    continue;
                }
                if (!e.Request.IsCompleted) continue;
                ServerReply r = e.Request.IsFaulted || e.Request.IsCanceled ? null : e.Request.Result;
                bool picture = r != null && r.Status == 200 && r.Body.Length == Tile * Tile * 3;
                if (picture && uploads <= 0) continue;   // next frame: textures are uploaded on the main thread, a few a frame
                e.Request = null;
                requesting.RemoveAt(i);
                if (picture)
                {
                    uploads--;
                    if (e.Texture == null)
                    {
                        e.Texture = new Texture2D(Tile, Tile, TextureFormat.RGB24, false);
                        e.Texture.wrapMode = TextureWrapMode.Clamp;
                        e.Texture.filterMode = k.Layer == InputLayer ? FilterMode.Point : FilterMode.Bilinear;   // input: sharp cells
                        e.Texture.name = "TD map tile";
                    }
                    e.Texture.LoadRawTextureData(r.Body);
                    e.Texture.Apply(false, false);
                    string v;
                    e.Final = r.Header("X-Final") == "1";
                    e.Quality = r.Header("X-Quality");
                    if ((v = r.Header("X-Version")).Length > 0) int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out e.Version);
                    e.NextTry = now + Mathf.Max(0.5f, TdConfig.MapPollSeconds.Value);
                    lastError = "";
                }
                else if (r != null && r.Status == 304)
                {
                    e.NextTry = now + Mathf.Max(0.5f, TdConfig.MapPollSeconds.Value);
                }
                else
                {
                    e.NextTry = now + 4f;
                    string why = r != null ? r.Describe() : "request failed";
                    if (why != lastError) Log.Warn("[MAP] tile L" + k.Level + " (" + k.X + "," + k.Y + "): " + why);
                    lastError = why;
                }
            }
        }

        private static void Evict()
        {
            int cap = Mathf.Max(64, TdConfig.MapCachedTiles.Value);
            if (tiles.Count <= cap) return;
            List<KeyValuePair<TileKey, TileEntry>> all = new List<KeyValuePair<TileKey, TileEntry>>(tiles);
            all.Sort((a, b) => a.Value.LastUsed.CompareTo(b.Value.LastUsed));
            int remove = tiles.Count - cap * 9 / 10;
            foreach (KeyValuePair<TileKey, TileEntry> kv in all)
            {
                if (remove <= 0) break;
                if (kv.Value.Request != null) continue;
                if (kv.Value.Texture != null) UnityEngine.Object.Destroy(kv.Value.Texture);
                tiles.Remove(kv.Key);
                remove--;
            }
        }

        private static void ClearTiles()
        {
            foreach (TileEntry e in tiles.Values)
                if (e.Texture != null) UnityEngine.Object.Destroy(e.Texture);
            tiles.Clear();
            requesting.Clear();
            foreach (RawImage image in pool)
                if (image != null) image.texture = null;
            lastError = "";
            probeRequest = null;
            probeAsked = probeShown = long.MinValue;
        }

        internal static void SetLayer(int value)
        {
            layer = Mathf.Clamp(value, 0, Layers.Length - 1);
            for (int i = 0; i < layerButtonImages.Count; i++)
                layerButtonImages[i].color = i == layer ? new Color(0.22f, 0.45f, 0.75f, 0.95f) : new Color(0.12f, 0.14f, 0.18f, 0.9f);
        }

        // ---- building the overlay -----------------------------------------------------------------------------------------------------

        private static void Build()
        {
            // The last flight's map went with its scene: its tile images and menu are gone too.
            pool.Clear();
            menu = null;
            root = new GameObject("TD World Map");
            Canvas canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            CanvasScaler scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            root.AddComponent<GraphicRaycaster>();
            float ui = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2.5f);

            // The background takes the pointer: drags and the wheel move the map, not the game camera.
            RectTransform back = NewRect("background", root.transform);
            Stretch(back);
            Image backImage = back.gameObject.AddComponent<Image>();
            backImage.color = new Color(0.03f, 0.05f, 0.09f, 1f);
            back.gameObject.AddComponent<MapInput>();

            content = NewRect("tiles", root.transform);
            Stretch(content);

            marker = NewRect("aircraft", root.transform);
            marker.anchorMin = marker.anchorMax = Vector2.zero;
            marker.pivot = new Vector2(0.5f, 0.5f);
            marker.sizeDelta = new Vector2(30f, 30f) * ui;
            RawImage arrow = marker.gameObject.AddComponent<RawImage>();
            arrow.texture = ArrowTexture();
            arrow.raycastTarget = false;

            // Top bar: layers, centre, close.
            layerButtonImages.Clear();
            float x = 12f * ui;
            for (int i = 0; i < Layers.Length; i++)
            {
                int which = i;
                layerButtonImages.Add(MakeButton(LayerNames[i], new Vector2(x, -12f * ui), new Vector2(140f, 36f) * ui, ui, () => SetLayer(which)));
                x += 148f * ui;
            }
            x += 16f * ui;
            MakeButton("Center", new Vector2(x, -12f * ui), new Vector2(110f, 36f) * ui, ui, CenterOnPlayer);
            x += 118f * ui;
            MakeButton("Close (" + (TdConfig.MapKey.Value ?? "M") + ")", new Vector2(x, -12f * ui), new Vector2(130f, 36f) * ui, ui, Close);
            SetLayer(layer);
            uiScale = ui;

            // Bottom: scale bar, cursor position, status.
            RectTransform bar = NewRect("scale", root.transform);
            bar.anchorMin = bar.anchorMax = Vector2.zero;
            bar.pivot = Vector2.zero;
            bar.anchoredPosition = new Vector2(16f, 54f) * ui;
            bar.gameObject.AddComponent<Image>().color = Color.white;
            bar.GetComponent<Image>().raycastTarget = false;
            scaleBar = bar;
            scaleText = MakeText("scale text", new Vector2(16f, 62f) * ui, new Vector2(300f, 24f) * ui, Mathf.RoundToInt(16 * ui), TextAnchor.LowerLeft);
            coordText = MakeText("cursor", new Vector2(16f, 30f) * ui, new Vector2(1400f, 24f) * ui, Mathf.RoundToInt(16 * ui), TextAnchor.LowerLeft);
            statusText = MakeText("status", new Vector2(16f, 8f) * ui, new Vector2(1400f, 22f) * ui, Mathf.RoundToInt(14 * ui), TextAnchor.LowerLeft);

            // Where a teleport under way goes.
            Text cross = NewText("teleport target", root.transform, Mathf.RoundToInt(34 * ui), TextAnchor.MiddleCenter);
            cross.text = "+";
            cross.color = new Color(1f, 0.85f, 0.2f, 1f);
            targetMark = cross.rectTransform;
            targetMark.anchorMin = targetMark.anchorMax = Vector2.zero;
            targetMark.pivot = new Vector2(0.5f, 0.5f);
            targetMark.sizeDelta = new Vector2(40f, 40f) * ui;
            targetMark.gameObject.SetActive(false);

            noticeText = MakeText("notice", Vector2.zero, new Vector2(1200f, 40f) * ui, Mathf.RoundToInt(20 * ui), TextAnchor.MiddleCenter);
            RectTransform n = noticeText.rectTransform;
            n.anchorMin = n.anchorMax = new Vector2(0.5f, 0.5f);
            n.pivot = new Vector2(0.5f, 0.5f);
            n.anchoredPosition = Vector2.zero;

            BuildLegend(ui);
            BuildInputLegend(ui);
            BuildGeologyLegend(ui);
            biomeLegend = ClassLegend(ui, "biome legend", "Biomes: what grows by the temperature (which falls with the height), the seasons and the rain. " +
                                      "Point at a place to read its climate.", BiomeNames, BiomeColours);
            civilLegend = ClassLegend(ui, "civilization legend", "Civilization: where people settled and what they live on. Airports, roads, towns, villages, farmland, power plants, mines and ports. Right-click an airport to go there. " +
                                      "Point at a place to read about it.", CivilNames, CivilColours);
            BuildWaterLegend(ui);
            BuildBasinLegend(ui);
        }

        private static void UpdateTarget(double w, double h)
        {
            bool on = Teleport.Pending;
            if (targetMark.gameObject.activeSelf != on) targetMark.gameObject.SetActive(on);
            if (!on) return;
            Vector2 t = Teleport.Target;
            targetMark.anchoredPosition = new Vector2((float)((t.x - centerX) / metresPerPixel + w * 0.5), (float)((t.y - centerZ) / metresPerPixel + h * 0.5));
        }

        // ---- right-click menu ----------------------------------------------------------------------------------------------------------

        internal static void OpenMenu(Vector2 screen)
        {
            CloseMenu();
            if (!open || root == null) return;
            double x = centerX + (screen.x - Screen.width * 0.5) * metresPerPixel;
            double z = centerZ + (screen.y - Screen.height * 0.5) * metresPerPixel;
            float ui = uiScale;

            // A clear sheet under the menu takes the next click anywhere else.
            RectTransform sheet = NewRect("menu", root.transform);
            Stretch(sheet);
            menu = sheet.gameObject;
            sheet.gameObject.AddComponent<Image>().color = Color.clear;
            sheet.gameObject.AddComponent<MapMenuSheet>();

            List<KeyValuePair<string, Action>> items = new List<KeyValuePair<string, Action>>();
            string no = worldId == null ? "no generated world in this flight" : Teleport.Refusal();
            if (no == null)
            {
                float fx = (float)x, fz = (float)z;
                Civil.Airfields.Field f = TdConfig.AirportsEnabled.Value ? Civil.Airfields.All.OrderBy(a => a.Distance(fx, fz)).FirstOrDefault() : null;
                if (f != null && f.Distance(fx, fz) < Math.Max(150.0, 14.0 * uiScale * metresPerPixel))
                {
                    int one, other;
                    Civil.AirportPlan.Numbers(f.Heading, out one, out other);
                    foreach (bool along in new[] { true, false })
                    {
                        bool way = along;
                        string number = (along ? one : other).ToString("00");
                        // free: 1 = clear past the end the heading points to (take off along it), 2 = past the other (land along it)
                        if ((f.Free & (along ? 1 : 2)) != 0)
                            items.Add(new KeyValuePair<string, Action>(f.Name + ": on runway " + number, () => Teleport.Request(f, way, Teleport.Kind.Runway)));
                        if ((f.Free & (along ? 2 : 1)) != 0 && !Teleport.OnFoot)
                            items.Add(new KeyValuePair<string, Action>(f.Name + ": landing on " + number, () => Teleport.Request(f, way, Teleport.Kind.Approach)));
                    }
                }
                items.Add(new KeyValuePair<string, Action>("Teleport here", () => Teleport.Request(fx, fz, Teleport.Kind.Ground)));
                if (!Teleport.OnFoot)
                    items.Add(new KeyValuePair<string, Action>("Teleport here, in the air", () => Teleport.Request(fx, fz, Teleport.Kind.Air)));
            }
            if (Teleport.Pending) items.Add(new KeyValuePair<string, Action>("Cancel the teleport", () => Teleport.Cancel(null)));
            items.Add(new KeyValuePair<string, Action>("Center the map here", () =>
            {
                centerX = x;
                centerZ = z;
            }));

            float width = 270f * ui, row = 34f * ui, pad = 5f * ui, head = 26f * ui;
            float height = head + items.Count * row + 2f * pad;
            RectTransform panel = NewRect("panel", sheet);
            panel.anchorMin = panel.anchorMax = Vector2.zero;
            panel.pivot = new Vector2(screen.x + width > Screen.width ? 1f : 0f, screen.y - height < 0f ? 0f : 1f);
            panel.anchoredPosition = screen;
            panel.sizeDelta = new Vector2(width, height);
            panel.gameObject.AddComponent<Image>().color = new Color(0.09f, 0.1f, 0.13f, 0.97f);
            Outline edge = panel.gameObject.AddComponent<Outline>();
            edge.effectColor = new Color(1f, 1f, 1f, 0.25f);

            Text title = NewText("title", panel, Mathf.RoundToInt(13 * ui), TextAnchor.MiddleLeft);
            title.text = "x " + Km(x) + "   z " + Km(z) + (no != null ? "   (" + no + ")" : "");
            title.color = new Color(0.7f, 0.74f, 0.8f, 1f);
            MenuRow(title.rectTransform, pad, head, pad);
            for (int i = 0; i < items.Count; i++)
            {
                Action act = items[i].Value;
                RectTransform item = NewRect(items[i].Key, panel);
                MenuRow(item, pad + head + i * row, row, pad);
                Image back = item.gameObject.AddComponent<Image>();
                Button button = item.gameObject.AddComponent<Button>();
                button.targetGraphic = back;
                ColorBlock colors = button.colors;   // multiplies the image's white
                colors.normalColor = colors.selectedColor = Color.clear;
                colors.highlightedColor = new Color(0.22f, 0.42f, 0.72f, 1f);
                colors.pressedColor = new Color(0.16f, 0.32f, 0.56f, 1f);
                colors.fadeDuration = 0.05f;
                button.colors = colors;
                button.onClick.AddListener(() =>
                {
                    CloseMenu();
                    act();
                });
                Text t = NewText("text", item, Mathf.RoundToInt(16 * ui), TextAnchor.MiddleLeft);
                Stretch(t.rectTransform);
                t.rectTransform.offsetMin = new Vector2(10f * ui, 0f);
                t.text = items[i].Key;
            }
        }

        private static void MenuRow(RectTransform rt, float top, float height, float pad)
        {
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -top);
            rt.sizeDelta = new Vector2(-2f * pad, height);
        }

        internal static void CloseMenu()
        {
            if (menu != null) UnityEngine.Object.Destroy(menu);
            menu = null;
        }

        private static void BuildWaterLegend(float ui)
        {
            int n = WaterNames.Length, m = RunoffStops.Length;
            float row = 21f * ui;
            RectTransform panel = NewRect("water legend", root.transform);
            panel.anchorMin = panel.anchorMax = new Vector2(1f, 1f);
            panel.pivot = new Vector2(1f, 1f);
            panel.anchoredPosition = new Vector2(-12f, -12f) * ui;
            panel.sizeDelta = new Vector2(340f * ui, 128f * ui + (n + m + 1) * row);
            Image bg = panel.gameObject.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.08f, 0.82f);
            bg.raycastTarget = false;
            waterLegend = panel.gameObject;

            Text title = NewText("title", panel, Mathf.RoundToInt(15 * ui), TextAnchor.UpperLeft);
            RectTransform tt = title.rectTransform;
            tt.anchorMin = tt.anchorMax = new Vector2(0f, 1f);
            tt.pivot = new Vector2(0f, 1f);
            tt.anchoredPosition = new Vector2(12f, -10f) * ui;
            tt.sizeDelta = new Vector2(320f, 112f) * ui;
            title.text = "Water: rivers and lakes from the rain and the climate (zoomed out, only the larger rivers). Up close, the water " +
                         "carved into the generated blocks. The ground shows the runoff: the rain that does not evaporate and drains away.";

            for (int k = 0; k < n + 1 + m; k++)
            {
                float y = -124f * ui - k * row;
                bool isRunoff = k > n;
                if (k == n)
                {
                    Text h = NewText("runoff title", panel, Mathf.RoundToInt(14 * ui), TextAnchor.MiddleLeft);
                    RectTransform hr = h.rectTransform;
                    hr.anchorMin = hr.anchorMax = new Vector2(0f, 1f);
                    hr.pivot = new Vector2(0f, 1f);
                    hr.anchoredPosition = new Vector2(12f * ui, y);
                    hr.sizeDelta = new Vector2(310f * ui, row);
                    h.text = "Runoff (mm a year):";
                    continue;
                }
                int i = isRunoff ? k - n - 1 : k;
                RectTransform sw = NewRect("swatch", panel);
                sw.anchorMin = sw.anchorMax = new Vector2(0f, 1f);
                sw.pivot = new Vector2(0f, 1f);
                sw.anchoredPosition = new Vector2(12f * ui, y - (isRunoff ? 0f : 6f * ui));
                sw.sizeDelta = new Vector2(30f * ui, isRunoff ? row - 2f * ui : (i < 3 ? 6f * ui : row - 6f * ui));
                Image s = sw.gameObject.AddComponent<Image>();
                s.color = isRunoff ? RunoffColours[i] : WaterColours[i];
                s.raycastTarget = false;
                Text t = NewText("label", panel, Mathf.RoundToInt(14 * ui), TextAnchor.MiddleLeft);
                RectTransform tr = t.rectTransform;
                tr.anchorMin = tr.anchorMax = new Vector2(0f, 1f);
                tr.pivot = new Vector2(0f, 1f);
                tr.anchoredPosition = new Vector2(52f * ui, y);
                tr.sizeDelta = new Vector2(280f * ui, row);
                t.text = isRunoff
                    ? (i == m - 1 ? RunoffStops[i].ToString(CultureInfo.InvariantCulture) + " and more"
                                  : RunoffStops[i].ToString(CultureInfo.InvariantCulture) + " to " + RunoffStops[i + 1].ToString(CultureInfo.InvariantCulture))
                    : WaterNames[i];
            }
            waterLegend.SetActive(false);
        }

        private static void BuildBasinLegend(float ui)
        {
            string[] names = { "Divide between two basins", "Basins too small for their own colour at this zoom", "Not computed yet (zoom in)" };
            Color32[] colours = { new Color32(28, 28, 34, 255), new Color32(226, 220, 204, 255), new Color32(176, 174, 168, 255) };
            float row = 21f * ui;
            RectTransform panel = NewRect("basin legend", root.transform);
            panel.anchorMin = panel.anchorMax = new Vector2(1f, 1f);
            panel.pivot = new Vector2(1f, 1f);
            panel.anchoredPosition = new Vector2(-12f, -12f) * ui;
            panel.sizeDelta = new Vector2(360f * ui, 128f * ui + names.Length * row);
            Image bg = panel.gameObject.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.08f, 0.82f);
            bg.raycastTarget = false;
            basinLegend = panel.gameObject;

            Text title = NewText("title", panel, Mathf.RoundToInt(15 * ui), TextAnchor.UpperLeft);
            RectTransform tt = title.rectTransform;
            tt.anchorMin = tt.anchorMax = new Vector2(0f, 1f);
            tt.pivot = new Vector2(0f, 1f);
            tt.anchoredPosition = new Vector2(12f, -10f) * ui;
            tt.sizeDelta = new Vector2(340f, 112f) * ui;
            title.text = "Basins: each colour is the land whose water ends at the same place, a river mouth or a closed lake. " +
                         "Point at one to read its size. The larger rivers are drawn over it.";

            for (int i = 0; i < names.Length; i++)
            {
                float y = -120f * ui - i * row;
                RectTransform sw = NewRect("swatch", panel);
                sw.anchorMin = sw.anchorMax = new Vector2(0f, 1f);
                sw.pivot = new Vector2(0f, 1f);
                sw.anchoredPosition = new Vector2(12f * ui, y - (i == 0 ? 8f * ui : 0f));
                sw.sizeDelta = new Vector2(30f * ui, i == 0 ? 3f * ui : row - 2f * ui);
                Image s = sw.gameObject.AddComponent<Image>();
                s.color = colours[i];
                s.raycastTarget = false;
                Text t = NewText("label", panel, Mathf.RoundToInt(13 * ui), TextAnchor.MiddleLeft);
                RectTransform tr = t.rectTransform;
                tr.anchorMin = tr.anchorMax = new Vector2(0f, 1f);
                tr.pivot = new Vector2(0f, 1f);
                tr.anchoredPosition = new Vector2(52f * ui, y);
                tr.sizeDelta = new Vector2(300f * ui, row);
                t.text = names[i];
            }
            basinLegend.SetActive(false);
        }

        private static void BuildGeologyLegend(float ui)
        {
            geologyLegend = ClassLegend(ui, "geology legend", "Geology: the rock at the surface (GLiM classes), placed by the plates, the height and the rain " +
                                        "as on the Earth. Zoomed out, small units are left out; zoomed in, steep ground shows the bedrock under loose sediments.",
                                        GeologyNames, GeologyColours);
        }

        // A panel with a text and a coloured square and a name for each class.
        private static GameObject ClassLegend(float ui, string id, string text, string[] names, Color32[] colours)
        {
            int n = names.Length;
            float row = 21f * ui;
            RectTransform panel = NewRect(id, root.transform);
            panel.anchorMin = panel.anchorMax = new Vector2(1f, 1f);
            panel.pivot = new Vector2(1f, 1f);
            panel.anchoredPosition = new Vector2(-12f, -12f) * ui;
            panel.sizeDelta = new Vector2(320f * ui, 122f * ui + n * row);
            Image bg = panel.gameObject.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.08f, 0.82f);
            bg.raycastTarget = false;
            Text title = NewText("title", panel, Mathf.RoundToInt(15 * ui), TextAnchor.UpperLeft);
            RectTransform tt = title.rectTransform;
            tt.anchorMin = tt.anchorMax = new Vector2(0f, 1f);
            tt.pivot = new Vector2(0f, 1f);
            tt.anchoredPosition = new Vector2(12f, -10f) * ui;
            tt.sizeDelta = new Vector2(300f, 106f) * ui;
            title.text = text;

            for (int i = 0; i < n; i++)
            {
                float y = -118f * ui - i * row;
                RectTransform sw = NewRect("swatch", panel);
                sw.anchorMin = sw.anchorMax = new Vector2(0f, 1f);
                sw.pivot = new Vector2(0f, 1f);
                sw.anchoredPosition = new Vector2(12f * ui, y);
                sw.sizeDelta = new Vector2(30f * ui, row - 2f * ui);
                Image s = sw.gameObject.AddComponent<Image>();
                s.color = colours[i];
                s.raycastTarget = false;
                Text t = NewText("label", panel, Mathf.RoundToInt(14 * ui), TextAnchor.MiddleLeft);
                RectTransform tr = t.rectTransform;
                tr.anchorMin = tr.anchorMax = new Vector2(0f, 1f);
                tr.pivot = new Vector2(0f, 1f);
                tr.anchoredPosition = new Vector2(52f * ui, y);
                tr.sizeDelta = new Vector2(250f * ui, row);
                t.text = names[i];
            }
            panel.gameObject.SetActive(false);
            return panel.gameObject;
        }

        private static void BuildInputLegend(float ui)
        {
            int n = InputBounds.Length;
            float row = 19f * ui;
            RectTransform panel = NewRect("input legend", root.transform);
            panel.anchorMin = panel.anchorMax = new Vector2(1f, 1f);
            panel.pivot = new Vector2(1f, 1f);
            panel.anchoredPosition = new Vector2(-12f, -12f) * ui;
            panel.sizeDelta = new Vector2(300f * ui, 104f * ui + n * row);
            Image bg = panel.gameObject.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.08f, 0.82f);
            bg.raycastTarget = false;
            inputLegend = panel.gameObject;

            Text title = NewText("title", panel, Mathf.RoundToInt(15 * ui), TextAnchor.UpperLeft);
            RectTransform tt = title.rectTransform;
            tt.anchorMin = tt.anchorMax = new Vector2(0f, 1f);
            tt.pivot = new Vector2(0f, 1f);
            tt.anchoredPosition = new Vector2(12f, -10f) * ui;
            tt.sizeDelta = new Vector2(280f, 86f) * ui;
            title.text = "Model input: the elevation channel the coarse model is conditioned on, one value per " +
                         (256.0 * spacing / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) +
                         " km cell (from the plates, before the model and the vertical exaggeration).";

            for (int i = n - 1; i >= 0; i--)
            {
                float y = -100f * ui - (n - 1 - i) * row;
                RectTransform sw = NewRect("swatch", panel);
                sw.anchorMin = sw.anchorMax = new Vector2(0f, 1f);
                sw.pivot = new Vector2(0f, 1f);
                sw.anchoredPosition = new Vector2(12f * ui, y);
                sw.sizeDelta = new Vector2(30f * ui, row);
                Image s = sw.gameObject.AddComponent<Image>();
                s.color = InputColours[i];
                s.raycastTarget = false;
                Text t = NewText("label", panel, Mathf.RoundToInt(14 * ui), TextAnchor.MiddleLeft);
                RectTransform tr = t.rectTransform;
                tr.anchorMin = tr.anchorMax = new Vector2(0f, 1f);
                tr.pivot = new Vector2(0f, 1f);
                tr.anchoredPosition = new Vector2(52f * ui, y);
                tr.sizeDelta = new Vector2(230f * ui, row);
                t.text = i == 0 ? "below " + InputBounds[1].ToString(CultureInfo.InvariantCulture) + " m"
                       : i == n - 1 ? "above " + InputBounds[i].ToString(CultureInfo.InvariantCulture) + " m"
                       : InputBounds[i].ToString(CultureInfo.InvariantCulture) + " to " + InputBounds[i + 1].ToString(CultureInfo.InvariantCulture) + " m";
            }
            inputLegend.SetActive(false);
        }

        private static void BuildLegend(float ui)
        {
            RectTransform panel = NewRect("plates legend", root.transform);
            panel.anchorMin = panel.anchorMax = new Vector2(1f, 1f);
            panel.pivot = new Vector2(1f, 1f);
            panel.anchoredPosition = new Vector2(-12f, -12f) * ui;
            panel.sizeDelta = new Vector2(300f, 196f) * ui;
            Image bg = panel.gameObject.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.08f, 0.82f);
            bg.raycastTarget = false;
            legend = panel.gameObject;

            string[] labels =
            {
                "Convergent border (mountains, trenches)", "Divergent border (rifts, ridges)", "Transform border",
                "Continental plate (warm colours)", "Oceanic plate (cool colours)", "Arrow: plate motion",
            };
            Color[] colours =
            {
                new Color32(225, 45, 40, 255), new Color32(40, 205, 235, 255), new Color32(250, 205, 45, 255),
                new Color32(255, 170, 60, 255), new Color32(90, 160, 255, 255), Color.white,
            };
            for (int i = 0; i < labels.Length; i++)
            {
                float y = -14f * ui - i * 29f * ui;
                RectTransform sw = NewRect("swatch", panel);
                sw.anchorMin = sw.anchorMax = new Vector2(0f, 1f);
                sw.pivot = new Vector2(0f, 1f);
                sw.anchoredPosition = new Vector2(12f * ui, y - 6f * ui);
                sw.sizeDelta = new Vector2(26f, i < 3 ? 6f : 12f) * ui;
                Image s = sw.gameObject.AddComponent<Image>();
                s.color = colours[i];
                s.raycastTarget = false;
                Text t = NewText("label", panel, Mathf.RoundToInt(15 * ui), TextAnchor.UpperLeft);
                RectTransform tr = t.rectTransform;
                tr.anchorMin = tr.anchorMax = new Vector2(0f, 1f);
                tr.pivot = new Vector2(0f, 1f);
                tr.anchoredPosition = new Vector2(48f * ui, y);
                tr.sizeDelta = new Vector2(250f, 26f) * ui;
                t.text = labels[i];
            }
            legend.SetActive(false);
        }

        private static Image MakeButton(string label, Vector2 topLeft, Vector2 size, float ui, Action onClick)
        {
            RectTransform rt = NewRect(label, root.transform);
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = topLeft;
            rt.sizeDelta = size;
            Image image = rt.gameObject.AddComponent<Image>();
            image.color = new Color(0.12f, 0.14f, 0.18f, 0.9f);
            Button button = rt.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(() => onClick());
            Text t = NewText("text", rt, Mathf.RoundToInt(17 * ui), TextAnchor.MiddleCenter);
            Stretch(t.rectTransform);
            t.text = label;
            return image;
        }

        private static Text MakeText(string name, Vector2 bottomLeft, Vector2 size, int fontSize, TextAnchor anchor)
        {
            Text t = NewText(name, root.transform, fontSize, anchor);
            RectTransform rt = t.rectTransform;
            rt.anchorMin = rt.anchorMax = Vector2.zero;
            rt.pivot = Vector2.zero;
            rt.anchoredPosition = bottomLeft;
            rt.sizeDelta = size;
            return t;
        }

        private static Text NewText(string name, Transform parent, int fontSize, TextAnchor anchor)
        {
            RectTransform rt = NewRect(name, parent);
            Text t = rt.gameObject.AddComponent<Text>();
            t.font = GetFont();
            t.fontSize = fontSize;
            t.alignment = anchor;
            t.color = Color.white;
            t.raycastTarget = false;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            Outline outline = rt.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.8f);
            return t;
        }

        private static Font GetFont()
        {
            if (font != null) return font;
            foreach (string name in new[] { "LegacyRuntime.ttf", "Arial.ttf" })
            {
                try
                {
                    font = Resources.GetBuiltinResource<Font>(name);
                }
                catch (Exception)
                {
                    font = null;
                }
                if (font != null) break;
            }
            return font;
        }

        private static RectTransform NewRect(string name, Transform parent)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return (RectTransform)go.transform;
        }

        private static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        // A white arrow with a dark edge, pointing up (north when the aircraft heads north).
        private static Texture2D ArrowTexture()
        {
            if (arrowTexture != null) return arrowTexture;
            const int n = 64;
            arrowTexture = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "TD map arrow", wrapMode = TextureWrapMode.Clamp };
            Color32[] px = new Color32[n * n];
            Vector2 tip = new Vector2(32f, 60f), left = new Vector2(8f, 4f), right = new Vector2(56f, 4f), notch = new Vector2(32f, 18f);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
                    bool inside = InTriangle(p, tip, left, notch) || InTriangle(p, tip, notch, right);
                    bool edge = !inside && (Near(p, tip, left, notch) || Near(p, tip, notch, right));
                    px[y * n + x] = inside ? new Color32(255, 80, 40, 255) : edge ? new Color32(255, 255, 255, 255) : new Color32(0, 0, 0, 0);
                }
            arrowTexture.SetPixels32(px);
            arrowTexture.Apply(false, true);
            return arrowTexture;
        }

        private static bool InTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = Cross(p, a, b), d2 = Cross(p, b, c), d3 = Cross(p, c, a);
            bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
            return !(neg && pos);
        }

        private static bool Near(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            for (int dy = -3; dy <= 3; dy++)
                for (int dx = -3; dx <= 3; dx++)
                    if (dx * dx + dy * dy <= 9 && InTriangle(p + new Vector2(dx, dy), a, b, c)) return true;
            return false;
        }

        private static float Cross(Vector2 p, Vector2 a, Vector2 b)
        {
            return (p.x - b.x) * (a.y - b.y) - (a.x - b.x) * (p.y - b.y);
        }
    }

    // On the map's background: drags pan, the wheel zooms around the cursor, a double click zooms in. Being on top of the game's UI,
    // it also keeps these events from the game camera while the map is open.
    internal sealed class MapInput : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler, IScrollHandler, IPointerClickHandler,
        IPointerDownHandler
    {
        public void OnBeginDrag(PointerEventData eventData)
        {
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Right) MapOverlay.Pan(eventData.delta);
        }

        public void OnEndDrag(PointerEventData eventData)
        {
        }

        public void OnScroll(PointerEventData eventData)
        {
            MapOverlay.Scroll(eventData.position, eventData.scrollDelta.y);
        }

        public void OnPointerDown(PointerEventData eventData)
        {
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.dragging) return;
            if (eventData.button == PointerEventData.InputButton.Right) MapOverlay.OpenMenu(eventData.position);
            else if (eventData.button == PointerEventData.InputButton.Left && eventData.clickCount == 2) MapOverlay.Zoom(eventData.position, 0.5);
        }
    }

    // Under the open right-click menu: a click elsewhere closes it (a right click opens it there), the wheel closes it and zooms.
    internal sealed class MapMenuSheet : MonoBehaviour, IPointerDownHandler, IPointerClickHandler, IScrollHandler, IDragHandler
    {
        public void OnPointerDown(PointerEventData eventData)
        {
            if (eventData.button == PointerEventData.InputButton.Left) MapOverlay.CloseMenu();
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.button == PointerEventData.InputButton.Right) MapOverlay.OpenMenu(eventData.position);
        }

        public void OnScroll(PointerEventData eventData)
        {
            MapOverlay.CloseMenu();
            MapOverlay.Scroll(eventData.position, eventData.scrollDelta.y);
        }

        public void OnDrag(PointerEventData eventData)
        {
        }
    }
}
