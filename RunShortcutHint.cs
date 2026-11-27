using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>App-owned, click-through chrome: never injected into page DOM or hidden for browser screenshots.</summary>
internal sealed class RunShortcutHint : IDisposable
{
    private readonly Window _owner;
    private readonly FrameworkElement _target;
    private readonly Popup _popup;
    private readonly Border _body;
    private bool _requested;
    private readonly Func<bool> _enabled;
    public RunShortcutHint(Window owner, FrameworkElement target, Func<bool>? enabled = null)
    {
        _owner = owner; _target = target; _enabled = enabled ?? (() => true);
        _body = new Border { Background = new SolidColorBrush(Color.FromArgb(64, 16, 24, 36)), CornerRadius = new(4), Padding = new(6, 3, 6, 3),
            IsHitTestVisible = false, Child = new TextBlock { Text = BrowserAutomation.RunHintText, FontFamily = new("Segoe UI"), FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(225, 238, 244, 255)), IsHitTestVisible = false } };
        _popup = new Popup { Child = _body, PlacementTarget = target, Placement = PlacementMode.Relative, AllowsTransparency = true,
            StaysOpen = true, Focusable = false, IsHitTestVisible = false, PopupAnimation = PopupAnimation.None };
        _popup.Opened += (_, _) => { if (PresentationSource.FromVisual(_body) is HwndSource source) source.AddHook(ClickThrough); };
        owner.Activated += Update; owner.Deactivated += Update; owner.StateChanged += Update; target.LayoutUpdated += Update;
    }
    private static nint ClickThrough(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0084) { handled = true; return -1; } // WM_NCHITTEST -> HTTRANSPARENT
        if (message == 0x0021) { handled = true; return 3; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE
        return 0;
    }
    public void SetVisible(bool visible) { _requested = visible; Update(null, EventArgs.Empty); }
    private void Update(object? sender, EventArgs args)
    {
        var visible = _requested && _enabled() && _owner.IsActive && _owner.WindowState != WindowState.Minimized && _target.IsVisible && _target.ActualWidth > 50;
        _body.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var x = Math.Max(0, _target.ActualWidth - _body.DesiredSize.Width - Math.Max(32, SystemParameters.VerticalScrollBarWidth + 16)); var y = Math.Max(0, _target.ActualHeight - _body.DesiredSize.Height - 8);
        if (Math.Abs(_popup.HorizontalOffset - x) > .5) _popup.HorizontalOffset = x;
        if (Math.Abs(_popup.VerticalOffset - y) > .5) _popup.VerticalOffset = y;
        if (_popup.IsOpen != visible) _popup.IsOpen = visible;
    }
    public void Dispose() { _requested = false; _popup.IsOpen = false; _owner.Activated -= Update; _owner.Deactivated -= Update; _owner.StateChanged -= Update; _target.LayoutUpdated -= Update; }
}
