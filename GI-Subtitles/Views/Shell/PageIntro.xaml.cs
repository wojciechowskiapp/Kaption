using System;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Study;

namespace GI_Subtitles.Views.Shell;

// First-visit cards must leave keyboard focus and the surrounding layout in place.
public partial class PageIntro : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(PageIntro));
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(PageIntro));
    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(nameof(Note), typeof(string), typeof(PageIntro));
    public static readonly DependencyProperty ActionTextProperty = DependencyProperty.Register(nameof(ActionText), typeof(string), typeof(PageIntro),
        new PropertyMetadata((d, e) => ((PageIntro)d).ActionRow.Visibility = string.IsNullOrEmpty((string)e.NewValue) ? Visibility.Collapsed : Visibility.Visible));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }
    public string ActionText { get => (string)GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }

    public PageIntro() => InitializeComponent();

    internal void ShowLine(StudyLine line)
    {
        Line.Visibility = line == null ? Visibility.Collapsed : Visibility.Visible;
        LineSpeaker.Text = line?.Speaker;
        LineEnglish.Text = line?.En;
        LinePolish.Text = line?.Pl;
    }

    // Treat the last character as the key even when it is a plus sign.
    internal void ShowKeys(string shortcut)
    {
        Keys.Visibility = Visibility.Visible;
        Keys.ItemsSource = (string[])[.. shortcut[..^1].Split('+', StringSplitOptions.RemoveEmptyEntries), shortcut[^1..]];
    }
}
