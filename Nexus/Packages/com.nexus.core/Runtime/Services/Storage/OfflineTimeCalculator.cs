using System;
using UnityEngine.Scripting;

namespace Nexus.Core.Services
{
    /// <summary>
    /// Utility helper for Idle &amp; Incremental games to calculate offline progress duration safely.
    /// Detects device time manipulation (anti-cheat) and caps maximum offline progress.
    ///
    /// Anti-cheat model (A8):
    /// 1. A wall-clock timestamp is stored on quit. If the wall clock reads LOWER on resume
    ///    than on quit, the clock was set backwards → 0 offline progress.
    /// 2. A hardware monotonic tick (ms since boot, deep sleep included) is stored alongside it. On the same boot
    ///    session, monotonic time cannot be forged by changing the clock, so the offline
    ///    reward is additionally bounded by the hardware-measured elapsed time. This closes
    ///    the forward-clock hole: setting the clock forward inflates the wall-clock diff but
    ///    not the monotonic diff, so the reward stays clamped to real elapsed time.
    /// 3. Across a device reboot the monotonic counter resets (monotonic diff turns negative),
    ///    which is indistinguishable from tampering with the monotonic source alone — in that
    ///    case we fall back to wall-clock-only validation, still capped at maxOfflineSeconds.
    ///    shortcut: a reboot followed by more uptime than before the quit reads as the same boot and clamps the reward to
    ///    the time since that reboot; storing Android's boot count beside the tick is the upgrade.
    /// </summary>
    [Preserve]
    public static class OfflineTimeCalculator
    {
        private const string DefaultTimestampKey = "NT_LastQuitTimestamp";
        private const string DefaultMonotonicKey = "NT_LastQuitMonotonicMs";

        // Each timestamp key keeps its own tick: a shared one clamped slot A to the time since slot B's quit (issue #205).
        private static string MonotonicKeyFor(string key) => key == DefaultTimestampKey ? DefaultMonotonicKey : key + "_MonotonicMs";

        private static long GetMonotonicMs()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // Stopwatch is CLOCK_MONOTONIC there, which stops while the phone sleeps: a pocketed phone's absence was clamped to
            // its awake minutes. elapsedRealtime counts deep sleep (issue #77).
            using (var clock = new UnityEngine.AndroidJavaClass("android.os.SystemClock"))
                return clock.CallStatic<long>("elapsedRealtime");
#else
            // shortcut: on iOS Stopwatch is expected to read mach_absolute_time, which Apple documents as not advancing while
            // the device sleeps, so the clamp may under-count there (not measured); a native mach_continuous_time call is the upgrade.
            return System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / System.Diagnostics.Stopwatch.Frequency;
#endif
        }

        /// <summary>
        /// Saves the current UTC timestamp under <paramref name="key"/> and the hardware monotonic tick beside it
        /// (<c>NT_LastQuitMonotonicMs</c> for the default key, <c>&lt;key&gt;_MonotonicMs</c> for any other).
        /// Call on <see cref="Nexus.Core.ApplicationPauseSignal"/> (a mobile app is usually ended in the background without a
        /// quit call) and on <see cref="Nexus.Core.ApplicationQuitSignal"/>.
        /// </summary>
        public static void RecordQuitTimestamp(IPlayerPrefsService storage, string key = DefaultTimestampKey)
        {
            if (storage == null) return;
            WriteTimestamps(storage, key);
            storage.Save();
        }

        private static void WriteTimestamps(IPlayerPrefsService storage, string key)
        {
            storage.SetLong(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            storage.SetLong(MonotonicKeyFor(key), GetMonotonicMs());
        }

        /// <summary>
        /// Calculates the offline seconds as <see cref="CalculateOfflineSeconds"/> does, then marks them consumed: "now" and the
        /// monotonic tick are written under the same key, so a crash before the next
        /// <see cref="RecordQuitTimestamp"/> cannot grant the same time again.
        /// At-most-once: a kill between this call and the game's Earn loses that offline time. Call it once at resume or start
        /// and grant the result immediately. When the store confirms saves and the mark is not confirmed, nothing is granted
        /// (0, logged in every build) and the previous mark is restored in memory, so a later save cannot persist it; a store that cannot confirm (<c>CanConfirmSaves</c> false) saves with <see cref="IPlayerPrefsService.Save"/>.
        /// </summary>
        public static long ConsumeOfflineSeconds(IPlayerPrefsService storage, long maxOfflineSeconds = 28800L, string key = DefaultTimestampKey)
        {
            long seconds = CalculateOfflineSeconds(storage, maxOfflineSeconds, key);
            if (seconds <= 0) return 0L;
            string monotonicKey = MonotonicKeyFor(key);
            long oldQuit = storage.GetLong(key, 0L);
            bool hadMonotonic = storage.HasKey(monotonicKey);
            long oldMonotonic = hadMonotonic ? storage.GetLong(monotonicKey, 0L) : 0L;
            WriteTimestamps(storage, key);
            if (!storage.CanConfirmSaves) { storage.Save(); return seconds; }
            if (storage.TrySave()) return seconds;
            // The mark stays in memory otherwise: an unrelated later save would persist it and the seconds would never be granted.
            storage.SetLong(key, oldQuit);
            if (hadMonotonic) storage.SetLong(monotonicKey, oldMonotonic); else storage.DeleteKey(monotonicKey);
            NexusLog.WarnAlways($"[OfflineTimeCalculator] The consumed mark under '{key}' was not confirmed: no offline progress is granted.");
            return 0L;
        }

        /// <summary>
        /// Calculates offline duration in seconds since last recorded quit timestamp.
        /// Returns 0 if time manipulation is detected (current wall time is earlier than
        /// quit time, or the hardware monotonic tick contradicts the wall-clock claim).
        /// Unreadable or invalid saved counters grant 0; a missing legacy counter retains wall-clock validation.
        /// </summary>
        /// <param name="maxOfflineSeconds">The most seconds granted. A negative cap is a configuration error: it is logged in
        /// every build and grants 0 (issue #120).</param>
        public static long CalculateOfflineSeconds(IPlayerPrefsService storage, long maxOfflineSeconds = 28800L, string key = DefaultTimestampKey)
        {
            if (maxOfflineSeconds < 0)
            {
                NexusLog.WarnAlways($"[OfflineTimeCalculator] The cap of {maxOfflineSeconds} s is negative: no offline progress is granted. Pass 0 or more.");
                return 0L;
            }
            if (storage == null || !storage.HasKey(key)) return 0L;

            long lastQuit = storage.GetLong(key, 0L);
            if (lastQuit <= 0) return 0L;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long diff = now - lastQuit;

            // Anti-cheat: device time set backwards
            if (diff < 0)
            {
                NexusLog.WarnAlways("[OfflineTimeCalculator] Time manipulation detected! Offline progress set to 0.");
                return 0L;
            }

            // Hardware monotonic validation. On the same boot session, the true elapsed
            // time cannot exceed what the hardware monotonic clock measured, so a clock pushed
            // forward (wall diff inflated) is clamped back to real elapsed time.
            string monotonicKey = MonotonicKeyFor(key);
            var monotonicStatus = storage.TryGetString(monotonicKey, out _);
            // Typed custom stores may have a native counter without a string projection.
            bool hasMonotonic = monotonicStatus == StorageReadStatus.Present
                || (monotonicStatus == StorageReadStatus.Absent && storage.HasKey(monotonicKey));
            long lastMonotonic = hasMonotonic ? storage.GetLong(monotonicKey, -1L) : 0L;
            if (monotonicStatus == StorageReadStatus.Unreadable || lastMonotonic < 0)
            {
                NexusLog.WarnAlways($"[OfflineTimeCalculator] Saved counter '{monotonicKey}' is unreadable or invalid: no offline progress is granted.");
                return 0L;
            }
            if (hasMonotonic)
            {
                long monoDiffMs = GetMonotonicMs() - lastMonotonic;
                if (monoDiffMs >= 0)
                {
                    // Same boot session — hardware-validated. Bound the reward by real elapsed time.
                    long monoElapsedSec = monoDiffMs / 1000L;
                    if (monoElapsedSec < diff)
                    {
                        diff = monoElapsedSec;
                    }
                }
                // monoDiffMs < 0 → device rebooted (monotonic reset). Cannot validate via
                // hardware ticks; fall through to wall-clock-only behavior (still capped).
            }

            return Math.Min(diff, maxOfflineSeconds);
        }
    }
}
