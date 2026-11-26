using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Browser &amp; VPN › Proxies: HTTP, HTTPS and SOCKS5 proxies with an IP address (or host name), port, username and
/// password, used like a VPN server: for workflow runs and for browsing in the Studio. The browser only ever talks to
/// AutoWeaver's local gateway, which signs in to the proxy, so the password never reaches the browser and SOCKS5 sign-in
/// works. Passwords are stored encrypted for this Windows account. A proxy is checked before use and a failure never
/// switches to the normal connection.
/// </summary>
public sealed class ProxySettingsPanel : UserControl
{
    private readonly NetworkProfileStore _store = new();
    private NetworkSettings _settings;
    private readonly ListBox _list = new() { Height = 300 };
    private readonly TextBox _name = new(), _host = new(), _port = new() { Width = 90, HorizontalAlignment = HorizontalAlignment.Left }, _user = new();
    private readonly PasswordBox _password = new();
    private readonly ComboBox _type = new() { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _passwordNote = new() { FontSize = 11 }, _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox _forRuns = new() { Content = "Use this proxy for workflow runs (instead of the VPN)", Margin = new Thickness(0, 10, 0, 0) };
    private readonly CheckBox _underKillSwitch = new() { Content = "Allow while the network kill switch is on", Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _killSwitchNote = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 2, 0, 0) };
    private readonly TextBlock _dnsNote = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Warning, Margin = new Thickness(0, 2, 0, 0) };
    private NetworkProfile? _editing;
    private readonly Func<NetworkProfile, Task>? _browse;
    /// <summary>Asks before deleting (tests answer it without a dialog).</summary>
    internal Func<string, bool> ConfirmDelete;

    /// <param name="browse">Turns on Studio browsing through the proxy (from the main window).</param>
    public ProxySettingsPanel(Func<NetworkProfile, Task>? browse = null)
    {
        _browse = browse;
        ConfirmDelete = name => UiDialog.Show(Window.GetWindow(this), $"Delete the proxy '{name}'?", "Delete proxy", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        _settings = _store.Load();
        var muted = (Brush)Application.Current.Resources["Muted"];
        foreach (var (value, label) in new[] { ("socks5", "SOCKS5"), ("http", "HTTP"), ("https", "HTTPS (encrypted to the proxy)") }) _type.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        _forRuns.SetResourceReference(ForegroundProperty, "Text");
        _underKillSwitch.SetResourceReference(ForegroundProperty, "Text");
        _killSwitchNote.Foreground = muted;
        _host.TextChanged += (_, _) => UpdateNotes();
        _port.TextChanged += (_, _) => UpdateNotes();
        _passwordNote.Foreground = muted;
        var grid = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new DockPanel { Margin = new Thickness(0, 0, 20, 0) };
        var title = Label("Proxies"); DockPanel.SetDock(title, Dock.Top); left.Children.Add(title);
        var add = new Button { Content = "Add a proxy", Margin = new Thickness(0, 12, 0, 0) };
        add.Click += (_, _) => Edit(null);
        DockPanel.SetDock(add, Dock.Bottom); left.Children.Add(add);
        left.Children.Add(_list);
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is ListBoxItem { Tag: NetworkProfile p }) Edit(p); };
        grid.Children.Add(left);
        var form = new StackPanel();
        form.Children.Add(Label("Proxy"));
        form.Children.Add(new TextBlock { Text = "Use a proxy like a VPN server: workflow runs and Studio browsing go through it. The password is stored encrypted and never reaches the browser. A proxy routes the browser's web traffic; it is not a VPN tunnel.", TextWrapping = TextWrapping.Wrap, Foreground = muted, Margin = new Thickness(0, 0, 0, 8) });
        void Field(string label, UIElement control) { form.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 2) }); form.Children.Add(control); }
        Field("Name", _name); Field("Type", _type); Field("IP address or host name", _host); form.Children.Add(_dnsNote); Field("Port", _port); Field("Username (optional)", _user); Field("Password (optional)", _password);
        form.Children.Add(_passwordNote);
        form.Children.Add(_forRuns);
        form.Children.Add(_underKillSwitch);
        form.Children.Add(_killSwitchNote);
        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        Button Act(string text, Func<Task> click, bool primary = false)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6), MinWidth = 90 };
            if (primary) b.SetResourceReference(StyleProperty, "Primary");
            b.Click += async (_, _) => { try { await click(); } catch (Exception ex) { _status.Text = ex.Message; } };
            buttons.Children.Add(b); return b;
        }
        Act("Save", () => { Save(); return Task.CompletedTask; }, primary: true);
        Act("Test", TestAsync);
        if (_browse != null) Act("Browse through it now", async () => { var p = Save(); if (p != null) { await _browse(p); _status.Text = $"The Studio now browses through '{p.Name}' (if the check passed; see the run log)."; } });
        Act("Delete", () =>
        {
            if (_editing == null || _settings.Profiles.All(p => p.Id != _editing.Id)) return Task.CompletedTask;
            if (!ConfirmDelete(_editing.Name)) return Task.CompletedTask;
            SetException(_editing, false);
            _store.DeleteSecrets(_editing); _settings.Profiles.RemoveAll(p => p.Id == _editing.Id); _store.Save(_settings); Fill(); Edit(null); _status.Text = "Deleted.";
            return Task.CompletedTask;
        });
        form.Children.Add(buttons);
        form.Children.Add(_status);

        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(scroll, 1); grid.Children.Add(scroll);
        Content = grid;
        Fill(); Edit(_settings.Profiles.FirstOrDefault(p => p.IsProxy));
    }

    private void Fill()
    {
        _list.Items.Clear();
        foreach (var p in _settings.Profiles.Where(p => p.IsProxy))
            _list.Items.Add(new ListBoxItem
            {
                Tag = p,
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{p.Name}\n{p.Type.ToUpperInvariant()} · {p.Host}:{p.Port}{(p.Username.Length > 0 ? " · sign-in" : "")}{(p.Id == _settings.DefaultProfileId ? " · used for runs" : "")}" + (p.LastTestedAt != null ? $"\n{p.LastTestResult}" : "") }
            });
    }

    private void Edit(NetworkProfile? profile)
    {
        _editing = profile;
        _name.Text = profile?.Name ?? "My proxy";
        _type.SelectedItem = _type.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (profile?.Type ?? "socks5"));
        _host.Text = profile?.Host ?? ""; _port.Text = profile?.Port > 0 ? profile.Port.ToString() : "1080";
        _user.Text = profile?.Username ?? ""; _password.Clear();
        _passwordNote.Text = profile != null && _store.HasPassword(profile) ? "A password is saved (encrypted). Leave empty to keep it, or type a new one." : "Leave empty if the proxy needs no sign-in.";
        _forRuns.IsChecked = profile != null && profile.Id == _settings.DefaultProfileId;
        _underKillSwitch.IsChecked = profile != null && ProxyFirewallExceptions.ParseLiteral(profile.Host) is { } ip
            && ProxyFirewallExceptions.Load(EngineStore.Root).Contains(new ProxyException(ip.ToString(), profile.Port));
        UpdateNotes();
    }

    /// <summary>What the kill-switch option opens, whether it is in force, and the name-lookup warning for host names.</summary>
    private void UpdateNotes()
    {
        var ip = ProxyFirewallExceptions.ParseLiteral(_host.Text);
        var port = int.TryParse(_port.Text, out var n) ? n : 0;
        _dnsNote.Text = _host.Text.Trim().Length > 0 && ip == null
            ? "A host name is looked up by Windows (outside the VPN) before AutoWeaver connects. Use the proxy's IP address to avoid that lookup; under the kill switch an IP address is required." : "";
        _underKillSwitch.IsEnabled = ip != null && port is > 0 and < 65536 && ProxyFirewallExceptions.Refusal(ip, port) == null;
        if (!_underKillSwitch.IsEnabled) { _killSwitchNote.Text = "Needs the proxy's IP address (not a name) and its port."; return; }
        var text = $"Opens exactly one narrow gap in the kill switch: AutoWeaver itself (not the browsers) may open TCP connections to {ip}:{port} and nowhere else on that address. The firewall task applies it within a minute.";
        if (FirewallEnforcement.Required() && _underKillSwitch.IsChecked == true)
            text += FirewallEnforcement.ProxyReachable(ip!.ToString(), port) is { Ok: true } ? " In force now." : " Not in force yet (waiting for the firewall task).";
        _killSwitchNote.Text = text;
    }

    /// <summary>Adds or removes this proxy's kill-switch exception and asks the firewall task to apply it.</summary>
    private void SetException(NetworkProfile profile, bool allowed)
    {
        if (ProxyFirewallExceptions.ParseLiteral(profile.Host) is not { } ip) return;
        var entry = new ProxyException(ip.ToString(), profile.Port);
        var list = ProxyFirewallExceptions.Load(EngineStore.Root);
        if (allowed == list.Contains(entry)) return;
        if (allowed) list.Add(entry); else list.Remove(entry);
        ProxyFirewallExceptions.Save(EngineStore.Root, list);
        try { File.WriteAllText(FirewallEnforcement.SyncRequestFlag(EngineStore.Root), DateTimeOffset.UtcNow.ToString("O")); } catch (IOException) { }
    }

    private NetworkProfile? Save()
    {
        var profile = new NetworkProfile
        {
            Id = _editing?.Id ?? Guid.NewGuid().ToString("N"), Name = _name.Text.Trim(), Type = (string)((ComboBoxItem)_type.SelectedItem).Tag,
            Host = _host.Text.Trim(), Port = int.TryParse(_port.Text, out var n) ? n : 0, Username = _user.Text.Trim(), CredentialId = _editing?.CredentialId ?? "", CreatedAt = _editing?.CreatedAt ?? DateTimeOffset.UtcNow,
            LastTestedAt = _editing?.LastTestedAt, LastTestResult = _editing?.LastTestResult ?? "", LastExitIp = _editing?.LastExitIp ?? "",
        };
        try { NetworkProfileStore.Validate(profile); }
        catch (Exception ex) { _status.Text = ex.Message; return null; }
        if (_password.Password.Length > 0) { _store.SetPassword(profile, _password.Password); _password.Clear(); }
        var index = _settings.Profiles.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) _settings.Profiles[index] = profile; else _settings.Profiles.Add(profile);
        try { if (_editing != null && (_editing.Host != profile.Host || _editing.Port != profile.Port)) SetException(_editing, false); SetException(profile, _underKillSwitch.IsChecked == true && _underKillSwitch.IsEnabled); }
        catch (InvalidOperationException ex) { _status.Text = ex.Message; return null; }
        if (_forRuns.IsChecked == true) _settings.DefaultProfileId = profile.Id;
        else if (_settings.DefaultProfileId == profile.Id) _settings.DefaultProfileId = "";
        _store.Save(_settings);
        _editing = profile; Fill();
        _status.Text = $"Saved '{profile.Name}'." + (_forRuns.IsChecked == true ? " Workflow runs now use this proxy (workflows that chose their own connection keep it)." : "");
        return profile;
    }

    private async Task TestAsync()
    {
        var profile = Save();
        if (profile == null) return;
        _status.Text = $"Testing '{profile.Name}'…";
        try
        {
            using var gateway = new BrowserProxyGateway(); gateway.Start();
            using var vpn = new BrowserVpnSession(gateway);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var route = await NetworkRoutes.ApplyAsync(profile, _settings, _store, gateway, vpn, new VpnProfileStore(), _ => { }, timeout.Token);
            profile.LastTestResult = $"Working · public address {route.PublicIp}"; profile.LastExitIp = route.PublicIp ?? "";
            _status.Text = route.Description;
        }
        catch (Exception ex) { profile.LastTestResult = "Failed: " + ex.Message; _status.Text = ex.Message; }
        profile.LastTestedAt = DateTimeOffset.UtcNow;
        _store.Save(_settings); Fill();
    }

    private static TextBlock Label(string text) { var t = new TextBlock { Text = text }; t.SetResourceReference(StyleProperty, "Label"); return t; }
}
