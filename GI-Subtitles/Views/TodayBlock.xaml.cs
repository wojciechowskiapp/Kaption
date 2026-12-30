using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using GI_Subtitles.Services.Today;
using System.Windows.Controls;

namespace GI_Subtitles.Views
{
    public partial class TodayBlock : UserControl
    {
        public event Action<string> OpenUrl;
        public event Action ShowCardRequested;

        public event Action<string> ServerChanged;

        private bool _filling;

        public TodayBlock()
        {
            InitializeComponent();
        }

        // Hide the server selector when fewer than two reset schedules are available.
        public void SetServers(IReadOnlyList<TodayServerChoice> servers, string selectedId)
        {
            _filling = true;
            try
            {
                bool choice = servers != null && servers.Count > 1 && Visibility == Visibility.Visible;
                ServerRow.Visibility = choice ? Visibility.Visible : Visibility.Collapsed;
                ServerBox.ItemsSource = choice ? servers : null;
                if (choice)
                    ServerBox.SelectedItem = servers.FirstOrDefault(s => string.Equals(s.Id, selectedId, StringComparison.OrdinalIgnoreCase)) ?? servers[0];
            }
            finally
            {
                _filling = false;
            }
        }

        private void ServerBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_filling || ServerBox.SelectedItem is not TodayServerChoice chosen) return;
            ServerChanged?.Invoke(chosen.Id);
        }

        public void Apply(TodayCardViewModel vm, string title)
        {
            if (vm == null || vm.BlockSections.Count == 0)
            {
                Visibility = Visibility.Collapsed;
                SectionList.ItemsSource = null;
                return;
            }
            TitleRun.Text = title ?? "";
            DayRun.Text = string.IsNullOrEmpty(vm.DayTitle) ? "" : "  ·  " + vm.DayTitle;
            SectionList.ItemsSource = vm.BlockSections;
            Visibility = Visibility.Visible;
        }

        private void Link_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is TodayCardViewModel.LineVm { Url: { Length: > 0 } url }) OpenUrl?.Invoke(url);
        }

        private void Show_Click(object sender, RoutedEventArgs e) => ShowCardRequested?.Invoke();
    }
}
