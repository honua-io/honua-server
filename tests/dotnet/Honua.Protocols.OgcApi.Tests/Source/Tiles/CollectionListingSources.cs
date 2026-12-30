// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

internal static class CollectionListingSources
{
    public static string[] ReadCollectionIds(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("collections")
            .EnumerateArray()
            .Select(static element => element.GetProperty("id").GetString() ?? string.Empty)
            .ToArray();
    }

    public static MetadataV2Connection CreateDatabaseConnection(string connectionName)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = connectionName, Name = connectionName },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Type = MetadataV2ConnectionType.Database,
            Provider = "postgis",
        };

    public static MetadataV2StorageBinding CreateStorageBinding(
        WebAppFixture fixture,
        (string ResourceId, int StorageLayerId) target,
        (string ConnectionName, string TableName) source)
    {
        var bindingId = $"binding-isolation-{target.StorageLayerId}-{Guid.NewGuid():N}";
        return new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            ResourceId = target.ResourceId,
            ConnectionId = source.ConnectionName,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = source.TableName,
            StorageLayerId = target.StorageLayerId,
            Options = new Dictionary<string, JsonElement>
            {
                ["schemaName"] = JsonSerializer.SerializeToElement(fixture.CurrentSchema ?? "public"),
                ["tableName"] = JsonSerializer.SerializeToElement(source.TableName),
                ["sourceBacked"] = JsonSerializer.SerializeToElement(true),
            },
        };
    }
}
