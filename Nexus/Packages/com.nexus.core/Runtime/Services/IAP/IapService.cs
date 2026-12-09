using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Core.Services;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nexus.Core.Services
{
    public enum ProductType
    {
        Consumable,
        NonConsumable,
        Subscription
    }

    public class ProductDefinition
    {
        public string Id { get; set; }
        public ProductType Type { get; set; }
        /// <summary>The catalog price shown until the store reports its localized one; null (the default) shows none (#163).</summary>
        public string PriceString { get; set; }
    }

    public interface IIapStoreAdapter
    {
        void Initialize(List<ProductDefinition> products, Action<bool> onInitialized);
        void Purchase(string productId, Action<bool, string> onComplete);
        void Restore(Action<bool> onComplete);
        bool IsOwned(string productId);
    }

    public interface IIapService
    {
        void SetStoreAdapter(IIapStoreAdapter adapter);
        void RegisterProducts(params ProductDefinition[] products);
        void PurchaseProduct(string productId, Action<bool, string> onComplete);
        void RestorePurchases(Action<bool> onComplete);
        /// <summary>True only when the store says the product is owned; false also while ownership is unknown (see <see cref="GetOwnership"/>).</summary>
        bool IsProductOwned(string productId);
        /// <summary>Owned, NotOwned, or Unknown until the store answered what this account owns (offline, or before Play Billing returns purchases).</summary>
        Ownership GetOwnership(string productId);
        ProductDefinition GetProduct(string productId);

        /// <summary>Purchase with a structured result; bool-only adapters are mapped to Purchased, Unavailable or Failed.</summary>
        void Purchase(string productId, Action<PurchaseOutcome> onOutcome);
        /// <summary>The store's localized price when the adapter reports one, else the catalog's <see cref="ProductDefinition.PriceString"/>, else null.</summary>
        string GetLocalizedPrice(string productId);
        /// <summary>True when purchases can be attempted now: the adapter reports availability; without an adapter, false in every build.</summary>
        bool IsStoreAvailable { get; }
        /// <summary>True from <see cref="SetStoreAdapter"/> until the store answers its start (issue #467); <see cref="StoreChanged"/>
        /// fires when a start that was still running at that call's return ends. Show "loading" while true, "unavailable" only after.</summary>
        bool IsStoreStarting => false;
        /// <summary>Raised when the adapter reports a store change (connected, products or purchases fetched, restore), and when a start ends (<see cref="IsStoreStarting"/>).</summary>
        event Action StoreChanged;
        /// <summary>A paid consumable the game did not request in this session (issue #204): grant it here. Subscribe before
        /// <see cref="SetStoreAdapter"/>: the store's purchase fetch at its start reports one. Without a handler the adapter leaves
        /// the order unconfirmed and warns. Dedupe by the transaction id: an order whose confirm failed is reported again.</summary>
        event UnrequestedPurchaseHandler UnrequestedPurchase;
    }

    [Preserve]
    public class IapService : NexusService<IIapService>, IIapService
    {
        // Guards adapter swap and read-use hand-off. The catalog has its own lock;
        // the adapter is a separate mutable reference that SetStoreAdapter/Purchase/
        // Restore/Ownership/OnDispose touch from potentially different threads, so it
        // needs its own discipline (mirrors AdService's _lock pattern).
        private readonly object _adapterLock = new();
        private IIapStoreAdapter _adapter;
        // The adapter whose Initialize answered true: a store-info-less adapter is available and its ownership known only then (#183)
        private IIapStoreAdapter _startedAdapter;
        // The adapter whose Initialize has not answered yet (#467); under _adapterLock
        private IIapStoreAdapter _startingAdapter;
        private bool _disposed; // under _adapterLock, as AdService's _disposeState (#392): a disposed service takes no adapter (#453)
        public event Action StoreChanged;
        private readonly Action _forwardStoreChanged;
        // The game's handlers. The service subscribes to the adapter only while the game has one, so an adapter can tell that
        // nothing grants a purchase and keep the order (issue #204).
        private UnrequestedPurchaseHandler _unrequested;
        private readonly UnrequestedPurchaseHandler _forwardUnrequested;
        private readonly Dictionary<string, ProductDefinition> _catalog = new();

        public IapService()
        {
            _forwardStoreChanged = () => StoreChanged?.Invoke();
            _forwardUnrequested = (productId, transactionId) => _unrequested?.Invoke(productId, transactionId);
        }

        public event UnrequestedPurchaseHandler UnrequestedPurchase
        {
            add
            {
                lock (_adapterLock)
                {
                    bool first = _unrequested == null;
                    _unrequested += value;
                    if (first && _unrequested != null && _adapter is IIapUnrequestedPurchaseAdapter adapter) adapter.UnrequestedPurchase += _forwardUnrequested;
                }
            }
            remove
            {
                lock (_adapterLock)
                {
                    if (_unrequested == null) return;
                    _unrequested -= value;
                    if (_unrequested == null && _adapter is IIapUnrequestedPurchaseAdapter adapter) adapter.UnrequestedPurchase -= _forwardUnrequested;
                }
            }
        }

        public override ValueTask InitializeAsync(CancellationToken ct)
        {
            return default;
        }

        /// <summary>Sets the store and starts it with the registered catalog. The adapter it replaces is disposed when it is
        /// <see cref="IDisposable"/> (issue #118); setting the same adapter again starts it again, unless its start is still
        /// running (issue #467): then the call does nothing.</summary>
        /// <exception cref="ObjectDisposedException">The service is disposed (as <c>AdService.SetAdapter</c>): the adapter is neither stored nor started (#453).</exception>
        public void SetStoreAdapter(IIapStoreAdapter adapter)
        {
            IIapStoreAdapter toInitialize;
            List<ProductDefinition> productList;
            lock (_catalog)
            {
                productList = new List<ProductDefinition>(_catalog.Values);
            }
            IIapStoreAdapter previous;
            lock (_adapterLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(IapService));
                // Unity IAP answers false to an Initialize during its connect, which logged a failure that was not one (#467)
                if (adapter != null && ReferenceEquals(_startingAdapter, adapter)) return;
                previous = _adapter;
                _adapter = adapter;
                _startedAdapter = null;
                _startingAdapter = adapter;
                toInitialize = adapter;
                if (previous is IIapUnrequestedPurchaseAdapter previousUnrequested) previousUnrequested.UnrequestedPurchase -= _forwardUnrequested;
                if (_unrequested != null && adapter is IIapUnrequestedPurchaseAdapter unrequested) unrequested.UnrequestedPurchase += _forwardUnrequested;
                // under the lock, so a concurrent Dispose cannot leave this subscription behind (#453)
                if (previous is IIapStoreInfoAdapter previousInfo) previousInfo.Changed -= _forwardStoreChanged;
                if (adapter is IIapStoreInfoAdapter info) info.Changed += _forwardStoreChanged;
            }
            // a replaced adapter kept handling the store's purchases and confirmed them beside the live one (issue #118)
            if (previous is IDisposable replaced && !ReferenceEquals(previous, adapter)) replaced.Dispose();
            // The replaced adapter's Dispose can dispose this service or install another adapter (as AdService.SetAdapter checks).
            lock (_adapterLock) { if (_disposed || !ReferenceEquals(_adapter, adapter)) return; }
            // Initialize OUTSIDE the lock: store SDKs may block or re-enter this service
            // (e.g. invoke the callback synchronously), and holding the lock across that
            // would deadlock any other caller.
            bool returned = false; // under _adapterLock: an answer inside Initialize is seen by the caller, no event needed
            try
            {
                toInitialize?.Initialize(productList, (success) =>
                {
                    bool ended = false;
                    // a late answer of a replaced adapter does not mark the current one
                    lock (_adapterLock)
                    {
                        if (ReferenceEquals(_adapter, toInitialize)) _startedAdapter = success ? toInitialize : null;
                        if (ReferenceEquals(_startingAdapter, toInitialize)) { _startingAdapter = null; ended = returned; }
                    }
                    // a store that did not start is a failure: every build's log names it (#164)
                    if (success) NexusRuntime.Logger?.Log("[IapService] Store adapter initialized: True");
                    else NexusLog.WarnAlways("[IapService] Store adapter initialized: False");
                    if (ended) StoreChanged?.Invoke();
                });
            }
            catch
            {
                // a start that threw is over: left starting, the same adapter could never be started again
                lock (_adapterLock) { if (ReferenceEquals(_startingAdapter, toInitialize)) _startingAdapter = null; }
                throw;
            }
            lock (_adapterLock) returned = true;
        }

        /// <summary>Adds products to the catalog. Register every product before <see cref="SetStoreAdapter"/>: the store
        /// receives the catalog when it starts, and a product registered later is logged as an error (#183).</summary>
        public void RegisterProducts(params ProductDefinition[] products)
        {
            if (products == null) return;
            lock (_catalog)
            {
                foreach (var p in products)
                {
                    if (p != null && !string.IsNullOrEmpty(p.Id))
                    {
                        _catalog[p.Id] = p;
                    }
                }
            }
            bool late;
            lock (_adapterLock) { late = _adapter != null; }
            if (!late) return;
            var ids = new List<string>();
            foreach (var p in products) if (!string.IsNullOrEmpty(p?.Id)) ids.Add(p.Id);
            NexusRuntime.Logger?.LogError($"[IapService] RegisterProducts({string.Join(", ", ids)}) after SetStoreAdapter: the store started " +
                "with the catalog it had then and does not sell these. Register every product before SetStoreAdapter.");
        }

        public void Purchase(string productId, Action<PurchaseOutcome> onOutcome)
        {
            IIapStoreAdapter adapter;
            lock (_adapterLock) { adapter = _adapter; }
            if (adapter is IIapOutcomeAdapter outcomes)
            {
                outcomes.PurchaseWithOutcome(productId, onOutcome);
                return;
            }
            // Bool-only adapters and no adapter: a failure code names the store state, everything else failed.
            PurchaseProduct(productId, (success, info) => onOutcome?.Invoke(success ? PurchaseOutcome.Purchased
                : info == "store_unavailable" || info == "not_initialized" ? PurchaseOutcome.Unavailable
                : PurchaseOutcome.Failed));
        }

        public string GetLocalizedPrice(string productId)
        {
            IIapStoreAdapter adapter;
            lock (_adapterLock) { adapter = _adapter; }
            if (adapter is IIapStoreInfoAdapter info)
            {
                var price = info.GetLocalizedPrice(productId);
                if (!string.IsNullOrEmpty(price)) return price;
            }
            return GetProduct(productId)?.PriceString;
        }

        public bool IsStoreStarting { get { lock (_adapterLock) return _startingAdapter != null; } }

        public bool IsStoreAvailable
        {
            get
            {
                IIapStoreAdapter adapter, started;
                lock (_adapterLock) { adapter = _adapter; started = _startedAdapter; }
                if (adapter is IIapStoreInfoAdapter info) return info.IsAvailable;
                // No store, no purchase: the editor too goes through a real adapter (Unity IAP's editor store), #162.
                // A store that did not start is unavailable too (#183).
                return adapter != null && ReferenceEquals(adapter, started);
            }
        }

        public void PurchaseProduct(string productId, Action<bool, string> onComplete)
        {
            IIapStoreAdapter adapter;
            lock (_adapterLock) { adapter = _adapter; }
            if (adapter != null)
            {
                adapter.Purchase(productId, onComplete);
                return;
            }

            // No adapter: never throw and never simulate (#162). The caller gets store_unavailable, which its UI shows as
            // "store unavailable", in the editor and in every player, and the warning names what is missing (in every build, #164).
            var logger = NexusRuntime.Logger;
            NexusLog.WarnAlways(
                $"[IapService] PurchaseProduct('{productId}') called without a store adapter: answered store_unavailable. " +
                "Set the store with SetStoreAdapter (com.nexus.iap.unity's UnityIapAdapter, which also runs Unity IAP's editor store) " +
                "before any UI can start a purchase.");
            try
            {
                onComplete?.Invoke(false, "store_unavailable");
            }
            catch (Exception ex)
            {
                logger?.LogException(ex);
            }
        }

        public void RestorePurchases(Action<bool> onComplete)
        {
            IIapStoreAdapter adapter;
            lock (_adapterLock) { adapter = _adapter; }
            if (adapter != null)
            {
                adapter.Restore(onComplete);
                return;
            }

            // The same answer for a restore: nothing restored, and the warning names the missing store (#162).
            var logger = NexusRuntime.Logger;
            NexusLog.WarnAlways("[IapService] RestorePurchases called without a store adapter: answered false. Set the store with SetStoreAdapter first.");
            try
            {
                onComplete?.Invoke(false);
            }
            catch (Exception ex)
            {
                logger?.LogException(ex);
            }
        }

        public bool IsProductOwned(string productId)
        {
            IIapStoreAdapter adapter;
            lock (_adapterLock) { adapter = _adapter; }
            // Ownership comes only from a store; without one nothing is owned (#162).
            return adapter != null && adapter.IsOwned(productId);
        }

        public Ownership GetOwnership(string productId)
        {
            IIapStoreAdapter adapter, started;
            lock (_adapterLock) { adapter = _adapter; started = _startedAdapter; }
            if (adapter == null) return Ownership.Unknown;
            if (adapter.IsOwned(productId)) return Ownership.Owned;
            bool known = adapter is IIapStoreInfoAdapter info ? info.OwnershipKnown : ReferenceEquals(adapter, started);
            return known ? Ownership.NotOwned : Ownership.Unknown;
        }

        public ProductDefinition GetProduct(string productId)
        {
            lock (_catalog)
            {
                _catalog.TryGetValue(productId, out var p);
                return p;
            }
        }

        public override void Dispose()
        {
            // Release the platform adapter so its native handles (billing connections) are
            // torn down deterministically instead of leaking until process exit. Swap under
            // the lock so a concurrent Purchase/Restore/Ownership either captures the
            // adapter before disposal or observes null (graceful "store unavailable" path).
            IIapStoreAdapter adapter;
            lock (_adapterLock)
            {
                _disposed = true;
                adapter = _adapter;
                _adapter = null;
                _startedAdapter = null;
                _startingAdapter = null;
                _unrequested = null;
            }
            StoreChanged = null;
            if (adapter is IIapStoreInfoAdapter info) info.Changed -= _forwardStoreChanged;
            if (adapter is IIapUnrequestedPurchaseAdapter unrequested) unrequested.UnrequestedPurchase -= _forwardUnrequested;
            if (adapter is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
