using System;
using System.Linq;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DwmLutGUI
{
    [Flags]
    internal enum StartupActions { None = 0, Lut = 1, HdrRequest = 2 }

    internal sealed class StartupTask
    {
        internal const string HdrArgument = "-hdr-startup-request";
        private const string LegacyName = "DwmLutGUI_Autostart";
        private const int LogonTrigger = 9, ExecAction = 0, InteractiveToken = 3;
        private const int HighestAvailable = 1, IgnoreNewInstance = 2, CreateOrUpdate = 6;

        private readonly dynamic _service;
        private readonly dynamic _folder;
        private readonly string _sid;
        private readonly string _name;
        private dynamic _registered;

        internal StartupTask()
        {
            _service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            _service.Connect();
            _folder = _service.GetFolder(@"\");
            using (var user = WindowsIdentity.GetCurrent())
            {
                _sid = user.User.Value;
                _name = LegacyName + "_" + _sid;
                _registered = Find(_name);
                if (_registered != null) return;

                // Edit the current user's pre-existing LUT task in place. Other accounts may share this PC.
                dynamic legacy = Find(LegacyName);
                if (legacy != null && IsCurrentUser((string)legacy.Definition.Principal.UserId, user))
                {
                    _name = LegacyName;
                    _registered = legacy;
                }
            }
        }

        private object Find(string name)
        {
            try { return _folder.GetTask(name); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
        }

        private static bool IsCurrentUser(string account, WindowsIdentity user)
        {
            if (string.IsNullOrEmpty(account)) return false;
            if (account == user.User.Value || string.Equals(account, user.Name, StringComparison.OrdinalIgnoreCase))
                return true;
            if (account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return false;
            try { return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Equals(user.User); }
            catch (IdentityNotMappedException) { return false; }
        }

        internal StartupActions Read()
        {
            if (_registered == null || !(bool)_registered.Enabled) return StartupActions.None;
            var task = XElement.Parse((string)_registered.Xml);
            XNamespace ns = task.Name.Namespace;
            var logon = task.Element(ns + "Triggers")?.Elements(ns + "LogonTrigger")
                .Any(t => (bool?)t.Element(ns + "Enabled") != false);
            if (logon != true) return StartupActions.None;
            var exec = task.Element(ns + "Actions")?.Elements(ns + "Exec").SingleOrDefault();
            if (exec == null) throw new InvalidOperationException("The startup task has no executable action.");
            var args = ((string)exec.Element(ns + "Arguments") ?? "").Split((char[])null,
                StringSplitOptions.RemoveEmptyEntries);
            var selection = StartupActions.None;
            if (args.Contains("-apply")) selection |= StartupActions.Lut;
            if (args.Contains(HdrArgument)) selection |= StartupActions.HdrRequest;
            if (selection == StartupActions.None)
                throw new InvalidOperationException("The startup task has unrecognized arguments.");
            return selection;
        }

        internal void Save(StartupActions selection, string exe)
        {
            if (selection == StartupActions.None)
            {
                if (_registered != null) _folder.DeleteTask(_name, 0);
                _registered = null;
            }
            else
            {
                dynamic task = _registered == null ? _service.NewTask(0) : _registered.Definition;
                task.Triggers.Clear();
                dynamic trigger = task.Triggers.Create(LogonTrigger);
                trigger.UserId = _sid;
                trigger.Delay = selection == StartupActions.Lut ? "PT15S" : "PT0S";
                task.Actions.Clear();
                dynamic action = task.Actions.Create(ExecAction);
                action.Path = exe;
                var args = selection.HasFlag(StartupActions.Lut) ? "-apply " : "";
                if (selection.HasFlag(StartupActions.HdrRequest)) args += HdrArgument + " ";
                action.Arguments = args + "-minimize";
                task.Principal.UserId = _sid;
                task.Principal.LogonType = InteractiveToken;
                task.Principal.RunLevel = HighestAvailable;
                task.Settings.Enabled = true;
                task.Settings.MultipleInstances = IgnoreNewInstance;
                if (_registered == null)
                {
                    task.Settings.DisallowStartIfOnBatteries = false;
                    task.Settings.StopIfGoingOnBatteries = false;
                    task.Settings.ExecutionTimeLimit = "PT0S";
                }
                _registered = _folder.RegisterTaskDefinition(_name, task, CreateOrUpdate,
                    _sid, null, InteractiveToken, null);
            }

            RemoveLegacyRunEntry();
        }

        internal static void RemoveLegacyRunEntry()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                    key?.DeleteValue("DwmLutGUI", false);
            }
            catch (Exception ex) { GuiDiag.LogError("Remove legacy autostart entry", ex); }
        }
    }
}
