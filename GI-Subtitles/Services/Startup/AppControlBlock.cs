using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        // ERROR_INVALID_IMAGE_HASH (577), ERROR_ACCESS_DISABLED_BY_POLICY (1260).
        private static readonly int[] Codes = [577, 1260, 4551, 4553, 4556, 4557, 4558, 4559, 4580, 4581, 4582];

        // ERROR_VIRUS_INFECTED 225 and ERROR_VIRUS_DELETED 226: the antivirus stopped the file.
        private static readonly int[] AntivirusCodes = [225, 226];

        /// <summary>
        /// Both reader models require this native library.
        /// </summary>
        public const string NativeLibraryName = "OpenCvSharpExtern";
        private static readonly string[] ReaderLibraries =
            [NativeLibraryName, "onnxruntime_providers_shared", "onnxruntime", "DirectML"];

        /// <summary>True when <paramref name="ex"/>, or an exception inside it, is such a refusal; the file's name when known.</summary>
        public static bool TryMatch(Exception ex, out string file) => TryMatch(ex, out file, out _);

        /// <param name="antivirus">The antivirus stopped it, not Windows App Control.</param>
        public static bool TryMatch(Exception ex, out string file, out bool antivirus)
        {
            var block = Find(ex);
            file = block?.File;
            antivirus = block?.Antivirus == true;
            return block != null;
        }

        internal sealed record Refusal(string File, bool Antivirus, uint Code)
        {
            public bool IsDirectML => string.Equals(File, "DirectML.dll", StringComparison.OrdinalIgnoreCase);
            public string Context => Antivirus ? "antivirus" : "app-control";
            public string HelpAnchor => Antivirus ? "defender" : "smart-app-control";
        }

        internal static Refusal Find(Exception error, bool requireLibraryLoad = false)
        {
            if (error == null) return null;
            Refusal directML = null;
            var pending = new Stack<(Exception Error, Exception Loader)>();
            pending.Push((error, null));
            while (pending.TryPop(out var branch))
            {
                var (e, loader) = branch;
                // In a general UI/task handler a policy can also refuse an external program (e.g. opening a link).
                // The loader and its Win32 error can be separate exceptions, but must be on the same branch.
                if (e is FileLoadException or DllNotFoundException or BadImageFormatException)
                    loader = e;
                if ((!requireLibraryLoad || loader != null) && RefusedLoad(e, loader) is { } block)
                {
                    // A shared dependency blocked on another branch also prevents processor reads.
                    if (!block.IsDirectML) return block;
                    directML ??= block;
                }
                // InnerException is only the first branch of an aggregate. A type loader has its own list.
                if (e is AggregateException aggregate)
                {
                    for (int i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                        pending.Push((aggregate.InnerExceptions[i], loader));
                }
                else if (e.InnerException != null) pending.Push((e.InnerException, loader));
                if (e is ReflectionTypeLoadException types)
                    foreach (Exception cause in types.LoaderExceptions)
                        if (cause != null) pending.Push((cause, types));
            }
            return directML;
        }

        private static Refusal RefusedLoad(Exception e, Exception loader)
        {
            foreach (uint code in LoadErrors(e))
            {
                if (code >> 16 != 0x8007) continue;
                int win32 = (int)(code & 0xFFFF);
                bool antivirus = Array.IndexOf(AntivirusCodes, win32) >= 0;
                if (!antivirus && Array.IndexOf(Codes, win32) < 0) continue;
                string file = loader switch
                {
                    FileLoadException { FileName: string name } when !string.IsNullOrWhiteSpace(name) => ShortName(name),
                    BadImageFormatException { FileName: string name } when !string.IsNullOrWhiteSpace(name) => ShortName(name),
                    DllNotFoundException or FileLoadException or BadImageFormatException => NativeFile(loader.Message),
                    _ => null,
                };
                return new Refusal(file, antivirus, code);
            }
            return null;
        }

        private static IEnumerable<uint> LoadErrors(Exception e)
        {
            yield return (uint)e.HResult;
            if (e is Win32Exception { NativeErrorCode: > 0 and <= 65535 } native)
                yield return 0x80070000u | (uint)native.NativeErrorCode;
            // A native load can list several attempts. A missing dependency may precede the refusal.
            if (e is DllNotFoundException or FileLoadException or BadImageFormatException)
                foreach (Match code in HResultInText().Matches(e.Message))
                    yield return Convert.ToUInt32(code.Value, 16);
        }

        // Only name a known component. The rest of the loader message may include local paths.
        private static string NativeFile(string message)
        {
            string found = null;
            foreach (string library in ReaderLibraries)
            {
                if (!Regex.IsMatch(message, $@"(?<![\w.-]){Regex.Escape(library)}(?:\.dll)?{NameEnd}",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
                if (found != null) return null; // more than one candidate
                found = library + ".dll";
            }
            // A second DLL can be outside the known list. Never guess which one Windows blocked.
            if (found != null)
                foreach (Match dll in DllNameInText().Matches(message))
                    if (!string.Equals(dll.Value, found, StringComparison.OrdinalIgnoreCase)) return null;
            return found;
        }

        // A final stop may close a sentence. An extension or a path still belongs to the name.
        private const string NameEnd = @"(?![\w/\\-]|\.(?!\s|$))";

        [GeneratedRegex(@"(?<![\w.-])[\w.-]+\.dll" + NameEnd, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex DllNameInText();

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
