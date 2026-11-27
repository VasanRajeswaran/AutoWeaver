using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

public static class WhatsAppAlerts
{
    public sealed class Settings
    {
        public bool Enabled { get; set; } = true;
        public string Endpoint { get; set; } = "https://shelflogic.org/whatsappbot/broadcast.php";
        public string To { get; set; } = "447916133050";
        public string ProtectedKey { get; set; } = "";
    }
    private static readonly string DirectoryPath = Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "Alerts");
    private static readonly string SettingsPath = Path.Combine(DirectoryPath, "settings.json");
    public static bool Suppressed { get; set; }
    public static string LastStatus { get; private set; } = "Alerts enabled; delivery has not been verified.";
    public static Settings Load() => File.Exists(SettingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new() : new();
    public static string Key(Settings settings) => string.IsNullOrEmpty(settings.ProtectedKey) ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(settings.ProtectedKey), null, DataProtectionScope.CurrentUser));
    public static void Save(bool enabled, string to, string key)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(to, @"^\d{8,15}$")) throw new InvalidOperationException("Use an international phone number, digits only.");
        var settings = new Settings { Enabled = enabled, To = to, ProtectedKey = key.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser)) };
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(SettingsPath + ".tmp", JsonSerializer.Serialize(settings));
        File.Move(SettingsPath + ".tmp", SettingsPath, true);
    }

    public static async Task NotifyAsync(string operation, Exception error, Action<string>? log = null)
    {
        if (Suppressed) return;
        try
        {
            var settings = Load();
            if (!settings.Enabled) return;
            // Deliberately omit exception text, URLs, workflow values and responses: these can contain secrets.
            var message = $"AutoWeaver error\nTime: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\nOperation: {operation}\nCategory: {error.GetType().Name}\nCheck AutoWeaver's run log for details.";
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause.Data["WorkflowStep"] is int number && cause.Data["WorkflowAction"] is string action
                    && System.Text.RegularExpressions.Regex.IsMatch(action, "^[A-Za-z]{1,32}$"))
                {
                    message += $"\nStep: {number}\nAction: {action}";
                    if (cause.Data["WorkflowStage"] is string stage && stage is "API request" or "Browser interaction or verification") message += "\nStage: " + stage;
                    break;
                }
            }
            // Same routing rule as job reports (Settings > Jobs server): only through a verified VPN tunnel unless the
            // normal connection was explicitly chosen. Without one the alert is not sent (no retry: see below).
            var throughVpn = true;
            try { throughVpn = JobReporting.Load().RouteThroughVpn; } catch { /* unreadable settings: keep the safe default */ }
            using var client = ReportRoute.CreateClient(settings.Endpoint, throughVpn, TimeSpan.FromSeconds(15), out var noRoute);
            if (client == null) LastStatus = "WhatsApp alert not sent: no verified VPN connection at the time, and alerts never use the normal connection.";
            else
            {
                await SendAsync(client, settings, message);
                LastStatus = "WhatsApp alert accepted by the endpoint.";
            }
        }
        catch (Exception)
        {
            // No automatic retry: the service has no idempotency key; a timed-out POST may already have sent.
            LastStatus = "WhatsApp alert delivery failed or is unconfirmed. Check the network, recipient and broadcast key in Preferences › Integrations › WhatsApp alerts.";
        }
        log?.Invoke(LastStatus);
        try { Directory.CreateDirectory(DirectoryPath); File.WriteAllText(Path.Combine(DirectoryPath, "last-status.txt"), DateTimeOffset.Now + " " + LastStatus); } catch { }
    }

    internal static async Task SendAsync(HttpClient client, Settings settings, string message)
    {
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https" || endpoint.UserInfo.Length != 0)
            throw new InvalidOperationException("Alerts require an HTTPS endpoint.");
        using var body = new FormUrlEncodedContent(new Dictionary<string, string> { ["to"] = settings.To, ["message"] = message, ["key"] = Key(settings) });
        using var response = await client.PostAsync(endpoint, body);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!json.RootElement.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("Alert was not accepted.");
    }
}
