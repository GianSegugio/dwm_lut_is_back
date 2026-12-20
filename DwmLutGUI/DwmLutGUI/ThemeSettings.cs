using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace DwmLutGUI
{
    public sealed class ThemeSettings : INotifyPropertyChanged
    {
        private const string ReflectOS = "Reflect OS", Dark = "Dark", Light = "Light";
        private const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private const int UseImmersiveDarkMode = 20, CaptionColor = 35, TextColor = 36, DefaultColor = -1;

        private Application _application;
        private ResourceDictionary _palette;
        private string _selectedMode = ReflectOS;
        private bool _isDark;

        public event PropertyChangedEventHandler PropertyChanged;
        public ReadOnlyCollection<string> Modes { get; } = Array.AsReadOnly(new[] { ReflectOS, Dark, Light });

        public string SelectedMode
        {
            get => _selectedMode;
            set
            {
                if (value == _selectedMode || !Modes.Contains(value)) return;
                _selectedMode = value;
                Apply(modeChanged: true);
                try
                {
                    GuiConfig.Update(root =>
                    {
                        if ((string)root.Attribute(GuiConfig.ThemeAttribute) == value) return false;
                        root.SetAttributeValue(GuiConfig.ThemeAttribute, value);
                        return true;
                    });
                }
                catch (Exception ex)
                {
                    GuiDiag.LogError("Save theme to config.xml", ex);
                    var owner = _application.MainWindow;
                    if (owner?.IsVisible == true)
                        MessageBox.Show(owner, "The theme is applied for this session. Its setting could not be saved to config.xml.\n\n" + ex.Message,
                            "Theme", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedMode)));
            }
        }

        internal void Initialize(Application application)
        {
            _application = application;
            LoadMode();
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            Apply(modeChanged: true);
        }

        private void LoadMode()
        {
            try
            {
                GuiConfig.Update(root =>
                {
                    var saved = (string)root.Attribute(GuiConfig.ThemeAttribute);
                    _selectedMode = Modes.Contains(saved) ? saved : ReflectOS;
                    if (saved != null) return false;

                    root.SetAttributeValue(GuiConfig.ThemeAttribute, ReflectOS);
                    return true;
                });
            }
            catch (Exception ex)
            {
                _selectedMode = ReflectOS;
                GuiDiag.LogError("Load theme from config.xml", ex);
            }
        }

        internal void Shutdown()
        {
            if (_application != null) SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }

        private static object ReadValue(string key, string name, object fallback)
        {
            try { return Registry.GetValue(key, name, fallback) ?? fallback; }
            catch (Exception ex)
            {
                GuiDiag.LogError("Read " + name, ex);
                return fallback;
            }
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            var dispatcher = _application.Dispatcher;
            if (dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (!dispatcher.HasShutdownStarted && _selectedMode == ReflectOS)
                    Apply(modeChanged: false);
            }));
        }

        private void Apply(bool modeChanged)
        {
            bool dark = _selectedMode == Dark || (_selectedMode == ReflectOS &&
                ReadValue(PersonalizeKey, "AppsUseLightTheme", 1) is int value && value == 0);
            if (_palette == null || dark != _isDark)
            {
                var name = dark ? Dark : Light;
                var next = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Themes/" + name + ".xaml", UriKind.Absolute)
                };
                var merged = _application.Resources.MergedDictionaries;
                if (_palette == null) merged.Add(next);
                else merged[merged.IndexOf(_palette)] = next;
                _palette = next;
                _isDark = dark;
            }
            else if (!modeChanged) return;

            foreach (Window window in _application.Windows)
                if (window is MainWindow || window is AboutWindow)
                    ApplyTitleBar(new WindowInteropHelper(window).Handle);
        }

        internal void ApplyTitleBar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || _palette == null) return;
            int dark = _isDark ? 1 : 0;
            int caption = _selectedMode == ReflectOS ? DefaultColor : ColorRef("BackgroundColor");
            int text = _selectedMode == ReflectOS ? DefaultColor : ColorRef("ForegroundColor");
            DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref dark, sizeof(int));
            DwmSetWindowAttribute(hwnd, CaptionColor, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, TextColor, ref text, sizeof(int));
        }

        private int ColorRef(string key)
        {
            var color = (Color)_palette[key];
            return color.R | (color.G << 8) | (color.B << 16);
        }

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
