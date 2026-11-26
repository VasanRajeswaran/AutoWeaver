using System.Windows;
using System.Windows.Controls;

namespace AutoWeaver;

/// <summary>
/// Asks for the values of runtime {{variables}} nothing in the workflow supplies: before a run starts, and (0.20.4) on
/// Resume for variables that edits made while the run was paused introduced. Values stay in memory for the run.
/// </summary>
public sealed class VariableDialog : Window
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PasswordBox> _fields = new(StringComparer.Ordinal);
    private readonly Button _accept;

    /// <summary>Checks only: called once the dialog is showing, so a check can answer it as a person would.</summary>
    internal static Action<VariableDialog>? ShownForChecks { get; set; }
    internal IReadOnlyCollection<string> Names => _fields.Keys;
    internal string AcceptLabel => _accept.Content as string ?? "";
    /// <summary>Checks only: types a value into a field and presses the button a person would press.</summary>
    internal void AnswerForChecks(IReadOnlyDictionary<string, string>? values)
    {
        if (values == null) { DialogResult = false; return; }
        foreach (var (name, value) in values) if (_fields.TryGetValue(name, out var field)) field.Password = value;
        _accept.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    public VariableDialog(IEnumerable<string> names, bool resuming = false)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = resuming ? "New runtime variables" : "Runtime variables"; Width = 420; SizeToContent = SizeToContent.Height; MaxHeight = 700; ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(UiTheme.PageTitle(resuming ? "Values for the new variables" : "Values for this run"));
        panel.Children.Add(UiTheme.Help(resuming
            ? "Steps edited while the run was paused use these variables. The values stay in memory for this run and are never saved in the workflow. Cancel keeps the run paused."
            : "These values stay in memory and are never saved in the workflow."));
        foreach (var name in names)
        {
            panel.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 10, 0, 6) });
            var input = new PasswordBox(); _fields[name] = input; panel.Children.Add(input);
        }
        var button = _accept = new Button { Content = resuming ? "Resume" : "Start replay", IsDefault = true };
        button.SetResourceReference(StyleProperty, "Primary");
        button.Click += (_, _) => { foreach (var item in _fields) Values[item.Key] = item.Value.Password; DialogResult = true; };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        cancel.SetResourceReference(StyleProperty, "Secondary");
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0), Children = { button, cancel } }); Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += (_, _) => { if (ShownForChecks is { } answer) Dispatcher.BeginInvoke(() => answer(this)); };    }
}
