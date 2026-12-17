using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Gives a tool the record its <see cref="IAIToolAccessPolicy"/> authorized the caller for, so the tool acts on the
/// record that was checked and does not load it a second time.
/// </summary>
public static class AIToolAuthorizedRecordExtensions
{
    private static readonly object _recordKey = new();

    /// <summary>
    /// Gets the record the caller was authorized for.
    /// </summary>
    /// <typeparam name="TRecord">The type of the record.</typeparam>
    /// <param name="arguments">The arguments the tool was invoked with.</param>
    /// <returns>The record.</returns>
    /// <exception cref="InvalidOperationException">
    /// The call carries no such record: the policy did not pass one on, or the tool was called without its check.
    /// </exception>
    public static TRecord GetAuthorizedRecord<TRecord>(this AIFunctionArguments arguments)
        where TRecord : class
    {
        if (arguments.TryGetAuthorizedRecord<TRecord>(out var record))
        {
            return record;
        }

        throw new InvalidOperationException(
            $"The tool call carries no authorized record of type '{typeof(TRecord).Name}'. The tool's access policy must pass the record to '{nameof(AIToolAccessDecision)}.{nameof(AIToolAccessDecision.Allow)}', and the tool must be resolved from its registration.");
    }

    /// <summary>
    /// Gets the record the caller was authorized for, when the policy passed one on.
    /// </summary>
    /// <typeparam name="TRecord">The type of the record.</typeparam>
    /// <param name="arguments">The arguments the tool was invoked with.</param>
    /// <param name="record">The record, or <see langword="null"/> when there is none of that type.</param>
    /// <returns><see langword="true"/> when there is a record of that type.</returns>
    public static bool TryGetAuthorizedRecord<TRecord>(this AIFunctionArguments arguments, out TRecord record)
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(arguments);

        record = arguments.Context is { } context && context.TryGetValue(_recordKey, out var value)
            ? value as TRecord
            : null;

        return record is not null;
    }

    /// <summary>
    /// Replaces the record of the call. The rest of <see cref="AIFunctionArguments.Context"/>, such as the id of the
    /// tool call, is kept.
    /// </summary>
    /// <param name="arguments">The arguments the tool is invoked with.</param>
    /// <param name="record">The record, or <see langword="null"/> to remove the one an earlier check left.</param>
    internal static void SetAuthorizedRecord(this AIFunctionArguments arguments, object record)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (record is null)
        {
            if (arguments.Context is { } existing && existing.ContainsKey(_recordKey))
            {
                existing.Remove(_recordKey);
            }

            return;
        }

        if (arguments.Context is null)
        {
            arguments.Context = new Dictionary<object, object>();
        }
        else if (arguments.Context.IsReadOnly)
        {
            arguments.Context = new Dictionary<object, object>(arguments.Context);
        }

        arguments.Context[_recordKey] = record;
    }
}
