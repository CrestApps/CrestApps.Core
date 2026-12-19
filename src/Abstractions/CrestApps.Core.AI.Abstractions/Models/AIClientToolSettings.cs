namespace CrestApps.Core.AI.Models;

/// <summary>
/// Whether a profile (in its settings) or a chat interaction (in its properties) takes the tools an AG-UI client
/// declares and runs itself. Off by default: a client's own tools are offered to the model only where this is on.
/// </summary>
public sealed class AIClientToolSettings
{
    /// <summary>
    /// Gets or sets a value indicating whether the tools an AG-UI client declares are offered to the model.
    /// </summary>
    public bool AllowClientTools { get; set; }
}
