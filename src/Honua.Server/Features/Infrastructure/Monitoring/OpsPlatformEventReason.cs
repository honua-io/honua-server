// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Logging;

namespace Honua.Infrastructure.Monitoring;

// The reason a platform event gives for what happened, made safe to show to an operator or an agent.
internal static class OpsPlatformEventReason
{
    internal const int MaxLength = 500;

    internal static string Read(JsonElement detail)
    {
        var state = detail.TryGetProperty("state", out var value) ? value : default;
        string[] facts =
        [
            Text(detail, "stoppedReason"),
            Text(detail, "reason"),
            Text(detail, "statusReason"),
            Text(detail, "statusMessage"),
            Text(detail, "Message"),
            Text(state, "reason"),
            Text(OpsExternalEventMapper.Property(detail, "status-details"), "status-reason"),
            .. Containers(detail).Select(ContainerFact),
        ];
        return Clean(string.Join("; ", facts.Where(static fact => !string.IsNullOrWhiteSpace(fact))));
    }

    internal static IReadOnlyList<JsonElement> Containers(JsonElement detail)
    {
        if (detail.TryGetProperty("containers", out var containers) && containers.ValueKind == JsonValueKind.Array)
        {
            return [.. containers.EnumerateArray()];
        }

        return detail.TryGetProperty("container", out var container) ? [container] : [];
    }

    internal static int? ExitCode(JsonElement container)
        => container.ValueKind == JsonValueKind.Object && container.TryGetProperty("exitCode", out var code)
            && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var value) ? value : null;

    // Redacts before it shortens, so a cut never hides the start of a credential from the redactor.
    internal static string Clean(string text)
    {
        var printable = string.Concat(text.Select(static character => char.IsControl(character) ? ' ' : character));
        var singleLine = string.Join(' ', printable.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var redacted = DiagnosticTextRedactor.ScrubText(singleLine);
        return redacted.Length <= MaxLength ? redacted : Cut(redacted, MaxLength - 1) + "…";
    }

    private static string Cut(string text, int length)
        => text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private static string ContainerFact(JsonElement container)
    {
        var reason = Text(container, "reason");
        var exit = ExitCode(container) is { } code && code != 0 ? $"exit code {code}" : "";
        var facts = string.Join(", ", new[] { exit, reason }.Where(static fact => fact.Length > 0));
        return facts.Length == 0 ? "" : $"{ContainerLabel(Text(container, "name"))}: {facts}";
    }

    private static string ContainerLabel(string name) => name.Length == 0 ? "container" : $"container {name}";

    private static string Text(JsonElement element, string name) => OpsExternalEventMapper.Text(element, name);
}
