// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using NSubstitute;
using Xunit;
using static Honua.Protocols.OData.Tests.Services.ODataCrudServiceFixture;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "Crud")]
public sealed class ODataCrudServiceGlobalIdTests
{
    [UnitTest]
    public async Task CreateFeatureAsync_OnALayerWithAGlobalIdField_StampsANewGlobalId()
    {
        var reader = Substitute.For<IFeatureReader>();
        var writer = new StubFeatureWriter(FeatureEditResult.Success(1, 0, 0,
            createResults: [EditOperationResult.Success(77)]));
        var service = CreateCommittedService(reader, writer);
        var resource = CreateNamedResource() with
        {
            SchemaFields = [.. CreateNamedResource().SchemaFields, new MetadataV2Field { Name = "globalid", Type = MetadataV2FieldType.Uuid, Nullable = true }],
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" },
        };

        await service.CreateFeatureAsync(
            new ODataCreateRequest(LayerId, Payload(new Dictionary<string, object?> { ["name"] = "north" }), "https://example.test",
                LayerId, resource, reader), CancellationToken.None);

        var created = writer.AppliedBatch!.Value.Creates.Single();
        created.Attributes.Should().ContainKey("globalid");
        Guid.TryParse(created.Attributes["globalid"]?.ToString(), out _).Should().BeTrue();
    }
}
