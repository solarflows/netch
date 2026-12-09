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
    private static readonly Regex GeoNameRegex = new(@"^[A-Za-z0-9._-]+$", RegexOptions.Compiled);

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
        Name = "AI / OpenAI",
        Enabled = true,
        Outbound = outbound,
        Domains = "geosite:openai\nopenai.com\nchatgpt.com\noaistatic.com\nanthropic.com\nclaude.ai\ngemini.google.com\naistudio.google.com"
    };

    public static ShuntRule CreateChinaDirectPresetRule() => new()
    {
        Name = "Direct (CN)",
        Enabled = true,
        Outbound = ShuntServer.DirectOutbound,
        Domains = "geosite:cn",
        Ips = "geoip:cn"
    };
}
