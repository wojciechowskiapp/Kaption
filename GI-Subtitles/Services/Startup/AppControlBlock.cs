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
    // A blocked dependency can leave the process running without a window.
    // Identify the file and exit cleanly.
    public static partial class AppControlBlock
    {
        // winerror.h maps 4551, 4553, 4556–4559 and 4580–4582 to integrity and reputation policy failures.
        // 577 means invalid image hash and 1260 means access disabled by policy.
        private static readonly int[] Codes = [577, 1260, 4551, 4553, 4556, 4557, 4558, 4559, 4580, 4581, 4582];

        // ERROR_VIRUS_INFECTED 225 and ERROR_VIRUS_DELETED 226: the antivirus stopped the file.
        private static readonly int[] AntivirusCodes = [225, 226];

        // Both reader models require this native library.
        public const string NativeLibraryName = "OpenCvSharpExtern";
        private static readonly string[] ReaderLibraries =
            [NativeLibraryName, "onnxruntime_providers_shared", "onnxruntime", "DirectML"];

        public static bool TryMatch(Exception ex, out string file) => TryMatch(ex, out file, out _);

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
                // Require the loader failure and Win32 refusal on the same exception branch
                // to exclude blocked external programs.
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

        // Check for policy blocks before setup and sign-in.
        // Leave unrelated load failures to the consumer.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Exception FindBlockedReference(Assembly app)
        {
            foreach (var name in app.GetReferencedAssemblies())
            {
                try { Assembly.Load(name); }
                catch (Exception ex) when (TryMatch(ex, out _)) { return ex; }
                catch (Exception) { }
            }
            return null;
        }

        // Leave the native library loaded for the reader.
        public static Exception FindBlockedLibrary()
        {
            // By name: a load by path fails without the code in its text, and TryMatch needs it.
            try { NativeLibrary.Load(NativeLibraryName, typeof(AppControlBlock).Assembly, null); }
            catch (Exception ex) when (TryMatch(ex, out _)) { return ex; }
            catch (Exception) { }
            return null;
        }

        private static string ShortName(string name)
        {
            if (name.IndexOfAny(['\\', '/']) >= 0) return Path.GetFileName(name);   // a folder may hold a comma
            int comma = name.IndexOf(',');
            return comma > 0 ? name[..comma].Trim() + ".dll" : name;
        }
    }
}
