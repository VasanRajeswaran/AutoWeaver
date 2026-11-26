using System.IO;
using System.Windows;
using System.Windows.Input;
using AutoWeaver.Services;
using Microsoft.Win32;

namespace AutoWeaver;

/// <summary>
/// File › Export For Earlier Version (0.20.4): a copy of the open workflow that AutoWeaver 0.20.1 and earlier can open
/// (format 2, or 3 with logic features), after a confirmation that says what is left out. The library file itself is not
/// changed. See <see cref="WorkflowStore.ForEarlierVersion"/>.
/// </summary>
public partial class MainWindow
{
    /// <summary>Checks only: the file to export to, instead of the save dialog (null cancels).</summary>
    internal Func<string?>? ExportPathForChecks { get; set; }
    /// <summary>The last confirmation shown by Export For Earlier Version (checks).</summary>
    internal string? LastEarlierExportConfirmation { get; private set; }

    /// <summary>The run log says when originals of earlier-format files were kept before their first rewrite.</summary>
    private void HookEarlierFormatBackups()
    {
        void Kept(string message) => Dispatcher.BeginInvoke(() => { if (!_closing) Log(message); });
        WorkflowStore.EarlierFormatBackedUp += Kept;
        Closed += (_, _) => WorkflowStore.EarlierFormatBackedUp -= Kept;
    }

    private void ExportEarlier_Click(object sender, RoutedEventArgs e)
    {
        if (_workflow.Steps.Count == 0) { Log("Nothing to export yet: record or add a step first."); return; }
        Keyboard.ClearFocus();
        WorkflowStore.EarlierVersionExport export;
        try { export = WorkflowStore.ForEarlierVersion(_workflow); }
        catch (InvalidDataException ex) { UiDialog.Show(this, ex.Message, "Cannot export for an earlier version", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        var confirmation = $"This saves a copy of '{_workflow.Name}' that AutoWeaver 0.20.1 and earlier can open (workflow format {export.Version}). "
            + "Steps, settings, groups and randomized nests are kept as they are."
            + (export.Dropped.Count == 0 ? "\n\nNothing is left out: this workflow uses nothing that only newer versions know."
                : "\n\nLeft out, because earlier versions don't know it:\n" + string.Join("\n", export.Dropped.Select(item => "• " + item)))
            + "\n\nThe workflow in your library stays as it is.";
        LastEarlierExportConfirmation = confirmation;
        if (UiDialog.Show(this, confirmation, "Export For Earlier Version", MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.OK) != MessageBoxResult.OK) return;
        string? path;
        if (ExportPathForChecks != null) path = ExportPathForChecks();
        else
        {
            var dialog = new SaveFileDialog
            {
                Filter = "AutoWeaver workflow for earlier versions (*.json)|*.json", AddExtension = true,
                FileName = string.Concat(_workflow.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + " (earlier version)"
            };
            path = dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }
        if (path == null) return;
        try
        {
            WorkflowStore.WriteEarlierVersion(export, path);
            Log($"Exported for earlier versions (format {export.Version}): {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { UiDialog.Show(this, ex.Message, "Cannot export workflow"); }
    }
}
