// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Server.Features.Operations;

internal static class AdminOperationRequestValidator
{
    internal static OperationValidation Validate(AdminApiOperationCatalog.Definition definition, OperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var descriptor = AdminApiOperationCatalog.Descriptors.Single(item => item.OperationId == definition.OperationId);
        var routeNames = RouteNames(definition.Path);
        var missing = routeNames.Select(name => RouteError(name, RouteValue(request, name))).OfType<string>().ToList();
        foreach (var parameter in descriptor.InputSchema.Where(static parameter => parameter.Required))
        {
            var present = parameter.Name switch
            {
                "connectionId" => !string.IsNullOrWhiteSpace(request.ConnectionId),
                "serviceName" when routeNames.Contains("serviceName") => !string.IsNullOrWhiteSpace(request.ServiceName),
                "body" or "folderId" => request.Parameters.ContainsKey(parameter.Name),
                _ => request.Parameters.TryGetValue(parameter.Name, out var value) && !string.IsNullOrWhiteSpace(value)
            };
            if (!present) missing.Add($"Required parameter '{parameter.Name}' is missing.");
        }
        string[] messages = [.. missing, .. descriptor.InputSchema.Select(parameter => TypeError(parameter, request)).OfType<string>()];
        return new OperationValidation { IsValid = messages.Length == 0, Status = messages.Length == 0 ? "valid" : "invalid", Messages = messages };
    }

    private static string? TypeError(OperationParameterDescriptor parameter, OperationRequest request)
    {
        if (request.Parameters.GetValueOrDefault(parameter.Name) is not { } value)
        {
            return null;
        }

        var expected = parameter.Schema.Type switch
        {
            WorkflowSchemaValueType.WholeNumber => "a whole number",
            WorkflowSchemaValueType.DecimalNumber => "a number",
            WorkflowSchemaValueType.Flag => "true or false",
            WorkflowSchemaValueType.List => "a JSON array",
            WorkflowSchemaValueType.Structured => "a JSON object",
            _ => null,
        };
        return expected is null || IsOfType(value, parameter.Schema.Type)
            ? null
            : $"Parameter '{parameter.Name}' must be {expected}.";
    }

    private static bool IsOfType(string value, WorkflowSchemaValueType type)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            var element = document.RootElement;
            return element.ValueKind == JsonValueKind.Null || type switch
            {
                WorkflowSchemaValueType.WholeNumber => element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _),
                WorkflowSchemaValueType.DecimalNumber => element.ValueKind == JsonValueKind.Number,
                WorkflowSchemaValueType.Flag => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
                WorkflowSchemaValueType.List => element.ValueKind == JsonValueKind.Array,
                _ => element.ValueKind == JsonValueKind.Object,
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string? RouteValue(OperationRequest request, string name) => name switch
    {
        "connectionId" => request.ConnectionId,
        "serviceName" => request.ServiceName,
        _ => request.Parameters.GetValueOrDefault(name)
    };

    internal static string? RouteError(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return $"Required route parameter '{name}' is missing.";
        }

        var trimmed = value.Trim();
        if (trimmed is "." or "..")
        {
            return $"Route parameter '{name}' must not be a dot segment.";
        }

        // Routing leaves an encoded slash encoded, so this name would address the resource named with "%2F" instead.
        if (value.Contains('/'))
        {
            return $"Route parameter '{name}' must not contain a slash.";
        }

        if (value.IndexOfAny(['\\', '?', '#']) >= 0 || value.Any(char.IsControl))
        {
            return $"Route parameter '{name}' contains disallowed path characters.";
        }

        return null;
    }

    internal static string BindPath(OperationRequest request, string path)
    {
        foreach (var name in RouteNames(path))
        {
            var value = request.Parameters.GetValueOrDefault(name);
            if (RouteError(name, value) is { } routeError)
            {
                throw new ArgumentException(routeError);
            }

            path = path.Replace($"{{{name}}}", Uri.EscapeDataString(value!), StringComparison.Ordinal);
        }

        return path;
    }

    internal static void EnsureNormalizedLoopbackPathMatchesTemplate(string expectedFullTemplate, Uri uri)
    {
        var templateSegments = expectedFullTemplate.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var actualSegments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (templateSegments.Length != actualSegments.Length)
        {
            throw new ArgumentException("Loopback path normalization altered the operation route template.");
        }

        for (var i = 0; i < templateSegments.Length; i++)
        {
            var expected = templateSegments[i];
            var actual = actualSegments[i];
            if (expected.StartsWith('{') && expected.EndsWith('}'))
            {
                if (string.IsNullOrWhiteSpace(actual) || actual is "." or "..")
                {
                    throw new ArgumentException("Loopback route parameter resolved to an invalid path segment.");
                }
            }
            else if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                throw new ArgumentException("Loopback path does not match the operation route template.");
            }
        }
    }

    private static HashSet<string> RouteNames(string path) => path.Split('/').Where(static segment => segment.StartsWith('{') && segment.EndsWith('}')).Select(static segment => segment[1..^1]).ToHashSet(StringComparer.Ordinal);
}
