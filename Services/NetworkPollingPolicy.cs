namespace AutoWeaver.Services;

/// <summary>
/// 0.20.4: how often the Studio window checks the network by itself (an explicit click always checks at once, and every
/// VPN state change triggers its own check).
/// <list type="bullet">
/// <item>Browser VPN running: every 90 seconds, as before. This check also enforces the UK exit (a failed check blocks
/// the browser), so it is a protection, not a display.</item>
/// <item>Normal connection or blocked: every 15 minutes while the window is visible, never while it is minimized. Before,
/// the public address of the normal connection was fetched from an outside service every 90 seconds all day, minimized
/// or not (about 960 requests a day) although it rarely changes; a blocked route only produced local errors.</item>
/// <item>Connecting: never (the connection attempt reports its own result).</item>
/// </list>
/// The status-bar text timer only ages the "verified" label (two minutes); 15 seconds is plenty (it was 3).
/// </summary>
public static class NetworkPollingPolicy
{
    public static readonly TimeSpan TimerInterval = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(15);

    /// <summary>Whether a timer tick should check the public address now.</summary>
    public static bool PublicIpCheckDue(BrowserVpnState state, bool minimized, DateTimeOffset? lastChecked, DateTimeOffset now) => state switch
    {
        BrowserVpnState.Running => true,
        BrowserVpnState.Starting => false,
        _ => !minimized && (lastChecked is not { } last || now - last >= IdleInterval - TimeSpan.FromSeconds(5)),
    };
}
