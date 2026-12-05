using Netch.Enums;
using Netch.Models;

namespace Netch.Servers;

public class UrlTestServer : Server
{
    public UrlTestServer()
    {
        Address = "127.0.0.1";
        Port = 1;
        IsSub = false;
    }

    public override EConfigType ConfigType { get; } = EConfigType.UrlTest;

    public List<string> Outbounds { get; set; } = new();

    public string Url { get; set; } = Constants.DefaultDelayTestUrl;

    public int IntervalSeconds { get; set; } = 180;

    public int Tolerance { get; set; } = 50;

    public bool Lazy { get; set; } = true;

    public override string MaskedData() => $"{Outbounds.Count} nodes | {Url}";
}
