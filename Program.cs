using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace AgentSleepPod
{
    public static class Program
    {
        private static Mutex _mutex;
        private static System.Windows.Forms.NotifyIcon _tray;
        private static MainWindow _win;
        private static uint _wmShow = RegisterWindowMessage("AgentSleepPod_Show_Window_2026");
        private static uint _wmExit = RegisterWindowMessage("AgentSleepPod_Exit_Window_2026");

        [DllImport("user32.dll")] private static extern uint RegisterWindowMessage(string lpString);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
        private delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [STAThread]
        public static void Main(string[] args)
        {
            // CLI client mode: no mutex, no window, just talk to the running control plane.
            if (args != null && args.Length > 0 && args[0].Equals("ctl", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = ControlPlane.RunCli(args.Skip(1).ToArray());
                return;
            }
            // Crash watchdog mode: waits for the pod PID and recovers journal.json on abnormal exit.
            if (args != null && args.Length > 1 && args[0].Equals("--watchdog", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = Watchdog.Run(args);
                return;
            }

            bool createdNew;
            string mutexName = @"Local\AgentSleepPod_Exe_Mutex_20261229" + (string.IsNullOrEmpty(ConfigStore.InstanceSuffix) ? "" : "_" + ConfigStore.InstanceSuffix);
            _mutex = new Mutex(true, mutexName, out createdNew);
            bool startHidden = args != null && args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));

            if (!createdNew)
            {
                // Ask running instance to show its window
                IntPtr res;
                uint broadcast = 0xFFFF;
                SendMessageTimeout(new IntPtr(unchecked((int)broadcast)), _wmShow, IntPtr.Zero, IntPtr.Zero, 2, 2000, out res);
                return;
            }

            var app = new System.Windows.Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            Engine.Start();
            _win = new MainWindow(startHidden);
            app.MainWindow = _win;

            // Hook custom messages on window handle
            var h = new WindowInteropHelper(_win);
            h.EnsureHandle();
            var src = HwndSource.FromHwnd(h.Handle);
            if (src != null) src.AddHook(WndProc);

            SetupTray();

            // Always-on control plane + crash watchdog (must be started after Engine.Start so groups exist).
            ControlPlane.Init(
                () => { try { _win.Dispatcher.BeginInvoke(new Action(() => _win.ShowAndActivate())); } catch { } },
                (title, msg) => { try { _win.Dispatcher.BeginInvoke(new Action(() => NotifyBalloon(title, msg))); } catch { } },
                () => { try { _win.ShutdownApp(); } catch { } });
            ControlPlane.StartServer();
            Watchdog.Spawn();

            app.Run();
            try { Engine.ShutdownAll(); } catch { }
            CleanupTray();
        }

        private static void NotifyBalloon(string title, string msg)
        {
            try
            {
                if (_tray == null) return;
                _tray.BalloonTipTitle = title ?? "Agent 休眠舱";
                _tray.BalloonTipText = msg ?? "";
                _tray.ShowBalloonTip(3000);
            }
            catch { }
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == _wmShow) { _win.ShowAndActivate(); handled = true; }
            else if (msg == _wmExit) { _win.ShutdownApp(); handled = true; }
            return IntPtr.Zero;
        }

        private static void SetupTray()
        {
            try
            {
                string icoPath = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath), "icon.ico");
                System.Drawing.Icon ico = File.Exists(icoPath) ? new System.Drawing.Icon(icoPath) : System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                _tray = new System.Windows.Forms.NotifyIcon { Icon = ico, Text = "Agent 休眠舱（右键菜单）", Visible = true };
                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("显示休眠舱", null, (s, e) => _win.ShowAndActivate());
                menu.Items.Add("立即放出所有限制", null, (s, e) => Engine.RestoreAll());
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("退出并恢复全部", null, (s, e) => _win.ShutdownApp());
                _tray.ContextMenuStrip = menu;
                _tray.DoubleClick += (s, e) => _win.ShowAndActivate();
                _tray.BalloonTipTitle = "Agent 休眠舱";
                _tray.BalloonTipText = "已在后台自动托管闲置 Agent；点托盘图标可打开面板。";
            }
            catch { }
        }

        private static void CleanupTray()
        {
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); } } catch { }
            try { _mutex.ReleaseMutex(); } catch { }
        }
    }
}
