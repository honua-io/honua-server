// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Admin;

// data_connections is always resident in honua (migration 006), even when Database:Schema
// relocates layers and services into a custom metadata schema (#9571).
[global::Xunit.Trait("Tier", "Fast")]
public sealed class LayerPublishDataConnectionsSchemaTests
{
    [Fact]
    public void DataConnectionsTable_UnderCustomMetadataSchema_RemainsInHonuaSchema()
    {
        var schemaConfig = new PostgresSchemaConfiguration("custom_meta", "custom_data", ["custom_data", "public"]);
        var service = new PostgreSqlLayerPublishingService(
            new Mock<ITableDiscoveryService>(MockBehavior.Strict).Object,
            new Mock<IMetadataV2GraphStore>(MockBehavior.Strict).Object,
            NullLogger<PostgreSqlLayerPublishingService>.Instance,
            schemaConfiguration: schemaConfig);

        service.LayersTable.Should().Be(SchemaSearchPath.QualifyTable("layers", "custom_meta"));
        service.DataConnectionsTable.Should().Be(
            SchemaSearchPath.QualifyTable("data_connections", PostgresSchemaConfiguration.DefaultMetadataSchema));
    }
}
