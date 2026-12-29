using System.Net;
using System.Text.RegularExpressions;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public enum ShuntRuleEntryKind
{
    DomainSuffix,
    DomainFull,
    DomainKeyword,
    DomainRegex,
    GeoSite,
    IpCidr,
    IpCidr6,
    GeoIp
}

public readonly record struct ShuntRuleEntry(ShuntRuleEntryKind Kind, string Value);

public sealed class ShuntUtil : ServerUtilBase, IServerUtil
{
    private static readonly Regex GeoNameRegex = new(@"^[A-Za-z0-9._@!-]+$", RegexOptions.Compiled);

    public ushort Priority { get; } = 17;

    public string TypeName { get; } = nameof(EConfigType.Shunt);

    public string FullName { get; } = "Shunt";

    public string ShortName { get; } = "SH";

    public string[] UriScheme { get; } = [];

    public Type ServerType { get; } = typeof(ShuntServer);

    public string GetShareLink(Server s) => string.Empty;

    public IEnumerable<Server> ParseUri(string text) => [];

    public bool CheckServer(Server s) => s is ShuntServer && ServerValidator.Validate(s) == null;

    public static IReadOnlyList<Server> GetEligibleTargets(IEnumerable<Server> allServers)
    {
        ArgumentNullException.ThrowIfNull(allServers);
        return allServers
            .Where(s => s != null
                && s.ConfigType != EConfigType.Shunt
                && (s.ConfigType == EConfigType.UrlTest || CoreSelector.CanRunOnMihomo(s))
                && ServerValidator.Validate(s) == null)
            .ToArray();
    }

    public static Server? ResolveTarget(string? key, IReadOnlyList<Server> eligibleTargets)
    {
        if (string.IsNullOrWhiteSpace(key) || IsBuiltInAction(key))
            return null;

        var trimmed = key.Trim();
        return eligibleTargets.FirstOrDefault(s => string.Equals(s.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? eligibleTargets.FirstOrDefault(s => string.Equals(s.Remarks?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsBuiltInAction(string? key) =>
        string.Equals(key?.Trim(), ShuntServer.DirectOutbound, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key?.Trim(), ShuntServer.RejectOutbound, StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<Server> CollectReferencedServers(ShuntServer shunt, IReadOnlyList<Server> allServers)
    {
        ArgumentNullException.ThrowIfNull(shunt);
        ArgumentNullException.ThrowIfNull(allServers);

        var eligibleTargets = GetEligibleTargets(allServers);
        var referenced = new List<Server>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectTarget(string? key)
        {
            var target = ResolveTarget(key, eligibleTargets);
            if (target == null)
                return;

            if (target is UrlTestServer nestedUt)
            {
                foreach (var candidate in UrlTestUtil.ResolveCandidates(nestedUt, allServers))
                {
                    if (seenIds.Add(candidate.Id))
                        referenced.Add(candidate);
                }
                return;
            }

            if (seenIds.Add(target.Id))
                referenced.Add(target);
        }

        CollectTarget(shunt.DefaultOutbound);
        foreach (var rule in shunt.Rules.Where(r => r != null && r.Enabled))
            CollectTarget(rule.Outbound);

        return referenced;
    }

    public static bool TryParseDomainLine(string? raw, out ShuntRuleEntry entry, out string? error)
    {
        entry = default;
        error = null;
        var line = raw?.Trim() ?? string.Empty;
        if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            return false;

        if (line.StartsWith("geosite:", StringComparison.OrdinalIgnoreCase))
        {
            var name = line["geosite:".Length..].Trim().ToLowerInvariant();
            if (name.Length == 0 || !GeoNameRegex.IsMatch(name))
            {
                error = $"Invalid geosite rule: {line}";
                return false;
            }
            entry = new ShuntRuleEntry(ShuntRuleEntryKind.GeoSite, name);
            return true;
        }

        if (line.StartsWith("full:", StringComparison.OrdinalIgnoreCase))
        {
            var domain = line["full:".Length..].Trim().TrimStart('.');
            if (domain.Length == 0 || domain.Contains(' '))
            {
                error = $"Invalid full domain rule: {line}";
                return false;
            }
            entry = new ShuntRuleEntry(ShuntRuleEntryKind.DomainFull, domain);
            return true;
        }

        if (line.StartsWith("keyword:", StringComparison.OrdinalIgnoreCase))
        {
            var kw = line["keyword:".Length..].Trim();
            if (kw.Length == 0)
            {
                error = $"Invalid keyword rule: {line}";
                return false;
            }
            entry = new ShuntRuleEntry(ShuntRuleEntryKind.DomainKeyword, kw);
            return true;
        }

        if (line.StartsWith("regexp:", StringComparison.OrdinalIgnoreCase))
        {
            var pattern = line["regexp:".Length..].Trim();
            if (pattern.Length == 0)
            {
                error = $"Invalid regexp rule: {line}";
                return false;
            }
            try
            {
                _ = new Regex(pattern);
            }
            catch (ArgumentException)
            {
                error = $"Invalid regexp pattern: {pattern}";
                return false;
            }
            entry = new ShuntRuleEntry(ShuntRuleEntryKind.DomainRegex, pattern);
            return true;
        }

        if (line.StartsWith("domain:", StringComparison.OrdinalIgnoreCase))
            line = line["domain:".Length..].Trim();

        line = line.TrimStart('.');
        if (line.Length == 0 || line.Contains(' '))
        {
            error = $"Invalid domain suffix rule: {raw}";
            return false;
        }

        entry = new ShuntRuleEntry(ShuntRuleEntryKind.DomainSuffix, line);
        return true;
    }

    public static bool TryParseIpLine(string? raw, out ShuntRuleEntry entry, out string? error)
    {
        entry = default;
        error = null;
        var line = raw?.Trim() ?? string.Empty;
        if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            return false;

        if (line.StartsWith("geoip:", StringComparison.OrdinalIgnoreCase))
        {
            var name = line["geoip:".Length..].Trim().ToLowerInvariant();
            if (name.Length == 0 || !GeoNameRegex.IsMatch(name))
            {
                error = $"Invalid geoip rule: {line}";
                return false;
            }
            entry = new ShuntRuleEntry(ShuntRuleEntryKind.GeoIp, name);
            return true;
        }

        if (!RouteUtils.TryNormalizeIpOrCidr(line, out var normalized))
        {
            error = $"Invalid IP or CIDR rule: {line}";
            return false;
        }

        var slash = normalized.IndexOf('/');
        var ipPart = slash >= 0 ? normalized[..slash] : normalized;
        var isV6 = IPAddress.TryParse(ipPart, out var addr) && addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        entry = new ShuntRuleEntry(isV6 ? ShuntRuleEntryKind.IpCidr6 : ShuntRuleEntryKind.IpCidr, normalized);
        return true;
    }

    public static List<ShuntRuleEntry> ParseDomainLines(string? text)
    {
        var list = new List<ShuntRuleEntry>();
        if (string.IsNullOrWhiteSpace(text))
            return list;

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseDomainLine(line, out var entry, out _))
                list.Add(entry);
        }
        return list;
    }

    public static List<ShuntRuleEntry> ParseIpLines(string? text)
    {
        var list = new List<ShuntRuleEntry>();
        if (string.IsNullOrWhiteSpace(text))
            return list;

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseIpLine(line, out var entry, out _))
                list.Add(entry);
        }
        return list;
    }

    public static ShuntRule CreateAiPresetRule(string outbound = "") => new()
    {
        Name = "AIGC",
        Enabled = true,
        Outbound = string.IsNullOrWhiteSpace(outbound) ? ShuntServer.DirectOutbound : outbound,
        Domains = "geosite:category-ai-!cn\ngeosite:apple-intelligence\nopenai.com\nchatgpt.com\noaistatic.com\nanthropic.com\nclaude.ai\ngemini.google.com\naistudio.google.com"
    };

    public static ShuntRule CreateStreamingPresetRule(string outbound = "") => new()
    {
        Name = "Streaming",
        Enabled = true,
        Outbound = string.IsNullOrWhiteSpace(outbound) ? ShuntServer.DirectOutbound : outbound,
        Domains = "geosite:netflix\ngeosite:disney\ngeosite:youtube"
    };

    public static ShuntRule CreateDirectGamePresetRule() => new()
    {
        Name = "DirectGame",
        Enabled = true,
        Outbound = ShuntServer.DirectOutbound,
        Domains = "geosite:category-games@cn",
        Ips = string.Join('\n',
            "45.121.184.0/24", "103.10.124.0/23", "103.28.54.0/24", "146.66.152.0/24",
            "146.66.155.0/24", "153.254.86.0/24", "155.133.224.0/22", "155.133.230.0/24",
            "155.133.232.0/23", "155.133.234.0/24", "155.133.236.0/22", "155.133.240.0/23",
            "155.133.244.0/23", "155.133.246.0/24", "155.133.248.0/21", "162.254.192.0/21",
            "185.25.182.0/23", "190.217.32.0/22", "192.69.96.0/22", "205.196.6.0/24",
            "208.64.200.0/22", "208.78.164.0/22", "205.185.194.0/24")
    };

    public static ShuntRule CreateProxyGamePresetRule(string outbound = "") => new()
    {
        Name = "ProxyGame",
        Enabled = true,
        Outbound = string.IsNullOrWhiteSpace(outbound) ? ShuntServer.DirectOutbound : outbound,
        Domains = string.Join('\n',
            "steamcommunity.com", "www.steamcommunity.com", "store.steampowered.com",
            "checkout.steampowered.com", "api.steampowered.com", "help.steampowered.com",
            "login.steampowered.com", "steam-chat.com", "domain:blizzard.com",
            "domain:globalapi.smart2pay.com", "geosite:category-games")
    };

    public static ShuntRule CreateProxyBackbonePresetRule(string outbound = "") => new()
    {
        Name = "Proxy",
        Enabled = true,
        Outbound = string.IsNullOrWhiteSpace(outbound) ? ShuntServer.DirectOutbound : outbound,
        Domains = "geosite:geolocation-!cn",
        Ips = string.Join('\n',
            "149.154.160.0/20", "91.108.4.0/22", "91.108.56.0/24", "109.239.140.0/24",
            "67.198.55.0/24", "8.8.4.4", "8.8.8.8", "1.1.1.1", "1.0.0.1", "9.9.9.9",
            "2001:67c:4e8::/48", "2001:b28:f23c::/48", "2001:b28:f23d::/48",
            "2001:b28:f23f::/48", "2001:b28:f242::/48",
            "2001:4860:4860::8888", "2001:4860:4860::8844",
            "2606:4700:4700::1111", "2606:4700:4700::1001")
    };

    public static ShuntRule CreateChinaDirectPresetRule() => new()
    {
        Name = "Direct",
        Enabled = true,
        Outbound = ShuntServer.DirectOutbound,
        Domains = "geosite:cn",
        Ips = "geoip:cn\n223.5.5.5/32\n223.6.6.6/32\n119.29.29.29/32\n180.76.76.76/32\n114.114.114.114/32\n114.114.115.115/32\n1.12.12.12/32\n120.53.53.53/32"
    };

    public static ShuntRule CreateAdBlockPresetRule() => new()
    {
        Name = "AD",
        Enabled = true,
        Outbound = ShuntServer.RejectOutbound,
        Domains = "geosite:category-ads-all"
    };

    public static IReadOnlyList<ShuntRule> CreatePassWallBackbonePresets(string proxyOutbound = "") =>
    [
        CreateDirectGamePresetRule(),
        CreateProxyGamePresetRule(proxyOutbound),
        CreateAiPresetRule(proxyOutbound),
        CreateStreamingPresetRule(proxyOutbound),
        CreateProxyBackbonePresetRule(proxyOutbound),
        CreateChinaDirectPresetRule()
    ];
}
