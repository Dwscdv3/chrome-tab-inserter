using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;

namespace ChromeTabInserter;

public partial class OverlayWindow : Window
{
    private const double ButtonSizeDip = 24.0;
    private const double PaddingPx = 28.0;

    private IntPtr _hwnd;
    private GapTarget? _currentTarget;
    private MediaPoint _buttonCenterPhysical;
    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;
    private bool _isHoveringButton;

    internal event Action<GapTarget, bool>? InsertRequested;

    public bool IsHoveringButton => _isHoveringButton;

    public OverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        IntPtr exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        long newExStyle = exStyle.ToInt64()
            | NativeMethods.WS_EX_NOACTIVATE
            | NativeMethods.WS_EX_TOOLWINDOW
            | NativeMethods.WS_EX_TOPMOST;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(newExStyle));

        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);
    }

    internal void ShowForGap(GapTarget target, bool bridgeConnected)
    {
        _currentTarget = target;
        _buttonCenterPhysical = target.ButtonCenter;

        // Compute compact physical bounding box covering both the guide line and the (+) button
        double minX = Math.Min(target.LineStart.X, Math.Min(target.LineEnd.X, target.ButtonCenter.X)) - PaddingPx;
        double maxX = Math.Max(target.LineStart.X, Math.Max(target.LineEnd.X, target.ButtonCenter.X)) + PaddingPx;
        double minY = Math.Min(target.LineStart.Y, Math.Min(target.LineEnd.Y, target.ButtonCenter.Y)) - PaddingPx;
        double maxY = Math.Max(target.LineStart.Y, Math.Max(target.LineEnd.Y, target.ButtonCenter.Y)) + PaddingPx;

        int winLeft = (int)Math.Floor(minX);
        int winTop = (int)Math.Floor(minY);
        int winWidth = Math.Max(40, (int)Math.Ceiling(maxX - minX));
        int winHeight = Math.Max(40, (int)Math.Ceiling(maxY - minY));

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }

        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
        }

        // Move/resize in physical pixels without activating or stealing focus from Chrome
        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            winLeft,
            winTop,
            winWidth,
            winHeight,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        _dpiScaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        _dpiScaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double startX = (target.LineStart.X - winLeft) / _dpiScaleX;
        double startY = (target.LineStart.Y - winTop) / _dpiScaleY;
        double endX = (target.LineEnd.X - winLeft) / _dpiScaleX;
        double endY = (target.LineEnd.Y - winTop) / _dpiScaleY;
        double btnCx = (target.ButtonCenter.X - winLeft) / _dpiScaleX;
        double btnCy = (target.ButtonCenter.Y - winTop) / _dpiScaleY;

        GuideLine.X1 = startX;
        GuideLine.Y1 = startY;
        GuideLine.X2 = endX;
        GuideLine.Y2 = endY;

        GuideLineGlow.X1 = startX;
        GuideLineGlow.Y1 = startY;
        GuideLineGlow.X2 = endX;
        GuideLineGlow.Y2 = endY;

        Canvas.SetLeft(AnchorDot, startX - AnchorDot.Width / 2.0);
        Canvas.SetTop(AnchorDot, startY - AnchorDot.Height / 2.0);

        Canvas.SetLeft(InsertButton, btnCx - ButtonSizeDip / 2.0);
        Canvas.SetTop(InsertButton, btnCy - ButtonSizeDip / 2.0);

        // Subtle visual feedback if Chrome companion extension isn't connected yet
        if (!bridgeConnected)
        {
            GuideLine.Stroke = new SolidColorBrush(MediaColor.FromRgb(0xF5, 0x9E, 0x0B));
            GuideLineGlow.Stroke = new SolidColorBrush(MediaColor.FromArgb(0x55, 0xF5, 0x9E, 0x0B));
            AnchorDot.Fill = new SolidColorBrush(MediaColor.FromRgb(0xFB, 0xBF, 0x24));
            if (!_isHoveringButton)
            {
                InsertButton.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0xFB, 0xBF, 0x24));
            }
        }
        else
        {
            GuideLine.Stroke = new SolidColorBrush(MediaColor.FromRgb(0x66, 0xA6, 0xFF));
            GuideLineGlow.Stroke = new SolidColorBrush(MediaColor.FromArgb(0x55, 0x4C, 0x8D, 0xF6));
            AnchorDot.Fill = new SolidColorBrush(MediaColor.FromRgb(0x8A, 0xB4, 0xF8));
            if (!_isHoveringButton)
            {
                InsertButton.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0x8A, 0xB4, 0xF8));
            }
        }

        if (Opacity < 0.99)
        {
            var fade = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(95))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(OpacityProperty, fade);
        }
    }

    internal void HideOverlay()
    {
        _currentTarget = null;
        _isHoveringButton = false;
        ResetButtonVisual();
        if (IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            Hide();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }

        if (msg == NativeMethods.WM_NCHITTEST)
        {
            int sx = NativeMethods.GetXFromLParam(lParam);
            int sy = NativeMethods.GetYFromLParam(lParam);

            double dx = sx - _buttonCenterPhysical.X;
            double dy = sy - _buttonCenterPhysical.Y;
            double hitRadius = 15.0 * _dpiScaleX;

            handled = true;
            if ((dx * dx + dy * dy) <= (hitRadius * hitRadius))
            {
                return new IntPtr(NativeMethods.HTCLIENT);
            }
            return new IntPtr(NativeMethods.HTTRANSPARENT);
        }

        return IntPtr.Zero;
    }

    private void InsertButton_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHoveringButton = true;
        InsertButton.Background = new SolidColorBrush(MediaColor.FromRgb(0x25, 0x63, 0xEB));
        InsertButton.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0xBF, 0xDB, 0xFE));
        AnimateButtonScale(1.12);
    }

    private void InsertButton_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHoveringButton = false;
        ResetButtonVisual();
    }

    private void InsertButton_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle)
        {
            return;
        }

        e.Handled = true;
        GapTarget? target = _currentTarget;
        if (target == null) return;

        // Left-click activates the new tab; Ctrl+Left-click or Middle-click opens in background
        bool openInBackground = e.ChangedButton == MouseButton.Middle || NativeMethods.IsControlPressed();
        bool activate = !openInBackground;

        InsertRequested?.Invoke(target, activate);
    }

    private void ResetButtonVisual()
    {
        InsertButton.Background = new SolidColorBrush(MediaColor.FromArgb(0xEE, 0x20, 0x21, 0x24));
        InsertButton.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0x8A, 0xB4, 0xF8));
        AnimateButtonScale(1.0);
    }

    private void AnimateButtonScale(double scale)
    {
        var anim = new DoubleAnimation(scale, TimeSpan.FromMilliseconds(90))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        ButtonScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        ButtonScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }
}
