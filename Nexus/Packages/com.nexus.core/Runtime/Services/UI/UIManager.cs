using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Scripting;

namespace Nexus.Core.Services
{
    /// <summary>Fired by the UIManager when a screen fully opens.</summary>
    public readonly struct ScreenOpenedSignal
    {
        public readonly string ScreenName;
        public readonly object Args;
        public ScreenOpenedSignal(string screenName, object args) { ScreenName = screenName; Args = args; }
    }

    /// <summary>Fired by the UIManager when a screen fully closes.</summary>
    public readonly struct ScreenClosedSignal
    {
        public readonly string ScreenName;
        public ScreenClosedSignal(string screenName) { ScreenName = screenName; }
    }

    /// <summary>
    /// Type-safe Nexus UI screen manager. Owns the shared UI canvas hierarchy and layer roots
    /// (via <see cref="UICanvasSystem"/>) and opens/closes <see cref="ScreenView"/> prefabs by
    /// type. Screen views bind their mediators automatically through the standard ViewBinder
    /// pipeline — UIManager never touches mediators, it only handles instantiation, layering,
    /// pooling and lifecycle ordering.
    /// </summary>
    public interface IUIManager : INexusService
    {
        /// <summary>Root transform of the managed UI canvas.</summary>
        Transform CanvasRoot { get; }

        /// <summary>Number of screens currently open.</summary>
        int OpenScreenCount { get; }

        /// <summary>
        /// Opens a screen of type <typeparamref name="TScreen"/>. The screen prefab is resolved
        /// from the registered prefab map or through the <see cref="IUIAssetProvider"/> by the
        /// screen name. Returns the opened screen, or null if it could not be opened or the same screen is still
        /// closing (logged; await <c>CloseScreenAsync</c> first). A pooled open reuses an instance a
        /// close kept; with <paramref name="pooled"/> false the screen is a new instance and its close destroys it.
        /// </summary>
        Task<TScreen> OpenScreenAsync<TScreen>(object args = null, UILayer layer = UILayer.Screen, bool pooled = true)
            where TScreen : ScreenView;

        /// <summary>Fire-and-forget variant of <see cref="OpenScreenAsync{TScreen}"/>.</summary>
        void OpenScreen<TScreen>(object args = null, UILayer layer = UILayer.Screen) where TScreen : ScreenView;

        /// <summary>Closes the open screen of type <typeparamref name="TScreen"/> if present.</summary>
        Task CloseScreenAsync<TScreen>() where TScreen : ScreenView;

        /// <summary>Fire-and-forget variant of <see cref="CloseScreenAsync{TScreen}"/>.</summary>
        void CloseScreen<TScreen>() where TScreen : ScreenView;

        /// <summary>Closes the most recently opened screen.</summary>
        Task CloseTopScreenAsync();

        /// <summary>Closes all open screens.</summary>
        Task CloseAllAsync();

        /// <summary>Returns true if a screen of the given type is currently open.</summary>
        bool IsScreenOpen<TScreen>() where TScreen : ScreenView;

        /// <summary>Returns the open screen instance of the given type, or null.</summary>
        TScreen GetScreen<TScreen>() where TScreen : ScreenView;

        /// <summary>Registers a prefab so screens of this type can be opened without asset loading.</summary>
        void RegisterScreenPrefab<TScreen>(GameObject prefab) where TScreen : ScreenView;

        /// <summary>Unregisters a previously registered screen prefab.</summary>
        void UnregisterScreenPrefab<TScreen>() where TScreen : ScreenView;
    }

    /// <summary>
    /// Default <see cref="IUIManager"/> implementation.
    ///
    /// Performance notes:
    /// — Screens are pooled by default: closing deactivates the instance (SetActive(false))
    ///   instead of destroying it, and reopening reuses the pooled instance — including its
    ///   mediator, which the ViewBinder already pools.
    /// — Layer roots are created once by <see cref="UICanvasSystem"/> and reused.
    /// — Prefab registration avoids per-open asset lookups entirely.
    /// </summary>
    [Preserve]
    public class UIManager : NexusService<IUIManager>, IUIManager
    {
        [Inject] public IUIAssetProvider AssetProvider { get; set; }

        private readonly UICanvasSystem _canvas = new();
        private readonly Dictionary<string, ScreenView> _activeScreens = new();
        private readonly Dictionary<string, GameObject> _registeredPrefabs = new();
        private readonly Dictionary<string, Stack<ScreenView>> _pools = new();
        private readonly List<string> _history = new();
        // The instances the asset provider made, by screen: they go back through ReleaseWindow, not Destroy (issue #185).
        private readonly Dictionary<ScreenView, GameObject> _providerInstances = new();
        // The open screens opened with pooled: false: their close destroys them instead of pooling them (issue #226).
        private readonly HashSet<ScreenView> _unpooled = new();

        // Per-screen cap on pooled (closed-but-retained) instances. Prevents a
        // screen toggled open/closed thousands of times from retaining one deactivated
        // instance per toggle.
        private const int MaxPooledPerScreenKey = 16;
        // Keys mid-open (awaiting instantiation) so concurrent opens of the same screen
        // cannot double-instantiate. Guarded by _lock.
        private readonly HashSet<string> _pendingOpens = new();
        private readonly HashSet<string> _pendingCloses = new();
        // Pending opens a close asked to cancel: the screen is released when its load finishes instead of opening. Guarded by _lock.
        private readonly HashSet<string> _cancelledOpens = new();
        private readonly object _lock = new();
        private volatile bool _disposed;

        /// <summary>Root transform of the managed UI canvas.</summary>
        public Transform CanvasRoot => _canvas.CanvasRoot;

        /// <summary>Number of screens currently open.</summary>
        public int OpenScreenCount
        {
            get
            {
                lock (_lock)
                {
                    int open = 0;
                    foreach (var screen in _activeScreens.Values)
                        if (screen != null) open++; // a screen destroyed outside the manager is not open
                    return open;
                }
            }
        }

        private CancellationToken LifetimeToken => Context?.LifetimeToken ?? CancellationToken.None;

        public override ValueTask InitializeAsync(CancellationToken ct)
        {
            if (AssetProvider == null)
                AssetProvider = new ResourcesUIAssetProvider();
            _canvas.EnsureInitialized();
            return default;
        }

        // ── Prefab registration ───────────────────────────────────────

        public void RegisterScreenPrefab<TScreen>(GameObject prefab) where TScreen : ScreenView
        {
            if (prefab == null) return;
            string key = ScreenKey<TScreen>();
            lock (_lock)
            {
                _registeredPrefabs[key] = prefab;
            }
        }

        public void UnregisterScreenPrefab<TScreen>() where TScreen : ScreenView
        {
            lock (_lock)
            {
                _registeredPrefabs.Remove(ScreenKey<TScreen>());
            }
        }

        // ── Open ──────────────────────────────────────────────────────

        public async Task<TScreen> OpenScreenAsync<TScreen>(object args = null, UILayer layer = UILayer.Screen, bool pooled = true)
            where TScreen : ScreenView
        {
            if (_disposed) return null;
            ForgetDestroyedScreens();

            string key = ScreenKey<TScreen>();
            Transform layerRoot = _canvas.GetLayerRoot(layer);

            // Atomically check active, pending, and reserve — all under a single lock
            // acquisition so no concurrent OpenScreenAsync can slip between the two checks.
            lock (_lock)
            {
                if (_pendingCloses.Contains(key))
                {
                    // A failed open is logged in every build (#314 R3-04).
                    NexusLog.WarnAlways($"[UIManager] Screen '{key}' is closing; the open returns null. Await CloseScreenAsync before opening it again.");
                    return null;
                }
                // 1. Already open → bring to front, refresh, return existing instance.
                if (_activeScreens.TryGetValue(key, out var existing) && existing != null)
                {
                    existing.transform.SetAsLastSibling();
                    _history.Remove(key);
                    _history.Add(key);
                    return (TScreen)existing;
                }

                // 2. Another call is already opening this screen — reject the duplicate.
                if (_pendingOpens.Contains(key))
                {
                    NexusRuntime.Logger?.LogWarning($"[UIManager] Screen '{key}' is already being opened; ignoring duplicate request.");
                    return null;
                }

                // 3. Reserve the key so concurrent calls cannot double-instantiate.
                _pendingOpens.Add(key);
            }

            try
            {
                // 2. Pool reuse (deactivated instance from a previous close).
                ScreenView screen = null;
                bool instantiated = false;
                if (pooled)
                {
                    lock (_lock)
                    {
                        if (_pools.TryGetValue(key, out var pool) && pool.Count > 0)
                            screen = pool.Pop();
                    }
                }

                if (screen == null)
                {
                    if (!ReferenceEquals(screen, null)) Release(screen); // destroyed while it waited in the pool
                    // 3. Instantiate a new instance under the target layer root.
                    screen = await InstantiateScreenAsync<TScreen>(key, layerRoot);
                    if (screen == null) return null;
                    if (IsOpenCancelled(key))
                    {
                        Release(screen);
                        return null;
                    }
                    instantiated = true;
                }
                else
                {
                    // Reparent pooled instance to the (possibly different) layer root.
                    screen.transform.SetParent(layerRoot, false);
                }

                // 4. Run the lifecycle. SetActive(true) is idempotent: for a freshly instantiated
                //    active prefab OnEnable already ran (view registered + mediator bound); for a
                //    pooled inactive instance this re-triggers OnEnable → re-register + rebind.
                // A destroyed screen is Unity fake-null: touching .gameObject would throw MissingReferenceException.
                try
                {
                    await screen.OnOpeningAsync(args, LifetimeToken);
                    if (screen != null) screen.gameObject.SetActive(true);
                    if (screen != null) await screen.OnOpenedAsync(LifetimeToken);
                }
                catch (Exception ex)
                {
                    NexusRuntime.Logger?.LogException(ex);
                    if (instantiated || screen == null) Release(screen);
                    else ReturnToPool(key, screen);
                    return null;
                }

                // 5. Register as active. The key reservation keeps any other instance from registering under it; a
                //    manager disposed during the open, or a screen destroyed outside it, registers nothing (issue #185).
                bool registered;
                lock (_lock)
                {
                    registered = !_disposed && screen != null && !_cancelledOpens.Contains(key);
                    if (registered)
                    {
                        _activeScreens[key] = screen;
                        if (!pooled) _unpooled.Add(screen);
                        _history.Remove(key);
                        _history.Add(key);
                    }
                }
                if (!registered)
                {
                    Release(screen);
                    return null;
                }

                UpdateModalBlocking();
                SignalBus?.Fire(new ScreenOpenedSignal(screen.ScreenName, args));
                return (TScreen)screen;
            }
            finally
            {
                // Release the reservation on every exit path (success, error, duplicate).
                lock (_lock)
                {
                    _pendingOpens.Remove(key);
                    _cancelledOpens.Remove(key);
                }
            }
        }

        private bool IsOpenCancelled(string key)
        {
            lock (_lock) return _cancelledOpens.Contains(key);
        }

        public void OpenScreen<TScreen>(object args = null, UILayer layer = UILayer.Screen) where TScreen : ScreenView
        {
            SafeAsyncRunner.Run(OpenScreenAsync<TScreen>(args, layer), $"OpenScreen<{typeof(TScreen).Name}>");
        }

        private async Task<ScreenView> InstantiateScreenAsync<TScreen>(string key, Transform layerRoot) where TScreen : ScreenView
        {
            GameObject prefab = null;
            lock (_lock)
            {
                _registeredPrefabs.TryGetValue(key, out prefab);
            }

            // The screen is created under an inactive holder, so its views run OnEnable only once ScreenOwner names this
            // UIManager's context; the canvas has no Root and the scene may hold several (issue #67).
            var holder = new GameObject("[Nexus_ScreenSpawn]");
            holder.SetActive(false);
            holder.transform.SetParent(layerRoot, false);
            try
            {
                GameObject instance;
                bool fromProvider = false;
                if (prefab != null)
                {
                    instance = UnityEngine.Object.Instantiate(prefab, holder.transform);
                }
                else if (AssetProvider != null)
                {
                    // Provider addresses stay compatible; internal identities include assembly
                    // and namespace so registered same-name screen types never share a pool.
                    instance = await AssetProvider.InstantiateWindowAsync(typeof(TScreen).Name, holder.transform);
                    // Disposed during the load: the instance goes back, possibly destroyed with the canvas (issue #185).
                    if (_disposed)
                    {
                        if (!ReferenceEquals(instance, null)) ReleaseWindow(instance);
                        return null;
                    }
                    fromProvider = true;
                }
                else
                {
                    NexusRuntime.Logger?.LogError($"[UIManager] No prefab registered and no asset provider for screen '{key}'.");
                    return null;
                }

                if (instance == null)
                {
                    NexusRuntime.Logger?.LogError($"[UIManager] Failed to instantiate screen '{key}'.");
                    return null;
                }

                var screen = instance.GetComponent<TScreen>();
                if (screen == null)
                {
                    NexusRuntime.Logger?.LogError($"[UIManager] Prefab for '{key}' has no {typeof(TScreen).Name} component.");
                    if (fromProvider) ReleaseWindow(instance);
                    else SafeDestroyUtility.SafeDestroy(instance);
                    return null;
                }
                if (fromProvider) lock (_lock) _providerInstances[screen] = instance;
                if (Context != null) instance.AddComponent<ScreenOwner>().Context = Context;
                instance.transform.SetParent(layerRoot, false);
                return screen;
            }
            finally
            {
                SafeDestroyUtility.SafeDestroy(holder);
            }
        }

        /// <summary>Deactivates a closed screen into its pool; a full pool or a disposed manager releases it instead.</summary>
        private void ReturnToPool(string key, ScreenView screen)
        {
            bool pooled = false;
            lock (_lock)
            {
                if (!_disposed)
                {
                    if (!_pools.TryGetValue(key, out var pool))
                    {
                        pool = new Stack<ScreenView>();
                        _pools[key] = pool;
                    }
                    if (pool.Count < MaxPooledPerScreenKey)
                    {
                        pool.Push(screen);
                        pooled = true;
                    }
                }
            }
            if (pooled) screen.gameObject.SetActive(false);
            else Release(screen);
        }

        /// <summary>Destroys a screen of this manager; an instance from the asset provider goes back through it.</summary>
        private void Release(ScreenView screen)
        {
            GameObject instance;
            lock (_lock)
            {
                _unpooled.Remove(screen);
                if (!_providerInstances.Remove(screen, out instance)) instance = null;
            }
            if (ReferenceEquals(instance, null)) SafeDestroyUtility.SafeDestroyGameObject(screen);
            else ReleaseWindow(instance);
        }

        /// <summary>Hands an instance back to the asset provider on the main thread; a provider that throws is logged.</summary>
        private void ReleaseWindow(GameObject instance)
        {
            if (SafeDestroyUtility.PostedToMainThread(state => ReleaseWindow((GameObject)state), instance)) return;
            try
            {
                AssetProvider.ReleaseWindow(instance);
            }
            catch (Exception ex)
            {
                NexusRuntime.Logger?.LogException(ex);
            }
        }

        /// <summary>
        /// Forgets the open screens destroyed outside the manager (Destroy on their GameObject). They read as open and
        /// broke every later open before (issue #185).
        /// </summary>
        private void ForgetDestroyedScreens()
        {
            List<ScreenView> destroyed = null;
            lock (_lock)
            {
                List<string> keys = null;
                foreach (var pair in _activeScreens)
                    if (pair.Value == null) (keys ??= new List<string>()).Add(pair.Key);
                if (keys == null) return;
                destroyed = new List<ScreenView>(keys.Count);
                foreach (var key in keys)
                {
                    destroyed.Add(_activeScreens[key]);
                    _activeScreens.Remove(key);
                    _history.Remove(key);
                }
            }
            foreach (var screen in destroyed) Release(screen);
            UpdateModalBlocking();
        }

        /// <summary>Tells the shared canvas whether this manager has a Modal-or-higher screen open.</summary>
        private void UpdateModalBlocking()
        {
            bool modalOpen = false;
            lock (_lock)
            {
                foreach (var screen in _activeScreens.Values)
                {
                    if (screen != null && _canvas.ResolveLayer(screen.gameObject) >= UILayer.Modal)
                    {
                        modalOpen = true;
                        break;
                    }
                }
            }
            _canvas.SetModalOpen(modalOpen);
        }

        // ── Close ─────────────────────────────────────────────────────

        public Task CloseScreenAsync<TScreen>() where TScreen : ScreenView
        {
            if (_disposed) return Task.CompletedTask;
            return CloseScreenCoreAsync(ScreenKey<TScreen>());
        }

        public void CloseScreen<TScreen>() where TScreen : ScreenView
        {
            SafeAsyncRunner.Run(CloseScreenAsync<TScreen>(), $"CloseScreen<{typeof(TScreen).Name}>");
        }

        public async Task CloseTopScreenAsync()
        {
            ForgetDestroyedScreens();
            string top = null;
            lock (_lock)
            {
                if (_history.Count > 0)
                {
                    top = _history[_history.Count - 1];
                    _history.Remove(top);
                }
            }
            if (top == null) return;
            await CloseScreenCoreAsync(top);
        }

        public async Task CloseAllAsync()
        {
            string[] keys;
            lock (_lock)
            {
                var all = new HashSet<string>(_activeScreens.Keys);
                all.UnionWith(_pendingOpens);
                keys = new string[all.Count];
                all.CopyTo(keys);
            }
            foreach (var key in keys)
                await CloseScreenCoreAsync(key);
        }

        /// <summary>Closes the screen registered under <paramref name="key"/>, if any.</summary>
        private async Task CloseScreenCoreAsync(string key)
        {
            ForgetDestroyedScreens();
            ScreenView screen;
            lock (_lock)
            {
                // A screen still loading is not active yet: its open is cancelled and releases it when the load finishes.
                if (_pendingOpens.Contains(key)) _cancelledOpens.Add(key);
                if (!_activeScreens.TryGetValue(key, out screen) || screen == null)
                    return;
                if (!_pendingCloses.Add(key)) return;
            }

            try
            {
                try
                {
                    await screen.OnClosingAsync(LifetimeToken);
                    await screen.OnClosedAsync(LifetimeToken);
                }
                catch (Exception ex)
                {
                    NexusRuntime.Logger?.LogException(ex);
                }

                lock (_lock)
                {
                    if (_activeScreens.TryGetValue(key, out var current) && ReferenceEquals(current, screen))
                    {
                        _activeScreens.Remove(key);
                        _history.Remove(key);
                    }
                }

                // A screen destroyed during its close lifecycle (Dispose, or outside the manager) is Unity fake-null.
                bool alive = screen != null;
                bool unpooled;
                lock (_lock) unpooled = _unpooled.Contains(screen);
                if (alive && !unpooled) ReturnToPool(key, screen);
                else Release(screen);
                UpdateModalBlocking();
                if (alive) SignalBus?.Fire(new ScreenClosedSignal(screen.ScreenName));
            }
            finally
            {
                lock (_lock) _pendingCloses.Remove(key);
            }
        }

        // ── Queries ───────────────────────────────────────────────────

        public bool IsScreenOpen<TScreen>() where TScreen : ScreenView => GetScreen<TScreen>() != null;

        public TScreen GetScreen<TScreen>() where TScreen : ScreenView
        {
            lock (_lock)
            {
                // A screen destroyed outside the manager is not open.
                return _activeScreens.TryGetValue(ScreenKey<TScreen>(), out var screen) && screen != null ? (TScreen)screen : null;
            }
        }

        // ── Editor introspection ────────────────────────────────────────

        /// <summary>Immutable description of one open screen for editor visibility.</summary>
        public readonly struct ScreenInfo
        {
            public readonly string Name;
            public readonly UILayer Layer;
            public readonly int HistoryOrder;
            public readonly bool IsAlive;
            public ScreenInfo(string name, UILayer layer, int historyOrder, bool isAlive)
            {
                Name = name; Layer = layer; HistoryOrder = historyOrder; IsAlive = isAlive;
            }
        }

        /// <summary>
        /// Non-blocking snapshot of currently open screens with their UI layer and open order.
        /// Read-only: never mutates manager state. Intended for editor tooling
        /// (CasualServicesPlugin's live screen stack). Returns an empty list while the
        /// manager is disposing or the lock is contended.
        /// </summary>
        public IReadOnlyList<ScreenInfo> GetOpenScreensSnapshot()
        {
            var result = new List<ScreenInfo>();
            if (_disposed || !Monitor.TryEnter(_lock)) return result;
            try
            {
                foreach (var kvp in _activeScreens)
                {
                    int order = _history.LastIndexOf(kvp.Key);
                    // Check aliveness FIRST: a Unity screen whose GameObject was destroyed
                    // externally compares == null while still being a tracked entry —
                    // dereferencing .gameObject on it would throw MissingReferenceException.
                    bool alive = kvp.Value != null;
                    UILayer layer = alive ? _canvas.ResolveLayer(kvp.Value.gameObject) : UILayer.Screen;
                    result.Add(new ScreenInfo(alive ? kvp.Value.ScreenName : kvp.Key, layer, order, alive));
                }
            }
            finally
            {
                Monitor.Exit(_lock);
            }
            result.Sort((a, b) => a.HistoryOrder.CompareTo(b.HistoryOrder));
            return result;
        }

        /// <summary>Number of screens currently mid-open (awaiting instantiation).</summary>
        public int PendingScreenCount
        {
            get
            {
                if (_disposed || !Monitor.TryEnter(_lock)) return 0;
                try { return _pendingOpens.Count; }
                finally { Monitor.Exit(_lock); }
            }
        }

        // ── Internals ─────────────────────────────────────────────────

        private static string ScreenKey<TScreen>() where TScreen : ScreenView
        {
            return typeof(TScreen).AssemblyQualifiedName;
        }

        public override void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            var toRelease = new List<ScreenView>();
            lock (_lock)
            {
                toRelease.AddRange(_activeScreens.Values);
                foreach (var pool in _pools.Values)
                    toRelease.AddRange(pool);
                _activeScreens.Clear();
                _history.Clear();
                _pools.Clear();
                _registeredPrefabs.Clear();
                _pendingOpens.Clear();
                _cancelledOpens.Clear();
                _pendingCloses.Clear();
                _unpooled.Clear();
            }

            // The screens first, through the provider where it made them, then the canvas, so the canvas takes no
            // provider instance with it. Dispose may run on a worker: both post their Unity work to the main thread.
            foreach (var screen in toRelease)
                Release(screen);
            _canvas.Dispose();
            base.Dispose();
        }
    }
}
