// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using static Honua.Protocols.OData.Tests.Services.ODataCrudServiceFixture;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "Crud")]
public sealed class ODataCrudServiceUntouchedNumbersTests
{
    private const string LongInteger = "123456789012345678901234";
    private const string LongDecimal = "0.12345678901234567890";
    private const string BeyondInt64 = "9223372036854775808";

    [UnitTest]
    public async Task Patch_NamedFieldOnly_OmitsUntouchedNumbersAndPreservesOmittedState()
    {
        var writer = SucceedingUpdateWriter();
        var reader = ReaderWithStoredRow(StoredRow());
        var service = CreateRealPipelineService(reader, writer);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new() { ["name"] = "after" }),
                "https://example.test", null, null, LayerId, false, Resource(), reader),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var update = writer.AppliedBatch!.Value.Updates.Should().ContainSingle().Which;
        update.PreserveOmittedMaskedAttributes.Should().BeTrue();
        update.PreserveOmittedGeometry.Should().BeTrue();
        update.Attributes.Keys.Should().Equal("name");
        update.Attributes["name"].Should().Be("after");
    }

    [UnitTest]
    public async Task Patch_NamedNull_SendsExplicitNullWithoutUntouchedNumbers()
    {
        var writer = SucceedingUpdateWriter();
        var reader = ReaderWithStoredRow(StoredRow());
        var service = CreateRealPipelineService(reader, writer);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new() { ["name"] = null }),
                "https://example.test", null, null, LayerId, false, Resource(), reader),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var update = writer.AppliedBatch!.Value.Updates.Should().ContainSingle().Which;
        update.PreserveOmittedMaskedAttributes.Should().BeTrue();
        update.Attributes.Keys.Should().Equal("name");
        update.Attributes["name"].Should().BeNull();
    }

    [UnitTest]
    public async Task Put_ReplacesWithoutPreservingOmittedAttributes()
    {
        var writer = SucceedingUpdateWriter();
        var reader = ReaderWithStoredRow(StoredRow());
        var service = CreateRealPipelineService(reader, writer);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new() { ["name"] = "after" }),
                "https://example.test", null, null, LayerId, true, Resource(), reader),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var update = writer.AppliedBatch!.Value.Updates.Should().ContainSingle().Which;
        update.PreserveOmittedMaskedAttributes.Should().BeFalse();
        update.PreserveOmittedGeometry.Should().BeFalse();
        update.Attributes.Keys.Should().Equal("name");
    }

    private static Dictionary<string, object?> StoredRow()
    {
        using var doc = JsonDocument.Parse($"{{\"pin\":{LongInteger},\"ratio\":{LongDecimal},\"serial\":{BeyondInt64}}}");
        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = "before",
            ["pin"] = doc.RootElement.GetProperty("pin").Clone(),
            ["ratio"] = doc.RootElement.GetProperty("ratio").Clone(),
            ["serial"] = doc.RootElement.GetProperty("serial").Clone()
        };
    }

    private static MetadataV2Object Resource()
        => CreateNamedResource() with
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
                new MetadataV2Field { Name = "pin", Type = MetadataV2FieldType.Double, Editable = true, Nullable = true },
                new MetadataV2Field { Name = "ratio", Type = MetadataV2FieldType.Double, Editable = true, Nullable = true },
                new MetadataV2Field { Name = "serial", Type = MetadataV2FieldType.Double, Editable = true, Nullable = true }
            ]
        };

    private static ODataCrudService CreateRealPipelineService(IFeatureReader reader, IFeatureWriter writer)
    {
        var dependencies = new ODataCrudDependencies(
            Substitute.For<IResourceValidator>(),
            reader,
            writer,
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            new FixedETagService(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance));
        return new ODataCrudService(dependencies, NullLogger<ODataCrudLog>.Instance);
    }
}
