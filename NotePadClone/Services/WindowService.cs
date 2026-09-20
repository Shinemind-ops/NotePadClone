using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

using Microsoft.Extensions.DependencyInjection;

using NotePadClone.ViewModels;

namespace NotePadClone.Services
{
    internal class WindowService(IServiceProvider serviceProvider) : IWindowService
    {
        private readonly IServiceProvider _serviceProvider = serviceProvider;

        public void OpenNewWindow<T>() where T : Window 
        {
            var window = _serviceProvider.GetService<T>() ?? throw new InvalidOperationException($"Could not resolve {typeof(T)}.");
            window.Show();
        }

        private const string DarkThemeUri = "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Dark.xaml";
        private const string LightThemeUri = "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Light.xaml";

        public void Minimize(Window window)
        {
            window.WindowState = WindowState.Minimized;
        }

        public void Maximize(Window window)
        {
            window.WindowState = WindowState.Maximized;
        }

        public void Restore(Window window)
        {
            window.WindowState = WindowState.Normal;
        }

        public void SubscribeToWindowEvents(Window window)
        {
            var viewModel = (WindowVm)window.DataContext;
            viewModel.CloseWindowRequestedEvent += (_, _) => window.Close();
            viewModel.MinimizeWindowRequestedEvent += (_, _) => Minimize(window);
            viewModel.MaximizeWindowRequestedEvent += (_, _) => Maximize(window);
            viewModel.RestoreWindowRequestedEvent += (_, _) => Restore(window);
        }

        public void SwitchWindowTheme(Window window)
        {
            var viewModel = (WindowVm)window.DataContext;
            var resourceDictionary = GetThemeResourceDictionary(viewModel.IsDarkTheme);
            window.Resources.MergedDictionaries.Clear();
            window.Resources.MergedDictionaries.Add(resourceDictionary);

            // Accent-color fix: in dark mode BundledTheme(Dark, DeepPurple)'s accent brushes stay
            // low-luminance purple (caret, selected tab text and underline all pick them up)—painful on black.
            // The dark branch overrides these brushes at window level with a bright ice blue
            // (same palette as AccentOutlinedButton); the light branch clears the overrides, back to app-level BundledTheme.
            if (viewModel.IsDarkTheme)
            {
                var ice = (SolidColorBrush)new BrushConverter().ConvertFromString("#4FC3F7")!;
                ice.Freeze();
                window.Resources["PrimaryHueMidBrush"] = ice;
                window.Resources["PrimaryHueMidForegroundBrush"] = Brushes.Black;
                window.Resources["PrimaryHueLightBrush"] = ice;
                window.Resources["PrimaryHueDarkBrush"] = ice;
            }
            else
            {
                // Light mode: remove the window-level overrides and hand back to app-level BundledTheme (theme purple).
                foreach (var key in new[] { "PrimaryHueMidBrush", "PrimaryHueMidForegroundBrush", "PrimaryHueLightBrush", "PrimaryHueDarkBrush" })
                {
                    window.Resources.Remove(key);
                }
            }
        }

        private static ResourceDictionary GetThemeResourceDictionary(bool isDarkTheme)
        {
            var resourceDictionary = new ResourceDictionary();
            string themeResource = isDarkTheme ? DarkThemeUri : LightThemeUri;
            resourceDictionary.Source = new Uri(themeResource, UriKind.Absolute);
            return resourceDictionary;
        }
    }
}
