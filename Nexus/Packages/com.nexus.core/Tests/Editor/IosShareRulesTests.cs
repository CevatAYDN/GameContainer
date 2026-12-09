using System.IO;
using NUnit.Framework;
using Nexus.Core.Services;

namespace Nexus.Editor.Tests
{
    /// <summary>#463: which files the iOS share path accepts; the sheet itself compiles for iOS only.</summary>
    [TestFixture]
    public class IosShareRulesTests
    {
        private static readonly string Root = Path.Combine(Path.GetTempPath(), "nexus-share-rules");
        private static readonly string Cache = Path.Combine(Root, "cache");
        private static readonly string Data = Path.Combine(Root, "data");

        [Test]
        public void AFileInsideAnAllowedFolder_IsAccepted_AlsoInASubfolder()
        {
            Assert.IsTrue(IosShareRules.IsInAllowedFolder(Path.Combine(Cache, "result.png"), Cache, Data));
            Assert.IsTrue(IosShareRules.IsInAllowedFolder(Path.Combine(Data, "exports", "save.json"), Cache, Data));
        }

        [Test]
        public void AFileOutsideEveryAllowedFolder_IsRefused()
        {
            Assert.IsFalse(IosShareRules.IsInAllowedFolder(Path.Combine(Root, "other", "a.png"), Cache, Data));
        }

        // "cache2" starts with the text "cache" but is another folder.
        [Test]
        public void ASiblingFolderWithTheSamePrefix_IsRefused()
        {
            Assert.IsFalse(IosShareRules.IsInAllowedFolder(Path.Combine(Root, "cache2", "a.png"), Cache, Data));
        }

        [Test]
        public void ADotDotPathThatLeavesTheFolder_IsRefused()
        {
            Assert.IsFalse(IosShareRules.IsInAllowedFolder(Path.Combine(Cache, "..", "secret.db"), Cache, Data));
        }

        [Test]
        public void AnEmptyFolderEntry_AllowsNothing()
        {
            Assert.IsFalse(IosShareRules.IsInAllowedFolder(Path.Combine(Cache, "a.png"), "", null));
        }
    }
}
