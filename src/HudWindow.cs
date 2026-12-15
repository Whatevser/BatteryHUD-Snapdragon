using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace BatteryHud;

/// <summary>
/// Base for every window the app shows.
///
/// There is exactly one backdrop: the Win10-era acrylic from SetWindowCompositionAttribute.
/// The DWM system-backdrop types (Mica, Mica Alt, DWM acrylic) were tried and dropped -
/// they gave no control over tint and did not behave. The accent API takes a single ARGB
/// tint, which is what the colour picker and the transparency slider drive. The frost
/// slider is a separate white wash painted by WPF on top of the blur.
/// </summary>
public abstract class HudWindow : Window
{
    protected readonly AppConfig Cfg;
    protected readonly Palette Pal;
    private readonly bool _toolWindow;
    private Native.POINT? _lastAnchor;

    /// <summary>Set by subclasses so the fallback can make it opaque if blurring fails.</summary>
    protected Border? RootBorder { get; set; }

    protected HudWindow(AppConfig cfg, Palette pal, bool toolWindow)
    {
        Cfg = cfg;
        Pal = pal;
        _toolWindow = toolWindow;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = !toolWindow;
        Topmost = toolWindow;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
    }

    /// <summary>The frost layer. Sits over the blur, under the content.</summary>
    protected Brush GlassBrush => Pal.VeilBrush;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try { ApplyChrome(); }
        catch (Exception ex) { Log.Warn($"chrome: {ex.Message}"); }
    }

    private void ApplyChrome()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var src = (HwndSource?)PresentationSource.FromVisual(this);

        if (_toolWindow)
        {
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW));
        }

        int dark = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int corner = Cfg.Appearance.CornerRadius <= 0 ? Native.DWMWCP_DONOTROUND
                   : Cfg.Appearance.CornerRadius <= 6 ? Native.DWMWCP_ROUNDSMALL
                   : Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        ApplyBorderColor(hwnd);

        // WPF must not paint an opaque surface or the blur never shows through.
        if (src is not null) src.CompositionTarget.BackgroundColor = Colors.Transparent;

        if (!ApplyAcrylic(hwnd, Pal.GlassTint, Pal.Blur))
        {
            Log.Warn("acrylic unavailable; falling back to an opaque window");
            if (RootBorder is not null) RootBorder.Background = Pal.OpaqueBrush;
            if (src is not null) src.CompositionTarget.BackgroundColor = Pal.Opaque;
        }
    }

    /// <summary>
    /// Pushes a new glass tint, frost and corner radius into a window that is already open,
    /// without rebuilding its content. Used for the Settings window, whose own backdrop
    /// otherwise only changed after it was closed and reopened.
    /// </summary>
    public void RefreshBackdrop(Palette pal)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsVisible) return;
        var src = (HwndSource?)PresentationSource.FromVisual(this);

        if (RootBorder is not null)
        {
            RootBorder.CornerRadius = new CornerRadius(Cfg.Appearance.CornerRadius);
            RootBorder.Background = pal.VeilBrush;
        }

        int corner = Cfg.Appearance.CornerRadius <= 0 ? Native.DWMWCP_DONOTROUND
                   : Cfg.Appearance.CornerRadius <= 6 ? Native.DWMWCP_ROUNDSMALL
                   : Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        ApplyBorderColor(hwnd);

        if (ApplyAcrylic(hwnd, pal.GlassTint, pal.Blur))
        {
            if (src is not null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
        }
        else
        {
            if (RootBorder is not null) RootBorder.Background = pal.OpaqueBrush;
            if (src is not null) src.CompositionTarget.BackgroundColor = pal.Opaque;
        }
    }

    private void ApplyBorderColor(IntPtr hwnd)
    {
        if (Cfg.Appearance.BorderColor.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            uint none = Native.DWMWA_COLOR_NONE;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref none, sizeof(uint));
        }
        else
        {
            var c = ConfigStore.ParseColor(Cfg.Appearance.BorderColor, Colors.Gray);
            uint bgr = (uint)(c.R | (c.G << 8) | (c.B << 16));
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref bgr, sizeof(uint));
        }
    }

    /// <param name="blur">
    /// True: acrylic, i.e. the backdrop blurred with the tint over it. The blur strength is
    /// fixed by Windows, so the tint alpha only trades tint for blur. False: a transparent
    /// gradient - no blur, so the tint alpha really is how see-through the window is.
    /// </param>
    private static bool ApplyAcrylic(IntPtr hwnd, Color tint, bool blur)
    {
        // ACCENT_POLICY.GradientColor is 0xAABBGGRR.
        uint abgr = (uint)((tint.A << 24) | (tint.B << 16) | (tint.G << 8) | tint.R);

        var policy = new Native.ACCENT_POLICY
        {
            AccentState = blur ? Native.ACCENT_ENABLE_ACRYLICBLURBEHIND
                               : Native.ACCENT_ENABLE_TRANSPARENTGRADIENT,
            AccentFlags = 2,
            GradientColor = abgr,
        };

        int size = Marshal.SizeOf<Native.ACCENT_POLICY>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new Native.WINDOWCOMPOSITIONATTRIBDATA
            {
                Attribute = Native.WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size,
            };
            return Native.SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch (Exception ex)
        {
            Log.Warn($"acrylic: {ex.Message}");
            return false;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    // ---------------------------------------------------------------- placement

    /// <summary>Captures the current cursor position so subsequent resize/layout passes stay anchored to it.</summary>
    protected void CaptureAnchorPoint()
    {
        if (Native.GetCursorPos(out var pt)) _lastAnchor = pt;
    }

    /// <summary>
    /// Puts the window next to the cursor, on the opposite side of the screen from the
    /// taskbar, clamped into the work area. Size is left to WPF (SWP_NOSIZE).
    /// </summary>
    protected void PositionNearCursor(bool centreOnCursor)
    {
        CaptureAnchorPoint();
        RepositionAtLastAnchor(centreOnCursor);
    }

    /// <summary>
    /// Re-clamps the window at the anchor point captured when it opened, without chasing the
    /// mouse cursor if content height changes later.
    /// </summary>
    protected void RepositionAtLastAnchor(bool centreOnPoint)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        Native.POINT pt;
        if (_lastAnchor.HasValue) pt = _lastAnchor.Value;
        else Native.GetCursorPos(out pt);

        IntPtr hmon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
        if (!Native.GetMonitorInfo(hmon, ref mi))
        {
            mi.rcWork = new Native.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
            mi.rcMonitor = mi.rcWork;
        }

        // Query the TARGET monitor's DPI rather than the window's current DPI: when opened
        // offscreen at (-20000, -20000), GetDpiForWindow returns the primary monitor's DPI,
        // which misplaces the window on mixed-DPI multi-monitor setups.
        uint winDpi;
        try { winDpi = Native.GetDpiForWindow(hwnd); } catch { winDpi = 96; }
        if (winDpi == 0) winDpi = 96;

        uint targetDpi = winDpi;
        try
        {
            if (hmon != IntPtr.Zero && Native.GetDpiForMonitor(hmon, Native.MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                targetDpi = dx;
        }
        catch { /* fall back to window DPI */ }

        double targetScale = targetDpi / 96.0;

        int w, h;
        if (ActualWidth > 0 && ActualHeight > 0)
        {
            w = (int)Math.Round(ActualWidth * targetScale);
            h = (int)Math.Round(ActualHeight * targetScale);
        }
        else if (Native.GetWindowRect(hwnd, out var wr))
        {
            double ratio = (double)targetDpi / winDpi;
            w = (int)Math.Round((wr.Right - wr.Left) * ratio);
            h = (int)Math.Round((wr.Bottom - wr.Top) * ratio);
        }
        else
        {
            w = (int)Math.Round(Width * targetScale);
            h = (int)Math.Round(Height * targetScale);
        }

        int margin = (int)Math.Round(Cfg.Appearance.EdgeMargin * targetScale);

        bool taskbarOnTop = mi.rcWork.Top > mi.rcMonitor.Top;
        bool taskbarOnLeft = mi.rcWork.Left > mi.rcMonitor.Left;
        bool taskbarOnRight = mi.rcWork.Right < mi.rcMonitor.Right;

        int x, y;
        if (taskbarOnLeft)
        {
            x = mi.rcWork.Left + margin;
            y = centreOnPoint ? pt.Y - h / 2 : pt.Y;
        }
        else if (taskbarOnRight)
        {
            x = mi.rcWork.Right - w - margin;
            y = centreOnPoint ? pt.Y - h / 2 : pt.Y;
        }
        else
        {
            x = centreOnPoint ? pt.X - w / 2 : pt.X;
            y = taskbarOnTop ? mi.rcWork.Top + margin : mi.rcWork.Bottom - h - margin;
        }

        x = Math.Clamp(x, mi.rcWork.Left + margin,
            Math.Max(mi.rcWork.Left + margin, mi.rcWork.Right - w - margin));
        y = Math.Clamp(y, mi.rcWork.Top + margin,
            Math.Max(mi.rcWork.Top + margin, mi.rcWork.Bottom - h - margin));

        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
            Native.SWP_NOZORDER | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
    }

    protected void CentreOnCursorMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!Native.GetWindowRect(hwnd, out var wr)) return;

        int w = wr.Right - wr.Left;
        int h = wr.Bottom - wr.Top;

        Native.GetCursorPos(out var pt);
        IntPtr hmon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFOEX { cbSize = Marshal.SizeOf<Native.MONITORINFOEX>(), szDevice = "" };
        if (!Native.GetMonitorInfo(hmon, ref mi)) return;

        int x = mi.rcWork.Left + ((mi.rcWork.Right - mi.rcWork.Left) - w) / 2;
        int y = mi.rcWork.Top + ((mi.rcWork.Bottom - mi.rcWork.Top) - h) / 2;
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
            Native.SWP_NOZORDER | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
    }
}
