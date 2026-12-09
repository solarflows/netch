using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;

public sealed class MihomoController : Guard, IServerController
{
    public MihomoController(string? executablePath = null) : base(ResolveExecutable(executablePath), encoding: Encoding.UTF8)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var dir = Path.GetDirectoryName(ExecutablePath);
            if (!string.IsNullOrEmpty(dir))
                Instance.StartInfo.WorkingDirectory = dir;
        }
    }

    private static string ResolveExecutable(string? executablePath) =>
        string.IsNullOrWhiteSpace(executablePath) ? "mihomo.exe" : CustomCoreHelper.ResolveExecutablePath(executablePath);

    public override string Name => "mihomo";
    protected override IEnumerable<string> StartedKeywords => ["Mixed(http+socks)[netch] proxy listening at:"];
    protected override IEnumerable<string> FailedKeywords => ["level=fatal", "Listener netch listen err:"];

    public ushort? Socks5LocalPort { get; set; }
    public string? LocalAddress { get; set; }

    public async Task<SocksServer> StartAsync(Server server)
    {
        var address = this.LocalAddress();
        var port = this.Socks5LocalPort();
        var dnsServer = IPAddress.TryParse(Global.Settings.OutboundDNS, out var parsedDns) ? parsedDns.ToString() : null;

        Dictionary<string, object?> config;
        string remoteHost;
        if (server is UrlTestServer urlTest)
        {
            var candidates = UrlTestUtil.ResolveCandidates(urlTest, Global.Settings.Server);
            if (candidates.Count == 0)
                throw new MessageException(i18N.Translate("URLTest has no eligible candidate nodes selected."));

            var resolvedById = await ResolveUpstreamsAsync(candidates, dnsServer);
            var entries = new List<(string Tag, Server Server, string Upstream)>(candidates.Count);
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (resolvedById.TryGetValue(candidate.Id, out var ip))
                    entries.Add(($"ut-{i}", candidate, ip));
            }

            if (entries.Count == 0)
                throw new MessageException(i18N.Translate("Lookup Server hostname failed"));

            config = MihomoConfig.BuildUrlTest(urlTest, entries, address, port);
            remoteHost = entries[0].Upstream;
        }
        else if (server is ShuntServer shunt)
        {
            var eligibleTargets = ShuntUtil.GetEligibleTargets(Global.Settings.Server);
            var referencedNodes = new List<Server>();
            var seenNodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectTarget(string? key)
            {
                var target = ShuntUtil.ResolveTarget(key, eligibleTargets);
                if (target == null)
                    return;

                if (target is UrlTestServer nestedUt)
                {
                    foreach (var candidate in UrlTestUtil.ResolveCandidates(nestedUt, Global.Settings.Server))
                    {
                        if (seenNodeIds.Add(candidate.Id))
                            referencedNodes.Add(candidate);
                    }
                    return;
                }

                if (seenNodeIds.Add(target.Id))
                    referencedNodes.Add(target);
            }

            CollectTarget(shunt.DefaultOutbound);
            foreach (var rule in shunt.Rules.Where(r => r != null && r.Enabled))
                CollectTarget(rule.Outbound);

            var resolvedById = referencedNodes.Count > 0
                ? await ResolveUpstreamsAsync(referencedNodes, dnsServer)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (referencedNodes.Count > 0 && resolvedById.Count == 0)
                throw new MessageException(i18N.Translate("Lookup Server hostname failed"));

            config = MihomoConfig.BuildShunt(shunt, Global.Settings.Server, resolvedById, address, port);
            remoteHost = resolvedById.Values.FirstOrDefault() ?? "127.0.0.1";
        }
        else
        {
            // MainController primes the system DNS cache before starting the proxy.
            var upstream = (dnsServer != null
                    ? await DnsUtils.LookupAsync(server.Address, dns: dnsServer, useCache: false)
                    : null)
                ?? await DnsUtils.LookupAsync(server.Address)
                ?? throw new MessageException(i18N.Translate("Lookup Server hostname failed"));
            config = MihomoConfig.Build(server, upstream.ToString(), address, port);
            remoteHost = upstream.ToString();
        }

        var dataDirectory = Path.Combine(Global.NetchDir, "data");
        var configPath = Path.Combine(Global.NetchDir, Constants.TempConfig);
        Directory.CreateDirectory(dataDirectory);
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(config, Global.NewCustomJsonSerializerOptions()));

        var arguments = $"-d \"{dataDirectory}\" -f \"{configPath}\"";
        await CheckConfigAsync(arguments);
        try
        {
            await StartGuardAsync(arguments);
        }
        catch (MessageException error)
        {
            throw new MessageException(i18N.TranslateFormat("{0} See logging\\mihomo.log.", error.Message));
        }

        var localIp = IPAddress.Parse(address);
        if (localIp.Equals(IPAddress.Any)) localIp = IPAddress.Loopback;
        if (localIp.Equals(IPAddress.IPv6Any)) localIp = IPAddress.IPv6Loopback;
        try
        {
            await CheckSocksAsync(localIp, port);
            if (Instance.HasExited) throw new MessageException(i18N.Translate("Mihomo has exited."));
        }
        catch (Exception error) when (error is MessageException or IOException or SocketException or OperationCanceledException)
        {
            await StopAsync();
            throw new MessageException(i18N.TranslateFormat("Mihomo failed to start. {0} See logging\\mihomo.log.", error.Message));
        }

        return new SocksServer(localIp.ToString(), port, remoteHost);
    }

    protected override void OnStartFailed() { }

    private async Task CheckConfigAsync(string arguments)
    {
        using var check = Process.Start(new ProcessStartInfo(Instance.StartInfo.FileName, $"-t {arguments}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Instance.StartInfo.WorkingDirectory
        }) ?? throw new MessageException(i18N.Translate("Could not start the Mihomo configuration check."));
        var stdout = check.StandardOutput.ReadToEndAsync();
        var stderr = check.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await check.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!check.HasExited) check.Kill();
            throw new MessageException(i18N.Translate("The Mihomo configuration check timed out."));
        }

        if (check.ExitCode != 0)
        {
            await File.WriteAllTextAsync(LogPath, (await stdout) + (await stderr));
            throw new MessageException(i18N.Translate("The Mihomo configuration check failed. See logging\\mihomo.log."));
        }
    }

    private static async Task CheckSocksAsync(IPAddress ip, ushort port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var client = new TcpClient(ip.AddressFamily);
        await client.ConnectAsync(ip, port, timeout.Token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, timeout.Token);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, timeout.Token);
        if (reply[0] != 5 || reply[1] != 0)
            throw new MessageException(i18N.Translate("The local SOCKS5 handshake failed."));
    }

    private static async Task<Dictionary<string, string>> ResolveUpstreamsAsync(
        IReadOnlyList<Server> servers,
        string? dnsServer)
    {
        var resolvedByHost = new Dictionary<string, IPAddress?>(StringComparer.OrdinalIgnoreCase);
        var uniqueHosts = servers
            .Select(c => c.Address?.Trim() ?? string.Empty)
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        using (var sem = new SemaphoreSlim(8))
        {
            var tasks = uniqueHosts.Select(async host =>
            {
                await sem.WaitAsync();
                try
                {
                    var ip = (dnsServer != null
                            ? await DnsUtils.LookupAsync(host, dns: dnsServer, useCache: false)
                            : null)
                        ?? await DnsUtils.LookupAsync(host);
                    lock (resolvedByHost)
                        resolvedByHost[host] = ip;
                }
                finally
                {
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers)
        {
            var host = server.Address?.Trim() ?? string.Empty;
            if (host.Length > 0 && resolvedByHost.TryGetValue(host, out var ip) && ip != null)
                result[server.Id] = ip.ToString();
        }

        return result;
    }
}
