// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Xml;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed record WfsPropertyNameRequest(MetadataV2Object Resource, string RequestedName)
{
    public bool AllowGeometryAlias { get; init; }
    public bool IncludeHiddenFields { get; init; }
    public IReadOnlyDictionary<string, string>? FieldAliases { get; init; }
}

internal static class WfsPropertyNameResolver
{
    private static readonly ConditionalWeakTable<MetadataV2Object, SchemaFieldLookup> _schemaLookups = new();

    private sealed class SchemaFieldLookup(MetadataV2Object resource)
    {
        public Dictionary<string, string> EncodedByLocalName { get; } = BuildEncodedLookup(resource);

        public Dictionary<string, string> ExactByName { get; } = BuildExactLookup(resource);

        private static Dictionary<string, string> BuildEncodedLookup(MetadataV2Object resource)
        {
            var map = new Dictionary<string, string>(resource.SchemaFields.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var field in resource.SchemaFields)
            {
                map.TryAdd(XmlConvert.EncodeLocalName(field.Name), field.Name);
            }

            return map;
        }

        private static Dictionary<string, string> BuildExactLookup(MetadataV2Object resource)
        {
            var map = new Dictionary<string, string>(resource.SchemaFields.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var field in resource.SchemaFields)
            {
                map.TryAdd(field.Name, field.Name);
            }

            return map;
        }
    }

    private static SchemaFieldLookup GetLookup(MetadataV2Object resource)
        => _schemaLookups.GetValue(resource, static obj => new SchemaFieldLookup(obj));
    internal static FilterExpression ResolveFilterProperties(
        FilterExpression expression, OgcClassicFilterFields fields, OgcClassicFilterSyntax syntax)
    {
        var resource = fields.Resource;
        var exposed = fields.Aliases is { Count: > 0 } aliases ? OgcExposedFieldMapping.For(resource, aliases) : null;
        return FilterExpressionHelpers.NormalizeFilterPropertyReferences(expression, resource, ResolveProperty);

        string? ResolveProperty(string name)
        {
            // CQL identifiers are literal. Only XML gives prefixes and encoded names priority.
            if (syntax == OgcClassicFilterSyntax.Cql &&
                (exposed?.ResolvePhysicalName(name) ?? FindExactField(resource, name)) is { } exact)
            {
                return exact;
            }

            return ResolveField(new WfsPropertyNameRequest(resource, name) { AllowGeometryAlias = true }, resource, exposed);
        }
    }

    internal static string? Resolve(WfsPropertyNameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Resource);
        ArgumentNullException.ThrowIfNull(request.RequestedName);

        var resource = request.IncludeHiddenFields ? request.Resource : request.Resource.WithoutHiddenSchemaFields();
        var exposed = request.FieldAliases is { Count: > 0 } aliases ? OgcExposedFieldMapping.For(resource, aliases) : null;
        return ResolveField(request, resource, exposed);
    }

    private static string? ResolveField(WfsPropertyNameRequest request, MetadataV2Object resource, OgcExposedFieldMapping? exposed)
    {
        var requested = request.RequestedName.Trim();
        if (requested.Length == 0)
        {
            return null;
        }

        var localName = ExtractLocalName(requested);
        if (exposed is { HasAliases: true } && ResolveExposedField(exposed, localName) is { } aliasedField &&
            (request.AllowGeometryAlias ||
                aliasedField.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)))
        {
            return aliasedField.Name;
        }

        // Prefer the schema-advertised spelling. A canonical field can itself look like an
        // XML escape, but EncodeLocalName escapes its underscore and therefore advertises a
        // different name from a colon-bearing field.
        var lookup = GetLookup(resource);
        if (lookup.EncodedByLocalName.TryGetValue(localName, out var encodedFieldName))
        {
            return encodedFieldName;
        }

        // Try the canonical spelling before treating ':' as an XML namespace separator, so
        // a STAC-style field such as eo:cloud_cover remains addressable directly too.
        if (lookup.ExactByName.TryGetValue(requested, out var exactField))
        {
            return exactField;
        }

        var resolved = FilterExpressionHelpers.ResolveFieldName(resource, requested, request.AllowGeometryAlias);
        if (resolved is not null)
        {
            return resolved;
        }

        var decodedName = XmlConvert.DecodeName(localName);
        return lookup.ExactByName.GetValueOrDefault(decodedName);
    }

    private static MetadataV2Field? ResolveExposedField(OgcExposedFieldMapping exposed, string localName)
    {
        var encodedMatch = exposed.ExposedEntries
            .FirstOrDefault(entry => XmlConvert.EncodeLocalName(entry.ExposedName).Equals(localName, StringComparison.OrdinalIgnoreCase))
            .Field;
        return encodedMatch ?? exposed.FindField(localName);
    }

    internal static bool MatchesGeometryProperty(string requestedName, string geometryPropertyName)
    {
        ArgumentNullException.ThrowIfNull(requestedName);
        ArgumentNullException.ThrowIfNull(geometryPropertyName);

        var localName = ExtractLocalName(requestedName.Trim());
        if (localName.Length == 0)
        {
            return false;
        }

        // 'geometry' and 'shape' are the aliases FilterExpressionHelpers accepts for an
        // explicit geometry field, so the fallback property stays addressable the same way.
        return localName.Equals(geometryPropertyName, StringComparison.OrdinalIgnoreCase) ||
               XmlConvert.DecodeName(localName).Equals(geometryPropertyName, StringComparison.OrdinalIgnoreCase) ||
               localName.Equals("geometry", StringComparison.OrdinalIgnoreCase) ||
               localName.Equals("shape", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractLocalName(string requested)
    {
        var localName = requested;
        var lastSlash = localName.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash < localName.Length - 1)
        {
            localName = localName[(lastSlash + 1)..];
        }

        // A ValueReference can qualify the schema-declared local name with the feature
        // namespace (honua:eo_x003A_cloud_cover). Strip that QName prefix before decoding.
        var colon = localName.LastIndexOf(':');
        if (colon >= 0 && colon < localName.Length - 1)
        {
            localName = localName[(colon + 1)..];
        }

        return localName;
    }

    private static string? FindExactField(MetadataV2Object resource, string requestedName)
        => GetLookup(resource).ExactByName.GetValueOrDefault(requestedName);
}
