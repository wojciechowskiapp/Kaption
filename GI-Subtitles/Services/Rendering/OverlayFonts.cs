using System;
using System.Collections.Concurrent;
using System.Windows.Media;

namespace GI_Subtitles.Services.Rendering
{
    // Resolve bundled names consistently across the overlay, preview and renderer.
    // Leave system fonts unchanged.
    public static class OverlayFonts
    {
        public const string SourceSans = "Source Sans 3";
        public const string InterTight = "Inter Tight";

        public static readonly string[] Bundled = { SourceSans, InterTight };

        private static readonly ConcurrentDictionary<string, FontFamily> Cache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>pack://application:,,,/Kaption;component/ (assembly-qualified, so it also resolves in tests).</summary>
        public static Uri PackBase => field ??= CreatePackBase();

        private static Uri CreatePackBase()
        {
            // The pack:// scheme is registered by Application's static constructor.
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(System.Windows.Application).TypeHandle);
            string asm = typeof(OverlayFonts).Assembly.GetName().Name;
            return new Uri($"pack://application:,,,/{asm};component/", UriKind.Absolute);
        }

        public static bool IsBundled(string name) =>
            name != null && Array.Exists(Bundled, b => string.Equals(b, name.Trim(), StringComparison.OrdinalIgnoreCase));

        // Fall back through the other bundled face and Segoe UI for missing scripts.
        public static FontFamily Resolve(string name)
        {
            string n = string.IsNullOrWhiteSpace(name) ? SubtitleOverlayDefaults.FontFamily : name.Trim();
            return Cache.GetOrAdd(n, key =>
            {
                if (!IsBundled(key)) return new FontFamily(key);
                string other = string.Equals(key, SourceSans, StringComparison.OrdinalIgnoreCase) ? InterTight : SourceSans;
                string canonical = string.Equals(key, SourceSans, StringComparison.OrdinalIgnoreCase) ? SourceSans : InterTight;
                try
                {
                    return new FontFamily(PackBase, $"./Assets/Fonts/#{canonical}, ./Assets/Fonts/#{other}, Segoe UI");
                }
                catch (Exception)
                {
                    return new FontFamily("Segoe UI");
                }
            });
        }

        public static FontFamily Resolve(FontFamily family)
        {
            if (family == null) return Resolve((string)null);
            if (family.BaseUri == null && IsBundled(family.Source)) return Resolve(family.Source);
            return family;
        }

        // Preserve apparent size by averaging x-height and cap-height ratios relative to Segoe UI (0.500/0.700).
        // Source Sans 3 measures 0.491/0.660 and Inter Tight 0.546/0.728.
        public static double FaceScale(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = SubtitleOverlayDefaults.FontFamily;
            if (string.Equals(name.Trim(), SourceSans, StringComparison.OrdinalIgnoreCase)) return 1.04;
            if (string.Equals(name.Trim(), InterTight, StringComparison.OrdinalIgnoreCase)) return 0.94;
            return 1.0;
        }
    }
}
