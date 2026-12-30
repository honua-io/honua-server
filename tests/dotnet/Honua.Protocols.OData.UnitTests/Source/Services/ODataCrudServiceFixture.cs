// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Protocols.OData.Tests.Services;

internal static class ODataCrudServiceFixture
{
    internal const int LayerId = 3;
    internal const long ObjectId = 42;

    internal static StubFeatureWriter SucceedingUpdateWriter()
        => new(FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(ObjectId)]));

    internal static Task<ODataCrudResult<Dictionary<string, object?>>> UpdateStoredRowAsync(
        StubFeatureWriter writer, MetadataV2Object resource, Dictionary<string, object?> attributes)
    {
        var reader = ReaderWithStoredRow(new Dictionary<string, object?> { ["name"] = "north", ["honua_source_id"] = 5L });
        var service = CreateCommittedService(reader, writer);
        return service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(attributes), "https://example.test",
                null, null, LayerId, false, resource, reader), CancellationToken.None);
    }

    internal static IFeatureReader ReaderWithStoredRow(Dictionary<string, object?> attributes)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), ObjectId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(Feature.Create(ObjectId, null, attributes.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase))));
        return reader;
    }

    internal static ParsedFeaturePayload Payload(Dictionary<string, object?> attributes)
        => new() { Attributes = attributes };

    internal static ODataCrudService CreateCommittedService(
        IFeatureReader reader, IFeatureWriter writer, Microsoft.AspNetCore.Http.IHttpContextAccessor? httpContextAccessor = null)
        => CreateCommittedService((reader, writer), NullLogger<ODataCrudLog>.Instance, httpContextAccessor);

    internal static ODataCrudService CreateCommittedServiceWithLogger(
        IFeatureReader reader, IFeatureWriter writer, ILogger<ODataCrudLog> logger)
        => CreateCommittedService((reader, writer), logger, null);

    private static ODataCrudService CreateCommittedService(
        (IFeatureReader Reader, IFeatureWriter Writer) store,
        ILogger<ODataCrudLog> logger,
        Microsoft.AspNetCore.Http.IHttpContextAccessor? httpContextAccessor)
    {
        var (reader, writer) = store;
        var adapter = Substitute.For<IEditParameterAdapter<ODataEditRequest>>();
        adapter.ProtocolName.Returns("OData");
        var editRequest = UnifiedEditRequest.WithCreates(ImmutableArray<EditFeature>.Empty);
        adapter.ConvertAsync(Arg.Any<ODataEditRequest>(), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(EditAdapterResult.Success(editRequest, EditTransaction.CreateSimple("tx", "OData", editRequest)));

        // ComputeETag(ReadOnlySpan<byte>) cannot be substituted. The create path
        // hashes the serialized payload with that overload after the insert commits.
        IETagService etag = new FixedETagService();

        var dependencies = new ODataCrudDependencies(
            Substitute.For<IResourceValidator>(),
            reader,
            writer,
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            etag,
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            adapter,
            new AcceptingEditProcessor(),
            httpContextAccessor);
        return new ODataCrudService(dependencies, logger);
    }

    internal static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource.aliased", Name = "aliased" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = MetadataV2SpatialReference.Wgs84
            },
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "objectid",
                    Type = MetadataV2FieldType.Integer,
                    Nullable = false,
                    SemanticRoles = ["id.primary"]
                }
            ]
        };

    internal static MetadataV2Object CreateNamedResource()
        => CreateResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true }],
        };

    internal sealed class FixedETagService : IETagService
    {
        public string ComputeETag<T>(T obj, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
            => "\"etag\"";

        public string ComputeETag(ReadOnlySpan<byte> data) => "\"etag\"";

        public string ComputeETag(string content) => "\"etag\"";

        public bool IsModified(string? ifNoneMatch, string currentETag) => true;

        public bool MatchesPrecondition(string? ifMatch, string currentETag) => true;

        public void SetCacheHeaders(Microsoft.AspNetCore.Http.HttpResponse response, string etag, DateTimeOffset? lastModified = null)
        {
        }
    }

    internal sealed class StubFeatureWriter(FeatureEditResult result) : IFeatureWriter
    {
        public FeatureEditBatch? AppliedBatch { get; private set; }

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            AppliedBatch = editBatch;
            return Task.FromResult(result);
        }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    // EditTransaction is a record struct. NSubstitute's Arg.Any<EditTransaction>()
    // formats a default value, and that value's uninitialized edit list throws.
    private sealed class AcceptingEditProcessor : IEditProcessor
    {
        public EditValidationResult ValidateEdit(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => EditValidationResult.Success();

        public UnifiedEditRequest OptimizeEdit(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => editRequest;

        public FeatureEditBatch ToFeatureEditBatch(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => FeatureEditBatch.Create(creates: ImmutableArray.Create(Feature.Create(0, null)));

        public TransactionValidationResult ValidateTransaction(EditTransaction transaction, MetadataV2Object resource)
            => TransactionValidationResult.Success();

        public EditExecutionStrategy DetermineExecutionStrategy(UnifiedEditRequest editRequest, MetadataV2Object resource)
            => new();

        public Task<EditPerformanceEstimate> EstimatePerformanceAsync(
            UnifiedEditRequest editRequest,
            MetadataV2Object resource,
            CancellationToken cancellationToken)
            => Task.FromResult(new EditPerformanceEstimate());
    }
}
