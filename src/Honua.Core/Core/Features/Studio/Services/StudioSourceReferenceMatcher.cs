// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Studio.Abstractions;

namespace Honua.Core.Features.Studio.Services;

public static class StudioSourceReferenceMatcher
{
    private const int MaxDepth = 64;

    public static bool References(JsonElement content, StudioSourceReferenceQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return !query.IsEmpty && Visit(content, query, depth: 0);
    }

    private static bool Visit(JsonElement node, StudioSourceReferenceQuery query, int depth)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        return node.ValueKind switch
        {
            JsonValueKind.Object => MatchesMember(node, query)
                || node.EnumerateObject().Any(property => Visit(property.Value, query, depth + 1)),
            JsonValueKind.Array => node.EnumerateArray().Any(item => Visit(item, query, depth + 1)),
            _ => false
        };
    }

    private static bool MatchesMember(JsonElement member, StudioSourceReferenceQuery query)
    {
        if (ReadText(member, "sourceId") is { } sourceId && query.SourceIds.Contains(sourceId))
        {
            return true;
        }

        if (ReadText(member, "ref") is { } reference && query.SourceIds.Contains(reference))
        {
            return true;
        }

        return ReadText(member, "serviceId") is { } serviceId
            && ReadText(member, "layerId") is { } layerId
            && query.Locators.Any(locator =>
                string.Equals(locator.ServiceId, serviceId, StringComparison.Ordinal)
                && string.Equals(locator.LayerIndex.ToString(CultureInfo.InvariantCulture), layerId, StringComparison.Ordinal));
    }

    private static string? ReadText(JsonElement member, string name)
    {
        if (!member.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }
}
