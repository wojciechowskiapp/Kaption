using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace GI_Subtitles.Views.Shell
{
    /// <summary>Where the keyboard is when the control that had it goes away.</summary>
    internal static class KeyboardPlace
    {
        /// <summary>
        /// True when nobody holds the keyboard any more: its control was hidden, switched off or removed, and WPF left it
        /// there or passed it to something around <paramref name="near"/>. False once the player has chosen another place.
        /// </summary>
        internal static bool IsLost(Visual near) =>
            Keyboard.FocusedElement is not UIElement { IsVisible: true, IsEnabled: true } at || at.IsAncestorOf(near);
    }
}
