using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Unity.Profiling;
using UnityEngine.Scripting;

namespace Nexus.Core
{
    [Preserve]
    public interface IDependencyAdapter
    {
        object Resolve(Type type);
        /// <summary>
        /// While an adapter is set (<c>NexusDI.ExternalAdapter</c>), Nexus calls this instead of its own member
        /// injection for every instance it injects: the adapter injects the fields, properties and methods and runs
        /// any <c>[PostConstruct]</c> methods; Nexus runs neither (#312).
        /// </summary>
        void Inject(object instance);
        bool IsRegistered(Type type);
    }

    /// <summary>
    /// Defines how long a bound instance lives and who owns its disposal.
    /// <list type="bullet">
    /// <item><description><see cref="Lifetime.Transient"/>: a fresh instance is created on every
    /// resolve. The container never caches or disposes it — the caller owns cleanup.</description></item>
    /// <item><description><see cref="Lifetime.Scoped"/>: one instance per container (scope). It is
    /// created on first resolve in that container, cached, and disposed — in reverse creation
    /// order — when the container is disposed. Child containers that do not register the type
    /// resolve the parent's scoped instance (parent-scope semantics).</description></item>
    /// <item><description><see cref="Lifetime.Singleton"/>: one instance for the whole application.
    /// The binding is registered on the ROOT container regardless of where the Bind call happens,
    /// so every container in the hierarchy shares the same instance and it is disposed with the
    /// root (reverse creation order). A child that binds the same implementation again (a reloaded
    /// scene) keeps that instance, unless it passes <c>WithParameter</c> values that differ from the ones the instance
    /// was built with: those build a new one, with a warning (a bind without values keeps it). Its dependencies resolve on the root: one that only the child binds
    /// is missing, and <see cref="NexusDI.ValidateBindings"/> reports it.</description></item>
    /// </list>
    /// The legacy <c>bool isSingleton</c> bind overloads map <c>true</c> → <see cref="Lifetime.Scoped"/>
    /// and <c>false</c> → <see cref="Lifetime.Transient"/>; they remain for backward compatibility.
    /// </summary>
    public enum Lifetime
    {
        Transient = 0,
        Scoped = 1,
        Singleton = 2,
    }

    [Preserve]
    public class NexusDI : IDisposable, IAsyncDisposable
    {
        // ─── Public surface: Bind, Resolve, IsRegistered ───
        public IDependencyAdapter ExternalAdapter { get; set; }
        public int ActiveSingletonsCount
        {
            get
            {
                lock (_singletonLock)
                    return _resolvedSingletonOrder?.Count ?? 0;
            }
        }
        public bool StrictInjection { get; set; }
        // Created on the first lazy-service notification; most containers never queue one.
        private ConcurrentQueue<INexusService> _lazyServicesPendingInit;
        internal bool HasPendingLazyServices
        {
            get { var queue = Volatile.Read(ref _lazyServicesPendingInit); return queue != null && !queue.IsEmpty; }
        }
        internal bool TryDequeuePendingLazyService(out INexusService service)
        {
            var queue = Volatile.Read(ref _lazyServicesPendingInit);
            // a queued service the start-up initialized meanwhile is skipped (#190)
            while (queue != null && queue.TryDequeue(out service))
            {
                if (TryClaimServiceInitialization(service)) return true;
            }
            service = null;
            return false;
        }
        private readonly NexusDI _parent;
        // Local binding changes invalidate this cache. Inherited registrations are never
        // cached here, so unrelated contexts retain their warmed resolution arrays.
        private long _bindingVersion;
        private sealed class FastResolveCache
        {
            internal readonly long Version;
            internal readonly object[] Slots;
            internal FastResolveCache(long version, int capacity)
            {
                Version = version;
                Slots = new object[capacity];
            }
        }
        private FastResolveCache _fastCache;

        // Local default transient bindings without a factory, for ResolveConstructorParameter only (#111). Kept apart
        // from _fastCache, which every Resolve<T> reads: putting transients there slowed cached resolves on IL2CPP.
        private sealed class ParameterBindingCache
        {
            internal readonly long Version;
            internal readonly Binding[] Slots;
            internal ParameterBindingCache(long version, int capacity)
            {
                Version = version;
                Slots = new Binding[capacity];
            }
        }
        private ParameterBindingCache _parameterCache;

        /// <summary>
        /// Publishes the binding <see cref="ResolveCore"/> found locally for a default transient parameter, under the
        /// same rules as <see cref="CacheFastSlot"/>: rechecked under the disposal lock, valid until the next bind.
        /// </summary>
        private void CacheParameterSlot(int typeId, Type type, Binding served)
        {
            lock (_disposeLock)
            {
                if (IsDisposed) return;
                if (!_bindings.TryGetValue(type, out var binding) || !ReferenceEquals(binding, served)) return;
                long version = Volatile.Read(ref _bindingVersion);
                var cache = _parameterCache;
                if (cache == null || cache.Version != version || typeId >= cache.Slots.Length)
                {
                    var replacement = new ParameterBindingCache(version, Math.Max(16, typeId + 16));
                    if (cache != null && cache.Version == version)
                        Array.Copy(cache.Slots, replacement.Slots, cache.Slots.Length);
                    cache = replacement;
                    Volatile.Write(ref _parameterCache, cache);
                }
                Volatile.Write(ref cache.Slots[typeId], binding);
            }
        }

        /// <summary>
        /// Only resolved local singleton instances enter the fast cache. Transients were tried as cached
        /// <see cref="Binding"/> objects on 2026-10-15: the extra type test on every hit cost more on
        /// IL2CPP than the lookup it saved, and the shortcut bypassed the resolve accounting. Inherited
        /// values and adapters never enter the cache; every local bind bumps <c>_bindingVersion</c>,
        /// which drops the whole cache.
        /// </summary>
        private void CacheFastSlot(int typeId, Type type, object instance)
        {
            // Reject before taking the disposal lock; recheck cached ownership inside the lock so
            // concurrent rebinding cannot publish a stale instance.
            if (instance == null || !_bindings.TryGetValue(type, out var candidate)
                || !candidate.IsSingleton || !ReferenceEquals(candidate.Instance, instance)) return;
            lock (_disposeLock)
            {
                if (IsDisposed) return;
                if (!_bindings.TryGetValue(type, out var binding)
                    || !binding.IsSingleton || !ReferenceEquals(binding.Instance, instance)) return;
                long version = Volatile.Read(ref _bindingVersion);
                var cache = _fastCache;
                if (cache == null || cache.Version != version || typeId >= cache.Slots.Length)
                {
                    var replacement = new FastResolveCache(version, Math.Max(16, typeId + 16));
                    if (cache != null && cache.Version == version)
                        Array.Copy(cache.Slots, replacement.Slots, cache.Slots.Length);
                    cache = replacement;
                    Volatile.Write(ref _fastCache, cache);
                }
                Volatile.Write(ref cache.Slots[typeId], instance);
            }
        }
        // Optional feature maps are published on first registration, not per scope.
        // Their standard concurrency policy is unchanged once allocated.
        private ConcurrentDictionary<Type, bool> _crossBoundaryTypes;
        // Small striping: binds are rare and lock-striped, resolves are lock-free reads; the default
        // (processor-count locks, 31 buckets) charged every container for concurrency it never uses.
        // A copy-on-write Dictionary snapshot was measured on 2026-10-15 and rejected: the per-bind copy
        // doubled Mono startup and did not speed up IL2CPP transients.
        private readonly ConcurrentDictionary<Type, Binding> _bindings = new(concurrencyLevel: 1, capacity: 8);
        // Named bindings (Strange-style named injection): key = (type, name).
        // Missing explicit names never fall back to the default registration.
        private ConcurrentDictionary<(Type Type, string Name), Binding> _namedBindings;
        // Creation-ordered list of container-owned instances so Dispose tears down in REVERSE
        // creation order (a dependency created before its consumers is disposed after them,
        // so [Deconstruct]/Dispose can still touch it). The HashSet above stays for O(1)
        // membership/count/editor snapshots; this list carries the order guarantee.
        private List<object> _resolvedSingletonOrder;
        private int _keptSingletonCount; // guarded by _singletonLock
        private int _startablesResolved; // 1 once a context started this container's startables (#208)
        private List<IAsyncDisposable> _asyncDisposeBacklog; // guarded by _singletonLock
        private int _disposeState;
        private int _teardownInProgress;
        private readonly object _disposeLock = new();
        private ConcurrentDictionary<Type, bool> _lazyServiceTypes;
        internal Action<INexusService> LazyServiceResolvedCallback { get; set; }

        internal sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new();
            public bool Equals(T x, T y) => ReferenceEquals(x, y);
            public int GetHashCode(T obj) => obj == null ? 0 : RuntimeHelpers.GetHashCode(obj);
        }

        private bool IsDisposed => Volatile.Read(ref _disposeState) != 0;
        private void ThrowIfDisposed()
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(NexusDI));
        }

        private ConcurrentDictionary<TKey, TValue> GetOrCreateOptionalMap<TKey, TValue>(
            ref ConcurrentDictionary<TKey, TValue> map, IEqualityComparer<TKey> comparer = null)
        {
            var current = Volatile.Read(ref map);
            if (current != null) return current;
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                current = map;
                if (current == null)
                {
                    current = new ConcurrentDictionary<TKey, TValue>(comparer ?? EqualityComparer<TKey>.Default);
                    Volatile.Write(ref map, current);
                }
                return current;
            }
        }

        /// <summary>Safe editor snapshot of resolved singleton instances (thread-safe copy, no raw reference leak).</summary>
        internal IReadOnlyList<object> EditorResolvedSingletons
        {
            get
            {
                lock (_singletonLock)
                {
                    if (_resolvedSingletonOrder == null || _resolvedSingletonOrder.Count == 0)
                        return Array.Empty<object>();
                    return _resolvedSingletonOrder.ToArray();
                }
            }
        }

        private static readonly ConcurrentDictionary<Type, Action<object, NexusDI>> s_customInjectors = new();
        private static readonly ConcurrentDictionary<Type, Action<object>> s_customClearers = new();
        // The [Inject] members each generated injector was written for (InjectableMetadata.MemberSignature at generation).
        private static readonly ConcurrentDictionary<Type, string> s_injectorMembers = new();
        // Generated injectors are checked once per type, before their first run, against the type's real [Inject] members
        // (#191). A binder generated before a member was added, removed or re-attributed never sets it right, and no
        // reflection pass runs while an injector exists. True = current, false = dropped for reflection.
        private static readonly ConcurrentDictionary<Type, bool> s_checkedInjectors = new();
        // AOT codegen constructor factories (NexusGeneratedBinder.g.cs): zero-reflection
        // instantiation on every build target. Keyed by the CONCRETE type; the generated
        // lambda is `di => new T(di.Resolve<A>(), di.Resolve<B>())` so readonly/immutable
        // constructor state works and IL2CPP never falls back to ConstructorInfo.Invoke.
        private static readonly ConcurrentDictionary<Type, Func<NexusDI, object>> s_constructorFactories = new();
        // Generated constructor factories not yet compared with the type's constructor (#290). Until the check, the entry in
        // s_constructorFactories is a checking wrapper that runs it once and is then replaced by the factory or removed, so
        // CreateInstance does no extra work per call; a cached transient binding runs the check in RefreshBindingCache.
        private static readonly ConcurrentDictionary<Type, UncheckedConstructorFactory> s_uncheckedConstructorFactories = new();

        private sealed class UncheckedConstructorFactory
        {
            public Func<NexusDI, object> Checking;
            public Func<NexusDI, object> Factory;
            public string Parameters;
        }
        // Shared user-defined-interface filter (fluent AsImplementedInterfaces + ContextBuilder).
        // Interface metadata is immutable per Type, so the GetInterfaces() walk runs once per type.
        private static readonly ConcurrentDictionary<Type, Type[]> s_userDefinedInterfacesCache = new();

        private ConditionalWeakTable<object, PendingInjection> _pendingInjections; // created with the first pending member
        private readonly object _pendingInjectionsLock = new();
        // Keyed by the Binding object (not the requested Type): polymorphic bindings
        // (BindMultiple) expose ONE shared Binding under several interface keys, and a
        // type-keyed guard would let two threads construct the same singleton through
        // two different interfaces concurrently.
        private readonly object _singletonLock = new();
        // Per-binding wait handles for singleton construction synchronization
        private Dictionary<Binding, ManualResetEventSlim> _constructionWaitHandles; // first concurrent construction
        private readonly object _constructionWaitLock = new();
        private readonly Injector _injector;

        // ThreadStatic by design — cycle detection covers SYNCHRONOUS
        // resolution chains only. A factory that hands work to another thread and awaits
        // it would resume on a fresh stack slot; such async factories are outside the
        // supported contract (BindFactory is documented as synchronous).
        // Keyed by (type, name) so two DIFFERENT named bindings of the same type can
        // legitimately appear in one chain without a false circular-dependency error.
        // One thread-static reference: IL2CPP resolves every [ThreadStatic] access through thread-local
        // storage, so the chain lives in a single object read once per push and passed to the pop.
        private sealed class ResolutionStack
        {
            public Type[] Types = new Type[16];
            public string[] Names = new string[16];
            public int Depth;
        }
        [ThreadStatic] private static ResolutionStack s_resolution;

        /// <summary>Pushes (type, name) onto this thread's synchronous resolution chain; a repeat is a cycle.</summary>
        private static ResolutionStack PushResolution(Type type, string name, out int depth)
        {
            var stack = s_resolution ??= new ResolutionStack();
            var types = stack.Types;
            var names = stack.Names;
            depth = stack.Depth;
            for (int i = 0; i < depth; i++)
            {
                if (types[i] == type && string.Equals(names[i], name, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Circular dependency detected while resolving {type.FullName}{(string.IsNullOrEmpty(name) ? "" : $" (name '{name}')")}. Resolution chain forms a cycle.");
            }
            if (depth == types.Length)
            {
                Array.Resize(ref stack.Types, depth * 2);
                Array.Resize(ref stack.Names, depth * 2);
                types = stack.Types;
                names = stack.Names;
            }
            types[depth] = type;
            names[depth] = name;
            stack.Depth = depth + 1;
            return stack;
        }

        private static void PopResolution(ResolutionStack stack, int depth)
        {
            stack.Depth = depth;
            stack.Types[depth] = null;
            stack.Names[depth] = null;
        }

        private class Binding
        {
            public Type ConcreteType { get; set; }
            public volatile object Instance;
            // Backed by a private field so the property name cannot shadow the Lifetime type
            // inside this class (see the qualified enum references below).
            private Lifetime _lifetime = Nexus.Core.Lifetime.Transient;
            public Lifetime Lifetime
            {
                get => _lifetime;
                set => _lifetime = value;
            }
            /// <summary>
            /// Legacy accessor: <c>true</c> → <see cref="Lifetime.Scoped"/>, <c>false</c> →
            /// <see cref="Lifetime.Transient"/>. Kept so existing object initializers
            /// (<c>new Binding { IsSingleton = ... }</c>) compile unchanged.
            /// </summary>
            public bool IsSingleton
            {
                get => _lifetime != Nexus.Core.Lifetime.Transient;
                set => _lifetime = value ? Nexus.Core.Lifetime.Scoped : Nexus.Core.Lifetime.Transient;
            }
            public Func<object> Factory { get; set; }
            /// <summary>True for a <c>BindInstance</c> binding: its instance is the game's, never a type to construct (#190).</summary>
            public bool BoundInstance;
            /// <summary>Explicit constructor parameter values (fluent <c>WithParameter</c>). Null when none.</summary>
            public ParameterOverride[] ParameterOverrides { get; set; }

            // Transient fast path: the static lookups (generated factory, metadata, generated
            // injector) are cached here and refreshed whenever s_cacheGeneration moves.
            public int CacheGeneration = -1;
            public InjectableMetadata CachedMeta;
            public Func<NexusDI, object> CachedConstructor;
            public Action<object, NexusDI> CachedInjector;

            /// <summary>The managed id of the thread that constructs this singleton, 0 when none (guarded by _singletonLock;
            /// another thread waits on a handle, the same thread is in a cycle).</summary>
            public int Constructing;

            /// <summary>1 once a context took this startable singleton into its start (#208).</summary>
            public int Started;
        }

        /// <summary>Bumped by every change to the static caches so per-binding caches refresh.</summary>
        private static int s_cacheGeneration;

        /// <summary>
        /// An explicit value for one constructor parameter of a binding's implementation,
        /// supplied via the fluent <see cref="FluentTypeBinder{T}.WithParameter(Type, object)"/>.
        /// It fills the first free parameter of its exact type, else the first its type is assignable to;
        /// a value no parameter takes fails the construction (<see cref="MatchParameterOverrides"/>).
        /// </summary>
        internal sealed class ParameterOverride
        {
            public readonly Type Type;
            public readonly object Value;
            public ParameterOverride(Type type, object value)
            {
                Type = type;
                Value = value;
            }
        }

        /// <summary>
        /// Which override fills each constructor parameter (-1: none). Exact type matches are taken first, then a
        /// parameter the override's type is assignable to (an <c>Enemy</c> for an <c>IEnemy</c>); each override fills
        /// one parameter, in order. <paramref name="unusedOverride"/> is the first override no parameter takes, or -1:
        /// a value the caller passed is never dropped silently (#197).
        /// </summary>
        internal static int[] MatchParameterOverrides(Type[] parameterTypes, IReadOnlyList<ParameterOverride> overrides, out int unusedOverride)
        {
            unusedOverride = -1;
            if (overrides == null || overrides.Count == 0) return null;
            var map = new int[parameterTypes.Length];
            for (int i = 0; i < map.Length; i++) map[i] = -1;
            var used = new bool[overrides.Count];
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < parameterTypes.Length; i++)
                {
                    if (map[i] >= 0) continue;
                    for (int o = 0; o < overrides.Count; o++)
                    {
                        if (used[o]) continue;
                        var type = overrides[o].Type;
                        if (pass == 0 ? type == parameterTypes[i] : parameterTypes[i].IsAssignableFrom(type))
                        {
                            map[i] = o;
                            used[o] = true;
                            break;
                        }
                    }
                }
            for (int o = 0; o < used.Length; o++)
                if (!used[o]) { unusedOverride = o; break; }
            return map;
        }

        /// <summary>
        /// Fluent binding chain (Zenject/VContainer-style ergonomics):
        /// <c>di.BindFluent&lt;IFoo&gt;().To&lt;Foo&gt;().AsScoped()</c>,
        /// <c>di.BindFluent&lt;Foo&gt;().AsSingle().WithParameter(new FooOptions(1, 2))</c>.
        /// Every terminal method (<c>AsSingleton/AsScoped/AsTransient/AsSingle/AsCached/WithParameter</c>)
        /// applies the binding immediately (silently rebinding — no warning), so chain order is
        /// last-wins. The legacy <c>Bind&lt;T&gt;(bool)</c> overloads are untouched and remain canonical
        /// for existing code; this chain is a compatible addition.
        /// </summary>
        public sealed class FluentTypeBinder<T> where T : class
        {
            private readonly NexusDI _di;
            private Type _implType;
            private Lifetime _lifetime = Lifetime.Scoped;
            private bool _bindInterfaces;
            private readonly List<ParameterOverride> _overrides = new();
            private readonly Dictionary<Type, Binding> _applied = new();
            private NexusDI _appliedTarget;

            internal FluentTypeBinder(NexusDI di)
            {
                _di = di;
                _implType = typeof(T);
            }

            /// <summary>Sets the implementation type (default: the key type itself).</summary>
            public FluentTypeBinder<T> To<TImplementation>() where TImplementation : class, T
            {
                _implType = typeof(TImplementation);
                return this;
            }

            /// <summary>One instance for the whole application, registered on the ROOT container.</summary>
            public FluentTypeBinder<T> AsSingleton() { _lifetime = Lifetime.Singleton; Apply(); return this; }

            /// <summary>One instance per container (scope); disposed with the container, reverse creation order.</summary>
            public FluentTypeBinder<T> AsScoped() { _lifetime = Lifetime.Scoped; Apply(); return this; }

            /// <summary>A fresh instance per resolve; never owned by the container.</summary>
            public FluentTypeBinder<T> AsTransient() { _lifetime = Lifetime.Transient; Apply(); return this; }

            /// <summary>Zenject-compat alias: one instance per container (identical to <see cref="AsScoped"/>).</summary>
            public FluentTypeBinder<T> AsSingle() { _lifetime = Lifetime.Scoped; Apply(); return this; }

            /// <summary>VContainer-compat alias for per-scope caching (identical to <see cref="AsScoped"/>).</summary>
            public FluentTypeBinder<T> AsCached() { _lifetime = Lifetime.Scoped; Apply(); return this; }

            /// <summary>
            /// Also registers the implementation under all of its user-defined interfaces
            /// (one shared binding). The key type is always bound regardless.
            /// </summary>
            public FluentTypeBinder<T> AsImplementedInterfaces() { _bindInterfaces = true; Apply(); return this; }

            /// <summary>Alias of <see cref="AsImplementedInterfaces"/> (Zenject <c>AndSelf</c> naming).</summary>
            public FluentTypeBinder<T> AndSelf() { _bindInterfaces = true; Apply(); return this; }

            /// <summary>Supplies an explicit value for the constructor parameter of type <typeparamref name="TParam"/>, else the first one it is assignable to.</summary>
            public FluentTypeBinder<T> WithParameter<TParam>(TParam value) => WithParameter(typeof(TParam), value);

            /// <summary>Supplies an explicit value for the constructor parameter of the given type (reflection form).</summary>
            public FluentTypeBinder<T> WithParameter(Type parameterType, object value)
            {
                if (parameterType == null) throw new ArgumentNullException(nameof(parameterType));
                _overrides.Add(new ParameterOverride(parameterType, value));
                Apply();
                return this;
            }

            private void Apply()
            {
                var binding = new Binding
                {
                    ConcreteType = _implType,
                    Lifetime = _lifetime,
                    ParameterOverrides = _overrides.Count > 0 ? _overrides.ToArray() : null,
                };
                var target = _di.BindingTarget(_lifetime);
                // WithParameter(..).AsSingleton() on a child: the first step bound Scoped in the child, where it would
                // shadow the root's singleton (#211)
                if (_appliedTarget != null && _appliedTarget != target)
                {
                    _appliedTarget.RemoveBindingsIfCurrent(_applied);
                    _applied.Clear();
                }
                _appliedTarget = target;
                target.SetSharedBinding(typeof(T), _bindInterfaces ? GetUserDefinedInterfaces(_implType) : null, binding, _applied);
            }
        }

        // ─── Internal types shared by DI internals ───
        internal class InjectableField
        {
            public FieldInfo Field { get; set; }
            public Type Type { get; set; }
            public bool IsOptional { get; set; }
            public bool IsLazy { get; set; }
            /// <summary>Optional named-binding discriminator ([Inject(Name = ...)]). Null = default binding.</summary>
            public string Name { get; set; }
            /// <summary>Compiled setter delegate (fallback to reflection if null).</summary>
            public Action<object, object> Setter { get; set; }
            /// <summary>Compiled getter delegate (fallback to reflection if null).</summary>
            public Func<object, object> Getter { get; set; }
        }
        internal class InjectableProperty
        {
            public PropertyInfo Property { get; set; }
            public Type Type { get; set; }
            public bool IsOptional { get; set; }
            public bool IsLazy { get; set; }
            /// <summary>Optional named-binding discriminator ([Inject(Name = ...)]). Null = default binding.</summary>
            public string Name { get; set; }
            /// <summary>Compiled setter delegate (fallback to reflection if null).</summary>
            public Action<object, object> Setter { get; set; }
        }
        internal class InjectableMethod
        {
            public MethodInfo Method { get; set; }
            public Type[] ParameterTypes { get; set; }
            public bool[] OptionalParameterMask { get; set; }
            /// <summary>Per-parameter binding names for the injected method (null = default binding).</summary>
            public string[] ParameterNames { get; set; }
            /// <summary>Post-construct ordering when the method is [PostConstruct]-tagged.</summary>
            public int PostConstructOrder { get; set; }
            public bool IsPostConstruct { get; set; }
        }
        internal class InjectableMetadata
        {
            public InjectableField[] Fields { get; set; }
            public InjectableProperty[] Properties { get; set; }
            public InjectableMethod[] Methods { get; set; }
            public InjectableMethod[] PostConstructMethods { get; set; }
            /// <summary>Parameterless [Deconstruct]-tagged cleanup methods, ascending Order.</summary>
            public InjectableMethod[] DeconstructMethods { get; set; }
            public ConstructorInfo Constructor { get; set; }
            /// <summary>Why the container cannot construct this type, or null. Metadata is also built for
            /// instances it never constructs (injection, [Deconstruct] on dispose), so the error is raised
            /// only when construction is attempted.</summary>
            public string ConstructorError { get; set; }
            public Func<NexusDI, object> CompiledConstructor { get; set; }
            public Type[] ConstructorParameterTypes { get; set; }
            /// <summary>Per-parameter binding names for the injected constructor (null = default).</summary>
            public string[] ConstructorParameterNames { get; set; }
            /// <summary>Per-parameter C# optional-parameter flag (true = has a default value).</summary>
            public bool[] ConstructorParameterHasDefault { get; set; }
            /// <summary>Per-parameter default value when <see cref="ConstructorParameterHasDefault"/> is true.</summary>
            public object[] ConstructorParameterDefaults { get; set; }
            /// <summary>Per-parameter <c>[OptionalInject]</c> flag: an unbound optional parameter takes null without a log or a strict failure.</summary>
            public bool[] ConstructorParameterOptional { get; set; }
            /// <summary>True when any [Inject] field, property or method exists (the member-injection loops have work).</summary>
            public bool HasMembers => Fields.Length > 0 || Properties.Length > 0 || Methods.Length > 0;
            private string _memberSignature;
            /// <summary>
            /// The injected members as the generated binder writes them next to each injector (#191): one entry per field
            /// (<c>f:</c>), property (<c>p:</c>) and method (<c>m:</c>, one <c>p</c> per parameter), each with its declaring
            /// type's name, <c>?</c> when optional and <c>=name</c> when named, sorted ordinally and joined by <c>;</c>.
            /// An injector whose signature differs was generated for other members and is dropped before it runs.
            /// </summary>
            public string MemberSignature => _memberSignature ??= BuildMemberSignature();
            private string _constructorSignature;
            /// <summary>
            /// The injected constructor's parameters as the generated binder writes them next to each constructor factory
            /// (#290): per parameter its type's name, <c>?</c> when optional or defaulted and <c>=name</c> when named, joined by
            /// <c>,</c>. Null when the type has no constructor the container can use. A factory whose signature differs was
            /// generated for another constructor and is dropped before it runs.
            /// </summary>
            public string ConstructorSignature => _constructorSignature ??= BuildConstructorSignature();

            private string BuildConstructorSignature()
            {
                if (ConstructorParameterTypes == null) return null;
                var parameters = new string[ConstructorParameterTypes.Length];
                for (int i = 0; i < parameters.Length; i++)
                    parameters[i] = ConstructorParameterTypes[i].Name
                        + SignatureFlags(ConstructorParameterOptional[i] || ConstructorParameterHasDefault[i], ConstructorParameterNames[i]);
                return string.Join(",", parameters);
            }

            private string BuildMemberSignature()
            {
                var entries = new List<string>(Fields.Length + Properties.Length + Methods.Length);
                foreach (var f in Fields) entries.Add("f:" + f.Field.DeclaringType.Name + "." + f.Field.Name + SignatureFlags(f.IsOptional, f.Name));
                foreach (var p in Properties) entries.Add("p:" + p.Property.DeclaringType.Name + "." + p.Property.Name + SignatureFlags(p.IsOptional, p.Name));
                foreach (var m in Methods)
                {
                    var parameters = new string[m.ParameterTypes.Length];
                    for (int i = 0; i < parameters.Length; i++) parameters[i] = "p" + SignatureFlags(m.OptionalParameterMask[i], m.ParameterNames[i]);
                    entries.Add("m:" + m.Method.DeclaringType.Name + "." + m.Method.Name + "(" + string.Join(",", parameters) + ")");
                }
                entries.Sort(StringComparer.Ordinal);
                return string.Join(";", entries);
            }

            private static string SignatureFlags(bool optional, string name)
                => (optional ? "?" : "") + (string.IsNullOrEmpty(name) ? "" : "=" + name);
            /// <summary>
            /// A leaf takes nothing from the container (no constructor parameters, no members, no
            /// post-construct hooks) and therefore cannot take part in a resolution cycle.
            /// </summary>
            public bool IsLeaf => (ConstructorParameterTypes == null || ConstructorParameterTypes.Length == 0)
                && !HasMembers && PostConstructMethods == null;
        }
        private class ClearableMetadata
        {
            public FieldInfo[] Fields { get; set; }
            public PropertyInfo[] Properties { get; set; }
            /// <summary>Compiled null-setters (fallback to reflection if null).</summary>
            public Action<object, object>[] FieldSetters { get; set; }
            public Action<object, object>[] PropertySetters { get; set; }
        }
        private class PendingInjection
        {
            public bool InFlight; // a ReInject is resolving these outside the lock; guarded by _pendingInjectionsLock
            public readonly List<InjectableField> Fields = new();
            public readonly List<InjectableProperty> Properties = new();
            public readonly List<(InjectableMethod Method, int[] ParamIndices)> Methods = new();
        }

        // ─── Metadata cache (static, shared across containers) ───
        private static class MetadataCache
        {
            internal static readonly ConcurrentDictionary<Type, InjectableMetadata> InjectMeta = new();
            internal static readonly ConcurrentDictionary<Type, ClearableMetadata> ClearMeta = new();

            internal static InjectableMetadata GetOrCreateInjectMetadata(Type type)
            {
                return InjectMeta.GetOrAdd(type, t =>
                {
                    // Walk the inheritance chain base-first: reflection on the leaf type
                    // never returns PRIVATE members declared on base classes, so [Inject]
                    // on a private base-class field/property/method was silently skipped.
                    // DeclaredOnly per level surfaces every declaration exactly once.
                    var typeChain = new List<Type>();
                    for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                        typeChain.Add(cur);
                    typeChain.Reverse();
                    const BindingFlags DeclaredFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

                    // A static member is never injected: the attribute on one was ignored in silence by every path (#191).
                    foreach (var level in typeChain)
                    foreach (var member in level.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (member is Type) continue;
                        if (member.IsDefined(typeof(InjectAttribute), false) || member.IsDefined(typeof(OptionalInjectAttribute), false))
                            throw new InvalidOperationException($"[Inject] on static member {level.FullName}.{member.Name}: Nexus DI injects instance members only. Remove the attribute or make the member an instance member.");
                    }

                    var fieldList = new List<InjectableField>();
                    foreach (var level in typeChain)
                    foreach (var field in level.GetFields(DeclaredFlags))
                    {
                        var injectAttr = field.GetCustomAttribute<InjectAttribute>();
                        var optionalAttr = field.GetCustomAttribute<OptionalInjectAttribute>();
                        // P-fix: OptionalInjectAttribute does NOT derive from InjectAttribute, so
                        // [OptionalInject]-only members were never added here — they were silently
                        // NEVER INJECTED even when a binding existed (e.g. EconomyService's
                        // throttler stayed null → write-coalescing silently dead). Include both.
                        if (injectAttr != null || optionalAttr != null)
                        {
                            if (field.FieldType.IsValueType)
                                throw new InvalidOperationException($"Cannot inject value type field {t.FullName}.{field.Name}. Nexus DI only supports reference-type dependencies.");
                            fieldList.Add(new InjectableField
                            {
                                Field = field,
                                Type = field.FieldType,
                                IsOptional = optionalAttr != null,
                                Name = injectAttr?.Name,
                                IsLazy = field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(LazyInjection<>),
                                Setter = CompiledAccessorEmitter.CompileFieldSetter(t, field),
                                Getter = CompiledAccessorEmitter.CompileFieldGetter(t, field)
                            });
                        }
                    }

                    var propList = new List<InjectableProperty>();
                    // Overridden virtual properties appear once per declaring level in the
                    // chain walk; dedupe by name so injection runs once (the base-level
                    // PropertyInfo still dispatches virtually to the most-derived setter).
                    // The first level that carries the attribute is kept, so an [Inject] declared
                    // only on an override is honoured; both generators keep the same level (#191).
                    var seenPropNames = new HashSet<string>();
                    foreach (var level in typeChain)
                    foreach (var prop in level.GetProperties(DeclaredFlags))
                    {
                        var injectAttr = prop.GetCustomAttribute<InjectAttribute>();
                        var optionalAttr = prop.GetCustomAttribute<OptionalInjectAttribute>();
                        // P-fix: accept [OptionalInject]-only properties (see field comment).
                        if ((injectAttr != null || optionalAttr != null) && seenPropNames.Add(prop.Name))
                        {
                            if (!prop.CanWrite)
                                throw new InvalidOperationException($"[Inject] on get-only property {level.FullName}.{prop.Name}: the container cannot set it. Add a setter (it may be private) or remove the attribute.");
                            if (prop.PropertyType.IsValueType)
                                throw new InvalidOperationException($"Cannot inject value type property {t.FullName}.{prop.Name}. Nexus DI only supports reference-type dependencies.");
                            propList.Add(new InjectableProperty
                            {
                                Property = prop,
                                Type = prop.PropertyType,
                                IsOptional = optionalAttr != null,
                                IsLazy = prop.PropertyType.IsGenericType && prop.PropertyType.GetGenericTypeDefinition() == typeof(LazyInjection<>),
                                Name = injectAttr?.Name,
                                Setter = CompiledAccessorEmitter.CompilePropertySetter(t, prop)
                            });
                        }
                    }

                    var methodList = new List<InjectableMethod>();
                    var postConstructList = new List<InjectableMethod>();
                    var deconstructList = new List<InjectableMethod>();
                    // Dedupe overrides across chain levels by base definition so a virtual
                    // hook runs once (the retained MethodInfo still dispatches virtually to
                    // the most-derived override). The dedupe is applied only AFTER an
                    // attribute matched: skipping the whole method up front would drop an
                    // attribute declared on a derived override whose base declares none.
                    var seenInjectDefs = new HashSet<MethodInfo>();
                    var seenPostConstructDefs = new HashSet<MethodInfo>();
                    var seenDeconstructDefs = new HashSet<MethodInfo>();
                    foreach (var level in typeChain)
                    foreach (var method in level.GetMethods(DeclaredFlags))
                    {
                        var baseDef = method.GetBaseDefinition();
                        var injectAttr = method.GetCustomAttribute<InjectAttribute>();
                        var postAttr = method.GetCustomAttribute<PostConstructAttribute>();
                        var deconstructAttr = method.GetCustomAttribute<DeconstructAttribute>();
                        if (injectAttr != null && seenInjectDefs.Add(baseDef))
                        {
                            var parameters = method.GetParameters();
                            var paramTypes = new Type[parameters.Length];
                            var optionalMask = new bool[parameters.Length];
                            var paramNames = new string[parameters.Length];
                            for (int i = 0; i < parameters.Length; i++)
                            {
                                if (parameters[i].ParameterType.IsValueType)
                                    throw new InvalidOperationException($"Cannot inject value type parameter {t.FullName}.{method.Name}({parameters[i].Name}). Nexus DI only supports reference-type dependencies.");
                                paramTypes[i] = parameters[i].ParameterType;
                                optionalMask[i] = parameters[i].GetCustomAttribute<OptionalInjectAttribute>() != null;
                                // Honor [Inject(Name=...)] on method parameters so named
                                // bindings resolve exactly like fields/properties/ctor params.
                                var paramInject = parameters[i].GetCustomAttribute<InjectAttribute>();
                                if (paramInject != null) paramNames[i] = paramInject.Name;
                            }
                            methodList.Add(new InjectableMethod { Method = method, ParameterTypes = paramTypes, OptionalParameterMask = optionalMask, ParameterNames = paramNames });
                        }
                        if (postAttr != null && seenPostConstructDefs.Add(baseDef))
                        {
                            var parameters = method.GetParameters();
                            if (parameters.Length != 0)
                                throw new InvalidOperationException($"[PostConstruct] method {t.FullName}.{method.Name} must be parameterless.");
                            postConstructList.Add(new InjectableMethod
                            {
                                Method = method,
                                ParameterTypes = Array.Empty<Type>(),
                                OptionalParameterMask = Array.Empty<bool>(),
                                PostConstructOrder = postAttr.Order,
                                IsPostConstruct = true
                            });
                        }
                        if (deconstructAttr != null && seenDeconstructDefs.Add(baseDef))
                        {
                            var parameters = method.GetParameters();
                            if (parameters.Length != 0)
                                throw new InvalidOperationException($"[Deconstruct] method {t.FullName}.{method.Name} must be parameterless.");
                            deconstructList.Add(new InjectableMethod
                            {
                                Method = method,
                                ParameterTypes = Array.Empty<Type>(),
                                OptionalParameterMask = Array.Empty<bool>(),
                                PostConstructOrder = deconstructAttr.Order,
                                IsPostConstruct = false
                            });
                        }
                    }
                    postConstructList.Sort((a, b) => a.PostConstructOrder.CompareTo(b.PostConstructOrder));
                    deconstructList.Sort((a, b) => a.PostConstructOrder.CompareTo(b.PostConstructOrder));

                    ConstructorInfo targetCtor = null;
                    string ctorError = null;
                    var constructors = t.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
                    if (constructors.Length > 0)
                    {
                        foreach (var ctor in constructors)
                        {
                            // Accept both Strange-style [Construct] and Nexus-style [Inject]
                            // spellings for the preferred constructor.
                            bool marked = ctor.GetCustomAttribute<InjectAttribute>() != null
                                || ctor.GetCustomAttribute<ConstructAttribute>() != null;
                            if (marked)
                            {
                                if (targetCtor != null)
                                    throw new InvalidOperationException($"Multiple constructors marked with [Inject]/[Construct] in {t.FullName}. Only one injected constructor is allowed.");
                                targetCtor = ctor;
                            }
                        }

                        if (targetCtor == null)
                        {
                            if (constructors.Length == 1)
                            {
                                targetCtor = constructors[0];
                            }
                            else
                            {
                                foreach (var ctor in constructors)
                                {
                                    if (ctor.GetParameters().Length == 0)
                                    {
                                        targetCtor = ctor;
                                        break;
                                    }
                                }

                                if (targetCtor == null)
                                {
                                    ctorError = $"No suitable constructor found for type {t.FullName}. A type must either have a parameterless constructor or a constructor decorated with [Inject]/[Construct].";
                                }
                            }
                        }
                    }

                    Type[] ctorParamTypes = null;
                    string[] ctorParamNames = null;
                    bool[] ctorParamHasDefault = null;
                    object[] ctorParamDefaults = null;
                    bool[] ctorParamOptional = null;
                    if (targetCtor != null)
                    {
                        var parameters = targetCtor.GetParameters();
                        ctorParamTypes = new Type[parameters.Length];
                        ctorParamNames = new string[parameters.Length];
                        ctorParamHasDefault = new bool[parameters.Length];
                        ctorParamDefaults = new object[parameters.Length];
                        ctorParamOptional = new bool[parameters.Length];
                        for (int i = 0; i < parameters.Length; i++)
                        {
                            // Value-type parameters are permitted here: they can only be
                            // satisfied by an explicit ParameterOverride (e.g. the fluent
                            // WithParameter<TParam> chain / Zenject WithArguments parity), a
                            // C# optional-parameter default (CommandPoolManager(int = 4)), or
                            // pass-through for registered value-type bindings.
                            ctorParamTypes[i] = parameters[i].ParameterType;
                            ctorParamHasDefault[i] = parameters[i].HasDefaultValue;
                            if (parameters[i].HasDefaultValue)
                                ctorParamDefaults[i] = parameters[i].DefaultValue;
                            var paramInject = parameters[i].GetCustomAttribute<InjectAttribute>();
                            if (paramInject != null) ctorParamNames[i] = paramInject.Name;
                            ctorParamOptional[i] = parameters[i].IsDefined(typeof(OptionalInjectAttribute), false);
                        }
                    }

                    return new InjectableMetadata
                    {
                        Fields = fieldList.ToArray(),
                        Properties = propList.ToArray(),
                        Methods = methodList.ToArray(),
                        PostConstructMethods = postConstructList.Count > 0 ? postConstructList.ToArray() : null,
                        DeconstructMethods = deconstructList.Count > 0 ? deconstructList.ToArray() : null,
                        Constructor = targetCtor,
                        ConstructorError = ctorError,
                        CompiledConstructor = CompiledAccessorEmitter.CompileConstructor(targetCtor),
                        ConstructorParameterTypes = ctorParamTypes,
                        ConstructorParameterNames = ctorParamNames,
                        ConstructorParameterHasDefault = ctorParamHasDefault,
                        ConstructorParameterDefaults = ctorParamDefaults,
                        ConstructorParameterOptional = ctorParamOptional
                    };
                });
            }

            internal static ClearableMetadata GetOrCreateClearMetadata(Type type)
            {
                return ClearMeta.GetOrAdd(type, t =>
                {
                    // Same base-first hierarchy walk as the inject metadata: private
                    // base-class [Inject] members must also be clearable.
                    var typeChain = new List<Type>();
                    for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                        typeChain.Add(cur);
                    typeChain.Reverse();
                    const BindingFlags DeclaredFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

                    var fieldList = new List<FieldInfo>();
                    foreach (var level in typeChain)
                    foreach (var field in level.GetFields(DeclaredFlags))
                    {
                        // P-fix parity: [OptionalInject]-only members must also be clearable.
                        if ((field.GetCustomAttribute<InjectAttribute>() != null
                                || field.GetCustomAttribute<OptionalInjectAttribute>() != null)
                            && !field.FieldType.IsValueType)
                            fieldList.Add(field);
                    }

                    var propList = new List<PropertyInfo>();
                    var seenPropNames = new HashSet<string>();
                    foreach (var level in typeChain)
                    foreach (var prop in level.GetProperties(DeclaredFlags))
                    {
                        if ((prop.GetCustomAttribute<InjectAttribute>() != null
                                || prop.GetCustomAttribute<OptionalInjectAttribute>() != null)
                            && prop.CanWrite && !prop.PropertyType.IsValueType
                            && seenPropNames.Add(prop.Name))
                            propList.Add(prop);
                    }

                    var clearFields = fieldList.ToArray();
                    var clearProps = propList.ToArray();
                    var fieldSetters = new Action<object, object>[clearFields.Length];
                    var propSetters = new Action<object, object>[clearProps.Length];
                    for (int i = 0; i < clearFields.Length; i++) fieldSetters[i] = CompiledAccessorEmitter.CompileFieldSetter(t, clearFields[i]);
                    for (int i = 0; i < clearProps.Length; i++) propSetters[i] = CompiledAccessorEmitter.CompilePropertySetter(t, clearProps[i]);

                    return new ClearableMetadata { Fields = clearFields, Properties = clearProps, FieldSetters = fieldSetters, PropertySetters = propSetters };
                });
            }

            internal static void ClearAll()
            {
                InjectMeta.Clear();
                ClearMeta.Clear();
                CompiledAccessorEmitter.ClearWarnings();
            }
            // ─── Shared setter dispatch (compiled setter with reflection fallback) ───
            internal static void ApplyFieldSetter(InjectableField field, object instance, object value)
            {
                if (field.Setter != null) field.Setter(instance, value);
                else field.Field.SetValue(instance, value);
            }

            internal static void ApplyPropertySetter(InjectableProperty property, object instance, object value)
            {
                if (property.Setter != null) property.Setter(instance, value);
                else property.Property.SetValue(instance, value);
            }
        }

        // ─── Injector (instance-level injection logic) ───
        private class Injector
        {
            private readonly NexusDI _di;

            public Injector(NexusDI di) { _di = di; }

            public object CreateInstance(Type type, IReadOnlyList<ParameterOverride> overrides = null)
            {
                // AOT codegen constructor factory (NexusGeneratedBinder.g.cs): zero-reflection
                // instantiation on every build target. The generated lambda performs the
                // constructor calls directly (`new T(di.Resolve<A>(), ...)`), so readonly
                // fields/immutability work and IL2CPP never falls back to ConstructorInfo.Invoke.
                // The factory is skipped when explicit constructor overrides (fluent
                // WithParameter) are present: the generated lambda resolves parameters from
                // the container and would silently drop the user's supplied values. The
                // reflection-with-overrides path is authoritative whenever the caller
                // provided explicit constructor arguments.
                if ((overrides == null || overrides.Count == 0)
                    && s_constructorFactories.TryGetValue(type, out var ctorFactory))
                    return ctorFactory(_di);

                var meta = MetadataCache.GetOrCreateInjectMetadata(type);
                if ((overrides == null || overrides.Count == 0) && meta.CompiledConstructor != null)
                    return meta.CompiledConstructor(_di);
                return CreateInstanceCore(type, meta, overrides);
            }

            /// <summary>
            /// Transient creation with the static lookups cached on the binding: no dictionary
            /// lookups per instance once the binding has been resolved under the current cache
            /// generation. Overrides and an external adapter keep the general path.
            /// </summary>
            public object CreateAndInject(Binding binding)
            {
                var overrides = binding.ParameterOverrides;
                if ((overrides != null && overrides.Length > 0) || _di.ExternalAdapter != null)
                {
                    var general = CreateInstance(binding.ConcreteType, overrides);
                    _di.InjectOrEnd(general);
                    return general;
                }
                int generation = Volatile.Read(ref s_cacheGeneration);
                if (Volatile.Read(ref binding.CacheGeneration) != generation)
                    RefreshBindingCache(binding, generation);
                var type = binding.ConcreteType;
                var meta = binding.CachedMeta;
                var ctor = binding.CachedConstructor;
                object instance = ctor != null ? ctor(_di) : CreateInstanceCore(type, meta, null);
                try
                {
                    var injector = binding.CachedInjector;
                    if (injector != null)
                    {
                        injector(instance, _di);
                        RunPostConstructs(instance, meta);
                        return instance;
                    }
                    if (meta.HasMembers)
                    {
                        InjectFields(instance, type, meta);
                        InjectProperties(instance, type, meta);
                        InjectMethods(instance, type, meta);
                    }
                    RunPostConstructs(instance, meta);
                    return instance;
                }
                catch
                {
                    _di.EndFailedConstruction(instance);
                    throw;
                }
            }

            private static void RefreshBindingCache(Binding binding, int generation)
            {
                var type = binding.ConcreteType;
                var meta = MetadataCache.GetOrCreateInjectMetadata(type);
                CheckConstructorFactory(type);
                s_constructorFactories.TryGetValue(type, out var factory);
                binding.CachedMeta = meta;
                binding.CachedConstructor = factory ?? meta.CompiledConstructor;
                // a stale injector is dropped here, which moves the generation: the next creation refreshes again
                binding.CachedInjector = GetVerifiedInjector(type, meta);
                Volatile.Write(ref binding.CacheGeneration, generation); // publish after the fields
            }

            private object CreateInstanceCore(Type type, InjectableMetadata meta, IReadOnlyList<ParameterOverride> overrides)
            {
                if (meta.Constructor == null)
                {
                    if (meta.ConstructorError != null) throw new InvalidOperationException(meta.ConstructorError);
                    if (overrides != null && overrides.Count > 0) throw UnusedOverride(type, overrides[0]);
                    return Activator.CreateInstance(type, true);
                }

                var paramTypes = meta.ConstructorParameterTypes;
                var paramNames = meta.ConstructorParameterNames;
                var args = new object[paramTypes.Length];
                var overrideFor = MatchParameterOverrides(paramTypes, overrides, out int unusedOverride);
                if (unusedOverride >= 0) throw UnusedOverride(type, overrides[unusedOverride]);
                for (int i = 0; i < paramTypes.Length; i++)
                {
                    if (overrideFor != null && overrideFor[i] >= 0)
                    {
                        args[i] = overrides[overrideFor[i]].Value;
                        continue;
                    }

                    args[i] = string.IsNullOrEmpty(paramNames?[i])
                        ? _di.TryResolve(paramTypes[i])
                        : _di.TryResolve(paramTypes[i], paramNames[i]);

                    // C# optional parameter (e.g. `CommandPoolManager(NexusDI, int initialSize = 4)`):
                    // an explicit binding/override wins, otherwise the declared default is used —
                    // this is a satisfied dependency, never a warning or strict-mode failure.
                    if (args[i] == null
                        && meta.ConstructorParameterHasDefault != null
                        && i < meta.ConstructorParameterHasDefault.Length
                        && meta.ConstructorParameterHasDefault[i])
                    {
                        args[i] = meta.ConstructorParameterDefaults[i];
                        continue;
                    }
                    // [OptionalInject]: null is the declared answer for an unbound parameter (#191).
                    if (args[i] == null && meta.ConstructorParameterOptional[i]) continue;

                    if (args[i] == null && _di.StrictInjection)
                    {
                        throw new InvalidOperationException(
                            $"Strict injection failed: constructor parameter {i} of type '{paramTypes[i].FullName}' on '{type.FullName}' is not registered.");
                    }
                    // Non-strict mode previously passed null ctor args silently —
                    // a ctor that dereferences the dependency surfaced a bare NRE with no hint
                    // of WHICH binding was missing. Logged in ALL build targets: a missing
                    // binding is a configuration error and must never be silent in production.
                    if (args[i] == null && !_di.StrictInjection)
                    {
                        Services.NexusLog.WarnAlways(
                            $"[Nexus] Constructor parameter {i} ('{paramTypes[i].FullName}') on '{type.FullName}' is not registered; passing null. " +
                            "Enable StrictInjection or mark the dependency [OptionalInject] to make this explicit.");
                    }
                }

                try { return meta.Constructor.Invoke(args); }
                catch (TargetInvocationException ex)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
            }

            private static InvalidOperationException UnusedOverride(Type type, ParameterOverride unused)
                => new InvalidOperationException(
                    $"No constructor parameter of '{type.FullName}' takes the explicit {unused.Type.FullName} value " +
                    "(WithParameter, or a typed factory's argument): a parameter takes a value of its own type or one assignable to it.");

            public void Inject(object instance)
            {
                if (instance == null) return;

                if (_di.ExternalAdapter != null)
                {
                    _di.ExternalAdapter.Inject(instance);
                    return;
                }

                var type = instance.GetType();
                var meta = MetadataCache.GetOrCreateInjectMetadata(type);
                var injector = GetVerifiedInjector(type, meta);
                if (injector != null)
                {
                    // A generated (AOT) injector replaces member injection, but [PostConstruct]
                    // must still run — the reflection path always ran it, so skipping it here
                    // would silently drop post-construction hooks on the AOT path.
                    injector(instance, _di);
                    RunPostConstructs(instance, meta);
                    return;
                }

                InjectFields(instance, type, meta);
                InjectProperties(instance, type, meta);
                InjectMethods(instance, type, meta);
                RunPostConstructs(instance, meta);
            }

            // ─── A dependency the container cannot supply: the one answer every path gives (#191) ───
            // Strict injection throws; otherwise the member is recorded for ReInjectAll and the error is logged in every build,
            // because a silently-null [Inject] member surfaces as an unexplained NullReferenceException far from the cause.

            internal void MissingField(object instance, Type type, InjectableField f)
            {
                if (_di.StrictInjection)
                    throw new InvalidOperationException(
                        $"Strict injection failed: [Inject] field '{type.FullName}.{f.Field.Name}' of type '{f.Type.FullName}'{NameClause(f.Name)} is not registered. Mark with [OptionalInject] if this dependency is optional.");
                _di.RecordPendingField(instance, f);
                NexusRuntime.Logger?.LogError($"[Nexus] [Inject] dependency '{f.Type.FullName}' for field '{type.FullName}.{f.Field.Name}' is not registered; the field was left null.");
            }

            internal void MissingProperty(object instance, Type type, InjectableProperty p)
            {
                if (_di.StrictInjection)
                    throw new InvalidOperationException(
                        $"Strict injection failed: [Inject] property '{type.FullName}.{p.Property.Name}' of type '{p.Type.FullName}'{NameClause(p.Name)} is not registered. Mark with [OptionalInject] if this dependency is optional.");
                _di.RecordPendingProperty(instance, p);
                NexusRuntime.Logger?.LogError($"[Nexus] [Inject] dependency '{p.Type.FullName}' for property '{type.FullName}.{p.Property.Name}' is not registered; the property was left null.");
            }

            /// <summary>The method is not invoked: ReInjectAll invokes it once every required parameter is bound.</summary>
            internal void MissingParameter(object instance, Type type, InjectableMethod m, int index)
            {
                string name = m.ParameterNames[index];
                if (_di.StrictInjection)
                    throw new InvalidOperationException(
                        $"Strict injection failed: [Inject] method '{type.FullName}.{m.Method.Name}' parameter {index} of type '{m.ParameterTypes[index].FullName}'{NameClause(name)} is not registered. Mark with [OptionalInject] if this dependency is optional.");
                _di.RecordPendingMethodParam(instance, m, index);
                NexusRuntime.Logger?.LogError($"[Nexus] [Inject] dependency '{m.ParameterTypes[index].FullName}' for method '{type.FullName}.{m.Method.Name}' is not registered; method invocation deferred.");
            }

            private static string NameClause(string name) => string.IsNullOrEmpty(name) ? "" : $" (name '{name}')";

            /// <summary>
            /// Invokes every [PostConstruct]-tagged method in ascending Order after all
            /// injections are applied. A dependency a non-strict container could not find is still null here.
            /// </summary>
            private void RunPostConstructs(object instance, InjectableMetadata meta)
            {
                if (meta.PostConstructMethods == null) return;
                for (int i = 0; i < meta.PostConstructMethods.Length; i++)
                {
                    try { meta.PostConstructMethods[i].Method.Invoke(instance, null); }
                    catch (TargetInvocationException ex)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                        throw;
                    }
                }
            }

            /// <summary>
            /// Invokes every [Deconstruct]-tagged method in ascending Order BEFORE the instance
            /// is disposed by the container, while its injected members are still assigned.
            /// </summary>
            internal void RunDeconstructs(object instance, InjectableMetadata meta)
            {
                if (meta.DeconstructMethods == null) return;
                for (int i = 0; i < meta.DeconstructMethods.Length; i++)
                {
                    try { meta.DeconstructMethods[i].Method.Invoke(instance, null); }
                    catch (TargetInvocationException ex)
                    {
                        NexusRuntime.Logger?.LogError($"[Nexus] [Deconstruct] method {instance.GetType().FullName}.{meta.DeconstructMethods[i].Method.Name} threw: {ex.InnerException ?? ex}");
                    }
                    catch (Exception ex)
                    {
                        NexusRuntime.Logger?.LogError($"[Nexus] [Deconstruct] method {instance.GetType().FullName}.{meta.DeconstructMethods[i].Method.Name} threw: {ex}");
                    }
                }
            }

            private void InjectFields(object instance, Type type, InjectableMetadata meta)
            {
                for (int i = 0; i < meta.Fields.Length; i++)
                {
                    var f = meta.Fields[i];

                    if (f.IsLazy)
                    {
                        var existingLazy = f.Getter != null ? f.Getter(instance) : f.Field.GetValue(instance);
                        if (existingLazy == null)
                        {
                            // Forward the [Inject(Name=...)] discriminator so named
                            // bindings are honored on first access instead of being dropped.
                            // Set only while still null; injecting one instance is single-threaded, so no lock (#312).
                            MetadataCache.ApplyFieldSetter(f, instance, Activator.CreateInstance(f.Type,
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.CreateInstance,
                                null, new object[] { _di, f.Name }, null));
                        }
                        continue;
                    }

                    var resolvedValue = string.IsNullOrEmpty(f.Name)
                        ? _di.TryResolve(f.Type)
                        : _di.TryResolve(f.Type, f.Name);
                    if (resolvedValue != null)
                        MetadataCache.ApplyFieldSetter(f, instance, resolvedValue);
                    else if (!f.IsOptional)
                        MissingField(instance, type, f);
                }
            }

            private void InjectProperties(object instance, Type type, InjectableMetadata meta)
            {
                for (int i = 0; i < meta.Properties.Length; i++)
                {
                    var p = meta.Properties[i];

                    if (p.IsLazy)
                    {
                        var existingLazy = p.Property.GetValue(instance);
                        if (existingLazy == null)
                        {
                            // set only while still null, as for fields
                            MetadataCache.ApplyPropertySetter(p, instance, Activator.CreateInstance(p.Type,
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.CreateInstance,
                                null, new object[] { _di, p.Name }, null));
                        }
                        continue;
                    }

                    var resolvedValue = string.IsNullOrEmpty(p.Name)
                        ? _di.TryResolve(p.Type)
                        : _di.TryResolve(p.Type, p.Name);
                    if (resolvedValue != null)
                        MetadataCache.ApplyPropertySetter(p, instance, resolvedValue);
                    else if (!p.IsOptional)
                        MissingProperty(instance, type, p);
                }
            }

            private void InjectMethods(object instance, Type type, InjectableMetadata meta)
            {
                for (int i = 0; i < meta.Methods.Length; i++)
                {
                    var m = meta.Methods[i];
                    var args = new object[m.ParameterTypes.Length];
                    // Track whether all required parameters were resolved.
                    // If any required parameter is missing, skip the invocation entirely and
                    // record it as pending — invoking with null could cause a
                    // NullReferenceException inside user code with no clear error origin.
                    bool allRequiredResolved = true;

                    for (int j = 0; j < m.ParameterTypes.Length; j++)
                    {
                        // Resolve through the named binding when [Inject(Name=...)]
                        // is present on the parameter, mirroring field/property/ctor behavior.
                        string paramName = m.ParameterNames != null ? m.ParameterNames[j] : null;
                        args[j] = string.IsNullOrEmpty(paramName)
                            ? _di.TryResolve(m.ParameterTypes[j])
                            : _di.TryResolve(m.ParameterTypes[j], paramName);
                        // Optional: null is acceptable — leave it null.
                        if (args[j] == null && !m.OptionalParameterMask[j])
                        {
                            MissingParameter(instance, type, m, j);
                            allRequiredResolved = false;
                        }
                    }

                    // Only invoke the method when every required parameter is available.
                    // Methods with unresolved required parameters are re-attempted during
                    // the next ReInjectAll() pass (triggered after additional bindings are registered).
                    if (allRequiredResolved)
                    {
                        m.Method.Invoke(instance, args);
                    }
                }
            }
        }

        // ─── Clearer (static injected-reference clearing) ───
        private static class Clearer
        {
            public static void ClearInjectedReferences(object instance)
            {
                if (instance == null) return;
                if (instance is IResettable resettable)
                    resettable.Reset();

                var type = instance.GetType();
                // a generated clearer is as old as its injector: used only once the injector is known current
                if (s_customClearers.TryGetValue(type, out var clearer)
                    && GetVerifiedInjector(type, MetadataCache.GetOrCreateInjectMetadata(type)) != null)
                {
                    clearer(instance);
                    return;
                }

                var meta = MetadataCache.GetOrCreateClearMetadata(type);
                for (int i = 0; i < meta.Fields.Length; i++)
                {
                    var setter = meta.FieldSetters != null ? meta.FieldSetters[i] : null;
                    if (setter != null) setter(instance, null);
                    else meta.Fields[i].SetValue(instance, null);
                }
                for (int i = 0; i < meta.Properties.Length; i++)
                {
                    var setter = meta.PropertySetters != null ? meta.PropertySetters[i] : null;
                    if (setter != null) setter(instance, null);
                    else meta.Properties[i].SetValue(instance, null);
                }
            }
        }

        // ─── Constructor ───
        public NexusDI(NexusDI parent = null)
        {
            _parent = parent;
            _injector = new Injector(this);
        }

        /// <summary>
        /// Creates a child scope (container) for VContainer-style hierarchical lifetimes.
        /// <see cref="Lifetime.Scoped"/> instances resolved through the child are owned by the
        /// child and disposed — in reverse creation order — when the child is disposed; the parent
        /// and its instances are never affected. Types the child does not register fall back to the
        /// parent chain (parent-scope resolution). <see cref="Lifetime.Singleton"/> bindings made on
        /// the child are registered on the root container instead.
        /// </summary>
        /// <example>
        /// <code>
        /// using var child = parentContainer.CreateChildScope(scope =>
        /// {
        ///     scope.Bind&lt;ICombatModel, CombatModel&gt;(Lifetime.Scoped);
        /// });
        /// // child.Dispose() disposes CombatModel; parentContainer is unaffected.
        /// </code>
        /// </example>
        public NexusDI CreateChildScope(Action<NexusDI> configure = null)
        {
            ThrowIfDisposed();
            var child = new NexusDI(this);
            configure?.Invoke(child);
            return child;
        }

        /// <summary>Singleton bindings live on the root container; all other lifetimes bind where called.</summary>
        private NexusDI BindingTarget(Lifetime lifetime) => lifetime == Lifetime.Singleton ? GetRootContainer() : this;

        private NexusDI GetRootContainer()
        {
            var current = this;
            while (current._parent != null) current = current._parent;
            return current;
        }

        /// <summary>
        /// Starts a fluent binding chain (Zenject/VContainer-style):
        /// <c>di.BindFluent&lt;IFoo&gt;().To&lt;Foo&gt;().AsScoped().AsImplementedInterfaces()</c>.
        /// The chain applies the binding at each terminal call (<c>AsSingleton/AsScoped/AsTransient/
        /// AsSingle/AsCached/WithParameter</c>); calling <c>BindFluent</c> alone registers nothing.
        /// </summary>
        public FluentTypeBinder<T> BindFluent<T>() where T : class
        {
            ThrowIfDisposed();
            return new FluentTypeBinder<T>(this);
        }

        // ─── Public API: Bind ───

        /// <summary>
        /// Single write point for the default binding map: a rebind that silently
        /// replaces an existing registration is almost always a configuration mistake,
        /// so it is logged (the container stays last-write-wins for compatibility).
        /// </summary>
        private void SetBinding(Type key, Binding binding)
        {
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                SetBindingCore(key, binding);
            }
        }

        private static bool CanRetainSingleton(Binding existing, Binding binding)
            => existing.Instance != null && !existing.BoundInstance && existing.Lifetime == Lifetime.Singleton
                && binding.Lifetime == Lifetime.Singleton && existing.ConcreteType == binding.ConcreteType
                && existing.Factory == null && binding.Factory == null && binding.Instance == null
                && (binding.ParameterOverrides == null || SameOverrides(existing.ParameterOverrides, binding.ParameterOverrides));

        private void SetSharedBinding(Type key, Type[] aliases, Binding binding, Dictionary<Type, Binding> applied = null)
        {
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                // Retain one binding for the whole alias group, never one instance per key.
                Binding retained = null;
                if (_bindings.TryGetValue(key, out var existing) && CanRetainSingleton(existing, binding))
                    retained = existing;
                if (retained == null && aliases != null)
                    for (int i = 0; i < aliases.Length; i++)
                        if (_bindings.TryGetValue(aliases[i], out existing) && CanRetainSingleton(existing, binding))
                        {
                            retained = existing;
                            break;
                        }
                binding = retained ?? binding;
                // A fluent chain owns changed keys, not pre-existing registrations of a retained singleton.
                if (applied != null && (!_bindings.TryGetValue(key, out existing) || !ReferenceEquals(existing, binding)))
                    applied[key] = binding;
                SetBindingCore(key, binding, retainSingleton: false);
                if (aliases != null)
                    for (int i = 0; i < aliases.Length; i++)
                    {
                        if (applied != null && (!_bindings.TryGetValue(aliases[i], out existing) || !ReferenceEquals(existing, binding)))
                            applied[aliases[i]] = binding;
                        SetBindingCore(aliases[i], binding, retainSingleton: false);
                    }
            }
        }

        private void SetBindingCore(Type key, Binding binding, bool retainSingleton = true)
        {
            if (_bindings.TryGetValue(key, out var existing) && !ReferenceEquals(existing, binding))
            {
                // A scene that binds its Lifetime.Singleton again on every load keeps the instance the root already built,
                // instead of building a second one and keeping the first alive (#197); with WithParameter, when the values
                // are equal (#211). Different values build a new one, with the warning below. A binding without values
                // keeps it too: AsSingleton().WithParameter(x) applies AsSingleton first.
                if (retainSingleton && CanRetainSingleton(existing, binding))
                    return;
                // Re-registering the exact same shape with no live instance is a benign
                // idempotent pattern (e.g. a command type bound once per handled signal);
                // only a materially different rebind — or one that discards an already
                // resolved singleton — indicates a probable configuration mistake.
                bool equivalent = existing.ConcreteType == binding.ConcreteType
                    && existing.Lifetime == binding.Lifetime
                    && existing.Factory == binding.Factory
                    && existing.Instance == null && binding.Instance == null;
                if (!equivalent)
                {
                    Services.NexusLog.WarnAlways(
                        $"[Nexus] Rebinding '{key.FullName}': an existing registration is being replaced." +
                        (existing.Instance != null
                            ? " The previous binding already produced a singleton instance; it stays alive until the container is disposed."
                            : string.Empty));
                }
            }
            _bindings[key] = binding;
            Interlocked.Increment(ref _bindingVersion);
        }

        /// <summary>Removes only this fluent chain's writes that are still current when it moves to another container.</summary>
        private void RemoveBindingsIfCurrent(Dictionary<Type, Binding> applied)
        {
            lock (_disposeLock)
            {
                bool removed = false;
                var entries = (ICollection<KeyValuePair<Type, Binding>>)_bindings;
                foreach (var entry in applied)
                    removed |= entries.Remove(entry);
                if (removed) Interlocked.Increment(ref _bindingVersion);
            }
        }

        private static bool SameOverrides(ParameterOverride[] a, ParameterOverride[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].Type != b[i].Type || !Equals(a[i].Value, b[i].Value)) return false;
            return true;
        }

        /// <summary>Named-map counterpart of <see cref="SetBinding"/>.</summary>
        private void SetNamedBinding((Type Type, string Name) key, Binding binding)
        {
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                SetNamedBindingCore(key, binding);
            }
        }

        private void SetNamedBindingCore((Type Type, string Name) key, Binding binding)
        {
            var namedBindings = GetOrCreateOptionalMap(ref _namedBindings);
            if (namedBindings.TryGetValue(key, out var existing) && !ReferenceEquals(existing, binding))
            {
                // the named form of the retained singleton in SetBindingCore (#478)
                if (CanRetainSingleton(existing, binding)) return;
                Services.NexusLog.WarnAlways(
                    $"[Nexus] Rebinding '{key.Type.FullName}' (name '{key.Name}'): an existing registration is being replaced.");
            }
            namedBindings[key] = binding;
        }

        public void Bind<TInterface, TImplementation>(bool isSingleton = true) where TImplementation : class, TInterface
        {
            SetBinding(typeof(TInterface), new Binding { ConcreteType = typeof(TImplementation), IsSingleton = isSingleton });
        }

        public void Bind<T>(bool isSingleton = true) where T : class
        {
            SetBinding(typeof(T), new Binding { ConcreteType = typeof(T), IsSingleton = isSingleton });
        }

        public void Bind(Type type, bool isSingleton = true)
        {
            SetBinding(type, new Binding { ConcreteType = type, IsSingleton = isSingleton });
        }

        public void Bind(Type interfaceType, Type implementationType, bool isSingleton = true)
        {
            SetBinding(interfaceType, new Binding { ConcreteType = implementationType, IsSingleton = isSingleton });
        }

        // ─── Explicit-lifetime Bind overloads (Lifetime.Scoped/Singleton/Transient) ───
        // Singleton bindings are registered on the ROOT container (BindingTarget), so every
        // container in the hierarchy shares one instance and it is disposed with the root.

        /// <summary>Binds with an explicit <see cref="Lifetime"/> (see <see cref="Lifetime"/> for semantics).</summary>
        public void Bind<TInterface, TImplementation>(Lifetime lifetime) where TImplementation : class, TInterface
        {
            BindingTarget(lifetime).SetBinding(typeof(TInterface), new Binding { ConcreteType = typeof(TImplementation), Lifetime = lifetime });
        }

        /// <summary>Binds a self-referencing type with an explicit <see cref="Lifetime"/>.</summary>
        public void Bind<T>(Lifetime lifetime) where T : class
        {
            BindingTarget(lifetime).SetBinding(typeof(T), new Binding { ConcreteType = typeof(T), Lifetime = lifetime });
        }

        /// <summary>Binds a type with an explicit <see cref="Lifetime"/> (reflection form).</summary>
        public void Bind(Type type, Lifetime lifetime)
        {
            BindingTarget(lifetime).SetBinding(type, new Binding { ConcreteType = type, Lifetime = lifetime });
        }

        /// <summary>Binds an interface to an implementation with an explicit <see cref="Lifetime"/> (reflection form).</summary>
        public void Bind(Type interfaceType, Type implementationType, Lifetime lifetime)
        {
            BindingTarget(lifetime).SetBinding(interfaceType, new Binding { ConcreteType = implementationType, Lifetime = lifetime });
        }

        /// <summary>Binds a named implementation (Strange-style). Resolves only against [Inject(Name=...)].</summary>
        public void Bind<TInterface, TImplementation>(string name, bool isSingleton = true) where TImplementation : class, TInterface
        {
            if (string.IsNullOrEmpty(name)) { Bind<TInterface, TImplementation>(isSingleton); return; }
            SetNamedBinding((typeof(TInterface), name), new Binding { ConcreteType = typeof(TImplementation), IsSingleton = isSingleton });
        }

        /// <summary>Binds a named self-referencing type.</summary>
        public void Bind<T>(string name, bool isSingleton = true) where T : class
        {
            if (string.IsNullOrEmpty(name)) { Bind<T>(isSingleton); return; }
            SetNamedBinding((typeof(T), name), new Binding { ConcreteType = typeof(T), IsSingleton = isSingleton });
        }

        /// <summary>Binds a named implementation with an explicit <see cref="Lifetime"/>.</summary>
        public void Bind<TInterface, TImplementation>(string name, Lifetime lifetime) where TImplementation : class, TInterface
        {
            if (string.IsNullOrEmpty(name)) { Bind<TInterface, TImplementation>(lifetime); return; }
            BindingTarget(lifetime).SetNamedBinding((typeof(TInterface), name), new Binding { ConcreteType = typeof(TImplementation), Lifetime = lifetime });
        }

        /// <summary>Binds a named self-referencing type with an explicit <see cref="Lifetime"/>.</summary>
        public void Bind<T>(string name, Lifetime lifetime) where T : class
        {
            if (string.IsNullOrEmpty(name)) { Bind<T>(lifetime); return; }
            BindingTarget(lifetime).SetNamedBinding((typeof(T), name), new Binding { ConcreteType = typeof(T), Lifetime = lifetime });
        }

        /// <summary>Binds a named type with an explicit <see cref="Lifetime"/> (reflection form).</summary>
        public void Bind(Type type, string name, Lifetime lifetime)
        {
            if (string.IsNullOrEmpty(name)) { Bind(type, lifetime); return; }
            BindingTarget(lifetime).SetNamedBinding((type, name), new Binding { ConcreteType = type, Lifetime = lifetime });
        }

        /// <summary>Binds a named type (reflection-form).</summary>
        public void Bind(Type type, string name, bool isSingleton = true)
        {
            if (string.IsNullOrEmpty(name)) { Bind(type, isSingleton); return; }
            SetNamedBinding((type, name), new Binding { ConcreteType = type, IsSingleton = isSingleton });
        }

        /// <summary>
        /// Binds a single concrete implementation under MULTIPLE interfaces (Strange-style
        /// polymorphic binding: <c>Bind&lt;IHittable&gt;().Bind&lt;IUpdateable&gt;().To&lt;Romulan&gt;()</c>).
        /// All keys share ONE <see cref="Binding"/> object, so a singleton resolves to the same
        /// instance through every interface; a transient binding produces a fresh instance per
        /// resolve, also shared across all interfaces for that single resolve.
        /// </summary>
        public void BindMultiple<TInterface1, TInterface2, TImplementation>(bool isSingleton = true)
            where TImplementation : class, TInterface1, TInterface2
            => BindMultiple(new[] { typeof(TInterface1), typeof(TInterface2) }, typeof(TImplementation), isSingleton);

        /// <summary>Three-interface polymorphic binding (see the two-interface overload).</summary>
        public void BindMultiple<TInterface1, TInterface2, TInterface3, TImplementation>(bool isSingleton = true)
            where TImplementation : class, TInterface1, TInterface2, TInterface3
            => BindMultiple(new[] { typeof(TInterface1), typeof(TInterface2), typeof(TInterface3) }, typeof(TImplementation), isSingleton);

        /// <summary>Reflection-form polymorphic binding sharing ONE Binding instance across all interfaces and concrete type.</summary>
        public void BindMultiple(Type[] interfaceTypes, Type concreteType, bool isSingleton = true)
            => BindMultiple(interfaceTypes, concreteType, isSingleton ? Lifetime.Scoped : Lifetime.Transient);

        /// <summary>Two-interface polymorphic binding with an explicit <see cref="Lifetime"/>.</summary>
        public void BindMultiple<TInterface1, TInterface2, TImplementation>(Lifetime lifetime)
            where TImplementation : class, TInterface1, TInterface2
            => BindMultiple(new[] { typeof(TInterface1), typeof(TInterface2) }, typeof(TImplementation), lifetime);

        /// <summary>Three-interface polymorphic binding with an explicit <see cref="Lifetime"/>.</summary>
        public void BindMultiple<TInterface1, TInterface2, TInterface3, TImplementation>(Lifetime lifetime)
            where TImplementation : class, TInterface1, TInterface2, TInterface3
            => BindMultiple(new[] { typeof(TInterface1), typeof(TInterface2), typeof(TInterface3) }, typeof(TImplementation), lifetime);

        /// <summary>Reflection-form polymorphic binding with an explicit <see cref="Lifetime"/>.</summary>
        public void BindMultiple(Type[] interfaceTypes, Type concreteType, Lifetime lifetime)
        {
            var shared = new Binding { ConcreteType = concreteType, Lifetime = lifetime };
            BindingTarget(lifetime).SetSharedBinding(concreteType, interfaceTypes, shared);
        }

        // ─── Cross-Boundary Binding (StrangeIoC-style cross-context injection) ───

        /// <summary>
        /// Binds an implementation as cross-boundary — registered as a singleton in the current
        /// container AND marked for parent-chain resolution in descendant containers. Descendant
        /// contexts resolve marked types via <see cref="ResolveCrossBoundary"/>.
        /// </summary>
        public void BindCrossBoundary<TInterface, TImplementation>()
            where TImplementation : class, TInterface
        {
            SetBinding(typeof(TInterface), new Binding { ConcreteType = typeof(TImplementation), IsSingleton = true });
            GetOrCreateOptionalMap(ref _crossBoundaryTypes)[typeof(TInterface)] = true;
        }

        /// <summary>Binds a self-referencing type as cross-boundary.</summary>
        public void BindCrossBoundary<T>() where T : class
        {
            SetBinding(typeof(T), new Binding { ConcreteType = typeof(T), IsSingleton = true });
            GetOrCreateOptionalMap(ref _crossBoundaryTypes)[typeof(T)] = true;
        }

        /// <summary>
        /// Resolves a dependency by walking UP the parent-container chain, but only for types
        /// that were explicitly marked as cross-boundary via <see cref="BindCrossBoundary{TInterface,TImplementation}"/>.
        /// Searches the current container first, then parent, then grandparent, etc.
        /// Returns the resolved instance from the owning container, or throws if not found at any level.
        /// This is the explicit opt-in equivalent of StrangeIoC's crossContextInjectionBinder.
        /// </summary>
        public object ResolveCrossBoundary(Type type)
        {
            // Check current container first — if the type is registered here and marked cross-boundary, resolve it
            if (Volatile.Read(ref _crossBoundaryTypes)?.ContainsKey(type) == true)
            {
                if (_bindings.TryGetValue(type, out var binding))
                    return ResolveBinding(type, binding);
            }

            // Walk the parent chain, looking for cross-boundary-marked types
            var current = _parent;
            while (current != null)
            {
                if (Volatile.Read(ref current._crossBoundaryTypes)?.ContainsKey(type) == true)
                {
                    if (current._bindings.TryGetValue(type, out var binding))
                        return current.ResolveBinding(type, binding);
                }
                current = current._parent;
            }

            throw new InvalidOperationException($"Cross-boundary dependency of type {type.FullName} is not registered in any ancestor context. Use BindCrossBoundary<TInterface, TImplementation>() in the owning context to expose it.");
        }

        public void BindInstance<T>(T instance) where T : class
        {
            BindInstance(instance, disposeWithContainer: true);
        }

        public void BindInstance<T>(T instance, bool disposeWithContainer) where T : class
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                SetBindingCore(typeof(T), new Binding { ConcreteType = typeof(T), Instance = instance, IsSingleton = true, BoundInstance = true });
                if (disposeWithContainer)
                {
                    lock (_singletonLock)
                    {
                        TrackResolvedSingleton(instance);
                    }
                }
            }
        }

        /// <summary>Binds a named instance value.</summary>
        public void BindInstance<T>(string name, T instance) where T : class
        {
            if (string.IsNullOrEmpty(name)) { BindInstance(instance); return; }
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                SetNamedBindingCore((typeof(T), name), new Binding { ConcreteType = typeof(T), Instance = instance, IsSingleton = true, BoundInstance = true });
                lock (_singletonLock)
                {
                    TrackResolvedSingleton(instance);
                }
            }
        }

        public void BindFactory<T>(Func<T> factory) where T : class
        {
            SetBinding(typeof(T), new Binding { ConcreteType = typeof(T), Factory = factory, IsSingleton = false });
        }

        /// <summary>Binds a named factory (a fresh instance per resolve).</summary>
        public void BindFactory<T>(string name, Func<T> factory) where T : class
        {
            if (string.IsNullOrEmpty(name)) { BindFactory(factory); return; }
            SetNamedBinding((typeof(T), name), new Binding { ConcreteType = typeof(T), Factory = factory, IsSingleton = false });
        }

        /// <summary>Binds a factory with an explicit <see cref="Lifetime"/>; see <see cref="ITypeBinder.BindFactory{T}(Func{T}, Lifetime)"/>.</summary>
        public void BindFactory<T>(Func<T> factory, Lifetime lifetime) where T : class
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            BindingTarget(lifetime).SetBinding(typeof(T), new Binding { ConcreteType = typeof(T), Factory = factory, Lifetime = lifetime });
        }

        /// <summary>Binds a named factory with an explicit <see cref="Lifetime"/>.</summary>
        public void BindFactory<T>(string name, Func<T> factory, Lifetime lifetime) where T : class
        {
            if (string.IsNullOrEmpty(name)) { BindFactory(factory, lifetime); return; }
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            BindingTarget(lifetime).SetNamedBinding((typeof(T), name), new Binding { ConcreteType = typeof(T), Factory = factory, Lifetime = lifetime });
        }

        // ─── Public API: typed factories ───
        /// <summary>
        /// Binds <see cref="IFactory{TValue}"/>: every <c>Create()</c> constructs a new
        /// <typeparamref name="TValue"/> through this container (constructor, members, [PostConstruct]).
        /// The instances are not owned by the container; dispose them yourself when they are disposable.
        /// </summary>
        public void BindTypedFactory<TValue>() where TValue : class
            => BindInstance<IFactory<TValue>>(new ContainerFactory<TValue>(this), disposeWithContainer: false);

        /// <summary>
        /// Binds <see cref="IFactory{TParam, TValue}"/>: the argument of <c>Create(param)</c> is passed to
        /// the constructor parameter of type <typeparamref name="TParam"/>, else the first one it is assignable to;
        /// everything else is resolved. A type with no such parameter fails <c>Create</c>.
        /// </summary>
        public void BindTypedFactory<TParam, TValue>() where TValue : class
            => BindInstance<IFactory<TParam, TValue>>(new ContainerFactory<TParam, TValue>(this), disposeWithContainer: false);

        /// <summary>Binds <see cref="IFactory{TParam1, TParam2, TValue}"/>; arguments are matched to constructor parameters by type.</summary>
        public void BindTypedFactory<TParam1, TParam2, TValue>() where TValue : class
            => BindInstance<IFactory<TParam1, TParam2, TValue>>(new ContainerFactory<TParam1, TParam2, TValue>(this), disposeWithContainer: false);

        /// <summary>Binds <see cref="IFactory{TValue}"/> to a delegate; the container does not construct or inject the result.</summary>
        public void BindTypedFactory<TValue>(Func<TValue> create)
            => BindInstance<IFactory<TValue>>(new DelegateFactory<TValue>(create), disposeWithContainer: false);

        /// <summary>Binds <see cref="IFactory{TParam, TValue}"/> to a delegate.</summary>
        public void BindTypedFactory<TParam, TValue>(Func<TParam, TValue> create)
            => BindInstance<IFactory<TParam, TValue>>(new DelegateFactory<TParam, TValue>(create), disposeWithContainer: false);

        /// <summary>Binds <see cref="IFactory{TParam1, TParam2, TValue}"/> to a delegate.</summary>
        public void BindTypedFactory<TParam1, TParam2, TValue>(Func<TParam1, TParam2, TValue> create)
            => BindInstance<IFactory<TParam1, TParam2, TValue>>(new DelegateFactory<TParam1, TParam2, TValue>(create), disposeWithContainer: false);

        // ─── Public API: Construct ───
        /// <summary>
        /// Constructs and injects a <typeparamref name="T"/> that need not be bound: constructor
        /// parameters and [Inject] members are resolved from this container, [PostConstruct] runs.
        /// The container does not own the instance.
        /// </summary>
        public T Construct<T>() where T : class => (T)Construct(typeof(T), null);

        /// <summary>Non-generic form of <see cref="Construct{T}"/>.</summary>
        public object Construct(Type type) => Construct(type, null);

        internal object Construct(Type type, IReadOnlyList<ParameterOverride> overrides)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            ThrowIfDisposed();
            var instance = _injector.CreateInstance(type, overrides);
            InjectOrEnd(instance);
            return instance;
        }

        /// <summary>
        /// The type a binding of <paramref name="type"/> constructs, looked up through the parents; false for an instance
        /// or a factory binding. A mediator binding is constructed once per view from it (#190).
        /// </summary>
        internal bool TryGetConstructibleBinding(Type type, out Type concreteType, out ParameterOverride[] overrides)
        {
            for (var container = this; container != null; container = container._parent)
            {
                if (!container._bindings.TryGetValue(type, out var binding)) continue;
                var concrete = binding.ConcreteType;
                bool constructible = binding.Factory == null && !binding.BoundInstance && concrete != null && concrete.IsClass && !concrete.IsAbstract;
                concreteType = constructible ? concrete : null;
                overrides = constructible ? binding.ParameterOverrides : null;
                return constructible;
            }
            concreteType = null;
            overrides = null;
            return false;
        }

        // ─── Public API: Resolve ───
        public T Resolve<T>() where T : class
        {
            ThrowIfDisposed();
            int typeId = TypeIdCache<T>.Id;
            var cache = Volatile.Read(ref _fastCache);
            if (cache != null && cache.Version == Volatile.Read(ref _bindingVersion)
                && typeId < cache.Slots.Length)
            {
                var fastInstance = Volatile.Read(ref cache.Slots[typeId]);
                if (fastInstance != null) return (T)fastInstance;
            }
            var resolved = (T)ResolveCore(typeof(T), throwIfMissing: true, out var binding);
            if (binding != null && binding.IsSingleton && ReferenceEquals(binding.Instance, resolved))
                CacheFastSlot(typeId, typeof(T), resolved);
            return resolved;
        }

        /// <summary>Null when the type is not registered anywhere in the chain; otherwise the same as <see cref="Resolve{T}"/>.</summary>
        public T TryResolve<T>() where T : class
        {
            int typeId = TypeIdCache<T>.Id;
            var cache = Volatile.Read(ref _fastCache);
            if (cache != null && cache.Version == Volatile.Read(ref _bindingVersion)
                && typeId < cache.Slots.Length)
            {
                var fastInstance = Volatile.Read(ref cache.Slots[typeId]);
                if (fastInstance != null) return (T)fastInstance;
            }
            var resolved = ResolveCore(typeof(T), throwIfMissing: false, out var binding);
            if (resolved == null) return null;
            ThrowIfDisposed();
            if (binding != null && binding.IsSingleton && ReferenceEquals(binding.Instance, resolved))
                CacheFastSlot(typeId, typeof(T), resolved);
            return (T)resolved;
        }
        /// <summary>Safely resolves a named binding; returns null when the name is not registered.</summary>
        public T TryResolve<T>(string name) where T : class => TryResolve(typeof(T), name) as T;

        /// <summary>
        /// Codegen support for the AOT binder (<see cref="NexusCodeGenerator"/>): resolves a required
        /// constructor parameter (neither <c>[OptionalInject]</c> nor a C# default) with the reflection
        /// path's semantics (<see cref="Injector.CreateInstance"/>) — TryResolve, strict throw on missing,
        /// warn-and-pass-null otherwise. Emitted into <c>RegisterConstructorFactory</c> lambdas
        /// so IL2CPP builds keep identical behavior without <c>ConstructorInfo.Invoke</c>. An optional or
        /// null-default parameter is emitted as <c>TryResolve</c>; a type with any other default keeps the
        /// reflection path, which passes the declared default (#191).
        /// </summary>
        /// <param name="parameterIndex">Zero-based constructor parameter index (for diagnostics).</param>
        /// <param name="ownerTypeName">Full name of the type being constructed (for diagnostics).</param>
        /// <param name="parameterTypeName">Full name of the parameter type (for diagnostics).</param>
        /// <param name="name">Optional <c>[Inject(Name=...)]</c> binding name.</param>
        public T ResolveConstructorParameter<T>(int parameterIndex, string ownerTypeName, string parameterTypeName, string name = null) where T : class
        {
            T value = string.IsNullOrEmpty(name) ? TryResolveParameter<T>() : TryResolve<T>(name);
            if (value == null && StrictInjection)
            {
                throw new InvalidOperationException(
                    $"Strict injection failed: constructor parameter {parameterIndex} of type '{parameterTypeName}' on '{ownerTypeName}' is not registered.");
            }
            if (value == null && !StrictInjection)
            {
                Services.NexusLog.WarnAlways(
                    $"[Nexus] Constructor parameter {parameterIndex} ('{parameterTypeName}') on '{ownerTypeName}' is not registered; passing null. " +
                    "Enable StrictInjection or mark the dependency [OptionalInject] to make this explicit.");
            }
            return value;
        }

        /// <summary>
        /// <see cref="TryResolve{T}()"/> for a constructor parameter (#111). A local default transient without a factory
        /// comes from <c>_parameterCache</c>: the binding <see cref="ResolveCore"/> would find, with its counter, lazy
        /// notification and disposal check, without the dictionary lookup. Singletons keep the fast cache; everything
        /// else takes <see cref="ResolveCore"/>, as <see cref="TryResolve{T}()"/> does.
        /// </summary>
        private T TryResolveParameter<T>() where T : class
        {
            int typeId = TypeIdCache<T>.Id;
            var cache = Volatile.Read(ref _fastCache);
            if (cache != null && cache.Version == Volatile.Read(ref _bindingVersion)
                && typeId < cache.Slots.Length)
            {
                var fastInstance = Volatile.Read(ref cache.Slots[typeId]);
                if (fastInstance != null) return (T)fastInstance;
            }
            object resolved;
            var parameters = Volatile.Read(ref _parameterCache);
            Binding binding;
            if (parameters != null && parameters.Version == Volatile.Read(ref _bindingVersion)
                && typeId < parameters.Slots.Length
                && (binding = Volatile.Read(ref parameters.Slots[typeId])) != null)
            {
                NexusProfiler.ResolvesPerformed.Value += 1;
#if ENABLE_PROFILER
                s_ResolveMarker.Begin();
                try { resolved = ResolveAndNotifyLazy(typeof(T), binding); }
                finally { s_ResolveMarker.End(); }
#else
                resolved = ResolveAndNotifyLazy(typeof(T), binding);
#endif
                if (resolved == null) return null;
                ThrowIfDisposed();
                return (T)resolved;
            }
            resolved = ResolveCore(typeof(T), throwIfMissing: false, out binding);
            if (resolved == null) return null;
            ThrowIfDisposed();
            if (binding != null)
            {
                if (binding.IsSingleton)
                {
                    if (ReferenceEquals(binding.Instance, resolved)) CacheFastSlot(typeId, typeof(T), resolved);
                }
                else if (binding.Factory == null) CacheParameterSlot(typeId, typeof(T), binding);
            }
            return (T)resolved;
        }

        public object TryResolve(Type type)
        {
            if (type == null) return null;
            var resolved = ResolveCore(type, throwIfMissing: false, out _);
            if (resolved != null) ThrowIfDisposed();
            return resolved;
        }

        /// <summary>
        /// Resolves a named binding. An explicitly requested but unregistered name throws —
        /// it never silently falls back to the default binding (that would mask typos).
        /// An empty name delegates to the default path.
        /// </summary>
        public T Resolve<T>(string name) where T : class
            => string.IsNullOrEmpty(name) ? Resolve<T>() : (T)Resolve(typeof(T), name);

        /// <summary>Resolves a named binding (reflection-form). Throws when the name is explicitly requested but unregistered.</summary>
        public object Resolve(Type type, string name)
        {
            ThrowIfDisposed();
            if (string.IsNullOrEmpty(name)) return Resolve(type);
            var namedBindings = Volatile.Read(ref _namedBindings);
            if (namedBindings != null && namedBindings.TryGetValue((type, name), out var named))
                return ResolveAndNotifyLazy(type, named, name);
            if (_parent != null && _parent.IsRegistered(type, name))
                return _parent.Resolve(type, name);
            throw new InvalidOperationException($"Dependency of type {type.FullName} named '{name}' is not registered.");
        }

        /// <summary>
        /// Attempts to resolve a named binding; returns null when the name is not registered
        /// (never falls back to the default binding). Empty name delegates to the default path.
        /// </summary>
        public object TryResolve(Type type, string name)
        {
            if (type == null) return null;
            if (string.IsNullOrEmpty(name)) return TryResolve(type);
            return IsRegistered(type, name) ? Resolve(type, name) : null;
        }

        // Profiler marker + counter on the resolve hot path. Both exist only where ENABLE_PROFILER is defined: the editor, and a
        // player of Unity 6.6's Instrumented, Checked or Debug managed code variant; a Release variant player pays nothing (#194).
        // See NexusProfiler.
#if ENABLE_PROFILER
        private static readonly ProfilerMarker s_ResolveMarker = new ProfilerMarker("Nexus.DI.Resolve");
#endif

        public object Resolve(Type type)
        {
            ThrowIfDisposed();
            return ResolveCore(type, throwIfMissing: true, out _);
        }

        /// <summary>
        /// One lookup per container level for both Resolve and TryResolve. LOCAL bindings win over
        /// the external adapter (an explicit Bind is never shadowed by the adapter's fast path);
        /// the parent chain is last. <paramref name="binding"/> is the local binding that served
        /// the request, or null when an adapter or parent served it.
        /// </summary>
        private object ResolveCore(Type type, bool throwIfMissing, out Binding binding)
        {
            NexusProfiler.ResolvesPerformed.Value += 1;
#if ENABLE_PROFILER
            s_ResolveMarker.Begin();
#endif
            try
            {
                binding = null;
                if (type == typeof(NexusDI)) return this;
                if (_bindings.TryGetValue(type, out binding))
                    return ResolveAndNotifyLazy(type, binding);
                if (ExternalAdapter != null && ExternalAdapter.IsRegistered(type))
                    return ExternalAdapter.Resolve(type);
                if (_parent != null)
                    return throwIfMissing ? _parent.Resolve(type) : _parent.ResolveCore(type, false, out _);
                if (throwIfMissing)
                    throw new InvalidOperationException($"Dependency of type {type.FullName} is not registered.");
                return null;
            }
            finally
            {
#if ENABLE_PROFILER
                s_ResolveMarker.End();
#endif
            }
        }

        private object ResolveAndNotifyLazy(Type type, Binding binding, string name = null)
        {
            var instance = ResolveBinding(type, binding, name);
            NotifyMarkedLazyService(type, instance);
            return instance;
        }

        /// <summary>
        /// Shared resolve core for both default and named bindings: singleton construction
        /// with cross-thread waiting, factory mapping, and transient instantiation.
        /// </summary>
        // The game's delegate: its exception reaches the caller unchanged, and the error log names the binding it belongs to (#149).
        private static object InvokeFactory(Type type, string name, Func<object> factory)
        {
            try { return factory(); }
            catch (Exception ex)
            {
                NexusRuntime.Logger?.LogError($"[Nexus] The factory bound for '{type.FullName}'{(name == null ? string.Empty : $" (name '{name}')")} threw {ex.GetType().Name}: {ex.Message}");
                throw;
            }
        }

        private object ResolveBinding(Type type, Binding binding, string name = null)
        {
            ThrowIfDisposed();
            if (binding.Instance != null) return binding.Instance;

            // A transient leaf (cached metadata says it takes nothing from the container) cannot form a
            // cycle, so it skips the resolution-chain bookkeeping entirely.
            if (!binding.IsSingleton && binding.Factory == null && binding.ParameterOverrides == null
                && Volatile.Read(ref binding.CacheGeneration) == Volatile.Read(ref s_cacheGeneration)
                && binding.CachedMeta != null && binding.CachedMeta.IsLeaf)
                return _injector.CreateAndInject(binding);

            // Cycle detection must also guard factory-produced instances. Previously
            // the factory check ran BEFORE the resolution-stack push, so a factory that
            // resolved back to its own key (directly or transitively) recursed until
            // StackOverflowException — an uncatchable process crash. Moving the factory
            // call inside the guarded block turns that into a clear, catchable
            // InvalidOperationException naming the offending type.
            var resolution = PushResolution(type, name, out int depth);

            bool addedToConstructing = false;
            ManualResetEventSlim waitHandle = null;
            try
            {
                if (binding.Factory != null && !binding.IsSingleton) return InvokeFactory(type, name, binding.Factory);

                if (binding.IsSingleton)
                {
                    object singletonInstance = binding.Instance;
                    if (singletonInstance != null) return singletonInstance;

                    // Same-thread cycles are caught by the thread-local
                    // s_resolutionStack above, so a failed Add here can only mean
                    // ANOTHER thread is mid-construction of this singleton. Wait for
                    // the builder instead of throwing a spurious "circular dependency"
                    // on a perfectly valid concurrent first-resolve.
                    while (true)
                    {
                        lock (_singletonLock)
                        {
                            if (IsDisposed)
                                throw new ObjectDisposedException(nameof(NexusDI), $"Cannot resolve singleton '{type.FullName}': the container has been disposed.");

                            if (binding.Instance != null) return binding.Instance;
                            int thread = Environment.CurrentManagedThreadId;
                            int constructing = Interlocked.CompareExchange(ref binding.Constructing, thread, 0);
                            if (constructing == 0)
                            {
                                addedToConstructing = true;
                                break;
                            }

                            // This thread is already building it under another key of the same binding (BindMultiple): the
                            // chain check above sees two types, so the cycle is caught here instead of waiting on itself (#209).
                            if (constructing == thread)
                                throw new InvalidOperationException($"Circular dependency detected while resolving {type.FullName}{(string.IsNullOrEmpty(name) ? "" : $" (name '{name}')")}: the binding it shares with another key is already being built on this resolution chain.");

                            // Another thread is constructing this singleton.
                            // Get or create a wait handle for this binding.
                            if (!(_constructionWaitHandles ??= new Dictionary<Binding, ManualResetEventSlim>()).TryGetValue(binding, out waitHandle))
                            {
                                waitHandle = new ManualResetEventSlim(false);
                                _constructionWaitHandles[binding] = waitHandle;
                            }
                        }

                        // Wait for the constructing thread to signal completion.
                        // Use a timeout to detect deadlocks.
                        if (!waitHandle.Wait(TimeSpan.FromSeconds(10)))
                            throw new InvalidOperationException($"Timed out waiting for concurrent construction of singleton {type.FullName}.");
                        // Loop again to check if instance is now published.
                    }

                    try
                    {
                        if (binding.Factory != null)
                        {
                            // a factory's instance is built by the game's delegate: the container injects nothing into it (#149)
                            singletonInstance = InvokeFactory(type, name, binding.Factory)
                                ?? throw new InvalidOperationException($"[Nexus] The factory bound for '{type.FullName}' returned null.");
                        }
                        else
                        {
                            singletonInstance = _injector.CreateInstance(binding.ConcreteType, binding.ParameterOverrides);
                            InjectOrEnd(singletonInstance);
                        }
                        bool orphaned;
                        lock (_singletonLock)
                        {
                            orphaned = IsDisposed;
                            if (!orphaned)
                            {
                                binding.Instance = singletonInstance;
                                TrackResolvedSingleton(singletonInstance);
                            }
                        }
                        if (orphaned)
                        {
                            // Disposed while it was being built: nothing tracks it (nor does the Context), so release it here, outside the lock.
                            var asyncOnly = EndSingleton(singletonInstance, awaitable: false);
                            if (asyncOnly != null) _ = DisposeAllAsyncInBackground(new[] { asyncOnly });
                            throw new ObjectDisposedException(nameof(NexusDI), $"Cannot publish singleton '{type.FullName}': the container has been disposed.");
                        }
                    }
                    finally
                    {
                        lock (_singletonLock)
                        {
                            Volatile.Write(ref binding.Constructing, 0);
                            // Signal all waiting threads that construction is complete.
                            if (_constructionWaitHandles != null && _constructionWaitHandles.TryGetValue(binding, out var wh))
                            {
                                wh.Set();
                                _constructionWaitHandles.Remove(binding);
                            }
                        }
                        addedToConstructing = false;
                    }
                    return singletonInstance;
                }

                return _injector.CreateAndInject(binding);
            }
            finally
            {
                PopResolution(resolution, depth);
                if (addedToConstructing)
                {
                    lock (_singletonLock)
                    {
                        Volatile.Write(ref binding.Constructing, 0);
                        if (_constructionWaitHandles != null && _constructionWaitHandles.TryGetValue(binding, out var wh))
                        {
                            wh.Set();
                            _constructionWaitHandles.Remove(binding);
                        }
                    }
                }
            }
        }

        // ─── Public API: Inject (delegates to Injector) ───
        public void Inject(object instance)
        {
            _injector.Inject(instance);
        }

        /// <summary>
        /// Runs every <c>[Deconstruct]</c>-tagged cleanup method on the instance (ascending
        /// Order). Invoked automatically for container-owned singletons, services included, during Dispose.
        /// </summary>
        public void RunDeconstructs(object instance)
        {
            if (instance == null) return;
            var meta = MetadataCache.GetOrCreateInjectMetadata(instance.GetType());
            _injector.RunDeconstructs(instance, meta);
        }

        // ─── Public API: ReInject (pending tracking) ───
        public bool ReInject(object instance)
        {
            if (instance == null) return true;

            PendingInjection pending;
            InjectableField[] fields;
            InjectableProperty[] properties;
            (InjectableMethod Method, int[] ParamIndices)[] methods;
            lock (_pendingInjectionsLock)
            {
                if (_pendingInjections == null || !_pendingInjections.TryGetValue(instance, out pending))
                    return true;
                if (pending.InFlight) return false; // another thread is re-injecting it; that pass decides
                pending.InFlight = true;
                fields = pending.Fields.ToArray();
                properties = pending.Properties.ToArray();
                methods = pending.Methods.ToArray();
            }

            // Resolution (user constructors) and [Inject] methods run outside the lock: user code that waited
            // on another thread's ReInject or Inject deadlocked on it. Applied entries are removed afterwards.
            var appliedFields = new List<InjectableField>();
            var appliedProperties = new List<InjectableProperty>();
            var appliedMethods = new List<(InjectableMethod Method, int[] ParamIndices)>();
            bool done;
            try
            {
                foreach (var f in fields)
                {
                    var resolvedValue = string.IsNullOrEmpty(f.Name) ? TryResolve(f.Type) : TryResolve(f.Type, f.Name);
                    if (resolvedValue != null) { MetadataCache.ApplyFieldSetter(f, instance, resolvedValue); appliedFields.Add(f); }
                }

                foreach (var p in properties)
                {
                    var resolvedValue = string.IsNullOrEmpty(p.Name) ? TryResolve(p.Type) : TryResolve(p.Type, p.Name);
                    if (resolvedValue != null) { MetadataCache.ApplyPropertySetter(p, instance, resolvedValue); appliedProperties.Add(p); }
                }

                foreach (var entry in methods)
                {
                    var method = entry.Method;
                    var args = new object[method.ParameterTypes.Length];
                    bool methodSucceeded = true;
                    for (int j = 0; j < method.ParameterTypes.Length; j++)
                    {
                        // The first pass deferred the whole call (it never ran), so every parameter is
                        // resolved here as it was there, named bindings included (D1); resolving only the
                        // missing ones (paramIndices) passed null for the rest.
                        string paramName = method.ParameterNames != null ? method.ParameterNames[j] : null;
                        args[j] = string.IsNullOrEmpty(paramName)
                            ? TryResolve(method.ParameterTypes[j])
                            : TryResolve(method.ParameterTypes[j], paramName);
                        if (args[j] == null && !method.OptionalParameterMask[j])
                            methodSucceeded = false;
                    }
                    if (methodSucceeded) { method.Method.Invoke(instance, args); appliedMethods.Add(entry); }
                }
            }
            finally
            {
                lock (_pendingInjectionsLock)
                {
                    pending.InFlight = false;
                    foreach (var f in appliedFields) pending.Fields.Remove(f);
                    foreach (var p in appliedProperties) pending.Properties.Remove(p);
                    // a method entry whose missing-parameter list grew meanwhile (new array) stays pending
                    foreach (var applied in appliedMethods)
                        pending.Methods.RemoveAll(m => m.Method == applied.Method && ReferenceEquals(m.ParamIndices, applied.ParamIndices));
                    done = pending.Fields.Count == 0 && pending.Properties.Count == 0 && pending.Methods.Count == 0;
                    if (done && _pendingInjections != null && _pendingInjections.TryGetValue(instance, out var current) && ReferenceEquals(current, pending))
                        _pendingInjections.Remove(instance);
                }
            }
            return done;
        }

        public int ReInjectAll()
        {
            var snapshot = new List<KeyValuePair<object, PendingInjection>>();
            lock (_pendingInjectionsLock)
            {
                if (_pendingInjections != null) foreach (var kvp in _pendingInjections) snapshot.Add(kvp);
            }

            int resolved = 0;
            foreach (var kvp in snapshot)
            {
                if (ReInject(kvp.Key)) resolved++;
            }
            return resolved;
        }

        private void RecordPendingField(object instance, InjectableField field)
        {
            lock (_pendingInjectionsLock)
            {
                var pending = (_pendingInjections ??= new ConditionalWeakTable<object, PendingInjection>()).GetOrCreateValue(instance);
                pending.Fields.Add(field);
            }
        }

        private void RecordPendingProperty(object instance, InjectableProperty property)
        {
            lock (_pendingInjectionsLock)
            {
                var pending = (_pendingInjections ??= new ConditionalWeakTable<object, PendingInjection>()).GetOrCreateValue(instance);
                pending.Properties.Add(property);
            }
        }

        private void RecordPendingMethodParam(object instance, InjectableMethod method, int paramIndex)
        {
            lock (_pendingInjectionsLock)
            {
                var pending = (_pendingInjections ??= new ConditionalWeakTable<object, PendingInjection>()).GetOrCreateValue(instance);
                for (int i = 0; i < pending.Methods.Count; i++)
                {
                    if (pending.Methods[i].Method == method)
                    {
                        var existing = pending.Methods[i];
                        var indices = existing.ParamIndices;
                        if (Array.IndexOf(indices, paramIndex) < 0)
                        {
                            var newIndices = new int[indices.Length + 1];
                            Array.Copy(indices, newIndices, indices.Length);
                            newIndices[newIndices.Length - 1] = paramIndex;
                            pending.Methods[i] = (method, newIndices);
                        }
                        return;
                    }
                }
                pending.Methods.Add((method, new[] { paramIndex }));
            }
        }

        // ─── Public API: Query ───
        /// <summary>
        /// Commands are owned and reset by their pool. Keep local transient consumer
        /// factories/overrides, but never pool a DI-owned singleton or inherit the
        /// parent's automatic command binding (construction must use this scope).
        /// </summary>
        internal void EnsureCommandBinding(Type commandType)
        {
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                if (_bindings.TryGetValue(commandType, out var binding) && !binding.IsSingleton)
                    return;
                SetBindingCore(commandType, new Binding { ConcreteType = commandType, IsSingleton = false });
            }
        }

        public bool IsRegistered(Type type)
        {
            if (type == typeof(NexusDI)) return true;
            // Local bindings first (an explicit Bind must never be shadowed by the adapter);
            // adapter is a fallback for types this container does not bind.
            if (_bindings.ContainsKey(type)) return true;
            if (ExternalAdapter != null && ExternalAdapter.IsRegistered(type)) return true;
            return _parent != null && _parent.IsRegistered(type);
        }

        /// <summary>Whether this container itself binds the type, without its parents or the external adapter.</summary>
        internal bool IsRegisteredHere(Type type) => _bindings.ContainsKey(type);

        /// <summary>
        /// Returns true only when a NAMED binding exists for the type+name (strict — no
        /// fallback to the default registration). This lets strict injection catch a
        /// misspelled <c>[Inject(Name = "...")]</c> instead of silently injecting the default.
        /// </summary>
        public bool IsRegistered(Type type, string name)
        {
            if (type == null) return false;
            if (string.IsNullOrEmpty(name)) return IsRegistered(type);
            if (Volatile.Read(ref _namedBindings)?.ContainsKey((type, name)) == true) return true;
            // Adapter does not participate in NAMED lookup (it has no names); a local named
            // binding must win before the parent chain is consulted.
            return _parent != null && _parent.IsRegistered(type, name);
        }

        internal sealed class ValidationBinding
        {
            internal NexusDI Owner;
            internal object Identity;
            internal Type Key, Concrete;
            internal string Name;
            internal Lifetime Lifetime;
            internal bool IsOpaque;
            internal ParameterOverride[] Overrides;
        }

        private ValidationBinding DescribeBinding(Type key, string name, Binding binding)
            => new ValidationBinding
            {
                Owner = this, Identity = binding, Key = key, Name = name,
                Concrete = binding.ConcreteType, Lifetime = binding.Lifetime,
                IsOpaque = binding.Factory != null || binding.Instance != null,
                Overrides = binding.ParameterOverrides
            };

        internal List<ValidationBinding> GetValidationBindings()
        {
            var result = new List<ValidationBinding>();
            lock (_disposeLock)
            {
                ThrowIfDisposed();
                foreach (var pair in _bindings)
                    result.Add(DescribeBinding(pair.Key, null, pair.Value));
                var namedBindings = Volatile.Read(ref _namedBindings);
                if (namedBindings != null)
                    foreach (var pair in namedBindings)
                        result.Add(DescribeBinding(pair.Key.Type, pair.Key.Name, pair.Value));
                result.Sort((a, b) =>
                {
                    int key = string.CompareOrdinal(a.Key.FullName, b.Key.FullName);
                    return key != 0 ? key : string.CompareOrdinal(a.Name, b.Name);
                });
            }
            if (_parent != null) result.AddRange(_parent.GetValidationBindings());
            return result;
        }

        internal ValidationBinding FindValidationBinding(Type key, string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                if (_bindings.TryGetValue(key, out var binding)) return DescribeBinding(key, null, binding);
                if (ExternalAdapter != null && ExternalAdapter.IsRegistered(key)) return null;
            }
            else
            {
                var namedBindings = Volatile.Read(ref _namedBindings);
                if (namedBindings != null && namedBindings.TryGetValue((key, name), out var named))
                    return DescribeBinding(key, name, named);
            }
            return _parent?.FindValidationBinding(key, name);
        }

        /// <summary>
        /// Inspects registered dependency graphs without constructing objects or invoking
        /// user factories. Reports missing dependencies, invalid metadata, eager cycles and
        /// captive transients. Factories and supplied instances are opaque graph boundaries.
        /// Call after registration on the startup thread, before gameplay; this is not a hot path.
        /// </summary>
        public List<DiValidationIssue> ValidateBindings(int maxConstructorParameters = 6)
            => DiBindingValidator.Validate(this, maxConstructorParameters);

        /// <summary>Safe editor snapshot of interface→concrete type mappings (no private-type leak).</summary>
        internal List<(Type InterfaceType, Type ConcreteType)> GetEditorTypeMappings()
        {
            var result = new List<(Type, Type)>();
            foreach (var kvp in _bindings)
                result.Add((kvp.Key, kvp.Value.ConcreteType ?? kvp.Key));
            return result;
        }

        /// <summary>
        /// Forwarding method for external callers (ContextBuilder, BuildValidation).
        /// Delegates to the internal MetadataCache.
        /// </summary>
        internal static InjectableMetadata GetOrCreateInjectMetadata(Type type) => MetadataCache.GetOrCreateInjectMetadata(type);

        internal void PrepareInjectionMetadata(Type type)
        {
            ThrowIfDisposed();
            MetadataCache.GetOrCreateInjectMetadata(type);
            MetadataCache.GetOrCreateClearMetadata(type);
        }

        // A service's one InitializeAsync, claimed by reference: queued by a lazy resolve, claimed by whoever runs it (#190).
        private const byte LazyQueued = 1, InitClaimed = 2;
        private ConcurrentDictionary<INexusService, byte> _serviceInitClaims;

        internal void MarkLazyService(Type type)
        {
            if (type != null) GetOrCreateOptionalMap(ref _lazyServiceTypes)[type] = true;
        }

        private void NotifyMarkedLazyService(Type requestedType, object instance)
        {
            var lazyServiceTypes = Volatile.Read(ref _lazyServiceTypes);
            if (lazyServiceTypes != null && instance is INexusService service
                && (lazyServiceTypes.ContainsKey(requestedType) || lazyServiceTypes.ContainsKey(instance.GetType())))
                QueueLazyService(service);
        }

        internal void NotifyLazyServiceResolved(Type type, object instance, string name = null)
        {
            if (instance is not INexusService service) return;
            // The container that binds the type and name owns initialization, so a child that resolves its
            // parent's service never initializes it a second time (#190).
            var owner = this;
            for (var container = this; container != null; container = container._parent)
            {
                bool registeredHere = string.IsNullOrEmpty(name)
                    ? container._bindings.ContainsKey(type)
                    : Volatile.Read(ref container._namedBindings)?.ContainsKey((type, name)) == true;
                if (registeredHere) { owner = container; break; }
            }
            owner.QueueLazyService(service);
        }

        private void QueueLazyService(INexusService service)
        {
            if (!GetOrCreateOptionalMap(ref _serviceInitClaims, ReferenceComparer<INexusService>.Instance).TryAdd(service, LazyQueued))
                return;
            var queue = Volatile.Read(ref _lazyServicesPendingInit)
                ?? Interlocked.CompareExchange(ref _lazyServicesPendingInit, new ConcurrentQueue<INexusService>(), null)
                ?? _lazyServicesPendingInit;
            queue.Enqueue(service);
            LazyServiceResolvedCallback?.Invoke(service);
        }

        /// <summary>
        /// Claims a service's one <c>InitializeAsync</c>: true for the first caller, and for the start-up over a service
        /// a lazy resolve only queued (it keeps its place in the start-up order; the drain then skips it) (#190).
        /// </summary>
        internal bool TryClaimServiceInitialization(INexusService service)
        {
            var claims = GetOrCreateOptionalMap(ref _serviceInitClaims, ReferenceComparer<INexusService>.Instance);
            return claims.TryAdd(service, InitClaimed) || claims.TryUpdate(service, InitClaimed, LazyQueued);
        }

        /// <summary>
        /// Resolves this container's own singleton bindings of an <see cref="IStartable"/> or <see cref="IAsyncStartable"/>
        /// type that nothing has resolved yet, so they start like a resolved one; lazy services and mediators stay
        /// unresolved (#190).
        /// </summary>
        /// <summary>
        /// Builds this container's startable singletons, which the context then starts from <see cref="GetActiveSingletons"/>.
        /// A child also returns the root's startable singletons that no context started yet: a scene's
        /// <see cref="Lifetime.Singleton"/> binding goes to the root, and when the root started before the scene bound it,
        /// nothing else starts it (#208). Null when there is none.
        /// </summary>
        internal List<object> ResolveStartableSingletons()
        {
            foreach (var entry in _bindings)
            {
                if (!IsEagerStartable(entry.Key, entry.Value)) continue;
                Volatile.Write(ref entry.Value.Started, 1);
                if (entry.Value.Instance == null) Resolve(entry.Key);
            }
            // named singletons start too (#479)
            var named = Volatile.Read(ref _namedBindings);
            if (named != null)
                foreach (var entry in named)
                {
                    if (!IsEagerStartable(entry.Key.Type, entry.Value)) continue;
                    Volatile.Write(ref entry.Value.Started, 1);
                    if (entry.Value.Instance == null) Resolve(entry.Key.Type, entry.Key.Name);
                }
            Volatile.Write(ref _startablesResolved, 1);

            var root = GetRootContainer();
            if (root == this || Volatile.Read(ref root._startablesResolved) == 0) return null;
            List<object> routed = null;
            foreach (var entry in root._bindings)
            {
                // one binding under several keys (AsImplementedInterfaces) is taken once
                if (!root.IsEagerStartable(entry.Key, entry.Value) || Interlocked.CompareExchange(ref entry.Value.Started, 1, 0) != 0) continue;
                (routed ??= new List<object>()).Add(entry.Value.Instance ?? root.Resolve(entry.Key));
            }
            var rootNamed = Volatile.Read(ref root._namedBindings);
            if (rootNamed != null)
                foreach (var entry in rootNamed)
                {
                    if (!root.IsEagerStartable(entry.Key.Type, entry.Value) || Interlocked.CompareExchange(ref entry.Value.Started, 1, 0) != 0) continue;
                    (routed ??= new List<object>()).Add(entry.Value.Instance ?? root.Resolve(entry.Key.Type, entry.Key.Name));
                }
            return routed;
        }

        private bool IsEagerStartable(Type key, Binding binding)
        {
            var type = binding.ConcreteType;
            if (!binding.IsSingleton || type == null) return false;
            if (!typeof(IStartable).IsAssignableFrom(type) && !typeof(IAsyncStartable).IsAssignableFrom(type)) return false;
            if (typeof(IMediator).IsAssignableFrom(type)) return false;
            var lazy = Volatile.Read(ref _lazyServiceTypes);
            return lazy == null || !(lazy.ContainsKey(key) || lazy.ContainsKey(type));
        }

        public IEnumerable<object> GetActiveSingletons()
        {
            lock (_singletonLock)
                return _resolvedSingletonOrder == null ? new List<object>() : new List<object>(_resolvedSingletonOrder);
        }

        // ─── Public API: Clearing ───
        public static void ClearInjectedReferences(object instance)
        {
            Clearer.ClearInjectedReferences(instance);
        }

        /// <summary>
        /// Registers a zero-reflection constructor factory for <typeparamref name="T"/> — emitted
        /// by the Nexus AOT code generator as <c>di =&gt; new T(di.Resolve&lt;A&gt;(), di.Resolve&lt;B&gt;())</c>.
        /// When present, <see cref="Injector.CreateInstance"/> uses it instead of reflection, so
        /// readonly/immutable constructor state works and IL2CPP never hits
        /// <c>ConstructorInfo.Invoke</c>. Field/property/method injection still runs afterwards.
        /// Explicit constructor overrides (fluent <c>WithParameter</c>) take precedence over a
        /// registered factory: if the caller supplied explicit constructor arguments,
        /// <see cref="Injector.CreateInstance"/> falls back to the reflection-with-overrides
        /// path instead of invoking the generated lambda.
        /// This overload is not compared with the type's constructor: the source generator, which writes it, regenerates
        /// with every compile. The editor binder uses the overload that also takes the constructor's parameters (#290).
        /// </summary>
        public static void RegisterConstructorFactory<T>(Func<NexusDI, T> factory) where T : class
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            s_uncheckedConstructorFactories.TryRemove(typeof(T), out _);
            s_constructorFactories[typeof(T)] = di => factory(di);
            Interlocked.Increment(ref s_cacheGeneration);
        }

        /// <summary>
        /// Codegen support: registers a generated constructor factory together with the constructor parameters it was
        /// generated for (<paramref name="parameters"/>, the type's constructor signature at generation). Before its first
        /// run the factory is compared with the type's current injected constructor; a factory generated for other
        /// parameters (added, removed, named with <c>[Inject("name")]</c> or made optional) is dropped, with one warning, and
        /// the type is constructed by reflection until the binder is regenerated (#290).
        /// </summary>
        public static void RegisterConstructorFactory<T>(Func<NexusDI, T> factory, string parameters) where T : class
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            var type = typeof(T);
            var pending = new UncheckedConstructorFactory { Factory = di => factory(di), Parameters = parameters };
            // runs once: afterwards the entry is the factory itself, or gone and CreateInstance takes the reflection path
            pending.Checking = di =>
            {
                CheckConstructorFactory(type);
                // a registration that raced the check can leave this delegate in place with no pending entry: remove it, or
                // CreateInstance would call it again forever; the type is then built by reflection
                if (((ICollection<KeyValuePair<Type, Func<NexusDI, object>>>)s_constructorFactories)
                    .Remove(new KeyValuePair<Type, Func<NexusDI, object>>(type, pending.Checking)))
                {
                    Interlocked.Increment(ref s_cacheGeneration);
                    Services.NexusLog.WarnAlways($"[Nexus] The generated constructor factory of '{type.FullName}' was registered again " +
                        "while its first use checked it; this type is built by reflection until the next start.");
                }
                return di._injector.CreateInstance(type);
            };
            s_uncheckedConstructorFactories[type] = pending;
            s_constructorFactories[type] = pending.Checking;
            Interlocked.Increment(ref s_cacheGeneration);
        }

        /// <summary>Compares a generated constructor factory that has not been checked yet with the type's constructor (#290).</summary>
        private static void CheckConstructorFactory(Type type)
        {
            if (!s_uncheckedConstructorFactories.TryGetValue(type, out var pending)) return;
            string signature = MetadataCache.GetOrCreateInjectMetadata(type).ConstructorSignature;
            if (pending.Parameters == signature)
                s_constructorFactories.TryUpdate(type, pending.Factory, pending.Checking);
            else if (((ICollection<KeyValuePair<Type, Func<NexusDI, object>>>)s_constructorFactories)
                .Remove(new KeyValuePair<Type, Func<NexusDI, object>>(type, pending.Checking)))
            {
                Interlocked.Increment(ref s_cacheGeneration);
                Services.NexusLog.WarnAlways($"[Nexus] The generated binder was written for another constructor of '{type.FullName}' " +
                    $"(binder: ({pending.Parameters}); type: {(signature == null ? "no usable constructor" : "(" + signature + ")")}). " +
                    "Falling back to reflection for this type; regenerate the binder (Nexus > Generate AOT Binder).");
            }
            // removed after s_constructorFactories holds the answer, so a reader that finds no pending entry reads the final one
            ((ICollection<KeyValuePair<Type, UncheckedConstructorFactory>>)s_uncheckedConstructorFactories)
                .Remove(new KeyValuePair<Type, UncheckedConstructorFactory>(type, pending));
        }

        /// <summary>True when a generated (AOT) constructor factory is registered for <paramref name="type"/>.</summary>
        public static bool HasRegisteredConstructorFactory(Type type) => type != null && s_constructorFactories.ContainsKey(type);

        /// <summary>Types whose generated injector was found stale at runtime and replaced by reflection (regenerate the binder).</summary>
        public static Type[] GetStaleGeneratedInjectorTypes()
        {
            var stale = new List<Type>();
            foreach (var pair in s_checkedInjectors)
                if (!pair.Value) stale.Add(pair.Key);
            return stale.ToArray();
        }

        /// <summary>
        /// Codegen support: registers a generated injector together with the members it was generated for
        /// (<paramref name="members"/>, the type's member signature at generation). Before its first run the injector is
        /// compared with the type's current [Inject] members; a binder generated for other members is dropped, with one
        /// warning, and the type is injected by reflection until the binder is regenerated (#191).
        /// </summary>
        public static void RegisterInjector<T>(Action<T, NexusDI> injector, string members) where T : class
        {
            if (injector == null) throw new ArgumentNullException(nameof(injector));
            if (members == null) throw new ArgumentNullException(nameof(members));
            s_injectorMembers[typeof(T)] = members;
            s_customInjectors[typeof(T)] = (instance, di) => injector((T)instance, di);
            s_checkedInjectors.TryRemove(typeof(T), out _);
            Interlocked.Increment(ref s_cacheGeneration);
        }

        /// <summary>The generated injector for <paramref name="type"/> when it was generated for the type's current members, else null.</summary>
        private static Action<object, NexusDI> GetVerifiedInjector(Type type, InjectableMetadata meta)
        {
            if (!s_customInjectors.TryGetValue(type, out var injector)) return null;
            if (s_checkedInjectors.TryGetValue(type, out bool current)) return current ? injector : null;
            s_injectorMembers.TryGetValue(type, out var members);
            if (members == meta.MemberSignature)
            {
                s_checkedInjectors[type] = true;
                return injector;
            }
            s_checkedInjectors[type] = false;
            if (s_customInjectors.TryRemove(type, out _))
            {
                s_customClearers.TryRemove(type, out _);
                s_injectorMembers.TryRemove(type, out _);
                Interlocked.Increment(ref s_cacheGeneration);
                Services.NexusLog.WarnAlways($"[Nexus] The generated binder was written for other [Inject] members of '{type.FullName}' " +
                    $"(binder: {Describe(members)}; type: {Describe(meta.MemberSignature)}). Falling back to reflection for this type; " +
                    "regenerate the binder (Nexus > Generate AOT Binder).");
            }
            return null;
        }

        private static string Describe(string signature) => string.IsNullOrEmpty(signature) ? "none" : signature;

        /// <summary>
        /// Codegen support: a generated injector found nothing bound for a required [Inject] field or property. Gives the
        /// reflection path's answer: strict injection throws, otherwise the member is recorded for <see cref="ReInjectAll"/>
        /// and the error is logged.
        /// </summary>
        public void ReportMissingMember(object instance, Type declaringType, string memberName)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            var type = instance.GetType();
            var meta = MetadataCache.GetOrCreateInjectMetadata(type);
            foreach (var f in meta.Fields)
                if (f.Field.DeclaringType == declaringType && f.Field.Name == memberName) { _injector.MissingField(instance, type, f); return; }
            foreach (var p in meta.Properties)
                if (p.Property.DeclaringType == declaringType && p.Property.Name == memberName) { _injector.MissingProperty(instance, type, p); return; }
            throw new InvalidOperationException($"[Nexus] The generated binder reports '{declaringType?.FullName}.{memberName}', which is not an [Inject] member of '{type.FullName}'. Regenerate the binder (Nexus > Generate AOT Binder).");
        }

        /// <summary>
        /// Codegen support: a generated injector found nothing bound for a required parameter of an [Inject] method. Gives
        /// the reflection path's answer: strict injection throws, otherwise the call is recorded for
        /// <see cref="ReInjectAll"/>, the error is logged and false is returned (the injector does not invoke the method).
        /// </summary>
        public bool ReportMissingParameter(object instance, MethodInfo method, int parameterIndex)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            if (method == null) throw new ArgumentNullException(nameof(method));
            var type = instance.GetType();
            var meta = MetadataCache.GetOrCreateInjectMetadata(type);
            foreach (var m in meta.Methods)
            {
                if (m.Method.DeclaringType != method.DeclaringType || m.Method.Name != method.Name) continue;
                var parameters = method.GetParameters();
                if (parameters.Length != m.ParameterTypes.Length) continue;
                bool same = true;
                for (int i = 0; i < parameters.Length && same; i++) same = parameters[i].ParameterType == m.ParameterTypes[i];
                if (!same) continue;
                _injector.MissingParameter(instance, type, m, parameterIndex);
                return false;
            }
            throw new InvalidOperationException($"[Nexus] The generated binder reports '{method.DeclaringType?.FullName}.{method.Name}', which is not an [Inject] method of '{type.FullName}'. Regenerate the binder (Nexus > Generate AOT Binder).");
        }

        /// <summary>Codegen support: the <see cref="LazyInjection{T}"/> the reflection path assigns to an unset lazy [Inject] member.</summary>
        public LazyInjection<T> CreateLazyInjection<T>(string name = null) where T : class => new LazyInjection<T>(this, name);

        public static void RegisterClearer<T>(Action<T> clearer) where T : class
        {
            s_customClearers[typeof(T)] = instance => clearer((T)instance);
            Interlocked.Increment(ref s_cacheGeneration);
        }

        // ─── Disposal ───
        /// <summary>
        /// Caller holds <c>_singletonLock</c>. The list is creation-ordered and unique by reference
        /// (an instance bound under several keys is tracked once), so teardown needs no extra set.
        /// </summary>
        private void TrackResolvedSingleton(object instance)
        {
            var order = _resolvedSingletonOrder ??= new List<object>(4);
            for (int i = 0; i < order.Count; i++)
                if (ReferenceEquals(order[i], instance)) return;
            order.Add(instance);
        }

        private bool TryBeginDispose(out List<object> singletonsInCreationOrder)
        {
            lock (_disposeLock)
            {
                if (Interlocked.Exchange(ref _disposeState, 1) != 0)
                {
                    singletonsInCreationOrder = null;
                    return false;
                }
                lock (_singletonLock)
                {
                    // Snapshot the CREATION-ORDERED list so teardown runs in reverse creation
                    // order (a dependency created before its consumers is disposed after them).
                    // The HashSet stays for O(1) membership/count/editor snapshots.
                    // Hand the creation-ordered list over instead of copying it; a disposed container never tracks again.
                    singletonsInCreationOrder = _resolvedSingletonOrder;
                    _resolvedSingletonOrder = null;
                }
                _bindings.Clear();
                Volatile.Read(ref _namedBindings)?.Clear();
                Volatile.Write(ref _fastCache, null);
                Volatile.Write(ref _parameterCache, null);
            }
            return true;
        }

        /// <summary>
        /// Leaves the singletons tracked so far (a context's own modules) to <see cref="Dispose()"/>: the pass over the
        /// game's singletons stops before them.
        /// </summary>
        internal void KeepTrackedSingletonsForDispose()
        {
            lock (_singletonLock) _keptSingletonCount = _resolvedSingletonOrder?.Count ?? 0;
        }

        private List<object> TakeSingletonsToDispose()
        {
            lock (_singletonLock)
            {
                var order = _resolvedSingletonOrder;
                int kept = _keptSingletonCount;
                if (order == null || order.Count <= kept) return null;
                if (kept == 0) { _resolvedSingletonOrder = null; return order; } // hand over, no copy
                var taken = order.GetRange(kept, order.Count - kept);
                order.RemoveRange(kept, taken.Count);
                return taken;
            }
        }

        /// <summary>
        /// Injects an instance the container just built. Failure ends the unreturned object; successful
        /// transient construction still transfers cleanup to the caller.
        /// </summary>
        private void InjectOrEnd(object instance)
        {
            try { _injector.Inject(instance); }
            catch
            {
                EndFailedConstruction(instance);
                throw;
            }
        }

        private void EndFailedConstruction(object instance)
        {
            // A member left pending before the throw must never be injected into the ended object.
            lock (_pendingInjectionsLock) _pendingInjections?.Remove(instance);
            var asyncOnly = EndSingleton(instance, awaitable: false);
            if (asyncOnly != null) _ = DisposeAllAsyncInBackground(new[] { asyncOnly });
        }

        /// <summary>
        /// Ends one owned singleton: its [Deconstruct] hooks, then <c>OnDispose</c> for an <see cref="INexusService"/>
        /// (<c>NexusService.OnDispose</c> calls <c>Dispose</c> itself) or <c>Dispose</c> for anything else. Returns the
        /// instance when it is to be awaited instead: always for an <see cref="IAsyncDisposable"/> when
        /// <paramref name="awaitable"/>, otherwise only for one that is not also <see cref="IDisposable"/>.
        /// </summary>
        private IAsyncDisposable EndSingleton(object instance, bool awaitable)
        {
            try
            {
                RunDeconstructs(instance);
                if (instance is INexusService service) service.OnDispose();
                else if (instance is IAsyncDisposable asyncDisposable && (awaitable || instance is not IDisposable)) return asyncDisposable;
                else if (instance is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception ex)
            {
                NexusRuntime.Logger?.LogError($"[Nexus] Error disposing singleton {instance.GetType().FullName}: {ex}");
            }
            return null;
        }

        private void EndInReverseOrder(List<object> singletons)
        {
            if (singletons == null) return;
            for (int i = singletons.Count - 1; i >= 0; i--)
            {
                var asyncOnly = EndSingleton(singletons[i], awaitable: false);
                if (asyncOnly != null)
                    lock (_singletonLock) (_asyncDisposeBacklog ??= new List<IAsyncDisposable>()).Add(asyncOnly);
            }
        }

        private async ValueTask EndInReverseOrderAsync(List<object> singletons)
        {
            if (singletons == null) return;
            for (int i = singletons.Count - 1; i >= 0; i--)
            {
                var asyncDisposable = EndSingleton(singletons[i], awaitable: true);
                if (asyncDisposable == null) continue;
                try { await asyncDisposable.DisposeAsync(); }
                catch (Exception ex)
                {
                    NexusRuntime.Logger?.LogError($"[Nexus] Error disposing singleton {asyncDisposable.GetType().FullName}: {ex}");
                }
            }
        }

        /// <summary>
        /// Disposes the singletons the game's bindings created, services included, newest first, while the container
        /// still resolves: a consumer ends before the services it uses (#197).
        /// </summary>
        internal void DisposeSingletonsInReverseOrder()
        {
            if (IsDisposed || Interlocked.CompareExchange(ref _teardownInProgress, 1, 0) != 0) return;
            try { EndInReverseOrder(TakeSingletonsToDispose()); }
            finally { Volatile.Write(ref _teardownInProgress, 0); }
        }

        /// <summary>
        /// Injects an instance the game built and bound, then counts it as created now, after the dependencies its
        /// injection resolved, so the reverse-creation teardown ends it before them (#197).
        /// </summary>
        internal void InjectBoundInstance(object instance)
        {
            _injector.Inject(instance);
            lock (_singletonLock)
            {
                var order = _resolvedSingletonOrder;
                if (order == null) return;
                for (int i = order.Count - 1; i >= _keptSingletonCount; i--)
                {
                    if (!ReferenceEquals(order[i], instance)) continue;
                    order.RemoveAt(i);
                    order.Add(instance);
                    return;
                }
            }
        }

        /// <summary>Awaited form of <see cref="DisposeSingletonsInReverseOrder"/>.</summary>
        internal async ValueTask DisposeSingletonsInReverseOrderAsync()
        {
            if (IsDisposed || Interlocked.CompareExchange(ref _teardownInProgress, 1, 0) != 0) return;
            try { await EndInReverseOrderAsync(TakeSingletonsToDispose()); }
            finally { Volatile.Write(ref _teardownInProgress, 0); }
        }

        public void Dispose()
        {
            // Claim teardown before user callbacks, without closing their dependency resolution.
            if (IsDisposed || Interlocked.CompareExchange(ref _teardownInProgress, 1, 0) != 0) return;
            try
            {
                EndInReverseOrder(TakeSingletonsToDispose());
                if (!TryBeginDispose(out var remaining)) return;
                EndInReverseOrder(remaining);
                List<IAsyncDisposable> backlog;
                lock (_singletonLock) { backlog = _asyncDisposeBacklog; _asyncDisposeBacklog = null; }
                // Never block the calling thread on async teardown: the pure IAsyncDisposable singletons are disposed in ONE
                // ordered chain on the thread pool, not in one fire-and-forget task each.
                if (backlog != null)
                    _ = DisposeAllAsyncInBackground(backlog);
            }
            finally { Volatile.Write(ref _teardownInProgress, 0); }
        }

        /// <summary>
        /// Disposes IAsyncDisposable singletons sequentially on the thread pool with error capture.
        /// Used by the synchronous <see cref="Dispose()"/> path so teardown never blocks
        /// the calling (Unity main) thread — the deterministic async path is
        /// <see cref="DisposeAsync()"/>. ConfigureAwait(false) keeps every continuation on the
        /// thread pool rather than hopping back to the disposing thread's SynchronizationContext.
        /// </summary>
        private static async System.Threading.Tasks.Task DisposeAllAsyncInBackground(IReadOnlyList<IAsyncDisposable> asyncDisposables)
        {
            var logger = NexusRuntime.Logger; // read before the first await, on the disposing thread
            for (int i = 0; i < asyncDisposables.Count; i++)
            {
                try { await asyncDisposables[i].DisposeAsync().ConfigureAwait(false); }
                catch (OperationCanceledException ex)
                {
                    // nothing here cancels it: the singleton's own dispose stopped part-way (#212)
                    Services.NexusLog.WarnAlways(logger, $"[Nexus] {asyncDisposables[i].GetType().FullName}.DisposeAsync was cancelled before it finished: {ex.Message}");
                }
                catch (Exception ex)
                {
                    NexusRuntime.Logger?.LogError($"[Nexus] Error disposing async singleton {asyncDisposables[i].GetType().FullName}: {ex}");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (IsDisposed || Interlocked.CompareExchange(ref _teardownInProgress, 1, 0) != 0) return;
            try
            {
                await EndInReverseOrderAsync(TakeSingletonsToDispose());
                if (!TryBeginDispose(out var remaining)) return;
                await EndInReverseOrderAsync(remaining);
            }
            finally { Volatile.Write(ref _teardownInProgress, 0); }
        }

        /// <summary>
        /// User-defined interface filter shared by the fluent <c>AsImplementedInterfaces</c> and
        /// <see cref="ContextBuilder.BindInterfacesAndSelfTo{TImplementation}(bool)"/> — one cache,
        /// one predicate, so the two surfaces can never disagree about which interfaces to bind.
        /// </summary>
        internal static Type[] GetUserDefinedInterfaces(Type type)
        {
            return s_userDefinedInterfacesCache.GetOrAdd(type, static t =>
            {
                var result = new List<Type>();
                var allInterfaces = t.GetInterfaces();
                for (int i = 0; i < allInterfaces.Length; i++)
                {
                    var iface = allInterfaces[i];
                    if (iface == typeof(IDisposable) || iface == typeof(IAsyncDisposable))
                        continue;
                    if (iface == typeof(IStartable) || iface == typeof(IAsyncStartable) || iface == typeof(IStoppable) || iface == typeof(IAsyncStoppable))
                        continue;
                    if (iface == typeof(INexusService) || iface == typeof(IReactiveModel) || iface == typeof(IContextLifecycle) || iface == typeof(IPostContextLifecycle))
                        continue;
                    if (IsUnder(iface.Namespace, "System") || IsUnder(iface.Namespace, "UnityEngine"))
                        continue;
                    result.Add(iface);
                }
                return result.ToArray();
            });
        }

        // "System" and "System.Collections", not "Systems.Gameplay" (#210).
        private static bool IsUnder(string ns, string root)
            => ns != null && ns.StartsWith(root, StringComparison.Ordinal) && (ns.Length == root.Length || ns[root.Length] == '.');

        /// <summary>
        /// Drops the derived caches (reflection metadata, interface scans, the per-type check of generated
        /// injectors) and bumps the cache generation. Generated registrations (constructor factories,
        /// injectors, clearers) are code, not caches: they stay. <see cref="NexusRuntime.Reset"/> runs this
        /// at <c>SubsystemRegistration</c>, in unspecified order relative to the generated binder's own
        /// <c>SubsystemRegistration</c> method; until 2026-10-15 it also cleared the registrations, so a
        /// binder that happened to run first was silently replaced by reflection in the player.
        /// </summary>
        public static void ClearCaches()
        {
            s_checkedInjectors.Clear();
            s_userDefinedInterfacesCache.Clear();
            MetadataCache.ClearAll();
            Interlocked.Increment(ref s_cacheGeneration);
        }

        /// <summary>
        /// Removes every generated registration (constructor factories, injectors, clearers) and the
        /// derived caches, so injection runs by reflection until a binder registers again. For tests and
        /// benchmarks that compare the reflection path; a game never needs it.
        /// </summary>
        public static void ClearGeneratedRegistrations()
        {
            s_customInjectors.Clear();
            s_customClearers.Clear();
            s_injectorMembers.Clear();
            s_constructorFactories.Clear();
            s_uncheckedConstructorFactories.Clear();
            CommandRegistry.ClearGeneratedDispatchers();
            ClearCaches();
        }

        /// <summary>Generated registrations currently live (constructor factories plus injectors); zero means injection runs by reflection.</summary>
        public static int GeneratedRegistrationCount => s_constructorFactories.Count + s_customInjectors.Count;
    }
}
