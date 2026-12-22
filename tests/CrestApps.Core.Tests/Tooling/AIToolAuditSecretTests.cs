using System.Diagnostics;
using System.Text.Json;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Checks the secrets an audited argument leaves out besides the ones its own name gives away: the value of a name and
/// value pair, and the credentials a text or a URL spells out.
/// </summary>
public sealed class AIToolAuditSecretTests
{
    [Theory]
    [InlineData("""{"name":"Authorization","value":"hunter2"}""")]
    [InlineData("""{"Name":"X-Api-Key","Value":"hunter2"}""")]
    [InlineData("""{"key":"Authorization","value":"hunter2"}""")]
    [InlineData("""{"header":"Cookie","values":["hunter2"]}""")]
    [InlineData("""{"headerName":"Authorization","headerValue":"hunter2"}""")]
    [InlineData("""{"name":"API key","value":{"nested":"hunter2"}}""")]
    [InlineData("""{"headers":[{"name":"Accept","value":"text/html"},{"name":"Authorization","value":"hunter2"}]}""")]
    [InlineData("""["Authorization","hunter2"]""")]
    [InlineData("""["Accept","text/html","Authorization","hunter2"]""")]
    [InlineData("""["Authorization: Bearer hunter2"]""")]
    [InlineData("""["run","--token","hunter2"]""")]
    [InlineData("""["run","--no-auth","--token","hunter2"]""")]
    [InlineData("""{"command":"npx","arguments":["server","--password","hunter2"]}""")]
    [InlineData("""{"name":"ocp-apim-subscription-key","value":"hunter2"}""")]
    [InlineData("""{"x-functions-key":"hunter2"}""")]
    [InlineData("""{"passphrase":"correct hunter2 battery"}""")]
    [InlineData("""{"accesskey":"hunter2","accountkey":"hunter2","signingkey":"hunter2"}""")]
    [InlineData("""["ssh","--passphrase","hunter2"]""")]
    [InlineData("""{"url":"https://example.com/?api_key=hunter2"}""")]
    public void Arguments_LeaveOutASecretInJson(string json)
    {
        var values = AIToolAuditArguments.Redact(new Dictionary<string, object>
        {
            ["text"] = json,
            ["element"] = JsonSerializer.SerializeToElement(JsonSerializer.Deserialize<JsonElement>(json)),
        });

        Assert.DoesNotContain(values, pair => pair.Value.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public void Arguments_KeepThePairsThatNameNoSecret()
    {
        var values = AIToolAuditArguments.Redact(new Dictionary<string, object>
        {
            ["headers"] = """[{"name":"Accept","value":"text/html"},{"name":"Authorization","value":"hunter2"}]""",
            ["list"] = """["cats","dogs","birds"]""",
            ["arguments"] = """["run","--no-auth","--verbose","-y","server"]""",
        });

        Assert.Equal("""[{"name":"Accept","value":"text/html"},{"name":"Authorization"}]""", values["headers"]);
        Assert.Equal("""["cats","dogs","birds"]""", values["list"]);
        Assert.Equal("""["run","--no-auth","--verbose","-y","server"]""", values["arguments"]);
    }

    /// <summary>
    /// Verifies that the arguments themselves are read as a pair, as those of a tool that sets one header are.
    /// </summary>
    [Fact]
    public void Arguments_ThatAreAPair_LeaveOutTheValueOfASecret()
    {
        var secret = AIToolAuditArguments.Redact(new Dictionary<string, object> { ["value"] = "hunter2", ["name"] = "Authorization", ["target"] = "crm" });
        var ordinary = AIToolAuditArguments.Redact(new Dictionary<string, object> { ["value"] = "text/html", ["name"] = "Accept" });

        Assert.Equal(["name", "target"], secret.Keys);
        Assert.Equal("text/html", ordinary["value"]);
    }

    [Theory]
    [InlineData("https://ann:hunter2@example.com/files", "https://…@example.com/files")]
    [InlineData("https://hunter2@example.com", "https://…@example.com")]
    [InlineData("https://example.com/a?page=2&access_token=hunter2&sort=name", "https://example.com/a?page=2&access_token=…&sort=name")]
    [InlineData("https://example.com/a?sig=hunter2", "https://example.com/a?sig=…")]
    [InlineData("https://example.com/callback?code=hunter2&state=1", "https://example.com/callback?code=…&state=1")]
    [InlineData("https://example.com/#id_token=hunter2", "https://example.com/#id_token=…")]
    [InlineData("Authorization: Bearer hunter2 then list the orders", "Authorization: … then list the orders")]
    [InlineData("Authorization: Bearer x", "Authorization: …")]
    [InlineData("Authorization: Digest username=\"ann\", response=\"hunter2\"", "Authorization: …")]
    [InlineData("Cookie: theme=dark; id=hunter2", "Cookie: …")]
    [InlineData("curl -H 'Authorization: Custom a=\"hunter2\"' example.com", "curl -H 'Authorization: …' example.com")]
    [InlineData("send it with Bearer hunter2", "send it with Bearer …")]
    [InlineData("use Basic YW5uOmh1bnRlcjI= to sign in", "use Basic … to sign in")]
    [InlineData("api_key=hunter2", "api_key=…")]
    [InlineData("api-key = hunter2, page = 2", "api-key = …, page = 2")]
    [InlineData("the password: hunter2", "the password: …")]
    [InlineData("password => \"hunter2 and more\" ok", "password => \"…\" ok")]
    [InlineData("Server=db;Password=hunter2;Database=shop", "Server=db;Password=…;Database=shop")]
    [InlineData("Cookie=a=b; sid=hunter2", "Cookie=…")]
    [InlineData("Authorization=Digest username=\"ann\", response=\"hunter2\"", "Authorization=…")]
    [InlineData("https://example.com/a?cookie=hunter2&page=2", "https://example.com/a?cookie=…&page=2")]
    [InlineData("ocp-apim-subscription-key: hunter2", "ocp-apim-subscription-key: …")]
    [InlineData("tool --api-key hunter2 --page 2", "tool --api-key … --page 2")]
    [InlineData("tool -Password 'hunter2 and more' -Page 2", "tool -Password '…' -Page 2")]
    [InlineData("--token=hunter2 --page 2", "--token=… --page 2")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nhunter2\n-----END RSA PRIVATE KEY----- ok", "-----BEGIN RSA PRIVATE KEY-----…-----END RSA PRIVATE KEY----- ok")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nhunter2", "-----BEGIN PRIVATE KEY-----…")]
    [InlineData("private_key: -----BEGIN PRIVATE KEY-----\nhunter2\nhunter2\n-----END PRIVATE KEY----- ok", "private_key: -----BEGIN PRIVATE KEY-----…-----END PRIVATE KEY----- ok")]
    [InlineData("PRIVATE_KEY=-----BEGIN RSA PRIVATE KEY-----\nhunter2\n-----END RSA PRIVATE KEY-----", "PRIVATE_KEY=-----BEGIN RSA PRIVATE KEY-----…-----END RSA PRIVATE KEY-----")]
    [InlineData("tool '--token' 'hunter2' ok", "tool '--token' '…' ok")]
    [InlineData("-ArgumentList '--token','hunter2'", "-ArgumentList '--token','…'")]
    [InlineData("tool --api-key \\\n  hunter2 --page 2", "tool --api-key \\   … --page 2")]
    [InlineData("it is eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.hunter2 now", "it is … now")]
    public void Text_HidesTheCredentialsItSpellsOut(string text, string expected)
    {
        var value = AIToolAuditArguments.Redact(new Dictionary<string, object> { ["note"] = text })["note"];

        Assert.Equal(expected, value);
    }

    [Fact]
    public void AUriValue_HidesItsCredentials()
    {
        var value = AIToolAuditArguments.Redact(new Dictionary<string, object>
        {
            ["address"] = new Uri("https://ann:hunter2@example.com/?token=hunter2"),
        })["address"];

        Assert.DoesNotContain("hunter2", value, StringComparison.Ordinal);
        Assert.Contains("example.com", value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("call the customer at 10:30 about order #42")]
    [InlineData("https://example.com:8080/a/b?page=2&sort=name#top")]
    [InlineData("write to ann@example.com")]
    [InlineData("the bearer of good news has a basic plan")]
    [InlineData("Basic training starts on Monday")]
    [InlineData("a = b == c; d: e")]
    [InlineData("status code: 200")]
    [InlineData("tool --no-auth --verbose -y server")]
    [InlineData("a well-known key - the token of a friend")]
    [InlineData("-----BEGIN CERTIFICATE----- abc -----END CERTIFICATE-----")]
    [InlineData("-----BEGIN PRIVATE KEY-----")]
    [InlineData("--token")]
    [InlineData("https://")]
    [InlineData("password:")]
    [InlineData("?token=&page=2")]
    public void OrdinaryText_IsKept(string text)
    {
        var value = AIToolAuditArguments.Redact(new Dictionary<string, object> { ["note"] = text })["note"];

        Assert.Equal(text, value);
    }

    /// <summary>
    /// Verifies that texts written to make a scan slow, or to end in the middle of what it looks for, are read quickly and
    /// never stop the call.
    /// </summary>
    [Fact]
    public void AnyText_IsReadQuickly_AndNeverThrows()
    {
        string[] parts = ["'--token'", "--token \\\n", "key: -----BEGIN ", "-----BEGIN ", "-----BEGIN PRIVATE KEY-----", "--token ", "-", "token=", "token: ", "://", "://a@", "bearer ", "basic ", "eyJ", "eyJ.", "::", "= ", "\"", "'\\", "password=\"\\", "a", " ", "\ud800", "Cookie: \"", "[{"];
        var started = Stopwatch.GetTimestamp();

        foreach (var part in parts)
        {
            foreach (var other in parts)
            {
                var text = string.Concat(Enumerable.Repeat(part + other, 20_000));
                var values = AIToolAuditArguments.Redact(new Dictionary<string, object>
                {
                    ["long"] = text,
                    ["short"] = part + other,
                    ["list"] = new[] { part, other },
                });

                Assert.Equal(3, values.Count);
                Assert.True(values["long"].Length <= AIToolAuditArguments.MaxValueLength + 1);
            }
        }

        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30));
    }
}
