using System;
using System.Windows;
using System.Windows.Controls;

using NotePadClone.Services;

namespace NotePadClone.Controls
{
    /// <summary>
    /// Default-value settings window for new documents: lists every toggle (including the
    /// right sidebar) and sets each one's default on/off for new windows; written to SettingsService only on OK.
    /// </summary>
    public partial class DefaultSettingsWindow : Window
    {
        private readonly SettingsService _settings;

        public DefaultSettingsWindow(SettingsService settings, bool ownerIsDarkTheme)
        {
            InitializeComponent();
            _settings = settings;

            // Follow the owner window's current theme so the panel stays readable in both
            // dark and light mode (same resource-swap approach as WindowService.SwitchWindowTheme).
            ApplyTheme(ownerIsDarkTheme);

            DarkThemeToggle.IsChecked = settings.DefaultDarkTheme;
            SidePanelToggle.IsChecked = settings.DefaultShowSidePanel;
            BrowseToggle.IsChecked = settings.DefaultBrowseMode;
            LineNumbersToggle.IsChecked = settings.ShowLineNumbers;
            WordWrapToggle.IsChecked = settings.DefaultWordWrap;
            PathBarToggle.IsChecked = settings.DefaultShowPathBar;
            RightSidebarToggle.IsChecked = settings.DefaultShowRightSidebar;
        }

        /// <summary>
        /// This panel is fixed-size (ResizeMode=NoResize, ShowInTaskbar=False), so minimize/maximize
        /// is meaningless; only Close is kept. Collapse the chrome template's named parts locally—
        /// local values outrank style triggers, so MaterialDesignWindowChrome stays shared (no new template).
        /// </summary>
        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            HideChromePart("PART_MinimizeButton");
            HideChromePart("PART_MaximizeButton");
        }

        private void HideChromePart(string partName)
        {
            if (Template?.FindName(partName, this) is FrameworkElement part)
                part.Visibility = Visibility.Collapsed;
        }

        private void OnOkClick(object sender, RoutedEventArgs e)
        {
            // Persist ONLY on OK; Cancel/ESC discards. Multi-window safe: single file, last write wins (R4).
            _settings.DefaultDarkTheme = DarkThemeToggle.IsChecked == true;
            _settings.DefaultShowSidePanel = SidePanelToggle.IsChecked == true;
            _settings.DefaultBrowseMode = BrowseToggle.IsChecked == true;
            _settings.ShowLineNumbers = LineNumbersToggle.IsChecked == true;
            _settings.DefaultWordWrap = WordWrapToggle.IsChecked == true;
            _settings.DefaultShowPathBar = PathBarToggle.IsChecked == true;
            _settings.DefaultShowRightSidebar = RightSidebarToggle.IsChecked == true;
            DialogResult = true;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void ApplyTheme(bool isDarkTheme)
        {
            const string darkThemeUri = "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Dark.xaml";
            const string lightThemeUri = "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Light.xaml";
            var resourceDictionary = new ResourceDictionary
            {
                Source = new Uri(isDarkTheme ? darkThemeUri : lightThemeUri, UriKind.Absolute),
            };
            Resources.MergedDictionaries.Clear();
            Resources.MergedDictionaries.Add(resourceDictionary);
        }
    }
}