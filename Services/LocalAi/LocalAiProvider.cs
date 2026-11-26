using System.Net.Http;

namespace AutoWeaver.Services.LocalAi;

/// <summary>
/// "Built-in Local AI" as an AI Completion Agents provider: the same interface as the cloud providers, so AI Mode, AI
/// Agent steps and AI Recovery use it unchanged, with the same action validation and permissions (a local model is an
/// untrusted planner like any other). Each call leases the managed runtime (starting it on first use), runs one
/// inference on 127.0.0.1 with the runtime's per-start key, and releases the lease. Never falls back to a cloud model.
/// </summary>
internal sealed class LocalAiProvider(AiAgent agent) : IAiProvider
{
    public bool SupportsModelCatalog => true;
    public bool SupportsImages => LocalAiStore.Load().Models.FirstOrDefault(m => m.Id == agent.Model)?.Projector != null;
    public bool SupportsImageGeneration => false;

    public Task<List<AiModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult(LocalAiStore.Load().Models.Select(m => new AiModelInfo
    {
        Id = m.Id, DisplayName = m.Name,
        Notes = $"{m.Bytes / 1048576} MB · {m.License} · " + string.Join(", ", m.Capabilities.Select(c => $"{c.Key} {c.Value}"))
    }).ToList());

    public async Task<AiResult> CompleteAsync(string model, AiRequest request, CancellationToken ct)
    {
        var modelId = model.Length > 0 ? model : agent.Model;
        if (modelId.Length == 0) throw new AiProviderException(AiFailure.ModelUnavailable, "Choose a local model for this agent.");
        LocalAiRuntime.Lease lease;
        try { lease = await LocalAiRuntime.Shared.AcquireAsync(modelId, ct); }
        catch (InvalidOperationException ex) { throw new AiProviderException(AiFailure.ModelUnavailable, ex.Message); }
        using (lease)
        {
            // Loopback only: never through a proxy or VPN, and never anywhere else.
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            using var inner = new OpenAiProvider(http, lease.Endpoint.BaseUrl.ToString().TrimEnd('/'), lease.Endpoint.Key, azureVersion: null, structuredAsJsonSchema: true);
            return await LocalAiRuntime.Shared.InferAsync(() => inner.CompleteAsync("local", request, ct), ct);
        }
    }

    public Task<byte[]> GenerateImageAsync(string model, string prompt, string size, CancellationToken ct) =>
        throw new AiProviderException(AiFailure.Unsupported, "Local models do not generate images.");

    public void Dispose() { }
}
