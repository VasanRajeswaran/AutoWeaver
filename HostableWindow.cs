using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>
/// A settings window that can also be shown as a page of the unified <see cref="SettingsWindow"/>. Shown on its own it is an
/// ordinary window. Hosted, it is never shown: the Settings window takes its content (or parts of it), and this class keeps
/// the window's behaviour working there:
/// <list type="bullet">
/// <item>dialogs it opens are owned by the Settings window (<see cref="DialogOwner"/>);</item>
/// <item>handlers registered with <see cref="WhenShown"/> run when its content is first shown;</item>
/// <item>"save and close" (<see cref="Accept"/>) reports the save instead of closing;</item>
/// <item>its Closing handlers can keep the Settings window open (an install or test is still running), and its Closed
/// handlers run when the Settings window closes.</item>
/// </list>
/// </summary>
public class HostableWindow : Window
{
    private readonly List<RoutedEventHandler> _shown = new();
    private bool _shownRaised;

    /// <summary>The Settings window this window's content is shown in; null when it is shown on its own.</summary>
    internal Window? Host { get; private set; }
    internal bool IsHosted => Host != null;

    /// <summary>The owner for dialogs this window opens: the Settings window when hosted.</summary>
    protected Window DialogOwner => Host ?? this;

    /// <summary>Hosted only: a page saved its settings (the message says what was saved).</summary>
    internal event Action<string>? Saved;

    /// <summary>Runs <paramref name="handler"/> when the window is shown, or when its content is first shown in Settings.</summary>
    protected void WhenShown(RoutedEventHandler handler) { _shown.Add(handler); Loaded += handler; }

    /// <summary>"Save" in a window that closes when saved: closes with OK on its own, reports the save when hosted.</summary>
    protected void Accept(string message)
    {
        if (Host != null) Saved?.Invoke(message);
        else DialogResult = true;
    }

    /// <summary>Hands this window to <paramref name="host"/>; take the parts to show with <see cref="TakeContent"/>.</summary>
    internal void AttachTo(Window host) => Host = host;

    /// <summary>
    /// Detaches <paramref name="part"/> (the window's content when null) for the Settings window to show. The page's own
    /// big title, its Close/Cancel buttons and its default-button behaviour are removed: the Settings window has its own.
    /// </summary>
    internal FrameworkElement TakeContent(FrameworkElement? part = null, bool pad = true)
    {
        var element = part ?? (FrameworkElement)Content;
        switch (LogicalTreeHelper.GetParent(element))
        {
            case Window w when ReferenceEquals(w.Content, element): w.Content = null; break;
            case ContentControl c: c.Content = null; break;
            case Panel p: p.Children.Remove(element); break;
            case Decorator d: d.Child = null; break;
        }
        Embed(element, pad);
        RoutedEventHandler? first = null;
        first = (_, _) =>
        {
            element.Loaded -= first;
            if (_shownRaised) return;
            _shownRaised = true;
            foreach (var handler in _shown) handler(this, new RoutedEventArgs(LoadedEvent, this));
        };
        element.Loaded += first;
        return element;
    }

    /// <summary>True when the window may be released now (its Closing handlers did not cancel, e.g. nothing is installing).</summary>
    internal bool CanRelease()
    {
        var args = new CancelEventArgs();
        OnClosing(args);
        return !args.Cancel;
    }

    /// <summary>The Settings window closed: runs the window's Closed handlers (timers stop, subscriptions end).</summary>
    internal void Release()
    {
        var closed = false;
        Closed += (_, _) => closed = true;
        try { Close(); } catch (InvalidOperationException) { }
        if (!closed) OnClosed(EventArgs.Empty);
    }

    /// <summary>Removes what the Settings window replaces: the first page title, Close/Cancel buttons, Enter/Esc defaults.</summary>
    private static void Embed(DependencyObject root, bool pad)
    {
        var titleHidden = false;
        void Walk(DependencyObject node)
        {
            switch (node)
            {
                case TextBlock t when !titleHidden && (t.FontSize >= 20 || ReferenceEquals(t.Style, Application.Current?.TryFindResource("PageTitle"))):
                    t.Visibility = Visibility.Collapsed; titleHidden = true; break;
                case Button b:
                    b.IsDefault = false;
                    if (b.IsCancel || b.Content is "Close") { b.IsCancel = false; b.Visibility = Visibility.Collapsed; }
                    break;
            }
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()) Walk(child);
        }
        Walk(root);
        // Margins were meant for a window edge: every page gets the same padding (inside its scroll area, so the scroll bar
        // stays at the edge).
        if (!pad) return;
        var padded = root is ScrollViewer { Content: FrameworkElement inner } ? inner : root as FrameworkElement;
        if (padded != null) padded.Margin = PagePadding;
    }

    /// <summary>The padding of every page in the Settings window (it lines up with the page header).</summary>
    internal static readonly Thickness PagePadding = new(32, 8, 32, 28);
}
