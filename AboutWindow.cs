using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AutoWeaver.Services;
using System.Windows.Media.Animation;

namespace AutoWeaver;

/// <summary>
/// About AutoWeaver: the app icon (which flips in on the first visit of a session), the version, the browser
/// engine and its updates, and the workflow folder.
/// </summary>
public sealed class AboutWindow : Window
{
    public const string Copyright = "Copyright © Vasan Rajeswaran Code Labs";

    public AboutWindow(string dataFolder)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "About AutoWeaver"; Width = 420; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var muted = (Brush)Application.Current.Resources["Muted"];
        var version = typeof(AboutWindow).Assembly.GetName().Version;

        var panel = new StackPanel { Margin = new Thickness(26, 22, 26, 20) };
        panel.Children.Add(new Border { Margin = new Thickness(0, 4, 0, 14), Child = Logo() });
        panel.Children.Add(new TextBlock { Text = "AutoWeaver", FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = $"Version {version?.ToString(3)}", Foreground = muted, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(new TextBlock { Text = "Record, weave and replay browser workflows.", Foreground = muted, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 16) });

        panel.Children.Add(EngineSection(muted));

        var folder = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var open = new Button { Content = "Open", Style = (Style)Application.Current.Resources["Small"], Margin = new Thickness(8, 0, 0, 0), ToolTip = "Open the folder in Explorer" };
        open.Click += (_, _) => { Directory.CreateDirectory(dataFolder); Process.Start(new ProcessStartInfo("explorer.exe", dataFolder) { UseShellExecute = true }); };
        DockPanel.SetDock(open, Dock.Right);
        folder.Children.Add(open);
        folder.Children.Add(new TextBlock { Text = "Workflows: " + dataFolder, Foreground = muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, ToolTip = dataFolder });
        panel.Children.Add(folder);

        panel.Children.Add(new TextBlock { Text = Copyright, Foreground = muted, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) });
        var close = new Button { Content = "Close", Width = 96, IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        close.Click += (_, _) => Close();
        panel.Children.Add(close);
        Content = panel;
    }


    private static readonly Brush UpToDateBrush = (SolidColorBrush)Application.Current.Resources["Success"], UpdateBrush = (SolidColorBrush)Application.Current.Resources["Warning"], LinkBrush = (SolidColorBrush)Application.Current.Resources["AccentText"];

    /// <summary>The automation engine in use, its update state and any newer releases, with a manual check.</summary>
    private FrameworkElement EngineSection(Brush muted)
    {
        var box = new Border { BorderBrush = (Brush)Application.Current.Resources["Line"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 14) };
        var stack = new StackPanel();
        box.Child = stack;
        stack.Children.Add(new TextBlock { Text = "Browser engine", FontWeight = FontWeights.SemiBold, FontSize = 12 });
        stack.Children.Add(new TextBlock { Text = $"{EngineUpdateService.InstalledDescription} · Chromium, runs with the installed Microsoft Edge", Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var releases = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var note = new TextBlock { Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        stack.Children.Add(status); stack.Children.Add(releases); stack.Children.Add(note);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var check = new Button { Content = "Check for updates", Style = (Style)Application.Current.Resources["Small"], ToolTip = "Compare this engine with the latest release on " + EngineUpdateService.RepositoryUrl };
        var notes = new Button { Content = "Releases", Style = (Style)Application.Current.Resources["Small"], Margin = new Thickness(8, 0, 0, 0), ToolTip = EngineUpdateService.ReleasesUrl };
        notes.Click += (_, _) => OpenUrl(EngineUpdateService.ReleasesUrl);
        buttons.Children.Add(check); buttons.Children.Add(notes);
        stack.Children.Add(buttons);

        void Show(EngineUpdateResult result)
        {
            var engine = EngineUpdateService.EngineName;
            var latest = result.Latest?.ToString(3);
            check.IsEnabled = result.State != EngineUpdateState.Checking;
            (status.Text, status.Foreground) = result.State switch
            {
                EngineUpdateState.UpToDate => ($"● Up to date. {engine} {latest} is the latest release.", UpToDateBrush),
                EngineUpdateState.UpdateAvailable => ($"● Update available: {engine} {latest}.", UpdateBrush),
                EngineUpdateState.Checking => ("Checking for updates", muted),
                EngineUpdateState.Failed => ("Could not check for updates. " + result.Error, muted),
                _ => ("Not checked yet.", muted)
            };
            if (result.CheckedAt is { } at && result.State != EngineUpdateState.Checking) status.Text += $"  (checked {at:t})";

            releases.Children.Clear();
            if (result.State == EngineUpdateState.UpdateAvailable)
                foreach (var release in result.Newer.Take(5))
                {
                    var link = new Hyperlink(new Run(release.Tag + (release.Published is { } p ? " · released " + p.ToLocalTime().ToString("d MMM yyyy") : ""))) { Foreground = LinkBrush, ToolTip = release.Url };
                    var url = release.Url;
                    link.Click += (_, _) => OpenUrl(url);
                    releases.Children.Add(new TextBlock(link) { FontSize = 11, Margin = new Thickness(0, 1, 0, 1) });
                }

            note.Visibility = result.State == EngineUpdateState.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
            note.Text = result.DotNetPackageReady
                ? $"To install it, update the {engine} NuGet package in AutoWeaver.csproj to {latest} and rebuild AutoWeaver."
                : result.LatestDotNetPackage is { } pkg
                    ? $"The .NET package AutoWeaver uses is not published for {latest} yet (latest on NuGet: {pkg.ToString(3)}). It usually follows within a few days."
                    : $"To install it, update the {engine} NuGet package in AutoWeaver.csproj once {latest} is published and rebuild AutoWeaver.";
        }

        void OnChanged(EngineUpdateResult result) { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => Show(result)); }
        EngineUpdateService.Changed += OnChanged;
        Closed += (_, _) => EngineUpdateService.Changed -= OnChanged;
        check.Click += (_, _) => _ = EngineUpdateService.CheckAsync();
        Show(EngineUpdateService.Current);
        return box;
    }

    private static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    /// <summary>Plays once per app session, on the first visit to About; clicking the icon replays it.</summary>
    private static bool _flipShown;

    /// <summary>
    /// The app icon. On the first About of a session it flips in: it turns edge-on twice like a coin spun
    /// on its vertical axis, then settles with a small bounce. Cheap: one transform, about a second and a half.
    /// </summary>
    private FrameworkElement Logo()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWeaver.png");
        var image = new Image { Width = 104, Height = 104, HorizontalAlignment = HorizontalAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "AutoWeaver" };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        try
        {
            var source = new System.Windows.Media.Imaging.BitmapImage();
            source.BeginInit(); source.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; source.DecodePixelWidth = 208; source.UriSource = new Uri(path); source.EndInit(); source.Freeze();
            image.Source = source;
        }
        catch (Exception ex) when (ex is IOException or UriFormatException or NotSupportedException or UnauthorizedAccessException) { image.Visibility = Visibility.Collapsed; }
        var scale = new ScaleTransform(1, 1);
        image.RenderTransformOrigin = new Point(.5, .5);
        image.RenderTransform = scale;
        void Flip()
        {
            static KeyTime At(double seconds) => KeyTime.FromTimeSpan(TimeSpan.FromSeconds(seconds));
            var turn = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1.45) };
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            turn.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, At(0)));
            turn.KeyFrames.Add(new EasingDoubleKeyFrame(1, At(.2), ease));
            turn.KeyFrames.Add(new EasingDoubleKeyFrame(0, At(.38), ease));
            turn.KeyFrames.Add(new EasingDoubleKeyFrame(1, At(.58), ease));
            turn.KeyFrames.Add(new EasingDoubleKeyFrame(0, At(.8), ease));
            turn.KeyFrames.Add(new EasingDoubleKeyFrame(1, At(1.45), new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 1, Springiness = 5 }));
            var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1.45) };
            bounce.KeyFrames.Add(new DiscreteDoubleKeyFrame(.86, At(0)));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, At(.8), ease));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1, At(1.45), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .5 }));
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(.25));
            foreach (var timeline in new Timeline[] { turn, bounce, fade }) Timeline.SetDesiredFrameRate(timeline, 60);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, turn);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
            image.BeginAnimation(OpacityProperty, fade);
        }
        image.MouseLeftButtonUp += (_, _) => Flip();
        if (!_flipShown)
        {
            _flipShown = true;
            image.Opacity = 0; scale.ScaleX = 0;
            Loaded += (_, _) => Flip();
        }
        return image;
    }
}
