using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Config saves on every Set, including during window construction. Redirect settings and bundle installs
    // before any test can overwrite a real profile.
    [TestClass]
    public class TestEnvironment
    {
        public static string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "kaption-tests", "config-" + Environment.ProcessId);

        public static string DataDir { get; } = Path.Combine(ConfigDir, "data");

        private static IDisposable _shipped;

        /// <summary>No test asks the real API: a closed port on this PC until a test names a server of its own.</summary>
        public static void NoServer() => GI_Subtitles.Core.Config.Config.Set("ApiUrl", "http://127.0.0.1:9");

        [AssemblyInitialize]
        public static void UseATemporaryProfile(TestContext _)
        {
            if (Directory.Exists(ConfigDir)) Directory.Delete(ConfigDir, recursive: true);
            Directory.CreateDirectory(ConfigDir);
            Environment.SetEnvironmentVariable("KAPTION_CONFIG_DIR", ConfigDir);
            NoServer();
            GI_Subtitles.Services.Data.GameDataPaths.TestRoot = DataDir;
            // Keep overrides, cached community fixes and queued submissions in the same temporary profile.
            GI_Subtitles.Services.Community.TranslationLayerRegistry.TestRoot = DataDir;
            // Renders capture a frame, not a timeline: the shell's micro-motion stays off unless a test turns it on.
            GI_Subtitles.Views.Shell.Motion.Override = false;
            // Keep withdrawn games in the test registry for the entire run.
            _shipped = ShippedGames.Use();
        }
    }
}
