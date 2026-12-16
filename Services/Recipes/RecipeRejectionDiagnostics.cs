namespace AutoWeaver.Services.Recipes;

// Bounded per-recovery diagnostics. Never include selectors, URLs, field values,
// API responses or exception messages. Large catalogs retain counts, not pages.
internal sealed class RecipeRejectionDiagnostics(Action<string> log) : IDisposable
{
    private const int DetailLimit=64;
    private readonly Dictionary<string,int> _counts=new(StringComparer.Ordinal);
    private int _total;
    private bool _disposed;
    internal void Reject(string name,int version,int start,int end,string code,string detail,int? step=null)
    {
        _counts[code]=_counts.GetValueOrDefault(code)+1;
        if(++_total>DetailLimit)return;
        var safeName=new string(name.Where(c=>!char.IsControl(c)).Take(80).ToArray());
        log($"Recipe rejected: '{safeName}' v{version}, page steps {start}-{end}"+(step.HasValue?$", step {step}":"")+$" [{code}]: {detail}");
    }
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;
        if(_total==0)return;
        log($"Recipe rejection summary: {_total} page candidate(s); "+string.Join(", ",_counts.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>$"{x.Key}={x.Value}"))+(_total>DetailLimit?$". First {DetailLimit} details shown; {_total-DetailLimit} additional details suppressed.":"."));
    }
}
