namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Checks the access rule stored on a tool, connection or agent before it is saved, so no save path (editors,
/// recipes, deployments, APIs) can store a rule the framework would read differently from what the editor showed.
/// </summary>
public static class AIToolAccessValidation
{
    /// <summary>
    /// Checks who may call.
    /// </summary>
    /// <param name="settings">The rule.</param>
    /// <param name="kind">The kind the rule applies to, which decides whether anyone may call.</param>
    /// <returns>The problems: the member each one is about, and a message in English for the localizer.</returns>
    public static IReadOnlyList<(string Member, string Message)> Validate(AIToolCallerSettings settings, AIToolKind kind)
    {
        var errors = new List<(string Member, string Message)>();

        if (settings is null)
        {
            return errors;
        }

        if (!Enum.IsDefined(settings.Callers))
        {
            errors.Add((nameof(AIToolCallerSettings.Callers), "Choose who may call the tool."));

            return errors;
        }

        if (settings.Callers == AIToolCallers.Permissions && settings.GetPermissionNames().Count == 0)
        {
            errors.Add((nameof(AIToolCallerSettings.Permissions), "Choose at least one permission that lets a caller call the tool."));
        }

        if (settings.Callers == AIToolCallers.Anyone && kind is AIToolKind.Destructive or AIToolKind.Security)
        {
            errors.Add((nameof(AIToolCallerSettings.Callers), "A tool that destroys data or changes security settings cannot be open to anyone. Choose signed-in users or a permission."));
        }

        return errors;
    }

    /// <summary>
    /// Checks the rule of a connection, or of one of its tools.
    /// </summary>
    /// <param name="settings">The rule.</param>
    /// <returns>The problems: the member each one is about, and a message in English for the localizer.</returns>
    public static IReadOnlyList<(string Member, string Message)> Validate(AIToolConnectionAccessSettings settings)
        => ValidateConnectionRule(settings, AIToolKind.External);

    /// <summary>
    /// Checks the rule of one tool of a connection, whose kind, when the tool names none, is the connection's.
    /// </summary>
    /// <param name="settings">The rule of the tool.</param>
    /// <param name="connection">The rule of the connection the tool belongs to.</param>
    /// <returns>The problems: the member each one is about, and a message in English for the localizer.</returns>
    public static IReadOnlyList<(string Member, string Message)> ValidateTool(AIToolConnectionAccessSettings settings, AIToolConnectionAccessSettings connection)
        => ValidateConnectionRule(settings, GetKind(connection, AIToolKind.External));

    private static IReadOnlyList<(string Member, string Message)> ValidateConnectionRule(AIToolConnectionAccessSettings settings, AIToolKind inheritedKind)
    {
        if (settings is null)
        {
            return [];
        }

        if (!Enum.IsDefined(settings.Kind))
        {
            return [(nameof(AIToolConnectionAccessSettings.Kind), "Choose what the tool does.")];
        }

        return Validate((AIToolCallerSettings)settings, GetKind(settings, inheritedKind));
    }

    private static AIToolKind GetKind(AIToolConnectionAccessSettings settings, AIToolKind inheritedKind)
        => settings is null || settings.Kind == AIToolKind.Unspecified || !Enum.IsDefined(settings.Kind)
            ? inheritedKind
            : settings.Kind;
}
