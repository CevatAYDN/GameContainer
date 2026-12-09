#if NEXUS_LEVELPLAY && UNITY_IOS
using NUnit.Framework;
using Nexus.Ads.LevelPlay.Editor;

namespace Nexus.Ads.LevelPlay.Tests
{
    /// <summary>#435: the PBXProject write itself, on a minimal project.pbxproj with a UnityFramework target.</summary>
    public sealed class LevelPlayIosPbxTests
    {
        private const string Project = @"// !$*UTF8*$!
{
	archiveVersion = 1;
	classes = {
	};
	objectVersion = 54;
	objects = {

/* Begin PBXGroup section */
		AAAA00000000000000000001 = {
			isa = PBXGroup;
			children = (
			);
			sourceTree = ""<group>"";
		};
/* End PBXGroup section */

/* Begin PBXNativeTarget section */
		AAAA00000000000000000002 /* UnityFramework */ = {
			isa = PBXNativeTarget;
			buildConfigurationList = AAAA00000000000000000003;
			buildPhases = (
			);
			buildRules = (
			);
			dependencies = (
			);
			name = UnityFramework;
			productName = UnityFramework;
			productType = ""com.apple.product-type.framework"";
		};
/* End PBXNativeTarget section */

/* Begin PBXProject section */
		AAAA00000000000000000004 = {
			isa = PBXProject;
			buildConfigurationList = AAAA00000000000000000005;
			compatibilityVersion = ""Xcode 9.3"";
			mainGroup = AAAA00000000000000000001;
			targets = (
				AAAA00000000000000000002,
			);
		};
/* End PBXProject section */

/* Begin XCBuildConfiguration section */
		AAAA00000000000000000006 = {
			isa = XCBuildConfiguration;
			buildSettings = {
				OTHER_LDFLAGS = ""-lc++"";
			};
			name = Debug;
		};
		AAAA00000000000000000007 = {
			isa = XCBuildConfiguration;
			buildSettings = {
			};
			name = Debug;
		};
/* End XCBuildConfiguration section */

/* Begin XCConfigurationList section */
		AAAA00000000000000000003 = {
			isa = XCConfigurationList;
			buildConfigurations = (
				AAAA00000000000000000006,
			);
			defaultConfigurationName = Debug;
		};
		AAAA00000000000000000005 = {
			isa = XCConfigurationList;
			buildConfigurations = (
				AAAA00000000000000000007,
			);
			defaultConfigurationName = Debug;
		};
/* End XCConfigurationList section */
	};
	rootObject = AAAA00000000000000000004;
}
";

        [Test]
        public void ObjCIsAddedOnceToUnityFramework_AndASecondRunLeavesTheProjectAsItIs()
        {
            Assert.AreEqual(0, LevelPlayIosPbx.CountObjC(Project));

            string first = LevelPlayIosPbx.EnsureObjC(Project, out bool addedFirst);
            Assert.IsTrue(addedFirst);
            Assert.AreEqual(1, LevelPlayIosPbx.CountObjC(first));

            string second = LevelPlayIosPbx.EnsureObjC(first, out bool addedSecond);
            Assert.IsFalse(addedSecond);
            Assert.AreEqual(first, second);
            Assert.AreEqual(1, LevelPlayIosPbx.CountObjC(second));
        }
    }
}
#endif
