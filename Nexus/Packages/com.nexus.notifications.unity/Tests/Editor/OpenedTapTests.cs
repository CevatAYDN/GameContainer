using System;
using NUnit.Framework;

namespace Nexus.Notifications.Unity.Tests
{
    /// <summary>The owner's decision of 2026-12-09: TakeOpenedWith hands a tap out once per process, also to a service built again.</summary>
    public sealed class OpenedTapTests
    {
        [Test]
        public void ATap_IsTakenOncePerProcess_EvenByAServiceBuiltAgain_AndANewTapIsTakenAgain()
        {
            // Unique ids: the record is per process, so other tests in the same run cannot have taken them.
            string first = "test-" + Guid.NewGuid().ToString("N"), second = "test-" + Guid.NewGuid().ToString("N");

            Assert.IsTrue(OpenedTap.TryTake(first), "the first read of a tap hands it out");
            Assert.IsFalse(OpenedTap.TryTake(first), "a second read in the same process, by any service instance, does not");
            Assert.IsTrue(OpenedTap.TryTake(second), "a later tap is handed out");
            Assert.IsFalse(OpenedTap.TryTake(null), "no tap is nothing to hand out");
        }
    }
}
