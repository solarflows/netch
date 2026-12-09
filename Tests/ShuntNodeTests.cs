using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.JsonConverter;
using Netch.Models;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class ShuntNodeTests
{
    [TestMethod]
    public void ShuntServerRoundTripsViaJsonConverter()
    {
        var original = new ShuntServer
        {
            Id = "shunt-1",
            Remarks = "Smart Shunt",
            BypassLanAndReserved = true,
            EnableSniffer = true,
            DefaultOutbound = "ut-1",
            Rules =
            [
                new ShuntRule
                {
                    Id = "r1",
                    Name = "AI",
                    Enabled = true,
                    Outbound = "ut-1",
                    Domains = "geosite:openai\nopenai.com",
                    Ips = "1.1.1.1"
                }
            ]
        };

        var options = new JsonSerializerOptions
        {
            Converters = { new ServerConverterWithTypeDiscriminator() }
        };
        var json = JsonSerializer.Serialize<Server>(original, options);
        var restored = JsonSerializer.Deserialize<Server>(json, options) as ShuntServer;

        Assert.IsNotNull(restored);
        Assert.AreEqual(EConfigType.Shunt, restored.ConfigType);
        Assert.AreEqual("ut-1", restored.DefaultOutbound);
        Assert.IsTrue(restored.BypassLanAndReserved);
        Assert.IsTrue(restored.EnableSniffer);
        Assert.AreEqual(1, restored.Rules.Count);
        Assert.AreEqual("AI", restored.Rules[0].Name);
        Assert.AreEqual("geosite:openai\nopenai.com", restored.Rules[0].Domains);
    }

    [TestMethod]
    public void ShuntUtilParsesDomainAndIpRules()
    {
        Assert.IsTrue(ShuntUtil.TryParseDomainLine("geosite:openai", out var gs, out var err));
        Assert.IsNull(err);
        Assert.AreEqual(ShuntRuleEntryKind.GeoSite, gs.Kind);
        Assert.AreEqual("openai", gs.Value);

        Assert.IsTrue(ShuntUtil.TryParseDomainLine("full:api.openai.com", out var full, out _));
        Assert.AreEqual(ShuntRuleEntryKind.DomainFull, full.Kind);
        Assert.AreEqual("api.openai.com", full.Value);

        Assert.IsTrue(ShuntUtil.TryParseDomainLine("keyword:claude", out var kw, out _));
        Assert.AreEqual(ShuntRuleEntryKind.DomainKeyword, kw.Kind);

        Assert.IsTrue(ShuntUtil.TryParseDomainLine(".github.com", out var suffix, out _));
        Assert.AreEqual(ShuntRuleEntryKind.DomainSuffix, suffix.Kind);
        Assert.AreEqual("github.com", suffix.Value);

        Assert.IsTrue(ShuntUtil.TryParseIpLine("geoip:cn", out var gi, out _));
        Assert.AreEqual(ShuntRuleEntryKind.GeoIp, gi.Kind);

        Assert.IsTrue(ShuntUtil.TryParseIpLine("1.2.3.4", out var cidr, out _));
        Assert.AreEqual(ShuntRuleEntryKind.IpCidr, cidr.Kind);
        Assert.AreEqual("1.2.3.4/32", cidr.Value);

        Assert.IsFalse(ShuntUtil.TryParseIpLine("not-an-ip", out _, out var ipErr));
        Assert.IsNotNull(ipErr);
    }

    [TestMethod]
    public void ServerValidatorValidatesShuntFields()
    {
        var valid = new ShuntServer
        {
            DefaultOutbound = ShuntServer.DirectOutbound,
            Rules = [ShuntUtil.CreateChinaDirectPresetRule()]
        };
        Assert.IsNull(ServerValidator.Validate(valid));

        var missingDefault = new ShuntServer { DefaultOutbound = "" };
        Assert.IsNotNull(ServerValidator.Validate(missingDefault));

        var badIp = new ShuntServer
        {
            DefaultOutbound = ShuntServer.DirectOutbound,
            Rules = [new ShuntRule { Enabled = true, Outbound = ShuntServer.DirectOutbound, Ips = "999.999.999.999" }]
        };
        Assert.IsNotNull(ServerValidator.Validate(badIp));

        var passWallBackbone = new ShuntServer
        {
            DefaultOutbound = ShuntServer.DirectOutbound,
            Rules = [.. ShuntUtil.CreatePassWallBackbonePresets("n1"), ShuntUtil.CreateAdBlockPresetRule()]
        };
        Assert.AreEqual(7, passWallBackbone.Rules.Count);
        Assert.IsNull(ServerValidator.Validate(passWallBackbone));
    }

    [TestMethod]
    public void MihomoConfigBuildShuntSupportsNestedUrlTestAndLanBypass()
    {
        var node1 = new ShadowsocksServer { Id = "n1", Remarks = "US-1", Address = "us1.example.com", Port = 8388, Password = "pw", ProtoExtra = { SsMethod = "aes-256-gcm" } };
        var node2 = new ShadowsocksServer { Id = "n2", Remarks = "US-2", Address = "us2.example.com", Port = 8388, Password = "pw", ProtoExtra = { SsMethod = "aes-256-gcm" } };
        var node3 = new ShadowsocksServer { Id = "n3", Remarks = "JP-1", Address = "jp1.example.com", Port = 8388, Password = "pw", ProtoExtra = { SsMethod = "aes-256-gcm" } };

        var ut = new UrlTestServer
        {
            Id = "ut-us",
            Remarks = "US-Auto",
            Outbounds = ["n1", "n2"]
        };

        var shunt = new ShuntServer
        {
            Id = "sh-1",
            Remarks = "PassWall-Shunt",
            BypassLanAndReserved = true,
            EnableSniffer = true,
            DefaultOutbound = "n3",
            Rules =
            [
                new ShuntRule
                {
                    Name = "AI",
                    Enabled = true,
                    Outbound = "ut-us",
                    Domains = "geosite:openai\nopenai.com"
                },
                ShuntUtil.CreateChinaDirectPresetRule()
            ]
        };

        Server[] all = [node1, node2, node3, ut, shunt];
        var upstreams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["n1"] = "1.1.1.1",
            ["n2"] = "2.2.2.2",
            ["n3"] = "3.3.3.3"
        };

        var method = typeof(MihomoConfig).GetMethod("BuildShunt", BindingFlags.Static | BindingFlags.NonPublic)!;
        var config = (Dictionary<string, object?>)method.Invoke(null, [shunt, all, upstreams, "127.0.0.1", (ushort)2801])!;

        Assert.IsTrue(config.ContainsKey("sniffer"));
        Assert.IsTrue(config.ContainsKey("proxies"));
        Assert.IsTrue(config.ContainsKey("proxy-groups"));
        Assert.IsTrue(config.ContainsKey("rule-providers"));

        var groups = (Dictionary<string, object?>[])config["proxy-groups"]!;
        Assert.AreEqual(1, groups.Length);
        Assert.AreEqual("ut-ut-us", groups[0]["name"]);
        Assert.AreEqual("url-test", groups[0]["type"]);

        var providers = (Dictionary<string, object?>)config["rule-providers"]!;
        Assert.IsTrue(providers.ContainsKey("geosite-openai"));
        Assert.IsTrue(providers.ContainsKey("geosite-cn"));
        Assert.IsTrue(providers.ContainsKey("geoip-cn"));

        var rules = (string[])config["rules"]!;
        CollectionAssert.Contains(rules, "DOMAIN-SUFFIX,local,DIRECT");
        CollectionAssert.Contains(rules, "IP-CIDR,192.168.0.0/16,DIRECT,no-resolve");
        CollectionAssert.Contains(rules, "RULE-SET,geosite-openai,ut-ut-us");
        CollectionAssert.Contains(rules, "DOMAIN-SUFFIX,openai.com,ut-ut-us");
        CollectionAssert.Contains(rules, "RULE-SET,geosite-cn,DIRECT");
        CollectionAssert.Contains(rules, "RULE-SET,geoip-cn,DIRECT,no-resolve");
        CollectionAssert.Contains(rules, "MATCH,node-n3");
    }
}
