using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Core.Lifecycle;
using Nexus.Core.Services;
using UnityEngine.Scripting;

namespace Nexus.Core
{
    /// <summary>
    /// Factory that owns Context sub-module wiring. Deepens the Context module by
    /// concentrating construction logic in one place. Tests inject mocks through IContext.
    /// SignalBus and HybridQueue are created inside the Context constructor (they need
    /// a reference to the Context itself), so the factory creates only NexusDI and
    /// CommandPoolManager before delegating to the internal constructor.
    /// </summary>
    [Preserve]
    public static class ContextFactory
    {
        /// <summary>
        /// Creates a fully-wired Context with all sub-modules initialized.
        /// Single construction path: the internal Context constructor owns ALL module
        /// wiring (DI, command pools, signal bus, hybrid queue, view binder), so the
        /// factory and the backward-compatible public constructor can never drift.
        /// </summary>
        public static Context Create(Context parent = null, ContextData contextData = null)
        {
            return new Context(parent, contextData, null, null);
        }

        /// <summary>
        /// Configures and starts an explicitly bound context without assembly scanning or
        /// scene assets. Call on the Unity main thread; dispose the returned owner at shutdown.
        /// Startup failures clean up the context and its runtime-created settings.
        /// </summary>
        public static async Task<Context> StartAsync(string scopeTag, Action<IContextBuilder> configure,
            Context parent = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(scopeTag)) throw new ArgumentException("A context name is required.", nameof(scopeTag));
            if (configure == null) throw new ArgumentNullException(nameof(configure));
            ct.ThrowIfCancellationRequested();
            var data = UnityEngine.ScriptableObject.CreateInstance<ContextData>();
            data.name = scopeTag + "ContextData";
            data.ScopeTag = scopeTag;
            data.EnableAutoDiscovery = false;
            data.AssemblyScopes = Array.Empty<string>();
            data.FailOnValidationErrors = true;
            Context context = null;
            try
            {
                context = new Context(parent, data, null, null, ownsContextData: true);
                if (context.IsDisposed)
                    throw new ObjectDisposedException(nameof(Context), "Context was disposed by a registration observer.");
                var builder = new ContextBuilder(context.Container, context.SignalBusInternal);
                configure(builder);
                context.ConfigureWithBuilder(builder, scanAssemblies: false);
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct, context.LifetimeToken);
                await context.InitializeLifecycleAsync(context.ConfiguredLifecycles, startup.Token);
                startup.Token.ThrowIfCancellationRequested();
                NexusRuntime.NotifyContextInitialized(context);
                startup.Token.ThrowIfCancellationRequested();
                if (context.IsDisposed) throw new ObjectDisposedException(nameof(Context), "Context was disposed by a startup observer.");
                return context;
            }
            catch
            {
                try
                {
                    if (context != null) await context.DisposeAsync();
                    else SafeDestroyUtility.SafeDestroy(data);
                }
                catch (Exception cleanupError) { NexusRuntime.Logger?.LogException(cleanupError); }
                throw;
            }
        }
    }

    [Preserve]
    public class Context : IContext, IAsyncDisposable
    {
        private readonly Context _parent;
        private readonly ContextData _contextData;
        // True when this context created its own ContextData ScriptableObject and therefore
        // owns its lifetime (see NexusRuntime.CreatePureContextAsync). Scene/asset-backed
        // ContextData is caller-owned and must NEVER be destroyed here — only the runtime-
        // created instance gets torn down on dispose so pure contexts don't leak one
        // ScriptableObject per context lifetime (audit 3.9). Not readonly: set via
        // OwnsContextData() before the context is configured, or the factory's constructor
        // flag before registration observers can end the context; read during dispose.
        private bool _ownsContextData;
        // Double-dispose guard for the owned-data destroy (see DisposeShared).
        private bool _contextDataDestroyed;
        private readonly CancellationTokenSource _cts = new();
        // The thread that builds the context, and its synchronization context: a lazy service that a worker thread
        // resolves first still initializes here, as every lifecycle step does (#197).
        private readonly SynchronizationContext _ownerSyncContext = SynchronizationContext.Current;
        private readonly int _ownerThreadId = Thread.CurrentThread.ManagedThreadId;
        private readonly ViewBinder _viewBinder;
        private readonly List<(INexusPlugin plugin, PluginContext context)> _plugins = new();
        private volatile List<(INexusPlugin plugin, PluginContext context)> _pluginsReadOnlyCopy = new();
        private readonly object _pluginsLock = new();
        private readonly object _configureLock = new();
        private int _interceptorsCount;
        private ContextBuilder _builder;
        // The builder that was actually used for configuration (Configure/ConfigureWithBuilder).
        // Separate from _builder which may be created lazily by GetOrCreateBuilder for the harness.
        private ContextBuilder _configuredBuilder;
        // Set once the Configure pipeline actually ran (lifecycles + scan + validation).
        // Distinct from _builder != null: the harness path (GetOrCreateBuilder) creates the
        // builder WITHOUT configuring, so guarding on _builder would silently skip Configure.
        private bool _configured;
        private volatile bool _configurationComplete;
        private int _disposeState;
        private readonly object _childrenLock = new();
        private List<Context> _children;
        private TaskCompletionSource<bool> _teardownCompletion;
        private int _lifecycleState; // 0 = not started, 1 = starting, 2 = started
        private int _lazyDrainScheduled;

        private readonly ContextLifecycleOrchestrator _orchestrator = new();
        private IContextLifecycle[] _configuredLifecycles = Array.Empty<IContextLifecycle>();
        private List<IContextLifecycle> _ownedLifecycles;
        private List<IPostContextLifecycle> _postContextLifecycles = new();
        private int _postContextState;

        internal IReadOnlyList<IContextLifecycle> ConfiguredLifecycles => _configuredLifecycles;
        internal IReadOnlyList<IPostContextLifecycle> PostContextLifecycles => _postContextLifecycles;
        internal bool HasPostContextLifecycle => _postContextLifecycles.Count > 0;
        internal bool IsConfigured => _configured;
        internal ContextBuilder Builder => _builder;

        /// <summary>
        /// Returns the context's builder, creating it lazily when the context was never
        /// <see cref="Configure"/>'d (the test-harness path). Bind calls made through the
        /// harness route through the production builder, so the test surface can never
        /// drift from the runtime's registration surface.
        /// </summary>
        internal ContextBuilder GetOrCreateBuilder()
        {
            // Locked: two threads racing the first call would otherwise create two
            // builders and one silently win while the other's bindings are dropped.
            lock (_configureLock)
            {
                if (_builder == null) _builder = new ContextBuilder(Container, SignalBusInternal);
                return _builder;
            }
        }
        public IReadOnlyList<(INexusPlugin plugin, PluginContext context)> PluginsReadOnlyCopy => _pluginsReadOnlyCopy;

        public bool HasInterceptors => System.Threading.Volatile.Read(ref _interceptorsCount) > 0;
        public void IncrementInterceptorsCount() => System.Threading.Interlocked.Increment(ref _interceptorsCount);
        public void DecrementInterceptorsCount() => System.Threading.Interlocked.Decrement(ref _interceptorsCount);

        private class ScannedHandlerData
        {
            public Type Type { get; }
            public IReadOnlyList<SignalHandlerAttribute> Handlers { get; }
            public CompositeSignalHandlerAttribute CompositeHandler { get; }
            public ScannedHandlerData(Type type, IReadOnlyList<SignalHandlerAttribute> handlers, CompositeSignalHandlerAttribute composite)
            {
                Type = type;
                Handlers = handlers;
                CompositeHandler = composite;
            }
        }

        private static readonly Dictionary<Assembly, List<ScannedHandlerData>> s_assemblyScanCache = new();
        private static readonly object s_scanLock = new();

        public IReadOnlyList<(INexusPlugin plugin, PluginContext context)> Plugins => _plugins;
        public IReadOnlyList<(INexusPlugin plugin, PluginContext context)> GetPluginsSnapshot() => _pluginsReadOnlyCopy;

        public ISignalBus SignalBus { get; }
        // Taken once: reading Token from the disposed CTS throws, and a view can be enabled after its context ended.
        public CancellationToken LifetimeToken { get; }
        /// <summary>True once binding configuration and validation have completed successfully.</summary>
        public bool IsInjectionReady => _configurationComplete && !IsDisposed;
        /// <summary>True after asynchronous service and lifecycle startup completes.</summary>
        public bool IsInitialized => Volatile.Read(ref _lifecycleState) == 2 && !IsDisposed;
        /// <summary>True as soon as teardown starts.</summary>
        public bool IsDisposed => Volatile.Read(ref _disposeState) != 0;
        public IContext Parent => _parent;
        public NexusDI Container { get; }
        public CommandPoolManager PoolManager { get; }
        public HybridQueue HybridQueue { get; }

        /// <summary>True for a Root's context: its <see cref="QueueDrainer"/> drains the queues, and the runtime's drainer for
        /// contexts without a Root skips it, so a next-frame signal never runs twice in one frame (issue #169).</summary>
        internal bool DrainedByRoot { get; set; }
        public string ScopeTag => _contextData?.ScopeTag;
        public ContextData ContextData => _contextData;
        public SignalBus SignalBusInternal { get; }

        /// <summary>Prepares a signal's registered command pools during loading without dispatching gameplay events.</summary>
        public void Prewarm<TSignal>(int availablePerCommand = 4) where TSignal : struct
            => SignalBusInternal.Prewarm<TSignal>(availablePerCommand);

        /// <summary>
        /// Single construction path for every Context. ContextFactory.Create and the
        /// backward-compatible public constructor both funnel through here, so module
        /// wiring can never drift between construction routes. Accepts optional
        /// pre-built NexusDI + CommandPoolManager (null = build the standard modules).
        /// </summary>
        internal Context(Context parent, ContextData contextData, NexusDI container,
            CommandPoolManager poolManager, bool ownsContextData = false)
        {
            LifetimeToken = _cts.Token;
            _parent = parent;
            _contextData = contextData;
            _ownsContextData = ownsContextData;

            if (container == null || poolManager == null)
            {
                (container, poolManager) = CreateModules(parent, contextData);
            }
            Container = container;
            Container.LazyServiceResolvedCallback = OnLazyServiceResolved;
            Container.BindInstance(container);
            PoolManager = poolManager;
            Container.BindInstance(poolManager);

            // Sub-modules that need a reference to this Context are wired here — the
            // single wiring point for every construction path. Assignments must stay in
            // the constructor (readonly members cannot be assigned from a helper method).
            var bus = new SignalBus(Container, PoolManager, this);
            SignalBus = bus;
            SignalBusInternal = bus;
            Container.BindInstance<ISignalBus>(bus);
            Container.BindInstance<ISignalPublisher>(bus);
            Container.BindInstance<ISignalSubscriber>(bus);
            Container.BindInstance(bus);

            HybridQueue = new HybridQueue(bus);
            Container.BindInstance(HybridQueue);

            _viewBinder = new ViewBinder(this, Container);
            Container.BindInstance(_viewBinder);

            Container.BindInstance<IContext>(this);
            Container.KeepTrackedSingletonsForDispose(); // the modules above end with the container, after the game's singletons
            if (contextData?.EnableStrictInjection == true)
                Container.StrictInjection = true;

            try
            {
                // Ownership is independent of Root enablement, scene transforms and the runtime registry.
                if (parent != null)
                {
                    lock (parent._childrenLock)
                    {
                        if (parent.IsDisposed) throw new ObjectDisposedException(nameof(parent), "Cannot attach a child to a shutting-down context.");
                        (parent._children ??= new List<Context>()).Add(this);
                    }
                }
                NexusRuntime.RegisterContext(this);
                // A registration observer may have disposed the parent and cascaded to this context.
                if (IsDisposed) NexusRuntime.UnregisterContext(this);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// Backward-compatible constructor. Kept for existing callers (tests, harness).
        /// Thin forwarder into the single internal wiring path; new code should prefer
        /// <see cref="ContextFactory.Create"/>.
        /// </summary>
        public Context(Context parent = null, ContextData contextData = null)
            : this(parent, contextData, null, null)
        {
        }

        /// <summary>
        /// Marks the supplied <see cref="ContextData"/> as owned by this context so it is
        /// destroyed on dispose. Used by <see cref="NexusRuntime.CreatePureContextAsync"/>,
        /// which creates a fresh ScriptableObject per pure context; asset/scene-backed data
        /// stays caller-owned. Returns the context for chaining.
        /// </summary>
        internal Context OwnsContextData()
        {
            _ownsContextData = true;
            return this;
        }

        /// <summary>Builds the standard DI container + command pool manager pair.</summary>
        private static (NexusDI container, CommandPoolManager poolManager) CreateModules(
            Context parent, ContextData contextData)
        {
            var container = new NexusDI(parent?.Container);
            var poolSize = contextData?.CommandPoolInitialSize ?? 4;
            var poolMax = contextData?.CommandPoolMaxSize ?? 64;
            var poolManager = new CommandPoolManager(container, poolSize, poolMax);
            return (container, poolManager);
        }

        public void Configure(IContextLifecycle[] lifecycles = null)
        {
            ConfigureInternal(null, lifecycles);
        }

        /// <summary>
        /// Configures this context reusing a caller-provided builder instead of creating a new one.
        /// Required by <see cref="NexusTestHarness"/>, which must register bindings on a builder
        /// BEFORE Configure() runs validation/scanning — otherwise those bindings are silently dropped
        /// because Configure() would construct its own empty builder.
        /// </summary>
        internal void ConfigureWithBuilder(ContextBuilder builder, IContextLifecycle[] lifecycles = null, bool scanAssemblies = true)
        {
            ConfigureInternal(builder, lifecycles, scanAssemblies);
        }

        private void ConfigureInternal(ContextBuilder prebuiltBuilder, IContextLifecycle[] lifecycles, bool scanAssemblies = true)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;

            // Synchronize with _configureLock to prevent two threads from entering
            // Configure() simultaneously, which would cause duplicate ContextBuilder creation,
            // duplicate assembly scans, and state corruption.
            lock (_configureLock)
            {
                // Guard against double-Configure (keyed on _configured, NOT _builder != null):
                // GetOrCreateBuilder (the NexusTestContext harness path) creates _builder without
                // configuring, so a _builder-based guard would make a later Configure() silently
                // skip validation/scanning/lifecycle discovery. Merging state from a second real
                // Configure would lose the first builder's reactive model and service type lists.
                if (_configured)
                {
                    Services.NexusLog.WarnAlways(
                        $"[Nexus] Context '{ScopeTag}' Configure() called more than once. Subsequent calls are ignored.");
                    return;
                }

                if (_builder == null)
                {
                    _builder = prebuiltBuilder ?? new ContextBuilder(Container, SignalBusInternal);
                }
                else if (prebuiltBuilder != null && prebuiltBuilder != _builder)
                {
                    // A harness-created builder already exists; keep it (it holds the harness's
                    // bindings) and do not silently merge the prebuilt one.
                    Services.NexusLog.WarnAlways(
                        $"[Nexus] Context '{ScopeTag}' ConfigureWithBuilder: a builder already exists (GetOrCreateBuilder); the prebuilt builder's bindings were not merged.");
                }
                _configured = true;
                _configuredBuilder = _builder; // Capture the builder used for configuration
            }

            // ... rest stays the same until after assemblies scan ...
            try
            {
                var allLifecycles = new List<IContextLifecycle>();
                if (lifecycles != null) allLifecycles.AddRange(lifecycles);

                if (_contextData == null || _contextData.EnableAutoDiscovery)
                {
                    if (allLifecycles.Count == 0 && !Container.IsRegisteredHere(typeof(IContextLifecycle)))
                    {
                        var lifecycleType = FindLifecycleTypeByConvention();
                        if (lifecycleType != null)
                        {
                            try
                            {
                                var instance = Activator.CreateInstance(lifecycleType) as IContextLifecycle;
                                if (instance != null)
                                {
                                    // The Context tears lifecycles down (OnDispose); a container-owned binding also ran Dispose.
                                    Container.BindInstance<IContextLifecycle>(instance, disposeWithContainer: false);
                                    allLifecycles.Add(instance);
                                }
                            }
                            catch (Exception ex)
                            {
                                // the constructor's own exception, with its stack: Activator wraps it in TargetInvocationException (issue #173)
                                var cause = ex is TargetInvocationException { InnerException: not null } wrapped ? wrapped.InnerException : ex;
                                NexusRuntime.Logger?.LogError($"[Nexus] Failed to instantiate lifecycle class '{lifecycleType.Name}' by convention: {cause}");
                            }
                        }
                    }

                    // a hint, not a failure (a context may only bind), so it stays in development builds (#164); a context
                    // configured through a builder delegate (NexusTestHarness.CreateContext) has its setup there (#198)
                    if (allLifecycles.Count == 0 && prebuiltBuilder == null && !Container.IsRegistered(typeof(IContextLifecycle)))
                        NexusRuntime.Logger?.LogWarning("[Nexus] No IContextLifecycle was discovered or registered. The context can still run, but setup may be incomplete.");
                }

                // this context's own binding: a child would otherwise configure, start and dispose its parent's lifecycle (#207)
                if (allLifecycles.Count == 0 && Container.IsRegisteredHere(typeof(IContextLifecycle)))
                {
                    var lifecycle = Container.Resolve<IContextLifecycle>();
                    allLifecycles.Add(lifecycle);
                }

                // Publish the configured lifecycles and post-context list under the
                // _configureLock so concurrent DisposeShared readers cannot observe a
                // partially-populated collection (D4 fix).
                var lifecyclesArray = allLifecycles.ToArray();
                var postList = new List<IPostContextLifecycle>(allLifecycles.Count);
                for (int i = 0; i < allLifecycles.Count; i++)
                {
                    if (allLifecycles[i] is IPostContextLifecycle postCtx)
                        postList.Add(postCtx);
                }

                lock (_configureLock)
                {
                    _configuredLifecycles = lifecyclesArray;
                    _postContextLifecycles = postList;
                    // A failed attempt can be retried, but its lifecycle cleanup still belongs to this context.
                    if (lifecyclesArray.Length > 0) _ownedLifecycles ??= new List<IContextLifecycle>();
                    foreach (var lifecycle in lifecyclesArray)
                    {
                        bool owned = false;
                        for (int i = 0; i < _ownedLifecycles.Count; i++)
                            if (ReferenceEquals(_ownedLifecycles[i], lifecycle)) { owned = true; break; }
                        if (!owned) _ownedLifecycles.Add(lifecycle);
                    }
                }

                // Now invoke lifecycle OnConfigure outside the lock — handlers should not
                // execute while holding the configure lock.
                foreach (var lifecycle in allLifecycles)
                    lifecycle.OnConfigure(_builder);

                if (scanAssemblies) ScanAssembliesAndRegister(_builder);

                // DI validation (missing dependencies, constructor explosion, captive
                // dependencies) must run in ALL build targets, not just the editor — production
                // builds previously ran zero validation and silently left [Inject] fields null
                // with no diagnostic. Validate() only logs (it never throws), and games that do
                // intentional late binding can opt out via ContextBuilder.ValidateOnStartup.
                if (ContextBuilder.ValidateOnStartup)
                {
                    var issues = _builder.Validate();
                    if (issues.Count > 0)
                    {
                        var sb = new System.Text.StringBuilder();
                        foreach (var issue in issues)
                        {
                            var message = $"[Nexus] DI Validation: {issue.Message}";
                            if (NexusRuntime.Logger != null)
                                NexusRuntime.Logger.LogError(message);
                            else
                                UnityEngine.Debug.LogError(message);
                            sb.AppendLine(issue.Message);
                        }

                        // P0-CR fix: opt-in fail-fast — teams that enable FailOnValidationErrors
                        // in their ContextData get a hard exception at startup so DI misconfigurations
                        // cannot silently pass through to production.
                        if (_contextData != null && _contextData.FailOnValidationErrors)
                        {
                            throw new NexusDiValidationException(
                                $"DI validation failed with {issues.Count} issue(s):\n{sb}");
                        }
                    }
                }
            }
            catch
            {
                // A failed Configure (throwing OnConfigure, scan/registration error, or
                // fail-fast validation) must not strand the context in a zombie state
                // where _configured stays true and every retry is silently ignored.
                // Roll the flags back so the caller can fix the cause and re-Configure.
                lock (_configureLock)
                {
                    _configured = false;
                    _configuredBuilder = null;
                    _configuredLifecycles = Array.Empty<IContextLifecycle>();
                    _postContextLifecycles = new List<IPostContextLifecycle>();
                }
                throw;
            }
            _configurationComplete = true;
            NexusRuntime.NotifyContextConfigured(this);
        }

        internal async ValueTask InitializeReactiveModelsAsync(CancellationToken ct)
        {
            if (_builder != null) await _builder.InitializeReactiveModelsAsync(ct);
        }

        internal async ValueTask InitializeServicesAsync(CancellationToken ct)
        {
            if (_builder != null) await _builder.InitializeServicesAsync(ct);
        }

        // A cancelled or disposed start-up stops before the next game step instead of running it on a dead context;
        // a cancellation, not ObjectDisposedException, so Root takes its quiet path (#190).
        private void ThrowIfStartupStopped(CancellationToken ct)
        {
            if (IsDisposed) throw new OperationCanceledException($"[Nexus] Context '{ScopeTag}' was disposed during its start-up.");
            ct.ThrowIfCancellationRequested();
        }

        internal async ValueTask InitializeLifecycleAsync(IReadOnlyList<IContextLifecycle> lifecycles, CancellationToken ct)
        {
            Volatile.Write(ref _lifecycleState, 1);
            // Apply the app's configured trace-ring capacity so ContextData.TracerRingBufferSize
            // takes effect instead of being dead configuration.
            if (_contextData != null && _contextData.TracerRingBufferSize > 0)
                NexusRuntime.Metrics.ApplyTraceBufferSize(_contextData.TracerRingBufferSize);

            await InitializeReactiveModelsAsync(ct);
            ThrowIfStartupStopped(ct);
            await InitializeServicesAsync(ct);
            ThrowIfStartupStopped(ct);
            // Lifecycles are bound as instances, which the container does not inject; their [Inject]
            // members are set here, once the bindings exist and the services are initialized.
            if (lifecycles != null)
            {
                for (int i = 0; i < lifecycles.Count; i++)
                    Container.Inject(lifecycles[i]);
            }
            Container.ReInjectAll();

            if (lifecycles != null)
            {
                for (int i = 0; i < lifecycles.Count; i++)
                {
                    await lifecycles[i].OnInitializeAsync(ct);
                    ThrowIfStartupStopped(ct);
                }
            }

            Container.ReInjectAll();
            await InitializeLazyServicesAsync(ct);
            ThrowIfStartupStopped(ct);

            if (lifecycles != null)
            {
                for (int i = 0; i < lifecycles.Count; i++)
                {
                    await lifecycles[i].OnStartAsync(ct);
                    ThrowIfStartupStopped(ct);
                }
            }

            // IStartable and IAsyncStartable singletons start whether or not something resolved them (#190)
            // a Lifetime.Singleton this context bound after the root started lives in the root, which will not start it (#208)
            var routedStartables = Container.ResolveStartableSingletons();
            if (routedStartables != null) await _orchestrator.ExecuteStartableLifecyclesAsync(routedStartables, ct);
            await _orchestrator.ExecuteStartableLifecyclesAsync(Container.GetActiveSingletons(), ct);

            // Drain lazy services first resolved during OnStartAsync (e.g. by views/mediators).
            // Previously the single drain ran before OnStartAsync, so a lazy service resolved
            // during startup would never receive InitializeAsync.
            await InitializeLazyServicesAsync(ct);
            ThrowIfStartupStopped(ct);
            // Fired only when something listens: an unheard framework signal would log "no subscribers" in every game.
            if (SignalBusInternal.HasHandlers(typeof(ContextStartedSignal)))
                await SignalBus.FireAsync(new ContextStartedSignal(ScopeTag));
            Volatile.Write(ref _lifecycleState, 2);
            if (Container.HasPendingLazyServices)
                ScheduleLazyServiceDrain();
        }

        /// <summary>
        /// Runs the PostContext phase for all lifecycles that implement <see cref="IPostContextLifecycle"/>.
        /// Called by <see cref="NexusRuntime.FinalizeInitializationAsync"/> after ALL contexts have
        /// completed their standard lifecycle (OnConfigure → OnInitializeAsync → OnStartAsync).
        /// </summary>
        internal ValueTask RunPostContextAsync(CancellationToken ct)
        {
            if (IsDisposed || _postContextLifecycles.Count == 0) return default;

            if (_configuredBuilder == null)
            {
                Services.NexusLog.WarnAlways(
                    $"[Nexus] Context '{ScopeTag}': RunPostContextAsync skipped because context was never configured.");
                return default;
            }

            // FinalizeInitializationAsync is public and can be called by scene/bootstrap
            // integrations more than once. The lifecycle contract is exactly-once.
            if (Interlocked.CompareExchange(ref _postContextState, 1, 0) != 0)
                return default;

            // NOTE: We pass the CONFIGURED builder (the one used during Configure) so that
            // lifecycles calling OnPostContext can add cross-context bindings and signal
            // registrations to the same container that was used during Configure.
            var builder = _configuredBuilder;
            for (int i = 0; i < _postContextLifecycles.Count; i++)
            {
                if (IsDisposed || ct.IsCancellationRequested) break;
                try
                {
                    _postContextLifecycles[i].OnPostContext(builder);
                }
                catch (Exception ex)
                {
                    NexusRuntime.Logger?.LogError(
                        $"[Nexus] PostContext lifecycle '{_postContextLifecycles[i].GetType().Name}' failed in context '{ScopeTag}': {ex.Message}\n{ex.StackTrace}");
                }
            }
            return default;
        }

        internal async ValueTask InitializeLazyServicesAsync(CancellationToken ct)
        {
            while (Container.TryDequeuePendingLazyService(out var service))
            {
                if (ct.IsCancellationRequested) break;
                await service.InitializeAsync(ct);
            }
        }

        private void OnLazyServiceResolved(INexusService service)
        {
            if (Volatile.Read(ref _lifecycleState) != 2 || Volatile.Read(ref _disposeState) != 0) return;
            if (_ownerSyncContext != null && Thread.CurrentThread.ManagedThreadId != _ownerThreadId)
                _ownerSyncContext.Post(static state =>
                {
                    var context = (Context)state;
                    if (Volatile.Read(ref context._disposeState) == 0) context.ScheduleLazyServiceDrain();
                }, this);
            else
                ScheduleLazyServiceDrain();
        }

        private void ScheduleLazyServiceDrain()
        {
            if (Interlocked.CompareExchange(ref _lazyDrainScheduled, 1, 0) != 0) return;
            SafeAsyncRunner.Run(DrainLazyServicesAfterStartupAsync,
                $"Lazy service initialization failed in context '{ScopeTag}'.");
        }

        private async ValueTask DrainLazyServicesAfterStartupAsync()
        {
            try
            {
                await InitializeLazyServicesAsync(_cts.Token);
            }
            finally
            {
                Volatile.Write(ref _lazyDrainScheduled, 0);
                if (Volatile.Read(ref _disposeState) == 0 && Container.HasPendingLazyServices)
                    ScheduleLazyServiceDrain();
            }
        }

        // The convention scan (every assembly × every type ×
        // IsAssignableFrom) previously ran once per Context creation. Multiple contexts
        // sharing a ScopeTag (e.g. a hierarchy of roots with the same game scope) rescanned
        // all assemblies on every boot. The result is immutable type metadata, so it is
        // cached per ScopeTag — including negative results (null), so a scope with no
        // convention lifecycle is also resolved in O(1) on later contexts. The cache key
        // includes the AssemblyScopes signature so contexts that scope their assembly list
        // differently never share a stale result. Cleared together with the assembly scan
        // cache (both are convention-scan caches); statics reset on Unity domain reload.
        private static readonly Dictionary<string, Type> s_lifecycleTypeCache = new();
        private static readonly object s_lifecycleTypeLock = new();

        private Type FindLifecycleTypeByConvention()
        {
            if (string.IsNullOrEmpty(ScopeTag)) return null;
            // Cache key = scope tag, suffixed with the scoped-assembly list when configured
            // (so two contexts with the same scope tag but different AssemblyScopes never
            // share a result). The common default-scan path keys on the scope tag alone.
            var key = ScopeTag;
            if (_contextData?.AssemblyScopes?.Length > 0)
                key += "|" + string.Join(",", _contextData.AssemblyScopes);

            lock (s_lifecycleTypeLock)
            {
                if (s_lifecycleTypeCache.TryGetValue(key, out var cached)) return cached;
            }

            var assemblies = (_contextData?.AssemblyScopes?.Length > 0)
                ? LoadScopedAssemblies()
                : GetDefaultScanAssemblies();
            var found = FindLifecycleTypeInAssemblies(assemblies, ScopeTag);

            // Cache the result (null included — negative caching prevents rescanning).
            lock (s_lifecycleTypeLock)
            {
                s_lifecycleTypeCache[key] = found;
            }
            return found;
        }

        private static Type FindLifecycleTypeInAssemblies(List<Assembly> assemblies, string scopeTag)
        {
            string targetName1 = $"{scopeTag}Lifecycle";
            string targetName2 = $"{scopeTag}ContextLifecycle";
            foreach (var assembly in assemblies)
            {
                foreach (var type in Services.AssemblyScanService.GetCachedTypes(assembly))
                {
                    if (type.IsClass && !type.IsAbstract && typeof(IContextLifecycle).IsAssignableFrom(type))
                    {
                        if (string.Equals(type.Name, targetName1, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(type.Name, targetName2, StringComparison.OrdinalIgnoreCase))
                            return type;
                    }
                }
            }
            return null;
        }

        private void ScanAssembliesAndRegister(ContextBuilder builder)
        {
            var assemblies = (_contextData?.AssemblyScopes?.Length > 0)
                ? LoadScopedAssemblies()
                : GetDefaultScanAssemblies();

            foreach (var assembly in assemblies)
            {
                List<ScannedHandlerData> cachedData;
                lock (s_scanLock)
                {
                    if (!s_assemblyScanCache.TryGetValue(assembly, out cachedData))
                    {
                        cachedData = new List<ScannedHandlerData>();
                        foreach (var type in Services.AssemblyScanService.GetCachedTypes(assembly))
                        {
                            if (type.IsClass && !type.IsAbstract
                                && Nexus.Core.SignalBus.ReadHandlerAttributes(type, out var handlers, out var composite))
                                cachedData.Add(new ScannedHandlerData(type, handlers, composite));
                        }
                        s_assemblyScanCache[assembly] = cachedData;
                    }
                }

                for (int i = 0; i < cachedData.Count; i++)
                {
                    var data = cachedData[i];
                    var type = data.Type;

                    // Registration and sync/async classification share ONE path with the
                    // test harness (SignalBus.RegisterCommandType), so attribute parsing
                    // can never drift between the production scan and tests. The registry
                    // binds the command type itself as non-singleton.
                    if (!SignalBusInternal.RegisterCommandType(type, data.Handlers, data.CompositeHandler))
                    {
                        NexusRuntime.Logger?.LogError($"[Nexus] [SignalHandler] type '{type.FullName}' does not implement ICommand/IAsyncCommand.");
                    }
                }
            }
        }

        // A scope assembly the player lacks (an asmdef excluded for the platform, a rename, stripping) leaves the context without
        // its lifecycle, bindings and handlers while it reports started: an error in every build, once per scope (issue #173).
        private readonly HashSet<string> _reportedMissingScopes = new(StringComparer.Ordinal);

        private List<Assembly> LoadScopedAssemblies()
        {
            var assemblies = new List<Assembly>();
            foreach (var scopeName in _contextData.AssemblyScopes)
            {
                try { var assembly = Assembly.Load(scopeName); if (assembly != null) assemblies.Add(assembly); }
                catch (Exception ex)
                {
                    bool first;
                    lock (_reportedMissingScopes) first = _reportedMissingScopes.Add(scopeName);
                    if (first)
                        NexusRuntime.Logger?.LogError($"[Nexus] Context '{ScopeTag}': the scope assembly '{scopeName}' could not be loaded ({ex.GetType().Name}: {ex.Message}); the lifecycle, bindings and signal handlers it holds are missing from this context.");
                }
            }
            return assemblies;
        }

        private static List<Assembly> GetDefaultScanAssemblies()
        {
            if (s_defaultScanAssemblies != null) return s_defaultScanAssemblies;

            var result = new List<Assembly>();
            var nexusAssembly = typeof(Context).Assembly;
            var nexusAssemblyName = nexusAssembly.GetName().Name;

            foreach (var assembly in UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies())
            {
                if (assembly.IsDynamic) continue;
                if (ShouldSkipDefaultScanAssembly(assembly)) continue;

                bool shouldScan = assembly == nexusAssembly || assembly.GetName().Name == "Assembly-CSharp";
                if (!shouldScan)
                {
                    try
                    {
                        foreach (var reference in assembly.GetReferencedAssemblies())
                        {
                            if (reference.Name == nexusAssemblyName) { shouldScan = true; break; }
                        }
                    }
                    catch (Exception ex)
                    {
                        Services.NexusLog.WarnAlways($"[Nexus] Failed to check assembly references for '{assembly.GetName().Name}': {ex.Message}");
                        shouldScan = false;
                    }
                }
                if (shouldScan) result.Add(assembly);
            }

            if (result.Count == 0) result.Add(nexusAssembly);
            s_defaultScanAssemblies = result;
            return result;
        }

        private static List<Assembly> s_defaultScanAssemblies;
        internal static void ClearDefaultScanAssembliesCache() => s_defaultScanAssemblies = null;

        private static bool ShouldSkipDefaultScanAssembly(Assembly assembly)
        {
            var name = assembly.GetName().Name;
            return string.IsNullOrEmpty(name) || NexusAssemblyPolicy.IsTestAssembly(name) || NexusAssemblyPolicy.IsEditorAssembly(name);
        }

        public T Resolve<T>() where T : class => Container.Resolve<T>();
        public T TryResolve<T>() where T : class => Container.TryResolve<T>();
        public T TryResolve<T>(string name) where T : class => Container.TryResolve<T>(name);
        public object Resolve(Type type) => Container.Resolve(type);
        public object TryResolve(Type type, string name = null) => Container.TryResolve(type, name);
        public T ResolveCrossBoundary<T>() where T : class
        {
            try
            {
                return (T)Container.ResolveCrossBoundary(typeof(T));
            }
            catch (InvalidCastException ex)
            {
                throw new InvalidOperationException(
                    $"Cross-boundary resolve for '{typeof(T).Name}' failed: resolved instance could not be cast to the requested type.", ex);
            }
        }
        public void RegisterView(IView view) => _viewBinder.RegisterView(view);
        public void UnregisterView(IView view) => _viewBinder.UnregisterView(view);

        public void RegisterPlugin(INexusPlugin plugin)
        {
            if (plugin == null) return;
            PluginContext pluginContext = null;
            lock (_pluginsLock)
            {
                foreach (var p in _plugins) { if (p.plugin == plugin) return; }
                pluginContext = new PluginContext(plugin, this);
                _plugins.Add((plugin, pluginContext));
                _pluginsReadOnlyCopy = new List<(INexusPlugin plugin, PluginContext context)>(_plugins);
            }
            try { plugin.OnPluginRegistered(pluginContext); }
            catch (Exception ex) { NexusRuntime.Logger?.LogException(ex); }
        }

        public void RemovePlugin(INexusPlugin plugin)
        {
            if (plugin == null) return;
            PluginContext removedContext = null;
            lock (_pluginsLock)
            {
                int index = -1;
                for (int i = 0; i < _plugins.Count; i++)
                {
                    if (_plugins[i].plugin == plugin) { index = i; break; }
                }
                if (index != -1)
                {
                    var p = _plugins[index];
                    _plugins.RemoveAt(index);
                    _pluginsReadOnlyCopy = new List<(INexusPlugin plugin, PluginContext context)>(_plugins);
                    removedContext = p.context;
                }
            }
            if (removedContext == null) return;
            try { removedContext.Clear(); plugin.OnPluginRemoved(); }
            catch (Exception ex) { NexusRuntime.Logger?.LogException(ex); }
        }

        private bool TryBeginDispose(out Context[] children)
        {
            lock (_childrenLock)
            {
                if (_disposeState != 0) { children = null; return false; }
                _teardownCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _disposeState, 1);
                children = _children?.ToArray() ?? Array.Empty<Context>();
                _children = null;
                return true;
            }
        }

        private static void ReportChildTeardownFailure(Exception exception)
        {
            try { NexusRuntime.Logger?.LogException(exception); }
            catch (Exception loggerError)
            {
                // A game logger must not stop sibling traversal or the parent's cleanup.
                try { UnityEngine.Debug.LogError($"[Nexus] Child context teardown failed: {exception}\nLogger failed: {loggerError}"); }
                catch { /* Even failure of the final log sink must not abandon an owner. */ }
            }
        }

        /// <summary>
        /// Ends descendants before this context. Never waits for asynchronous cleanup: async-only
        /// stoppables and disposables retain their nonblocking contract. An independently running
        /// child teardown cannot be joined here; use DisposeAsync for deterministic completion.
        /// A child already disposed synchronously has handed off its background cleanup;
        /// neither this call nor a later DisposeAsync can join or upgrade that background chain.
        /// Repeated calls are no-ops, including calls made by teardown callbacks.
        /// </summary>
        public void Dispose()
        {
            if (!TryBeginDispose(out var children)) return;
            try
            {
                try
                {
                    for (int i = children.Length - 1; i >= 0; i--)
                    {
                        try { children[i].Dispose(); }
                        catch (Exception ex) { ReportChildTeardownFailure(ex); }
                        if (Volatile.Read(ref children[i]._disposeState) != 2)
                        {
                            try
                            {
                                NexusLog.WarnAlways($"[Nexus] Child context '{children[i].ScopeTag}' teardown is still running during parent " +
                                    $"'{ScopeTag}' synchronous Dispose. Parent services will shut down without waiting; use DisposeAsync to join child teardown.");
                            }
                            catch (Exception ex) { ReportChildTeardownFailure(ex); }
                        }
                    }
                }
                finally
                {
                    try { _cts.Cancel(); }
                    finally
                    {
                        try
                        {
                            DisposeShared(executeStoppables: true);
                            // services and the other singletons together, a consumer before what it uses (#197)
                            Container.DisposeSingletonsInReverseOrder();
                            DisposeModules();
                        }
                        finally { Container.Dispose(); }
                    }
                }
            }
            finally
            {
                try { CompleteTeardown(); }
                finally
                {
                    _cts.Dispose();
                    Volatile.Write(ref _disposeState, 2);
                    _teardownCompletion.TrySetResult(true);
                }
            }
            // UnregisterContext is owned by DisposeShared (exactly once, after the
            // signal bus and pools are torn down) — the old trailing call here was a
            // redundant second unregister that could double-fire the unregister event path.
        }

        /// <summary>
        /// Deterministic async teardown. Awaits descendant teardown (including a child already
        /// shutting down), then every IAsyncDisposable singleton's
        /// <c>DisposeAsync</c> (via <see cref="NexusDI.DisposeAsync"/>) instead of blocking
        /// the calling thread — eliminates the sync-over-async deadlock risk on the Unity
        /// main thread during teardown. Repeated calls on this context are no-ops; the first
        /// call owns completion. A child's async cleanup must not await its ancestor's teardown
        /// from inside its own teardown, which would create a circular wait.
        /// A child previously disposed synchronously cannot be upgraded: its background
        /// stoppables and async-only disposables are not joined by this call.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (!TryBeginDispose(out var children)) return;
            try
            {
                try
                {
                    for (int i = children.Length - 1; i >= 0; i--)
                    {
                        try
                        {
                            await children[i].DisposeAsync();
                            await children[i]._teardownCompletion.Task;
                        }
                        catch (Exception ex) { ReportChildTeardownFailure(ex); }
                    }
                }
                finally
                {
                    try { _cts.Cancel(); }
                    finally
                    {
                        try
                        {
                            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            await _orchestrator.ExecuteStoppableLifecyclesAsync(Container.GetActiveSingletons(), shutdown.Token);
                        }
                        finally
                        {
                            try
                            {
                                DisposeShared(executeStoppables: false);
                                await Container.DisposeSingletonsInReverseOrderAsync();
                                DisposeModules();
                            }
                            finally { await Container.DisposeAsync(); }
                        }
                    }
                }
            }
            finally
            {
                try { CompleteTeardown(); }
                finally
                {
                    _cts.Dispose();
                    Volatile.Write(ref _disposeState, 2);
                    _teardownCompletion.TrySetResult(true);
                }
            }
            // UnregisterContext is owned by DisposeShared (exactly once, after the
            // signal bus and pools are torn down) — the old trailing call here was a
            // redundant second unregister that could double-fire the unregister event path.
        }

        /// <summary>Teardown before the singletons, shared by <see cref="Dispose"/> and <see cref="DisposeAsync"/>: stoppables, lifecycles, views.</summary>
        private void DisposeShared(bool executeStoppables)
        {
            // Execute IStoppable domain lifecycles before container teardown
            if (executeStoppables)
            {
                try
                {
                    _orchestrator.ExecuteStoppableLifecyclesSync(Container.GetActiveSingletons());
                }
                catch (Exception ex)
                {
                    NexusRuntime.Logger?.LogError($"[Nexus] Exception during ExecuteStoppableLifecyclesSync: {ex}");
                }
            }

            IContextLifecycle[] lifecycles;
            lock (_configureLock)
            {
                lifecycles = _ownedLifecycles?.ToArray() ?? Array.Empty<IContextLifecycle>();
                _ownedLifecycles = null;
            }
            if (lifecycles.Length > 0)
            {
                for (int i = lifecycles.Length - 1; i >= 0; i--)
                {
                    try { lifecycles[i].OnDispose(); }
                    catch (Exception ex) { NexusRuntime.Logger?.LogException(ex); }
                }
            }
            else if (Container.IsRegisteredHere(typeof(IContextLifecycle)))
            {
                try { Container.TryResolve<IContextLifecycle>()?.OnDispose(); }
                catch (Exception ex) { NexusRuntime.Logger?.LogException(ex); }
            }

            // a failure here must not skip the singletons' and modules' disposal that follows (#293)
            try { _viewBinder.Dispose(); }
            catch (Exception ex) { NexusRuntime.Logger?.LogException(ex); }
        }

        /// <summary>Teardown after the singletons: the plugins, then the signal bus, queue and pools.</summary>
        private void DisposeModules()
        {
            List<(INexusPlugin plugin, PluginContext context)> pluginSnapshot;
            lock (_pluginsLock)
            {
                pluginSnapshot = new List<(INexusPlugin plugin, PluginContext context)>(_plugins);
                _plugins.Clear();
                _pluginsReadOnlyCopy = new List<(INexusPlugin plugin, PluginContext context)>();
            }

            for (int i = pluginSnapshot.Count - 1; i >= 0; i--)
            {
                try { pluginSnapshot[i].context.Clear(); pluginSnapshot[i].plugin.OnPluginRemoved(); }
                catch (Exception ex) { NexusRuntime.Logger?.LogException(ex); }
            }

            SignalBusInternal.Dispose();
            HybridQueue.Clear();
            PoolManager.Clear();

        }

        private void CompleteTeardown()
        {
            if (_parent != null)
                lock (_parent._childrenLock) _parent._children?.Remove(this);
            // Unregister only after the container and all background disposables have been
            // handed off. Subscribers must never observe a context that is still resolvable.
            NexusRuntime.UnregisterContext(this);

            // Destroy runtime-created ContextData last. Scene/asset-backed data is caller-owned.
            if (_ownsContextData && _contextData != null && !_contextDataDestroyed)
            {
                _contextDataDestroyed = true;
                SafeDestroyUtility.SafeDestroy(_contextData);
            }
        }

        public static void ClearAssemblyScanCache()
        {
            lock (s_scanLock) { s_assemblyScanCache.Clear(); }
            // Convention-scan sibling cache: cleared with the scan so a rescan (or a
            // recompile with Disable Domain Reload) never hits a stale negative result.
            lock (s_lifecycleTypeLock) { s_lifecycleTypeCache.Clear(); }
        }
    }
}
