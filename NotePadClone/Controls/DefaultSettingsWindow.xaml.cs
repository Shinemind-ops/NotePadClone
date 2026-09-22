using System;
using System.Windows;
using System.Windows.Controls;

using NotePadClone.Services;

namespace NotePadClone.Controls
{
    /// <summary>
    /// 新檔默認值設置視窗 —— 列出所有滑動開關（含右側欄本身），
    /// 每項設定「新開視窗時的默認 開/關」；按下「確定」才寫入 SettingsService。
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
        /// 呢個面板係固定大小（ResizeMode=NoResize、ShowInTaskbar=False），最小化／最大化冇意義，
        /// 只保留右上角「關閉」。用 chrome 模板嘅具名部件喺本地收起——本地值嘅優先度高於樣式觸發，
        /// 唔使另開一個 window template，MaterialDesignWindowChrome 繼續共用。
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
            // Persist ONLY on OK; Cancel/ESC discards. Multi-window safe: single file, last write wins.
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