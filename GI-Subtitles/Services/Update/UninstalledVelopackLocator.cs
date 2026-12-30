using Velopack;
using Velopack.Locators;
using Velopack.Logging;

namespace GI_Subtitles.Services.Update
{
    // Velopack 1.x opens a shared log in the Windows locator constructor.
    // Return an uninstalled layout without disk access.
    internal sealed class UninstalledVelopackLocator : VelopackLocator
    {
        public override string AppId => null;
        public override string RootAppDir => null;
        public override string PackagesDir => null;
        public override string UpdateExePath => null;
        public override string AppContentDir => null;
        public override string Channel => null;
        public override SemanticVersion CurrentlyInstalledVersion => null;
        public override IProcessImpl Process { get; } = new DefaultProcessImpl(NullVelopackLogger.Instance);
    }

    internal static class VelopackStartup
    {
        /// <summary>
        /// Isolate end-to-end runs in their data folder.
        /// Shipped builds need Velopack's normal installation lookup.
        /// </summary>
        public static IVelopackLocator LocatorFor(bool e2eMode) => e2eMode ? new UninstalledVelopackLocator() : null;
    }
}
