using System;
using System.Collections.Generic;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Translation
{
    public readonly struct ComposedSubtitle
    {
        public ComposedSubtitle(string key, string packText, string layered, string header, string content, bool isPrediction)
        {
            Key = key;
            PackText = packText;
            Layered = layered;
            Header = header;
            Content = content;
            IsPrediction = isPrediction;
        }

        /// <summary>Predictions and misses have no matched dictionary key.</summary>
        public string Key { get; }
        public string PackText { get; }
        /// <summary>Keep corrected text separate from the player's name substitution.</summary>
        public string Layered { get; }
        public string Header { get; }
        public string Content { get; }
        public bool IsPrediction { get; }

        /// <summary>
        /// Only confirmed matches qualify for the player's last-line correction.
        /// </summary>
        public bool Records => !IsPrediction && !string.IsNullOrEmpty(Key) && !string.IsNullOrEmpty(Layered);
    }

    /// <summary>
    /// Apply community fixes first, then personal fixes and finally the player's name.
    /// Preview only while OCR has no text.
    /// </summary>
    public static class SubtitleComposer
    {
        public static ComposedSubtitle Compose(in SubtitleResolution resolution, bool hasOcrText, string predicted,
                                               TranslationLayers layers, string playerName, IReadOnlyList<string> nameTokens = null)
        {
            string key = resolution.Key ?? "";
            string header = resolution.Header ?? "";
            string pack = resolution.Content ?? "";
            string content = pack;
            if (key.Length > 0 && content.Length > 0 && layers != null) content = layers.Resolve(key, content);

            bool prediction = false;
            if (content.Length == 0)
            {
                header = "";
                if (!hasOcrText && !string.IsNullOrEmpty(predicted))
                {
                    content = predicted;
                    prediction = true;
                }
            }
            return new ComposedSubtitle(key, pack, content, header, WithPlayerName(content, playerName, nameTokens), prediction);
        }

        /// <summary>Predictions must use the same corrections as confirmed lines.</summary>
        public static string Prediction(TranslationLayers layers, string enText, string translation) =>
            layers == null ? translation : layers.Resolve(enText, translation);

        /// <summary>
        /// Use the game's default name token, falling back to Traveler when none is provided.
        /// </summary>
        public static string WithPlayerName(string content, string playerName, IReadOnlyList<string> tokens = null)
        {
            if (string.IsNullOrEmpty(playerName) || string.IsNullOrEmpty(content)) return content;
            foreach (string token in tokens ?? GameDesktop.DefaultPlayerNameTokens)
                if (!string.IsNullOrEmpty(token)) content = content.Replace(token, playerName, StringComparison.Ordinal);
            return content;
        }
    }
}
