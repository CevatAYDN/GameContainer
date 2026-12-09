using System.Collections.Generic;
using Nexus.Ads.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;

namespace Nexus.Ads.Tests
{
    public sealed class AdsFaultBuildSymbolsTests
    {
        private static readonly NamedBuildTarget Target = NamedBuildTarget.iOS;
        // In-memory defines: writing the real ones left an empty target entry in the project's ProjectSettings.
        private readonly Dictionary<NamedBuildTarget, string> _defines = new();
        private int _writes;

        [SetUp]
        public void UseInMemoryDefines()
        {
            AdsFaultBuildSymbols.ReadDefines = target => _defines.TryGetValue(target, out var value) ? value : "";
            AdsFaultBuildSymbols.WriteDefines = (target, value) => { _defines[target] = value; _writes++; };
            _writes = 0;
        }

        [TearDown]
        public void UseTheProjectDefines()
        {
            AdsFaultBuildSymbols.ReadDefines = PlayerSettings.GetScriptingDefineSymbols;
            AdsFaultBuildSymbols.WriteDefines = PlayerSettings.SetScriptingDefineSymbols;
        }

        [Test]
        public void ReleaseRemovesStaleFaultDefine_AndDevelopmentAddsItOnce_PreservingGameSymbols()
        {
            const string previous = "GAME;NEXUS_ADS_FAULT_TESTS;OTHER;NEXUS_ADS_FAULT_TESTS";
            Assert.AreEqual("GAME;OTHER", AdsFaultBuildSymbols.ForBuild(previous, false));
            Assert.AreEqual("GAME;OTHER;NEXUS_ADS_FAULT_TESTS", AdsFaultBuildSymbols.ForBuild(previous, true));
            Assert.AreEqual("", AdsFaultBuildSymbols.ForBuild(null, false));
        }

        // #460: Unity does not call OnPostprocessBuild for a failed build, so its symbol stayed, and the next build read it
        // as the game's own defines and wrote it back after succeeding.
        [Test]
        public void AFaultSymbolLeftByAFailedBuild_IsNotWrittenBackByTheNextBuild()
        {
            _defines[Target] = "GAME";
            new AdsFaultBuildSymbols().Begin(Target, development: true);   // the failed build: no End

            var next = new AdsFaultBuildSymbols();
            next.Begin(Target, development: true);
            next.End();

            Assert.AreEqual("GAME", _defines[Target]);
        }

        // #460: a batch build that fails quits the editor with the symbol saved in ProjectSettings; the next editor load removes it.
        [Test]
        public void AnEditorLoadOutsideABuild_RemovesALeftoverFaultSymbol_AndKeepsTheGameSymbols()
        {
            _defines[Target] = "GAME;" + AdsFaultBuildSymbols.Symbol + ";OTHER";

            AdsFaultBuildSymbols.RemoveLeftovers();

            Assert.AreEqual("GAME;OTHER", _defines[Target]);
        }

        // An editor load must not touch a game's ProjectSettings when there is nothing to remove.
        [Test]
        public void AnEditorLoad_DoesNotRewriteDefinesWithoutTheFaultSymbol()
        {
            _defines[Target] = "GAME; OTHER";

            AdsFaultBuildSymbols.RemoveLeftovers();

            Assert.AreEqual(0, _writes);
            Assert.AreEqual("GAME; OTHER", _defines[Target]);
        }
    }
}
