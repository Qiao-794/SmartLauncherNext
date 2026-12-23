using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Threading;

namespace SmartLauncher
{
    /// <summary>
    /// 外挂联动 ClipHostRust 超级菜单：
    /// 订阅本地 SSE（/api/events）监听 superMenuState，仅在「窗口」页（action=window 且非 docked）
    /// 打开时临时安装低级键盘钩子接管已配置的单键启动，命中后关闭超级菜单并触发对应动作。
    /// </summary>
    internal sealed class ClipHostBridge
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr extra;
        }

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private readonly Dispatcher _dispatcher;
        private readonly object _sync = new object();
        private readonly HookProc _hookProc;

        private volatile bool _enabled;
        private volatile bool _connected;
        private volatile bool _menuVisible;
        private volatile bool _armed;
        private volatile int _swallowedVk;
        private volatile int _port = 28965;
        private volatile Dictionary<string, Item> _keyMap = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);

        private IntPtr _hookHandle = IntPtr.Zero;
        private long _stateSeq;
        private long _disarmTimerGen;
        private DispatcherTimer _safetyDisarmTimer;

        private Thread _worker;
        private ManualResetEvent _stopEvent;
        private volatile bool _stopping;
        private HttpWebRequest _activeRequest;

        public event EventHandler Activity;

        public bool IsEnabled
        {
            get { return _enabled; }
        }

        public bool IsConnected
        {
            get { return _connected; }
        }

        public bool IsArmed
        {
            get { return _armed; }
        }

        public bool IsMenuVisible
        {
            get { return _menuVisible; }
        }

        public void ToggleWindowMenu(bool waitForSse)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                int port = _port;
                if (waitForSse)
                {
                    for (int i = 0; i < 50 && !_connected && !_stopping; i++)
                    {
                        Thread.Sleep(10);
                    }
                }

                if (_menuVisible)
                {
                    bool closed = CloseSuperMenu(port);
                    Log.Write("cliphost toggle closeMenu=" + closed);
                    if (closed) return;
                }

                bool opened = OpenWindowMenu(port);
                Log.Write("cliphost toggle openWindow=" + opened + " sseConnected=" + _connected);
                if (!opened && _dispatcher != null && !_dispatcher.HasShutdownStarted)
                {
                    // ClipHostRust 未运行或不可达时，自动回退到 SmartLauncherNext 原面板
                    _dispatcher.BeginInvoke(new Action(delegate
                    {
                        Program.EnsurePanel().ShowPanel();
                    }));
                }
            });
        }

        public ClipHostBridge(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _hookProc = OnHookProc;
        }

        public void ApplyConfig(AppConfig config, bool forceEnable)
        {
            Dictionary<string, Item> map = BuildKeyMap(config);
            _keyMap = map;

            int nextPort = 28965;
            if (config != null && config.ClipHostPort > 0 && config.ClipHostPort <= 65535)
                nextPort = config.ClipHostPort;

            bool shouldEnable = forceEnable || (config != null && config.ClipHostBridgeEnabled);

            bool needRestart = false;
            lock (_sync)
            {
                if (!shouldEnable)
                {
                    if (_enabled || _worker != null)
                    {
                        _enabled = false;
                        StopWorkerLocked();
                    }
                    return;
                }

                if (!_enabled || _port != nextPort || _worker == null || !_worker.IsAlive)
                {
                    _port = nextPort;
                    _enabled = true;
                    needRestart = true;
                }
            }

            if (needRestart)
            {
                RestartWorker();
            }
            else
            {
                Log.Write("cliphost bridge keymap reloaded keys=" + map.Count);
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                _enabled = false;
                StopWorkerLocked();
            }
            DisarmOnUiAsync();
        }

        private void RestartWorker()
        {
            lock (_sync)
            {
                StopWorkerLocked();
                _stopping = false;
                _stopEvent = new ManualResetEvent(false);
                _worker = new Thread(WorkerLoop);
                _worker.IsBackground = true;
                _worker.Name = "ClipHostBridgeSse";
                _worker.Start();
            }
            Log.Write("cliphost bridge started port=" + _port + " keys=" + _keyMap.Count);
        }

        private void StopWorkerLocked()
        {
            _stopping = true;
            _connected = false;
            _menuVisible = false;
            _armed = false;
            _swallowedVk = 0;

            ManualResetEvent ev = _stopEvent;
            if (ev != null)
            {
                try { ev.Set(); } catch { }
            }

            HttpWebRequest req = _activeRequest;
            if (req != null)
            {
                try { req.Abort(); } catch { }
            }

            Thread w = _worker;
            _worker = null;
            if (w != null && w.IsAlive && w != Thread.CurrentThread)
            {
                try { w.Join(500); } catch { }
            }

            if (ev != null)
            {
                try { ev.Close(); } catch { }
                if (ReferenceEquals(_stopEvent, ev)) _stopEvent = null;
            }
            DisarmOnUiAsync();
        }

        private void WorkerLoop()
        {
            int backoffMs = 1000;
            bool loggedDisconnect = false;

            while (!_stopping)
            {
                int port = _port;
                string url = "http://127.0.0.1:" + port + "/api/events";
                HttpWebRequest req = null;
                HttpWebResponse resp = null;
                StreamReader reader = null;

                try
                {
                    req = (HttpWebRequest)WebRequest.Create(url);
                    req.Proxy = null;
                    req.Method = "GET";
                    req.Timeout = 5000;
                    // ClipHost 每 25 秒发送一次 ": ping" 保活注释，60 秒读超时可及时感知死连接
                    req.ReadWriteTimeout = 60000;
                    req.AllowReadStreamBuffering = false;
                    _activeRequest = req;

                    resp = (HttpWebResponse)req.GetResponse();
                    reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8);

                    _connected = true;
                    backoffMs = 1000;
                    loggedDisconnect = false;
                    Log.Write("cliphost bridge sse connected port=" + port);

                    while (!_stopping)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (line.Length == 0 || line[0] == ':') continue;
                        if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            string payload = line.Substring(5).Trim();
                            if (payload.Length > 0) HandleSsePayload(payload);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_stopping && !loggedDisconnect)
                    {
                        Log.Write("cliphost bridge sse waiting port=" + port + " err=" + ex.Message);
                        loggedDisconnect = true;
                    }
                }
                finally
                {
                    _connected = false;
                    _menuVisible = false;
                    _activeRequest = null;
                    if (reader != null) { try { reader.Dispose(); } catch { } }
                    if (resp != null) { try { resp.Dispose(); } catch { } }
                    DisarmOnUiAsync();
                }

                if (_stopping) break;

                ManualResetEvent ev = _stopEvent;
                if (ev != null)
                {
                    try
                    {
                        if (ev.WaitOne(backoffMs)) break;
                    }
                    catch
                    {
                        break;
                    }
                }
                else
                {
                    Thread.Sleep(backoffMs);
                }

                if (backoffMs < 5000) backoffMs = Math.Min(5000, backoffMs + 1000);
            }
            Log.Write("cliphost bridge worker stopped");
        }

        private void HandleSsePayload(string json)
        {
            // 快速跳过无关事件，避免频繁反序列化大图/剪贴板内容
            if (json.IndexOf("\"superMenuState\"", StringComparison.Ordinal) < 0) return;

            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                ser.RecursionLimit = 100;
                Dictionary<string, object> envelope = ser.Deserialize<Dictionary<string, object>>(json);
                if (envelope == null) return;

                object evNameObj;
                if (!envelope.TryGetValue("eventName", out evNameObj)) return;
                if (!string.Equals(evNameObj as string, "superMenuState", StringComparison.Ordinal)) return;

                object dataObj;
                if (!envelope.TryGetValue("data", out dataObj)) return;
                Dictionary<string, object> data = dataObj as Dictionary<string, object>;
                if (data == null)
                {
                    _menuVisible = false;
                    SetMenuStateAsync(false, false, "", false);
                    return;
                }

                bool visible = ReadBool(data, "visible");
                bool docked = ReadBool(data, "docked");
                object actionObj;
                data.TryGetValue("action", out actionObj);
                string actionStr = actionObj == null ? "" : Convert.ToString(actionObj);

                _menuVisible = visible;
                bool shouldArm = visible && !docked && IsWindowAction(actionObj);
                SetMenuStateAsync(visible, shouldArm, actionStr, docked);
            }
            catch (Exception ex)
            {
                Log.Write("cliphost bridge parse err=" + ex.Message);
            }
        }

        private static bool ReadBool(Dictionary<string, object> dict, string key)
        {
            object v;
            if (!dict.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            bool parsed;
            return bool.TryParse(Convert.ToString(v), out parsed) && parsed;
        }

        private static bool IsWindowAction(object actionObj)
        {
            if (actionObj == null) return false;
            if (actionObj is int) return ((int)actionObj) == 0;
            if (actionObj is long) return ((long)actionObj) == 0;
            string s = Convert.ToString(actionObj);
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            return string.Equals(s, "window", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "0", StringComparison.Ordinal);
        }

        private void SetMenuStateAsync(bool visible, bool shouldArm, string action, bool docked)
        {
            long seq = Interlocked.Increment(ref _stateSeq);
            if (_dispatcher == null || _dispatcher.HasShutdownStarted) return;

            _dispatcher.BeginInvoke(new Action(delegate
            {
                if (seq != Interlocked.Read(ref _stateSeq)) return;
                if (!_enabled) shouldArm = false;

                bool wasHooked = (_hookHandle != IntPtr.Zero);
                bool changed = (_armed != shouldArm);
                _armed = shouldArm;

                if (shouldArm)
                {
                    _swallowedVk = 0;
                    StopSafetyDisarmTimer();
                    EnsureHookInstalled();
                }
                else
                {
                    _swallowedVk = 0;
                    StopSafetyDisarmTimer();
                    UninstallHook();
                }

                bool nowHooked = (_hookHandle != IntPtr.Zero);
                if (changed || wasHooked != nowHooked)
                {
                    Log.Write("cliphost superMenu armed=" + shouldArm
                        + " action=" + (string.IsNullOrEmpty(action) ? "-" : action)
                        + " docked=" + docked
                        + " hook=" + nowHooked);
                }
                else if (visible && !shouldArm)
                {
                    Log.Write("cliphost superMenu ignored action="
                        + (string.IsNullOrEmpty(action) ? "-" : action)
                        + " docked=" + docked);
                }
            }));
        }

        private void DisarmOnUiAsync()
        {
            long seq = Interlocked.Increment(ref _stateSeq);
            _armed = false;
            _swallowedVk = 0;
            if (_dispatcher == null || _dispatcher.HasShutdownStarted) return;

            try
            {
                _dispatcher.BeginInvoke(new Action(delegate
                {
                    if (seq != Interlocked.Read(ref _stateSeq)) return;
                    _armed = false;
                    _swallowedVk = 0;
                    StopSafetyDisarmTimer();
                    UninstallHook();
                }));
            }
            catch
            {
            }
        }

        private void EnsureHookInstalled()
        {
            if (_hookHandle != IntPtr.Zero) return;
            IntPtr hMod = GetModuleHandle(null);
            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, hMod, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                Log.Write("cliphost bridge hook install failed err=" + Marshal.GetLastWin32Error());
            }
        }

        private void UninstallHook()
        {
            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookHandle); } catch { }
                _hookHandle = IntPtr.Zero;
            }
        }

        private void ScheduleSafetyDisarm()
        {
            long gen = ++_disarmTimerGen;
            if (_safetyDisarmTimer == null)
            {
                _safetyDisarmTimer = new DispatcherTimer();
                _safetyDisarmTimer.Interval = TimeSpan.FromMilliseconds(250);
                _safetyDisarmTimer.Tick += delegate
                {
                    _safetyDisarmTimer.Stop();
                    if (!_armed && _hookHandle != IntPtr.Zero)
                    {
                        _swallowedVk = 0;
                        UninstallHook();
                        Log.Write("cliphost bridge safety disarm hook=False");
                    }
                };
            }
            _safetyDisarmTimer.Stop();
            if (gen == _disarmTimerGen) _safetyDisarmTimer.Start();
        }

        private void StopSafetyDisarmTimer()
        {
            _disarmTimerGen++;
            if (_safetyDisarmTimer != null) _safetyDisarmTimer.Stop();
        }

        private IntPtr OnHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    int msg = wParam.ToInt32();
                    if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
                    {
                        int swallowed = _swallowedVk;
                        if (swallowed != 0)
                        {
                            KBDLLHOOKSTRUCT ku = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                            if ((int)ku.vkCode == swallowed)
                            {
                                _swallowedVk = 0;
                                return (IntPtr)1;
                            }
                        }
                    }
                    else if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                    {
                        if (_armed && !Hooks.ModifierDown)
                        {
                            // 若 SmartLauncher 自身面板或设置窗口正开着，不抢键
                            if (Program.Panel == null || (!Program.Panel.IsVisible && !Program.Panel.SettingsOpen))
                            {
                                KBDLLHOOKSTRUCT k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                                string token = Hooks.TokenForVk((int)k.vkCode);
                                if (token != null)
                                {
                                    Dictionary<string, Item> map = _keyMap;
                                    Item item;
                                    if (map != null && map.TryGetValue(token, out item))
                                    {
                                        // 立刻解除武装，防止按键长按重复触发
                                        _armed = false;
                                        _swallowedVk = (int)k.vkCode;

                                        int port = _port;
                                        Item capturedItem = item;
                                        string capturedToken = token;

                                        ThreadPool.QueueUserWorkItem(delegate
                                        {
                                            ExecuteMatchedItem(port, capturedToken, capturedItem);
                                        });

                                        _dispatcher.BeginInvoke(new Action(delegate
                                        {
                                            ScheduleSafetyDisarm();
                                            EventHandler act = Activity;
                                            if (act != null) act(this, EventArgs.Empty);
                                        }));

                                        return (IntPtr)1;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private static void ExecuteMatchedItem(int port, string token, Item item)
        {
            bool closed = CloseSuperMenu(port);
            string error;
            bool ok = Launcher.TryRun(item, out error);
            Log.Write("cliphost launch key=" + token
                + " name=" + (item != null ? item.Name : "")
                + " type=" + (item != null ? item.Type : "")
                + " closeMenu=" + closed
                + " ok=" + ok
                + (string.IsNullOrEmpty(error) ? "" : (" err=" + error)));
        }

        private static bool OpenWindowMenu(int port)
        {
            try
            {
                string url = "http://127.0.0.1:" + port + "/api/host/verb";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = 1000;
                req.ReadWriteTimeout = 1000;

                byte[] body = Encoding.UTF8.GetBytes("{\"line\":\"menu window\"}");
                req.ContentLength = body.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(body, 0, body.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
                }
            }
            catch (Exception ex)
            {
                Log.Write("cliphost openWindow err=" + ex.Message);
                return false;
            }
        }

        private static bool CloseSuperMenu(int port)
        {
            try
            {
                string url = "http://127.0.0.1:" + port + "/api/clip/super-menu";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = 800;
                req.ReadWriteTimeout = 800;

                byte[] body = Encoding.UTF8.GetBytes("{\"v\":1,\"kind\":\"clipSuperMenu\",\"action\":\"idle\"}");
                req.ContentLength = body.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(body, 0, body.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
                }
            }
            catch (Exception ex)
            {
                Log.Write("cliphost closeMenu err=" + ex.Message);
                return false;
            }
        }

        private static Dictionary<string, Item> BuildKeyMap(AppConfig config)
        {
            Dictionary<string, Item> map = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
            if (config == null || config.Categories == null) return map;
            foreach (Category cat in config.Categories)
            {
                if (cat == null || cat.Items == null) continue;
                foreach (Item item in cat.Items)
                {
                    if (item == null || string.IsNullOrEmpty(item.Key)) continue;
                    string key = item.Key.Trim().ToUpperInvariant();
                    if (key.Length == 0 || map.ContainsKey(key)) continue;
                    map[key] = item;
                }
            }
            return map;
        }
    }
}
