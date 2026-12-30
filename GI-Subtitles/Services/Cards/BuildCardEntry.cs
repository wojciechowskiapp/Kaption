using System;
using System.Threading.Tasks;

namespace GI_Subtitles.Services.Cards
{
    public enum UidSource { None, Remembered, Screen }

    // A missing UID opens the form. A missing read outcome means no capture was attempted.
    public readonly record struct BuildCardTarget(string Url, string Uid, UidSource Source, UidReadOutcome? ReadOutcome = null);

    // Read the screen only for a supported game without a saved UID.
    public static class BuildCardEntry
    {
        public static async Task<BuildCardTarget> ResolveAsync(string gameId, string uiLanguage, Func<Task<UidReadResult>> readFromScreen)
        {
            string game = BuildCardLink.CardGame(gameId);
            string uid = BuildCardMemory.Recall(gameId);
            var source = uid != null ? UidSource.Remembered : UidSource.None;
            UidReadOutcome? outcome = null;
            if (uid == null && game != null && readFromScreen != null)
            {
                UidReadResult read = await readFromScreen();
                outcome = read.Outcome;
                if (BuildCardMemory.Remember(gameId, read.Uid))
                {
                    uid = read.Uid;
                    source = UidSource.Screen;
                }
            }
            return new BuildCardTarget(BuildCardLink.Url(game, uid, uiLanguage), uid, source, outcome);
        }
    }
}
