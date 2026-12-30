using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Startup
{
    // Velopack processes installer arguments before application switches.
    public static class StartupArguments
    {
        /// <summary>Start in the tray: icon and overlay come up, the app window stays closed. Written by "Start with Windows".</summary>
        public const string Tray = "--tray";

        /// <summary>Kaption restarted itself: the copy that started this one is still closing, wait for it.</summary>
        public const string Restarted = "--restarted";

        public static string InTheTray => string.Join(' ', Restarted, Tray);

        // Mark the replacement process to prevent repeated restarts after drawing faults.
        public const string DrawingStopped = "--drawing-stopped";

        public static string AfterDrawingStopped(bool tray) =>
            string.Join(' ', tray ? [Restarted, DrawingStopped, Tray] : new[] { Restarted, DrawingStopped });

        // Pass the requested game ID so the replacement can detect a failed settings save.
        public const string SwitchedGame = "--switched-game=";

        /// <summary>In the tray: a window would open over the game that has just started.</summary>
        public static string AfterGameSwitch(string gameId) => string.Join(' ', Restarted, SwitchedGame + gameId, Tray);

        public static string GameSwitchedTo(IEnumerable<string> args)
        {
            string flag = args?.FirstOrDefault(a => a?.Trim().StartsWith(SwitchedGame, StringComparison.OrdinalIgnoreCase) == true)?.Trim();
            return flag == null || flag.Length == SwitchedGame.Length ? null : flag.Substring(SwitchedGame.Length);
        }

        public static bool IsAfterDrawingStopped(IEnumerable<string> args) => Has(args, DrawingStopped);

        public static bool IsTrayStart(IEnumerable<string> args) => Has(args, Tray);

        public static bool IsRestart(IEnumerable<string> args) => Has(args, Restarted);

        private static bool Has(IEnumerable<string> args, string name) =>
            args != null && args.Any(a => string.Equals(a?.Trim(), name, StringComparison.OrdinalIgnoreCase));
    }

    // Keep test hosts away from the real Run key.
    public interface IRunKeyStore
    {
        IReadOnlyDictionary<string, string> ReadAll();
        void Set(string name, string command);
        void Delete(string name);
    }

    public sealed class RegistryRunKeyStore : IRunKeyStore
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public IReadOnlyDictionary<string, string> ReadAll()
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            if (key == null) return values;
            foreach (string name in key.GetValueNames())
            {
                // Unexpanded: a REG_EXPAND_SZ entry of another program is compared as written, never rewritten.
                if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command)
                    values[name] = command;
            }
            return values;
        }

        public void Set(string name, string command)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            key.SetValue(name, command, RegistryValueKind.String);
        }

        public void Delete(string name)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
        }
    }

    public sealed record RunKeyPlan(IReadOnlyList<string> Delete, string SetCommand)
    {
        public bool IsNoOp => Delete.Count == 0 && SetCommand == null;
    }

    // Register the quoted executable with --tray. Velopack replaces the contents of current but keeps that path stable.
    // Windows cannot launch the DLL returned by Assembly.Location. Remove stale entries when disabled.
    public static class WindowsStartup
    {
        public const string SettingKey = "AutoStart";
        public const string ValueName = "Kaption";

        // Include process names used by earlier installs.
        private static readonly string[] LegacyValueNames = { "GI-Subtitles" };

        /// <summary>File names (no extension) of Kaption's own binaries: a Run value that starts one of these is ours.</summary>
        private static readonly string[] OwnBinaryStems = { "Kaption", "GI-Subtitles" };

        public static string CommandFor(string executablePath) => $"\"{executablePath}\" {StartupArguments.Tray}";

        // Under dotnet Kaption.dll, register the adjacent app host instead of dotnet.exe.
        public static string ResolveExecutable(string processPath, string entryAssemblyPath, Func<string, bool> fileExists)
        {
            if (IsOwnBinary(processPath, ".exe")) return processPath;
            if (string.IsNullOrWhiteSpace(entryAssemblyPath)) return null;
            string host = Path.ChangeExtension(entryAssemblyPath, ".exe");
            return IsOwnBinary(host, ".exe") && fileExists != null && fileExists(host) ? host : null;
        }

        /// <summary>The program a Run command starts: the quoted part, else the text up to the first .exe/.dll.</summary>
        public static string TargetOf(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return string.Empty;
            string c = command.Trim();
            if (c[0] == '"')
            {
                int close = c.IndexOf('"', 1);
                return close > 0 ? c.Substring(1, close - 1) : c.Substring(1);
            }
            foreach (string ext in new[] { ".exe", ".dll" })
            {
                for (int at = c.IndexOf(ext, StringComparison.OrdinalIgnoreCase); at >= 0;
                     at = c.IndexOf(ext, at + 1, StringComparison.OrdinalIgnoreCase))
                {
                    int end = at + ext.Length;
                    if (end == c.Length || char.IsWhiteSpace(c[end])) return c.Substring(0, end);
                }
            }
            return c;
        }

        public static bool IsOurs(string name, string command)
        {
            if (string.Equals(name, ValueName, StringComparison.OrdinalIgnoreCase)) return true;
            if (LegacyValueNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
            string target = TargetOf(command);
            return IsOwnBinary(target, ".exe") || IsOwnBinary(target, ".dll");
        }

        private static bool IsOwnBinary(string path, string extension)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string file;
            try { file = Path.GetFileName(path.Trim()); }
            catch (ArgumentException) { return false; }
            return string.Equals(Path.GetExtension(file), extension, StringComparison.OrdinalIgnoreCase)
                && OwnBinaryStems.Contains(Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase);
        }

        // Leave existing entries untouched if enabled but no valid executable is available.
        public static RunKeyPlan Plan(bool enabled, string executablePath, IReadOnlyDictionary<string, string> values)
        {
            values ??= new Dictionary<string, string>();
            var ours = values.Where(v => IsOurs(v.Key, v.Value)).ToList();
            if (!enabled)
                return new RunKeyPlan(ours.Select(v => v.Key).ToList(), null);
            if (string.IsNullOrWhiteSpace(executablePath))
                return new RunKeyPlan(Array.Empty<string>(), null);

            string wanted = CommandFor(executablePath);
            var stale = ours.Where(v => !string.Equals(v.Key, ValueName, StringComparison.OrdinalIgnoreCase)).Select(v => v.Key).ToList();
            bool current = ours.Any(v => string.Equals(v.Key, ValueName, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(v.Value, wanted, StringComparison.Ordinal));
            return new RunKeyPlan(stale, current ? null : wanted);
        }

        public static RunKeyPlan Apply(bool enabled, string executablePath, IRunKeyStore store)
        {
            var plan = Plan(enabled, executablePath, store.ReadAll());
            foreach (string name in plan.Delete) store.Delete(name);
            if (plan.SetCommand != null) store.Set(ValueName, plan.SetCommand);
            return plan;
        }

        // Velopack allows 30 seconds for uninstall before logging starts. Never let cleanup abort it.
        public static void RemoveForUninstall()
        {
            try
            {
                string exe = ResolveExecutable(Environment.ProcessPath, Environment.GetCommandLineArgs()[0], File.Exists);
                RemoveForUninstall(E2EMode.IsActive, exe, () => new RegistryRunKeyStore());
            }
            catch { }
        }

        internal static void RemoveForUninstall(bool e2eMode, string executablePath, Func<IRunKeyStore> openStore)
        {
            if (!MayTouchRunKey(e2eMode, executablePath)) return;
            try { Apply(enabled: false, executablePath: null, openStore()); }
            catch { /* Windows skips a leftover entry once the executable is gone. */ }
        }

        /// <summary>Only Kaption's own executable, outside the end-to-end test mode, reads or writes the Run key.</summary>
        public static bool MayTouchRunKey(bool e2eMode, string executablePath) => !e2eMode && !string.IsNullOrWhiteSpace(executablePath);

        // Repair at launch and on changes. Registry restrictions must never prevent startup.
        public static void ApplySetting(bool enabled)
        {
            try
            {
                string exe = ResolveExecutable(Environment.ProcessPath, Environment.GetCommandLineArgs()[0], File.Exists);
                if (!MayTouchRunKey(E2EMode.IsActive, exe))
                {
                    // Test settings must not remove the player's own startup entry.
                    Logger.Log.Info("Start with Windows: not the player's Kaption (test mode, or started through another program); the Run entry is left as it is.");
                    return;
                }
                var plan = Apply(enabled, exe, new RegistryRunKeyStore());
                if (!plan.IsNoOp)
                    Logger.Log.Info($"Start with Windows: {(enabled ? "on" : "off")}; removed {plan.Delete.Count} entr{(plan.Delete.Count == 1 ? "y" : "ies")}" +
                                    (plan.SetCommand != null ? $", registered {plan.SetCommand}." : "."));
            }
            catch (Exception ex)
            {
                // A policy restriction is expected and needs no crash report.
                Logger.Log.Warn($"Start with Windows: could not update the Run entry: {ex.Message}");
            }
        }
    }
}
