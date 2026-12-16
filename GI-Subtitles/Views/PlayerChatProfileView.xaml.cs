using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace GI_Subtitles.Views
{
    public partial class PlayerChatProfileView : UserControl
    {
        public PlayerChatProfileView()
        {
            InitializeComponent();
            AddOptions(Faces, PlayerAvatar.FaceKeys);
            AddOptions(Accessories, PlayerAvatar.AccessoryKeys);
            AddOptions(Frames, PlayerAvatar.FrameKeys);
        }

        // Use the very same catalog and renderer as the transcript. Accessory previews follow the chosen face.
        private void AddOptions(ListBox list, IReadOnlyList<string> keys)
        {
            for (int i = 0; i < keys.Count; ++i)
            {
                int size = list == Accessories ? 40 : 34;
                var image = new PlayerAvatar { Width = size, Height = size };
                image.SetBinding(PlayerAvatar.MotionEnabledProperty, nameof(PlayerChatViewModel.PreviewMotion));
                if (list == Faces) image.Avatar = i;
                else image.SetBinding(PlayerAvatar.AvatarProperty, nameof(PlayerChatViewModel.PreviewFace));
                if (list == Accessories) image.Accessory = i;
                if (list == Frames)
                {
                    image.SetBinding(PlayerAvatar.AccessoryProperty, nameof(PlayerChatViewModel.PreviewAccessory));
                    image.Frame = i;
                }

                string label = keys[i] == "" ? "Chat_None" : "Chat_" + keys[i].Split('_')[1];
                var option = new ListBoxItem { Content = image };
                option.SetResourceReference(ToolTipProperty, label);
                option.SetResourceReference(AutomationProperties.NameProperty, label);
                list.Items.Add(option);
            }
        }

        private void Dice_Click(object sender, RoutedEventArgs e) => (DataContext as PlayerChatViewModel)?.RandomizeProfile();
        private void Cancel_Click(object sender, RoutedEventArgs e) => (DataContext as PlayerChatViewModel)?.CancelProfile();

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is PlayerChatViewModel model) await model.SaveProfileAsync();
        }
    }
}
