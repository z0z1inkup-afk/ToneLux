using EarTrumpet.UI.ViewModels;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace EarTrumpet.UI.Views
{
    public partial class SettingsContextMenuPage : UserControl
    {
        private readonly DispatcherTimer _imeResetTimer;
        private bool _handlersAttached;

        public SettingsContextMenuPage()
        {
            InitializeComponent();
            _imeResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _imeResetTimer.Tick += ImeResetTimer_Tick;

            Loaded += SettingsContextMenuPage_Loaded;
            Unloaded += SettingsContextMenuPage_Unloaded;
        }

        private void SettingsContextMenuPage_Loaded(object sender, RoutedEventArgs e)
        {
            if (_handlersAttached || SearchBox == null)
            {
                return;
            }

            _handlersAttached = true;
            TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, OnSearchPreviewTextInputStart);
            TextCompositionManager.AddPreviewTextInputUpdateHandler(SearchBox, OnSearchPreviewTextInputUpdate);
            TextCompositionManager.AddPreviewTextInputHandler(SearchBox, OnSearchPreviewTextInput);
            SearchBox.LostKeyboardFocus += OnSearchLostKeyboardFocus;
            SearchBox.TextChanged += OnSearchTextChanged;
        }

        private void SettingsContextMenuPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _imeResetTimer.Stop();
            SetComposing(false);

            if (!_handlersAttached || SearchBox == null)
            {
                return;
            }

            _handlersAttached = false;
            TextCompositionManager.RemovePreviewTextInputStartHandler(SearchBox, OnSearchPreviewTextInputStart);
            TextCompositionManager.RemovePreviewTextInputUpdateHandler(SearchBox, OnSearchPreviewTextInputUpdate);
            TextCompositionManager.RemovePreviewTextInputHandler(SearchBox, OnSearchPreviewTextInput);
            SearchBox.LostKeyboardFocus -= OnSearchLostKeyboardFocus;
            SearchBox.TextChanged -= OnSearchTextChanged;
        }

        private void OnSearchPreviewTextInputStart(object sender, TextCompositionEventArgs e)
        {
            SetComposing(true);
            _imeResetTimer.Stop();
            _imeResetTimer.Start();
        }

        private void OnSearchPreviewTextInputUpdate(object sender, TextCompositionEventArgs e)
        {
            SetComposing(true);
            _imeResetTimer.Stop();
            _imeResetTimer.Start();
        }

        private void OnSearchPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            _imeResetTimer.Stop();
            SetComposing(false);
        }

        private void OnSearchLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            _imeResetTimer.Stop();
            SetComposing(false);
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (SearchBox != null && string.IsNullOrEmpty(SearchBox.Text))
            {
                _imeResetTimer.Stop();
                SetComposing(false);
            }
        }

        private void ImeResetTimer_Tick(object sender, EventArgs e)
        {
            _imeResetTimer.Stop();
            SetComposing(false);
        }

        private void SetComposing(bool composing)
        {
            var vm = DataContext as SettingsContextMenuPageViewModel;
            if (vm != null)
            {
                vm.IsSearchComposing = composing;
            }
        }
    }
}
