#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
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
public class UrlTestNodeTests
{
    [TestMethod]
    public void UrlTestServerRoundTripsViaJsonConverter()
    {
        var original = new UrlTestServer
        {
            Remarks = "Auto HK",
            Outbounds = ["id-1", "id-2"],
            Url = "https://cp.cloudflare.com/generate_204",
            IntervalSeconds = 120,
            Tolerance = 40,
            Lazy = false
        };

        var options = Netch.Global.NewCustomJsonSerializerOptions();
        options.Converters.Add(new ServerConverterWithTypeDiscriminator());

        var json = JsonSerializer.Serialize<Server>(original, options);
        var restored = JsonSerializer.Deserialize<Server>(json, options) as UrlTestServer;

        Assert.IsNotNull(restored);
        Assert.AreEqual(EConfigType.UrlTest, restored.ConfigType);
        Assert.AreEqual("Auto HK", restored.Remarks);
        CollectionAssert.AreEqual(new[] { "id-1", "id-2" }, restored.Outbounds);
        Assert.AreEqual("https://cp.cloudflare.com/generate_204", restored.Url);
        Assert.AreEqual(120, restored.IntervalSeconds);
        Assert.AreEqual(40, restored.Tolerance);
        Assert.IsFalse(restored.Lazy);
    }

    [TestMethod]
    public void UrlTestUtilFiltersAndResolvesCandidatesInOrder()
    {
        var ss1 = new ShadowsocksServer { Id = "ss1", Remarks = "HK-1", Address = "1.1.1.1", Port = 8388, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm" } };
        var vless2 = new VLESSServer { Id = "vless2", Remarks = "JP-2", Address = "2.2.2.2", Port = 443, Password = "uuid" };
        var naiveUnsupported = new NaiveServer { Id = "naive3", Remarks = "Naive-SB", Address = "3.3.3.3", Port = 443, Username = "u", Password = "p" };
        var cliUnsupported = new ExternalCliServer { Id = "cli4", Remarks = "CLI", Address = "127.0.0.1", Port = 1080, ProtoExtra = { CliExecutable = "cli.exe" } };
        var nestedUrlTest = new UrlTestServer { Id = "ut-nested", Remarks = "Nested", Outbounds = ["ss1"] };
        var invalidNode = new ShadowsocksServer { Id = "bad5", Remarks = "Bad", Address = "", Port = 0 };

        var self = new UrlTestServer
        {
            Id = "ut-self",
            Remarks = "MyUT",
            Outbounds = ["vless2", "naive3", "cli4", "ut-nested", "ss1", "vless2", "bad5"]
        };

        Server[] all = [ss1, vless2, naiveUnsupported, cliUnsupported, nestedUrlTest, invalidNode, self];

        var eligible = UrlTestUtil.GetEligibleCandidates(all, self);
        CollectionAssert.AreEqual(new[] { "ss1", "vless2" }, eligible.Select(s => s.Id).ToArray());

        var resolved = UrlTestUtil.ResolveCandidates(self, all);
        CollectionAssert.AreEqual(new[] { "vless2", "ss1" }, resolved.Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public void ServerValidatorValidatesUrlTestFields()
    {
        var valid = new UrlTestServer
        {
            Remarks = "UT",
            Outbounds = ["n1"],
            Url = "https://www.gstatic.com/generate_204",
            IntervalSeconds = 60,
            Tolerance = 30
        };
        Assert.IsNull(ServerValidator.Validate(valid));

        var noOutbounds = new UrlTestServer { Outbounds = [] };
        Assert.AreEqual("Select at least one candidate node.", ServerValidator.Validate(noOutbounds));

        var badUrl = new UrlTestServer { Outbounds = ["n1"], Url = "ftp://example.com" };
        Assert.AreEqual("Enter a valid HTTP or HTTPS test URL.", ServerValidator.Validate(badUrl));

        var lowInterval = new UrlTestServer { Outbounds = ["n1"], IntervalSeconds = 5 };
        Assert.AreEqual("Test interval must be at least 10 seconds.", ServerValidator.Validate(lowInterval));

        var negTolerance = new UrlTestServer { Outbounds = ["n1"], Tolerance = -1 };
        Assert.AreEqual("Tolerance cannot be negative.", ServerValidator.Validate(negTolerance));
    }

    [TestMethod]
    public void MihomoConfigBuildUrlTestEmitsUrlTestGroupAndRules()
    {
        var ut = new UrlTestServer
        {
            Remarks = "Auto",
            Outbounds = ["s1", "s2"],
            Url = "https://cp.cloudflare.com/generate_204",
            IntervalSeconds = 150,
            Tolerance = 25,
            Lazy = false
        };
        var c1 = new ShadowsocksServer { Id = "s1", Remarks = "N1", Address = "hk.example", Port = 8388, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm" } };
        var c2 = new VLESSServer { Id = "s2", Remarks = "N2", Address = "jp.example", Port = 443, Password = "uuid" };

        var buildMethod = typeof(MihomoController).Assembly
            .GetType("Netch.Servers.MihomoConfig")!
            .GetMethod("BuildUrlTest", BindingFlags.Static | BindingFlags.NonPublic)!;

        var candidates = new List<(string Tag, Server Server, string Upstream)>
        {
            ("ut-0", c1, "1.1.1.1"),
            ("ut-1", c2, "2.2.2.2")
        };

        var config = (Dictionary<string, object?>)buildMethod.Invoke(null, [ut, candidates, "127.0.0.1", (ushort)2801])!;
        var json = JsonSerializer.Serialize(config);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.AreEqual(2, root.GetProperty("proxies").GetArrayLength());
        Assert.AreEqual("ut-0", root.GetProperty("proxies")[0].GetProperty("name").GetString());
        Assert.AreEqual("1.1.1.1", root.GetProperty("proxies")[0].GetProperty("server").GetString());

        var group = root.GetProperty("proxy-groups")[0];
        Assert.AreEqual("upstream", group.GetProperty("name").GetString());
        Assert.AreEqual("url-test", group.GetProperty("type").GetString());
        Assert.AreEqual("https://cp.cloudflare.com/generate_204", group.GetProperty("url").GetString());
        Assert.AreEqual(150, group.GetProperty("interval").GetInt32());
        Assert.AreEqual(25, group.GetProperty("tolerance").GetInt32());
        Assert.IsFalse(group.GetProperty("lazy").GetBoolean());
        CollectionAssert.AreEqual(
            new[] { "ut-0", "ut-1" },
            group.GetProperty("proxies").EnumerateArray().Select(e => e.GetString()).ToArray());
    }
}
