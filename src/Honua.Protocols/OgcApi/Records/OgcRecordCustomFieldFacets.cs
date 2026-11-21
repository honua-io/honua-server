// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Records.Models;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.Ogc.Api.Records;

internal static class OgcRecordCustomFieldFacets
{
    public const string QueryPrefix = "custom.";

    public static string? ValidateParameters(
        IQueryCollection query,
        HashSet<string> knownParameters,
        IReadOnlyList<MetadataV2CustomFieldDefinition> schemas)
    {
        var defined = schemas.Select(static field => field.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var key in query.Keys)
        {
            if (knownParameters.Contains(key))
            {
                continue;
            }

            if (key.StartsWith(QueryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var fieldName = key[QueryPrefix.Length..];
                if (!defined.Contains(fieldName))
                {
                    return $"Unknown custom metadata filter parameter '{key}'.";
                }

                continue;
            }

            return $"Unknown query parameter '{key}'.";
        }

        return null;
    }

    public static Dictionary<string, string> ReadFilters(IQueryCollection query)
    {
        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, values) in query)
        {
            if (!key.StartsWith(QueryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = values.ToString().Trim();
            if (value.Length > 0)
            {
                filters[key[QueryPrefix.Length..]] = value;
            }
        }

        return filters;
    }

    public static bool Matches(DescriptiveMetadata metadata, Dictionary<string, string> filters)
    {
        foreach (var (name, expected) in filters)
        {
            if (!metadata.CustomFields.TryGetValue(name, out var actual))
            {
                return false;
            }

            var formatted = MetadataV2CustomFieldValidator.FormatFacetValue(actual);
            if (!string.Equals(formatted, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static Dictionary<string, ImmutableArray<OgcRecordFacetBucket>>? ComputeFacets(
        DescriptiveMetadata[] records,
        IReadOnlyList<MetadataV2CustomFieldDefinition> schemas)
    {
        var facetable = schemas.Where(static field => field.Facetable).ToArray();
        if (facetable.Length == 0)
        {
            return null;
        }

        var result = new Dictionary<string, ImmutableArray<OgcRecordFacetBucket>>(StringComparer.Ordinal);
        foreach (var field in facetable)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                if (!record.CustomFields.TryGetValue(field.Name, out var value))
                {
                    continue;
                }

                if (MetadataV2CustomFieldValidator.FormatFacetValue(value) is { } formatted)
                {
                    counts[formatted] = counts.GetValueOrDefault(formatted) + 1;
                }
            }

            result[field.Name] = counts
                .OrderByDescending(static pair => pair.Value)
                .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new OgcRecordFacetBucket(pair.Key, pair.Value))
                .ToImmutableArray();
        }

        return result;
    }

    public static string AppendSearchTerms(string searchText, DescriptiveMetadata metadata)
    {
        if (metadata.CustomFields.Count == 0)
        {
            return searchText;
        }

        var extra = metadata.CustomFields.Values
            .Select(MetadataV2CustomFieldValidator.FormatFacetValue)
            .OfType<string>();
        var suffix = string.Join(' ', extra);
        return suffix.Length == 0 ? searchText : $"{searchText} {suffix}";
    }
}
