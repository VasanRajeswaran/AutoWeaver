using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;
public partial class DebugReviewWindow : Window
{
    private readonly Action<DebugFrame, WorkflowStep> _insert;
    private readonly Dictionary<string, double> _scrollPositions = new();
    public DebugReviewWindow(DebugTraceSession trace, string? selectedStep, Action<DebugFrame, WorkflowStep> insert)
    {
        InitializeComponent(); _insert = insert;
        Frames.ItemsSource = trace.Frames;
        Frames.SelectedItem = trace.Frames.LastOrDefault(f => f.StepId == selectedStep) ?? trace.Frames.LastOrDefault();
    }
    private void FrameChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Frames.SelectedItem is not DebugFrame frame) return;
        var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(frame.ImagePath); bitmap.EndInit(); bitmap.Freeze(); Preview.Source = bitmap;
        Targets.ItemsSource = frame.Targets; Targets.SelectedIndex = frame.Targets.Count > 0 ? 0 : -1;
    }
    private void PreviewClick(object sender, MouseButtonEventArgs e)
    {
        if (Frames.SelectedItem is not DebugFrame frame || Preview.Source is not BitmapSource image) return;
        var scale = Math.Min(Preview.ActualWidth / image.PixelWidth, Preview.ActualHeight / image.PixelHeight);
        var point = e.GetPosition(Preview);
        var x = (point.X - (Preview.ActualWidth - image.PixelWidth * scale) / 2) / (image.PixelWidth * scale) * frame.Width;
        var y = (point.Y - (Preview.ActualHeight - image.PixelHeight * scale) / 2) / (image.PixelHeight * scale) * frame.Height;
        var target = frame.Targets.Where(t => x >= t.X && x <= t.X+t.Width && y >= t.Y && y <= t.Y+t.Height).OrderBy(t => t.Width*t.Height).FirstOrDefault();
        if (target == null) { Status.Text = "No captured interactive element at this point. Select another capture or record in the live browser."; return; }
        Targets.SelectedItem = target;
        if (RecordActions.IsChecked == true) Insert("click");
    }
    private void PreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if (RecordActions.IsChecked != true) return;
        e.Handled = true; Insert("scroll", -e.Delta * 3);
    }
    private void Insert_Click(object sender, RoutedEventArgs e) => Insert(((ComboBoxItem)ActionKind.SelectedItem).Content.ToString()!);
    private void Insert(string kind, double? scroll = null)
    {
        if (Frames.SelectedItem is not DebugFrame frame) return;
        var target = Targets.SelectedItem as DebugTarget;
        if (kind != "scroll" && target == null) { Status.Text = "Select a recorded element first."; return; }
        if (kind == "scroll" && scroll == null)
        {
            if (!double.TryParse(Value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var distance) || !double.IsFinite(distance))
            { Status.Text = "Enter a scroll distance in pixels, for example 500 or -500."; return; }
            scroll = distance;
        }
        var step = new WorkflowStep { Kind = kind, Label = kind == "scroll" ? "Scroll page" : kind + " " + target!.Name,
            Selector = kind == "scroll" ? "" : target!.Selector, Url = frame.Url, Value = kind is "fill" or "key" ? Value.Text : "",
            X = kind == "scroll" ? frame.ScrollX : target!.X + target.Width/2,
            Y = kind == "scroll" ? Math.Max(0, _scrollPositions.GetValueOrDefault(frame.PagePath, frame.ScrollY) + scroll!.Value) : target!.Y + target.Height/2, DelayMs = 350 };
        _insert(frame, step);
        if (kind == "scroll") _scrollPositions[frame.PagePath] = step.Y;
        Status.Text = "Inserted: " + step.Label + ". No action was sent to the website. Save the workflow to keep this edit.";
    }
}
