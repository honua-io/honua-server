// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

/// <summary>
/// The folder ETag: a hash of the folders and of every service's folder assignment, so unrelated
/// catalog writes (styles, layer settings, publishes to the root, extent refreshes) do not invalidate it.
/// </summary>
internal static class FolderCatalogPrecondition
{
    internal static string Compute(MetadataV2Graph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("folders");
            foreach (var folder in graph.Folders.OrderBy(folder => folder.Metadata.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", folder.Metadata.Id);
                writer.WriteString("name", folder.Metadata.Name);
                writer.WriteString("title", folder.Metadata.Title);
                writer.WriteString("tenant", MetadataV2ServicePaths.NormalizeTenant(folder.Metadata.Tenant));
                writer.WriteBoolean("deleted", folder.Deleted);
                writer.WriteStartArray("previousNames");
                foreach (var previousName in folder.PreviousNames.Order(StringComparer.OrdinalIgnoreCase))
                {
                    writer.WriteStringValue(previousName);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("assignments");
            foreach (var service in graph.Services
                         .Where(service => service.FolderId is not null)
                         .OrderBy(service => service.Metadata.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", service.Metadata.Id);
                writer.WriteString("name", service.Metadata.Name);
                writer.WriteString("tenant", MetadataV2ServicePaths.NormalizeTenant(service.Metadata.Tenant));
                writer.WriteString("folderId", service.FolderId);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var hash = SHA256.HashData(buffer.WrittenSpan);
        return $"\"folders-{Convert.ToHexString(hash).ToLowerInvariant()}\"";
    }

    internal static bool Matches(MetadataV2Graph graph, string? expected)
        => expected is not null && string.Equals(Compute(graph), expected, StringComparison.Ordinal);
}
