using System.Collections.Generic;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Core.Input
{
    /// <summary>
    /// When Windows holds a shortcut for Kaption. RegisterHotKey takes a combination away from every other program, so
    /// only quick translate (Ctrl+Q and Ctrl+Shift+Q: any text on the screen) is held all the time. The others are held
    /// only while the selected game or one of Kaption's own windows is in front; elsewhere a browser gets Ctrl+1 and
    /// Ctrl+Shift+R back, an editor Ctrl+Shift+S and Ctrl+Shift+E.
    /// </summary>
    internal static class HotkeyScope
    {
        /// <summary>Quick translate and its repeat: they work on any window, so they stay registered.</summary>
        public static bool IsAlwaysOn(int id) => id is 9005 or 9006;

        /// <summary>The game-only shortcuts are wanted while the game or Kaption is in front.</summary>
        public static bool InScope(ForegroundTarget target) => target != ForegroundTarget.Other;

        /// <summary>
        /// What to register and what to unregister to go from <paramref name="registered"/> to what the scope wants.
        /// A key that was refused before is not in <paramref name="registered"/>, so it is tried again.
        /// </summary>
        public static (List<int> Register, List<int> Unregister) Plan(IEnumerable<int> ids, ISet<int> registered, bool inScope)
        {
            var register = new List<int>();
            var unregister = new List<int>();
            foreach (int id in ids)
            {
                bool want = inScope || IsAlwaysOn(id);
                bool held = registered.Contains(id);
                if (want && !held) register.Add(id);
                else if (!want && held) unregister.Add(id);
            }
            return (register, unregister);
        }

        /// <summary>
        /// The keys another program holds, after a round of attempts: a key let go because the game left the front is
        /// not a refusal, so only the keys tried in this round change their answer.
        /// </summary>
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
