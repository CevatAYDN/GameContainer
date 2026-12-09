using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Nexus.Core;
using Nexus.Core.Services;
using Nexus.Firebase.Analytics;
using Nexus.Firebase.Crash;
using Nexus.Firebase.Editor;
using Nexus.Firebase.Mocks;
using Nexus.Firebase.RemoteConfig;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nexus.Firebase.Tests
{
    /// <summary>
    /// Issue #78: each game chose SDK or mock with its own define and wrote the manifest collection flags with its own post-processor
    /// (Wickling), or bound no Firebase service at all (ChipCrisis).
    /// </summary>
    public sealed class FirebaseBindingsTests
    {
        private sealed class GameConsent : NexusService<IAnalyticsConsent>, IAnalyticsConsent
        {
            public ConsentState State => ConsentState.Required;
            public AnalyticsChoice Choice => AnalyticsChoice.Unknown;
            public event Action Changed { add { } remove { } }
        }

        private sealed class LocalSink : NexusService<IAnalyticsService>, IAnalyticsService
        {
            public readonly List<string> Calls = new();
            public void LogEvent(string eventName) => Calls.Add(eventName);
            public void LogEvent(string eventName, Dictionary<string, object> parameters) => Calls.Add(eventName);
            public void SetUserProperty(string key, string value) => Calls.Add(key);
        }

        private const string Manifest =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\">\n" +
            "  <application>\n" +
            "    <meta-data android:name=\"firebase_crashlytics_collection_enabled\" android:value=\"true\" />\n" +
            "  </application>\n" +
            "</manifest>\n";

        [Test]
        public void TheEditorGetsTheMocksAndAConsentThatLetsThemSend()
        {
            using var test = NexusTestHarness.CreateContext(FirebaseBindings.Bind<GameConsent>, autoInitialize: true);

            Assert.IsInstanceOf<MockAnalyticsService>(test.Context.Resolve<IAnalyticsService>());
            Assert.IsInstanceOf<MockRemoteConfigService>(test.Context.Resolve<IRemoteConfigService>());
            Assert.IsInstanceOf<MockCrashReporter>(test.Context.Resolve<ICrashReporter>());
            var consent = test.Context.Resolve<IAnalyticsConsent>();
            Assert.IsInstanceOf<MockAnalyticsConsent>(consent, "no Firebase service reads the game's consent in the Editor");
            Assert.AreEqual(ConsentState.NotRequired, consent.State);
        }

        // Issue #159: a second analytics backend (a development build's local file) meant replacing IAnalyticsService and Firebase with it
        [Test]
        public void AnExtraAnalyticsTarget_ReceivesEveryCall_AfterTheBuildsService()
        {
            var sink = new LocalSink();
            using var test = NexusTestHarness.CreateContext(builder =>
            {
                builder.BindServiceInstance(sink);
                FirebaseBindings.Bind<GameConsent>(builder, sink);
            }, autoInitialize: true);

            var analytics = test.Context.Resolve<IAnalyticsService>();
            analytics.LogEvent("level_start");
            analytics.SetUserProperty("tier", "whale");

            var fanOut = (AnalyticsFanOut)analytics;
            var mock = test.Context.Resolve<MockAnalyticsService>();
            Assert.That(fanOut.Targets, Is.EqualTo(new IAnalyticsService[] { mock, sink }), "the build's service first, then the extra");
            Assert.AreEqual("level_start", mock.Events[0].Name);
            Assert.AreEqual("whale", mock.UserProperties["tier"]);
            Assert.That(sink.Calls, Is.EqualTo(new[] { "level_start", "tier" }));
        }

        [Test]
        public void TheManifestGetsEachMissingCollectionFlagOffAndKeepsOneTheGameSet()
        {
            string path = Path.Combine(Path.GetTempPath(), "NexusFirebaseManifest-" + Guid.NewGuid().ToString("N") + ".xml");
            File.WriteAllText(path, Manifest);
            try
            {
                var written = FirebaseCollectionFlags.Write(path, new[] { FirebaseCollectionFlags.AnalyticsFlag, FirebaseCollectionFlags.CrashlyticsFlag });

                Assert.That(written, Is.EqualTo(new[] { FirebaseCollectionFlags.AnalyticsFlag }));
                string text = File.ReadAllText(path);
                StringAssert.Contains("android:name=\"firebase_analytics_collection_enabled\" android:value=\"false\"", text);
                StringAssert.Contains("android:name=\"firebase_crashlytics_collection_enabled\" android:value=\"true\"", text);
                Assert.IsEmpty(FirebaseCollectionFlags.Write(path, new[] { FirebaseCollectionFlags.AnalyticsFlag }), "a second build adds no duplicate");
            }
            finally
            {
                File.Delete(path);
            }
        }

        // Issue #171: a player without an SDK package bound the mock, which kept every event in memory and sent nothing, without a line
        [Test]
        public void APlayerWithoutAnSdkPackage_BindsAServiceThatDoesNothing_WithAnErrorNamingThePackage()
        {
            LogAssert.Expect(LogType.Error, new Regex(@"^\[Firebase\] com\.google\.firebase\.analytics is not installed as a package, so IAnalyticsService sends no event in this player"));
            LogAssert.Expect(LogType.Error, new Regex(@"^\[Firebase\] com\.google\.firebase\.crashlytics is not installed as a package, so ICrashReporter reports nothing in this player"));
            LogAssert.Expect(LogType.Error, new Regex(@"^\[Firebase\] com\.google\.firebase\.remote-config is not installed as a package, so IRemoteConfigService returns the game's fallbacks in this player"));
            using var test = NexusTestHarness.CreateContext(builder => FirebaseBindings.Bind<GameConsent>(builder, player: true, withSdks: false), autoInitialize: true);

            Assert.IsInstanceOf<UnavailableAnalyticsService>(test.Context.Resolve<IAnalyticsService>());
            Assert.IsInstanceOf<UnavailableCrashReporter>(test.Context.Resolve<ICrashReporter>());
            var config = test.Context.Resolve<IRemoteConfigService>();
            Assert.IsInstanceOf<UnavailableRemoteConfigService>(config);
            Assert.AreEqual(3, config.GetInt("lives", 3), "the game's fallback");
            Assert.IsFalse(config.FetchAsync(default).GetAwaiter().GetResult());
            Assert.IsInstanceOf<GameConsent>(test.Context.Resolve<IAnalyticsConsent>(), "a player reads the game's consent, never a mock");
        }

        // Issue #458: an analytics-only game got an error at every start for Crashlytics and Remote Config, left out on purpose
        [Test]
        public void AServiceTheGameDoesNotAskFor_IsNotBound_AndLogsNothing()
        {
            LogAssert.Expect(LogType.Error, new Regex(@"^\[Firebase\] com\.google\.firebase\.analytics is not installed as a package"));
            using var test = NexusTestHarness.CreateContext(builder => FirebaseBindings.Bind<GameConsent>(builder, player: true, withSdks: false, services: FirebaseServices.Analytics), autoInitialize: true);

            Assert.IsInstanceOf<UnavailableAnalyticsService>(test.Context.Resolve<IAnalyticsService>(), "a requested service whose package is missing still says so");
            Assert.IsInstanceOf<GameConsent>(test.Context.Resolve<IAnalyticsConsent>());
            Assert.IsNull(test.Context.TryResolve<ICrashReporter>());
            Assert.IsNull(test.Context.TryResolve<IRemoteConfigService>());
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void ExtrasWithoutAnalytics_AreRefused()
        {
            Assert.Throws<ArgumentException>(() => FirebaseBindings.Bind<GameConsent>(new ContextBuilder(new NexusDI(), null), FirebaseServices.RemoteConfig, new MockAnalyticsService()));
        }

        // Issue #171: Firebase installed from Google's .unitypackage (Assets/Firebase) has no package define, so the build bound mocks and wrote no collection flag
        [Test]
        public void AFirebaseSdkOutsideUpm_FailsTheBuild_WhileAnInstalledPackageGetsItsFlag()
        {
            Assert.That(FirebaseCollectionFlags.FlagsToWrite(true, true, _ => true), Is.EqualTo(new[] { FirebaseCollectionFlags.AnalyticsFlag, FirebaseCollectionFlags.CrashlyticsFlag }));
            Assert.IsEmpty(FirebaseCollectionFlags.FlagsToWrite(false, false, _ => false), "a project without Firebase has nothing to turn off");
            var failure = Assert.Throws<BuildFailedException>(() => FirebaseCollectionFlags.FlagsToWrite(true, false, name => name == "Firebase.Crashlytics"));
            StringAssert.Contains("com.google.firebase.crashlytics", failure.Message);
        }

        [Test]
        public void AMissingManifestFailsTheBuild()
        {
            Assert.Throws<FileNotFoundException>(() => FirebaseCollectionFlags.Write(Path.Combine(Path.GetTempPath(), "no-such-manifest.xml"), new[] { FirebaseCollectionFlags.AnalyticsFlag }));
        }

        private const string InfoPlist = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n\t<key>CFBundleName</key>\n\t<string>Game</string>\n\t<key>FirebaseCrashlyticsCollectionEnabled</key>\n\t<true/>\n</dict>\n</plist>\n";

        // Issue #434: Firebase collected on iOS from launch because the exported Info.plist had neither key
        [Test]
        public void TheInfoPlistGetsEachMissingCollectionKeyOffAndKeepsOneTheGameSet()
        {
            string path = Path.Combine(Path.GetTempPath(), "NexusFirebaseInfo-" + Guid.NewGuid().ToString("N") + ".plist");
            File.WriteAllText(path, InfoPlist);
            try
            {
                var written = FirebaseIosCollectionFlags.Write(path, new[] { FirebaseIosCollectionFlags.AnalyticsKey, FirebaseIosCollectionFlags.CrashlyticsKey });

                Assert.That(written, Is.EqualTo(new[] { FirebaseIosCollectionFlags.AnalyticsKey }));
                string text = File.ReadAllText(path);
                StringAssert.Contains("<key>FIREBASE_ANALYTICS_COLLECTION_ENABLED</key>\n\t<false/>", text);
                StringAssert.Contains("<key>FirebaseCrashlyticsCollectionEnabled</key>\n\t<true/>", text, "the game's value stays");
                Assert.IsEmpty(FirebaseIosCollectionFlags.Write(path, new[] { FirebaseIosCollectionFlags.AnalyticsKey }), "a second build adds no duplicate");
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void TheIosStepWritesOnlyTheKeysOfInstalledPackages_AndFailsForAnSdkOutsideUpm()
        {
            Assert.That(FirebaseIosCollectionFlags.KeysToWrite(true, true, _ => true), Is.EqualTo(new[] { FirebaseIosCollectionFlags.AnalyticsKey, FirebaseIosCollectionFlags.CrashlyticsKey }));
            Assert.That(FirebaseIosCollectionFlags.KeysToWrite(false, true, name => name == "Firebase.Crashlytics"), Is.EqualTo(new[] { FirebaseIosCollectionFlags.CrashlyticsKey }));
            Assert.IsEmpty(FirebaseIosCollectionFlags.KeysToWrite(false, false, _ => false), "without the packages neither key is written");
            Assert.Throws<BuildFailedException>(() => FirebaseIosCollectionFlags.KeysToWrite(true, false, name => name == "Firebase.Crashlytics"));
        }

        [Test]
        public void AMissingInfoPlistFailsTheBuild()
        {
            Assert.Throws<FileNotFoundException>(() => FirebaseIosCollectionFlags.Write(Path.Combine(Path.GetTempPath(), "no-such-Info.plist"), new[] { FirebaseIosCollectionFlags.AnalyticsKey }));
        }
    }
}
