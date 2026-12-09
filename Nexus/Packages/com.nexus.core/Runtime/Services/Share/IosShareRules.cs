using System;
using System.IO;

namespace Nexus.Core.Services
{
    /// <summary>The platform-neutral decision of the iOS share path (#463), kept here so editor tests reach it.</summary>
    internal static class IosShareRules
    {
        /// <summary>True when <paramref name="path"/> lies under one of <paramref name="folders"/>, the same contract
        /// the Android provider's folder list enforces. The comparison ignores case: iOS volumes are case-insensitive by default.</summary>
        internal static bool IsInAllowedFolder(string path, params string[] folders)
        {
            string full = Path.GetFullPath(path);
            foreach (string folder in folders)
            {
                if (string.IsNullOrEmpty(folder)) continue;
                string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
