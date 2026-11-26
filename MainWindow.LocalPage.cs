using Microsoft.Win32;
using System.Windows;
using AutoWeaver.Services;
namespace AutoWeaver;
public partial class MainWindow
{
    private async void OpenLocalPage_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _engine.IsRecording) return;
        var dialog = new OpenFileDialog { Title = "Open local test page", Filter = "Saved web pages|*.html;*.htm;*.mhtml;*.mht", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        await Guard(async () =>
        {
            using var lease = await StudioLeaseAsync("local page");
            await _engine.NavigateAsync(LocalPage.FromPath(dialog.FileName));
            Log("Local test page opened. Click Record to create a workflow. Browser web requests and external submissions are blocked; explicitly configured API inputs still use their endpoints. Keep this file and any companion assets for replay.");
        });
    }
}
