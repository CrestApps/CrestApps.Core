---
sidebar_label: Core Services
sidebar_position: 2
title: Core Services
description: Foundation services including OData validation, shared utilities, and base types used by all CrestApps AI modules.
---

# Core Services

> Foundation services that other CrestApps features depend on.

## Quick Start

```csharp
builder.Services.AddCoreServices();
```

:::info
You rarely need to call this directly — `AddCoreAIServices()` chains it automatically.
:::

## Problem & Solution

Every feature in the framework shares common concerns like OData filter validation and base service patterns. `AddCoreServices()` registers these shared services so that higher-level features can depend on them without duplication.

## Services Registered

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `IODataValidator` | `ODataFilterValidator` | Scoped | Validates OData `$filter` expressions |

`AddCoreRemoteAddressProtector()` adds the keyed hasher and the remote address protector; see
[Keyed Hashing and Remote Addresses](#keyed-hashing-and-remote-addresses).

## OData Filter Examples

OData filters are used by data source backends to narrow search results. The `IODataValidator` service validates filter expressions before they are translated and sent to the backend.

### Valid Filter Expressions

```text
category eq 'support'
status ne 'archived'
priority gt 3
createdDate ge 2024-01-01T00:00:00Z
category eq 'support' and status eq 'active'
category eq 'support' or category eq 'billing'
contains(title, 'refund')
startswith(name, 'John')
not endswith(email, '@example.com')
(priority gt 3 and status eq 'open') or category eq 'urgent'
```

### Invalid Filter Expressions

```text
category =  'support'         # Wrong operator (use 'eq', not '=')
category eq support            # Missing quotes around string value
and category eq 'support'      # Leading logical operator
category eq 'support' and      # Trailing logical operator
category eq                    # Missing value
```

### Using the Validator

```csharp
public sealed class MyDataSourceService
{
    private readonly IODataValidator _validator;

    public MyDataSourceService(IODataValidator validator)
    {
        _validator = validator;
    }

    public void ApplyFilter(string userFilter)
    {
        if (!string.IsNullOrEmpty(userFilter) && !_validator.IsValidFilter(userFilter))
        {
            throw new ArgumentException($"Invalid OData filter expression: {userFilter}");
        }

        // Filter is safe to pass to the backend
    }
}
```

## When You Need This

The OData filter validator is primarily used by the data source system. When a data source is configured with filter criteria (e.g., "only return documents where `category eq 'support'`"), the filter expression is:

1. **Validated** by `IODataValidator` to ensure it is syntactically correct
2. **Translated** by `IODataFilterTranslator` into the backend-native query language (e.g., Elasticsearch Query DSL or Azure AI Search OData)
3. **Applied** during vector search to narrow results

This prevents malformed filters from causing backend errors or unexpected behavior.

The chat interaction hub applies the same check. `ChatInteractionHubBase.SaveSettings` validates the `filter` setting with the registered `IODataValidator` before any settings handler runs. An invalid filter rejects the whole save: the caller receives `ReceiveError` with the message from `GetSettingsValidationMessage("filter")`, and the interaction keeps the settings it had. `DataSourceChatInteractionSettingsHandler` also keeps the stored filter (and logs a warning) when it receives an invalid one, for a host that saves the settings another way.

When a filter is set but no `IODataFilterTranslator` is registered for the knowledge base index provider, the filter cannot be applied. Both the preemptive retrieval and the `search_data_sources` tool (`DataSourceSearchTool`) then log a warning (*"No OData filter translator available for provider '…'. Filter will be ignored."*) and search without the filter.

```text
User-provided OData filter
        │
        ▼
IODataValidator.IsValidFilter()  →  false? → reject with error
        │ true
        ▼
IODataFilterTranslator.Translate()  →  backend-native filter
        │
        ▼
IDataSourceContentManager.SearchAsync(..., filter)
```

## Implementing a Custom Validator

If you need stricter validation rules (e.g., allow only specific field names or operators), implement `IODataValidator`:

```csharp
public sealed class StrictODataValidator : IODataValidator
{
    private static readonly HashSet<string> _allowedFields =
    [
        "category",
        "status",
        "priority",
        "createdDate",
    ];

    public bool IsValidFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return false;
        }

        // First, check basic OData syntax (delegate to default validator logic)
        if (!IsValidODataSyntax(filter))
        {
            return false;
        }

        // Then, check that only allowed fields are referenced
        foreach (var field in _allowedFields)
        {
            // Custom field validation logic
        }

        return true;
    }

    private static bool IsValidODataSyntax(string filter)
    {
        // Basic OData expression validation
        // Check for balanced parentheses, valid operators, etc.
        return !string.IsNullOrWhiteSpace(filter);
    }
}
```

Register it to replace the default:

```csharp
services.AddScoped<IODataValidator, StrictODataValidator>();
```

## Interfaces

### `IODataValidator`

Validates OData filter strings before they are passed to data source backends (Elasticsearch, Azure AI Search).

```csharp
public interface IODataValidator
{
    bool IsValidFilter(string filter);
}
```

## Keyed Hashing and Remote Addresses

A feature that records the network address a request came from, such as the AI chat's visitor identity, keeps it
through one shared helper, so every feature offers the same choices and hashes the same way.

```csharp
builder.Services.AddCoreRemoteAddressProtector();
```

`AddCoreAIChatInteractions()` calls it for you.

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `IKeyedHasher` | `KeyedHasher` | Singleton | Hashes a personal value with a random key, so it can be matched later without being kept |
| `IRemoteAddressProtector` | `RemoteAddressProtector` | Singleton | Keeps an address as a `RemoteAddressStorageMode` says, and reads, matches or converts it later |
| `IKeyedHashKeyStore` | `YesSqlKeyedHashKeyStore`, `EntityCoreKeyedHashKeyStore`, or an in-memory fallback | Scoped (data stores) | Keeps the hasher's key |

`RemoteAddressStorageMode` has four values:

- `Disabled` keeps nothing.
- `Hashed` keeps only a keyed hash. It can confirm that an address is the one recorded, but can't show it.
- `PlainText` keeps the address as it is.
- `Encrypted` keeps the address encrypted with ASP.NET Core Data Protection.

An IPv4 address mapped to IPv6 (`::ffff:203.0.113.5`) is kept as the IPv4 address.

```csharp
var stored = remoteAddressProtector.Store("MyFeature.SignUpAddress", address, RemoteAddressStorageMode.Hashed);

// Later, without ever having kept the address itself:
var sameVisitor = remoteAddressProtector.Matches("MyFeature.SignUpAddress", stored, otherAddress);
```

`StoredRemoteAddress` holds the mode together with the value, so a record can be read back with `Reveal`, matched with
`Matches`, or kept another way with `Convert` after the setting changes. A hash stays a hash, because it can't give the
address back. The purpose separates features: a hash or a cipher made for one purpose never matches or decrypts for
another.

### How the hash is made

The hash is an HMAC-SHA256 of `purpose + "\n" + value`, in upper-case hexadecimal. Its key is 256 random bits, made the
first time it is needed and kept by the `IKeyedHashKeyStore`, protected by Data Protection with the purpose
`CrestApps.Core.KeyedHashKey`. A fixed salt can't protect an IPv4 address, which has only 2^32 values: anybody who
knows the salt can hash every address and look a hash up. With a random key that never leaves your database, a hash
can't be turned back into the address. The key is never written to options or site settings, which are exported and
copied between environments.

A hosted service loads the key when the application starts, so the hash is made without waiting for the database, even
on a synchronous path such as a rate limiter's partition. A host that runs no hosted services, such as an Orchard Core
tenant, calls `IKeyedHasher.EnsureKeyAsync()` when it activates; otherwise its first hash waits for the store once.

When the key can't be loaded, `Hash` throws, and it tries the store again only after 30 seconds, so a database that is
down doesn't hold every request. The AI chat then refuses to start sessions rather than letting them through without a
network-address limit, but the rest of the site is unaffected: the anonymous visitor cookie middleware resolves only the
visitor id (`IAIVisitorIdentityResolver.ResolveVisitorId()`), which needs no key.

### Where the key is kept

`AddCoreYesSqlDataStore` and `AddCoreEntityCoreDataStore` register a key store, and neither adds a table. The YesSql
store keeps the key as one document, and adds it in a serializable transaction that starts with the read. The
EntityCore store keeps it as a catalog record with a fixed id, which the catalog's unique index lets in only once.
Either way, when several instances start at the same moment on an empty database, the database keeps one key and refuses
the others, and every instance then reads the one that was kept.

A host with its own persistence implements `IKeyedHashKeyStore` and registers it with `services.Replace(...)`.
`AddProtectedKeyAsync` must add the key in one atomic step: it returns the key the store keeps, or throws when another
instance's key was saved first. `ReplaceProtectedKeyAsync` must replace a key that can't be decrypted in one atomic
step too, and only while the store still keeps that key: it returns the key the store keeps, or throws when another
instance's replacement was saved first. Without a key store, the key lives in memory, a warning is logged, and hashes stop
matching after a restart.

The key is protected by Data Protection, so the host must persist its Data Protection key ring, and share it between
instances, for the key to stay readable after a restart. When the key ring that protected it is lost, the key can never
be decrypted again, so it is replaced with a new key and an error is logged. The hashes serve rate limiting and abuse
controls, which don't need them to outlive the key: they stop matching once, as they did on upgrade, and hashing keeps
working. The YesSql and EntityCore stores replace the key only while they still keep the one that can't be decrypted,
so instances that lose a shared key ring together end up with one new key. If the error comes back after every
restart, or from each instance in turn, the key ring isn't persisted or isn't shared.

## Credentials a record uses

A connection, a file source or a tool instance stores its passwords and API keys with it, protected with ASP.NET Core
Data Protection. The framework reads them through `ICredentialReader`, so a host that keeps credentials somewhere else,
such as in a secret store, can supply them without the framework knowing where they come from.

`AddCoreAIServices()` registers the default, `DataProtectionCredentialReader`, which reads the stored value. The MCP, FTP
and SFTP registrations do the same, and `AddCoreCredentialReader()` adds it on its own. Without a reader of your own,
nothing changes.

### Supply a credential from somewhere else

Implement `ICredentialReader` and register it. It is used whether you register it before or after the framework's services.

```csharp
public sealed class SecretStoreCredentialReader : ICredentialReader
{
    private readonly ISecretStore _secrets; // your own service
    private readonly DataProtectionCredentialReader _storedValues;

    public SecretStoreCredentialReader(ISecretStore secrets, IDataProtectionProvider dataProtectionProvider)
    {
        _secrets = secrets;
        _storedValues = new DataProtectionCredentialReader(dataProtectionProvider);
    }

    public async ValueTask<string> ReadAsync(CredentialContext context, CancellationToken cancellationToken = default)
    {
        // Your editor stored the name of the secret with the record:
        // record.Put(new SecretReferences { Names = { ["ApiKey"] = "orders-api" } });
        if (context.Owner is not null &&
            context.Owner.TryGet<SecretReferences>(out var references) &&
            references.Names.TryGetValue(context.Name, out var secretName))
        {
            return await _secrets.GetAsync(secretName, cancellationToken);
        }

        return await _storedValues.ReadAsync(context, cancellationToken);
    }

    public bool IsReferenceProperty(string propertyName)
        => string.Equals(propertyName, nameof(SecretReferences), StringComparison.OrdinalIgnoreCase);
}

builder.Services.AddScoped<ICredentialReader, SecretStoreCredentialReader>();
```

`CredentialContext` says which credential is read:

| Member | Holds |
| --- | --- |
| `Owner` | The record the credential belongs to, such as the `McpConnection` or the `AIToolInstance`. Keep your reference in its `Properties`. It is `null` when a caller only passes the settings |
| `Name` | The name of the credential, such as `ApiKey` or `OAuth2ClientSecret` |
| `StoredValue` | The protected value stored with the record, or `null` |
| `DataProtectionPurpose` | The purpose the stored value is protected with |

- **The reader is asked even when no value is stored.** Return `null` when there is no credential. The record is then
  treated as one without a credential, for example when an MCP connection or an SFTP source is validated.
- **Throw when a credential exists but can't be read**, such as when the secret store is down or the secret was deleted.
  Any exception will do, so the example lets those of its store through. The framework logs a warning and goes on without
  the credential, and never sends the stored value in its place. The record can still be saved. An AI deployment fails,
  unless it has no stored key and its `AuthenticationType` names another way to sign in.
- **Let `DataProtectionCredentialReader` read the stored values**, as the example does. It throws a
  `CredentialDecryptionException` for a value it can't decrypt, which may have been stored unprotected. Only then do the
  connection headers, SFTP resources and tools use the stored value as it is. File sources and FTP resources go on without
  a password, and an AI deployment fails.
- **Return `true` from `IsReferenceProperty` for the property you keep references in.** An AI deployment reads every
  property named `ApiKey`, at any depth, and would otherwise try to decrypt the name of a secret.

### Which credentials are read this way

| Record | Credentials |
| --- | --- |
| MCP (SSE) and A2A connections | `ApiKey`, `BasicPassword`, `OAuth2ClientSecret`, `OAuth2PrivateKey`, `OAuth2ClientCertificate`, `OAuth2ClientCertificatePassword` |
| AI deployments with their own connection | `ApiKey`. One nested deeper in the properties has its path as its name, such as `Fallback:ApiKey` |
| FTP file sources and MCP resources | `Password` |
| SFTP file sources and MCP resources | `Password`, `PrivateKey`, `Passphrase`, `ProxyPassword` |
| Algolia documentation tool | `ApiKey` |
| HTTP API tool | `ApiKey`, `BearerToken`, `Password`, `ClientSecret` |

The OpenAI and Azure OpenAI connection handlers, the AI data sources, and the secret parameters of a tool instance read
their stored value with Data Protection only.

The HTTP API tool keeps the OAuth 2.0 token it was issued. Remove it when a record gets another secret, because the
tool's settings look the same:

```csharp
instance.Remove<HttpApiRequestTokenState>();
```
