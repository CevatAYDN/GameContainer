using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Nexus.Ads.Editor;
using Nexus.Ads.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nexus.Ads.Tests
{
    /// <summary>A controllable project for the validator; nothing here touches the development project.</summary>
    public sealed class FakeProbe : IProjectProbe
    {
        public readonly HashSet<AdProviderKind> Sdks = new HashSet<AdProviderKind>();
        public readonly HashSet<AdProviderKind> Upm = new HashSet<AdProviderKind>();
        public readonly HashSet<AdProviderKind> ProviderPackages = new HashSet<AdProviderKind>();
        public readonly List<string> Networks = new List<string>();
        public readonly List<string> LinkXml = new List<string>();
        public bool Edm = true;
        public bool EdmStub;
        public string Manifest = "{ \"dependencies\": {} }";
        public string AdMobAppId;
        public int TargetSdk = AdsValidator.PlayTargetApiFloor, MinSdk = 23;
        public string AndroidManifest;
        public readonly Dictionary<string, string> Packages = new Dictionary<string, string>();
        public readonly Dictionary<string, string> PackageFiles = new Dictionary<string, string>();
        public readonly Dictionary<string, string> Files = new Dictionary<string, string>();

        public bool SdkInstalled(AdProviderKind kind) => Sdks.Contains(kind);
        public bool SdkViaUpm(AdProviderKind kind) => Upm.Contains(kind);
        public bool ProviderPackageInstalled(AdProviderKind kind) => ProviderPackages.Contains(kind);
        public readonly Dictionary<AdProviderKind, string> CompiledOut = new Dictionary<AdProviderKind, string>();
        public string ProviderCompiledOut(AdProviderKind kind) => CompiledOut.TryGetValue(kind, out var reason) ? reason : null;
        public IReadOnlyList<string> DetectedNetworks => Networks;
        public bool ExternalDependencyManagerInstalled => Edm;
        public bool DisabledEdmStub => EdmStub;
        public string CustomAndroidManifest => AndroidManifest;
        public int AndroidTargetSdk => TargetSdk;
        public int AndroidMinSdk => MinSdk;
        public IReadOnlyList<string> LinkXmlTexts => LinkXml;
        public string ConsumerManifestJson => Manifest;
        public string AdMobSettingsAppId(AdPlatform platform) => AdMobAppId;
        public string PackageVersion(string package) => package != null && Packages.TryGetValue(package, out var v) ? v : null;
        public string PackageFileText(string package, string relativePath) => PackageFiles.TryGetValue(package + "/" + relativePath, out var t) ? t : null;
        public string ProjectFileText(string path) => path != null && Files.TryGetValue(path, out var t) ? t : null;

        public FakeProbe Installed(AdProviderKind kind, bool viaUpm = true)
        {
            Sdks.Add(kind); ProviderPackages.Add(kind); if (viaUpm) Upm.Add(kind);
            Packages[kind == AdProviderKind.LevelPlay ? "com.nexus.ads.levelplay" : kind == AdProviderKind.AdMob ? "com.nexus.ads.admob" : "com.nexus.ads.max"] = "0.1.0";
            return this;
        }

        public const string LevelPlayPackage = "com.unity.services.levelplay";
        public const string PackageVersionsFile = LevelPlayPackage + "/Editor/Json/LevelPlayVersions.json";
        public const string ProjectVersionsFile = "Assets/LevelPlay/Editor/LevelPlayVersions.json";
        public const string NativeFile = "Assets/LevelPlay/Editor/IronSourceSDKDependencies.xml";
        public const string AdapterFile = "Assets/LevelPlay/Editor/ISUnityAdsAdapterDependencies.xml";

        /// <summary>
        /// LevelPlayVersions.json in the shape LevelPlay ships it. As in the real file of package 9.6.0, the Unity Ads adapter
        /// 5.16.0.0 declares the Android adapter 5.15.0.
        /// </summary>
        public const string LevelPlayVersions = "{ \"unityPackage\": { \"versions\": { \"9.6.0\": { \"ironSourceSdkVersion\": \"[9.6.0, 10.0[\" }, \"9.5.1\": { \"ironSourceSdkVersion\": \"[9.5.0, 10.0[\" }, "
            + "\"9.4.0\": { \"ironSourceSdkVersion\": \"[9.4.0, 9.5.0[\" }, \"9.3.0\": { \"ironSourceSdkVersion\": \"9.3.2\" }, \"9.2.0\": { \"ironSourceSdkVersion\": \"[9.2.0, 9.3.0[\" } } }, "
            + "\"IronSourceSdk\": { \"dependencyXmlURL\": \"https://s3.amazonaws.com/ssa.public/Dependencies-xmls/IronSource/${VERSION}/IronSourceSDKDependencies.xml\", \"versions\": { "
            + "\"9.7.0\": { \"androidSdkVersion\": \"9.7.0\" }, \"9.6.0\": { \"androidSdkVersion\": \"9.6.0\" }, \"9.5.0\": { \"androidSdkVersion\": \"9.5.0\", \"message\": \"a brace in text { is no object\" }, "
            + "\"9.4.5\": { \"androidSdkVersion\": \"9.4.5\" }, \"9.4.0\": { \"androidSdkVersion\": \"9.4.0\" }, \"9.3.2\": { \"androidSdkVersion\": \"9.3.2\" }, \"9.3.1\": { \"androidSdkVersion\": \"9.3.1\" } } }, "
            + "\"adapters\": { \"AdMob\": { \"dependencyXmlURL\": \"https://s3.amazonaws.com/ssa.public/Dependencies-xmls/AdMob/${VERSION}/ISAdMobAdapterDependencies.xml\", \"versions\": { \"9.9.9.0\": { \"ironSourceSdkVersion\": \"[9.0.0, 10.0[\" } } }, "
            + "\"UnityAds\": { \"dependencyXmlURL\": \"https://s3.amazonaws.com/ssa.public/Dependencies-xmls/UnityAds/${VERSION}/ISUnityAdsAdapterDependencies.xml\", \"versions\": { "
            + "\"5.16.0.0\": { \"ironSourceSdkVersion\": \"[9.6.0, 10.0[\", \"android\": { \"adapterVersion\": \"5.15.0\" } }, "
            + "\"5.11.0.0\": { \"ironSourceSdkVersion\": \"[9.0.0, 10.0[\", \"android\": { \"adapterVersion\": \"5.11.0\" } }, "
            + "\"5.9.0.0\": { \"ironSourceSdkVersion\": \"[9.0.0, 10.0[\" }, "
            + "\"4.3.49.0\": { \"ironSourceSdkVersion\": \"[8.4.0, 9.0.0[\" } } } } }";

        /// <summary>A dependency file as LevelPlay's servers publish it: its own version, and the Android spec it declares.</summary>
        public static string DependencyXml(string unityVersion, string spec)
            => "<dependencies>\n  <unityversion>" + unityVersion + "</unityversion>\n  <androidPackages>\n    <androidPackage spec=\"" + spec + "\">\n    </androidPackage>\n  </androidPackages>\n</dependencies>\n";

        /// <summary>A main template the resolver wrote for these specs, with the Kotlin alignment.</summary>
        public static string Template(params string[] specs)
            => "dependencies {\n    implementation platform('org.jetbrains.kotlin:kotlin-bom:1.8.22')\n" + string.Concat(specs.Select(s => "    implementation '" + s + "' // resolved\n")) + "}\n";

        /// <summary>
        /// What Prepare Android leaves behind for LevelPlay <paramref name="package"/> with <see cref="LevelPlayVersions"/>:
        /// the newest native SDK its range allows (9.7.0), the Unity Ads adapter for it (5.16.0.0, Android 5.15.0), and a
        /// template resolved to both.
        /// </summary>
        public FakeProbe AndroidPrepared(string package = "9.5.1")
        {
            Packages[LevelPlayPackage] = package;
            PackageFiles[PackageVersionsFile] = LevelPlayVersions;
            Files[NativeFile] = DependencyXml("9.7.0", "com.unity3d.ads-mediation:mediation-sdk:9.7.0");
            Files[AdapterFile] = DependencyXml("5.16.0.0", "com.unity3d.ads-mediation:unityads-adapter:5.15.0");
            Files[AndroidSetup.MainTemplatePath] = Template("com.unity3d.ads-mediation:mediation-sdk:9.7.0", "com.unity3d.ads-mediation:unityads-adapter:5.15.0");
            Files["Assets/Plugins/Android/gradleTemplate.properties"] = "org.gradle.parallel=true\n**ADDITIONAL_PROPERTIES**\n";
            return this;
        }
    }

    public sealed class AdsValidatorTests
    {
        private AdsSettings _settings;
        private PlatformCatalog _catalog;
        private FakeProbe _probe;

        [SetUp]
        public void SetUp()
        {
            _settings = ScriptableObject.CreateInstance<AdsSettings>();
            _settings.SelectedMediation = AdProviderKind.LevelPlay;
            _settings.Placements.Add(new PlacementEntry { Name = "shop_refill", Format = AdFormat.Rewarded });
            _settings.PrivacyPolicyUrl = "https://example.com/privacy";
            _settings.Release.LevelPlay.Android.AppKey = "live";
            _settings.Release.LevelPlay.Android.RewardedUnitId = "live-rewarded";
            _settings.Test.LevelPlay.Android.AppKey = "live";
            _settings.Test.LevelPlay.Android.RewardedUnitId = "live-rewarded";
            _settings.TestDeviceIds.Add("gaid");
            _catalog = PlatformCatalog.Load();
            _probe = new FakeProbe().Installed(AdProviderKind.LevelPlay).AndroidPrepared();
            _probe.LinkXml.Add("<linker><assembly fullname=\"Nexus.Ads.Core\" preserve=\"all\"/></linker>");
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_settings);

        private AdsValidationReport Run(AdsValidator.Tab tab) => AdsValidator.Validate(_settings, tab, AdPlatform.Android, _probe, _catalog);

        private static AdsCheck Check(AdsValidationReport report, string id) => report.checks.First(c => c.id == id);

        [Test]
        public void ACompleteProject_PassesBothTabs()
        {
            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            var release = Run(AdsValidator.Tab.Release);
            var test = Run(AdsValidator.Tab.Test);
            Assert.AreEqual("pass", release.outcome, release.Summary());
            Assert.AreEqual("pass", test.outcome, test.Summary());
            Assert.AreEqual("Active", release.status);
        }

        [Test]
        public void AProviderCompiledOutByAPackageBelowItsExpression_FailsBothTabs_AndNamesTheVersions()
        {
            // issue #143: com.nexus.ads.levelplay at expression 9.7.0 with LevelPlay 9.6.0 compiled to an empty assembly
            // (define-cliff-20261031: Nexus.Ads.LevelPlay.dll 4096 bytes, no NEXUS_LEVELPLAY) while the validator said Active
            const string asmdef = "{ \"name\": \"Nexus.Ads.LevelPlay\", \"versionDefines\": [ { \"name\": \"com.unity.services.levelplay\", \"expression\": \"9.7.0\", \"define\": \"NEXUS_LEVELPLAY\" } ] }";
            string reason = UnityProjectProbe.CompiledOutReason("com.nexus.ads.levelplay", asmdef, p => p == FakeProbe.LevelPlayPackage ? "9.6.0" : null);
            StringAssert.Contains("NEXUS_LEVELPLAY needs com.unity.services.levelplay 9.7.0 or newer, the project has 9.6.0", reason);
            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            _probe.ProviderPackages.Remove(AdProviderKind.LevelPlay);
            _probe.CompiledOut[AdProviderKind.LevelPlay] = reason;

            foreach (var tab in new[] { AdsValidator.Tab.Release, AdsValidator.Tab.Test })
            {
                var report = Run(tab);
                Assert.AreEqual(CheckResult.Fail, Check(report, "provider.compiled").Result, tab.ToString());
                StringAssert.Contains("the project has 9.6.0", Check(report, "provider.compiled").message);
                Assert.AreNotEqual("Active", report.status);
                StringAssert.StartsWith("provider.compiled", Check(report, "mediation.status").fix, "the status names the cause, not a missing install");
            }
            StringAssert.Contains("its provider is compiled out", Check(Run(AdsValidator.Tab.Release), "mediation.status").message, "not \"SDK is not installed\": the SDK is there");

            _probe.ProviderPackages.Add(AdProviderKind.LevelPlay);
            _probe.CompiledOut.Clear();
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "provider.compiled").Result);
        }

        [Test]
        public void CompiledOutReason_IsNull_WhenAPackageTheExpressionNamesIsNotInstalled_AndReadsAnIntervalAsOne()
        {
            // without the SDK the provider is inert by design; the reason is only for an SDK that is there
            const string asmdef = "{ \"name\": \"Nexus.Ads.AdMob\", \"versionDefines\": [ { \"name\": \"com.google.ads.mobile\", \"expression\": \"[11.3.0,12.0.0)\", \"define\": \"NEXUS_ADMOB\" }, { \"name\": \"com.nexus.ads\", \"expression\": \"0.1.0\", \"define\": \"NEXUS_ADS\" } ] }";
            Assert.IsNull(UnityProjectProbe.CompiledOutReason("com.nexus.ads.admob", asmdef, p => p == "com.nexus.ads" ? "0.1.0" : null));
            string reason = UnityProjectProbe.CompiledOutReason("com.nexus.ads.admob", asmdef, p => p == "com.nexus.ads" ? "0.1.0" : "12.1.0");
            StringAssert.Contains("NEXUS_ADMOB needs com.google.ads.mobile in [11.3.0,12.0.0), the project has 12.1.0", reason);
            StringAssert.Contains("NEXUS_ADS needs com.nexus.ads 0.1.0 or newer, the project has 0.1.0", reason);
        }

        // Issue #195: PrepareCli read "release" as the Test tab and wrote the Test tab's sample App ID, where RunCli refused it
        [Test]
        public void AdsTabArgument_ReadsTestOrReleaseInAnyCase_AndRefusesAnythingElse()
        {
            Assert.IsTrue(AdsValidator.TryParseTab("release", out var tab));
            Assert.AreEqual(AdsValidator.Tab.Release, tab);
            Assert.IsTrue(AdsValidator.TryParseTab("TEST", out tab));
            Assert.AreEqual(AdsValidator.Tab.Test, tab);
            Assert.IsFalse(AdsValidator.TryParseTab("prod", out _), "an unknown tab is a bad argument, not the Test tab");
            Assert.IsFalse(AdsValidator.TryParseTab("1", out _), "an enum number is not a tab name");

            // PrepareCli's own reading (#198): the Test tab without the argument, RunCli's reading with it
            Assert.IsTrue(AndroidSetup.TryReadTab(new[] { "Unity.exe", "-batchmode" }, out tab));
            Assert.AreEqual(AdsValidator.Tab.Test, tab);
            Assert.IsTrue(AndroidSetup.TryReadTab(new[] { "-adsTab", "release" }, out tab));
            Assert.AreEqual(AdsValidator.Tab.Release, tab);
            Assert.IsFalse(AndroidSetup.TryReadTab(new[] { "-adsTab", "prod" }, out _));
        }

        // RunCli had no test (#198): exit 2 for an argument it cannot read or a project without settings, 1 for a fail,
        // 0 otherwise, with the report it wrote; Enum.TryParse read "-adsPlatform 1" as Ios.
        [Test]
        public void TheCommandLine_ExitsTwoOnWhatItCannotRead_OneOnAFail_ZeroOnAPass_AndWritesItsReport()
        {
            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            string report = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-ads-runcli-" + System.Guid.NewGuid().ToString("N") + ".json");
            try
            {
                LogAssert.Expect(LogType.Error, "[Nexus Ads] -adsTab Test|Release is required");
                Assert.AreEqual(2, AdsValidator.Run(new[] { "-adsReport", report }, _settings, _probe, _catalog));
                LogAssert.Expect(LogType.Error, "[Nexus Ads] -adsPlatform Android|Ios, not '1'");
                Assert.AreEqual(2, AdsValidator.Run(new[] { "-adsTab", "Release", "-adsPlatform", "1", "-adsReport", report }, _settings, _probe, _catalog));
                LogAssert.Expect(LogType.Error, "[Nexus Ads] no Resources/" + AdsSettings.ResourceName + " asset");
                Assert.AreEqual(2, AdsValidator.Run(new[] { "-adsTab", "Release", "-adsReport", report }, null, _probe, _catalog));
                Assert.IsFalse(System.IO.File.Exists(report), "a run that could not read its input wrote a report");

                Assert.AreEqual(0, AdsValidator.Run(new[] { "-adsTab", "release", "-adsPlatform", "android", "-adsReport", report }, _settings, _probe, _catalog));
                StringAssert.Contains("\"outcome\": \"pass\"", System.IO.File.ReadAllText(report));

                _settings.Release.LevelPlay.Android.AppKey = "";
                Assert.AreEqual(1, AdsValidator.Run(new[] { "-adsTab", "Release", "-adsReport", report }, _settings, _probe, _catalog));
                StringAssert.Contains("\"outcome\": \"fail\"", System.IO.File.ReadAllText(report));
            }
            finally
            {
                System.IO.File.Delete(report);
            }
        }

        // The pre-build hook had no test (#198): a development build is checked against the Test tab, any other build
        // against the Release tab, and a fail stops the build.
        [Test]
        public void ThePreBuildCheck_ReadsTheTestTabForADevelopmentBuild_AndStopsAReleaseBuildThatFails()
        {
            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            _settings.Release.LevelPlay.Android.AppKey = "";

            var development = AdsBuildGuard.Check(UnityEditor.BuildTarget.Android, UnityEditor.BuildOptions.Development, _settings, _probe, _catalog);
            Assert.AreEqual(("Test", "Android", "pass"), (development.tab, development.platform, development.outcome));

            var stopped = Assert.Throws<UnityEditor.Build.BuildFailedException>(
                () => AdsBuildGuard.Check(UnityEditor.BuildTarget.Android, UnityEditor.BuildOptions.None, _settings, _probe, _catalog));
            StringAssert.StartsWith("[Nexus Ads] Release tab, Android", stopped.Message);
        }

        [Test]
        public void SelectedMediation_NotActive_FailsTheReleaseTab()
        {
            _settings.Release.LevelPlay.Android.RewardedUnitId = "";
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Fail, Check(report, "mediation.status").Result);
            StringAssert.Contains("rewarded unit id", Check(report, "mediation.status").fix);
        }

        // Issue #179: the keys, the consent flow and the resolver were checked although an ad-free release starts no SDK, so the
        // pre-build hook stopped the ad-free release of a game that kept its mediation selected
        [Test]
        public void AnAdFreeRelease_WithLevelPlaySelected_PassesWithoutKeysConsentOrResolver_WhileADevelopmentBuildStillNeedsThem()
        {
            _settings.AdFreeRelease = true;
            _settings.Release.LevelPlay.Android.AppKey = "";
            _settings.Release.LevelPlay.Android.RewardedUnitId = "";
            _settings.Consent = ConsentSource.None;
            _probe.Edm = false;

            var release = Run(AdsValidator.Tab.Release);
            Assert.IsTrue(release.Passed, release.Summary());
            Assert.AreEqual(CheckResult.Pass, Check(release, "mediation.status").Result);

            var development = Run(AdsValidator.Tab.Test);
            Assert.AreEqual(CheckResult.Warn, Check(development, "consent.form").Result, "a development build runs ads: the missing consent flow is still reported");
        }

        [Test]
        public void TwoMediationSdks_Fail_AndTheStatusSaysInvalid()
        {
            _probe.Installed(AdProviderKind.Max);
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Fail, Check(report, "mediation.single").Result);
            Assert.AreEqual("Invalid", report.status, "the badge and the check say the same thing");
        }

        /// <summary>Google Mobile Ads and com.nexus.ads.admob in the project, the Google settings asset carrying <paramref name="appId"/>.</summary>
        private void WithGoogleConsent(string appId)
        {
            _probe.Installed(AdProviderKind.AdMob);
            _probe.AdMobAppId = appId;
        }

        [Test]
        public void GoogleSdk_NextToTheSelectedMediation_WithoutItsPackage_Warns_AndIsNotASecondMediation()
        {
            _probe.Sdks.Add(AdProviderKind.AdMob);
            _probe.Upm.Add(AdProviderKind.AdMob);
            _probe.AdMobAppId = "ca-app-pub-1111111111111111~2222222222";
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Warn, Check(report, "mediation.admob").Result);
            StringAssert.Contains("com.nexus.ads.admob", Check(report, "mediation.admob").fix, "the fix names the package that brings Google's consent form");
            Assert.AreEqual(CheckResult.Pass, Check(report, "mediation.single").Result, "AdMob is not counted as a second mediation");
            Assert.AreEqual("Active", report.status);
        }

        [Test]
        public void LevelPlay_RunsGooglesConsentForm_WhenItsPackagesAreIn_AndFailsARelease_WarnsADevelopmentBuild_WithoutIt()
        {
            // issue #63: LevelPlay ships no consent form; issue #154: a release build without the flow the settings name fails
            var bare = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Fail, Check(bare, "consent.form").Result, "Consent: GoogleUmp without its packages");
            StringAssert.Contains("SetGdprConsent", Check(bare, "consent.form").fix, "the way out for a game with its own consent platform");
            StringAssert.Contains("RegisterSharedConsentFlow", Check(bare, "consent.form").fix);
            Assert.AreEqual(CheckResult.Warn, Check(Run(AdsValidator.Tab.Test), "consent.form").Result, "a development build warns");

            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Pass, Check(report, "consent.form").Result);
            Assert.AreEqual(CheckResult.Pass, Check(report, "mediation.admob").Result);
        }

        [Test]
        public void TheConsentCheck_ReadsThePlatformsOwnFlow()
        {
            // issue #431: iOS on the game's flow while Android stays on Google's form, whose packages are not in the project
            _settings.Consent = ConsentSource.GoogleUmp;
            _settings.IosConsent = PlatformConsent.GameFlow;
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "consent.form").Result, "Android is Shared: UMP without its packages");
            var ios = AdsValidator.Validate(_settings, AdsValidator.Tab.Release, AdPlatform.Ios, _probe, _catalog);
            Assert.AreEqual(CheckResult.Pass, Check(ios, "consent.form").Result, "iOS names the game's flow");

            // the fix names the field that decides the platform, not Consent, which iOS no longer follows
            _settings.IosConsent = PlatformConsent.None;
            var none = Check(AdsValidator.Validate(_settings, AdsValidator.Tab.Release, AdPlatform.Ios, _probe, _catalog), "consent.form");
            Assert.AreEqual(CheckResult.Fail, none.Result);
            StringAssert.Contains("set IosConsent to GameFlow", none.fix);
            StringAssert.DoesNotContain("set Consent to", none.fix);
        }

        [Test]
        public void LevelPlay_WithTheGamesOwnConsentFlow_Passes_AndWithNone_FailsARelease()
        {
            // issue #154: the settings name the flow before LevelPlay; a game with its own consent platform says so
            _settings.Consent = ConsentSource.GameFlow;
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "consent.form").Result);

            _settings.Consent = ConsentSource.None;
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "consent.form").Result, "no consent before LevelPlay in a release build");
            Assert.AreEqual(CheckResult.Warn, Check(Run(AdsValidator.Tab.Test), "consent.form").Result);

            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            var both = Check(Run(AdsValidator.Tab.Release), "consent.form");
            Assert.AreEqual(CheckResult.Fail, both.Result, "None runs no flow, Google's form included (issue #181)");
            StringAssert.Contains("set Consent to GoogleUmp", both.fix);
        }

        // #462: Google Mobile Ads 11.7.0 keeps one Android SDK and excludes the other from every Gradle configuration (its default,
        // Standard, excludes ads-mobile-sdk); LevelPlay's Google adapter 5.10.0 and later is built on ads-mobile-sdk, so LevelPlay
        // failed its start with NoClassDefFoundError and loaded no ad (Wickling, Gigawatt).
        [TestCase("5.19.0", false, CheckResult.Fail)]
        [TestCase("5.10.0", false, CheckResult.Fail)]
        [TestCase("5.9.0", false, CheckResult.Pass)]
        [TestCase("5.19.0", true, CheckResult.Pass)]
        [TestCase("5.9.0", true, CheckResult.Fail)]
        public void LevelPlayGoogleAdapter_IsBuiltOnTheAndroidSdkGoogleMobileAdsKeeps(string adapter, bool nextGen, CheckResult expected)
        {
            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222");
            _probe.Files["Assets/LevelPlay/Editor/ISAdMobAdapterDependencies.xml"] = "<dependencies><androidPackages>"
                + "<androidPackage spec=\"com.unity3d.ads-mediation:admob-adapter:" + adapter + "\" /></androidPackages></dependencies>";
            _probe.Files["Assets/GoogleMobileAds/Resources/GoogleMobileAdsSettings.asset"] = "MonoBehaviour:\n  overrideDefaultGmaAndroidSdk: "
                + (nextGen ? 1 : 0) + "\n  selectedGmaAndroidSdk: " + (nextGen ? 1 : 0) + "\n";

            Assert.AreEqual(expected, Check(Run(AdsValidator.Tab.Release), "android.admob.adapter").Result);
        }

        [Test]
        public void GoogleSdk_BesideLevelPlay_NeedsAnAppId_AndNoSampleOneInARelease()
        {
            // issue #63: the Google Mobile Ads Android SDK stops the app at launch without an App ID, whichever mediation runs
            WithGoogleConsent(null);
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Test), "android.admob.appid").Result, "no settings asset: every build stops at launch");
            _probe.AdMobAppId = "";
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.admob.appid").Result);

            _probe.AdMobAppId = AdMobSampleIds.PublisherPrefix + "~3347511713";
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Test), "android.admob.appid").Result, "Google's sample App ID serves a development build");
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.admob.appid").Result, "a release would show Google's test message");

            _probe.AdMobAppId = "ca-app-pub-1111111111111111~2222222222";
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "android.admob.appid").Result);
        }

        // Outside a build the tracked GMA asset is blank by design (ids live in NexusAdsIds.local.json); in a build it must carry the id.
        [Test]
        public void BlankGmaAsset_OutsideABuild_WarnsWhenTheTabSuppliesTheAppId_ButFailsInABuild()
        {
            WithGoogleConsent("");
            _settings.Release.AdMob.Android.AppKey = "ca-app-pub-1111111111111111~2222222222";
            var outside = Check(AdsValidator.Validate(_settings, AdsValidator.Tab.Release, AdPlatform.Android, _probe, _catalog, inBuild: false), "android.admob.appid");
            Assert.AreEqual(CheckResult.Warn, outside.Result);
            StringAssert.Contains(AdsIdsFile.FileName, outside.message);
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.admob.appid").Result, "in a build a blank asset stops the build");

            _settings.SelectedMediation = AdProviderKind.AdMob;
            Assert.AreEqual(CheckResult.Warn, Check(AdsValidator.Validate(_settings, AdsValidator.Tab.Release, AdPlatform.Android, _probe, _catalog, inBuild: false), "android.admob.appid").Result);
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.admob.appid").Result);
        }

        [Test]
        public void BlankGmaAsset_OutsideABuild_BlankTabToo_FailsInRelease_NamingTheMissingFile()
        {
            WithGoogleConsent("");
            var check = Check(AdsValidator.Validate(_settings, AdsValidator.Tab.Release, AdPlatform.Android, _probe, _catalog, inBuild: false), "android.admob.appid");
            Assert.AreEqual(CheckResult.Fail, check.Result);
            StringAssert.Contains(AdsIdsFile.FileName, check.message);
            _settings.SelectedMediation = AdProviderKind.AdMob;
            Assert.AreEqual(CheckResult.Fail, Check(AdsValidator.Validate(_settings, AdsValidator.Tab.Release, AdPlatform.Android, _probe, _catalog, inBuild: false), "android.admob.appid").Result);
        }

        [Test]
        public void GoogleSampleIds_OnTheReleaseTab_Fail()
        {
            _settings.SelectedMediation = AdProviderKind.AdMob;
            _probe.Installed(AdProviderKind.AdMob);
            _probe.AdMobAppId = AdMobSampleIds.PublisherPrefix + "~3347511713";
            _settings.Release.AdMob.Android.AppKey = AdMobSampleIds.PublisherPrefix + "~3347511713";
            _settings.Release.AdMob.Android.RewardedUnitId = AdMobSampleIds.PublisherPrefix + "/5224354917";
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Fail, Check(report, "keys.release.testdata").Result);
        }

        [Test]
        public void AdMobTestTab_MustEqualTheCatalogSampleIds()
        {
            _settings.SelectedMediation = AdProviderKind.AdMob;
            _probe.Installed(AdProviderKind.AdMob);
            var sample = _catalog.SampleAdMobKeys(AdPlatform.Android);
            _settings.Test.AdMob.Android.AppKey = sample.AppKey;
            _settings.Test.AdMob.Android.RewardedUnitId = "ca-app-pub-1234567890123456/1234567890";
            _probe.AdMobAppId = sample.AppKey;
            var report = Run(AdsValidator.Tab.Test);
            Assert.AreEqual(CheckResult.Fail, Check(report, "keys.test.official").Result);
            _settings.Test.AdMob.Android.RewardedUnitId = sample.RewardedUnitId;
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Test), "keys.test.official").Result);
        }

        [Test]
        public void LevelPlayTestTab_MustMirrorTheReleaseTab_WhenReleaseIsFilled()
        {
            _settings.Test.LevelPlay.Android.AppKey = "other";
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Test), "keys.test.mirror").Result);
            _settings.Release.LevelPlay.Android.AppKey = "";
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Test), "keys.test.mirror").Result, "nothing to mirror while Release is empty");
        }

        [Test]
        public void EmptyDeviceList_Warns()
        {
            _settings.TestDeviceIds.Clear();
            var check = Check(Run(AdsValidator.Tab.Test), "devices.empty");
            Assert.AreEqual(CheckResult.Warn, check.Result);
            StringAssert.Contains("simulator", check.message);
        }

        [Test]
        public void ChildDirected_WithMax_Fails_AndOffListNetworks_Warn()
        {
            _settings.ChildDirected = true;
            _settings.SelectedMediation = AdProviderKind.Max;
            _probe.Sdks.Clear(); _probe.ProviderPackages.Clear(); _probe.Upm.Clear();
            _probe.Installed(AdProviderKind.Max);
            _probe.Networks.AddRange(new[] { "pangle", "inmobi" });
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Fail, Check(report, "child.mediation").Result);
            var networks = Check(report, "child.networks");
            Assert.AreEqual(CheckResult.Warn, networks.Result);
            StringAssert.Contains("Pangle", networks.message);
            StringAssert.DoesNotContain("InMobi", networks.message, "InMobi is on Google's list");
        }

        [Test]
        public void UnityPackageImport_Warns_WithTheDefineToSet()
        {
            _probe.Upm.Clear();
            var check = Check(Run(AdsValidator.Tab.Test), "sdk.unitypackage");
            Assert.AreEqual(CheckResult.Warn, check.Result);
            StringAssert.Contains("NEXUS_LEVELPLAY", check.message);
        }

        [Test]
        public void MissingEdm_FailsRelease_NotTest()
        {
            _probe.Edm = false;
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.edm").Result);
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Test), "android.edm").Result);
        }

        [Test]
        public void PlacementNames_MustBeIdentifiers_AndInterstitialsNaturalBreaks()
        {
            _settings.Placements.Add(new PlacementEntry { Name = "level-end", Format = AdFormat.Interstitial, NaturalBreak = true });
            _settings.Placements.Add(new PlacementEntry { Name = "mid_game", Format = AdFormat.Interstitial, NaturalBreak = false });
            var check = Check(Run(AdsValidator.Tab.Test), "placements.names");
            Assert.AreEqual(CheckResult.Fail, check.Result);
            StringAssert.Contains("level-end", check.message);
            StringAssert.Contains("mid_game", check.message);
        }

        [Test]
        public void FloorsBelowDefault_PrivacyUrlEmpty_MissingLinkXml_Warn()
        {
            _settings.Policy.MinInterstitialGapSeconds = 5;
            _settings.PrivacyPolicyUrl = "";
            _probe.LinkXml.Clear();
            var report = Run(AdsValidator.Tab.Release);
            Assert.AreEqual(CheckResult.Warn, Check(report, "policy.floors").Result);
            Assert.AreEqual(CheckResult.Warn, Check(report, "privacy.url").Result);
            Assert.AreEqual(CheckResult.Warn, Check(report, "android.linkxml").Result);
        }

        [Test]
        public void CustomManifest_WithoutAdId_OnTarget33_Warns()
        {
            _probe.AndroidManifest = "<manifest/>";
            Assert.AreEqual(CheckResult.Warn, Check(Run(AdsValidator.Tab.Release), "android.adid").Result);
            _probe.AndroidManifest = "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"><uses-permission android:name=\"com.google.android.gms.permission.AD_ID\"/></manifest>";
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "android.adid").Result);
        }

        // Issue #194: Automatic was read as 0, "below 33", so nothing met Play's floor; a release build below it is refused by
        // Play, a development build is only warned
        [Test]
        public void ATargetApiBelowPlaysFloor_FailsTheReleaseTab_AndWarnsTheTestTab()
        {
            _probe.TargetSdk = AdsValidator.PlayTargetApiFloor - 1;
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.targetapi").Result);
            Assert.AreEqual(CheckResult.Warn, Check(Run(AdsValidator.Tab.Test), "android.targetapi").Result);
            _probe.TargetSdk = 0;
            StringAssert.StartsWith("the target API is Automatic", Check(Run(AdsValidator.Tab.Release), "android.targetapi").message);
            _probe.TargetSdk = AdsValidator.PlayTargetApiFloor;
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "android.targetapi").Result);
        }

        // Issue #194: measured on Unity 6000.6.7f1, a project set to Automatic built target API 36 with these platforms installed
        [Test]
        public void AutomaticTargetApi_IsTheHighestWholeNumberedPlatformOfTheSdk()
        {
            Assert.AreEqual(36, UnityProjectProbe.AutoTargetSdk(new[] { "SDK/platforms/android-34", "SDK/platforms/android-37.0", "SDK/platforms/android-36" }));
            Assert.AreEqual(0, UnityProjectProbe.AutoTargetSdk(new string[0]), "no platform: unreadable, which the validator reports");
        }

        // Issue #194: the ad SDKs add AD_ID on merge, and Play's Families policy forbids it in an app for children; only a custom
        // manifest that removes it passes, on both tabs
        [Test]
        public void AChildDirectedApp_FailsUnlessItsManifestRemovesTheAdvertisingIdPermission()
        {
            _settings.ChildDirected = true;
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "android.adid").Result, "no custom manifest");
            _probe.AndroidManifest = "<manifest><uses-permission android:name=\"com.google.android.gms.permission.AD_ID\"/></manifest>";
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Test), "android.adid").Result, "declared, not removed");
            _probe.AndroidManifest = "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\" xmlns:tools=\"http://schemas.android.com/tools\"><uses-permission tools:node=\"remove\" android:name=\"com.google.android.gms.permission.AD_ID\"/></manifest>";
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "android.adid").Result);
        }

        [Test]
        public void DetectedNetwork_IsCoveredByItsAdSystemDomainLine_NotByItsNameInAComment()
        {
            // One line per network in the form its own app-ads.txt page gives (issue #124); Unity's is Wickling's hosted line.
            var lines = new[]
            {
                ("unityads", "unity.com, 18717623, DIRECT, 96cabb5fbdde37a7"), ("unityads", "unity3d.com, 123, DIRECT, 96cabb5fbdde37a7"),
                ("admob", "google.com, pub-0000000000000000, DIRECT, f08c47fec0942fa0"), ("mintegral", "mintegral.com, 123, DIRECT, 0aeed750c80d6423"),
                ("pangle", "pangleglobal.com, 1234, DIRECT"), ("chartboost", "chartboost.com,123,DIRECT"),
                ("meta", "facebook.com, 123, RESELLER, c3e20eee3f780d68"), ("inmobi", "inmobi.com,74dcd2c4fa2d401cb74bbb9c124a268c,DIRECT,83e75a7ae333ca9d"),
                ("liftoff", "vungle.com, 123, DIRECT, c107d686becd2d77"), ("dtexchange", "FYBER.COM,123,DIRECT,1ad675c9de6b5176"),
            };
            foreach (var (network, line) in lines)
            {
                _probe.Networks.Clear();
                _probe.Networks.Add(network);
                _settings.AppAdsTxtLines.Clear();
                Assert.AreEqual(CheckResult.Warn, Check(Run(AdsValidator.Tab.Release), "appads.lines").Result, network + " without a line");
                _settings.AppAdsTxtLines.Add("ironsrc.com, 1234, DIRECT # " + network);
                Assert.AreEqual(CheckResult.Warn, Check(Run(AdsValidator.Tab.Release), "appads.lines").Result, network + " named only in a comment");
                _settings.AppAdsTxtLines.Add(line);
                Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "appads.lines").Result, line);
            }
        }

        [Test]
        public void FamilyPackages_AtDifferentCommits_Fail()
        {
            _probe.Manifest = "{ \"dependencies\": { \"com.nexus.ads\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads#aaaaaaa\", \"com.nexus.ads.levelplay\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads.levelplay#bbbbbbb\" } }";
            Assert.AreEqual(CheckResult.Fail, Check(Run(AdsValidator.Tab.Release), "manifest.pins").Result);
            _probe.Manifest = ManifestPinning.Pin(_probe.Manifest);
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "manifest.pins").Result);
        }

        private const string Core40 = "eee5c2f5ddffb90c6100871a1971cccfd310c1bc";
        private static string FamilyManifest(string coreRef, string providerRef) =>
            "{ \"dependencies\": { \"com.nexus.ads\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads#" + coreRef + "\", \"com.nexus.ads.levelplay\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads.levelplay#" + providerRef + "\" } }";

        [Test]
        public void FamilyPackages_PinnedToATagNextToACommit_Fail()
        {
            _probe.Manifest = FamilyManifest(Core40, "v0.6.0");
            var check = Check(Run(AdsValidator.Tab.Release), "manifest.pins");
            Assert.AreEqual(CheckResult.Fail, check.Result);
            StringAssert.Contains("v0.6.0", check.message);
        }

        [Test]
        public void FamilyPackages_ShortAndFullFormOfOneCommit_Pass()
        {
            _probe.Manifest = FamilyManifest(Core40, Core40.Substring(0, 7));
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "manifest.pins").Result);
            _probe.Manifest = FamilyManifest(Core40, Core40);
            Assert.AreEqual(CheckResult.Pass, Check(Run(AdsValidator.Tab.Release), "manifest.pins").Result);
        }

        [Test]
        public void Report_CountsAndOutcome_AreConsistent()
        {
            WithGoogleConsent("ca-app-pub-1111111111111111~2222222222"); // the empty device list is then the only warning
            _settings.TestDeviceIds.Clear();
            var report = Run(AdsValidator.Tab.Test);
            Assert.AreEqual(report.checks.Count, report.pass + report.warn + report.fail);
            Assert.AreEqual("warn", report.outcome);
            Assert.IsTrue(report.Passed, "warnings do not fail");
            var json = JsonUtility.ToJson(report);
            var back = JsonUtility.FromJson<AdsValidationReport>(json);
            Assert.AreEqual(report.checks.Count, back.checks.Count);
            Assert.AreEqual("devices.empty", back.checks.First(c => c.result == "warn").id);
        }
    }

    public sealed class ProjectTextTests
    {
        [Test]
        public void Placements_RenderAsPascalConstants_WithTheRawNameAsValue()
        {
            string code = AdPlacementsGenerator.Render(new[] { new PlacementEntry { Name = "shop_refill", Format = AdFormat.Rewarded }, new PlacementEntry { Name = "level_end", Format = AdFormat.Interstitial, NaturalBreak = true } });
            StringAssert.Contains("public const string ShopRefill = \"shop_refill\";", code);
            StringAssert.Contains("public const string LevelEnd = \"level_end\";", code);
            StringAssert.Contains("namespace Nexus.Ads", code);
        }

        [Test]
        public void Placements_WithABadName_RefuseToRender()
        {
            Assert.Throws<System.InvalidOperationException>(() => AdPlacementsGenerator.Render(new[] { new PlacementEntry { Name = "level-end" } }));
            Assert.Throws<System.InvalidOperationException>(() => AdPlacementsGenerator.Render(new[] { new PlacementEntry { Name = "a" }, new PlacementEntry { Name = "a" } }));
        }

        [Test]
        public void AppAdsTxt_JoinsTrimmedUniqueLines()
        {
            string text = AppAdsTxt.Render(new[] { " a.com, 1, DIRECT ", "", "a.com, 1, DIRECT", "b.com, 2, RESELLER" });
            Assert.AreEqual(2, text.Split('\n').Count(l => l.Length > 0 && !l.StartsWith("#")));
        }

        [Test]
        public void ManifestPinning_RewritesEveryFamilyEntryToTheCoreCommit_AndLeavesOthers()
        {
            string manifest = "{ \"dependencies\": { \"com.nexus.core\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.core#1111111\", \"com.nexus.ads\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads#aaaaaaa\", \"com.nexus.ads.bridge.nexus\": \"https://github.com/CevatAYDN/GameContainer.git?path=/Nexus/Packages/com.nexus.ads.bridge.nexus#bbbbbbb\" } }";
            string pinned = ManifestPinning.Pin(manifest);
            StringAssert.Contains("com.nexus.ads.bridge.nexus#aaaaaaa", pinned);
            StringAssert.Contains("com.nexus.core#1111111", pinned, "the core is not part of the family");
            Assert.IsNull(ManifestPinning.Fault(pinned));
            Assert.AreEqual("{}", ManifestPinning.Pin("{}"), "an embedded project is untouched");
        }

        [Test]
        public void LinkXml_PreservesTheCoreAndTheSelectedProvider()
        {
            string xml = LinkXml.Render(AdProviderKind.LevelPlay);
            StringAssert.Contains("Nexus.Ads.Core", xml);
            StringAssert.Contains("Nexus.Ads.LevelPlay", xml);
            StringAssert.DoesNotContain("Nexus.Ads.Max", xml);
        }

        [Test]
        public void Catalog_ParsesIntoItsMirror_AndAgreesWithTheRuntimeSamplePrefixAndLevelPlayPackage()
        {
            var catalog = PlatformCatalog.Load(fresh: true);
            Assert.AreEqual("com.unity.services.levelplay", catalog.Provider(AdProviderKind.LevelPlay).sdk.upm.package);
            Assert.AreEqual(AdMobSampleIds.PublisherPrefix, catalog.Provider(AdProviderKind.AdMob).testData.publisherPrefix);
        }
    }
}
