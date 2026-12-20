using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DwmLutGUI
{
    internal sealed class DesktopReadyDelay : IDisposable
    {
        internal const int Seconds = 30;
        private const int SessionChange = 0x02B1, ThisSession = 0, SessionInfoEx = 25, Active = 0, Unlocked = 1;
        private const int ConsoleConnect = 1, ConsoleDisconnect = 2, RemoteConnect = 3, RemoteDisconnect = 4;
        private const int Logoff = 6, Lock = 7, Unlock = 8, DesktopReady = 0x0F, DesktopReceivingInput = 6;
        private const int PowerBroadcast = 0x0218, Suspend = 0x04, Resume = 0x07, AutomaticResume = 0x12;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaxSampleGap = TimeSpan.FromTicks(3 * PollInterval.Ticks);
        private static readonly TimeSpan RequiredInterval = TimeSpan.FromSeconds(Seconds);

        // The x64 SDK's WTSINFOEXW level-1 record is 232 bytes, with its union at offset 8.
        // Validate the full record and expose just the fields needed for Windows 10/11.
        [StructLayout(LayoutKind.Explicit, Size = 232)]
        private struct SessionInfoExLevel1
        {
            [FieldOffset(0)] public uint Level;
            [FieldOffset(8)] public int SessionId;
            [FieldOffset(12)] public int State;
            [FieldOffset(16)] public int Flags;
        }
        private static readonly int SessionInfoSize = Marshal.SizeOf<SessionInfoExLevel1>();

        private readonly HwndSource _source;
        private readonly IntPtr _hwnd;
        private readonly int _sessionId;
        private readonly DispatcherTimer _timer;
        private readonly Func<bool> _uiIsBusy;
        private readonly Stopwatch _readyFor = new Stopwatch();
        private TimeSpan _lastSample;
        private bool _registered;
        private bool _blocked;
        private bool _disposed;
        private bool _notifying;
        internal event EventHandler<CancelEventArgs> Elapsed;

        internal DesktopReadyDelay(Window window, Func<bool> uiIsBusy)
        {
            _uiIsBusy = uiIsBusy;
            _hwnd = new WindowInteropHelper(window).EnsureHandle();
            _source = HwndSource.FromHwnd(_hwnd);
            using (var self = Process.GetCurrentProcess()) _sessionId = self.SessionId;
            _timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher);
            _timer.Interval = PollInterval;
            _timer.Tick += CheckDesktop;
            _source.AddHook(OnSessionMessage);
        }

        internal void Start()
        {
            _timer.Start();
            CheckDesktop(this, EventArgs.Empty);
        }

        private IntPtr OnSessionMessage(IntPtr hwnd, int message, IntPtr reason, IntPtr session, ref bool handled)
        {
            if (message == PowerBroadcast)
            {
                var change = reason.ToInt32();
                if (change == Suspend || change == Resume || change == AutomaticResume) _readyFor.Reset();
                return IntPtr.Zero;
            }
            if (message != SessionChange || session.ToInt64() != _sessionId) return IntPtr.Zero;
            switch (reason.ToInt32())
            {
                case Lock:
                case Logoff:
                case ConsoleDisconnect:
                case RemoteDisconnect:
                    _blocked = true;
                    _readyFor.Reset();
                    break;
                case DesktopReady:
                case Unlock:
                case ConsoleConnect:
                case RemoteConnect:
                    // A fresh desktop transition invalidates time counted before it.
                    _readyFor.Reset();
                    _blocked = false;
                    CheckDesktop(this, EventArgs.Empty);
                    break;
            }
            return IntPtr.Zero;
        }

        private void CheckDesktop(object sender, EventArgs e)
        {
            if (_disposed || _notifying) return;
            if (!_registered) _registered = WTSRegisterSessionNotification(_hwnd, ThisSession);
            if (!IsUnlockedInputDesktop())
            {
                _readyFor.Reset();
                return;
            }
            var elapsed = _readyFor.Elapsed;
            if (!_readyFor.IsRunning || elapsed - _lastSample > MaxSampleGap)
            {
                // A suspended or stalled dispatcher cannot vouch for the unobserved interval.
                _readyFor.Restart();
                elapsed = TimeSpan.Zero;
            }
            _lastSample = elapsed;
            if (elapsed < RequiredInterval || _uiIsBusy()) return;

            var decision = new CancelEventArgs();
            _notifying = true;
            try { Elapsed?.Invoke(this, decision); }
            finally
            {
                _notifying = false;
                if (decision.Cancel) _readyFor.Reset();
                else Dispose();
            }
        }

        // Recheck after potentially slow read-only work in the elapsed handler. Session
        // notifications stay registered until the handler has finished checking.
        internal bool CanStartNow()
        {
            return IsUnlockedInputDesktop() && _readyFor.IsRunning && _readyFor.Elapsed >= RequiredInterval;
        }

        internal bool IsUnlockedInputDesktop()
        {
            if (_disposed || !_registered || _blocked || _sessionId <= 0 ||
                WTSGetActiveConsoleSessionId() != (uint)_sessionId)
                return false;

            IntPtr state;
            int bytes;
            if (!WTSQuerySessionInformationW(IntPtr.Zero, _sessionId, SessionInfoEx, out state, out bytes) ||
                state == IntPtr.Zero) return false;
            try
            {
                if (bytes < SessionInfoSize) return false;
                var session = Marshal.PtrToStructure<SessionInfoExLevel1>(state);
                if (session.Level != 1 || session.SessionId != _sessionId ||
                    session.State != Active || session.Flags != Unlocked) return false;
            }
            finally
            {
                WTSFreeMemory(state);
            }

            var desktop = GetThreadDesktop(GetCurrentThreadId());
            int receivingInput, needed;
            return desktop != IntPtr.Zero && GetUserObjectInformationW(desktop, DesktopReceivingInput,
                out receivingInput, sizeof(int), out needed) && receivingInput != 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= CheckDesktop;
            if (_registered) WTSUnRegisterSessionNotification(_hwnd);
            if (!_source.IsDisposed) _source.RemoveHook(OnSessionMessage);
        }

        [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(IntPtr hwnd, int flags);
        [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
        [DllImport("wtsapi32.dll", ExactSpelling = true)] private static extern bool WTSQuerySessionInformationW(
            IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr buffer);
        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetUserObjectInformationW(
            IntPtr handle, int index, out int value, int size, out int needed);
    }
}
