using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;

namespace GI_Subtitles.Views;

/// <summary>A display name only. The original alias remains the key for all chat actions.</summary>
internal readonly record struct ChatHandle(string Name, string Tag, int Color)
{
    // Generated from landing/src/components/lounge/handles.json. The public desktop mirror omits the site.
    // PlayerChatViewTests checks all 256 combinations against the source in the full repository.
    private static readonly string[] Prefixes = ["Mist", "Pixel", "Nova", "Sunny", "Night", "Frost", "Luna", "Echo", "Peach", "Cloud", "Star", "Mint", "Dusk", "Sky", "Neon", "Ember"];
    private static readonly string[] Suffixes = ["Fox", "Kit", "Moth", "Lynx", "Bun", "Paw", "Panda", "Finch", "Cat", "Bat", "Wolf", "Bear", "Fawn", "Ray", "Bee", "Pup"];

    public static ChatHandle From(string alias)
    {
        const string hex = "0123456789ABCDEF";
        if (alias is not { Length: 19 } || !alias.StartsWith("Player-", StringComparison.Ordinal)
            || alias.AsSpan(7).ContainsAnyExcept(hex))
            return new(alias ?? "", "", -1);
        return new(Prefixes[hex.IndexOf(alias[7])] + Suffixes[hex.IndexOf(alias[8])],
            "#" + alias[^4..], hex.IndexOf(alias[9]) % 6);
    }
}

/// <summary>Shared by the timeline, party, hidden players and private profile.</summary>
public sealed class PlayerChatName : TextBlock
{
    public static readonly DependencyProperty AliasProperty = DependencyProperty.Register(
        nameof(Alias), typeof(string), typeof(PlayerChatName), new PropertyMetadata(null, AliasChanged));
    public string Alias { get => (string)GetValue(AliasProperty); set => SetValue(AliasProperty, value); }
    public static readonly DependencyProperty ShowAliasProperty = DependencyProperty.Register(
        nameof(ShowAlias), typeof(bool), typeof(PlayerChatName), new PropertyMetadata(true, AliasChanged));
    public bool ShowAlias { get => (bool)GetValue(ShowAliasProperty); set => SetValue(ShowAliasProperty, value); }
    public static readonly DependencyProperty ShowTagProperty = DependencyProperty.Register(
        nameof(ShowTag), typeof(bool), typeof(PlayerChatName), new PropertyMetadata(true, AliasChanged));
    public bool ShowTag { get => (bool)GetValue(ShowTagProperty); set => SetValue(ShowTagProperty, value); }

    public PlayerChatName()
    {
        FontWeight = FontWeights.SemiBold;
        SetCurrentValue(FontSizeProperty, 14d);
        TextTrimming = TextTrimming.CharacterEllipsis;
    }

    private static void AliasChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var label = (PlayerChatName)target;
        var handle = ChatHandle.From(label.Alias);
        AutomationProperties.SetName(label, (handle.Name + " " + handle.Tag).TrimEnd());
        AutomationProperties.SetHelpText(label, label.ShowAlias ? label.Alias ?? "" : "");
        label.SetResourceReference(ForegroundProperty, handle.Color < 0 ? "TextBrush" : $"TextChat{handle.Color}Brush");
        label.Inlines.Clear();
        label.Inlines.Add(new Run(handle.Name));
        if (!label.ShowTag || handle.Tag == "") return;
        var tag = new Run("  " + handle.Tag) { FontSize = 11, FontWeight = FontWeights.Normal };
        tag.SetResourceReference(ForegroundProperty, "TextTertiaryBrush");
        label.Inlines.Add(tag);
    }
}
