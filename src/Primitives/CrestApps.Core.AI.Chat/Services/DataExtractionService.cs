using System.Diagnostics;
using System.Text.Json;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Resilience;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Support;
using CrestApps.Core.Support.Json;
using CrestApps.Core.Templates.Parsing;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Chat.Services;

/// <summary>
/// Represents the data Extraction Service.
/// </summary>
public sealed class DataExtractionService
{
    private readonly IAIClientFactory _clientFactory;
    private readonly IAIDeploymentManager _deploymentManager;
    private readonly IAIDeploymentParameterApplier _parameterApplier;
    private readonly ITemplateService _aiTemplateService;
    private readonly ITemplateParser _markdownTemplateParser;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DataExtractionService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DataExtractionService"/> class.
    /// </summary>
    /// <param name="clientFactory">The client factory.</param>
    /// <param name="aiTemplateService">The ai template service.</param>
    /// <param name="templateParsers">The registered template parsers.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="deploymentManager">The deployment manager.</param>
    /// <param name="parameterApplier">The model parameter applier.</param>
    public DataExtractionService(
        IAIClientFactory clientFactory,
        ITemplateService aiTemplateService,
        IEnumerable<ITemplateParser> templateParsers,
        TimeProvider timeProvider,
        ILogger<DataExtractionService> logger,
        IAIDeploymentManager deploymentManager = null,
        IAIDeploymentParameterApplier parameterApplier = null)
    {
        _clientFactory = clientFactory;
        _deploymentManager = deploymentManager;
        _parameterApplier = parameterApplier;
        _aiTemplateService = aiTemplateService;
        _markdownTemplateParser = ResolveMarkdownTemplateParser(templateParsers);
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Runs the full extraction pipeline: checks whether extraction should run,
    /// determines which fields to extract, calls the AI model, and applies results
    /// to the session. Returns the change set (may be empty).
    /// </summary>
    /// <param name="profile">The profile.</param>
    /// <param name="session">The session.</param>
    /// <param name="prompts">The prompts.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<ExtractionChangeSet> ProcessAsync(
        AIProfile profile,
        AIChatSession session,
        IReadOnlyList<AIChatSessionPrompt> prompts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(prompts);

        var settings = profile.GetOrCreateSettings<AIProfileDataExtractionSettings>();
        var promptCount = prompts.Count(p => p.Role == ChatRole.User);

        if (!ShouldExtract(settings, promptCount, GetNewPrompts(prompts).Count(prompt => prompt.Role == ChatRole.User)))
        {
            return null;
        }

        var fieldsToExtract = GetFieldsToExtract(settings, session);

        if (fieldsToExtract.Count == 0)
        {
            return null;
        }

        var (results, sessionEnded) = await ExtractAsync(profile, session, prompts, fieldsToExtract, cancellationToken);

        var changeSet = ApplyExtraction(session, settings, results);
        changeSet.SessionEnded = sessionEnded;

        if (changeSet.NewFields.Count > 0)
        {
            changeSet.AllFieldsCollected = settings.DataExtractionEntries
                .All(entry => session.ExtractedData.TryGetValue(entry.Name, out var state) && state.Values.Count > 0);
        }

        return changeSet;
    }

    private static bool ShouldExtract(AIProfileDataExtractionSettings settings, int promptCount, int newPromptCount)
    {
        if (!settings.EnableDataExtraction)
        {
            return false;
        }

        if (settings.DataExtractionEntries.Count == 0)
        {
            return false;
        }

        if (settings.ExtractionCheckInterval < 1)
        {
            return false;
        }

        // Several messages can be new, so the one the check is due at is not always the last.
        return promptCount / settings.ExtractionCheckInterval > (promptCount - newPromptCount) / settings.ExtractionCheckInterval;
    }

    /// <summary>
    /// Gets what was not extracted from yet: the user's messages since the last complete answer, and the answers before
    /// each. Usually that is one of both. There are more when messages joined the turn while it ran, and when the user
    /// stopped the turns before it, which nothing was extracted from.
    /// </summary>
    /// <param name="prompts">The prompts of the session.</param>
    /// <returns>The prompts, the oldest first.</returns>
    private static List<AIChatSessionPrompt> GetNewPrompts(IReadOnlyList<AIChatSessionPrompt> prompts)
    {
        var newPrompts = new List<AIChatSessionPrompt>();
        AIChatSessionPrompt oldestMessage = null;

        for (var i = prompts.Count - 1; i >= 0; i--)
        {
            var prompt = prompts[i];

            if (prompt.Role == ChatRole.User)
            {
                oldestMessage = prompt;
                newPrompts.Add(prompt);
            }
            else if (prompt.Role == ChatRole.Assistant && oldestMessage is not null)
            {
                newPrompts.Add(prompt);

                // A complete answer: it was not stopped, and the message after it did not join it.
                if (!prompt.IsStopped && !oldestMessage.TryGet<SteerMetadata>(out _))
                {
                    break;
                }
            }
        }

        newPrompts.Reverse();

        return newPrompts;
    }

    private static string JoinContents(List<AIChatSessionPrompt> prompts, ChatRole role)
    {
        return string.Join("\n\n", prompts
            .Where(prompt => prompt.Role == role && !string.IsNullOrWhiteSpace(prompt.Content))
            .Select(prompt => prompt.Content.Trim()));
    }

    private static List<DataExtractionEntry> GetFieldsToExtract(AIProfileDataExtractionSettings settings, AIChatSession session)
    {
        var fieldsToExtract = new List<DataExtractionEntry>();

        foreach (var entry in settings.DataExtractionEntries)
        {
            if (DataExtractionValueNormalizer.IsMultiValued(entry))
            {
                fieldsToExtract.Add(entry);
                continue;
            }

            if (!session.ExtractedData.TryGetValue(entry.Name, out var state) || state.Values.Count == 0)
            {
                fieldsToExtract.Add(entry);
                continue;
            }

            if (entry.IsUpdatable)
            {
                fieldsToExtract.Add(entry);
            }
        }

        return fieldsToExtract;
    }

    private async Task<(List<ExtractionResult> Results, bool SessionEnded)> ExtractAsync(
        AIProfile profile,
        AIChatSession session,
        IReadOnlyList<AIChatSessionPrompt> prompts,
        List<DataExtractionEntry> fieldsToExtract,
        CancellationToken cancellationToken = default)
    {
        if (fieldsToExtract.Count == 0)
        {
            return ([], false);
        }

        var prompt = await BuildExtractionPromptAsync(fieldsToExtract, session, prompts, cancellationToken);

        if (string.IsNullOrEmpty(prompt))
        {
            return ([], false);
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;

        try
        {
            var chatClient = await GetChatClientAsync(profile);

            if (chatClient == null)
            {
                outcome = CrestAppsTelemetry.OutcomeError;

                _logger.LogWarning("Unable to create a chat client for data extraction on profile '{ProfileId}'.", profile.ItemId);

                return ([], false);
            }

            var systemPrompt = await _aiTemplateService.RenderAsync(AITemplateIds.DataExtraction, cancellationToken: cancellationToken);

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, systemPrompt),
                new(ChatRole.User, prompt),
            };

            var response = await chatClient.GetResponseAsync<ExtractionResponse>(messages, new ChatOptions
            {
                Temperature = null,
                MaxOutputTokens = 1024,
            }.AddUsageTracking(session: session, purpose: AIUsagePurposes.DataExtraction), null, cancellationToken);

            var responseText = GetLastAssistantMessageText(response.Messages);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Data extraction raw response for session '{SessionId}': '{ResponseText}'.",
                    session.SessionId,
                    CreateResponseLogPreview(responseText));
            }

            ExtractionResponse result = null;

            try
            {
                result = response.Result;
            }
            catch (InvalidOperationException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Data extraction response for session '{SessionId}' did not return JSON content.",
                        session.SessionId);
                }
            }
            catch (JsonException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Data extraction response for session '{SessionId}' returned invalid JSON content.",
                        session.SessionId);
                }
            }

            if (result?.Fields != null && result.Fields.Count > 0)
            {
                return (result.Fields, result.SessionEnded);
            }

            var recovered = TryParseExtractionResponse(session.SessionId, responseText);

            if (recovered?.Fields == null || recovered.Fields.Count == 0)
            {
                return ([], false);
            }

            return (recovered.Fields, recovered.SessionEnded);
        }
        catch (Exception ex)
        {
            outcome = CrestAppsTelemetry.GetOutcome(ex);

            _logger.LogError(ex, "Data extraction failed for session '{SessionId}'.", session.SessionId);

            return ([], false);
        }
        finally
        {
            AITelemetry.ChatPostProcessingDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object>(CrestAppsTelemetry.OperationTag, "data_extraction"),
                new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome));
        }
    }

    private ExtractionChangeSet ApplyExtraction(
        AIChatSession session,
        AIProfileDataExtractionSettings settings,
        List<ExtractionResult> results)
    {
        var changeSet = new ExtractionChangeSet();
        var entryIndex = new ExtractionEntryIndex(settings.DataExtractionEntries);
        string configuredFields = null;

        foreach (var result in results)
        {
            if (result.Values == null || result.Values.Count == 0)
            {
                continue;
            }

            var match = FindMatchingEntry(entryIndex, result);

            if (match == null)
            {
                if (!string.IsNullOrWhiteSpace(result.Name))
                {
                    configuredFields ??= string.Join(
                        ", ",
                        settings.DataExtractionEntries
                            .Select(entry => entry.Name)
                            .Where(name => !string.IsNullOrWhiteSpace(name))
                            .Select(name => name.SanitizeForLog()));
                    _logger.LogWarning(
                        "Ignoring extracted field '{FieldName}' for session '{SessionId}' because no configured extraction field matched. Configured fields: {ConfiguredFields}.",
                        result.Name.SanitizeForLog(),
                        session.SessionId,
                        configuredFields);
                }

                continue;
            }

            var entry = match.Entry;

            if (!session.ExtractedData.TryGetValue(entry.Name, out var state))
            {
                state = new ExtractedFieldState();
                session.ExtractedData[entry.Name] = state;
            }

            if (DataExtractionValueNormalizer.IsMultiValued(entry))
            {
                var now = _timeProvider.GetUtcNow().UtcDateTime;

                foreach (var rawValue in result.Values)
                {
                    var items = DataExtractionValueNormalizer.NormalizeItems(entry, rawValue);

                    if (items.Count == 0)
                    {
                        LogRejectedValue(entry, session);

                        continue;
                    }

                    foreach (var value in items)
                    {
                        if (!state.Values.Contains(value, StringComparer.OrdinalIgnoreCase))
                        {
                            state.Values.Add(value);
                            state.LastExtractedUtc = now;
                            changeSet.NewFields.Add(new ExtractedFieldChange(entry.Name, value, true));
                        }
                    }
                }
            }
            else
            {
                var value = ResolveSingleValue(match, state, result);

                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                if (!DataExtractionValueNormalizer.TryNormalize(entry, value, out value))
                {
                    LogRejectedValue(entry, session);

                    continue;
                }

                var now = _timeProvider.GetUtcNow().UtcDateTime;

                if (state.Values.Count == 0)
                {
                    state.Values.Add(value);
                    state.LastExtractedUtc = now;
                    changeSet.NewFields.Add(new ExtractedFieldChange(entry.Name, value, false));
                }
                else if (entry.IsUpdatable)
                {
                    state.Values[0] = value;
                    state.LastExtractedUtc = now;
                    changeSet.NewFields.Add(new ExtractedFieldChange(entry.Name, value, false));
                }
            }
        }

        return changeSet;
    }

    private void LogRejectedValue(DataExtractionEntry entry, AIChatSession session)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Ignoring an extracted value for field '{FieldName}' of session '{SessionId}' because it is not a valid {FieldType}.",
                entry.Name.SanitizeForLog(),
                session.SessionId,
                entry.FieldType);
        }
    }

    private MatchedExtractionEntry FindMatchingEntry(
        ExtractionEntryIndex entryIndex,
        ExtractionResult result)
    {
        var match = entryIndex.Find(result?.Name);

        if (match?.MatchKind == ExtractionMatchKind.Normalized)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Mapped extracted field '{ExtractedFieldName}' to configured field '{ConfiguredFieldName}' for session data extraction.",
                    result.Name.SanitizeForLog(),
                    match.Entry.Name.SanitizeForLog());
            }
        }
        else if (match?.MatchKind == ExtractionMatchKind.Semantic)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Mapped extracted field '{ExtractedFieldName}' to configured field '{ConfiguredFieldName}' for session data extraction using semantic aliasing.",
                    result.Name.SanitizeForLog(),
                    match.Entry.Name.SanitizeForLog());
            }
        }

        return match;
    }

    private static string ResolveSingleValue(
        MatchedExtractionEntry match,
        ExtractedFieldState state,
        ExtractionResult result)
    {
        var value = result.Values[0];

        if (!match.IsSemanticAlias || match.ResultFieldKind is not ExtractionFieldKind.FirstName and not ExtractionFieldKind.LastName)
        {
            return value;
        }

        return MergeNameParts(state?.Values.FirstOrDefault(), value, match.ResultFieldKind);
    }

    private static string MergeNameParts(
        string existingValue,
        string newValue,
        ExtractionFieldKind resultFieldKind)
    {
        if (string.IsNullOrWhiteSpace(newValue))
        {
            return existingValue;
        }

        if (string.IsNullOrWhiteSpace(existingValue))
        {
            return newValue.Trim();
        }

        var existingParts = existingValue.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var incomingValue = newValue.Trim();

        if (resultFieldKind == ExtractionFieldKind.FirstName)
        {
            if (existingParts.Length == 1)
            {
                return incomingValue;
            }

            existingParts[0] = incomingValue;

            return string.Join(' ', existingParts);
        }

        if (existingParts.Length > 1)
        {
            existingParts[^1] = incomingValue;

            return string.Join(' ', existingParts);
        }

        return string.Concat(existingParts[0], " ", incomingValue);
    }

    private async Task<IChatClient> GetChatClientAsync(AIProfile profile)
    {
        if (_deploymentManager == null)
        {
            return null;
        }

        var deployment = await _deploymentManager.ResolveUtilityOrDefaultAsync(
            utilityDeploymentName: profile.UtilityDeploymentName,
            chatDeploymentName: profile.ChatDeploymentName);

        // Data extraction runs a text chat completion. The utility slot excludes realtime deployments — which
        // reject text completions with an HTTP 400 — so the resolved deployment is already text capable and
        // the defensive re-resolve that used to live here is no longer needed.
        if (deployment != null && !string.IsNullOrEmpty(deployment.ConnectionName) && !string.IsNullOrEmpty(deployment.ModelName))
        {
            return await _clientFactory.CreateChatClientAsync(
                deployment,
                builder => builder
                    .UseDefaultResilience()
                    .UseUtilityModelParameters(_parameterApplier, deployment, profile));
        }

        return null;
    }

    private async Task<string> BuildExtractionPromptAsync(
        List<DataExtractionEntry> fieldsToExtract,
        AIChatSession session,
        IReadOnlyList<AIChatSessionPrompt> prompts,
        CancellationToken cancellationToken)
    {
        var newPrompts = GetNewPrompts(prompts);
        var lastUserMessage = JoinContents(newPrompts, ChatRole.User);

        if (lastUserMessage.Length == 0)
        {
            return null;
        }

        var lastAssistantMessage = JoinContents(newPrompts, ChatRole.Assistant);

        var arguments = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            // Untyped fields keep the shape they always had; only typed ones carry their type and choices.
            ["fields"] = fieldsToExtract.Select(field => field.FieldType == DataExtractionFieldType.Text
                ? (object)new
                {
                    field.Name,
                    field.Description,
                    field.AllowMultipleValues,
                    field.IsUpdatable,
                }
                : new
                {
                    field.Name,
                    field.Description,
                    AllowMultipleValues = DataExtractionValueNormalizer.IsMultiValued(field),
                    field.IsUpdatable,
                    FieldType = field.FieldType.ToString().ToLowerInvariant(),
                    AllowedValues = field.AllowedValues ?? [],
                }).ToList(),
            ["currentState"] = session.ExtractedData?
                .Where(entry => entry.Value?.Values.Count > 0)
                .Select(entry => new
                {
                    Name = entry.Key,
                    Values = entry.Value.Values,
                })
                .ToList() ?? [],
            ["lastUserMessage"] = lastUserMessage,
        };

        if (!string.IsNullOrEmpty(lastAssistantMessage))
        {
            arguments["lastAssistantMessage"] = lastAssistantMessage;
        }

        return await _aiTemplateService.RenderAsync(AITemplateIds.DataExtractionPrompt, arguments, cancellationToken);
    }

    private ExtractionResponse TryParseExtractionResponse(string sessionId, string responseText)
    {
        if (TryDeserializeExtractionResponse(responseText, out var directResult))
        {
            return directResult;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Data extraction response for session '{SessionId}' is not valid JSON. Trying fallback extraction.",
                sessionId);
        }

        var jsonBlock = JsonExtractor.ExtractFromCodeFence(responseText);

        if (TryDeserializeExtractionResponse(jsonBlock, out var fencedResult))
        {
            return fencedResult;
        }

        var jsonObject = JsonExtractor.ExtractJsonObject(responseText);

        if (jsonObject != null &&
            jsonObject != responseText &&
            TryDeserializeExtractionResponse(jsonObject, out var objectResult))
        {
            return objectResult;
        }

        var normalizedBody = _markdownTemplateParser.Parse(responseText).Body?.Trim();

        if (!string.IsNullOrWhiteSpace(normalizedBody) &&
            !string.Equals(normalizedBody, responseText?.Trim(), StringComparison.Ordinal))
        {
            if (TryDeserializeExtractionResponse(normalizedBody, out var normalizedResult))
            {
                return normalizedResult;
            }

            var normalizedJsonBlock = JsonExtractor.ExtractFromCodeFence(normalizedBody);

            if (TryDeserializeExtractionResponse(normalizedJsonBlock, out var normalizedFencedResult))
            {
                return normalizedFencedResult;
            }

            var normalizedJsonObject = JsonExtractor.ExtractJsonObject(normalizedBody);

            if (normalizedJsonObject != null &&
                normalizedJsonObject != normalizedBody &&
                TryDeserializeExtractionResponse(normalizedJsonObject, out var normalizedObjectResult))
            {
                return normalizedObjectResult;
            }
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Data extraction response for session '{SessionId}' could not be parsed as structured JSON after all extraction attempts.",
                sessionId);
        }

        return null;
    }

    private static bool TryDeserializeExtractionResponse(
        string responseText,
        out ExtractionResponse response)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            response = null;
            return false;
        }

        try
        {
            response = JsonSerializer.Deserialize<ExtractionResponse>(responseText, JSOptions.CaseInsensitive);

            return response is not null;
        }
        catch (JsonException)
        {
            response = null;
            return false;
        }
    }

    private static string NormalizeFieldName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var builder = new System.Text.StringBuilder(name.Length);

        foreach (var character in name)
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }

        return builder.Length == 0
            ? null
            : builder.ToString();
    }

    private static ExtractionFieldKind ClassifyField(
        string name,
        string description = null)
    {
        var normalizedName = NormalizeFieldName(name);
        var normalizedDescription = NormalizeFieldName(description);

        return ClassifyNormalizedField(normalizedName, normalizedDescription);
    }

    private static ExtractionFieldKind ClassifyNormalizedField(
        string normalizedName,
        string normalizedDescription)
    {
        if (ContainsAny(normalizedName, normalizedDescription, "phone", "phonenumber", "telephone", "mobile", "cell"))
        {
            return ExtractionFieldKind.PhoneNumber;
        }

        if (ContainsAny(normalizedName, normalizedDescription, "firstname", "givenname"))
        {
            return ExtractionFieldKind.FirstName;
        }

        if (ContainsAny(normalizedName, normalizedDescription, "lastname", "surname", "familyname"))
        {
            return ExtractionFieldKind.LastName;
        }

        if (ContainsAny(normalizedName, normalizedDescription, "fullname"))
        {
            return ExtractionFieldKind.FullName;
        }

        if (ContainsAny(normalizedName, normalizedDescription, "customername"))
        {
            return ExtractionFieldKind.FullName;
        }

        if (!string.IsNullOrEmpty(normalizedDescription) &&
            normalizedDescription.Contains("firstname", StringComparison.Ordinal) &&
            normalizedDescription.Contains("lastname", StringComparison.Ordinal))
        {
            return ExtractionFieldKind.FullName;
        }

        return ExtractionFieldKind.Unknown;
    }

    private static bool ContainsAny(
        string normalizedName,
        string normalizedDescription,
        params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if ((!string.IsNullOrEmpty(normalizedName) && normalizedName.Contains(candidate, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(normalizedDescription) && normalizedDescription.Contains(candidate, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static ITemplateParser ResolveMarkdownTemplateParser(IEnumerable<ITemplateParser> templateParsers)
    {
        ArgumentNullException.ThrowIfNull(templateParsers);

        return templateParsers.FirstOrDefault(parser =>
            parser.SupportedExtensions.Any(extension => string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase)))
            ?? throw new InvalidOperationException("No markdown template parser is registered for data extraction response recovery.");
    }

    private static string GetLastAssistantMessageText(IList<ChatMessage> messages)
    {
        if (messages is null)
        {
            return null;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var messageText = GetMessageText(messages[i]);

            if (messages[i].Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(messageText))
            {
                return messageText.Trim();
            }
        }

        return null;
    }

    private static string GetMessageText(ChatMessage message)
    {
        if (message == null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(message.Text))
        {
            return message.Text;
        }

        var contentText = string.Concat(message.Contents?.OfType<TextContent>().Select(content => content.Text) ?? []);

        return string.IsNullOrWhiteSpace(contentText)
            ? null
            : contentText;
    }

    private static string CreateResponseLogPreview(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return "<empty>";
        }

        const int maxLength = 512;

        return responseText.Length <= maxLength
            ? responseText
            : responseText[..maxLength] + "...";
    }

    private sealed class ExtractionResponse
    {
        public List<ExtractionResult> Fields { get; set; } = [];

        public bool SessionEnded { get; set; }
    }

    private sealed class ExtractionResult
    {
        public string Name { get; set; }

        public List<string> Values { get; set; } = [];

        public double Confidence { get; set; }
    }

    internal sealed record MatchedExtractionEntry(
        DataExtractionEntry Entry,
        ExtractionFieldKind ResultFieldKind,
        ExtractionMatchKind MatchKind)
    {
        /// <summary>
        /// Gets whether the configured field was selected through semantic aliasing.
        /// </summary>
        public bool IsSemanticAlias => MatchKind == ExtractionMatchKind.Semantic;
    }

    internal sealed class ExtractionEntryIndex
    {
        private readonly Dictionary<string, DataExtractionEntry> _directEntries;
        private readonly Dictionary<string, DataExtractionEntry> _normalizedEntries;
        private readonly DataExtractionEntry _fullNameEntry;
        private readonly DataExtractionEntry _phoneEntry;

        /// <summary>
        /// Initializes a new per-extraction-call index for the configured entries.
        /// </summary>
        /// <param name="entries">The configured data-extraction entries in precedence order.</param>
        public ExtractionEntryIndex(IReadOnlyCollection<DataExtractionEntry> entries)
        {
            _directEntries = new Dictionary<string, DataExtractionEntry>(entries.Count, StringComparer.OrdinalIgnoreCase);
            _normalizedEntries = new Dictionary<string, DataExtractionEntry>(entries.Count, StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Name))
                {
                    _directEntries.TryAdd(entry.Name, entry);
                }

                var normalizedName = NormalizeFieldName(entry.Name);

                if (!string.IsNullOrEmpty(normalizedName))
                {
                    _normalizedEntries.TryAdd(normalizedName, entry);
                }

                var entryFieldKind = ClassifyNormalizedField(normalizedName, NormalizeFieldName(entry.Description));

                if (_phoneEntry == null && entryFieldKind == ExtractionFieldKind.PhoneNumber)
                {
                    _phoneEntry = entry;
                }

                if (_fullNameEntry == null && entryFieldKind == ExtractionFieldKind.FullName)
                {
                    _fullNameEntry = entry;
                }
            }
        }

        /// <summary>
        /// Finds the highest-precedence configured entry for an extracted result name.
        /// </summary>
        /// <param name="resultName">The extracted result name.</param>
        /// <returns>The matched entry and match metadata, or <see langword="null"/> when no entry matches.</returns>
        public MatchedExtractionEntry Find(string resultName)
        {
            if (string.IsNullOrWhiteSpace(resultName))
            {
                return null;
            }

            if (_directEntries.TryGetValue(resultName, out var directMatch))
            {
                return new MatchedExtractionEntry(
                    directMatch,
                    ClassifyField(resultName),
                    ExtractionMatchKind.Direct);
            }

            var normalizedResultName = NormalizeFieldName(resultName);

            if (string.IsNullOrEmpty(normalizedResultName))
            {
                return null;
            }

            if (_normalizedEntries.TryGetValue(normalizedResultName, out var normalizedMatch))
            {
                return new MatchedExtractionEntry(
                    normalizedMatch,
                    ClassifyNormalizedField(normalizedResultName, null),
                    ExtractionMatchKind.Normalized);
            }

            var resultFieldKind = ClassifyNormalizedField(normalizedResultName, null);
            var semanticMatch = resultFieldKind switch
            {
                ExtractionFieldKind.PhoneNumber => _phoneEntry,
                ExtractionFieldKind.FirstName or ExtractionFieldKind.LastName or ExtractionFieldKind.FullName => _fullNameEntry,
                _ => null,
            };

            return semanticMatch == null
                ? null
                : new MatchedExtractionEntry(semanticMatch, resultFieldKind, ExtractionMatchKind.Semantic);
        }
    }

    internal enum ExtractionMatchKind
    {
        Direct,
        Normalized,
        Semantic,
    }

    internal enum ExtractionFieldKind
    {
        Unknown,
        FullName,
        FirstName,
        LastName,
        PhoneNumber,
    }
}
