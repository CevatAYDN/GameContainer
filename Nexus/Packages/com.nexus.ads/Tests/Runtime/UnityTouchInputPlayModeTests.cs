#if UNITY_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using System.Collections;
using NUnit.Framework;
using Nexus.Ads.Unity;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;

namespace Nexus.Ads.Tests.Runtime
{
    // The touch wait (#126) reads UnityTouchInput. A tap whose finger goes down and up inside one Input System update (a fast tap,
    // or `adb shell input tap`) must count as a touch, or an interstitial can open right after it. Suspected in Formatron#25's
    // addendum, refuted on Input System 1.20.2 (2026-12-10); locked because such same-update reads broke for keys before (#92).
    public sealed class UnityTouchInputPlayModeTests : InputTestFixture
    {
        private GameObject _go;

        public override void TearDown()
        {
            if (_go != null) Object.Destroy(_go);
            base.TearDown();
        }

        [UnityTest]
        public IEnumerator A_tap_down_and_up_inside_one_update_is_recorded()
        {
            var screen = InputSystem.AddDevice<Touchscreen>();
            var touch = (_go = new GameObject("touch")).AddComponent<UnityTouchInput>();
            yield return null;
            BeginTouch(1, Vector2.one, queueEventOnly: true, screen: screen);
            EndTouch(1, Vector2.one, queueEventOnly: true, screen: screen);
            yield return null;
            Assert.IsFalse(double.IsNaN(touch.LastTouchAt), "a tap within one update is a touch");
        }
    }
}
#endif
