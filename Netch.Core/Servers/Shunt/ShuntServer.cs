using Netch.Enums;
using Netch.Models;

namespace Netch.Servers;

public sealed class ShuntRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>Target outbound: "DIRECT", "REJECT", a node Id, or a UrlTestServer Id.</summary>
    public string Outbound { get; set; } = ShuntServer.DirectOutbound;

    /// <summary>Newline-separated domain rules (example.com, full:, keyword:, regexp:, geosite:).</summary>
    public string Domains { get; set; } = string.Empty;

    /// <summary>Newline-separated IP/CIDR or geoip: rules.</summary>
    public string Ips { get; set; } = string.Empty;
}

public class ShuntServer : Server
{
    public const string DirectOutbound = "DIRECT";
    public const string RejectOutbound = "REJECT";

    public ShuntServer()
    {
        Address = "127.0.0.1";
        Port = 1;
        IsSub = false;
    }

    public override EConfigType ConfigType { get; } = EConfigType.Shunt;

    public bool BypassLanAndReserved { get; set; } = true;

    public bool EnableSniffer { get; set; } = true;

    /// <summary>Fallback outbound when no rule matches: DIRECT, REJECT, node Id, or UrlTestServer Id.</summary>
    public string DefaultOutbound { get; set; } = string.Empty;

    public List<ShuntRule> Rules { get; set; } = new();

    public override string MaskedData() => $"{Rules.Count(r => r.Enabled)} rules | {(BypassLanAndReserved ? "LAN direct" : "All")}";
}
