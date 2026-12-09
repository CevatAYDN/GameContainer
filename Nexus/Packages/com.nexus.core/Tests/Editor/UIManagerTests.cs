using NUnit.Framework;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.TestTools;
using Nexus.Core.Services;

namespace Nexus.Editor.Tests
{
    /// <summary>Minimal concrete ScreenView used to exercise UIManager open/close/pooling.</summary>
    public class TestScreenView : ScreenView
    {
        public int OpenCount;
        public int CloseCount;
        public object LastArgs;

        protected override void OnScreenOpened(object args)
        {
            OpenCount++;
            LastArgs = args;
        }

        protected override void OnScreenClosed()
        {
            CloseCount++;
        }
    }

    public class OtherTestScreen : ScreenView { }

    /// <summary>A screen whose open and close hooks throw, for the state a failing hook must not leave behind.</summary>
    public class ThrowingHookScreen : ScreenView
    {
        protected override void OnScreenOpened(object args) => throw new System.InvalidOperationException("opened hook");
        protected override void OnScreenClosed() => throw new System.InvalidOperationException("closed hook");
    }

    public class ReentrantTestScreen : ScreenView
    {
        [System.NonSerialized] public UIManager Manager;
        public bool Reenter;
        public int CloseCalls;
        protected override void OnScreenClosing()
        {
            CloseCalls++;
            if (!Reenter) return;
            Reenter = false;
            Manager.CloseScreenAsync<ReentrantTestScreen>().GetAwaiter().GetResult();
        }
    }

    [TestFixture]
    public class UIManagerTests
    {
        private UIManager _uiManager;
        private GameObject _manualCanvas;
        private GameObject _prefab;

        [SetUp]
        public void SetUp()
        {
            // Create manual canvas to avoid DontDestroyOnLoad in EditMode
            _manualCanvas = new GameObject("[Nexus_UICanvas]");
            var canvas = _manualCanvas.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;

            // Layer roots the UICanvasSystem will discover
            foreach (var name in new[] { "HUD", "Screen", "Popup", "Modal" })
            {
                var layer = new GameObject(name);
                layer.transform.SetParent(_manualCanvas.transform);
            }

            _uiManager = new UIManager();
            _uiManager.InitializeAsync(default).GetAwaiter().GetResult();

            _prefab = new GameObject("TestScreenView");
            _prefab.AddComponent<TestScreenView>();
            _uiManager.RegisterScreenPrefab<TestScreenView>(_prefab);
        }

        [TearDown]
        public void TearDown()
        {
            if (_uiManager != null)
                _uiManager.Dispose();
            if (_manualCanvas != null)
                Object.DestroyImmediate(_manualCanvas);
            if (_prefab != null)
                Object.DestroyImmediate(_prefab);
            _manualCanvas = null;
            _prefab = null;
        }

        [Test]
        public void OpenScreen_InstantiatesAndRunsLifecycle()
        {
            var screen = _uiManager.OpenScreenAsync<TestScreenView>("payload").GetAwaiter().GetResult();

            Assert.IsNotNull(screen);
            Assert.IsTrue(_uiManager.IsScreenOpen<TestScreenView>());
            Assert.AreEqual(1, screen.OpenCount);
            Assert.AreEqual("payload", screen.LastArgs);
            Assert.AreEqual(1, _uiManager.OpenScreenCount);
        }

        [Test]
        public void OpenScreen_TwiceReturnsSameInstance()
        {
            var first = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            var second = _uiManager.OpenScreenAsync<TestScreenView>("again").GetAwaiter().GetResult();

            Assert.AreSame(first, second);
            Assert.AreEqual(1, _uiManager.OpenScreenCount);
            // Re-open does not re-run the open lifecycle
            Assert.AreEqual(1, second.OpenCount);
        }

        [Test]
        public void AScreenOpenedUnpooled_IsDestroyedOnClose_AndNotReused()
        {
            // issue #226: the close pooled every screen, and the next pooled open reused the unpooled one with its state
            var unpooled = _uiManager.OpenScreenAsync<TestScreenView>(pooled: false).GetAwaiter().GetResult();
            _uiManager.CloseScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            var next = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();

            Assert.AreNotSame(unpooled, next);
            Assert.IsTrue(unpooled == null, "the unpooled screen is destroyed on close");
        }

        [Test]
        public void CloseScreen_PoolsAndRemovesFromActive()
        {
            var screen = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            _uiManager.CloseScreenAsync<TestScreenView>().GetAwaiter().GetResult();

            Assert.IsFalse(_uiManager.IsScreenOpen<TestScreenView>());
            Assert.AreEqual(0, _uiManager.OpenScreenCount);
            Assert.AreEqual(1, screen.CloseCount);
            Assert.IsFalse(screen.gameObject.activeInHierarchy);
        }

        [Test]
        public void Reopen_ReusesPooledInstance()
        {
            var first = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            _uiManager.CloseScreenAsync<TestScreenView>().GetAwaiter().GetResult();

            var second = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();

            Assert.AreSame(first, second, "Pooled instance should be reused instead of a fresh instantiation");
            Assert.AreEqual(2, second.OpenCount);
        }

        [Test]
        public void CloseAll_ClosesEveryScreen()
        {
            var otherPrefab = new GameObject("other"); otherPrefab.AddComponent<OtherTestScreen>();
            try
            {
                _uiManager.RegisterScreenPrefab<OtherTestScreen>(otherPrefab);
                _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
                _uiManager.OpenScreenAsync<OtherTestScreen>().GetAwaiter().GetResult();
                Assert.AreEqual(2, _uiManager.OpenScreenCount);

                _uiManager.CloseAllAsync().GetAwaiter().GetResult();

                Assert.AreEqual(0, _uiManager.OpenScreenCount);
                Assert.IsFalse(_uiManager.IsScreenOpen<TestScreenView>());
                Assert.IsFalse(_uiManager.IsScreenOpen<OtherTestScreen>());
            }
            finally { Object.DestroyImmediate(otherPrefab); }
        }

        [Test]
        public void OpenScreen_FiresScreenOpenedEvent_WithArgs()
        {
            object firedArgs = null;
            var screen = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            screen.ScreenOpened += args => firedArgs = args;

            // Close pools the instance; the pooled reopen re-runs the open lifecycle
            // and raises ScreenOpened with the new payload.
            _uiManager.CloseScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            _uiManager.OpenScreenAsync<TestScreenView>("reopen").GetAwaiter().GetResult();

            Assert.AreEqual("reopen", firedArgs);
        }

        [Test]
        public void CloseScreen_FiresScreenClosedEvent()
        {
            bool fired = false;
            var screen = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
            screen.ScreenClosed += () => fired = true;

            _uiManager.CloseScreenAsync<TestScreenView>().GetAwaiter().GetResult();

            Assert.IsTrue(fired);
        }

        // An inactive object runs no OnEnable, so the screen needs no Root; the lifecycle is driven by hand.
        private static ThrowingHookScreen NewThrowingScreen()
        {
            var go = new GameObject("ThrowingHookScreen");
            go.SetActive(false);
            return go.AddComponent<ThrowingHookScreen>();
        }

        [Test]
        public void AClosedHookThatThrows_StillRaisesScreenClosed_ClearsTheState_AndIsLogged()
        {
            var screen = NewThrowingScreen();
            try
            {
                int closed = 0;
                screen.ScreenClosed += () => closed++; // the mediator's cleanup hangs here
                screen.OnOpeningAsync("payload", default).GetAwaiter().GetResult();
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(@"OnScreenClosed.*closed hook"));

                screen.OnClosedAsync(default).GetAwaiter().GetResult();

                Assert.AreEqual(1, closed, "ScreenClosed is raised whatever the hook does");
                Assert.IsNull(screen.OpenArgs, "a pooled screen keeps no payload");
                Assert.IsFalse(screen.IsOpen);
            }
            finally { Object.DestroyImmediate(screen.gameObject); }
        }

        [Test]
        public void AnOpenedHookThatThrows_LeavesTheScreenNotOpen_AndThePayloadCleared()
        {
            var screen = NewThrowingScreen();
            try
            {
                screen.OnOpeningAsync("payload", default).GetAwaiter().GetResult();

                Assert.Throws<System.InvalidOperationException>(() => screen.OnOpenedAsync(default).GetAwaiter().GetResult());

                Assert.IsFalse(screen.IsOpen, "an open that failed is not open");
                Assert.IsNull(screen.OpenArgs);
            }
            finally { Object.DestroyImmediate(screen.gameObject); }
        }

        [Test]
        public void OpenScreen_OnSpecifiedLayer_ParentsToLayerRoot()
        {
            var screen = _uiManager.OpenScreenAsync<TestScreenView>(layer: UILayer.HUD).GetAwaiter().GetResult();

            Assert.IsNotNull(screen);
            Assert.AreEqual("HUD", screen.transform.parent.name);
        }

        [Test]
        public void SameNameTypes_KeepSeparatePrefabsAndActiveInstances()
        {
            var firstPrefab = new GameObject("first"); firstPrefab.AddComponent<ScreenA.DuplicateScreen>();
            var secondPrefab = new GameObject("second"); secondPrefab.AddComponent<ScreenB.DuplicateScreen>();
            try
            {
                _uiManager.RegisterScreenPrefab<ScreenA.DuplicateScreen>(firstPrefab);
                _uiManager.RegisterScreenPrefab<ScreenB.DuplicateScreen>(secondPrefab);
                var first = _uiManager.OpenScreenAsync<ScreenA.DuplicateScreen>().GetAwaiter().GetResult();
                var second = _uiManager.OpenScreenAsync<ScreenB.DuplicateScreen>().GetAwaiter().GetResult();
                Assert.IsNotNull(first); Assert.IsNotNull(second); Assert.AreNotSame(first, second);
                _uiManager.CloseScreenAsync<ScreenA.DuplicateScreen>().GetAwaiter().GetResult();
                Assert.IsTrue(_uiManager.IsScreenOpen<ScreenB.DuplicateScreen>());
            }
            finally { Object.DestroyImmediate(firstPrefab); Object.DestroyImmediate(secondPrefab); }
        }

        [Test]
        public void ReentrantClose_ReturnsScreenToPoolExactlyOnce()
        {
            var prefab = new GameObject("reentrant"); prefab.AddComponent<ReentrantTestScreen>();
            try
            {
                _uiManager.RegisterScreenPrefab<ReentrantTestScreen>(prefab);
                var screen = _uiManager.OpenScreenAsync<ReentrantTestScreen>().GetAwaiter().GetResult();
                screen.Manager = _uiManager; screen.Reenter = true;
                _uiManager.CloseScreenAsync<ReentrantTestScreen>().GetAwaiter().GetResult();
                var pools = (Dictionary<string, Stack<ScreenView>>)typeof(UIManager).GetField("_pools", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_uiManager);
                Assert.AreEqual(1, pools[typeof(ReentrantTestScreen).AssemblyQualifiedName].Count);
                Assert.AreEqual(1, screen.CloseCalls);
            }
            finally { Object.DestroyImmediate(prefab); }
        }

        // Issue #185: a screen destroyed outside the manager stayed registered, so it read as open and every later open
        // of another screen threw MissingReferenceException after registering it.
        [Test]
        public void AScreenDestroyedOutsideTheManager_IsForgotten_AndOtherScreensStillOpen()
        {
            var otherPrefab = new GameObject("other"); otherPrefab.AddComponent<OtherTestScreen>();
            try
            {
                _uiManager.RegisterScreenPrefab<OtherTestScreen>(otherPrefab);
                var screen = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
                Object.DestroyImmediate(screen.gameObject);

                Assert.IsFalse(_uiManager.IsScreenOpen<TestScreenView>());
                Assert.AreEqual(0, _uiManager.OpenScreenCount);
                OtherTestScreen other = null;
                Assert.DoesNotThrow(() => other = _uiManager.OpenScreenAsync<OtherTestScreen>().GetAwaiter().GetResult());
                Assert.IsNotNull(other);
                var again = _uiManager.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();
                Assert.IsTrue(again != null && again.gameObject.activeInHierarchy);
            }
            finally { Object.DestroyImmediate(otherPrefab); }
        }

        // Issue #185: each manager recomputed the layer blocking from its own screens, so a second manager opening any
        // screen on the shared canvas re-enabled input under the first one's modal.
        [Test]
        public void AModalOfOneManager_KeepsBlockingTheLowerLayers_WhenAnotherManagerOpensAScreen()
        {
            var modalPrefab = new GameObject("modal"); modalPrefab.AddComponent<OtherTestScreen>();
            var second = new UIManager();
            try
            {
                _uiManager.RegisterScreenPrefab<OtherTestScreen>(modalPrefab);
                _uiManager.OpenScreenAsync<OtherTestScreen>(layer: UILayer.Modal).GetAwaiter().GetResult();

                second.InitializeAsync(default).GetAwaiter().GetResult();
                second.RegisterScreenPrefab<TestScreenView>(_prefab);
                second.OpenScreenAsync<TestScreenView>().GetAwaiter().GetResult();

                var screenLayer = _manualCanvas.transform.Find("Screen").GetComponent<CanvasGroup>();
                Assert.IsFalse(screenLayer.blocksRaycasts, "the first manager's modal is still open");

                _uiManager.CloseScreenAsync<OtherTestScreen>().GetAwaiter().GetResult();
                Assert.IsTrue(screenLayer.blocksRaycasts);
            }
            finally
            {
                second.Dispose();
                Object.DestroyImmediate(modalPrefab);
            }
        }

        // Issue #185: a scene unload destroys the canvas the scene holds before the context disposes its manager.
        [Test]
        public void Dispose_AfterTheSceneDestroyedItsCanvas_DoesNotThrow()
        {
            _uiManager.OpenScreenAsync<TestScreenView>(layer: UILayer.Modal).GetAwaiter().GetResult();
            Object.DestroyImmediate(_manualCanvas);

            Assert.DoesNotThrow(() => _uiManager.Dispose());
            _uiManager = null;
        }
    }
}

namespace Nexus.Editor.Tests.ScreenA { public class DuplicateScreen : ScreenView { } }
namespace Nexus.Editor.Tests.ScreenB { public class DuplicateScreen : ScreenView { } }
