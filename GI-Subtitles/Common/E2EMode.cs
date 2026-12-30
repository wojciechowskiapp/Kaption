using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Windows.Input;

#if DEBUG
// The suite checks this marker before launching Kaption.
[assembly: System.Reflection.AssemblyMetadata(GI_Subtitles.Common.E2EMode.BuildMarker, "true")]
#endif

namespace GI_Subtitles.Common
{
    // Debug-only isolation keeps tests out of the player’s profile, sign-in flow and global shortcuts.
    public static class E2EMode
    {
        public const string DataDirVariable = "KAPTION_E2E_DATA_DIR";

        public const string BuildMarker = "KaptionE2EMode";

#if DEBUG
        static E2EMode()
        {
            (DataDir, Refusal) = Decide(Environment.GetEnvironmentVariable(DataDirVariable), LiveProfile());
        }

        public static string DataDir { get; }

        public static string Refusal { get; }
#else
        public static string DataDir => null;
        public static string Refusal => null;
#endif

        public static bool IsActive => DataDir != null;

        public const string OneCopyVariable = "KAPTION_E2E_ONE_COPY";

        // Test instances can share a guard with each other while leaving the player’s instance alone.
        public static string OneCopyName => !IsActive ? Services.Startup.SingleInstance.AppName
            : Environment.GetEnvironmentVariable(OneCopyVariable) is { Length: > 0 } run ? "Kaption-E2E-" + run : null;

        internal static string LiveProfile() =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kaption");

        // Resolve existing ancestors by volume path so junctions, short names
        // and mapped drives cannot hide the live profile.
        internal static (string DataDir, string Refusal) Decide(string value, string liveProfile)
        {
            if (value == null) return (null, null);
            // Only an unset variable disables isolation. Refuse blank or invalid paths.
            string trimmed = value.Trim();
            if (!IsPlainDrivePath(trimmed))
                return (null, $"{DataDirVariable} must be a plain drive folder like C:\\folder, not \"{trimmed}\".");
            string dir = Path.GetFullPath(trimmed);
            string candidate, live;
            try
            {
                if (new DriveInfo(dir).DriveType == DriveType.Network)
                    return (null, $"{DataDirVariable} is on a network drive: \"{dir}\".");
                candidate = FinalLocation(dir);
                live = FinalLocation(liveProfile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                // Fail closed: a location that cannot be pinned down might be the profile.
                return (null, $"{DataDirVariable} could not be checked against the real profile: {ex.Message}");
            }
            if (IsSameOrInside(candidate, live))
                return (null, $"{DataDirVariable} points into the real profile ({liveProfile}).");
            return (dir, null);
        }

        // A second colon can name an NTFS stream such as Kaption::$INDEX_ALLOCATION
        // and reach the profile itself.
        internal static bool IsPlainDrivePath(string path) =>
            path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
            (path[2] == Path.DirectorySeparatorChar || path[2] == Path.AltDirectorySeparatorChar) &&
            path.IndexOf(':', 2) < 0;

        private static bool IsSameOrInside(string path, string root)
        {
            string p = Path.TrimEndingDirectorySeparator(path), r = Path.TrimEndingDirectorySeparator(root);
            // A volume root keeps its separator when trimmed: exactly one before the descendant check.
            string prefix = Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar;
            return p.Equals(r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        // Only missing folders may be appended without resolution. Access denied must fail the check.
        internal static string FinalLocation(string path)
        {
            string existing = Path.GetFullPath(path), tail = "";
            while (true)
            {
                try
                {
                    File.GetAttributes(existing);
                    break;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    string parent = Path.GetDirectoryName(existing)
                                    ?? throw new IOException($"No part of \"{path}\" exists.");
                    tail = tail.Length == 0 ? Path.GetFileName(existing) : Path.Combine(Path.GetFileName(existing), tail);
                    existing = parent;
                }
            }
            using SafeFileHandle handle = NativeMethods.CreateFileW(existing, 0,
                FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, NativeMethods.BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), existing);
            var buffer = new char[NativeMethods.MaxPath];
            uint length = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, NativeMethods.VolumeNameGuid);
            if (length == 0 || length >= buffer.Length)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), existing);
            string final = new string(buffer, 0, (int)length);
            return tail.Length == 0 ? final : Path.Combine(final, tail);
        }

        private static class NativeMethods
        {
            public const uint BackupSemantics = 0x02000000;   // FILE_FLAG_BACKUP_SEMANTICS: needed to open a folder
            public const uint VolumeNameGuid = 0x1;           // VOLUME_NAME_GUID, FILE_NAME_NORMALIZED
            public const int MaxPath = 32_768;                // the longest extended-length path

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare share, IntPtr security,
                                                            FileMode mode, uint flags, IntPtr template);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
        }

        /// <summary>Signalled by the suite to quit the app; per process, in the desktop session's namespace.</summary>
        public static string QuitEventName(int processId) => $@"Local\Kaption-E2E-Quit-{processId}";

        // UI Automation needs no physical input. Ignore desktop clicks and keys during a run.
        public static void DropDesktopInput(object sender, PreProcessInputEventArgs e)
        {
            if (e.StagingItem.Input is KeyEventArgs or TextCompositionEventArgs or MouseButtonEventArgs or MouseWheelEventArgs)
                e.Cancel();
        }
    }
}
