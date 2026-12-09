> **Who this is for:** level 3, wiring real ad and store SDKs behind the services.

# Ad and store adapters

`AdService` and `IapService` carry no SDK dependency. Each talks to one adapter interface, and a
factory creates adapters by provider name. The package ships no adapter: a game registers its real
adapter with the factory and hands the created adapter to the service. The testing kit
(`com.nexus.core.testing`, compiled only for the editor and test builds) holds a test double of each
for tests; nothing in a player simulates a store or an ad (the owner's decision, #162). Every type
below is in `Nexus.Core.Services`.

| Service | Adapter contract | Factory | Test double (testing kit) |
|---|---|---|---|
| `AdService` (`IAdService`) | `IAdNetworkAdapter`: `Initialize(Action)`, `IsInterstitialReady`, `ShowInterstitial`, `IsRewardedReady`, `ShowRewarded`, `ShowBanner`, `HideBanner`; optional `IAdOutcomeAdapter`, `IAdReadinessAdapter`, `IAdConsentAdapter` | `AdAdapterFactory` (`IAdAdapterFactory`): `RegisterProvider(name, Func<IAdNetworkAdapter>)`, `CreateAdapter(name)` | `MockAdNetworkAdapter` (implements every capability); a test passes it to `SetNetworkAdapter` |
| `IapService` (`IIapService`) | `IIapStoreAdapter`: `Initialize(List<ProductDefinition>, Action<bool>)`, `Purchase`, `Restore`, `IsOwned`; optional `IIapOutcomeAdapter`, `IIapStoreInfoAdapter`, `IIapUnrequestedPurchaseAdapter` | `IapAdapterFactory` (`IIapAdapterFactory`) | `MockIapStoreAdapter` (implements every capability); a test passes it to `SetStoreAdapter` |

Provider names are case-insensitive. `CreateAdapter` returns `null` and logs a warning for an
unknown name, and `null` with an error when the creator throws.

## Wiring in a lifecycle

Bind the services and factories in `OnConfigure`, then select the adapter once the context is
built. `AdService.SetNetworkAdapter` calls the adapter's `Initialize` itself (outside the service
lock, because SDKs may call back synchronously); `IapService.SetStoreAdapter` does the same with
the registered product catalog. Both dispose an `IDisposable` adapter they replace (setting the same
adapter again only restarts it) and ignore a replaced adapter's late initialize callback. The lifecycle below is a component on the Root's GameObject:
`Root` registers every `IContextLifecycle` component there and exposes the context it built as
`Root.Context`.

```csharp
using System.Threading;
using System.Threading.Tasks;
using Nexus.Core;
using Nexus.Core.Services;
using Nexus.Iap.Unity;   // com.nexus.iap.unity
using UnityEngine;

[RequireComponent(typeof(Root))]
public sealed class MonetizationLifecycle : MonoBehaviour, IContextLifecycle
{
    // Set before OnInitializeAsync (CANONICAL-PATTERNS, "Canonical Context Lifecycle").
    [Inject] public IAdAdapterFactory AdFactory { get; set; }
    [Inject] public IAdService Ads { get; set; }
    [Inject] public IIapAdapterFactory StoreFactory { get; set; }
    [Inject] public IIapService Iap { get; set; }

    public void OnConfigure(IContextBuilder builder)
    {
        builder.BindService<IAdService, AdService>();
        builder.BindService<IIapService, IapService>();
        // Bind under the interface: BindInstance(new AdAdapterFactory()) would register the concrete type only.
        builder.BindInstance<IAdAdapterFactory>(new AdAdapterFactory());
        builder.BindInstance<IIapAdapterFactory>(new IapAdapterFactory());
    }

    public ValueTask OnInitializeAsync(CancellationToken ct) => default;

    public ValueTask OnStartAsync(CancellationToken ct)
    {
        AdFactory.RegisterProvider("mynetwork", () => new MyAdNetworkAdapter());   // your class, see "Writing an adapter"
        Ads.SetNetworkAdapter(AdFactory.CreateAdapter(AdProviderName));

        UnityIapAdapter.Register(StoreFactory);   // provider name UnityIapAdapter.ProviderName ("unity")
        Iap.RegisterProducts(new ProductDefinition { Id = "remove_ads", Type = ProductType.NonConsumable });
        Iap.SetStoreAdapter(StoreFactory.CreateAdapter(StoreProviderName));
        return default;
    }

    public void OnDispose() { }

    // The same providers in every build: the editor and development players go through the real adapters too.
    private const string AdProviderName = "mynetwork", StoreProviderName = UnityIapAdapter.ProviderName;
}
```

Without an adapter `IapService` answers `store_unavailable` (`Purchase`: `Unavailable`), restores
nothing, owns nothing and reports `IsStoreAvailable` false, and `AdService` reports no ad available,
closes an interstitial at once and grants no reward. Each such call logs a warning that names the
missing adapter. The editor and development players answer the same as a release player (#162): to
try a purchase in the editor, set the real adapter (`com.nexus.iap.unity`), whose Unity IAP uses its
own editor store there (`FakeAppStore`, the default store of the editor platform in Unity IAP 5.4.4);
on a device, use the store's test accounts (Google Play license testers, App Store sandbox).

That editor store opens a Buy/Cancel dialog for every purchase and waits for a click (issue #267):
Unity IAP 5.4.4 starts it in `FakeStoreUIMode.StandardUser` unless the project defines
`IAP_FAKE_STORE_DEFAULT` or `IAP_FAKE_STORE_DEVELOPER_USER` (`StoreFactory.InstantiateFakeStore`,
`Runtime/Stores/Core/Store/StoreFactory.cs:168-178` in `com.unity.purchasing`). In a batchmode test
nobody clicks: the purchase stays pending, and disposing the context completes it as `Unavailable`
(`UnityIapAdapter.Dispose`, #118). A test therefore buys through `MockIapStoreAdapter` from
`com.nexus.core.testing`, passed to `IIapService.SetStoreAdapter`, also when it boots the game's real
context; `SetStoreAdapter` disposes the `UnityIapAdapter` it replaces. A project that wants no dialog
in the editor at all can define `IAP_FAKE_STORE_DEFAULT`: by the same source the editor store then
answers every purchase with success without a dialog. That define was read from Unity IAP's source,
not run here.

## Capabilities a game relies on

The base contracts answer with booleans. The services expose what a shipped game asks for,
and degrade predictably when an adapter lacks the capability:

| Service member | With the capability | Without it |
|---|---|---|
| `IAdService.RequestReward(placement, Action<AdOutcome>)` | `IAdOutcomeAdapter.RequestReward` reports `Rewarded`, `Closed`, `NotReady` or `Failed` | `NotReady` when `IsRewardedReady` is false (the adapter is not called); otherwise the bool result maps to `Rewarded` / `Closed` |
| `IAdService.ReadyChanged` | forwarded from `IAdReadinessAdapter.ReadyChanged`; also raised once when `AdService`'s own interstitial cooldown ends, if an `ITickService` is bound (issue #99) | raised once when the adapter's `Initialize` completes, and at the end of the interstitial cooldown as on the left |
| `IAdService.PrivacyOptionsRequired`, `ShowPrivacyOptions(onClosed)` | `IAdConsentAdapter` (the adapter owns the consent flow, for example Google UMP) | `false`; `onClosed` runs immediately |
| `IIapService.Purchase(productId, Action<PurchaseOutcome>)` | `IIapOutcomeAdapter.PurchaseWithOutcome` reports `Purchased`, `Cancelled`, `Pending`, `Failed` or `Unavailable` | bool result maps to `Purchased`; `store_unavailable` / `not_initialized` to `Unavailable`; anything else to `Failed` |
| `IIapService.GetLocalizedPrice(productId)` | `IIapStoreInfoAdapter.GetLocalizedPrice` (the store's string) | the catalog's `ProductDefinition.PriceString` when the game set one, else null (no default price, #163) |
| `IIapService.IsStoreAvailable`, `StoreChanged` | `IIapStoreInfoAdapter.IsAvailable` / `Changed` | available once the adapter's `Initialize` answered true (without an adapter, or after a false answer, never; #183); `StoreChanged` only when a start ends |
| `IIapService.IsStoreStarting` | the service tracks it for every adapter: true from `SetStoreAdapter` until `Initialize` answers; `StoreChanged` fires when a start still running at the call's return ends; the same adapter set again meanwhile is not started again (#467) | same |
| `IIapService.GetOwnership(productId)` | `Owned` when `IsOwned`; otherwise `NotOwned` once `IIapStoreInfoAdapter.OwnershipKnown` is true, else `Unknown` (#183) | `Owned` when `IsOwned`; otherwise `NotOwned` once `Initialize` answered true, else `Unknown`. Without an adapter, `Unknown` |

`MonetizationContractTests` (EditMode) lock every row of this table against the testing kit's
doubles and bool-only adapters; the event at the end of the cooldown is harness check D4b.

`RequestRewardAsync(placement, ct)` and `PurchaseAsync(productId, ct)` (`MonetizationAsyncExtensions`) are the
same two calls as tasks an `IAsyncCommand` awaits; a callback would arrive after a pooled command has
returned and its `[Inject]` members have been cleared. Cancelling stops the wait, not the ad or the store:
a reward or a purchase that completes afterwards is logged as a warning and not handed to the caller, so
grant a non-consumable from `IsProductOwned`. `MonetizationAsyncTests` (EditMode) lock them.

## The ad package family (recommended for ads)

`com.nexus.ads` with `com.nexus.ads.bridge.nexus` replaces a hand-written ad adapter: the bridge is
the `IAdNetworkAdapter` (with every capability) over the family's controller, and the mediation SDK
sits behind the family's provider packages. The editor runs the family's simulator, a development
build runs the real SDK with the **Test** tab (test mode and the test device list; an unlisted device
gets the simulator; a release build never does), a release build runs the **Release** tab. The provider is never chosen by a
`#if` in game code: the settings asset and `ProviderGate` decide. See the
[ads package README](../../com.nexus.ads/README.md) and the
[bridge README](../../com.nexus.ads.bridge.nexus/README.md); the lifecycle above becomes
`NexusAdsBridge.Connect(ads, adFactory, iap, "remove_ads")` in `OnStartAsync` and loses its
`AdProviderName`. The store keeps its real adapter in every build, as above. AdMob is the family's `Nexus.Ads.AdMob` provider in
`com.nexus.ads.admob`; the legacy `AdMobAdapter` behind `AdService` was removed (issue #14), and a game
still on it moves with the family's [MIGRATION.md](../../com.nexus.ads/MIGRATION.md).

## Shipped adapters

One optional package in this repository implements the full store contract (base adapter plus every
capability) against a real SDK. It compiles only while its SDK package is installed
(`versionDefines` in the assembly definition), so installing it without the SDK is inert. With the SDK
installed below the expression the adapter is compiled out as well; the core's `VersionDefineGuard` then logs an
error after each compile and stops the player build, naming both versions (issue #143). Ads go
through the ad family (above).

The define `NEXUS_UNITY_IAP` exists only inside the adapter assembly, as the ad family's `NEXUS_ADMOB`
and `NEXUS_LEVELPLAY` exist only inside its provider assemblies. In game code `#if NEXUS_ADMOB` is always false and silently removes what it guards from every build,
release included. Game code that must compile without the SDK declares its own define: the same
`versionDefines` entry in the game's assembly definition, or a scripting define in Player
Settings when the code lives in `Assembly-CSharp`.

| Package | SDK | Provider name | Install |
|---|---|---|---|
| `com.nexus.iap.unity` ([README](../../com.nexus.iap.unity/README.md)) | Unity IAP 5 (`com.unity.purchasing`, declared dependency) | `unity` | git URL `?path=/Nexus/Packages/com.nexus.iap.unity#<commit>` |

```csharp
UnityIapAdapter.Register(iapFactory);
iapService.SetStoreAdapter(iapFactory.CreateAdapter(UnityIapAdapter.ProviderName));
```

It was ported from the first shipped Nexus game and is verified by compiling against the real SDK
package in a disposable project and by tests of its behaviour before initialization and of a
confirmed purchase through a store plugged into Unity IAP (Unity IAP 5.4.4 in
`Nexus/artifacts/iap-20261028/` and `iap-20261031/`, 5.5.0 in `iap-20261105/`; see the repository's `docs/RELEASE_GATES.md`). Gigawatt runs it in its signed Android IL2CPP release build; a price, a
purchase and a restore against Google Play are the open item.

Adapter warnings (an ad that did not load, a store that is not reachable, products not fetched)
go through `NexusLog.WarnAlways`, so they reach the player log (logcat on Android) in release
builds too. `LoggerService` drops `Log` and `LogWarning` there; errors and exceptions always pass.

## Writing an adapter

An adapter translates the SDK's callbacks into the contract. Keep SDK types inside the adapter so
the game code and tests depend only on `IAdService` / `IIapService`. Three rules the services rely on:

- `IAdNetworkAdapter.Initialize` must call `onInitialized` exactly once when ads can be requested;
  until then `AdService` reports nothing available.
- `ShowRewarded` must call `onCompleted(true)` only when the SDK granted the reward, and
  `onCompleted(false)` on every other outcome (closed early, failed, no fill), or the game pays twice
  or never.
- An SDK may call back on a worker thread: the Google Mobile Ads plugin invokes its User Messaging
  Platform listeners on the Android UI thread. Continue on the Unity main thread before touching
  Unity or the game's handlers: capture Unity's `SynchronizationContext` in `Initialize`, post every
  callback to it, and log each step through `NexusLog.WarnAlways`. An SDK may also queue its callbacks
  behind an object it creates later: with `MobileAds.RaiseAdEventsOnUnityMainThread` on, Google Mobile
  Ads queues the consent callbacks in `MobileAdsEventExecutor`, created by `MobileAds.Initialize`, so the
  executor must exist before the consent request. The family's `AdMobProvider` and `UmpConsentFlow`
  leave that switch off and post each callback to the main thread themselves.

`MonetizationServiceTests` (EditMode) lock the answers without an adapter in the editor (no ad, no
reward, `store_unavailable`, nothing owned, one warning per call); before #162 the editor simulated
them.

## Where the capabilities come from

Gigawatt, the first game built on Nexus, first shipped its own `IRewardedAds` / `IGameStore`
with simulated and real AdMob / Unity IAP implementations instead of `AdService` and `IapService`.
It needed a consent step before the SDK starts (Google User Messaging Platform; EEA/UK) with a
privacy-options entry in the menu, a readiness event instead of polling, structured outcomes
instead of booleans, and the store's localized prices with a change event. The capability
interfaces above carry exactly that contract, and the Unity IAP adapter is a port of its store. Its ads
now come from the ad family through the bridge, which keeps `AdService` as the game's API.
