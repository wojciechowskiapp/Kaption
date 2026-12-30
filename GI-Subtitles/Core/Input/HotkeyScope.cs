using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Core.Input
{
    // RegisterHotKey takes a shortcut away from other apps. Limit most bindings to the game or Kaption.
    // Quick translation works anywhere. Reserve the chat key only for players who enable chat.
    internal static class HotkeyScope
    {
        public static bool IsAlwaysOn(int id) => id is 9005 or 9006;

        // The XML format stores one char. Reserve private-use characters for F1 through F24.
        internal const char FirstFunctionKey = '\uE001';
        internal static bool IsFunctionKey(char key) => key is >= FirstFunctionKey and <= '\uE018';
        internal static string KeyName(char key) => IsFunctionKey(key)
            ? $"F{key - FirstFunctionKey + 1}" : char.ToUpperInvariant(key).ToString();

        internal static bool Allowed(int id, char key, bool ctrl, bool shift, bool alt) =>
            !IsAlwaysOn(id) || ctrl || shift || alt || IsFunctionKey(key);

        // Preserve saved bindings for unavailable actions without registering them.
        private static readonly HashSet<int> Supported =
            HotkeySettingsManager.GetDefaultSettings().Hotkeys.Select(h => h.Id).ToHashSet();

        public static bool IsAvailable(int id) => Supported.Contains(id);

        public static bool IsWanted(int id, bool chatOn) =>
            IsAvailable(id) && (id != HotkeySettingsManager.PlayerChatHotkeyId || chatOn);

        public static bool InScope(ForegroundTarget target) => target != ForegroundTarget.Other;

        // Retry refused keys on the next pass. Release even global shortcuts while recording a binding.
        public static (List<int> Register, List<int> Unregister) Plan(IEnumerable<int> ids, ISet<int> registered, bool inScope,
            bool chatOn, bool recording = false)
        {
            var register = new List<int>();
            var unregister = new List<int>();
            foreach (int id in ids)
            {
                bool want = !recording && IsWanted(id, chatOn) && (inScope || IsAlwaysOn(id));
                bool held = registered.Contains(id);
                if (want && !held) register.Add(id);
                else if (!want && held) unregister.Add(id);
            }
            return (register, unregister);
        }

        // Leaving the foreground is not a refusal. Update only the keys attempted this round.
        public static HashSet<int> Refused(ISet<int> refusedBefore, IReadOnlyDictionary<int, bool> attempts)
        {
            var refused = new HashSet<int>(refusedBefore);
            foreach (var (id, ok) in attempts)
            {
                if (ok) refused.Remove(id);
                else refused.Add(id);
            }
            return refused;
        }
    }
}
