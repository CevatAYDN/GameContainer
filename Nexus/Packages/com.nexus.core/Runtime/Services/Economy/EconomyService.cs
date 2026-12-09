using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nexus.Core.Services
{
    /// <summary>
    /// Currency balances. Amounts (#196): <see cref="Spend(string,long,string)"/>, <see cref="Earn"/>,
    /// <see cref="SpendBig(string,BigDouble,string)"/> and <see cref="EarnBig"/> take a positive amount; <see cref="CanAfford"/>,
    /// <see cref="CanAffordBig"/>, <see cref="SetBalance"/> and <see cref="SetBigBalance"/> a nonnegative one. Any other amount
    /// (zero where a change is required, negative, NaN, infinite) is a programming error and throws
    /// <see cref="ArgumentOutOfRangeException"/>. A spend the service refuses at run time returns false, and the overload with an
    /// <see cref="EconomyRefusal"/> says why. When the network validator refuses a spend the service has already applied, the
    /// amount comes back and <see cref="SpendRefundedSignal"/> is fired.
    /// A first load of an unreadable or undecodable saved balance throws <see cref="IOException"/>
    /// from reads or mutations instead of creating a zero balance. No balance is cached or scheduled
    /// for persistence on that failure. Retry explicitly after restoring access; for corrupt encrypted
    /// data, import a valid payload through <see cref="EncryptedStorageService.ImportEncryptedSaveData(string,string)"/>
    /// or reopen the store after restoring its files. Absent balances still start at zero.
    /// </summary>
    public interface IEconomyService
    {
        long GetBalance(string currencyId);
        /// <summary>
        /// False when the saved balance is unavailable; the out value is not an authoritative zero on false.
        /// Absent currencies return true with zero. Query before binding an observable, and retry after
        /// recovery without unbinding the view. Legacy implementations use their existing read contract.
        /// </summary>
        bool TryGetBalance(string currencyId, out long balance)
        {
            balance = 0;
            if (string.IsNullOrEmpty(currencyId)) return false;
            try { balance = GetBalance(currencyId); return true; }
            catch (IOException) { return false; }
        }
        /// <summary>
        /// The currency's observable balance, read-only: the balance changes through the service, which checks and saves each
        /// change (#231). Its change handlers run synchronously while the service holds its balance
        /// lock (the long view of a BigDouble balance depends on that), so a handler must not wait for another thread
        /// that uses the economy; update UI or post the work instead. The same holds for <see cref="GetObservableBigBalance"/>.
        /// </summary>
        IReadOnlyObservableProperty<long> GetObservableBalance(string currencyId);
        bool CanAfford(string currencyId, long amount);
        bool Spend(string currencyId, long amount, string reason = "");
        /// <summary>As <see cref="Spend(string,long,string)"/>; on false, <paramref name="refusal"/> says why.</summary>
        bool Spend(string currencyId, long amount, out EconomyRefusal refusal, string reason = "");
        void Earn(string currencyId, long amount, string reason = "");
        /// <summary>
        /// Applies a receipt once per currency and confirms its balance and receipt ids in one storage payload.
        /// Bypasses save throttling; false means already applied, not a save failure. A failed/unconfirmed
        /// save throws IOException and must leave the delivery unacknowledged. Custom implementations
        /// must opt in; the default refuses rather than substituting a non-idempotent Earn.
        /// </summary>
        bool EarnOnce(string currencyId, long amount, string receiptId, string reason = "")
            => throw new NotSupportedException("This economy does not support confirmed receipt-keyed earnings.");
        void SetBalance(string currencyId, long amount);

        // BigDouble API for idle, incremental, and large-scale numeric game genres
        BigDouble GetBigBalance(string currencyId);
        /// <summary>The BigDouble counterpart of <see cref="TryGetBalance"/>.</summary>
        bool TryGetBigBalance(string currencyId, out BigDouble balance)
        {
            balance = default;
            if (string.IsNullOrEmpty(currencyId)) return false;
            try { balance = GetBigBalance(currencyId); return true; }
            catch (IOException) { return false; }
        }
        IReadOnlyObservableProperty<BigDouble> GetObservableBigBalance(string currencyId);
        bool CanAffordBig(string currencyId, BigDouble amount);
        /// <summary>Throws <see cref="NotSupportedException"/> when the bound network validator is not an <see cref="INetworkBigEconomyValidator"/>, as <see cref="EarnBig"/> and <see cref="SetBigBalance"/> do.</summary>
        bool SpendBig(string currencyId, BigDouble amount, string reason = "");
        /// <summary>As <see cref="SpendBig(string,BigDouble,string)"/>; on false, <paramref name="refusal"/> says why.</summary>
        bool SpendBig(string currencyId, BigDouble amount, out EconomyRefusal refusal, string reason = "");
        void EarnBig(string currencyId, BigDouble amount, string reason = "");
        /// <summary>The BigDouble counterpart of <see cref="EarnOnce"/>.</summary>
        bool EarnBigOnce(string currencyId, BigDouble amount, string receiptId, string reason = "")
            => throw new NotSupportedException("This economy does not support confirmed receipt-keyed earnings.");
        void SetBigBalance(string currencyId, BigDouble amount);
    }

    /// <summary>Why a spend returned false (#196).</summary>
    public enum EconomyRefusal
    {
        /// <summary>The spend was applied.</summary>
        None,
        /// <summary>The balance is below the amount.</summary>
        InsufficientBalance,
        /// <summary>The currency id is null or empty.</summary>
        InvalidCurrencyId,
        /// <summary>The service is disposed or being disposed.</summary>
        Disposed,
    }

    /// <summary>
    /// The network validator refused a spend the service had already applied, and the amount is back in the balance: a game
    /// that granted something for the spend takes it back here (#196). Fired with <c>FireThreadSafe</c> from the thread the
    /// validator completes on, so subscribers receive it on the main thread at the next drain.
    /// </summary>
    public readonly struct SpendRefundedSignal
    {
        public readonly string CurrencyId;
        /// <summary>The refunded amount; a BigDouble refund above <see cref="long.MaxValue"/> saturates here.</summary>
        public readonly long Amount;
        /// <summary>The refunded amount, exact.</summary>
        public readonly BigDouble BigAmount;
        /// <summary>The reason the spend was made with.</summary>
        public readonly string Reason;

        public SpendRefundedSignal(string currencyId, long amount, BigDouble bigAmount, string reason)
        {
            CurrencyId = currencyId;
            Amount = amount;
            BigAmount = bigAmount;
            Reason = reason;
        }
    }

    public interface INetworkEconomyValidator
    {
        Task<bool> ValidateSpendAsync(string currencyId, long amount, string reason);
        Task ValidateEarnAsync(string currencyId, long amount, string reason);
    }

    /// <summary>Optional backend capability for balances beyond the long range.</summary>
    public interface INetworkBigEconomyValidator : INetworkEconomyValidator
    {
        Task<bool> ValidateSpendBigAsync(string currencyId, BigDouble amount, string reason);
        Task ValidateEarnBigAsync(string currencyId, BigDouble amount, string reason);
    }

    [Preserve]
    public class EconomyService : NexusService<IEconomyService>, IEconomyService
    {
        [Inject] public IPlayerPrefsService PlayerPrefsService { get; set; }
        // Optional: the game's store for balances (SettingsStores.Economy); null uses PlayerPrefsService.
        [OptionalInject] public SettingsStores SettingsStores { get; set; }
        private IPlayerPrefsService Store => SettingsStores?.Economy ?? PlayerPrefsService;
        // Optional capability: every use is null-checked and fire-and-forget, so a game
        // without a backend must not fail strict injection / startup validation over it.
        [OptionalInject] public INetworkEconomyValidator NetworkValidator { get; set; }
        // Optional write-coalescer: when bound, balance persistence is throttled to one
        // batched flush per window instead of a synchronous PlayerPrefs.Save() per
        // Earn/Spend (frame hitching on mobile). Without a binding, saves are immediate
        // (previous behavior, preserved for tests and bare containers).
        [OptionalInject] public ISaveThrottler SaveThrottler { get; set; }

        // Owner id for the shared SaveThrottler: EconomyService and ProgressionService may
        // share ONE throttler singleton, so each must use its own slot — otherwise one's
        // pending write silently clobbers the other's (the pre-multi-owner data-loss bug).
        private const string SaveOwner = "economy";
        private const string LongKeyPrefix = "NT_Eco_";
        private const string BigKeyPrefix = "NT_EcoBig_";
        private Action _persistAllBalancesNow;

        // Anti-cheat: balances are XOR-masked in RAM (SecureObservableLong), matching the
        // project's SecureObservableInt story for the most valuable (currency) data. This
        // obscures simple memory scans of the balance dictionary. Modified clients can
        // bypass this; server validation/authority must protect authoritative currency.
        // ConcurrentDictionary so the lock-free TryGetValue fast path in
        // GetObservableBalance is actually safe: a plain Dictionary can tear/corrupt on
        // concurrent read/write even for different keys (rehash), and Dispose() mutates
        // it — the previous comment claiming lock-free reads were safe was wrong.
        private readonly ConcurrentDictionary<string, SecureObservableLong> _balances = new();
        private readonly ConcurrentDictionary<string, SecureObservableBigDouble> _bigBalances = new();
        // Both currency modes share one mutation lock, a dedicated object (CONTRIBUTING: never lock a concurrent
        // collection itself). A promoted currency's long observable remains the same instance, projecting its
        // canonical BigDouble balance.
        private readonly object _balanceLock = new object();
        // Only currencies that opt into receipt-keyed earnings migrate to the wallet blob.
        // IDs are retained for the save's lifetime; pruning would permit old receipts to pay again.
        private readonly Dictionary<string, HashSet<string>> _receiptIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, EconomyWalletCodec.ReceiptTail> _walletTails = new(StringComparer.Ordinal); // #450
        // Under _balanceLock (#450): what the last confirmed write of each receipt wallet held. A flush skips a wallet whose balance,
        // receipt set (same object, same size: receipts only grow) and store are unchanged; an import's reload replaces the set,
        // and a write that was not confirmed is never recorded, so either way the next flush writes it again.
        private readonly Dictionary<string, WalletWritten> _walletsWritten = new(StringComparer.Ordinal);

        private readonly struct WalletWritten
        {
            public readonly IPlayerPrefsService Store;
            public readonly HashSet<string> Receipts;
            public readonly int Count;
            public readonly bool IsBig;
            public readonly long Long;
            public readonly BigDouble Big;
            public WalletWritten(IPlayerPrefsService store, HashSet<string> receipts, bool isBig, long l, BigDouble big)
            { Store = store; Receipts = receipts; Count = receipts.Count; IsBig = isBig; Long = l; Big = big; }
            public bool Matches(in WalletWritten now) => ReferenceEquals(Store, now.Store) && ReferenceEquals(Receipts, now.Receipts)
                && Count == now.Count && IsBig == now.IsBig && Long == now.Long && Big.Equals(now.Big);
        }

        private WalletWritten WalletStateLocked(string currencyId, IPlayerPrefsService store, HashSet<string> receipts)
        {
            bool isBig = _bigBalances.TryGetValue(currencyId, out var big);
            long l = !isBig && _balances.TryGetValue(currencyId, out var value) ? value.Value : 0;
            return new WalletWritten(store, receipts, isBig, l, isBig ? big.Value : default);
        }
        // Under _balanceLock: receipt earnings whose network notification waits for the durable commit (#448).
        // A failed commit keeps them; the next confirmed commit of the currency sends them. Dispose drops them (RAM is gone too).
        private readonly Dictionary<string, List<PendingEarnNotice>> _pendingEarnNotices = new(StringComparer.Ordinal);
        private sealed class PendingEarnNotice
        {
            public long Amount; public BigDouble BigAmount; public string Reason; public INetworkBigEconomyValidator BigValidator;
        }
        private bool _stagingReceiptWallet; // under _balanceLock; a custom store may reenter on the same thread
        private TaskCompletionSource<bool> _walletStagingDone;
        // Under _balanceLock: the BigDouble currencies whose legacy long key a flush has deleted (#300), and the long
        // currencies whose Earn reached long.MaxValue and was logged (R3-13, #314).
        private readonly HashSet<string> _legacyKeyDeleted = new();
        private HashSet<string> _cappedLogged;
        // A currency's first touch reads storage (file I/O and decryption with EncryptedStorageService). The read
        // runs before the balance lock (PrefetchSaved) and the create path under the lock takes its result.
        private readonly ConcurrentDictionary<string, SavedBalance> _prefetched = new();
        private volatile bool _disposed;
        private volatile bool _disposing;
        // The store whose KeyImported this service listens to (#505), taken at the first read of a currency.
        private readonly object _subscribeLock = new object();
        private IPlayerPrefsService _subscribedStore;
        // Counts imports: a prefetch that read before one and stores after it reads again (#505).
        private int _importCount;
        // Under _balanceLock: how many imports of a key a drain already applied before their KeyImported arrived (the store returns a
        // key once per pending import); each such notification must not re-read the store over a change made since (a throttled
        // Earn stays in RAM).
        private readonly Dictionary<string, int> _takenBeforeNotice = new Dictionary<string, int>(StringComparer.Ordinal);
        // Under _balanceLock: observables of a currency an undecodable import took out of RAM. They keep their subscribers and
        // rejoin the next valid import, so a listener attached earlier still hears the restored balance (#505).
        private readonly Dictionary<string, SecureObservableLong> _parkedLong = new Dictionary<string, SecureObservableLong>();
        private readonly Dictionary<string, SecureObservableBigDouble> _parkedBig = new Dictionary<string, SecureObservableBigDouble>();

        public override ValueTask InitializeAsync(CancellationToken ct)
        {
            return default;
        }

        public long GetBalance(string currencyId)
        {
            return GetObservableBalance(currencyId)?.Value ?? 0L;
        }

        public bool TryGetBalance(string currencyId, out long balance)
        {
            balance = 0;
            if (_disposed || _disposing || string.IsNullOrEmpty(currencyId)) return false;
            if (!_balances.TryGetValue(currencyId, out var property))
            {
                if (!TryPrefetchSaved(currencyId, out _)) return false;
                lock (_balanceLock)
                {
                    if (_disposed || _disposing) return false;
                    property = LazyLoadBalance(currencyId);
                }
            }
            balance = property.Value;
            return true;
        }

        public bool TryGetBigBalance(string currencyId, out BigDouble balance)
        {
            balance = default;
            if (_disposed || _disposing || string.IsNullOrEmpty(currencyId)) return false;
            if (!_bigBalances.TryGetValue(currencyId, out var property))
            {
                if (!TryPrefetchSaved(currencyId, out _)) return false;
                lock (_balanceLock)
                {
                    if (_disposed || _disposing) return false;
                    property = LazyLoadBigBalance(currencyId);
                }
            }
            balance = property.Value;
            return true;
        }

        public bool CanAfford(string currencyId, long amount)
        {
            RequireNonnegative(amount);
            if (amount == 0) return true;
            return GetBalance(currencyId) >= amount;
        }

        public bool Spend(string currencyId, long amount, string reason = "") => Spend(currencyId, amount, out _, reason);

        public bool Spend(string currencyId, long amount, out EconomyRefusal refusal, string reason = "")
        {
            RequirePositive(amount);
            PrefetchSaved(currencyId);
            lock (_balanceLock)
            {
                ApplyUnannouncedImportsLocked(Store);
                refusal = RefusalLocked(currencyId);
                if (refusal != EconomyRefusal.None) return false;
                var prop = LazyLoadBalance(currencyId);
                if (_bigBalances.TryGetValue(currencyId, out var big))
                {
                    var cost = new BigDouble(amount);
                    if (big.Value < cost)
                    {
                        refusal = EconomyRefusal.InsufficientBalance;
                        return false;
                    }
                    big.SetByService(big.Value - cost);
                }
                else
                {
                    if (prop.Value < amount)
                    {
                        refusal = EconomyRefusal.InsufficientBalance;
                        return false;
                    }
                    prop.SetByService(prop.Value - amount);
                }
            }

            // I/O and network calls outside the lock so slow storage or a
            // fire-and-forget network validation never stalls other balance operations.
            SchedulePersist();

            if (NetworkValidator != null)
            {
                _ = ReconcileSpendAsync(currencyId, amount, reason);
            }
            return true;
        }

        // A late call (a reward callback while the context closes) is dropped, and every build says so (#164).
        // Decided under _balanceLock, logged after it (#473).
        private static void WarnEnded<T>(string operation, string currencyId, T amount) => // generic: callers do not box
            NexusLog.WarnAlways($"[Economy] {operation}('{currencyId}', {amount}) after Dispose: ignored.");

        public void Earn(string currencyId, long amount, string reason = "")
        {
            RequirePositive(amount);
            PrefetchSaved(currencyId);
            bool ended;
            lock (_balanceLock)
            {
                ended = _disposed || _disposing;
                if (!ended && !string.IsNullOrEmpty(currencyId))
                {
                    ApplyUnannouncedImportsLocked(Store);
                    AddBalanceLocked(currencyId, amount);
                }
            }
            if (ended) { WarnEnded("Earn", currencyId, amount); return; }
            if (string.IsNullOrEmpty(currencyId)) return;

            SchedulePersist();

            if (NetworkValidator != null)
            {
                _ = SafeValidateEarnAsync(currencyId, amount, reason);
            }
        }

        public void SetBalance(string currencyId, long amount)
        {
            RequireNonnegative(amount);
            PrefetchSaved(currencyId);
            bool ended;
            lock (_balanceLock)
            {
                ended = _disposed || _disposing;
                if (!ended && !string.IsNullOrEmpty(currencyId))
                {
                    RequireMutationAllowedLocked();
                    ApplyUnannouncedImportsLocked(Store);
                    var prop = LazyLoadBalance(currencyId);
                    if (_bigBalances.TryGetValue(currencyId, out var big)) big.SetByService(new BigDouble(amount));
                    else prop.SetByService(amount);
                }
            }
            if (ended) { WarnEnded("SetBalance", currencyId, amount); return; }
            if (string.IsNullOrEmpty(currencyId)) return;
            SchedulePersist();
        }

        public bool EarnOnce(string currencyId, long amount, string receiptId, string reason = "")
        {
            RequirePositive(amount);
            var store = RequireReceiptStore(currencyId, receiptId);
            PrefetchSaved(currencyId);
            bool applied;
            lock (_balanceLock)
            {
                if (_disposed || _disposing) throw new ObjectDisposedException(nameof(EconomyService));
                RequireMutationAllowedLocked();
                ApplyUnannouncedImportsLocked(store);
                LazyLoadBalance(currencyId);
                applied = ReceiptIdsLocked(currencyId).Add(receiptId);
                if (applied)
                {
                    AddBalanceLocked(currencyId, amount);
                    if (NetworkValidator != null) QueueEarnNoticeLocked(currencyId, new PendingEarnNotice { Amount = amount, Reason = reason });
                }
            }
            ConfirmReceiptBalance(currencyId, store);
            return applied;
        }

        public bool EarnBigOnce(string currencyId, BigDouble amount, string receiptId, string reason = "")
        {
            RequirePositive(amount);
            var store = RequireReceiptStore(currencyId, receiptId);
            var validator = RequireBigValidator();
            amount = Normalize(amount);
            PrefetchSaved(currencyId);
            bool applied;
            lock (_balanceLock)
            {
                if (_disposed || _disposing) throw new ObjectDisposedException(nameof(EconomyService));
                RequireMutationAllowedLocked();
                ApplyUnannouncedImportsLocked(store);
                var balance = LazyLoadBigBalance(currencyId);
                applied = ReceiptIdsLocked(currencyId).Add(receiptId);
                if (applied)
                {
                    balance.SetByService(Normalize(balance.Value + amount));
                    if (validator != null) QueueEarnNoticeLocked(currencyId, new PendingEarnNotice { BigAmount = amount, Reason = reason, BigValidator = validator });
                }
            }
            ConfirmReceiptBalance(currencyId, store);
            return applied;
        }

        private IPlayerPrefsService RequireReceiptStore(string currencyId, string receiptId)
        {
            if (string.IsNullOrEmpty(currencyId)) throw new ArgumentException("A currency id is required.", nameof(currencyId));
            if (string.IsNullOrWhiteSpace(receiptId)) throw new ArgumentException("A receipt id is required.", nameof(receiptId));
            EconomyWalletCodec.ValidateReceiptId(receiptId);
            if (_disposed || _disposing) throw new ObjectDisposedException(nameof(EconomyService));
            var store = Store ?? throw new InvalidOperationException("Receipt-keyed earnings require a confirming economy store.");
            if (!store.CanConfirmSaves)
                throw new NotSupportedException("Receipt-keyed earnings need a store that confirms saves; "
                    + store.GetType().Name + " cannot. Use EncryptedStorageService (issue #475).");
            return store;
        }

        private HashSet<string> ReceiptIdsLocked(string currencyId)
        {
            if (!_receiptIds.TryGetValue(currencyId, out var ids))
                _receiptIds.Add(currencyId, ids = new HashSet<string>(StringComparer.Ordinal));
            return ids;
        }

        private void QueueEarnNoticeLocked(string currencyId, PendingEarnNotice notice)
        {
            if (!_pendingEarnNotices.TryGetValue(currencyId, out var list))
                _pendingEarnNotices.Add(currencyId, list = new List<PendingEarnNotice>());
            list.Add(notice);
        }

        private void ConfirmReceiptBalance(string currencyId, IPlayerPrefsService store)
        {
            // Detach the notices in the same lock as the staging write: exactly the receipts in the written payload.
            List<PendingEarnNotice> due = null;
            WalletWritten state;
            lock (_balanceLock)
            using (store.HoldImports())
            {
                if (_disposed || _disposing) throw new ObjectDisposedException(nameof(EconomyService));
                ApplyUnannouncedImportsLocked(store);
                // An import that cannot be decoded dropped the wallet and with it this earn: refuse as a first touch does.
                if (!_receiptIds.ContainsKey(currencyId))
                    throw new IOException("[Economy] The wallet of '" + currencyId + "' was replaced by an import that cannot be decoded; the earn was not kept.");
                WriteReceiptBalanceLocked(currencyId, store, _receiptIds[currencyId]);
                state = WalletStateLocked(currencyId, store, _receiptIds[currencyId]);
                if (_pendingEarnNotices.TryGetValue(currencyId, out due)) _pendingEarnNotices.Remove(currencyId);
            }
            try
            {
                // Retry even for a duplicate: the previous call may have changed RAM but
                // failed its commit. Never infer persistence from the in-memory receipt set.
                // The wallet key holds the balance and the receipts: confirm it alone where the store can (#469).
                if (!store.CanConfirmKeys) store.SaveOrThrow();
                else if (!store.TrySaveKeys(new[] { EconomyWalletCodec.Key(currencyId) }))
                    throw new IOException("[Economy] The receipt wallet of '" + currencyId + "' could not be saved.");
            }
            catch
            {
                if (due != null)
                    lock (_balanceLock)
                    {
                        if (_pendingEarnNotices.TryGetValue(currencyId, out var queued)) due.AddRange(queued);
                        _pendingEarnNotices[currencyId] = due; // staged ones first, then what was queued meanwhile
                    }
                throw;
            }
            lock (_balanceLock) _walletsWritten[currencyId] = state; // confirmed: the next flush skips it unless it changes (#450)
            if (due == null) return;
            foreach (var n in due)
            {
                if (n.BigValidator != null) _ = SafeValidateBigEarnAsync(n.BigValidator, currencyId, n.BigAmount, n.Reason);
                else if (NetworkValidator != null) _ = SafeValidateEarnAsync(currencyId, n.Amount, n.Reason);
            }
        }

        private void WriteReceiptBalanceLocked(string currencyId, IPlayerPrefsService store, HashSet<string> receipts)
        {
            RequireMutationAllowedLocked();
            _stagingReceiptWallet = true;
            try
            {
                bool isBig = _bigBalances.TryGetValue(currencyId, out var big);
                long balance = !isBig && _balances.TryGetValue(currencyId, out var value) ? value.Value : 0;
                _walletTails.TryGetValue(currencyId, out var tail);
                string wallet = EconomyWalletCodec.Encode(balance, isBig ? big.Value : default, isBig, receipts, ref tail);
                _walletTails[currencyId] = tail;
                store.SetString(EconomyWalletCodec.Key(currencyId), wallet);
            }
            finally
            {
                _stagingReceiptWallet = false;
                var completed = _walletStagingDone;
                _walletStagingDone = null;
                completed?.TrySetResult(true);
            }
        }

        private void RequireMutationAllowedLocked()
        {
            if (_stagingReceiptWallet)
                throw new InvalidOperationException("An economy store must not mutate or dispose the economy while writing its wallet payload.");
        }

        private Task WaitForWalletStagingAsync()
        {
            lock (_balanceLock)
            {
                if (!_stagingReceiptWallet) return Task.CompletedTask;
                // A previously accepted spend can be rejected inline by a store callback.
                // It must wait for the setter, not lose its refund to the mutation guard.
                return (_walletStagingDone ??= new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }

        // Under the lock: the run-time reason a spend cannot start.
        private EconomyRefusal RefusalLocked(string currencyId)
        {
            RequireMutationAllowedLocked();
            return _disposed || _disposing ? EconomyRefusal.Disposed
                : string.IsNullOrEmpty(currencyId) ? EconomyRefusal.InvalidCurrencyId
                : EconomyRefusal.None;
        }

        // #196: an amount outside the method's range is a programming error, never a silent no-op.
        private static void RequirePositive(long amount)
        {
            if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount), amount, "The amount must be positive.");
        }

        private static void RequireNonnegative(long amount)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount), amount, "The amount must not be negative.");
        }

        private static void RequirePositive(BigDouble amount)
        {
            if (!IsFiniteNonnegative(amount) || amount.Mantissa == 0)
                throw new ArgumentOutOfRangeException(nameof(amount), "The amount must be finite and positive.");
        }

        private static void RequireNonnegative(BigDouble amount)
        {
            if (!IsFiniteNonnegative(amount))
                throw new ArgumentOutOfRangeException(nameof(amount), "The amount must be finite and not negative.");
        }

        // Reads are lock-free (ConcurrentDictionary.TryGetValue); the
        // explicit lock is taken ONLY on the create path and in Spend/Earn/SetBalance —
        // where the check-then-mutate sequence on SecureObservableLong.Value must be
        // atomic against other mutators (two concurrent Spends could both pass the
        // CanAfford check). Do NOT remove the lock from mutation paths.
        public IReadOnlyObservableProperty<long> GetObservableBalance(string currencyId)
        {
            if (_disposed || _disposing || string.IsNullOrEmpty(currencyId)) return null;
            if (_balances.TryGetValue(currencyId, out var existing))
                return existing;

            PrefetchSaved(currencyId);
            lock (_balanceLock)
            {
                if (_disposed || _disposing) return null;
                return LazyLoadBalance(currencyId);
            }
        }

        private readonly struct SavedBalance
        {
            public readonly bool HasBig;
            public readonly BigDouble Big;
            public readonly bool HasLong;
            public readonly long Long;
            public readonly HashSet<string> ReceiptIds;
            public SavedBalance(bool hasBig, BigDouble big, bool hasLong, long value, HashSet<string> receiptIds = null)
            { HasBig = hasBig; Big = big; HasLong = hasLong; Long = value; ReceiptIds = receiptIds; }
        }

        // Outside the lock, before every path that may create a currency. A loaded currency costs one
        // lock-free lookup and no allocation (GCA5); either loaded view is authoritative for
        // creating the other view, so it must not read storage again.
        private void PrefetchSaved(string currencyId)
        {
            if (!TryPrefetchSaved(currencyId, out var unavailableKey)) throw UnavailableBalance(unavailableKey);
        }

        private bool TryPrefetchSaved(string currencyId, out string unavailableKey)
        {
            unavailableKey = null;
            if (_disposed || _disposing || string.IsNullOrEmpty(currencyId) || _balances.ContainsKey(currencyId)
                || _bigBalances.ContainsKey(currencyId) || _prefetched.ContainsKey(currencyId)) return true;
            SavedBalance saved;
            int imports;
            do
            {
                imports = Volatile.Read(ref _importCount);
                if (!TryReadSaved(currencyId, out saved, out unavailableKey)) return false;
            } while (imports != Volatile.Read(ref _importCount)); // an import landed during the read: it may be stale
            _prefetched[currencyId] = saved;
            return true;
        }

        private SavedBalance ReadSaved(string currencyId)
        {
            if (TryReadSaved(currencyId, out var saved, out var unavailableKey)) return saved;
            throw UnavailableBalance(unavailableKey);
        }

        private bool TryReadSaved(string currencyId, out SavedBalance saved, out string unavailableKey)
        {
            saved = default;
            unavailableKey = EconomyWalletCodec.Key(currencyId);
            var store = Store;
            if (store == null) return true;
            SubscribeTo(store);
            try
            {
                var walletStatus = store.TryGetString(unavailableKey, out var wallet);
                if (walletStatus == StorageReadStatus.Unreadable) return false;
                if (walletStatus == StorageReadStatus.Present || store.HasKey(unavailableKey))
                {
                    if (!EconomyWalletCodec.TryDecode(wallet, out var amount, out var bigAmount, out bool isBig, out var receipts))
                        return false;
                    saved = new SavedBalance(isBig, bigAmount, !isBig, amount, receipts);
                    return true;
                }
                unavailableKey = BigKeyPrefix + currencyId;
                if (!TryHasSavedValue(store, unavailableKey, out bool present)) return false;
                if (present)
                {
                    var big = store.GetBigDouble(unavailableKey, new BigDouble { Mantissa = double.NaN });
                    if (double.IsNaN(big.Mantissa) || double.IsInfinity(big.Mantissa)) return false;
                    saved = new SavedBalance(true, big, false, 0L);
                    return true;
                }
                unavailableKey = LongKeyPrefix + currencyId;
                if (!TryHasSavedValue(store, unavailableKey, out present)) return false;
                if (!present) return true;
                long value = store.GetLong(unavailableKey, long.MinValue);
                // Native typed stores own their decoding, including legacy locales.
                if (value == long.MinValue && store.GetLong(unavailableKey, long.MaxValue) != long.MinValue) return false;
                saved = new SavedBalance(false, BigDouble.Zero, true, value);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Custom stores may still throw; built-in stores report their read status.
                return false;
            }
        }

        private static bool TryHasSavedValue(IPlayerPrefsService store, string key, out bool present)
        {
            var status = store.TryGetString(key, out _);
            // Custom typed stores may have a native numeric key without a string projection.
            present = status == StorageReadStatus.Present || (status == StorageReadStatus.Absent && store.HasKey(key));
            return status != StorageReadStatus.Unreadable;
        }

        private static IOException UnavailableBalance(string key)
            => new IOException($"[Economy] Saved balance '{key}' is unreadable or cannot be decoded. Restore the saved data and retry; no balance was created.");

        // Under the lock: the prefetched read, or (a creating path that raced the prefetch) a direct read.
        private SavedBalance TakeSaved(string currencyId)
            => _prefetched.TryRemove(currencyId, out var saved) ? saved : ReadSaved(currencyId);

        // Must be called under _balanceLock.
        private SecureObservableLong LazyLoadBalance(string currencyId)
            => _balances.TryGetValue(currencyId, out var prop) ? prop : CreateBalanceLocked(currencyId);

        private SecureObservableLong CreateBalanceLocked(string currencyId)
        {
            var saved = _bigBalances.ContainsKey(currencyId) ? default : TakeSaved(currencyId);
            if (saved.ReceiptIds != null) _receiptIds[currencyId] = saved.ReceiptIds;
            // A persisted promotion remains canonical after restart, including for old
            // callers which only use the long API.
            if (!_bigBalances.ContainsKey(currencyId) && saved.HasBig)
                CreateBigBalanceLocked(currencyId, saved);
            long savedAmount = _bigBalances.TryGetValue(currencyId, out var big)
                ? ProjectLong(big.Value)
                : saved.Long;
            var prop = new SecureObservableLong(Math.Max(0, savedAmount));
            _balances[currencyId] = prop;
            return prop;
        }

        // ─── BigDouble Idle / Incremental API Implementation ───

        public BigDouble GetBigBalance(string currencyId)
        {
            var prop = GetObservableBigBalance(currencyId);
            return prop?.Value ?? BigDouble.Zero;
        }

        public bool CanAffordBig(string currencyId, BigDouble amount)
        {
            RequireNonnegative(amount);
            if (amount.Mantissa == 0) return true;
            // the amount SpendBig would take: a price built field by field is normalized and capped first (issue #232)
            return GetBigBalance(currencyId) >= Normalize(amount);
        }

        public bool SpendBig(string currencyId, BigDouble amount, string reason = "") => SpendBig(currencyId, amount, out _, reason);

        public bool SpendBig(string currencyId, BigDouble amount, out EconomyRefusal refusal, string reason = "")
        {
            RequirePositive(amount);
            var validator = RequireBigValidator();
            amount = Normalize(amount);

            PrefetchSaved(currencyId);
            lock (_balanceLock)
            {
                ApplyUnannouncedImportsLocked(Store);
                refusal = RefusalLocked(currencyId);
                if (refusal != EconomyRefusal.None) return false;
                var prop = LazyLoadBigBalance(currencyId);
                if (prop.Value < amount)
                {
                    refusal = EconomyRefusal.InsufficientBalance;
                    return false;
                }
                prop.SetByService(prop.Value - amount);
            }

            SchedulePersist();
            if (validator != null) _ = ReconcileBigSpendAsync(validator, currencyId, amount, reason);
            return true;
        }

        public void EarnBig(string currencyId, BigDouble amount, string reason = "")
        {
            RequirePositive(amount);
            var validator = RequireBigValidator();
            amount = Normalize(amount);

            PrefetchSaved(currencyId);
            bool ended;
            lock (_balanceLock)
            {
                ended = _disposed || _disposing;
                if (!ended && !string.IsNullOrEmpty(currencyId))
                {
                    RequireMutationAllowedLocked();
                    ApplyUnannouncedImportsLocked(Store);
                    var prop = LazyLoadBigBalance(currencyId);
                    prop.SetByService(Normalize(prop.Value + amount));
                }
            }
            if (ended) { WarnEnded("EarnBig", currencyId, amount); return; }
            if (string.IsNullOrEmpty(currencyId)) return;

            SchedulePersist();
            if (validator != null) _ = SafeValidateBigEarnAsync(validator, currencyId, amount, reason);
        }

        public void SetBigBalance(string currencyId, BigDouble amount)
        {
            RequireNonnegative(amount);
            RequireBigValidator();
            amount = Normalize(amount);
            PrefetchSaved(currencyId);
            bool ended;
            lock (_balanceLock)
            {
                ended = _disposed || _disposing;
                if (!ended && !string.IsNullOrEmpty(currencyId))
                {
                    RequireMutationAllowedLocked();
                    ApplyUnannouncedImportsLocked(Store);
                    LazyLoadBigBalance(currencyId).SetByService(amount);
                }
            }
            if (ended) { WarnEnded("SetBigBalance", currencyId, amount); return; }
            if (string.IsNullOrEmpty(currencyId)) return;
            SchedulePersist();
        }

        public IReadOnlyObservableProperty<BigDouble> GetObservableBigBalance(string currencyId)
        {
            if (_disposed || _disposing || string.IsNullOrEmpty(currencyId)) return null;
            if (_bigBalances.TryGetValue(currencyId, out var existing))
                return existing;

            PrefetchSaved(currencyId);
            lock (_balanceLock)
            {
                if (_disposed || _disposing) return null;
                return LazyLoadBigBalance(currencyId);
            }
        }

        // Must be called under _balanceLock. Promotion is one-way per currency.
        private SecureObservableBigDouble LazyLoadBigBalance(string currencyId)
            => _bigBalances.TryGetValue(currencyId, out var prop) ? prop
                : CreateBigBalanceLocked(currencyId, _balances.ContainsKey(currencyId) ? default : TakeSaved(currencyId));

        // Split from the lookup: the OnChanged lambda captures currencyId, and C# allocates a captured
        // parameter's closure on method entry, so in one method every big Earn/Spend paid for it.
        private SecureObservableBigDouble CreateBigBalanceLocked(string currencyId, SavedBalance saved)
        {
            if (saved.ReceiptIds != null) _receiptIds[currencyId] = saved.ReceiptIds;
            BigDouble savedAmount = BigDouble.Zero;
            if (saved.HasBig)
            {
                savedAmount = saved.Big;
            }
            else if (_balances.TryGetValue(currencyId, out var existingLong))
            {
                savedAmount = new BigDouble(existingLong.Value);
            }
            else if (saved.HasLong)
            {
                savedAmount = new BigDouble(saved.Long);
            }
            savedAmount = IsFiniteNonnegative(savedAmount) ? Normalize(savedAmount) : BigDouble.Zero;
            var prop = new SecureObservableBigDouble(savedAmount, $"EcoBig_{currencyId}");
            _bigBalances[currencyId] = prop;
            prop.OnChanged((_, value) =>
            {
                lock (_balanceLock)
                {
                    if (_disposed || _disposing) return;
                    ProjectLegacyLocked(currencyId, value);
                }
            });
            ProjectLegacyLocked(currencyId, savedAmount);
            return prop;
        }

        private static bool IsFiniteNonnegative(BigDouble value)
            => !double.IsNaN(value.Mantissa) && !double.IsInfinity(value.Mantissa) && value.Mantissa >= 0;

        private static BigDouble Normalize(BigDouble value)
        {
            var normalized = new BigDouble(value.Mantissa, value.Exponent);
            return normalized > BigDouble.MaxValue ? BigDouble.MaxValue : normalized;
        }

        private INetworkBigEconomyValidator RequireBigValidator()
        {
            if (NetworkValidator == null) return null;
            if (NetworkValidator is INetworkBigEconomyValidator validator) return validator;
            throw new NotSupportedException("The configured economy backend does not validate BigDouble transactions.");
        }

        private static long ProjectLong(BigDouble value)
        {
            if (!IsFiniteNonnegative(value) || value.Mantissa == 0) return 0;
            if (value >= new BigDouble(long.MaxValue)) return long.MaxValue;
            double number = (double)value;
            if (number >= 9223372036854775808d) return long.MaxValue;
            // (double)115 reads 114.99999999999999: take the nearest whole number within the representation error (1e-15 relative), else floor,
            // so the long view never exceeds the balance Spend checks (1e-12 read 999999999999.6 as 1e12, #504).
            double nearest = Math.Round(number);
            return Math.Abs(number - nearest) <= nearest * 1e-15 ? (long)nearest : (long)number;
        }

        private void ProjectLegacyLocked(string currencyId, BigDouble value)
        {
            if (_balances.TryGetValue(currencyId, out var legacy)) legacy.SetByService(ProjectLong(value));
        }

        private void AddBalanceLocked(string currencyId, long amount)
        {
            RequireMutationAllowedLocked();
            var prop = LazyLoadBalance(currencyId);
            if (_bigBalances.TryGetValue(currencyId, out var big)) big.SetByService(Normalize(big.Value + new BigDouble(amount)));
            else if (amount > long.MaxValue - prop.Value)
            {
                prop.SetByService(long.MaxValue);
                // the rest of the amount is lost: every build's log says so once per currency (R3-13, #314)
                if ((_cappedLogged ??= new HashSet<string>()).Add(currencyId))
                    NexusLog.WarnAlways($"[Economy] '{currencyId}' reached long.MaxValue; Earn drops what does not fit. Use EarnBig for this currency.");
            }
            else
            {
                prop.SetByService(prop.Value + amount);
            }
        }
        /// <summary>
        /// Schedules a balance persist. With a <see cref="SaveThrottler"/> bound, per-mutation
        /// writes coalesce into one batched flush every throttle window (the action always
        /// saves ALL currencies, so a single batched flush can never drop a currency).
        /// Without one, persists immediately (previous behavior).
        /// </summary>
        private void SchedulePersist()
        {
            if (_disposed || _disposing) return;
            if (SaveThrottler != null)
            {
                // Cached: a method group converts to a new delegate on every call.
                SaveThrottler.TryRequestSave(SaveOwner, _persistAllBalancesNow ??= PersistAllBalancesNow);
            }
            else
            {
                PersistNowOrWarn();
            }
        }

        // Without a throttler the flush runs on the caller's path: a failed write is logged, its keys stay pending for the next
        // save, and the caller goes on (#466). A throttler gets the exception itself.
        private void PersistNowOrWarn()
        {
            try { PersistAllBalancesNow(); }
            catch (IOException ex) { NexusLog.WarnAlways(ex.Message); }
        }

        /// <exception cref="IOException">A key of this flush was not written (#466): a game that writes its own save after the wallet
        /// (ChipCrisis ADR-0020) holds it. Only the wallet's keys count, so another key that cannot be written does not stop the flush.</exception>
        private void PersistAllBalancesNow()
        {
            var store = Store;
            if (store == null) return;
            var keys = new List<string>();
            List<KeyValuePair<string, WalletWritten>> written = null;
            lock (_balanceLock)
            using (store.HoldImports()) // no import commits between the drain and the writes below (#505)
            {
                if (_disposed) return;
                RequireMutationAllowedLocked();
                ApplyUnannouncedImportsLocked(store);
                foreach (var kvp in _balances)
                {
                    if (!_bigBalances.ContainsKey(kvp.Key))
                    {
                        if (_receiptIds.TryGetValue(kvp.Key, out var receipts))
                        {
                            FlushReceiptWalletLocked(kvp.Key, store, receipts, keys, ref written);
                        }
                        else
                        {
                            string key = LongKeyPrefix + kvp.Key;
                            store.SetLong(key, kvp.Value.Value);
                            keys.Add(key);
                        }
                    }
                }
                foreach (var kvp in _bigBalances)
                {
                    if (_receiptIds.TryGetValue(kvp.Key, out var receipts))
                    {
                        FlushReceiptWalletLocked(kvp.Key, store, receipts, keys, ref written);
                        continue;
                    }
                    string bigKey = BigKeyPrefix + kvp.Key;
                    store.SetBigDouble(bigKey, kvp.Value.Value);
                    keys.Add(bigKey);
                    // The legacy long key goes once, after the first write of the big one (#300): each flush deleted it
                    // again, with the store's disk checks under this lock.
                    if (_legacyKeyDeleted.Add(kvp.Key))
                    {
                        string legacyKey = LongKeyPrefix + kvp.Key;
                        store.DeleteKey(legacyKey);
                        keys.Add(legacyKey);
                    }
                }
            }
            // Flush outside the lock (may hit disk) — mirrors ProgressionService.PersistNow.
            if (!store.TrySaveKeys(keys))
                throw new IOException("[Economy] The wallet flush could not write: " + string.Join(", ", keys) + ". The balances stay in memory and the next save retries them.");
            if (written == null) return;
            lock (_balanceLock)
                foreach (var w in written) _walletsWritten[w.Key] = w.Value;
        }

        // Under _balanceLock. Writes the wallet unless the last confirmed write already held this state (#450).
        private void FlushReceiptWalletLocked(string currencyId, IPlayerPrefsService store, HashSet<string> receipts,
            List<string> keys, ref List<KeyValuePair<string, WalletWritten>> written)
        {
            WalletWritten now = WalletStateLocked(currencyId, store, receipts);
            if (_walletsWritten.TryGetValue(currencyId, out var last) && last.Matches(now)) return;
            WriteReceiptBalanceLocked(currencyId, store, receipts);
            keys.Add(EconomyWalletCodec.Key(currencyId));
            (written ??= new List<KeyValuePair<string, WalletWritten>>()).Add(new KeyValuePair<string, WalletWritten>(currencyId, now));
        }

        /// <summary>
        /// Awaits the network spend validation and, if the server REJECTS the spend,
        /// restores the optimistically-deducted amount (bounded at <see cref="long.MaxValue"/>).
        /// Fire-and-forget on purpose: the local commit must never block the caller.
        /// </summary>
        private async Task ReconcileSpendAsync(string currencyId, long amount, string reason)
        {
            try
            {
                bool approved = await NetworkValidator.ValidateSpendAsync(currencyId, amount, reason);
                if (approved) return;
                await WaitForWalletStagingAsync();
                PrefetchSaved(currencyId);
                lock (_balanceLock)
                {
                    if (_disposed || _disposing) return;
                    AddBalanceLocked(currencyId, amount);
                }
                // No stale callback may schedule work after teardown. Persist actions also
                // check the lifetime under the balance lock when a throttler invokes them.
                if (_disposed || _disposing) return;
                if (SaveThrottler != null) SaveThrottler.ForceSave(SaveOwner, PersistAllBalancesNow);
                else PersistNowOrWarn();
                NexusLog.WarnAlways($"[Economy] Server rejected spend of {amount} '{currencyId}' — balance restored.");
                SignalBus?.FireThreadSafe(new SpendRefundedSignal(currencyId, amount, new BigDouble(amount), reason));
            }
            catch (Exception ex)
            {
                // Network failure: keep the optimistic balance; a later reconciliation (or the
                // server's authoritative ledger) settles the difference. Surface for debugging.
                NexusLog.WarnAlways($"[Economy] Spend validation failed for '{currencyId}': {ex.Message}");
            }
        }

        /// <summary>Fire-and-forget earn validation wrapper so unobserved task exceptions never escape.</summary>
        private async Task SafeValidateEarnAsync(string currencyId, long amount, string reason)
        {
            try
            {
                await NetworkValidator.ValidateEarnAsync(currencyId, amount, reason);
            }
            catch (Exception ex)
            {
                NexusLog.WarnAlways($"[Economy] Earn validation failed for '{currencyId}': {ex.Message}");
            }
        }

        private async Task ReconcileBigSpendAsync(INetworkBigEconomyValidator validator, string currencyId, BigDouble amount, string reason)
        {
            try
            {
                if (await validator.ValidateSpendBigAsync(currencyId, amount, reason)) return;
                await WaitForWalletStagingAsync();
                PrefetchSaved(currencyId);
                lock (_balanceLock)
                {
                    if (_disposed || _disposing) return;
                    RequireMutationAllowedLocked();
                    var prop = LazyLoadBigBalance(currencyId);
                    prop.SetByService(Normalize(prop.Value + amount));
                }
                if (_disposed || _disposing) return;
                if (SaveThrottler != null) SaveThrottler.ForceSave(SaveOwner, PersistAllBalancesNow);
                else PersistNowOrWarn();
                NexusLog.WarnAlways($"[Economy] Server rejected spend of {amount} '{currencyId}' — balance restored.");
                SignalBus?.FireThreadSafe(new SpendRefundedSignal(currencyId, ProjectLong(amount), amount, reason));
            }
            catch (Exception ex) { NexusLog.WarnAlways($"[Economy] Big spend validation failed for '{currencyId}': {ex.Message}"); }
        }

        private async Task SafeValidateBigEarnAsync(INetworkBigEconomyValidator validator, string currencyId, BigDouble amount, string reason)
        {
            try { await validator.ValidateEarnBigAsync(currencyId, amount, reason); }
            catch (Exception ex) { NexusLog.WarnAlways($"[Economy] Big earn validation failed for '{currencyId}': {ex.Message}"); }
        }

        private void SubscribeTo(IPlayerPrefsService store)
        {
            lock (_subscribeLock)
            {
                if (_subscribedStore != null || _disposed || _disposing) return;
                _subscribedStore = store;
                store.KeyImported += OnKeyImported;
            }
        }

        private static string ImportedCurrency(string key)
        {
            if (key.StartsWith(EconomyWalletCodec.KeyPrefix, StringComparison.Ordinal)) return key.Substring(EconomyWalletCodec.KeyPrefix.Length);
            if (key.StartsWith(BigKeyPrefix, StringComparison.Ordinal)) return key.Substring(BigKeyPrefix.Length);
            if (key.StartsWith(LongKeyPrefix, StringComparison.Ordinal)) return key.Substring(LongKeyPrefix.Length);
            return null;
        }

        // #505: a successful import replaced a key. A loaded currency re-reads it in place (its observables keep their subscribers);
        // one that is not loaded reads it at its first touch. The storage lock is already released; this takes _balanceLock, then the store.
        private void OnKeyImported(string key)
        {
            string currencyId = string.IsNullOrEmpty(key) ? null : ImportedCurrency(key);
            if (currencyId == null) return;
            string discarded;
            Interlocked.Increment(ref _importCount);
            lock (_balanceLock)
            {
                if (_disposed || _disposing) return;
                // Takes every pending import, this one included, so none stays in the store for a later drain to count again (#517).
                ApplyUnannouncedImportsLocked(Store);
                if (_takenBeforeNotice.TryGetValue(key, out int taken))
                {
                    if (taken > 1) _takenBeforeNotice[key] = taken - 1; else _takenBeforeNotice.Remove(key);
                    return;
                }
                discarded = ApplyImportLocked(currencyId);
            }
            if (discarded != null)
                NexusLog.WarnAlways($"[Economy] An import replaced the loaded '{currencyId}' ({discarded}); an unsaved change of it was discarded.");
        }

        // A flush that runs between an import's commit and its notification would write the old RAM balance over the import, and the
        // notification would then read that same value and see no change (#505): the flush takes such imports in first. Every path
        // that changes or judges a balance does the same (one rule), and a path that writes the store holds imports off while it
        // does (HoldImports), so an import cannot commit between the drain and the write. Under _balanceLock.
        private void ApplyUnannouncedImportsLocked(IPlayerPrefsService store)
        {
            if (store == null) return;
            SubscribeTo(store); // subscribed before the take, so the notification of every key taken here reaches OnKeyImported
            bool subscribed = ReferenceEquals(store, Volatile.Read(ref _subscribedStore));
            foreach (string key in store.TakeUnannouncedImportedKeys())
            {
                string currencyId = ImportedCurrency(key);
                if (currencyId == null) continue;
                if (subscribed) { _takenBeforeNotice.TryGetValue(key, out int taken); _takenBeforeNotice[key] = taken + 1; }
                Interlocked.Increment(ref _importCount);
                string discarded = ApplyImportLocked(currencyId);
                if (discarded != null)
                    NexusLog.WarnAlways($"[Economy] An import replaced the loaded '{currencyId}' ({discarded}); an unsaved change of it was discarded.");
            }
        }

        // Under _balanceLock. Returns "old -> new" when a loaded balance changed, else null.
        private string ApplyImportLocked(string currencyId)
        {
            string discarded = null;
            {
                _prefetched.TryRemove(currencyId, out _);
                bool hasLong = _balances.TryGetValue(currencyId, out var longBalance);
                bool hasBig = _bigBalances.TryGetValue(currencyId, out var bigBalance);
                bool parked = false;
                if (!hasLong && !hasBig)
                {
                    parked = _parkedLong.ContainsKey(currencyId) || _parkedBig.ContainsKey(currencyId);
                    if (!parked) return null;
                }
                if (!TryReadSaved(currencyId, out var saved, out var unreadableKey))
                {
                    if (parked) return null; // already out of RAM; still unreadable
                    // Restart equivalence: the currency leaves RAM, so every touch meets the same unreadable first-touch refusal as
                    // on a fresh service, and no flush can write the old balance over the import. Its observables keep their
                    // subscribers, parked until a valid import (#505).
                    if (_balances.TryRemove(currencyId, out var oldLong)) _parkedLong[currencyId] = oldLong;
                    if (_bigBalances.TryRemove(currencyId, out var oldBig)) _parkedBig[currencyId] = oldBig;
                    _receiptIds.Remove(currencyId);
                    _walletTails.Remove(currencyId);
                    _pendingEarnNotices.Remove(currencyId);
                    _legacyKeyDeleted.Remove(currencyId);
                    NexusLog.WarnAlways($"[Economy] The imported '{unreadableKey}' of '{currencyId}' cannot be decoded: the loaded balance was dropped and every touch is refused until a valid import or restore.");
                    return null;
                }
                if (parked)
                {
                    if (_parkedLong.TryGetValue(currencyId, out longBalance)) { _balances[currencyId] = longBalance; hasLong = true; }
                    if (_parkedBig.TryGetValue(currencyId, out bigBalance)) { _bigBalances[currencyId] = bigBalance; hasBig = true; }
                    _parkedLong.Remove(currencyId);
                    _parkedBig.Remove(currencyId);
                }
                BigDouble before = hasBig ? bigBalance.Value : new BigDouble(longBalance.Value);
                _walletTails.Remove(currencyId);
                _pendingEarnNotices.Remove(currencyId);
                if (saved.ReceiptIds != null) _receiptIds[currencyId] = saved.ReceiptIds; else _receiptIds.Remove(currencyId);
                BigDouble after;
                if (hasBig || saved.HasBig)
                {
                    after = saved.HasBig ? saved.Big : new BigDouble(saved.Long);
                    after = IsFiniteNonnegative(after) ? Normalize(after) : BigDouble.Zero;
                    if (hasBig) bigBalance.SetByService(after);
                    else
                    {
                        longBalance.SetByService(ProjectLong(after));
                        CreateBigBalanceLocked(currencyId, saved); // an imported BigDouble record promotes the currency, as a first touch would
                    }
                }
                else
                {
                    longBalance.SetByService(Math.Max(0, saved.Long));
                    after = new BigDouble(longBalance.Value);
                }
                if (!parked && before != after) discarded = $"{before} -> {after}";
            }
            return discarded;
        }

        public override void Dispose()
        {
            lock (_balanceLock)
            {
                if (_disposed || _disposing) return;
                RequireMutationAllowedLocked();
                _disposing = true;
            }
            try
            {
                // ForceSave may queue behind an in-flight save. Commit the final state
                // directly before clearing it; queued actions become harmless after disposal.
                PersistAllBalancesNow();
            }
            catch (Exception ex) { NexusLog.WarnAlways($"[Economy] Final persist failed on dispose: {ex.Message}"); }
            finally
            {
                lock (_subscribeLock)
                {
                    if (_subscribedStore != null) _subscribedStore.KeyImported -= OnKeyImported;
                    _subscribedStore = null;
                }
                lock (_balanceLock)
                {
                    _disposed = true;
                    foreach (var kvp in _balances) kvp.Value.ClearOnChanged();
                    _balances.Clear();
                    foreach (var kvp in _bigBalances) kvp.Value.ClearOnChanged();
                    _bigBalances.Clear();
                    foreach (var kvp in _parkedLong) kvp.Value.ClearOnChanged();
                    _parkedLong.Clear();
                    foreach (var kvp in _parkedBig) kvp.Value.ClearOnChanged();
                    _parkedBig.Clear();
                    _prefetched.Clear();
                    _receiptIds.Clear();
                    _walletTails.Clear();
                    _pendingEarnNotices.Clear();
                }
            }
        }
    }
}
