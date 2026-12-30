using System;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Services.Games
{
    // Omitted vision fields retain profile defaults.
    // Missing pacing fields stay null so global defaults apply.
    public static class GameProfileBuilder
    {
        public static GameRegionProfile Build(GameManifest m)
        {
            GameDesktop d = m.Desktop ?? throw new ArgumentException($"{m.Id}: no desktop block", nameof(m));
            var p = new GameRegionProfile
            {
                GameId = m.GameId,
                DisplayName = m.Name,
                // Profiles without aliases use null.
                Aliases = m.Aliases is { Length: > 0 } aliases ? aliases : null,
                ProcessNames = m.Detect?.ProcessNames ?? Array.Empty<string>(),
                WindowTitles = m.Detect?.WindowTitles ?? Array.Empty<string>(),
                RequiresWindowTitle = m.Detect?.RequireTitle == true,
                DialogueXPct = d.Dialogue.X,
                DialogueYPct = d.Dialogue.Y,
                DialogueWPct = d.Dialogue.W,
                DialogueHPct = d.Dialogue.H,
                DialogueText = d.Dialogue.Text is GameRect t ? new RegionFraction(t.X, t.Y, t.W, t.H) : null,
                OcrIntervalMs = d.Pacing?.OcrIntervalMs,
                StabilityWindowFrames = d.Pacing?.StabilityWindowFrames,
                StableFramesChain = d.Pacing?.StableFramesChain,
                StableFramesDefault = d.Pacing?.StableFramesDefault,
                ForceOcrAfterSeconds = d.Pacing?.ForceOcrAfterSeconds,
            };

            if (d.SessionCheck is GameSessionCheck check)
            {
                // The schema refuses a negative; here it reads as 0, which switches that sentence off.
                if (check.BlackSeconds is int black) p.CheckBlackSeconds = Math.Max(0, black);
                if (check.UnmatchedReads is int unmatched) p.CheckUnmatchedReads = Math.Max(0, unmatched);
                if (check.QuietSeconds is int quiet) p.CheckQuietSeconds = Math.Max(0, quiet);
            }

            GameVision v = d.Vision;
            if (v == null) return p;
            if (v.Classifier != null)
            {
                p.UsesGeometryClassifier = string.Equals(v.Classifier, GameVision.Geometry, StringComparison.Ordinal);
                p.UsesSpeakerRowClassifier = string.Equals(v.Classifier, GameVision.SpeakerRow, StringComparison.Ordinal);
                p.UsesInlineSpeakerClassifier = string.Equals(v.Classifier, GameVision.InlineSpeaker, StringComparison.Ordinal);
                p.UsesCentredRowClassifier = string.Equals(v.Classifier, GameVision.CentredRow, StringComparison.Ordinal);
            }
            if (v.StripsSpeakerNameDecoration is bool strip) p.StripsSpeakerNameDecoration = strip;
            if (v.SubtitlePadVertical is int pad) p.SubtitlePadVertical = pad;
            if (v.OcrJunkFilter is bool junk) p.FiltersOcrJunk = junk;
            if (v.SideRowFilter is bool side) p.DropsSideRows = side;
            if (v.DialogueEvidence is bool evidence) p.RequiresDialogueEvidence = evidence;
            if (v.FadedReadFilter is bool faded) p.RejectsFadedReads = faded;
            if (v.TypingWatch is bool typing) p.WatchesTyping = typing;
            return p;
        }
    }
}
