namespace SP2TerrainDiffusion
{
    // Short log lines with a prefix ([TD], [UI], [WORLDS], [FLOW], [ADDON], [COMPAT]...): the log is how problems are reported.
    internal static class Log
    {
        public static void Info(string message)
        {
            if (Plugin.Logger_ != null) Plugin.Logger_.LogInfo(message);
        }

        public static void Warn(string message)
        {
            if (Plugin.Logger_ != null) Plugin.Logger_.LogWarning(message);
        }

        public static void Error(string message)
        {
            if (Plugin.Logger_ != null) Plugin.Logger_.LogError(message);
        }

        // Only with Debug/VerboseLog on.
        public static void Debug(string message)
        {
            if (Plugin.VerboseLog != null && Plugin.VerboseLog.Value) Info("[DBG] " + message);
        }
    }
}
