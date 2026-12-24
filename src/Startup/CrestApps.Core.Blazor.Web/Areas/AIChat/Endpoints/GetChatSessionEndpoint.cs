using CrestApps.Core.AI;
using CrestApps.Core.AI.Chat;

namespace CrestApps.Core.Blazor.Web.Areas.AIChat.Endpoints;

internal static class GetChatSessionEndpoint
{
    public static IEndpointRouteBuilder AddGetChatSessionEndpoint(this IEndpointRouteBuilder builder)
    {
        _ = builder.MapGet("api/chat/session", HandleAsync)
            .RequireAuthorization();

        return builder;
    }

    private static async Task<IResult> HandleAsync(
        string sessionId,
        IAIChatSessionManager sessionManager,
        IAIChatSessionPromptStore promptStore)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return TypedResults.BadRequest();
        }

        var session = await sessionManager.FindAsync(sessionId);

        if (session == null)
        {
            return TypedResults.NotFound();
        }

        var prompts = await promptStore.GetPromptsAsync(session.SessionId);

        return TypedResults.Ok(new
        {
            sessionId = session.SessionId,
            profile = new
            {
                id = session.ProfileId,
            },
            documents = session.Documents ?? [],
            messages = prompts.Select(message => new
            {
                id = message.ItemId,
                role = message.Role.Value,
                content = message.Content,
                isGeneratedPrompt = message.IsGeneratedPrompt,
                isStopped = message.IsStopped,
                references = message.References,
            }),
        });
    }
}
