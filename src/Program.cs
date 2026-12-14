using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TitleScroll
{
    internal static class SettingsStore
    {
        private const string AppRegPath = @"Software\TitleScroll";
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "TitleScroll";

        public static void Load(TitleBarEngine engine)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AppRegPath, false))
                {
                    if (key == null)
                    {
                        return;
                    }

                    object modeObj = key.GetValue("Mode");
                    if (modeObj is int)
                    {
                        int modeVal = (int)modeObj;
                        if (modeVal >= 0 && modeVal <= 2)
                        {
                            engine.Mode = (ScrollMode)modeVal;
                        }
                    }

                    object fallbackObj = key.GetValue("TopStripFallback");
                    if (fallbackObj is int)
                    {
                        engine.TopStripFallback = ((int)fallbackObj) != 0;
                    }

                    object frontObj = key.GetValue("BringToFront");
                    if (frontObj is int)
                    {
                        engine.BringToFront = ((int)frontObj) != 0;
                    }

                    object invertObj = key.GetValue("InvertScroll");
                    if (invertObj is int)
                    {
                        engine.InvertScroll = ((int)invertObj) != 0;
                    }
                }
            }
            catch
            {
            }
        }

        public static void Save(TitleBarEngine engine)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AppRegPath))
                {
                    if (key == null)
                    {
                        return;
                    }

                    key.SetValue("Mode", (int)engine.Mode, RegistryValueKind.DWord);
                    key.SetValue("TopStripFallback", engine.TopStripFallback ? 1 : 0, RegistryValueKind.DWord);
                    key.SetValue("BringToFront", engine.BringToFront ? 1 : 0, RegistryValueKind.DWord);
                    key.SetValue("InvertScroll", engine.InvertScroll ? 1 : 0, RegistryValueKind.DWord);
                }
            }
            catch
            {
            }
        }

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegPath, false))
                {
                    if (key == null)
                    {
                        return false;
                    }
                    string val = key.GetValue(RunValueName) as string;
                    if (string.IsNullOrEmpty(val))
                    {
                        return false;
                    }
                    string exePath = Application.ExecutablePath;
                    return val.IndexOf(exePath, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool SetAutoStart(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key == null)
                    {
                        return false;
                    }
                    if (enable)
                    {
                        key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                    }
                    else
                    {
                        if (key.GetValue(RunValueName) != null)
                        {
                            key.DeleteValue(RunValueName, false);
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    internal sealed class MessageSinkWindow : NativeWindow, IDisposable
    {
        private readonly uint _taskbarCreatedMsg;
        private readonly uint _alreadyRunningMsg;
        private readonly Action _onActionMessage;
        private readonly Action _onTaskbarCreated;
        private readonly Action _onAlreadyRunning;

        public MessageSinkWindow(
            uint taskbarCreatedMsg,
            uint alreadyRunningMsg,
            Action onActionMessage,
            Action onTaskbarCreated,
            Action onAlreadyRunning)
        {
            _taskbarCreatedMsg = taskbarCreatedMsg;
            _alreadyRunningMsg = alreadyRunningMsg;
            _onActionMessage = onActionMessage;
            _onTaskbarCreated = onTaskbarCreated;
            _onAlreadyRunning = onAlreadyRunning;

            CreateParams cp = new CreateParams();
            cp.Caption = "TitleScroll_MessageSink";
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_APP_ACTION)
            {
                if (_onActionMessage != null)
                {
                    _onActionMessage();
                }
                return;
            }

            if (_taskbarCreatedMsg != 0 && (uint)m.Msg == _taskbarCreatedMsg)
            {
                if (_onTaskbarCreated != null)
                {
                    _onTaskbarCreated();
                }
            }
            else if (_alreadyRunningMsg != 0 && (uint)m.Msg == _alreadyRunningMsg)
            {
                if (_onAlreadyRunning != null)
                {
                    _onAlreadyRunning();
                }
                return;
            }

            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly uint _taskbarCreatedMsg;
        private readonly uint _alreadyRunningMsg;
        private readonly MessageSinkWindow _msgWindow;
        private readonly TitleBarEngine _engine;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly Icon _activeIcon;
        private readonly Icon _pausedIcon;

        private ToolStripMenuItem _itemToggleEnabled;
        private ToolStripMenuItem _itemModeMaxRestoreMin;
        private ToolStripMenuItem _itemModeMaxRestoreOnly;
        private ToolStripMenuItem _itemModeProportional;
        private ToolStripMenuItem _itemTopStripFallback;
        private ToolStripMenuItem _itemBringToFront;
        private ToolStripMenuItem _itemInvertScroll;
        private ToolStripMenuItem _itemAutoStart;

        private bool _cleanedUp;

        public TrayApplicationContext(uint alreadyRunningMsg)
        {
            _taskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
            _alreadyRunningMsg = alreadyRunningMsg;

            _msgWindow = new MessageSinkWindow(
                _taskbarCreatedMsg,
                _alreadyRunningMsg,
                OnProcessPendingActions,
                OnTaskbarCreated,
                OnAlreadyRunningSignal);

            _engine = new TitleBarEngine(_msgWindow.Handle);
            SettingsStore.Load(_engine);

            _activeIcon = IconFactory.CreateTrayIcon(true);
            _pausedIcon = IconFactory.CreateTrayIcon(false);

            _menu = BuildContextMenu();

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _activeIcon;
            _notifyIcon.ContextMenuStrip = _menu;
            _notifyIcon.DoubleClick += OnTrayDoubleClick;
            _notifyIcon.Visible = true;

            try
            {
                _engine.InstallHook();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "无法启动全局鼠标滚轮监听：" + ex.Message,
                    "TitleScroll",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                Cleanup();
                Environment.Exit(1);
            }

            UpdateUiState();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        private ContextMenuStrip BuildContextMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();

            _itemToggleEnabled = new ToolStripMenuItem();
            _itemToggleEnabled.Font = new Font(menu.Font, FontStyle.Bold);
            _itemToggleEnabled.Click += OnToggleEnabledClick;
            menu.Items.Add(_itemToggleEnabled);

            menu.Items.Add(new ToolStripSeparator());

            _itemModeMaxRestoreMin = new ToolStripMenuItem("向上最大化 / 向下还原再最小化（默认）");
            _itemModeMaxRestoreMin.Click += delegate { SetMode(ScrollMode.MaximizeRestoreMinimize); };
            menu.Items.Add(_itemModeMaxRestoreMin);

            _itemModeMaxRestoreOnly = new ToolStripMenuItem("向上最大化 / 向下仅还原（不最小化）");
            _itemModeMaxRestoreOnly.Click += delegate { SetMode(ScrollMode.MaximizeRestoreOnly); };
            menu.Items.Add(_itemModeMaxRestoreOnly);

            _itemModeProportional = new ToolStripMenuItem("按比例逐级放大 / 缩小窗口尺寸");
            _itemModeProportional.Click += delegate { SetMode(ScrollMode.ProportionalResize); };
            menu.Items.Add(_itemModeProportional);

            menu.Items.Add(new ToolStripSeparator());

            _itemTopStripFallback = new ToolStripMenuItem("兼容自定义顶部栏（满标签页 / 无边框应用）");
            _itemTopStripFallback.Click += delegate
            {
                _engine.TopStripFallback = !_engine.TopStripFallback;
                SettingsStore.Save(_engine);
                UpdateUiState();
            };
            menu.Items.Add(_itemTopStripFallback);

            _itemBringToFront = new ToolStripMenuItem("滚动时自动前置目标窗口");
            _itemBringToFront.Click += delegate
            {
                _engine.BringToFront = !_engine.BringToFront;
                SettingsStore.Save(_engine);
                UpdateUiState();
            };
            menu.Items.Add(_itemBringToFront);

            _itemInvertScroll = new ToolStripMenuItem("反向滚动（适配自然滚动习惯）");
            _itemInvertScroll.Click += delegate
            {
                _engine.InvertScroll = !_engine.InvertScroll;
                SettingsStore.Save(_engine);
                UpdateUiState();
            };
            menu.Items.Add(_itemInvertScroll);

            menu.Items.Add(new ToolStripSeparator());

            _itemAutoStart = new ToolStripMenuItem("开机自动启动");
            _itemAutoStart.Click += OnToggleAutoStartClick;
            menu.Items.Add(_itemAutoStart);

            ToolStripMenuItem itemAbout = new ToolStripMenuItem("使用说明");
            itemAbout.Click += OnAboutClick;
            menu.Items.Add(itemAbout);

            ToolStripMenuItem itemExit = new ToolStripMenuItem("退出 TitleScroll");
            itemExit.Click += OnExitClick;
            menu.Items.Add(itemExit);

            return menu;
        }

        private void SetMode(ScrollMode mode)
        {
            _engine.Mode = mode;
            SettingsStore.Save(_engine);
            UpdateUiState();
        }

        private void UpdateUiState()
        {
            bool enabled = _engine.Enabled;
            _itemToggleEnabled.Text = enabled ? "● 已启用（点击暂停）" : "○ 已暂停（点击启用）";

            _itemModeMaxRestoreMin.Checked = _engine.Mode == ScrollMode.MaximizeRestoreMinimize;
            _itemModeMaxRestoreOnly.Checked = _engine.Mode == ScrollMode.MaximizeRestoreOnly;
            _itemModeProportional.Checked = _engine.Mode == ScrollMode.ProportionalResize;

            _itemTopStripFallback.Checked = _engine.TopStripFallback;
            _itemBringToFront.Checked = _engine.BringToFront;
            _itemInvertScroll.Checked = _engine.InvertScroll;

            _itemAutoStart.Checked = SettingsStore.IsAutoStartEnabled();

            _notifyIcon.Icon = enabled ? _activeIcon : _pausedIcon;
            string modeLabel = GetShortModeLabel(_engine.Mode);
            string tip = enabled
                ? string.Format("TitleScroll - 运行中 ({0})", modeLabel)
                : "TitleScroll - 已暂停（双击托盘图标恢复）";
            if (tip.Length > 63)
            {
                tip = tip.Substring(0, 63);
            }
            _notifyIcon.Text = tip;
        }

        private static string GetShortModeLabel(ScrollMode mode)
        {
            switch (mode)
            {
                case ScrollMode.MaximizeRestoreMinimize:
                    return "最大化/还原/最小化";
                case ScrollMode.MaximizeRestoreOnly:
                    return "仅最大化/还原";
                case ScrollMode.ProportionalResize:
                    return "按比例缩放";
                default:
                    return "运行中";
            }
        }

        private void OnProcessPendingActions()
        {
            _engine.ProcessPendingActions();
        }

        private void OnTaskbarCreated()
        {
            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Visible = true;
            }
            catch
            {
            }
        }

        private void OnAlreadyRunningSignal()
        {
            try
            {
                _notifyIcon.ShowBalloonTip(
                    2500,
                    "TitleScroll 已在后台运行",
                    "请右键点击系统托盘图标切换滚动模式或设置开机自启。",
                    ToolTipIcon.Info);
            }
            catch
            {
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                try
                {
                    _engine.ReinstallHook();
                }
                catch
                {
                }
            }
        }

        private void OnTrayDoubleClick(object sender, EventArgs e)
        {
            _engine.Enabled = !_engine.Enabled;
            UpdateUiState();
        }

        private void OnToggleEnabledClick(object sender, EventArgs e)
        {
            _engine.Enabled = !_engine.Enabled;
            UpdateUiState();
        }

        private void OnToggleAutoStartClick(object sender, EventArgs e)
        {
            bool target = !SettingsStore.IsAutoStartEnabled();
            if (!SettingsStore.SetAutoStart(target))
            {
                MessageBox.Show(
                    "更新开机自启动注册表项失败。",
                    "TitleScroll",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            UpdateUiState();
        }

        private void OnAboutClick(object sender, EventArgs e)
        {
            string msg =
                "TitleScroll - 仿 macOS HyperDock 标题栏滚轮窗口控制\n\n" +
                "用法：\n" +
                "• 将鼠标悬停在任意窗口的标题栏上，向上/向下滚动滚轮即可缩放窗口。\n" +
                "• 默认模式：向上最大化；向下先还原，停顿约 0.65 秒后再向下则最小化（防误触）。\n" +
                "• 按住 Ctrl / Alt / Shift 滚动滚轮时自动放行，不影响快捷键缩放。\n" +
                "• 双击托盘图标可快速暂停 / 恢复。\n\n" +
                "提示：如需控制以“管理员身份”运行的窗口（如任务管理器），请以管理员身份运行 TitleScroll。";
            MessageBox.Show(msg, "TitleScroll 使用说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnExitClick(object sender, EventArgs e)
        {
            Cleanup();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Cleanup();
            }
            base.Dispose(disposing);
        }

        private void Cleanup()
        {
            if (_cleanedUp)
            {
                return;
            }
            _cleanedUp = true;

            SystemEvents.PowerModeChanged -= OnPowerModeChanged;

            if (_engine != null)
            {
                _engine.Dispose();
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }
            if (_menu != null)
            {
                _menu.Dispose();
            }
            if (_activeIcon != null)
            {
                _activeIcon.Dispose();
            }
            if (_pausedIcon != null)
            {
                _pausedIcon.Dispose();
            }
            if (_msgWindow != null)
            {
                _msgWindow.Dispose();
            }
        }
    }

    internal static class SelfTestRunner
    {
        public static int Run(string reportPath)
        {
            int failures = 0;
            StringWriter log = new StringWriter();

            Action<string, bool, string> assert = delegate(string name, bool cond, string detail)
            {
                if (cond)
                {
                    log.WriteLine("[PASS] " + name + (string.IsNullOrEmpty(detail) ? "" : " - " + detail));
                }
                else
                {
                    failures++;
                    log.WriteLine("[FAIL] " + name + (string.IsNullOrEmpty(detail) ? "" : " - " + detail));
                }
            };

            Form testForm = new Form();
            testForm.Text = "TitleScroll SelfTest Window";
            testForm.StartPosition = FormStartPosition.Manual;
            testForm.Bounds = new Rectangle(180, 140, 640, 420);
            testForm.TopMost = true;
            testForm.Show();
            PumpEvents(150);

            IntPtr formHwnd = testForm.Handle;

            using (MessageSinkWindow sink = new MessageSinkWindow(0, 0, null, null, null))
            using (TitleBarEngine engine = new TitleBarEngine(sink.Handle))
            {
                // 1. Verify hook install & uninstall
                engine.InstallHook();
                assert("WH_MOUSE_LL hook install", engine.IsHookInstalled, "Hook handle acquired");
                engine.UninstallHook();
                assert("WH_MOUSE_LL hook uninstall", !engine.IsHookInstalled, "Hook released cleanly");

                // 2. Verify titlebar vs client hit-test on real WinForms window
                NativeMethods.RECT visRect;
                NativeMethods.TryGetExtendedFrameBounds(formHwnd, out visRect);

                NativeMethods.POINT titlePt = new NativeMethods.POINT();
                titlePt.X = visRect.Left + visRect.Width / 2;
                titlePt.Y = visRect.Top + 14;

                IntPtr detectedRoot;
                bool onTitle = engine.IsPointOnTitleBar(titlePt, out detectedRoot);
                assert("HitTest title bar detects target window", onTitle && detectedRoot == formHwnd,
                    string.Format("pt=({0},{1}), detected=0x{2:X}", titlePt.X, titlePt.Y, detectedRoot.ToInt64()));

                NativeMethods.POINT clientPt = new NativeMethods.POINT();
                clientPt.X = visRect.Left + visRect.Width / 2;
                clientPt.Y = visRect.Top + visRect.Height / 2;

                IntPtr clientRoot;
                bool onClient = engine.IsPointOnTitleBar(clientPt, out clientRoot);
                assert("HitTest client area returns false", !onClient,
                    string.Format("pt=({0},{1})", clientPt.X, clientPt.Y));

                // 3. Test Mode 1: Maximize -> Restore (with grace guard) -> Minimize
                engine.Mode = ScrollMode.MaximizeRestoreMinimize;
                engine.ResetRestoreGuard();

                engine.SimulateTitleBarWheelForTest(formHwnd, 120, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Mode1 ScrollUp maximizes window", NativeMethods.IsZoomed(formHwnd), "IsZoomed=true");

                // Wait past short 260ms cooldown before scrolling down
                PumpEvents(300);
                engine.SimulateTitleBarWheelForTest(formHwnd, -120, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Mode1 ScrollDown restores maximized window",
                    !NativeMethods.IsZoomed(formHwnd) && !NativeMethods.IsIconic(formHwnd),
                    "Restored to normal state");

                // Scroll down again within 650ms grace period -> MUST NOT accidentally minimize
                PumpEvents(150);
                engine.SimulateTitleBarWheelForTest(formHwnd, -120, titlePt.X, titlePt.Y);
                PumpEvents(150);
                assert("Mode1 Restore-to-Minimize grace period blocks accidental minimize",
                    !NativeMethods.IsIconic(formHwnd),
                    "Stayed restored during 650ms grace window");

                // Wait past 650ms grace period and scroll down again -> MUST minimize
                PumpEvents(450);
                engine.SimulateTitleBarWheelForTest(formHwnd, -120, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Mode1 ScrollDown after grace period minimizes window",
                    NativeMethods.IsIconic(formHwnd),
                    "IsIconic=true");

                // Restore for next tests
                NativeMethods.ShowWindow(formHwnd, NativeMethods.SW_RESTORE);
                PumpEvents(200);

                // 3b. Test wheel delta accumulator (4 x 30 smooth touchpad ticks = 120 -> triggers once)
                engine.ResetRestoreGuard();
                engine.SimulateTitleBarWheelForTest(formHwnd, 30, titlePt.X, titlePt.Y);
                engine.SimulateTitleBarWheelForTest(formHwnd, 30, titlePt.X, titlePt.Y);
                engine.SimulateTitleBarWheelForTest(formHwnd, 30, titlePt.X, titlePt.Y);
                PumpEvents(100);
                assert("Smooth touchpad accumulator waits until 120 delta",
                    !NativeMethods.IsZoomed(formHwnd), "90 delta does not trigger prematurely");
                engine.SimulateTitleBarWheelForTest(formHwnd, 30, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Smooth touchpad accumulator triggers at 120 delta",
                    NativeMethods.IsZoomed(formHwnd), "120 total delta triggers maximize");
                NativeMethods.ShowWindow(formHwnd, NativeMethods.SW_RESTORE);
                PumpEvents(200);

                // 3c. Test controlling an unfocused background window (HyperDock behavior)
                using (Form fgForm = new Form())
                {
                    fgForm.Text = "Foreground Focus Holder";
                    fgForm.StartPosition = FormStartPosition.Manual;
                    fgForm.Bounds = new Rectangle(860, 140, 320, 240);
                    fgForm.TopMost = true;
                    fgForm.Show();
                    fgForm.Activate();
                    PumpEvents(150);

                    engine.ResetRestoreGuard();
                    engine.BringToFront = false;
                    engine.ExecuteActionDirect(formHwnd, true, titlePt.X, titlePt.Y);
                    PumpEvents(200);
                    assert("Unfocused background window maximizes on titlebar scroll",
                        NativeMethods.IsZoomed(formHwnd), "Maximized without prior click");

                    NativeMethods.ShowWindow(formHwnd, NativeMethods.SW_RESTORE);
                    PumpEvents(150);
                    fgForm.Close();
                }

                // 4. Test Mode 2: Maximize / Restore Only (no minimize)
                engine.Mode = ScrollMode.MaximizeRestoreOnly;
                engine.ResetRestoreGuard();

                engine.ExecuteActionDirect(formHwnd, true, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Mode2 ScrollUp maximizes window", NativeMethods.IsZoomed(formHwnd), "");

                engine.ExecuteActionDirect(formHwnd, false, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Mode2 ScrollDown restores window",
                    !NativeMethods.IsZoomed(formHwnd) && !NativeMethods.IsIconic(formHwnd), "");

                engine.ExecuteActionDirect(formHwnd, false, titlePt.X, titlePt.Y);
                PumpEvents(200);
                assert("Mode2 ScrollDown on normal window does NOT minimize",
                    !NativeMethods.IsIconic(formHwnd), "Remains visible");

                // 5. Test Mode 3: Proportional Resize (keeps top edge anchored under cursor)
                engine.Mode = ScrollMode.ProportionalResize;
                engine.ResetRestoreGuard();

                NativeMethods.RECT beforeGrow;
                NativeMethods.TryGetExtendedFrameBounds(formHwnd, out beforeGrow);
                int cursorX = beforeGrow.Left + beforeGrow.Width / 2;
                int cursorY = beforeGrow.Top + 14;

                engine.ExecuteActionDirect(formHwnd, true, cursorX, cursorY);
                PumpEvents(150);
                NativeMethods.RECT afterGrow;
                NativeMethods.TryGetExtendedFrameBounds(formHwnd, out afterGrow);
                assert("Mode3 ScrollUp enlarges window",
                    afterGrow.Width > beforeGrow.Width && afterGrow.Height > beforeGrow.Height,
                    string.Format("{0}x{1} -> {2}x{3}", beforeGrow.Width, beforeGrow.Height, afterGrow.Width, afterGrow.Height));
                assert("Mode3 ScrollUp keeps title bar anchored vertically",
                    Math.Abs(afterGrow.Top - beforeGrow.Top) <= 2,
                    string.Format("Top {0} -> {1}", beforeGrow.Top, afterGrow.Top));

                engine.ExecuteActionDirect(formHwnd, false, cursorX, cursorY);
                PumpEvents(150);
                NativeMethods.RECT afterShrink;
                NativeMethods.TryGetExtendedFrameBounds(formHwnd, out afterShrink);
                assert("Mode3 ScrollDown shrinks window",
                    afterShrink.Width < afterGrow.Width && afterShrink.Height < afterGrow.Height,
                    string.Format("{0}x{1} -> {2}x{3}", afterGrow.Width, afterGrow.Height, afterShrink.Width, afterShrink.Height));
                assert("Mode3 ScrollDown keeps title bar anchored vertically",
                    Math.Abs(afterShrink.Top - afterGrow.Top) <= 2,
                    string.Format("Top {0} -> {1}", afterGrow.Top, afterShrink.Top));
            }

            testForm.Close();
            testForm.Dispose();
            PumpEvents(100);

            // 6. Test on a freshly spawned classic Win32 / Win11 Notepad window (then close only our spawned instance)
            Process notepad = null;
            try
            {
                notepad = Process.Start("notepad.exe");
                if (notepad != null)
                {
                    IntPtr npHwnd = IntPtr.Zero;
                    for (int i = 0; i < 40; i++)
                    {
                        Thread.Sleep(100);
                        notepad.Refresh();
                        if (notepad.MainWindowHandle != IntPtr.Zero && NativeMethods.IsWindowVisible(notepad.MainWindowHandle))
                        {
                            npHwnd = notepad.MainWindowHandle;
                            break;
                        }
                    }

                    if (npHwnd != IntPtr.Zero)
                    {
                        using (MessageSinkWindow sink = new MessageSinkWindow(0, 0, null, null, null))
                        using (TitleBarEngine engine = new TitleBarEngine(sink.Handle))
                        {
                            // Ensure notepad starts restored
                            if (NativeMethods.IsZoomed(npHwnd))
                            {
                                NativeMethods.ShowWindow(npHwnd, NativeMethods.SW_RESTORE);
                                Thread.Sleep(250);
                            }

                            NativeMethods.RECT npRect;
                            NativeMethods.TryGetExtendedFrameBounds(npHwnd, out npRect);
                            NativeMethods.POINT npTitlePt = new NativeMethods.POINT();
                            npTitlePt.X = npRect.Left + Math.Min(180, npRect.Width / 2);
                            npTitlePt.Y = npRect.Top + 16;

                            IntPtr npDetected;
                            bool npHit = engine.IsPointOnTitleBar(npTitlePt, out npDetected);
                            assert("Win11 Notepad titlebar detected", npHit && npDetected == npHwnd,
                                string.Format("class={0}", NativeMethods.GetClassNameSafe(npHwnd)));

                            engine.Mode = ScrollMode.MaximizeRestoreMinimize;
                            engine.ExecuteActionDirect(npHwnd, true, npTitlePt.X, npTitlePt.Y);
                            Thread.Sleep(350);
                            assert("Win11 Notepad maximizes via WM_SYSCOMMAND", NativeMethods.IsZoomed(npHwnd), "");

                            engine.ExecuteActionDirect(npHwnd, false, npTitlePt.X, npTitlePt.Y);
                            Thread.Sleep(350);
                            assert("Win11 Notepad restores via WM_SYSCOMMAND",
                                !NativeMethods.IsZoomed(npHwnd) && !NativeMethods.IsIconic(npHwnd), "");

                            engine.ExecuteActionDirect(npHwnd, false, npTitlePt.X, npTitlePt.Y);
                            Thread.Sleep(350);
                            assert("Win11 Notepad minimizes via WM_SYSCOMMAND", NativeMethods.IsIconic(npHwnd), "");
                        }
                    }
                    else
                    {
                        log.WriteLine("[INFO] Spawned notepad exited into existing modern tab host; skipped separate Notepad PID test.");
                    }
                }
            }
            catch (Exception ex)
            {
                log.WriteLine("[INFO] Notepad test skipped: " + ex.Message);
            }
            finally
            {
                if (notepad != null)
                {
                    try
                    {
                        if (!notepad.HasExited)
                        {
                            notepad.CloseMainWindow();
                            if (!notepad.WaitForExit(1000))
                            {
                                notepad.Kill();
                            }
                        }
                    }
                    catch
                    {
                    }
                    notepad.Dispose();
                }
            }

            log.WriteLine(string.Format("SUMMARY: {0} failure(s)", failures));
            string report = log.ToString();
            if (!string.IsNullOrEmpty(reportPath))
            {
                File.WriteAllText(reportPath, report);
            }
            return failures == 0 ? 0 : 1;
        }

        private static void PumpEvents(int ms)
        {
            ulong end = NativeMethods.GetTickCount64() + (ulong)ms;
            while (NativeMethods.GetTickCount64() < end)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            NativeMethods.EnablePerMonitorDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args != null && args.Length >= 2 && string.Equals(args[0], "--gen-icon", StringComparison.OrdinalIgnoreCase))
            {
                IconFactory.SaveMultiSizeIco(args[1]);
                return 0;
            }

            if (args != null && args.Length >= 1 && string.Equals(args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
            {
                string reportPath = args.Length >= 2 ? args[1] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest_report.txt");
                return SelfTestRunner.Run(reportPath);
            }

            uint alreadyRunningMsg = NativeMethods.RegisterWindowMessage("TitleScroll_AlreadyRunning_Signal");
            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\TitleScroll_SingleInstance_Mutex", out createdNew))
            {
                if (!createdNew)
                {
                    if (alreadyRunningMsg != 0)
                    {
                        NativeMethods.PostMessage(NativeMethods.HWND_BROADCAST, alreadyRunningMsg, IntPtr.Zero, IntPtr.Zero);
                    }
                    return 0;
                }

                using (TrayApplicationContext context = new TrayApplicationContext(alreadyRunningMsg))
                {
                    Application.Run(context);
                }
            }

            return 0;
        }
    }
}
