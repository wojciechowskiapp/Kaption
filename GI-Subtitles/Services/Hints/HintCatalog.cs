using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.QuickTranslate;

namespace GI_Subtitles.Services.Hints
{
    public enum HintEntryKind
    {
        SheetRow,
        SheetFooter,
        Echo,
        StateTip,
        /// <summary>A shortcut nobody asked about; the only kind with a lifetime budget.</summary>
        TeachingTip,
    }

    public readonly record struct HintText(string Key, string Fallback);

    // Sheet rows show the binding separately. Other lines use {0} for the player's binding.
    // Reuse the Start card's wording so both surfaces agree.
    public sealed record HintEntry(string Id, HintEntryKind Kind, int KeyId, string TextKey, string Fallback,
        string LeadKey = null, string LeadFallback = null, double Seconds = 0);

    // Hide lines naming an unbound shortcut or one Windows refused to register.
    public readonly struct HintBindings
    {
        private readonly IReadOnlyDictionary<int, string> _byId;

        public HintBindings(IReadOnlyDictionary<int, string> byId) => _byId = byId;

        // Cache bindings until they change because each lookup reads the settings file.
        public static HintBindings From(Func<int, string> describe)
        {
            var byId = new Dictionary<int, string>(HintCatalog.KeyIds.Count);
            if (describe != null)
                foreach (int id in HintCatalog.KeyIds)
                    if (describe(id) is { Length: > 0 } text) byId[id] = text;
            return new HintBindings(byId);
        }

        public string Of(int keyId) =>
            _byId != null && _byId.TryGetValue(keyId, out string text) && !string.IsNullOrEmpty(text) ? text : null;

        public bool Allows(HintEntry entry) => entry != null && (entry.KeyId == 0 || Of(entry.KeyId) != null);
    }

    // Resolve hints locally with an English fallback. No network access.
    public static class HintCatalog
    {
        // IDs must match HotkeySettingsManager.GetDefaultSettings.
        public const int KeyToggleTranslation = 9000, KeyHideSubtitles = 9002, KeyShowDialogueFrame = 9003,
            KeyQuickTranslate = 9005, KeyFixLine = HotkeySettingsManager.FixLineHotkeyId;

        public static IReadOnlyList<int> KeyIds { get; } =
            new[] { KeyToggleTranslation, KeyHideSubtitles, KeyShowDialogueFrame, KeyQuickTranslate, KeyFixLine };

        public const double EchoSeconds = 4, ShortEchoSeconds = 2.5;
        /// <summary>A tip stays as long as its text takes to read, within these bounds.</summary>
        public const double MinTipSeconds = 6, MaxTipSeconds = 12;

        public static readonly HintText SheetHeader = new("Hint_Sheet_Header", "Kaption · shortcuts");

        public static IReadOnlyList<HintEntry> SheetRows { get; } = new[]
        {
            new HintEntry("key-quick-translate", HintEntryKind.SheetRow, KeyQuickTranslate, "Hint_Key_9005", "Translate any text on screen"),
            new HintEntry("key-hide", HintEntryKind.SheetRow, KeyHideSubtitles, "Hint_Key_9002", "Hide or show subtitles"),
            new HintEntry("key-fix-line", HintEntryKind.SheetRow, KeyFixLine, "Hint_Key_9007", "Fix this line"),
            new HintEntry("key-toggle", HintEntryKind.SheetRow, KeyToggleTranslation, "Hint_Key_9000", "Stop or resume translating"),
        };

        public static readonly HintEntry SheetFooter =
            new("footer", HintEntryKind.SheetFooter, KeyShowDialogueFrame, "Hint_Sheet_Footer", "{0} shows this again");
        /// <summary>The footer when the way back has no shortcut.</summary>
        public static readonly HintText SheetFooterNoKey =
            new("Hint_Sheet_Footer_NoKey", "This list is in Kaption too, on the Shortcuts tab.");

        public static readonly HintEntry EchoSubtitlesHidden = new("echo-subs-hidden", HintEntryKind.Echo, KeyHideSubtitles,
            "Hint_Echo_SubsHidden", "Subtitles hidden. {0} brings them back.", Seconds: EchoSeconds);
        public static readonly HintEntry EchoSubtitlesBack = new("echo-subs-back", HintEntryKind.Echo, 0,
            "Hint_Echo_SubsBack", "Subtitles are back.", Seconds: ShortEchoSeconds);
        public static readonly HintEntry EchoStopped = new("echo-stopped", HintEntryKind.Echo, KeyToggleTranslation,
            "Hint_Echo_Stopped", "Translation stopped. {0} starts it again.", Seconds: EchoSeconds);
        public static readonly HintEntry EchoHintsOff = new("echo-hints-off", HintEntryKind.Echo, 0,
            "Hint_Echo_HintsOff", "Hints are off. Turn them on in Kaption, on the Shortcuts tab.", Seconds: EchoSeconds);

        public static readonly HintEntry TipSubtitlesHidden = new("subs-hidden", HintEntryKind.StateTip, KeyHideSubtitles,
            "Hint_Tip_SubsHidden", "Someone is talking and subtitles are hidden. {0} shows them.");
        // The first sentence of these two is the Start card's own title, read from the same key.
        public static readonly HintEntry TipNoDialogue = new("no-dialogue", HintEntryKind.StateTip, 0,
            "Hint_Tip_NoDialogue", "Talk to someone in the game and the Polish line shows up.",
            LeadKey: "shell_Card_NoDialogue", LeadFallback: "No dialogue seen yet");
        public static readonly HintEntry TipNoMatch = new("no-match", HintEntryKind.StateTip, 0,
            "Hint_Tip_NoMatch", "Check that the game's text is in English.",
            LeadKey: "shell_Card_NoMatch", LeadFallback: "Kaption sees text but can't find the line");
        public static readonly HintEntry TipAreaHeldSmall = new("area-held-small", HintEntryKind.StateTip, 0,
            "Hint_Tip_AreaSmall", "The game's window is too small, so Kaption can't read the dialogue. Make it bigger.");
        public static readonly HintEntry TipAreaHeldOff = new("area-held-off", HintEntryKind.StateTip, 0,
            "Hint_Tip_AreaOff", "The game's window is partly off the screen, so Kaption can't read the dialogue. Move it back.");
        public static readonly HintEntry TipQuickTranslate = new("quick-translate", HintEntryKind.TeachingTip, KeyQuickTranslate,
            "Hint_Tip_QuickTranslate", "A quest, an item or a menu in English? Press {0} and mark the text.");
        public static readonly HintEntry TipFixLine = new("fix-line", HintEntryKind.TeachingTip, KeyFixLine,
            "Hint_Tip_FixLine", "A line reads wrong? Press {0} and write a better one. It works right away.");

        public static IReadOnlyList<HintEntry> TeachingTips { get; } = new[] { TipQuickTranslate, TipFixLine };

        public static readonly HintText StripPin = new("Hint_Strip_Pin", "Keep on screen");
        public static readonly HintText StripUnpin = new("Hint_Strip_Unpin", "Unpin");
        public static readonly HintText StripMove = new("Hint_Strip_Move", "Move to another spot");
        public static readonly HintText StripHide = new("Hint_Strip_Hide", "Hide");
        /// <summary>The × of a teaching tip: closing one means it never returns.</summary>
        public static readonly HintText StripNeverThis = new("Hint_Strip_NeverThis", "Don't show this again");
        public static readonly HintText StripNever = new("Hint_Strip_Never", "Don't show again");

        public static IReadOnlyList<HintEntry> Entries { get; } = new[]
        {
            SheetRows[0], SheetRows[1], SheetRows[2], SheetRows[3], SheetFooter,
            EchoSubtitlesHidden, EchoSubtitlesBack, EchoStopped, EchoHintsOff,
            TipSubtitlesHidden, TipNoDialogue, TipNoMatch, TipAreaHeldSmall, TipAreaHeldOff, TipQuickTranslate, TipFixLine,
        };

        public static IReadOnlyList<HintText> Labels { get; } =
            new[] { SheetHeader, SheetFooterNoKey, StripPin, StripUnpin, StripMove, StripHide, StripNeverThis, StripNever };

        /// <summary>Whether the sheet has anything to show: with no shortcut bound there is no sheet.</summary>
        public static bool HasRows(HintBindings bindings)
        {
            foreach (HintEntry row in SheetRows)
                if (bindings.Allows(row)) return true;
            return false;
        }

        public static List<HintEntry> RowsFor(HintBindings bindings)
        {
            var rows = new List<HintEntry>(SheetRows.Count);
            foreach (HintEntry row in SheetRows)
                if (bindings.Allows(row)) rows.Add(row);
            return rows;
        }

        // Use the Ctrl+Q reading rate within the hint duration limits.
        public static double TipSeconds(int chars) =>
            Math.Clamp(ReadingTime.BaseSeconds + Math.Max(0, chars) / ReadingTime.CharsPerSecond, MinTipSeconds, MaxTipSeconds);

        public static string Compose(string lead, string text)
        {
            lead = lead?.Trim().TrimEnd('.');
            return string.IsNullOrEmpty(lead) ? text : lead + ". " + text;
        }
    }
}
