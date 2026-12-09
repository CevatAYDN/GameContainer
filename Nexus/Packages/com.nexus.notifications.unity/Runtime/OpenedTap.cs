namespace Nexus.Notifications.Unity
{
    /// <summary>
    /// The tap a player opened the app with is handed out once per process, not once per service: a service built again in the
    /// same process (a new context, <c>NexusRuntime.Reset</c>) reads the same last tap from the platform and must not hand it out twice.
    /// </summary>
    internal static class OpenedTap
    {
        private static readonly object s_lock = new object();
        private static string s_lastTaken;

        /// <summary>True the first time this process sees <paramref name="tapId"/>; false for null and for a tap already taken.</summary>
        internal static bool TryTake(string tapId)
        {
            if (tapId == null) return false;
            lock (s_lock)
            {
                if (tapId == s_lastTaken) return false;
                s_lastTaken = tapId;
                return true;
            }
        }
    }
}
