// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Xunit;
using static Honua.Protocols.OData.Tests.Services.ODataCrudServiceFixture;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "Crud")]
public sealed class ODataCrudServiceUpdateEchoTests
{
    [UnitTest]
    public async Task UpdateFeatureAsync_WhenTheBodyEchoesEditorTrackingFields_IgnoresThem()
    {
        var resource = CreateNamedResource() with
        {
            SchemaFields = [.. CreateNamedResource().SchemaFields, new MetadataV2Field { Name = "last_editor", Type = MetadataV2FieldType.String, Nullable = true }],
            Editing = new MetadataV2ObjectEditing { EditorField = "last_editor" },
        };

        var result = await UpdateStoredRowAsync(SucceedingUpdateWriter(), resource,
            new Dictionary<string, object?> { ["name"] = "south", ["last_editor"] = "someone-else" });

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public async Task UpdateFeatureAsync_EchoingAnUnchangedReadOnlyField_IsApplied()
    {
        var result = await UpdateWithSourceIdAsync(5L);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public async Task UpdateFeatureAsync_ChangingAReadOnlyField_IsRejected()
    {
        var result = await UpdateWithSourceIdAsync(6L);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.ErrorMessage.Should().Contain("honua_source_id");
    }

    private static Task<ODataCrudResult<Dictionary<string, object?>>> UpdateWithSourceIdAsync(long sourceId)
    {
        var resource = CreateNamedResource() with
        {
            SchemaFields = [.. CreateNamedResource().SchemaFields, new MetadataV2Field { Name = "honua_source_id", Type = MetadataV2FieldType.BigInteger, Editable = false }],
        };

        return UpdateStoredRowAsync(SucceedingUpdateWriter(), resource,
            new Dictionary<string, object?> { ["name"] = "south", ["honua_source_id"] = sourceId });
    }
}
