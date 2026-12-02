using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace GI_Subtitles.Services.Startup
{
    /// <summary>
    /// Windows App Control refusing one of Kaption's files: Smart App Control on Windows 11 stops files it cannot vouch
    /// for, and Kaption's are not code-signed yet. Kaption cannot start without the file, so the start says so and quits
    /// (KAPTION-DESKTOP-4: a blocked OpenCvSharp.dll used to leave the process running with no window).
    /// </summary>
    public static class AppControlBlock
    {
        // winerror.h (Windows SDK 10.0.26100): ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION 4551 ("An Application Control
        // policy has blocked this file"), _POLICY_NOT_SIGNED 4553, _REPUTATION_MALICIOUS 4556, _PUA 4557,
        // _DANGEROUS_EXT 4558, _OFFLINE 4559, _UNFRIENDLY_FILE 4580, _UNATTAINABLE 4581, _EXPLICIT_DENY_FILE 4582.
        private static readonly int[] Codes = [4551, 4553, 4556, 4557, 4558, 4559, 4580, 4581, 4582];

        /// <summary>True when <paramref name="ex"/>, or an exception inside it, is such a refusal; the file's name when known.</summary>
        public static bool TryMatch(Exception ex, out string file)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (((uint)e.HResult >> 16) != 0x8007 || Array.IndexOf(Codes, e.HResult & 0xFFFF) < 0) continue;
                file = e is FileLoadException { FileName: { Length: > 0 } name } ? ShortName(name) : null;
                return true;
            }
            file = null;
            return false;
        }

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

        // A path ("C:\...\OpenCvSharp.dll") or an assembly name ("OpenCvSharp, Version=..."): the file a player can find.
        private static string ShortName(string name)
        {
            if (name.IndexOfAny(['\\', '/']) >= 0) return Path.GetFileName(name);   // a folder may hold a comma
            int comma = name.IndexOf(',');
            return comma > 0 ? name[..comma].Trim() + ".dll" : name;
        }
    }
}
