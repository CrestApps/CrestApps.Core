using Anthropic;
using Anthropic.Core;
using CrestApps.Core.AI.Claude.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Claude.Services;

/// <summary>
/// Creates configured Anthropic SDK clients and exposes model discovery helpers.
/// </summary>
public sealed class ClaudeClientService
{
    /// <summary>
    /// The name of the <see cref="IHttpClientFactory"/> client the Anthropic client sends its requests through.
    /// Configure a client of this name to give Claude the host's own transport.
    /// </summary>
    public const string HttpClientName = "CrestApps.Claude";

    private readonly IOptionsSnapshot<ClaudeOptions> _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ClaudeClientService> _logger;
    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClaudeClientService"/> class.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <param name="httpClientFactory">The factory of the <see cref="HttpClientName"/> client the Anthropic client sends its requests through.</param>
    /// <param name="logger">The logger.</param>
    public ClaudeClientService(
        IOptionsSnapshot<ClaudeOptions> options,
        IHttpClientFactory httpClientFactory,
        ILogger<ClaudeClientService> logger)
    {
        _options = options;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ClaudeClientService"/> class that sends every request
    /// through the given HTTP client, so tests can capture the request body.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="httpClient">The HTTP client the Anthropic client uses.</param>
    internal ClaudeClientService(
        IOptionsSnapshot<ClaudeOptions> options,
        ILogger<ClaudeClientService> logger,
        HttpClient httpClient)
        : this(options, null, logger)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        _httpClient = httpClient;
    }

    /// <summary>
    /// Creates client.
    /// </summary>
    public AnthropicClient CreateClient()
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException("Claude is not configured. Please configure an API key.");
        }

        var clientOptions = new ClientOptions
        {
            ApiKey = options.ApiKey,
            HttpClient = _httpClient ?? _httpClientFactory.CreateClient(HttpClientName),
        };

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            clientOptions.BaseUrl = options.BaseUrl;
        }

        return new AnthropicClient(clientOptions);
    }

    /// <summary>
    /// Lists models.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyCollection<ClaudeModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            return [];
        }

        try
        {
            using var client = CreateClient();

            var page = await client.Models.List(cancellationToken: cancellationToken);
            var models = new List<ClaudeModelInfo>();

            while (page is not null)
            {
                models.AddRange(page.Items
                    .Where(model => !string.IsNullOrWhiteSpace(model.ID))
                    .Select(model => new ClaudeModelInfo
                    {
                        Id = model.ID,
                        Name = string.IsNullOrWhiteSpace(model.DisplayName) ? model.ID : model.DisplayName,
                        MaxInputTokens = model.MaxInputTokens,
                        MaxOutputTokens = model.MaxTokens,
                    }));

                if (!page.HasNext())
                {
                    break;
                }

                page = await page.Next(cancellationToken);
            }

            return models
                .GroupBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error listing Claude models.");

            return [];
        }
    }
}
