using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AutoWeaver;

/// <summary>Dark Windows title bars that blend into the menu bar.</summary>
internal static class WindowChrome
{
    private const int DarkModeAttribute = 20, LegacyDarkModeAttribute = 19, CaptionColorAttribute = 35, TextColorAttribute = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    /// <summary>Applies the dark title bar and the app icon to every window the app opens, including dialogs.</summary>
    public static void Register()
    {
        AccessibleNames.Register();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            var window = (Window)sender;
            ApplyDarkTitleBar(window);
            UseAppIcon(window);
            if (FitToScreen) FitToWorkArea(window);
        }));
    }

    /// <summary>Off only in the layout check, which renders deliberately tall windows off-screen to capture all content.</summary>
    public static bool FitToScreen { get; set; } = true;

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>
    /// At 150-200% display scaling a 1080p screen has only 960-1280 x 520-690 logical pixels: a window designed for more
    /// would open with its buttons below the taskbar. Every window therefore opens within its monitor's work area
    /// (minimum sizes included) and fully on it; its content scrolls instead (see the DPI layout check).
    /// </summary>
    internal static void FitToWorkArea(Window window)
    {
        try
        {
            if (window.WindowState != WindowState.Normal) return;
            // A window parked off-screen on purpose (an unattended check: the engine-update gate, the leak check, the
            // test windows at -20000) stays there; pulling it onto the screen put test windows in front of the person.
            if (ParkedOffScreen(window)) return;
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero || PresentationSource.FromVisual(window)?.CompositionTarget is not { } target) return;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(handle, 2 /* MONITOR_DEFAULTTONEAREST */), ref info)) return;
            var topLeft = target.TransformFromDevice.Transform(new Point(info.Work.Left, info.Work.Top));
            var bottomRight = target.TransformFromDevice.Transform(new Point(info.Work.Right, info.Work.Bottom));
            Fit(window, new Rect(topLeft, bottomRight), move: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Unattended check windows are placed at -20000 (far beyond any real monitor arrangement).</summary>
    internal static bool ParkedOffScreen(Window window) =>
        !double.IsNaN(window.Left) && !double.IsNaN(window.Top) && (window.Left <= -10000 || window.Top <= -10000);

    /// <summary>Limits a window (and its minimum size) to a work area in device-independent pixels; optionally moves it onto it.</summary>
    internal static void Fit(Window window, Rect work, bool move)
    {
        window.MinWidth = Math.Min(window.MinWidth, work.Width); window.MinHeight = Math.Min(window.MinHeight, work.Height);
        // A window sized to its content keeps growing with it, so it gets a maximum; a window with a set size is only
        // opened smaller (the user can still drag it larger, e.g. across two monitors).
        if (window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight) window.MaxWidth = Math.Min(window.MaxWidth, work.Width);
        else if ((double.IsNaN(window.Width) ? window.ActualWidth : window.Width) > work.Width) window.Width = work.Width;
        if (window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight) window.MaxHeight = Math.Min(window.MaxHeight, work.Height);
        else if ((double.IsNaN(window.Height) ? window.ActualHeight : window.Height) > work.Height) window.Height = work.Height;
        if (!move) return;
        window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (window.WindowState != WindowState.Normal || double.IsNaN(window.Left) || double.IsNaN(window.Top) || ParkedOffScreen(window)) return;
            if (window.Left + window.ActualWidth > work.Right) window.Left = Math.Max(work.Left, work.Right - window.ActualWidth);
            if (window.Top + window.ActualHeight > work.Bottom) window.Top = Math.Max(work.Top, work.Bottom - window.ActualHeight);
            if (window.Left < work.Left) window.Left = work.Left;
            if (window.Top < work.Top) window.Top = work.Top;
        });
    }

    private static readonly Lazy<System.Windows.Media.ImageSource?> AppIcon = new(LoadAppIcon);

    /// <summary>
    /// The whole multi-size icon (16 to 256 px). Given this, Windows picks the size each place needs; a large
    /// taskbar or a high-DPI screen gets the 48, 64 or 96 px picture. Without it, a WPF window hands Windows a
    /// 32 px icon that is stretched up and looks blocky.
    /// </summary>
    private static System.Windows.Media.ImageSource? LoadAppIcon()
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWeaver.ico");
            if (!System.IO.File.Exists(path)) return null;
            var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(new Uri(path), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            return frame;
        }
        catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or UriFormatException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    /// <summary>Gives a window the full app icon unless it has its own. Call before showing for an instant taskbar icon.</summary>
    public static void UseAppIcon(Window window)
    {
        if (window.Icon == null && AppIcon.Value is { } icon) window.Icon = icon;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero) UseLargeTaskbarIcon(handle);
        else window.SourceInitialized += (_, _) => UseLargeTaskbarIcon(new WindowInteropHelper(window).Handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint load);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    private static IntPtr _largeIcon;

    /// <summary>
    /// Windows asks a window for a "big" icon of only 32 px (at 100% scaling), but a large taskbar shows icons bigger
    /// than that and would stretch it into blocks. The window's big icon is therefore the 64 px (or larger, for high
    /// scaling) picture from the icon file; Windows shrinks it smoothly wherever a smaller one is shown. One icon
    /// handle is shared by every window for the life of the process.
    /// </summary>
    private static readonly HashSet<IntPtr> Hooked = new();

    private static void UseLargeTaskbarIcon(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        // WPF sets its own (32 px) big icon again whenever the window's scaling changes, for example on another monitor:
        // whenever it does, the large one is put back.
        if (Hooked.Add(window) && HwndSource.FromHwnd(window) is { } source)
        {
            source.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == 0x0080 /* WM_SETICON */ && wParam == (IntPtr)1 && _largeIcon != IntPtr.Zero && lParam != _largeIcon)
                {
                    handled = true;
                    return SendMessage(hwnd, 0x0080, (IntPtr)1, _largeIcon);
                }
                if (message == 0x0082 /* WM_NCDESTROY */) Hooked.Remove(hwnd);
                return IntPtr.Zero;
            });
        }
        if (_largeIcon == IntPtr.Zero)
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWeaver.ico");
            if (!System.IO.File.Exists(path)) return;
            var size = Math.Clamp(GetSystemMetrics(11 /* SM_CXICON */) * 2, 64, 256);
            _largeIcon = LoadImage(IntPtr.Zero, path, 1 /* IMAGE_ICON */, size, size, 0x10 /* LR_LOADFROMFILE */);
            if (_largeIcon == IntPtr.Zero) return;
        }
        SendMessage(window, 0x0080 /* WM_SETICON */, (IntPtr)1 /* ICON_BIG */, _largeIcon);
    }

    /// <summary>Call from a constructor so the title bar is dark before the window first paints.</summary>
    public static void UseDarkTitleBar(Window window) => window.SourceInitialized += (_, _) => ApplyDarkTitleBar(window);

    private static void ApplyDarkTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var on = 1;
        // Windows 10 2004+ and Windows 11 use attribute 20; earlier Windows 10 builds used 19.
        if (DwmSetWindowAttribute(handle, DarkModeAttribute, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, LegacyDarkModeAttribute, ref on, sizeof(int));
        // Windows 11: match the caption to the app background (COLORREF is 0x00BBGGRR). Ignored elsewhere.
        var caption = 0x001E1817; // #17181E, the design system's chrome surface (C.Chrome)
        var text = 0x00EFE9E7;    // #E7E9EF, C.Text
        DwmSetWindowAttribute(handle, CaptionColorAttribute, ref caption, sizeof(int));
        DwmSetWindowAttribute(handle, TextColorAttribute, ref text, sizeof(int));
    }
}
