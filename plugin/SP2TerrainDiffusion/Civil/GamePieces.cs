using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Scripts.Environment;
using Assets.Scripts.Flight.WorldObjects.Structures;
using SP2TerrainDiffusion.Ground;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // Buildings and airport equipment out of the prefabs of the game's islands, made fit to stand anywhere: a piece is copied without the rest of its
    // island and loses the scripts that belong to the island or the network. Nothing is loaded here: the caller hands over the prefab.
    internal static class GamePieces
    {
        public sealed class Piece
        {
            public string Name, Path, Child;
            public float Sink;      // metres of it that belong under the ground (foundations)

            public Piece(string name, string path, string child = "", float sink = 0f)
            {
                Name = name;
                Path = path;
                Child = child;
                Sink = sink;
            }
        }

        private const string Spn = "Flight/Locations/SPN/", Things = "Flight/WorldObjects/Structures/";

        // Every candidate for the airports (docs/CIVILIZATION.md), by use.
        public static readonly Piece[] All =
        {
            new Piece("Windsock", Things + "Windsock"),
            new Piece("Approach lights (PAPI)", Things + "PapiLightArray"),
            new Piece("Radar", Spn + "Driftwood/Kunimitsu", "Radar"),
            new Piece("Fuel pumps", Spn + "Daland/Daland", "Fuel_Station"),
            new Piece("Fuel tank, round", Spn + "TPE/Bannock", "Bannock Depot/FuelTank (2)"),
            new Piece("Fuel tank, long", Spn + "Cochran/Cochran", "Depot/RunwayCochranFuelTank1", 0.5f),
            new Piece("Guard house", Spn + "Coughinton/Coughinton", "GuardHouse", 0.3f),
            new Piece("Lookout", Spn + "POIs/POIs Middleton", "Firewatch Towers/Short 1", 0.7f),
            new Piece("Cabin", Spn + "POIs/LighthouseCabin", "", 1.5f),
            new Piece("Store", Spn + "POIs/LighthouseStorage", "", 2.5f),
            new Piece("Barracks", Things + "RunwayTarpley", "Barracks"),

            new Piece("Small hangar", Spn + "Daland/HangarA"),
            new Piece("Old hangar (WW2)", "Flight/Locations/Krakabloa/WW2Base", "WW2_Hangar2"),
            new Piece("Museum hangar", Spn + "NewYoke/SP1 Museum", "HangarTarpley2"),
            new Piece("Aircraft shelter", Spn + "TPE/AircraftShelter", "", 2f),
            new Piece("Rescue hangar", Spn + "TPE/Bannock", "Bannock HeliSAR/SARHangar"),
            new Piece("Large hangar", Spn + "Shepard/Shepard", "RunwayShepardHangarLarge"),
            new Piece("Large hangar, open", "Flight/Locations/Krakabloa/AirforceBaseBuildings", "Hangar_2", 4.85f),   // its floor is the top of a 4.9 m block
            new Piece("Fire station", Spn + "Shepard/Shepard", "RunwayShepardFireStation"),
            new Piece("Row of hangars", Spn + "Driftwood/Kunimitsu", "Kunimitsu Hangars"),

            new Piece("Tower, 33 m", Spn + "TPE/Bannock", "Bannock Military/Bannock ATC Tower"),
            new Piece("Tower, 36 m", "Flight/Locations/Krakabloa/AirforceBaseBuildings", "AirTrafficControlTower"),
            new Piece("Tower, 81 m", Spn + "Cochran/ATC_Intact", "", 0.3f),
            new Piece("Terminal", Spn + "Shepard/Shepard", "ShepardTerminal", 1f),
        };

        // Scripts of the game that work on their own; every other one goes.
        private static readonly HashSet<string> Kept = new HashSet<string>
        {
            "LuxuryHangarDoorScript", "WindSock", "StructureRotatorScript", "EnableEmissionAtNightScript", "BuildingScript",
        };

        private static readonly FieldInfo DoorTargets = Private(typeof(NetworkTriggerStateScript), "_targets"), DoorDelay = Private(typeof(NetworkTriggerStateScript), "_closeDelay");

        private static FieldInfo Private(Type type, string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

        public static Transform Find(GameObject prefab, string child) => child.Length == 0 ? prefab.transform : prefab.transform.Find(child);

        // A copy under `parent`, which must be switched off: the scripts to be removed never start. It stands on its lowest point, its middle at the
        // parent's origin and without the turn it had on its island. `size` = its extent in metres, `notes` = what had to be changed.
        public static GameObject Copy(Transform from, Transform parent, float sink, out Vector3 size, List<string> notes)
        {
            if (parent.gameObject.activeInHierarchy) throw new InvalidOperationException("the parent is switched on");
            GameObject go = UnityEngine.Object.Instantiate(from.gameObject, parent);
            go.name = from.name;
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Upright(from.rotation);
            go.transform.localScale = from.lossyScale;
            go.SetActive(true);

            Strip(go, notes);
            int other = 0;
            foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
                if (!c.isTrigger && (c.gameObject.layer == 0 || c.gameObject.layer == 11))   // not looked at by the game when it sets an aircraft down
                {
                    c.gameObject.layer = StructureLayer;
                    other++;
                }
            if (other > 0) notes.Add(other + " collider(s) moved to the structures' layer");
            foreach (Rigidbody body in go.GetComponentsInChildren<Rigidbody>(true)) body.isKinematic = true;

            Bounds b;
            if (!Measure(go.transform, parent, out b))
            {
                size = Vector3.zero;
                notes.Add("NOTHING TO SEE");
                return go;
            }
            size = b.size;
            go.transform.localPosition = new Vector3(-b.center.x, -b.min.y - sink, -b.center.z);
            return go;
        }

        public const int StructureLayer = 23, RoadLayer = 12;   // of the game's airports

        // The rotation without its part about the vertical (models drawn lying down stay upright).
        private static Quaternion Upright(Quaternion q)
        {
            float n = Mathf.Sqrt(q.y * q.y + q.w * q.w);
            return n < 1e-3f ? q : Quaternion.Inverse(new Quaternion(0f, q.y / n, 0f, q.w / n)) * q;
        }

        private static void Strip(GameObject go, List<string> notes)
        {
            Dictionary<string, int> gone = new Dictionary<string, int>();
            foreach (NetworkTriggerStateScript door in go.GetComponentsInChildren<NetworkTriggerStateScript>(true))
            {
                MonoBehaviour[] targets = DoorTargets != null ? DoorTargets.GetValue(door) as MonoBehaviour[] : null;
                targets = targets?.Where(t => t != null && t is INetworkTriggerStateTarget && Kept.Contains(t.GetType().Name)).ToArray();
                if (targets == null || targets.Length == 0) continue;
                HangarDoor ours = door.gameObject.AddComponent<HangarDoor>();
                ours.Doors = targets;
                ours.Building = go.transform;
                if (DoorDelay != null) ours.CloseDelay = (float)DoorDelay.GetValue(door);
                gone.TryGetValue("doors made ours", out int d);
                gone["doors made ours"] = d + 1;
            }
            // Twice: a script another one requires can only go after it.
            for (int turn = 0; turn < 2; turn++)
                foreach (MonoBehaviour s in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (s == null || s is HangarDoor) continue;
                    Type t = s.GetType();
                    if (t.Assembly != typeof(BuildingScript).Assembly || Kept.Contains(t.Name)) continue;
                    if (turn == 0 && go.GetComponentsInChildren<MonoBehaviour>(true).Any(o => o != null && o != s && o.gameObject == s.gameObject && Requires(o.GetType(), t))) continue;
                    UnityEngine.Object.DestroyImmediate(s);
                    gone.TryGetValue(t.Name, out int n);
                    gone[t.Name] = n + 1;
                }
            if (gone.Count > 0) notes.Add("without " + string.Join(", ", gone.Select(g => g.Key + (g.Value > 1 ? " x" + g.Value : ""))).Replace("without doors", "doors"));
        }

        private static bool Requires(Type who, Type what)
        {
            return who.GetCustomAttributes(typeof(RequireComponent), true).Cast<RequireComponent>().Any(r =>
                new[] { r.m_Type0, r.m_Type1, r.m_Type2 }.Any(t => t != null && t.IsAssignableFrom(what)));
        }

        // Extent of what is drawn, in the axes of `within`.
        public static bool Measure(Transform of, Transform within, out Bounds bounds)
        {
            bounds = new Bounds();
            bool any = false;
            foreach (Renderer r in of.GetComponentsInChildren<Renderer>(true))
            {
                if (!r.enabled || !Shown(r.transform, of)) continue;
                MeshFilter f = r.GetComponent<MeshFilter>();
                Mesh mesh = r is SkinnedMeshRenderer s ? s.sharedMesh : f != null ? f.sharedMesh : null;
                if (mesh == null) continue;
                Matrix4x4 m = within.worldToLocalMatrix * r.transform.localToWorldMatrix;
                Bounds b = mesh.bounds;
                for (int k = 0; k < 8; k++)
                {
                    Vector3 p = m.MultiplyPoint3x4(b.center + Vector3.Scale(b.extents, new Vector3((k & 1) * 2 - 1, (k & 2) - 1, (k & 4) / 2 - 1)));
                    if (any) bounds.Encapsulate(p);
                    else bounds = new Bounds(p, Vector3.zero);
                    any = true;
                }
            }
            return any;
        }

        private static bool Shown(Transform t, Transform top)
        {
            for (; t != null; t = t.parent)
            {
                if (!t.gameObject.activeSelf) return false;
                if (t == top) return true;
            }
            return true;
        }

        // ---- materials ----------------------------------------------------------------------------------------------------------------

        private static readonly Dictionary<Material, Material> mended = new Dictionary<Material, Material>();

        public static bool Draws(Material m)
        {
            return m != null && m.shader != null && m.shader.isSupported && m.shader.name != "Hidden/InternalErrorShader" && m.shader.name != "Standard" &&
                   !m.shader.name.StartsWith("Legacy Shaders/", StringComparison.Ordinal);
        }

        // Materials that can't be drawn here get their colour and picture on a copy of `plain` (a material of the game that works). Returns their names.
        public static List<string> Mend(GameObject go, Material plain)
        {
            List<string> bad = new List<string>();
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (r is ParticleSystemRenderer || !r.enabled) continue;
                Material[] m = r.sharedMaterials;
                bool changed = false;
                for (int k = 0; k < m.Length; k++)
                {
                    if (Draws(m[k])) continue;
                    if (m[k] == null)
                    {
                        MeshFilter f = r.GetComponent<MeshFilter>();
                        if (f != null && f.sharedMesh != null && k < f.sharedMesh.subMeshCount) bad.Add(r.name + ": no material " + k);
                        continue;
                    }
                    string name = m[k].name + " <" + (m[k].shader != null ? m[k].shader.name : "no shader") + ">";
                    if (!bad.Contains(name)) bad.Add(name);
                    if (plain == null) continue;
                    if (!mended.TryGetValue(m[k], out Material fixedOne) || fixedOne == null) mended[m[k]] = fixedOne = Repaint(plain, m[k]);
                    m[k] = fixedOne;
                    changed = true;
                }
                if (changed) r.sharedMaterials = m;
            }
            return bad;
        }

        private static Material Repaint(Material plain, Material old)
        {
            Material to = new Material(plain) { name = old.name + " (SP2TD)" };
            foreach (string t in new[] { "_BaseMap", "_MainTex" })
                if (old.HasProperty(t) && old.GetTexture(t) != null)
                {
                    to.SetTexture("_BaseMap", old.GetTexture(t));
                    to.SetTextureScale("_BaseMap", old.GetTextureScale(t));
                    break;
                }
            foreach (string c in new[] { "_BaseColor", "_Color" })
                if (old.HasProperty(c))
                {
                    to.SetColor("_BaseColor", old.GetColor(c));
                    break;
                }
            return to;
        }

        public static void Forget()
        {
            foreach (Material m in mended.Values)
                if (m != null) UnityEngine.Object.Destroy(m);
            mended.Clear();
        }

        // The game's ground picture on a plain material (no mirror in it); the caller's to destroy.
        public static Material Earth(Material from, string layer)
        {
            TerrainLayer l = TerrainLook.Layers?.FirstOrDefault(t => t.name.IndexOf(layer, StringComparison.OrdinalIgnoreCase) >= 0);
            if (from == null || l == null || l.diffuseTexture == null)
            {
                Log.Info("[SHOW] no ground picture " + layer + "; there are: " + (TerrainLook.Layers != null ? string.Join(", ", TerrainLook.Layers.Select(t => t.name)) : "none"));
                return null;
            }
            Material m = new Material(from) { name = "SP2TD " + layer };
            m.SetTexture("_BaseMap", l.diffuseTexture);
            if (l.normalMapTexture != null) m.SetTexture("_BumpMap", l.normalMapTexture);
            m.SetTexture("_OcclusionMap", null);
            m.SetColor("_BaseColor", Color.white);
            m.SetFloat("_Smoothness", 0f);
            return m;
        }

        // The first material of that name in a prefab.
        public static Material MaterialOf(GameObject prefab, string name)
        {
            return prefab == null ? null : prefab.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).FirstOrDefault(m => m != null && m.name == name);
        }

        // ---- the game's building maker --------------------------------------------------------------------------------------------------

        public const string StylesPath = Spn + "Vetusta/Vetusta Apartments";

        public static List<BuildingStyle> Styles(GameObject prefab)
        {
            return prefab == null ? new List<BuildingStyle>() : prefab.GetComponentsInChildren<BuildingScript>(true).Select(b => b.BuildingStyle).Where(s => s != null).Distinct()
                .OrderBy(s => s.name, StringComparer.Ordinal).ToList();
        }

        // A building of the game's BuildingScript: columns and floors of windows in a style. Built by the script itself when it is switched on.
        public static GameObject Building(BuildingStyle style, int columnsX, int columnsZ, int floors, Transform parent, Transform varied)
        {
            GameObject go = new GameObject(style.name);
            go.transform.SetParent(parent, false);
            go.layer = StructureLayer;
            BuildingScript b = go.AddComponent<BuildingScript>();
            Set(b, "_buildingStyle", style);
            Set(b, "_root", varied);             // its place under this one picks which windows are lit
            Set(b, "_numFloors", floors);
            Set(b, "_numColumnsX", columnsX);
            Set(b, "_numColumnsZ", columnsZ);
            foreach (string side in new[] { "_windowsFront", "_windowsRight", "_windowsBack", "_windowsLeft" }) Set(b, side, true);
            return go;
        }

        // A house: the style's walls, one or two floors, under a hipped roof with eaves. The copy of the style is the caller's to destroy.
        public static BuildingStyle HouseStyle(BuildingStyle from, float tile, float floor, int columnsZ, float pitch)
        {
            BuildingStyle s = UnityEngine.Object.Instantiate(from);
            s.name = s.StyleName = "House " + from.name;
            s.TileWidth = tile;
            s.TileHeight = floor;
            s.StreetLevelHeight = floor;
            s.StreetLevelMaterial = from.FacadeMaterial;
            float half = columnsZ * tile / 2f - 0.05f;
            s.RoofProfile = new[] { new Vector2(0f, 0f), new Vector2(-0.5f, -0.1f), new Vector2(half, half * pitch) };
            return s;
        }

        private static void Set(BuildingScript b, string field, object value)
        {
            FieldInfo f = Private(typeof(BuildingScript), field);
            if (f == null) throw new MissingFieldException("BuildingScript." + field);
            f.SetValue(b, value);
        }
    }
}
