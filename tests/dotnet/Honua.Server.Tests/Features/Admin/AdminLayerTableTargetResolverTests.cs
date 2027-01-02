// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerTableTargetResolverTests
{
    [UnitTheory]
    [InlineData("acme", null)]
    [InlineData("honua", "honua")]
    public void ResolvePostgresTable_CustomManagedSchema_RefusesOnlyTheManagedTable(string bindingSchema, string? expectedSchema)
    {
        var graph = JsonSerializer.Deserialize($$$"""
            {"resources":[{"metadata":{"id":"res","name":"res"},"primaryStorageBindingId":"bind","storageBindingIds":["bind"]}],
             "storageBindings":[{"metadata":{"id":"bind"},"resourceId":"res","storageType":"relational-table",
               "locator":"{{{bindingSchema}}}.features","storageLayerId":7,
               "options":{"attributesColumn":"attributes","layerDiscriminatorColumn":"layer_id"}}]}
            """, MetadataV2JsonContext.Default.MetadataV2Graph)!;
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch).WithManagedFeatureSchema("acme");

        var resolution = AdminLayerTableTargetResolver.ResolvePostgresTable(snapshot, graph.Resources[0], storageLayerId: 7);

        resolution.Target?.SchemaName.Should().Be(expectedSchema);
        (resolution.UnsupportedReason is null).Should().Be(expectedSchema is not null);
    }
}
