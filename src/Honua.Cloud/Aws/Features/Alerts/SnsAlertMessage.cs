// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Domain;

namespace Honua.Alerts;

// An SNS topic fans out to people (email, SMS) and to programs (SQS, Lambda, HTTPS). An ops notice is published
// per protocol: people get the same plain-language text as the SMTP channel, programs keep the JSON payload.
internal static class SnsAlertMessage
{
    private const int SubjectMaxLength = 100;

    private static readonly string[] MachineProtocols = ["sqs", "lambda", "http", "https", "email-json", "firehose"];

    public static SnsMessage Build(string topicArn, AlertEventEnvelope alertEvent)
    {
        var message = new SnsMessage
        {
            TopicArn = topicArn,
            Message = alertEvent.PayloadJson,
            Subject = $"Honua Alert: {alertEvent.TriggerType} ({alertEvent.Severity})",
            Attributes = AlertDeliveryMetadata.BuildStringAttributes(alertEvent),
        };
        return OpsNotificationPresentation.TryResolve(alertEvent) is { } ops
            ? message with
            {
                Message = PerProtocol(OpsNotificationPresentation.PlainText(ops), alertEvent.PayloadJson),
                Subject = SubjectLine(OpsNotificationPresentation.Subject(ops)),
                MessageStructure = "json",
            }
            : message;
    }

    private static string PerProtocol(string text, string payloadJson)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("default", text);
            writer.WriteString("email", text);
            foreach (var protocol in MachineProtocols)
            {
                writer.WriteString(protocol, payloadJson);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // SNS rejects a subject over 100 characters or one holding line breaks or non-ASCII characters.
    private static string SubjectLine(string subject)
    {
        var printable = new string(subject.Select(character => character is >= ' ' and <= '~' ? character : ' ').ToArray()).Trim();
        return printable.Length <= SubjectMaxLength ? printable : string.Concat(printable.AsSpan(0, SubjectMaxLength - 3), "...");
    }
}
