#if UNITY_IOS
using UnityEditor.Build;
using UnityEditor.iOS.Xcode;

namespace Nexus.Ads.LevelPlay.Editor
{
    /// <summary>
    /// The PBXProject part of <see cref="LevelPlayIosPostProcess"/> on project text, so a test can run it on a sample project.pbxproj (#435).
    /// Compiled with the iOS build target active (<c>UNITY_IOS</c>), like the post-process.
    /// </summary>
    public static class LevelPlayIosPbx
    {
        /// <summary>Returns the project text with <c>-ObjC</c> in UnityFramework's <c>OTHER_LDFLAGS</c>; the text is returned unchanged (<paramref name="added"/> false) when the flag is there.</summary>
        public static string EnsureObjC(string projectText, out bool added)
        {
            var proj = new PBXProject();
            proj.ReadFromString(projectText);
            string frameworkGuid = proj.GetUnityFrameworkTargetGuid();
            added = false;
            if (LevelPlayIosLinkerFlags.HasObjC(proj.GetBuildPropertyForAnyConfig(frameworkGuid, "OTHER_LDFLAGS"))) return projectText;

            proj.AddBuildProperty(frameworkGuid, "OTHER_LDFLAGS", LevelPlayIosLinkerFlags.ObjC);
            string result = proj.WriteToString();

            // Read it back: a build that ships without the adapters is the failure this exists to stop.
            if (CountObjC(result) != 1)
                throw new BuildFailedException("[Nexus Ads] LevelPlay: could not add -ObjC to UnityFramework's OTHER_LDFLAGS. "
                    + "Without it the linker drops the network adapters and every ad request answers 509 No fill (GameContainer #435).");
            added = true;
            return result;
        }

        /// <summary>How many <c>-ObjC</c> entries UnityFramework's <c>OTHER_LDFLAGS</c> holds in the project text.</summary>
        public static int CountObjC(string projectText)
        {
            var proj = new PBXProject();
            proj.ReadFromString(projectText);
            string flags = proj.GetBuildPropertyForAnyConfig(proj.GetUnityFrameworkTargetGuid(), "OTHER_LDFLAGS");
            int count = 0;
            if (flags == null) return 0;
            foreach (string entry in flags.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries))
                if (entry.Trim('"', '\'') == LevelPlayIosLinkerFlags.ObjC) count++;
            return count;
        }
    }
}
#endif
