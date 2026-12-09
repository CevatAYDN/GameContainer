> **For AI agents:** this file is the index of the package. Before generating game code read
> [AI_GAME_DEVELOPER_GUIDE.md](docs/AI_GAME_DEVELOPER_GUIDE.md), [CANONICAL-PATTERNS.md](docs/CANONICAL-PATTERNS.md)
> and [GAME_PATTERNS.md](docs/GAME_PATTERNS.md); before changing the framework read
> [ARCHITECTURE.md](docs/ARCHITECTURE.md), [CONTRIBUTING.md](docs/CONTRIBUTING.md) and
> [PLUGIN_DEVELOPMENT.md](docs/PLUGIN_DEVELOPMENT.md). Verification commands and release gates
> are in the repository's `CLAUDE.md` and `docs/RELEASE_GATES.md`.

# Nexus Core

[![Unity](https://img.shields.io/badge/Unity-6000.6-blue.svg)](https://unity.com/)
[![License](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Version](https://img.shields.io/badge/Version-0.6.0-orange.svg)](package.json)

Nexus Core is an MVCS (Model, View, Command, Service) architecture framework for Unity 6. One
package provides a dependency-injection container, a signal bus with pooled commands, reactive
models, a view/mediator layer, a service suite for mobile and PC games, AOT code generation and
an editor tool suite. Version: `package.json`; changes: [CHANGELOG.md](CHANGELOG.md).

## Install

Window → Package Manager → **+** → *Install package from git URL*:

```text
https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.core#<commit>
```

Pin a commit (the full 40-character hash: the Package Manager does not take a short one) or release
tag in production. Unity resolves the declared dependencies
(`com.unity.ugui`, `com.unity.profiling.core`, `com.unity.inputsystem`,
`com.unity.modules.androidjni`, `com.unity.modules.uielements`). Minimum Unity is 6000.6; every gate but 11 (the games)
runs 6000.6.12f1 (the repository's `docs/RELEASE_GATES.md`).

## Start: pick your level

| Level | You | Read, in this order |
|---|---|---|
| 0 | Never used dependency injection or a signal bus | [10_MIN_QUICKSTART.md](docs/10_MIN_QUICKSTART.md) ([TR](docs/10_MIN_QUICKSTART_TR.md)), then the **Counter Example** sample |
| 1 | Shipping a feature in a new Nexus project | [walkthrough.md](walkthrough.md), [CANONICAL-PATTERNS.md](docs/CANONICAL-PATTERNS.md) |
| 2 | Adding Nexus to an existing game | [GETTING_STARTED.md](docs/GETTING_STARTED.md) ([TR](docs/GETTING_STARTED_TR.md)), [INTEGRATION_PATHS.md](docs/INTEGRATION_PATHS.md) ([TR](docs/INTEGRATION_PATHS_TR.md)); from Zenject: [ZENJECT_MIGRATION.md](docs/ZENJECT_MIGRATION.md) ([TR](docs/ZENJECT_MIGRATION_TR.md)) |
| 3 | Studio: release builds, performance, tooling | [ARCHITECTURE.md](docs/ARCHITECTURE.md), [PERFORMANCE_COMPARISON.md](docs/PERFORMANCE_COMPARISON.md), [ADAPTERS.md](docs/ADAPTERS.md), [PLUGIN_DEVELOPMENT.md](docs/PLUGIN_DEVELOPMENT.md), the Nexus window's Status tab |
| AI agent | Generating game code on Nexus | [AI_GAME_DEVELOPER_GUIDE.md](docs/AI_GAME_DEVELOPER_GUIDE.md), [GAME_PATTERNS.md](docs/GAME_PATTERNS.md) |

[THE_BIG_NEXUS_HOWTO.md](docs/THE_BIG_NEXUS_HOWTO.md) ([TR](docs/THE_BIG_NEXUS_HOWTO_TR.md)) tells the same story as
the walkthrough as a narrative; the `*_TR.md` files are translations of their English sources.

Samples (Package Manager → Nexus Observable Architecture → Samples): **Code-first Startup**
(attach `ScoreBootstrap` to a GameObject and press Play), **Counter Example**
([README](Samples~/Counter/README.md), the full view/mediator tour) and **Nexus Starter Package**
(six scripts: lifecycle, signal, model, command, view and mediator; no scene). The Setup Wizard in
the Nexus window's Setup section imports these samples and generates a starter project additively.

## What is in the package

**Dependency injection** (`NexusDI`, `IContextBuilder`): constructor, field, property and method
injection with `[Inject]`, `[Construct]`, `[OptionalInject]`, `[PostConstruct]`, `[Deconstruct]`;
`Lifetime.Singleton` / `Scoped` / `Transient`; child scopes (`CreateChildScope`) with reverse-order
disposal; named bindings; lazy services; fluent chain (`BindFluent<T>().To<TImpl>().AsScoped()
.WithParameter(...)`); `BindInterfacesAndSelfTo`, `BindMultiple`, cross-boundary bindings;
`ValidateBindings()` reports missing, ambiguous, captive and cyclic bindings without constructing
objects. Typed factories (`BindTypedFactory<TValue>()`, `BindTypedFactory<TParam, TValue>()`) give a
class an `IFactory<...>` that constructs and injects new instances on demand; `BindFactory<T>(create, lifetime)`
binds a type to a delegate that builds it; `Construct<T>()` builds an unbound type through the container.
`IResolver` resolves a runtime `Type` too (`Resolve(type)`, `TryResolve(type, name)`).

**Signals and commands** (`SignalBus`): `struct` signals; `ICommand<T>` / `IAsyncCommand<T>`
handlers pooled per signal; execution modes `Sequential`, `Concurrent`, `Exclusive`, `Composite`
(fan-in of several signals), `Detached` (started by `FireAsync` and not awaited); priorities; one-shot bindings; `ISignalFilter<T>` middleware by
`ref`; cross-context broadcast; `Fire`, `FireAsync`, `FireThreadSafe`, `FireNextFrame`,
`FireAsyncWithTimeout`; `Subscribe<T>` for plain handlers; recovery strategies (retry, fallback,
abort) and `CommandFailedSignal`; loading-time `Context.Prewarm<TSignal>()`. A signal reaches its commands first,
then its subscribers, newest first, then its composites. A subscriber, composite or cross-context target that throws is
logged once as an error and the others still get the signal; `Fire` then rethrows the first failure (a reentrancy guard,
a recovery abort, or the cancellation of the dispatch's own token or of the context still ends the dispatch; an
`OperationCanceledException` a command throws on its own is its failure: logged, `CommandFailedSignal`, the others run).
An `ObservableProperty<T>`, `ObservableList<T>` or `SecureObservable*` observer that throws is handled the same way
(the economy and progression services keep and save the change and do not rethrow),
and `RecordingSignalBus` delivers in the bus's order.

**Models and views**: `ObservableProperty<T>` (its read side `IReadOnlyObservableProperty<T>` for state a service alone
sets) and `ObservableList<T>`; `Select` and `CombineLatest` (two or three sources) derive a read-only `DerivedProperty<T>`
from such properties, which a mediator's `TrackObservable` disposes on unbind; `SecureObservableInt`,
`SecureObservableLong`, `SecureObservableFloat`, `SecureObservableString` and
`SecureObservableBigDouble` (memory obfuscation with a tamper canary); `IReactiveModel`; `View` and `Mediator<TView>` bound by
`[Mediator(typeof(...))]` with pooled mediators and automatic unsubscribe on unbind; `ScreenView`
uGUI screens managed by `UIManager`, and UI Toolkit screens (`ToolkitScreen`) in a `ScreenStack` that
also routes the back button, with `ToolkitPanelInput` for their `EventSystem` input ([SCREEN_STACK.md](docs/SCREEN_STACK.md)).

Derived computations are versioned before the selector runs (#346): an older computation,
including the initial one, cannot overwrite a newer successful result. Concurrent publication
is serialized and may coalesce pending results; selectors and change handlers run outside the
publication lock. Disposing rejects later computation results, clears pending results
and detaches the sources; an already accepted publication may finish.

**Lifecycle**: `IContextLifecycle` (`OnConfigure`, `OnInitializeAsync`, `OnStartAsync`,
`OnDispose`), `IPostContextLifecycle`, `IStartable` / `IAsyncStartable` / `IStoppable` /
`IAsyncStoppable`, `ITickable` / `IUnpausableTickable` / `IFixedTickable` / `ILateTickable`; `Root` scene anchor,
`NexusLifetimeScope` child scopes, `NexusBehaviour` and `NexusBinding` for scene objects, one
persistent global root; `ContextFactory.StartAsync` for scan-free code-first startup;
`context.Instantiate(prefab, parent)` and `container.InjectGameObject(go)` inject a prefab clone
(inactive children included) before Unity runs its Awake.
If injection fails, the unreturned clone is destroyed without activation (#368).
View registration cancelled from a bind callback does not attach a mediator or
leave new subscriptions behind (#362). Lifecycle cleanup may follow partial or
failed configuration; `OnDispose` must release only resources the lifecycle owns (#365).
An unsuccessful transient/factory construction is cleaned by DI; a successfully
returned transient remains the caller's cleanup responsibility (#371).

**AOT and IL2CPP**: the editor generator (Nexus → Generate AOT Binder) and the Roslyn source
generator (`SourceGenerator~/`) emit injectors, constructor factories and typed command
dispatchers; only the editor generator writes `link.xml`. Both give the reflection path's answers (issue #191: an
unbound `[Inject]` member is logged and filled later by `ReInjectAll`, or throws in strict mode; `[OptionalInject]`
and binding names are honoured), and both list at the top of the binder every type they leave to the reflection
path, with the reason. A game keeps third-party sources compiled into its own assembly off both binders with
`[assembly: Nexus.Core.BinderExclude("Voodoo.", "GA")]`: a type of that assembly whose namespace-qualified name starts
with a prefix gets no factory, injector or dispatcher (issue #158). Both cover the game's own types, in the assemblies that reference Nexus: the Nexus packages' types
take the reflection path and each package preserves them in its own `link.xml` (handed to UnityLinker by
`NexusPackagesLinkXml`; Unity reads only the files under `Assets`), so a package update does not leave a
binder naming a removed type (issue #110). The source generator writes a binder only into a game's runtime assembly,
never into a Nexus package, editor or test assembly that a project-wide `Assets/csc.rsp` reaches (issue #264).
`NexusBinderBuildGuard` regenerates the binder and `link.xml` first in every
player build (with `NEXUS_DISABLE_AUTOGEN=1` it generates nothing and stops a build whose binder is out of date; with
the source generator on it writes only `link.xml`, issue #242),
`VersionDefineBuildGuard` stops one in which a Nexus package's optional code is compiled out because the package it
needs is installed below its asmdef's `versionDefines` expression (issue #143; the editor logs it after each compile),
`NexusBinderSelfHeal` recovers a binder that no longer compiles (it stops after three regenerated binders in a row fail to
compile; TROUBLESHOOTING "Stale Generated Binder"), and a generated injector written for other `[Inject]`
members than its type has now is dropped before its first run, with a warning, and the type falls back to reflection;
so is a generated constructor factory written for other constructor parameters (issue #290).
The editor's source-condition index removes comments/literals before reading directives (#354).
Missing declarations, ambiguous short-name groups and members of differently conditional
partial declarations are not guessed as unconditional: affected generated paths fall back
to reflection with their preservation and a reason in the binder header. Regenerate after
upgrading; the source index remains conservative, not a complete C# semantic analysis.
Changing the editor binder's output path retires the old default file only after
the new outputs succeed (#401). A file without the generated ownership tag is
never deleted implicitly; a refused migration retains its prior script and meta.

**Editor window** (menu **Nexus**, **Open Window** `Ctrl+Shift+N`): one window, 9 plugins, one tab each, in
four sidebar sections. **Status**: one list of every problem the checks find, each with the action that fixes it (validation, code health, the binder, package versions, run-time errors and, in Play Mode, each context's bindings), the installed Nexus packages and the editor's state. **Setup**: Setup Wizard (starter scene, sample import, documents),
Context Wizard (a ContextData and its Root; Service, View/Mediator and Signal/Command scripts, never written over an
existing file). **Architecture**: the map of the game's signals, commands, services, models, views and mediators,
with each signal's handlers, each type's injected members and the members that receive it, a signal graph and, in
Play Mode, the handlers the running contexts bind and a fire form. **Live**: Context Inspector (the running contexts as a parent/child tree, and the selected one's overview, singletons with live, editable fields, bindings, services, signal handlers, extensions and a fire form), Tracer (records events only with `NEXUS_DEBUG`, which its Enable button writes into the selected build target's player settings and its Disable button removes; a build that is not a development build and carries it logs a warning), ErrorDashboard (it collects nothing while tests run), PerformanceDashboard, CasualServices;
`com.nexus.fsm` adds a State Machine tab, and `com.nexus.ads` a fifth section, **Ads** (Setup, Settings, Placement Tester). The Nexus menu opens each section, and holds the binder generator,
validation, the scene overlay toggle, the editor settings and, with `com.nexus.ads`, the Ads
items; GameObject > Nexus creates Roots, scopes, bindings and the UI canvas. A package or a game adds its own check to
the Status tab by implementing `INexusStatusSource`, and CI runs every check with
`-executeMethod Nexus.Editor.NexusStatus.RunCli` (exit 0 no error, 1 errors, 2 the checks could not run). Also custom
inspectors, a scene-view overlay of context boundaries, a Unity Profiler module, build validation rules (a project's own
implement `IBuildValidationRule`), and hot-reload hooks. Editor text is localized in English and Turkish.

**Testing**: the `com.nexus.core.testing` assembly holds `NexusTestHarness`, `NexusTestContext`,
`MockContext`, `RecordingSignalBus` (a bus without a context that records what was fired),
`InMemoryPlayerPrefsService` and `GcAllocationProbe` (calibrated against a positive control) for
EditMode and PlayMode tests, and the test doubles `MockAdNetworkAdapter` (its `RewardOutcome` picks what
a rewarded ad ends with) and `MockIapStoreAdapter`, which a test passes to `AdService` / `IapService`.
A game's test assembly lists `com.nexus.core.testing` in its references and needs no `testables`;
the assembly compiles in the editor and for test players (`UNITY_INCLUDE_TESTS`), not into a game's
build. To run the package's own tests in a game, add `"testables": ["com.nexus.core"]` to
`Packages/manifest.json`; the clean consumer gate (`tools/nexus-consumer`, `-ValidatePerformance`)
runs seven of its suites that way.

`InMemoryPlayerPrefsService` supports confirmed-save tests (#351): `Save()` or
`TrySave()` commits a snapshot, `Reopen()` returns an independent store containing
only that snapshot, and `FailNextSaves(count)` makes attempts commit nothing.
`MarkUnreadable(key)` survives reopen; `Restore(key)` restores access without
saving. Writes/deletes clear the live unreadable mark and need a successful save
to persist that recovery. Typed values retain PlayerPrefs cross-type semantics.
This single-threaded fake does not model partial multi-file commits or power loss;
use `EncryptedStorageService` with real files for those persistence boundaries.
The repository's `tools/nexus-code-audit.ps1` is text triage only (#355): comments
and strings can match, untracked files are excluded, and zero matches are not a
correctness verdict. Executable regressions and source review provide that evidence.

**Not in the package** (so that no one looks for it): a UniTask or `Awaitable` adapter (none is needed: the entry
points return `ValueTask` and await either inside them, [CANONICAL-PATTERNS.md](docs/CANONICAL-PATTERNS.md) "Canonical Async"); real advertising, store or analytics SDKs (adapter contracts only, and no simulated store or ad in a player, see
[ADAPTERS.md](docs/ADAPTERS.md)); server authority for the economy and storage services.

## Services

Network rollback (`NetworkSignalBus`, issue #348) replays external inputs and recomputes
handler-derived signals from the restored state, including changed branches and future targets.
External future inputs are scheduled at their recorded tick; due work runs before that tick's
new external calls. Derived events use their corrected production tick/order, independently
of event identity. Schedules produced before the rollback tick remain pending across a partial
replay. Snapshots after the restored point are invalidated and rebuilt only for ticks replayed;
capture a new tick with `SetTick` before rolling back to a previously abandoned future.
Submit late external inputs before rollback and drain worker inputs before any owner fire.
A replayed handler may emit only at the current tick or later. Use synchronous handlers and
snapshot every participating model.
The separate `NetworkSignalHistory<T>.ReplaySignals` API keeps an independent snapshot
per active recursion depth, including when a callback clears or prunes history (#344);
buffers are cleared/released on failure and reused after warmup. Its inspection and replay
surfaces retain logical recording order after derived payloads are regenerated.

Every service below lives in namespace `Nexus.Core.Services`, derives from `NexusService`, is
bound with `builder.BindService<...>()` and receives `InitializeAsync` / `Dispose` from its context.

`ObjectPoolService.ClearPool` and `ClearAllPools` clean the pools/leases present when the
operation begins (#345). A callback may spawn into a replacement pool; those new leases
remain tracked and reusable, including across pools targeted by the same `ClearAllPools`.
`Dispose` closes admission first, so acquiring or initializing after it starts throws
`ObjectDisposedException`. An acquisition interrupted by activation or `OnSpawned` is
rejected instead of returning a stale lease. A cleared prewarm is cancelled even on its final yield.
Fresh clones are created inactive; prewarm does not run clone activation callbacks.
Lease ownership precedes parenting/activation so a self-return cannot publish a
doomed object (#360). Awake/OnEnable work therefore belongs to first activation.
Last-owner UI canvases leave name-based discovery before deferred destruction,
allowing a same-frame replacement manager to create its own live root (#358).

Audio channel settings apply to already-playing effects as well as future requests
(#366), retaining each play's original gain when volume/mute is restored. Services
sharing a retained audio root own separate fade runners (#363). These source-state
contracts are distinct from audible-output/device acceptance.

Direct `IapService.Dispose()` performs the same cleanup as lifecycle disposal
(#387). A disposed `AdService` rejects initialization and adapter replacement with
`ObjectDisposedException`; an adapter rejected before acceptance remains owned by
its caller (#392).

| Service | Folder under `Runtime/Services` | Purpose |
|---|---|---|
| `AdService` | `Ads` | Interstitial / rewarded / banner flow over an `IAdNetworkAdapter` from `AdAdapterFactory` (no provider included: without an adapter no ad and a warning in every build; the ad family's `NexusAdsBridge.Connect` in `com.nexus.ads.bridge.nexus` sets its adapter); `RequestReward` / `RequestRewardAsync` with `AdOutcome`, `OnAdImpression` with each impression's format, currency and precision (issue #135), `ReadyChanged` (also when its own interstitial cooldown ends, with an `ITickService` bound), privacy options through optional adapter capabilities |
| `AnalyticsService` | `Analytics` | Stub `IAnalyticsService`: events (with an optional parameter dictionary) and user properties written to the log; replace it with a real backend such as `com.nexus.firebase` before release. `AnalyticsFanOut` sends each call to several backends in order, for example Firebase and a development build's local file (issue #159) |
| `AudioService` | `Audio` | BGM crossfade, pooled 2D/3D SFX sources (at most `MaxSfxVoices` at once, 32 by default; `PrewarmSfxVoices` creates them all at start so none is created during play, issue #461), a minimum interval per clip (`SetSfxMinInterval`; issue #161), pitch variation, volume channels, one mute for everything plus separate music and effects mutes (`IsMusicMuted`, `IsSfxMuted`); the root comes from an `IAudioRootProvider`, which gets it back through `ReleaseRoot` on dispose |
| `EconomyService` | `Economy` | Multi-currency ledger with `long` and `BigDouble` balances, `CanAfford`, reactive balances, optional backend validator; balances persist to `SettingsStores.Economy` when a game binds one |
| `FeedbackService` | `Feedback` | Combined audio + haptic presets |
| `HapticService` | `Haptics` | Six `HapticType` presets and a game's own one-shots and waveforms (`CreateEffect`, `CreateWaveform`, `Play`); on Android 8+ each effect is built once and played through cached JNI; iOS uses `Handheld.Vibrate()`; `IsEnabled` persists |
| `IapService` | `IAP` | Store catalog, purchase and restore over `IapAdapterFactory` (no provider included: without an adapter `store_unavailable` and a warning in every build; Unity IAP in the `com.nexus.iap.unity` package); `Purchase` / `PurchaseAsync` with `PurchaseOutcome`, localized prices, `IsStoreAvailable` and `StoreChanged` through optional adapter capabilities |
| `InputService` | `Input` | Input System movement/actions behind `IInputService`; a custom `IInputProvider` is authoritative, and an `IPartialInputProvider` leaves the buttons it does not supply, the back key among them, to the service (issue #156) |
| `LocalizationService` | `Localization` | Language tables (a game's JSON tables through `JsonLocalizationTableProvider`), first-run device language, the language's culture and `Format`, RTL formatting that keeps digit and Latin runs in their own order, English fallback. A key found nowhere and a language with no table are warned in every build, once per key or language; one English text standing in a language's table is a development warning (issue #187) |
| `LoggerService` | `Logging` | Default `ILoggerService` |
| `ObjectPoolService` | `Pool` | GameObject/component pools with prewarm, `IPoolable` callbacks and timed despawn |
| `ProgressionService` | `Progression` | Level index, max unlocked level, upgrade cost formulas; levels persist to `SettingsStores.Progression` when a game binds one |
| `ResourcesAssetLoadService` | `Assets` | Default `IAssetLoadService` over `Resources`; an Addressables adapter is described in [ADDRESSABLES_ADAPTER.md](docs/ADDRESSABLES_ADAPTER.md) |
| `ScreenStack` | `UI/Stack` | The UI Toolkit screen history of one context over `ToolkitScreen`s, USS transitions, and the back button's chain (`IBackRouter`: the game's steps, the screens, the root behaviour); bound with `BindServiceInterfacesAndSelfTo<ScreenStack>()` ([SCREEN_STACK.md](docs/SCREEN_STACK.md)) |
| `ShareService` | `Share` | The share sheet for a text (`ShareText`) or a file (`ShareFile`): on Android through the package's `NexusShare.androidlib` provider, on iOS through `UIActivityViewController` (`Runtime/Services/Share/iOS/NexusShare.mm`, anchored at the view's centre for iPad; a file must lie under `Application.persistentDataPath` or `temporaryCachePath`; the MIME type and the title are not used there; the iOS plugin compiles in the player script compilation but has not run on a device yet, #463); both from the app's files and cache folders; returns whether the sheet opened; the editor logs, other platforms warn in every build (#134, #463) |
| `TickService` | `Tick` | Drives `ITickable` / `IFixedTickable` / `ILateTickable`, time scale, global pause (`IsPaused`, `HoldPause`); a paused service still ticks its `IUnpausableTickable`s |
| `UIManager` | `UI` | Typed uGUI `ScreenView` stack over the seven `UILayer` layers (`Background`, `HUD`, `Screen`, `Popup`, `Modal`, `Overlay`, `System`) with async open/close |
| `UnavailableAppUpdateService` | `AppUpdate` | The `IAppUpdateService` of a build without a store: a check answers `AppUpdateAvailability.StoreUnavailable`, a start `AppUpdateOutcome.Unavailable`, and the first call says so in every build's log. Google Play's in-app update is in the `com.nexus.googleplay` package (#273) |
| `UnavailableNotificationService` | `Notifications` | The `INotificationService` of a build without a provider: the permission is `Unavailable`, `Schedule` returns -1, and the first call says so in every build's log; a schedule before `SetChannel` throws, as in every implementation. Unity Mobile Notifications on Android is in the `com.nexus.notifications.unity` package (#160) |
| `UnavailableReviewService` | `Review` | The `IReviewService` of a build without a store: `RequestReviewAsync` returns `ReviewOutcome.Unavailable`, and the first request says so in every build's log. Google Play's in-app review is in the `com.nexus.googleplay` package (#272) |

Development menu: `DebugMenu` (`Runtime/Debug/Menu`, issue #270), bound once in the root context with
`builder.BindService<IDebugMenu, DebugMenu>()`, takes the game's development actions:
`AddButton(section, label, action)` and `AddToggle(section, label, get, set)`, each returning a handle whose `Dispose`
removes the entry. In the editor's Play Mode and in development players three fingers on the screen or the Backquote key
(left of 1) open and close it, a UI Toolkit overlay on its own panel above the game's UI; an action that throws is logged
and the menu stays open. In a release player it creates nothing and the same calls store nothing, so game code needs no
`#if`. Its theme (`Runtime/Debug/Menu/Resources/NexusDebugMenu.tss`) is a `Resources` asset and ships in every build.

Localization: a game supplies its tables with
`builder.BindInstance<ILocalizationTableProvider>(JsonLocalizationTableProvider.FromResources("Localization", "en", "tr"))`
(one flat `{"key": "text"}` file per language under `Resources/Localization/`). Binding a
`LocalizationOptions` makes the first run pick the device language when the game has a table for it
(`pt` finds `pt-BR`), else `DefaultLanguage`; the pick is not saved, `SetLanguage` is. `Culture` is the
current language's culture (`LocalizationOptions.Cultures` fixes a game's own separators) and
`Format(key, args)` fills a table text with it. Without options the first run is English, as before.

Storage is not a `NexusService`: `EncryptedStorageService` (`Nexus.Core.Services`)
implements `IPlayerPrefsService` with AES-256, key-bound HMAC-SHA256 and atomic writes. Its seed is
bound to the device by default (`StorageKeyBinding.Device`): Android Auto Backup restores the files to a
new phone, where every value then reads as tampered and reverts to its default. For data a player
must keep on a new phone (purchases, progress, reward ledgers) construct it with
`new EncryptedStorageService(salt, StorageKeyBinding.App)`: the seed is bound to the app and the salt,
the first run takes over the device-bound seed so existing data stays readable, and a copied save
then also opens on another phone. Keep `Device` where a save must not move between phones. The seed is kept in
PlayerPrefs and the saves in files: `PlayerPrefs.DeleteAll`, or a switch from `App` back to `Device`, leaves files no
seed can read, and the next start logs an error in every build that names the cause and the file count (issue #166).
`TryGetString(key, out value)` tells the three cases a read can meet apart (issue #147): `Present`; `Absent`, a key never
written or deleted, which a game treats as a first run; and `Unreadable`, a file that is there but fails its check
(tampered, written under another seed, a backup restored on another phone with a `Device` binding) or is damaged, with a
warning in every build saying which. On `Unreadable` the game decides before it writes the key, because a write replaces
the unreadable file: it can tell the player, fall back to a cloud copy, or report the event. `GetString` and the typed
getters keep returning the default in both other cases; `HasKey` answers true for an unreadable key.
`EconomyService` does not use a zero fallback for an unreadable or undecodable saved currency
(issue #339): its first load throws `IOException`, without caching or persisting a balance.
The game holds dependent operations, recovers the data and explicitly retries; an unreadable
canonical BigDouble key does not fall through to or delete its legacy long key. See the
[economy migration notes](MIGRATION.md#unavailable-economy-balances-are-not-new-zero-balances).
For view/load queries, use `IEconomyService.TryGetBalance(id, out balance)` or
`TryGetBigBalance` (#352). False means unavailable, not an authoritative zero; a missing
currency succeeds with zero. Query before `GetObservableBalance` in `OnBind`, keep the
view bound in its unavailable state and retry after recovery before attaching its observer.
The existing getters and mutations still throw on an unavailable first load.
`Save()` keeps its void, best-effort contract. For a delivery that must not be acknowledged after
a failed write, `TrySave()` confirms all pending encrypted writes/deletes; `SaveOrThrow()` throws
on failed or unsupported confirmation (issue #338). Other `IPlayerPrefsService` implementations
default to false until they implement real confirmation. `TrySaveKeys(keys)` writes every pending
change too but answers false only when one of the named keys failed, so another broken key neither
fails nor drops them; a store that cannot tell answers true (issue #466). The economy's balance
flush uses it: a failed wallet key throws `IOException` from the save action, which the core
`SaveThrottler` logs and a game's own `ISaveThrottler` can catch to hold its later save; without
a throttler it is logged with `WarnAlways` and retried at the next save. This is not a multi-key transaction or
a power-loss guarantee: keep reward state and receipt identity in one atomic blob. See
[Confirmed Reward Saves](../com.nexus.ads.bridge.nexus/README.md#confirmed-reward-saves).
For rewards paid into Nexus economy, `EarnOnce(id, amount, receiptId, reason)` and
`EarnBigOnce` (#350) keep the balance and all applied receipt ids in one versioned
`NT_EcoWallet_<id>` payload. They bypass save throttling and confirm the actual economy
store before returning, even on a duplicate (`false`); failed/unconfirmed writes throw.
A store whose `CanConfirmKeys` is true (`EncryptedStorageService`, `InMemoryPlayerPrefsService`)
confirms only the wallet key, so another key that cannot be written does not fail them; any
other store confirms with the global `SaveOrThrow()` (issue #469). A store whose `CanConfirmSaves` is
false (`UnityPlayerPrefsService`, which cannot confirm any write) is refused with a `NotSupportedException`
before the balance or the receipt changes (issue #475): bind `EncryptedStorageService` for these earnings.
Normal earnings, spending, setting a balance and promotion preserve this ledger.
Legacy numeric keys are used only until a wallet payload exists; an unreadable wallet
never falls back to those stale keys. This opt-in migration is one-way: do not downgrade
after adopting it. Receipt ids are scoped per currency, retained for the save's lifetime,
and must name the same logical reward on every retry. Ledger size grows with distinct ids.
Invalid UTF-16 receipt strings are rejected before mutation. A custom store must not mutate
or dispose the economy from its wallet setter; reentry is rejected before changing state.
The API is a synchronous allocating persistence path, not a per-frame zero-GC operation,
a transaction with a game blob/another currency, or backend/power-loss exactly-once proof.
Every live store saves its unsaved keys when the app pauses, on the main thread before `OnApplicationPause` returns, with
or without a `Root` (issue #203); it also saves on quit, and on focus loss on a worker thread.
`SettingsStores` names, per service (audio, haptics, economy, progression), the
`IPlayerPrefsService` that keeps its state, for a game that keeps it in its own save; a slot left null uses the bound
`IPlayerPrefsService`, and the key names stay the same. `GameSaveManager` (`Nexus.Core.Extensions`) writes one registered
`ISaveDataProvider` to a JSON slot file under the persistent data path and reads it back; it is a
starting point, not a save system: a game keeps its own save format and decides when to save.
`LoadAsync` returns false only when the slot has no save. A save file that exists but cannot be read (an I/O error) faults
the load with an `IOException` and stays as it is; a file that holds no valid save is moved to `<slot>.sav.unreadable` (`.unreadable.1`, `.2` when one is already kept; none is overwritten) and
logged in every build before the load returns false, so the next `SaveAsync` does not destroy it (#471).
`SaveThrottler` (used by `EconomyService` and `ProgressionService`) limits how often a service writes;
a write it holds back is made when the app loses focus or pauses (issue #167), and when its window ends also while a screen
or an ad holds the `TickService` paused: the throttler is an `IUnpausableTickable` (issue #202).
Its reusable Tick buffer releases save-owner references after each dispatch, including
failure and nested Tick, without discarding the warmed capacity (#349).

`ProgressionService` refuses unreadable or malformed saved levels during initialization
(#402). It preserves both saved keys, rejects dependent mutations, and can retry initialization
after recovery. Missing keys still mean a new progression. A retired service cannot persist
through a delayed throttler callback or accept further level mutations (#404).
Storage path-query failures are unreadable, not absent; a directory at the canonical save path
does not authorize loading an older backup or overwriting it (#403). Negative read results
cannot replace a newer confirmed delete (#406).
`GameSaveManager` orders a request before its context hop and user capture callback, so a save
or delete reentered from capture remains newer (#405). `OfflineTimeCalculator` grants no
offline progress for an unreadable or malformed saved monotonic counter; a missing legacy
counter retains the existing wall-clock-only fallback (#407).

The optional Firebase services stop late initialization/fetch publication after
disposal or cancellation (#385). Denied analytics properties are discarded
(#393), and removed Remote Config keys raise change notifications (#395).
See the Firebase package README for the controlled-SDK and live-device boundaries.

Logging: `LoggerService`, and the fallback logger `NexusRuntime.Logger` returns while no `ILoggerService` is
bound, drop `Log` and `LogWarning` in a release player (not the editor, not a development build); `LogError` and
`LogException` always pass. The rule the framework follows (issue #164): a failure, or a configuration that changes
what runs, reaches every build's log through `NexusLog.WarnAlways` or `LogError` (no ad or store adapter set, an
unknown provider name, an adapter's SDK failure); a diagnostic stays in the editor and development builds (a
signal nobody hears, an interstitial on cooldown or not loaded yet, a performance hint). A game follows the same
rule: `NexusLog.WarnAlways` for what a store build's log must show. Every site in the core and its adapter packages
follows it, and so does the ad family: its failures (a load that failed or found no fill, a failed show or start, a
refused consent, a policy block) reach a release player's log once per cause (`com.nexus.ads` README).

## Performance scope

| Path | Allocation contract |
|---|---|
| Synchronous `Fire` of a struct signal to its commands and subscribers, no plugin registered on the context | 0 B after warmup (GCA1, GCA6, `SteadyState_HasZeroGCAllocations` in the harness and in `PerformanceTests`); nested dispatch (stress 2), cross-context routing (stress 4) and a real context under fuzz (F1) 0 B. With any plugin registered, each command execution allocates one closure for the decorator chain (no GC audit registers a plugin), and a plugin `SignalInterceptor` also boxes the signal once per fire (#196) |
| Command pools | `CommandPoolManager` get/return 0 B after warmup (GCA4, stress 5, `CommandPoolManager_GetReturn_SteadyState_DoesNotAllocate` in the harness and in `PerformanceTests`) |
| Warmed DI resolution | A cached resolve 0 B/op on host in the pinned comparison runs (`after-reset-android-006` and `generated-android-002`, `host-results.json`; [PERFORMANCE_COMPARISON.md](docs/PERFORMANCE_COMPARISON.md)), a measurement, not a check run on every commit; a resolved `LazyInjection<T>` read 0 B (stress 12) |
| Typed two-signal synchronous composite | Value payloads and pooled commands; 0 B per completion after warmup (EditMode `TypedComposite_SteadyStateHasNoManagedAllocation`) |
| `ObservableProperty<T>` value change, `ObservableList<T>` add, remove and clear, with subscribers | 0 B after the first subscription (GCA2, stress 17 and 17b) |
| A change reaching a `Select` and a `CombineLatest` property, each with a handler | 0 B after their creation (GCA11); a selector that builds a string or boxes allocates by itself |
| `TickService` dispatch | 0 B per frame, running and paused (GCA3; stress 20, 10k frames × 300 tickables) |
| `AdService.Tick` with an `ITickService` bound: a frame with no cooldown running, a frame inside the interstitial cooldown, the frame it ends | 0 B (GCA9, with a `ReadyChanged` handler that counts) |
| `ScreenStack` back-button poll in a frame without a press | 0 B (GCA10: 5000 polls of the back chain with a fake input service) |
| An `EventSystem` frame with `ToolkitPanelInput`, touched or not | 0 B (PlayMode `ToolkitPanelInputTests`: 0 `GC.Alloc` samples over 10 `EventSystem` frames; on the device 0 B per frame over 60 s with a 30 s drag, Android IL2CPP development player, Unity 6000.6.7f1, 2311DRK48G on Android 16, `StackProbe`); without it uGUI 2.6.0 allocates 32 B per panel on every frame |
| `HybridQueue` thread-safe and next-frame enqueue and drain | 0 B after warmup (`HybridQueue_ThreadSafe_ZeroGC`, stress 14) |
| `NetworkSignalHistory` replay, `RemoveSignalsAfter` and `Prune`; `NetworkSignalBus.RollbackAndResimulate` | 0 B (`Netcode_Rollback_And_Replay_ZeroGC`, stress 9; PlayMode `NetcodeTests.Prune_SteadyState_ZeroAllocations`, EditMode `NestedRollback_SteadyStateHasNoManagedAllocation`) |
| `InputService` update with a `PlayerMoveSignal` fire, a pool-warmed `AudioService.PlaySfx` (also of a clip with a minimum interval), `LocalizationService.GetString` | 0 B (G1, G2, G3; in a right-to-left language after a text's first read, G3 measures `ar`) |
| `NexusBinder` lookups, `SubscriptionRegistry` read paths and a sweep with nothing to sweep | 0 B (binder Z1, registry Z1 and Z2) |
| `EconomyService` `Earn` / `Spend` / `GetBalance` with a `SaveThrottler` bound | 0 B after the currency's first touch (harness GCA5), also with a handler subscribed to the balance (GCA7); `SaveThrottler.Tick` each frame, idle or with saves due, 0 B (GCA8; its save action is a counter, while a game's save action is a storage write, the `EncryptedStorageService` row); without a throttler every mutation persists synchronously and allocates |
| `EconomyService` flush of a currency with `EarnOnce` receipts, after an `Earn` or `Spend` of another currency | Does not re-encode the receipt wallet: 264 B for 100 and for 2,000 receipts (harness, `OrdinaryEarnOfAnotherCurrency_DoesNotReencodeAReceiptWallet_AtAnyReceiptCount`, fails above 4 KB or when 2,000 receipts allocate over 1 KB more than 100). A flush rewrites a wallet only when its balance or receipt set changed since its last confirmed write; a change to the receipt currency itself still encodes all of its receipts, about 33 B each: the cost of keeping balance and receipts in one payload, which is what makes them commit together (#350). Bounding the receipt list (a cap or a time window) is open in #450 |
| `HapticService.Play` of a built effect, `Vibrate(HapticType)` on Android 8+ | 0 B in the managed lookup (harness G5); on the device the call goes through a prebuilt `VibrationEffect` and a cached JNI method: 0 `GC.Alloc` samples in each of 12 plays of two built effects, the first play of each included (Android IL2CPP development player, Unity 6000.5.6f1, 2311DRK48G on Android 16, `DeviceProbe`); Android 7 and older use `vibrate(long)`, which allocates |
| `EncryptedStorageService`: each key that `Save()` writes to disk | Allocates; synchronous persistence is outside the steady-frame zero-GC claim. #100 reuses AES/HMAC/random setup, pools temporary UTF-8/output arrays and avoids the redundant stream buffer and HMAC ciphertext copy; encryptors/ciphertext and Mono file API work still allocate. The reproducible `StorageWriteProbe` (Unity 6000.6.8f1, Android 16, 2311DRK48G, IL2CPP development; 40 two-key saves of 64/4096/32768 characters) reduced whole-frame bytes/save upper bounds by 22.8/34.1/60.5%. These include setup/readback, not isolated writer costs; see repository `docs/RELEASE_GATES.md` for exact results and artifacts. A game chooses save frequency and verifies its own frame budget |
| Immutable arbitrary-arity or async composite | Retained snapshots; payload boxing and snapshot allocation are intentional |
| Startup, registration (a `Subscribe` allocates its subscription and a new read copy, the sweep after `Unsubscribe` a new read copy), async operations, editor diagnostics, `NEXUS_DEBUG` tracing | May allocate; outside the hot-path contract |

Each row names the check behind it. GCA, G and Z checks, the fuzz suite's F1 and the numbered stress cases
run in the repository's host harness (`tools/nexus-benchmark`, on .NET with Unity APIs stubbed, before every
commit): GCA checks and `SteadyState_HasZeroGCAllocations` fail on any byte, the others above 128 B (F1: 512 B)
over the whole measured loop of 1000 to 40000 iterations, and every one of them measured 0 B on the run that
`docs/RELEASE_GATES.md` records. The named Unity tests run in the package's EditMode and PlayMode suites
and fail on any `GC.Alloc` sample. A host result is not an IL2CPP measurement; the rows that name a device (`ToolkitPanelInput`, haptics,
`EncryptedStorageService`) were measured on one. The pinned core DI comparison
with VContainer, Zenject and Reflex, on host, in a Unity Mono player and on an Android IL2CPP device, is in
[PERFORMANCE_COMPARISON.md](docs/PERFORMANCE_COMPARISON.md); it measures a three-object constructor graph, not
frame budget or full `Context` startup, and no universal winner is claimed.

## Module map

| Path | Responsibility |
|---|---|
| `Runtime/Core` | `NexusRuntime` (context registry), `Context`, `ContextBuilder`, `NexusDI` and validation, `SignalBus`, `CommandExecutor`, `CommandPool`, `RecoveryEngine`, metrics |
| `Runtime/Core/Lifecycle` | Lifecycle interfaces and the `ContextLifecycleOrchestrator` |
| `Runtime/Interfaces`, `Runtime/Attributes` | Public contracts, attributes, execution modes, exceptions |
| `Runtime/Lifecycle` | `View`, `Mediator<TView>`, `ViewBinder`, `ViewRegistration` |
| `Runtime/Models` | Observable properties and lists, secure observables, `ModelData` |
| `Runtime/Components` | `NexusBehaviour`, `NexusBinding`, `NexusLifetimeScope` |
| `Runtime/Services` | The services above, `ProviderFactory<TAdapter>`, storage and save throttling |
| `Runtime/Netcode` | Network signal bus with rollback journal |
| `Runtime/Queue`, `Runtime/Recovery`, `Runtime/Plugins`, `Runtime/Tracing`, `Runtime/Debug`, `Runtime/Data`, `Runtime/Extensions` | Hybrid queue, recovery strategies, runtime plugin system, causal tracing, debug HUD and development menu, `BigDouble`, save manager and scene helpers |
| `Runtime/Testing` | Test harness assembly (`com.nexus.core.testing`) |
| `Editor/Core` | `NexusWindow` host, plugin base class, styles, localization, hierarchy menus |
| `Editor/Plugins` | The 9 plugins, one window tab each (`com.nexus.fsm` adds the State Machine tab) |
| `Editor/CodeGen` | Binder generator, build guard, self-heal, editor settings asset |
| `Editor/Validation`, `Editor/Analyzer`, `Editor/Inspector`, `Editor/Overlay`, `Editor/Profiling`, `Editor/LiveReload` | Build validation rules, the code health rules the Status tab lists, custom inspectors, scene overlay, profiler module, hot reload |
| `SourceGenerator~` | Roslyn source generator project; built DLL ships in `SourceGenerators~` |
| `Tests/Editor`, `Tests/Runtime` | EditMode and PlayMode tests |

Both binder generators preserve escaped member names and distinct reflection-cache
identities; the editor generator also preserves array ranks and keyword type names
(#408). Binding-name literals escape Unicode line/paragraph separators. Regenerate
the binder after adopting this change; the Roslyn analyzer ships rebuilt from the
matching source. Generated-code compile/boot checks are separate from player/AOT proof.

The state machine and the jobs-to-signals bridge are packages of their own since issue #112:
[`com.nexus.fsm`](../com.nexus.fsm/README.md) (`GameStateMachine` and the window's State Machine tab) and
[`com.nexus.dots`](../com.nexus.dots/README.md) (`NativeSignalQueue<T>`, `DOTSSignalBridge<T>`).
FSM cleanup also covers an enter that fails after supersession/disposal: the entered
state exits once before the next transition can enter (#347).

## Glossary

| Term | Definition |
|---|---|
| **Context** | A scoped owner of a DI container, a signal bus and a lifecycle. Anchored by a `Root` in a scene or created code-first |
| **Signal** | A `struct` carrying event data, fired through `SignalBus.Fire(signal)` |
| **Command** | A pooled handler for one signal type, `ICommand<TSignal>` or `IAsyncCommand<TSignal>` |
| **Model** | State holder; reactive models expose `ObservableProperty<T>` and implement `IReactiveModel` |
| **Service** | A long-lived `NexusService` with async initialization and disposal |
| **View** | A MonoBehaviour that draws and exposes events; it knows nothing about models |
| **Mediator** | Connects one view to signals and models; subscriptions are released on unbind |
| **Scope tag** | The name of a context (`ContextData.ScopeTag`) used for lifecycle discovery and cross-context broadcast |
| **Plugin** | An editor tab derived from `NexusEditorPlugin` hosted by `NexusWindow` |

## Anti-patterns

- Hard-coded editor strings instead of `NexusLang.Get(...)`: breaks the English/Turkish editor localization.
- Custom schedulers (`schedule.Execute`, `EditorApplication.update`) in plugins instead of `OnUpdate()`: keep running while the tab is hidden.
- Empty `catch {}` around assembly or type loading: hides broken assemblies; log the loader exceptions.
- Uncached reflection on a hot path: allocates every call; cache `MethodInfo` and delegates.
- Plugin state kept across `OnDisable` / `OnEnable`: reset flags, counters and queues.
- Rebuilding a `ScrollView` every tick: use `ListView` with `makeItem` / `bindItem`.
- Subscribing with anonymous lambdas that are never removed, or `ClearOnChanged()` on a shared property: wipes other subscribers; use named handlers and `RemoveOnChanged`.

## Documentation

| Document | Content |
|---|---|
| [ARCHITECTURE.md](docs/ARCHITECTURE.md) | Runtime pipeline, lifecycle sequences, hardening contracts |
| [CANONICAL-PATTERNS.md](docs/CANONICAL-PATTERNS.md) | The one recommended way to use each API |
| [THE_BIG_NEXUS_HOWTO.md](docs/THE_BIG_NEXUS_HOWTO.md) ([TR](docs/THE_BIG_NEXUS_HOWTO_TR.md)) | Why each pattern exists and when to use it |
| [GAME_PATTERNS.md](docs/GAME_PATTERNS.md) | Context topologies and budgets per genre |
| [AI_GAME_DEVELOPER_GUIDE.md](docs/AI_GAME_DEVELOPER_GUIDE.md) | Rules for generating game code on Nexus |
| [ZENJECT_MIGRATION.md](docs/ZENJECT_MIGRATION.md) ([TR](docs/ZENJECT_MIGRATION_TR.md)) | Concept mapping and migration steps from Zenject/Extenject |
| [STRANGE_COMPARISON.md](docs/STRANGE_COMPARISON.md) ([TR](docs/STRANGE_COMPARISON_TR.md)) | Feature-by-feature comparison with StrangeIoC |
| [ADDRESSABLES_ADAPTER.md](docs/ADDRESSABLES_ADAPTER.md) ([TR](docs/ADDRESSABLES_ADAPTER_TR.md)) | Implementing `IAssetLoadService` over Addressables without a package dependency |
| [SCREEN_STACK.md](docs/SCREEN_STACK.md) | The UI Toolkit screen stack, its screens, transitions and the back button |
| [ADAPTERS.md](docs/ADAPTERS.md) | Registering real ad and store SDKs behind `AdService` / `IapService`, and what a shipped game needed beyond them |
| [PERFORMANCE_COMPARISON.md](docs/PERFORMANCE_COMPARISON.md) | Pinned DI comparison with VContainer, Zenject and Reflex (host, Mono player, Android IL2CPP device) |
| [STABILITY.md](docs/STABILITY.md) | Pre-1.0 stability policy |
| [PLUGIN_DEVELOPMENT.md](docs/PLUGIN_DEVELOPMENT.md) | Writing editor plugins |
| [LOCALIZATION_KEYS.md](docs/LOCALIZATION_KEYS.md) | Editor localization keys and parity rules |
| [CONTRIBUTING.md](docs/CONTRIBUTING.md) | Coding rules, concurrency rules, test requirements, wizard template procedure, PR checklist |
| [TROUBLESHOOTING.md](TROUBLESHOOTING.md) | Symptoms, causes and fixes |
| [MIGRATION.md](MIGRATION.md), [BREAKING_CHANGES.md](BREAKING_CHANGES.md) | Version-to-version migration and the breaking-change policy |
| [ADOPTION.md](ADOPTION.md) | Fork-and-own guidance for studios |
| [CHANGELOG.md](CHANGELOG.md) | The changelog of the core and its adapter packages |

License: MIT ([LICENSE](LICENSE)).
