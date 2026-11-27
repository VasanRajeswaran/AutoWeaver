using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver;

/// <summary>
/// The address bar's site-security icon. A green lock when the page arrived over HTTPS with a valid certificate (the
/// browser's own verdict, the same one Chrome and Edge use for their lock); a muted "not secure" mark for plain HTTP; an
/// error-coloured mark when the certificate was refused. Nothing for pages that are not websites (blank, local files).
/// </summary>
public partial class MainWindow
{
    private enum SiteSecurityState { None, Secure, NotSecure, CertificateProblem }

    /// <summary>The browser's last verdict (DevTools Security domain): "secure", "insecure", "insecure-broken", "neutral".</summary>
    private string? _browserSecurityState;
    /// <summary>The address whose navigation failed on its certificate.</summary>
    private string? _certificateFailedUrl;
    /// <summary>The origin (scheme, host, port) of the last page that finished loading successfully.</summary>
    private string? _loadedOrigin;
    private Thickness? _addressPadding;

    /// <summary>Asks the Studio browser to report its security state for each page (removed when the browser is released).</summary>
    private async Task WatchSiteSecurityAsync(CoreWebView2 core)
    {
        _browserSecurityState = null; _certificateFailedUrl = null; _loadedOrigin = null; ShowSiteSecurity();
        // The browser's own report of a certificate it could not verify (the page is refused; nothing is overridden here).
        EventHandler<CoreWebView2ServerCertificateErrorDetectedEventArgs> refused = (_, e) => { _certificateFailedUrl = e.RequestUri; Dispatcher.BeginInvoke(ShowSiteSecurity); };
        core.ServerCertificateErrorDetected += refused;
        _engine.OnRelease(() => core.ServerCertificateErrorDetected -= refused);
        try
        {
            var receiver = core.GetDevToolsProtocolEventReceiver("Security.visibleSecurityStateChanged");
            EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> changed = (_, e) =>
            {
                _browserSecurityState = ReadSecurityState(e.ParameterObjectAsJson);
                ShowSiteSecurity();
            };
            receiver.DevToolsProtocolEventReceived += changed;
            _engine.OnRelease(() => { receiver.DevToolsProtocolEventReceived -= changed; _browserSecurityState = null; _certificateFailedUrl = null; _loadedOrigin = null; Dispatcher.BeginInvoke(ShowSiteSecurity); });
            await core.CallDevToolsProtocolMethodAsync("Security.enable", "{}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // Without the browser's verdict the icon falls back to the address and the navigation outcome.
            _browserSecurityState = null;
        }
    }

    private static string? ReadSecurityState(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("visibleSecurityState", out var state) && state.TryGetProperty("securityState", out var value) ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The lock is earned by a page that finished loading: a successful navigation records its origin, a failed one clears
    /// it (and, when it failed on its certificate, shows the certificate problem).
    /// </summary>
    private void NoteNavigationSecurity(CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess) { _loadedOrigin = SiteOrigin(_engine.CurrentUrl); if (_certificateFailedUrl != null && SiteOrigin(_certificateFailedUrl) == _loadedOrigin) _certificateFailedUrl = null; }
        else
        {
            _loadedOrigin = null;
            if (e.WebErrorStatus is CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired
                or CoreWebView2WebErrorStatus.ClientCertificateContainsErrors or CoreWebView2WebErrorStatus.CertificateRevoked or CoreWebView2WebErrorStatus.CertificateIsInvalid)
                _certificateFailedUrl = _engine.CurrentUrl;
        }
        ShowSiteSecurity();
    }

    private static string? SiteOrigin(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() : null;

    private SiteSecurityState CurrentSiteSecurity()
    {
        if (!Uri.TryCreate(_engine.CurrentUrl, UriKind.Absolute, out var uri)) return SiteSecurityState.None;
        if (uri.Scheme == Uri.UriSchemeHttp) return uri.IsLoopback ? SiteSecurityState.None : SiteSecurityState.NotSecure;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Host.EndsWith(".autoweaver.local", StringComparison.OrdinalIgnoreCase)) return SiteSecurityState.None;
        var origin = SiteOrigin(_engine.CurrentUrl);
        if (_certificateFailedUrl != null && SiteOrigin(_certificateFailedUrl) == origin && _loadedOrigin != origin || _browserSecurityState == "insecure-broken")
            return SiteSecurityState.CertificateProblem;
        // Still loading, or the page failed for another reason: no verdict yet, so no lock.
        if (_loadedOrigin != origin) return SiteSecurityState.None;
        // An HTTPS page that loaded: the browser accepted its certificate (the Studio never ignores certificate errors).
        // The browser's own verdict, when it has one, also catches insecure content on the page.
        return _browserSecurityState == "insecure" ? SiteSecurityState.NotSecure : SiteSecurityState.Secure;
    }

    private void ShowSiteSecurity()
    {
        if (SiteSecurity == null || AddressBox == null) return;
        _addressPadding ??= AddressBox.Padding;
        var state = CurrentSiteSecurity();
        var (icon, brush, text) = state switch
        {
            SiteSecurityState.Secure => ("Fi.lock_closed_20_regular", "Success", "Connection is secure: the website's certificate is valid."),
            SiteSecurityState.NotSecure => ("Fi.info_20_regular", "Muted", "Not secure: this page is not fully protected by HTTPS."),
            SiteSecurityState.CertificateProblem => ("Fi.info_20_regular", "Error", "Not secure: the website's certificate is not valid."),
            _ => (null, null, null),
        };
        if (icon == null) { SiteSecurity.Visibility = Visibility.Collapsed; AddressBox.Padding = _addressPadding.Value; return; }
        SiteSecurityIcon.Data = (System.Windows.Media.Geometry)FindResource(icon);
        SiteSecurityIcon.SetResourceReference(FluentIcon.ForegroundProperty, brush);
        SiteSecurity.ToolTip = text;
        AutomationProperties.SetName(SiteSecurity, text);
        SiteSecurity.Visibility = Visibility.Visible;
        var pad = _addressPadding.Value;
        AddressBox.Padding = new Thickness(pad.Left + 20, pad.Top, pad.Right, pad.Bottom);
    }
}
