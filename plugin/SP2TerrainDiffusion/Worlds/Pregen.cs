namespace SP2TerrainDiffusion.Worlds
{
    public enum PregenState
    {
        Idle,          // nothing asked
        Unavailable,   // the generator is not there yet (P1: always)
        Starting,      // the generator process is loading the model
        Running,       // generating the area around the spawn
        Done,
        Failed,
    }

    // Background pre-generation of a world from the Worlds menu: the area around the start is generated while the player is still in the
    // menu, with a progress bar and an "Enter now" button that works at any time.
    // P1: only the state the menu shows. The generator (Python server) and the real work arrive in P4.
    internal static class Pregen
    {
        public static PregenState State { get; private set; }
        public static string WorldId { get; private set; }
        public static float Progress { get; private set; }   // 0..1
        public static string Message { get; private set; }

        // The player picked a procedural world: start generating its start area in the background.
        public static void Request(WorldDefinition world)
        {
            if (world == null)
            {
                Cancel();
                return;
            }
            WorldId = world.Id;
            Progress = 0f;
            State = PregenState.Unavailable;
            Message = "generator not installed yet (arrives in phase P4)";
            Log.Info("[PREGEN] '" + world.Name + "': " + Message);
        }

        public static void Cancel()
        {
            WorldId = null;
            Progress = 0f;
            State = PregenState.Idle;
            Message = "";
        }

        // Text for the menu row of a world.
        public static string StatusFor(string worldId)
        {
            if (worldId != WorldId || State == PregenState.Idle) return "not started (select the world to start)";
            switch (State)
            {
                case PregenState.Unavailable: return Message;
                case PregenState.Starting: return "starting the generator...";
                case PregenState.Running: return Bar(Progress) + " " + (Progress * 100f).ToString("0") + "%";
                case PregenState.Done: return Bar(1f) + " ready";
                case PregenState.Failed: return "failed: " + Message;
                default: return "";
            }
        }

        private static string Bar(float p)
        {
            int filled = (int)(p * 20f + 0.5f);
            if (filled < 0) filled = 0;
            if (filled > 20) filled = 20;
            return "[" + new string('#', filled) + new string('-', 20 - filled) + "]";
        }

        public static void Tick()
        {
            // P4: poll the generator for progress.
        }

        public static void Shutdown()
        {
            Cancel();
        }
    }
}
