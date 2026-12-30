namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// Unknown games can safely use accent detection.
    /// Classification has no cross-game data access.
    /// </summary>
    public static class TextBlockClassifierFactory
    {
        /// <summary>
        /// Stateless instances can be shared on the OCR tick without allocation or locking.
        /// </summary>
        public static ITextBlockClassifier Create(string game)
        {
            var profile = Detection.GameRegionProfile.Get(game);
            if (profile.UsesCentredRowClassifier)
                return profile.FiltersOcrJunk ? SpeakerRowTextBlockClassifier.CentredWithJunkFilter : SpeakerRowTextBlockClassifier.Centred;
            if (profile.UsesInlineSpeakerClassifier)
                return profile.FiltersOcrJunk ? InlineSpeakerClassifier.WithJunkFilter : InlineSpeakerClassifier.Instance;
            if (profile.UsesGeometryClassifier) return GeometryTextBlockClassifier.Instance;
            if (profile.UsesSpeakerRowClassifier)
            {
                return profile.FiltersOcrJunk
                    ? SpeakerRowTextBlockClassifier.WithJunkFilter
                    : SpeakerRowTextBlockClassifier.Instance;
            }
            return AccentColorTextBlockClassifier.For(profile.FiltersOcrJunk, profile.DropsSideRows);
        }
    }
}
