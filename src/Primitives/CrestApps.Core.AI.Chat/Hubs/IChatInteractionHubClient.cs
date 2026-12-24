using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Defines the SignalR client methods that the chat interaction hub can invoke
/// on connected clients, covering error reporting, interaction loading,
/// settings persistence, and history management.
/// </summary>
public interface IChatInteractionHubClient
{
    /// <summary>
    /// Sends an error message to the client.
    /// </summary>
    /// <param name="error">The error message text.</param>
    Task ReceiveError(string error);

    /// <summary>
    /// Loads interaction data on the client, replacing the current state.
    /// </summary>
    /// <param name="data">The serialized interaction data.</param>
    Task LoadInteraction(object data);

    /// <summary>
    /// Notifies the client that an answer ended whose page was gone before that. The client loads the interaction again to
    /// show it.
    /// </summary>
    /// <param name="itemId">The identifier of the interaction.</param>
    Task AnswerEnded(string itemId);

    /// <summary>
    /// Notifies the client that interaction settings have been saved.
    /// </summary>
    /// <param name="itemId">The identifier of the content item associated with the interaction.</param>
    /// <param name="title">The updated title of the interaction.</param>
    Task SettingsSaved(string itemId, string title);

    /// <summary>
    /// Notifies the client that the chat history has been cleared.
    /// </summary>
    /// <param name="itemId">The identifier of the content item whose history was cleared.</param>
    Task HistoryCleared(string itemId);

    /// <summary>
    /// Receives the transcript.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    /// <param name="text">The text.</param>
    /// <param name="isFinal">Indicates whether final.</param>
    Task ReceiveTranscript(string identifier, string text, bool isFinal);

    /// <summary>
    /// Receives the audio Chunk.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    /// <param name="base64Audio">The base 64 audio.</param>
    /// <param name="contentType">The content type.</param>
    Task ReceiveAudioChunk(string identifier, string base64Audio, string contentType);

    /// <summary>
    /// Receives the audio Complete.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    Task ReceiveAudioComplete(string identifier);

    /// <summary>
    /// Receives the SDP answer for a server-relay WebRTC realtime session.
    /// </summary>
    /// <param name="sdp">The SDP answer.</param>
    Task ReceiveRealtimeAnswer(string sdp);

    /// <summary>
    /// Receives a trickled ICE candidate from the server-relay WebRTC peer.
    /// </summary>
    Task ReceiveRealtimeIceCandidate(string candidate, string sdpMid, int sdpMLineIndex);

    /// <summary>
    /// Receives a realtime session lifecycle event (session ready/ended, speech started, playback flush) so the
    /// browser can drive its own state instead of guessing from the audio it happens to receive.
    /// </summary>
    /// <param name="identifier">The interaction identifier the event belongs to.</param>
    /// <param name="type">The event name (see <c>RealtimeClientEventTypes</c>).</param>
    /// <param name="payload">Optional detail for the event, such as the reason a session ended.</param>
    Task ReceiveRealtimeEvent(string identifier, string type, string payload);

    /// <summary>
    /// Receives the conversation User Message.
    /// </summary>
    /// <param name="identifier">The conversation turn identifier.</param>
    /// <param name="turnId">The realtime turn this message completes, or <see langword="null"/> for speech-to-text
    /// conversation mode, which has no separate pending turn.</param>
    /// <param name="text">The user's final message text.</param>
    Task ReceiveConversationUserMessage(string identifier, string turnId, string text);

    /// <summary>
    /// Receives the conversation Assistant Token.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    /// <param name="messageId">The message id.</param>
    /// <param name="token">The token.</param>
    /// <param name="responseId">The response id.</param>
    /// <param name="references">The references.</param>
    /// <param name="appearance">The appearance.</param>
    Task ReceiveConversationAssistantToken(
        string identifier,
        string messageId,
        string token,
        string responseId,
        Dictionary<string, AICompletionReference> references = null,
        AssistantMessageAppearance appearance = null);

    /// <summary>
    /// Receives the conversation Assistant Complete.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    /// <param name="messageId">The message id.</param>
    /// <param name="references">The references.</param>
    Task ReceiveConversationAssistantComplete(
        string identifier,
        string messageId,
        Dictionary<string, AICompletionReference> references = null);

    /// <summary>
    /// Receives the notification.
    /// </summary>
    /// <param name="notification">The notification.</param>
    Task ReceiveNotification(ChatNotification notification);

    /// <summary>
    /// Updates the notification.
    /// </summary>
    /// <param name="notification">The notification.</param>
    Task UpdateNotification(ChatNotification notification);

    /// <summary>
    /// Removes the notification.
    /// </summary>
    /// <param name="notificationType">The notification type.</param>
    Task RemoveNotification(string notificationType);
}
