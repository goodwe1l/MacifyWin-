using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TitleScroll
{
    internal enum ScrollMode
    {
        MaximizeRestoreMinimize = 0,
        MaximizeRestoreOnly = 1,
        ProportionalResize = 2
    }

    internal sealed class PendingScrollAction
    {
        public IntPtr RootHwnd;
        public bool ScrollUp;
        public int CursorX;
        public int CursorY;
    }

    internal sealed class TitleBarEngine : IDisposable
    {
        private const int WheelDeltaStep = 120;
        private const ulong WheelResetMs = 250;
        private const ulong StateSwitchCooldownMs = 260;
        private const ulong RestoreToMinimizeGraceMs = 650;
        private const ulong ProportionalCooldownMs = 65;
        private const uint HitTestTimeoutMs = 35;

        private static readonly HashSet<string> ExcludedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman",
            "WorkerW",
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland",
            "Windows.UI.Core.CoreWindow",
            "MultitaskingViewFrame",
            "XamlExplorerHostIslandWindow",
            "TaskListThumbnailWnd",
            "#32768",
            "tooltips_class32",
            "SysShadow",
            "ForegroundStaging"
        };

        private readonly IntPtr _notifyHwnd;
        private readonly NativeMethods.LowLevelMouseProc _hookProc;
        private readonly ConcurrentQueue<PendingScrollAction> _actionQueue;

        private IntPtr _hookHandle;
        private bool _disposed;

        // Settings
        private volatile bool _enabled;
        private volatile int _mode;
        private volatile bool _topStripFallback;
        private volatile bool _bringToFront;
        private volatile bool _invertScroll;

        // Hook-thread wheel accumulation and debounce state
        private IntPtr _lastWheelHwnd;
        private int _accumulatedDelta;
        private ulong _lastWheelTick;
        private ulong _lastActionTick;
        private IntPtr _lastRestoreHwnd;
        private ulong _lastRestoreTick;

        public TitleBarEngine(IntPtr notifyHwnd)
        {
            _notifyHwnd = notifyHwnd;
            _hookProc = new NativeMethods.LowLevelMouseProc(HookCallback);
            _actionQueue = new ConcurrentQueue<PendingScrollAction>();

            _enabled = true;
            _mode = (int)ScrollMode.MaximizeRestoreMinimize;
            _topStripFallback = true;
            _bringToFront = false;
            _invertScroll = false;
        }

        public bool Enabled
        {
            get { return _enabled; }
            set { _enabled = value; }
        }

        public ScrollMode Mode
        {
            get { return (ScrollMode)_mode; }
            set { _mode = (int)value; }
        }

        public bool TopStripFallback
        {
            get { return _topStripFallback; }
            set { _topStripFallback = value; }
        }

        public bool BringToFront
        {
            get { return _bringToFront; }
            set { _bringToFront = value; }
        }

        public bool InvertScroll
        {
            get { return _invertScroll; }
            set { _invertScroll = value; }
        }

        public bool IsHookInstalled
        {
            get { return _hookHandle != IntPtr.Zero; }
        }

        public void InstallHook()
        {
            if (_hookHandle != IntPtr.Zero)
            {
                return;
            }

            IntPtr moduleHandle = NativeMethods.GetModuleHandle(null);
            _hookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _hookProc, moduleHandle, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "安装全局鼠标钩子失败 (WH_MOUSE_LL)");
            }
        }

        public void ReinstallHook()
        {
            UninstallHook();
            InstallHook();
        }

        public void UninstallHook()
        {
            if (_hookHandle != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
        }

        public void ProcessPendingActions()
        {
            PendingScrollAction action;
            while (_actionQueue.TryDequeue(out action))
            {
                ExecuteAction(action);
            }
        }

        public bool IsPointOnTitleBar(NativeMethods.POINT pt, out IntPtr rootHwnd)
        {
            rootHwnd = IntPtr.Zero;

            IntPtr rawHwnd = NativeMethods.WindowFromPoint(pt);
            if (rawHwnd == IntPtr.Zero)
            {
                return false;
            }

            IntPtr root = NativeMethods.GetAncestor(rawHwnd, NativeMethods.GA_ROOT);
            if (root == IntPtr.Zero)
            {
                root = rawHwnd;
            }

            if (!IsEligibleTargetWindow(root))
            {
                return false;
            }

            long style = NativeMethods.GetWindowLongPtrCompat(root, NativeMethods.GWL_STYLE);
            NativeMethods.RECT visRect;
            if (!NativeMethods.TryGetExtendedFrameBounds(root, out visRect))
            {
                return false;
            }

            NativeMethods.MONITORINFO mi = new NativeMethods.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO));
            IntPtr hMon = NativeMethods.MonitorFromWindow(root, NativeMethods.MONITOR_DEFAULTTONEAREST);
            bool hasMonitor = hMon != IntPtr.Zero && NativeMethods.GetMonitorInfo(hMon, ref mi);

            bool isZoomed = NativeMethods.IsZoomed(root);
            bool coversFullMonitor = hasMonitor &&
                visRect.Left <= mi.rcMonitor.Left &&
                visRect.Top <= mi.rcMonitor.Top &&
                visRect.Right >= mi.rcMonitor.Right &&
                visRect.Bottom >= mi.rcMonitor.Bottom;

            // Skip borderless fullscreen apps/games/videos
            if (!isZoomed && coversFullMonitor && (style & NativeMethods.WS_CAPTION) != NativeMethods.WS_CAPTION)
            {
                return false;
            }

            IntPtr lParam = NativeMethods.MakeLParam(pt.X, pt.Y);

            // 1. Primary hit-test on root window (works for standard Win32, Chrome, Edge, VS Code, Electron, Explorer, JetBrains)
            IntPtr hitResult;
            if (TryHitTest(root, lParam, out hitResult) && IsTitleBarHitCode(hitResult))
            {
                rootHwnd = root;
                return true;
            }

            // 2. Hit-test on child window if different (e.g., UWP ApplicationFrameTitleBarWindow)
            if (rawHwnd != root)
            {
                IntPtr childHitResult;
                if (TryHitTest(rawHwnd, lParam, out childHitResult) && IsTitleBarHitCode(childHitResult))
                {
                    rootHwnd = root;
                    return true;
                }

                string rawClass = NativeMethods.GetClassNameSafe(rawHwnd);
                if (string.Equals(rawClass, "ApplicationFrameTitleBarWindow", StringComparison.OrdinalIgnoreCase))
                {
                    rootHwnd = root;
                    return true;
                }
            }

            // 3. Optional top-strip fallback for full tab bars (Chrome/Edge/Explorer) & custom headers (JetBrains/VS Code)
            if (_topStripFallback)
            {
                if (!isZoomed && coversFullMonitor)
                {
                    return false;
                }

                bool hasWindowChrome = (style & (NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME)) != 0;
                if (!hasWindowChrome)
                {
                    return false;
                }

                uint dpi = NativeMethods.GetWindowDpiSafe(root);
                int stripHeight = (int)Math.Round(36.0 * dpi / 96.0);

                int topEdge = visRect.Top;
                if (isZoomed && hasMonitor && topEdge < mi.rcWork.Top)
                {
                    topEdge = mi.rcWork.Top;
                }

                if (pt.X >= visRect.Left && pt.X <= visRect.Right &&
                    pt.Y >= topEdge && pt.Y < topEdge + stripHeight)
                {
                    rootHwnd = root;
                    return true;
                }
            }

            return false;
        }

        public bool ExecuteActionDirect(IntPtr rootHwnd, bool scrollUp, int cursorX, int cursorY)
        {
            ulong now = NativeMethods.GetTickCount64();
            bool wasZoomed = NativeMethods.IsZoomed(rootHwnd);
            if (!scrollUp && wasZoomed && Mode == ScrollMode.MaximizeRestoreMinimize)
            {
                _lastRestoreHwnd = rootHwnd;
                _lastRestoreTick = now;
            }
            else if (scrollUp)
            {
                _lastRestoreHwnd = IntPtr.Zero;
            }

            PendingScrollAction action = new PendingScrollAction();
            action.RootHwnd = rootHwnd;
            action.ScrollUp = scrollUp;
            action.CursorX = cursorX;
            action.CursorY = cursorY;
            return ExecuteAction(action);
        }

        public void SimulateTitleBarWheelForTest(IntPtr rootHwnd, int delta, int cursorX, int cursorY)
        {
            NativeMethods.POINT pt = new NativeMethods.POINT();
            pt.X = cursorX;
            pt.Y = cursorY;
            HandleTitleBarWheel(rootHwnd, delta, pt);
            ProcessPendingActions();
        }

        public void ResetRestoreGuard()
        {
            _lastRestoreHwnd = IntPtr.Zero;
            _lastRestoreTick = 0;
            _lastActionTick = 0;
            _accumulatedDelta = 0;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam == (IntPtr)NativeMethods.WM_MOUSEWHEEL && _enabled)
            {
                // Do not interfere when user holds Ctrl, Alt, or Shift
                if (!NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL) &&
                    !NativeMethods.IsKeyDown(NativeMethods.VK_MENU) &&
                    !NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT))
                {
                    NativeMethods.MSLLHOOKSTRUCT hookStruct =
                        (NativeMethods.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.MSLLHOOKSTRUCT));

                    IntPtr rootHwnd;
                    if (IsPointOnTitleBar(hookStruct.pt, out rootHwnd))
                    {
                        short rawDelta = unchecked((short)((hookStruct.mouseData >> 16) & 0xFFFF));
                        if (rawDelta != 0)
                        {
                            int delta = _invertScroll ? -rawDelta : rawDelta;
                            HandleTitleBarWheel(rootHwnd, delta, hookStruct.pt);
                            // Consume the wheel event so underlying titlebar/content does not jitter
                            return (IntPtr)1;
                        }
                    }
                }
            }

            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private void HandleTitleBarWheel(IntPtr rootHwnd, int delta, NativeMethods.POINT pt)
        {
            ulong now = NativeMethods.GetTickCount64();

            // Reset accumulator on window change, pause, or direction reversal
            if (rootHwnd != _lastWheelHwnd ||
                (now - _lastWheelTick) > WheelResetMs ||
                (_accumulatedDelta > 0 && delta < 0) ||
                (_accumulatedDelta < 0 && delta > 0))
            {
                _accumulatedDelta = 0;
            }

            _lastWheelHwnd = rootHwnd;
            _lastWheelTick = now;
            _accumulatedDelta += delta;

            if (Math.Abs(_accumulatedDelta) < WheelDeltaStep)
            {
                return;
            }

            bool scrollUp = _accumulatedDelta > 0;
            ScrollMode currentMode = Mode;
            ulong cooldown = (currentMode == ScrollMode.ProportionalResize)
                ? ProportionalCooldownMs
                : StateSwitchCooldownMs;

            if ((now - _lastActionTick) < cooldown)
            {
                _accumulatedDelta = 0;
                return;
            }

            // Prevent vigorous downward scroll from restoring AND immediately minimizing
            if (!scrollUp &&
                currentMode == ScrollMode.MaximizeRestoreMinimize &&
                rootHwnd == _lastRestoreHwnd &&
                (now - _lastRestoreTick) < RestoreToMinimizeGraceMs)
            {
                _accumulatedDelta = 0;
                return;
            }

            _accumulatedDelta = 0;
            _lastActionTick = now;

            if (!scrollUp && currentMode == ScrollMode.MaximizeRestoreMinimize && NativeMethods.IsZoomed(rootHwnd))
            {
                _lastRestoreHwnd = rootHwnd;
                _lastRestoreTick = now;
            }
            else if (scrollUp)
            {
                _lastRestoreHwnd = IntPtr.Zero;
            }

            PendingScrollAction action = new PendingScrollAction();
            action.RootHwnd = rootHwnd;
            action.ScrollUp = scrollUp;
            action.CursorX = pt.X;
            action.CursorY = pt.Y;

            _actionQueue.Enqueue(action);
            if (_notifyHwnd != IntPtr.Zero)
            {
                NativeMethods.PostMessage(_notifyHwnd, NativeMethods.WM_APP_ACTION, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private bool ExecuteAction(PendingScrollAction action)
        {
            if (action == null || action.RootHwnd == IntPtr.Zero || !NativeMethods.IsWindow(action.RootHwnd))
            {
                return false;
            }

            IntPtr hwnd = action.RootHwnd;
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
            {
                return false;
            }

            ScrollMode currentMode = Mode;
            switch (currentMode)
            {
                case ScrollMode.MaximizeRestoreMinimize:
                    return ExecuteMaximizeRestoreMinimize(hwnd, action.ScrollUp, true);

                case ScrollMode.MaximizeRestoreOnly:
                    return ExecuteMaximizeRestoreMinimize(hwnd, action.ScrollUp, false);

                case ScrollMode.ProportionalResize:
                    return ExecuteProportionalResize(hwnd, action.ScrollUp, action.CursorX);

                default:
                    return false;
            }
        }

        private bool ExecuteMaximizeRestoreMinimize(IntPtr hwnd, bool scrollUp, bool allowMinimize)
        {
            long style = NativeMethods.GetWindowLongPtrCompat(hwnd, NativeMethods.GWL_STYLE);
            bool isZoomed = NativeMethods.IsZoomed(hwnd);

            if (scrollUp)
            {
                if (isZoomed)
                {
                    return false;
                }
                if ((style & NativeMethods.WS_MAXIMIZEBOX) == 0)
                {
                    return false;
                }
                if (_bringToFront)
                {
                    NativeMethods.SetForegroundWindow(hwnd);
                }
                return NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_MAXIMIZE, IntPtr.Zero);
            }
            else
            {
                if (isZoomed)
                {
                    if (_bringToFront)
                    {
                        NativeMethods.SetForegroundWindow(hwnd);
                    }
                    return NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_RESTORE, IntPtr.Zero);
                }

                if (!allowMinimize)
                {
                    return false;
                }

                if ((style & NativeMethods.WS_MINIMIZEBOX) == 0)
                {
                    return false;
                }

                return NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_MINIMIZE, IntPtr.Zero);
            }
        }

        private bool ExecuteProportionalResize(IntPtr hwnd, bool enlarge, int cursorX)
        {
            long style = NativeMethods.GetWindowLongPtrCompat(hwnd, NativeMethods.GWL_STYLE);
            if ((style & NativeMethods.WS_THICKFRAME) == 0)
            {
                // Window is not resizable; fallback gracefully to maximize/restore if supported
                return ExecuteMaximizeRestoreMinimize(hwnd, enlarge, false);
            }

            IntPtr hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            NativeMethods.MONITORINFO mi = new NativeMethods.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO));
            if (hMon == IntPtr.Zero || !NativeMethods.GetMonitorInfo(hMon, ref mi))
            {
                return false;
            }

            NativeMethods.RECT work = mi.rcWork;
            int workW = work.Width;
            int workH = work.Height;
            if (workW <= 0 || workH <= 0)
            {
                return false;
            }

            uint dpi = NativeMethods.GetWindowDpiSafe(hwnd);
            double scale = dpi / 96.0;
            int minW = (int)Math.Round(360.0 * scale);
            int minH = (int)Math.Round(220.0 * scale);
            int cursorMargin = (int)Math.Round(28.0 * scale);

            if (enlarge)
            {
                if (NativeMethods.IsZoomed(hwnd))
                {
                    return false;
                }

                NativeMethods.RECT winRect;
                NativeMethods.RECT visRect;
                if (!NativeMethods.GetWindowRect(hwnd, out winRect) ||
                    !NativeMethods.TryGetExtendedFrameBounds(hwnd, out visRect))
                {
                    return false;
                }

                int padLeft = Clamp(visRect.Left - winRect.Left, 0, 32);
                int padTop = Clamp(visRect.Top - winRect.Top, 0, 32);
                int padRight = Clamp(winRect.Right - visRect.Right, 0, 32);
                int padBottom = Clamp(winRect.Bottom - visRect.Bottom, 0, 32);

                int stepW = (int)Math.Round(60.0 * scale);
                int stepH = (int)Math.Round(40.0 * scale);
                int newVisW = Math.Min(workW, Math.Max((int)Math.Round(visRect.Width * 1.12), visRect.Width + stepW));
                int newVisH = Math.Min(workH, Math.Max((int)Math.Round(visRect.Height * 1.12), visRect.Height + stepH));

                if (newVisW >= (int)(workW * 0.96) && newVisH >= (int)(workH * 0.96) &&
                    (style & NativeMethods.WS_MAXIMIZEBOX) != 0)
                {
                    if (_bringToFront)
                    {
                        NativeMethods.SetForegroundWindow(hwnd);
                    }
                    return NativeMethods.PostMessage(hwnd, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_MAXIMIZE, IntPtr.Zero);
                }

                // Anchor top edge so the title bar remains right under the mouse cursor
                int newVisTop = visRect.Top;
                if (newVisTop + newVisH > work.Bottom)
                {
                    newVisTop = work.Bottom - newVisH;
                }
                if (newVisTop < work.Top)
                {
                    newVisTop = work.Top;
                }

                int centerX = visRect.Left + visRect.Width / 2;
                int newVisLeft = centerX - newVisW / 2;
                newVisLeft = KeepCursorInHorizontalSpan(newVisLeft, newVisW, cursorX, cursorMargin);
                newVisLeft = Clamp(newVisLeft, work.Left, work.Right - newVisW);

                return ApplyVisibleWindowRect(hwnd, newVisLeft, newVisTop, newVisW, newVisH, padLeft, padTop, padRight, padBottom);
            }
            else
            {
                if (NativeMethods.IsZoomed(hwnd))
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);

                    NativeMethods.RECT restoredWin;
                    NativeMethods.RECT restoredVis;
                    if (NativeMethods.GetWindowRect(hwnd, out restoredWin) &&
                        NativeMethods.TryGetExtendedFrameBounds(hwnd, out restoredVis))
                    {
                        // If restored size is still nearly full work area, shrink it noticeably right away
                        if (restoredVis.Width >= (int)(workW * 0.92) && restoredVis.Height >= (int)(workH * 0.92))
                        {
                            int padLeft = Clamp(restoredVis.Left - restoredWin.Left, 0, 32);
                            int padTop = Clamp(restoredVis.Top - restoredWin.Top, 0, 32);
                            int padRight = Clamp(restoredWin.Right - restoredVis.Right, 0, 32);
                            int padBottom = Clamp(restoredWin.Bottom - restoredVis.Bottom, 0, 32);

                            int targetW = Math.Max(minW, (int)Math.Round(workW * 0.84));
                            int targetH = Math.Max(minH, (int)Math.Round(workH * 0.84));
                            int targetTop = work.Top;
                            int targetLeft = work.Left + (workW - targetW) / 2;
                            targetLeft = KeepCursorInHorizontalSpan(targetLeft, targetW, cursorX, cursorMargin);
                            targetLeft = Clamp(targetLeft, work.Left, work.Right - targetW);

                            ApplyVisibleWindowRect(hwnd, targetLeft, targetTop, targetW, targetH, padLeft, padTop, padRight, padBottom);
                        }
                    }

                    if (_bringToFront)
                    {
                        NativeMethods.SetForegroundWindow(hwnd);
                    }
                    return true;
                }

                NativeMethods.RECT curWin;
                NativeMethods.RECT curVis;
                if (!NativeMethods.GetWindowRect(hwnd, out curWin) ||
                    !NativeMethods.TryGetExtendedFrameBounds(hwnd, out curVis))
                {
                    return false;
                }

                int pLeft = Clamp(curVis.Left - curWin.Left, 0, 32);
                int pTop = Clamp(curVis.Top - curWin.Top, 0, 32);
                int pRight = Clamp(curWin.Right - curVis.Right, 0, 32);
                int pBottom = Clamp(curWin.Bottom - curVis.Bottom, 0, 32);

                int effectiveMinW = Math.Min(minW, curVis.Width);
                int effectiveMinH = Math.Min(minH, curVis.Height);
                int shrinkStepW = (int)Math.Round(50.0 * scale);
                int shrinkStepH = (int)Math.Round(35.0 * scale);
                int shrinkW = Math.Max(effectiveMinW, Math.Min((int)Math.Round(curVis.Width / 1.12), curVis.Width - shrinkStepW));
                int shrinkH = Math.Max(effectiveMinH, Math.Min((int)Math.Round(curVis.Height / 1.12), curVis.Height - shrinkStepH));

                // Anchor top edge so the title bar stays under the cursor while shrinking repeatedly
                int shrinkTop = Clamp(curVis.Top, work.Top, Math.Max(work.Top, work.Bottom - shrinkH));
                int curCenterX = curVis.Left + curVis.Width / 2;
                int shrinkLeft = curCenterX - shrinkW / 2;
                shrinkLeft = KeepCursorInHorizontalSpan(shrinkLeft, shrinkW, cursorX, cursorMargin);
                shrinkLeft = Clamp(shrinkLeft, work.Left, Math.Max(work.Left, work.Right - shrinkW));

                return ApplyVisibleWindowRect(hwnd, shrinkLeft, shrinkTop, shrinkW, shrinkH, pLeft, pTop, pRight, pBottom);
            }
        }

        private bool ApplyVisibleWindowRect(
            IntPtr hwnd,
            int visLeft,
            int visTop,
            int visW,
            int visH,
            int padLeft,
            int padTop,
            int padRight,
            int padBottom)
        {
            uint flags = NativeMethods.SWP_NOZORDER;
            if (!_bringToFront)
            {
                flags |= NativeMethods.SWP_NOACTIVATE;
            }
            else
            {
                NativeMethods.SetForegroundWindow(hwnd);
            }

            return NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                visLeft - padLeft,
                visTop - padTop,
                visW + padLeft + padRight,
                visH + padTop + padBottom,
                flags);
        }

        private bool IsEligibleTargetWindow(IntPtr rootHwnd)
        {
            if (rootHwnd == IntPtr.Zero || !NativeMethods.IsWindow(rootHwnd))
            {
                return false;
            }

            if (!NativeMethods.IsWindowVisible(rootHwnd) || NativeMethods.IsIconic(rootHwnd))
            {
                return false;
            }

            if (NativeMethods.IsWindowCloaked(rootHwnd))
            {
                return false;
            }

            string className = NativeMethods.GetClassNameSafe(rootHwnd);
            if (string.IsNullOrEmpty(className) || ExcludedClasses.Contains(className))
            {
                return false;
            }

            long style = NativeMethods.GetWindowLongPtrCompat(rootHwnd, NativeMethods.GWL_STYLE);
            long exStyle = NativeMethods.GetWindowLongPtrCompat(rootHwnd, NativeMethods.GWL_EXSTYLE);

            if ((style & NativeMethods.WS_CHILD) != 0)
            {
                return false;
            }

            if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0)
            {
                return false;
            }

            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0 &&
                (style & NativeMethods.WS_MAXIMIZEBOX) == 0 &&
                (style & NativeMethods.WS_THICKFRAME) == 0)
            {
                return false;
            }

            // Must be a manageable window with at least maximize, minimize, or resize capability
            if ((style & (NativeMethods.WS_MAXIMIZEBOX | NativeMethods.WS_MINIMIZEBOX | NativeMethods.WS_THICKFRAME)) == 0)
            {
                return false;
            }

            return true;
        }

        private static bool TryHitTest(IntPtr hwnd, IntPtr lParam, out IntPtr result)
        {
            result = IntPtr.Zero;
            IntPtr sendOk = NativeMethods.SendMessageTimeout(
                hwnd,
                NativeMethods.WM_NCHITTEST,
                IntPtr.Zero,
                lParam,
                NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_BLOCK,
                HitTestTimeoutMs,
                out result);

            return sendOk != IntPtr.Zero;
        }

        private static bool IsTitleBarHitCode(IntPtr hitResult)
        {
            int code = unchecked((int)hitResult.ToInt64());
            return code == NativeMethods.HTCAPTION ||
                   code == NativeMethods.HTSYSMENU ||
                   code == NativeMethods.HTMINBUTTON ||
                   code == NativeMethods.HTMAXBUTTON ||
                   code == NativeMethods.HTCLOSE ||
                   code == NativeMethods.HTHELP;
        }

        private static int KeepCursorInHorizontalSpan(int left, int width, int cursorX, int margin)
        {
            if (cursorX == int.MinValue)
            {
                return left;
            }
            int effectiveMargin = Math.Min(margin, Math.Max(8, width / 4));
            if (cursorX < left + effectiveMargin)
            {
                left = cursorX - effectiveMargin;
            }
            else if (cursorX > left + width - effectiveMargin)
            {
                left = cursorX - width + effectiveMargin;
            }
            return left;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (max < min)
            {
                return min;
            }
            if (value < min)
            {
                return min;
            }
            if (value > max)
            {
                return max;
            }
            return value;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                UninstallHook();
            }
        }
    }
}
