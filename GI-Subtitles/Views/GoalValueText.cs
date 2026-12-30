using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using GI_Subtitles.Services.Characters;

namespace GI_Subtitles.Views
{
    // The display font leaves about 2 px between thousands. Add 0.08 em before each gap as on the site.
    // Keep the original number intact for screen readers.
    public static class GoalValueText
    {
        public const double GapEm = 0.08;

        public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
            "Text", typeof(string), typeof(GoalValueText), new PropertyMetadata(null, OnTextChanged));

        public static string GetText(DependencyObject d) => (string)d.GetValue(TextProperty);
        public static void SetText(DependencyObject d, string value) => d.SetValue(TextProperty, value);

        private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock block) return;
            string text = e.NewValue as string ?? string.Empty;
            block.Inlines.Clear();
            string[] parts = text.Split(StatGoalFormat.NarrowNoBreakSpace);
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    var spacer = new FrameworkElement { Width = block.FontSize * GapEm, Focusable = false };
                    block.Inlines.Add(new InlineUIContainer(spacer) { BaselineAlignment = BaselineAlignment.Baseline });
                    block.Inlines.Add(new Run(StatGoalFormat.NarrowNoBreakSpace.ToString()));
                }
                if (parts[i].Length > 0) block.Inlines.Add(new Run(parts[i]));
            }
            AutomationProperties.SetName(block, text);
        }
    }
}
