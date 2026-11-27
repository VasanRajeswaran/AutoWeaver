using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>
/// The design system's message and confirmation dialog: a drop-in for MessageBox.Show (same arguments and results), drawn
/// with the app's surfaces and button family instead of the light Win32 box. The caption is the window title; the body is
/// just the message and identical buttons. Enter chooses the default button (the first, unless the caller names another) as MessageBox does; Esc
/// chooses Cancel, else No, else OK, so a dialog can always be dismissed from the keyboard. If the themed window cannot be
/// shown (for example while the app is shutting down), the system MessageBox is used so a message is never lost.
/// </summary>
public static class UiDialog
{
    public static MessageBoxResult Show(string text) => Show(null, text, "AutoWeaver");
    public static MessageBoxResult Show(string text, string caption) => Show(null, text, caption);
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons) => Show(null, text, caption, buttons);
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons, MessageBoxImage image) => Show(null, text, caption, buttons, image);
    public static MessageBoxResult Show(Window? owner, string text) => Show(owner, text, "AutoWeaver");

    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None)
        => Show(owner, text, caption, buttons, image, MessageBoxResult.None);

    /// <summary>As MessageBox: <paramref name="defaultResult"/> is the button Enter chooses and that has focus (e.g. No for risky actions).</summary>
    /// <summary>Checks only: dialogs are recorded and dismissed (their default answer) instead of waiting for a person.</summary>
    internal static bool SuppressForChecks { get; set; }
    internal static readonly List<string> SuppressedForChecks = new();

    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        if (SuppressForChecks && Services.TestIsolation.Active)
        {
            lock (SuppressedForChecks) SuppressedForChecks.Add(caption + ": " + text);
            return defaultResult != MessageBoxResult.None ? defaultResult : buttons is MessageBoxButton.OK ? MessageBoxResult.OK : buttons is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel ? MessageBoxResult.Cancel : MessageBoxResult.No;
        }
        try
        {
            if (Application.Current?.Dispatcher is not { } d || !d.CheckAccess() || Application.Current.Resources["Primary"] == null) throw new InvalidOperationException();
            return ShowThemed(owner, text, caption, buttons, image, defaultResult);
        }
        catch (Exception)
        {
            return owner != null ? MessageBox.Show(owner, text, caption, buttons, image, defaultResult) : MessageBox.Show(text, caption, buttons, image, defaultResult);
        }
    }

    private static MessageBoxResult ShowThemed(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
    {
        owner ??= Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        if (owner is { IsLoaded: false } or { IsVisible: false }) owner = null;
        var window = Create(owner, text, caption, buttons, image, defaultResult, out var result);
        if (image is MessageBoxImage.Error or MessageBoxImage.Warning) System.Media.SystemSounds.Exclamation.Play();
        window.ShowDialog();
        return result();
    }

    /// <summary>Builds the dialog window without showing it (the layout check captures it); <paramref name="result"/> reads the choice.</summary>
    internal static Window Create(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult, out Func<MessageBoxResult> result)
    {
        var chosen = buttons is MessageBoxButton.OK ? MessageBoxResult.OK : buttons is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel ? MessageBoxResult.Cancel : MessageBoxResult.No;
        var window = new Window
        {
            Title = caption, Width = 460, SizeToContent = SizeToContent.Height, MaxHeight = 640, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = owner == null,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen, Owner = owner,
        };
        window.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
        AutomationProperties.SetName(window, caption);

        // The caption is the window title only: no second heading and no status badge inside the dialog.
        var root = new DockPanel { Margin = new Thickness(22, 20, 22, 18) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);

        var body = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
            Foreground = UiTheme.Text, FontSize = 13, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 440, IsTabStop = false,
        };
        AutomationProperties.SetName(body, "Message");
        root.Children.Add(body);

        (string Label, MessageBoxResult Result)[] set = buttons switch
        {
            MessageBoxButton.OKCancel => [("OK", MessageBoxResult.OK), ("Cancel", MessageBoxResult.Cancel)],
            MessageBoxButton.YesNo => [("Yes", MessageBoxResult.Yes), ("No", MessageBoxResult.No)],
            MessageBoxButton.YesNoCancel => [("Yes", MessageBoxResult.Yes), ("No", MessageBoxResult.No), ("Cancel", MessageBoxResult.Cancel)],
            _ => [("OK", MessageBoxResult.OK)],
        };
        if (!set.Any(x => x.Result == defaultResult)) defaultResult = set[0].Result;
        // Every button has the same style. None is focused on open, so no button starts out looking different from the
        // others; Enter still chooses the default and Tab reaches the buttons (the focus ring then shows where you are).
        foreach (var (label, value) in set)
        {
            var b = new Button { Content = label, MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsDefault = value == defaultResult };
            b.SetResourceReference(FrameworkElement.StyleProperty, "Secondary");
            AutomationProperties.SetName(b, label);
            b.Click += (_, _) => { chosen = value; window.Close(); };
            actions.Children.Add(b);
        }
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; window.Close(); } // chosen already holds the dismiss value
            else if (e.Key == Key.Enter && Keyboard.FocusedElement is not Button) { chosen = defaultResult; e.Handled = true; window.Close(); }
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && !body.IsKeyboardFocusWithin) { Clipboard.SetText(caption + "\n\n" + text); e.Handled = true; }
        };
        window.Content = root;
        result = () => chosen;
        return window;
    }
}
