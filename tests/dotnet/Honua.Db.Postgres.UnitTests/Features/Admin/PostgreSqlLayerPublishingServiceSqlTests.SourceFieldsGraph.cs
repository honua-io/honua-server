// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    private static readonly Guid _refreshedConnection = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid _otherConnection = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly MetadataV2Graph _twoDatabasesSharingLayerId = new()
    {
        StorageBindings =
        [
            SharedIdBinding("appended", _refreshedConnection, "data.parcels"),
            SharedIdBinding("unrelated", _otherConnection, "other.roads"),
        ]
    };

    [UnitTest]
    public void SelectChangedResources_RefreshThroughAConnection_IgnoresAnotherConnectionsLayerWithTheSameId()
    {
        var selected = PostgreSqlLayerPublishingService.SelectChangedResources(
            _twoDatabasesSharingLayerId,
            new(_refreshedConnection, [new(7, "data", "parcels")]),
            new HashSet<int> { 7 });

        selected.Keys.Should().Equal("resource-appended");
    }

    [UnitTest]
    public void SelectChangedResources_RefreshOfTheServerDatabase_IgnoresAnotherConnectionsLayerOnAnotherTable()
    {
        var selected = PostgreSqlLayerPublishingService.SelectChangedResources(
            _twoDatabasesSharingLayerId,
            new(null, [new(7, "data", "parcels")]),
            new HashSet<int> { 7 });

        selected.Keys.Should().Equal("resource-appended");
    }

    private static MetadataV2StorageBinding SharedIdBinding(string name, Guid connectionId, string locator) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"binding-{name}" },
        ResourceId = $"resource-{name}",
        StorageType = MetadataV2StorageType.RelationalTable,
        ConnectionId = connectionId.ToString("D"),
        Locator = locator,
        StorageLayerId = 7,
    };
}
