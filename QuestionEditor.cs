using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Shared, explicit editor: the original question is never overwritten.</summary>
public sealed class QuestionEditor : StackPanel
{
    private readonly TextBox _pattern;
    private readonly CheckBox _prefix;
    private readonly (string Text, bool Prefix) _recorded;
    public QuestionEditor(WorkflowStep step)
    {
        _recorded = QuestionMatching.Recorded(step);
        _prefix = new CheckBox { Content = "Match only this beginning of the question", IsChecked = step.Question?.Prefix ?? _recorded.Prefix, Margin = new(0, 9, 0, 4) };
        Children.Add(new TextBlock { Text = "Question matching", FontSize = 17, Margin = new(0, 16, 0, 6) });
        Children.Add(new TextBlock { Text = _recorded.Text.Length == 0 ? "No question was captured. Pick a target inside the question to record its context."
            : "Recorded question" + (_recorded.Prefix ? " · only the beginning was saved" : ""), TextWrapping = TextWrapping.Wrap, Opacity = .8 });
        var original = new TextBox { Text = _recorded.Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 5, 0, 10) };
        System.Windows.Automation.AutomationProperties.SetName(original, "Original recorded question");
        Children.Add(original);
        Children.Add(new TextBlock { Text = "Question to match", Margin = new(0, 3, 0, 5) });
        _pattern = new TextBox { Text = step.Question?.Pattern ?? _recorded.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 70, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(_pattern, "Question to match; select changing wording and choose Ignore selected wording");
        Children.Add(_pattern);
        var buttons = new WrapPanel { Margin = new(0, 7, 0, 5) };
        var ignore = new Button { Content = "Ignore wording ($IGNORE$)", ToolTip = "Replace the selected words (or word at the cursor) with $IGNORE$", Margin = new(0, 0, 8, 0) };
        ignore.Click += (_, _) => IgnoreSelection(); buttons.Children.Add(ignore);
        var reset = new Button { Content = "Reset to recorded question" };
        reset.Click += (_, _) => { _pattern.Text = _recorded.Text; _prefix.IsChecked = _recorded.Prefix; }; buttons.Children.Add(reset);
        Children.Add(buttons);
        Children.Add(new TextBlock { Text = "$IGNORE$ matches one changing phrase, such as a supermarket name (1–120 characters). You can also type it. Keep the wording on both sides; the answer itself still has to match.", TextWrapping = TextWrapping.Wrap, Opacity = .8 });
        Children.Add(_prefix);
        Children.Add(new TextBlock { Text = "For an older truncated recording, keep this checked. If you enter the complete question, uncheck it to require the full text.", TextWrapping = TextWrapping.Wrap, Opacity = .8 });
        var menu = new ContextMenu();
        var menuIgnore = new MenuItem { Header = "Ignore this wording ($IGNORE$)" }; menuIgnore.Click += (_, _) => IgnoreSelection(); menu.Items.Add(menuIgnore);
        menu.Items.Add(new Separator());
        foreach (var entry in new[] { ("Cut", ApplicationCommands.Cut), ("Copy", ApplicationCommands.Copy), ("Paste", ApplicationCommands.Paste), ("Select all", ApplicationCommands.SelectAll) })
            menu.Items.Add(new MenuItem { Header = entry.Item1, Command = entry.Item2, CommandTarget = _pattern });
        _pattern.ContextMenu = menu;
    }
    private void IgnoreSelection()
    {
        if (_pattern.SelectionLength == 0)
        {
            var text = _pattern.Text; var start = Math.Min(_pattern.CaretIndex, text.Length); var end = start;
            static bool Part(char c) => !char.IsWhiteSpace(c) && c is not (',' or ';' or ':' or '?' or '(' or ')');
            while (start > 0 && Part(text[start - 1])) start--;
            while (end < text.Length && Part(text[end])) end++;
            _pattern.Select(start, end - start);
        }
        if (_pattern.SelectionLength == 0) { _pattern.Focus(); return; }
        var at = _pattern.SelectionStart;
        _pattern.SelectedText = QuestionMatching.Marker;
        _pattern.Focus(); _pattern.Select(at, QuestionMatching.Marker.Length);
    }
    public QuestionMatch? Read()
    {
        var text = QuestionMatching.Clean(_pattern.Text);
        if (text == _recorded.Text && (_prefix.IsChecked == true) == _recorded.Prefix) return null;
        var result = new QuestionMatch { Pattern = text, Prefix = _prefix.IsChecked == true };
        if (QuestionMatching.Error(result) is { } error) throw new InvalidOperationException(error);
        return result;
    }
}
