// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.Operations;

internal sealed record AdminOperationChangeContext
{
    public bool IsCreate { get; init; }

    public IReadOnlyDictionary<string, string?>? CurrentValues { get; init; }

    public IReadOnlyDictionary<string, string?>? ProposedSnapshotValues { get; init; }

    public bool CurrentValuesUnavailable { get; init; }
}

internal sealed record AdminOperationChangeComparisonRequest
{
    public required IOperationDescriptor Descriptor { get; init; }

    public required OperationRequest Request { get; init; }

    public required AdminOperationChangeContext Context { get; init; }

    public required Func<string, string?, WorkflowSchemaDefinition?, string> FormatValue { get; init; }
}

internal static class AdminOperationChangeComparison
{
    public const string CreateHeader = "Current value: none (creates a new resource).";
    public const string UnavailableHeader = "Current value: changed or unavailable since proposal (previous value is not shown as current).";
    public const string NoChangesLine = "No setting values change.";

    public static IReadOnlyList<string> BuildLines(AdminOperationChangeComparisonRequest input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var ordered = input.Request.Parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal).ToArray();
        if (input.Context.IsCreate)
        {
            return BuildCreateLines(input, ordered);
        }

        if (input.Context.CurrentValuesUnavailable || input.Context.CurrentValues is null)
        {
            return BuildUnavailableLines(input, ordered);
        }

        return BuildUpdateLines(input, ordered);
    }

    private static List<string> BuildCreateLines(
        AdminOperationChangeComparisonRequest input,
        KeyValuePair<string, string?>[] ordered)
    {
        var lines = new List<string>(ordered.Length + 1) { CreateHeader };
        foreach (var parameter in ordered)
        {
            var schema = SchemaFor(input.Descriptor, parameter.Key);
            lines.Add($"{AdminOperationReview.DisplayText(parameter.Key)}: (no current value) -> new {input.FormatValue(parameter.Key, parameter.Value, schema)}");
        }

        return lines;
    }

    private static List<string> BuildUnavailableLines(
        AdminOperationChangeComparisonRequest input,
        KeyValuePair<string, string?>[] ordered)
    {
        var lines = new List<string>(ordered.Length + 1) { UnavailableHeader };
        foreach (var parameter in ordered)
        {
            var schema = SchemaFor(input.Descriptor, parameter.Key);
            lines.Add($"{AdminOperationReview.DisplayText(parameter.Key)}: current unavailable -> new {input.FormatValue(parameter.Key, parameter.Value, schema)}");
        }

        return lines;
    }

    private static List<string> BuildUpdateLines(
        AdminOperationChangeComparisonRequest input,
        KeyValuePair<string, string?>[] ordered)
    {
        var current = input.Context.CurrentValues!;
        var lines = new List<string>();
        foreach (var parameter in ordered)
        {
            var line = BuildUpdateLine(input, current, parameter);
            if (line is not null)
            {
                lines.Add(line);
            }
        }

        if (lines.Count == 0)
        {
            lines.Add(NoChangesLine);
        }

        return lines;
    }

    private static string? BuildUpdateLine(
        AdminOperationChangeComparisonRequest input,
        IReadOnlyDictionary<string, string?> current,
        KeyValuePair<string, string?> parameter)
    {
        var schema = SchemaFor(input.Descriptor, parameter.Key);
        var hasCurrent = current.TryGetValue(parameter.Key, out var currentValue);
        var formattedNew = input.FormatValue(parameter.Key, parameter.Value, schema);
        var formattedCurrent = hasCurrent
            ? input.FormatValue(parameter.Key, currentValue, schema)
            : "(none)";

        var snapshotChanged = input.Context.ProposedSnapshotValues is { } snapshot
            && (hasCurrent
                ? HasSnapshotDriftForPresentCurrent(snapshot, parameter.Key, currentValue)
                : HasSnapshotDriftForMissingCurrent(snapshot, parameter.Key));
        if (snapshotChanged)
        {
            return $"{AdminOperationReview.DisplayText(parameter.Key)}: changed since proposal (now {formattedCurrent}) -> new {formattedNew}";
        }

        if (hasCurrent && ValuesEqual(currentValue, parameter.Value))
        {
            return null;
        }

        return $"{AdminOperationReview.DisplayText(parameter.Key)}: current {formattedCurrent} -> new {formattedNew}";
    }

    private static bool HasSnapshotDriftForMissingCurrent(IReadOnlyDictionary<string, string?> snapshot, string key)
        => snapshot.ContainsKey(key);

    private static bool HasSnapshotDriftForPresentCurrent(
        IReadOnlyDictionary<string, string?> snapshot,
        string key,
        string? currentValue)
        => !snapshot.TryGetValue(key, out var snapshotValue) || !ValuesEqual(snapshotValue, currentValue);

    private static WorkflowSchemaDefinition? SchemaFor(IOperationDescriptor descriptor, string name)
        => descriptor.InputSchema.FirstOrDefault(input => string.Equals(input.Name, name, StringComparison.Ordinal))?.Schema;

    internal static bool ValuesEqual(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        using var leftDoc = TryParseJson(left);
        using var rightDoc = TryParseJson(right);
        return leftDoc is not null
            && rightDoc is not null
            && JsonElement.DeepEquals(leftDoc.RootElement, rightDoc.RootElement);
    }

    private static JsonDocument? TryParseJson(string value)
    {
        try
        {
            return JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
