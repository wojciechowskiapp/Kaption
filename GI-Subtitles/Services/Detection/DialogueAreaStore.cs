using System;
using System.Collections.Generic;
using System.Drawing;
using Settings = GI_Subtitles.Core.Config.Config;

namespace GI_Subtitles.Services.Detection
{
    /// <summary>
    /// Quiet changes must never open a dialog over the game.
    /// An empty Client means no window was consulted.
    /// </summary>
    public readonly record struct AreaChange(string Region, DialogueAreaMode Mode, AreaOrigin Origin, bool Quiet, Rectangle Client);

    /// <summary>
    /// Discard background lookups if the player changed the frame, mode or game while they ran.
    /// </summary>
    public readonly record struct AreaSnapshot(string Region, DialogueAreaMode Mode, string Game)
    {
        public static AreaSnapshot Take() => new(DialogueAreaStore.Region, DialogueAreaStore.Mode, Settings.Get<string>("Game", "Genshin"));

        public bool IsCurrent => this == Take();
    }

    /// <summary>
    /// Save on the UI thread so the reader, panel and undo state see the same region and mode.
    /// </summary>
    public static class DialogueAreaStore
    {
        public const string RegionKey = "Region";
        public const string ModeKey = "Region.Mode";
        public const string PreviousKey = "Region.Previous";
        /// <summary>
        /// Use this to distinguish automatic areas from drawings when no mode was saved.
        /// </summary>
        public const string FilledKey = "RegionAutoFilled";
        /// <summary>
        /// Show the adjustment notice only while the widened frame is current.
        /// </summary>
        public const string WidenedKey = "Region.Widened";
        public const string AcceptedKey = "Region.Accepted";

        /// <summary>Changed runs on the saving thread.</summary>
        public static event Action<AreaChange> Changed;

        internal static DialogueAreaCounters Counters { get; set; } = DialogueAreaCounters.Default;

        public static string Region => Settings.Get<string>(RegionKey, "");

        public static DialogueAreaMode Mode =>
            DialogueArea.ModeOf(Settings.Get<string>(ModeKey, null), Region, Settings.Get<string>(FilledKey, null));

        public static void Commit(Rectangle area, DialogueAreaMode mode, AreaOrigin origin, bool quiet, Rectangle client = default) =>
            Commit(DialogueArea.Format(area), mode, origin, quiet, client);

        /// <summary>
        /// Repeated saves of the same area and mode must not count twice or reset the reader.
        /// </summary>
        public static void Commit(string region, DialogueAreaMode mode, AreaOrigin origin, bool quiet, Rectangle client = default)
        {
            string before = Region;
            var changes = new Dictionary<string, object>();
            // Even identical coordinates become the player's own frame when drawn again.
            if (origin is AreaOrigin.Drawn or AreaOrigin.Typed) changes[WidenedKey] = changes[PreviousKey] = "";
            if (region == before && mode == Mode && origin != AreaOrigin.Widened)
            {
                if (changes.Count > 0) Settings.SetMany(changes);
                return;
            }
            if (origin == AreaOrigin.Widened)
            {
                // Repeated widening must preserve the original drawing for undo.
                if (before != Settings.Get<string>(WidenedKey, null)) changes[PreviousKey] = before;
                changes[WidenedKey] = region;
            }
            changes[RegionKey] = region;
            changes[ModeKey] = DialogueArea.Name(mode);
            if (mode == DialogueAreaMode.Auto) changes[FilledKey] = region;
            Settings.SetMany(changes); // one write of the file: the game window may be moving under the reader
            // Setup can save before the main window subscribes.
            Counters?.CountArea(Settings.Get<string>("Game", "Genshin"), origin, client.Width, client.Height);
            Changed?.Invoke(new AreaChange(region, mode, origin, quiet, client));
        }

        /// <summary>Exact mode applies to new drawings too.</summary>
        public static void CommitDrawing(Rectangle area) => CommitDrawing(DialogueArea.Format(area));

        public static void CommitDrawing(string region) =>
            Commit(region, Mode == DialogueAreaMode.Exact ? DialogueAreaMode.Exact : DialogueAreaMode.Hand, AreaOrigin.Drawn, quiet: false);

        public static bool IsWidened =>
            Mode == DialogueAreaMode.Hand && !string.IsNullOrEmpty(Settings.Get<string>(WidenedKey, null))
            && Region == Settings.Get<string>(WidenedKey, null) && DialogueArea.Parse(Settings.Get<string>(PreviousKey, null)) != null;

        /// <summary>
        /// Turning exact mode on restores the drawing.
        /// Turning it off keeps the current frame as a hint.
        /// </summary>
        public static bool KeepExact(bool on)
        {
            string region = Region;
            if (DialogueArea.Parse(region) == null) return false;
            DialogueAreaMode mode = Mode;
            if (on)
            {
                if (mode == DialogueAreaMode.Exact) return false;
                bool undone = IsWidened;
                if (undone) region = Settings.Get<string>(PreviousKey, null);
                Commit(region, DialogueAreaMode.Exact, undone ? AreaOrigin.Undone : AreaOrigin.Chosen, quiet: false);
                return true;
            }
            if (mode != DialogueAreaMode.Exact) return false;
            Commit(region, DialogueAreaMode.Hand, AreaOrigin.Chosen, quiet: false);
            return true;
        }

        /// <summary>
        /// Accepting a wider frame discards the original
        /// drawing but still allows future widening.
        /// </summary>
        public static bool KeepWidened()
        {
            if (!IsWidened) return false;
            Settings.Set(WidenedKey, "");
            Settings.Set(PreviousKey, "");
            Counters?.CountChoice(Settings.Get<string>("Game", "Genshin"), DialogueAreaCounters.KeptWidened);
            return true;
        }

        /// <summary>Suppress further warnings for the frame the player chose to keep.</summary>
        public static void KeepMine()
        {
            Settings.Set(AcceptedKey, Region);
            Counters?.CountChoice(Settings.Get<string>("Game", "Genshin"), DialogueAreaCounters.KeptMine);
        }

        public static bool IsKeptMine => !string.IsNullOrEmpty(Region) && Region == Settings.Get<string>(AcceptedKey, null);
    }
}
