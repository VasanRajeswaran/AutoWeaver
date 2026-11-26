using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Settings › Network &amp; Connections: connection profiles (Direct, WireGuard, HTTP/HTTPS/SOCKS5 proxies with optional
/// sign-in), the default connection, this workflow's connection, tests, and the current status. Passwords are stored
/// encrypted for your Windows account and never shown again.
/// </summary>
public sealed class NetworkConnectionsWindow : Window
{
    private readonly NetworkProfileStore _store = new();
    private NetworkSettings _settings;
    private readonly Workflow? _workflow;
    private readonly ListBox _list = new() { Height = 220, Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _workflowPanel = new();
    /// <summary>The current workflow's connection changed (the studio marks it unsaved).</summary>
    public bool WorkflowChanged { get; private set; }
    private static Brush Muted => (Brush)Application.Current.Resources["Muted"];

    public NetworkConnectionsWindow(Workflow? workflow, string currentRoute)
    {
        _workflow = workflow;
        _settings = _store.Load();
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Network & Connections"; Width = 820; Height = 780; MinWidth = 600; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(new TextBlock { Text = "Network & Connections", FontSize = 22, FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = Muted, Margin = new Thickness(0, 4, 0, 8),
            Text = "Choose how workflows reach the internet. A WireGuard VPN tunnels all of the browser's traffic. A proxy routes the browser's web traffic through another server but is not a VPN. Direct Internet uses this computer's own connection with no protection. "
                 + "A protected connection is always verified before a run starts, and a failure stops the run: AutoWeaver never switches to Direct by itself. Workflows that choose no connection keep the automatic NordVPN rotation."
        });
        if (FirewallEnforcement.Required())
            body.Children.Add(new TextBlock { Text = "The network kill switch is on: only WireGuard connections can be used (proxies and Direct are refused, because AutoWeaver may then reach only its local VPN gateway).", Foreground = UiTheme.Warning, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(Label("Connections"));
        body.Children.Add(_list);
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Add", () => Edit(null), primary: true));
        buttons.Children.Add(Button("Edit", () => { if (Selected is { } p) Edit(p); }));
        buttons.Children.Add(Button("Test", async () => { if (Selected is { } p) await TestAsync(p); }));
        buttons.Children.Add(Button("Set as default", () => { if (Selected is { } p) { _settings.DefaultProfileId = p.Id; Save(); } }));
        buttons.Children.Add(Button("No default (automatic NordVPN)", () => { _settings.DefaultProfileId = ""; Save(); }));
        buttons.Children.Add(Button("Delete", () =>
        {
            if (Selected is not { } p || UiDialog.Show(this, $"Delete '{p.Name}'? Workflows that use it will refuse to start until you choose another connection.", "Delete connection", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            _store.DeleteSecrets(p); _settings.Profiles.Remove(p); Save();
        }));
        body.Children.Add(buttons);
        var consent = new CheckBox { Content = "Allow Direct Internet for workflows that explicitly choose it (no VPN or proxy protection)", IsChecked = _settings.DirectConsent, Margin = new Thickness(0, 10, 0, 0) };
        consent.SetResourceReference(ForegroundProperty, "Text");
        consent.Click += (_, _) => { _settings.DirectConsent = consent.IsChecked == true; Save(); };
        body.Children.Add(consent);
        body.Children.Add(Label("This workflow"));
        body.Children.Add(_workflowPanel);
        body.Children.Add(Label("Status"));
        body.Children.Add(new TextBlock { Text = "Studio connection now: " + currentRoute, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(_status);
        var close = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 90, Margin = new Thickness(0, 14, 0, 0) };
        close.Click += (_, _) => Close();
        body.Children.Add(close);
        Fill();
        if (_settings.Profiles.Count == 0 && new VpnProfileStore().LoadAll().Count == 0)
            _status.Text = "No VPN configuration or connection yet. Add a connection: a proxy, a WireGuard configuration, or Direct Internet (unprotected) if you choose to allow it.";
    }

    private NetworkProfile? Selected => (_list.SelectedItem as ListBoxItem)?.Tag as NetworkProfile;

    private void Fill()
    {
        _list.Items.Clear();
        foreach (var p in _settings.Profiles)
        {
            var text = $"{p.Name}  ·  {p.Kind}{(p.IsProxy ? $"  ·  {p.Host}:{p.Port}{(p.Username.Length > 0 ? " (sign-in)" : "")}" : "")}{(p.Id == _settings.DefaultProfileId ? "  ·  DEFAULT" : "")}"
                + (p.LastTestedAt is { } t ? $"\n    last test {t.ToLocalTime():d MMM HH:mm}: {p.LastTestResult}" : "\n    not tested yet");
            _list.Items.Add(new ListBoxItem { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Tag = p });
        }
        _workflowPanel.Children.Clear();
        if (_workflow == null) { _workflowPanel.Children.Add(new TextBlock { Text = "Open a workflow to choose its connection." }); return; }
        var combo = new ComboBox { Width = 460, HorizontalAlignment = HorizontalAlignment.Left };
        var defaultName = _settings.Profiles.FirstOrDefault(p => p.Id == _settings.DefaultProfileId)?.Name;
        combo.Items.Add(new ComboBoxItem { Content = "Default" + (defaultName != null ? $" ({defaultName})" : " (automatic NordVPN rotation)"), Tag = "" });
        foreach (var p in _settings.Profiles) combo.Items.Add(new ComboBoxItem { Content = $"{p.Name} · {p.Kind}", Tag = p.Id });
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (_workflow.NetworkProfileId ?? "")) ?? combo.Items[0];
        combo.SelectionChanged += (_, _) =>
        {
            var id = (string)((ComboBoxItem)combo.SelectedItem).Tag;
            _workflow.NetworkProfileId = id.Length == 0 ? null : id; WorkflowChanged = true;
        };
        _workflowPanel.Children.Add(new TextBlock { Text = $"'{_workflow.Name}' connects through:" });
        _workflowPanel.Children.Add(combo);
        _workflowPanel.Children.Add(new TextBlock { Text = "Save the workflow to keep this choice. Scheduled runs and the Server Worker use it too.", Foreground = Muted, FontSize = 11 });
    }

    private void Save()
    {
        try { _store.Save(_settings); _status.Text = "Saved."; }
        catch (Exception ex) { _status.Text = ex.Message; _settings = _store.Load(); }
        Fill();
    }

    private async Task TestAsync(NetworkProfile profile)
    {
        _status.Text = $"Testing '{profile.Name}'…";
        try
        {
            using var gateway = new BrowserProxyGateway(); gateway.Start();
            using var vpn = new BrowserVpnSession(gateway);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var route = await NetworkRoutes.ApplyAsync(profile, _settings, _store, gateway, vpn, new VpnProfileStore(), _ => { }, timeout.Token);
            var ip = route.PublicIp ?? await NetworkRoutes.CheckAsync(gateway, timeout.Token);
            profile.LastTestResult = "working, public address " + ip + (route.UsesVpnTunnel ? "" : profile.Type == "direct" ? " (unprotected)" : " (proxy, not a VPN)");
            profile.LastExitIp = ip;
            _status.Text = route.Description + (route.PublicIp == null ? " Public address " + ip + "." : "");
            vpn.Disconnect(blockTraffic: true);
        }
        catch (Exception ex) { profile.LastTestResult = "FAILED: " + ex.Message; _status.Text = ex.Message; }
        profile.LastTestedAt = DateTimeOffset.UtcNow;
        try { _store.Save(_settings); } catch (Exception) { }
        Fill();
    }

    private void Edit(NetworkProfile? existing)
    {
        var profile = existing ?? new NetworkProfile { Name = "New connection", Type = "http", Port = 8080 };
        var dialog = new Window { Title = existing == null ? "Add connection" : "Edit connection", Width = 520, SizeToContent = SizeToContent.Height, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        dialog.SetResourceReference(StyleProperty, typeof(Window));
        var panel = new StackPanel { Margin = new Thickness(18) };
        var name = new TextBox { Text = profile.Name };
        var type = new ComboBox();
        foreach (var (value, label) in new[] { ("http", "HTTP proxy"), ("https", "HTTPS proxy (TLS to the proxy)"), ("socks5", "SOCKS5 proxy"), ("wireguard", "WireGuard VPN (an imported configuration)"), ("direct", "Direct Internet (no protection)") })
            type.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        type.SelectedItem = type.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == profile.Type);
        var host = new TextBox { Text = profile.Host }; var port = new TextBox { Text = profile.Port > 0 ? profile.Port.ToString() : "", Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
        var user = new TextBox { Text = profile.Username }; var password = new PasswordBox();
        var passwordNote = new TextBlock { Text = _store.HasPassword(profile) ? "A password is saved (encrypted). Type a new one to replace it." : "Leave empty if the proxy needs no sign-in.", Foreground = Muted, FontSize = 11 };
        var vpnProfiles = new VpnProfileStore().LoadAll();
        var wireguard = new ComboBox();
        foreach (var v in vpnProfiles) wireguard.Items.Add(new ComboBoxItem { Content = v.Name, Tag = v.Id });
        wireguard.SelectedItem = wireguard.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == profile.VpnProfileId);
        var proxyPanel = new StackPanel(); var wgPanel = new StackPanel(); var directNote = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Warning, Text = "Direct Internet gives no VPN or proxy protection: websites see this computer's own address. It is used only by workflows that choose it, and only after you allow it." };
        void Add(Panel p, string label, UIElement control) { p.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 2) }); p.Children.Add(control); }
        Add(panel, "Name", name); Add(panel, "Type", type);
        Add(proxyPanel, "Proxy address (host name or IP)", host); Add(proxyPanel, "Port", port); Add(proxyPanel, "Username (optional)", user); Add(proxyPanel, "Password (optional)", password); proxyPanel.Children.Add(passwordNote);
        Add(wgPanel, "WireGuard configuration (import new ones in Settings › Browser & VPN)", wireguard);
        wgPanel.Children.Add(new TextBlock { Text = vpnProfiles.Count == 0 ? "No configuration is imported yet." : "NordVPN and other providers' standard WireGuard files work. For other providers, AutoWeaver verifies that traffic goes through the tunnel but cannot verify the provider.", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(proxyPanel); panel.Children.Add(wgPanel); panel.Children.Add(directNote);
        void Show() { var t = (string)((ComboBoxItem)type.SelectedItem).Tag; proxyPanel.Visibility = t is "http" or "https" or "socks5" ? Visibility.Visible : Visibility.Collapsed; wgPanel.Visibility = t == "wireguard" ? Visibility.Visible : Visibility.Collapsed; directNote.Visibility = t == "direct" ? Visibility.Visible : Visibility.Collapsed; }
        type.SelectionChanged += (_, _) => Show(); Show();
        var error = new TextBlock { Foreground = UiTheme.Error, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(error);
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) }; save.SetResourceReference(StyleProperty, "Primary");
        panel.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                var candidate = new NetworkProfile
                {
                    Id = profile.Id, Name = name.Text.Trim(), Type = (string)((ComboBoxItem)type.SelectedItem).Tag, Host = host.Text.Trim(), Port = int.TryParse(port.Text, out var n) ? n : 0,
                    Username = user.Text.Trim(), CredentialId = profile.CredentialId, VpnProfileId = (wireguard.SelectedItem as ComboBoxItem)?.Tag as string ?? "", CreatedAt = profile.CreatedAt,
                };
                NetworkProfileStore.Validate(candidate);
                if (candidate.IsProxy && password.Password.Length > 0) _store.SetPassword(candidate, password.Password);
                if (!candidate.IsProxy && candidate.CredentialId.Length > 0) _store.SetPassword(candidate, "");
                password.Clear();
                var index = _settings.Profiles.FindIndex(p => p.Id == candidate.Id);
                if (index >= 0) _settings.Profiles[index] = candidate; else _settings.Profiles.Add(candidate);
                Save(); dialog.DialogResult = true;
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private static TextBlock Label(string text) { var t = new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 0) }; t.SetResourceReference(StyleProperty, "Label"); return t; }
    private static Button Button(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6) };
        b.SetResourceReference(StyleProperty, primary ? "Primary" : "Small");
        b.Click += (_, _) => click();
        return b;
    }
    private static Button Button(string text, Func<Task> click) => Button(text, () => { _ = click(); });
}
