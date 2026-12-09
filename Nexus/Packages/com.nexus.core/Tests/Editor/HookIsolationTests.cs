using System;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Nexus.Core;
using Nexus.Core.Services;

namespace Nexus.Editor.Tests
{
    /// <summary>A screen whose opening hook throws, for the payload a failed open must not keep (#501).</summary>
    public class ThrowingOpeningScreen : ScreenView
    {
        protected override void OnScreenOpening(object args) => throw new InvalidOperationException("opening hook");
    }

    /// <summary>An event raise that is followed by more work isolates each subscriber (lider rule, #501).</summary>
    [TestFixture]
    public class HookIsolationTests
    {
        [Test]
        public void AnOpeningHookThatThrows_LeavesNoPayload()
        {
            var go = new GameObject("ThrowingOpeningScreen");
            go.SetActive(false);
            var screen = go.AddComponent<ThrowingOpeningScreen>();
            try
            {
                Assert.Throws<InvalidOperationException>(() => screen.OnOpeningAsync("payload", default).GetAwaiter().GetResult());

                Assert.IsNull(screen.OpenArgs, "an open that failed keeps no payload");
                Assert.IsFalse(screen.IsOpen);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        [Test]
        public void AThrowingScreenOpenedSubscriber_DoesNotFailTheOpen_NorSilenceTheNext()
        {
            var go = new GameObject("TestScreenView");
            go.SetActive(false);
            var screen = go.AddComponent<TestScreenView>();
            try
            {
                int heard = 0;
                screen.ScreenOpened += _ => throw new InvalidOperationException("subscriber boom");
                screen.ScreenOpened += _ => heard++;
                screen.OnOpeningAsync("payload", default).GetAwaiter().GetResult();
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(@"ScreenOpened subscriber threw.*subscriber boom"));

                screen.OnOpenedAsync(default).GetAwaiter().GetResult();

                Assert.AreEqual(1, heard, "the later subscriber still hears the open");
                Assert.IsTrue(screen.IsOpen);
                Assert.AreEqual("payload", screen.OpenArgs);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        [Test]
        public void AThrowingTamperSubscriber_DoesNotSilenceTheNext()
        {
            int heard = 0;
            Action<string> handlers = _ => throw new InvalidOperationException("tamper boom");
            handlers += _ => heard++;
            LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("tamper boom"));

            SecureObservableHelper.InvokeTamperHandler(handlers, "ctx");

            Assert.AreEqual(1, heard);
        }
    }
}
