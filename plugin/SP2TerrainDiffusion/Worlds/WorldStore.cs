using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SP2TerrainDiffusion.Worlds
{
    // The saved worlds and which one FLY loads. Layout on disk:
    //   <DataRoot>\state.json                 { "currentWorld": "vanilla" | "<id>" }
    //   <DataRoot>\worlds\<id>\world.json     one WorldDefinition
    //   <DataRoot>\worlds\<id>\...            that world's caches (later phases)
    // DataRoot = BepInEx\TerrainDiffusion unless the config says otherwise.
    internal static class WorldStore
    {
        public const string VanillaId = "vanilla";
        private const string WorldFile = "world.json";

        private static readonly List<WorldDefinition> worlds = new List<WorldDefinition>();
        private static string currentId = VanillaId;
        private static readonly System.Random random = new System.Random();

        // Bumped on every change, so open dialogs and the menu label know to refresh.
        public static int Version { get; private set; }

        public static IReadOnlyList<WorldDefinition> Worlds
        {
            get { return worlds; }
        }

        public static string DataRoot
        {
            get
            {
                string configured = Plugin.DataFolder != null ? Plugin.DataFolder.Value : "";
                return string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(BepInEx.Paths.BepInExRootPath, "TerrainDiffusion")
                    : configured.Trim();
            }
        }

        public static string WorldsFolder
        {
            get { return Path.Combine(DataRoot, "worlds"); }
        }

        private static string StatePath
        {
            get { return Path.Combine(DataRoot, "state.json"); }
        }

        public static string FolderOf(string id)
        {
            return Path.Combine(WorldsFolder, id);
        }

        // null = Vanilla.
        public static WorldDefinition Current
        {
            get { return Get(currentId); }
        }

        public static string CurrentId
        {
            get { return currentId; }
        }

        public static WorldDefinition Get(string id)
        {
            if (string.IsNullOrEmpty(id) || id == VanillaId) return null;
            return worlds.FirstOrDefault(w => w.Id == id);
        }

        public static string CurrentDisplayName()
        {
            WorldDefinition w = Current;
            return w == null ? "Vanilla" : w.Name + " (" + w.ModeText + ")";
        }

        // ---- Loading ------------------------------------------------------------

        public static void Load()
        {
            worlds.Clear();
            try
            {
                Directory.CreateDirectory(WorldsFolder);
                foreach (string dir in Directory.GetDirectories(WorldsFolder))
                {
                    string file = Path.Combine(dir, WorldFile);
                    if (!File.Exists(file)) continue;
                    try
                    {
                        WorldDefinition w = WorldDefinition.FromJson(MiniJson.Parse(File.ReadAllText(file, Encoding.UTF8)));
                        w.Id = Path.GetFileName(dir);   // the folder is the truth, whatever the file says
                        worlds.Add(w);
                    }
                    catch (Exception e)
                    {
                        Log.Warn("[WORLDS] skipped " + file + ": " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error("[WORLDS] couldn't read the worlds folder " + WorldsFolder + ": " + e.Message);
            }
            worlds.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));

            currentId = VanillaId;
            try
            {
                if (File.Exists(StatePath))
                {
                    string id = MiniJson.Str(MiniJson.Parse(File.ReadAllText(StatePath, Encoding.UTF8)), "currentWorld", VanillaId);
                    if (id == VanillaId || Get(id) != null) currentId = id;
                    else Log.Warn("[WORLDS] the last used world '" + id + "' no longer exists: FLY loads Vanilla");
                }
            }
            catch (Exception e)
            {
                Log.Warn("[WORLDS] couldn't read " + StatePath + ": " + e.Message);
            }

            Version++;
            Log.Info("[WORLDS] " + worlds.Count + " world(s) loaded from " + WorldsFolder);
        }

        // ---- Changes ------------------------------------------------------------

        // A new world with defaults, a random seed and a free name. Not saved until Save().
        public static WorldDefinition CreateDraft()
        {
            WorldDefinition w = new WorldDefinition();
            w.Seed = RandomSeed();
            int n = 1;
            while (worlds.Any(x => string.Equals(x.Name, "New World " + n, StringComparison.CurrentCultureIgnoreCase))) n++;
            w.Name = "New World " + n;
            return w;
        }

        public static int RandomSeed()
        {
            lock (random) return random.Next(1, int.MaxValue);
        }

        // Saves a new or edited world. Returns false (and logs) if the file could not be written.
        public static bool Save(WorldDefinition world)
        {
            world.ClampAll();
            bool isNew = string.IsNullOrEmpty(world.Id) || Get(world.Id) == null;
            if (string.IsNullOrEmpty(world.Id)) world.Id = NewId(world.Name);
            if (string.IsNullOrEmpty(world.CreatedUtc)) world.CreatedUtc = Now();

            WorldDefinition old = Get(world.Id);
            try
            {
                string dir = FolderOf(world.Id);
                Directory.CreateDirectory(dir);
                WriteAtomic(Path.Combine(dir, WorldFile), Json.Write(world.ToJson()));
            }
            catch (Exception e)
            {
                Log.Error("[WORLDS] couldn't save world '" + world.Name + "': " + e.Message);
                return false;
            }

            if (old != null) worlds.Remove(old);
            worlds.Add(world.Clone());
            worlds.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            Version++;

            if (isNew)
                Log.Info("[WORLDS] created '" + world.Name + "' seed " + world.Seed + " mode " + world.Mode + " (" + world.Id + ")");
            else if (old != null && old.GenerationKey() != world.GenerationKey())
                Log.Info("[WORLDS] saved '" + world.Name + "': generation settings changed (its terrain cache will be rebuilt)");
            else
                Log.Info("[WORLDS] saved '" + world.Name + "'");
            return true;
        }

        // Which world FLY loads from now on. Saved at once, so it survives a restart.
        public static void SetCurrent(string id)
        {
            if (id != VanillaId && Get(id) == null)
            {
                Log.Warn("[WORLDS] can't select unknown world '" + id + "'");
                return;
            }
            currentId = id;
            Version++;
            SaveState();
            Log.Info("[WORLDS] FLY now loads: " + CurrentDisplayName());
        }

        // Records that the world is being played (shown in the list).
        public static void MarkPlayed(string id)
        {
            WorldDefinition w = Get(id);
            if (w == null) return;
            w.LastPlayedUtc = Now();
            try
            {
                WriteAtomic(Path.Combine(FolderOf(id), WorldFile), Json.Write(w.ToJson()));
            }
            catch (Exception e)
            {
                Log.Warn("[WORLDS] couldn't update the play date of '" + w.Name + "': " + e.Message);
            }
            Version++;
        }

        // Deletes the world's folder (its settings and every cache). The player confirmed it in a dialog first.
        public static bool Delete(string id)
        {
            WorldDefinition w = Get(id);
            if (w == null) return false;

            string dir = Path.GetFullPath(FolderOf(id));
            string root = Path.GetFullPath(WorldsFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!dir.StartsWith(root, StringComparison.OrdinalIgnoreCase) || dir.Length <= root.Length)
            {
                Log.Error("[WORLDS] refused to delete " + dir + ": not inside " + root);
                return false;
            }

            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception e)
            {
                Log.Error("[WORLDS] couldn't delete '" + w.Name + "' (" + dir + "): " + e.Message);
                return false;
            }

            worlds.Remove(w);
            if (currentId == id)
            {
                currentId = VanillaId;
                SaveState();
            }
            Version++;
            Log.Info("[WORLDS] deleted '" + w.Name + "' (" + id + ")");
            return true;
        }

        public static long FolderSizeBytes(string id)
        {
            try
            {
                DirectoryInfo dir = new DirectoryInfo(FolderOf(id));
                if (!dir.Exists) return 0;
                return dir.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        public static string SizeText(long bytes)
        {
            if (bytes < 0) return "?";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            return (bytes / (1024.0 * 1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        }

        // ---- Files --------------------------------------------------------------

        private static void SaveState()
        {
            try
            {
                Directory.CreateDirectory(DataRoot);
                WriteAtomic(StatePath, Json.Write(new Dictionary<string, object> { { "currentWorld", currentId } }));
            }
            catch (Exception e)
            {
                Log.Warn("[WORLDS] couldn't save " + StatePath + ": " + e.Message);
            }
        }

        // Write to a temporary file first, so a crash mid-write never leaves a half file behind.
        internal static void WriteAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        // Folder name: a slug of the name plus a random suffix ("my-world-3fa2c1"), so two worlds never share a folder.
        private static string NewId(string name)
        {
            StringBuilder slug = new StringBuilder();
            foreach (char c in (name ?? "").ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) slug.Append(c);
                else if (slug.Length > 0 && slug[slug.Length - 1] != '-') slug.Append('-');
                if (slug.Length >= 24) break;
            }
            string baseId = slug.ToString().Trim('-');
            if (baseId.Length == 0) baseId = "world";
            string id;
            do
            {
                id = baseId + "-" + RandomSeed().ToString("x8").Substring(0, 6);
            } while (Directory.Exists(FolderOf(id)) || id == VanillaId);
            return id;
        }

        private static string Now()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
    }
}
