using System.Windows;
using Point = System.Windows.Point;

namespace ChromeTabInserter;

internal sealed record GapTarget(
    string Key,
    IntPtr Hwnd,
    string WindowTitle,
    bool IsVertical,
    bool ButtonOnRight,
    Point LineStart,
    Point LineEnd,
    Point ButtonCenter,
    double SeamCoord,
    string BeforeTitle,
    string AfterTitle,
    string Prev2Title,
    string Next2Title);

internal static class GapDetector
{
    // Vertical tabs: seamless (continuous) snapping to nearest seam (tab height ~30px + 2px gap -> half-pitch 16px)
    private const double VerticalSeamTriggerHalfThickness = 20.0;

    // Horizontal tabs: trigger near the border between two wide tabs
    private const double HorizontalSeamTriggerHalfThickness = 6.5;

    // Max spacing between two adjacent tabs (skip collapsed TabGroupView headers ~34px)
    private const double MaxVerticalGapPx = 16.0;
    private const double MinVerticalGapPx = -6.0;

    // Horizontal tabs in Chrome can slightly overlap due to curved shoulders
    private const double MaxHorizontalGapPx = 18.0;
    private const double MinHorizontalGapPx = -16.0;

    // Button center offset outside the tab strip edge (physical px)
    private const double ButtonEdgeOffsetPx = 16.0;

    // Sticky safe corridor dimensions (physical px)
    private const double ButtonHitRadiusPx = 19.0;
    private const double CorridorHalfWidthPx = 13.0;

    public static bool IsPointNearTabStrip(TabStripSnapshot snap, double mouseX, double mouseY, double margin = 42.0)
    {
        Rect s = snap.StripRect;
        return mouseX >= s.Left - margin &&
               mouseX <= s.Right + margin &&
               mouseY >= s.Top - margin &&
               mouseY <= s.Bottom + margin;
    }

    public static bool IsPointOnButton(GapTarget target, double mouseX, double mouseY)
    {
        double dx = mouseX - target.ButtonCenter.X;
        double dy = mouseY - target.ButtonCenter.Y;
        return (dx * dx + dy * dy) <= (ButtonHitRadiusPx * ButtonHitRadiusPx);
    }

    public static bool IsPointInSafeCorridor(GapTarget target, double mouseX, double mouseY)
    {
        if (IsPointOnButton(target, mouseX, mouseY)) return true;

        if (target.IsVertical)
        {
            double minX = Math.Min(target.LineStart.X, target.ButtonCenter.X) - 6;
            double maxX = Math.Max(target.LineStart.X, target.ButtonCenter.X) + ButtonHitRadiusPx;
            return mouseX >= minX &&
                   mouseX <= maxX &&
                   Math.Abs(mouseY - target.SeamCoord) <= CorridorHalfWidthPx;
        }
        else
        {
            double minY = Math.Min(target.LineStart.Y, target.ButtonCenter.Y) - 6;
            double maxY = Math.Max(target.LineStart.Y, target.ButtonCenter.Y) + ButtonHitRadiusPx;
            return mouseY >= minY &&
                   mouseY <= maxY &&
                   Math.Abs(mouseX - target.SeamCoord) <= CorridorHalfWidthPx;
        }
    }

    public static GapTarget? FindGapAtPoint(TabStripSnapshot snap, double mouseX, double mouseY)
    {
        if (snap.Tabs.Count < 2) return null;

        Rect strip = snap.StripRect;

        if (snap.IsVertical)
        {
            // Mouse must be horizontally inside the vertical tab strip; once crossing toward the (+) button,
            // leave FindGapAtPoint null so the safe corridor locks onto the active seam without jumping.
            double minX = snap.ButtonOnRight ? strip.Left - 2 : strip.Left;
            double maxX = snap.ButtonOnRight ? strip.Right : strip.Right + 2;
            if (mouseX < minX || mouseX > maxX) return null;
            if (mouseY < strip.Top || mouseY > strip.Bottom) return null;

            GapTarget? best = null;
            double bestDist = double.MaxValue;

            for (int i = 0; i < snap.Tabs.Count - 1; i++)
            {
                TabItemInfo a = ApplyScroll(snap.Tabs[i], snap.CurrentScrollDeltaY);
                TabItemInfo b = ApplyScroll(snap.Tabs[i + 1], snap.CurrentScrollDeltaY);

                // Both tabs must be visible inside the TabStrip viewport
                if (a.Bottom < strip.Top + 2 || a.Top > strip.Bottom - 2) continue;
                if (b.Bottom < strip.Top + 2 || b.Top > strip.Bottom - 2) continue;

                // Skip side-by-side pinned tabs in a horizontal row inside vertical strip
                bool sameRow = Math.Abs(a.Top - b.Top) < 8 && Math.Abs(a.Bottom - b.Bottom) < 8;
                if (sameRow) continue;

                double gapSize = b.Top - a.Bottom;
                if (gapSize < MinVerticalGapPx || gapSize > MaxVerticalGapPx) continue;

                double seamY = (a.Bottom + b.Top) / 2.0;
                if (seamY < strip.Top + 4 || seamY > strip.Bottom - 4) continue;

                double dist = Math.Abs(mouseY - seamY);
                if (dist <= VerticalSeamTriggerHalfThickness && dist < bestDist)
                {
                    bestDist = dist;

                    double tabLeft = Math.Min(a.Left, b.Left);
                    double tabRight = Math.Max(a.Right, b.Right);

                    Point lineStart;
                    Point lineEnd;
                    Point buttonCenter;

                    if (snap.ButtonOnRight)
                    {
                        double btnX = strip.Right + ButtonEdgeOffsetPx;
                        double endX = btnX - 11;
                        double startX = Math.Min(endX - 4, Math.Max(strip.Left + 4, tabLeft));
                        lineStart = new Point(startX, seamY);
                        lineEnd = new Point(endX, seamY);
                        buttonCenter = new Point(btnX, seamY);
                    }
                    else
                    {
                        double btnX = strip.Left - ButtonEdgeOffsetPx;
                        double endX = btnX + 11;
                        double startX = Math.Max(endX + 4, Math.Min(strip.Right - 4, tabRight));
                        lineStart = new Point(startX, seamY);
                        lineEnd = new Point(endX, seamY);
                        buttonCenter = new Point(btnX, seamY);
                    }

                    string prev2 = i - 1 >= 0 ? snap.Tabs[i - 1].Name : string.Empty;
                    string next2 = i + 2 < snap.Tabs.Count ? snap.Tabs[i + 2].Name : string.Empty;

                    best = new GapTarget(
                        Key: $"V|{i}|{a.Name}|{b.Name}",
                        Hwnd: snap.Hwnd,
                        WindowTitle: snap.WindowTitle,
                        IsVertical: true,
                        ButtonOnRight: snap.ButtonOnRight,
                        LineStart: lineStart,
                        LineEnd: lineEnd,
                        ButtonCenter: buttonCenter,
                        SeamCoord: seamY,
                        BeforeTitle: a.Name,
                        AfterTitle: b.Name,
                        Prev2Title: prev2,
                        Next2Title: next2);
                }
            }

            return best;
        }
        else
        {
            // Horizontal tab strip mode
            if (mouseY < strip.Top - 2 || mouseY > strip.Bottom + 6) return null;
            if (mouseX < strip.Left || mouseX > strip.Right) return null;

            GapTarget? best = null;
            double bestDist = double.MaxValue;

            for (int i = 0; i < snap.Tabs.Count - 1; i++)
            {
                TabItemInfo a = snap.Tabs[i];
                TabItemInfo b = snap.Tabs[i + 1];

                if (a.Right < strip.Left + 2 || a.Left > strip.Right - 2) continue;
                if (b.Right < strip.Left + 2 || b.Left > strip.Right - 2) continue;

                double gapSize = b.Left - a.Right;
                if (gapSize < MinHorizontalGapPx || gapSize > MaxHorizontalGapPx) continue;

                double seamX = (a.Right + b.Left) / 2.0;
                if (seamX < strip.Left + 4 || seamX > strip.Right - 4) continue;

                double dist = Math.Abs(mouseX - seamX);
                if (dist <= HorizontalSeamTriggerHalfThickness && dist < bestDist)
                {
                    bestDist = dist;

                    double tabTop = Math.Min(a.Top, b.Top) + 4;
                    double btnY = strip.Bottom + ButtonEdgeOffsetPx;

                    var lineStart = new Point(seamX, Math.Max(strip.Top + 3, tabTop));
                    var lineEnd = new Point(seamX, btnY - 11);
                    var buttonCenter = new Point(seamX, btnY);

                    string prev2 = i - 1 >= 0 ? snap.Tabs[i - 1].Name : string.Empty;
                    string next2 = i + 2 < snap.Tabs.Count ? snap.Tabs[i + 2].Name : string.Empty;

                    best = new GapTarget(
                        Key: $"H|{i}|{a.Name}|{b.Name}",
                        Hwnd: snap.Hwnd,
                        WindowTitle: snap.WindowTitle,
                        IsVertical: false,
                        ButtonOnRight: false,
                        LineStart: lineStart,
                        LineEnd: lineEnd,
                        ButtonCenter: buttonCenter,
                        SeamCoord: seamX,
                        BeforeTitle: a.Name,
                        AfterTitle: b.Name,
                        Prev2Title: prev2,
                        Next2Title: next2);
                }
            }

            return best;
        }
    }

    private static TabItemInfo ApplyScroll(TabItemInfo tab, double deltaY) =>
        tab.IsInScrollContainer ? tab.WithOffsetY(deltaY) : tab;
}
