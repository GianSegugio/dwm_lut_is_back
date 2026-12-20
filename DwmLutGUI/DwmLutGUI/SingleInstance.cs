using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DwmLutGUI
{
    internal enum InstanceLaunch { Primary, Forwarded, AlreadyRunning, Failed }

    /// <summary>Elects the GUI for this Windows session and receives its forwarded command lines.</summary>
    internal sealed class SingleInstance : IDisposable
    {
        private const int LaunchTimeoutMs = 60000;
        private const int ConnectSliceMs = 500;
        private readonly Mutex _owner;
        private readonly string _pipeName;
        private readonly object _pipeLock = new object();
        private NamedPipeServerStream _activePipe;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private Thread _listener;
        private bool _ownsMutex;
        private volatile bool _stopping;
        private const int TokenSessionId = 12;
        private const int MaxPayloadBytes = 128 * 1024;
        private static readonly SecurityIdentifier InteractiveUsers =
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
            out int sessionId, int bufferLength, out int returnedLength);

        internal SingleInstance(string applicationName)
        {
            using (var process = Process.GetCurrentProcess())
                _pipeName = applicationName + "_args_" + process.SessionId;
            _owner = new Mutex(false, @"Local\" + applicationName + "_Instance");
        }

        // Called once on the WPF startup thread. The same thread releases the mutex at exit.
        internal InstanceLaunch StartOrForward(string[] args)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < LaunchTimeoutMs)
            {
                try { _ownsMutex = _owner.WaitOne(0); }
                catch (AbandonedMutexException) { _ownsMutex = true; }
                if (_ownsMutex) return InstanceLaunch.Primary;
                if (args.Length == 0) return InstanceLaunch.AlreadyRunning;

                using (var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out,
                           PipeOptions.None, TokenImpersonationLevel.Identification))
                {
                    try { client.Connect(ConnectSliceMs); }
                    catch (TimeoutException)
                    {
                        // The owner can still be initializing or exiting. No data has been sent.
                        continue;
                    }
                    catch (IOException ex) when (IsClosingPipe(ex))
                    {
                        Thread.Sleep(25);
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        GuiDiag.LogError("Connect to the session instance", ex);
                        return InstanceLaunch.Failed;
                    }

                    // Once connected, never replay a possibly delivered command after a write error.
                    var send = Task.Run(() => WriteArguments(client, args));
                    try
                    {
                        var remaining = Math.Max(0, LaunchTimeoutMs - (int)elapsed.ElapsedMilliseconds);
                        return send.Wait(remaining) ? InstanceLaunch.Forwarded : InstanceLaunch.Failed;
                    }
                    catch (AggregateException ex)
                    {
                        GuiDiag.LogError("Forward session arguments", ex.GetBaseException());
                        return InstanceLaunch.Failed;
                    }
                }
            }
            return InstanceLaunch.Failed;
        }

        private static bool IsClosingPipe(IOException error)
        {
            // A server can close after WaitNamedPipe but before CreateFile opens the client.
            // FILE_NOT_FOUND, BROKEN_PIPE, PIPE_BUSY, NO_DATA and PIPE_NOT_CONNECTED.
            int code = error.HResult & 0xffff;
            return code == 2 || code == 109 || code == 231 || code == 232 || code == 233;
        }

        private static void WriteArguments(NamedPipeClientStream client, string[] args)
        {
            using (var writer = new StreamWriter(client))
            {
                foreach (var arg in args)
                {
                    // A quoted newline cannot be an exact flag. Keep the one-flag-per-line format.
                    if (arg.IndexOf('\r') >= 0 || arg.IndexOf('\n') >= 0) continue;
                    writer.WriteLine(arg);
                }
                writer.Flush();
                // Keep the client connected until the reader has consumed the bytes, even on a cold launch.
                client.WaitForPipeDrain();
            }
        }

        // Register early. The window queues received batches until its startup actions have finished.
        internal void StartListener(Action<string[]> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            lock (_pipeLock)
            {
                if (!_ownsMutex || _stopping || _listener != null)
                    throw new InvalidOperationException("The session listener cannot be started.");
                _activePipe = OpenPipe();
            }
            _listener = new Thread(() => Listen(handler))
            {
                IsBackground = true,
                Name = "DwmLutGUI session listener"
            };
            _listener.Start();
        }

        private NamedPipeServerStream OpenPipe()
        {
            return new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }

        private void Listen(Action<string[]> handler)
        {
            while (!_stopping)
            {
                try
                {
                    NamedPipeServerStream server;
                    lock (_pipeLock)
                    {
                        if (_stopping) return;
                        server = _activePipe ?? (_activePipe = OpenPipe());
                    }
                    string[] args;
                    try
                    {
                        server.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
                        args = ReadVerifiedArguments(server, _stop.Token);
                    }
                    finally
                    {
                        lock (_pipeLock)
                        {
                            server.Dispose();
                            _activePipe = null;
                        }
                    }
                    if (args.Length > 0 && !_stopping) handler(args);
                }
                catch (Exception ex)
                {
                    if (_stopping) return;
                    GuiDiag.LogError("Receive forwarded arguments", ex);
                    Thread.Sleep(100);
                }
            }
        }

        public void Dispose()
        {
            lock (_pipeLock)
            {
                if (_stopping) return;
                _stopping = true;
                _stop.Cancel();
                _activePipe?.Dispose();
            }
            _listener?.Join();
            _stop.Dispose();
            if (_ownsMutex) _owner.ReleaseMutex();
            _owner.Dispose();
        }

        private static string[] ReadVerifiedArguments(NamedPipeServerStream server, CancellationToken stop)
        {
            using (var self = WindowsIdentity.GetCurrent())
            using (var process = Process.GetCurrentProcess())
            using (var payload = new MemoryStream())
            {
                var user = self.User;
                var session = process.SessionId;
                if (user == null || session == 0) return Array.Empty<string>();

                var buffer = new byte[4096];
                int count;
                while ((count = server.ReadAsync(buffer, 0, buffer.Length, stop).GetAwaiter().GetResult()) > 0)
                {
                    // Windows associates the client security context with the last pipe read.
                    if (payload.Length + count > MaxPayloadBytes || !IsExpectedSender(server, user, session))
                    {
                        GuiDiag.Log("Rejected unverified or oversized forwarded arguments.");
                        return Array.Empty<string>();
                    }
                    payload.Write(buffer, 0, count);
                }

                payload.Position = 0;
                using (var reader = new StreamReader(payload))
                {
                    return reader.ReadToEnd().Split('\n')
                        .Select(line => line.Trim('\r'))
                        .Where(line => line.Length > 0)
                        .ToArray();
                }
            }
        }

        private static bool IsExpectedSender(NamedPipeServerStream server, SecurityIdentifier user, int session)
        {
            var allowed = false;
            server.RunAsClient(() =>
            {
                // Identification only. Dispatch happens after the client token is out of scope.
                using (var caller = WindowsIdentity.GetCurrent(true))
                {
                    if (caller == null || !user.Equals(caller.User)) return;
                    var principal = new WindowsPrincipal(caller);
                    allowed = principal.IsInRole(WindowsBuiltInRole.Administrator) &&
                        principal.IsInRole(InteractiveUsers) &&
                        GetTokenInformation(caller.AccessToken, TokenSessionId, out var callerSession,
                            sizeof(int), out var length) && length == sizeof(int) && callerSession == session;
                }
            });
            return allowed;
        }
    }
}
