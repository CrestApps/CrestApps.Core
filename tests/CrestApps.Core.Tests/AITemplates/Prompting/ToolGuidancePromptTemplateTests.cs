using CrestApps.Core.Templates.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.AITemplates.Prompting;

/// <summary>
/// The built-in prompts that tell the model to call a tool name it only when the caller is offered it: a template
/// rendered without the tool never asks for an empty tool name.
/// </summary>
public sealed class ToolGuidancePromptTemplateTests
{
    [Fact]
    public async Task MemoryAvailability_WithoutOfferedTools_AsksForNoTool()
    {
        var rendered = await RenderAsync("memory-availability.md", new Dictionary<string, object>
        {
            ["tools"] = Array.Empty<object>(),
        });

        Assert.DoesNotContain("``", rendered);
        Assert.DoesNotContain("MUST call", rendered);
        Assert.DoesNotContain("Available memory tools", rendered);
    }

    [Fact]
    public async Task MemoryAvailability_WithOnlySearch_NamesOnlySearch()
    {
        var rendered = await RenderAsync("memory-availability.md", new Dictionary<string, object>
        {
            ["searchToolName"] = "searchUserMemories",
        });

        Assert.Contains("`searchUserMemories`", rendered);
        Assert.DoesNotContain("``", rendered);
    }

    [Theory]
    [InlineData("rag-tool-search-strict.md")]
    [InlineData("rag-tool-search-relaxed.md")]
    [InlineData("rag-scope-no-refs-tools-enabled.md")]
    public async Task RagTemplates_WithoutSearchTools_DoNotTellTheModelToCallThem(string fileName)
    {
        var rendered = await RenderAsync(fileName, new Dictionary<string, object>
        {
            ["searchToolNames"] = Array.Empty<string>(),
        });

        Assert.DoesNotContain("MUST call", rendered);
    }

    [Fact]
    public async Task RagStrict_WithSearchTools_NamesThem()
    {
        var rendered = await RenderAsync("rag-tool-search-strict.md", new Dictionary<string, object>
        {
            ["searchToolNames"] = new[] { "searchDataSources" },
        });

        Assert.Contains("`searchDataSources`", rendered);
        Assert.Contains("MUST call", rendered);
    }

    private static async Task<string> RenderAsync(string fileName, IDictionary<string, object> arguments)
    {
        var content = await File.ReadAllTextAsync(Path.Combine(FindPromptsDirectory(), fileName), TestContext.Current.CancellationToken);

        // The front matter is metadata, not part of the prompt.
        if (content.StartsWith("---", StringComparison.Ordinal))
        {
            var end = content.IndexOf("\n---", 3, StringComparison.Ordinal);
            content = content[(content.IndexOf('\n', end + 1) + 1)..];
        }

        var engine = new FluidTemplateEngine(
            new ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new Fluid.TemplateOptionsBuilder()),
            NullLogger<FluidTemplateEngine>.Instance);

        return await engine.RenderAsync(content, arguments, TestContext.Current.CancellationToken);
    }

    private static string FindPromptsDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Primitives", "CrestApps.Core.AI", "Templates", "Prompts");

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("The built-in prompt templates were not found.");
    }
}
