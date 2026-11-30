---
sidebar_label: Azure OpenAI
sidebar_position: 3
title: Azure OpenAI Provider
description: Connect to Azure OpenAI Service for enterprise-grade AI completions with Azure-specific optimizations.
---

# Azure OpenAI Provider

> Connect to Azure OpenAI Service for enterprise-grade completions with Azure-specific optimizations for `max_tokens` and stream handling.

## Quick Start

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAIAzureOpenAI();
```

## Services Registered

| Service | Implementation | Lifetime |
|---------|---------------|----------|
| `IAIClientProvider` | `AzureOpenAIClientProvider` | Scoped |
| `IAICompletionClient` | `AzureOpenAICompletionClient` | Scoped |
| `IOpenAIChatOptionsConfiguration` | `AzurePatchOpenAIDataSourceHandler` | Scoped |
| Connection source | — | Scoped |

## Configuration

### Connection Setup

Azure OpenAI requires an endpoint URL and either an API key or Azure AD credentials:

```json
{
  "CrestApps": {
    "AI": {
        "Connections": [
          {
            "Name": "azure-production",
            "ClientName": "Azure",
            "Endpoint": "https://my-resource.openai.azure.com/",
            "ApiKey": "your-api-key"
          }
        ]
      }
    }
}
```

### Constants and global client settings

| Constant | Value |
|----------|-------|
| `AzureOpenAIConstants.ClientName` | `"Azure"` |
| `AzureOpenAIConstants.HttpClientName` | `"CrestApps.AzureOpenAI"`, the `HttpClient` requests are sent through, including those to the Responses API; see [the host's own transport](index.md#the-hosts-own-transport) |

Use `CrestApps:AI:AzureClient` for Azure SDK settings shared by all Azure OpenAI connections, including logging plus the default SDK retry policy used by the framework's Azure OpenAI completion path:

```json
{
  "CrestApps": {
    "AI": {
      "AzureClient": {
        "EnableDefaultRetryPolicy": true,
        "MaxRetryAttempts": 5,
        "RateLimitRetryDelay": "00:00:01",
        "BackoffType": "Exponential",
        "UseJitter": true,
        "MaxRetryDelay": "00:00:32",
        "NetworkTimeout": null,
        "EnableLogging": false,
        "EnableMessageLogging": false,
        "EnableMessageContentLogging": false
      }
    }
  }
}
```

The Azure SDK retry defaults now match the framework resilience defaults:

| Setting | Default |
|---|---|
| `MaxRetryAttempts` | `5` |
| `RateLimitRetryDelay` | `00:00:01` |
| `BackoffType` | `Exponential` |
| `UseJitter` | `true` |
| `MaxRetryDelay` | `00:00:32` |

That produces an approximate schedule of `1-2`, `2-4`, `4-8`, `8-16`, and `16-32` seconds across retries.

When Azure OpenAI asks for a delay, the retry policy waits as long as it asks instead of using that schedule. It reads
the `retry-after-ms` header first, then `x-ms-retry-after-ms`, then `Retry-After` (a number of seconds or an HTTP date).
The delay is never longer than `MaxRetryDelay`. A throttled deployment usually sends `Retry-After`, so the retries come
when the deployment has capacity again instead of failing early and using up the attempts.

`NetworkTimeout` limits how long each try of a request can take. When it is not set, the SDK default of 100 seconds is
used. A host that answers people (a chat, a webhook) can set a shorter value, so a request that hangs is retried or
fails instead of keeping the caller waiting.

These retries happen inside the Azure OpenAI SDK, below the framework's own [rate-limit retries](../core/ai-resilience.md),
which also wait for `Retry-After`. Each SDK attempt that the framework retries runs its SDK retries again, so under
throttling one call can make up to `(MaxRetryAttempts + 1) × (MaxRateLimitRetries + 1)` requests. A host that answers
people should keep `MaxRetryAttempts` low (for example `1` or `2`).

## Azure-Specific Behavior

The Azure provider includes `AzurePatchOpenAIDataSourceHandler` which automatically:

- Maps `max_tokens` to Azure-compatible format
- Handles Azure-specific stream options
- Patches `ChatCompletionOptions` for Azure API compatibility

## Capabilities

| Capability | Supported |
|-----------|-----------|
| Chat completions | ✅ |
| Streaming | ✅ |
| Embeddings | ✅ |
| Image generation | ✅ |
| Speech-to-text | ✅ (via Azure Speech) |
| Text-to-speech | ✅ (via Azure Speech) |
| Realtime (speech-to-speech) | ✅ (`gpt-realtime`) |

Realtime is exposed through `IAIClientFactory.CreateRealtimeClientAsync` (see
[Real-time clients](./index.md#real-time-speech-to-speech-clients)). Because the pinned `Azure.AI.OpenAI` is not yet
compatible with the `OpenAI` SDK version the realtime types require, Azure OpenAI connects to the GA realtime
WebSocket endpoint (`/openai/v1/realtime`) through a temporary built-in transport that supports both API-key and
Microsoft Entra ID authentication.

Reasoning models such as gpt-6-luna reject function tools together with a reasoning effort on Chat Completions, so
the chat client sends those requests to the Responses endpoint (`/openai/v1/responses`) and keeps every other request
on Chat Completions. For the same SDK compatibility reason, the Responses requests go through a temporary built-in
client that supports both API-key and Microsoft Entra ID authentication. Responses requests are sent with
`store: false`, so conversations are not kept on the service.

The connection's optional `ChatApi` setting overrides this: `Auto` (the default) and `Responses` route as described,
and `ChatCompletions` sends every request to Chat Completions, for example in a region where the Responses API is not
available yet. See [Chat API](./openai.md#chat-api) for the values.

## Azure Setup

Before configuring the provider, create the required Azure resources:

1. **Create an Azure OpenAI resource** in the [Azure Portal](https://portal.azure.com/#create/Microsoft.CognitiveServicesOpenAI).
2. **Deploy a model** — In your Azure OpenAI resource, go to **Model deployments** → **Create new deployment**. Choose a model (e.g., `gpt-4o`) and give the deployment a name.
3. **Copy the endpoint and key** — Found under **Keys and Endpoint** in the Azure Portal.

:::info
The deployment name in Azure OpenAI is what you pass as the `deploymentName` parameter when creating profiles. It does **not** need to match the model name (e.g., you can name a `gpt-4o` deployment `"my-chat-model"`).
:::

## Configuration

Full `appsettings.json` configuration with endpoint, deployment, optional Azure SDK retry settings, and optional global logging:

```json
{
  "CrestApps": {
    "AI": {
        "AzureClient": {
          "EnableDefaultRetryPolicy": true,
          "MaxRetryAttempts": 5,
          "RateLimitRetryDelay": "00:00:01",
          "BackoffType": "Exponential",
          "UseJitter": true,
          "MaxRetryDelay": "00:00:32",
          "EnableLogging": false,
          "EnableMessageLogging": false,
          "EnableMessageContentLogging": false
        },
        "Connections": [
          {
            "Name": "azure-production",
            "ClientName": "Azure",
            "Endpoint": "https://my-resource.openai.azure.com/",
            "ApiKey": "your-api-key-here"
          }
        ],
        "Deployments": [
          {
            "Name": "gpt-4o",
            "ClientName": "Azure",
            "ConnectionName": "azure-production",
            "Type": "Chat"
          }
        ]
      }
    }
}
```

Or register programmatically:

```csharp
builder.Services.AddCoreAIConnectionSource("Azure", options =>
{
    options.Connections.Add(new AIProviderConnectionEntry
    {
        Name = "azure-production",
        ClientName = "Azure",
        // Endpoint and API key are loaded from configuration
    });
});
```

## Authentication

### API Key

The simplest authentication method. Suitable for development and testing:

```json
{
  "CrestApps": {
    "AI": {
        "Connections": [
          {
            "Name": "azure-production",
            "ClientName": "Azure",
            "Endpoint": "https://my-resource.openai.azure.com/",
            "ApiKey": "your-api-key-here"
          }
        ]
      }
    }
}
```

:::warning
API keys grant full access to your Azure OpenAI resource. Rotate keys regularly and never commit them to source control.
:::

### DefaultAzureCredential

For production environments, use `DefaultAzureCredential` from the Azure Identity SDK. This supports managed identity, Azure CLI, Visual Studio, and other credential sources without storing secrets:

```csharp
builder.Services.AddCoreAIConnectionSource("Azure", options =>
{
    options.Connections.Add(new AIProviderConnectionEntry
    {
        Name = "azure-production",
        ClientName = "Azure",
        // When no API key is set, the provider uses DefaultAzureCredential
    });
});
```

When no API key is configured, the `AzureOpenAIClientProvider` automatically falls back to `DefaultAzureCredential`, which tries these credential sources in order:

1. Environment variables (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_CLIENT_SECRET`)
2. Workload identity (Kubernetes)
3. Managed identity
4. Azure CLI / Azure PowerShell
5. Visual Studio / VS Code credentials

## Managed Identity

To use managed identity in production (Azure App Service, Azure Container Apps, Azure VMs):

1. **Enable managed identity** on your hosting resource (System-assigned or User-assigned).
2. **Assign the role** `Cognitive Services OpenAI User` to the identity on your Azure OpenAI resource.
3. **Remove the API key** from configuration — the provider uses `DefaultAzureCredential` automatically.

```json
{
  "CrestApps": {
    "AI": {
        "Connections": [
          {
            "Name": "azure-production",
            "ClientName": "Azure",
            "Endpoint": "https://my-resource.openai.azure.com/"
          }
        ]
      }
    }
}
```

:::tip
Managed identity eliminates the need to manage and rotate API keys. It is the recommended authentication method for all Azure-hosted production workloads.
:::
