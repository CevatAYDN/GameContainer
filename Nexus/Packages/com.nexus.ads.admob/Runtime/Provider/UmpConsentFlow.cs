using System;
using System.Collections.Generic;
using GoogleMobileAds.Ump.Api;
using Nexus.Ads.Unity;
using UnityEngine;

namespace Nexus.Ads.AdMob
{
    /// <summary>
    /// Google's User Messaging Platform as <see cref="IConsentFlow"/>. <see cref="Request"/> asks UMP for an update on
    /// every launch, as Google's privacy page requires, and shows the form where the law needs it; consent kept from an
    /// earlier session lets ads load while this session's update runs. <see cref="AdMobProvider"/> runs it for AdMob; with
    /// another mediation selected the bootstrap runs it before that SDK starts, and LevelPlay reads the consent UMP stored
    /// (issue #63). The form shown is the message published for the Google Mobile Ads App ID under AdMob's Privacy &amp;
    /// messaging. Every UMP callback (the listeners arrive on the Android UI thread) continues on the main thread. An update
    /// that fails without a network in a first session is asked again when a network returns instead of answering, which
    /// would read as a refusal (issue #180). An update that allows ad requests answers at once, so a form call that never
    /// returns holds no ads where UMP needs no answer; where it does, the flow waits for the form, never for a timer (issue #432).
    /// </summary>
    public sealed class UmpConsentFlow : IConsentFlow, IDisposable
    {
        private static readonly List<string> DebugDeviceIds = new List<string>();
        private static bool _eeaGeography;

        /// <summary>
        /// UMP's hashed device ids (UMP prints the id in logcat or the Xcode console; on Android it is the id the Google
        /// Mobile Ads SDK prints for test devices) and whether those devices see the form as in the EEA. Applied only by a
        /// flow created with debug settings allowed, which a release build never is. Call before the bootstrap starts.
        /// </summary>
        public static void SetDebugDevices(IEnumerable<string> hashedDeviceIds, bool eeaGeography = false)
        {
            DebugDeviceIds.Clear();
            if (hashedDeviceIds != null)
                foreach (var id in hashedDeviceIds) if (!string.IsNullOrWhiteSpace(id)) DebugDeviceIds.Add(id.Trim());
            _eeaGeography = eeaGeography;
        }

        internal static IReadOnlyList<string> DebugDevices => DebugDeviceIds;
        internal static bool HasDebugSettings => DebugDeviceIds.Count > 0 || _eeaGeography;

        /// <summary>How often an update that failed offline checks for a network before it asks again (issue #180).</summary>
        public const double NetworkPollSeconds = 2;

        private readonly bool _underAgeOfConsent;
        private readonly bool _debugAllowed;
        private readonly UnityMainThread _main = new UnityMainThread();
        private bool _requested, _answered, _offlineLogged, _disposed;
        private Action _onAnswered;
        private IAdTimer _networkWait;

        /// <summary>Create on the Unity main thread. <paramref name="debugAllowed"/>: the debug devices and geography may apply (never in a release build).</summary>
        public UmpConsentFlow(bool underAgeOfConsent, bool debugAllowed)
        {
            _underAgeOfConsent = underAgeOfConsent;
            _debugAllowed = debugAllowed;
        }

        internal bool DebugApplies => _debugAllowed && HasDebugSettings;

        /// <summary>
        /// The request the flow for <paramref name="config"/> sends: its age tag and, while debug settings may apply (never in
        /// a release build), the debug devices and geography. A status update at launch must send the same request, or the
        /// flow's later answer replaces it under another region or age tag (issue #121).
        /// </summary>
        public static ConsentRequestParameters RequestParameters(ProviderConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            return Parameters(config.UnderAgeOfConsent, DebugAllowedFor(config));
        }

        /// <summary>Debug settings may apply under a mediation's test mode or on Google's sample units; a release build has neither.</summary>
        internal static bool DebugAllowedFor(ProviderConfig config) => config.TestMode || config.UsesPublishedTestData;

        private static ConsentRequestParameters Parameters(bool underAgeOfConsent, bool debugAllowed)
        {
            var request = new ConsentRequestParameters { TagForUnderAgeOfConsent = underAgeOfConsent };
            if (debugAllowed && HasDebugSettings)
                request.ConsentDebugSettings = new ConsentDebugSettings
                {
                    DebugGeography = _eeaGeography ? DebugGeography.EEA : DebugGeography.Disabled,
                    TestDeviceHashedIds = new List<string>(DebugDeviceIds),
                };
            return request;
        }

        public bool Completed => !_disposed && _answered;
        public bool CanRequestAds => !_disposed && ConsentInformation.CanRequestAds();
        public bool PrivacyOptionsRequired => !_disposed && _answered && ConsentInformation.PrivacyOptionsRequirementStatus == PrivacyOptionsRequirementStatus.Required;
        public event Action Changed;

        public void Request(Action onCompleted)
        {
            if (_disposed) return;
            if (_answered) { onCompleted?.Invoke(); return; }
            _onAnswered += onCompleted;
            if (_requested) return;
            _requested = true;
            UpdateConsent();
            // consent obtained in an earlier session: ads may load while this session's update runs
            if (!_disposed && ConsentInformation.CanRequestAds()) Answer();
        }

        private void UpdateConsent()
        {
            if (_disposed) return;
            ConsentInformation.Update(Parameters(_underAgeOfConsent, _debugAllowed), updateError => OnMain(() =>
            {
                if (updateError != null)
                {
                    // Offline in a first session nothing is stored, so answering now reads as a refusal for the whole session:
                    // the controller enters ConsentRefused and no SDK starts after the network returns (issue #180). The update
                    // runs again when a network is back. Online, a failed update keeps the answer below (the form may still load).
                    var scheduler = AdsBootstrap.Instance != null ? AdsBootstrap.Instance.GetComponent<UnityAdScheduler>() : null;
                    if (!_answered && !ConsentInformation.CanRequestAds() && !NetworkReachable && scheduler != null)
                    {
                        if (!_offlineLogged)
                        {
                            _offlineLogged = true;
                            Debug.LogWarning("[Nexus Ads] consent (Google UMP) update failed without a network: " + updateError.Message
                                + "; it is asked again when a network returns, and no ad starts until then");
                        }
                        AskAgainWhenReachable(scheduler);
                        return;
                    }
                    Debug.LogWarning("[Nexus Ads] consent (Google UMP) update failed: " + updateError.Message);
                }
                // The update already says ads may be requested (no form needed here, or consent kept): answer now, so a form
                // call that never returns (seen on iOS, issue #432) cannot hold ads for the session. Where UMP still needs an
                // answer nothing starts until the form gives one; a later answer still arrives through Changed.
                if (!_answered && ConsentInformation.CanRequestAds())
                {
                    // the usual path outside the EEA/UK on a first launch: a diagnostic, not a warning
                    Debug.Log("[Nexus Ads] consent (Google UMP): the status update allows ad requests; ads start now");
                    Answer();
                }
                ConsentForm.LoadAndShowConsentFormIfRequired(formError => OnMain(() =>
                {
                    if (formError != null) Debug.LogWarning("[Nexus Ads] consent (Google UMP) form: " + formError.Message);
                    Answer();
                    Notify(Changed, "a Changed subscriber");
                }));
            }));
        }

        // shortcut: reachability means a network, not the internet (the same limit as LevelPlayProvider's wait, #125): a captive
        // portal fails the update online and is answered as before. Upgrade when a game sees it.
        private static bool NetworkReachable => Application.internetReachability != NetworkReachability.NotReachable;

        private void AskAgainWhenReachable(IAdScheduler scheduler)
        {
            if (_disposed) return;
            _networkWait ??= scheduler.CreateTimer(OnNetworkWait);
            _networkWait.Reset(NetworkPollSeconds);
        }

        private void OnNetworkWait()
        {
            if (_disposed || _answered) return;
            if (NetworkReachable) UpdateConsent();
            else _networkWait.Reset(NetworkPollSeconds);
        }

        public void ShowPrivacyOptions(Action onClosed)
        {
            if (_disposed) return;
            ConsentForm.ShowPrivacyOptionsForm(error => OnMain(() =>
            {
                if (error != null) Debug.LogWarning("[Nexus Ads] consent (Google UMP) privacy options: " + error.Message);
                Notify(onClosed, "the privacy options callback");
                Notify(Changed, "a Changed subscriber");
            }));
        }

        private void Answer()
        {
            if (_disposed || _answered) return;
            _answered = true;
            var callback = _onAnswered;
            _onAnswered = null;
            Notify(callback, "a consent completion callback");
        }

        // Each subscriber runs alone: a throwing one is logged and neither hides the answer from the others nor skips Changed (#510).
        private static void Notify(Action handlers, string what)
        {
            if (handlers == null) return;
            foreach (Action handler in handlers.GetInvocationList())
            {
                try { handler(); }
                catch (Exception ex) { Debug.LogError("[Nexus Ads] consent (Google UMP): " + what + " threw " + ex.GetType().Name + ": " + ex.Message); }
            }
        }

        private void OnMain(Action action)
        {
            if (_main.IsCurrent) { if (!_disposed) action(); }
            else _main.Post(() => { if (!_disposed) action(); });
        }

        void IDisposable.Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _onAnswered = null;
            Changed = null;
            var wait = _networkWait;
            _networkWait = null;
            wait?.Dispose();
        }
    }
}
