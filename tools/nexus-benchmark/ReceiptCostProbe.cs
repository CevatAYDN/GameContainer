using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Nexus.Core.Services;
using UnityEngine;

namespace NexusBench
{
    // `--receipt-cost` (#450): the cost of one Earn and one EarnOnce of a currency that holds N receipts, on a real
    // EncryptedStorageService with no save throttler (each write saves). Median of 25 after a warm-up; prints one row per N.
    internal static class ReceiptCostProbe
    {
        public static int Run()
        {
            Console.WriteLine("| receipts | wallet chars | Earn + save, median ms | Earn alloc KB | EarnOnce + save, median ms | EarnOnce alloc KB |");
            Console.WriteLine("|---|---|---|---|---|---|");
            foreach (int count in new[] { 0, 1000, 3650, 5000, 20000 })
            {
                string salt = "receipt-cost-" + count + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var storage = new EncryptedStorageService(salt);
                try
                {
                    var receipts = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < count; i++) receipts.Add(Guid.NewGuid().ToString());
                    if (count > 0) storage.SetString(EconomyWalletCodec.Key("coin"), EconomyWalletCodec.Encode(100, default, false, receipts));
                    storage.Save();
                    using var economy = new EconomyService { PlayerPrefsService = storage };
                    economy.Earn("coin", 1);
                    economy.EarnOnce("coin", 1, "warm-up");
                    var (earnMs, earnKb) = Measure(() => economy.Earn("coin", 1));
                    int n = 0;
                    var (onceMs, onceKb) = Measure(() => economy.EarnOnce("coin", 1, "probe-" + n++));
                    int chars = storage.GetString(EconomyWalletCodec.Key("coin")).Length;
                    Console.WriteLine(FormattableString.Invariant($"| {count:N0} | {chars:N0} | {earnMs:F2} | {earnKb:N0} | {onceMs:F2} | {onceKb:N0} |"));
                }
                finally
                {
                    storage.Dispose();
                    string dir = Path.Combine(Application.persistentDataPath, $"SecureData_{salt}");
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                }
            }
            return 0;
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
