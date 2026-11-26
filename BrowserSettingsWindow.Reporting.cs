using System.Windows;
using AutoWeaver.Services;

namespace AutoWeaver;
public partial class BrowserSettingsWindow
{
    // Jobs server settings (run reports) moved to their own window: Settings > Jobs server (JobsServerWindow).
    private void LoadReporting()
    {
        try { var alerts = WhatsAppAlerts.Load(); AlertEnabled.IsChecked = alerts.Enabled; AlertTo.Text = alerts.To; AlertKey.Password = WhatsAppAlerts.Key(alerts); AlertStatus.Text = WhatsAppAlerts.LastStatus; }
        catch { AlertStatus.Text = "Alert settings could not be read. Enter them again to replace them."; }
    }
    private void SaveAlerts_Click(object sender, RoutedEventArgs e)
    {
        try { WhatsAppAlerts.Save(AlertEnabled.IsChecked == true, AlertTo.Text.Trim(), AlertKey.Password); AlertStatus.Text = "Alert settings saved. No test message was sent."; }
        catch (Exception ex) { AlertStatus.Text = ex.Message; }
    }
}
