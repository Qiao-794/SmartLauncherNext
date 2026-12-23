using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace SmartLauncher
{
    internal static class Program
    {
        public static AppConfig Config;
        public static PanelWindow Panel;
        public static ClipHostBridge Bridge;

        private static bool _forceClipHostPlugin;
        private static bool _pinned;
        private static Mutex _mutex;
        private static EventWaitHandle _showEvent;
        private static EventWaitHandle _toggleEvent;
        private static EventWaitHandle _settingsEvent;
        private static EventWaitHandle _hideEvent;
        private static EventWaitHandle _quitEvent;
        private static EventWaitHandle _bridgeEvent;
        private static EventWaitHandle _cliphostWindowEvent;
        private static Thread _ipcThread;
        private static DateTime _lastActivity = DateTime.Now;
        private static string InstancePrefix = "Local\\SmartLauncherNext.SL2.";

        public static string ExePath
        {
            get
            {
                try { return Process.GetCurrentProcess().MainModule.FileName; }
                catch { return System.Reflection.Assembly.GetEntryAssembly().Location; }
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Log.Exception("AppDomain", e.ExceptionObject as Exception);
            };

            Log.Trim();
            Log.Write("Main start: " + string.Join(" ", args));
            try
            {
                Run(args);
                Log.Write("Main end");
            }
            catch (Exception ex)
            {
                Log.Exception("Main", ex);
            }
        }

        private static void Run(string[] args)
        {
            bool show = false;
            bool settings = false;
            bool toggle = false;
            bool hide = false;
            bool background = false;
            bool cliphostPlugin = false;
            bool cliphostWindow = false;
            bool quit = false;
            bool pinned = false;

            foreach (string a in args)
            {
                if (string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase)) show = true;
                else if (string.Equals(a, "--toggle", StringComparison.OrdinalIgnoreCase)) toggle = true;
                else if (string.Equals(a, "--hide", StringComparison.OrdinalIgnoreCase)) hide = true;
                else if (string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)) settings = true;
                else if (string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase)) background = true;
                else if (string.Equals(a, "--cliphost-plugin", StringComparison.OrdinalIgnoreCase)) cliphostPlugin = true;
                else if (string.Equals(a, "--cliphost-window", StringComparison.OrdinalIgnoreCase)) cliphostWindow = true;
                else if (string.Equals(a, "--quit", StringComparison.OrdinalIgnoreCase)) quit = true;
                else if (string.Equals(a, "--pin", StringComparison.OrdinalIgnoreCase)) pinned = true;
                else if (string.Equals(a, "--dark", StringComparison.OrdinalIgnoreCase)) Theme.OverrideTheme = 1;
                else if (string.Equals(a, "--light", StringComparison.OrdinalIgnoreCase)) Theme.OverrideTheme = 0;
            }
            _forceClipHostPlugin = cliphostPlugin || cliphostWindow;
            _pinned = pinned;

            foreach (string a in args)
            {
                if (a.StartsWith("--instance=", StringComparison.OrdinalIgnoreCase))
                {
                    string suffix = a.Substring("--instance=".Length).Trim();
                    if (suffix.Length > 0 && suffix.Length <= 32)
                        InstancePrefix = "Local\\SmartLauncherNext." + suffix + ".";
                }
            }

            Theme.Load();
            Log.Write("theme loaded dark=" + Theme.IsDark);

            bool imported;
            Config = ConfigStore.Load(out imported);
            Log.Write("config loaded imported=" + imported + " cats=" + Config.Categories.Count);

            bool created;
            _mutex = new Mutex(true, InstancePrefix + "Instance", out created);
            if (!created)
            {
                Log.Write("second instance, signaling");
                if (background && !show && !settings && !toggle && !hide && !quit && !cliphostPlugin && !cliphostWindow)
                {
                    Log.Write("already running in background");
                    return;
                }
                if (Signal(show, settings, toggle, hide, quit, cliphostPlugin, cliphostWindow)) return;
                if (quit) return;

                Log.Write("signal failed, waiting for old instance to exit");
                try
                {
                    if (!_mutex.WaitOne(3000))
                    {
                        Log.Write("mutex wait timeout");
                        return;
                    }
                }
                catch
                {
                    return;
                }
                Log.Write("took over instance mutex");
            }
            else if (quit)
            {
                Log.Write("no running instance to quit");
                try { _mutex.ReleaseMutex(); } catch { }
                return;
            }

            try { Autostart.Apply(Config.StartWithWindows, ExePath); }
            catch { }

            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
            {
                Log.Exception("Dispatcher", e.Exception);
            };
            Log.Write("application created");

            Bridge = new ClipHostBridge(app.Dispatcher);
            Bridge.Activity += delegate { _lastActivity = DateTime.Now; };
            Bridge.ApplyConfig(Config, _forceClipHostPlugin);

            StartIpc(app.Dispatcher);
            Log.Write("ipc started");

            DispatcherTimer idle = new DispatcherTimer();
            idle.Interval = TimeSpan.FromSeconds(10);
            idle.Tick += delegate
            {
                if (Config == null || Config.IdleExitMinutes <= 0) return;
                if (Bridge != null && Bridge.IsEnabled)
                {
                    _lastActivity = DateTime.Now;
                    return;
                }
                if (Panel != null && (Panel.IsVisible || Panel.SettingsOpen))
                {
                    _lastActivity = DateTime.Now;
                    return;
                }
                if ((DateTime.Now - _lastActivity).TotalMinutes >= Config.IdleExitMinutes)
                    Application.Current.Shutdown();
            };
            idle.Start();

            if (!show && !settings && !toggle)
            {
                DispatcherTimer startupTrim = new DispatcherTimer();
                startupTrim.Interval = TimeSpan.FromSeconds(5);
                startupTrim.Tick += delegate
                {
                    startupTrim.Stop();
                    if (Panel == null || (!Panel.IsVisible && !Panel.SettingsOpen))
                        Native.TrimWorkingSet();
                };
                startupTrim.Start();
            }

            if (show || settings || toggle)
            {
                app.Dispatcher.BeginInvoke(new Action(delegate
                {
                    Log.Write("initial action settings=" + settings);
                    PanelWindow p = EnsurePanel();
                    if (settings) p.OpenSettings();
                    else p.ShowPanel();
                    Log.Write("initial action done");
                }));
            }
            else if (cliphostWindow)
            {
                app.Dispatcher.BeginInvoke(new Action(delegate
                {
                    Log.Write("initial action cliphost-window");
                    if (Bridge != null) Bridge.ToggleWindowMenu(true);
                }));
            }

            app.Run();
            Log.Write("app run ended");
            if (Bridge != null) Bridge.Stop();
            StopIpc();
        }

        public static PanelWindow EnsurePanel()
        {
            if (Panel == null)
            {
                Panel = new PanelWindow(Config, _pinned);
                Log.Write("panel constructed (lazy)");
                Panel.Activity += delegate { _lastActivity = DateTime.Now; };
            }
            return Panel;
        }

        public static void SaveConfig(AppConfig cfg)
        {
            ConfigStore.Save(cfg);
            Config = cfg;
            try { Autostart.Apply(cfg.StartWithWindows, ExePath); }
            catch { }
            if (Panel != null) Panel.Reload(cfg);
            if (Bridge != null) Bridge.ApplyConfig(cfg, _forceClipHostPlugin);
        }

        private static void StartIpc(Dispatcher dispatcher)
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "Show");
            _toggleEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "Toggle");
            _settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "Settings");
            _hideEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "Hide");
            _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "Quit");
            _bridgeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "Bridge");
            _cliphostWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstancePrefix + "ClipHostWindow");

            _ipcThread = new Thread(delegate()
            {
                WaitHandle[] handles = new WaitHandle[] { _showEvent, _toggleEvent, _settingsEvent, _hideEvent, _quitEvent, _bridgeEvent, _cliphostWindowEvent };
                while (true)
                {
                    int index;
                    try { index = WaitHandle.WaitAny(handles); }
                    catch { return; }
                    if (index == WaitHandle.WaitTimeout) continue;

                    int captured = index;
                    dispatcher.BeginInvoke(new Action(delegate
                    {
                        Log.Write("ipc action " + captured);
                        if (captured == 0) EnsurePanel().ShowPanel();
                        else if (captured == 1)
                        {
                            if (Panel != null && Panel.IsVisible) Panel.HideNow();
                            else EnsurePanel().ShowPanel();
                        }
                        else if (captured == 2) EnsurePanel().OpenSettings();
                        else if (captured == 3)
                        {
                            if (Panel != null) Panel.HideNow();
                        }
                        else if (captured == 4) Application.Current.Shutdown();
                        else if (captured == 5)
                        {
                            _forceClipHostPlugin = true;
                            if (Bridge != null) Bridge.ApplyConfig(Config, true);
                        }
                        else if (captured == 6)
                        {
                            _forceClipHostPlugin = true;
                            if (Bridge != null)
                            {
                                bool needWait = !Bridge.IsEnabled || !Bridge.IsConnected;
                                if (!Bridge.IsEnabled) Bridge.ApplyConfig(Config, true);
                                Bridge.ToggleWindowMenu(needWait);
                            }
                        }
                    }));
                }
            });
            _ipcThread.IsBackground = true;
            _ipcThread.Start();
        }

        private static void StopIpc()
        {
            try
            {
                if (_showEvent != null) _showEvent.Close();
                if (_toggleEvent != null) _toggleEvent.Close();
                if (_settingsEvent != null) _settingsEvent.Close();
                if (_hideEvent != null) _hideEvent.Close();
                if (_quitEvent != null) _quitEvent.Close();
                if (_bridgeEvent != null) _bridgeEvent.Close();
                if (_cliphostWindowEvent != null) _cliphostWindowEvent.Close();
                if (_mutex != null) _mutex.ReleaseMutex();
            }
            catch
            {
            }
        }

        private static bool Signal(bool show, bool settings, bool toggle, bool hide, bool quit, bool cliphostPlugin, bool cliphostWindow)
        {
            string suffix = quit ? "Quit"
                : (hide ? "Hide"
                : (toggle ? "Toggle"
                : (settings ? "Settings"
                : (cliphostWindow ? "ClipHostWindow"
                : (cliphostPlugin && !show ? "Bridge" : "Show")))));
            EventWaitHandle ev = null;
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    ev = EventWaitHandle.OpenExisting(InstancePrefix + suffix);
                    break;
                }
                catch
                {
                    Thread.Sleep(50);
                }
            }
            if (ev == null) return false;
            try
            {
                ev.Set();
            }
            catch
            {
                return false;
            }
            finally
            {
                try { ev.Close(); } catch { }
            }
            return true;
        }
    }
}

