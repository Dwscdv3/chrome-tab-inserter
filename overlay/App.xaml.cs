using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace ChromeTabInserter;

public partial class App : System.Windows.Application
{
    private const int HideGraceMs = 150;
    private const int PostScrollRefreshDelayMs = 260;
    private const int TabsChangedDebounceMs = 350;
    private const double ScrollRescanThresholdPx = 220.0;

    private Mutex? _singleInstanceMutex;
    private BridgeServer? _bridge;
    private ChromeUiaTracker? _tracker;
    private OverlayWindow? _overlay;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _postScrollTimer;
    private DispatcherTimer? _tabsChangedTimer;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _statusItem;
    private WinForms.ToolStripMenuItem? _toggleItem;

    private IntPtr _mouseHook = IntPtr.Zero;
    private NativeMethods.LowLevelMouseProc? _mouseHookProc;

    private bool _enabled = true;
    private IntPtr _lastCheckedFgHwnd = IntPtr.Zero;
    private bool _lastCheckedFgIsChrome;
    private IntPtr _lastChromeHwnd = IntPtr.Zero;
    private DateTime _lastRefreshTriggerUtc = DateTime.MinValue;
    private DateTime _lastScrollWheelUtc = DateTime.MinValue;
    private DateTime _lastScrollSyncDispatchUtc = DateTime.MinValue;
    private DateTime _lastLayoutCheckUtc = DateTime.MinValue;
    private GapTarget? _activeGap;
    private DateTime _outsideSinceUtc = DateTime.MinValue;
    private DateTime _suppressUntilUtc = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "ChromeTabInserter_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _bridge = new BridgeServer();
        _bridge.ClientCountChanged += OnBridgeClientCountChanged;
        _bridge.TabsChangedReceived += OnExtensionTabsChanged;
        _bridge.Start();

        _tracker = new ChromeUiaTracker();

        _overlay = new OverlayWindow();
        _overlay.InsertRequested += OnOverlayInsertRequested;

        SetupTrayIcon();
        InstallMouseHook();

        _postScrollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(PostScrollRefreshDelayMs)
        };
        _postScrollTimer.Tick += OnPostScrollTimerTick;

        _tabsChangedTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(TabsChangedDebounceMs)
        };
        _tabsChangedTimer.Tick += OnTabsChangedTimerTick;

        _pollTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();
    }

    private void SetupTrayIcon()
    {
        _statusItem = new WinForms.ToolStripMenuItem("Chrome 扩展：等待连接...") { Enabled = false };
        _toggleItem = new WinForms.ToolStripMenuItem("已启用（点击暂停）");
        _toggleItem.Click += (_, _) => ToggleEnabled();

        var refreshItem = new WinForms.ToolStripMenuItem("立即刷新标签栏缓存");
        refreshItem.Click += (_, _) =>
        {
            if (_lastChromeHwnd != IntPtr.Zero)
            {
                _tracker?.RequestRefresh(_lastChromeHwnd, forceRescanStrip: true);
            }
        };

        var exitItem = new WinForms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Shutdown();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(refreshItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = CreateTrayIcon(),
            Text = "Chrome Tab Inserter (等待扩展连接)",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ToggleEnabled();
    }

    private void ToggleEnabled()
    {
        _enabled = !_enabled;
        if (_toggleItem != null)
        {
            _toggleItem.Text = _enabled ? "已启用（点击暂停）" : "已暂停（点击启用）";
        }
        if (!_enabled)
        {
            HideActiveGap();
        }
    }

    private void OnBridgeClientCountChanged(int count)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool connected = count > 0;
            if (_statusItem != null)
            {
                _statusItem.Text = connected
                    ? $"Chrome 扩展：已连接 ({count})"
                    : "Chrome 扩展：未连接（请加载 extension）";
            }
            if (_trayIcon != null)
            {
                _trayIcon.Text = connected
                    ? "Chrome Tab Inserter (已连接)"
                    : "Chrome Tab Inserter (等待扩展连接)";
            }
        });
    }

    private void OnExtensionTabsChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_lastChromeHwnd == IntPtr.Zero || _tabsChangedTimer == null) return;
            _tabsChangedTimer.Stop();
            _tabsChangedTimer.Start();
        });
    }

    private void OnTabsChangedTimerTick(object? sender, EventArgs e)
    {
        _tabsChangedTimer?.Stop();
        if (_lastChromeHwnd != IntPtr.Zero)
        {
            _tracker?.RequestRefresh(_lastChromeHwnd);
        }
    }

    private void OnPostScrollTimerTick(object? sender, EventArgs e)
    {
        _postScrollTimer?.Stop();
        TabStripSnapshot? snap = _tracker?.CurrentSnapshot;
        if (snap == null || snap.Hwnd != _lastChromeHwnd) return;

        // First do one final <1ms scroll offset sync; only rescan viewport if scrolled far past buffer
        _tracker?.RequestScrollSyncAsync();
        if (Math.Abs(snap.CurrentScrollDeltaY) >= ScrollRescanThresholdPx)
        {
            ScheduleThrottledRefresh(snap.Hwnd, minIntervalMs: 300);
        }
    }

    private async void OnOverlayInsertRequested(GapTarget target, bool activate)
    {
        HideActiveGap();
        _suppressUntilUtc = DateTime.UtcNow.AddMilliseconds(350);

        if (_bridge == null) return;

        bool sent = await _bridge.SendInsertTabAsync(
            target.WindowTitle,
            target.BeforeTitle,
            target.AfterTitle,
            target.Prev2Title,
            target.Next2Title,
            activate);

        if (!sent && _trayIcon != null)
        {
            _trayIcon.ShowBalloonTip(
                2500,
                "Chrome Tab Inserter",
                "未连接到 Chrome 伴侣扩展，请在 chrome://extensions 中加载 extension 目录。",
                WinForms.ToolTipIcon.Warning);
        }
        // Note: when sent == true, the extension's chrome.tabs.onCreated listener fires tabs_changed automatically
    }

    private void InstallMouseHook()
    {
        _mouseHookProc = MouseHookCallback;
        using var curProc = System.Diagnostics.Process.GetCurrentProcess();
        using var curMod = curProc.MainModule;
        IntPtr modHandle = NativeMethods.GetModuleHandle(curMod?.ModuleName);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseHookProc, modHandle, 0);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _enabled)
        {
            int msg = wParam.ToInt32();
            if (msg == NativeMethods.WM_MOUSEWHEEL || msg == NativeMethods.WM_MOUSEHWHEEL)
            {
                TabStripSnapshot? snap = _tracker?.CurrentSnapshot;
                if (snap != null && NativeMethods.GetCursorPos(out var pt))
                {
                    if (GapDetector.IsPointNearTabStrip(snap, pt.X, pt.Y, margin: 12))
                    {
                        _lastScrollWheelUtc = DateTime.UtcNow;
                        Dispatcher.BeginInvoke(() =>
                        {
                            HideActiveGap();
                            _tracker?.RequestScrollSyncAsync();
                            _postScrollTimer?.Stop();
                            _postScrollTimer?.Start();
                        });
                    }
                }
            }
            else if (msg == NativeMethods.WM_LBUTTONUP)
            {
                TabStripSnapshot? snap = _tracker?.CurrentSnapshot;
                if (snap != null && snap.Hwnd == _lastChromeHwnd && NativeMethods.GetCursorPos(out var pt))
                {
                    if (GapDetector.IsPointNearTabStrip(snap, pt.X, pt.Y, margin: 4))
                    {
                        // Clicked inside tab strip (e.g. toggling TabGroup or dragging tabs)
                        Dispatcher.BeginInvoke(() =>
                        {
                            _tabsChangedTimer?.Stop();
                            _tabsChangedTimer?.Start();
                        });
                    }
                    else
                    {
                        // Might have dragged the vertical tab bar resize handle or clicked the collapse/expand button.
                        // Run <1ms single-property StripRect check; only scans if StripRect actually changed!
                        _tracker?.CheckStripLayoutAsync(snap.Hwnd);
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void ScheduleThrottledRefresh(IntPtr hwnd, int minIntervalMs)
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastRefreshTriggerUtc).TotalMilliseconds < minIntervalMs) return;
        _lastRefreshTriggerUtc = now;
        _tracker?.RequestRefresh(hwnd);
    }

    private bool IsForegroundChrome(IntPtr fg)
    {
        if (fg == IntPtr.Zero) return false;
        if (fg != _lastCheckedFgHwnd)
        {
            _lastCheckedFgHwnd = fg;
            _lastCheckedFgIsChrome = NativeMethods.IsChromeMainWindow(fg);
        }
        return _lastCheckedFgIsChrome;
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (!_enabled || _tracker == null || _overlay == null)
        {
            HideActiveGap();
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (now < _suppressUntilUtc)
        {
            return;
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (!IsForegroundChrome(fg))
        {
            HideActiveGap();
            return;
        }

        bool windowChanged = fg != _lastChromeHwnd;
        if (windowChanged)
        {
            _lastChromeHwnd = fg;
            HideActiveGap();
            _tracker.RequestRefresh(fg, forceRescanStrip: true);
            _lastRefreshTriggerUtc = now;
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        TabStripSnapshot? snap = _tracker.CurrentSnapshot;
        if (snap == null || snap.Hwnd != fg)
        {
            ScheduleThrottledRefresh(fg, minIntervalMs: 600);
            return;
        }

        // Only refresh if Chrome window actually moved or resized
        if (NativeMethods.GetWindowRect(fg, out var liveRect))
        {
            if (Math.Abs(liveRect.Left - snap.WindowRect.Left) > 2 ||
                Math.Abs(liveRect.Top - snap.WindowRect.Top) > 2 ||
                Math.Abs(liveRect.Width - snap.WindowRect.Width) > 2 ||
                Math.Abs(liveRect.Height - snap.WindowRect.Height) > 2)
            {
                HideActiveGap();
                ScheduleThrottledRefresh(fg, minIntervalMs: 350);
                return;
            }
        }

        // Periodic lightweight (<1ms) single-property check of TabStrip bounds to detect dynamic
        // width resizing, collapse/expand, or horizontal<->vertical switching without scanning tabs.
        if ((now - _lastLayoutCheckUtc).TotalMilliseconds >= 350)
        {
            _lastLayoutCheckUtc = now;
            _tracker.CheckStripLayoutAsync(fg);
        }

        // Only sync smooth scroll animation offset briefly after a real wheel scroll inside the tab strip
        if (snap.IsVertical && (now - _lastScrollWheelUtc).TotalMilliseconds < 650)
        {
            if ((now - _lastScrollSyncDispatchUtc).TotalMilliseconds >= 50)
            {
                _lastScrollSyncDispatchUtc = now;
                _tracker.RequestScrollSyncAsync();
            }
        }

        // Keep (+) button rock-solid while hovered
        if (_activeGap != null && (GapDetector.IsPointOnButton(_activeGap, cursor.X, cursor.Y) || _overlay.IsHoveringButton))
        {
            _outsideSinceUtc = DateTime.MinValue;
            return;
        }

        // Hide guide line while user is holding left mouse button (e.g. dragging tabs to reorder)
        if (NativeMethods.IsLeftButtonDown())
        {
            HideActiveGap();
            return;
        }

        // Pure in-memory hit test (<0.01ms, zero UIA calls!)
        GapTarget? hitGap = GapDetector.FindGapAtPoint(snap, cursor.X, cursor.Y);
        if (hitGap != null)
        {
            _outsideSinceUtc = DateTime.MinValue;
            if (_activeGap == null || !AreGapsEquivalent(_activeGap, hitGap))
            {
                _activeGap = hitGap;
                _overlay.ShowForGap(hitGap, (_bridge?.ConnectedClientCount ?? 0) > 0);
            }
            return;
        }

        // Keep active gap alive while cursor moves along the guide corridor toward (+)
        if (_activeGap != null)
        {
            if (GapDetector.IsPointInSafeCorridor(_activeGap, cursor.X, cursor.Y))
            {
                _outsideSinceUtc = DateTime.MinValue;
                return;
            }

            if (_outsideSinceUtc == DateTime.MinValue)
            {
                _outsideSinceUtc = now;
            }
            else if ((now - _outsideSinceUtc).TotalMilliseconds >= HideGraceMs)
            {
                HideActiveGap();
            }
        }
    }

    private static bool AreGapsEquivalent(GapTarget a, GapTarget b) =>
        a.Key == b.Key &&
        Math.Abs(a.SeamCoord - b.SeamCoord) < 1.0 &&
        Math.Abs(a.ButtonCenter.X - b.ButtonCenter.X) < 1.0 &&
        Math.Abs(a.ButtonCenter.Y - b.ButtonCenter.Y) < 1.0;

    private void HideActiveGap()
    {
        _activeGap = null;
        _outsideSinceUtc = DateTime.MinValue;
        _overlay?.HideOverlay();
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 37, 99, 235));
            g.FillEllipse(bgBrush, 2, 2, 28, 28);

            using var pen = new Pen(Color.White, 3.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(pen, 16, 9, 16, 23);
            g.DrawLine(pen, 9, 16, 23, 16);
        }

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pollTimer?.Stop();
        _postScrollTimer?.Stop();
        _tabsChangedTimer?.Stop();
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _overlay?.Close();
        _tracker?.Dispose();
        _bridge?.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
