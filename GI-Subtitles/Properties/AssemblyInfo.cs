using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;

[assembly: AssemblyTitle("Kaption")]
[assembly: AssemblyDescription("Kaption reads game dialogue on screen and shows Polish subtitles in a separate window.")]
[assembly: AssemblyConfiguration("")]
[assembly: AssemblyCompany("Kaption")]
[assembly: AssemblyProduct("Kaption")]
[assembly: AssemblyCopyright("Copyright © 2026 Kaption")]
[assembly: AssemblyTrademark("")]
[assembly: AssemblyCulture("")]

[assembly: ComVisible(false)]

// Unsigned friend assemblies need only their short names.
[assembly: InternalsVisibleTo("GI-Test")]
[assembly: InternalsVisibleTo("Kaption.Benchmark")]
[assembly: InternalsVisibleTo("Kaption.DesktopE2E")]

[assembly: ThemeInfo(
    ResourceDictionaryLocation.None,
    ResourceDictionaryLocation.SourceAssembly
)]

// build-release.bat rewrites VersionInfo.cs so Velopack gets an increasing patch number.
