# Nexus Ads LevelPlay Provider

Unity LevelPlay behind the `com.nexus.ads` core: `LevelPlayProvider` is the family's `IAdProvider`
over the Ads Mediation package (`com.unity.services.levelplay` 9.x, namespace
`Unity.Services.LevelPlay`). Nothing in a game references the SDK; the settings asset carries the App
Key and the ad unit ids, `AdsBootstrap` creates the provider when LevelPlay is the selected
mediation, and the simulator runs in the editor and, in a development build, on unlisted devices (a
release build never runs it). Plan and phases:
[issue #8](https://github.com/CevatAYDN/GameContainer/issues/8); changes in the family's
[CHANGELOG](../com.nexus.ads/CHANGELOG.md).

## Install

1. `com.nexus.ads` by git URL at a full 40-character commit hash ([its Install section](../com.nexus.ads/README.md#install)).
2. **Nexus > Ads > Settings** (or **Nexus > Ads > Setup > Create the settings asset**; without `com.nexus.core`,
   **Assets > Create > Nexus > Ads Settings** and the Inspector): select
   LevelPlay, enter the App Key and the ad unit ids on the Release tab, press **Copy from Release** on
   the Test tab, add your phone's advertising id to the device list
   ([where to read it](../com.nexus.ads/README.md#which-build-talks-to-which-sdk)). Prepare Android reads
   the selected mediation from this asset; without it `PrepareCli` exits 2 (`no settings asset`).
3. **Nexus > Ads > Setup > Prepare Android**, twice. The first press adds the Ads Mediation package
   (`com.unity.services.levelplay`, which holds only the C# side) from the Unity registry, this package
   at the commit of `com.nexus.ads` and the dependency resolver (`com.unity.external-dependency-manager`
   from the Unity registry, the one LevelPlay 9.7 installs itself; issue #519) in one Package Manager
   request, unless the project already has a resolver (Google's, which Firebase and the Google Play plugins
   bring, counts; a disabled stub does not, issue #61); the editor reloads (`PrepareCli` exits 3: run it
   again). The second press does the rest of the Android setup; the validator (`android.nativesdk`,
   `android.gradle`, `android.adapter`) stops an Android build that misses a required step:
   - the versions file first: the press writes LevelPlay's current `LevelPlayVersions.json` from its
     server over the project's copy `Assets/LevelPlay/Editor/LevelPlayVersions.json`, as LevelPlay's own
     installer does before it installs (issue #144). When the server cannot be read the log says so and
     the plan uses the files it has: the project's copy when it lists the installed package, the
     package's own `Editor/Json/LevelPlayVersions.json` otherwise;
   - the native SDK declaration `Assets/LevelPlay/Editor/IronSourceSDKDependencies.xml`, the file
     LevelPlay's Network Manager installs, at the version LevelPlay's installer takes: the newest
     `IronSourceSdk` version in that file whose range holds the installed package. With the file read
     on 2026-10-31 that is `com.unity3d.ads-mediation:mediation-sdk` 9.7.0 for packages 9.5.1 and 9.6.0;
     package 9.5.1's own file stops at 9.5.0, and Prepare Android declared 9.5.0 there and 9.6.0 (the
     range's lower bound) for package 9.6.0 before issue #144. A declaration of another version is
     Pending and replaced, and the validator fails until it is: after an upgrade from package 9.5.1 to
     9.6.0 the 9.5.0 declaration stayed and every step read Done (issue #145). Without the declaration
     Gradle fails with `cannot find symbol IronSourceError`;
   - the Unity Ads adapter declaration `Assets/LevelPlay/Editor/ISUnityAdsAdapterDependencies.xml`,
     the newest `adapters.UnityAds` version in the same file whose `ironSourceSdkVersion` range holds the
     native SDK (5.16.0.0, Android `unityads-adapter` 5.15.0, for native SDK 9.7.0; the resolver brings
     `com.unity3d.ads:unity-ads` 4.21.0 with it), replaced like the native SDK when it names another
     version; LevelPlay's Network Manager shows it as a non-removable part of the SDK. Without it the
     build succeeds and every request ends in `509 Mediation No fill` (device run 2026-10-24, issue #16);
   - the custom main Gradle template with `implementation platform('org.jetbrains.kotlin:kotlin-bom:1.8.22')`:
     on Unity 6000.5 mediation-sdk 9.5.0 brought `kotlin-stdlib-jdk7` / `-jdk8` 1.6.0 next to Unity's
     `kotlin-stdlib` 1.8.22 and Gradle stopped on duplicate classes. mediation-sdk 9.7.0 declares
     `kotlin-stdlib` 2.1.21, and in its build on 6000.6.7f1 every Kotlin library resolved to 2.1.21, the
     platform's 1.8.22 constraints included (`ads-device-20261031`); the line stays for a project still
     on 9.5.0;
   - the custom Gradle properties template `Assets/Plugins/Android/gradleTemplate.properties`, copied
     from Unity's: with a custom main template the External Dependency Manager writes
     `android.useAndroidX` / `android.enableJetifier` into it and, when it is missing, reports
     `Resolution Failed` on every resolution and build (issue #49); the validator now checks this
     `gradle.properties` preparation step under `android.gradle` (#396);
   - the resolution into that template (Done when the template names the exact dependencies the two
     declarations hold, `com.unity3d.ads-mediation:mediation-sdk:9.7.0` and
     `com.unity3d.ads-mediation:unityads-adapter:5.15.0` above; a resolver set to write `.aar` files into
     `Assets/Plugins/Android` instead is not recognised yet).

   Other network adapters come from **Ads Mediation > Network Manager**. Proven from a clean project on
   2026-10-24: two presses, an Android build, the SDK reaching LevelPlay's server on a phone; with the
   owner's App Key and the Unity Ads adapter, a rewarded ad paid its reward and an interstitial closed on
   the phone (`docs/RELEASE_GATES.md`). Added by hand instead, this package goes in at the same full
   commit as `com.nexus.ads` (the validator's `manifest.pins` check):
   `"com.nexus.ads.levelplay": "https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads.levelplay#<commit>"`.

The assembly compiles only while the LevelPlay package is installed (`versionDefines` →
`NEXUS_LEVELPLAY`, 9.5.1 or newer); without it the package is inert. Installed below that version, the
provider is compiled out too: the validator fails `provider.compiled` and names both versions (issue #143).

The Ads Mediation package adds the scripting define `LEVELPLAY_DEPENDENCIES_INSTALLED` to the Player
Settings of the selected build target whenever the editor opens outside batch mode without it
(`ServicesCoreDependencyInstaller` in 9.5.1 and 9.6.0, after it checks for `com.unity.services.core`). The define
compiles only LevelPlay's editor code, the **Ads Mediation** menu with its Network Manager included; no
runtime file and none of its build processors read it, so the player is the same with or without it.
Commit it in `ProjectSettings/ProjectSettings.asset` for every build target the editor is opened on:
reverted, it comes back on the next open.

### iOS: the network adapters need `-ObjC` (#435)

LevelPlay finds its network adapters by class name at runtime, so nothing references them and the linker drops
their static archives unless the UnityFramework target links with `-ObjC`. CocoaPods added the flag; the Swift
packages of the External Dependency Manager 2.1 do not, and the symptom is `509 Mediation No fill` on every iOS
request (device log: `Error while getting classFromString: ISUnityAdsAdapter`). The editor assembly
`Nexus.Ads.LevelPlay.Editor` (`LevelPlayIosPostProcess`, an iOS post-process build step) adds `-ObjC` to
UnityFramework's `OTHER_LDFLAGS` once, whatever the resolver, and fails the build if the flag cannot be written. A game that
adds the flag in its own post-process can drop that line when it re-pins. To check a build by hand:
`xcodebuild -target UnityFramework -showBuildSettings | grep OTHER_LDFLAGS` shows `-ObjC`, and
`strings UnityFramework.framework/UnityFramework | grep ISUnityAdsAdapter` finds the adapter. Not yet proven on a device.

## What the provider does

| Core call | LevelPlay |
|---|---|
| `Initialize(config)` | `LevelPlayPrivacySettings.SetCOPPA` from the child-directed / under-age flags; for the child-directed flag `SetMetaData("is_deviceid_optout", "true")` and `SetMetaData("Google_Family_Self_Certified_SDKS", "true")` (Play Families, issue #194); then with test mode `SetMetaData("is_test_suite", "enable")` and `SetAdaptersDebug(true)`, then `LevelPlay.Init(appKey)` once `Application.internetReachability` reports a network (asked every 2 s, logged once as `[Nexus Ads] LevelPlay init waits for a network`; offline the SDK answers Init from its cached response and every load of the session then ends in `509 Mediation No fill`, issue #125); on `OnInitSuccess` one `LevelPlayRewardedAd` and one `LevelPlayInterstitialAd` per configured ad unit |
| `Load(format)` | Creates a replacement after a consumed ad, then `LoadAd()`; `OnAdLoaded` → `Loaded`, `OnAdLoadFailed` → `LoadFailed` with the SDK's code and message |
| `IsReady(format)` | `IsAdReady()` |
| `Show(format, placement)` | `ShowAd(placement)`; `OnAdDisplayed` → `Opened`; a rewarded ad's `OnAdClosed` answers `Closed` after a grace period of 1.5 s unless `OnAdRewarded` arrived (the SDK documents that the reward can fire after the close), an interstitial's answers `Closed` at once; `OnAdDisplayFailed` → `Failed` |
| `ShowBanner`, `HideBanner` | one adaptive `LevelPlayBannerAd` at the top or bottom, `ShowAd` / `HideAd`; another position or placement destroys it and builds a new one (the SDK's banner has no setter for either), and a missing banner unit id logs one warning naming the tab |
| `Dispose()` (the bootstrap's `OnDestroy`) | Leaves static init events, stops network/grace waits, releases owned rewarded/interstitial/banner objects and makes stale callbacks inert (#194, #390) |
| `OpenTestSuite` | `LevelPlay.LaunchTestSuite()` (needs the test suite metadata, which test mode sets) |
| `Revenue` | each ad's `OnAdImpressionDataReady` → `AdRevenue(network, placement, format, revenue, "USD", precision)`, the format taken from the ad object (the SDK's `AdFormat` string is `rewarded_video` on Android) |

Callbacks retain their original ad/show identity (#384). The public result completes once;
the built-in controller also receives a separate earned notification, allowing a delivered
late notification to append a pending receipt after ordinary close or watchdog completion.
The queue preserves earlier unacknowledged rewards and each receipt's caller Context (#413/#414).
Duplicate earning notifications do not recreate an acknowledged receipt. No collection of old
SDK ads is retained. These controlled callback guarantees do not establish that the native SDK
delivers a callback after its handle is destroyed. The owner-approved #384 contract
covers events received by active owners and successfully persisted, with idempotent
game grants; it excludes unreceived native events, failed persistence and process
death before persistence. Closing the framework issue does not certify game acceptance.

Editor/development builds expose `provider.RewardFaults` (#412): delay a received
reward after close, replay it, or deliver A's reward when B opens. The Ads debug
panel and Android `nexus.ads.rewardFault` intent extra use these same controls.
See [provider reward fault testing](../../../docs/ADS_FAULT_TESTING.md) for commands,
evidence boundaries and consumer scenarios. All hook types and entry points are
compiled out of release players.

The controller borrows its provider/consent ports. Bootstrap disposes a separate consent flow
created by its factory, while a directly constructed flow remains its caller's responsibility.

Consent: LevelPlay ships no consent form, and GDPR consent collected by Google UMP or a compatible CMP is
shared with the SDK automatically (SDK 7.7.0+). With `com.google.ads.mobile` and `com.nexus.ads.admob` in
the project, the bootstrap runs Google's consent form (`UmpConsentFlow`) before LevelPlay initializes, and
`PrivacyOptionsRequired` / `ShowPrivacyOptions` come from it (issue #63). The form shown is the message
published for the Google Mobile Ads App ID (Assets > Google Mobile Ads > Settings) under AdMob's Privacy &
messaging; the Android SDK stops the app at launch without that App ID, so the validator fails a build
without one (`android.admob.appid`). The ad settings' **Consent before LevelPlay** names the flow
(`GoogleUmp`, the default; `GameFlow`; `None`): the validator fails a release build whose setting names no
flow that runs (`consent.form`), and the bootstrap starts no ads when the flow it names is not registered;
a flow registered for the other source does not stand in for it (issues #154, #181). A game with another CMP
or its own question sets `GameFlow`, wraps it in an `IConsentFlow` whose answer goes to
`LevelPlayProvider.SetGdprConsent(bool)` (a CCPA opt-out with `SetDoNotSell(true)`), registers it with
`AdsBootstrap.RegisterSharedConsentFlow(ConsentSource.GameFlow, factory)` and then calls
`AdsBootstrap.StartAds()`; the provider's own `IConsentFlow` is a pass-through, which runs only with `None`.

US states (issue #444): with `GoogleUmp` the bootstrap also forwards the sale/sharing opt-out of Google's US-states message to
LevelPlay's `do_not_sell` (`LevelPlayProvider.SetDoNotSell`, the SDK's `SetCCPA`), because Google's SDK reads the answer itself but
ironSource Ads and Unity Ads behind LevelPlay do not. UMP stores the IAB GPP answer in SharedPreferences (Android) /
NSUserDefaults (iOS): `IABGPP_GppSID` and `IABGPP_[SectionID]_String`. `UsPrivacySignal` (`com.nexus.ads`, engine-free) decodes
`SaleOptOut` / `SharingOptOut` of usnat (section 7, versions 1 and 2) and usca (section 8) and, with no such section, the older
`IABUSPrivacy_String`. An opt-out (value 1) sends `true`; a US section with no opt-out sends `false`; no US section, another state
section or a usnat version 3 string gives no GPP decision, and then the `IABUSPrivacy_String` decides if one is stored, else nothing is sent. `false` is sent on purpose (`SetCCPA(false)`) when a US section says no opt-out, so an earlier opt-out is lifted. `UsPrivacySync` applies it when UMP answers (before LevelPlay initializes) and again
whenever the flow raises `Changed` (status update, form, privacy options) with a different answer. With `GameFlow` nothing of this runs:
`GameConsent.Register(..., LevelPlayProvider.ApplyConsent)` keeps sending `SetDoNotSell(!accepted)`. Not run on a device: the iOS read
goes through `PlayerPrefs`, which should be NSUserDefaults' standard domain, and is unconfirmed.

Test ads: LevelPlay publishes no test keys. The Test tab mirrors the Release keys; a development
build requests live SDK ads only on a device in the Test tab's list and that device also has to be
listed in the LevelPlay dashboard (Settings > Test devices) to receive test ads from a chosen
network. The phone's advertising id: [Which build talks to which SDK](../com.nexus.ads/README.md#which-build-talks-to-which-sdk).

## Verification

Compiled and tested against LevelPlay 9.6.0 in the disposable project `Nexus/artifacts/levelplay-20261031/`,
and against the minimum 9.5.1 in `levelplay-20261024/` and `minimums-20261031/` (see `docs/RELEASE_GATES.md`),
with the Android build target: the package's editor platform exists only
when the active build target is Android or iOS; on another target `LevelPlay.Init` does nothing.
EditMode tests (`Tests/Editor/LevelPlayProviderTests.cs`) lock the behaviour before initialization and
the pass-through consent flow. PlayMode tests (`Tests/Runtime/LevelPlayProviderPlayModeTests.cs`) run
over the package's own editor platform and lock the bootstrap registration, the editor SDK's
synchronous init and loads, a reward that arrives after the close paying once, an interstitial close
answering `Closed` at once, revenue carrying the format of the ad that earned it, and Init waiting
until a network is reachable.
