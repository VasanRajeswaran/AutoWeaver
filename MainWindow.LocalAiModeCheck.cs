using System.Diagnostics;
using System.Windows;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Part of --local-ai-check: AI Mode in the Studio with a REAL local model (Built-in Local AI): the demonstration
/// website, judged only by what happened on the page and what the answer says. The Studio has no VPN here (local
/// inference stays on 127.0.0.1 and needs none). A small model may fail the Act task; that is reported, not hidden.
/// </summary>
public partial class MainWindow
{
    internal static async Task<List<(string Name, bool Pass, string Detail)>> CheckLocalAiModeAsync(string modelId)
    {
        var results = new List<(string, bool, string)>();
        var store = new AiAgentStore(); var settings = store.Load();
        var agent = new AiAgent { Name = "Local AI Mode test", Provider = "local-ai", Model = modelId, ModelChoice = "specific", MaxOutputTokens = 600 };
        settings.Agents.Add(agent); settings.DefaultAgentId = agent.Id; store.Save(settings);
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        await using var site = new AiModeDemoSite();
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
            window._engine.Proxy.UseDirect();   // the loopback demonstration site; no gateway is needed for local inference
            AiModePanel.ApproveForChecks = request => false;   // nothing consequential is approved in this check
            var panel = window.AiMode;
            window.AiMode_Click(window, new RoutedEventArgs());
            panel.SelectAgentForChecks(agent.Id);
            string Last() => panel.Transcript.LastOrDefault(t => t.StartsWith("AI:")) ?? "";
            await window._engine.NavigateAsync(site.Url); await Task.Delay(300);
            var clock = Stopwatch.StartNew();
            await panel.SendAsync("Explain what this page does.", false);
            var answer = Last();
            // Application correctness: an answer reached the panel and Ask took no action. Whether a 0.5B model describes
            // the page well is model quality, reported separately.
            results.Add(("[real] AI Mode Ask with the local model answers in the panel and takes no action", answer.Length > 4 && site.Clicks == 0,
                $"{clock.Elapsed.TotalSeconds:0.0} s · '{Cut(answer)}' · clicks {site.Clicks}"));
            results.Add(("[quality] local model's page explanation mentions what the page is about", answer.Contains("cloud", StringComparison.OrdinalIgnoreCase) || answer.Contains("project", StringComparison.OrdinalIgnoreCase), $"'{Cut(answer)}'"));
            clock.Restart();
            await window._engine.NavigateAsync(site.Url); await Task.Delay(300);
            var before = window._engine.CurrentUrl; var transcriptBefore = panel.Transcript.Count; var starts = window.StudioLifecycle.Starts;
            await panel.SendAsync("Open advanced settings for me.", true);
            results.Add(("[real] AI Mode Act transcript (diagnostic)", true, $"before {before}; browser starts during Act {window.StudioLifecycle.Starts - starts}; " + string.Join(" | ", panel.Transcript.Skip(transcriptBefore).Select(t => Cut(t)))));
            var opened = await window._engine.ExecuteScriptAsync("!!document.querySelector('#advanced:not([hidden])')") == "true";
            // Informational: a 0.5B model is not expected to plan reliably; the validator keeps it to permitted actions either way.
            // Application correctness: Act ended cleanly (no error escaped, the panel is idle) whatever the model did.
            results.Add(("[real] AI Mode Act with the local model ends cleanly, whatever the model does", !panel.Busy && !panel.Transcript.Skip(transcriptBefore).Any(t => t.Contains("Exception", StringComparison.Ordinal)),
                $"{clock.Elapsed.TotalSeconds:0.0} s · state {panel.State}"));
            results.Add(("[quality] local model completes the Act task (open advanced settings)", opened,
                $"{(opened ? "opened advanced settings" : "did not complete")} · '{Cut(Last())}' · now at {window._engine.CurrentUrl}"));
        }
        catch (Exception ex) { results.Add(("[real] AI Mode with the local model could not complete", false, ex.GetType().Name + ": " + ex.Message)); }
        finally
        {
            AiModePanel.ApproveForChecks = null; window.Close();
            settings = store.Load(); settings.Agents.RemoveAll(a => a.Id == agent.Id); store.Save(settings);
        }
        return results;
    }
}
