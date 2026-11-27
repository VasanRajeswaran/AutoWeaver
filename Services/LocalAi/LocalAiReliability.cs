using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoWeaver.Services.LocalAi;

/// <summary>
/// Reliability, measured separately from speed. A small model can answer quickly and still choose the wrong page
/// element; AI Recovery acts on the page with its choices, so a local model may drive it only after it chose correctly
/// in at least <see cref="Required"/> of <see cref="Trials"/> varied element-choice tasks on this PC. The tasks are fixed
/// (the same every time), so results are comparable between models and runs.
/// </summary>
public static class LocalAiReliability
{
    public const int Trials = 20;
    public const int Required = 19;
    public const string MeasurementKey = "elementChoiceReliability";

    private static readonly (string[] Elements, string Task, string Answer)[] Tasks =
    [
        (["button 'Search'", "link 'Sign in'", "button 'Export report'"], "export the report", "e3"),
        (["link 'Home'", "button 'Add to basket'", "link 'Delivery information'"], "put the item in the basket", "e2"),
        (["input 'Email address'", "input 'Password'", "button 'Log in'"], "type the email address", "e1"),
        (["button 'Previous'", "button 'Next page'", "link 'Help'"], "go to the next page of results", "e2"),
        (["link 'Privacy policy'", "link 'Contact us'", "button 'Accept all cookies'"], "accept the cookies", "e3"),
        (["select 'Country'", "input 'Postcode'", "button 'Continue to payment'"], "choose the country", "e1"),
        (["button 'Download invoice'", "button 'Cancel order'", "link 'Track parcel'"], "track the parcel", "e3"),
        (["checkbox 'Remember me'", "button 'Sign in'", "link 'Forgotten password?'"], "reset the forgotten password", "e3"),
        (["button 'Filter'", "button 'Sort by price'", "input 'Search products'"], "sort the results by price", "e2"),
        (["link 'Orders'", "link 'Settings'", "link 'Messages'"], "open the account settings", "e2"),
        (["button 'Save draft'", "button 'Publish'", "button 'Preview'"], "preview the post before publishing", "e3"),
        (["input 'First name'", "input 'Last name'", "input 'Phone number'"], "enter the surname", "e2"),
        (["button 'Zoom in'", "button 'Zoom out'", "button 'Reset view'"], "make the map smaller", "e2"),
        (["link 'Monthly'", "link 'Yearly'", "link 'Weekly'"], "show the yearly figures", "e2"),
        (["button 'Reply'", "button 'Forward'", "button 'Delete message'"], "forward the message", "e2"),
        (["tab 'Overview'", "tab 'Reviews'", "tab 'Specifications'"], "read what other customers said", "e2"),
        (["button 'Upload file'", "button 'New folder'", "button 'Share'"], "create a folder", "e2"),
        (["link 'Size guide'", "select 'Size'", "button 'Notify me'"], "pick a size", "e2"),
        (["button 'Close'", "button 'Minimise'", "button 'Full screen'"], "close the dialog", "e1"),
        (["input 'Promo code'", "button 'Apply code'", "link 'Terms'"], "apply the discount code that was typed", "e2"),
    ];

    /// <summary>Runs the trial: correct choices and answers that were valid JSON of the requested shape.</summary>
    public static async Task<(int Correct, int ValidJson, int Total)> RunTrialAsync(IAiProvider provider, string modelId, CancellationToken ct)
    {
        var schema = JsonNode.Parse("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""")!.AsObject();
        int correct = 0, valid = 0;
        foreach (var (elements, task, answer) in Tasks)
        {
            ct.ThrowIfCancellationRequested();
            var list = string.Join("\n", elements.Select((e, i) => $"e{i + 1}: {e}"));
            AiResult result;
            // An answer that runs past its limit or is refused counts as a wrong, invalid answer; it does not end the trial.
            try
            {
                result = await provider.CompleteAsync(modelId, new AiRequest("You choose one element by id from the list. Never invent ids.", $"{list}\nTask: {task}. Which id?",
                    SchemaName: "choice", Schema: schema, MaxOutputTokens: 40), ct);
            }
            catch (AiProviderException) { continue; }
            try
            {
                var id = JsonDocument.Parse(result.Text).RootElement.GetProperty("id").GetString();
                valid++;
                if (id == answer) correct++;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        return (correct, valid, Tasks.Length);
    }

    /// <summary>Records a trial on the model (Measurements) and its element-choice capability from it.</summary>
    public static void Record(string modelId, int correct, int valid, int total)
    {
        var manifest = LocalAiStore.Load();
        if (manifest.Models.FirstOrDefault(m => m.Id == modelId) is not { } model) return;
        model.Measurements[MeasurementKey] = $"{correct}/{total}";
        model.Measurements["jsonValidity"] = $"{valid}/{total}";
        model.Capabilities["elementChoice"] = correct >= Required ? "verified" : correct >= total / 2 ? "unreliable" : "failed";
        LocalAiStore.Save(manifest);
    }

    /// <summary>Why a local model may not drive AI Recovery, or null when its trial shows it can.</summary>
    public static string? RecoveryRefusal(string modelId)
    {
        var model = LocalAiStore.Load().Models.FirstOrDefault(m => m.Id == modelId);
        if (model == null) return $"the local model '{modelId}' is not installed.";
        if (!model.Measurements.TryGetValue(MeasurementKey, out var measured) || measured.Split('/') is not [var c, var t] || !int.TryParse(c, out var correct) || !int.TryParse(t, out var total))
            return $"'{model.Name}' has not had its reliability trial on this PC. Run Preferences › AI › Local AI › Run Local AI Test; AI Recovery needs at least {Required} correct choices in {Trials}.";
        if (correct < Required || total < Trials)
            return $"'{model.Name}' chose the right page element in {correct} of {total} trials; AI Recovery acts on the page and needs at least {Required} of {Trials}. Answering quickly is not enough. Choose a larger model.";
        return null;
    }
}
