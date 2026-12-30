using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace GI_Subtitles.Views.Shell
{
    // XAML order determines priority.
    // Preserve each waiting card's Visibility so it can take the next free slot.
    public sealed class OneAtATime : StackPanel
    {
        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            var cards = Children.Cast<UIElement>().ToList();
            Children.Clear();
            foreach (UIElement card in cards) Children.Add(new Slot(this, card));
            Choose();
        }

        public event Action Changed;

        public bool Shows(UIElement card) => Children.OfType<Slot>().Any(s => s.Child == card && s.Visibility == Visibility.Visible);

        private void Choose()
        {
            var slots = Children.OfType<Slot>().ToList();
            Slot before = slots.Find(s => s.Visibility == Visibility.Visible), now = slots.Find(s => s.Wanted == Visibility.Visible);
            bool focused = before?.IsKeyboardFocusWithin == true;
            foreach (Slot slot in slots) slot.Visibility = slot == now ? Visibility.Visible : Visibility.Collapsed;
            if (before == now) return;
            // Move keyboard focus to the replacement card
            // or the next control when a card disappears.
            if (focused) (now ?? (FrameworkElement)this).MoveFocus(new TraversalRequest(now != null ? FocusNavigationDirection.First : FocusNavigationDirection.Next));
            Changed?.Invoke();
        }

        private sealed class Slot : Decorator
        {
            private static readonly DependencyProperty WantedProperty = DependencyProperty.Register(
                "Wanted", typeof(Visibility), typeof(Slot),
                new PropertyMetadata(Visibility.Collapsed, (d, _) => ((Slot)d)._owner?.Choose()));
            private readonly OneAtATime _owner;

            internal Visibility Wanted => (Visibility)GetValue(WantedProperty);

            internal Slot(OneAtATime owner, UIElement card)
            {
                Child = card;
                SetBinding(WantedProperty, new Binding(nameof(Visibility)) { Source = card });
                _owner = owner;
            }
        }
    }
}
