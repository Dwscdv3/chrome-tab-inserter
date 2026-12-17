using System.Runtime.InteropServices;
using System.Windows;

namespace ChromeTabInserter;

internal sealed record TabItemInfo(
    double Left,
    double Top,
    double Right,
    double Bottom,
    string Name,
    string ClassName,
    bool IsInScrollContainer)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;

    public TabItemInfo WithOffsetY(double deltaY) =>
        Math.Abs(deltaY) < 0.01
            ? this
            : this with { Top = Top + deltaY, Bottom = Bottom + deltaY };
}

internal sealed class TabStripSnapshot
{
    public required IntPtr Hwnd { get; init; }
    public required string WindowTitle { get; init; }
    public required Rect WindowRect { get; init; }
    public required Rect StripRect { get; init; }
    public required bool IsVertical { get; init; }
    public required bool ButtonOnRight { get; init; }
    public required IReadOnlyList<TabItemInfo> Tabs { get; init; }
    public required DateTime CapturedAtUtc { get; init; }
    internal Uia3Interop.IUIAutomationElement? ScrollContainer { get; init; }
    public double ScrollContainerTopAtCapture { get; init; }

    public volatile int ScrollDeltaYPx;
    public double CurrentScrollDeltaY => ScrollDeltaYPx;
}

internal static class Uia3Interop
{
    public const int TreeScope_Element = 1;
    public const int TreeScope_Children = 2;

    public const int UIA_BoundingRectanglePropertyId = 30001;
    public const int UIA_ControlTypePropertyId = 30003;
    public const int UIA_NamePropertyId = 30005;
    public const int UIA_ClassNamePropertyId = 30012;

    public const int UIA_TabControlTypeId = 50018;
    public const int UIA_TabItemControlTypeId = 50019;

    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
    public class CUIAutomation { }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        void ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
        void ElementFromPoint();
        void GetFocusedElement();
        void GetRootElementBuildCache();
        void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache();
        void GetFocusedElementBuildCache();
        void CreateTreeWalker();
        void get_ControlViewWalker();
        void get_ContentViewWalker();
        void get_RawViewWalker();
        void get_RawViewCondition();
        void get_ControlViewCondition();
        void get_ContentViewCondition();
        void CreateCacheRequest(out IUIAutomationCacheRequest cacheRequest);
        void CreateTrueCondition(out IUIAutomationCondition newCondition);
        void CreateFalseCondition();
        void CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition newCondition);
    }

    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationCacheRequest
    {
        void AddProperty(int propertyId);
        void AddPattern(int patternId);
        void Clone();
        void get_TreeScope(out int scope);
        void put_TreeScope(int scope);
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationCondition { }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationElementArray
    {
        int Length { get; }
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
        void FindAll(int scope, IUIAutomationCondition condition, out IUIAutomationElementArray found);
        void FindFirstBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement found);
        void FindAllBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElementArray found);
        void BuildUpdatedCache();
        void GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        void GetCurrentPropertyValueEx();
        void GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
    }
}

internal sealed class ChromeUiaTracker : IDisposable
{
    // Scan buffer above/below visible vertical viewport so moderate scrolling requires zero UIA rescans
    private const double ViewportScanPaddingPx = 360.0;
    private const double CollapsedGroupMaxHeightPx = 46.0;

    private static readonly string[] FrameViewClasses =
    [
        "BrowserFrameViewWin",
        "OpaqueBrowserFrameView",
        "GlassBrowserFrameView",
        "BrowserFrameView"
    ];

    private static readonly string[] TabStripRegionClasses =
    [
        "VerticalTabStripRegionView",
        "TabStripRegionView"
    ];

    private readonly object _lock = new();
    private TabStripSnapshot? _snapshot;

    // Cached UIA3 COM references (only accessed on background worker tasks)
    private Uia3Interop.IUIAutomation? _uia;
    private Uia3Interop.IUIAutomationCondition? _trueCond;
    private Uia3Interop.IUIAutomationCondition? _tabItemCond;
    private Uia3Interop.IUIAutomationCacheRequest? _navCacheReq;
    private Uia3Interop.IUIAutomationCacheRequest? _tabCacheReq;

    private IntPtr _cachedStripHwnd;
    private Uia3Interop.IUIAutomationElement? _cachedTabStrip;
    private Uia3Interop.IUIAutomationElement? _cachedUnpinnedContainer;
    private Uia3Interop.IUIAutomationElement? _cachedPinnedContainer;

    private int _refreshRunning;
    private int _scrollSyncRunning;
    private int _layoutCheckRunning;
    private volatile bool _refreshRequested;
    private volatile bool _forceRescanStrip;
    private IntPtr _pendingHwnd;

    public TabStripSnapshot? CurrentSnapshot
    {
        get
        {
            lock (_lock)
            {
                return _snapshot;
            }
        }
    }

    public void RequestRefresh(IntPtr chromeHwnd, bool forceRescanStrip = false)
    {
        if (chromeHwnd == IntPtr.Zero) return;

        if (forceRescanStrip)
        {
            _forceRescanStrip = true;
        }

        _pendingHwnd = chromeHwnd;
        _refreshRequested = true;

        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) == 0)
        {
            _ = Task.Run(RefreshWorkerLoop);
        }
    }

    /// <summary>
    /// Asynchronous (<1ms) single-property scroll offset update. Never blocks the UI thread and
    /// never traverses any child elements.
    /// </summary>
    public void RequestScrollSyncAsync()
    {
        TabStripSnapshot? snap = CurrentSnapshot;
        if (snap == null || !snap.IsVertical || snap.ScrollContainer == null) return;

        if (Interlocked.CompareExchange(ref _scrollSyncRunning, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                if (TryGetCurrentRect(snap.ScrollContainer, out Rect curRect))
                {
                    snap.ScrollDeltaYPx = (int)Math.Round(curRect.Top - snap.ScrollContainerTopAtCapture);
                }
            }
            catch
            {
                // Ignore stale container; next refresh will re-resolve it
            }
            finally
            {
                Interlocked.Exchange(ref _scrollSyncRunning, 0);
            }
        });
    }

    /// <summary>
    /// Asynchronous (<1ms) single-property check of TabStrip's live BoundingRectangle.
    /// Detects dynamic vertical tab bar resizing, collapse/expand, or horizontal<->vertical toggle
    /// without traversing the UIA tree when nothing changed.
    /// </summary>
    public void CheckStripLayoutAsync(IntPtr chromeHwnd)
    {
        if (chromeHwnd == IntPtr.Zero) return;

        TabStripSnapshot? snap = CurrentSnapshot;
        if (snap == null || snap.Hwnd != chromeHwnd) return;

        Uia3Interop.IUIAutomationElement? strip = _cachedTabStrip;
        if (strip == null || _cachedStripHwnd != chromeHwnd) return;

        if (Interlocked.CompareExchange(ref _layoutCheckRunning, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                if (!TryGetCurrentRect(strip, out Rect liveStripRect))
                {
                    // Cached TabStrip became invalid/empty (e.g., toggled vertical <-> horizontal mode)
                    RequestRefresh(chromeHwnd, forceRescanStrip: true);
                    return;
                }

                Rect prev = snap.StripRect;
                bool changed =
                    Math.Abs(liveStripRect.Left - prev.Left) > 1.5 ||
                    Math.Abs(liveStripRect.Top - prev.Top) > 1.5 ||
                    Math.Abs(liveStripRect.Width - prev.Width) > 1.5 ||
                    Math.Abs(liveStripRect.Height - prev.Height) > 1.5;

                if (changed)
                {
                    // Orientation flipped or tab bar resized/collapsed/expanded
                    bool orientationChanged = (liveStripRect.Height > liveStripRect.Width) != snap.IsVertical;
                    RequestRefresh(chromeHwnd, forceRescanStrip: orientationChanged);
                }
            }
            catch
            {
                RequestRefresh(chromeHwnd, forceRescanStrip: true);
            }
            finally
            {
                Interlocked.Exchange(ref _layoutCheckRunning, 0);
            }
        });
    }

    public void Clear()
    {
        lock (_lock)
        {
            _snapshot = null;
        }
        _cachedTabStrip = null;
        _cachedUnpinnedContainer = null;
        _cachedPinnedContainer = null;
        _cachedStripHwnd = IntPtr.Zero;
    }

    private void EnsureUiaInitialized()
    {
        if (_uia != null) return;

        _uia = (Uia3Interop.IUIAutomation)new Uia3Interop.CUIAutomation();
        _uia.CreateTrueCondition(out _trueCond);
        _uia.CreatePropertyCondition(
            Uia3Interop.UIA_ControlTypePropertyId,
            Uia3Interop.UIA_TabItemControlTypeId,
            out _tabItemCond);

        // Lightweight cache request for structural navigation (no Name strings copied!)
        _uia.CreateCacheRequest(out _navCacheReq);
        _navCacheReq.AddProperty(Uia3Interop.UIA_BoundingRectanglePropertyId);
        _navCacheReq.AddProperty(Uia3Interop.UIA_ControlTypePropertyId);
        _navCacheReq.AddProperty(Uia3Interop.UIA_ClassNamePropertyId);
        _navCacheReq.put_TreeScope(Uia3Interop.TreeScope_Element);

        // Full cache request for TabItems (includes Name)
        _uia.CreateCacheRequest(out _tabCacheReq);
        _tabCacheReq.AddProperty(Uia3Interop.UIA_BoundingRectanglePropertyId);
        _tabCacheReq.AddProperty(Uia3Interop.UIA_ControlTypePropertyId);
        _tabCacheReq.AddProperty(Uia3Interop.UIA_ClassNamePropertyId);
        _tabCacheReq.AddProperty(Uia3Interop.UIA_NamePropertyId);
        _tabCacheReq.put_TreeScope(Uia3Interop.TreeScope_Element);
    }

    private void RefreshWorkerLoop()
    {
        try
        {
            EnsureUiaInitialized();

            while (_refreshRequested)
            {
                _refreshRequested = false;
                bool forceRescan = _forceRescanStrip;
                _forceRescanStrip = false;

                IntPtr hwnd = _pendingHwnd;
                if (hwnd == IntPtr.Zero) continue;

                TabStripSnapshot? next = CaptureSnapshot(hwnd, forceRescan);
                if (next != null)
                {
                    lock (_lock)
                    {
                        _snapshot = next;
                    }
                }
            }
        }
        catch
        {
            // Keep tracker resilient to transient COM/Chrome shutdown errors
        }
        finally
        {
            Interlocked.Exchange(ref _refreshRunning, 0);
            if (_refreshRequested && Interlocked.CompareExchange(ref _refreshRunning, 1, 0) == 0)
            {
                _ = Task.Run(RefreshWorkerLoop);
            }
        }
    }

    private TabStripSnapshot? CaptureSnapshot(IntPtr hwnd, bool forceRescanStrip)
    {
        if (_uia == null || _trueCond == null || _tabItemCond == null || _navCacheReq == null || _tabCacheReq == null)
        {
            return null;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out var winRectNative))
        {
            return null;
        }

        var winRect = new Rect(
            winRectNative.Left,
            winRectNative.Top,
            Math.Max(0, winRectNative.Width),
            Math.Max(0, winRectNative.Height));

        if (winRect.Width < 100 || winRect.Height < 100)
        {
            return null;
        }

        Uia3Interop.IUIAutomationElement? tabStrip = GetOrFindTabStripBySpine(hwnd, forceRescanStrip);
        if (tabStrip == null)
        {
            return null;
        }

        if (!TryGetCurrentRect(tabStrip, out Rect stripRect))
        {
            // Orientation or Chrome window layout may have changed; re-walk the spine once
            tabStrip = GetOrFindTabStripBySpine(hwnd, forceRescan: true);
            if (tabStrip == null || !TryGetCurrentRect(tabStrip, out stripRect))
            {
                return null;
            }
        }

        bool isVertical = stripRect.Height > stripRect.Width;
        bool buttonOnRight = (stripRect.Left + stripRect.Width / 2.0) < (winRect.Left + winRect.Width / 2.0);

        var tabs = new List<TabItemInfo>(48);
        Uia3Interop.IUIAutomationElement? scrollContainer = null;
        double scrollContainerTop = 0;

        if (isVertical)
        {
            ResolveVerticalContainers(tabStrip, forceRescanStrip);
            scrollContainer = _cachedUnpinnedContainer;

            if (scrollContainer != null && TryGetCurrentRect(scrollContainer, out Rect scRect))
            {
                scrollContainerTop = scRect.Top;
                CollectVerticalTabsPruned(scrollContainer, stripRect, isInScrollContainer: true, tabs);
            }
            else
            {
                // Fallback if Chrome version changes container class name
                scrollContainer = null;
                CollectTabsShallow(tabStrip, stripRect, isVertical: true, depth: 0, maxDepth: 4, tabs);
            }

            if (_cachedPinnedContainer != null)
            {
                try
                {
                    CollectDirectTabItems(_cachedPinnedContainer, stripRect, isVertical: true, isInScrollContainer: false, tabs);
                }
                catch
                {
                    _cachedPinnedContainer = null;
                }
            }
        }
        else
        {
            // Horizontal tab strip: tabs are direct children of TabStrip (or max depth 2 under scroll wrapper)
            CollectTabsShallow(tabStrip, stripRect, isVertical: false, depth: 0, maxDepth: 2, tabs);
        }

        // Sort strictly by visual screen coordinates (Chrome draws active tab last in UIA tree order)
        if (isVertical)
        {
            tabs.Sort((a, b) =>
            {
                int cmp = a.Top.CompareTo(b.Top);
                return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
            });
        }
        else
        {
            tabs.Sort((a, b) =>
            {
                int cmp = a.Left.CompareTo(b.Left);
                return cmp != 0 ? cmp : a.Top.CompareTo(b.Top);
            });
        }

        return new TabStripSnapshot
        {
            Hwnd = hwnd,
            WindowTitle = NativeMethods.GetWindowTitle(hwnd),
            WindowRect = winRect,
            StripRect = stripRect,
            IsVertical = isVertical,
            ButtonOnRight = buttonOnRight,
            Tabs = tabs,
            CapturedAtUtc = DateTime.UtcNow,
            ScrollContainer = scrollContainer,
            ScrollContainerTopAtCapture = scrollContainerTop,
            ScrollDeltaYPx = 0
        };
    }

    /// <summary>
    /// Walks ONLY direct children along Chrome's Browser Views spine:
    /// Chrome_WidgetWin_1 -> BrowserRootView -> NonClientView -> BrowserFrameViewWin -> BrowserView -> (Vertical)TabStripRegionView -> TabStrip.
    /// Crucially NEVER touches web page content (RootWebArea / Document), avoiding Chrome's heavy Renderer Accessibility mode!
    /// </summary>
    private Uia3Interop.IUIAutomationElement? GetOrFindTabStripBySpine(IntPtr hwnd, bool forceRescan)
    {
        if (!forceRescan && _cachedTabStrip != null && _cachedStripHwnd == hwnd)
        {
            return _cachedTabStrip;
        }

        _cachedTabStrip = null;
        _cachedUnpinnedContainer = null;
        _cachedPinnedContainer = null;
        _cachedStripHwnd = IntPtr.Zero;

        try
        {
            _uia!.ElementFromHandle(hwnd, out var winEl);
            if (winEl == null) return null;

            var cur = FindDirectChildByClass(winEl, ["BrowserRootView"]);
            cur = cur != null ? FindDirectChildByClass(cur, ["NonClientView"]) : null;
            cur = cur != null ? FindDirectChildByClass(cur, FrameViewClasses) : null;
            cur = cur != null ? FindDirectChildByClass(cur, ["BrowserView"]) : null;
            var region = cur != null ? FindDirectChildByClass(cur, TabStripRegionClasses) : null;
            if (region == null) return null;

            var strip = FindTabStripShallow(region, depth: 0, maxDepth: 4);
            if (strip != null)
            {
                _cachedTabStrip = strip;
                _cachedStripHwnd = hwnd;
            }
            return strip;
        }
        catch
        {
            return null;
        }
    }

    private void ResolveVerticalContainers(Uia3Interop.IUIAutomationElement tabStrip, bool forceRescan)
    {
        if (!forceRescan && _cachedUnpinnedContainer != null)
        {
            return;
        }

        _cachedUnpinnedContainer = FindClassShallow(tabStrip, "UnpinnedTabContainerView", depth: 0, maxDepth: 3);
        _cachedPinnedContainer = FindClassShallow(tabStrip, "PinnedTabContainerView", depth: 0, maxDepth: 3);
    }

    /// <summary>
    /// Viewport-pruned TreeScope_Children traversal:
    /// Reads direct children of UnpinnedTabContainerView in one UIA3 batch, completely skips off-screen
    /// elements and collapsed TabGroupViews, and only queries TabItems inside visible expanded TabGroupViews.
    /// Never descends into a TabView's internal children (close button, icon, etc.).
    /// </summary>
    private void CollectVerticalTabsPruned(
        Uia3Interop.IUIAutomationElement container,
        Rect stripRect,
        bool isInScrollContainer,
        List<TabItemInfo> target)
    {
        double minY = stripRect.Top - ViewportScanPaddingPx;
        double maxY = stripRect.Bottom + ViewportScanPaddingPx;

        container.FindAllBuildCache(Uia3Interop.TreeScope_Children, _trueCond!, _navCacheReq!, out var children);
        if (children == null) return;

        int count = children.Length;
        for (int i = 0; i < count; i++)
        {
            var child = children.GetElement(i);
            if (!TryGetCachedRect(child, out Rect r)) continue;

            // Prune everything outside the padded viewport
            if (r.Bottom < minY || r.Top > maxY) continue;

            int ct = GetCachedControlType(child);
            if (ct == Uia3Interop.UIA_TabItemControlTypeId)
            {
                // Only fetch Name for visible TabItems (~20 items instead of hundreds)
                string name = GetCurrentName(child);
                string cls = GetCachedClassName(child);
                target.Add(new TabItemInfo(r.Left, r.Top, r.Right, r.Bottom, name, cls, isInScrollContainer));
            }
            else if (r.Height > CollapsedGroupMaxHeightPx)
            {
                string cls = GetCachedClassName(child);
                if (cls == "TabGroupView")
                {
                    CollectDirectTabItems(child, stripRect, isVertical: true, isInScrollContainer, target);
                }
            }
        }
    }

    private void CollectDirectTabItems(
        Uia3Interop.IUIAutomationElement parent,
        Rect stripRect,
        bool isVertical,
        bool isInScrollContainer,
        List<TabItemInfo> target)
    {
        double minY = stripRect.Top - ViewportScanPaddingPx;
        double maxY = stripRect.Bottom + ViewportScanPaddingPx;

        parent.FindAllBuildCache(Uia3Interop.TreeScope_Children, _tabItemCond!, _tabCacheReq!, out var items);
        if (items == null) return;

        int count = items.Length;
        for (int i = 0; i < count; i++)
        {
            var item = items.GetElement(i);
            if (!TryGetCachedRect(item, out Rect r)) continue;

            if (isVertical && (r.Bottom < minY || r.Top > maxY)) continue;

            string name = GetCachedName(item);
            string cls = GetCachedClassName(item);
            target.Add(new TabItemInfo(r.Left, r.Top, r.Right, r.Bottom, name, cls, isInScrollContainer));
        }
    }

    private void CollectTabsShallow(
        Uia3Interop.IUIAutomationElement node,
        Rect stripRect,
        bool isVertical,
        int depth,
        int maxDepth,
        List<TabItemInfo> target)
    {
        if (depth > maxDepth) return;

        node.FindAllBuildCache(Uia3Interop.TreeScope_Children, _trueCond!, _tabCacheReq!, out var kids);
        if (kids == null) return;

        double minY = stripRect.Top - ViewportScanPaddingPx;
        double maxY = stripRect.Bottom + ViewportScanPaddingPx;

        int count = kids.Length;
        for (int i = 0; i < count; i++)
        {
            var k = kids.GetElement(i);
            int ct = GetCachedControlType(k);
            if (ct == Uia3Interop.UIA_TabItemControlTypeId)
            {
                if (!TryGetCachedRect(k, out Rect r)) continue;
                if (isVertical && (r.Bottom < minY || r.Top > maxY)) continue;
                target.Add(new TabItemInfo(r.Left, r.Top, r.Right, r.Bottom, GetCachedName(k), GetCachedClassName(k), false));
            }
            else if (depth < maxDepth)
            {
                if (TryGetCachedRect(k, out Rect r) && isVertical && (r.Bottom < minY || r.Top > maxY))
                {
                    continue;
                }
                CollectTabsShallow(k, stripRect, isVertical, depth + 1, maxDepth, target);
            }
        }
    }

    private Uia3Interop.IUIAutomationElement? FindDirectChildByClass(
        Uia3Interop.IUIAutomationElement parent,
        string[] classNames)
    {
        parent.FindAllBuildCache(Uia3Interop.TreeScope_Children, _trueCond!, _navCacheReq!, out var kids);
        if (kids == null) return null;

        int count = kids.Length;
        for (int i = 0; i < count; i++)
        {
            var k = kids.GetElement(i);
            string cls = GetCachedClassName(k);
            foreach (string expected in classNames)
            {
                if (cls == expected) return k;
            }
        }
        return null;
    }

    private Uia3Interop.IUIAutomationElement? FindTabStripShallow(
        Uia3Interop.IUIAutomationElement node,
        int depth,
        int maxDepth)
    {
        if (depth > maxDepth) return null;

        node.FindAllBuildCache(Uia3Interop.TreeScope_Children, _trueCond!, _navCacheReq!, out var kids);
        if (kids == null) return null;

        int count = kids.Length;
        for (int i = 0; i < count; i++)
        {
            var k = kids.GetElement(i);
            if (GetCachedControlType(k) == Uia3Interop.UIA_TabControlTypeId)
            {
                return k;
            }
        }
        for (int i = 0; i < count; i++)
        {
            var found = FindTabStripShallow(kids.GetElement(i), depth + 1, maxDepth);
            if (found != null) return found;
        }
        return null;
    }

    private Uia3Interop.IUIAutomationElement? FindClassShallow(
        Uia3Interop.IUIAutomationElement node,
        string targetClass,
        int depth,
        int maxDepth)
    {
        if (depth > maxDepth) return null;

        node.FindAllBuildCache(Uia3Interop.TreeScope_Children, _trueCond!, _navCacheReq!, out var kids);
        if (kids == null) return null;

        int count = kids.Length;
        for (int i = 0; i < count; i++)
        {
            var k = kids.GetElement(i);
            if (GetCachedClassName(k) == targetClass)
            {
                return k;
            }
        }
        for (int i = 0; i < count; i++)
        {
            var found = FindClassShallow(kids.GetElement(i), targetClass, depth + 1, maxDepth);
            if (found != null) return found;
        }
        return null;
    }

    private static bool TryGetCurrentRect(Uia3Interop.IUIAutomationElement el, out Rect rect)
    {
        rect = Rect.Empty;
        try
        {
            el.GetCurrentPropertyValue(Uia3Interop.UIA_BoundingRectanglePropertyId, out object obj);
            return TryParseUiaRect(obj, out rect);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetCachedRect(Uia3Interop.IUIAutomationElement el, out Rect rect)
    {
        rect = Rect.Empty;
        try
        {
            el.GetCachedPropertyValue(Uia3Interop.UIA_BoundingRectanglePropertyId, out object obj);
            return TryParseUiaRect(obj, out rect);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseUiaRect(object? obj, out Rect rect)
    {
        rect = Rect.Empty;
        if (obj is double[] arr && arr.Length == 4)
        {
            double l = arr[0], t = arr[1], w = arr[2], h = arr[3];
            if (!double.IsInfinity(l) && !double.IsNaN(l) &&
                !double.IsInfinity(t) && !double.IsNaN(t) &&
                !double.IsInfinity(w) && !double.IsNaN(w) &&
                !double.IsInfinity(h) && !double.IsNaN(h) &&
                w > 2 && h > 2)
            {
                rect = new Rect(l, t, w, h);
                return true;
            }
        }
        return false;
    }

    private static int GetCachedControlType(Uia3Interop.IUIAutomationElement el)
    {
        try
        {
            el.GetCachedPropertyValue(Uia3Interop.UIA_ControlTypePropertyId, out object obj);
            return obj != null ? Convert.ToInt32(obj) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string GetCachedClassName(Uia3Interop.IUIAutomationElement el)
    {
        try
        {
            el.GetCachedPropertyValue(Uia3Interop.UIA_ClassNamePropertyId, out object obj);
            return obj as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string GetCachedName(Uia3Interop.IUIAutomationElement el)
    {
        try
        {
            el.GetCachedPropertyValue(Uia3Interop.UIA_NamePropertyId, out object obj);
            return obj as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string GetCurrentName(Uia3Interop.IUIAutomationElement el)
    {
        try
        {
            el.GetCurrentPropertyValue(Uia3Interop.UIA_NamePropertyId, out object obj);
            return obj as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public void Dispose()
    {
        Clear();
    }
}
