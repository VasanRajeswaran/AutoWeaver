using System.Security.Cryptography;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public static class VpnConnectionRetry
{
    public static bool IsUnitedKingdom(VpnVerificationResult result) => result.IsNordVerified &&
        new[] { "United Kingdom", "UK", "GB", "GBR", "Great Britain" }.Contains(result.Country?.Trim(), StringComparer.OrdinalIgnoreCase);
    public static bool IsUkProfile(VpnProfile profile) =>
        System.Text.RegularExpressions.Regex.IsMatch(profile.Name, @"^(uk\d|uk[- _]|united kingdom|london|manchester|glasgow|edinburgh)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        || System.Text.RegularExpressions.Regex.IsMatch(profile.Endpoint, @"(^uk\d|\.(gb|uk)\.)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public static async Task<(VpnProfile Profile, VpnVerificationResult Verification)> ConnectAsync(
        BrowserVpnSession vpn, VpnProfileStore store, CancellationToken token, Action<string>? log = null, VpnProfile? preferred = null, string? avoidProfileId = null)
    {
        var candidates = store.LoadAll().Where(IsUkProfile).ToList();
        for (var i = candidates.Count - 1; i > 0; i--) { var j = RandomNumberGenerator.GetInt32(i + 1); (candidates[i], candidates[j]) = (candidates[j], candidates[i]); }
        if (preferred != null && IsUkProfile(preferred)) { candidates.RemoveAll(p => p.Id == preferred.Id); candidates.Insert(0, preferred); }
        // Try every other available server before reusing the interrupted one.
        candidates = candidates.OrderBy(p => p.Id == avoidProfileId ? 1 : 0).ToList();
        if (candidates.Count == 0) throw new InvalidOperationException("Import at least one UK VPN configuration before running.");
        while (true)
        {
        token.ThrowIfCancellationRequested();
        try { return await TryAsync(candidates, async (profile, attemptToken) =>
        {
            log?.Invoke("Connecting VPN · " + profile.Name);
            await vpn.ConnectAsync(profile, store, attemptToken);
            var verified = await vpn.VerifyAsync(attemptToken);
            if (!verified.IsNordVerified || vpn.State != BrowserVpnState.Running || vpn.ProfileId != profile.Id)
                throw new InvalidOperationException("VPN verification failed.");
            if (!IsUnitedKingdom(verified))
            {
                log?.Invoke("Rejected VPN exit outside the United Kingdom (or country unverified). Trying another UK profile.");
                throw new InvalidOperationException("A verified United Kingdom exit is required.");
            }
            return (profile, verified);
        }, () => vpn.Disconnect(blockTraffic: true), token, log); }
        catch (InvalidOperationException) when (!token.IsCancellationRequested)
        {
            vpn.Disconnect(blockTraffic: true);
            log?.Invoke("VPN verification unavailable. Traffic remains blocked; retrying saved UK profiles in 30 seconds. Stop cancels retries.");
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            for (var i = candidates.Count - 1; i > 0; i--) { var j = RandomNumberGenerator.GetInt32(i + 1); (candidates[i], candidates[j]) = (candidates[j], candidates[i]); }
        }
        }
    }

    public static async Task<TResult> TryAsync<T, TResult>(IReadOnlyList<T> candidates, Func<T, CancellationToken, Task<TResult>> attempt,
        Action reset, CancellationToken token, Action<string>? log = null, TimeSpan? attemptTimeout = null, TimeSpan? totalTimeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(totalTimeout ?? TimeSpan.FromMinutes(3));
        for (var i = 0; i < candidates.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) break;
            using var single = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            single.CancelAfter(attemptTimeout ?? TimeSpan.FromSeconds(25));
            try { var result = await attempt(candidates[i], single.Token); single.Token.ThrowIfCancellationRequested(); return result; }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                reset();
                log?.Invoke($"VPN attempt {i + 1} failed; trying another saved profile.");
            }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("No eligible VPN could be verified within the connection retry limit. No workflow action was started.");
    }
}
