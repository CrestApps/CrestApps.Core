using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Documents;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.Data.EntityCore;
using CrestApps.Core.Data.EntityCore.Models;
using CrestApps.Core.Infrastructure.Indexing;
using CrestApps.Core.Infrastructure.Indexing.Models;
using CrestApps.Core.Models;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests;

public sealed class EntityCoreStoreTests
{
    [Fact]
    public async Task Generic_named_source_catalog_supports_round_trip_queries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<INamedSourceCatalog<AIProfile>>();
        var committer = scope.ServiceProvider.GetRequiredService<IStoreCommitter>();

        var profile = new AIProfile
        {
            Name = "support-agent",
            Source = "OpenAI",
            DisplayText = "Support agent",
            CreatedUtc = DateTime.UtcNow,
            ModifiedUtc = DateTime.UtcNow.AddMinutes(1),
        };

        await catalog.CreateAsync(profile, TestContext.Current.CancellationToken);
        await committer.CommitAsync(cancellationToken);

        var byId = await catalog.FindByIdAsync(profile.ItemId, TestContext.Current.CancellationToken);
        var byName = await catalog.FindByNameAsync(profile.Name, TestContext.Current.CancellationToken);
        var byComposite = await catalog.GetAsync(profile.Name, profile.Source, TestContext.Current.CancellationToken);
        var page = await catalog.PageAsync(1, 10, new QueryContext
        {
            Name = "support",
            Source = "OpenAI",
            Sorted = true,
        }, TestContext.Current.CancellationToken);

        Assert.NotNull(profile.ItemId);
        Assert.Equal(profile.ItemId, byId?.ItemId);
        Assert.Equal(profile.Name, byName?.Name);
        Assert.Equal(profile.ItemId, byComposite?.ItemId);
        Assert.Single(page.Entries);
        Assert.Equal(profile.ItemId, page.Entries.Single().ItemId);
        Assert.Equal(profile.ModifiedUtc, await scope.ServiceProvider.GetRequiredService<CrestAppsEntityDbContext>()
            .CatalogRecords
            .Where(x => x.ItemId == profile.ItemId)
            .Select(x => x.UpdatedUtc)
            .SingleAsync(cancellationToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Memory_store_user_scoped_reads_return_empty_for_missing_user(string userId)
    {
        // The memory display driver renders the current user's memory count while building the editor,
        // and does so even when there is no authenticated user. A null/empty user simply owns no
        // memories, so the user-scoped reads must return empty results instead of throwing and taking
        // down the whole editor render.
        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var memoryStore = scope.ServiceProvider.GetRequiredService<IAIMemoryStore>();

        Assert.Equal(0, await memoryStore.CountByUserAsync(userId));
        Assert.Null(await memoryStore.FindByUserAndNameAsync(userId, "favorite-language"));
        Assert.Empty(await memoryStore.GetByUserAsync(userId));
    }

    [Fact]
    public async Task Document_catalog_create_then_update_in_same_uncommitted_scope_does_not_duplicate()
    {
        // Reproduces the realtime voice bug: the whole conversation shares one DbContext that is only
        // committed between turns, and a user turn is created (on commit) and then updated (when its
        // transcript arrives) before any commit. UpdateAsync must find the pending, not-yet-persisted
        // Added record locally instead of issuing a second insert that violates the unique
        // (EntityType, ItemId) index on commit.
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var promptStore = scope.ServiceProvider.GetRequiredService<IAIChatSessionPromptStore>();
        var committer = scope.ServiceProvider.GetRequiredService<IStoreCommitter>();

        var prompt = new AIChatSessionPrompt
        {
            ItemId = UniqueId.GenerateId(),
            SessionId = "session-realtime",
            Role = Microsoft.Extensions.AI.ChatRole.User,
            Content = string.Empty,
            CreatedUtc = DateTime.UtcNow,
        };

        // Create then update the same item id with no commit in between (as the realtime runner does).
        await promptStore.CreateAsync(prompt, cancellationToken);
        prompt.Content = "Hello there";
        await promptStore.UpdateAsync(prompt, cancellationToken);

        // Previously this threw SqliteException 'UNIQUE constraint failed: CA_CatalogRecords.EntityType, CA_CatalogRecords.ItemId'.
        await committer.CommitAsync(cancellationToken);

        Assert.Equal(1, await promptStore.CountAsync("session-realtime"));
        var persisted = Assert.Single(await promptStore.GetPromptsAsync("session-realtime"));
        Assert.Equal("Hello there", persisted.Content);
    }

    [Fact]
    public async Task Chat_session_prompt_store_reads_pages_in_the_order_of_the_whole_session()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var promptStore = scope.ServiceProvider.GetRequiredService<IAIChatSessionPromptStore>();
        var committer = scope.ServiceProvider.GetRequiredService<IStoreCommitter>();
        var tie = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        // Not added in the order of their creation time, and two at the same time.
        foreach (var (id, sessionId, createdUtc) in new[]
        {
            ("newest", "session-1", tie.AddHours(1)),
            ("tie-first", "session-1", tie),
            ("other", "session-2", tie),
            ("tie-second", "session-1", tie),
            ("oldest", "session-1", tie.AddHours(-1)),
        })
        {
            await promptStore.CreateAsync(
                new AIChatSessionPrompt { ItemId = id, SessionId = sessionId, Role = Microsoft.Extensions.AI.ChatRole.User, Content = id, CreatedUtc = createdUtc },
                cancellationToken);
            await committer.CommitAsync(cancellationToken);
        }

        Assert.Equal(["oldest", "tie-first", "tie-second", "newest"], (await promptStore.GetPromptsAsync("session-1")).Select(prompt => prompt.ItemId));
        Assert.Equal(["tie-second", "newest"], await ReadAsync(null, 2));
        Assert.Equal(["tie-first"], await ReadAsync("tie-second", 1));
        Assert.Equal(["oldest", "tie-first"], await ReadAsync("tie-second", 10));
        Assert.Empty(await ReadAsync("oldest", 10));
        Assert.Empty(await ReadAsync("other", 10));
        Assert.Empty(await ReadAsync("missing", 10));

        async Task<IEnumerable<string>> ReadAsync(string beforePromptId, int count)
        {
            return (await promptStore.GetPromptsBeforeAsync("session-1", beforePromptId, count, cancellationToken)).Select(prompt => prompt.ItemId);
        }
    }

    [Fact]
    public async Task Entity_core_stores_support_specialized_queries()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var services = scope.ServiceProvider;

        var deploymentStore = services.GetRequiredService<IAIDeploymentStore>();
        var dataSourceStore = services.GetRequiredService<IAIDataSourceStore>();
        var memoryStore = services.GetRequiredService<IAIMemoryStore>();
        var documentStore = services.GetRequiredService<IAIDocumentStore>();
        var chunkStore = services.GetRequiredService<IAIDocumentChunkStore>();
        var sessionPromptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        var extractedDataStore = services.GetRequiredService<IAIChatSessionExtractedDataStore>();
        var interactionPromptStore = services.GetRequiredService<IChatInteractionPromptStore>();
        var indexProfileStore = services.GetRequiredService<ISearchIndexProfileStore>();
        var profileCatalog = services.GetRequiredService<INamedSourceCatalog<AIProfile>>();
        var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
        var committer = services.GetRequiredService<IStoreCommitter>();

        var deployment = new AIDeployment
        {
            Name = "chat-main",
            Source = "OpenAI",
            CreatedUtc = DateTime.UtcNow,
        };

        await deploymentStore.CreateAsync(deployment, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Equal(deployment.ItemId, (await deploymentStore.GetAsync(deployment.Name, deployment.Source, cancellationToken))?.ItemId);

        var dataSource = new AIDataSource
        {
            DisplayText = "Knowledge base",
            CreatedUtc = DateTime.UtcNow,
        };

        await dataSourceStore.CreateAsync(dataSource, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Single(await dataSourceStore.GetAllAsync(cancellationToken));

        var memory = new AIMemoryEntry
        {
            UserId = "user-1",
            Name = "favorite-language",
            Content = "C#",
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
        };

        await memoryStore.CreateAsync(memory, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Equal(1, await memoryStore.CountByUserAsync("user-1"));
        Assert.Equal(memory.ItemId, (await memoryStore.FindByUserAndNameAsync("user-1", "favorite-language"))?.ItemId);
        Assert.Single(await memoryStore.GetByUserAsync("user-1"));

        var document = new AIDocument
        {
            ReferenceId = "profile-1",
            ReferenceType = "profile",
            FileName = "guide.md",
            UploadedUtc = DateTime.UtcNow,
        };

        await documentStore.CreateAsync(document, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Single(await documentStore.GetDocumentsAsync("profile-1", "profile"));

        var chunk = new AIDocumentChunk
        {
            AIDocumentId = document.ItemId,
            ReferenceId = "profile-1",
            ReferenceType = "profile",
            Content = "Chunk content",
            Index = 0,
            Embedding = [0.1f, 0.2f],
        };

        await chunkStore.CreateAsync(chunk, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Single(await chunkStore.GetChunksByAIDocumentIdAsync(document.ItemId));
        Assert.Single(await chunkStore.GetChunksByReferenceAsync("profile-1", "profile"));
        await chunkStore.DeleteByDocumentIdAsync(document.ItemId);
        await committer.CommitAsync(cancellationToken);
        Assert.Empty(await chunkStore.GetChunksByAIDocumentIdAsync(document.ItemId));

        var sessionPrompt = new AIChatSessionPrompt
        {
            SessionId = "session-1",
            Role = Microsoft.Extensions.AI.ChatRole.User,
            Content = "Hello",
            CreatedUtc = DateTime.UtcNow,
        };

        await sessionPromptStore.CreateAsync(sessionPrompt, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Equal(1, await sessionPromptStore.CountAsync("session-1"));
        Assert.Single(await sessionPromptStore.GetPromptsAsync("session-1"));
        Assert.Equal(1, await sessionPromptStore.DeleteAllPromptsAsync("session-1"));
        await committer.CommitAsync(cancellationToken);

        await extractedDataStore.SaveAsync(
            new AIChatSessionExtractedDataRecord
            {
                ItemId = "session-1",
                SessionId = "session-1",
                ProfileId = "profile-1",
                SessionStartedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                Values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["customer_name"] = ["Mike Alhayek"],
                },
            },
            cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Single(await extractedDataStore.GetAsync("profile-1", null, null, cancellationToken));
        Assert.True(await extractedDataStore.DeleteAsync("session-1", cancellationToken));
        await committer.CommitAsync(cancellationToken);
        Assert.Empty(await extractedDataStore.GetAsync("profile-1", null, null, cancellationToken));

        var interactionPrompt = new ChatInteractionPrompt
        {
            ChatInteractionId = "interaction-1",
            Role = Microsoft.Extensions.AI.ChatRole.Assistant,
            Text = "Hi",
            CreatedUtc = DateTime.UtcNow,
        };

        await interactionPromptStore.CreateAsync(interactionPrompt, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Single(await interactionPromptStore.GetPromptsAsync("interaction-1"));
        Assert.Equal(1, await interactionPromptStore.DeleteAllPromptsAsync("interaction-1"));
        await committer.CommitAsync(cancellationToken);

        var indexProfile = new SearchIndexProfile
        {
            Name = "docs-index",
            DisplayText = "Docs index",
            Type = "AIDocuments",
            CreatedUtc = DateTime.UtcNow,
        };

        await indexProfileStore.CreateAsync(indexProfile, cancellationToken);
        await committer.CommitAsync(cancellationToken);
        Assert.Equal(indexProfile.ItemId, (await indexProfileStore.FindByNameAsync("docs-index", cancellationToken))?.ItemId);
        Assert.Single(await indexProfileStore.GetByTypeAsync("AIDocuments", cancellationToken));

        var profile = new AIProfile
        {
            Name = "chat-profile",
            Source = "OpenAI",
            DisplayText = "Chat profile",
            CreatedUtc = DateTime.UtcNow,
        };

        await profileCatalog.CreateAsync(profile, cancellationToken);
        await committer.CommitAsync(cancellationToken);

        var session = await sessionManager.NewAsync(profile, new NewAIChatSessionContext(), cancellationToken);
        session.Title = "Welcome";

        await sessionManager.SaveAsync(session, cancellationToken);
        await committer.CommitAsync(cancellationToken);

        var pagedSessions = await sessionManager.PageAsync(1, 10, new AIChatSessionQueryContext
        {
            ProfileId = profile.ItemId,
        }, cancellationToken);

        Assert.Equal(session.SessionId, (await sessionManager.FindByIdAsync(session.SessionId, cancellationToken))?.SessionId);
        Assert.Single(pagedSessions.Sessions);
        Assert.Equal(1, await sessionManager.DeleteAllAsync(profile.ItemId, cancellationToken));
        await committer.CommitAsync(cancellationToken);
        Assert.Null(await sessionManager.FindAsync(session.SessionId, cancellationToken));
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{"ModifiedUtc":null}""", null)]
    [InlineData("""{"modifiedutc":"2026-07-13T12:34:56.789Z"}""", "2026-07-13T12:34:56.789Z")]
    [InlineData("""{"ModifiedUtc":"2026-07-13T12:34:56Z","MODIFIEDUTC":"2026-07-14T01:02:03Z"}""", "2026-07-14T01:02:03Z")]
    public async Task Entity_core_chat_session_page_preserves_modified_utc_payload_semantics(
        string payload,
        string expectedModifiedUtc)
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var result = await AddRawSessionAndPageAsync(scope.ServiceProvider, payload, cancellationToken);

        var entry = Assert.Single(result.Sessions);
        var expected = expectedModifiedUtc is null
            ? (DateTime?)null
            : DateTime.Parse(
                expectedModifiedUtc,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind);

        Assert.Equal(expected, entry.ModifiedUtc);
    }

    [Fact]
    public async Task Entity_core_chat_session_page_handles_large_nested_payload()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var expectedModifiedUtc = new DateTime(2026, 7, 13, 12, 34, 56, DateTimeKind.Utc);
        var payload = JsonSerializer.Serialize(new AIChatSession
        {
            ModifiedUtc = expectedModifiedUtc,
            Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["Nested"] = new
                {
                    Values = Enumerable.Range(0, 64)
                        .Select(index => new
                        {
                            Index = index,
                            Text = new string((char)('a' + index % 26), 16 * 1024),
                        })
                        .ToArray(),
                },
            },
        });

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var result = await AddRawSessionAndPageAsync(scope.ServiceProvider, payload, cancellationToken);

        Assert.True(payload.Length > 1_048_576);
        Assert.Equal(expectedModifiedUtc, Assert.Single(result.Sessions).ModifiedUtc);
    }

    [Theory]
    [InlineData("{\"ModifiedUtc\":\"2026-07-13T12:34:56Z\"")]
    [InlineData("""{"ModifiedUtc":"not-a-date"}""")]
    [InlineData("""{"ModifiedUtc":"2026-07-13T12:34:56Z","CreatedUtc":"not-a-date"}""")]
    [InlineData("""{"ModifiedUtc":"2026-07-13T12:34:56Z","Documents":{}}""")]
    [InlineData("""{"ModifiedUtc":"2026-07-13T12:34:56Z","Status":"Active"}""")]
    public async Task Entity_core_chat_session_page_rejects_malformed_payloads(string payload)
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var result = await AddRawSessionAndPageAsync(scope.ServiceProvider, payload, cancellationToken);

        Assert.Throws<JsonException>(() => result.Sessions.ToArray());
    }

    [Fact]
    public async Task Entity_core_chat_session_page_supports_view_style_multiple_enumeration()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var firstModifiedUtc = new DateTime(2026, 7, 13, 12, 34, 56, DateTimeKind.Utc);
        var secondModifiedUtc = firstModifiedUtc.AddMinutes(1);

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var services = scope.ServiceProvider;
        var dbContext = services.GetRequiredService<CrestAppsEntityDbContext>();
        AddRawSession(dbContext, "session-payload-1", firstModifiedUtc, firstModifiedUtc);
        AddRawSession(dbContext, "session-payload-2", secondModifiedUtc, secondModifiedUtc);
        await dbContext.SaveChangesAsync(cancellationToken);

        var result = await services.GetRequiredService<IAIChatSessionManager>().PageAsync(
            1,
            200,
            new AIChatSessionQueryContext
            {
                ProfileId = "profile-payload",
            },
            cancellationToken);

        Assert.True(result.Sessions.Any());
        Assert.True(result.Sessions.Any());

        var entries = result.Sessions.OrderByDescending(entry => entry.CreatedUtc).ToArray();

        Assert.Equal(2, entries.Length);
        Assert.Equal(secondModifiedUtc, entries[0].ModifiedUtc);
        Assert.Equal(firstModifiedUtc, entries[1].ModifiedUtc);
    }

    [Fact]
    public async Task Entity_core_chat_session_update_replaces_large_document_payload()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var createdUtc = new DateTime(2026, 7, 13, 12, 34, 56, DateTimeKind.Utc);
        var originalPayload = JsonSerializer.Serialize(new AIChatSession
        {
            SessionId = "session-update",
            ProfileId = "profile-payload",
            Title = "Original",
            CreatedUtc = createdUtc,
            LastActivityUtc = createdUtc,
            Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["Payload"] = new string('x', 1_048_576),
            },
        });

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var services = scope.ServiceProvider;
        var dbContext = services.GetRequiredService<CrestAppsEntityDbContext>();
        AddRawSession(
            dbContext,
            "session-update",
            createdUtc,
            originalPayload);
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();

        var updatedModifiedUtc = createdUtc.AddMinutes(1);
        await services.GetRequiredService<IAIChatSessionManager>().SaveAsync(
            new AIChatSession
            {
                SessionId = "session-update",
                ProfileId = "profile-payload",
                Title = "Updated",
                CreatedUtc = createdUtc,
                ModifiedUtc = updatedModifiedUtc,
                LastActivityUtc = createdUtc,
                Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Updated"] = true,
                },
            },
            cancellationToken);

        var documentEntry = Assert.Single(dbContext.ChangeTracker.Entries<DocumentRecord>());

        Assert.True(documentEntry.Property(x => x.Content).IsModified);
        Assert.False(documentEntry.Property(x => x.Type).IsModified);

        await services.GetRequiredService<IStoreCommitter>().CommitAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();

        var stored = await services.GetRequiredService<IAIChatSessionManager>()
            .FindByIdAsync("session-update", cancellationToken);

        Assert.Equal("Updated", stored.Title);
        Assert.Equal(updatedModifiedUtc, stored.ModifiedUtc);
        Assert.True(stored.Properties.ContainsKey("Updated"));
        Assert.Equal(
            typeof(AIChatSession).FullName,
            await dbContext.Documents.Select(x => x.Type).SingleAsync(cancellationToken));
    }

    [Fact]
    public async Task Entity_core_store_committer_flushes_staged_changes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var services = scope.ServiceProvider;
        var catalog = services.GetRequiredService<INamedSourceCatalog<AIProfile>>();
        var committer = services.GetRequiredService<IStoreCommitter>();
        var dbContext = services.GetRequiredService<CrestAppsEntityDbContext>();

        var profile = new AIProfile
        {
            Name = "staged-profile",
            Source = "OpenAI",
            DisplayText = "Staged profile",
            CreatedUtc = DateTime.UtcNow,
        };

        await catalog.CreateAsync(profile, cancellationToken);

        Assert.True(dbContext.ChangeTracker.HasChanges());

        await committer.CommitAsync(cancellationToken);

        Assert.NotNull(await catalog.FindByNameAsync(profile.Name, cancellationToken));
    }

    [Fact]
    public async Task Initialize_entity_core_schema_async_adds_missing_tables_to_existing_database()
    {
        using var database = new TemporarySqliteDatabase();

        await using (var connection = new SqliteConnection(database.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE "CA_CatalogRecords" (
                    "EntityType" TEXT NOT NULL,
                    "ItemId" TEXT NOT NULL,
                    "Payload" TEXT NOT NULL,
                    CONSTRAINT "PK_CA_CatalogRecords" PRIMARY KEY ("EntityType", "ItemId")
                );
                CREATE TABLE "CA_AIChatSessions" (
                    "SessionId" TEXT NOT NULL,
                    "Payload" TEXT NOT NULL,
                    CONSTRAINT "PK_CA_AIChatSessions" PRIMARY KEY ("SessionId")
                );
                """;

            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var services = CreateEntityCoreServices(database.ConnectionString);

        await using (var provider = services.BuildServiceProvider())
        {
            await provider.InitializeEntityCoreSchemaAsync();

            await using var verificationConnection = new SqliteConnection(database.ConnectionString);
            await verificationConnection.OpenAsync(TestContext.Current.CancellationToken);

            var query = verificationConnection.CreateCommand();
            query.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";

            await using var reader = await query.ExecuteReaderAsync(TestContext.Current.CancellationToken);

            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                tableNames.Add(reader.GetString(0));
            }
        }

        Assert.Contains("CA_Documents", tableNames);
        Assert.Contains("CA_AIChatSessionEvents", tableNames);
        Assert.Contains("CA_AICompletionUsage", tableNames);
        Assert.Contains("CA_AIChatSessionExtractedData", tableNames);
    }

    [Fact]
    public async Task Initialize_entity_core_schema_async_migrates_legacy_tables_to_document_schema()
    {
        using var database = new TemporarySqliteDatabase();

        await using (var connection = new SqliteConnection(database.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE "CA_CatalogRecords" (
                    "EntityType" TEXT NOT NULL,
                    "ItemId" TEXT NOT NULL,
                    "Payload" TEXT NOT NULL,
                    "Name" TEXT NULL,
                    "DisplayText" TEXT NULL,
                    "Source" TEXT NULL,
                    "SessionId" TEXT NULL,
                    "ChatInteractionId" TEXT NULL,
                    "ReferenceId" TEXT NULL,
                    "ReferenceType" TEXT NULL,
                    "AIDocumentId" TEXT NULL,
                    "UserId" TEXT NULL,
                    "Type" TEXT NULL,
                    "CreatedUtc" TEXT NULL,
                    "UpdatedUtc" TEXT NULL,
                    CONSTRAINT "PK_CA_CatalogRecords" PRIMARY KEY ("EntityType", "ItemId")
                );
                CREATE TABLE "CA_AIChatSessions" (
                    "SessionId" TEXT NOT NULL,
                    "Payload" TEXT NOT NULL,
                    "Title" TEXT NULL,
                    "ProfileId" TEXT NULL,
                    "ProfileName" TEXT NULL,
                    "UserId" TEXT NULL,
                    "CreatedUtc" TEXT NULL,
                    CONSTRAINT "PK_CA_AIChatSessions" PRIMARY KEY ("SessionId")
                );
                INSERT INTO "CA_CatalogRecords" ("EntityType","ItemId","Payload","Name","Type")
                VALUES ('CrestApps.Core.AI.Profiles.AIProfile','item1','{"Name":"test-profile"}','test-profile','Chat');
                INSERT INTO "CA_AIChatSessions" ("SessionId","Payload","Title","ProfileId")
                VALUES ('sess1','{"Title":"Hello"}','Hello','prof1');
                """;

            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var services = CreateEntityCoreServices(database.ConnectionString);

        await using (var provider = services.BuildServiceProvider())
        {
            await provider.InitializeEntityCoreSchemaAsync();

            await using var verificationConnection = new SqliteConnection(database.ConnectionString);
            await verificationConnection.OpenAsync(TestContext.Current.CancellationToken);

            var hasDocuments = false;
            var catalogHasDocumentId = false;
            var catalogHasNoPayload = true;
            var sessionHasDocumentId = false;
            var documentCount = 0L;

            var tableQuery = verificationConnection.CreateCommand();
            tableQuery.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='CA_Documents';";
            hasDocuments = Convert.ToInt64(await tableQuery.ExecuteScalarAsync(TestContext.Current.CancellationToken)) == 1;

            var catalogColQuery = verificationConnection.CreateCommand();
            catalogColQuery.CommandText = "PRAGMA table_info('CA_CatalogRecords');";

            await using (var colReader = await catalogColQuery.ExecuteReaderAsync(TestContext.Current.CancellationToken))
            {
                while (await colReader.ReadAsync(TestContext.Current.CancellationToken))
                {
                    var columnName = colReader.GetString(1);

                    if (columnName == "DocumentId")
                    {
                        catalogHasDocumentId = true;
                    }

                    if (columnName == "Payload")
                    {
                        catalogHasNoPayload = false;
                    }
                }
            }

            var sessionColQuery = verificationConnection.CreateCommand();
            sessionColQuery.CommandText = "PRAGMA table_info('CA_AIChatSessions');";

            await using (var colReader = await sessionColQuery.ExecuteReaderAsync(TestContext.Current.CancellationToken))
            {
                while (await colReader.ReadAsync(TestContext.Current.CancellationToken))
                {
                    if (colReader.GetString(1) == "DocumentId")
                    {
                        sessionHasDocumentId = true;
                    }
                }
            }

            var docCountQuery = verificationConnection.CreateCommand();
            docCountQuery.CommandText = "SELECT COUNT(*) FROM CA_Documents;";
            documentCount = Convert.ToInt64(await docCountQuery.ExecuteScalarAsync(TestContext.Current.CancellationToken));

            Assert.True(hasDocuments, "CA_Documents table should exist after migration.");
            Assert.True(catalogHasDocumentId, "CA_CatalogRecords should have DocumentId column.");
            Assert.True(catalogHasNoPayload, "CA_CatalogRecords should not have Payload column after migration.");
            Assert.True(sessionHasDocumentId, "CA_AIChatSessions should have DocumentId column.");
            Assert.Equal(2, documentCount);
        }
    }

    [Fact]
    public async Task Entity_core_ai_profile_store_reads_legacy_profiles_with_missing_type_column()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var services = scope.ServiceProvider;
        var profileCatalog = services.GetRequiredService<INamedSourceCatalog<AIProfile>>();
        var profileStore = services.GetRequiredService<IAIProfileStore>();
        var committer = services.GetRequiredService<IStoreCommitter>();
        var dbContext = services.GetRequiredService<CrestAppsEntityDbContext>();

        var profile = new AIProfile
        {
            Name = "legacy-chat-profile",
            DisplayText = "Legacy chat profile",
            Type = AIProfileType.Chat,
            CreatedUtc = DateTime.UtcNow,
        };

        await profileCatalog.CreateAsync(profile, cancellationToken);
        await committer.CommitAsync(cancellationToken);

        _ = await dbContext.Database.ExecuteSqlRawAsync(
            "UPDATE CA_CatalogRecords SET Type = NULL WHERE EntityType = {0} AND ItemId = {1}",
            typeof(AIProfile).FullName!,
            profile.ItemId);

        var profiles = await profileStore.GetByTypeAsync(AIProfileType.Chat, cancellationToken);

        Assert.Contains(profiles, item => item.ItemId == profile.ItemId);
    }

    [Fact]
    public async Task Entity_core_search_index_profile_store_reads_legacy_embedding_deployment_id_payload()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var services = scope.ServiceProvider;
        var indexProfileStore = services.GetRequiredService<ISearchIndexProfileStore>();
        var committer = services.GetRequiredService<IStoreCommitter>();
        var dbContext = services.GetRequiredService<CrestAppsEntityDbContext>();

        var indexProfile = new SearchIndexProfile
        {
            Name = "legacy-docs-index",
            DisplayText = "Legacy docs index",
            IndexName = "legacy-docs-index",
            ProviderName = "Elasticsearch",
            Type = IndexProfileTypes.AIDocuments,
            EmbeddingDeploymentName = "legacy-embedding-id",
            CreatedUtc = DateTime.UtcNow,
        };

        await indexProfileStore.CreateAsync(indexProfile, cancellationToken);
        await committer.CommitAsync(cancellationToken);

        _ = await dbContext.Database.ExecuteSqlRawAsync(
            """
            UPDATE CA_Documents
            SET Content = REPLACE(Content, '"EmbeddingDeploymentName":"legacy-embedding-id"', '"EmbeddingDeploymentId":"legacy-embedding-id"')
            WHERE Id = (SELECT DocumentId FROM CA_CatalogRecords WHERE EntityType = {0} AND ItemId = {1})
            """,
            typeof(SearchIndexProfile).FullName!,
            indexProfile.ItemId);

        var storedProfile = await indexProfileStore.FindByNameAsync(indexProfile.Name, cancellationToken);

        Assert.NotNull(storedProfile);
        Assert.Equal("legacy-embedding-id", storedProfile.EmbeddingDeploymentName);
    }

    [Fact]
    public async Task EnforceNamedSourceUniqueness_RejectsDuplicateNameAndSourceWithinEntityType()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync(options => options.EnforceNamedSourceUniqueness = true);
        using var scope = harness.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CrestAppsEntityDbContext>();

        dbContext.CatalogRecords.Add(new CrestApps.Core.Data.EntityCore.Models.CatalogRecord
        {
            EntityType = "TestEntity",
            ItemId = Guid.NewGuid().ToString("N"),
            Name = "duplicate",
            Source = "OpenAI",
            Document = new CrestApps.Core.Data.EntityCore.Models.DocumentRecord
            {
                Type = "TestEntity",
                Content = "{}",
            },
        });
        dbContext.CatalogRecords.Add(new CrestApps.Core.Data.EntityCore.Models.CatalogRecord
        {
            EntityType = "TestEntity",
            ItemId = Guid.NewGuid().ToString("N"),
            Name = "duplicate",
            Source = "OpenAI",
            Document = new CrestApps.Core.Data.EntityCore.Models.DocumentRecord
            {
                Type = "TestEntity",
                Content = "{}",
            },
        });

        await Assert.ThrowsAsync<DbUpdateException>(async () => await dbContext.SaveChangesAsync(cancellationToken));
    }

    [Fact]
    public async Task EnforceNamedSourceUniqueness_DefaultsToFalseAndAllowsDuplicates()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CrestAppsEntityDbContext>();

        dbContext.CatalogRecords.Add(new CrestApps.Core.Data.EntityCore.Models.CatalogRecord
        {
            EntityType = "TestEntity",
            ItemId = Guid.NewGuid().ToString("N"),
            Name = "shared",
            Source = "OpenAI",
            Document = new CrestApps.Core.Data.EntityCore.Models.DocumentRecord
            {
                Type = "TestEntity",
                Content = "{}",
            },
        });
        dbContext.CatalogRecords.Add(new CrestApps.Core.Data.EntityCore.Models.CatalogRecord
        {
            EntityType = "TestEntity",
            ItemId = Guid.NewGuid().ToString("N"),
            Name = "shared",
            Source = "OpenAI",
            Document = new CrestApps.Core.Data.EntityCore.Models.DocumentRecord
            {
                Type = "TestEntity",
                Content = "{}",
            },
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    [Fact]
    public async Task Profile_version_store_numbers_and_pages_a_profiles_history()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAIProfileVersionStore>();
        var committer = scope.ServiceProvider.GetRequiredService<IStoreCommitter>();
        var savedUtc = new DateTime(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

        for (var version = 1; version <= 3; version++)
        {
            await store.SaveAsync(new AIProfileVersion
            {
                ItemId = $"version-{version}",
                ProfileId = "profile-1",
                Version = version,
                CreatedUtc = savedUtc.AddMinutes(version),
                Snapshot = new AIProfile { ItemId = "profile-1", DisplayText = $"Support v{version}" },
            }, cancellationToken);
        }

        await store.SaveAsync(new AIProfileVersion { ItemId = "other", ProfileId = "profile-2", Version = 9, CreatedUtc = savedUtc }, cancellationToken);
        await committer.CommitAsync(cancellationToken);

        var (versions, count) = await store.PageAsync("profile-1", 1, 2, cancellationToken);

        Assert.Equal(3, await store.GetLatestVersionAsync("profile-1", cancellationToken));
        Assert.Equal(0, await store.GetLatestVersionAsync("missing", cancellationToken));
        Assert.Equal(3, count);
        Assert.Equal([3, 2], versions.Select(version => version.Version));
        Assert.Equal("Support v2", (await store.FindByIdAsync("version-2", cancellationToken)).Snapshot.DisplayText);
        Assert.Null(await store.FindByIdAsync("missing", cancellationToken));
    }

    [Fact]
    public async Task Chat_session_store_lists_by_last_activity_and_deletes_any_session_with_its_prompts()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var harness = await EntityCoreTestHarness.CreateAsync();
        using var scope = harness.Services.CreateScope();
        var sessionStore = scope.ServiceProvider.GetRequiredService<IAIChatSessionStore>();
        var promptStore = scope.ServiceProvider.GetRequiredService<IAIChatSessionPromptStore>();
        var committer = scope.ServiceProvider.GetRequiredService<IStoreCommitter>();
        var startUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var day = 1; day <= 4; day++)
        {
            await sessionStore.SaveAsync(new AIChatSession
            {
                SessionId = $"session-{day}",
                ProfileId = "profile-1",
                UserId = "someone-else",
                CreatedUtc = startUtc,
                LastActivityUtc = startUtc.AddDays(day),
            }, cancellationToken);
        }

        await promptStore.CreateAsync(new AIChatSessionPrompt { SessionId = "session-2", Content = "Hello", CreatedUtc = startUtc }, cancellationToken);
        await committer.CommitAsync(cancellationToken);

        var afterFirst = await sessionStore.ListByLastActivityAsync("profile-1", startUtc.AddDays(1), startUtc.AddDays(4), 10, cancellationToken);
        var oldest = await sessionStore.ListByLastActivityAsync("profile-1", null, startUtc.AddDays(10), 1, cancellationToken);

        Assert.Equal(["session-2", "session-3"], afterFirst.Select(session => session.SessionId));
        Assert.Equal("session-1", Assert.Single(oldest).SessionId);

        Assert.True(await sessionStore.DeleteAsync("session-2", cancellationToken));
        Assert.False(await sessionStore.DeleteAsync("missing", cancellationToken));
        await committer.CommitAsync(cancellationToken);

        Assert.Null(await sessionStore.FindByIdAsync("session-2", cancellationToken));
        Assert.Equal(0, await promptStore.CountAsync("session-2"));
        Assert.NotNull(await sessionStore.FindByIdAsync("session-3", cancellationToken));
    }

    private static async Task<AIChatSessionResult> AddRawSessionAndPageAsync(
        IServiceProvider services,
        string payload,
        CancellationToken cancellationToken)
    {
        var dbContext = services.GetRequiredService<CrestAppsEntityDbContext>();
        AddRawSession(
            dbContext,
            "session-payload",
            new DateTime(2026, 7, 13, 12, 34, 56, DateTimeKind.Utc),
            payload);
        await dbContext.SaveChangesAsync(cancellationToken);

        return await services.GetRequiredService<IAIChatSessionManager>().PageAsync(
            1,
            10,
            new AIChatSessionQueryContext
            {
                ProfileId = "profile-payload",
            },
            cancellationToken);
    }

    private static void AddRawSession(
        CrestAppsEntityDbContext dbContext,
        string sessionId,
        DateTime createdUtc,
        DateTime? modifiedUtc)
    {
        AddRawSession(
            dbContext,
            sessionId,
            createdUtc,
            JsonSerializer.Serialize(new AIChatSession
            {
                ModifiedUtc = modifiedUtc,
            }));
    }

    private static void AddRawSession(
        CrestAppsEntityDbContext dbContext,
        string sessionId,
        DateTime createdUtc,
        string payload)
    {
        dbContext.AIChatSessionRecords.Add(new AIChatSessionRecord
        {
            Document = new DocumentRecord
            {
                Type = typeof(AIChatSession).FullName!,
                Content = payload,
            },
            SessionId = sessionId,
            ProfileId = "profile-payload",
            Title = sessionId,
            Status = ChatSessionStatus.Active,
            CreatedUtc = createdUtc,
            LastActivityUtc = createdUtc,
        });
    }

    /// <summary>
    /// A usage record is written through a context of its own: the caller's context gets no pending change, the record is
    /// kept when the caller's work is not committed, and parallel AI calls that share a scope can record at the same time.
    /// </summary>
    [Fact]
    public async Task AICompletionUsageStore_SaveAsync_WritesOutsideTheCallersContext()
    {
        await using var harness = await EntityCoreTestHarness.CreateAsync();
        var createdUtc = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

        await using (var scope = harness.Services.CreateAsyncScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<CrestAppsEntityDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<IAICompletionUsageStore>();

            await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
                Task.Run(() => store.SaveAsync(new AICompletionUsageRecord { ResponseId = $"usage-{index}", CreatedUtc = createdUtc }, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));

            Assert.False(dbContext.ChangeTracker.HasChanges());

            // The scope ends without a commit.
        }

        await using var readScope = harness.Services.CreateAsyncScope();
        var records = await readScope.ServiceProvider.GetRequiredService<IAICompletionUsageStore>().GetAsync(null, null, TestContext.Current.CancellationToken);

        Assert.Equal(
            Enumerable.Range(0, 8).Select(index => $"usage-{index}").Order(),
            records.Select(record => record.ResponseId).Order());
    }

    private sealed class EntityCoreTestHarness : IAsyncDisposable
    {
        private readonly TemporarySqliteDatabase _database;

        private EntityCoreTestHarness(
            TemporarySqliteDatabase database,
            ServiceProvider services)
        {
            _database = database;
            Services = services;
        }

        public ServiceProvider Services { get; }

        public static async Task<EntityCoreTestHarness> CreateAsync(Action<EntityCoreDataStoreOptions> configureStore = null)
        {
            var database = new TemporarySqliteDatabase();
            var services = CreateEntityCoreServices(database.ConnectionString, configureStore);

            var provider = services.BuildServiceProvider();
            await provider.InitializeEntityCoreSchemaAsync();

            return new EntityCoreTestHarness(database, provider);
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            _database.Dispose();
        }
    }

    private static ServiceCollection CreateEntityCoreServices(
        string connectionString,
        Action<EntityCoreDataStoreOptions> configureStore = null)
    {
        var services = new ServiceCollection();

        services.AddHttpContextAccessor();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddCoreAIServices();
        services.AddCoreEntityCoreDataStore(options => options.UseSqlite(connectionString), store =>
        {
            store.TablePrefix = "CA_";
            configureStore?.Invoke(store);
        });
        services.AddEntityCoreStores();
        services.AddCoreAIProfileVersionStoresEntityCore();

        return services;
    }
}
