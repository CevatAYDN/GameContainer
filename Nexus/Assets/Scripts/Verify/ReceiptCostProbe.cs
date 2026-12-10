#if UNITY_ANDROID && NEXUS_DEVICE_PROBE && !UNITY_EDITOR
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using Nexus.Core.Services;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace NexusVerify.Device
{
    // #450: the phone row of `dotnet run --project tools/nexus-benchmark -- --receipt-cost`. Intent-gated (nexusProbe=receiptcost),
    // salted storage deleted after each count. One Earn and one EarnOnce of a currency holding N receipts on a real
    // EncryptedStorageService with no save throttler (each write saves); median of 25 after a warm-up.
    // The alloc columns read 0 on IL2CPP (2311DRK48G, 2026-12-10): there the thread's allocation counter does not move, so
    // only the time is a phone result; allocation comes from the host run.
    internal sealed class ReceiptCostProbe : MonoBehaviour
    {
        private const string Tag = "[NexusReceiptCost] ";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Create()
        {
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
            using var intent = activity.Call<AndroidJavaObject>("getIntent");
            if (intent.Call<string>("getStringExtra", "nexusProbe") != "receiptcost") return;
            var go = new GameObject("[NexusVerify.ReceiptCostProbe]");
            DontDestroyOnLoad(go);
            go.AddComponent<ReceiptCostProbe>();
        }

        private IEnumerator Start()
        {
            Debug.Log(Tag + "| receipts | wallet chars | Earn + save, median ms | Earn alloc KB | EarnOnce + save, median ms | EarnOnce alloc KB |");
            foreach (int count in new[] { 0, 1000, 3650, 5000, 20000 })
            {
                yield return null; // one count per frame keeps the main thread responsive between counts
                string salt = "receipt-cost-" + count + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var storage = new EncryptedStorageService(salt);
                try
                {
                    if (count > 0) storage.SetString("NT_EcoWallet_coin", Wallet(100, count));
                    storage.Save();
                    using var economy = new EconomyService { PlayerPrefsService = storage };
                    if (count > 0 && economy.GetBalance("coin") != 100) throw new InvalidDataException("the seeded wallet was not read");
                    economy.Earn("coin", 1);
                    economy.EarnOnce("coin", 1, "warm-up");
                    var (earnMs, earnKb) = Measure(() => economy.Earn("coin", 1));
                    int n = 0;
                    var (onceMs, onceKb) = Measure(() => economy.EarnOnce("coin", 1, "probe-" + n++));
                    int chars = storage.GetString("NT_EcoWallet_coin").Length;
                    Debug.Log(Tag + FormattableString.Invariant($"| {count:N0} | {chars:N0} | {earnMs:F2} | {earnKb:N0} | {onceMs:F2} | {onceKb:N0} |"));
                }
                catch (Exception e) { Debug.LogError(Tag + "FAILED " + e); yield break; }
                finally
                {
                    storage.Dispose();
                    string dir = Path.Combine(Application.persistentDataPath, $"SecureData_{salt}");
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                }
            }
            Debug.Log(Tag + "DONE");
        }

        // EconomyWalletCodec's version-1 format (internal to the core): version, mode, balance, count, the ids.
        private static string Wallet(long balance, int count)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true))
            {
                writer.Write((byte)1);
                writer.Write(false);
                writer.Write(balance);
                writer.Write(count);
                for (int i = 0; i < count; i++) writer.Write(Guid.NewGuid().ToString());
            }
            return Convert.ToBase64String(stream.ToArray());
        }

        private static (double ms, long kb) Measure(Action action)
        {
            var ms = new double[25];
            var kb = new long[25];
            for (int i = 0; i < 25; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var watch = Stopwatch.StartNew();
                action();
                watch.Stop();
                ms[i] = watch.Elapsed.TotalMilliseconds;
                kb[i] = (GC.GetAllocatedBytesForCurrentThread() - before) / 1024;
            }
            Array.Sort(ms);
            Array.Sort(kb);
            return (ms[12], kb[12]);
        }
    }
}
#endif
