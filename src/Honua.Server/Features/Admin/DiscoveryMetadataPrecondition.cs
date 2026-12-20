// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

// Scopes a discovery metadata ETag to the edited layer or service record (and its applicable custom
// field schemas), so unrelated catalog writes do not invalidate open editors or pending proposals.
internal static class DiscoveryMetadataPrecondition
{
    internal static string Compute(MetadataV2Graph graph, DiscoveryMetadataTarget target)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(target);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", target.ItemKind);
            WriteMetadata(writer, target.Metadata);
            var applicableSchemas = (graph.CustomFieldSchemas ?? [])
                .Where(schema => schema.AppliesToKind(target.ItemKind));
            WriteSchemas(writer, applicableSchemas);
            writer.WriteEndObject();
        }

        var hash = SHA256.HashData(buffer.WrittenSpan);
        return $"\"discovery-{Convert.ToHexString(hash).ToLowerInvariant()}\"";
    }

    internal static string ComputeSchemas(MetadataV2Graph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteSchemas(writer, graph.CustomFieldSchemas ?? []);
            writer.WriteEndObject();
        }

        var hash = SHA256.HashData(buffer.WrittenSpan);
        return $"\"discovery-schemas-{Convert.ToHexString(hash).ToLowerInvariant()}\"";
    }

    internal static bool Matches(MetadataV2Graph graph, DiscoveryMetadataTarget target, string? etag)
        => !string.IsNullOrWhiteSpace(etag)
           && string.Equals(Compute(graph, target), etag.Trim(), StringComparison.Ordinal);

    internal static bool MatchesSchemas(MetadataV2Graph graph, string? etag)
        => !string.IsNullOrWhiteSpace(etag)
           && string.Equals(ComputeSchemas(graph), etag.Trim(), StringComparison.Ordinal);

    private static void WriteMetadata(Utf8JsonWriter writer, MetadataV2ObjectMetadata metadata)
    {
        writer.WriteString("id", metadata.Id);
        writer.WriteString("title", metadata.Title);
        writer.WriteString("description", metadata.Description);
        WriteStringArray(writer, "keywords", metadata.Keywords);
        WriteStringArray(writer, "themes", metadata.Themes);
        writer.WriteString("language", metadata.Language);
        writer.WriteString("license", metadata.License);
        writer.WriteString("attribution", metadata.Attribution);
        writer.WriteString("publisher", metadata.Publisher);
        writer.WriteString("fees", metadata.Fees);
        writer.WriteString("accessConstraints", metadata.AccessConstraints);
        writer.WriteString("updatedAt", metadata.UpdatedAt?.ToString("O", CultureInfo.InvariantCulture));
        WriteContactPoint(writer, metadata.ContactPoint);
        WriteLinks(writer, metadata.Links);
        WriteCustomFields(writer, metadata.CustomFields);
    }

    private static void WriteLinks(Utf8JsonWriter writer, IReadOnlyList<MetadataV2Link> links)
    {
        writer.WriteStartArray("links");
        foreach (var link in links)
        {
            writer.WriteStartObject();
            writer.WriteString("href", link.Href);
            writer.WriteString("rel", link.Rel);
            writer.WriteString("type", link.Type);
            writer.WriteString("title", link.Title);
            writer.WriteString("hreflang", link.Hreflang);
            writer.WriteString("managedBy", link.ManagedBy);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteContactPoint(Utf8JsonWriter writer, MetadataV2ContactPoint? contact)
    {
        if (contact is null)
        {
            writer.WriteNull("contactPoint");
            return;
        }

        writer.WriteStartObject("contactPoint");
        writer.WriteString("name", contact.Name);
        writer.WriteString("email", contact.Email);
        writer.WriteString("url", contact.Url);
        writer.WriteString("phone", contact.Phone);
        writer.WriteEndObject();
    }

    private static void WriteCustomFields(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement>? fields)
    {
        writer.WriteStartObject("customFields");
        if (fields is not null)
        {
            foreach (var key in fields.Keys.Order(StringComparer.Ordinal))
            {
                writer.WritePropertyName(key);
                fields[key].WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteSchemas(Utf8JsonWriter writer, IEnumerable<MetadataV2CustomFieldSchema> schemas)
    {
        writer.WriteStartArray("schemas");
        foreach (var schema in schemas.OrderBy(schema => schema.Name, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("name", schema.Name);
            writer.WriteString("title", schema.Title);
            writer.WriteString("description", schema.Description);
            writer.WriteString("type", schema.Type);
            writer.WriteBoolean("required", schema.Required);
            writer.WriteBoolean("facetable", schema.Facetable);
            WriteStringArray(writer, "allowedValues", schema.AllowedValues);
            WriteStringArray(writer, "appliesTo", schema.AppliesTo);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string propertyName, IEnumerable<string>? values)
    {
        writer.WriteStartArray(propertyName);
        if (values is not null)
        {
            foreach (var value in values)
            {
                writer.WriteStringValue(value);
            }
        }

        writer.WriteEndArray();
    }
}
