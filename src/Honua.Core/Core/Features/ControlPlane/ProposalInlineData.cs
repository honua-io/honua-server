// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Core.Features.ControlPlane;

// A proposed call can carry the rows or the file it imports. The stored plan keeps the exact call for
// replay; these projections name that content by size and digest.
public static class ProposalInlineData
{
    public const int ArgumentsPreviewChars = 1024;

    private const string ArgumentsProperty = "arguments";

    private const string ArgumentsLinePrefix = "arguments: ";

    private static readonly HashSet<string> InlineContentProperties = new(StringComparer.OrdinalIgnoreCase) { "data", "file" };

    private static readonly JsonDocumentOptions StrictDocumentOptions = new()
    {
        AllowDuplicateProperties = false,
    };

    // The digest names the exact arguments that replay.
    public static string ArgumentsLine(string arguments) => ArgumentsLinePrefix + Preview(arguments, arguments);

    public static string ArgumentsLineFromPayload(string? executionPayload)
    {
        var arguments = StringProperty(ParseObject(executionPayload), ArgumentsProperty);
        return arguments is null ? ArgumentsLinePrefix + "not shown" : ArgumentsLine(arguments);
    }

    public static OperationProposalPlan WithoutInlineData(this OperationProposalPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var payload = ParseObject(plan.ExecutionPayload);
        var exactArguments = StringProperty(payload, ArgumentsProperty);
        DescribeInlineContent(payload);
        var argumentsLine = exactArguments is null
            ? ArgumentsLinePrefix + "not shown"
            : ArgumentsLinePrefix + Preview(StringProperty(payload, ArgumentsProperty) ?? string.Empty, exactArguments);
        return plan with
        {
            Diff = [.. plan.Diff.Select(line => line.StartsWith(ArgumentsLinePrefix, StringComparison.Ordinal) ? argumentsLine : line)],
            ExecutionPayload = payload?.ToJsonString(),
        };
    }

    private static void DescribeInlineContent(JsonNode? node)
    {
        if (node is JsonArray items)
        {
            foreach (var item in items)
            {
                DescribeInlineContent(item);
            }
        }

        if (node is not JsonObject json)
        {
            return;
        }

        foreach (var (name, value) in json.ToArray())
        {
            if (value is not null && InlineContentProperties.Contains(name))
            {
                json[name] = Describe(value);
            }
            else if (name == ArgumentsProperty && value is not null)
            {
                DescribeArgumentsProperty(json, name, value);
            }
            else
            {
                DescribeInlineContent(value);
            }
        }
    }

    private static void DescribeArgumentsProperty(JsonObject json, string name, JsonNode value)
    {
        if (StringProperty(json, name) is not { } rawArguments)
        {
            DescribeInlineContent(value);
            return;
        }

        if (ParseObject(rawArguments) is { } arguments)
        {
            DescribeInlineContent(arguments);
            json[name] = arguments.ToJsonString();
            return;
        }

        json[name] = Describe(value);
    }

    private static string Describe(JsonNode content)
    {
        var text = content.GetValueKind() == JsonValueKind.String ? content.GetValue<string>() : content.ToJsonString();
        return $"[{SizeAndDigest(text)}; a full administrator can open the content]";
    }

    private static string Preview(string shown, string exact)
    {
        if (shown.Length <= ArgumentsPreviewChars)
        {
            return shown;
        }

        var length = char.IsHighSurrogate(shown[ArgumentsPreviewChars - 1]) ? ArgumentsPreviewChars - 1 : ArgumentsPreviewChars;
        return $"{shown[..length]}... ({SizeAndDigest(exact)})";
    }

    private static string SizeAndDigest(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return string.Create(CultureInfo.InvariantCulture,
            $"{bytes.Length:N0} bytes in all, sha256 {Convert.ToHexStringLower(SHA256.HashData(bytes))}");
    }

    private static string? StringProperty(JsonObject? json, string name)
        => json?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json, documentOptions: StrictDocumentOptions) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
