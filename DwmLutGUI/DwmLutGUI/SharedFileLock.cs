using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace DwmLutGUI
{
    // The portable configuration and native LUT staging paths can be shared by multiple sessions.
    internal sealed class SharedFileLock : IDisposable
    {
        private readonly Mutex _mutex;

        private SharedFileLock(string name, string resource)
        {
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                MutexRights.FullControl, AccessControlType.Allow));

            _mutex = new Mutex(false, @"Global\DwmLutGUI_" + name, out _, security);
            try
            {
                if (!_mutex.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new IOException("Timed out waiting for another instance to finish updating " + resource + ".");
            }
            catch (AbandonedMutexException) { } // Windows transferred ownership to this thread.
            catch
            {
                _mutex.Dispose();
                throw;
            }
        }

        internal static SharedFileLock Configuration() => new SharedFileLock("Config", "config.xml");
        internal static SharedFileLock LutStaging() => new SharedFileLock("LutStaging", "the staged LUT files");

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}
