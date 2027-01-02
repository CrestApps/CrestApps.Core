using System.Collections;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.OpenAI;
using CrestApps.Core.AI.OpenAI.Azure;
using CrestApps.Core.AI.OpenAI.Azure.Models;
using CrestApps.Core.AI.OpenAI.Azure.Services;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Templates.Services;
using CrestApps.Core.Tests.Core.Orchestration;
using CrestApps.Core.Tests.Support;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OpenAI.Chat;
using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;
using AIChatRole = Microsoft.Extensions.AI.ChatRole;
using AIContent = Microsoft.Extensions.AI.AIContent;
using DataContent = Microsoft.Extensions.AI.DataContent;
using SdkChatMessage = OpenAI.Chat.ChatMessage;
using TextContent = Microsoft.Extensions.AI.TextContent;

namespace CrestApps.Core.Tests.Core.Services;

/// <summary>
/// Verifies the Azure OpenAI adapter's exact raw-message conversion and history-selection contract.
/// </summary>
public sealed class AzureOpenAICompletionClientPromptTests
{
    private const string ApiKey = "test-api-key";
    private const string ConnectionName = "test-connection";
    private const string DeploymentName = "test-deployment";
    private const string ModelName = "test-model";

    private static readonly Func<AIChatMessage, UserChatMessage> _createUserMessage =
        AzureOpenAIChatMessageConverter.CreateUserMessage;

    private static readonly Func<AICompletionContext, List<SdkChatMessage>, List<SdkChatMessage>> _getPrompts =
        CreateGetPromptsDelegate();

    /// <summary>
    /// Verifies that a positive count keeps that many converted messages (one included), and that a missing
    /// or non-positive count keeps them all.
    /// </summary>
    /// <param name="pastMessagesCount">The configured history count.</param>
    /// <param name="expectedIndexes">The expected converted-message indexes.</param>
    [Theory]
    [InlineData(null, "0,1,2,3,4")]
    [InlineData(int.MinValue, "0,1,2,3,4")]
    [InlineData(-1, "0,1,2,3,4")]
    [InlineData(0, "0,1,2,3,4")]
    [InlineData(1, "4")]
    [InlineData(2, "3,4")]
    [InlineData(3, "2,3,4")]
    [InlineData(4, "1,2,3,4")]
    [InlineData(int.MaxValue, "0,1,2,3,4")]
    public void Convert_WithPastMessagesCount_CountsConvertedMessages(
        int? pastMessagesCount,
        string expectedIndexes)
    {
        var messages = Enumerable
            .Range(0, 5)
            .Select(index => new AIChatMessage(AIChatRole.User, $"message-{index}"))
            .ToList();
        var context = new AICompletionContext
        {
            PastMessagesCount = pastMessagesCount,
        };

        var converted = AzureOpenAIChatMessageConverter.Convert(
            messages,
            pastMessagesCount);
        var prompts = _getPrompts(context, converted);
        var indexes = expectedIndexes.Split(',').Select(int.Parse).ToArray();

        Assert.Equal(indexes.Length, prompts.Count);

        for (var index = 0; index < indexes.Length; index++)
        {
            Assert.Equal(
                $"message-{indexes[index]}",
                Assert.Single(prompts[index].Content).Text);
        }
    }

    /// <summary>
    /// Verifies null, empty, and whitespace system-message handling.
    /// </summary>
    /// <param name="systemMessage">The configured system message.</param>
    /// <param name="isIncluded">Whether a system prompt should be emitted.</param>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", true)]
    [InlineData("\t", true)]
    public void GetPrompts_WithSystemMessage_UsesNullOrEmptyFiltering(
        string systemMessage,
        bool isIncluded)
    {
        var prompts = _getPrompts(
            new AICompletionContext
            {
                SystemMessage = systemMessage,
            },
            []);

        if (!isIncluded)
        {
            Assert.Empty(prompts);

            return;
        }

        var prompt = Assert.IsType<SystemChatMessage>(Assert.Single(prompts));

        Assert.Equal(systemMessage, Assert.Single(prompt.Content).Text);
    }

    /// <summary>
    /// Verifies which roles and content shapes produce converted Azure SDK messages.
    /// </summary>
    [Fact]
    public void ConvertMessages_WithRolesAndContentShapes_PreservesEligibility()
    {
        var messages = new List<AIChatMessage>
        {
            new(AIChatRole.System, "raw-system"),
            new(AIChatRole.Tool, "raw-tool"),
            new(new AIChatRole("observer"), "raw-unknown"),
            new(AIChatRole.User, (string)null),
            new(AIChatRole.User, string.Empty),
            new(AIChatRole.User, " \t"),
            new(AIChatRole.User, (IList<AIContent>)null),
            new(AIChatRole.User, []),
            new(AIChatRole.User, [new TextContent(null)]),
            new(AIChatRole.User, [new UnsupportedContent()]),
            new(AIChatRole.User, [new DataContent(ReadOnlyMemory<byte>.Empty, "image/png")]),
            new(AIChatRole.User, [new DataContent(new byte[] { 1 }, "application/pdf")]),
            new(AIChatRole.User, "user-text"),
            new(AIChatRole.Assistant, (string)null),
            new(AIChatRole.Assistant, string.Empty),
            new(AIChatRole.Assistant, " \t"),
            new(
                AIChatRole.Assistant,
                [
                    new TextContent("assistant-"),
                    new DataContent(new byte[] { 2 }, "image/png"),
                    new UnsupportedContent(),
                    new TextContent("text"),
                ]),
        };

        var converted = AzureOpenAIChatMessageConverter.Convert(
            messages,
            int.MaxValue);

        Assert.Collection(
            converted,
            message =>
            {
                var user = Assert.IsType<UserChatMessage>(message);
                var part = Assert.Single(user.Content);

                Assert.Equal(ChatMessageContentPartKind.Image, part.Kind);
                Assert.Equal("application/pdf", part.ImageBytesMediaType);
                Assert.Equal(new byte[] { 1 }, part.ImageBytes.ToArray());
            },
            message =>
            {
                var user = Assert.IsType<UserChatMessage>(message);
                var part = Assert.Single(user.Content);

                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("user-text", part.Text);
            },
            message =>
            {
                var assistant = Assert.IsType<AssistantChatMessage>(message);
                var part = Assert.Single(assistant.Content);

                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("assistant-text", part.Text);
            });
    }

    /// <summary>
    /// Verifies empty, unsupported, and mixed user content uses the existing fallback behavior.
    /// </summary>
    [Fact]
    public void CreateUserMessage_WithEmptyUnsupportedAndMixedContent_PreservesFallback()
    {
        Assert.Null(_createUserMessage(new AIChatMessage(AIChatRole.User, [])));
        Assert.Null(_createUserMessage(new AIChatMessage(
            AIChatRole.User,
            [
                new UnsupportedContent(),
                new TextContent(" \t"),
                new DataContent(ReadOnlyMemory<byte>.Empty, "image/png"),
            ])));

        var message = _createUserMessage(new AIChatMessage(
            AIChatRole.User,
            [
                new UnsupportedContent(),
                new TextContent("kept"),
                new DataContent(ReadOnlyMemory<byte>.Empty, "image/png"),
            ]));
        var part = Assert.Single(message.Content);

        Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
        Assert.Equal("kept", part.Text);
    }

    /// <summary>
    /// Verifies multiple text and binary parts retain their relative order and values.
    /// </summary>
    [Fact]
    public void CreateUserMessage_WithMultipleTextAndImageParts_PreservesPartOrder()
    {
        var message = _createUserMessage(new AIChatMessage(
            AIChatRole.User,
            [
                new TextContent("first"),
                new UnsupportedContent(),
                new DataContent(new byte[] { 1, 2 }, "image/png"),
                new TextContent(" "),
                new TextContent("last"),
                new DataContent(new byte[] { 3, 4 }, "image/jpeg"),
            ]));

        Assert.Collection(
            message.Content,
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("first", part.Text);
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Image, part.Kind);
                Assert.Equal("image/png", part.ImageBytesMediaType);
                Assert.Equal(new byte[] { 1, 2 }, part.ImageBytes.ToArray());
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("last", part.Text);
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Image, part.Kind);
                Assert.Equal("image/jpeg", part.ImageBytesMediaType);
                Assert.Equal(new byte[] { 3, 4 }, part.ImageBytes.ToArray());
            });
    }

    /// <summary>
    /// Verifies converted image parts own a copy independent from the source memory.
    /// </summary>
    [Fact]
    public void CreateUserMessage_WithImageContent_CopiesSourceBytes()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var message = _createUserMessage(new AIChatMessage(
            AIChatRole.User,
            [new DataContent(bytes, "image/png")]));

        bytes[0] = 9;

        var part = Assert.Single(message.Content);

        Assert.Equal(new byte[] { 1, 2, 3 }, part.ImageBytes.ToArray());
    }

    /// <summary>
    /// Verifies stable order and independent SDK conversion for repeated raw-message references.
    /// </summary>
    [Fact]
    public void ConvertMessages_WithDuplicateReferences_PreservesOccurrencesAndOrder()
    {
        var duplicate = new AIChatMessage(AIChatRole.User, "duplicate");
        var converted = AzureOpenAIChatMessageConverter.Convert(
            [
                new AIChatMessage(AIChatRole.User, "first"),
                duplicate,
                duplicate,
                new AIChatMessage(AIChatRole.Assistant, "last"),
            ],
            null);

        Assert.Equal(4, converted.Count);
        Assert.Equal("first", Assert.Single(converted[0].Content).Text);
        Assert.Equal("duplicate", Assert.Single(converted[1].Content).Text);
        Assert.Equal("duplicate", Assert.Single(converted[2].Content).Text);
        Assert.Equal("last", Assert.Single(converted[3].Content).Text);
        Assert.NotSame(converted[1], converted[2]);
        Assert.NotSame(converted[1].Content[0], converted[2].Content[0]);

        var prompts = _getPrompts(
            new AICompletionContext
            {
                PastMessagesCount = 2,
            },
            converted);

        Assert.Same(converted[2], prompts[0]);
        Assert.Same(converted[3], prompts[1]);
    }

    /// <summary>
    /// Verifies list and iterator inputs are each consumed once in source order.
    /// </summary>
    /// <param name="useIterator">Whether to use a forward-only iterator.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertMessages_WithListOrIterator_EnumeratesOnce(bool useIterator)
    {
        var source = new List<AIChatMessage>
        {
            new(AIChatRole.User, "first"),
            new(AIChatRole.System, "ignored"),
            new(AIChatRole.Assistant, "last"),
        };
        var enumerationCount = 0;

        IEnumerable<AIChatMessage> Enumerate()
        {
            enumerationCount++;

            foreach (var message in source)
            {
                yield return message;
            }
        }

        var converted = AzureOpenAIChatMessageConverter.Convert(
            useIterator ? Enumerate() : source,
            2);

        Assert.Equal(useIterator ? 1 : 0, enumerationCount);
        Assert.Equal("first", Assert.Single(converted[0].Content).Text);
        Assert.Equal("last", Assert.Single(converted[1].Content).Text);
    }

    /// <summary>
    /// Verifies an enumerable that permits only one enumeration remains supported.
    /// </summary>
    [Fact]
    public void ConvertMessages_WithSingleUseEnumerable_EnumeratesExactlyOnce()
    {
        var messages = new SingleUseEnumerable(
        [
            new AIChatMessage(AIChatRole.User, "first"),
            new AIChatMessage(AIChatRole.Assistant, "last"),
        ]);

        var converted = AzureOpenAIChatMessageConverter.Convert(
            messages,
            2);

        Assert.Equal(1, messages.GetEnumeratorCount);
        Assert.Equal(2, converted.Count);
    }

    /// <summary>
    /// Verifies a null message entry preserves the current null-reference failure.
    /// </summary>
    /// <param name="pastMessagesCount">The configured history count.</param>
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(2)]
    public void ConvertMessages_WithNullEntry_ThrowsAtThatEntry(int? pastMessagesCount)
    {
        Assert.Throws<NullReferenceException>(() =>
            AzureOpenAIChatMessageConverter.Convert(
                [
                    new AIChatMessage(AIChatRole.User, "first"),
                    null,
                    new AIChatMessage(AIChatRole.Assistant, "last"),
                ],
                pastMessagesCount));
    }

    /// <summary>
    /// Verifies content-enumeration failures propagate from user-message conversion unchanged.
    /// </summary>
    [Fact]
    public void CreateUserMessage_WhenContentEnumerationThrows_PropagatesExactException()
    {
        var expectedException = new InvalidOperationException("content-enumeration");
        var contents = new ThrowingEnumeratorList(
            [new TextContent("text")],
            expectedException);
        var message = new AIChatMessage(AIChatRole.User, contents);

        var exception = Assert.Throws<InvalidOperationException>(
            () => _createUserMessage(message));

        Assert.Same(expectedException, exception);
    }

    /// <summary>
    /// Verifies both completion paths throw on an early conversion failure even when a bounded tail would discard it.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WhenDiscardedMessageConversionThrows_PropagatesBeforeRequest(bool streaming)
    {
        var expectedException = new InvalidOperationException("discarded-conversion");
        var messages = new AIChatMessage[]
        {
            new(
                AIChatRole.User,
                new ThrowingEnumeratorList(
                    [new TextContent("discarded")],
                    expectedException)),
            new(AIChatRole.User, "retained-user"),
            new(AIChatRole.Assistant, "retained-assistant"),
        };
        using var clientContext = CreateCompletionClient(streaming);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeCompletionAsync(
                clientContext.Client,
                messages,
                new AICompletionContext
                {
                    ChatDeploymentName = DeploymentName,
                    DisableTools = true,
                    PastMessagesCount = 2,
                },
                streaming,
                TestContext.Current.CancellationToken));

        Assert.Same(expectedException, exception);
        Assert.Null(clientContext.Handler.RequestBody);
    }

    /// <summary>
    /// Verifies the otherwise-unused post-conversion text read remains observable in both completion paths.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WhenPostConversionTextReadThrows_PropagatesBeforeTailSelection(bool streaming)
    {
        var expectedException = new InvalidOperationException("post-conversion-text");
        var messages = new AIChatMessage[]
        {
            new(
                AIChatRole.User,
                new ThrowOnCountAccessList(
                    [new TextContent("discarded")],
                    2,
                    expectedException)),
            new(AIChatRole.User, "retained-user"),
            new(AIChatRole.Assistant, "retained-assistant"),
        };
        using var clientContext = CreateCompletionClient(streaming);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeCompletionAsync(
                clientContext.Client,
                messages,
                new AICompletionContext
                {
                    ChatDeploymentName = DeploymentName,
                    DisableTools = true,
                    PastMessagesCount = 2,
                },
                streaming,
                TestContext.Current.CancellationToken));

        Assert.Same(expectedException, exception);
        Assert.Null(clientContext.Handler.RequestBody);
    }

    /// <summary>
    /// Verifies the second aggregate-text read for a successful assistant remains observable.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WhenAssistantSecondTextReadThrows_PropagatesBeforeTailSelection(bool streaming)
    {
        var expectedException = new InvalidOperationException("assistant-second-text");
        var messages = new AIChatMessage[]
        {
            new(
                AIChatRole.Assistant,
                new ThrowOnCountAccessList(
                    [new TextContent("discarded")],
                    2,
                    expectedException)),
            new(AIChatRole.User, "retained-user"),
            new(AIChatRole.Assistant, "retained-assistant"),
        };
        using var clientContext = CreateCompletionClient(streaming);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeCompletionAsync(
                clientContext.Client,
                messages,
                new AICompletionContext
                {
                    ChatDeploymentName = DeploymentName,
                    DisableTools = true,
                    PastMessagesCount = 2,
                },
                streaming,
                TestContext.Current.CancellationToken));

        Assert.Same(expectedException, exception);
        Assert.Null(clientContext.Handler.RequestBody);
    }

    /// <summary>
    /// Verifies both completion paths enumerate once, copy image bytes at encounter time, and send the same bounded prompts.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithMutableSingleUseHistory_PreservesPromptConstruction(bool streaming)
    {
        var bytes = new byte[] { 1, 2 };

        IEnumerable<AIChatMessage> EnumerateMessages()
        {
            yield return new AIChatMessage(AIChatRole.User, "discarded");
            yield return new AIChatMessage(
                AIChatRole.User,
                [
                    new TextContent("look"),
                    new DataContent(bytes, "image/png"),
                ]);

            bytes[0] = 9;

            yield return new AIChatMessage(AIChatRole.Assistant, "retained-assistant");
        }

        var messages = new SingleUseEnumerable(EnumerateMessages());
        using var clientContext = CreateCompletionClient(streaming);
        using var cancellationTokenSource = new CancellationTokenSource();
        var context = new AICompletionContext
        {
            ChatDeploymentName = DeploymentName,
            DisableTools = true,
            SystemMessage = "system",
            PastMessagesCount = 2,
            Temperature = 0.25f,
            TopP = 0.75f,
            FrequencyPenalty = 0.5f,
            PresencePenalty = 0.25f,
            MaxTokens = 64,
        };

        await InvokeCompletionAsync(
            clientContext.Client,
            messages,
            context,
            streaming,
            cancellationTokenSource.Token);

        Assert.Equal(1, messages.GetEnumeratorCount);
        Assert.True(clientContext.Handler.CancellationToken.CanBeCanceled);
        Assert.Contains($"/openai/deployments/{ModelName}/chat/completions", clientContext.Handler.RequestUri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("api-version=", clientContext.Handler.RequestUri.Query, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(clientContext.Handler.RequestBody);
        var root = document.RootElement;
        var requestMessages = root.GetProperty("messages");

        Assert.Equal(3, requestMessages.GetArrayLength());
        Assert.Equal("system", requestMessages[0].GetProperty("role").GetString());
        Assert.Equal("system", requestMessages[0].GetProperty("content").GetString());
        Assert.Equal("user", requestMessages[1].GetProperty("role").GetString());
        Assert.Equal("assistant", requestMessages[2].GetProperty("role").GetString());
        Assert.Equal("retained-assistant", requestMessages[2].GetProperty("content").GetString());

        var contentParts = requestMessages[1].GetProperty("content");

        Assert.Equal(2, contentParts.GetArrayLength());
        Assert.Equal("text", contentParts[0].GetProperty("type").GetString());
        Assert.Equal("look", contentParts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", contentParts[1].GetProperty("type").GetString());
        Assert.Equal(
            "data:image/png;base64,AQI=",
            contentParts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal(0.25, root.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(0.75, root.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(0.5, root.GetProperty("frequency_penalty").GetDouble(), 3);
        Assert.Equal(0.25, root.GetProperty("presence_penalty").GetDouble(), 3);
        var hasMaxTokens =
            root.TryGetProperty("max_completion_tokens", out var maxTokens) ||
            root.TryGetProperty("max_tokens", out maxTokens);

        Assert.True(hasMaxTokens, clientContext.Handler.RequestBody);
        Assert.Equal(64, maxTokens.GetInt32());
    }

    /// <summary>
    /// Verifies a request that carries function tools and a reasoning effort goes to the Responses API client
    /// instead of Chat Completions, which reasoning models reject for that combination.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithToolsAndReasoningEffort_UsesResponsesApi(bool streaming)
    {
        var responsesClient = new CapturingChatClient();
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync(responsesClient);
        using var clientContext = CreateCompletionClient(streaming, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium)], clientFactory.Object);

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "What time is it?")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming,
            TestContext.Current.CancellationToken);

        Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.Medium, responsesClient.LastOptions.Reasoning.Effort);
        Assert.Single(responsesClient.LastOptions.Tools);
        Assert.Null(clientContext.Handler.RequestUri);
    }

    /// <summary>
    /// Verifies the Responses API request keeps only the text of an assistant message whose tool calls are not a complete
    /// pair with the next message, so a function call without its result never reaches the Responses API.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithResponsesApi_SendsOnlyTheTextOfAssistantMessages(bool streaming)
    {
        var responsesClient = new CapturingChatClient();
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync(responsesClient);
        using var clientContext = CreateCompletionClient(streaming, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium)], clientFactory.Object);
        var functionCall = new Microsoft.Extensions.AI.FunctionCallContent("call-1", "get_time");

        await InvokeCompletionAsync(
            clientContext.Client,
            [
                new AIChatMessage(AIChatRole.User, "What time is it?"),
                new AIChatMessage(AIChatRole.Assistant, [functionCall]),
                new AIChatMessage(AIChatRole.Assistant, [new TextContent("It is noon."), functionCall]),
                new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent("call-1", "12:00")]),
                new AIChatMessage(AIChatRole.User, "And in Paris?"),
            ],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
                SystemMessage = "You are helpful.",
            },
            streaming,
            TestContext.Current.CancellationToken);

        Assert.Collection(
            responsesClient.LastMessages,
            message => Assert.Equal(AIChatRole.System, message.Role),
            message => Assert.Equal("What time is it?", message.Text),
            message =>
            {
                Assert.Equal(AIChatRole.Assistant, message.Role);
                Assert.Equal("It is noon.", message.Text);
                Assert.All(message.Contents, content => Assert.IsType<TextContent>(content));
            },
            message => Assert.Equal("And in Paris?", message.Text));
    }

    /// <summary>
    /// Verifies a Responses API request that continues a turn on the page it opened keeps the tool calls the turn made
    /// on the earlier pages, with their results and in order, so the model knows what it already read.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithResponsesApi_ContinuingOnTheNextPage_KeepsTheEarlierCallsAndResults(bool streaming)
    {
        var sent = await GetResponsesApiMessagesAsync(
            [
                new AIChatMessage(AIChatRole.User, "Tell me the order of the first two records."),
                .. CreateAnsweredToolCall("open-1", "Opening record 1."),
                .. CreateAnsweredToolCall("read-1", "Order: 20"),
                new AIChatMessage(AIChatRole.Assistant, "Going back to the list."),
                .. CreateAnsweredToolCall("open-list", "Opening the list."),
                new AIChatMessage(AIChatRole.User, "The page has loaded. Continue with my last request."),
            ],
            pastMessagesCount: null,
            streaming);

        Assert.Equal(
            [
                "user: Tell me the order of the first two records.",
                "call open-1",
                "result open-1: Opening record 1.",
                "call read-1",
                "result read-1: Order: 20",
                "assistant: Going back to the list.",
                "call open-list",
                "result open-list: Opening the list.",
                "user: The page has loaded. Continue with my last request.",
            ],
            sent);
    }

    /// <summary>
    /// Verifies a Responses API request for an ordinary follow-up message keeps the answered tool calls of the earlier
    /// turn, and leaves out a call that has no result and a result that has no call.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithResponsesApi_FollowUpMessage_KeepsOnlyTheAnsweredCalls(bool streaming)
    {
        var sent = await GetResponsesApiMessagesAsync(
            [
                new AIChatMessage(AIChatRole.User, "Which items are there?"),
                .. CreateAnsweredToolCall("answered", "Items: 7, 8"),
                new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent("unanswered", "use_page")]),
                new AIChatMessage(AIChatRole.Assistant, "There are two items."),
                new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent("without-call", "Items: 9")]),
                new AIChatMessage(AIChatRole.User, "What are their numbers?"),
            ],
            pastMessagesCount: null,
            streaming);

        Assert.Equal(
            [
                "user: Which items are there?",
                "call answered",
                "result answered: Items: 7, 8",
                "assistant: There are two items.",
                "user: What are their numbers?",
            ],
            sent);
    }

    /// <summary>
    /// Verifies the limit on past messages of a Responses API request counts the user messages and the assistant's text,
    /// not the tool calls and results: calls made on several pages do not push out the request they were made for, and
    /// a call is kept or left out together with its result.
    /// </summary>
    /// <param name="pastMessagesCount">The limit on past messages.</param>
    /// <param name="expectedMessages">How many of the newest messages of the history are sent.</param>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 4)]
    [InlineData(3, 9)]
    [InlineData(4, 10)]
    [InlineData(5, 13)]
    [InlineData(100, 13)]
    public async Task Completion_WithResponsesApi_PastMessagesCount_DoesNotCountToolCalls(int pastMessagesCount, int expectedMessages)
    {
        string[] history =
        [
            "user: Which records are there?",
            "call list",
            "result list: Records 1 and 2",
            "assistant: There are two records.",
            "user: Tell me the order of each.",
            "call open-1",
            "result open-1: Opening record 1.",
            "call read-1",
            "result read-1: Order: 20",
            "assistant: The first is 20.",
            "call open-2",
            "result open-2: Opening record 2.",
            "user: The page has loaded. Continue with my last request.",
        ];

        var sent = await GetResponsesApiMessagesAsync(
            [
                new AIChatMessage(AIChatRole.User, "Which records are there?"),
                .. CreateAnsweredToolCall("list", "Records 1 and 2"),
                new AIChatMessage(AIChatRole.Assistant, "There are two records."),
                new AIChatMessage(AIChatRole.User, "Tell me the order of each."),
                .. CreateAnsweredToolCall("open-1", "Opening record 1."),
                .. CreateAnsweredToolCall("read-1", "Order: 20"),
                new AIChatMessage(AIChatRole.Assistant, "The first is 20."),
                .. CreateAnsweredToolCall("open-2", "Opening record 2."),
                new AIChatMessage(AIChatRole.User, "The page has loaded. Continue with my last request."),
            ],
            pastMessagesCount,
            streaming: true);

        Assert.Equal(history.TakeLast(expectedMessages), sent);
    }

    /// <summary>
    /// Verifies a Responses API request that resumes after a person answered tool approvals keeps the answered tool
    /// calls of the paused turn and of the turns before it, with their results, so the model sees what was already done.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    /// <param name="pastMessagesCount">The limit on past messages, or <see langword="null"/> for none.</param>
    /// <param name="expectedMessages">How many messages the request has after the system message.</param>
    /// <param name="expectedCalls">The ids of the tool calls the request has.</param>
    [Theory]
    [InlineData(false, null, 9, new[] { "earlier-1", "create-1" })]
    [InlineData(true, null, 9, new[] { "earlier-1", "create-1" })]
    [InlineData(true, 4, 6, new[] { "create-1" })]
    [InlineData(true, 3, 5, new[] { "create-1" })]
    [InlineData(true, 2, 2, new string[0])]
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
    public async Task Completion_WithResponsesApi_ResumingAfterAnApproval_KeepsTheAnsweredCalls(bool streaming, int? pastMessagesCount, int expectedMessages, string[] expectedCalls)
    {
        var responsesClient = new CapturingChatClient();
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync(responsesClient);
        using var clientContext = CreateCompletionClient(streaming, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium)], clientFactory.Object);
        var approval = new Microsoft.Extensions.AI.ToolApprovalRequestContent("ficc_delete-1", new Microsoft.Extensions.AI.FunctionCallContent("delete-1", "delete_item"));

        await InvokeCompletionAsync(
            clientContext.Client,
            [
                new AIChatMessage(AIChatRole.User, "Which items are there?"),
                new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent("earlier-1", "list_items")]),
                new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent("earlier-1", "Items: 7, 8")]),
                new AIChatMessage(AIChatRole.Assistant, "There are items 7 and 8."),
                new AIChatMessage(AIChatRole.User, "Create item 9 and delete item 7."),
                new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent("create-1", "create_item")]),
                new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent("create-1", "Created item 9.")]),
                new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent("unanswered-1", "list_items")]),
                new AIChatMessage(AIChatRole.Assistant, [approval]),
                new AIChatMessage(AIChatRole.User, [approval.CreateResponse(approved: true, reason: null)]),
            ],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
                SystemMessage = "You are helpful.",
                PastMessagesCount = pastMessagesCount,
            },
            streaming,
            TestContext.Current.CancellationToken);

        var messages = responsesClient.LastMessages;

        Assert.Equal(AIChatRole.System, messages[0].Role);
        Assert.Equal(expectedMessages, messages.Count - 1);

        // The request always ends with the approval request and the person's answer.
        Assert.IsType<Microsoft.Extensions.AI.ToolApprovalRequestContent>(Assert.Single(messages[^2].Contents));
        Assert.IsType<Microsoft.Extensions.AI.ToolApprovalResponseContent>(Assert.Single(messages[^1].Contents));

        var calls = messages.SelectMany(message => message.Contents).OfType<Microsoft.Extensions.AI.FunctionCallContent>().Select(call => call.CallId).ToList();
        var results = messages.SelectMany(message => message.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().Select(result => result.CallId).ToList();

        // A call without a result is never sent, and neither is a result without its call.
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(expectedCalls, results);
    }
#pragma warning restore MEAI001

    /// <summary>
    /// Verifies a Responses API request that resumes a run after an approval keeps the calls made before a message the user
    /// sent while the run was going, and not only the calls made after it.
    /// </summary>
    [Fact]
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
    public async Task Streaming_WithResponsesApi_ResumingASteeredRunAfterAnApproval_KeepsTheCallsBeforeTheMessage()
    {
        var responsesClient = new CapturingChatClient();
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync(responsesClient);
        using var clientContext = CreateCompletionClient(streaming: true, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium)], clientFactory.Object);
        var approval = new Microsoft.Extensions.AI.ToolApprovalRequestContent("ficc_delete-1", new Microsoft.Extensions.AI.FunctionCallContent("delete-1", "delete_item"));

        await InvokeCompletionAsync(
            clientContext.Client,
            [
                new AIChatMessage(AIChatRole.User, "Create item 9 and delete item 7."),
                new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent("create-1", "create_item")]),
                new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent("create-1", "Created item 9.")]),
                new AIChatMessage(AIChatRole.User, "Create item 10 too."),
                new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent("create-2", "create_item")]),
                new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent("create-2", "Created item 10.")]),
                new AIChatMessage(AIChatRole.Assistant, [approval]),
                new AIChatMessage(AIChatRole.User, [approval.CreateResponse(approved: true, reason: null)]),
            ],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming: true,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            ["user:Create item 9 and delete item 7.", "call:create-1", "result:create-1", "user:Create item 10 too.", "call:create-2", "result:create-2"],
            TurnSteeringTests.Describe(responsesClient.LastMessages.Where(message => message.Role != AIChatRole.System).SkipLast(2)));
        Assert.IsType<Microsoft.Extensions.AI.ToolApprovalResponseContent>(Assert.Single(responsesClient.LastMessages[^1].Contents));
    }
#pragma warning restore MEAI001

    /// <summary>
    /// Verifies the Chat Completions tool-calling loop marks the result of a call that failed, as the function-invoking
    /// chat client does, and leaves the result of one that worked alone.
    /// </summary>
    /// <param name="toolName">The name of the offered tool. The model always calls <c>content-agent</c>.</param>
    /// <param name="behavior">What the tool does.</param>
    /// <param name="expectedFailure">Whether the call fails.</param>
    [Theory]
    [InlineData("content-agent", "works", false)]
    [InlineData("content-agent", "refuses", true)]
    [InlineData("content-agent", "throws", true)]
    [InlineData("another-tool", "works", true)]
    public async Task Streaming_MarksTheResultOfACallThatFailed(string toolName, string behavior, bool expectedFailure)
    {
        var tool = Microsoft.Extensions.AI.AIFunctionFactory.Create(
            () =>
            {
                if (behavior == "throws")
                {
                    throw new InvalidOperationException("Broken.");
                }

                if (behavior == "refuses")
                {
                    AIToolInvocation.ReportFailure();
                }

                return "done";
            },
            toolName);
        using var clientContext = CreateCompletionClient(
            streaming: true,
            [new SingleToolHandler(tool)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            streamingResponse: CreateStreamingToolCallResponse());
        using var scope = AIInvocationScope.Begin();
        var results = new List<Microsoft.Extensions.AI.FunctionResultContent>();

        await foreach (var update in clientContext.Client.CompleteStreamingAsync(
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext { ChatDeploymentName = DeploymentName },
            TestContext.Current.CancellationToken))
        {
            results.AddRange(update.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>());
        }

        Assert.NotEmpty(results);
        Assert.All(results, result => Assert.Equal(expectedFailure, ToolCallFailures.IsFailure(result)));
    }

    /// <summary>
    /// Verifies the Chat Completions tool-calling loop tells a tool the id of the call it answers, and ends the turn
    /// without asking the model again when the tool is an agent that paused for a person's approval. Without a pause
    /// the loop asks the model again after the tool call.
    /// </summary>
    /// <param name="pauses">Whether the called agent pauses for an approval.</param>
    /// <param name="expectedRequests">How many requests the model receives.</param>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Streaming_WhenACalledAgentPausedForAnApproval_EndsTheTurnWithoutAskingTheModelAgain(bool pauses, int expectedRequests)
    {
        var agent = new PausingAgentProbe { Pauses = pauses };
        using var clientContext = CreateCompletionClient(
            streaming: true,
            [new SingleToolHandler(agent)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            streamingResponse: CreateStreamingToolCallResponse());
        using var scope = AIInvocationScope.Begin();

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming: true,
            TestContext.Current.CancellationToken);

        // The fixture allows one more round of tool calls after the first, so a turn that goes on asks twice.
        Assert.Equal(expectedRequests, clientContext.Handler.RequestCount);
        Assert.Equal(expectedRequests, agent.CallIds.Count);
        Assert.All(agent.CallIds, callId => Assert.Equal("call-agent-1", callId));
        Assert.Equal(pauses, AgentToolApprovals.IsTurnPaused(scope.Context));
    }

    /// <summary>
    /// Verifies the Chat Completions tool-calling loop adds a message the user sends during a tool call to the next
    /// request, after the result of the call.
    /// </summary>
    [Fact]
    public async Task Streaming_AMessageTheUserSendsDuringAToolCall_FollowsItsResultInTheNextRequest()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);
        var isAccepted = false;
        var tool = Microsoft.Extensions.AI.AIFunctionFactory.Create(() =>
        {
            isAccepted = isAccepted || probe.Add("s1", "Keep item 8.");

            return "done";
        }, "content-agent");
        using var clientContext = CreateCompletionClient(
            streaming: true,
            [new SingleToolHandler(tool)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            streamingResponse: CreateStreamingToolCallResponse());

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming: true,
            TestContext.Current.CancellationToken);

        Assert.True(isAccepted);
        Assert.Equal(2, clientContext.Handler.RequestCount);

        using var request = JsonDocument.Parse(clientContext.Handler.RequestBody);
        var messages = request.RootElement.GetProperty("messages").EnumerateArray().ToList();

        Assert.Equal(["user", "assistant", "tool", "user"], messages.Select(message => message.GetProperty("role").GetString()));
        Assert.Contains("<Keep item 8.>", messages[^1].GetProperty("content").ToString(), StringComparison.Ordinal);
        Assert.Equal(["s1"], probe.Applied);
    }

    /// <summary>
    /// Verifies a Responses API request does the same.
    /// </summary>
    [Fact]
    public async Task Streaming_WithResponsesApi_AMessageTheUserSendsDuringAToolCall_FollowsItsResultInTheNextRequest()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);
        var isAccepted = false;
        var tool = Microsoft.Extensions.AI.AIFunctionFactory.Create(() =>
        {
            isAccepted = isAccepted || probe.Add("s1", "Keep item 8.");

            return "done";
        }, "delete_item");
        var responsesClient = new CapturingChatClient
        {
            ResponseContents = [new Microsoft.Extensions.AI.FunctionCallContent("c1", "delete_item", new Dictionary<string, object>())],
        };
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync((AIDeployment _, Action<Microsoft.Extensions.AI.ChatClientBuilder> configure) =>
            {
                var builder = new Microsoft.Extensions.AI.ChatClientBuilder(responsesClient);

                configure(builder);

                return builder.Build();
            });
        using var clientContext = CreateCompletionClient(
            streaming: true,
            [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium, tool)],
            clientFactory.Object);

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming: true,
            TestContext.Current.CancellationToken);

        Assert.True(isAccepted);

        var steer = responsesClient.LastMessages[^1];

        Assert.Equal(AIChatRole.User, steer.Role);
        Assert.Equal("<Keep item 8.>", steer.Text);
        Assert.Equal(["s1"], probe.Applied);
    }

    /// <summary>
    /// Verifies the non-streaming loop, which a streaming request falls back to when the deployment cannot stream,
    /// ends the turn after an agent paused for an approval, as the streaming loop does, and returns the calls.
    /// </summary>
    /// <param name="pauses">Whether the called agent pauses for an approval.</param>
    /// <param name="expectedRequests">How many requests the model receives.</param>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task NonStreaming_WhenACalledAgentPausedForAnApproval_EndsTheTurnWithoutAskingTheModelAgain(bool pauses, int expectedRequests)
    {
        var agent = new PausingAgentProbe { Pauses = pauses };
        using var clientContext = CreateCompletionClient(
            streaming: false,
            [new SingleToolHandler(agent)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            completionResponse: CreateToolCallCompletionResponse());
        using var scope = AIInvocationScope.Begin();

        var response = await clientContext.Client.CompleteAsync(
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            TestContext.Current.CancellationToken);

        // The fixture allows one round of tool calls, after which a turn that goes on asks the model once more.
        Assert.Equal(expectedRequests, clientContext.Handler.RequestCount);
        Assert.Equal("call-agent-1", Assert.Single(agent.CallIds));

        if (pauses)
        {
            // The caller gets the call and its result, as the streaming loop gives them.
            var contents = response.Messages.SelectMany(message => message.Contents).ToList();

            Assert.Equal("call-agent-1", Assert.Single(contents.OfType<Microsoft.Extensions.AI.FunctionCallContent>()).CallId);
            Assert.Equal("call-agent-1", Assert.Single(contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>()).CallId);
        }
    }

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
    /// <summary>
    /// Verifies the non-streaming loop never runs a tool that requires an approval: the request pauses with an
    /// approval request, as the streaming loop does, and the model is not asked again.
    /// </summary>
    [Fact]
    public async Task NonStreaming_AToolThatRequiresApproval_DoesNotRun_AndTheResponseAsksForTheApproval()
    {
        var tool = new PausingAgentProbe();
        using var clientContext = CreateCompletionClient(
            streaming: false,
            [new SingleToolHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(tool))],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            completionResponse: CreateToolCallCompletionResponse());
        using var scope = AIInvocationScope.Begin();

        var response = await clientContext.Client.CompleteAsync(
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            TestContext.Current.CancellationToken);

        var request = Assert.Single(response.Messages.SelectMany(message => message.Contents).OfType<Microsoft.Extensions.AI.ToolApprovalRequestContent>());

        Assert.Empty(tool.CallIds);
        Assert.Equal(1, clientContext.Handler.RequestCount);
        Assert.Equal("ficc_call-agent-1", request.RequestId);
        Assert.Equal("content-agent", Assert.IsType<Microsoft.Extensions.AI.FunctionCallContent>(request.ToolCall).Name);
    }

    /// <summary>
    /// Verifies that the approval request says what the tool is and does, so a call the person rejects is recorded as that.
    /// </summary>
    [Fact]
    public async Task NonStreaming_TheApprovalRequest_SaysWhatTheToolIsAndDoes()
    {
        // Arrange
        var tool = new PausingAgentProbe();
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.McpTool, tool.Name, "conn", AIToolAccessRule.SignedInUser, AIToolKind.Destructive, true);
        using var clientContext = CreateCompletionClient(
            streaming: false,
            [new SingleToolHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(tool).WithAccessCheck(subject))],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            completionResponse: CreateToolCallCompletionResponse(),
            configureServices: services => services
                .AddSingleton(TestAccessSubjects.Gate(allowAll: true))
                .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")))));
        using var scope = AIInvocationScope.Begin();

        // Act
        var response = await clientContext.Client.CompleteAsync(
            [new AIChatMessage(AIChatRole.User, "Delete item 7.")],
            new AICompletionContext { ChatDeploymentName = DeploymentName },
            TestContext.Current.CancellationToken);

        // Assert
        var request = Assert.Single(response.Messages.SelectMany(message => message.Contents).OfType<Microsoft.Extensions.AI.ToolApprovalRequestContent>());
        var stored = new ChatTurnToolCall();
        ToolApprovalRequests.CopyTool(request, stored);
        Assert.Equal(AIToolAccessSubjectType.McpTool, stored.ToolType);
        Assert.Equal(AIToolKind.Destructive, stored.ToolKind);
    }

    /// <summary>
    /// Verifies that the approval request carries the sentence the tool wrote about the call, as with the
    /// function-invoking chat client.
    /// </summary>
    /// <param name="streaming">Whether the request streams.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheApprovalRequest_HasTheSentenceTheToolWrote(bool streaming)
    {
        var tool = new PausingAgentProbe();
        var definition = new AIToolDefinitionEntry(typeof(PausingAgentProbe))
        {
            AccessRule = AIToolAccessRule.SignedInUser,
            ApprovalSummaryWriter = (_, _) => ValueTask.FromResult<ToolApprovalSummary>("Delete the item \"Holiday schedule\""),
        };
        using var clientContext = CreateCompletionClient(
            streaming,
            [new SingleToolHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(tool).WithAccessCheck(AIToolAccessSubject.ForDefinition(definition)))],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            streamingResponse: streaming ? CreateStreamingToolCallResponse() : null,
            completionResponse: streaming ? null : CreateToolCallCompletionResponse(),
            configureServices: services => services
                .AddSingleton(TestAccessSubjects.Gate(allowAll: true))
                .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")))));
        using var scope = AIInvocationScope.Begin();

        var contents = new List<Microsoft.Extensions.AI.AIContent>();
        var context = new AICompletionContext { ChatDeploymentName = DeploymentName };

        if (streaming)
        {
            await foreach (var update in clientContext.Client.CompleteStreamingAsync([new AIChatMessage(AIChatRole.User, "Delete item 7.")], context, TestContext.Current.CancellationToken))
            {
                contents.AddRange(update.Contents);
            }
        }
        else
        {
            var response = await clientContext.Client.CompleteAsync([new AIChatMessage(AIChatRole.User, "Delete item 7.")], context, TestContext.Current.CancellationToken);

            contents.AddRange(response.Messages.SelectMany(message => message.Contents));
        }

        var request = Assert.Single(contents.OfType<Microsoft.Extensions.AI.ToolApprovalRequestContent>());

        Assert.Equal("Delete the item \"Holiday schedule\"", ToolApprovalRequests.GetSummary(request));
        Assert.Empty(tool.CallIds);
    }

    /// <summary>
    /// Verifies that a call that needs an approval but that the gate refuses is never shown to a person, as with the
    /// function-invoking chat client: the round is not paused, the tool does not run, and the model is told the call
    /// was refused.
    /// </summary>
    /// <param name="streaming">Whether the request streams.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallThatNeedsAnApproval_ButThatTheGateRefuses_IsRefusedWithoutAskingAPerson(bool streaming)
    {
        var tool = new PausingAgentProbe();
        var checkedTool = new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(tool)
            .WithAccessCheck(TestAccessSubjects.ForRole(tool.Name, "Administrator"));

        using var clientContext = CreateCompletionClient(
            streaming,
            [new SingleToolHandler(checkedTool)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            streamingResponse: streaming ? CreateStreamingToolCallResponse() : null,
            completionResponse: streaming ? null : CreateToolCallCompletionResponse(),
            configureServices: services => services
                .AddSingleton(TestAccessSubjects.Gate())
                .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")))));
        using var scope = AIInvocationScope.Begin();

        var context = new AICompletionContext { ChatDeploymentName = DeploymentName };
        IEnumerable<Microsoft.Extensions.AI.AIContent> contents;

        if (streaming)
        {
            var updates = new List<Microsoft.Extensions.AI.ChatResponseUpdate>();

            await foreach (var update in clientContext.Client.CompleteStreamingAsync([new AIChatMessage(AIChatRole.User, "Delete item 7.")], context, TestContext.Current.CancellationToken))
            {
                updates.Add(update);
            }

            contents = updates.SelectMany(update => update.Contents);
        }
        else
        {
            var response = await clientContext.Client.CompleteAsync([new AIChatMessage(AIChatRole.User, "Delete item 7.")], context, TestContext.Current.CancellationToken);

            contents = response.Messages.SelectMany(message => message.Contents);
        }

        Assert.DoesNotContain(contents, content => content is Microsoft.Extensions.AI.ToolApprovalRequestContent);
        Assert.Empty(tool.CallIds);
        Assert.True(clientContext.Handler.RequestCount > 1);
    }

    /// <summary>
    /// Verifies a non-streaming request that resumes after a person approved a call runs that call first, then asks
    /// the model, and returns the call with its result before the answer.
    /// </summary>
    [Fact]
    public async Task NonStreaming_ResumingAfterAnApproval_RunsTheApprovedCallFirst()
    {
        var tool = new PausingAgentProbe();
        using var clientContext = CreateCompletionClient(
            streaming: false,
            [new SingleToolHandler(tool)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object);
        using var scope = AIInvocationScope.Begin();
        var approval = new Microsoft.Extensions.AI.ToolApprovalRequestContent(
            "ficc_call-agent-1",
            new Microsoft.Extensions.AI.FunctionCallContent("call-agent-1", "content-agent", new Dictionary<string, object> { ["prompt"] = "Delete item 7" }));

        var response = await clientContext.Client.CompleteAsync(
            [
                new AIChatMessage(AIChatRole.User, "Delete item 7."),
                new AIChatMessage(AIChatRole.Assistant, [approval]),
                new AIChatMessage(AIChatRole.User, [approval.CreateResponse(approved: true, reason: null)]),
            ],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(["call-agent-1"], tool.CallIds);
        Assert.Equal(1, clientContext.Handler.RequestCount);
        Assert.Equal("call-agent-1", Assert.Single(response.Messages[0].Contents.OfType<Microsoft.Extensions.AI.FunctionCallContent>()).CallId);
        Assert.Equal("done", Assert.Single(response.Messages[1].Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>()).Result);
        Assert.Equal("done", response.Messages[^1].Text);
    }

    /// <summary>
    /// Verifies a round of tool calls in which one call requires an approval asks for an approval of every call of
    /// the round, as the function-invoking chat client does, so no call runs before a person answers, and marks the
    /// call that needs none, so the person is asked only about the other. On resume, the call that needs none runs
    /// once whatever the person answered about the other, which the person's answer decides.
    /// </summary>
    /// <param name="approveAgent">Whether the person allows the call that requires an approval.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NonStreaming_ARoundWithACallThatRequiresApproval_MarksTheCallThatNeedsNone_AndRunsItOnResume(bool approveAgent)
    {
        var agent = new PausingAgentProbe();
        var listCalls = 0;
        var list = Microsoft.Extensions.AI.AIFunctionFactory.Create(
            () =>
            {
                listCalls++;

                return "Items: 7, 8";
            },
            "list_items");

        using (var pausedContext = CreateCompletionClient(
            streaming: false,
            [new ToolsHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(agent), list)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            completionResponse: CreateMixedToolCallsCompletionResponse()))
        using (AIInvocationScope.Begin())
        {
            var paused = await pausedContext.Client.CompleteAsync(
                [new AIChatMessage(AIChatRole.User, "List the items and delete item 7.")],
                new AICompletionContext
                {
                    ChatDeploymentName = DeploymentName,
                },
                TestContext.Current.CancellationToken);

            var requests = paused.Messages.SelectMany(message => message.Contents).OfType<Microsoft.Extensions.AI.ToolApprovalRequestContent>().ToList();

            Assert.Equal(["content-agent", "list_items"], requests.Select(request => Assert.IsType<Microsoft.Extensions.AI.FunctionCallContent>(request.ToolCall).Name));
            Assert.Equal([false, true], requests.Select(ToolApprovalRequests.NeedsNoApproval));
            Assert.Empty(agent.CallIds);
            Assert.Equal(0, listCalls);
            Assert.Equal(1, pausedContext.Handler.RequestCount);
        }

        using var resumedContext = CreateCompletionClient(
            streaming: false,
            [new ToolsHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(agent), list)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object);
        using var scope = AIInvocationScope.Begin();
        var agentRequest = new Microsoft.Extensions.AI.ToolApprovalRequestContent(
            "ficc_call-agent-1",
            new Microsoft.Extensions.AI.FunctionCallContent("call-agent-1", "content-agent", new Dictionary<string, object> { ["prompt"] = "Delete item 7" }));
        var listRequest = new Microsoft.Extensions.AI.ToolApprovalRequestContent(
            "ficc_call-list-1",
            new Microsoft.Extensions.AI.FunctionCallContent("call-list-1", "list_items", new Dictionary<string, object>()));

        await resumedContext.Client.CompleteAsync(
            [
                new AIChatMessage(AIChatRole.User, "List the items and delete item 7."),
                new AIChatMessage(AIChatRole.Assistant, [agentRequest, listRequest]),
                // The resume approves list_items itself, whatever the person answered about the agent.
                new AIChatMessage(AIChatRole.User, [agentRequest.CreateResponse(approved: approveAgent, reason: null), listRequest.CreateResponse(approved: true, reason: null)]),
            ],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            TestContext.Current.CancellationToken);

        // list_items ran once; the agent ran only when the person allowed it.
        Assert.Equal(approveAgent ? 1 : 0, agent.CallIds.Count);
        Assert.Equal(1, listCalls);
    }

    /// <summary>
    /// Verifies the streaming tool-calling loop, like the non-streaming one, asks for an approval of every call of a
    /// round in which one call requires an approval, and marks the call that needs none, so the person is asked only
    /// about the other. No call runs before the person answers.
    /// </summary>
    [Fact]
    public async Task Streaming_ARoundWithACallThatRequiresApproval_MarksTheCallThatNeedsNone()
    {
        var agent = new PausingAgentProbe();
        var listCalls = 0;
        var list = Microsoft.Extensions.AI.AIFunctionFactory.Create(
            () =>
            {
                listCalls++;

                return "Items: 7, 8";
            },
            "list_items");
        using var clientContext = CreateCompletionClient(
            streaming: true,
            [new ToolsHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(agent), list)],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object,
            streamingResponse: CreateStreamingMixedToolCallsResponse());
        var updates = new List<Microsoft.Extensions.AI.ChatResponseUpdate>();

        await foreach (var update in clientContext.Client.CompleteStreamingAsync(
            [new AIChatMessage(AIChatRole.User, "List the items and delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var requests = updates.SelectMany(update => update.Contents).OfType<Microsoft.Extensions.AI.ToolApprovalRequestContent>().ToList();

        Assert.Equal(["content-agent", "list_items"], requests.Select(request => Assert.IsType<Microsoft.Extensions.AI.FunctionCallContent>(request.ToolCall).Name));
        Assert.Equal([false, true], requests.Select(ToolApprovalRequests.NeedsNoApproval));
        Assert.Empty(agent.CallIds);
        Assert.Equal(0, listCalls);
        Assert.Equal(1, clientContext.Handler.RequestCount);
    }

    /// <summary>
    /// Verifies the Responses API path marks the approval request of a call that needs no approval, as the Chat
    /// Completions loop does, so the person is asked only about the call that requires one.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithResponsesApi_MarksTheCallThatNeedsNoApproval(bool streaming)
    {
        var deleteRequest = new Microsoft.Extensions.AI.ToolApprovalRequestContent("ficc_delete-1", new Microsoft.Extensions.AI.FunctionCallContent("delete-1", "delete_item"));
        var listRequest = new Microsoft.Extensions.AI.ToolApprovalRequestContent("ficc_list-1", new Microsoft.Extensions.AI.FunctionCallContent("list-1", "list_items"));
        var responsesClient = new CapturingChatClient
        {
            ResponseContents = [deleteRequest, listRequest],
        };
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync(responsesClient);
        using var clientContext = CreateCompletionClient(
            streaming,
            [
                new ToolsAndReasoningHandler(
                    Microsoft.Extensions.AI.ReasoningEffort.Medium,
                    new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "Deleted.", "delete_item")),
                    Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "Items: 7, 8", "list_items")),
            ],
            clientFactory.Object);

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "List the items and delete item 7.")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming,
            TestContext.Current.CancellationToken);

        Assert.Null(clientContext.Handler.RequestUri);
        Assert.False(ToolApprovalRequests.NeedsNoApproval(deleteRequest));
        Assert.True(ToolApprovalRequests.NeedsNoApproval(listRequest));
    }

    /// <summary>
    /// Verifies the Chat Completions loop does not run a call the resume approved itself, because it needed no
    /// approval when its round paused, once its tool requires an approval: the model reads why instead.
    /// </summary>
    [Fact]
    public async Task NonStreaming_ResumingACallThatNeededNoApproval_RejectsItWhenItsToolNowRequiresApproval()
    {
        var listCalls = 0;
        var list = Microsoft.Extensions.AI.AIFunctionFactory.Create(
            () =>
            {
                listCalls++;

                return "Items: 7, 8";
            },
            "list_items");
        using var clientContext = CreateCompletionClient(
            streaming: false,
            [new ToolsHandler(new Microsoft.Extensions.AI.ApprovalRequiredAIFunction(list))],
            new Mock<IAIClientFactory>(MockBehavior.Strict).Object);
        using var scope = AIInvocationScope.Begin();
        var listRequest = ToolApprovalRequests.CreateRequestForCallThatNeedsNoApproval(
            "call-list-1",
            new Microsoft.Extensions.AI.FunctionCallContent("call-list-1", "list_items", new Dictionary<string, object>()));

        await clientContext.Client.CompleteAsync(
            [
                new AIChatMessage(AIChatRole.User, "List the items and delete item 7."),
                new AIChatMessage(AIChatRole.Assistant, [listRequest]),
                new AIChatMessage(AIChatRole.User, [listRequest.CreateResponse(approved: true, reason: null)]),
            ],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            TestContext.Current.CancellationToken);

        // list_items requires an approval by now, so the approval the resume gave itself was turned into a rejection.
        Assert.Equal(0, listCalls);
        Assert.Contains("so the call was not run", clientContext.Handler.RequestBody);
    }
#pragma warning restore MEAI001

    /// <summary>
    /// Verifies a request that carries function tools without a reasoning effort stays on Chat Completions.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WithToolsAndNoReasoningEffort_UsesChatCompletions(bool streaming)
    {
        using var clientContext = CreateCompletionClient(streaming, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.None)], new Mock<IAIClientFactory>(MockBehavior.Strict).Object);

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "What time is it?")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming,
            TestContext.Current.CancellationToken);

        Assert.Contains("chat/completions", clientContext.Handler.RequestUri.AbsoluteUri, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies a connection whose <c>ChatApi</c> setting is <c>ChatCompletions</c> keeps a request with function tools
    /// and a reasoning effort on Chat Completions.
    /// </summary>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completion_WhenChatApiIsChatCompletions_UsesChatCompletions(bool streaming)
    {
        using var clientContext = CreateCompletionClient(streaming, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium)], new Mock<IAIClientFactory>(MockBehavior.Strict).Object, OpenAIChatApis.ChatCompletions);

        await InvokeCompletionAsync(
            clientContext.Client,
            [new AIChatMessage(AIChatRole.User, "What time is it?")],
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
            },
            streaming,
            TestContext.Current.CancellationToken);

        Assert.Contains("chat/completions", clientContext.Handler.RequestUri.AbsoluteUri, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies Azure streaming update conversion preserves metadata and content order.
    /// </summary>
    [Fact]
    public void CreateStreamingResponseUpdate_WithMetadataAndContent_PreservesContract()
    {
        var createdAt = new DateTimeOffset(2026, 7, 16, 1, 2, 3, TimeSpan.Zero);
        var update = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "completion-1",
            contentUpdate: new ChatMessageContent(
            [
                ChatMessageContentPart.CreateTextPart("first"),
                ChatMessageContentPart.CreateImagePart(BinaryData.FromBytes([1, 2]), "image/png"),
                ChatMessageContentPart.CreateTextPart("third"),
            ]),
            functionCallUpdate: null,
            toolCallUpdates: [],
            role: ChatMessageRole.Assistant,
            refusalUpdate: null,
            contentTokenLogProbabilities: [],
            refusalTokenLogProbabilities: [],
            finishReason: ChatFinishReason.Stop,
            createdAt: createdAt,
            model: "model-1",
            systemFingerprint: "fingerprint-1",
            usage: null);

        var result = AzureOpenAICompletionClient.CreateStreamingResponseUpdate(update);

        Assert.Equal("completion-1", result.ResponseId);
        Assert.Equal(createdAt, result.CreatedAt);
        Assert.Equal("model-1", result.ModelId);
        Assert.Equal("Stop", result.FinishReason.ToString());
        Assert.Equal("assistant", result.Role.ToString());
        Assert.Collection(
            result.Contents,
            content => Assert.Equal("first", Assert.IsType<TextContent>(content).Text),
            content => Assert.Equal(string.Empty, Assert.IsType<TextContent>(content).Text),
            content => Assert.Equal("third", Assert.IsType<TextContent>(content).Text));
    }

    /// <summary>
    /// Verifies Azure streaming update conversion leaves nullable metadata unset.
    /// </summary>
    [Fact]
    public void CreateStreamingResponseUpdate_WithoutNullableMetadata_LeavesValuesUnset()
    {
        var update = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "completion-2",
            contentUpdate: new ChatMessageContent(),
            functionCallUpdate: null,
            toolCallUpdates: [],
            role: null,
            refusalUpdate: null,
            contentTokenLogProbabilities: [],
            refusalTokenLogProbabilities: [],
            finishReason: null,
            createdAt: default,
            model: null,
            systemFingerprint: null,
            usage: null);

        var result = AzureOpenAICompletionClient.CreateStreamingResponseUpdate(update);

        Assert.Equal("completion-2", result.ResponseId);
        Assert.Null(result.FinishReason);
        Assert.Null(result.Role);
        Assert.Empty(result.Contents);
    }

    /// <summary>
    /// Invokes a completion path and drains streaming output when requested.
    /// </summary>
    /// <param name="client">The completion client.</param>
    /// <param name="messages">The raw messages.</param>
    /// <param name="context">The completion context.</param>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task InvokeCompletionAsync(
        AzureOpenAICompletionClient client,
        IEnumerable<AIChatMessage> messages,
        AICompletionContext context,
        bool streaming,
        CancellationToken cancellationToken)
    {
        if (!streaming)
        {
            var response = await client.CompleteAsync(messages, context, cancellationToken);

            Assert.NotNull(response);

            return;
        }

        var updates = new List<Microsoft.Extensions.AI.ChatResponseUpdate>();

        await foreach (var update in client.CompleteStreamingAsync(messages, context, cancellationToken))
        {
            updates.Add(update);
        }

        Assert.NotEmpty(updates);
    }

    /// <summary>
    /// Sends messages through the Responses API path and describes the messages the request had after the system message.
    /// </summary>
    /// <param name="messages">The conversation messages.</param>
    /// <param name="pastMessagesCount">The limit on past messages, or <see langword="null"/> for none.</param>
    /// <param name="streaming">Whether to invoke the streaming path.</param>
    /// <returns>One line per message: its tool call, its tool result, or its role and text.</returns>
    private static async Task<IEnumerable<string>> GetResponsesApiMessagesAsync(
        IEnumerable<AIChatMessage> messages,
        int? pastMessagesCount,
        bool streaming)
    {
        var responsesClient = new CapturingChatClient();
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<Microsoft.Extensions.AI.ChatClientBuilder>>()))
            .ReturnsAsync(responsesClient);
        using var clientContext = CreateCompletionClient(streaming, [new ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort.Medium)], clientFactory.Object);

        await InvokeCompletionAsync(
            clientContext.Client,
            messages,
            new AICompletionContext
            {
                ChatDeploymentName = DeploymentName,
                SystemMessage = "You are helpful.",
                PastMessagesCount = pastMessagesCount,
            },
            streaming,
            TestContext.Current.CancellationToken);

        Assert.Equal(AIChatRole.System, responsesClient.LastMessages[0].Role);

        return responsesClient.LastMessages.Skip(1).Select(message => Assert.Single(message.Contents) switch
        {
            Microsoft.Extensions.AI.FunctionCallContent call => $"call {call.CallId}",
            Microsoft.Extensions.AI.FunctionResultContent result => $"result {result.CallId}: {result.Result}",
            _ => $"{message.Role}: {message.Text}",
        });
    }

    /// <summary>
    /// Creates a tool call and its result, as the messages the chat history holds for them.
    /// </summary>
    /// <param name="callId">The id of the call.</param>
    /// <param name="result">The result of the call.</param>
    /// <returns>The assistant message with the call and the tool message with the result.</returns>
    private static AIChatMessage[] CreateAnsweredToolCall(string callId, string result)
    {
        return
        [
            new AIChatMessage(AIChatRole.Assistant, [new Microsoft.Extensions.AI.FunctionCallContent(callId, "use_page")]),
            new AIChatMessage(AIChatRole.Tool, [new Microsoft.Extensions.AI.FunctionResultContent(callId, result)]),
        ];
    }

    /// <summary>
    /// Creates a fully configured completion client backed by an in-memory HTTP handler.
    /// </summary>
    /// <param name="streaming">Whether the handler should return a streaming response.</param>
    /// <param name="completionServiceHandlers">The handlers that configure each request, or none.</param>
    /// <param name="clientFactory">The AI client factory that serves Responses API requests, or a default mock.</param>
    /// <param name="chatApi">The connection's <c>ChatApi</c> setting, or <see langword="null"/> to leave it unset.</param>
    /// <param name="streamingResponse">The server-sent events every streaming request is answered with, or <see langword="null"/> for a text answer.</param>
    /// <param name="completionResponse">The JSON every non-streaming request is answered with, or <see langword="null"/> for a text answer.</param>
    /// <param name="configureServices">Adds services the client reads, such as the access gate, or <see langword="null"/>.</param>
    /// <returns>The disposable client context.</returns>
    private static CompletionClientContext CreateCompletionClient(
        bool streaming,
        IEnumerable<IAICompletionServiceHandler> completionServiceHandlers = null,
        IAIClientFactory clientFactory = null,
        string chatApi = null,
        string streamingResponse = null,
        string completionResponse = null,
        Action<IServiceCollection> configureServices = null)
    {
        var endpoint = new Uri("https://unit.test/");
        var handler = new RecordingHttpMessageHandler(
            streaming ? streamingResponse ?? CreateStreamingResponse() : completionResponse ?? CreateCompletionResponse(),
            streaming ? "text/event-stream" : "application/json");
        var serviceCollection = new ServiceCollection();

        // The host's own transport: every request the SDK client sends goes to the recording handler.
        serviceCollection
            .AddCoreAIProviderHttpClient(AzureOpenAIConstants.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        serviceCollection.AddSingleton<AIProviderClientCache>();
        configureServices?.Invoke(serviceCollection);

        var services = serviceCollection.BuildServiceProvider();
        var azureOptions = new AzureClientOptions
        {
            EnableDefaultRetryPolicy = false,
        };
        var connection = new AIProviderConnection
        {
            Name = ConnectionName,
            ClientName = AzureOpenAIConstants.ClientName,
            Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["Endpoint"] = endpoint.AbsoluteUri,
                ["AuthenticationType"] = "ApiKey",
                ["ApiKey"] = ApiKey,
            },
        };

        if (chatApi is not null)
        {
            connection.Properties["ChatApi"] = chatApi;
        }

        var deployment = new AIDeployment
        {
            Name = DeploymentName,
            ClientName = AzureOpenAIConstants.ClientName,
            ConnectionName = ConnectionName,
            ModelName = ModelName,
        };
        var deploymentManager = new Mock<IAIDeploymentManager>(MockBehavior.Strict);
        deploymentManager
            .Setup(manager => manager.ResolveSlotAsync(
                AIDeploymentSlotNames.Chat,
                It.IsAny<string>(),
                AzureOpenAIConstants.ClientName,
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(deployment);

        var connectionStore = new Mock<IAIProviderConnectionStore>(MockBehavior.Strict);
        connectionStore
            .Setup(store => store.GetAsync(
                ConnectionName,
                AzureOpenAIConstants.ClientName,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection);

        var optionsSnapshot = new Mock<IOptionsSnapshot<AzureClientOptions>>(MockBehavior.Strict);
        optionsSnapshot
            .SetupGet(options => options.Value)
            .Returns(azureOptions);

        var client = new AzureOpenAICompletionClient(
            services,
            NullLoggerFactory.Instance,
            completionServiceHandlers ?? [],
            [],
            new DefaultAIOptions
            {
                MaximumIterationsPerRequest = 1,
            },
            Mock.Of<ITemplateService>(),
            deploymentManager.Object,
            connectionStore.Object,
            Mock.Of<ICredentialReader>(),
            optionsSnapshot.Object,
            clientFactory ?? Mock.Of<IAIClientFactory>(),
            services.GetRequiredService<IHttpClientFactory>(),
            services.GetRequiredService<AIProviderClientCache>());

        return new CompletionClientContext(client, handler, services);
    }

    /// <summary>
    /// Creates the non-streaming OpenAI-compatible response payload.
    /// </summary>
    /// <returns>The JSON response payload.</returns>
    private static string CreateCompletionResponse()
    {
        return """
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1710000000,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "message": {
                    "role": "assistant",
                    "content": "done",
                    "refusal": null
                  },
                  "finish_reason": "stop",
                  "logprobs": null
                }
              ],
              "usage": {
                "prompt_tokens": 1,
                "completion_tokens": 1,
                "total_tokens": 2
              }
            }
            """;
    }

    /// <summary>
    /// Creates the streaming OpenAI-compatible response payload.
    /// </summary>
    /// <returns>The server-sent event response payload.</returns>
    private static string CreateStreamingResponse()
    {
        return """
            data: {"id":"chatcmpl-test","object":"chat.completion.chunk","created":1710000000,"model":"test-model","choices":[{"index":0,"delta":{"role":"assistant","content":"done"},"finish_reason":null}]}

            data: {"id":"chatcmpl-test","object":"chat.completion.chunk","created":1710000000,"model":"test-model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}

            data: [DONE]

            """;
    }

    /// <summary>
    /// Creates a non-streaming response in which the model calls the <c>content-agent</c> tool.
    /// </summary>
    /// <returns>The JSON response payload.</returns>
    private static string CreateToolCallCompletionResponse()
    {
        return """
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1710000000,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "message": {
                    "role": "assistant",
                    "content": null,
                    "refusal": null,
                    "tool_calls": [
                      {
                        "id": "call-agent-1",
                        "type": "function",
                        "function": {
                          "name": "content-agent",
                          "arguments": "{\"prompt\":\"Delete item 7\"}"
                        }
                      }
                    ]
                  },
                  "finish_reason": "tool_calls",
                  "logprobs": null
                }
              ],
              "usage": {
                "prompt_tokens": 1,
                "completion_tokens": 1,
                "total_tokens": 2
              }
            }
            """;
    }

    /// <summary>
    /// Creates a non-streaming response in which the model calls the <c>content-agent</c> and <c>list_items</c> tools
    /// in one round.
    /// </summary>
    /// <returns>The JSON response payload.</returns>
    private static string CreateMixedToolCallsCompletionResponse()
    {
        return """
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1710000000,
              "model": "test-model",
              "choices": [
                {
                  "index": 0,
                  "message": {
                    "role": "assistant",
                    "content": null,
                    "refusal": null,
                    "tool_calls": [
                      {
                        "id": "call-agent-1",
                        "type": "function",
                        "function": {
                          "name": "content-agent",
                          "arguments": "{\"prompt\":\"Delete item 7\"}"
                        }
                      },
                      {
                        "id": "call-list-1",
                        "type": "function",
                        "function": {
                          "name": "list_items",
                          "arguments": "{}"
                        }
                      }
                    ]
                  },
                  "finish_reason": "tool_calls",
                  "logprobs": null
                }
              ],
              "usage": {
                "prompt_tokens": 1,
                "completion_tokens": 1,
                "total_tokens": 2
              }
            }
            """;
    }

    /// <summary>
    /// Creates a streaming response in which the model calls the <c>content-agent</c> tool.
    /// </summary>
    /// <returns>The server-sent event response payload.</returns>
    private static string CreateStreamingToolCallResponse()
    {
        return """
            data: {"id":"chatcmpl-test","object":"chat.completion.chunk","created":1710000000,"model":"test-model","choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":[{"index":0,"id":"call-agent-1","type":"function","function":{"name":"content-agent","arguments":"{\"prompt\":\"Delete item 7\"}"}}]},"finish_reason":null}]}

            data: {"id":"chatcmpl-test","object":"chat.completion.chunk","created":1710000000,"model":"test-model","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}

            data: [DONE]

            """;
    }

    /// <summary>
    /// Creates a streaming response in which the model calls the <c>content-agent</c> and <c>list_items</c> tools in
    /// one round.
    /// </summary>
    /// <returns>The server-sent event response payload.</returns>
    private static string CreateStreamingMixedToolCallsResponse()
    {
        return """
            data: {"id":"chatcmpl-test","object":"chat.completion.chunk","created":1710000000,"model":"test-model","choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":[{"index":0,"id":"call-agent-1","type":"function","function":{"name":"content-agent","arguments":"{\"prompt\":\"Delete item 7\"}"}},{"index":1,"id":"call-list-1","type":"function","function":{"name":"list_items","arguments":"{}"}}]},"finish_reason":null}]}

            data: {"id":"chatcmpl-test","object":"chat.completion.chunk","created":1710000000,"model":"test-model","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}

            data: [DONE]

            """;
    }

    /// <summary>
    /// Creates a strongly typed delegate for the private prompt-selection helper.
    /// </summary>
    /// <returns>The prompt-selection delegate.</returns>
    private static Func<AICompletionContext, List<SdkChatMessage>, List<SdkChatMessage>> CreateGetPromptsDelegate()
    {
        var method = typeof(AzureOpenAICompletionClient).GetMethod(
            "GetPrompts",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("Unable to find the prompt-selection helper.");

        return method.CreateDelegate<Func<AICompletionContext, List<SdkChatMessage>, List<SdkChatMessage>>>();
    }

    /// <summary>
    /// Represents an unsupported AI content subtype.
    /// </summary>
    private sealed class UnsupportedContent : AIContent
    {
    }

    /// <summary>
    /// Provides an enumerable that rejects a second enumeration.
    /// </summary>
    private sealed class SingleUseEnumerable : IEnumerable<AIChatMessage>
    {
        private readonly IEnumerable<AIChatMessage> _messages;

        /// <summary>
        /// Initializes a new instance of the <see cref="SingleUseEnumerable"/> class.
        /// </summary>
        /// <param name="messages">The messages to enumerate.</param>
        public SingleUseEnumerable(IEnumerable<AIChatMessage> messages)
        {
            _messages = messages;
        }

        /// <summary>
        /// Gets the number of generic enumerators requested.
        /// </summary>
        public int GetEnumeratorCount { get; private set; }

        /// <summary>
        /// Returns the single permitted enumerator.
        /// </summary>
        /// <returns>The message enumerator.</returns>
        public IEnumerator<AIChatMessage> GetEnumerator()
        {
            GetEnumeratorCount++;

            if (GetEnumeratorCount > 1)
            {
                throw new InvalidOperationException("The enumerable may only be enumerated once.");
            }

            return _messages.GetEnumerator();
        }

        /// <summary>
        /// Returns the single permitted non-generic enumerator.
        /// </summary>
        /// <returns>The message enumerator.</returns>
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// Provides a content list whose enumerator acquisition fails.
    /// </summary>
    private sealed class ThrowingEnumeratorList : DelegatingContentList
    {
        private readonly Exception _exception;

        /// <summary>
        /// Initializes a new instance of the <see cref="ThrowingEnumeratorList"/> class.
        /// </summary>
        /// <param name="contents">The contents exposed by index operations.</param>
        /// <param name="exception">The exception to throw from enumeration.</param>
        public ThrowingEnumeratorList(
            IList<AIContent> contents,
            Exception exception)
            : base(contents)
        {
            _exception = exception;
        }

        /// <summary>
        /// Throws the configured exception instead of returning an enumerator.
        /// </summary>
        /// <returns>This method does not return.</returns>
        public override IEnumerator<AIContent> GetEnumerator()
        {
            throw _exception;
        }
    }

    /// <summary>
    /// Provides a content list that fails on a configured count access.
    /// </summary>
    private sealed class ThrowOnCountAccessList : DelegatingContentList
    {
        private readonly int _throwOnAccess;
        private readonly Exception _exception;
        private int _countAccesses;

        /// <summary>
        /// Initializes a new instance of the <see cref="ThrowOnCountAccessList"/> class.
        /// </summary>
        /// <param name="contents">The contents to expose.</param>
        /// <param name="throwOnAccess">The one-based count access that should fail.</param>
        /// <param name="exception">The exception to throw.</param>
        public ThrowOnCountAccessList(
            IList<AIContent> contents,
            int throwOnAccess,
            Exception exception)
            : base(contents)
        {
            _throwOnAccess = throwOnAccess;
            _exception = exception;
        }

        /// <summary>
        /// Gets the content count until the configured access throws.
        /// </summary>
        public override int Count
        {
            get
            {
                _countAccesses++;

                if (_countAccesses == _throwOnAccess)
                {
                    throw _exception;
                }

                return base.Count;
            }
        }
    }

    /// <summary>
    /// Delegates mutable list operations to a backing content list.
    /// </summary>
    private class DelegatingContentList : IList<AIContent>
    {
        private readonly IList<AIContent> _contents;

        /// <summary>
        /// Initializes a new instance of the <see cref="DelegatingContentList"/> class.
        /// </summary>
        /// <param name="contents">The backing contents.</param>
        protected DelegatingContentList(IList<AIContent> contents)
        {
            _contents = contents;
        }

        /// <summary>
        /// Gets the number of content items.
        /// </summary>
        public virtual int Count => _contents.Count;

        /// <summary>
        /// Gets a value indicating whether the list is read-only.
        /// </summary>
        public bool IsReadOnly => _contents.IsReadOnly;

        /// <summary>
        /// Gets or sets a content item by index.
        /// </summary>
        /// <param name="index">The item index.</param>
        public AIContent this[int index]
        {
            get => _contents[index];
            set => _contents[index] = value;
        }

        /// <summary>
        /// Adds a content item.
        /// </summary>
        /// <param name="item">The content item.</param>
        public void Add(AIContent item)
        {
            _contents.Add(item);
        }

        /// <summary>
        /// Removes all content items.
        /// </summary>
        public void Clear()
        {
            _contents.Clear();
        }

        /// <summary>
        /// Determines whether the list contains an item.
        /// </summary>
        /// <param name="item">The content item.</param>
        /// <returns><see langword="true"/> when the item is present.</returns>
        public bool Contains(AIContent item)
        {
            return _contents.Contains(item);
        }

        /// <summary>
        /// Copies content items to an array.
        /// </summary>
        /// <param name="array">The destination array.</param>
        /// <param name="arrayIndex">The starting destination index.</param>
        public void CopyTo(AIContent[] array, int arrayIndex)
        {
            _contents.CopyTo(array, arrayIndex);
        }

        /// <summary>
        /// Returns the content enumerator.
        /// </summary>
        /// <returns>The content enumerator.</returns>
        public virtual IEnumerator<AIContent> GetEnumerator()
        {
            return _contents.GetEnumerator();
        }

        /// <summary>
        /// Gets the index of a content item.
        /// </summary>
        /// <param name="item">The content item.</param>
        /// <returns>The item index, or <c>-1</c>.</returns>
        public int IndexOf(AIContent item)
        {
            return _contents.IndexOf(item);
        }

        /// <summary>
        /// Inserts a content item.
        /// </summary>
        /// <param name="index">The insertion index.</param>
        /// <param name="item">The content item.</param>
        public void Insert(int index, AIContent item)
        {
            _contents.Insert(index, item);
        }

        /// <summary>
        /// Removes a content item.
        /// </summary>
        /// <param name="item">The content item.</param>
        /// <returns><see langword="true"/> when the item was removed.</returns>
        public bool Remove(AIContent item)
        {
            return _contents.Remove(item);
        }

        /// <summary>
        /// Removes a content item by index.
        /// </summary>
        /// <param name="index">The item index.</param>
        public void RemoveAt(int index)
        {
            _contents.RemoveAt(index);
        }

        /// <summary>
        /// Returns the non-generic content enumerator.
        /// </summary>
        /// <returns>The content enumerator.</returns>
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// Gives every request function tools and the given reasoning effort.
    /// </summary>
    private sealed class ToolsAndReasoningHandler : IAICompletionServiceHandler
    {
        private readonly Microsoft.Extensions.AI.ReasoningEffort _effort;
        private readonly Microsoft.Extensions.AI.AITool[] _tools;

        /// <summary>
        /// Initializes a new instance of the <see cref="ToolsAndReasoningHandler"/> class.
        /// </summary>
        /// <param name="effort">The reasoning effort to apply.</param>
        /// <param name="tools">The tools to offer, or none for a single <c>current_time</c> function.</param>
        public ToolsAndReasoningHandler(Microsoft.Extensions.AI.ReasoningEffort effort, params Microsoft.Extensions.AI.AITool[] tools)
        {
            _effort = effort;
            _tools = tools;
        }

        /// <summary>
        /// Adds the tools and the reasoning effort to the request options.
        /// </summary>
        /// <param name="context">The configure context.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task ConfigureAsync(CompletionServiceConfigureContext context, CancellationToken cancellationToken = default)
        {
            context.ChatOptions.Tools = _tools.Length > 0
                ? [.. _tools]
                : [Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "12:00", "current_time")];
            context.ChatOptions.Reasoning = new Microsoft.Extensions.AI.ReasoningOptions { Effort = _effort };

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Gives every request one tool.
    /// </summary>
    private sealed class SingleToolHandler : IAICompletionServiceHandler
    {
        private readonly Microsoft.Extensions.AI.AITool _tool;

        /// <summary>
        /// Initializes a new instance of the <see cref="SingleToolHandler"/> class.
        /// </summary>
        /// <param name="tool">The tool to offer.</param>
        public SingleToolHandler(Microsoft.Extensions.AI.AITool tool)
        {
            _tool = tool;
        }

        /// <summary>
        /// Adds the tool to the request options.
        /// </summary>
        /// <param name="context">The configure context.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task ConfigureAsync(CompletionServiceConfigureContext context, CancellationToken cancellationToken = default)
        {
            context.ChatOptions.Tools = [_tool];

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Offers several tools on each request.
    /// </summary>
    private sealed class ToolsHandler : IAICompletionServiceHandler
    {
        private readonly Microsoft.Extensions.AI.AITool[] _tools;

        /// <summary>
        /// Initializes a new instance of the <see cref="ToolsHandler"/> class.
        /// </summary>
        /// <param name="tools">The tools to offer.</param>
        public ToolsHandler(params Microsoft.Extensions.AI.AITool[] tools)
        {
            _tools = tools;
        }

        /// <summary>
        /// Adds the tools to the request options.
        /// </summary>
        /// <param name="context">The configure context.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task ConfigureAsync(CompletionServiceConfigureContext context, CancellationToken cancellationToken = default)
        {
            context.ChatOptions.Tools = [.. _tools];

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Stands in for an agent: keeps the id of each call it answers and, when asked to, pauses for an approval the
    /// way an agent does.
    /// </summary>
    private sealed class PausingAgentProbe : Microsoft.Extensions.AI.AIFunction
    {
        /// <summary>
        /// Gets or sets a value indicating whether a call pauses for an approval.
        /// </summary>
        public bool Pauses { get; set; }

        /// <summary>
        /// Gets the id of each call, as the tool-calling loop made it known.
        /// </summary>
        public List<string> CallIds { get; } = [];

        /// <summary>
        /// Gets the name of the tool.
        /// </summary>
        public override string Name => "content-agent";

        /// <summary>
        /// Gets the description of the tool.
        /// </summary>
        public override string Description => "Lists and deletes items.";

        /// <summary>
        /// Keeps the id of the call and pauses when asked to.
        /// </summary>
        /// <param name="arguments">The arguments of the call.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result of the call.</returns>
        protected override ValueTask<object> InvokeCoreAsync(Microsoft.Extensions.AI.AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var callId = AIToolInvocation.GetCallId(arguments);

            CallIds.Add(callId);

            if (Pauses)
            {
                AgentToolApprovals.GetOrAdd(AIInvocationScope.Current).Pause(
                    new Microsoft.Extensions.AI.FunctionCallContent(callId, Name),
                    new ChatTurnAgentRun { CallId = callId, AgentName = Name });
            }

            return ValueTask.FromResult<object>(Pauses ? "paused" : "done");
        }
    }

    /// <summary>
    /// Captures the options of the last request and answers it with fixed text, or with the given contents.
    /// </summary>
    private sealed class CapturingChatClient : Microsoft.Extensions.AI.IChatClient
    {
        /// <summary>
        /// Gets the contents each request is answered with, or <see langword="null"/> for fixed text.
        /// </summary>
        public IList<Microsoft.Extensions.AI.AIContent> ResponseContents { get; init; }

        /// <summary>
        /// Gets the options of the last request.
        /// </summary>
        public Microsoft.Extensions.AI.ChatOptions LastOptions { get; private set; }

        /// <summary>
        /// Gets the messages of the last request.
        /// </summary>
        public List<AIChatMessage> LastMessages { get; private set; }

        /// <summary>
        /// Captures the options and returns a fixed response.
        /// </summary>
        /// <param name="messages">The messages.</param>
        /// <param name="options">The options.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The fixed response.</returns>
        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<AIChatMessage> messages, Microsoft.Extensions.AI.ChatOptions options = null, CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            LastMessages = [.. messages];

            return Task.FromResult(new Microsoft.Extensions.AI.ChatResponse(CreateMessage()));
        }

        /// <summary>
        /// Captures the options and streams a fixed update.
        /// </summary>
        /// <param name="messages">The messages.</param>
        /// <param name="options">The options.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The fixed update.</returns>
        public async IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<AIChatMessage> messages, Microsoft.Extensions.AI.ChatOptions options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            LastMessages = [.. messages];

            yield return new Microsoft.Extensions.AI.ChatResponseUpdate(AIChatRole.Assistant, CreateMessage().Contents);

            await Task.CompletedTask;
        }

        /// <summary>
        /// Creates the answer: the given contents, or fixed text.
        /// </summary>
        /// <returns>The answer.</returns>
        private AIChatMessage CreateMessage()
        {
            return ResponseContents is null
                ? new AIChatMessage(AIChatRole.Assistant, "done")
                : new AIChatMessage(AIChatRole.Assistant, ResponseContents);
        }

        /// <summary>
        /// Gets no services.
        /// </summary>
        /// <param name="serviceType">The service type.</param>
        /// <param name="serviceKey">The service key.</param>
        /// <returns>Always <see langword="null"/>.</returns>
        public object GetService(Type serviceType, object serviceKey = null)
            => null;

        /// <summary>
        /// Releases nothing.
        /// </summary>
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Captures requests and returns a fixed HTTP response.
    /// </summary>
    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _responseBody;
        private readonly string _responseMediaType;

        /// <summary>
        /// Initializes a new instance of the <see cref="RecordingHttpMessageHandler"/> class.
        /// </summary>
        /// <param name="responseBody">The response body.</param>
        /// <param name="responseMediaType">The response media type.</param>
        public RecordingHttpMessageHandler(
            string responseBody,
            string responseMediaType)
        {
            _responseBody = responseBody;
            _responseMediaType = responseMediaType;
        }

        /// <summary>
        /// Gets the captured request body.
        /// </summary>
        public string RequestBody { get; private set; }

        /// <summary>
        /// Gets the captured request URI.
        /// </summary>
        public Uri RequestUri { get; private set; }

        /// <summary>
        /// Gets the cancellation token passed to the HTTP transport.
        /// </summary>
        public CancellationToken CancellationToken { get; private set; }

        /// <summary>
        /// Gets how many requests the handler answered.
        /// </summary>
        public int RequestCount { get; private set; }

        /// <summary>
        /// Captures the request and returns the configured response.
        /// </summary>
        /// <param name="request">The HTTP request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The configured HTTP response.</returns>
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            RequestUri = request.RequestUri;
            CancellationToken = cancellationToken;
            RequestCount++;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    _responseBody,
                    Encoding.UTF8,
                    _responseMediaType),
            };
        }
    }

    /// <summary>
    /// Owns the completion client and its test transport resources.
    /// </summary>
    private sealed class CompletionClientContext : IDisposable
    {
        private readonly ServiceProvider _services;

        /// <summary>
        /// Initializes a new instance of the <see cref="CompletionClientContext"/> class.
        /// </summary>
        /// <param name="client">The completion client.</param>
        /// <param name="handler">The recording handler.</param>
        /// <param name="services">The service provider.</param>
        public CompletionClientContext(
            AzureOpenAICompletionClient client,
            RecordingHttpMessageHandler handler,
            ServiceProvider services)
        {
            Client = client;
            Handler = handler;
            _services = services;
        }

        /// <summary>
        /// Gets the completion client.
        /// </summary>
        public AzureOpenAICompletionClient Client { get; }

        /// <summary>
        /// Gets the recording HTTP handler.
        /// </summary>
        public RecordingHttpMessageHandler Handler { get; }

        /// <summary>
        /// Releases the service provider and the transport it owns.
        /// </summary>
        public void Dispose()
        {
            _services.Dispose();
        }
    }
}
