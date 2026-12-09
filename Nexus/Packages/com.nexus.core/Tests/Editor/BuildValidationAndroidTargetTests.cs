using NUnit.Framework;
using Nexus.Editor;

namespace Nexus.Editor.Tests
{
    /// <summary>Google Play has required target API 36 for new apps and updates since 2026-08-31; an explicit lower target is a warning (#436 audit).</summary>
    [TestFixture]
    public class BuildValidationAndroidTargetTests
    {
        [Test]
        public void ExplicitTargetBelow36_WarnsAndNamesTheRequirement()
        {
            string warning = BuildValidation.AndroidTargetSdkWarning(34);

            Assert.IsNotNull(warning);
            StringAssert.Contains("34", warning);
            StringAssert.Contains("36", warning);
        }

        [TestCase(0)]
        [TestCase(36)]
        [TestCase(37)]
        public void AutomaticOrAtLeast36_DoesNotWarn(int targetSdk)
        {
            Assert.IsNull(BuildValidation.AndroidTargetSdkWarning(targetSdk));
        }
    }
}
