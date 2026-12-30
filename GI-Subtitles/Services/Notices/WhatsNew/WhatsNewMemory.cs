using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Notices.WhatsNew
{
    public interface IWhatsNewMemory
    {
        bool Enabled { get; set; }
        /// <summary>The newest release whose card this profile was shown (or that needed none).</summary>
        Version SeenThrough { get; set; }
        WhatsNewAnswer? AnswerOf(string feature);
        void Answer(string feature, WhatsNewAnswer answer);
        /// <summary>The level the tray was told about on a start without a window.</summary>
        Version TrayTold { get; set; }
    }

    // Save the feature and answer together so interruption cannot leave a partial choice.
    public sealed class ConfigWhatsNewMemory : IWhatsNewMemory
    {
        public const string EnabledKey = "WhatsNew.Enabled";
        public const string SeenThroughKey = "WhatsNew.SeenThrough";
        public const string AnswersKey = "WhatsNew.Answers";
        public const string TrayToldKey = "WhatsNew.TrayTold";
        public const int Cap = 500;

        public static ConfigWhatsNewMemory Default { get; } = new();

        // Raised on the thread that changed the setting.
        public static event Action EnabledChanged;

        public bool Enabled
        {
            get => Config.Get(EnabledKey, true);
            set
            {
                if (Config.Get(EnabledKey, true) == value && Config.Has(EnabledKey)) return;
                Config.Set(EnabledKey, value);
                EnabledChanged?.Invoke();
            }
        }

        public Version SeenThrough
        {
            get => ParseVersion(Config.Get<string>(SeenThroughKey, null));
            set { if (value != null) Config.Set(SeenThroughKey, value.ToString()); }
        }

        public Version TrayTold
        {
            get => ParseVersion(Config.Get<string>(TrayToldKey, null));
            set { if (value != null) Config.Set(TrayToldKey, value.ToString()); }
        }

        public WhatsNewAnswer? AnswerOf(string feature) => Find(Config.Get<string[]>(AnswersKey, null), feature);

        public void Answer(string feature, WhatsNewAnswer answer)
        {
            if (string.IsNullOrWhiteSpace(feature)) return;
            Config.Set(AnswersKey, With(Config.Get<string[]>(AnswersKey, null), feature, answer));
        }

        /// <summary>"stamina-notice=on": the last answer for a feature wins; anything unreadable is no answer.</summary>
        public static WhatsNewAnswer? Find(IEnumerable<string> answers, string feature)
        {
            if (string.IsNullOrWhiteSpace(feature)) return null;
            WhatsNewAnswer? found = null;
            foreach (string item in answers ?? Array.Empty<string>())
            {
                string[] parts = (item ?? "").Split('=');
                if (parts.Length != 2 || !string.Equals(parts[0], feature, StringComparison.Ordinal)) continue;
                found = parts[1] switch
                {
                    "on" => WhatsNewAnswer.On,
                    "later" => WhatsNewAnswer.Later,
                    "never" => WhatsNewAnswer.Never,
                    _ => found,
                };
            }
            return found;
        }

        // Keep the most recent answers when the list reaches its limit.
        public static string[] With(IEnumerable<string> answers, string feature, WhatsNewAnswer answer)
        {
            string word = answer switch { WhatsNewAnswer.On => "on", WhatsNewAnswer.Later => "later", _ => "never" };
            var next = (answers ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrEmpty(x) && !x.StartsWith(feature + "=", StringComparison.Ordinal))
                .Append(feature + "=" + word).ToList();
            return (next.Count > Cap ? next.Skip(next.Count - Cap) : next).ToArray();
        }

        public static Version ParseVersion(string text) => Version.TryParse(text?.Trim(), out Version v) ? v : null;
    }
}
