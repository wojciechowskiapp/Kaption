using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace GI_Subtitles.Views
{
    public enum SkillChipKind { Burst, Skill, Normal, Other }

    public static class SkillChipText
    {
        public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
            "Text", typeof(string), typeof(SkillChipText), new PropertyMetadata(null, OnTextChanged));

        public static string GetText(DependencyObject d) => (string)d.GetValue(TextProperty);
        public static void SetText(DependencyObject d, string value) => d.SetValue(TextProperty, value);

        // Match SkillMarkers abbreviations and rank notation, including Wuthering Waves S1–S6.
        private static readonly Regex Marker = new(
            @" \((Q|E|Atak|Basic|Skill|Ult|Special|Chain|Dodge|Assist|Talent|Technique|Liberation|Forte|Intro|Outro|Tune Break|[CEMS]\d)\)",
            RegexOptions.CultureInvariant);

        public static SkillChipKind KindOf(string marker) => marker switch
        {
            "Q" or "Ult" or "Chain" or "Liberation" => SkillChipKind.Burst,
            "E" or "Skill" or "Special" => SkillChipKind.Skill,
            "Atak" or "Basic" => SkillChipKind.Normal,
            _ => SkillChipKind.Other,
        };

        public static IReadOnlyList<(string Text, string Marker)> Split(string text)
        {
            var pieces = new List<(string, string)>();
            if (string.IsNullOrEmpty(text)) return pieces;
            int at = 0;
            foreach (Match m in Marker.Matches(text))
            {
                if (m.Index > at) pieces.Add((text.Substring(at, m.Index - at), null));
                pieces.Add((null, m.Groups[1].Value));
                at = m.Index + m.Length;
            }
            if (at < text.Length) pieces.Add((text.Substring(at), null));
            return pieces;
        }

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock block) return;
            string text = e.NewValue as string ?? string.Empty;
            block.Inlines.Clear();
            foreach (var (piece, marker) in Split(text))
            {
                if (marker == null)
                {
                    block.Inlines.Add(new Run(piece));
                    continue;
                }
                block.Inlines.Add(new Run(" "));
                block.Inlines.Add(new InlineUIContainer(Chip(marker)) { BaselineAlignment = BaselineAlignment.Center });
            }
            // Screen readers get what the text said
            // before the chips: "Kamisato Art: Hyouka (E)".
            AutomationProperties.SetName(block, text);
        }

        private static Border Chip(string marker)
        {
            var label = new TextBlock
            {
                Text = Shell.Typo.Track(marker, CultureInfo.InvariantCulture),
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var chip = new Border
            {
                Child = label,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5, 0, 5, 0),
                MinHeight = 16,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
                Focusable = false,
            };
            switch (KindOf(marker))
            {
                case SkillChipKind.Burst:
                    chip.SetBinding(Border.BackgroundProperty, Page("ElementFill"));
                    chip.SetBinding(Border.BorderBrushProperty, Page("ElementFill"));
                    label.SetBinding(TextBlock.ForegroundProperty, Page("ElementInk"));
                    break;
                case SkillChipKind.Skill:
                    chip.Background = Brushes.Transparent;
                    chip.SetBinding(Border.BorderBrushProperty, Page("ElementText"));
                    label.SetBinding(TextBlock.ForegroundProperty, Page("ElementText"));
                    break;
                case SkillChipKind.Normal:
                    chip.Background = Brushes.Transparent;
                    chip.SetResourceReference(Border.BorderBrushProperty, "Char_FgMuted");
                    label.SetResourceReference(TextBlock.ForegroundProperty, "Char_FgMuted");
                    break;
                default:
                    chip.Background = Brushes.Transparent;
                    chip.SetResourceReference(Border.BorderBrushProperty, "Char_Ring");
                    label.SetResourceReference(TextBlock.ForegroundProperty, "Char_FgMuted");
                    break;
            }
            return chip;
        }

        private static Binding Page(string property) => new Binding("DataContext." + property)
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(UserControl), 1),
        };
    }
}
