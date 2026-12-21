using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Checks what the tool call wrapper hands to the audit sink, and how arguments are redacted and paths named.
/// </summary>
public sealed class AIToolAuditTests
{
    [Fact]
    public void Arguments_LeaveOutSecretsAndCutLongValues()
    {
        var redacted = AIToolAuditArguments.Redact(new Dictionary<string, object>
        {
            ["query"] = "cats",
            ["password"] = "hunter2",
            ["apiKey"] = "abc",
            ["key"] = "abc",
            ["Authorization"] = "Bearer x",
            ["refresh_token"] = "x",
            ["count"] = 3,
            ["note"] = new string('a', 300),
            ["multiline"] = "one\ntwo",
        });

        Assert.Equal(["query", "count", "note", "multiline"], redacted.Keys);
        Assert.Equal("cats", redacted["query"]);
        Assert.Equal("3", redacted["count"]);
        Assert.Equal(AIToolAuditArguments.MaxValueLength + 1, redacted["note"].Length);
        Assert.Equal("one two", redacted["multiline"]);
    }

    /// <summary>
    /// Verifies that a secret in an object passed as JSON text is left out as an object's is, and that ordinary text is
    /// kept as it is.
    /// </summary>
    [Fact]
    public void Arguments_LeaveOutSecretsInJsonPassedAsText()
    {
        var nested = System.Text.Json.JsonSerializer.Serialize(new { body = """{"password":"hunter2","name":"ana"}""" });
        var arguments = new AIFunctionArguments(new Dictionary<string, object>
        {
            ["text"] = """ {"password":"hunter2","name":"ana"}""",
            ["element"] = System.Text.Json.JsonSerializer.SerializeToElement("""[{"apiKey":"hunter2"}]"""),
            ["nested"] = nested,
            ["huge"] = "{\"password\":\"hunter2\",\"pad\":\"" + new string('x', 70_000) + "\"}",
            ["plain"] = "{not json}",
        });

        var values = AIToolAuditArguments.Redact(arguments);

        Assert.DoesNotContain(values, pair => pair.Value.Contains("hunter2", StringComparison.Ordinal));
        Assert.Contains("ana", values["text"], StringComparison.Ordinal);
        Assert.Contains("ana", values["nested"], StringComparison.Ordinal);
        Assert.Equal("{not json}", values["plain"]);
    }

    /// <summary>
    /// Verifies that text the JSON reader refuses never stops the record of a call, and that it is kept only when it names
    /// no secret.
    /// </summary>
    [Theory]
    [InlineData("""{"a":"\ud800"}""", true)]
    [InlineData("""{"password":"hunter2",}""", false)]
    [InlineData("""{"key":"hunter2"} and more""", false)]
    [InlineData(""""{\"password\":\"hunter2\"}"""", false)]
    [InlineData("[urgent] call the customer", true)]
    public void Arguments_ThatAreNotReadableJson_AreRecordedWithoutTheirSecrets(string text, bool isKept)
    {
        // Act
        var value = AIToolAuditArguments.Redact(new Dictionary<string, object> { ["note"] = text })["note"];

        // Assert
        Assert.DoesNotContain("hunter2", value, StringComparison.Ordinal);
        Assert.Equal(isKept, value == text);
    }

    /// <summary>
    /// Verifies that a value that can't be read at all is recorded as left out instead of failing the call.
    /// </summary>
    [Fact]
    public void Arguments_ThatCannotBeRead_DoNotFailTheRecord()
    {
        // Act
        var redacted = AIToolAuditArguments.Redact(new Dictionary<string, object>
        {
            ["broken"] = JsonElement.Parse("""["\ud800"]"""),
            ["half"] = "{\"a\":\"" + (char)0xD800 + "\"}",
            ["query"] = "cats",
        });

        // Assert
        Assert.Equal("…", redacted["broken"]);
        Assert.StartsWith("{", redacted["half"], StringComparison.Ordinal);
        Assert.Equal("cats", redacted["query"]);
    }

    [Fact]
    public void Arguments_LeaveOutSecretsAtAnyDepth()
    {
        var redacted = AIToolAuditArguments.Redact(new Dictionary<string, object>
        {
            ["inputs"] = JsonElement.Parse("""{"user":"ann","auth":{"bearer":"x"},"items":[{"otp":"1234","sku":"A1"}],"session_id":"s"}"""),
            ["card"] = new { Number = "4111", Cvv = "123" },
            ["pin"] = "1234",
            ["ssn"] = "1",
        });

        Assert.Equal(["inputs", "card"], redacted.Keys);
        Assert.Equal("""{"user":"ann","items":[{"sku":"A1"}]}""", redacted["inputs"]);
        Assert.Equal("""{"Number":"4111"}""", redacted["card"]);
    }

    [Fact]
    public void TheDefaultSink_LogsArgumentNames_AndValuesOnlyWhenAskedTo()
    {
        var arguments = new Dictionary<string, string> { ["query"] = "cats", ["count"] = "3" };

        Assert.Equal("query, count", LoggingAIToolAuditSink.FormatArguments(arguments, withValues: false));
        Assert.Equal("query=cats, count=3", LoggingAIToolAuditSink.FormatArguments(arguments, withValues: true));
    }

    /// <summary>
    /// Verifies that the default sink logs the tools a request did not offer at Debug, since every request writes one,
    /// and keeps a refused call at Information.
    /// </summary>
    [Fact]
    public async Task TheDefaultSink_LogsTheToolsNotOfferedAtDebug_AndARefusedCallAtInformation()
    {
        var logger = new LevelRecordingLogger();
        var sink = new LoggingAIToolAuditSink(logger);

        await sink.RecordAsync(new AIToolAuditRecord { Outcome = AIToolAuditOutcome.NotOffered, ToolName = "1 tool(s)", DeniedTools = ["a"] }, TestContext.Current.CancellationToken);
        await sink.RecordAsync(new AIToolAuditRecord { Outcome = AIToolAuditOutcome.Denied, ToolName = "a" }, TestContext.Current.CancellationToken);

        Assert.Equal([LogLevel.Debug, LogLevel.Information], logger.Levels);
    }

    [Fact]
    public void ThePath_IsChatUnlessNamed_AndAgentInsideAnAgent()
    {
        Assert.Equal(AIToolCallPath.Chat, AIToolCallPath.Current);

        using (AIToolCallPath.Begin(AIToolCallPath.Mcp))
        {
            Assert.Equal(AIToolCallPath.Mcp, AIToolCallPath.Current);
        }

        Assert.Equal(AIToolCallPath.Chat, AIToolCallPath.Current);

        using var scope = AIInvocationScope.Begin();
        scope.Context.Items[AIToolCallPath.ItemKey] = AIToolCallPath.Voice;

        Assert.Equal(AIToolCallPath.Voice, AIToolCallPath.Current);

        scope.Context.AgentInvocationDepth = 1;

        Assert.Equal(AIToolCallPath.Agent, AIToolCallPath.Current);
    }

    [Theory]
    [InlineData(AIToolKind.Write, true)]
    [InlineData(AIToolKind.Destructive, true)]
    [InlineData(AIToolKind.External, true)]
    [InlineData(AIToolKind.Security, true)]
    [InlineData(AIToolKind.Read, false)]
    [InlineData(AIToolKind.Unspecified, false)]
    public async Task ACall_IsAuditedWhenItsToolChangesOrReachesOutside(AIToolKind kind, bool audited)
    {
        var (sink, services) = CreateServices(signedIn: true);
        var function = CreateFunction(kind, AIToolAccessRule.SignedInUser);

        await function.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object> { ["query"] = "cats", ["password"] = "x" }) { Services = services }, TestContext.Current.CancellationToken);

        if (!audited)
        {
            Assert.Empty(sink.Records);

            return;
        }

        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Succeeded, record.Outcome);
        Assert.Equal("audited_tool", record.ToolName);
        Assert.Equal(kind, record.Kind);
        Assert.Equal(AIToolCallerTrust.User, record.CallerTrust);
        Assert.Equal("someone", record.CallerName);
        Assert.Equal(AIToolCallPath.Chat, record.Path);
        Assert.Equal(["query"], record.Arguments.Keys);
    }

    /// <summary>
    /// Verifies that a call made by a service identity is recorded under the service's name, and under the name of the
    /// client it acts for when it marks another principal, never as that client alone.
    /// </summary>
    /// <param name="marksAClient">Whether the service identity marks a client's own principal.</param>
    /// <param name="expected">The caller name recorded.</param>
    [Theory]
    [InlineData(false, "AI service (Workflow) as Editor")]
    [InlineData(true, "Settings key for client-1")]
    public async Task ACallOfAServiceIdentity_IsRecordedUnderTheServiceName(bool marksAClient, string expected)
    {
        var (sink, services) = CreateServices(signedIn: true);
        services.GetRequiredService<IUserAccessor>().User = marksAClient
            ? AIServiceIdentity.EnsureServicePrincipal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "client-1")], "test")), "Settings key")
            : AIServiceIdentity.CreatePrincipal("AI service (Workflow) as Editor");

        var function = CreateFunction(AIToolKind.Write, AIToolAccessRule.AnonymousSafe);

        await function.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object> { ["query"] = "cats" }) { Services = services }, TestContext.Current.CancellationToken);

        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolCallerTrust.Service, record.CallerTrust);
        Assert.Equal(expected, record.CallerName);
    }

    [Fact]
    public async Task ARefusedCall_IsAuditedWhateverTheKind()
    {
        var (sink, services) = CreateServices(signedIn: false);
        var function = CreateFunction(AIToolKind.Read, AIToolAccessRule.SignedInUser);

        await function.InvokeAsync(new AIFunctionArguments { Services = services }, TestContext.Current.CancellationToken);

        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("call_access", record.Reason);
        Assert.Equal(AIToolCallerTrust.Visitor, record.CallerTrust);
        Assert.Null(record.CallerName);
    }

    [Fact]
    public async Task ACallThatReportsAFailure_IsAuditedAsFailed()
    {
        var (sink, services) = CreateServices(signedIn: true);
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, AIToolAccessRule.AnonymousSafe, AIToolKind.Write);
        var function = AIFunctionFactory.Create(() =>
        {
            AIToolInvocation.ReportFailure();

            return "failed";
        }, "audited_tool").WithAccessCheck(subject);

        await function.InvokeAsync(new AIFunctionArguments { Services = services }, TestContext.Current.CancellationToken);

        Assert.Equal(AIToolAuditOutcome.Failed, Assert.Single(sink.Records).Outcome);
    }

    private static AIFunction CreateFunction(AIToolKind kind, AIToolAccessRule rule)
    {
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, rule, kind);

        return AIFunctionFactory.Create((string query) => "done", "audited_tool").WithAccessCheck(subject);
    }

    private static (RecordingAIToolAuditSink Sink, ServiceProvider Services) CreateServices(bool signedIn)
    {
        var sink = new RecordingAIToolAuditSink();
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddSingleton<IAIToolAuditSink>(sink);
        services.AddSingleton<IUserAccessor>(new Caller
        {
            User = signedIn
                ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "test"))
                : new ClaimsPrincipal(new ClaimsIdentity()),
        });

        return (sink, services.BuildServiceProvider());
    }

    private sealed class LevelRecordingLogger : ILogger<LoggingAIToolAuditSink>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            Levels.Add(logLevel);
        }
    }

    private sealed class Caller : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }
}
