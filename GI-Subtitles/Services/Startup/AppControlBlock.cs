using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Startup
{
    /// <summary>
    /// Windows or an antivirus can block a required file before the first subtitle appears. Report the file and quit
    /// cleanly (KAPTION-DESKTOP-4: a blocked OpenCvSharp.dll used to leave a process with no window).
    /// </summary>
    public static partial class AppControlBlock
    {
        // winerror.h (Windows SDK 10.0.26100): ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION 4551 ("An Application Control
        // policy has blocked this file"), _POLICY_NOT_SIGNED 4553, _REPUTATION_MALICIOUS 4556, _PUA 4557,
        // _DANGEROUS_EXT 4558, _OFFLINE 4559, _UNFRIENDLY_FILE 4580, _UNATTAINABLE 4581, _EXPLICIT_DENY_FILE 4582.
        private static readonly int[] Codes = [4551, 4553, 4556, 4557, 4558, 4559, 4580, 4581, 4582];

        // ERROR_VIRUS_INFECTED 225 and ERROR_VIRUS_DELETED 226: the antivirus stopped the file.
        private static readonly int[] AntivirusCodes = [225, 226];

        /// <summary>
        /// The one native library to check: the reader needs it, its maker does not sign it, and its refusal used to end as
        /// "the text reader did not start, try the processor". The other native libraries carry Microsoft's signature.
        /// </summary>
        public const string NativeLibraryName = "OpenCvSharpExtern";

        /// <summary>True when <paramref name="ex"/>, or an exception inside it, is such a refusal; the file's name when known.</summary>
        public static bool TryMatch(Exception ex, out string file) => TryMatch(ex, out file, out _);

        /// <param name="antivirus">The antivirus stopped it, not Windows App Control.</param>
        public static bool TryMatch(Exception ex, out string file, out bool antivirus)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                uint code = LoadError(e);
                if (code >> 16 != 0x8007) continue;
                antivirus = Array.IndexOf(AntivirusCodes, (int)(code & 0xFFFF)) >= 0;
                if (!antivirus && Array.IndexOf(Codes, (int)(code & 0xFFFF)) < 0) continue;
                file = e switch
                {
                    FileLoadException { FileName: { Length: > 0 } name } => ShortName(name),
                    DllNotFoundException when e.Message.Contains(NativeLibraryName, StringComparison.OrdinalIgnoreCase) => NativeLibraryName + ".dll",
                    _ => null,
                };
                return true;
            }
            file = null;
            antivirus = false;
            return false;
        }

        // A native library that does not load says why only at the end of its text: "... (0x800711C7)".
        private static uint LoadError(Exception e) =>
            e is DllNotFoundException && HResultInText().Match(e.Message) is { Success: true } code
                ? Convert.ToUInt32(code.Value, 16)
                : (uint)e.HResult;

        [GeneratedRegex("0x8007[0-9A-F]{4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex HResultInText();

        /// <summary>
        /// Loads every assembly <paramref name="app"/> references and returns the first refusal, so a player learns at
        /// once, not after setup and sign-in (the reported block came almost seven minutes into the first start). Any other
        /// load failure is left to the code that uses the assembly.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Exception FindBlockedReference(Assembly app)
        {
            foreach (var name in app.GetReferencedAssemblies())
            {
                try { Assembly.Load(name); }
                catch (Exception ex) when (TryMatch(ex, out _)) { return ex; }
                catch (Exception) { /* not this check's business */ }
            }
            return null;
        }

        /// <summary>The same for <see cref="NativeLibraryName"/>. It stays loaded: the reader needs it a moment later.</summary>
        public static Exception FindBlockedLibrary()
        {
            // By name: a load by path fails without the code in its text, and TryMatch needs it.
            try { NativeLibrary.Load(NativeLibraryName, typeof(AppControlBlock).Assembly, null); }
            catch (Exception ex) when (TryMatch(ex, out _)) { return ex; }
            catch (Exception) { /* not this check's business */ }
            return null;
        }

        // A path ("C:\...\OpenCvSharp.dll") or an assembly name ("OpenCvSharp, Version=..."): the file a player can find.
        private static string ShortName(string name)
        {
            if (name.IndexOfAny(['\\', '/']) >= 0) return Path.GetFileName(name);   // a folder may hold a comma
            int comma = name.IndexOf(',');
            return comma > 0 ? name[..comma].Trim() + ".dll" : name;
        }
    }
}
