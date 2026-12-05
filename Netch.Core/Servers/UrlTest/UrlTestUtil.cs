using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public sealed class UrlTestUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 16;

    public string TypeName { get; } = nameof(EConfigType.UrlTest);

    public string FullName { get; } = "URLTest";

    public string ShortName { get; } = "UT";

    public string[] UriScheme { get; } = [];

    public Type ServerType { get; } = typeof(UrlTestServer);

    public string GetShareLink(Server s) => string.Empty;

    public IEnumerable<Server> ParseUri(string text) => [];

    public bool CheckServer(Server s) => s is UrlTestServer && ServerValidator.Validate(s) == null;

    public static IReadOnlyList<Server> GetEligibleCandidates(IEnumerable<Server> allServers, UrlTestServer? exclude = null)
    {
        ArgumentNullException.ThrowIfNull(allServers);
        return allServers
            .Where(s => s != null
                && !ReferenceEquals(s, exclude)
                && (exclude == null || !string.Equals(s.Id, exclude.Id, StringComparison.OrdinalIgnoreCase))
                && CoreSelector.CanRunOnMihomo(s)
                && ServerValidator.Validate(s) == null)
            .ToArray();
    }

    public static IReadOnlyList<Server> ResolveCandidates(UrlTestServer urlTest, IEnumerable<Server> allServers)
    {
        ArgumentNullException.ThrowIfNull(urlTest);
        ArgumentNullException.ThrowIfNull(allServers);

        if (urlTest.Outbounds.Count == 0)
            return Array.Empty<Server>();

        var eligible = GetEligibleCandidates(allServers, urlTest);
        if (eligible.Count == 0)
            return Array.Empty<Server>();

        var byId = new Dictionary<string, Server>(eligible.Count, StringComparer.OrdinalIgnoreCase);
        var byRemark = new Dictionary<string, Server>(eligible.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in eligible)
        {
            if (!string.IsNullOrWhiteSpace(candidate.Id))
                byId.TryAdd(candidate.Id, candidate);
            if (!string.IsNullOrWhiteSpace(candidate.Remarks))
                byRemark.TryAdd(candidate.Remarks.Trim(), candidate);
        }

        var result = new List<Server>(urlTest.Outbounds.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in urlTest.Outbounds)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;

            var trimmed = key.Trim();
            if (!byId.TryGetValue(trimmed, out var matched) && !byRemark.TryGetValue(trimmed, out matched))
                continue;

            if (seenIds.Add(matched.Id))
                result.Add(matched);
        }

        return result;
    }
}
