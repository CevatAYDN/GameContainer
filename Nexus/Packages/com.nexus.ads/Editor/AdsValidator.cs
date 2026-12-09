using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using Nexus.Ads.Unity;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: InternalsVisibleTo("com.nexus.ads.editor.tests")]

namespace Nexus.Ads.Editor
{
    public enum CheckResult { Pass, Warn, Fail }

    [Serializable]
    public sealed class AdsCheck
    {
        public string id;
        public string result;
        public string message;
        public string fix;

        public AdsCheck(string id, CheckResult result, string message, string fix = null)
        {
            this.id = id;
            this.result = result.ToString().ToLowerInvariant();
            this.message = message;
            this.fix = fix ?? "";
        }

        public CheckResult Result => result == "fail" ? CheckResult.Fail : result == "warn" ? CheckResult.Warn : CheckResult.Pass;
    }

    /// <summary>The machine-readable result of one validation; written by <see cref="AdsValidator.RunCli"/> as JSON.</summary>
    [Serializable]
    public sealed class AdsValidationReport
    {
        public string tab;
        public string platform;
        public string mediation;
        public string status;
        public bool adFreeRelease;
        public List<AdsCheck> checks = new List<AdsCheck>();
        public int pass;
        public int warn;
        public int fail;
        public string outcome;

        public bool Passed => fail == 0;

        public void Add(AdsCheck check)
        {
            checks.Add(check);
            switch (check.Result)
            {
                case CheckResult.Fail: fail++; break;
                case CheckResult.Warn: warn++; break;
                default: pass++; break;
            }
            outcome = fail > 0 ? "fail" : warn > 0 ? "warn" : "pass";
        }

        public string Summary()
        {
            var lines = new List<string> { "[Nexus Ads] " + tab + " tab, " + platform + ", " + mediation + " (" + status + "): " + outcome + " — " + pass + " pass, " + warn + " warn, " + fail + " fail" };
            foreach (var c in checks)
                if (c.Result != CheckResult.Pass) lines.Add("  " + c.result.ToUpperInvariant() + " " + c.id + ": " + c.message + (c.fix.Length > 0 ? " Fix: " + c.fix : ""));
            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Every check the setup promises, as a pure function over the settings, a tab, a platform and a
    /// <see cref="IProjectProbe"/>. The Ads tabs, the Status list, <see cref="RunCli"/> and the pre-build hook
    /// all call <see cref="Validate"/>; none of them has a rule of its own. Check ids are stable and
    /// listed in the package README; the register's "Validator" cells name them.
    /// </summary>
    public static class AdsValidator
    {
        public enum Tab { Test, Release }

        // field: the setting that decides the platform's flow (Consent, or AndroidConsent / IosConsent when not Shared; issue #431)
        private static string ConsentFix(string field) => "install com.google.ads.mobile and com.nexus.ads.admob and set " + field + " to GoogleUmp, or draw the consent screen yourself with GameConsent.Register(texts, version, LevelPlayProvider.ApplyConsent) (no AdMob account; the shared GameFlow), or wrap your own consent platform in an IConsentFlow "
            + "(which forwards the answer with LevelPlayProvider.SetGdprConsent), register it with AdsBootstrap.RegisterSharedConsentFlow(ConsentSource.GameFlow, ...) before StartAds() and set " + field + " to GameFlow.";

        // A release build fails without a consent flow before LevelPlay; a development build warns (the owner's decision of 2026-10-31, #154).
        private static AdsCheck ConsentCheck(ConsentSource source, string field, bool googleConsent, bool release)
        {
            var missing = release ? CheckResult.Fail : CheckResult.Warn;
            switch (source)
            {
                case ConsentSource.GameFlow:
                    return new AdsCheck("consent.form", CheckResult.Pass, "the game's own consent flow runs before LevelPlay starts (" + field + ": GameFlow); the bootstrap starts no ads until it is registered with AdsBootstrap.RegisterSharedConsentFlow");
                case ConsentSource.None:
                    // only the flow the settings name runs (issue #181): with None, Google's form does not run even when its packages are in
                    return new AdsCheck("consent.form", missing, "no consent flow runs before LevelPlay starts (" + field + ": None; LevelPlay ships no form); players in the EEA, the UK and Switzerland need one from a certified consent platform.",
                        googleConsent ? "com.google.ads.mobile and com.nexus.ads.admob are in the project: set " + field + " to GoogleUmp to run Google's form." : ConsentFix(field));
                default:
                    return googleConsent
                        ? new AdsCheck("consent.form", CheckResult.Pass, "Google's consent form (UMP) runs before LevelPlay starts; LevelPlay reads the consent UMP stores")
                        : new AdsCheck("consent.form", missing, "the settings name Google's consent form (UMP) before LevelPlay, but com.google.ads.mobile and com.nexus.ads.admob are not both in the project, so the bootstrap would start no ads.", ConsentFix(field));
            }
        }

        public static AdsValidationReport Validate(AdsSettings settings, Tab tab, AdPlatform platform, IProjectProbe probe, PlatformCatalog catalog, bool inBuild = true)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (probe == null) throw new ArgumentNullException(nameof(probe));
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            var kind = settings.SelectedMediation;
            bool release = tab == Tab.Release;
            // an ad-free release starts no SDK: the checks of a running mediation pass, those of what ships in the build still apply (issue #179)
            bool adFree = release && settings.AdFreeRelease;
            var report = new AdsValidationReport { tab = tab.ToString(), platform = platform.ToString(), mediation = kind.ToString(), adFreeRelease = settings.AdFreeRelease };

            // one mediation per build
            var installedMediations = new List<AdProviderKind>();
            foreach (var k in new[] { AdProviderKind.LevelPlay, AdProviderKind.Max }) if (probe.SdkInstalled(k)) installedMediations.Add(k);
            bool conflict = installedMediations.Count > 1;
            report.Add(conflict
                ? new AdsCheck("mediation.single", CheckResult.Fail, "two mediation SDKs are in the project (" + string.Join(", ", installedMediations) + "); one build carries one mediation.", "remove the SDK of the mediation that is not selected (LevelPlay and MAX bring the same network adapters in different versions).")
                : new AdsCheck("mediation.single", CheckResult.Pass, installedMediations.Count == 0 ? "no mediation SDK in the project" : installedMediations[0] + " is the only mediation SDK"));

            // the Google Mobile Ads SDK next to another mediation: only the selected provider starts, yet the SDK ships in the build;
            // with com.nexus.ads.admob it brings Google's consent form, which the bootstrap runs before the mediation (issue #63)
            bool googleSdk = probe.SdkInstalled(AdProviderKind.AdMob);
            bool googleConsent = googleSdk && probe.ProviderPackageInstalled(AdProviderKind.AdMob);
            if (kind == AdProviderKind.LevelPlay || kind == AdProviderKind.Max)
                report.Add(!googleSdk ? new AdsCheck("mediation.admob", CheckResult.Pass, "no Google Mobile Ads SDK next to " + kind)
                    : googleConsent ? new AdsCheck("mediation.admob", CheckResult.Pass, "Google Mobile Ads and com.nexus.ads.admob are in the project for Google's consent form (UMP), which runs before " + kind + " starts; the AdMob provider itself never starts")
                    : new AdsCheck("mediation.admob", CheckResult.Warn, "the Google Mobile Ads SDK is in the project while " + kind + " is selected; the AdMob provider never starts (only the selected mediation does), but the SDK ships in the build.", "add com.nexus.ads.admob when Google's consent form (UMP) should run before " + kind + "; keep com.google.ads.mobile when a network adapter needs it; remove it otherwise."));

            // LevelPlay ships no consent form (issue #63); the settings name the flow that runs before it (issue #154)
            if (kind == AdProviderKind.LevelPlay)
                report.Add(adFree ? new AdsCheck("consent.form", CheckResult.Pass, "ad-free release: LevelPlay never starts, so no consent flow runs before it")
                    : ConsentCheck(settings.ConsentFor(platform), settings.ConsentFieldFor(platform), googleConsent, release));

            // a package below the provider asmdef's versionDefines expression compiles the provider out, and nothing else says so (issue #143)
            string compiledOut = kind == AdProviderKind.None ? null : probe.ProviderCompiledOut(kind);
            const string compiledOutFix = "move the package to a version the expression holds, or pin the Nexus ad packages at a commit whose expression the installed version meets.";
            if (kind != AdProviderKind.None)
                report.Add(adFree ? new AdsCheck("provider.compiled", CheckResult.Pass, "ad-free release: the " + kind + " provider never starts")
                    : compiledOut != null
                    ? new AdsCheck("provider.compiled", CheckResult.Fail, compiledOut + "; no build runs " + kind + " ads.", compiledOutFix)
                    : new AdsCheck("provider.compiled", CheckResult.Pass, probe.ProviderPackageInstalled(kind) ? "the " + kind + " provider is compiled" : "the " + kind + " provider is not in the project or its SDK is not; mediation.status says what runs"));

            // status from the single resolver
            bool sdk = probe.SdkInstalled(kind) && probe.ProviderPackageInstalled(kind);
            var status = ProviderStatusResolver.Resolve(settings, kind, platform, sdk, conflict);
            report.status = status.Status.ToString();

            if (kind == AdProviderKind.None)
            {
                report.Add(release && !settings.AdFreeRelease
                    ? new AdsCheck("mediation.selected", CheckResult.Fail, "no mediation is selected and this is not an ad-free release.", "select a mediation in the settings asset (Nexus > Ads > Settings), or tick Ad-free release on purpose.")
                    : new AdsCheck("mediation.selected", CheckResult.Pass, release ? "ad-free release, on purpose" : "no mediation selected; the simulator runs"));
            }
            else if (release)
            {
                if (adFree)
                    report.Add(new AdsCheck("mediation.status", CheckResult.Pass, "ad-free release on purpose; " + kind + " is " + status + " and is not embedded"));
                else if (status.Status == ProviderStatus.Active)
                    report.Add(new AdsCheck("mediation.status", CheckResult.Pass, kind + " is Active on " + platform));
                else
                    report.Add(new AdsCheck("mediation.status", CheckResult.Fail, kind + " is " + (compiledOut != null ? status.Status + " (its provider is compiled out, see provider.compiled)" : status.ToString()) + "; a release build would ship without ads.", status.Status == ProviderStatus.NotInstalled ? (compiledOut != null ? "provider.compiled: " + compiledOutFix : "install the SDK and the provider package (Nexus > Ads > Setup).") : "fill the Release tab: " + string.Join(", ", status.Missing) + "."));
            }
            else
            {
                report.Add(status.Status == ProviderStatus.NotInstalled
                    ? new AdsCheck("mediation.status", CheckResult.Warn, kind + " is NotInstalled; the editor runs the simulator, a development build runs the simulator on a device that is not listed and no ads on a listed one.", compiledOut != null ? "provider.compiled: " + compiledOutFix : "install the SDK and the provider package (Nexus > Ads > Setup).")
                    : new AdsCheck("mediation.status", CheckResult.Pass, kind + " is " + status.Status + " on " + platform));
            }

            if (kind != AdProviderKind.None)
            {
                CheckKeys(settings, kind, platform, release, catalog, report);
                CheckSdk(settings, kind, platform, release, probe, catalog, report, inBuild);
            }
            CheckChildren(settings, kind, probe, catalog, report);
            CheckProject(settings, kind, release, probe, report);
            if (platform == AdPlatform.Android) CheckAndroidPlay(settings, release, probe, report);
            return report;
        }

        /// <summary>
        /// Play's target API floor for new apps and updates: API 36 from 2026-08-31, extended to 2026-11-01
        /// (https://developer.android.com/google/play/requirements/target-sdk, read 2026-10-31; issue #194).
        /// </summary>
        public const int PlayTargetApiFloor = 36;

        // Play's own rules for an Android build: the target API floor, and the advertising-id permission (issue #194).
        private static void CheckAndroidPlay(AdsSettings settings, bool release, IProjectProbe probe, AdsValidationReport report)
        {
            int target = probe.AndroidTargetSdk;
            if (target >= PlayTargetApiFloor)
                report.Add(new AdsCheck("android.targetapi", CheckResult.Pass, "target API " + target + " meets Play's floor of " + PlayTargetApiFloor));
            else
                report.Add(new AdsCheck("android.targetapi", release ? CheckResult.Fail : CheckResult.Warn,
                    (target > 0 ? "target API " + target : "the target API is Automatic and the Android SDK the editor uses has no platform") + "; Google Play refuses new apps and updates below API " + PlayTargetApiFloor + ".",
                    "set Player Settings > Other Settings > Target API Level to API " + PlayTargetApiFloor + " or higher; Automatic builds with the highest platform of the Android SDK in Preferences > External Tools, so install platform " + PlayTargetApiFloor + " there."));

            // Play Families: an app for children must not request AD_ID, which the ad SDKs add on merge; only a custom manifest
            // can remove it, and only that manifest can be read before a build
            const string adId = "com.google.android.gms.permission.AD_ID";
            string manifest = probe.CustomAndroidManifest;
            if (settings.ChildDirected)
                report.Add(RemovesPermission(manifest, adId)
                    ? new AdsCheck("android.adid", CheckResult.Pass, "child-directed: the custom AndroidManifest.xml removes " + adId)
                    : new AdsCheck("android.adid", CheckResult.Fail, "child-directed app without a custom AndroidManifest.xml that removes " + adId + "; the ad SDKs add the permission on merge, and Play's Families policy forbids it in an app for children.",
                        "add <uses-permission android:name=\"" + adId + "\" tools:node=\"remove\"/> (with xmlns:tools=\"http://schemas.android.com/tools\" on <manifest>) to Assets/Plugins/Android/AndroidManifest.xml."));
            else if (target >= 33 && manifest != null && manifest.IndexOf(adId, StringComparison.Ordinal) < 0)
                report.Add(new AdsCheck("android.adid", CheckResult.Warn, "target API " + target + " with a custom AndroidManifest.xml that does not declare " + adId + "; the SDKs' own manifests usually add it on merge, which this check cannot see before a build.", "add <uses-permission android:name=\"" + adId + "\"/> to Assets/Plugins/Android/AndroidManifest.xml, and declare the advertising id in Play Console."));
            else
                report.Add(new AdsCheck("android.adid", CheckResult.Pass, target >= 33 ? "AD_ID: no custom manifest without the permission (the merged manifest is checked by the SDKs on build)" : "target API below 33"));
        }

        // Only a real manifest child with the Android/tools namespaces can remove a permission.
        internal static bool RemovesPermission(string manifest, string permission)
        {
            if (manifest == null) return false;
            try
            {
                using var reader = XmlReader.Create(new StringReader(manifest),
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var root = XDocument.Load(reader).Root;
                if (root == null || root.Name != "manifest") return false;
                XNamespace android = "http://schemas.android.com/apk/res/android";
                XNamespace tools = "http://schemas.android.com/tools";
                bool removed = false;
                foreach (var element in root.Elements("uses-permission"))
                {
                    if ((string)element.Attribute(android + "name") != permission) continue;
                    if ((string)element.Attribute(tools + "node") != "remove" || element.Attribute(tools + "selector") != null)
                        return false;
                    removed = true;
                }
                return removed;
            }
            catch (XmlException) { return false; }
        }

        private static void CheckKeys(AdsSettings settings, AdProviderKind kind, AdPlatform platform, bool release, PlatformCatalog catalog, AdsValidationReport report)
        {
            if (release && settings.AdFreeRelease)
            {
                report.Add(new AdsCheck("keys.release.missing", CheckResult.Pass, "ad-free release: no SDK starts, so the Release tab's keys are not needed"));
                return;
            }
            var tab = release ? settings.Release : settings.Test;
            var missing = settings.MissingFields(kind, platform, tab);
            string tabName = release ? "Release" : "Test";
            if (missing.Count > 0)
            {
                bool fatal = release || kind == AdProviderKind.AdMob;
                report.Add(new AdsCheck("keys." + tabName.ToLowerInvariant() + ".missing", fatal ? CheckResult.Fail : CheckResult.Warn,
                    tabName + " tab, " + platform + ": " + string.Join(", ", missing) + " missing" + (fatal ? "." : "; the SDK cannot start, so a development build on a listed device shows no ads."),
                    kind == AdProviderKind.AdMob && !release ? "press Reset to official test data on the Test tab." : release ? "enter the account's keys on the Release tab." : "press Copy from Release on the Test tab once the Release tab is filled."));
            }
            else report.Add(new AdsCheck("keys." + tabName.ToLowerInvariant() + ".missing", CheckResult.Pass, tabName + " tab, " + platform + ": every required field is filled"));

            var keys = tab.For(kind).For(platform);
            if (release)
            {
                bool testData = kind == AdProviderKind.AdMob && (AdMobSampleIds.IsSample(keys.AppKey) || AdMobSampleIds.IsSample(keys.RewardedUnitId) || AdMobSampleIds.IsSample(keys.InterstitialUnitId) || AdMobSampleIds.IsSample(keys.BannerUnitId));
                report.Add(testData
                    ? new AdsCheck("keys.release.testdata", CheckResult.Fail, "Release tab, " + platform + ": Google's sample ids are on the Release tab; a release with them earns nothing.", "replace them with the account's ids from admob.google.com.")
                    : new AdsCheck("keys.release.testdata", CheckResult.Pass, "Release tab carries no test data"));
                return;
            }

            if (kind == AdProviderKind.AdMob)
            {
                var sample = catalog.SampleAdMobKeys(platform);
                var differs = new List<string>();
                if (keys.AppKey.Trim() != sample.AppKey) differs.Add("App ID");
                if (settings.Uses(AdFormat.Rewarded) && keys.RewardedUnitId.Trim() != sample.RewardedUnitId) differs.Add("rewarded unit id");
                if (settings.Uses(AdFormat.Interstitial) && keys.InterstitialUnitId.Trim() != sample.InterstitialUnitId) differs.Add("interstitial unit id");
                if (settings.Uses(AdFormat.Banner) && keys.BannerUnitId.Trim() != sample.BannerUnitId) differs.Add("banner unit id");
                report.Add(differs.Count > 0
                    ? new AdsCheck("keys.test.official", CheckResult.Fail, "Test tab, " + platform + ": " + string.Join(", ", differs) + " differ from Google's published sample ids.", "press Reset to official test data; AdMob test ads come only from the sample ids.")
                    : new AdsCheck("keys.test.official", CheckResult.Pass, "Test tab holds Google's sample ids"));
            }
            else
            {
                var live = settings.Release.For(kind).For(platform);
                bool releaseComplete = settings.MissingFields(kind, platform, settings.Release).Count == 0;
                bool mirrors = keys.AppKey.Trim() == live.AppKey.Trim() && keys.RewardedUnitId.Trim() == live.RewardedUnitId.Trim() && keys.InterstitialUnitId.Trim() == live.InterstitialUnitId.Trim() && keys.BannerUnitId.Trim() == live.BannerUnitId.Trim();
                if (releaseComplete && !mirrors)
                    report.Add(new AdsCheck("keys.test.mirror", CheckResult.Fail, "Test tab, " + platform + ": " + kind + " publishes no test keys, so the Test tab must equal the Release tab (test mode and the device list make them test ads).", "press Copy from Release on the Test tab."));
                else
                    report.Add(new AdsCheck("keys.test.mirror", CheckResult.Pass, releaseComplete ? "Test tab mirrors the Release tab" : "Release tab not filled yet; nothing to mirror"));
                report.Add(settings.TestDeviceIds.Count == 0
                    ? new AdsCheck("devices.empty", CheckResult.Warn, "the test device list is empty: every development build runs the simulator.", "add the phone's id (the debug panel shows it: Android's advertising id, on iOS the Nexus test-device id, which is not the IDFA) to the Test tab's device list.")
                    : new AdsCheck("devices.empty", CheckResult.Pass, settings.TestDeviceIds.Count + " test device(s)"));
            }
        }

        private static void AddPlanCheck(AdsValidationReport report, List<SetupStep> plan, string id, string[] stepIds, string consequence)
        {
            var steps = plan.FindAll(s => Array.IndexOf(stepIds, s.id) >= 0);
            if (steps.Count == 0) return;
            var open = steps.FindAll(s => s.status != SetupStatus.Done);
            report.Add(open.Count == 0
                ? new AdsCheck(id, CheckResult.Pass, string.Join("; ", steps.ConvertAll(s => s.what + ": " + s.how)))
                : new AdsCheck(id, CheckResult.Fail, "Android: " + string.Join("; ", open.ConvertAll(s => s.what)) + " missing; " + consequence + ".", "press Prepare Android in Nexus > Ads > Setup, or run AndroidSetup.PrepareCli."));
        }

        /// <summary>Outside a player build the tracked GMA asset is blank by design; the build writes the tab's App ID (from NexusAdsIds.local.json) into it. Blank in the tab too means the json is missing.</summary>
        internal const string LevelPlayGoogleAdapterFile = "Assets/LevelPlay/Editor/ISAdMobAdapterDependencies.xml";
        internal const string GoogleMobileAdsSettingsFile = "Assets/GoogleMobileAds/Resources/GoogleMobileAdsSettings.asset";
        // Unity's Android changelog of the adapter: 5.10.0 "Migrated to Google Ads Next Gen SDK"; 5.9.0 and earlier use play-services-ads.
        private static readonly Version FirstNextGenGoogleAdapter = new Version(5, 10, 0);

        // Google Mobile Ads (11.7.0) keeps one Android SDK and excludes the other from every Gradle configuration: its default,
        // Standard, applies legacy_gma_exclusions.gradle (no ads-mobile-sdk); NextGen applies next_gen_exclusions.gradle (no
        // play-services-ads). An adapter built on the excluded SDK throws NoClassDefFoundError at LevelPlay's start (#462).
        private static AdsCheck GoogleAdapterCheck(IProjectProbe probe)
        {
            var spec = System.Text.RegularExpressions.Regex.Match(probe.ProjectFileText(LevelPlayGoogleAdapterFile) ?? "", @"spec=""com\.unity3d\.ads-mediation:admob-adapter:(\d+(?:\.\d+){1,3})");
            if (!spec.Success || !Version.TryParse(spec.Groups[1].Value, out var adapter)) return null;
            string gma = probe.ProjectFileText(GoogleMobileAdsSettingsFile) ?? "";
            bool nextGen = System.Text.RegularExpressions.Regex.IsMatch(gma, @"overrideDefaultGmaAndroidSdk:\s*1\b")
                && System.Text.RegularExpressions.Regex.IsMatch(gma, @"selectedGmaAndroidSdk:\s*1\b");
            bool adapterNextGen = adapter >= FirstNextGenGoogleAdapter;
            string version = spec.Groups[1].Value;
            string kept = nextGen ? "its NextGen Android SDK (ads-mobile-sdk)" : "its Standard Android SDK (play-services-ads, the plugin's default)";
            if (adapterNextGen == nextGen)
                return new AdsCheck("android.admob.adapter", CheckResult.Pass, "LevelPlay's Google adapter " + version + " is built on the SDK Google Mobile Ads keeps, " + kept);
            return new AdsCheck("android.admob.adapter", CheckResult.Fail,
                "LevelPlay's Google adapter " + version + " (" + LevelPlayGoogleAdapterFile + ") is built on " + (adapterNextGen ? "the Next-Gen SDK (ads-mobile-sdk)" : "play-services-ads")
                + ", but Google Mobile Ads uses " + kept + " and excludes the other from the Gradle build: LevelPlay's start fails with NoClassDefFoundError and no ad loads.",
                adapterNextGen
                    ? "declare com.unity3d.ads-mediation:admob-adapter:5.9.0 (the last on play-services-ads) in " + LevelPlayGoogleAdapterFile + ", or select the NextGen Android SDK in Assets > Google Mobile Ads > Settings."
                    : "declare admob-adapter 5.10.0 or later in " + LevelPlayGoogleAdapterFile + ", or select the Standard Android SDK in Assets > Google Mobile Ads > Settings.");
        }

        private static AdsCheck DeferredAppId(string tabAppId, bool failWhenBlank) => !string.IsNullOrWhiteSpace(tabAppId)
            ? new AdsCheck("android.admob.appid", CheckResult.Warn, "the Google Mobile Ads settings asset is blank in git by design; its App ID is written into it at build time from " + AdsIdsFile.FileName + " (" + "tab: '" + tabAppId.Trim() + "').")
            : new AdsCheck("android.admob.appid", failWhenBlank ? CheckResult.Fail : CheckResult.Warn, "the Google Mobile Ads settings asset is blank and the tab carries no AdMob App ID: " + AdsIdsFile.FileName + " is missing or has none; the build has nothing to write into it.", "create it with Nexus > Ads > Export Local Ids File (or fill the tab's AdMob App ID).");

        private static void CheckSdk(AdsSettings settings, AdProviderKind kind, AdPlatform platform, bool release, IProjectProbe probe, PlatformCatalog catalog, AdsValidationReport report, bool inBuild)
        {
            if (probe.SdkInstalled(kind) && !probe.SdkViaUpm(kind))
                report.Add(new AdsCheck("sdk.unitypackage", CheckResult.Warn, kind + "'s SDK is a .unitypackage import (found by assembly name): versionDefines cannot see it, so the provider package compiles only with the scripting define " + (catalog.Provider(kind)?.sdk?.define ?? "") + " set by hand.",
                    "install the SDK as a UPM package (Nexus > Ads > Setup > Install SDK) or add the define in Player Settings."));
            else if (probe.SdkInstalled(kind))
                report.Add(new AdsCheck("sdk.unitypackage", CheckResult.Pass, kind + "'s SDK is a UPM package"));

            if (kind == AdProviderKind.AdMob && platform == AdPlatform.Android)
            {
                string appId = probe.AdMobSettingsAppId(platform);
                var tab = release ? settings.Release : settings.Test;
                string expected = tab.AdMob.For(platform).AppKey?.Trim();
                if (!inBuild && appId != null && string.IsNullOrWhiteSpace(appId))
                    report.Add(DeferredAppId(expected, true));
                else if (appId == null)
                    report.Add(new AdsCheck("android.admob.appid", release ? CheckResult.Fail : CheckResult.Warn, "the Google Mobile Ads settings asset (Assets/GoogleMobileAds/Resources/GoogleMobileAdsSettings.asset) is missing; the plugin writes the App ID to the manifest from it.", "press Prepare Android in Nexus > Ads > Setup (it writes the tab's App ID), or enter it in Assets > Google Mobile Ads > Settings."));
                else if (string.IsNullOrWhiteSpace(appId) || (!string.IsNullOrEmpty(expected) && appId.Trim() != expected))
                    report.Add(new AdsCheck("android.admob.appid", CheckResult.Fail, "the Google Mobile Ads settings asset carries '" + appId + "' but the " + (release ? "Release" : "Test") + " tab says '" + expected + "'; the manifest would start the SDK with the wrong app.", "press Prepare Android in Nexus > Ads > Setup (it writes the tab's App ID), or enter it in Assets > Google Mobile Ads > Settings."));
                else
                    report.Add(new AdsCheck("android.admob.appid", CheckResult.Pass, "Google Mobile Ads settings asset carries the tab's App ID"));
            }
            else if (platform == AdPlatform.Android && probe.SdkInstalled(AdProviderKind.AdMob))
            {
                // Google Mobile Ads beside another mediation (Google's consent form or a network adapter): its Android SDK stops the app at launch without an App ID (issue #63)
                string appId = probe.AdMobSettingsAppId(platform);
                if (!inBuild && string.IsNullOrWhiteSpace(appId))
                    report.Add(DeferredAppId((release ? settings.Release : settings.Test).AdMob.For(platform).AppKey, true));
                else if (string.IsNullOrWhiteSpace(appId))
                    report.Add(new AdsCheck("android.admob.appid", CheckResult.Fail, "Google Mobile Ads is in the project beside " + kind + " but its settings asset (Assets/GoogleMobileAds/Resources/GoogleMobileAdsSettings.asset) carries no Android App ID; the SDK stops the app at launch without one.",
                        "enter the game's AdMob App ID in Assets > Google Mobile Ads > Settings; Google's consent form shows the message published for that App ID under Privacy & messaging in AdMob."));
                else if (release && AdMobSampleIds.IsSample(appId))
                    report.Add(new AdsCheck("android.admob.appid", CheckResult.Fail, "the Google Mobile Ads settings asset carries Google's sample App ID in a release build; Google's consent form would show Google's test message, not the game's.",
                        "enter the game's AdMob App ID in Assets > Google Mobile Ads > Settings."));
                else
                    report.Add(new AdsCheck("android.admob.appid", CheckResult.Pass, AdMobSampleIds.IsSample(appId) ? "Google Mobile Ads settings asset carries Google's sample App ID (development builds only)" : "Google Mobile Ads settings asset carries an App ID"));
            }

            // LevelPlay's Google adapter must be built on the Android SDK Google Mobile Ads keeps (issue #462)
            if (platform == AdPlatform.Android && kind == AdProviderKind.LevelPlay && probe.SdkInstalled(AdProviderKind.AdMob))
            {
                var googleAdapter = GoogleAdapterCheck(probe);
                if (googleAdapter != null) report.Add(googleAdapter);
            }

            bool adFree = release && settings.AdFreeRelease;
            if (release && !adFree && !probe.ExternalDependencyManagerInstalled)
                report.Add(new AdsCheck("android.edm", CheckResult.Fail, "the External Dependency Manager is not in the project; the SDK's Android and iOS dependencies are not resolved without it.", "press Prepare Android in Nexus > Ads > Setup (it adds the resolver the selected mediation needs and resolves)."));
            else
                report.Add(new AdsCheck("android.edm", CheckResult.Pass, probe.ExternalDependencyManagerInstalled ? "External Dependency Manager present"
                    : adFree ? "ad-free release: no SDK dependency needs resolving" : "External Dependency Manager not checked for the Test tab"));

            // the Android setup the build needs, from the same plan Prepare Android performs
            if (platform == AdPlatform.Android && probe.SdkInstalled(kind) && !adFree)
            {
                var plan = AndroidSetup.Plan(settings, release ? Tab.Release : Tab.Test, probe, catalog);
                AddPlanCheck(report, plan, "android.nativesdk", new[] { "native.sdk", "resolve" }, "the Gradle build fails without the native SDK (LevelPlay: cannot find symbol IronSourceError)");
                AddPlanCheck(report, plan, "android.gradle", new[] { "gradle.template", "gradle.properties", "gradle.lines" }, "the Gradle build fails without them (LevelPlay on Unity 6000.5: duplicate Kotlin classes)");
                AddPlanCheck(report, plan, "android.adapter", new[] { "native.adapter" }, "the build succeeds but every ad request ends in 509 Mediation No fill (LevelPlay without the Unity Ads adapter, device run 2026-10-24)");
            }

            var provider = catalog.Provider(kind);
            if (provider?.sdk != null && provider.sdk.minAndroidApi > 0 && probe.AndroidMinSdk > 0 && probe.AndroidMinSdk < provider.sdk.minAndroidApi)
                report.Add(new AdsCheck("android.minsdk", CheckResult.Warn, "Android minimum SDK is API " + probe.AndroidMinSdk + "; " + provider.name + " needs API " + provider.sdk.minAndroidApi + ".", "raise Player Settings > Minimum API Level."));
        }

        private static void CheckChildren(AdsSettings settings, AdProviderKind kind, IProjectProbe probe, PlatformCatalog catalog, AdsValidationReport report)
        {
            if (!settings.ChildDirected) { report.Add(new AdsCheck("child.networks", CheckResult.Pass, "not child-directed")); return; }
            var provider = catalog.Provider(kind);
            if (provider != null && !provider.childDirectedAllowed)
                report.Add(new AdsCheck("child.mediation", CheckResult.Fail, provider.name + " cannot be used in a child-directed app (its publisher policies forbid initializing the SDK for children; not on Google's Families self-certified list).", "select Unity LevelPlay, or clear the child-directed flag if the app is not for children."));
            else
                report.Add(new AdsCheck("child.mediation", CheckResult.Pass, (provider?.name ?? "no mediation") + " allowed for a child-directed app"));
            var offenders = new List<string>();
            foreach (var id in probe.DetectedNetworks)
            {
                var network = catalog.Network(id);
                if (network != null && !network.childDirectedAllowed) offenders.Add(network.name);
            }
            report.Add(offenders.Count > 0
                ? new AdsCheck("child.networks", CheckResult.Warn, "child-directed app with network adapters that are not on Google's Families self-certified list or forbid children's apps: " + string.Join(", ", offenders) + " (detected by adapter package and folder names).", "remove those adapters and keep them out of the mediation groups in the dashboard.")
                : new AdsCheck("child.networks", CheckResult.Pass, "no adapter of a network that is off the Families list was detected"));
        }

        private static void CheckProject(AdsSettings settings, AdProviderKind kind, bool release, IProjectProbe probe, AdsValidationReport report)
        {
            // placements
            var bad = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in settings.Placements)
            {
                string name = p.Name ?? "";
                string error = AdPlacementsGenerator.NameError(name, seen, out _);
                if (error != null) bad.Add(error);
                if (p.Format == AdFormat.Interstitial && !p.NaturalBreak) bad.Add("'" + name + "' is an interstitial without NaturalBreak; it can never show");
            }
            if (bad.Count > 0) report.Add(new AdsCheck("placements.names", CheckResult.Fail, string.Join("; ", bad) + ".", "placement names must generate valid, unique PascalCase constants other than AdPlacements; interstitial placements are marked NaturalBreak."));
            else report.Add(settings.Placements.Count == 0
                ? new AdsCheck("placements.names", CheckResult.Warn, "no placement is declared; nothing can show.", "add placements in the settings asset (Nexus > Ads > Settings).")
                : new AdsCheck("placements.names", CheckResult.Pass, settings.Placements.Count + " placement(s)"));

            // floors
            var requested = settings.Policy;
            var effective = requested.ToPolicy();
            bool raised = requested.MinInterstitialGapSeconds < effective.MinInterstitialGapSeconds || requested.NoInterstitialForFirstSeconds < effective.NoInterstitialForFirstSeconds
                || requested.NoInterstitialAfterRewardedSeconds < effective.NoInterstitialAfterRewardedSeconds || requested.SessionResumeGapMinutes < effective.SessionResumeGapMinutes;
            report.Add(raised
                ? new AdsCheck("policy.floors", CheckResult.Warn, "a policy value is below the package floor and is raised to it at runtime.", "enter values at or above AdPolicy.Default (30 s gap, 60 s first-show delay, 30 s after rewarded, 30 min resume gap).")
                : new AdsCheck("policy.floors", CheckResult.Pass, "policy values at or above the floors"));

            // privacy policy
            report.Add(string.IsNullOrWhiteSpace(settings.PrivacyPolicyUrl)
                ? new AdsCheck("privacy.url", CheckResult.Warn, "no privacy policy URL; the networks and Google Play require one that names the ad SDKs (KVKK notice for Türkiye).", "enter the URL in the settings asset (Nexus > Ads > Settings > Privacy).")
                : new AdsCheck("privacy.url", CheckResult.Pass, "privacy policy URL set"));

            // link.xml
            bool preserved = false;
            foreach (var text in probe.LinkXmlTexts) if (text.IndexOf("Nexus.Ads.Core", StringComparison.Ordinal) >= 0) { preserved = true; break; }
            report.Add(preserved
                ? new AdsCheck("android.linkxml", CheckResult.Pass, "a link.xml preserves Nexus.Ads.Core")
                : new AdsCheck("android.linkxml", release ? CheckResult.Warn : CheckResult.Pass, release ? "no link.xml preserves Nexus.Ads.Core; IL2CPP stripping may drop callback types." : "no link.xml yet (checked for release builds)", "press Write link.xml in Nexus > Ads > Setup."));

            // app-ads.txt: a line names its network by the ad system domain in its first field (issue #124)
            var withoutLine = new List<string>();
            foreach (var id in probe.DetectedNetworks)
            {
                var domains = UnityProjectProbe.AppAdsDomains(id);
                bool covered = false;
                foreach (var line in settings.AppAdsTxtLines)
                {
                    string domain = AppAdsTxt.AdSystemDomain(line);
                    foreach (var known in domains) covered |= string.Equals(known, domain, StringComparison.OrdinalIgnoreCase);
                }
                if (!covered) withoutLine.Add(domains.Count == 0 ? id : id + " (" + string.Join(" or ", domains) + ")");
            }
            report.Add(withoutLine.Count > 0
                ? new AdsCheck("appads.lines", CheckResult.Warn, "no app-ads.txt line starts with the ad system domain of: " + string.Join(", ", withoutLine) + ".", "paste each network's app-ads.txt line from its dashboard into the settings asset's app-ads.txt lines (Nexus > Ads > Settings), then generate the file.")
                : new AdsCheck("appads.lines", CheckResult.Pass, probe.DetectedNetworks.Count == 0 ? "no network adapters detected" : "every detected network has an app-ads.txt line"));

            // pins
            string pinFault = ManifestPinning.Fault(probe.ConsumerManifestJson);
            report.Add(pinFault == null
                ? new AdsCheck("manifest.pins", CheckResult.Pass, "the family packages point at one commit (or are embedded)")
                : new AdsCheck("manifest.pins", CheckResult.Fail, pinFault, "press Pin family packages in Nexus > Ads > Setup, or edit Packages/manifest.json so every com.nexus.ads* entry carries the same commit."));
        }

        // ----- entry points

        public const string DefaultReportPath = "artifacts/ads-validation.json";
        /// <summary>The pre-build hook's report: under Library, which every Unity project keeps out of version control (issue #195).</summary>
        public const string BuildReportPath = "Library/NexusAds/ads-validation.json";

        /// <summary>
        /// Batch-mode entry: <c>-executeMethod Nexus.Ads.Editor.AdsValidator.RunCli -adsTab Test|Release [-adsPlatform Android|Ios] [-adsReport path]</c>.
        /// Exit 0 = no fail (warnings allowed), 1 = at least one fail, 2 = could not run (no settings asset, bad arguments).
        /// </summary>
        public static void RunCli()
        {
            int exit;
            try
            {
                exit = Run(Environment.GetCommandLineArgs(), AdsSettings.Load(), new UnityProjectProbe(), PlatformCatalog.Load());
            }
            catch (Exception ex)
            {
                Debug.LogError("[Nexus Ads] validator could not run: " + ex);
                exit = 2;
            }
            EditorApplication.Exit(exit);
        }

        /// <summary><see cref="RunCli"/> without the editor's exit: reads the arguments, validates, writes the report and returns the exit code.</summary>
        internal static int Run(string[] args, AdsSettings settings, IProjectProbe probe, PlatformCatalog catalog)
        {
            string tabArg = Arg(args, "-adsTab"), platformArg = Arg(args, "-adsPlatform") ?? "Android", reportPath = Arg(args, "-adsReport") ?? DefaultReportPath;
            if (!TryParseTab(tabArg, out Tab tab)) { Debug.LogError("[Nexus Ads] -adsTab Test|Release is required"); return 2; }
            // Enum.TryParse read "-adsPlatform 1" as Ios: a number is not a platform name (#198)
            if (!TryParseName(platformArg, out AdPlatform platform)) { Debug.LogError("[Nexus Ads] -adsPlatform Android|Ios, not '" + platformArg + "'"); return 2; }
            if (settings == null) { Debug.LogError("[Nexus Ads] no Resources/" + AdsSettings.ResourceName + " asset"); return 2; }
            var report = Validate(settings, tab, platform, probe, catalog, inBuild: false);
            WriteReport(report, reportPath);
            Debug.Log(report.Summary() + "\n[Nexus Ads] report: " + Path.GetFullPath(reportPath));
            return report.Passed ? 0 : 1;
        }

        public static void WriteReport(AdsValidationReport report, string path)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonUtility.ToJson(report, true));
        }

        /// <summary>The <c>-adsTab</c> value of <see cref="RunCli"/> and <c>AndroidSetup.PrepareCli</c>: Test or Release, in any case.</summary>
        public static bool TryParseTab(string value, out Tab tab) => TryParseName(value, out tab);

        // A name of the enum in any case; Enum.TryParse also takes numbers, which no command line means.
        private static bool TryParseName<TEnum>(string value, out TEnum result) where TEnum : struct, Enum
        {
            foreach (TEnum candidate in Enum.GetValues(typeof(TEnum)))
                if (string.Equals(value?.Trim(), candidate.ToString(), StringComparison.OrdinalIgnoreCase)) { result = candidate; return true; }
            result = default;
            return false;
        }

        internal static string Arg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++) if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }
    }

    /// <summary>
    /// Runs the validator on every player build: the Test tab for a development build, the Release tab
    /// otherwise. Checks the Resources default and serialized overrides in each processed build scene.
    /// A fail stops the build; code-created runtime settings remain the game's validation responsibility.
    /// </summary>
    public sealed class AdsBuildGuard : IPreprocessBuildWithReport, IProcessSceneWithReport
    {
        public int callbackOrder => -900;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.Android && report.summary.platform != BuildTarget.iOS) return; // ads ship on phones only
            var settings = AdsSettings.Load();
            if (settings == null) return;
            Check(report.summary.platform, report.summary.options, settings, new UnityProjectProbe(), PlatformCatalog.Load());
        }

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null || (report.summary.platform != BuildTarget.Android && report.summary.platform != BuildTarget.iOS)) return;
            var fallback = AdsSettings.Load();
            var checkedSettings = new HashSet<AdsSettings>();
            var probe = new UnityProjectProbe();
            var catalog = PlatformCatalog.Load();
            foreach (var root in scene.GetRootGameObjects())
            foreach (var bootstrap in root.GetComponentsInChildren<AdsBootstrap>(true))
            {
                var settings = bootstrap.Settings;
                if (settings == null) settings = fallback;
                if (settings == null || !checkedSettings.Add(settings)) continue;
                try { Check(report.summary.platform, report.summary.options, settings, probe, catalog); }
                catch (BuildFailedException error)
                {
                    throw new BuildFailedException($"[Nexus Ads] Scene '{scene.path}' uses invalid settings '{settings.name}': {error.Message}");
                }
            }
        }

        /// <summary>The guard's check of one phone build: the tab its options call for, the report written, a fail thrown as <see cref="BuildFailedException"/>.</summary>
        internal static AdsValidationReport Check(BuildTarget target, BuildOptions options, AdsSettings settings, IProjectProbe probe, PlatformCatalog catalog)
        {
            bool development = (options & BuildOptions.Development) != 0;
            var platform = target == BuildTarget.iOS ? AdPlatform.Ios : AdPlatform.Android;
            var result = AdsValidator.Validate(settings, development ? AdsValidator.Tab.Test : AdsValidator.Tab.Release, platform, probe, catalog);
            AdsValidator.WriteReport(result, AdsValidator.BuildReportPath);
            if (result.Passed) { Debug.Log(result.Summary()); return result; }
            throw new BuildFailedException(result.Summary());
        }
    }
}
