namespace AutoWeaver.Models;

public sealed class VpnProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "NordVPN server";
    public string Endpoint { get; set; } = "";
    public bool RoutesIpv6 { get; set; }
    public override string ToString() => Name;
}
