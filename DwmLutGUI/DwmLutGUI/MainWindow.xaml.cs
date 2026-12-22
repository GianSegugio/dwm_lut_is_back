using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using Microsoft.Win32;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using ContextMenu = System.Windows.Forms.ContextMenu;
using MenuItem = System.Windows.Forms.MenuItem;
using MessageBox = System.Windows.Forms.MessageBox;

namespace DwmLutGUI
{
    public partial class MainWindow
    {
        private readonly MainViewModel _viewModel;
        private bool _applyOnCooldown;
        private bool _isExiting;
        private readonly Queue<string[]> _forwardedCommands = new Queue<string[]>();
        private bool _forwardingReady;
        private bool _dispatchingForwarded;
        private bool _hdrStartupHandled;
        private bool _lutStartupPromptShown;
        private StartupActions _pendingStartup;
        private bool _applyAfterStartupFix;
        private DesktopReadyDelay _desktopReadyDelay;
        // Active composition-blocker overlays, keyed by monitor origin "X,Y". One per monitor that is
        // BOTH LUT-active AND currently covered by a fullscreen app.
        private sealed class Blocker
        {
            public OverlayWindow Window;
            public IntPtr Target;
            public int Attempts;
            public long RetryAt;
            public bool InitialBoundsPending;
        }

        private readonly Dictionary<string, Blocker> _blockers = new Dictionary<string, Blocker>();
        private readonly Stopwatch _blockerClock = Stopwatch.StartNew();
        private System.Windows.Threading.DispatcherTimer _blockerTimer;

        // --- Composition-blocker monitor enumeration in TRUE physical pixels ---
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        // Per-Monitor-v2 DPI context: makes EnumDisplayMonitors rects and SetWindowPos coordinates true
        // physical pixels regardless of the process's (system-DPI-aware) manifest. Windows 10 1607+.
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        // --- Per-monitor fullscreen detection (which monitor is covered by a fullscreen app) ---
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr parent);
        [DllImport("user32.dll", EntryPoint = "GetWindow", ExactSpelling = true)]
        private static extern IntPtr GetWindowInOrder(IntPtr hwnd, uint command);
        private const uint GW_HWNDNEXT = 2;
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute", ExactSpelling = true)]
        private static extern int DwmGetFrameBounds(IntPtr hwnd, int attribute, out RECT bounds, int size);
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;
        private static readonly int RectBytes = Marshal.SizeOf<RECT>();

        // Enumerate TRUE physical monitor rects (per-monitor-v2 context) on a throwaway thread, so the UI
        // thread's DPI awareness is never touched (changing it disturbs WPF's redraw on scaled monitors).
        // Screen.Bounds cannot be used: in a system-DPI-aware process it is expressed in the PRIMARY
        // monitor's DPI units, so it is wrong on every differently-scaled monitor.
        private static List<RECT> GetPhysicalMonitorRects()
        {
            var rects = new List<RECT>();
            try
            {
                var th = new Thread(() =>
                {
                    try { SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
                    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                        (IntPtr h, IntPtr hdc, ref RECT r, IntPtr d) => { rects.Add(r); return true; }, IntPtr.Zero);
                }) { IsBackground = true };
                th.Start();
                th.Join(500);
            }
            catch { }
            return rects;
        }

        private readonly MenuItem _statusItem;
        private readonly MenuItem _applyItem;
        private readonly MenuItem _disableItem;
        private readonly MenuItem _fixGammaItem;
        private readonly MenuItem _unfixGammaItem;
        private readonly MenuItem _disableAndExitItem;
        private readonly MenuItem _unfixGammaAndExitItem;
        private readonly MenuItem _disableUnfixAndExitItem;

        public MainWindow()
        {
            try
            {
                var args = Environment.GetCommandLineArgs().ToList();
                args.RemoveAt(0);

                var app = (App)System.Windows.Application.Current;
                // A one-shot launch yields ownership on exit. A long-lived GUI can receive while loading.
                if (!args.Contains("-exit"))
                    app.Instance.StartListener(
                        forwarded => Dispatcher.BeginInvoke(new Action(() => OnForwardedArguments(forwarded))));

                app.Appearance.Initialize(app);
                InitializeComponent();
                app.Appearance.ApplyTitleBar(new WindowInteropHelper(this).EnsureHandle());
                _viewModel = (MainViewModel)DataContext;
                _applyOnCooldown = false;

                if (ProcessArguments(args, true)) return;

                var notifyIcon = new NotifyIcon();
                var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DwmLutGUI.smile.ico");
                notifyIcon.Icon = new Icon(stream);
                notifyIcon.Visible = true;
                notifyIcon.DoubleClick += delegate { RestoreFromTray(); };

                var contextMenu = new ContextMenu();

                _statusItem = new MenuItem();
                contextMenu.MenuItems.Add(_statusItem);
                _statusItem.Enabled = false;

                contextMenu.MenuItems.Add("-");

                _applyItem = new MenuItem();
                contextMenu.MenuItems.Add(_applyItem);
                _applyItem.Text = "Apply LUT";
                _applyItem.Click += delegate { Apply_Click(null, null); };

                _disableItem = new MenuItem();
                contextMenu.MenuItems.Add(_disableItem);
                _disableItem.Text = "Disable LUT";
                _disableItem.Click += delegate { Disable_Click(null, null); };

                _fixGammaItem = new MenuItem();
                contextMenu.MenuItems.Add(_fixGammaItem);
                _fixGammaItem.Text = "Fix HDR gamma";
                _fixGammaItem.Click += delegate { GammaFixOn_Click(null, null); };

                _unfixGammaItem = new MenuItem();
                contextMenu.MenuItems.Add(_unfixGammaItem);
                _unfixGammaItem.Text = "Unfix HDR gamma";
                _unfixGammaItem.Click += delegate { Unfix_Click(null, null); };

                contextMenu.MenuItems.Add("-");

                _disableAndExitItem = new MenuItem();
                contextMenu.MenuItems.Add(_disableAndExitItem);
                _disableAndExitItem.Text = "Disable LUT and exit";
                _disableAndExitItem.Click += delegate { ExitFromTray(disableLut: true, unfixGamma: false); };

                _unfixGammaAndExitItem = new MenuItem();
                contextMenu.MenuItems.Add(_unfixGammaAndExitItem);
                _unfixGammaAndExitItem.Text = "Unfix HDR gamma and exit";
                _unfixGammaAndExitItem.Click += delegate { ExitFromTray(disableLut: false, unfixGamma: true); };

                _disableUnfixAndExitItem = new MenuItem();
                contextMenu.MenuItems.Add(_disableUnfixAndExitItem);
                _disableUnfixAndExitItem.Text = "Disable LUT, unfix HDR gamma and exit";
                _disableUnfixAndExitItem.Click += delegate { ExitFromTray(disableLut: true, unfixGamma: true); };

                var exitItem = new MenuItem();
                contextMenu.MenuItems.Add(exitItem);
                exitItem.Text = "Exit";
                exitItem.Click += delegate { 
                    _isExiting = true;
                    Close(); 
                };

                contextMenu.Popup += delegate { UpdateContextMenu(); };

                notifyIcon.ContextMenu = contextMenu;

                notifyIcon.Text = Assembly.GetEntryAssembly().GetName().Name;

                Closed += delegate
                {
                    CloseCompositionBlockers();
                    notifyIcon.Dispose();
                };

                SystemEvents.DisplaySettingsChanged += _viewModel.OnDisplaySettingsChanged;
                // Rebuild composition blockers for the new monitor layout (attach/detach, resolution or
                // DPI change) once the ViewModel has refreshed its monitor list. Deferred via the
                // dispatcher so Monitors is already up to date when we re-scope.
                SystemEvents.DisplaySettingsChanged += (s, e) =>
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_viewModel.IsActive) StartCompositionBlockers();
                        else CloseCompositionBlockers();
                    }));
                App.KListener.KeyDown += MonitorLutToggle;
                var keys = Enum.GetValues(typeof(Key)).Cast<Key>().ToList();
                ToggleKeyCombo.ItemsSource = keys;
                // The SelectedItem binding evaluated during InitializeComponent, before ItemsSource existed,
                // so the current key wouldn't display. Re-assert it now that the items are present (shows
                // the actual key, or "None" when no hotkey is set, instead of a blank box).
                ToggleKeyCombo.SelectedItem = _viewModel.ToggleKey;

                Closing += MainWindow_Closing;

                // A background launch offers the question when the user opens the tray window.
                if (!_viewModel.AutostartAsked && !args.Contains("-minimize") && !args.Contains(StartupTask.HdrArgument))
                    ContentRendered += FirstRunContentRendered;
                else
                {
                    if (!_viewModel.StartupSelection.HasValue) RefreshStartupSelection();
                    _viewModel.Updates.Start();
                }

                // Deliver early requests after the window has finished its initial startup actions.
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // A plain tray exit leaves the LUT loaded. Resume monitoring when reopening.
                    if (!_isExiting && _viewModel.IsActive && _blockerTimer == null) StartCompositionBlockers();
                    _forwardingReady = true;
                    DrainForwardedArguments();
                }));
            }
            catch (Exception ex)
            {
                MessageBox.Show("MainWindow init crash:\n\n" + ex.ToString(), "DwmLutGUI Error");
                _isExiting = true;   // an init failure should exit, not hide to tray (Closing may be wired up by now)
                Close();
            }
        }

        // Set while restoring from the tray, so the minimize-to-tray handler cannot fold the window
        // away again mid-restore.
        private bool _restoringFromTray;

        /// <summary>
        /// Brings the window back from the tray, always on screen and in front.
        ///
        /// A tray double-click should restore unconditionally, whatever state the window was folded
        /// away in - whether that was the user minimising it, or -minimize at autostart (which leaves
        /// WindowState = Minimized for the whole session).
        ///
        /// The restore has to happen AFTER Show(): assigning WindowState to a hidden window does not
        /// reliably stick, because the underlying HWND is still carrying its minimized placement.
        /// Showing first and restoring second is reliable, but it briefly puts the window on screen in
        /// a minimized state - which is precisely what OnStateChanged folds away - hence the guard.
        /// </summary>
        private void RestoreFromTray()
        {
            _restoringFromTray = true;
            try
            {
                Show();

                // Maximized is left alone: it is already a perfectly visible state.
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }

                // Show() does not guarantee the foreground, so without this the window can come back
                // behind whatever currently has focus - visible only as a taskbar button.
                Activate();
            }
            finally
            {
                _restoringFromTray = false;
            }
            OfferLutStartup();
        }

        protected override void OnStateChanged(EventArgs e)
        {
            // Fold away only a window that is genuinely on screen and not one we are restoring.
            if (WindowState == WindowState.Minimized && IsVisible && !_restoringFromTray)
            {
                Hide();
            }

            base.OnStateChanged(e);
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_isExiting)
            {
                e.Cancel = true;
                Hide();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _viewModel?.Updates.Stop();
            KeepPendingStartup(StartupActions.None);
            base.OnClosed(e);
        }

        /// <summary>
        /// Applies the documented command-line flags. Shared by startup and by a second launch whose
        /// arguments were forwarded here, so both honour exactly the same set and precedence.
        /// Returns true when the app should stop (-exit was given).
        /// </summary>
        /// <param name="atStartup">
        /// True while still in the constructor, where the window has never been shown and the
        /// Closing handler is not hooked up yet.
        /// </param>
        private bool ProcessArguments(IList<string> args, bool atStartup)
        {
            // Matching is deliberately exact and case-sensitive: "-apply" works, "-Apply" does not.
            // An explicit Off request takes precedence over either source of HDR activation.
            var unfixRequested = args.Contains("-unfix");
            if (unfixRequested) Unfix_Click(null, null);
            if (!unfixRequested && args.Contains(StartupTask.HdrArgument))
            {
                if (!args.Contains("-exit")) BeginHdrStartup(args.Contains("-apply"));
            }
            else
            {
                var fixRequested = !unfixRequested && args.Contains("-fix");
                // A second -fix during sign-in must respect the same desktop countdown.
                var waitingForFix = fixRequested && _pendingStartup.HasFlag(StartupActions.HdrRequest);
                if (fixRequested && !waitingForFix) Fix_Click(null, null);

                if (args.Contains("-apply"))
                {
                    if (waitingForFix) _applyAfterStartupFix = true;
                    else Apply_Click(null, null);
                }
                else if (args.Contains("-disable"))
                {
                    Disable_Click(null, null);
                }
            }

            // -exit is independent of -minimize and evaluated first: if we are quitting, the window
            // state is irrelevant. It used to sit in an "else if" after -minimize, so
            // "-apply -minimize -exit" silently ignored -exit and stayed in the tray.
            if (args.Contains("-exit"))
            {
                // At startup the Closing handler is not attached yet, so Close() already works.
                // Once running it would be cancelled and turned into a Hide(), hence the flag.
                if (!atStartup) _isExiting = true;
                Close();
                return true;
            }

            if (args.Contains("-minimize"))
            {
                WindowState = WindowState.Minimized;

                // At startup there is no HWND yet and the StartupUri Show() is still to come, so the
                // window has to be hidden explicitly. Later on, OnStateChanged folds it to the tray.
                if (atStartup) Hide();
            }

            return false;
        }

        /// <summary>
        /// Arguments forwarded from a second launch. Note that a plain "-apply" deliberately does not
        /// bring the window up: a script re-applying LUTs should not steal focus.
        /// </summary>
        private void OnForwardedArguments(string[] forwarded)
        {
            _forwardedCommands.Enqueue(forwarded);
            DrainForwardedArguments();
        }

        private void DrainForwardedArguments()
        {
            if (!_forwardingReady || _dispatchingForwarded) return;
            _dispatchingForwarded = true;
            try
            {
                // A modal dialog can pump the dispatcher while a previous command is still running.
                while (!_isExiting && _forwardedCommands.Count > 0)
                {
                    var next = _forwardedCommands.Dequeue();
                    GuiDiag.Log("forwarded arguments received: " + string.Join(" ", next));
                    ProcessArguments(next, false);
                }
            }
            finally
            {
                _dispatchingForwarded = false;
            }
        }

        private void BeginHdrStartup(bool applyRequested)
        {
            if (_hdrStartupHandled || !RefreshStartupSelection()) return;
            var selection = _viewModel.StartupSelection.Value;
            if (!selection.HasFlag(StartupActions.HdrRequest)) return;

            _hdrStartupHandled = true;
            _pendingStartup = StartupActions.HdrRequest;
            if (applyRequested && selection.HasFlag(StartupActions.Lut)) _pendingStartup |= StartupActions.Lut;
            _desktopReadyDelay = new DesktopReadyDelay(this, () => _viewModel.IsBusy || _applyOnCooldown);
            _desktopReadyDelay.Elapsed += DesktopReadyDelay_Elapsed;
            _desktopReadyDelay.Start();
        }

        private void DesktopReadyDelay_Elapsed(object sender, System.ComponentModel.CancelEventArgs e)
        {
            var delay = (DesktopReadyDelay)sender;
            bool CheckBeforeStarting()
            {
                if (delay.CanStartNow()) return true;
                // Nothing has started. Keep the pending selection and wait for a fresh interval.
                e.Cancel = true;
                return false;
            }
            try
            {
                if (!RefreshStartupSelection() || _pendingStartup == StartupActions.None) return;
                if (!CheckBeforeStarting()) return;
                if (_pendingStartup.HasFlag(StartupActions.HdrRequest) &&
                    !_viewModel.HandleHdrStartupRequest(CheckBeforeStarting)) return;
                // A desktop that is locked after the HDR step also vetoes the remaining LUT work.
                // An explicit -fix -apply during the countdown can also reapply an active LUT.
                var applyLut = _applyAfterStartupFix ? _viewModel.CanApplyLut :
                    _pendingStartup.HasFlag(StartupActions.Lut) && _viewModel.CanApplyStartupLut;
                if (applyLut && delay.IsUnlockedInputDesktop()) Apply_Click(null, null);
            }
            finally
            {
                if (!e.Cancel || _pendingStartup == StartupActions.None)
                {
                    e.Cancel = false;
                    _pendingStartup = StartupActions.None;
                    _applyAfterStartupFix = false;
                    _desktopReadyDelay = null;
                }
            }
        }

        private void ShowStartupSelection(StartupActions selection)
        {
            _viewModel.StartupSelection = selection;
            KeepPendingStartup(selection);
        }

        // Only remove work from this sign-in. Refreshing the saved preferences must
        // never put back an action the user cancelled during the countdown.
        private void KeepPendingStartup(StartupActions allowed)
        {
            _pendingStartup &= allowed;
            if (!_pendingStartup.HasFlag(StartupActions.HdrRequest)) _applyAfterStartupFix = false;
            if (_pendingStartup == StartupActions.None && _desktopReadyDelay != null)
            {
                _desktopReadyDelay.Dispose();
                _desktopReadyDelay = null;
            }
        }

        private bool RefreshStartupSelection()
        {
            try
            {
                ShowStartupSelection(new StartupTask().Read());
                return true;
            }
            catch (Exception ex)
            {
                _viewModel.StartupSelection = null;
                GuiDiag.LogError("Read Windows startup task", ex);
                return false;
            }
        }

        private void FirstRunContentRendered(object sender, EventArgs e)
        {
            ContentRendered -= FirstRunContentRendered;
            OfferLutStartup();
            if (!_isExiting) _viewModel.Updates.Start();
        }

        private void OfferLutStartup()
        {
            if (_lutStartupPromptShown || _viewModel.AutostartAsked || !IsVisible || WindowState == WindowState.Minimized)
                return;
            _lutStartupPromptShown = true;
            var answer = System.Windows.MessageBox.Show(this,
                "Would you like DwmLut to apply your assigned LUTs automatically when you sign in to Windows?\n\n" +
                "You can select LUTs later.",
                "LUT apply on startup", MessageBoxButton.YesNo, MessageBoxImage.Question);
            ChangeAutostart(StartupActions.Lut, answer == MessageBoxResult.Yes);
        }

        private void AutostartToggle_Click(object sender, RoutedEventArgs e) => ChangeAutostart(StartupActions.Lut);
        private void HdrAutostartToggle_Click(object sender, RoutedEventArgs e) => ChangeAutostart(StartupActions.HdrRequest);

        private void ChangeAutostart(StartupActions action, bool? requestedState = null)
        {
            if (_viewModel.IsBusy) return;
            _viewModel.AutostartOpInProgress = true;
            Cursor = System.Windows.Input.Cursors.Wait;
            try
            {
                var displayed = _viewModel.StartupSelection;
                var task = new StartupTask();
                var current = task.Read();
                ShowStartupSelection(current);
                var enabled = current.HasFlag(action);
                // A Retry click or an external change refreshes the buttons before accepting an edit.
                if (!requestedState.HasValue && (!displayed.HasValue || displayed.Value.HasFlag(action) != enabled)) return;
                // The first-run dialog asks for a specific LUT setting. It may already match.
                if (requestedState.HasValue && requestedState.Value == enabled)
                {
                    if (!enabled) StartupTask.RemoveLegacyRunEntry();
                    _viewModel.AutostartAsked = true;
                    return;
                }
                if (action == StartupActions.HdrRequest && !enabled)
                {
                    Cursor = null;
                    var answer = System.Windows.MessageBox.Show(this,
                        "Changing HDR gamma restarts Desktop Window Manager (dwm.exe). Your screen can briefly " +
                        "go blank and the display may become unstable.\n\n" +
                        $"To give Windows time to settle, the app waits {DesktopReadyDelay.Seconds} seconds with your local desktop unlocked and ready for input. " +
                        "Locking the computer or switching users restarts the countdown. " +
                        "If a LUT is already active, the app skips the HDR restart to preserve it. " +
                        "If both startup options are on, a new LUT is applied only after " +
                        "HDR gamma is confirmed active.\n\nDo you wish to proceed?",
                        "Enable HDR gamma fix on startup?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes) return;
                    Cursor = System.Windows.Input.Cursors.Wait;
                    // The confirmation may have been open while the task was edited elsewhere.
                    task = new StartupTask();
                    current = task.Read();
                    ShowStartupSelection(current);
                    if (current.HasFlag(action)) return;
                }

                task.Save(current ^ action, GetExecutablePath());
                ShowStartupSelection(task.Read());
                if (action == StartupActions.Lut) _viewModel.AutostartAsked = true;
            }
            catch (Exception ex)
            {
                RefreshStartupSelection();
                MessageBox.Show("Could not change the Windows startup settings.\n\n" + ex.Message,
                    "Windows startup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                Cursor = null;
                _viewModel.AutostartOpInProgress = false;
            }
        }

        /// <summary>
        /// Resolves this executable's own path. MainModule is authoritative; the assembly location is
        /// only a fallback (and needs the .dll -> .exe swap on .NET Core-style hosts, done with
        /// ChangeExtension so a directory containing ".dll" can't be mangled).
        /// </summary>
        private static string GetExecutablePath()
        {
            try
            {
                using (var self = Process.GetCurrentProcess())
                {
                    var path = self.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path)) return path;
                }
            }
            catch { }

            var loc = Assembly.GetExecutingAssembly().Location;
            if (loc.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                loc = Path.ChangeExtension(loc, ".exe");
            return loc;
        }

        private void UpdateContextMenu()
        {
            // Refresh first so the status line and menu items use the same reading.
            var canDisableBoth = _viewModel.CanDisableBothNow();
            _statusItem.Text = "Status: " + _viewModel.ActiveText;

            var pendingLut = _pendingStartup.HasFlag(StartupActions.Lut) || _applyAfterStartupFix;
            var pendingGamma = _pendingStartup.HasFlag(StartupActions.HdrRequest);
            var canDisable = _viewModel.CanApplyLut && (_viewModel.IsActive || pendingLut);
            var gammaReady = _viewModel.CanEnableGammaFix || _viewModel.CanDisableGammaFix;
            var canUnfix = _viewModel.CanDisableGammaFix || (gammaReady && pendingGamma);

            _applyItem.Enabled = _viewModel.CanApplyLut && !_applyOnCooldown;
            _disableItem.Enabled = canDisable;
            _fixGammaItem.Enabled = _viewModel.CanEnableGammaFix;
            _unfixGammaItem.Enabled = canUnfix;
            _disableAndExitItem.Enabled = canDisable;
            _unfixGammaAndExitItem.Enabled = canUnfix;
            _disableUnfixAndExitItem.Enabled = canDisableBoth;
        }

        private void ExitFromTray(bool disableLut, bool unfixGamma)
        {
            // The state can change while the menu is open.
            if (_viewModel.IsBusy || (disableLut && !_viewModel.CanApply) ||
                (unfixGamma && !(_viewModel.CanEnableGammaFix || _viewModel.CanDisableGammaFix)) ||
                (disableLut && unfixGamma && !_viewModel.CanDisableBothNow()))
            {
                MessageBox.Show("The requested action is currently unavailable. Check the display status and try again.",
                    "DwmLutGUI - Exit cancelled", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Cancel the requested startup actions before any error dialog can run the timer.
            if (unfixGamma) KeepPendingStartup(StartupActions.Lut);
            if (disableLut && !DisableLut(cancelStartup: true)) return;

            Cursor = System.Windows.Input.Cursors.Wait;
            try
            {
                if (!_viewModel.TryFinishTrayExit(disableLut, unfixGamma)) return;
            }
            finally
            {
                Cursor = null;
            }
            _isExiting = true; // Closing must exit rather than hide the window.
            Close();
        }

        private static string BrowseLuts(string folder)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "LUT Files|*.cube;*.txt",
                InitialDirectory = folder
            };

            var result = dlg.ShowDialog();

            return result == true ? dlg.FileName : null;
        }

        private void GammaFixOn_Click(object sender, RoutedEventArgs e)
        {
            Cursor = System.Windows.Input.Cursors.Wait;
            try
            {
                _viewModel.EnableGammaFix();
            }
            finally
            {
                Cursor = null;
            }
        }

        private void GammaFixOff_Click(object sender, RoutedEventArgs e)
        {
            Cursor = System.Windows.Input.Cursors.Wait;
            try
            {
                _viewModel.DisableGammaFix();
            }
            finally
            {
                Cursor = null;
            }
        }

        private void AboutButton_Click(object sender, RoutedEventArgs o)
        {
            var window = new AboutWindow
            {
                Owner = this
            };
            window.ShowDialog();
        }

        // Browse now acts on the monitor whose column the button lives in (DataContext), the same way
        // Next/Remove already did, so there is no "selected monitor" to keep track of.
        private void SdrLutBrowse_Click(object sender, RoutedEventArgs e)
        {
            var monitor = (sender as FrameworkElement)?.DataContext as MonitorData;
            if (monitor == null) return;

            var folder = Path.GetDirectoryName(monitor.SdrLutPath);
            var lutPath = BrowseLuts(folder);
            if (string.IsNullOrEmpty(lutPath)) return;

            if (!monitor.SdrLuts.Contains(lutPath)) monitor.SdrLuts.Add(lutPath);
            monitor.SdrLutPath = lutPath;
            WarnIfLutModeMismatch(monitor, false);
            ReapplyIfActive();
        }

        private void HdrLutBrowse_Click(object sender, RoutedEventArgs e)
        {
            var monitor = (sender as FrameworkElement)?.DataContext as MonitorData;
            if (monitor == null) return;

            var folder = Path.GetDirectoryName(monitor.HdrLutPath);
            var lutPath = BrowseLuts(folder);
            if (string.IsNullOrEmpty(lutPath)) return;

            if (!monitor.HdrLuts.Contains(lutPath)) monitor.HdrLuts.Add(lutPath);
            monitor.HdrLutPath = lutPath;
            WarnIfLutModeMismatch(monitor, true);
            ReapplyIfActive();
        }

        // Warn if the just-assigned LUT can't apply in the display's current mode. The DLL only applies a
        // LUT whose type matches the composition (HDR LUT for an HDR display, SDR LUT for an SDR display);
        // a mismatched LUT is silently ignored, so surface that here instead of leaving the user puzzled.
        private void WarnIfLutModeMismatch(MonitorData m, bool isHdrLut)
        {
            if (m == null) return;
            if (isHdrLut && !m.IsHdr)
                MessageBox.Show(
                    "This display is currently in SDR mode.\n\nAn HDR LUT is only applied while the display is in HDR mode, so it will have no effect right now. Assign an SDR LUT for SDR mode, or enable HDR for this display in Windows display settings.",
                    "LUT / display-mode mismatch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (!isHdrLut && m.IsHdr)
            {
                // WCG is not HDR, but Windows composites it into the same FP16 surface, and the
                // injector picks the LUT slot from that surface format - so the HDR slot is what
                // actually applies. The plain HDR wording is wrong here: it would tell the user to
                // disable an HDR mode this display does not have.
                if (m.ColorMode == AdvancedColorMode.Wcg)
                    MessageBox.Show(
                        "This display is in WCG (advanced color) mode.\n\nWCG is not HDR, but Windows composites it into the same FP16 (scRGB) surface that HDR uses, and the LUT is chosen from that surface format - so the HDR LUT slot is the one that applies here and this SDR LUT will have no effect.\n\nAssign an HDR LUT for this display, or turn off \"Automatically manage color for apps\" in Windows display settings to put it back into plain SDR.",
                        "LUT / display-mode mismatch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else
                    MessageBox.Show(
                        "This display is currently in HDR mode.\n\nAn SDR LUT is only applied while the display is in SDR mode, so it will have no effect right now. Assign an HDR LUT for HDR mode, or disable HDR for this display in Windows display settings.",
                        "LUT / display-mode mismatch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void Disable_Click(object sender, RoutedEventArgs e)
        {
            DisableLut(cancelStartup: true);
        }

        private bool DisableLut(bool cancelStartup = false)
        {
            if (cancelStartup)
            {
                // A temporary unload while switching LUTs must keep these requests.
                _applyAfterStartupFix = false;
                KeepPendingStartup(StartupActions.HdrRequest);
            }
            if (_viewModel != null && _viewModel.IsBusy) return false;

            try
            {
                _viewModel.Uninject();
                CloseCompositionBlockers();
                RedrawScreens();
                return true;
            }
            catch (Exception x)
            {
                MessageBox.Show(x.Message);
                return false;
            }
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (_applyOnCooldown) return;
            if (_viewModel != null && _viewModel.IsBusy) return;
            _applyOnCooldown = true;

            try
            {
                _viewModel.ReInject();
                if (_viewModel.IsActive)
                {
                    StartCompositionBlockers();
                }
                else
                {
                    CloseCompositionBlockers();
                }
                RedrawScreens();
            }
            catch (Exception x)
            {
                MessageBox.Show(x.Message);
            }

            Task.Run(() =>
            {
                Thread.Sleep(100);
                _applyOnCooldown = false;
            });
        }

        private void Fix_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.EnableGammaFix();
        }

        private void Unfix_Click(object sender, RoutedEventArgs e)
        {
            // A separately enabled LUT startup action still uses the desktop timer.
            KeepPendingStartup(StartupActions.Lut);
            GammaFixOff_Click(sender, e);
        }

        private static void RedrawScreens()
        {
            // Force DWM to fully re-composite each output so the LUT lands everywhere immediately, instead
            // of leaving static regions with pre-LUT pixels until the user dirties them (the "wipe-in").
            // Position per monitor in TRUE physical pixels -- Screen.Bounds is anchored to the primary's
            // DPI and is wrong on mixed-DPI layouts, which made the old single union window miss monitors.
            var rects = GetPhysicalMonitorRects();

            var overlays = new List<OverlayWindow>();
            foreach (var r in rects)
            {
                var overlay = new OverlayWindow();
                overlay.Show();
                overlay.PositionPhysical(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                overlays.Add(overlay);
            }

            if (overlays.Count == 0)   // enumeration failed -> old union fallback so we still redraw something
            {
                var rect = Screen.AllScreens.Select(x => x.Bounds).Aggregate(Rectangle.Union);
                var overlay = new OverlayWindow { Left = rect.Left, Top = rect.Top, Height = rect.Height, Width = rect.Width };
                overlay.Show();
                overlay.ForceTopmostNoActivate();
                overlays.Add(overlay);
            }

            Thread.Sleep(50);
            foreach (var o in overlays)
            {
                try { o.Close(); } catch { }
            }
        }

        // Called when LUTs become active: start watching for per-monitor fullscreen and maintain the
        // blocker overlays. The overlay set itself is computed in RefreshCompositionBlockers().
        private void StartCompositionBlockers()
        {
            if (_blockerTimer == null)
            {
                _blockerTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(400)
                };
                _blockerTimer.Tick += (s, e) => RefreshCompositionBlockers();
            }
            _blockerTimer.Start();
            RefreshCompositionBlockers();   // immediate first pass, don't wait a tick
        }

        // Reconciles the overlay set to exactly: monitors that are BOTH LUT-active AND currently covered
        // by a fullscreen app. Adds/removes individual overlays as that intersection changes.
        private void RefreshCompositionBlockers()
        {
            if (_isExiting || !_viewModel.IsActive) { CloseCompositionBlockers(); return; }

            // Origins ("X,Y") of monitors whose assigned LUT matches their current mode (so it actually
            // applies -- an SDR LUT on an HDR display, or vice versa, does not, and counts as inactive).
            var lutOrigins = new HashSet<string>();
            foreach (var m in _viewModel.Monitors)
                if (!string.IsNullOrEmpty(m.Position) && HasApplicableLut(m))
                    lutOrigins.Add(m.Position);

            var fullscreen = new Dictionary<string, IntPtr>();
            if (lutOrigins.Count > 0)
            {
                IntPtr prevCtx = IntPtr.Zero;
                var haveCtx = false;
                try
                {
                    prevCtx = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
                    haveCtx = prevCtx != IntPtr.Zero;
                }
                catch { /* pre-1607 Windows: fall back to the process default awareness */ }
                try
                {
                    var monitorRects = new List<RECT>();
                    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                        (IntPtr h, IntPtr hdc, ref RECT r, IntPtr d) => { monitorRects.Add(r); return true; },
                        IntPtr.Zero);

                    // Fullscreen only matters on monitors whose LUT actually applies.
                    var lutRects = monitorRects.Where(r => lutOrigins.Contains(r.Left + "," + r.Top)).ToList();
                    fullscreen = GetFullscreenTargets(lutRects, haveCtx);
                    foreach (var key in _blockers.Keys.ToArray())
                        if (!fullscreen.ContainsKey(key)) CloseBlocker(key);
                    foreach (var r in lutRects)
                    {
                        var key = r.Left + "," + r.Top;
                        if (fullscreen.TryGetValue(key, out var target))
                            CheckBlocker(key, r, target);
                    }
                }
                finally
                {
                    if (haveCtx) { try { SetThreadDpiAwarenessContext(prevCtx); } catch { } }
                }
            }
            else
            {
                // Active but nothing applicable -> ensure no blockers remain.
                foreach (var key in _blockers.Keys.ToArray()) CloseBlocker(key);
            }

            // This status describes detected windows. Actual frame colors require a separate check.
            foreach (var m in _viewModel.Monitors)
                m.Status = ComputeStatus(m, fullscreen);
        }

        // A monitor's LUT is "applicable" only if it matches the display's current mode -- the DLL applies
        // an HDR LUT to an HDR context and an SDR LUT to an SDR context, nothing crossed.
        private static bool HasApplicableLut(MonitorData m) =>
            m.IsHdr ? !string.IsNullOrEmpty(m.HdrLutPath) : !string.IsNullOrEmpty(m.SdrLutPath);

        // Per-row Status label. Only called while the tool is active (RefreshCompositionBlockers returns
        // early otherwise, and CloseCompositionBlockers sets every row to "Inactive").
        private static string ComputeStatus(MonitorData m, Dictionary<string, IntPtr> fullscreen)
        {
            if (!HasApplicableLut(m)) return "Inactive";
            var fs = !string.IsNullOrEmpty(m.Position) && fullscreen.ContainsKey(m.Position);
            return fs ? "Active, fullscreen mode" : "Active, windowed mode";
        }

        // Compare only this pair. An unrelated topmost window on the editor monitor
        // must never cause a raise. Bound the walk in case the desktop changes mid-scan.
        private static bool? IsAboveTarget(IntPtr overlay, IntPtr target)
        {
            if (overlay == IntPtr.Zero || target == IntPtr.Zero) return null;
            var h = GetTopWindow(IntPtr.Zero);
            for (var i = 0; i < 256 && h != IntPtr.Zero; i++)
            {
                if (h == overlay) return true;
                if (h == target) return false;
                h = GetWindowInOrder(h, GW_HWNDNEXT);
            }
            return null;
        }

        private enum Problem { None, TargetChanged, Missing, Hidden, Cloaked, Bounds, Topmost, Behind }
        private enum Repair { None, Place, Rebuild, InitialFit }

        private static Problem CheckOverlay(bool targetChanged, bool missing, bool visible, bool cloaked,
            bool wrongBounds, bool topmost, bool behind)
        {
            if (targetChanged) return Problem.TargetChanged;
            if (missing) return Problem.Missing;
            if (!visible) return Problem.Hidden;
            if (cloaked) return Problem.Cloaked;
            if (wrongBounds) return Problem.Bounds;
            if (!topmost) return Problem.Topmost;
            if (behind) return Problem.Behind;
            return Problem.None;
        }

        // Each new overlay can need one correction after its first layout, even
        // when the previous window used the last repair attempt. Keep the existing
        // retry limit and cooldown for persistent faults on this fullscreen target.
        private static Repair ChooseRepair(Problem problem, int attempts, long now, long retryAt, bool initialCheck)
        {
            if (initialCheck && problem == Problem.Bounds) return Repair.InitialFit;
            if (problem == Problem.None || now < retryAt) return Repair.None;
            if (problem == Problem.TargetChanged) return Repair.Rebuild;
            if (attempts >= 2) return Repair.None;
            if (attempts > 0 || problem == Problem.Missing || problem == Problem.Cloaked)
                return Repair.Rebuild;
            return Repair.Place;
        }

        private void CheckBlocker(string key, RECT r, IntPtr target)
        {
            if (!_blockers.TryGetValue(key, out var b))
            {
                b = new Blocker { Target = target };
                CreateBlocker(key, b, r);
                return;
            }

            var hwnd = new WindowInteropHelper(b.Window).Handle;
            var missing = hwnd == IntPtr.Zero;
            var visible = !missing && IsWindowVisible(hwnd) && !IsIconic(hwnd);
            var cloaked = !missing && IsCloaked(hwnd);
            var topmost = !missing && b.Window.HasTopmostStyle;
            var actual = new RECT();
            var known = !missing && GetWindowRect(hwnd, out actual);
            var wrongBounds = known && (actual.Left != r.Left || actual.Top != r.Top ||
                actual.Right != r.Right || actual.Bottom != r.Bottom);
            var above = IsAboveTarget(hwnd, target);
            var problem = CheckOverlay(target != b.Target, missing, visible, cloaked, wrongBounds, topmost, above == false);
            var now = _blockerClock.ElapsedMilliseconds;
            if (problem == Problem.None && known && above == true) b.Attempts = 0;
            // Consume the check even if the first usable rectangle is already correct.
            var initialCheck = b.InitialBoundsPending && known && visible && !cloaked && target == b.Target;
            if (initialCheck) b.InitialBoundsPending = false;
            var action = ChooseRepair(problem, b.Attempts, now, b.RetryAt, initialCheck);

            if (action == Repair.None) return;
            if (action != Repair.InitialFit)
            {
                b.RetryAt = now + 1200;
                b.Attempts = problem == Problem.TargetChanged ? 0 : b.Attempts + 1;
            }
            if (action == Repair.Place || action == Repair.InitialFit)
            {
                PlaceBlocker(b.Window, r);
                return;
            }

            // Replace only our own WPF window. No LUT reload, DWM restart or app activation.
            if (!CloseBlocker(key)) return;
            b.Target = target;
            CreateBlocker(key, b, r);
        }

        private static void PlaceBlocker(OverlayWindow window, RECT r)
        {
            window.PositionBlockerPhysical(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        private void CreateBlocker(string key, Blocker b, RECT r)
        {
            // Full-monitor, click-through, almost-transparent (non-zero alpha), topmost surface. A fully
            // transparent (Opacity=0) window may be optimized away and then does not block promotion; the
            // 1/255 alpha is deliberate. It must cover the whole monitor because Firefox's DirectComposition
            // video path can present the video as a hardware overlay plane a small keepalive would miss.
            var overlay = new OverlayWindow
            {
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            overlay.Show();
            b.Window = overlay;
            b.InitialBoundsPending = true;
            _blockers[key] = b;
            PlaceBlocker(overlay, r);
        }

        private bool CloseBlocker(string key)
        {
            if (_blockers.TryGetValue(key, out var b))
            {
                try { b.Window.Close(); }
                catch (Exception)
                {
                    // A second live window would double the tint and mask the fullscreen target.
                    if (new WindowInteropHelper(b.Window).Handle != IntPtr.Zero) return false;
                }
                _blockers.Remove(key);
            }
            return true;
        }

        // The editor and its fullscreen output can be separate windows on adjacent monitors.
        // Look past incidental overlaps, but keep the first substantial window decisive.
        // Our own overlays must never keep themselves alive.
        private Dictionary<string, IntPtr> GetFullscreenTargets(List<RECT> monitorRects, bool physicalCoordinates)
        {
            var result = new Dictionary<string, IntPtr>();
            if (monitorRects.Count == 0) return result;

            var ownHwnds = new HashSet<IntPtr>();
            foreach (var ov in _blockers.Values)
            {
                var h = new WindowInteropHelper(ov.Window).Handle;
                if (h != IntPtr.Zero) ownHwnds.Add(h);
            }

            var shell = GetShellWindow();
            var desktop = GetDesktopWindow();
            var decided = new bool[monitorRects.Count];
            var remaining = monitorRects.Count;

            EnumWindows((hwnd, l) =>
            {
                if (remaining == 0) return false;                       // all monitors resolved
                if (ownHwnds.Contains(hwnd) || hwnd == shell || hwnd == desktop) return true;
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd)) return true;
                var cls = GetWindowClass(hwnd);
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" || cls == "Progman" || cls == "WorkerW")
                    return true;                                        // shell/taskbar/desktop, not content
                if (!GetWindowRect(hwnd, out var raw) || raw.Right <= raw.Left || raw.Bottom <= raw.Top)
                    return true;

                // Extended bounds exclude invisible resize borders and are always in physical pixels.
                // Keep GetWindowRect as the fallback when the two coordinate systems may differ.
                var wr = raw;
                if (physicalCoordinates && DwmGetFrameBounds(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                        out var frame, RectBytes) == 0 && frame.Right > frame.Left && frame.Bottom > frame.Top)
                    wr = frame;

                for (var i = 0; i < monitorRects.Count; i++)
                {
                    if (decided[i]) continue;
                    var m = monitorRects[i];
                    if (!SubstantialOverlap(wr, m)) continue;

                    decided[i] = true;
                    remaining--;
                    if (RectCovers(wr, m)) result[m.Left + "," + m.Top] = hwnd;
                }
                return remaining > 0;
            }, IntPtr.Zero);

            return result;
        }

        // A sliver on a neighbouring display or a tiny helper should not veto the whole display.
        // Use the area on THIS monitor. One percent is a heuristic for ignoring partial windows.
        // Winning a fullscreen match still requires exact coverage on all four edges.
        private static bool SubstantialOverlap(RECT win, RECT mon)
        {
            var width = Math.Min(win.Right, mon.Right) - Math.Max(win.Left, mon.Left);
            var height = Math.Min(win.Bottom, mon.Bottom) - Math.Max(win.Top, mon.Top);
            if (width <= 0 || height <= 0) return false;
            var monitorArea = (long)(mon.Right - mon.Left) * (mon.Bottom - mon.Top);
            return 100L * width * height >= monitorArea;
        }

        private static bool RectCovers(RECT win, RECT mon) =>
            win.Left <= mon.Left && win.Top <= mon.Top && win.Right >= mon.Right && win.Bottom >= mon.Bottom;

        private static bool IsCloaked(IntPtr hwnd)
        {
            try { return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var c, sizeof(int)) == 0 && c != 0; }
            catch { return false; }
        }

        private static string GetWindowClass(IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(256);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private void CloseCompositionBlockers()
        {
            _blockerTimer?.Stop();
            foreach (var key in _blockers.Keys.ToArray())
                CloseBlocker(key);
            foreach (var m in _viewModel.Monitors)   // nothing is being applied -> every row is Inactive
                m.Status = "Inactive";
        }

        // Cycle THIS ROW's monitor to the next SDR LUT in its own list (wrapping). The button lives in the
        // row's cell, so its DataContext is that row's MonitorData -- no dependency on the selected row.
        // Does nothing if the monitor has fewer than 2 SDR LUTs (nothing to cycle to).
        private void SwitchSdrLut_Click(object sender, RoutedEventArgs e)
        {
            var monitor = (sender as FrameworkElement)?.DataContext as MonitorData;
            if (monitor == null || monitor.SdrLuts.Count < 2) return;
            var next = (monitor.SdrLuts.IndexOf(monitor.SdrLutPath) + 1) % monitor.SdrLuts.Count;
            monitor.SdrLutPath = monitor.SdrLuts[next];
            ReapplyIfActive();
        }

        private void MonitorLutToggle(object sender, RawKeyEventArgs e)
        {
            // Read the bound property (the source of truth), not the ComboBox selection: Key.None means
            // "no hotkey set", and casting an empty ComboBox selection to Key would throw on every keystroke.
            if (_viewModel.ToggleKey == Key.None || e.Key != _viewModel.ToggleKey) return;
            // Toggle LUTs on/off, mirroring the Apply / Disable buttons: Disable if currently active,
            // otherwise Apply (only when applying is actually possible, i.e. CanApply).
            if (_viewModel.IsActive)
                Disable_Click(null, null);
            else if (_viewModel.CanApply)
                Apply_Click(null, null);
        }

        // Cycle THIS ROW's monitor to the next HDR LUT in its own list (wrapping). Nothing happens with
        // fewer than 2 HDR LUTs.
        private void SwitchHdrLut_Click(object sender, RoutedEventArgs e)
        {
            var monitor = (sender as FrameworkElement)?.DataContext as MonitorData;
            if (monitor == null || monitor.HdrLuts.Count < 2) return;
            var next = (monitor.HdrLuts.IndexOf(monitor.HdrLutPath) + 1) % monitor.HdrLuts.Count;
            monitor.HdrLutPath = monitor.HdrLuts[next];
            ReapplyIfActive();
        }

        // If LUTs are currently active, re-apply so a just-switched LUT takes effect immediately (same
        // Disable-then-Apply the old hotkey cycle used).
        private void ReapplyIfActive()
        {
            if (!_viewModel.IsActive) return;
            // A temporary unload while switching LUTs is not a request to cancel startup.
            DisableLut();
            Apply_Click(null, null);
        }

        // Remove THIS ROW's current SDR LUT from its list. If that LUT is currently applied, unapply first
        // (and stay disabled), then fall back to the next LUT in the list (or "None").
        private void DeleteSdrLut_Click(object sender, RoutedEventArgs e)
        {
            var monitor = (sender as FrameworkElement)?.DataContext as MonitorData;
            if (monitor == null) return;
            var current = monitor.SdrLutPath;
            if (string.IsNullOrEmpty(current) || current == "None") return;   // nothing to remove

            if (_viewModel.IsActive) Disable_Click(null, null);               // unapply and stay disabled
            monitor.SdrLuts.Remove(current);
            monitor.SdrLutPath = monitor.SdrLuts.FirstOrDefault() ?? "None";  // fall back to next, or off
        }

        private void DeleteHdrLut_Click(object sender, RoutedEventArgs e)
        {
            var monitor = (sender as FrameworkElement)?.DataContext as MonitorData;
            if (monitor == null) return;
            var current = monitor.HdrLutPath;
            if (string.IsNullOrEmpty(current) || current == "None") return;

            if (_viewModel.IsActive) Disable_Click(null, null);               // unapply and stay disabled
            monitor.HdrLuts.Remove(current);
            monitor.HdrLutPath = monitor.HdrLuts.FirstOrDefault() ?? "None";
        }

    }

    // Shows just the file name of a LUT path in the LUT combo boxes; the bound value stays the full path.
    public class LutFileNameConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var s = value as string;
            return string.IsNullOrEmpty(s) ? s : (System.IO.Path.GetFileName(s) ?? s);
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => value;
    }
}
