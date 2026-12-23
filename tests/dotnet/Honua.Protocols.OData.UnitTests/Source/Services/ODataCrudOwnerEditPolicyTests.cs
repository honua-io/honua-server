// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.OwnerEdit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed partial class ODataCrudOwnerEditPolicyTests
{
    private const int RouteLayerId = 1;
    private const int StorageLayerId = 7;
    private const string NonOwnerDenial =
        "Feature is owned by another principal and cannot be modified under the owner-based edit policy.";
    private const string AnonymousDenial =
        "Anonymous edits are not permitted while an owner-based edit policy is active.";

    private static readonly MetadataV2OwnerEditPolicy Policy = OwnerEditTestFixtures.Policy;

    [UnitTest]
    public async Task Update_ReplacementWithMaskedProtectedFields_UsesPreservingWriterContract()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));
        var resource = Resource(null) with
        {
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" },
            SchemaFields =
            [
                new() { Name = "name", Type = MetadataV2FieldType.String, Editable = true },
                new() { Name = "description", Type = MetadataV2FieldType.String, Editable = true },
                new() { Name = "code", Type = MetadataV2FieldType.String, Editable = false },
                new() { Name = "globalid", Type = MetadataV2FieldType.String, Editable = true }
            ]
        };

        var result = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId, 42, Payload("After"), "https://example.test", null, null,
            StorageLayerId, true, resource, reader), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var update = writer.LastBatch.Updates.Should().ContainSingle().Which;
        update.PreserveOmittedMaskedAttributes.Should().BeFalse();
        update.PreservedAttributeNames.Should().BeEquivalentTo(["code", "globalid"]);
        update.ExplicitAttributeRemovals.Should().BeEmpty();
        update.Attributes.Should().NotContainKey("code").And.NotContainKey("globalid");
        update.PreserveOmittedGeometry.Should().BeFalse();
    }

    [UnitTest]
    public async Task UpdateAndDelete_NonOwner_AreDeniedBeforeTheWrite()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("bob", admin: false));

        var updated = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId, 42, Payload("After"), "https://example.test", null, null, StorageLayerId, false, Resource(Policy), reader), CancellationToken.None);
        var deleted = await service.DeleteFeatureAsync(new ODataDeleteRequest(
            RouteLayerId, 42, null, null, StorageLayerId, Resource(Policy), reader), CancellationToken.None);

        updated.IsSuccess.Should().BeFalse();
        deleted.IsSuccess.Should().BeFalse();
        updated.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        deleted.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        updated.ErrorMessage.Should().Be(NonOwnerDenial);
        deleted.ErrorMessage.Should().Be(NonOwnerDenial);
        updated.ErrorMessage.Should().NotContain("alice");
        writer.ApplyCount.Should().Be(0);
        reader.QueryCount.Should().Be(2);
    }

    [UnitTest]
    public async Task Update_Owner_SucceedsAndPreservesTheStoredOwner()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));

        var updated = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId, 42, Payload("After"), "https://example.test", null, null, StorageLayerId, false, Resource(Policy), reader), CancellationToken.None);

        updated.IsSuccess.Should().BeTrue();
        updated.StatusCode.Should().Be(StatusCodes.Status200OK);
        writer.ApplyCount.Should().Be(1);
        writer.LastBatch.Updates.Should().ContainSingle();
        writer.LastBatch.Updates[0].Attributes["owner"].Should().Be("alice");
        writer.LastBatch.Updates[0].Attributes["name"].Should().Be("After");
    }

    [UnitTest]
    public async Task Update_Admin_BypassesWithoutReadingTheOwner()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("carol", admin: true));

        var updated = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId, 42, Payload("After"), "https://example.test", null, null, StorageLayerId, false, Resource(Policy), reader), CancellationToken.None);

        updated.IsSuccess.Should().BeTrue();
        writer.ApplyCount.Should().Be(1);
        reader.QueryCount.Should().Be(0);
        writer.LastBatch.Updates[0].Attributes.ContainsKey("owner").Should().BeFalse();
    }

    [UnitTest]
    public async Task Create_Anonymous_IsDeniedWithoutReading()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, httpContext: null);

        var created = await service.CreateFeatureAsync(new ODataCreateRequest(RouteLayerId, Payload("Created"), "https://example.test", StorageLayerId, Resource(Policy), reader), CancellationToken.None);

        created.IsSuccess.Should().BeFalse();
        created.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        created.ErrorMessage.Should().Be(AnonymousDenial);
        writer.ApplyCount.Should().Be(0);
        reader.QueryCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Create_StampsTheOwner_AndADisabledPolicyDoesNot()
    {
        var stampedReader = new OwnerReader();
        var stampedWriter = new CapturingWriter();
        var stamped = CreateService(stampedReader, stampedWriter, Principal("alice", admin: false));
        var created = await stamped.CreateFeatureAsync(new ODataCreateRequest(RouteLayerId, Payload("Created"), "https://example.test", StorageLayerId, Resource(Policy), stampedReader), CancellationToken.None);

        created.IsSuccess.Should().BeTrue();
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        stampedWriter.ApplyCount.Should().Be(1);
        stampedReader.QueryCount.Should().Be(0);
        stampedWriter.LastBatch.Creates[0].Attributes["owner"].Should().Be("alice");

        var openReader = new OwnerReader();
        var openWriter = new CapturingWriter();
        var open = CreateService(openReader, openWriter, httpContext: null);
        var unstamped = await open.CreateFeatureAsync(new ODataCreateRequest(RouteLayerId, Payload("Created"), "https://example.test", StorageLayerId, Resource(Policy with { Enabled = false }), openReader), CancellationToken.None);

        unstamped.IsSuccess.Should().BeTrue();
        openWriter.ApplyCount.Should().Be(1);
        openReader.QueryCount.Should().Be(0);
        openWriter.LastBatch.Creates[0].Attributes.ContainsKey("owner").Should().BeFalse();
    }

    private enum SubtypeUpdateMode
    {
        Partial,
        MaskedPartial,
        Replace
    }

    [UnitTest]
    public async Task Update_OmittedSubtypeField_UsesTheStoredSubtypeDomain()
    {
        var (updated, applyCount) = await RunSubtypeDomainUpdateAsync(SubtypeUpdateMode.Partial);
        updated.IsSuccess.Should().BeTrue();
        applyCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Update_OmittedMaskedSubtypeField_KeepsTheFieldsOwnDomain()
    {
        var (updated, applyCount) = await RunSubtypeDomainUpdateAsync(SubtypeUpdateMode.MaskedPartial);
        updated.IsSuccess.Should().BeFalse();
        updated.ErrorMessage.Should().Contain("name").And.NotContain("Subtype");
        applyCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Update_ReplacingRowWithOmittedSubtypeField_RejectsSubtypeOnlyValue()
    {
        var (updated, applyCount) = await RunSubtypeDomainUpdateAsync(SubtypeUpdateMode.Replace);
        updated.IsSuccess.Should().BeFalse();
        applyCount.Should().Be(0);
    }

    private static async Task<(ODataCrudResult<Dictionary<string, object?>> Result, int ApplyCount)> RunSubtypeDomainUpdateAsync(
        SubtypeUpdateMode mode)
    {
        var stored = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("kind", 2L));
        if (mode == SubtypeUpdateMode.MaskedPartial)
        {
            stored = stored with { Attributes = stored.Attributes.Remove("kind"), EditValidationAttributes = stored.Attributes };
        }

        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(default, default, default).ReturnsForAnyArgs((Feature?)stored);
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(QueryResult<Feature>.Create(1, [stored]));
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));
        var updated = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId, 42, Payload("Y"), "https://example.test", null, null, StorageLayerId, mode == SubtypeUpdateMode.Replace, SubtypedResource(), reader), CancellationToken.None);
        return (updated, writer.ApplyCount);
    }

    private static MetadataV2Object SubtypedResource()
        => Resource(null) with
        {
            SchemaFields =
            [
                new() { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Domain = Honua.TestKit.MetadataV2FieldDomainFixtures.CodedValue("X") },
                new() { Name = "kind", Type = MetadataV2FieldType.Integer, Editable = true }
            ],
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "kind",
                Subtypes =
                [
                    new MetadataV2Subtype
                    {
                        Code = JsonElement.Parse("2"),
                        Name = "Service",
                        FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
                        {
                            ["name"] = new() { Domain = Honua.TestKit.MetadataV2FieldDomainFixtures.CodedValue("Y") }
                        }
                    }
                ]
            }
        };

    private static ParsedFeaturePayload Payload(string name)
        => new() { Attributes = new Dictionary<string, object?> { ["name"] = name } };

    private static MetadataV2Object Resource(MetadataV2OwnerEditPolicy? policy)
        => OwnerEditTestFixtures.CitiesResource(policy);

    private static DefaultHttpContext Principal(string subject, bool admin)
        => admin ? OwnerEditTestFixtures.Principal(subject, "admin") : OwnerEditTestFixtures.Principal(subject);

    private static ODataCrudService CreateService(IFeatureReader reader, IFeatureWriter writer, HttpContext? httpContext)
    {
        var dependencies = new ODataCrudDependencies(
            Substitute.For<IResourceValidator>(),
            reader,
            writer,
            Substitute.For<IGeometryService>(),
            new NullCrsRegistry(),
            new FixedETagService(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FixedHttpContextAccessor(httpContext));
        return new ODataCrudService(dependencies, NullLogger<ODataCrudLog>.Instance);
    }

    private sealed class FixedHttpContextAccessor(HttpContext? context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    private sealed class NullCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    private sealed class FixedETagService : IETagService
    {
        public string ComputeETag<T>(T obj, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
            => "\"etag\"";

        public string ComputeETag(ReadOnlySpan<byte> data) => "\"etag\"";

        public string ComputeETag(string content) => "\"etag\"";

        public bool IsModified(string? ifNoneMatch, string currentETag) => true;

        public bool MatchesPrecondition(string? ifMatch, string currentETag) => true;

        public void SetCacheHeaders(HttpResponse response, string etag, DateTimeOffset? lastModified = null)
        {
        }
    }

    private sealed class CapturingWriter : IFeatureWriter
    {
        public int ApplyCount { get; private set; }

        public FeatureEditBatch LastBatch { get; private set; }

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            LastBatch = editBatch;
            var created = editBatch.Creates.IsDefaultOrEmpty ? 0 : editBatch.Creates.Length;
            var updated = editBatch.Updates.IsDefaultOrEmpty ? 0 : editBatch.Updates.Length;
            var deleted = editBatch.Deletes.IsDefaultOrEmpty ? 0 : editBatch.Deletes.Length;
            return Task.FromResult(FeatureEditResult.Success(
                created,
                updated,
                deleted,
                createdIds: created > 0 ? ImmutableArray.Create(77L) : default,
                createResults: created > 0 ? ImmutableArray.Create(EditOperationResult.Success(77)) : default,
                updateResults: updated > 0 ? ImmutableArray.Create(EditOperationResult.Success(42)) : default,
                deleteResults: deleted > 0 ? ImmutableArray.Create(EditOperationResult.Success(42)) : default));
        }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class OwnerReader : IFeatureReader
    {
        public int QueryCount { get; private set; }

        public Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => Task.FromResult<Feature?>(featureId == 42 ? Named(42) : null);

        public Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        {
            QueryCount++;
            var features = ImmutableArray.CreateBuilder<Feature>();
            if (query.ObjectIds is { } ids)
            {
                foreach (var id in ids)
                {
                    features.Add(Feature.Create(
                        id,
                        null,
                        ImmutableDictionary.CreateRange(new Dictionary<string, object?> { ["owner"] = "alice", ["name"] = "visible" })));
                }
            }

            return Task.FromResult(QueryResult<Feature>.Create(features.Count, features.ToImmutable()));
        }

        public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(
            int layerId,
            FeatureQuery query,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TemporalExtentResult?> GetTemporalExtentAsync(
            int layerId,
            string fieldName,
            TemporalPropertyType propertyType,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<QueryResult<Feature>> QueryTopFeaturesAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(
            int layerId,
            FeatureQuery query,
            DateBinDefinition dateBin,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(
            int layerId,
            FeatureQuery query,
            BinDefinition binDefinition,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(
            int layerId,
            FeatureQuery query,
            H3AggregationQuery h3Query,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private static Feature Named(long id)
            => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty.Add("name", "visible"));
    }
}
