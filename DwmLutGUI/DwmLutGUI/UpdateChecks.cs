using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Xml.Linq;

namespace DwmLutGUI
{
    internal sealed class UpdateChecks : INotifyPropertyChanged
    {
        internal const string FrequencyAttribute = "updates_check";
        internal const string LastCheckAttribute = "last_update_check_utc";

        private const string Never = "Never", AtLaunch = "At launch";
        private const string Daily = "Once a day", Weekly = "Once a week";
        private static readonly ReadOnlyCollection<string> Choices =
            Array.AsReadOnly(new[] { Never, AtLaunch, Daily, Weekly });

        private string _frequency = Never;
        private DateTime? _lastCheckUtc;
        private bool _started, _checking, _sessionOnly;
        private WebClient _client;

        public event PropertyChangedEventHandler PropertyChanged;
        public ReadOnlyCollection<string> Options => Choices;

        internal UpdateChecks()
        {
            try
            {
                GuiConfig.Update(root =>
                {
                    ReadSettings(root);
                    if ((string)root.Attribute(FrequencyAttribute) == _frequency) return false;
                    // Existing installations without a preference also start with checks off.
                    root.SetAttributeValue(FrequencyAttribute, _frequency);
                    return true;
                });
            }
            catch (Exception ex) { GuiDiag.LogError("Load update settings", ex); }
        }

        private void ReadSettings(XElement root)
        {
            var value = (string)root.Attribute(FrequencyAttribute);
            _frequency = Choices.Contains(value) ? value : Never;
            _lastCheckUtc = ReadLastCheck(root);
        }

        public string Frequency
        {
            get => _frequency;
            set
            {
                if (value == _frequency || !Choices.Contains(value)) return;
                _frequency = value;
                if (value == Never) _client?.CancelAsync();
                try
                {
                    GuiConfig.Update(root =>
                    {
                        if ((string)root.Attribute(FrequencyAttribute) == value) return false;
                        root.SetAttributeValue(FrequencyAttribute, value);
                        return true;
                    });
                    _sessionOnly = false;
                }
                catch (Exception ex)
                {
                    _sessionOnly = true;
                    GuiDiag.LogError("Save update settings", ex);
                    MessageBox.Show("The update frequency applies to this session only. It could not be saved to config.xml.\n\n" + ex.Message,
                        "Update checks", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Frequency)));
            }
        }

        internal void Start()
        {
            if (_started) return;
            _started = true;
            CheckIfDue(onLaunch: true);
        }

        internal void Stop()
        {
            _started = false;
            _client?.CancelAsync();
        }

        private static DateTime? ReadLastCheck(XElement root)
        {
            if (DateTime.TryParse((string)root.Attribute(LastCheckAttribute), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
                return utc;
            return null;
        }

        internal static bool IsDue(string frequency, bool onLaunch, DateTime? lastUtc, DateTime nowUtc)
        {
            if (frequency == AtLaunch) return onLaunch;
            if (frequency != Daily && frequency != Weekly) return false;
            if (!lastUtc.HasValue || lastUtc.Value > nowUtc) return true;
            return nowUtc - lastUtc.Value >= TimeSpan.FromDays(frequency == Daily ? 1 : 7);
        }

        // The normal one-second status tick only tests in-memory state. No disk or
        // network access until a check is due, even if the window stays in the tray.
        internal void CheckIfDue(bool onLaunch = false)
        {
            if (!_started || _checking || _frequency == Never) return;
            if (IsDue(_frequency, onLaunch, _lastCheckUtc, DateTime.UtcNow))
                _ = CheckForUpdatesAsync(_frequency, onLaunch);
        }

        // Check and record the attempt under the same lock, before contacting GitHub.
        // Two Windows sessions sharing config.xml can otherwise both see an overdue check.
        private async Task<bool> ReserveCheckAsync(string frequency, bool onLaunch)
        {
            _lastCheckUtc = DateTime.UtcNow;
            if (_sessionOnly) return true;

            var due = false;
            try
            {
                var config = await Task.Run(() => GuiConfig.Update(root =>
                {
                    var now = DateTime.UtcNow;
                    if ((string)root.Attribute(FrequencyAttribute) != frequency ||
                        !IsDue(frequency, onLaunch, ReadLastCheck(root), now)) return false;
                    due = true;
                    root.SetAttributeValue(LastCheckAttribute, now.ToString("O", CultureInfo.InvariantCulture));
                    return true;
                }));
                if (!_started || frequency != _frequency) return false;
                ReadSettings(config);
                if (_frequency != frequency)
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Frequency)));
            }
            catch (Exception ex)
            {
                // If only the timestamp write failed, keep the interval in memory.
                // A failed read leaves due false, so we never assume permission to check.
                GuiDiag.LogError("Record update check", ex);
            }
            return due && _started && frequency == _frequency;
        }

        [DataContract]
        private sealed class GitHubRelease
        {
            [DataMember(Name = "tag_name")]
            public string TagName { get; set; }
        }

        private async Task CheckForUpdatesAsync(string frequency, bool onLaunch)
        {
            const string latestReleaseApi = "https://api.github.com/repos/GianSegugio/dwm_lut_is_back/releases/latest";
            const string releasesPage = "https://github.com/GianSegugio/dwm_lut_is_back/releases";

            _checking = true;
            try
            {
                if (!await ReserveCheckAsync(frequency, onLaunch) || !_started || frequency != _frequency) return;

                var currentVersion = Assembly.GetExecutingAssembly().GetName().Version;
                string latestTag;
                using (var client = new WebClient())
                {
                    _client = client;
                    client.Headers[HttpRequestHeader.UserAgent] = "DwmLutGUI/" + currentVersion;
                    client.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                    var data = await client.DownloadDataTaskAsync(new Uri(latestReleaseApi));
                    _client = null;
                    if (!_started || _frequency == Never) return;
                    using (var response = new MemoryStream(data))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(GitHubRelease));
                        latestTag = ((GitHubRelease)serializer.ReadObject(response))?.TagName;
                    }
                }

                if (string.IsNullOrWhiteSpace(latestTag)) return;
                var versionText = latestTag.Trim().TrimStart('v', 'V').Split('_')[0];
                if (!Version.TryParse(versionText, out var releaseVersion) || releaseVersion <= currentVersion)
                    return;

                var result = MessageBox.Show(
                    $"A new version is available: {latestTag}\n\nWould you like to download it now?",
                    "Update Available", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (result == MessageBoxResult.Yes)
                    Process.Start(new ProcessStartInfo(releasesPage) { UseShellExecute = true });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { GuiDiag.LogError(nameof(CheckForUpdatesAsync), ex); }
            finally
            {
                _client = null;
                _checking = false;
            }
        }
    }
}
