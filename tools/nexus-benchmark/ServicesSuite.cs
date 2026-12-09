// Service-layer proof suite: exercises the service/tooling files that were pulled
// into the harness (Localization, Haptics, Input, Feedback, Audio,
// Analytics, SceneLoader, UIManager, NexusTestContext/NexusTestHarness) against
// the REAL runtime. Uses the functional Unity stubs (scene graph, AudioSource state,
// SceneManager operation queue) so the logic paths run end-to-end, not as mocks.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Core;
using Nexus.Core.Extensions;
using Nexus.Core.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NexusBench
{
    // ---------------------------------------------------------------------------
    // Test doubles (recording / controllable providers)
    // ---------------------------------------------------------------------------

    public sealed class SvcRecordingHaptic : IHapticService
    {
        public bool IsEnabled { get; set; } = true;
        public readonly List<HapticType> Calls = new();
        public void Vibrate(HapticType type) => Calls.Add(type);
        public HapticEffect CreateEffect(long milliseconds, int amplitude = -1) => default;
        public HapticEffect CreateWaveform(long[] timings, int[] amplitudes) => default;
        public void Play(HapticEffect effect) { }
    }

    public sealed class SvcLoggerRecorder : ILoggerService
    {
        public readonly List<string> Messages = new();
        public bool IsEnabled { get; set; } = true;
        // as LoggerService: a release player's logger (IsEnabled false) drops Log and LogWarning (#198)
        public void Log(string message) { if (IsEnabled) Messages.Add(message); }
        public void LogWarning(string message) { if (IsEnabled) Messages.Add(message); }
        public void LogError(string message) => Messages.Add(message);
        public void LogException(Exception exception) => Messages.Add(exception?.Message);
    }

    /// <summary>Analytics target double: records each call as "Name:event" (#159).</summary>
    public sealed class SvcAnalyticsRecorder : IAnalyticsService
    {
        private readonly string _name;
        private readonly List<string> _calls;
        public SvcAnalyticsRecorder(string name, List<string> calls) { _name = name; _calls = calls; }
        public void LogEvent(string eventName) => _calls.Add($"{_name}:{eventName}");
        public void LogEvent(string eventName, Dictionary<string, object> parameters) => _calls.Add($"{_name}:{eventName}");
        public void SetUserProperty(string key, string value) => _calls.Add($"{_name}:{key}");
    }

    /// <summary>Analytics target double whose every call throws (#159).</summary>
    public sealed class SvcThrowingAnalytics : IAnalyticsService
    {
        public void LogEvent(string eventName) => throw new InvalidOperationException("sink down");
        public void LogEvent(string eventName, Dictionary<string, object> parameters) => throw new InvalidOperationException("sink down");
        public void SetUserProperty(string key, string value) => throw new InvalidOperationException("sink down");
    }

    /// <summary>ScreenView test double: records the async lifecycle order.</summary>
    public sealed class SvcScreenView : ScreenView
    {
        public static readonly List<string> Events = new();
        public object LastArgs;

        protected override void OnScreenOpening(object args) { LastArgs = args; Events.Add("opening"); }
        protected override void OnScreenOpened(object args) { Events.Add("opened"); }
        public static Action ClosingHook;
        protected override void OnScreenClosing() { Events.Add("closing"); ClosingHook?.Invoke(); }
        protected override void OnScreenClosed() { Events.Add("closed"); }
    }

    /// <summary>Second screen type so stack-order tests can open two distinct screens.</summary>
    public sealed class SvcScreenViewB : ScreenView { }

    /// <summary>Screen whose open and close hooks throw (UI2).</summary>
    public sealed class SvcThrowingScreen : ScreenView
    {
        protected override void OnScreenOpened(object args) => throw new InvalidOperationException("opened hook");
        protected override void OnScreenClosed() => throw new InvalidOperationException("closed hook");
    }

    public sealed class SvcScreenProvider : IUIAssetProvider
    {
        public int InstantiateCount;
        public int ReleaseCount;
        public TaskCompletionSource<GameObject> Gate;
        private string _name;
        private Transform _parent;

        public Task<GameObject> InstantiateWindowAsync(string windowName, Transform parent)
        {
            InstantiateCount++;
            _name = windowName;
            _parent = parent;
            if (Gate != null) return Gate.Task;
            return Task.FromResult(CreateWindow());
        }

        public GameObject CreateWindow()
        {
            var go = new GameObject(_name ?? "Screen");
            // Both screen components so either typed open (SvcScreenView / SvcScreenViewB)
            // resolves from the same provider-created GameObject.
            go.AddComponent<SvcScreenView>();
            go.AddComponent<SvcScreenViewB>();
            if (_parent != null) go.transform.SetParent(_parent, false);
            if (Gate != null)
            {
                var gate = Gate;
                Gate = null;
                gate.SetResult(go);
            }
            return go;
        }

        public void ReleaseWindow(GameObject windowInstance)
        {
            ReleaseCount++;
            if (windowInstance != null) UnityEngine.Object.Destroy(windowInstance);
        }
    }

    public sealed class SvcFlagService : INexusService
    {
        public int InitializeCount;
        public ValueTask InitializeAsync(CancellationToken ct) { InitializeCount++; return default; }
        public void OnDispose() { }
    }

    public sealed class SvcRecordingAdAdapter : IAdNetworkAdapter
    {
        public bool InterstitialReady = true;
        public bool RewardedReady = true;
        public bool Initialized;
        public readonly List<string> Calls = new();
        public void Initialize(Action onInitialized) { Initialized = true; onInitialized?.Invoke(); }
        public bool IsInterstitialReady(string placement) { Calls.Add($"interstitialReady:{placement}"); return InterstitialReady; }
        public void ShowInterstitial(string placement, Action onClosed) { Calls.Add($"showInterstitial:{placement}"); onClosed?.Invoke(); }
        public bool IsRewardedReady(string placement) { Calls.Add($"rewardedReady:{placement}"); return RewardedReady; }
        public void ShowRewarded(string placement, Action<bool> onCompleted) { Calls.Add($"showRewarded:{placement}"); onCompleted?.Invoke(true); }
        public void ShowBanner(string placement, string position) => Calls.Add($"banner:{placement}:{position}");
        public void HideBanner() => Calls.Add("hideBanner");
    }

    public sealed class SvcInfoIapAdapter : IIapStoreAdapter, IIapStoreInfoAdapter
    {
        public int Initializes;
        public event Action Changed;
        public bool IsAvailable => Initializes > 0;
        public bool OwnershipKnown => true;
        public string GetLocalizedPrice(string productId) => null;
        public void RaiseChanged() => Changed?.Invoke();
        public void Initialize(List<ProductDefinition> products, Action<bool> onInitialized) { Initializes++; onInitialized?.Invoke(true); }
        public void Purchase(string productId, Action<bool, string> onComplete) => onComplete?.Invoke(true, productId);
        public void Restore(Action<bool> onComplete) => onComplete?.Invoke(true);
        public bool IsOwned(string productId) => false;
    }

    public sealed class SvcRecordingIapAdapter : IIapStoreAdapter
    {
        public readonly List<string> Calls = new();
        public readonly List<ProductDefinition> InitProducts = new();
        public bool Owned;
        public void Initialize(List<ProductDefinition> products, Action<bool> onInitialized)
        {
            InitProducts.AddRange(products);
            onInitialized?.Invoke(true);
        }
        public void Purchase(string productId, Action<bool, string> onComplete)
        {
            Calls.Add($"purchase:{productId}");
            onComplete?.Invoke(true, productId);
        }
        public void Restore(Action<bool> onComplete) { Calls.Add("restore"); onComplete?.Invoke(true); }
        public bool IsOwned(string productId) => Owned;
    }

    /// <summary>Store adapter whose Dispose runs a callback (a re-entrant Dispose of the service, #453).</summary>
    public sealed class SvcDisposeHookIapAdapter : IIapStoreAdapter, IDisposable
    {
        public Action OnDispose;
        public void Dispose() => OnDispose?.Invoke();
        public void Initialize(List<ProductDefinition> products, Action<bool> onInitialized) => onInitialized?.Invoke(true);
        public void Purchase(string productId, Action<bool, string> onComplete) => onComplete?.Invoke(false, null);
        public void Restore(Action<bool> onComplete) => onComplete?.Invoke(false);
        public bool IsOwned(string productId) => false;
    }

    /// <summary>Audio root provider that keeps its root across service lifetimes (the interface default ReleaseRoot, #302).</summary>
    public sealed class SvcKeptAudioRoot : IAudioRootProvider
    {
        public readonly GameObject Root = new GameObject("SvcKeptAudioRoot");
        public GameObject GetOrCreateRoot() => Root;
    }

    /// <summary>Ad adapter whose Initialize answers only when the test calls <see cref="Answer"/> (R3-05).</summary>
    public sealed class SvcDeferredAdAdapter : IAdNetworkAdapter, IDisposable
    {
        private Action _onInitialized;
        public bool Disposed;
        public void Answer() => _onInitialized?.Invoke();
        public void Dispose() => Disposed = true;
        public void Initialize(Action onInitialized) => _onInitialized = onInitialized;
        public bool IsInterstitialReady(string placement) => true;
        public void ShowInterstitial(string placement, Action onClosed) => onClosed?.Invoke();
        public bool IsRewardedReady(string placement) => true;
        public void ShowRewarded(string placement, Action<bool> onCompleted) => onCompleted?.Invoke(true);
        public void ShowBanner(string placement, string position) { }
        public void HideBanner() { }
    }

    /// <summary>Key-value store that counts DeleteKey calls per key (#300).</summary>
    public sealed class SvcRecordingThrottler : ISaveThrottler
    {
        private readonly Dictionary<string, Action> _pending = new();
        public int Requests;
        public void TryRequestSave(Action a) => TryRequestSave("default", a);
        public void TryRequestSave(string owner, Action a) { Requests++; _pending[owner] = a; }
        public void ForceSave(Action a) => a();
        public void ForceSave(string owner, Action a) => a();
        public float SecondsSinceLastSave => 0f;
        public float GetSecondsSinceLastSave(string owner) => 0f;
        public void Flush() => FlushAll();
        public void Flush(string owner) { if (_pending.Remove(owner, out var a)) a(); }
        public void FlushAll() { foreach (var a in new List<Action>(_pending.Values)) a(); _pending.Clear(); }
    }

    public sealed class SvcDeleteCountingPrefs : IPlayerPrefsService
    {
        private readonly Dictionary<string, string> _store = new();
        public readonly Dictionary<string, int> Deletes = new();
        public int GetInt(string key, int defaultValue = 0) => int.TryParse(GetString(key, null), out int r) ? r : defaultValue;
        public void SetInt(string key, int value) => SetString(key, value.ToString(CultureInfo.InvariantCulture));
        public bool GetBool(string key, bool defaultValue = false) => bool.TryParse(GetString(key, null), out bool r) ? r : defaultValue;
        public void SetBool(string key, bool value) => SetString(key, value.ToString());
        public string GetString(string key, string defaultValue = "") => _store.TryGetValue(key, out var v) ? v : defaultValue;
        public void SetString(string key, string value) => _store[key] = value;
        public float GetFloat(string key, float defaultValue = 0f) => float.TryParse(GetString(key, null), NumberStyles.Float, CultureInfo.InvariantCulture, out float r) ? r : defaultValue;
        public void SetFloat(string key, float value) => SetString(key, value.ToString(CultureInfo.InvariantCulture));
        public long GetLong(string key, long defaultValue = 0L) => long.TryParse(GetString(key, null), NumberStyles.Integer, CultureInfo.InvariantCulture, out long r) ? r : defaultValue;
        public void SetLong(string key, long value) => SetString(key, value.ToString(CultureInfo.InvariantCulture));
        public bool HasKey(string key) => _store.ContainsKey(key);
        public void DeleteKey(string key) { Deletes[key] = Deletes.TryGetValue(key, out int n) ? n + 1 : 1; _store.Remove(key); }
        public int Saves;
        public int FailSaves;
        public void Save() { if (FailSaves > 0) { FailSaves--; throw new InvalidOperationException("save failed"); } Saves++; }
    }

    // ---------------------------------------------------------------------------
    // The suite
    // ---------------------------------------------------------------------------

    public static class ServicesSuite
    {
        private static int _failures;

        // Test-created AudioClips live on the stub object registry; the suite owns them
        // and must destroy them so soak-mode leak probes stay clean.
        private static readonly List<UnityEngine.Object> s_clipsToDestroy = new();

        public static int Run()
        {
            Console.WriteLine();
            Console.WriteLine("===============================================================================");
            Console.WriteLine("[Services] SERVICE-LAYER PROOF: LOCALIZATION/INPUT/AUDIO/UI/SCENES ON REAL RUNTIME");
            Console.WriteLine("===============================================================================");

            _failures = 0;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
            try
            {
                RunLocalization();
                RunHaptics();
                RunInput();
                RunFeedback();
                RunAudio();
                RunAnalytics();
                RunSceneLoader();
                RunNexusTestContext();
                RunUIManager();
                RunAds();
                RunIap();
                RunShare();
                RunReview();
                RunAppUpdate();
                RunNotifications();
                RunReviewR3();
                RunZeroGc();
            }
            catch (Exception ex)
            {
                Check("Suite_InternalError", false, $"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                NexusRuntime.Reset();
                UnityEngine.PlayerPrefs.ClearAll();
                SceneManager.SimulateReset();
                SvcScreenView.Events.Clear();
                SvcScreenView.ClosingHook = null;
                Time.realtimeSinceStartup = 0f;
                foreach (var clip in s_clipsToDestroy) UnityEngine.Object.Destroy(clip);
                s_clipsToDestroy.Clear();
            }

            Console.WriteLine();
            Console.WriteLine(_failures == 0
                ? "[Services] ALL SERVICE-LAYER TESTS PASSED ✓"
                : $"[Services] {_failures} SERVICE-LAYER TEST(S) FAILED ✗");
            return _failures;
        }

        private static void Check(string name, bool ok, string detail)
        {
            Console.WriteLine($"[Services] {(ok ? "PASS" : "FAIL")}  {name}: {detail}");
            ResultSink.Capture("Services", name, ok, detail);
            if (!ok) _failures++;
        }

        // =========================================================================
        // Localization — pure BCL logic, zero Unity surface
        // =========================================================================

        private static void RunLocalization()
        {
            var svc = new LocalizationService();
            bool rtlEnabled = svc.IsRTL == false && svc.FormatRTLIfNeeded("hello") == "hello";
            Check("L1. RTL_Inactive_For_Latin", rtlEnabled, $"IsRTL={svc.IsRTL}");

            svc.SetLanguage("ar");

            string basic = svc.FormatRTLIfNeeded("مرحبا");
            Check("L2. RTL_Reverses_Basic_Arabic", basic == "ابحرم", $"reversed='{basic}'");

            // "م👋ر🌍" must reverse to "🌍ر👋م" — surrogate pairs stay intact (Latin letters keep their order since #187).
            string emoji = svc.FormatRTLIfNeeded("م👋ر🌍");
            Check("L3. RTL_Preserves_Emoji_SurrogatePairs", emoji == "🌍ر👋م", $"reversed='{emoji}'");

            // "م\u064Eر" (meem + combining fatha) must stay glued after reversal.
            string combining = svc.FormatRTLIfNeeded("م\u064Eر");
            Check("L4. RTL_Preserves_CombiningMarks", combining == "رم\u064E", $"reversed='{combining}'");

            var prefs = new FakeSessionPrefs();
            var persisting = new LocalizationService(prefs);
            string changed = null;
            persisting.OnLanguageChanged += lang => changed = lang;
            persisting.SetLanguage("TR");
            bool switched = persisting.CurrentLanguage == "tr" && changed == "tr"
                && prefs.GetString("NT_Language") == "tr" && persisting.IsRTL == false;
            Check("L5. Language_Switch_Normalizes_And_Persists", switched,
                $"lang={persisting.CurrentLanguage} changed={changed} saved={prefs.GetString("NT_Language")}");

            persisting.SetLanguage("ar");
            bool rtl = persisting.IsRTL == true;
            persisting.SetLanguage("he");
            rtl &= persisting.IsRTL;
            persisting.SetLanguage("fa");
            rtl &= persisting.IsRTL;
            persisting.SetLanguage("ur");
            rtl &= persisting.IsRTL;
            persisting.SetLanguage("en");
            rtl &= !persisting.IsRTL;
            Check("L6. IsRTL_For_RTL_Languages", rtl, "ar/he/fa/ur true, en false");

            // Restart simulation: a fresh service must reload the persisted language.
            var reloaded = new LocalizationService(prefs);
            reloaded.InitializeAsync(default).GetAwaiter().GetResult();
            Check("L7. Language_Survives_Restart", reloaded.CurrentLanguage == "en",
                $"current={reloaded.CurrentLanguage}");

            // Fallback chain: current language -> "en" -> fallback param -> key itself.
            reloaded.SetLanguage("de");
            bool fallback = reloaded.GetString("btn_ok") == "OK"
                && reloaded.GetString("never_registered", "fb") == "fb"
                && reloaded.GetString("never_registered") == "never_registered"
                && reloaded.GetString(null, "n") == "n";
            Check("L8. Fallback_Chain_Current_To_En_To_Fallback_To_Key", fallback,
                $"btn_ok(de)='{reloaded.GetString("btn_ok")}'");

            reloaded.RegisterLanguageTable("de", new Dictionary<string, string> { { "btn_ok", "OK (DE)" } });
            reloaded.RegisterKey("de", "custom_key", "custom value");
            bool tables = reloaded.GetString("btn_ok") == "OK (DE)"
                && reloaded.GetString("custom_key") == "custom value"
                && reloaded.GetString("btn_undo") == "Undo";
            Check("L9. RegisterLanguageTable_And_RegisterKey", tables,
                $"btn_ok='{reloaded.GetString("btn_ok")}' custom='{reloaded.GetString("custom_key")}'");

            // Turkish built-in table check after switching from a custom "de" registration.
            reloaded.SetLanguage("tr");
            Check("L10. Builtin_Turkish_Table", reloaded.GetString("btn_undo") == "Geri Al",
                $"btn_undo='{reloaded.GetString("btn_undo")}'");
        }

        // =========================================================================
        // Haptics — platform-gated surface, prefs wiring + no-throw on desktop path
        // =========================================================================

        private static void RunHaptics()
        {
            var prefs = new FakeSessionPrefs();
            var svc = new HapticService();
            svc.PlayerPrefsService = prefs;
            svc.InitializeAsync(default).GetAwaiter().GetResult();
            bool enabledDefault = svc.IsEnabled;
            svc.Vibrate(HapticType.Heavy);
            Check("H1. Enabled_By_Default_And_NoThrow", enabledDefault, $"IsEnabled={enabledDefault}");

            prefs.SetBool("NT_HapticsDisabled", true);
            var disabled = new HapticService { PlayerPrefsService = prefs };
            disabled.InitializeAsync(default).GetAwaiter().GetResult();
            bool disabledViaPrefs = !disabled.IsEnabled;
            disabled.Vibrate(HapticType.Success);
            disabled.Vibrate(HapticType.Light);
            Check("H2. Prefs_Flag_Disables_And_NoThrow", disabledViaPrefs, $"IsEnabled={disabled.IsEnabled}");

            var prefsClear = new FakeSessionPrefs();
            prefsClear.SetBool("NT_HapticsDisabled", false);
            var reEnabled = new HapticService { PlayerPrefsService = prefsClear };
            reEnabled.InitializeAsync(default).GetAwaiter().GetResult();
            Check("H3. Explicit_False_Flag_Stays_Enabled", reEnabled.IsEnabled, $"IsEnabled={reEnabled.IsEnabled}");
        }

        // =========================================================================
        // Input — joystick clamping + signal emission through the real SignalBus
        // =========================================================================

        private static void RunInput()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                ctx.Context.Container.Bind<InputService>(isSingleton: true);
                var input = ctx.Context.Resolve<InputService>();
                var received = new List<PlayerMoveSignal>();
                ctx.Context.SignalBus.Subscribe<PlayerMoveSignal>(s => received.Add(s));

                input.SetVirtualJoystickInput(new Vector2(3f, 4f));
                input.UpdateInput(0.016f);
                bool clamped = Math.Abs(input.MoveInput.magnitude - 1f) < 1e-3
                    && Math.Abs(input.MoveInput.x - 0.6f) < 1e-3
                    && Math.Abs(input.MoveInput.y - 0.8f) < 1e-3;
                Check("I1. Joystick_Clamped_To_Unit_Magnitude", clamped,
                    $"MoveInput={input.MoveInput} (expected ~(0.6, 0.8))");

                bool fired = received.Count == 1
                    && Math.Abs(received[0].Direction.x - 0.6f) < 1e-3
                    && Math.Abs(received[0].Direction.y - 0.8f) < 1e-3
                    && input.IsInputActive;
                Check("I2. PlayerMoveSignal_Fired_With_Clamped_Direction", fired,
                    $"received={received.Count} first={(received.Count > 0 ? received[0].Direction.ToString() : "none")}");

                input.SetVirtualJoystickInput(Vector2.zero);
                input.UpdateInput(0.016f);
                bool idle = !input.IsInputActive && received.Count == 1;
                Check("I3. Idle_Joystick_Fires_No_Signal", idle,
                    $"IsInputActive={input.IsInputActive} received={received.Count}");

                input.SetVirtualJoystickInput(new Vector2(2f, 2f));
                input.UpdateInput(0.016f);
                bool overClamped = Math.Abs(input.MoveInput.magnitude - 1f) < 1e-3 && received.Count == 2;
                Check("I4. Over_Length_Vector_Clamped", overClamped,
                    $"MoveInput={input.MoveInput} received={received.Count}");

                // #156: a provider answers every button unless it is a partial one; the buttons a partial provider does not supply
                // are read by the service itself (false here, where the host has no keys), so the provider's "true" never reaches them
                var full = new PressingProvider();
                input.SetInputProvider(full);
                bool fullOwns = input.GetButton("Cancel") && input.GetButtonDown("Cancel") && input.GetButtonUp("Cancel");
                Check("I5. FullProvider_AnswersEveryButton", fullOwns, $"Cancel read through a plain provider={fullOwns}");

                var partial = new PressingPartialProvider("Jump");
                input.SetInputProvider(partial);
                bool declined = !input.GetButton("Cancel") && !input.GetButtonDown("Cancel") && !input.GetButtonUp("Cancel");
                bool supplied = input.GetButton("Jump") && input.GetButtonDown("Jump") && input.GetButtonUp("Jump");
                Check("I6. PartialProvider_LeavesTheButtonsItDoesNotSupplyToTheService", declined && supplied,
                    $"Cancel left to the service={declined}, Jump answered by the provider={supplied}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // =========================================================================
        // Feedback — preset->haptic mapping + audio handoff through real services
        // =========================================================================

        private static void RunFeedback()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var prefs = new FakeSessionPrefs();
                var haptic = new SvcRecordingHaptic();
                ctx.Context.Container.BindInstance<IPlayerPrefsService>(prefs);
                ctx.Context.Container.BindInstance<IAudioRootProvider>(new DefaultAudioRootProvider());
                ctx.Context.Container.BindInstance<IHapticService>(haptic);
                ctx.Context.Container.Bind<IAudioService, AudioService>(isSingleton: true);
                ctx.Context.Container.Bind<FeedbackService>(isSingleton: true);

                var audio = ctx.Context.Resolve<IAudioService>() as AudioService;
                audio.PlayerPrefsService = prefs;
                audio.InitializeAsync(default).GetAwaiter().GetResult();

                var feedback = ctx.Context.Resolve<FeedbackService>();
                feedback.Play(FeedbackPreset.LightClick);
                feedback.Play(FeedbackPreset.MediumImpact);
                feedback.Play(FeedbackPreset.HeavyImpact);
                feedback.Play(FeedbackPreset.CoinCollect);
                feedback.Play(FeedbackPreset.SuccessFanfare);
                feedback.Play(FeedbackPreset.WarningAlert);
                feedback.Play(FeedbackPreset.ErrorFailure);

                bool mapping = haptic.Calls.Count == 7
                    && haptic.Calls[0] == HapticType.Light
                    && haptic.Calls[1] == HapticType.Medium
                    && haptic.Calls[2] == HapticType.Heavy
                    && haptic.Calls[3] == HapticType.Selection
                    && haptic.Calls[4] == HapticType.Success
                    && haptic.Calls[5] == HapticType.Warning
                    && haptic.Calls[6] == HapticType.Heavy;
                Check("F1. Preset_To_Haptic_Mapping", mapping,
                    $"calls=[{string.Join(",", haptic.Calls)}]");

                // With a preset->clip mapping, Play also hands off to AudioService.
                var clip = new AudioClip("coin");
                s_clipsToDestroy.Add(clip);
                int sfxBefore = CountSfxSources();
                feedback.PresetAudioClips = new Dictionary<FeedbackPreset, AudioClip> { { FeedbackPreset.CoinCollect, clip } };
                haptic.Calls.Clear();
                feedback.Play(FeedbackPreset.CoinCollect);
                int sfxAfter = CountSfxSources();
                bool audioHandoff = haptic.Calls.Count == 1 && sfxAfter == sfxBefore + 1;
                Check("F2. Preset_Audio_Hands_Off_To_AudioService", audioHandoff,
                    $"sfxSources {sfxBefore}->{sfxAfter} haptic={haptic.Calls.Count}");

                // Inverted pitch range must be swapped, not crash (mirrors AudioService guard).
                haptic.Calls.Clear();
                feedback.PlayCustom(clip, HapticType.Medium, 0.9f, 0.5f);
                bool guarded = haptic.Calls.Count == 1 && haptic.Calls[0] == HapticType.Medium;
                Check("F3. PlayCustom_InvertedPitch_NoCrash", guarded,
                    $"haptic={haptic.Calls.Count}");

                feedback.PlayCustom(null, HapticType.Light);
                feedback.PlayCustom(clip, HapticType.Selection, 1f, 1f);
                Check("F4. PlayCustom_Without_Audio_Safe", haptic.Calls.Count == 3,
                    $"haptic={haptic.Calls.Count}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // =========================================================================
        // Audio — volume math, P0.3 state-multiplier, SFX pool cap + steal, dedup
        // =========================================================================

        private static void RunAudio()
        {
            RunAudio_Core();
            RunAudio_PoolAndDedup();
            RunAudio_VoicesAndInterval();
        }

        private static void RunAudio_Core()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var prefs = new FakeSessionPrefs();
                var rootProvider = new DefaultAudioRootProvider();
                ctx.Context.Container.BindInstance<IPlayerPrefsService>(prefs);
                ctx.Context.Container.BindInstance<IAudioRootProvider>(rootProvider);
                ctx.Context.Container.Bind<IAudioService, AudioService>(isSingleton: true);
                var audio = ctx.Context.Resolve<IAudioService>() as AudioService;
                audio.InitializeAsync(default).GetAwaiter().GetResult();

                audio.MasterVolume = 0.8f;
                audio.BgmVolume = 0.5f;
                audio.SfxVolume = 0.6f;
                bool persisted = prefs.GetFloat("NT_AudioMasterVol") == 0.8f
                    && prefs.GetFloat("NT_AudioBgmVol") == 0.5f
                    && prefs.GetFloat("NT_AudioSfxVol") == 0.6f;
                bool clamped = audio.MasterVolume == 0.8f && audio.SfxVolume == 0.6f;
                Check("A1. Volumes_Clamped_And_Persisted", persisted && clamped,
                    $"master={audio.MasterVolume} bgm={audio.BgmVolume} sfx={audio.SfxVolume}");

                audio.MasterVolume = 5f;
                bool clampedDown = audio.MasterVolume == 1f && prefs.GetFloat("NT_AudioMasterVol") == 1f;
                Check("A2. Volume_Clamped_To_Max", clampedDown, $"master={audio.MasterVolume}");

                // P0.3: the state multiplier is transient — must NOT touch PlayerPrefs.
                audio.BgmVolume = 1f;
                int keysBefore = prefs.CountKeys();
                audio.BgmStateMultiplier = 0.4f;
                audio.BgmStateMultiplier = 0.25f;
                int keysAfter = prefs.CountKeys();
                bool notPersisted = keysAfter == keysBefore;
                float effective = 0f;
                var root = rootProvider.GetOrCreateRoot();
                var bgmSources = root.GetComponents<AudioSource>();
                if (bgmSources.Length >= 2) effective = bgmSources[0].volume;
                bool effectiveMath = Math.Abs(effective - (1f * 1f * 0.25f)) < 1e-3;
                Check("A3. BgmStateMultiplier_Not_Persisted_And_Effective", notPersisted && effectiveMath,
                    $"keys {keysBefore}->{keysAfter} effective={effective} (expected 0.25)");

                audio.IsMuted = true;
                var mutedSources = root.GetComponents<AudioSource>();
                bool muted = prefs.GetBool("NT_AudioMuted") && mutedSources[0].volume == 0f
                    && mutedSources[1].volume == 0f;
                Check("A4. Muted_Drives_Effective_Zero_And_Persists", muted,
                    $"volumes={mutedSources[0].volume}/{mutedSources[1].volume}");

                // #447: a setting change is saved at once (a background kill skips OnApplicationQuit); an unchanged value is not.
                var counting = new SvcDeleteCountingPrefs();
                audio.PlayerPrefsService = counting;
                audio.MasterVolume = 0.3f;
                audio.IsMusicMuted = true;
                audio.IsSfxMuted = true;
                int savesAfterChange = counting.Saves;
                audio.MasterVolume = 0.3f;
                audio.IsMusicMuted = true;
                Check("A4b. Setting_Change_Saves_Store_Unchanged_Does_Not", savesAfterChange == 3 && counting.Saves == 3,
                    $"saves after changes={savesAfterChange}, after repeats={counting.Saves} (expected 3/3)");

                // #447 follow-up: with an ISaveThrottler a slider drag requests throttled saves, none at once; one real save after the flush.
                var throttled = new SvcDeleteCountingPrefs();
                var throttler = new SvcRecordingThrottler();
                audio.PlayerPrefsService = throttled;
                audio.SaveThrottler = throttler;
                for (int i = 1; i <= 20; i++) audio.SfxVolume = i / 40f;
                int savesBeforeFlush = throttled.Saves;
                throttler.FlushAll();
                audio.Dispose();
                Check("A4c. Throttled_Setting_Saves_Once_After_Flush", savesBeforeFlush == 0 && throttler.Requests == 20 && throttled.Saves == 1,
                    $"saves before flush={savesBeforeFlush}, requests={throttler.Requests}, saves after flush={throttled.Saves} (expected 0/20/1)");
                // #447 follow-up: a Save that throws leaves the change pending; the throttler's retry of the same action saves it.
                var failing = new SvcDeleteCountingPrefs { FailSaves = 1 };
                var retrying = new SvcRecordingThrottler();
                audio.PlayerPrefsService = failing;
                audio.SaveThrottler = retrying;
                audio.MasterVolume = 0.11f;
                try { retrying.FlushAll(); } catch (InvalidOperationException) { }
                int savesAfterFailure = failing.Saves;
                retrying.FlushAll();
                Check("A4d. Failed_Save_Stays_Pending_For_The_Retry", savesAfterFailure == 0 && failing.Saves == 1,
                    $"saves after the failing flush={savesAfterFailure}, after the retry={failing.Saves} (expected 0/1)");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunAudio_PoolAndDedup()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var prefs = new FakeSessionPrefs();
                var rootProvider = new DefaultAudioRootProvider();
                ctx.Context.Container.BindInstance<IPlayerPrefsService>(prefs);
                ctx.Context.Container.BindInstance<IAudioRootProvider>(rootProvider);
                ctx.Context.Container.Bind<IAudioService, AudioService>(isSingleton: true);
                var audio = ctx.Context.Resolve<IAudioService>() as AudioService;
                audio.InitializeAsync(default).GetAwaiter().GetResult();

                var clip = new AudioClip("sfx");
                s_clipsToDestroy.Add(clip);
                int baseline = CountSfxSources();
                for (int i = 0; i < 40; i++) audio.PlaySfx(clip, 1f, 1f, 1f);
                int sources = CountSfxSources();
                Check("A5. SfxPool_Capped_At_32_Steals_Oldest", sources == baseline + 32 && baseline == 0,
                    $"sfxSources={sources} (cap=32, 40 plays, baseline={baseline}, expected 0->32)");

                // Muted: PlaySfx must return early without touching the pool.
                audio.IsMuted = true;
                int before = CountSfxSources();
                for (int i = 0; i < 10; i++) audio.PlaySfx(clip);
                Check("A6. Muted_PlaySfx_No_Allocation", CountSfxSources() == before,
                    $"sfxSources {before}->{CountSfxSources()}");

                audio.IsMuted = false;
                var root = rootProvider.GetOrCreateRoot();
                var bgm = root.GetComponents<AudioSource>();
                var clipA = new AudioClip("bgm_a");
                var clipB = new AudioClip("bgm_b");
                s_clipsToDestroy.Add(clipA);
                s_clipsToDestroy.Add(clipB);
                audio.PlayBgm(clipA);
                bool first = bgm[0].clip == clipA && bgm[0].isPlaying;
                audio.PlayBgm(clipA);
                bool dedup = bgm[0].clip == clipA && bgm[0].isPlaying;
                audio.PlayBgm(clipB);
                bool switched = bgm[0].clip == clipB && bgm[0].isPlaying;
                audio.StopBgm();
                bool stopped = !bgm[0].isPlaying && bgm[0].clip == null;
                Check("A7. PlayBgm_Deduplicates_SameClip", first && dedup && switched && stopped,
                    $"first={first} dedup={dedup} switched={switched} stopped={stopped}");

                audio.PlaySfx(clip, 1f, 0.9f, 0.5f);
                bool guard = CountSfxSources() > 0;
                Check("A8. InvertedPitch_Guard_NoCrash", guard, $"sfxSources={CountSfxSources()}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // #161: the voice limit is set on the instance the game binds, and a clip can have a minimum interval
        private static void RunAudio_VoicesAndInterval()
        {
            var audio = new AudioService { MaxSfxVoices = 12 };
            var ctx = NexusTestHarness.CreateContext(b =>
            {
                b.BindInstance<IPlayerPrefsService>(new FakeSessionPrefs());
                b.BindInstance<IAudioRootProvider>(new DefaultAudioRootProvider());
                b.BindServiceInstance<IAudioService>(audio);
            }, autoInitialize: true);
            try
            {
                var clipA = new AudioClip("sfx_a");
                var clipB = new AudioClip("sfx_b");
                var hit = new AudioClip("hit");
                var free = new AudioClip("free");
                s_clipsToDestroy.Add(clipA);
                s_clipsToDestroy.Add(clipB);
                s_clipsToDestroy.Add(hit);
                s_clipsToDestroy.Add(free);

                int baseline = CountSfxSources();
                for (int i = 0; i < 20; i++) audio.PlaySfx(clipA);
                int bound = CountSfxSources() - baseline;

                // A lower limit applies from the next effect: the sources above it are not taken again
                audio.MaxSfxVoices = 2;
                for (int i = 0; i < 10; i++) audio.PlaySfx(clipB);
                int lowered = CountSfxSources() - baseline;
                var held = new[] { SfxSourceClip(0), SfxSourceClip(1), SfxSourceClip(2), SfxSourceClip(11) };
                bool lowerApplies = lowered == 12 && held[0] == clipB && held[1] == clipB && held[2] == clipA && held[3] == clipA;
                Check("A9. SfxVoices_SetOnTheBoundInstance_AndALowerLimitAppliesAtOnce", bound == 12 && lowerApplies,
                    $"20 plays with MaxSfxVoices=12 -> {bound} sources; limit 2, 10 plays -> {lowered} sources, 0/1/2/11 holding " +
                    $"{held[0]?.name}/{held[1]?.name}/{held[2]?.name}/{held[3]?.name} (expected sfx_b/sfx_b/sfx_a/sfx_a)");

                audio.MaxSfxVoices = 32;
                audio.SetSfxMinInterval(hit, 0.125f);
                baseline = CountSfxSources();
                Time.realtimeSinceStartup = 10f;
                audio.PlaySfx(hit);
                int first = CountSfxSources() - baseline;
                Time.realtimeSinceStartup = 10.1f;
                audio.PlaySfx(hit);
                int early = CountSfxSources() - baseline;
                Time.realtimeSinceStartup = 10.13f;
                audio.PlaySfx(hit);
                int after = CountSfxSources() - baseline;
                for (int i = 0; i < 3; i++) audio.PlaySfx(free);
                int unlimited = CountSfxSources() - baseline;
                audio.SetSfxMinInterval(hit, 0f);
                audio.PlaySfx(hit);
                int removed = CountSfxSources() - baseline;
                Check("A10. SfxMinInterval_DropsTheClipInsideIt_AndADroppedPlayDoesNotRestartIt",
                    first == 1 && early == 1 && after == 2 && unlimited == 5 && removed == 6,
                    $"sources after t=10 {first}, t=10.1 {early}, t=10.13 {after} (expected 1,1,2); 3 plays of an unlimited clip -> " +
                    $"{unlimited} (expected 5); interval removed -> {removed} (expected 6)");

                audio.SetSfxMinInterval(hit, 0.125f);
                Time.realtimeSinceStartup = 20f;
                audio.PlaySfxAtPosition(hit, Vector3.zero);
                int positioned = CountSfxSources() - baseline;
                Time.realtimeSinceStartup = 20.05f;
                audio.PlaySfxAtPosition(hit, Vector3.zero);
                int positionedEarly = CountSfxSources() - baseline;
                Check("A11. SfxMinInterval_AppliesToPositionedEffects", positioned == 7 && positionedEarly == 7,
                    $"sources after t=20 {positioned}, t=20.05 {positionedEarly} (expected 7,7)");
            }
            finally
            {
                ctx.Dispose();
                audio.Dispose();
            }
        }

        // =========================================================================
        // Analytics — logging path through the real NexusRuntime.Logger resolution
        // =========================================================================

        private static void RunAnalytics()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<IAnalyticsService, AnalyticsService>(isSingleton: true);
                var analytics = ctx.Context.Resolve<IAnalyticsService>();
                analytics.LogEvent("level_start");
                analytics.LogEvent("purchase", new Dictionary<string, object> { { "item", "gems_100" }, { "price", 1.99 } });
                analytics.SetUserProperty("tier", "whale");
                bool logged = logger.Messages.Count == 3
                    && logger.Messages[0] == "[NexusAnalytics] Event: level_start"
                    && logger.Messages[1] == "[NexusAnalytics] Event: purchase | Params: item: gems_100, price: 1.99"
                    && logger.Messages[2] == "[NexusAnalytics] UserProperty: tier = whale";
                Check("AN1. Events_Routed_To_Registered_Logger", logged,
                    $"messages=[{string.Join(" | ", logger.Messages)}]");

                var bare = new AnalyticsService();
                bare.LogEvent("no_logger_no_crash");
                bare.SetUserProperty("k", "v");
                Check("AN2. No_Logger_Registered_NoCrash", true, "3 calls with no logger");

                // AN3 (#159): the fan-out sends every call to each target in order; a target that throws is reported
                // once, through WarnAlways, and the targets after it still receive the call. A null target is refused.
                var calls = new List<string>();
                var fanOut = new AnalyticsFanOut(new SvcAnalyticsRecorder("A", calls), new SvcThrowingAnalytics(),
                    new SvcAnalyticsRecorder("B", calls));
                int before = logger.Messages.Count;
                fanOut.LogEvent("e1");
                fanOut.LogEvent("e2", new Dictionary<string, object> { { "k", 1 } });
                fanOut.SetUserProperty("tier", "whale");
                var warnings = logger.Messages.GetRange(before, logger.Messages.Count - before);
                bool ordered = string.Join(",", calls) == "A:e1,B:e1,A:e2,B:e2,A:tier,B:tier";
                bool reportedOnce = warnings.Count == 1
                    && warnings[0].Contains("SvcThrowingAnalytics.LogEvent('e1') threw InvalidOperationException: sink down");
                bool nullRefused = false;
                try { new AnalyticsFanOut(new SvcAnalyticsRecorder("A", calls), null); }
                catch (ArgumentNullException) { nullRefused = true; }
                Check("AN3. FanOut_Reaches_Every_Target_In_Order_Past_A_Throwing_One", ordered && reportedOnce && nullRefused,
                    $"calls=[{string.Join(",", calls)}] warnings=[{string.Join(" | ", warnings)}] nullRefused={nullRefused}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // =========================================================================
        // SceneLoader — scene flow signals, dedup guard, cancellation, not-found
        // =========================================================================

        private static void RunSceneLoader()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var loader = new SceneLoader(ctx.Context.SignalBus);
                var events = new List<string>();
                ctx.Context.SignalBus.Subscribe<SceneLoadingSignal>(s => events.Add($"loading:{s.SceneName}"));
                ctx.Context.SignalBus.Subscribe<SceneLoadedSignal>(s => events.Add($"loaded:{s.SceneName}"));
                ctx.Context.SignalBus.Subscribe<SceneUnloadedSignal>(s => events.Add($"unloaded:{s.SceneName}"));
                ctx.Context.SignalBus.Subscribe<SceneLoadFailedSignal>(s => events.Add($"failed:{s.SceneName}"));

                SceneManager.SimulateReset();
                SceneManager.SimulateAddScene("Level1", loaded: false);

                // S1: load completes only when the SceneManager operation finishes.
                var load = loader.LoadSceneAsync("Level1");
                bool started = events.Count == 1 && events[0] == "loading:Level1"
                    && SceneManager.SimulatePendingCount == 1;
                SceneManager.SimulateCompleteAll();
                load.GetAwaiter().GetResult();
                bool completed = events.Count == 2 && events[1] == "loaded:Level1";
                Check("S1. Load_Fires_Signals_In_Order", started && completed,
                    $"events=[{string.Join(",", events)}]");

                // S2 (issue #188): a second load of a scene that is loading waits for the same operation; it returned at once,
                // before the scene was there.
                events.Clear();
                var dup1 = loader.LoadSceneAsync("Level1");
                var dup2 = loader.LoadSceneAsync("Level1");
                bool shared = SceneManager.SimulatePendingCount == 1 && !dup2.IsCompleted
                    && events.Count == 1 && events[0] == "loading:Level1";
                SceneManager.SimulateCompleteAll();
                dup1.GetAwaiter().GetResult();
                dup2.GetAwaiter().GetResult();
                bool bothLoaded = events.Count == 2 && events[1] == "loaded:Level1";
                Check("S2. Duplicate_Load_Waits_For_The_Same_Operation", shared && bothLoaded,
                    $"pending={SceneManager.SimulatePendingCount} events=[{string.Join(",", events)}]");

                // S3: unknown scene -> SceneManager returns null -> SceneLoadFailedSignal, no crash.
                events.Clear();
                var missing = loader.LoadSceneAsync("NotInBuild");
                missing.GetAwaiter().GetResult();
                bool notFound = events.Count == 2 && events[0] == "loading:NotInBuild" && events[1] == "failed:NotInBuild"
                    && SceneManager.SimulatePendingCount == 0;
                Check("S3. Missing_Scene_Fires_LoadFailed_NoCrash", notFound,
                    $"events=[{string.Join(",", events)}]");

                // S4 (issue #188): cancelling stops the caller's wait; Unity cannot stop the load, so the scene finishes and is
                // reported loaded. It fired SceneLoadFailedSignal and never SceneLoadedSignal for a scene that loaded.
                events.Clear();
                using (var cts = new CancellationTokenSource())
                {
                    var cancelled = loader.LoadSceneAsync("Level1", LoadSceneMode.Additive, cts.Token);
                    var running = loader.LoadSceneAsync("Level1"); // the same load, waited without a token
                    cts.Cancel();
                    bool aborted = false;
                    try { cancelled.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { aborted = true; }
                    SceneManager.SimulateCompleteAll();
                    running.GetAwaiter().GetResult();
                    bool reportedLoaded = events.Count == 2 && events[0] == "loading:Level1" && events[1] == "loaded:Level1";
                    var afterCancel = loader.LoadSceneAsync("Level1");
                    bool reopened = SceneManager.SimulatePendingCount == 1;
                    SceneManager.SimulateCompleteAll();
                    afterCancel.GetAwaiter().GetResult();
                    Check("S4. Cancelling_Stops_The_Wait_And_The_Scene_Is_Reported_Loaded", aborted && reportedLoaded && reopened,
                        $"aborted={aborted} pending={SceneManager.SimulatePendingCount} events=[{string.Join(",", events)}]");
                }

                // S5: unload fires its signal, a second unload waits for the same operation (issue #188), and an unknown
                // scene unload is a safe no-op.
                events.Clear();
                var unload = loader.UnloadSceneAsync("Level1");
                var unloadAgain = loader.UnloadSceneAsync("Level1");
                bool unloadShared = !unloadAgain.IsCompleted;
                SceneManager.SimulateCompleteAll();
                unload.GetAwaiter().GetResult();
                unloadAgain.GetAwaiter().GetResult();
                var noOp = loader.UnloadSceneAsync("NotLoaded");
                noOp.GetAwaiter().GetResult();
                bool unloaded = events.Count == 1 && events[0] == "unloaded:Level1";
                Check("S5. Unload_Fires_Signal_Duplicate_Waits_Safe_On_Unknown", unloaded && unloadShared,
                    $"shared={unloadShared} events=[{string.Join(",", events)}]");

                // S7 (issue #188): a SceneLoadedSignal subscriber that throws does not turn a finished load into a failed one.
                events.Clear();
                SceneManager.SimulateAddScene("Shop", loaded: false);
                using (ctx.Context.SignalBus.Subscribe<SceneLoadedSignal>(s => { if (s.SceneName == "Shop") throw new InvalidOperationException("a subscriber's own bug"); }))
                {
                    var shop = loader.LoadSceneAsync("Shop");
                    SceneManager.SimulateCompleteAll();
                    bool succeeded = false;
                    try { shop.GetAwaiter().GetResult(); succeeded = true; }
                    catch (Exception) { }
                    Check("S7. Throwing_Loaded_Subscriber_Leaves_The_Load_Succeeded", succeeded && !events.Contains("failed:Shop"),
                        $"succeeded={succeeded} events=[{string.Join(",", events)}]");
                }

                // S6: SetActiveScene only accepts a valid loaded scene.
                SceneManager.SimulateAddScene("Menu", loaded: false);
                loader.SetActiveScene("Menu");
                bool rejected = SceneManager.SimulateActiveScene != "Menu";
                SceneManager.SimulateAddScene("Hud", loaded: true);
                loader.SetActiveScene("Hud");
                bool accepted = SceneManager.SimulateActiveScene == "Hud";
                Check("S6. SetActiveScene_Validates_Loaded", rejected && accepted,
                    $"active='{SceneManager.SimulateActiveScene}'");
            }
            finally
            {
                ctx.Dispose();
                SceneManager.SimulateReset();
            }
        }

        // =========================================================================
        // NexusTestContext / NexusTestHarness — the runtime's own test utilities
        // =========================================================================

        private static void RunNexusTestContext()
        {
            var harness = NexusTestHarness.CreateContext();
            try
            {
                var counter = new TestCounter();
                harness.Context.Container.BindInstance(counter);
                harness.Register<SvcCounterCommand>();
                harness.Register<ServicesTestSignal>();

                harness.Dispatch(new ServicesTestSignal(42));
                harness.Dispatch(new ServicesTestSignal(7));
                bool tracked = harness.GetDispatchedSignalCount<ServicesTestSignal>() == 2
                    && harness.SignalWasDispatched<ServicesTestSignal>()
                    && harness.GetLastDispatchedSignal<ServicesTestSignal>().Value == 7
                    && harness.GetDispatchedSignals<ServicesTestSignal>().Count == 2
                    && counter.Value == 2;
                Check("T1. Register_Dispatch_Tracks_And_Executes", tracked,
                    $"dispatched={harness.GetDispatchedSignalCount<ServicesTestSignal>()} executed={counter.Value}");

                bool asserted = true;
                try
                {
                    harness.AssertSignalNotDispatched<ServicesTestSignal>();
                    asserted = false;
                }
                catch (UnityEngine.Assertions.AssertionException) { }
                Check("T2. AssertSignalNotDispatched_Throws_On_Dispatched", asserted,
                    "AssertionException thrown as expected");

                harness.ClearDispatchedSignals();
                bool cleared = harness.GetDispatchedSignalCount<ServicesTestSignal>() == 0
                    && !harness.SignalWasDispatched<ServicesTestSignal>();
                Check("T3. ClearDispatchedSignals_Resets_Tracking", cleared,
                    $"count={harness.GetDispatchedSignalCount<ServicesTestSignal>()}");

                var missingAttr = new NexusTestContext(harness.Context);
                bool threw = false;
                try { missingAttr.Register<SvcNoHandlerCommand>(); }
                catch (InvalidOperationException) { threw = true; }
                Check("T4. Command_Without_Handler_Throws", threw,
                    $"threw={threw}");

                // #280: Register rejected a command that declares only [RegisterCommand], which the assembly scan accepts
                SvcOnceCommand.Executions = 0;
                string onceError = null;
                try
                {
                    harness.Register<SvcOnceCommand>();
                    harness.Dispatch(new SvcOnceSignal());
                    harness.Dispatch(new SvcOnceSignal());
                }
                catch (Exception ex) { onceError = $"{ex.GetType().Name}: {ex.Message}"; }
                Check("T4b. Register_OfARegisterCommandOnlyCommand_KeepsItsOneShot", onceError == null && SvcOnceCommand.Executions == 1,
                    onceError ?? $"executions={SvcOnceCommand.Executions} (expected 1)");
            }
            finally
            {
                harness.Dispose();
            }

            // Auto-initialize pipeline through NexusTestHarness.CreateContext(configure, true).
            // A real IContextLifecycle's OnConfigure is the documented place for BindService —
            // Context.Configure() resolves the bound lifecycle and calls OnConfigure with its
            // OWN builder, so the service lands in the init pipeline (unlike a standalone builder).
            var auto = NexusTestHarness.CreateContext(
                builder => builder.BindInstance<IContextLifecycle>(new SvcTestLifecycle()),
                autoInitialize: true);
            var flagSvc = auto.Context.Resolve<INexusService>() as SvcFlagService;
            bool pipelineRan = flagSvc?.InitializeCount == 1;
            auto.Dispose();
            Check("T5. CreateContext_AutoInitialize_Runs_Services", pipelineRan,
                $"InitializeCount={flagSvc?.InitializeCount}");

            // Child context: scoped container, independent lifecycle, clean teardown.
            int activeBefore = NexusRuntime.ActiveContexts.Count;
            var parent = NexusTestHarness.CreateContext("parent-scope");
            var child = NexusTestHarness.CreateChildContext(parent, "child-scope");
            try
            {
                bool hierarchy = parent.Context != child.Context && child.Context != null;
                child.Dispose();
                parent.Dispose();
                NexusRuntime.Reset();
                bool cleanup = NexusRuntime.ActiveContexts.Count == 0 && activeBefore >= 0;
                Check("T6. Child_Context_Scoped_And_Clean_Teardown", hierarchy && cleanup,
                    $"hierarchy={hierarchy} activeAfterReset={NexusRuntime.ActiveContexts.Count}");
            }
            finally
            {
                // ContextData is caller-owned (ScriptableObject asset semantics): the context
                // never destroys it, so the suite must, or soak probes see +2 objects/iteration.
                UnityEngine.Object.Destroy(child.Context?.ContextData);
                UnityEngine.Object.Destroy(parent.Context?.ContextData);
            }
        }

        // =========================================================================
        // UIManager — lifecycle order, concurrent-open dedup, modal blocking, pooled
        // reopen (the canonical type-safe UI manager)
        // =========================================================================

        private static void RunUIManager()
        {
            SvcScreenView.Events.Clear();
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var provider = new SvcScreenProvider();
                ctx.Context.Container.BindInstance<IUIAssetProvider>(provider);
                var uiLogger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(uiLogger);
                ctx.Context.Container.Bind<IUIManager, UIManager>(isSingleton: true);
                var ui = ctx.Context.Resolve<IUIManager>() as UIManager;
                ui.InitializeAsync(default).GetAwaiter().GetResult();

                // U1: full open/close cycle with lifecycle callbacks in order.
                var opened = ui.OpenScreenAsync<SvcScreenView>("payload", UILayer.Screen).GetAwaiter().GetResult();
                bool openOrder = SvcScreenView.Events.Count == 2
                    && SvcScreenView.Events[0] == "opening"
                    && SvcScreenView.Events[1] == "opened";
                bool openState = opened != null && ui.IsScreenOpen<SvcScreenView>()
                    && ui.OpenScreenCount == 1 && provider.InstantiateCount == 1
                    && opened.LastArgs as string == "payload";
                SvcScreenView.Events.Clear();
                ui.CloseScreenAsync<SvcScreenView>().GetAwaiter().GetResult();
                bool closeOrder = SvcScreenView.Events.Count == 2
                    && SvcScreenView.Events[0] == "closing"
                    && SvcScreenView.Events[1] == "closed";
                bool closeState = !ui.IsScreenOpen<SvcScreenView>() && ui.OpenScreenCount == 0;
                Check("U1. Open_Close_Lifecycle_In_Order", openOrder && openState && closeOrder && closeState,
                    $"open=[{string.Join(",", SvcScreenView.Events)}] openCount={ui.OpenScreenCount}");

                // U2: a second open of the same screen while one is mid-open is REJECTED
                // (pending-set dedup) — one instantiation only, the duplicate returns null.
                // Uses a FRESH screen type (SvcScreenViewB) so its pool is empty and the
                // first open really suspends on the gated asset provider (a pooled open
                // would complete inline instead of staying pending).
                provider.Gate = new TaskCompletionSource<GameObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                var t1 = ui.OpenScreenAsync<SvcScreenViewB>();
                var timeout = Task.Delay(5000);
                while (ui.PendingScreenCount != 1 && !timeout.IsCompleted)
                {
                    Thread.Sleep(5);
                }
                bool pending = ui.PendingScreenCount == 1;
                // a release player's logger drops LogWarning: the rejection must still reach Unity's log (UI3)
                uiLogger.IsEnabled = false;
                var dupWarnings = new List<string>();
                Action<string, string> dupListen = (level, text) => { if (level == "Warning") dupWarnings.Add(text); };
                UnityEngine.Debug.Logged += dupListen;
                var dup = ui.OpenScreenAsync<SvcScreenViewB>().GetAwaiter().GetResult();
                UnityEngine.Debug.Logged -= dupListen;
                uiLogger.IsEnabled = true;
                bool dupWarned = dupWarnings.Exists(t => t.Contains("already being opened"));
                Check("U2r. Release_Logger_Duplicate_Open_Still_Reaches_Unity_Log", dupWarned, $"unityWarnings={dupWarnings.Count}");
                bool rejected = dup == null;
                provider.CreateWindow();
                var opened1 = t1.GetAwaiter().GetResult();
                bool single = opened1 != null && provider.InstantiateCount == 2
                    && ui.IsScreenOpen<SvcScreenViewB>() && ui.OpenScreenCount == 1;
                Check("U2. Concurrent_Open_Rejects_Duplicate", pending && rejected && single,
                    $"pending={pending} rejected={rejected} instantiated={provider.InstantiateCount} openCount={ui.OpenScreenCount}");
                ui.CloseScreenAsync<SvcScreenViewB>().GetAwaiter().GetResult();

                // U2c (UI2): a throwing close hook still raises ScreenClosed, clears the payload and is logged as an error;
                // a throwing open hook leaves the screen not open.
                var throwingGo = new GameObject("throwing");
                throwingGo.SetActive(false);
                var throwing = throwingGo.AddComponent<SvcThrowingScreen>();
                int closedEvents = 0;
                throwing.ScreenClosed += () => closedEvents++;
                bool closeThrew = false;
                throwing.OnOpeningAsync("payload", default).GetAwaiter().GetResult();
                bool openThrew = false;
                try { throwing.OnOpenedAsync(default).GetAwaiter().GetResult(); } catch (InvalidOperationException) { openThrew = true; }
                bool openClean = openThrew && !throwing.IsOpen && throwing.OpenArgs == null;
                throwing.OnOpeningAsync("payload", default).GetAwaiter().GetResult();
                try { throwing.OnClosedAsync(default).GetAwaiter().GetResult(); } catch (InvalidOperationException) { closeThrew = true; }
                Check("U2c. Throwing_Screen_Hooks_Leave_Clean_State", openClean && !closeThrew && closedEvents == 1
                    && throwing.OpenArgs == null && uiLogger.Messages.Exists(t => t.Contains("closed hook")),
                    $"openClean={openClean} closeThrew={closeThrew} closed={closedEvents} args={throwing.OpenArgs} errors={uiLogger.Messages.Count}");

                // U3: CloseTopScreen closes the most recently opened screen.
                ui.OpenScreenAsync<SvcScreenView>().GetAwaiter().GetResult();
                ui.OpenScreenAsync<SvcScreenViewB>().GetAwaiter().GetResult();
                ui.CloseTopScreenAsync().GetAwaiter().GetResult();
                bool topClosed = !ui.IsScreenOpen<SvcScreenViewB>() && ui.IsScreenOpen<SvcScreenView>();
                Check("U3. CloseTopScreen_Closes_Most_Recent", topClosed,
                    $"B={ui.IsScreenOpen<SvcScreenViewB>()} A={ui.IsScreenOpen<SvcScreenView>()}");

                // U4: a modal screen blocks interactivity on all lower layers.
                ui.OpenScreenAsync<SvcScreenViewB>(layer: UILayer.Modal).GetAwaiter().GetResult();
                var hud = GameObject.Find("HUD");
                var modal = GameObject.Find("Modal");
                bool modalBlocks = hud != null && modal != null
                    && hud.GetComponent<CanvasGroup>().interactable == false
                    && hud.GetComponent<CanvasGroup>().blocksRaycasts == false
                    && modal.GetComponent<CanvasGroup>().interactable == true;
                ui.CloseScreenAsync<SvcScreenViewB>().GetAwaiter().GetResult();
                bool unblocked = hud.GetComponent<CanvasGroup>().interactable == true;
                Check("U4. Modal_Blocks_Lower_Layers_And_Unblocks", modalBlocks && unblocked,
                    $"hudBlocked={modalBlocks} unblocked={unblocked}");

                // U5: snapshot reports open screens with layer + history order.
                ui.CloseScreenAsync<SvcScreenView>().GetAwaiter().GetResult();
                ui.OpenScreenAsync<SvcScreenView>(layer: UILayer.HUD).GetAwaiter().GetResult();
                ui.OpenScreenAsync<SvcScreenViewB>(layer: UILayer.Popup).GetAwaiter().GetResult();
                var snap = ui.GetOpenScreensSnapshot();
                bool snapshot = snap.Count == 2 && snap[0].Name == "SvcScreenView" && snap[1].Name == "SvcScreenViewB"
                    && snap[0].Layer == UILayer.HUD && snap[1].Layer == UILayer.Popup
                    && snap[0].HistoryOrder < snap[1].HistoryOrder;
                Check("U5. Snapshot_Sorted_By_Open_Order", snapshot,
                    $"snapshot=[{string.Join(",", snap.Select(s => s.Name))}]");

                // U6: close pools the instance; reopen reuses the SAME pooled screen
                // (no fresh instantiation).
                int beforeReopen = provider.InstantiateCount;
                var first = ui.GetScreen<SvcScreenView>();
                ui.CloseScreenAsync<SvcScreenView>().GetAwaiter().GetResult();
                var reopened = ui.OpenScreenAsync<SvcScreenView>().GetAwaiter().GetResult();
                bool pooledReuse = reopened != null && ReferenceEquals(first, reopened)
                    && provider.InstantiateCount == beforeReopen;
                Check("U6. Reopen_Reuses_Pooled_Instance", pooledReuse,
                    $"sameInstance={ReferenceEquals(first, reopened)} instantiated={provider.InstantiateCount} (before={beforeReopen}; pooled => no fresh instantiation)");
                int openBeforeCloseAll = ui.OpenScreenCount;
                ui.CloseAllAsync().GetAwaiter().GetResult();
                bool allClosed = openBeforeCloseAll == 2 && ui.OpenScreenCount == 0
                    && ui.GetOpenScreensSnapshot().Count == 0
                    && !ui.IsScreenOpen<SvcScreenView>() && !ui.IsScreenOpen<SvcScreenViewB>();
                Check("U6b. CloseAll_Closes_Every_Open_Screen", allClosed,
                    $"open before={openBeforeCloseAll} after={ui.OpenScreenCount} snapshot={ui.GetOpenScreensSnapshot().Count}");

                // U7: dispose hands every provider instance back and destroys the canvas it created (issue #185);
                // queries and snapshot are safe afterwards.
                ui.Dispose();
                bool disposed = !ui.IsScreenOpen<SvcScreenView>() && ui.OpenScreenCount == 0
                    && ui.GetOpenScreensSnapshot().Count == 0 && ui.PendingScreenCount == 0;
                bool released = provider.ReleaseCount == provider.InstantiateCount;
                bool canvasGone = GameObject.Find("[Nexus_UICanvas]") == null;
                Check("U7. Dispose_Cleans_Screens_And_Canvas", disposed && released && canvasGone,
                    $"IsScreenOpen={ui.IsScreenOpen<SvcScreenView>()} openCount={ui.OpenScreenCount} released={provider.ReleaseCount}/{provider.InstantiateCount} canvasGone={canvasGone}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // ---------------------------------------------------------------------------
        // Ads — adapter-gated surface: no-adapter answers, cooldown, delegation, events
        // ---------------------------------------------------------------------------

        private static void RunAds()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<AdService>(isSingleton: true);
                var ads = ctx.Context.Resolve<AdService>();

                // D1: cooldown enforced against the clock through a bound adapter.
                // (With no adapter no ad is available in any build, so cooldown is observed via an adapter; see D2.)
                var cooldownAdapter = new SvcRecordingAdAdapter();
                ads.SetNetworkAdapter(cooldownAdapter);
                Time.realtimeSinceStartup = 100f;
                ads.SetInterstitialCooldown(30f);
                bool availableBefore = ads.IsInterstitialAvailable("default");
                bool closed = false;
                ads.ShowInterstitial("default", () => closed = true);
                bool blockedOnCooldown = !ads.IsInterstitialAvailable("default");
                Time.realtimeSinceStartup = 131f;
                bool availableAfterElapse = ads.IsInterstitialAvailable("default");
                Check("D1. Interstitial_Cooldown_Enforced", availableBefore && closed && blockedOnCooldown && availableAfterElapse,
                    $"available={availableBefore} closed={closed} blocked={blockedOnCooldown} after31s={availableAfterElapse}");

                // D2: without an adapter no reward is granted (no currency without an impression) and the
                // warning names the missing adapter; since #162 the editor and development players answer the same.
                ads.SetNetworkAdapter(null);
                bool rewarded = true;
                int warningsBefore = logger.Messages.Count;
                ads.ShowRewarded("reward1", ok => rewarded = ok);
                bool warned = logger.Messages.Count == warningsBefore + 1 && logger.Messages[warningsBefore].Contains("No ad network adapter");
                Check("D2. No_Adapter_Reward_Denied_And_Logged", !rewarded && warned && !ads.IsRewardedAvailable("reward1"),
                    $"rewarded={rewarded} warned={warned} available={ads.IsRewardedAvailable("reward1")}");

                // D3: with an adapter bound, every call delegates to it.
                var adapter = new SvcRecordingAdAdapter();
                ads.SetNetworkAdapter(adapter);
                bool initialized = adapter.Initialized;
                bool ready = ads.IsRewardedAvailable("r1") && adapter.Calls.Contains("rewardedReady:r1");
                ads.ShowBanner("b1", "top");
                ads.HideBanner();
                bool rewardedDelegated = false;
                ads.ShowRewarded("r2", _ => rewardedDelegated = true);
                bool delegated = adapter.Calls.Contains("banner:b1:top")
                    && adapter.Calls.Contains("hideBanner")
                    && adapter.Calls.Contains("showRewarded:r2")
                    && rewardedDelegated;
                Check("D3. Adapter_Delegation_EndToEnd", initialized && ready && delegated,
                    $"init={initialized} ready={ready} calls=[{string.Join(",", adapter.Calls)}]");

                // D4: negative cooldown clamps to zero; impression event fires.
                ads.SetInterstitialCooldown(-10f);
                Time.realtimeSinceStartup = 200f;
                bool instantlyAvailable = ads.IsInterstitialAvailable("default");
                string net = null; double rev = -1; string place = null;
                ads.OnImpressionRecorded += (n, r, p) => { net = n; rev = r; place = p; };
                ads.RaiseImpression("admob", 0.42, "default");
                bool impression = net == "admob" && Math.Abs(rev - 0.42) < 1e-6 && place == "default";
                Check("D4. Cooldown_Clamped_And_Impression_Event", instantlyAvailable && impression,
                    $"available={instantlyAvailable} impression=({net},{rev},{place})");

                // D4c (issue #135): the impression reached games as (network, value, placement) only, so an AdMob game logged
                // its revenue under a hard-coded currency. The full impression reaches OnAdImpression, the old event still fires,
                // and the three-value raise reaches the new event with no currency rather than a guessed one.
                var impressions = new List<AdImpression>();
                ads.OnAdImpression += impressions.Add;
                net = null;
                ads.RaiseImpression(new AdImpression("admob", "level_end", "Interstitial", 0.0031, "EUR", "precise"));
                bool oldFromStruct = net == "admob" && place == "level_end" && Math.Abs(rev - 0.0031) < 1e-9;
                ads.RaiseImpression("levelplay", 0.5, "shop");
                bool full = impressions.Count == 2
                    && impressions[0].Network == "admob" && impressions[0].Placement == "level_end"
                    && impressions[0].Format == "Interstitial" && Math.Abs(impressions[0].Value - 0.0031) < 1e-9
                    && impressions[0].Currency == "EUR" && impressions[0].Precision == "precise";
                bool oldStillFires = oldFromStruct && net == "levelplay" && place == "shop";
                bool threeValues = impressions.Count == 2 && impressions[1].Network == "levelplay"
                    && impressions[1].Currency == null && impressions[1].Format == null && Math.Abs(impressions[1].Value - 0.5) < 1e-9;
                Check("D4c. Impression_Carries_Format_Currency_And_Precision", full && oldStillFires && threeValues,
                    $"count={impressions.Count} full={full} old=({net},{place}) threeValues={threeValues}");

                // D4d (issue #454): a throwing OnAdImpression subscriber hid the impression from the later subscribers and from
                // every OnImpressionRecorded subscriber (revenue analytics), and the exception reached the provider callback.
                var isolated = new AdService();
                int detailedHeard = 0, recordedHeard = 0;
                bool leaked = false;
                isolated.OnAdImpression += _ => throw new InvalidOperationException("subscriber bug");
                isolated.OnAdImpression += _ => detailedHeard++;
                isolated.OnImpressionRecorded += (_, _, _) => throw new InvalidOperationException("subscriber bug");
                isolated.OnImpressionRecorded += (_, _, _) => recordedHeard++;
                try { isolated.RaiseImpression("admob", 0.1, "p"); } catch { leaked = true; }
                isolated.Dispose();
                isolated.RaiseImpression("admob", 0.1, "p");
                Check("D4d. Throwing_Impression_Subscriber_Does_Not_Hide_The_Impression", !leaked && detailedHeard == 1 && recordedHeard == 1,
                    $"leaked={leaked} detailed={detailedHeard} recorded={recordedHeard} (expected false/1/1; none after Dispose)");

                // D4b (issue #99): without the ad family's bridge nothing raised ReadyChanged when AdService's own
                // interstitial cooldown ended, so a UI that follows the event kept its button hidden.
                var tick = new TickService();
                var paced = new AdService { TickService = tick };
                _ = paced.InitializeAsync(default);
                paced.SetNetworkAdapter(new SvcRecordingAdAdapter());
                int wakes = 0;
                paced.ReadyChanged += () => wakes++;
                Time.realtimeSinceStartup = 300f;
                paced.SetInterstitialCooldown(30f);
                paced.ShowInterstitial("default");
                Time.realtimeSinceStartup = 329.9f;
                tick.OnTick(0.016f);
                int inside = wakes;
                Time.realtimeSinceStartup = 330.1f;
                tick.OnTick(0.016f);
                tick.OnTick(0.016f);
                int atEnd = wakes;
                bool availableAtEnd = paced.IsInterstitialAvailable("default");
                paced.ShowInterstitial("default");
                paced.Dispose();
                Time.realtimeSinceStartup = 400f;
                tick.OnTick(0.016f);
                Check("D4b. InterstitialCooldownEnd_RaisesReadyChanged_Once_WithoutTheBridge",
                    inside == 0 && atEnd == 1 && availableAtEnd && wakes == 1,
                    $"events inside the 30 s cooldown={inside}, at its end over two ticks={atEnd} (expected 1), available then={availableAtEnd}, after Dispose={wakes - atEnd} (expected 0)");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // =========================================================================
        // IAP — adapter-gated purchases: catalog, graceful no-adapter fallback, delegation
        // =========================================================================

        // #134: the share service never claims a share it did not make, and says why in every build's log. The harness
        // is a player that is neither Android nor the editor, so it takes the unsupported-platform path.
        private static void RunShare()
        {
            var ctx = NexusTestHarness.CreateContext();
            string missing = Path.Combine(Program.TempRoot, "nexus-share-missing-" + Guid.NewGuid().ToString("N") + ".json");
            string existing = Path.Combine(Program.TempRoot, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(existing, string.Empty);
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<IShareService, ShareService>(isSingleton: true);
                var share = ctx.Context.Resolve<IShareService>();

                bool missingShared = share.ShareFile(missing, "application/json", "Telemetry");
                Check("SH1. ShareFile_OfAMissingFile_SharesNothing_AndWarnsWithThePath",
                    !missingShared && logger.Messages.Exists(m => m.Contains(missing)),
                    $"shared={missingShared} log=[{string.Join(" | ", logger.Messages)}]");

                logger.Messages.Clear();
                bool textShared = share.ShareText("My score: 120", "Share");
                bool fileShared = share.ShareFile(existing, "text/plain", "Share");
                Check("SH2. Sharing_OnAPlatformWithoutIt_ReturnsFalse_AndWarnsForEachCall",
                    !textShared && !fileShared && logger.Messages.Count == 2 && logger.Messages.TrueForAll(m => m.Contains("nothing was shared")),
                    $"text={textShared} file={fileShared} log=[{string.Join(" | ", logger.Messages)}]");
            }
            finally
            {
                File.Delete(existing);
                ctx.Dispose();
            }
        }

        // #272: a build without a store says so once, not on every request a game makes at each level end.
        private static void RunReview()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<IReviewService, UnavailableReviewService>(isSingleton: true);
                var review = ctx.Context.Resolve<IReviewService>();

                var first = review.RequestReviewAsync(default).GetAwaiter().GetResult();
                var second = review.RequestReviewAsync(default).GetAwaiter().GetResult();
                Check("RV1. UnavailableReview_AnswersUnavailable_AndWarnsOnce",
                    first == ReviewOutcome.Unavailable && second == ReviewOutcome.Unavailable
                        && logger.Messages.Count == 1 && logger.Messages[0].Contains("No store review provider"),
                    $"first={first} second={second} log=[{string.Join(" | ", logger.Messages)}]");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunAppUpdate()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<IAppUpdateService, UnavailableAppUpdateService>(isSingleton: true);
                var update = ctx.Context.Resolve<IAppUpdateService>();

                var check = update.CheckAsync(default).GetAwaiter().GetResult();
                var start = update.StartUpdateAsync(AppUpdateFlow.Immediate, default).GetAwaiter().GetResult();
                var complete = update.CompleteUpdateAsync(default).GetAwaiter().GetResult();
                Check("AU1. UnavailableAppUpdate_FindsNoStore_AndWarnsOnce",
                    check.Availability == AppUpdateAvailability.StoreUnavailable && start == AppUpdateOutcome.Unavailable && !complete
                        && logger.Messages.Count == 1 && logger.Messages[0].Contains("No store update provider"),
                    $"check={check.Availability} start={start} complete={complete} log=[{string.Join(" | ", logger.Messages)}]");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunNotifications()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<INotificationService, UnavailableNotificationService>(isSingleton: true);
                var notifications = ctx.Context.Resolve<INotificationService>();

                bool threwBeforeChannel = false;
                try { notifications.Schedule("Title", "Text", DateTime.Now); }
                catch (InvalidOperationException) { threwBeforeChannel = true; }
                Check("NT2. Schedule_BeforeSetChannel_Throws",
                    threwBeforeChannel && logger.Messages.Count == 0, $"threw={threwBeforeChannel} log=[{string.Join(" | ", logger.Messages)}]");

                notifications.SetChannel("reminders", "Reminders", "Progress reminders");
                int id = notifications.Schedule("Title", "Text", DateTime.Now.AddMinutes(5));
                var permission = notifications.RequestPermissionAsync(default).GetAwaiter().GetResult();
                Check("NT1. UnavailableNotifications_ScheduleNothing_AndWarnOnce",
                    id == -1 && permission == NotificationPermission.Unavailable && notifications.Permission == NotificationPermission.Unavailable
                        && notifications.TakeOpenedWith() == null
                        && logger.Messages.Count == 1 && logger.Messages[0].Contains("No notification provider"),
                    $"id={id} permission={permission} log=[{string.Join(" | ", logger.Messages)}]");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunIap()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var logger = new SvcLoggerRecorder();
                ctx.Context.Container.BindInstance<ILoggerService>(logger);
                ctx.Context.Container.Bind<IapService>(isSingleton: true);
                var iap = ctx.Context.Resolve<IapService>();

                // D5: product catalog registration + lookup.
                iap.RegisterProducts(
                    new ProductDefinition { Id = "gems_100", Type = ProductType.Consumable, PriceString = "$0.99" },
                    new ProductDefinition { Id = "vip_1mo", Type = ProductType.Subscription },
                    null,
                    new ProductDefinition { Id = "" });
                bool catalog = iap.GetProduct("gems_100") != null
                    && iap.GetProduct("gems_100").Type == ProductType.Consumable
                    && iap.GetProduct("vip_1mo").Type == ProductType.Subscription
                    && iap.GetProduct("missing") == null;
                Check("D5. Product_Catalog_Registration", catalog,
                    $"gems={iap.GetProduct("gems_100")?.PriceString} vip={iap.GetProduct("vip_1mo")?.Id ?? "null"} missing={iap.GetProduct("missing") == null}");

                // D5b (#163): a product registered without a price has none; the old "$0.99" default showed a price
                // nobody set until the store answered.
                string unpriced = iap.GetLocalizedPrice("vip_1mo");
                Check("D5b. Unpriced_Product_Shows_No_Price", iap.GetProduct("vip_1mo").PriceString == null && unpriced == null,
                    $"catalog={iap.GetProduct("vip_1mo").PriceString ?? "null"} localized={unpriced ?? "null"}");

                // D5c (issue #453): after Dispose SetStoreAdapter stored the new adapter, started it and subscribed to it, and
                // nothing disposed it later (a store connection could stay open). It is refused, as AdService refuses.
                var disposedIap = new IapService();
                disposedIap.Dispose();
                var lateStore = new SvcInfoIapAdapter();
                int lateChanged = 0;
                disposedIap.StoreChanged += () => lateChanged++;
                bool refused = false;
                try { disposedIap.SetStoreAdapter(lateStore); } catch (ObjectDisposedException) { refused = true; }
                lateStore.RaiseChanged();
                Check("D5c. SetStoreAdapter_After_Dispose_Is_Refused_And_Not_Started", refused && lateStore.Initializes == 0 && lateChanged == 0,
                    $"refused={refused} initializes={lateStore.Initializes} storeChanged={lateChanged} (expected true/0/0)");

                // D6: no adapter → graceful failure, no throw (P0.2 fix).
                bool ok = true; string msg = null;
                iap.PurchaseProduct("gems_100", (o, m) => { ok = o; msg = m; });
                bool purchaseFailed = !ok && msg == "store_unavailable";
                bool restoreOk = true;
                iap.RestorePurchases(r => restoreOk = r);
                bool restoreFailed = !restoreOk;
                bool logged = logger.Messages.Count == 2;
                bool ownedWithoutAdapter = iap.IsProductOwned("gems_100");
                bool availableWithoutAdapter = iap.IsStoreAvailable;
                Check("D6. No_Adapter_Graceful_Failure", purchaseFailed && restoreFailed && logged && !ownedWithoutAdapter && !availableWithoutAdapter,
                    $"ok={ok} msg={msg} restoreOk={restoreOk} logged={logger.Messages.Count} owned={ownedWithoutAdapter} available={availableWithoutAdapter}");

                // D5d (issue #453 follow-up): the replaced adapter's Dispose disposes this service; the new adapter was stored
                // before that and must not be started once the service no longer owns it.
                var reentrantIap = new IapService();
                var reentrantPrevious = new SvcDisposeHookIapAdapter { OnDispose = reentrantIap.Dispose };
                reentrantIap.SetStoreAdapter(reentrantPrevious);
                var droppedStore = new SvcInfoIapAdapter();
                reentrantIap.SetStoreAdapter(droppedStore);
                Check("D5d. SetStoreAdapter_Does_Not_Start_An_Adapter_A_Reentrant_Dispose_Dropped", droppedStore.Initializes == 0,
                    $"initializes={droppedStore.Initializes} (expected 0)");

                // D6r (#198): a release player's logger drops LogWarning, so a failure must still reach Unity's log.
                logger.IsEnabled = false;
                var unityWarnings = new List<string>();
                Action<string, string> listen = (level, text) => { if (level == "Warning") unityWarnings.Add(text); };
                UnityEngine.Debug.Logged += listen;
                int recorded = logger.Messages.Count;
                iap.PurchaseProduct("gems_100", (o, m) => { });
                UnityEngine.Debug.Logged -= listen;
                logger.IsEnabled = true;
                bool releaseWarned = unityWarnings.Exists(t => t.Contains("PurchaseProduct('gems_100') called without a store adapter"));
                Check("D6r. Release_Logger_Failure_Still_Reaches_Unity_Log", releaseWarned && logger.Messages.Count == recorded,
                    $"unityWarnings={unityWarnings.Count} warned={releaseWarned} recorderGrew={logger.Messages.Count - recorded}");

                // D7: with an adapter bound, purchase/restore/ownership delegate.
                var adapter = new SvcRecordingIapAdapter();
                iap.SetStoreAdapter(adapter);
                bool initProducts = adapter.InitProducts.Count == 2
                    && adapter.InitProducts.Exists(p => p.Id == "gems_100")
                    && adapter.InitProducts.Exists(p => p.Id == "vip_1mo");
                bool purchaseOk = false; string purchaseMsg = null;
                iap.PurchaseProduct("gems_100", (o, m) => { purchaseOk = o; purchaseMsg = m; });
                bool restoreDelegated = false;
                iap.RestorePurchases(r => restoreDelegated = r);
                adapter.Owned = true;
                bool ownedViaAdapter = iap.IsProductOwned("gems_100");
                Check("D7. Adapter_Delegation_EndToEnd", initProducts && purchaseOk && purchaseMsg == "gems_100"
                        && adapter.Calls.Contains("purchase:gems_100") && restoreDelegated && ownedViaAdapter,
                    $"initProducts={initProducts} purchaseOk={purchaseOk} calls=[{string.Join(",", adapter.Calls)}] owned={ownedViaAdapter}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        // =========================================================================
        // Zero-GC — steady-state service hot paths must not allocate (<=128 B / 2k ops)
        // =========================================================================

        // =========================================================================
        // Review R3 (issues #300, #301, #302, #314): services, BigDouble, logging
        // =========================================================================

        private static void RunReviewR3()
        {
            var ctx = NexusTestHarness.CreateContext();
            var logger = new SvcLoggerRecorder();
            ctx.Context.Container.BindInstance<ILoggerService>(logger);
            try
            {
                RunR3_Economy(logger);
                RunR3_Progression();
                RunR3_Audio();
                RunR3_UIManager(ctx, logger);
                RunR3_Ads(ctx);
                RunR3_NexusLog();
                RunR3_Analytics(logger);
                RunR3_BigDouble();
                RunR3_Localization(logger);
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunR3_Economy(SvcLoggerRecorder logger)
        {
            // #300: the legacy long key of a BigDouble currency is deleted by the first flush only.
            var prefs = new SvcDeleteCountingPrefs();
            prefs.SetLong("NT_Eco_r3gems", 7);
            var economy = new EconomyService { PlayerPrefsService = prefs };
            for (int i = 0; i < 10; i++) economy.EarnBig("r3gems", new BigDouble(1));
            prefs.Deletes.TryGetValue("NT_Eco_r3gems", out int deletes);
            var saved = ((IPlayerPrefsService)prefs).GetBigDouble("NT_EcoBig_r3gems", BigDouble.Zero);
            Check("R3-01. Economy_Flush_Deletes_The_Legacy_Key_Of_A_Big_Currency_Once",
                deletes == 1 && !prefs.HasKey("NT_Eco_r3gems") && Math.Abs((double)saved - 17) < 1e-9,
                $"deletes={deletes} legacyKey={prefs.HasKey("NT_Eco_r3gems")} saved={saved} (expected 1, False, 17)");
            economy.Dispose();

            // R3-13: an Earn capped at long.MaxValue logs once per currency in every build, naming EarnBig.
            var capped = new EconomyService { PlayerPrefsService = new FakeSessionPrefs() };
            capped.Earn("r3cap", long.MaxValue - 5);
            int before = logger.Messages.Count;
            capped.Earn("r3cap", 10);
            capped.Earn("r3cap", 10);
            var capWarnings = logger.Messages.Skip(before).Where(m => m != null && m.Contains("EarnBig")).ToList();
            Check("R3-13. Economy_Earn_Capped_At_Long_Max_Logs_Once",
                capped.GetBalance("r3cap") == long.MaxValue && capWarnings.Count == 1,
                $"balance={capped.GetBalance("r3cap")} warnings=[{string.Join(" | ", capWarnings)}]");
            capped.Dispose();
        }

        private static void RunR3_Progression()
        {
            // #301: 1.15f widens to 1.149999976..., so the truncating cast gave 114 and 174; the cost rounds to the nearest whole.
            var progression = new ProgressionService();
            long l2 = progression.CalculateUpgradeCost(100, 2);
            long l5 = progression.CalculateUpgradeCost(100, 5);
            long linear3 = progression.CalculateUpgradeCost(100, 3, 1.15f, CurveType.Linear);
            long below1 = progression.CalculateUpgradeCost(100, 3, 0.9f);
            Check("R3-02. Progression_UpgradeCost_Rounds_To_The_Designed_Value",
                l2 == 115 && l5 == 175 && linear3 == 130 && below1 == 100,
                $"L2={l2} L5={l5} linearL3={linear3} below1={below1} (expected 115, 175, 130, 100)");
        }

        private static void RunR3_Audio()
        {
            // #302: with a root the provider keeps, Dispose stops and removes the sources the service added.
            var keeper = new SvcKeptAudioRoot();
            try
            {
                for (int reload = 0; reload < 2; reload++)
                {
                    var audio = new AudioService { AudioRootProvider = keeper };
                    audio.InitializeAsync(default).GetAwaiter().GetResult();
                    var clip = new AudioClip("r3_bgm");
                    s_clipsToDestroy.Add(clip);
                    audio.PlayBgm(clip);
                    audio.Dispose();
                }
                var live = keeper.Root.GetComponents<AudioSource>().Where(s => s).ToArray();
                int playing = live.Count(s => s.isPlaying);
                bool rootAlive = keeper.Root;
                Check("R3-03. Audio_Dispose_Removes_Its_Sources_From_A_Kept_Root",
                    live.Length == 0 && playing == 0 && rootAlive,
                    $"liveSources={live.Length} playing={playing} rootAlive={rootAlive} (expected 0, 0, True)");
            }
            finally
            {
                UnityEngine.Object.Destroy(keeper.Root);
            }
        }

        private static void RunR3_UIManager(NexusTestContext ctx, SvcLoggerRecorder logger)
        {
            // R3-04: an open of a screen that is closing returns null and says so in every build.
            ctx.Context.Container.BindInstance<IUIAssetProvider>(new SvcScreenProvider());
            ctx.Context.Container.Bind<IUIManager, UIManager>(isSingleton: true);
            var ui = ctx.Context.Resolve<IUIManager>() as UIManager;
            ui.InitializeAsync(default).GetAwaiter().GetResult();
            ui.OpenScreenAsync<SvcScreenView>().GetAwaiter().GetResult();
            Task<SvcScreenView> reopen = null;
            SvcScreenView.ClosingHook = () => reopen = ui.OpenScreenAsync<SvcScreenView>();
            int before = logger.Messages.Count;
            try { ui.CloseScreenAsync<SvcScreenView>().GetAwaiter().GetResult(); }
            finally { SvcScreenView.ClosingHook = null; }
            var reopened = reopen?.GetAwaiter().GetResult();
            var warned = logger.Messages.Skip(before).Where(m => m != null && m.Contains("SvcScreenView") && m.Contains("closing")).ToList();
            Check("R3-04. UIManager_Open_While_Closing_Returns_Null_And_Logs",
                reopen != null && reopened == null && warned.Count == 1,
                $"called={reopen != null} reopened={(reopened == null ? "null" : "screen")} warnings=[{string.Join(" | ", warned)}]");
            ui.Dispose();
        }

        private static void RunR3_Ads(NexusTestContext ctx)
        {
            // R3-05: the late init answer of a replaced adapter does not mark the service initialized, and the replaced one is disposed.
            ctx.Context.Container.Bind<AdService>(isSingleton: true);
            var ads = ctx.Context.Resolve<AdService>();
            var first = new SvcDeferredAdAdapter();
            var second = new SvcDeferredAdAdapter();
            ads.SetNetworkAdapter(first);
            ads.SetNetworkAdapter(second);
            int readyChanges = 0;
            ads.ReadyChanged += () => readyChanges++;
            first.Answer();
            bool ignored = !ads.IsInitialized && readyChanges == 0;
            second.Answer();
            Check("R3-05. Ads_Replaced_Adapter_Late_Init_Ignored_And_Disposed",
                ignored && ads.IsInitialized && first.Disposed && !second.Disposed,
                $"ignored={ignored} initializedAfterCurrent={ads.IsInitialized} firstDisposed={first.Disposed} secondDisposed={second.Disposed}");
        }

        private static void RunR3_NexusLog()
        {
            // R3-06: NexusLog.Error logs the exception and the context line with and without a logger, and never logs a null exception.
            var unity = new List<string>();
            Action<string, string> onLog = (level, message) => unity.Add($"{level}:{message}");
            UnityEngine.Debug.Logged += onLog;
            var recorder = new SvcLoggerRecorder();
            try
            {
                NexusLog.Reset();
                NexusLog.Error("R3", "op", null, new InvalidOperationException("boom"));
                NexusLog.Error("R3", "op", null, "msg", new InvalidOperationException("bang"));
                NexusLog.Error("R3", "op", null, "plain", null);
                var withoutLogger = string.Join(",", unity);
                NexusLog.Initialize(recorder);
                NexusLog.Error("R3", "op", null, new InvalidOperationException("boom"));
                NexusLog.Error("R3", "op", null, "msg", new InvalidOperationException("bang"));
                NexusLog.Error("R3", "op", null, "plain", null);
                var withLogger = string.Join(",", recorder.Messages.Select(m => m ?? "<null>"));
                const string expectedUnity = "Exception:boom,Error:[Nexus][R3][op] boom,Exception:bang,Error:[Nexus][R3][op] msg | bang,Error:[Nexus][R3][op] plain";
                const string expectedLogger = "boom,[Nexus][R3][op] boom,bang,[Nexus][R3][op] msg | bang,[Nexus][R3][op] plain";
                Check("R3-06. NexusLog_Error_Logs_The_Same_With_And_Without_A_Logger",
                    withoutLogger == expectedUnity && withLogger == expectedLogger,
                    $"without=[{withoutLogger}] with=[{withLogger}]");
            }
            finally
            {
                UnityEngine.Debug.Logged -= onLog;
                NexusLog.Reset();
            }
        }

        private static void RunR3_Analytics(SvcLoggerRecorder logger)
        {
            // R3-07: with the log dropped (a release player's logger), the default analytics builds nothing.
            var analytics = new AnalyticsService();
            var parameters = new Dictionary<string, object> { { "item", "gems_100" }, { "price", 1.99 } };
            logger.IsEnabled = false;
            try
            {
                analytics.LogEvent("warm", parameters);
                long alloc = MeasuredAllocations(() =>
                {
                    for (int i = 0; i < 100; i++)
                    {
                        analytics.LogEvent("level_start");
                        analytics.LogEvent("purchase", parameters);
                        analytics.SetUserProperty("tier", "whale");
                    }
                });
                Check("R3-07. Analytics_Builds_Nothing_When_The_Log_Is_Dropped", alloc == 0,
                    $"allocated={alloc} bytes for 300 calls (expected 0)");
            }
            finally
            {
                logger.IsEnabled = true;
            }
        }

        private static void RunR3_BigDouble()
        {
            // R3-08: a value that rounds up to 1000 of a suffix moves to the next suffix.
            string rounded = new BigDouble(999999).ToString();
            string below = new BigDouble(999994).ToString();
            Check("R3-08. BigDouble_Rounding_Up_To_1000_Moves_To_The_Next_Suffix",
                rounded == "1.00M" && below == "999.99K",
                $"999999='{rounded}' 999994='{below}' (expected '1.00M', '999.99K')");
        }

        private static void RunR3_Localization(SvcLoggerRecorder logger)
        {
            // R3-09: one malformed language table is logged and skipped; the others load and the service starts.
            var provider = new JsonLocalizationTableProvider(new Dictionary<string, string>
            {
                { "de", "{ not json" },
                { "fr", "{\"r3_hello\": \"bonjour\"}" }
            });
            var localization = new LocalizationService(new FakeSessionPrefs(), provider);
            int before = logger.Messages.Count;
            string error = null;
            try { localization.InitializeAsync(default).GetAwaiter().GetResult(); }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            localization.SetLanguage("fr");
            string text = localization.GetString("r3_hello");
            var warned = logger.Messages.Skip(before).Where(m => m != null && m.Contains("'de'")).ToList();
            Check("R3-09. Localization_Malformed_Table_Is_Logged_And_Skipped",
                error == null && text == "bonjour" && warned.Count == 1,
                $"error={error ?? "none"} fr='{text}' warnings=[{string.Join(" | ", warned)}]");
        }

        private static void RunZeroGc()
        {
            RunZeroGc_Input();
            RunZeroGc_Audio();
            RunZeroGc_Localization();
            RunZeroGc_Haptics();
        }

        private static long MeasuredAllocations(Action action)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long start = GC.GetAllocatedBytesForCurrentThread();
            action();
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        private static void RunZeroGc_Input()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                ctx.Context.Container.Bind<InputService>(isSingleton: true);
                var input = ctx.Context.Resolve<InputService>();
                int fired = 0;
                ctx.Context.SignalBus.Subscribe<PlayerMoveSignal>(_ => fired++);

                input.SetVirtualJoystickInput(new Vector2(3f, 4f));
                for (int i = 0; i < 100; i++) input.UpdateInput(0.016f);

                long alloc = MeasuredAllocations(() =>
                {
                    for (int i = 0; i < 2000; i++) input.UpdateInput(0.016f);
                });
                Check("G1. Input_Update_And_Fire_ZeroGC", alloc <= 128 && fired == 2100,
                    $"allocated={alloc} bytes for 2000 updates (limit <=128), fired={fired}");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunZeroGc_Audio()
        {
            var ctx = NexusTestHarness.CreateContext();
            try
            {
                var prefs = new FakeSessionPrefs();
                var rootProvider = new DefaultAudioRootProvider();
                ctx.Context.Container.BindInstance<IPlayerPrefsService>(prefs);
                ctx.Context.Container.BindInstance<IAudioRootProvider>(rootProvider);
                ctx.Context.Container.Bind<IAudioService, AudioService>(isSingleton: true);
                var audio = ctx.Context.Resolve<IAudioService>() as AudioService;
                audio.InitializeAsync(default).GetAwaiter().GetResult();

                var clip = new AudioClip("sfx");
                s_clipsToDestroy.Add(clip);
                for (int i = 0; i < 32; i++) audio.PlaySfx(clip);

                long alloc = MeasuredAllocations(() =>
                {
                    for (int i = 0; i < 2000; i++) audio.PlaySfx(clip);
                });

                // #161: with a minimum interval the plays are both taken and dropped
                var hit = new AudioClip("hit");
                s_clipsToDestroy.Add(hit);
                audio.SetSfxMinInterval(hit, 0.125f);
                Time.realtimeSinceStartup = 500f;
                for (int i = 0; i < 10; i++) { Time.realtimeSinceStartup += 0.05f; audio.PlaySfx(hit); }
                long intervalAlloc = MeasuredAllocations(() =>
                {
                    for (int i = 0; i < 2000; i++) { Time.realtimeSinceStartup += 0.05f; audio.PlaySfx(hit); }
                });
                Check("G2. Audio_PlaySfx_PoolWarmed_ZeroGC", alloc <= 128 && intervalAlloc <= 128,
                    $"allocated={alloc} bytes for 2000 pool-warmed plays, {intervalAlloc} for 2000 with a minimum interval (limit <=128 each)");
            }
            finally
            {
                ctx.Dispose();
            }
        }

        private static void RunZeroGc_Localization()
        {
            var prefs = new FakeSessionPrefs();
            var svc = new LocalizationService(prefs);
            for (int i = 0; i < 100; i++) svc.GetString("btn_ok");
            svc.SetLanguage("tr");
            for (int i = 0; i < 100; i++) { svc.GetString("btn_undo"); svc.GetString("missing_key", "fb"); }

            long alloc = MeasuredAllocations(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    svc.GetString("btn_ok");
                    svc.GetString("btn_undo");
                    svc.GetString("missing_key", "fb");
                }
            });

            // A right-to-left language reverses each text; the reversal is kept per text (issue #229).
            svc.RegisterLanguageTable("ar", new System.Collections.Generic.Dictionary<string, string> { { "btn_ok", "موافق" } });
            svc.SetLanguage("ar");
            for (int i = 0; i < 100; i++) { svc.GetString("btn_ok"); svc.GetString("missing_key", "fb"); }
            long rtlAlloc = MeasuredAllocations(() =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    svc.GetString("btn_ok");
                    svc.GetString("missing_key", "fb");
                }
            });
            Check("G3. Localization_GetString_ZeroGC", alloc <= 128 && rtlAlloc <= 128,
                $"allocated={alloc} bytes for 3000 lookups in en/tr, {rtlAlloc} bytes for 2000 in ar (limit <=128 each)");
        }

        // #71: effects are built once; Play only looks the effect up (the Android JNI call is not run here).
        private static void RunZeroGc_Haptics()
        {
            var svc = new HapticService();
            var tap = svc.CreateEffect(18, 70);
            var wave = svc.CreateWaveform(new long[] { 0, 20, 40, 60 }, new[] { 0, 120, 0, 255 });
            for (int i = 0; i < 100; i++) { svc.Play(tap); svc.Play(wave); }

            long alloc = MeasuredAllocations(() =>
            {
                for (int i = 0; i < 1000; i++) { svc.Play(tap); svc.Play(wave); }
            });
            Check("G5. Haptics_Play_ZeroGC", alloc <= 128 && tap.IsValid && wave.IsValid && tap.Id != wave.Id,
                $"allocated={alloc} bytes for 2000 plays (limit <=128), ids={tap.Id},{wave.Id}");
        }

        // ---------------------------------------------------------------------------

        private static int CountSfxSources()
        {
            return UnityEngine.Object.FindObjectsByType<GameObject>(FindObjectsInactive.Exclude)
                .Count(go => go.name.StartsWith("SFXSource_"));
        }

        private static AudioClip SfxSourceClip(int index)
        {
            var go = UnityEngine.Object.FindObjectsByType<GameObject>(FindObjectsInactive.Exclude)
                .FirstOrDefault(g => g.name == $"SFXSource_{index}");
            return go == null ? null : go.GetComponent<AudioSource>().clip;
        }
    }

    // ---------------------------------------------------------------------------
    // Test command + signal for the NexusTestContext utilities
    // ---------------------------------------------------------------------------

    public readonly struct ServicesTestSignal
    {
        public readonly int Value;
        public ServicesTestSignal(int value) { Value = value; }
    }

    [SignalHandler(typeof(ServicesTestSignal))]
    public class SvcCounterCommand : ICommand<ServicesTestSignal>
    {
        [Inject] public TestCounter Counter;
        public void Execute(ServicesTestSignal signal)
        {
            Counter.Value++;
        }
    }

    public class SvcNoHandlerCommand : ICommand<ServicesTestSignal>
    {
        public void Execute(ServicesTestSignal signal) { }
    }

    public readonly struct SvcOnceSignal { }

    [RegisterCommand(typeof(SvcOnceSignal), OneShot = true)]
    public class SvcOnceCommand : ICommand<SvcOnceSignal>
    {
        public static int Executions;
        public void Execute(SvcOnceSignal signal) => Executions++;
    }

    // IContextLifecycle whose OnConfigure binds a service through the REAL Context
    // builder — the documented auto-init path exercised by T5.
    public sealed class SvcTestLifecycle : IContextLifecycle
    {
        public void OnConfigure(IContextBuilder builder) => builder.BindService<INexusService, SvcFlagService>();
        public ValueTask OnInitializeAsync(CancellationToken ct) => default;
        public ValueTask OnStartAsync(CancellationToken ct) => default;
        public void OnDispose() { }
    }

    internal class PressingProvider : IInputProvider
    {
        public Vector2 GetMoveInput() => Vector2.zero;
        public bool GetButton(string actionName) => true;
        public bool GetButtonDown(string actionName) => true;
        public bool GetButtonUp(string actionName) => true;
    }

    internal sealed class PressingPartialProvider : PressingProvider, IPartialInputProvider
    {
        private readonly string _button;
        public PressingPartialProvider(string button) => _button = button;
        public bool ProvidesButton(string actionName) => actionName == _button;
    }
}
