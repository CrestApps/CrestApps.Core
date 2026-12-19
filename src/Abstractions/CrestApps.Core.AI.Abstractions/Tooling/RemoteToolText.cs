namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Keeps text a remote server wrote, such as the description of an MCP tool or of an A2A agent's skill, from taking over
/// a prompt: it is cut to a length and, where it is put among instructions, marked as data from the remote server.
/// </summary>
public static class RemoteToolText
{
    /// <summary>
    /// The most characters of a remote description that reach a model.
    /// </summary>
    public const int MaxDescriptionLength = 1024;

    /// <summary>
    /// Cuts a remote description to <see cref="MaxDescriptionLength"/> characters.
    /// </summary>
    /// <param name="text">The description, or <see langword="null"/>.</param>
    /// <returns>The description, cut when it is longer, or <see langword="null"/>.</returns>
    public static string Limit(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= MaxDescriptionLength)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, MaxDescriptionLength - 1), "…");
    }

    /// <summary>
    /// Cuts a remote description and marks it as untrusted data from the remote server, for a prompt that lists it among
    /// instructions. Line breaks are folded so the description cannot start lines of its own.
    /// </summary>
    /// <param name="text">The description.</param>
    /// <returns>The marked description, or <see langword="null"/> when there is none.</returns>
    /// <summary>
    /// The longest remote name or URI put in a prompt, in characters.
    /// </summary>
    public const int MaxNameLength = 256;

    /// <summary>
    /// Cuts a name or URI a remote server gives to <see cref="MaxNameLength"/> characters and puts it on one line, so it
    /// cannot carry a paragraph of instructions into a prompt.
    /// </summary>
    /// <param name="name">The name or URI.</param>
    /// <returns>The cut name, or the value itself when it is <see langword="null"/> or empty.</returns>
    public static string LimitName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var cut = name.Length <= MaxNameLength ? name : string.Concat(name.AsSpan(0, MaxNameLength - 1), "…");

        return cut.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
    }

    public static string MarkUntrusted(string text)
    {
        var limited = Limit(text);

        if (string.IsNullOrWhiteSpace(limited))
        {
            return null;
        }

        var folded = limited.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

        return $"[untrusted description from the remote server: {folded}]";
    }
}
