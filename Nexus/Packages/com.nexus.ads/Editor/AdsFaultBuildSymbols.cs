using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace Nexus.Ads.Editor
{
    /// <summary>#420: compile-time fault API inclusion follows build options, not Unity's retired development symbol.</summary>
    public sealed class AdsFaultBuildSymbols : BuildPlayerProcessor, IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public const string Symbol = "NEXUS_ADS_FAULT_TESTS";
        public override int callbackOrder => -1100;
        private string _previous;
        private NamedBuildTarget _target;
        // The project's defines; tests replace them so they never write the project's ProjectSettings.
        internal static Func<NamedBuildTarget, string> ReadDefines = PlayerSettings.GetScriptingDefineSymbols;
        internal static Action<NamedBuildTarget, string> WriteDefines = PlayerSettings.SetScriptingDefineSymbols;

        public override void PrepareForBuild(BuildPlayerContext context)
        {
            var options = context.BuildPlayerOptions;
            if ((options.options & BuildOptions.Development) == 0
                && Array.IndexOf(options.extraScriptingDefines ?? Array.Empty<string>(), Symbol) >= 0)
                throw new BuildFailedException("NEXUS_ADS_FAULT_TESTS cannot be forced into release extraScriptingDefines.");
        }

        public void OnPreprocessBuild(BuildReport report) =>
            Begin(NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(report.summary.platform)),
                (report.summary.options & BuildOptions.Development) != 0);

        public void OnPostprocessBuild(BuildReport report) => End();

        internal void Begin(NamedBuildTarget target, bool development)
        {
            _target = target;
            // Saved without the symbol: a failed build never reaches End, and its symbol must not count as the game's (#460).
            _previous = ForBuild(ReadDefines(_target), false);
            WriteDefines(_target, ForBuild(_previous, development));
        }

        internal void End()
        {
            if (_previous != null) WriteDefines(_target, _previous);
        }

        // A batch build that fails quits the editor with the symbol saved (#460). Outside a build no target should carry it.
        [InitializeOnLoadMethod]
        private static void OnEditorLoad()
        {
            if (!BuildPipeline.isBuildingPlayer) RemoveLeftovers();
        }

        // shortcut: the targets the games build; add one here if a game builds another target in development.
        internal static void RemoveLeftovers()
        {
            foreach (var target in new[] { NamedBuildTarget.Android, NamedBuildTarget.iOS, NamedBuildTarget.Standalone })
            {
                string symbols = ReadDefines(target) ?? "";
                // only when the symbol is there: rewriting other defines would change a game's ProjectSettings for nothing
                if (Array.Exists(symbols.Split(';'), value => value.Trim() == Symbol))
                    WriteDefines(target, ForBuild(symbols, false));
            }
        }

        /// <summary>Also used by script-only build verification. Other game defines are retained.</summary>
        public static string ForBuild(string symbols, bool development)
        {
            var result = new List<string>();
            foreach (string value in (symbols ?? "").Split(';'))
                if (!string.IsNullOrWhiteSpace(value) && value.Trim() != Symbol) result.Add(value.Trim());
            if (development) result.Add(Symbol);
            return string.Join(";", result);
        }
    }
}
