// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts.Ops;

// Human-readable sinks render ops events from the payload, not the inert rule and layer scalars. Every channel that
// reaches a person (SMTP email, SNS email) sends the same subject and plain-language text built here.
internal static class OpsNotificationPresentation
{
    private const string ProductName = "Honua";

    public static OpsAlertPayload? TryResolve(AlertEventEnvelope alertEvent)
    {
        if (alertEvent is null ||
            !string.Equals(alertEvent.Source, AlertEventSources.Ops, StringComparison.Ordinal))
        {
            return null;
        }

        return TryParse(alertEvent.PayloadJson);
    }

    public static OpsAlertPayload? TryParse(string payloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize(payloadJson, OpsNotificationJsonContext.Default.OpsAlertPayload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Subject(OpsAlertPayload ops)
        => string.IsNullOrWhiteSpace(ops.InstallName)
            ? $"[{ProductName}] {ops.Severity}: {ops.Title}"
            : $"[{ProductName}] {ops.InstallName} - {ops.Severity}: {ops.Title}";

    public static string FormatOpenSince(DateTimeOffset openSince)
        => openSince.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    public static string PlainText(OpsAlertPayload ops)
    {
        var text = new StringBuilder()
            .Append(Sender(ops)).Append(": ").AppendLine(ops.Title);
        AppendParagraph(text, ops.Body);
        text.AppendLine().Append("Severity: ").AppendLine(ops.Severity);
        if (ops.OpenSince is { } openSince)
        {
            text.Append("Open since: ").AppendLine(FormatOpenSince(openSince));
        }

        AppendLine(text, "What to do: ", ops.WhatToDo);
        AppendWhereToLook(text, ops);
        AppendLine(text, "Reminders: ", ops.ReminderGuidance);
        AppendParagraph(text, FormatAttributes(ops.Attributes, Environment.NewLine));
        return text.ToString().TrimEnd();
    }

    public static string FormatAttributes(
        IReadOnlyDictionary<string, string>? attributes,
        string separator)
    {
        if (attributes is null || attributes.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            separator,
            attributes
                .Where(static pair => !string.IsNullOrWhiteSpace(pair.Value))
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => $"{pair.Key}: {pair.Value}"));
    }

    public static string SeverityEmoji(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Critical => ":red_circle:",
        AlertSeverity.Warning => ":large_orange_circle:",
        _ => ":information_source:"
    };

    private static string Sender(OpsAlertPayload ops)
        => string.IsNullOrWhiteSpace(ops.InstallName) ? ProductName : $"{ProductName} at {ops.InstallName}";

    // Without a configured Console address the text names the page instead of printing a link that cannot work.
    private static void AppendWhereToLook(StringBuilder text, OpsAlertPayload ops)
    {
        if (!string.IsNullOrWhiteSpace(ops.ConsoleUrl))
        {
            text.Append("Open ").Append(ops.ConsolePage ?? "the Honua Console").Append(": ").AppendLine(ops.ConsoleUrl);
        }
        else if (!string.IsNullOrWhiteSpace(ops.ConsolePage))
        {
            text.Append("Where to look: sign in to the Honua Console and open ").Append(ops.ConsolePage).AppendLine(".");
        }
    }

    private static void AppendLine(StringBuilder text, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            text.Append(label).AppendLine(value);
        }
    }

    private static void AppendParagraph(StringBuilder text, string? paragraph)
    {
        if (!string.IsNullOrWhiteSpace(paragraph))
        {
            text.AppendLine().AppendLine(paragraph);
        }
    }
}
