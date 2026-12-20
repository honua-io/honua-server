// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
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
public sealed class ODataCrudServiceStorageLayerTests
{
    private const int RouteLayerId = 3;

    private const int StorageLayerId = 7;

    private const long ObjectId = 42;

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task UpdateFeatureAsync_ReadsTheSuppliedStorageLayerNotTheRouteLayer()
    {
        var reader = Substitute.For<IFeatureReader>();
        var service = CreateService(reader);

        var result = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId, ObjectId, new ParsedFeaturePayload(), "https://example.test",
            null, null, StorageLayerId, false, null, reader), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        await reader.Received(1).GetAsync(StorageLayerId, ObjectId, Arg.Any<CancellationToken>());
        await reader.DidNotReceive().GetAsync(RouteLayerId, ObjectId, Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task DeleteFeatureAsync_ReadsTheSuppliedStorageLayerNotTheRouteLayer()
    {
        var reader = Substitute.For<IFeatureReader>();
        var service = CreateService(reader);

        var result = await service.DeleteFeatureAsync(new ODataDeleteRequest(
            RouteLayerId, ObjectId, null, null, StorageLayerId, null, reader), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        await reader.Received(1).GetAsync(StorageLayerId, ObjectId, Arg.Any<CancellationToken>());
        await reader.DidNotReceive().GetAsync(RouteLayerId, ObjectId, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CreateFeatureAsync_UsesAuthorizedFeatureResourceInsteadOfGenericRasterSidecar()
    {
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateLayerV2Async(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "raster-sidecar" },
                Type = MetadataV2ObjectType.RasterDataset
            }));
        var featureResource = CreateResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true }]
        };
        var adapter = Substitute.For<IEditParameterAdapter<ODataEditRequest>>();
        adapter.ConvertAsync(Arg.Any<ODataEditRequest>(), featureResource, Arg.Any<CancellationToken>())
            .Returns(EditAdapterResult.Failure("Conversion reached the authorized feature resource."));
        var reader = Substitute.For<IFeatureReader>();
        var dependencies = new ODataCrudDependencies(
            validator, reader, Substitute.For<IFeatureWriter>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), Substitute.For<IETagService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()), adapter,
            Substitute.For<IEditProcessor>());
        var service = new ODataCrudService(dependencies, NullLogger<ODataCrudLog>.Instance);

        var result = await service.CreateFeatureAsync(new ODataCreateRequest(RouteLayerId, new ParsedFeaturePayload { Attributes = new Dictionary<string, object?> { ["name"] = "Canonical City" } }, "https://example.test", StorageLayerId, featureResource, reader), CancellationToken.None);

        result.ErrorMessage.Should().Be("Conversion reached the authorized feature resource.");
        await adapter.Received(1).ConvertAsync(Arg.Any<ODataEditRequest>(), featureResource, Arg.Any<CancellationToken>());
        await validator.DidNotReceive().ValidateLayerV2Async(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CreateFeatureAsync_WhenReloadReturnsNull_AcknowledgesTheInsertedFeature()
    {
        var result = await CreateCommittedFeatureAsync(reader =>
            reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<Feature?>(null)));

        result.IsSuccess.Should().BeTrue();
        result.StatusCode.Should().Be(201);
        result.Data.Should().NotBeNull();
        result.Data!.Keys.Should().BeEquivalentTo(["ObjectId", "LayerId"]);
        result.Data["ObjectId"].Should().Be(77L);
        result.Data["LayerId"].Should().Be(RouteLayerId);
        result.LocationHeader.Should().Contain("ObjectId=77");
        result.ETag.Should().BeNull();
        result.MutationFeature.Should().BeNull();
    }

    [UnitTest]
    public async Task CreateFeatureAsync_WhenReadbackIsCancelled_AcknowledgesTheInsertedFeature()
    {
        var result = await CreateCommittedFeatureAsync(reader =>
            reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromException<Feature?>(new OperationCanceledException())));

        result.IsSuccess.Should().BeTrue();
        result.StatusCode.Should().Be(201);
        result.Data.Should().NotBeNull();
        result.Data!.Keys.Should().BeEquivalentTo(["ObjectId", "LayerId"]);
        result.Data["ObjectId"].Should().Be(77L);
        result.Data.Should().NotContainKey("name");
        result.ETag.Should().BeNull();
        result.MutationFeature.Should().BeNull();
    }

    [UnitTest]
    public async Task CreateFeatureAsync_WhenInsertFails_StaysAnError()
    {
        var reader = Substitute.For<IFeatureReader>();
        var service = CreateCommittedService(reader, new StubFeatureWriter(FeatureEditResult.Success(
            createdCount: 0,
            updatedCount: 0,
            deletedCount: 0,
            createResults: ImmutableArray.Create(EditOperationResult.Failure("constraint")))));

        var result = await service.CreateFeatureAsync(new ODataCreateRequest(RouteLayerId, new ParsedFeaturePayload { Attributes = new Dictionary<string, object?> { ["name"] = "Canonical City" } }, "https://example.test", StorageLayerId, CreateNamedResource(), reader), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
        result.ErrorMessage.Should().Be("An error occurred creating the feature");
        await reader.DidNotReceive().GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    private static async Task<ODataCrudResult<Dictionary<string, object?>>> CreateCommittedFeatureAsync(
        Action<IFeatureReader> configureReader)
    {
        var reader = Substitute.For<IFeatureReader>();
        configureReader(reader);
        var service = CreateCommittedService(reader, new StubFeatureWriter(FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 0,
            deletedCount: 0,
            createResults: ImmutableArray.Create(EditOperationResult.Success(77)))));
        return await service.CreateFeatureAsync(new ODataCreateRequest(RouteLayerId, new ParsedFeaturePayload { Attributes = new Dictionary<string, object?> { ["name"] = "Canonical City" } }, "https://example.test", StorageLayerId, CreateNamedResource(), reader), CancellationToken.None);
    }

    [UnitTest]
    public async Task GetFeatureAsync_ReturnsCoreFeatureVersionTokenExcludingHiddenFields()
    {
        var resource = CreateNamedResource() with
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true },
                new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Hidden = true }
            ]
        };
        var hiddenFields = resource.HiddenSchemaFieldNames();
        var original = Feature.Create(
            ObjectId,
            geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "shared-token").Add("secret", "v1"));
        var hiddenChanged = original with
        {
            Attributes = original.Attributes.SetItem("secret", "v2")
        };
        var reader = Substitute.For<IFeatureReader>();
        var service = CreateService(reader);
        reader.GetAsync(StorageLayerId, ObjectId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(original));

        var firstResult = await service.GetFeatureAsync(
            RouteLayerId, ObjectId, "https://example.test", reader, StorageLayerId, resource,
            CancellationToken.None);

        reader.GetAsync(StorageLayerId, ObjectId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(hiddenChanged));
        var secondResult = await service.GetFeatureAsync(
            RouteLayerId, ObjectId, "https://example.test", reader, StorageLayerId, resource,
            CancellationToken.None);

        firstResult.IsSuccess.Should().BeTrue();
        secondResult.IsSuccess.Should().BeTrue();
        firstResult.ETag.Should().Be(FeatureVersionToken.Compute(original, hiddenFields));
        secondResult.ETag.Should().Be(firstResult.ETag);
    }

    private static ODataCrudService CreateService(IFeatureReader reader)
    {
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator
            .ValidateLayerV2Async(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateResource()));

        // The target row is absent from every layer, so both operations stop at the
        // existence check. That keeps the assertion about which layer was read.
        reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        var dependencies = new ODataCrudDependencies(
            resourceValidator,
            reader,
            Substitute.For<IFeatureWriter>(),
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            Substitute.For<IETagService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<IEditParameterAdapter<ODataEditRequest>>(),
            Substitute.For<IEditProcessor>());

        return new ODataCrudService(dependencies, NullLogger<ODataCrudLog>.Instance);
    }
}
