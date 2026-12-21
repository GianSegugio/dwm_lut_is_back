using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DwmLutGUI
{
    internal class MainViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        public UpdateChecks Updates { get; } = new UpdateChecks();

        private string _activeText;
        private bool? _lutStatus;
        private bool? _gammaStatus;
        private Key _toggleKey = Key.None;
        private bool _autostartAsked;

        private bool _configChanged;
        private XElement _lastConfig;
        private XElement _activeConfig;

        public MainViewModel()
        {
            LoadGammaTarget();
            UpdateActiveStatus();
            var dispatcherTimer = new System.Windows.Threading.DispatcherTimer();
            dispatcherTimer.Tick += DispatcherTimer_Tick;
            dispatcherTimer.Interval = new TimeSpan(0, 0, 1);
            dispatcherTimer.Start();

            var config = GuiConfig.Read();
            if (config != null)
            {
                if (Enum.TryParse((string)config.Attribute("lut_toggle"), out Key key) &&
                    Enum.IsDefined(typeof(Key), key))
                    _toggleKey = key;
                var asked = ((string)config.Attribute("autostart_asked"))?.Trim();
                _autostartAsked = asked == "1" || string.Equals(asked, "true", StringComparison.OrdinalIgnoreCase);
            }

            _allMonitors = new List<MonitorData>();
            Monitors = new ObservableCollection<MonitorData>();
            UpdateMonitors(config);

            CanApply = !Injector.NoDebug;
            MonitorData.StaticPropertyChanged += MonitorDataOnStaticPropertyChanged;
        }

        private void MonitorDataOnStaticPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Each monitor column binds straight to its own MonitorData, so there is nothing to
            // re-notify here - this exists purely to persist the change.
            if (!_updatingMonitors) SaveConfig();   // never persist a half-rebuilt list (see flag)
        }

        public string ActiveText
        {
            private set
            {
                if (value == _activeText) return;
                _activeText = value;
                OnPropertyChanged();
            }
            get => _activeText;
        }

        private void UpdateConfigChanged()
        {
            _configChanged = _lastConfig != _activeConfig && !XNode.DeepEquals(_lastConfig, _activeConfig);
        }

        // A LUT path is "usable" if it is empty/None (no LUT) or the file actually exists. Files that
        // are gone (deleted, or on a disconnected drive whose letter no longer resolves) are treated as
        // missing so they can be pruned rather than lingering in the list or being applied.
        private static bool LutFileOk(string path) =>
            string.IsNullOrEmpty(path) || path == "None" || File.Exists(path);

        private static System.Collections.Generic.List<string> PruneMissing(System.Collections.Generic.List<string> paths) =>
            paths?.Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)).ToList();

        private void SaveConfig()
        {
            try
            {
                var xElem = GuiConfig.Update(root =>
                {
                    // Display enumeration can be unavailable while a preference is being saved.
                    if (_allMonitors.Count != 0)
                    {
                        root.Descendants("monitor").Remove();
                        root.Add(_allMonitors
                            .Where(x => !string.IsNullOrEmpty(x.DevicePath) || !string.IsNullOrEmpty(x.Name))
                            .Select(x =>
                                new XElement("monitor",
                                    // Coalesce EVERY value: XAttribute(name, null) throws
                                    // "ArgumentNullException: Value cannot be null. Parameter name: value".
                                    new XAttribute("path", x.DevicePath ?? ""),
                                    new XAttribute("name", x.Name ?? "???"),
                                    x.SdrLutPath != null ? new XAttribute("sdr_lut", x.SdrLutPath) : null,
                                    x.HdrLutPath != null ? new XAttribute("hdr_lut", x.HdrLutPath) : null,
                                    x.SdrLuts != null
                                        ? new XElement("sdr_luts",
                                            x.SdrLuts.Where(s => !string.IsNullOrEmpty(s))
                                                     .Select(s => new XElement("sdr_lut", s)))
                                        : null,
                                    x.HdrLuts != null
                                        ? new XElement("hdr_luts",
                                            x.HdrLuts.Where(s => !string.IsNullOrEmpty(s))
                                                     .Select(s => new XElement("hdr_lut", s)))
                                        : null)));
                    }

                    root.SetAttributeValue("lut_toggle", _toggleKey);
                    root.SetAttributeValue("autostart_asked", _autostartAsked);
                    if (root.Attribute(GuiConfig.ThemeAttribute) == null)
                        root.SetAttributeValue(GuiConfig.ThemeAttribute, ((App)System.Windows.Application.Current).Appearance.SelectedMode);
                    return true;
                });

                // GUI preferences and check times do not change the active LUT.
                xElem.Attribute(GuiConfig.ThemeAttribute)?.Remove();
                xElem.Attribute(UpdateChecks.FrequencyAttribute)?.Remove();
                xElem.Attribute(UpdateChecks.LastCheckAttribute)?.Remove();
                _lastConfig = xElem;
                UpdateConfigChanged();
                UpdateActiveStatus();
            }
            catch (Exception ex)
            {
                GuiDiag.LogError("Save config.xml", ex);
            }
        }

        public Key ToggleKey
        {
            set
            {
                if (value == _toggleKey) return;
                _toggleKey = value;
                OnPropertyChanged();
                SaveConfig();
            }
            get => _toggleKey;
        }

        private StartupActions? _startupSelection;
        internal StartupActions? StartupSelection
        {
            get => _startupSelection;
            set
            {
                if (_startupSelection == value) return;
                _startupSelection = value;
                OnPropertyChanged(nameof(AutostartLabel));
                OnPropertyChanged(nameof(AutostartButtonText));
                OnPropertyChanged(nameof(HdrAutostartLabel));
                OnPropertyChanged(nameof(HdrAutostartButtonText));
            }
        }

        private string StartupState(StartupActions action) => !_startupSelection.HasValue
            ? "unavailable" : (_startupSelection.Value.HasFlag(action) ? "enabled" : "disabled");
        private string StartupButton(StartupActions action) => !_startupSelection.HasValue
            ? "Retry" : (_startupSelection.Value.HasFlag(action) ? "Turn off" : "Turn on");
        public string AutostartLabel => "LUT apply on startup (" + StartupState(StartupActions.Lut) + "):";
        public string HdrAutostartLabel => "HDR gamma fix on startup (" + StartupState(StartupActions.HdrRequest) + "):";
        public string AutostartButtonText => StartupButton(StartupActions.Lut);
        public string HdrAutostartButtonText => StartupButton(StartupActions.HdrRequest);

        private string _hdrStartupSummary;

        /// <returns>True when HDR gamma was observed active and the startup request completed without an error.</returns>
        internal bool HandleHdrStartupRequest(Func<bool> desktopStillReady)
        {
            var target = SelectedGammaValue.ToString("0.0", CultureInfo.InvariantCulture);
            bool Report(string outcome, bool confirmed = false)
            {
                _hdrStartupSummary = $"sign-in target {target}, {outcome}";
                UpdateStatusText();
                return confirmed;
            }

            try
            {
                if (!CanApply) return Report("unavailable");
                if (IsBusy || GammaFixCoolingDown) return Report("skipped while busy or settling");
                // Take a fresh observation before deciding whether any change is necessary.
                UpdateActiveStatus(true);
                if (!desktopStillReady()) return false;
                if (!_gammaStatus.HasValue) return Report("gamma status unknown");
                if (!_lutStatus.HasValue) return Report("LUT status unknown");
                if (GammaFixActive) return Report("already active", true);
                if (IsActive) return Report("skipped to preserve the active LUT");
                // Use the observation just checked against the unlocked desktop.
                if (!ApplyGammaFixChange(enable: true)) return Report("failed");

                // The change already refreshed live status. Only a confirmed result permits follow-up work.
                if (!_gammaStatus.HasValue) return Report("unverified");
                return GammaFixActive ? Report("active", true) : Report("still inactive");
            }
            catch (Exception ex)
            {
                GuiDiag.LogError("HDR startup", ex);
                return Report("failed");
            }
        }

        public bool AutostartAsked
        {
            set
            {
                if (value == _autostartAsked) return;
                _autostartAsked = value;
                OnPropertyChanged();
                SaveConfig();
            }
            get => _autostartAsked;
        }

        public bool IsActive => _lutStatus == true;

        /// <summary>
        /// Static capability: this process holds the privilege needed to inject and patch at all.
        /// Deliberately NOT "the Apply button should be clickable right now" - the gamma controls
        /// depend on this too, and folding button state into it would silently gate them as well.
        /// </summary>
        public bool CanApply { get; }

        private bool _autostartOpInProgress;

        /// <summary>
        /// True while a gamma toggle or an autostart change is running. Every one of these operations
        /// is synchronous on the UI thread, so they can never truly overlap - but a gamma toggle
        /// freezes the UI for seconds, and any click landing in that window is delivered afterwards.
        /// Gating on this makes those clicks land on a disabled control and be discarded instead.
        /// </summary>
        public bool IsBusy => _gammaOpInProgress || _autostartOpInProgress;

        /// <summary>
        /// Apply stays available while a LUT is active: it doubles as "re-apply", which is what the
        /// "(changed)" status prompts after a LUT is picked from a dropdown.
        /// </summary>
        public bool CanApplyLut => CanApply && !IsBusy;

        internal bool CanApplyStartupLut => CanApplyLut && _lutStatus == false;

        public bool CanDisableLut => IsActive && !IsBusy;

        public bool CanToggleAutostart => !IsBusy;

        /// <summary>Set around an autostart change so the other controls gate on it.</summary>
        public bool AutostartOpInProgress
        {
            get => _autostartOpInProgress;
            set
            {
                if (_autostartOpInProgress == value) return;
                _autostartOpInProgress = value;
                RaiseBusyDependents();
            }
        }

        private void RaiseBusyDependents()
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanApplyLut));
            OnPropertyChanged(nameof(CanDisableLut));
            OnPropertyChanged(nameof(CanToggleAutostart));
            OnPropertyChanged(nameof(CanEnableGammaFix));
            OnPropertyChanged(nameof(CanDisableGammaFix));
        }

        /// <summary>
        /// Requested state of the SDR-in-HDR correction for the selected target gamma.
        /// GammaFixActive reports the last observed live state.
        /// </summary>
        public bool GammaFixEnabled
        {
            get => Injector.GammaFixEnabled;
            private set
            {
                if (Injector.GammaFixEnabled == value) return;
                Injector.GammaFixEnabled = value;
                OnPropertyChanged(nameof(GammaFixEnabled));
            }
        }

        // Set while we are deliberately restarting DWM, so the resulting display-settings events
        // are ignored instead of triggering a spurious re-inject.
        private bool _suppressDisplayEvents;

        /// <summary>
        /// Whether the patch is actually live in DWM right now. Read back out of DWM's memory
        /// rather than remembered, so it stays correct across GUI restarts.
        /// </summary>
        public bool GammaFixActive => _gammaStatus == true;

        // True while a gamma operation is running, so a second click cannot start another one.
        private bool _gammaOpInProgress;

        /// <summary>
        /// True while we are still inside the minimum interval between DWM restarts. The buttons
        /// are disabled during this window rather than blocking the UI thread, so repeat clicks
        /// cannot queue up into a burst of restarts.
        /// </summary>
        public bool GammaFixCoolingDown => Injector.RestartCooldownRemainingMs > 0;

        /// <summary>Gamma values offered by the dropdown next to the On/Off buttons.</summary>
        public double[] GammaFixValues { get; } = { 2.2, 2.4, 2.6 };

        private const string GammaPreferenceKey = @"HKEY_CURRENT_USER\Software\DwmLutGUI";

        private void LoadGammaTarget()
        {
            try
            {
                var stored = Registry.GetValue(GammaPreferenceKey, "TargetGamma", null) as string;
                if (double.TryParse(stored, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    && GammaFixValues.Contains(value)) Injector.GammaFixValue = value;
            }
            catch (Exception ex) { GuiDiag.LogError("Read target gamma", ex); }
        }

        public double SelectedGammaValue
        {
            get => Injector.GammaFixValue;
            set
            {
                if (!GammaFixValues.Contains(value) || Injector.GammaFixValue == value) return;
                Injector.GammaFixValue = value;
                OnPropertyChanged(nameof(SelectedGammaValue));
                try { Registry.SetValue(GammaPreferenceKey, "TargetGamma",
                    value.ToString("0.0", CultureInfo.InvariantCulture), RegistryValueKind.String); }
                catch (Exception ex) { GuiDiag.LogError("Save target gamma", ex); }
            }
        }

        // Both directions need to know whether a LUT must be restored.
        private bool CanChangeGammaFix => CanApply && _lutStatus.HasValue && !IsBusy && !GammaFixCoolingDown;
        public bool CanEnableGammaFix => CanChangeGammaFix && _gammaStatus == false;
        public bool CanDisableGammaFix => CanChangeGammaFix && GammaFixActive;

        internal bool CanDisableBothNow()
        {
            if (!CanApply || IsBusy || GammaFixCoolingDown) return false;

            // Pending startup actions do not count as active corrections.
            UpdateActiveStatus(true);
            return IsActive && CanDisableGammaFix;
        }

        /// <summary>Row label, with a note while the buttons are held back so the wait is explained.</summary>
        public string GammaFixLabel
        {
            get
            {
                const string baseText = "scRGB piecewise -> scRGB 2.x (HDR gamma fix):";
                var left = Injector.RestartCooldownRemainingMs;
                return left > 0
                    ? baseText + "  (settling " + ((left + 999) / 1000) + "s)"
                    : baseText;
            }
        }

        // Last values actually published to the bindings. These are compared against the CURRENT
        // values on every tick, so the gating is level-triggered and self-correcting.
        //
        // It used to be edge-triggered on a "was cooling down" flag, which could desync: a long
        // operation blocks the UI thread, DispatcherTimer coalesces the missed ticks, and the single
        // tick that follows can land after the cooldown has already expired. The transition was then
        // never observed, no PropertyChanged was raised, and the buttons stayed disabled forever
        // with the label frozen mid-countdown. Comparing real values cannot get stuck that way: even
        // if a tick is missed entirely, the next one still sees the mismatch and republishes.
        private string _lastGammaLabel;
        private bool? _lastCanEnableGamma;
        private bool? _lastCanDisableGamma;

        /// <summary>Called from the status timer so the buttons re-enable when the cooldown ends.</summary>
        private void RefreshGammaGating()
        {
            var label = GammaFixLabel;
            if (label != _lastGammaLabel)
            {
                _lastGammaLabel = label;
                OnPropertyChanged(nameof(GammaFixLabel));
            }

            var canEnable = CanEnableGammaFix;
            if (_lastCanEnableGamma != canEnable)
            {
                _lastCanEnableGamma = canEnable;
                OnPropertyChanged(nameof(CanEnableGammaFix));
                OnPropertyChanged(nameof(GammaFixCoolingDown));
            }

            var canDisable = CanDisableGammaFix;
            if (_lastCanDisableGamma != canDisable)
            {
                _lastCanDisableGamma = canDisable;
                OnPropertyChanged(nameof(CanDisableGammaFix));
            }
        }

        private List<MonitorData> _allMonitors { get; }
        // True only while UpdateMonitors is rebuilding the monitor list. During the rebuild,
        // MonitorData constructors set SdrLutPath/HdrLutPath through their setters, which raise
        // StaticPropertyChanged -> SaveConfig; if that ran now it would persist a half-built
        // _allMonitors and drop whichever monitor has not been added yet. Suppress saves here.
        private bool _updatingMonitors;
        public ObservableCollection<MonitorData> Monitors { get; }

        public void UpdateMonitors() => UpdateMonitors(GuiConfig.Read());

        private void UpdateMonitors(XElement config)
        {
            _updatingMonitors = true;
            try { UpdateMonitorsCore(config?.Descendants("monitor").ToList()); }
            finally { _updatingMonitors = false; }
        }

        private void UpdateMonitorsCore(List<XElement> config)
        {
            // Query the display topology BEFORE clearing anything. QueryDisplayConfig legitimately
            // fails with ERROR_NOT_SUPPORTED while the topology is in flux - which is exactly the
            // state a DWM restart, a monitor hot-plug or a mode change puts it in - so retry
            // briefly, and if it still fails leave the existing monitor list untouched rather than
            // wiping it. (Clearing first and throwing here left the GUI with no monitors at all.)
            IEnumerable<WindowsDisplayAPI.DisplayConfig.PathInfo> paths = null;
            for (var attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    paths = WindowsDisplayAPI.DisplayConfig.PathInfo.GetActivePaths();
                    break;
                }
                catch (Exception ex)
                {
                    if (attempt == 0) GuiDiag.Log("[monitors] GetActivePaths failed (" + ex.GetType().Name +
                                                  ": " + ex.Message + ") - retrying");
                    System.Threading.Thread.Sleep(150);
                }
            }

            if (paths == null)
            {
                // Topology never settled. Keep the previous state and try again on the next event.
                GuiDiag.Log("[monitors] GetActivePaths never succeeded - keeping previous monitor list");
                return;
            }

            _allMonitors.Clear();
            Monitors.Clear();

            // Globally-unique 1-based ordinal. This is the identity used purely for the '#' column;
            // it is independent of DisplaySource.SourceId (which is per-adapter and collides on
            // hybrid multi-GPU laptops, producing "1, 1, 2").
            var displayIndex = 0;

            var colorModes = HdrInfo.GetColorModes(); // device path -> SDR / WCG / HDR
            foreach (var path in paths)
            {
                if (path.IsCloneMember) continue;
                var targetInfo = path.TargetsInfo[0];
                var deviceId = targetInfo.DisplayTarget.TargetId;
                var devicePath = targetInfo.DisplayTarget.DevicePath;
                if (string.IsNullOrEmpty(devicePath))
                {
                    // Some hybrid/virtual adapters expose no device path. Synthesize a stable, unique key
                    // from position + target id so identity/tracking still works and the config writer
                    // never sees a null path.
                    devicePath = "SYNTH\\" + path.Position.X + "_" + path.Position.Y + "_" + deviceId;
                }

                var name = targetInfo.DisplayTarget.FriendlyName;
                if (string.IsNullOrEmpty(name))
                {
                    // Internal laptop panels frequently ship an EDID with no product-name
                    // descriptor, so the display API returns an empty FriendlyName. Label such a
                    // panel by its connection type ("Internal Display") rather than a bare "???".
                    // (This mirrors what Windows Settings shows when a display has no EDID name;
                    // eDP laptop panels report as "Internal" or "...Embedded".)
                    var tech = targetInfo.OutputTechnology.ToString();
                    name = (tech.IndexOf("Internal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tech.IndexOf("Embedded", StringComparison.OrdinalIgnoreCase) >= 0)
                        ? "Internal Display"
                        : "???";
                }

                var connector = targetInfo.OutputTechnology.ToString();
                if (connector == "DisplayPortExternal")
                {
                    connector = "DisplayPort";
                }

                var position = path.Position.X + "," + path.Position.Y;

                string sdrLutPath = null;
                string hdrLutPath = null;

                var settings = config?.FirstOrDefault(x => (uint?)x.Attribute("id") == deviceId) ??
                               config?.FirstOrDefault(x => (string)x.Attribute("path") == devicePath) ??
                               config?.FirstOrDefault(x => (string)x.Attribute("name") == name);

                if (settings != null)
                {
                    sdrLutPath = (string)settings.Attribute("sdr_lut");
                    hdrLutPath = (string)settings.Attribute("hdr_lut");
                }
                var sdrLutPaths = settings?.Element("sdr_luts")?.Elements("sdr_lut").Select(x => (string)x).ToList();
                var hdrLutPaths = settings?.Element("hdr_luts")?.Elements("hdr_lut").Select(x => (string)x).ToList();
                // Prune LUTs whose file no longer exists on disk, and clear a current selection that is missing.
                sdrLutPaths = PruneMissing(sdrLutPaths);
                hdrLutPaths = PruneMissing(hdrLutPaths);
                if (!LutFileOk(sdrLutPath)) sdrLutPath = null;
                if (!LutFileOk(hdrLutPath)) hdrLutPath = null;
                var monitor = new MonitorData(devicePath, path.DisplaySource.SourceId + 1, name, connector, position,
                    sdrLutPath, hdrLutPath)
                {
                    DisplayIndex = ++displayIndex
                };
                if (sdrLutPaths != null) monitor.SdrLuts = new ObservableCollection<string>(sdrLutPaths);
                if (hdrLutPaths != null) monitor.HdrLuts = new ObservableCollection<string>(hdrLutPaths);
                AdvancedColorMode mode;
                if (string.IsNullOrEmpty(devicePath) || !colorModes.TryGetValue(devicePath, out mode))
                    mode = AdvancedColorMode.Sdr;
                monitor.ColorMode = mode;
                // Advanced colour of either kind means FP16 composition, which is what the injector
                // keys the HDR LUT slot off - so WCG counts as "HDR" for LUT purposes.
                monitor.IsHdr = mode != AdvancedColorMode.Sdr;
                _allMonitors.Add(monitor);
                Monitors.Add(monitor);
            }

            if (config != null)
            {
                foreach (var monitor in config)
                {
                    var path = (string)monitor.Attribute("path");
                    if (string.IsNullOrEmpty(path) || Monitors.Any(x => x.DevicePath == path)) continue;

                    var sdrLutPath = (string)monitor.Attribute("sdr_lut");
                    var hdrLutPath = (string)monitor.Attribute("hdr_lut");

                    var sdrLutPaths = monitor.Element("sdr_luts")?.Elements("sdr_lut").Select(x => (string)x).ToList();
                    var hdrLutPaths = monitor.Element("hdr_luts")?.Elements("hdr_lut").Select(x => (string)x).ToList();
                    sdrLutPaths = PruneMissing(sdrLutPaths);
                    hdrLutPaths = PruneMissing(hdrLutPaths);
                    if (!LutFileOk(sdrLutPath)) sdrLutPath = null;
                    if (!LutFileOk(hdrLutPath)) hdrLutPath = null;
                    var newMonitorData = new MonitorData(path, sdrLutPath, hdrLutPath) { DisplayIndex = 0 };
                    if (sdrLutPaths != null) newMonitorData.SdrLuts = new ObservableCollection<string>(sdrLutPaths);
                    if (hdrLutPaths != null) newMonitorData.HdrLuts = new ObservableCollection<string>(hdrLutPaths);
                    _allMonitors.Add(newMonitorData);
                }
            }

        }

        public void ReInject()
        {
            using (SharedFileLock.LutStaging())
            {
                Injector.Uninject();
                if (!Monitors.All(monitor =>
                        string.IsNullOrEmpty(monitor.SdrLutPath) && string.IsNullOrEmpty(monitor.HdrLutPath)))
                {
                    Injector.Inject(Monitors);
                }
            }

            _activeConfig = _lastConfig;
            UpdateConfigChanged();

            UpdateActiveStatus();
        }

        public void Uninject()
        {
            using (SharedFileLock.LutStaging()) Injector.Uninject();
            UpdateActiveStatus(true);
        }

        internal bool TryFinishTrayExit(bool disableLut, bool unfixGamma)
        {
            // The menu and any LUT redraw can both outlive the last status reading.
            UpdateActiveStatus(true);

            // Never let a gamma change restore a LUT whose removal failed or is unverified.
            if (unfixGamma && (!disableLut || _lutStatus == false) && CanDisableGammaFix)
            {
                // This refreshes both states again and reports any operation error itself.
                if (!ApplyGammaFixChange(false)) return false;
            }

            // The public active flags also return false for unknown states.
            if ((!disableLut || _lutStatus == false) && (!unfixGamma || _gammaStatus == false))
                return true;

            System.Windows.MessageBox.Show(
                "Could not confirm that all requested corrections are off. Check the status and try again.\n\n" +
                "LUT: " + ActivityText(_lutStatus) + "\nHDR gamma fix: " + ActivityText(_gammaStatus),
                "DwmLutGUI - Exit cancelled", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return false;
        }

        /// <returns>True when the change finished without a reported error. Live gamma state is reported separately.</returns>
        public bool EnableGammaFix() => RequestGammaFix(true);
        public void DisableGammaFix() => RequestGammaFix(false);

        private bool RequestGammaFix(bool enable)
        {
            if (!CanApply || IsBusy || GammaFixCoolingDown) return false;
            // Button and CLI requests can arrive between status ticks.
            UpdateActiveStatus(true);
            return ApplyGammaFixChange(enable);
        }

        private bool ApplyGammaFixChange(bool enable)
        {
            var allowed = enable ? CanEnableGammaFix : CanDisableGammaFix;
            if (!allowed)
            {
                GuiDiag.Log(_lutStatus.HasValue ? "Gamma change unavailable" : "Gamma change skipped: LUT status unknown");
                return false;
            }

            var keepLutActive = _lutStatus.Value;
            var monitorsBefore = Monitors.Count;
            GuiDiag.Log("=== gamma fix -> " + (enable ? "ON" : "OFF") +
                        " (keepLutActive=" + keepLutActive + ", monitors=" + monitorsBefore + ") ===");
            var sw = System.Diagnostics.Stopwatch.StartNew();

            _gammaOpInProgress = true;
            RaiseBusyDependents();

            _suppressDisplayEvents = true;
            try
            {
                var errors = new List<string>();
                try
                {
                    // A LUT restoration uses the shared staging files across the whole operation.
                    using (keepLutActive ? SharedFileLock.LutStaging() : null)
                    {
                        // Another session may have held the staging lock for several seconds.
                        if (keepLutActive && Injector.GetStatus() != true)
                            throw new InvalidOperationException("The active LUT could not be verified. HDR gamma was left unchanged.");
                        GammaFixEnabled = enable;
                        ApplyGammaFixChangeCore(keepLutActive);
                    }
                }
                catch (Exception ex)
                {
                    GuiDiag.LogError("ApplyGammaFixChange", ex);
                    errors.Add(ex.Message);
                }

                // Re-read display state even after a failure so the GUI reports what survived.
                try { UpdateMonitors(); }
                catch (Exception ex)
                {
                    GuiDiag.LogError("Refresh monitors after HDR change", ex);
                    errors.Add("The monitor list could not be refreshed. " + ex.Message);
                }
                UpdateActiveStatus(true);
                if (Monitors.Count < monitorsBefore)
                    errors.Add("Fewer displays are available after the HDR change. Check Windows display settings.");
                if (keepLutActive && _lutStatus != true)
                {
                    errors.Add(_lutStatus == false
                        ? "The previously active LUT is now inactive. Use LUT Apply to restore your selection."
                        : "The status of the previously active LUT could not be verified. Check its status before making another change.");
                }
                if (errors.Count == 0) return true;

                var message = string.Join("\n\n", errors);
                GuiDiag.Log(message);
                System.Windows.MessageBox.Show(message, "HDR gamma fix",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
                return false;
            }
            finally
            {
                _suppressDisplayEvents = false;
                _gammaOpInProgress = false;
                RaiseBusyDependents();
                _lastGammaLabel = null;
                _lastCanEnableGamma = null;
                _lastCanDisableGamma = null;
                OnPropertyChanged(nameof(CanEnableGammaFix));
                OnPropertyChanged(nameof(CanDisableGammaFix));
                OnPropertyChanged(nameof(GammaFixLabel));
                GuiDiag.Log("=== gamma fix sequence done in " + sw.ElapsedMilliseconds + "ms ===");
            }
        }

        private void ApplyGammaFixChangeCore(bool keepLutActive)
        {
            // Only touch the shared LUT staging files when this session has a LUT to restore.
            if (keepLutActive)
            {
                Injector.Uninject();
                Injector.StageForInject(Monitors);
                GuiDiag.Log("  staged LUTs for re-inject");
            }

            // The patch has to land before DWM builds its pixel shaders, so a state change needs
            // a fresh DWM either way: to switch the fix on, and equally to switch it off (the
            // already-created patched shaders can only be discarded by rebuilding them).
            Injector.RestartDwmAndWait();

            if (Injector.GammaFixEnabled)
            {
                // Patched from here, with DWM suspended - no race against shader creation.
                var sites = Injector.ApplyEotfPatch(Injector.GammaFixValue);
                if (sites == 0)
                {
                    GuiDiag.Log("  WARNING: patch reported 0 sites - the fix is probably NOT active");
                }
            }

            if (keepLutActive)
            {
                Injector.InjectStaged();
                GuiDiag.Log("  re-injected LUT DLL");
                _activeConfig = _lastConfig;
                UpdateConfigChanged();
            }
        }

        private void UpdateActiveStatus(bool forceGammaCheck = false)
        {
            // Ground truth from DWM's memory, same idea as GetStatus() for the LUT DLL. The check
            // reads DWM's mapped dwmcore image, so the 1s status timer takes a cached answer and
            // only real state changes force a fresh read.
            bool? gamma = null, lut = null;
            try { gamma = Injector.GetGammaFixStatus(forceGammaCheck); }
            catch (Exception ex) { GuiDiag.LogError("Read gamma status", ex); }
            try { lut = Injector.GetStatus(); }
            catch (Exception ex) { GuiDiag.LogError("Read LUT status", ex); }

            var gammaChanged = _gammaStatus != gamma;
            var lutChanged = _lutStatus != lut;
            _gammaStatus = gamma;
            _lutStatus = lut;
            if (gamma.HasValue) GammaFixEnabled = gamma.Value;
            if (gammaChanged) OnPropertyChanged(nameof(GammaFixActive));
            if (gammaChanged || lutChanged)
            {
                OnPropertyChanged(nameof(CanEnableGammaFix));
                OnPropertyChanged(nameof(CanDisableGammaFix));
            }
            if (lutChanged)
            {
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(CanDisableLut));
            }
            UpdateStatusText();
        }

        private void UpdateStatusText()
        {
            var lutState = ActivityText(_lutStatus);
            if (IsActive && _configChanged) lutState += " (changed)";

            ActiveText = $"LUT {lutState}   |   HDR gamma fix {ActivityText(_gammaStatus)}"
                + (_hdrStartupSummary == null ? "" : $" ({_hdrStartupSummary})");
        }

        private static string ActivityText(bool? active)
        {
            if (!active.HasValue) return "unknown";
            return active.Value ? "active" : "inactive";
        }

        public void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            // Killing DWM makes Windows fire display-settings changes. Those are our own doing, and
            // acting on them mid-operation would re-enter injection while the topology is still
            // settling, so they are ignored until the operation completes.
            if (_suppressDisplayEvents) return;

            // Captured before the refresh: connecting a display must not turn the LUT on by itself.
            // ReInject() injects whenever any monitor has a LUT assigned, so without this a plugged-in
            // monitor would silently apply LUTs the user had deliberately disabled.
            var wasActive = IsActive;

            var oldState = string.Join(";", Monitors.Select(m => m.Position + "|" + m.SdrLutPath + "|" + m.HdrLutPath));

            UpdateMonitors();

            var newState = string.Join(";", Monitors.Select(m => m.Position + "|" + m.SdrLutPath + "|" + m.HdrLutPath));

            if (oldState == newState)
            {
                return;
            }

            // Re-apply only if the LUT was already applied: the display layout changed, so the staged
            // .cube files are named for the old positions and need restaging. If it was off, leave it
            // off - the new monitor list is already refreshed above.
            if (wasActive && !_configChanged)
            {
                ReInject();
            }
        }

        private void DispatcherTimer_Tick(object sender, EventArgs e)
        {
            // The status probe touches other processes and can throw transiently. It must never
            // prevent the gating refresh, because that is what re-enables the gamma buttons after
            // the cooldown - a swallowed failure there would leave them disabled indefinitely.
            try
            {
                UpdateActiveStatus();
            }
            catch (Exception ex)
            {
                GuiDiag.LogError("DispatcherTimer_Tick/UpdateActiveStatus", ex);
            }

            try
            {
                RefreshGammaGating();
            }
            catch (Exception ex)
            {
                GuiDiag.LogError("DispatcherTimer_Tick/RefreshGammaGating", ex);
            }

            // Reuse the status timer, including after sleep or while the GUI is in the tray.
            Updates.CheckIfDue();
        }

        private void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
