#if UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEngine;

namespace Nexus.Ads.LevelPlay.Editor
{
    /// <summary>
    /// Adds <c>-ObjC</c> to the UnityFramework target's <c>OTHER_LDFLAGS</c> in the exported Xcode project, whatever resolver the game
    /// uses (#435). Without it the linker drops the LevelPlay network adapters (nothing references them; LevelPlay looks them up by
    /// class name) and every iOS ad request answers <c>509 Mediation No fill</c>. A game that already adds the flag in its own
    /// post-process keeps working: the flag is added once. Compiled with LevelPlay installed and the iOS build target active
    /// (<c>UNITY_IOS</c>); not compiled or run when it was written, see the changelog.
    /// </summary>
    public static class LevelPlayIosPostProcess
    {
        // Before the games' own post-processes (they use 999 and may read the project afterwards).
        private const int Order = 900;

        [PostProcessBuild(Order)]
        public static void OnPostProcessBuild(BuildTarget target, string pathToBuiltProject)
        {
            if (target != BuildTarget.iOS) return;

            string projPath = PBXProject.GetPBXProjectPath(pathToBuiltProject);
            string result = LevelPlayIosPbx.EnsureObjC(File.ReadAllText(projPath), out bool added);
            if (!added)
            {
                Debug.Log("[Nexus Ads] LevelPlay: UnityFramework already links with -ObjC.");
                return;
            }

            File.WriteAllText(projPath, result);
            Debug.Log("[Nexus Ads] LevelPlay: added -ObjC to UnityFramework's OTHER_LDFLAGS so the network adapters stay in the binary (#435).");
        }
    }
}
#endif
