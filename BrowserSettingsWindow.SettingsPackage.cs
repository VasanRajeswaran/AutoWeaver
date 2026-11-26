using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// 0.20.6: Export Settings Package / Import Settings Package. One password-protected file carries every user agent, VPN
/// configuration (NordVPN and other WireGuard providers), proxy and network connection to another computer (see
/// <see cref="SettingsPackage"/>). Import shows what is new, already here and conflicting before anything changes, applies
/// everything or nothing, never connects and never changes the active connection. Messages show counts, never names.
/// </summary>
public partial class BrowserSettingsWindow
{
    private SettingsTargets PackageTargets() => new(_settingsStore, CopySettings(_savedSettings), _vpnStore, new NetworkProfileStore());

    private static bool PackageError(Exception ex) => ex is SettingsPackageException or InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or JsonException;

    private async void ExportPackage_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        SettingsStatus.Text = "Reading the saved settings.";
        SettingsPackageContents all;
        try { var targets = PackageTargets(); all = await Task.Run(() => SettingsPackage.Collect(targets)); }
        catch (Exception ex) when (PackageError(ex)) { SettingsStatus.Text = ex.Message; return; }
        if (SettingsPackage.Count(all).Total == 0) { SettingsStatus.Text = "There is nothing to export yet."; return; }
        var choice = AskExport(all);
        if (choice == null) { SettingsStatus.Text = "Export cancelled. Nothing was written."; return; }
        var (contents, password) = choice.Value;
        var dialog = new SaveFileDialog { Filter = SettingsPackage.FileFilter, DefaultExt = SettingsPackage.Extension, AddExtension = true, OverwritePrompt = true, FileName = $"AutoWeaver settings {DateTime.Now:yyyy-MM-dd}{SettingsPackage.Extension}" };
        if (dialog.ShowDialog(this) != true) { SettingsStatus.Text = "Export cancelled. Nothing was written."; return; }
        SettingsStatus.Text = "Encrypting the settings package.";
        try
        {
            var path = dialog.FileName;
            await Task.Run(() => SettingsPackage.WriteFile(path, SettingsPackage.Seal(contents, password)));
        }
        catch (Exception ex) when (PackageError(ex)) { SettingsStatus.Text = "The settings package could not be saved: " + ex.Message; return; }
        SettingsStatus.Text = $"Exported {SettingsPackage.Count(contents).Describe()}. The file holds private keys and passwords, encrypted with your password: keep the password safe, it is needed to import the file.";
    });

    /// <summary>The export dialog: kinds to include (all ticked, with counts) and the password, typed twice.</summary>
    private (SettingsPackageContents Contents, string Password)? AskExport(SettingsPackageContents all)
    {
        var counts = SettingsPackage.Count(all);
        var dialog = PackageDialog("Export Settings Package");
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Text("Save your user agents, VPN configurations and proxies in one file, for example to move them to a server. The file is encrypted with the password you choose here.", muted: true));
        var boxes = new List<(CheckBox Box, SettingsKind Kind)>();
        void Kind(SettingsKind kind, string label, int count)
        {
            if (count == 0) return;
            var box = new CheckBox { Content = label, IsChecked = true, Margin = new Thickness(0, 6, 0, 0) };
            box.SetResourceReference(ForegroundProperty, "Text");
            boxes.Add((box, kind)); panel.Children.Add(box);
        }
        panel.Children.Add(Label("Include"));
        Kind(SettingsKind.UserAgents, SettingsCounts.Plural(counts.UserAgents, "user agent", "user agents"), counts.UserAgents);
        Kind(SettingsKind.VpnConfigurations, new SettingsCounts(0, counts.NordVpn, counts.WireGuard, 0, 0).Describe(), counts.NordVpn + counts.WireGuard);
        Kind(SettingsKind.Proxies, SettingsCounts.Plural(counts.Proxies, "proxy", "proxies"), counts.Proxies);
        Kind(SettingsKind.Connections, SettingsCounts.Plural(counts.Connections, "other network connection", "other network connections") + " (WireGuard and Direct entries)", counts.Connections);
        var summary = Text("", muted: false); summary.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(summary);
        SettingsPackageContents Chosen() => SettingsPackage.Filter(all, boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Kind).ToHashSet());
        void Update() => summary.Text = "Will export: " + SettingsPackage.Count(Chosen()).Describe() + ".";
        foreach (var (box, _) in boxes) { box.Checked += (_, _) => Update(); box.Unchecked += (_, _) => Update(); }
        Update();
        var first = new PasswordBox(); var second = new PasswordBox();
        panel.Children.Add(Label("Password")); panel.Children.Add(first);
        panel.Children.Add(Label("Type the password again")); panel.Children.Add(second);
        panel.Children.Add(Text($"At least {SettingsPackage.MinimumPasswordLength} characters. Without the password the file cannot be opened, and it cannot be recovered.", muted: true));
        var error = ErrorText(); panel.Children.Add(error);
        (SettingsPackageContents, string)? result = null;
        panel.Children.Add(Buttons(dialog, "Export", () =>
        {
            try
            {
                SettingsPackage.ValidateNewPassword(first.Password, second.Password);
                var chosen = Chosen();
                if (SettingsPackage.Count(chosen).Total == 0) throw new InvalidDataException("Tick at least one kind of setting to export.");
                result = (chosen, first.Password); first.Clear(); second.Clear();
                return true;
            }
            catch (InvalidDataException ex) { error.Text = ex.Message; return false; }
        }));
        dialog.Content = panel;
        dialog.Loaded += (_, _) => first.Focus();
        return dialog.ShowDialog() == true ? result : null;
    }

    private async void ImportPackage_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        var open = new OpenFileDialog { Filter = SettingsPackage.FileFilter, Multiselect = false };
        if (open.ShowDialog(this) != true) return;
        byte[] file;
        try { file = SettingsPackage.ReadFile(open.FileName); }
        catch (Exception ex) when (PackageError(ex)) { SettingsStatus.Text = ex.Message; return; }
        SettingsPackageContents? contents = null;
        string? problem = null;
        while (contents == null)
        {
            var password = AskPassword(problem);
            if (password == null) { SettingsStatus.Text = "Import cancelled. Nothing was changed."; return; }
            SettingsStatus.Text = "Opening the settings package.";
            try { contents = await Task.Run(() => SettingsPackage.Open(file, password)); }
            catch (SettingsPackageException ex) when (ex.Error == SettingsPackageError.WrongPasswordOrChanged) { problem = ex.Message; }
            catch (Exception ex) when (PackageError(ex)) { SettingsStatus.Text = ex.Message; return; }
        }
        ImportPlan plan;
        var targets = PackageTargets();
        try { plan = await Task.Run(() => SettingsPackage.Plan(contents, targets)); }
        catch (Exception ex) when (PackageError(ex)) { SettingsStatus.Text = ex.Message; return; }
        if (plan.Count(ImportStatus.New) == 0 && plan.Count(ImportStatus.Conflict) == 0)
        { SettingsStatus.Text = $"Everything in this package ({plan.Counts.Describe()}) is already here. Nothing was changed."; return; }
        var choice = AskImport(plan);
        if (choice == null) { SettingsStatus.Text = "Import cancelled. Nothing was changed."; return; }
        // The connected VPN configuration is never replaced (its conflicts keep both), so the active connection stays as it is.
        var inUse = new HashSet<string>(StringComparer.Ordinal);
        if (_engine.Vpn.ProfileId is { Length: > 0 } active) inUse.Add(active);
        SettingsStatus.Text = "Importing the settings.";
        ImportResult result;
        try { result = await Task.Run(() => SettingsPackage.Apply(contents, targets, choice.Value, inUse)); }
        catch (Exception ex) when (PackageError(ex)) { SettingsStatus.Text = ex.Message; return; }
        if (result.Browser != null)
        {
            _savedSettings = CopySettings(result.Browser);
            _applied(CopySettings(result.Browser));
            var selected = Agent?.Id ?? _savedSettings.SelectedProfileId;
            _agents.Clear();
            foreach (var profile in _savedSettings.Profiles)
                _agents.Add(new UserAgentProfile { Id = profile.Id, Name = profile.Name, UserAgent = profile.UserAgent, AutoUpdateVersion = UserAgentVersions.ShouldUpdate(profile) });
            AgentsList.SelectedItem = _agents.FirstOrDefault(a => a.Id == selected) ?? _agents.FirstOrDefault();
        }
        RefreshVpn();
        if (ProxyTab.Content != null) ProxyTab.Content = new ProxySettingsPanel(ProxyBrowse); // its list was loaded before the import
        SettingsStatus.Text = "Imported: " + result.Describe() + " Secrets are now protected for this Windows user. No VPN was connected and the current connection did not change.";
    });

    private string? AskPassword(string? problem)
    {
        var dialog = PackageDialog("Import Settings Package");
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Text("Type the password that was chosen when this package was exported.", muted: true));
        var box = new PasswordBox();
        panel.Children.Add(Label("Password")); panel.Children.Add(box);
        var error = ErrorText(); error.Text = problem ?? ""; panel.Children.Add(error);
        string? result = null;
        panel.Children.Add(Buttons(dialog, "Open", () =>
        {
            if (box.Password.Length == 0) { error.Text = "Type the password."; return false; }
            result = box.Password; box.Clear(); return true;
        }));
        dialog.Content = panel;
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true ? result : null;
    }

    /// <summary>The import summary: new, already here (skipped) and conflicting; for conflicts, keep both (default) or replace.</summary>
    private ConflictChoice? AskImport(ImportPlan plan)
    {
        var dialog = PackageDialog("Import Settings Package");
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Text($"This package holds {plan.Counts.Describe()}.", muted: false));
        panel.Children.Add(Label("What will happen"));
        panel.Children.Add(Text(plan.Summary(), muted: false));
        var keepBoth = new RadioButton { Content = "Keep both: the imported one gets a new name, for example \"(imported)\"", IsChecked = true, GroupName = "PackageConflicts", Margin = new Thickness(0, 6, 0, 0) };
        var replace = new RadioButton { Content = "Replace the one here with the imported one", GroupName = "PackageConflicts", Margin = new Thickness(0, 6, 0, 0) };
        if (plan.Count(ImportStatus.Conflict) > 0)
        {
            panel.Children.Add(Label("Same name, different settings"));
            foreach (var r in new[] { keepBoth, replace }) { r.SetResourceReference(ForegroundProperty, "Text"); panel.Children.Add(r); }
            panel.Children.Add(Text("A VPN configuration that is connected now is never replaced; it keeps both.", muted: true));
        }
        var drafts = _agents.Select(a => (a.Id, a.Name, a.UserAgent)).SequenceEqual(_savedSettings.Profiles.Select(p => (p.Id, p.Name, p.UserAgent)));
        if (!drafts && plan.Items.Any(i => i.Kind == SettingsKind.UserAgents && i.Status != ImportStatus.Identical))
            panel.Children.Add(Text("Unsaved changes to user agents in this window will be discarded. Cancel and choose Save & apply first to keep them.", muted: false, warning: true));
        panel.Children.Add(Text("Imported secrets are protected for this Windows user. No VPN is connected, and the current connection, the default connection and the selected user agent do not change. If anything fails, nothing is imported.", muted: true));
        ConflictChoice? result = null;
        panel.Children.Add(Buttons(dialog, "Import", () => { result = replace.IsChecked == true ? ConflictChoice.Replace : ConflictChoice.KeepBoth; return true; }));
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return dialog.ShowDialog() == true ? result : null;
    }

    private Window PackageDialog(string title)
    {
        var dialog = new Window { Title = "AutoWeaver · " + title, Width = 540, SizeToContent = SizeToContent.Height, MaxHeight = 720, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        dialog.SetResourceReference(StyleProperty, typeof(Window));
        return dialog;
    }

    private static TextBlock Text(string text, bool muted, bool warning = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        if (warning) block.Foreground = UiTheme.Warning;
        else if (muted) block.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return block;
    }

    private static TextBlock Label(string text)
    {
        var block = new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 2) };
        block.SetResourceReference(StyleProperty, "Label");
        return block;
    }

    private static TextBlock ErrorText() => new() { Foreground = UiTheme.Error, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    private static WrapPanel Buttons(Window dialog, string confirm, Func<bool> accept)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = confirm, IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "Primary");
        ok.Click += (_, _) => { if (accept()) dialog.DialogResult = true; };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        panel.Children.Add(ok); panel.Children.Add(cancel);
        return panel;
    }
}
