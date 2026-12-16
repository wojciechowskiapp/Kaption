using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views;

/// <summary>A local portrait. Face and accessory indices are stable profile values, so append new entries.</summary>
public partial class PlayerAvatar : UserControl
{
    // Load the bundled drawings once per UI thread, not once for every message in a poll.
    [ThreadStatic] private static ResourceDictionary _drawings;

    [ThreadStatic] private static DrawingImage[,,] _portraits;

    // Positions are in the same 96-unit space as the face drawings. Each piece is drawn around its pin.
    private readonly record struct Pin(double X, double Y, double Scale = 1, double Angle = 0);
    private sealed record Face(string Key, Pin Bow, Pin Star, Pin Moon, Pin Crown);
    private static readonly Face[] Faces =
    [
        new("ChatAvatar_Fox",     new(68, 23, .82, 13), new(66, 19, .89, 11), new(48, 21, .94), new(48, 21, .89)),
        new("ChatAvatar_Panda",   new(69, 23, .95, 17), new(70, 19, .92, 12), new(48, 19),      new(48, 18, 1.0)),
        new("ChatAvatar_Frog",    new(73, 14, .66,  5), new(77, 14, .74, 15), new(48, 17, .79), new(48, 14, .81)),
        new("ChatAvatar_Cat",     new(67, 21, .79, 12), new(63, 18, .86,  9), new(48, 21, .88), new(48, 21, .87)),
        new("ChatAvatar_Owl",     new(66, 21, .84, 16), new(64, 18, .89, 12), new(48, 18, .92), new(48, 18, .89)),
        new("ChatAvatar_Axolotl", new(65, 25, .93, 18), new(66, 21, .99, 14), new(48, 23, 1.1), new(48, 22, 1.1)),
        new("ChatAvatar_Bunny",   new(68, 26, .85, 15), new(64, 20, .92, 15), new(48, 20),      new(48, 19, .91)),
        new("ChatAvatar_Puppy",   new(68, 18, .82, 14), new(65, 17, .87, 12), new(48, 16, .95), new(48, 16, .92)),
        new("ChatAvatar_Dragon",  new(68, 19, .79, 13), new(63, 18, .87, 13), new(48, 17, .87), new(48, 17, .83)),
        new("ChatAvatar_Bat",     new(63, 25, .82, 11), new(61, 21, .92, 11), new(48, 22, .96), new(48, 21, .88)),
        new("ChatAvatar_Ghost",   new(69, 18, .80, 14), new(65, 17, .87, 15), new(48, 16, .86), new(48, 16, .89)),
        new("ChatAvatar_Penguin", new(67, 20, .84, 14), new(66, 17, .85, 12), new(48, 15, .84), new(48, 15, .88))
    ];

    public static IReadOnlyList<string> FaceKeys { get; } = Array.AsReadOnly(Array.ConvertAll(Faces, face => face.Key));

    private static DrawingImage PortraitFor(int face, int accessory, int frame)
    {
        _drawings ??= new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{typeof(PlayerAvatar).Assembly.GetName().Name};component/Resources/ChatAvatars.xaml")
        };
        _portraits ??= new DrawingImage[Faces.Length, AccessoryKeys.Count, FrameKeys.Count];
        if (_portraits[face, accessory, frame] is { } cached) return cached;

        if (frame != 0)
        {
            // Share the finished face, with its ornament, between all frames. The small crest sits on top.
            var trim = (DrawingGroup)_drawings[FrameKeys[frame]];
            var inset = new DrawingGroup
            {
                Transform = new TranslateTransform(8, 8),
                Children = { PortraitFor(face, accessory, 0).Drawing }
            };
            var framed = new DrawingImage(new DrawingGroup { Children = { trim.Children[0], inset, trim.Children[1] } });
            framed.Freeze();
            return _portraits[face, accessory, frame] = framed;
        }

        var fit = Faces[face];
        var image = (DrawingImage)_drawings[fit.Key];
        if (accessory != 0)
        {
            var composition = new DrawingGroup();
            var head = (DrawingGroup)image.Drawing;
            if (accessory is 2 or 3)
            {
                // The first layer is the disc. Tuck trails and wings behind the silhouette, leaving
                // the ears, horns and headphones in front and retaining the original circular crop.
                composition.Children.Add(head.Children[0]);
                composition.Children.Add(accessory == 2 ? Pinned("ChatCometTrail", fit.Star)
                    : (DrawingGroup)_drawings["ChatBatWings"]);
                var silhouette = new DrawingGroup { ClipGeometry = head.ClipGeometry };
                for (int i = 1; i < head.Children.Count; ++i) silhouette.Children.Add(head.Children[i]);
                composition.Children.Add(silhouette);
            }
            else composition.Children.Add(head);
            var pin = accessory switch { 1 => fit.Bow, 2 => fit.Star, 3 => fit.Moon, _ => fit.Crown };
            composition.Children.Add(Pinned(AccessoryKeys[accessory], pin));
            image = new DrawingImage(composition);
        }
        if (!image.IsFrozen) image.Freeze();
        return _portraits[face, accessory, 0] = image;
    }

    private static DrawingGroup Pinned(string key, Pin pin)
    {
        var transform = Matrix.Identity;
        transform.Scale(pin.Scale, pin.Scale);
        transform.Rotate(pin.Angle);
        transform.Translate(pin.X, pin.Y);
        return new DrawingGroup
        {
            Transform = new MatrixTransform(transform),
            Children = { (DrawingGroup)_drawings[key] }
        };
    }

    public static IReadOnlyList<string> AccessoryKeys { get; } = Array.AsReadOnly<string>([
        "", "ChatAccessory_Bow", "ChatAccessory_Star", "ChatAccessory_Wings", "ChatAccessory_Crown"
    ]);

    public static IReadOnlyList<string> FrameKeys { get; } = Array.AsReadOnly<string>([
        "", "ChatFrame_Circuit", "ChatFrame_Arcade", "ChatFrame_Lunar", "ChatFrame_Ember", "ChatFrame_Champion"
    ]);

    public static readonly DependencyProperty AuthorProperty = DependencyProperty.Register(
        nameof(Author), typeof(string), typeof(PlayerAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty AvatarProperty = DependencyProperty.Register(
        nameof(Avatar), typeof(int?), typeof(PlayerAvatar), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty AccessoryProperty = DependencyProperty.Register(
        nameof(Accessory), typeof(int), typeof(PlayerAvatar), new PropertyMetadata(0, Changed));
    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(
        nameof(Frame), typeof(int), typeof(PlayerAvatar), new PropertyMetadata(0, Changed));
    public static readonly DependencyProperty MotionEnabledProperty = DependencyProperty.Register(
        nameof(MotionEnabled), typeof(bool), typeof(PlayerAvatar), new PropertyMetadata(true, Changed));

    public string Author { get => (string)GetValue(AuthorProperty); set => SetValue(AuthorProperty, value); }
    public int? Avatar { get => (int?)GetValue(AvatarProperty); set => SetValue(AvatarProperty, value); }
    public int Accessory { get => (int)GetValue(AccessoryProperty); set => SetValue(AccessoryProperty, value); }
    public int Frame { get => (int)GetValue(FrameProperty); set => SetValue(FrameProperty, value); }
    public bool MotionEnabled { get => (bool)GetValue(MotionEnabledProperty); set => SetValue(MotionEnabledProperty, value); }

    public PlayerAvatar()
    {
        InitializeComponent();
        Refresh();
    }

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((PlayerAvatar)sender).Refresh();

    private void Refresh()
    {
        if (Portrait == null) return;
        if (!MotionEnabled) Tilt.BeginAnimation(RotateTransform.AngleProperty, null);
        int face = Avatar is int id && id >= 0 && id < FaceKeys.Count ? id : DefaultFace(Author);
        Portrait.Source = PortraitFor(face, Accessory > 0 && Accessory < AccessoryKeys.Count ? Accessory : 0,
            Frame > 0 && Frame < FrameKeys.Count ? Frame : 0);
    }

    public static int DefaultFace(string author)
    {
        // Keep the original six-way assignment for players who have never picked a portrait.
        uint hash = 0;
        foreach (char c in author ?? "") hash = unchecked(31 * hash + c);
        return (int)(hash % 6);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Rock(-4);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        Rock(6);
    }

    private void Rock(double angle)
    {
        if (!MotionEnabled || !Motion.Allowed) return;
        var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(Tilt.Angle, TimeSpan.Zero));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(angle, TimeSpan.FromMilliseconds(95), ease));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(-angle * 0.4, TimeSpan.FromMilliseconds(215), ease));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(335), ease));
        Tilt.BeginAnimation(RotateTransform.AngleProperty, animation);
    }
}
