using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver;

/// <summary>
/// A website's alert, confirm, prompt or "leave this page?" dialog in the Studio, shown by AutoWeaver while the person is
/// browsing or recording (the browser's own dialogs are turned off so that a dialog during a run can never block it).
/// The website's text is shown as plain text, with the site's address, so a page cannot pass it off as AutoWeaver's.
/// </summary>
internal static class StudioScriptDialog
{
    /// <summary>Shows the dialog; returns whether it was accepted and the text entered (prompts).</summary>
    public static (bool Accepted, string Text) Show(Window? owner, CoreWebView2ScriptDialogKind kind, string uri, string message, string defaultText)
    {
        var site = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.Host : "this page";
        var panel = new StackPanel { Margin = new Thickness(20), MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = kind == CoreWebView2ScriptDialogKind.Beforeunload ? "Leave this page? Changes you made may not be saved." : message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        TextBox? input = null;
        if (kind == CoreWebView2ScriptDialogKind.Prompt)
        {
            input = new TextBox { Text = defaultText, MinWidth = 320, Margin = new Thickness(0, 0, 0, 12) };
            AutomationProperties.SetName(input, "Text requested by the website");
            panel.Children.Add(input);
        }
        var ok = new Button { Content = kind == CoreWebView2ScriptDialogKind.Beforeunload ? "Leave" : "OK", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        if (kind != CoreWebView2ScriptDialogKind.Alert)
        {
            var cancel = new Button { Content = kind == CoreWebView2ScriptDialogKind.Beforeunload ? "Stay" : "Cancel", IsCancel = true };
            cancel.SetResourceReference(FrameworkElement.StyleProperty, "Secondary");
            buttons.Children.Add(cancel);
        }
        else ok.IsCancel = true;
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Owner = owner, Title = site + " says", SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen, Content = panel, ShowInTaskbar = false
        };
        dialog.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { if (input != null) { input.Focus(); input.SelectAll(); } else ok.Focus(); };
        var accepted = dialog.ShowDialog() == true || kind == CoreWebView2ScriptDialogKind.Alert;
        return (accepted, input?.Text ?? "");
    }
}
