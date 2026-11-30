using System.Text.Json;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
namespace CrestApps.Core.Tests.Core.Tooling;

/// <summary>
/// Covers which tool approval requests are marked as needing no approval of their own. Once one call of a round
/// requires an approval, every call of the round comes as an approval request; only a call to a function the request
/// offers, that the server runs and that does not require an approval, is marked.
/// </summary>
public sealed class ToolApprovalRequestsTests
{
    /// <summary>
    /// Verifies that only the call to a function that needs no approval is marked, and that a call to a tool that
    /// requires one, to a tool the client runs, or to a tool the request does not offer keeps asking.
    /// </summary>
    [Fact]
    public void MarkCallsThatNeedNoApproval_MarksOnlyACallToAFunctionThatNeedsNoApproval()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(() => "Items: 7, 8", "list_items"),
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create((int id) => $"Deleted item {id}.", "delete_item")),
            AIFunctionFactory.CreateDeclaration("open_page", "Opens a page.", JsonElement.Parse("""{"type":"object"}""")),
        };
        var list = CreateRequest("list_items");
        var delete = CreateRequest("delete_item");
        var clientTool = CreateRequest("open_page");
        var unknown = CreateRequest("send_email");

        ToolApprovalRequests.MarkCallsThatNeedNoApproval([list, delete, clientTool, unknown, new TextContent("text")], tools);

        Assert.True(ToolApprovalRequests.NeedsNoApproval(list));
        Assert.False(ToolApprovalRequests.NeedsNoApproval(delete));
        Assert.False(ToolApprovalRequests.NeedsNoApproval(clientTool));
        Assert.False(ToolApprovalRequests.NeedsNoApproval(unknown));
    }

    /// <summary>
    /// Verifies that a call keeps asking when its name is shared by a tool that requires an approval or by a tool the
    /// client runs, whichever of them the function invocation would pick, and is marked when every tool of that name
    /// is a function that needs no approval.
    /// </summary>
    [Fact]
    public void MarkCallsThatNeedNoApproval_WhenToolsShareAName_MarksOnlyWhenNoneOfThemAsks()
    {
        var withApproval = CreateRequest("delete_item");
        var withClientTool = CreateRequest("open_page");
        var plainOnly = CreateRequest("list_items");

        ToolApprovalRequests.MarkCallsThatNeedNoApproval(
            [withApproval, withClientTool, plainOnly],
            [
                AIFunctionFactory.Create(() => "Deleted.", "delete_item"),
                new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => "Deleted.", "delete_item")),
                AIFunctionFactory.Create(() => "Opened.", "open_page"),
                AIFunctionFactory.CreateDeclaration("open_page", "Opens a page.", JsonElement.Parse("""{"type":"object"}""")),
                AIFunctionFactory.Create(() => "Items: 7, 8", "list_items"),
                AIFunctionFactory.Create(() => "Items: 7, 8", "list_items"),
            ]);

        Assert.False(ToolApprovalRequests.NeedsNoApproval(withApproval));
        Assert.False(ToolApprovalRequests.NeedsNoApproval(withClientTool));
        Assert.True(ToolApprovalRequests.NeedsNoApproval(plainOnly));
    }

    /// <summary>
    /// Verifies that the approval the run gave itself to a marked call is replaced with a rejection when the call's tool
    /// now requires an approval, and that a marked call whose tool still needs none, and an approval a person gave,
    /// stay approved.
    /// </summary>
    [Fact]
    public void RejectApprovalsThatNowNeedAPerson_RejectsOnlyAMarkedCallWhoseToolNowAsks()
    {
        var nowAsks = ToolApprovalRequests.CreateRequestForCallThatNeedsNoApproval("call-send_email", new FunctionCallContent("call-send_email", "send_email"));
        var stillNeedsNone = ToolApprovalRequests.CreateRequestForCallThatNeedsNoApproval("call-list_items", new FunctionCallContent("call-list_items", "list_items"));
        var askedAbout = CreateRequest("delete_item");
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [nowAsks, stillNeedsNone, askedAbout]),
            new(ChatRole.User, [nowAsks.CreateResponse(approved: true, reason: null), stillNeedsNone.CreateResponse(approved: true, reason: null), askedAbout.CreateResponse(approved: true, reason: null)]),
        };

        ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(
            messages,
            [
                new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => "Sent.", "send_email")),
                AIFunctionFactory.Create(() => "Items: 7, 8", "list_items"),
                new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => "Deleted.", "delete_item")),
            ]);

        var responses = messages[1].Contents.OfType<ToolApprovalResponseContent>().ToList();

        Assert.Equal([false, true, true], responses.Select(response => response.Approved));
        Assert.Equal("call-send_email", responses[0].RequestId);
        Assert.Equal(ToolApprovalRequests.NowRequiresApprovalReason, responses[0].Reason);
    }

    /// <summary>
    /// Verifies that nothing is marked when the request offered no tools, so every call keeps asking.
    /// </summary>
    [Fact]
    public void MarkCallsThatNeedNoApproval_WithoutTools_MarksNothing()
    {
        var list = CreateRequest("list_items");

        ToolApprovalRequests.MarkCallsThatNeedNoApproval([list], tools: null);

        Assert.False(ToolApprovalRequests.NeedsNoApproval(list));
        Assert.Null(list.AdditionalProperties);
    }

    /// <summary>
    /// Creates the approval request of a call to a tool, as the function-invoking chat client makes it.
    /// </summary>
    /// <param name="toolName">The name of the called tool.</param>
    /// <returns>The approval request.</returns>
    private static ToolApprovalRequestContent CreateRequest(string toolName)
    {
        return new ToolApprovalRequestContent($"ficc_{toolName}", new FunctionCallContent($"call-{toolName}", toolName));
    }
}
