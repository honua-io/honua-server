// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerEditsIdempotencyAndDoSWave3Tests
{
    private const string ServiceId = "wave3-svc";

    private static readonly MethodInfo HandleServiceApplyEditsMethod = typeof(FeatureServerEndpoints)
        .GetMethod("HandleServiceApplyEdits", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly MethodInfo HandleDeleteFeaturesMethod = typeof(FeatureServerEndpoints)
        .GetMethod("HandleDeleteFeatures", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly MethodInfo HandleCalculateMethod = typeof(FeatureServerEndpoints)
        .GetMethod("HandleCalculate", BindingFlags.Static | BindingFlags.NonPublic)!;

    // ─── DOS-2: Service-level applyEdits caps & O(N) coalescing ────────────────

    [UnitTest]
    public void ValidateServiceLayerEditsLimits_ExceedingEntriesDistinctLayersOrCumulativeEdits_ReturnsError()
    {
        var editLimits = new EditLimits { MaxFeaturesPerEdit = 5, MaxEditsPerTransaction = 5 };

        var tooManyEntries = Enumerable.Range(0, 6)
            .Select(_ => new ServiceLayerEdits { Id = 0, Deletes = [1L] })
            .ToArray();
        FeatureServerEndpoints.ValidateServiceLayerEditsLimits(tooManyEntries, editLimits, maxLayers: 10)
            .Should().Contain("maximum of 5 layer edit entries");

        var tooManyLayers = new[]
        {
            new ServiceLayerEdits { Id = 0, Deletes = [1L] },
            new ServiceLayerEdits { Id = 1, Deletes = [2L] },
            new ServiceLayerEdits { Id = 2, Deletes = [3L] }
        };
        FeatureServerEndpoints.ValidateServiceLayerEditsLimits(tooManyLayers, editLimits, maxLayers: 2)
            .Should().Contain("more than 2 distinct layers");

        var cumulativeOverLimit = new[]
        {
            new ServiceLayerEdits { Id = 0, Deletes = [1L, 2L, 3L] },
            new ServiceLayerEdits { Id = 1, Deletes = [4L, 5L, 6L] }
        };
        FeatureServerEndpoints.ValidateServiceLayerEditsLimits(cumulativeOverLimit, editLimits, maxLayers: 10)
            .Should().Contain("Total edits (6) exceed the maximum allowed per transaction (5)");

        var atLimit = new[]
        {
            new ServiceLayerEdits { Id = 0, Deletes = [1L, 2L, 3L] },
            new ServiceLayerEdits { Id = 1, Deletes = [4L, 5L] }
        };
        FeatureServerEndpoints.ValidateServiceLayerEditsLimits(atLimit, editLimits, maxLayers: 2)
            .Should().BeNull();
    }

    [UnitTest]
    public void CoalesceServiceLayerEdits_ManyDuplicateLayerEntries_MergesInLinearTimePreservingOrder()
    {
        const int entryCount = 2500;
        var entries = new ServiceLayerEdits[entryCount];
        for (var i = 0; i < entryCount; i++)
        {
            entries[i] = new ServiceLayerEdits
            {
                Id = i % 2 == 0 ? 0 : 1,
                Deletes = [(long)(i + 1)]
            };
        }

        var merged = FeatureServerEndpoints.CoalesceServiceLayerEdits(entries);

        merged.Select(static layer => layer.Id).Should().Equal(0, 1);
        merged[0].Deletes.Should().HaveCount(1250);
        merged[1].Deletes.Should().HaveCount(1250);
        merged[0].Deletes![0].Should().Be(1L);
        merged[0].Deletes![^1].Should().Be(2499L);
        merged[1].Deletes![0].Should().Be(2L);
        merged[1].Deletes![^1].Should().Be(2500L);
    }

    [UnitTest]
    public async Task HandleServiceApplyEdits_CumulativeEditsExceedingLimit_Returns400BeforeWriting()
    {
        using var harness = new FeatureServerWave3Harness(
            new LimitsOptions { Edits = new EditLimits { MaxFeaturesPerEdit = 10, MaxEditsPerTransaction = 3 } });

        var body = """
            [
              {"id":0,"adds":[{"attributes":{"name":"a"}},{"attributes":{"name":"b"}}]},
              {"id":1,"adds":[{"attributes":{"name":"c"}},{"attributes":{"name":"d"}}]}
            ]
            """;
        var (status, responseBody) = await harness.PostServiceApplyEditsAsync(body, queryString: "?rollbackOnFailure=false");

        AssertGeoServicesError(status, responseBody, StatusCodes.Status400BadRequest);
        responseBody.Should().Contain("Total edits (4) exceed the maximum allowed per transaction (3)");
        harness.Writer.ApplyCallCount.Should().Be(0);
    }

    // ─── Store: Calculate & Service receipt round-trip + cross-format conflict ─

    [UnitTest]
    public async Task DistributedApplyEditsIdempotencyStore_CalculateAndServiceReceipts_RoundTripAndDetectCrossFormatReuse()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
        var caller = new IdempotencyCaller("none", "alice");
        var calcFp = ApplyEditsRequestFingerprint.Of("calculate", new Dictionary<string, StringValues>
        {
            ["where"] = "status='pending'",
            ["calcExpression"] = "[{\"field\":\"status\",\"value\":\"done\"}]"
        });
        var calcScope = new ApplyEditsIdempotencyScope(ServiceId, 0, caller, new ApplyEditsRequestIdentity("shared-key", calcFp));

        var token = await store.TryReserveAsync(calcScope);
        token.Should().NotBeNull();
        (await store.SetCalculateAsync(calcScope, token!, new CalculateResponse { Success = true, UpdatedFeatureCount = 10 }))
            .Should().BeTrue();

        var replayedCalc = await store.TryGetCalculateAsync(calcScope);
        replayedCalc.Should().NotBeNull();
        replayedCalc!.IsFor(calcScope).Should().BeTrue();
        replayedCalc.Response.UpdatedFeatureCount.Should().Be(10);

        // Reusing the same key for applyEdits on the same layer must report a mismatch, not replay.
        var applyScope = new ApplyEditsIdempotencyScope(
            ServiceId, 0, caller, new ApplyEditsRequestIdentity("shared-key", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));
        var crossFormat = await store.TryGetAsync(applyScope);
        crossFormat.Should().NotBeNull();
        crossFormat!.IsFor(applyScope).Should().BeFalse();

        // Service-level receipt round-trip at layerId = -1.
        var serviceOptions = new ApplyEditsRequest { RollbackOnFailure = false };
        var layers = new[] { new ServiceLayerEdits { Id = 0, Deletes = [1L] } };
        var serviceScope = new ApplyEditsIdempotencyScope(
            ServiceId,
            FeatureServerEndpoints.ServiceEditsIdempotencyLayerId,
            caller,
            new ApplyEditsRequestIdentity(
                FeatureServerEndpoints.ServiceEditsIdempotencyKey("svc-key"),
                ApplyEditsRequestFingerprint.Of(serviceOptions, layers)));
        var svcToken = await store.TryReserveAsync(serviceScope);
        svcToken.Should().NotBeNull();
        var recordedService = new[]
        {
            new ServiceLayerEditResult
            {
                Id = 0,
                AddResults = [],
                UpdateResults = [],
                DeleteResults = [new EditResult { ObjectId = 1, Success = true }]
            }
        };
        (await store.SetServiceEditsAsync(serviceScope, svcToken!, recordedService)).Should().BeTrue();

        var replayedService = await store.TryGetServiceEditsAsync(serviceScope);
        replayedService.Should().NotBeNull();
        replayedService!.IsFor(serviceScope).Should().BeTrue();
        replayedService.Response.Should().ContainSingle().Which.DeleteResults.Should().ContainSingle().Which.ObjectId.Should().Be(1);
    }

    // ─── CONC-3 / PR-3: Filtered deleteFeatures operation-level idempotency ────

    [UnitTest]
    public async Task HandleDeleteFeatures_FilteredDeleteRetryAfterZeroMatchesAndReusedKey_ReplaysOriginalAndRejectsConflict()
    {
        using var harness = new FeatureServerWave3Harness();
        harness.SetQueryResults(
            Feature.Create(10, null, new Dictionary<string, object?> { ["objectid"] = 10L, ["name"] = "expired" }.ToImmutableDictionary()),
            Feature.Create(20, null, new Dictionary<string, object?> { ["objectid"] = 20L, ["name"] = "expired" }.ToImmutableDictionary()));

        // Attempt 1: matches [10, 20], deletes them, and records the operation-level receipt.
        var (status1, body1) = await harness.PostFilteredDeleteAsync("name='expired'", idempotencyKey: "del-k1");
        status1.Should().Be(StatusCodes.Status200OK, body1);
        var resp1 = JsonSerializer.Deserialize(body1, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        resp1.DeleteResults.Should().HaveCount(2);
        resp1.DeleteResults!.Select(static r => r.ObjectId).Should().Equal(10L, 20L);
        var queriesAfterFirst = harness.QueryCallCount;
        queriesAfterFirst.Should().BeGreaterThan(0);
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Now Attempt 1 has deleted those rows, so the DB returns 0 rows.
        harness.SetQueryResults();

        // Attempt 2 (retry with same Idempotency-Key and filter): must replay [10, 20] WITHOUT querying!
        var (status2, body2) = await harness.PostFilteredDeleteAsync("name='expired'", idempotencyKey: "del-k1");
        status2.Should().Be(StatusCodes.Status200OK, body2);
        var resp2 = JsonSerializer.Deserialize(body2, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        resp2.DeleteResults.Should().HaveCount(2);
        resp2.DeleteResults!.Select(static r => r.ObjectId).Should().Equal(10L, 20L);
        harness.QueryCallCount.Should().Be(queriesAfterFirst, "replay must short-circuit before querying candidate rows");
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Attempt 3 (reused key with a DIFFERENT 0-match filter): must return 409 Conflict!
        var (status3, body3) = await harness.PostFilteredDeleteAsync("1=0", idempotencyKey: "del-k1");
        AssertGeoServicesConflict(status3, body3);
        harness.QueryCallCount.Should().Be(queriesAfterFirst);
        harness.Writer.TransactionCommitCount.Should().Be(1);
    }

    [UnitTest]
    public async Task HandleDeleteFeatures_ZeroMatchFilteredDeleteWithKey_RecordsReceiptAndRejectsReusedKey()
    {
        using var harness = new FeatureServerWave3Harness();
        harness.SetQueryResults();

        var (status1, body1) = await harness.PostFilteredDeleteAsync("name='none'", idempotencyKey: "del-empty-k1");
        status1.Should().Be(StatusCodes.Status200OK, body1);
        var resp1 = JsonSerializer.Deserialize(body1, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        resp1.Success.Should().BeTrue();
        resp1.DeleteResults.Should().BeEmpty();
        harness.QueryCallCount.Should().Be(1);

        // Even if matching rows arrive later, retrying the same key replays the empty result.
        harness.SetQueryResults(
            Feature.Create(99, null, new Dictionary<string, object?> { ["objectid"] = 99L, ["name"] = "none" }.ToImmutableDictionary()));

        var (status2, body2) = await harness.PostFilteredDeleteAsync("name='none'", idempotencyKey: "del-empty-k1");
        status2.Should().Be(StatusCodes.Status200OK, body2);
        var resp2 = JsonSerializer.Deserialize(body2, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        resp2.DeleteResults.Should().BeEmpty();
        harness.QueryCallCount.Should().Be(1);
        harness.Writer.TransactionCommitCount.Should().Be(0);

        // Reusing the key with a different filter must return 409 Conflict.
        var (status3, body3) = await harness.PostFilteredDeleteAsync("name='other'", idempotencyKey: "del-empty-k1");
        AssertGeoServicesConflict(status3, body3);
    }

    // ─── CONC-3 / PR-3: calculate operation-level idempotency ──────────────────

    [UnitTest]
    public async Task HandleCalculate_RetryAfterZeroMatchesOrBatchCountGrowth_ReplaysOriginalReceiptWithoutRequerying()
    {
        using var harness = new FeatureServerWave3Harness(
            new LimitsOptions { Edits = new EditLimits { MaxFeaturesPerEdit = 2, MaxEditsPerTransaction = 10 } });
        harness.SetQueryResults(
            Feature.Create(1, null, new Dictionary<string, object?> { ["objectid"] = 1L, ["name"] = "pending" }.ToImmutableDictionary()),
            Feature.Create(2, null, new Dictionary<string, object?> { ["objectid"] = 2L, ["name"] = "pending" }.ToImmutableDictionary()));

        const string expr = """[{"field":"name","value":"done"}]""";

        // Attempt 1: 2 rows (1 batch) updated and recorded under the operation-level key.
        var (status1, body1) = await harness.PostCalculateAsync("name='pending'", expr, idempotencyKey: "calc-k1");
        status1.Should().Be(StatusCodes.Status200OK, body1);
        var resp1 = JsonSerializer.Deserialize(body1, FeatureServerJsonContext.Default.CalculateResponse)!;
        resp1.Success.Should().BeTrue();
        resp1.UpdatedFeatureCount.Should().Be(2);
        var queriesAfterFirst = harness.QueryCallCount;
        queriesAfterFirst.Should().BeGreaterThan(0);
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Case A: 0-match retry after Attempt 1 mutated all rows -> must replay updatedFeatureCount=2 without querying!
        harness.SetQueryResults();
        var (status2, body2) = await harness.PostCalculateAsync("name='pending'", expr, idempotencyKey: "calc-k1");
        status2.Should().Be(StatusCodes.Status200OK, body2);
        var resp2 = JsonSerializer.Deserialize(body2, FeatureServerJsonContext.Default.CalculateResponse)!;
        resp2.UpdatedFeatureCount.Should().Be(2);
        harness.QueryCallCount.Should().Be(queriesAfterFirst);
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Case B: Batch-count growth (5 new matching rows = 3 batches) -> must STILL replay updatedFeatureCount=2 without applying batch 2+!
        harness.SetQueryResults(
            Enumerable.Range(10, 5)
                .Select(id => Feature.Create(id, null, new Dictionary<string, object?> { ["objectid"] = (long)id, ["name"] = "pending" }.ToImmutableDictionary()))
                .ToArray());
        var (status3, body3) = await harness.PostCalculateAsync("name='pending'", expr, idempotencyKey: "calc-k1");
        status3.Should().Be(StatusCodes.Status200OK, body3);
        var resp3 = JsonSerializer.Deserialize(body3, FeatureServerJsonContext.Default.CalculateResponse)!;
        resp3.UpdatedFeatureCount.Should().Be(2);
        harness.QueryCallCount.Should().Be(queriesAfterFirst);
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Case C: Reused key with a different 0-match filter -> must return 409 Conflict!
        harness.SetQueryResults();
        var (status4, body4) = await harness.PostCalculateAsync("1=0", expr, idempotencyKey: "calc-k1");
        AssertGeoServicesConflict(status4, body4);
        harness.QueryCallCount.Should().Be(queriesAfterFirst);
    }

    // ─── CONC-4 / PR-4: Unified service-level applyEdits idempotency receipt ───

    [UnitTest]
    public async Task HandleServiceApplyEdits_RollbackFalse_ReplaysExactRetryAndRejectsDisjointOrModifiedLayerReuse()
    {
        using var harness = new FeatureServerWave3Harness();

        const string initialBody = """
            [
              {"id":0,"adds":[{"attributes":{"name":"alpha"}}]},
              {"id":1,"adds":[{"attributes":{"name":"beta"}}]}
            ]
            """;

        // Attempt 1: rollbackOnFailure=false commits layer 0 and layer 1.
        var (status1, body1) = await harness.PostServiceApplyEditsAsync(
            initialBody, queryString: "?rollbackOnFailure=false", idempotencyKey: "svc-k1");
        status1.Should().Be(StatusCodes.Status200OK, body1);
        var resp1 = JsonSerializer.Deserialize(body1, FeatureServerJsonContext.Default.ServiceLayerEditResultArray)!;
        resp1.Select(static l => l.Id).Should().Equal(0, 1);
        harness.Writer.TransactionCommitCount.Should().Be(2);

        // Attempt 2: exact retry replays recorded ServiceLayerEditResult[] with zero new writes.
        var (status2, body2) = await harness.PostServiceApplyEditsAsync(
            initialBody, queryString: "?rollbackOnFailure=false", idempotencyKey: "svc-k1");
        status2.Should().Be(StatusCodes.Status200OK, body2);
        var resp2 = JsonSerializer.Deserialize(body2, FeatureServerJsonContext.Default.ServiceLayerEditResultArray)!;
        resp2.Select(static l => l.Id).Should().Equal(0, 1);
        resp2[0].AddResults![0].ObjectId.Should().Be(resp1[0].AddResults![0].ObjectId);
        resp2[1].AddResults![0].ObjectId.Should().Be(resp1[1].AddResults![0].ObjectId);
        harness.Writer.TransactionCommitCount.Should().Be(2);

        // Attempt 3: reusing key with disjoint layer [layer 0, layer 2] must return 409 Conflict and write NOTHING to layer 2!
        const string disjointBody = """
            [
              {"id":0,"adds":[{"attributes":{"name":"alpha"}}]},
              {"id":2,"adds":[{"attributes":{"name":"gamma"}}]}
            ]
            """;
        var (status3, body3) = await harness.PostServiceApplyEditsAsync(
            disjointBody, queryString: "?rollbackOnFailure=false", idempotencyKey: "svc-k1");
        AssertGeoServicesConflict(status3, body3);
        harness.Writer.TransactionCommitCount.Should().Be(2, "reused key must never commit edits to a disjoint layer");

        // Attempt 4: reusing key with modified layer 1 must return 409 Conflict (NOT 200 with swallowed error!).
        const string modifiedLayer1Body = """
            [
              {"id":0,"adds":[{"attributes":{"name":"alpha"}}]},
              {"id":1,"adds":[{"attributes":{"name":"delta"}}]}
            ]
            """;
        var (status4, body4) = await harness.PostServiceApplyEditsAsync(
            modifiedLayer1Body, queryString: "?rollbackOnFailure=false", idempotencyKey: "svc-k1");
        AssertGeoServicesConflict(status4, body4);
        harness.Writer.TransactionCommitCount.Should().Be(2);
    }

    [UnitTest]
    public async Task HandleServiceApplyEdits_RollbackTrueThenReusedWithRollbackFalseOrSingleLayer_Returns409()
    {
        using var harness = new FeatureServerWave3Harness();

        const string twoLayerBody = """
            [
              {"id":0,"adds":[{"attributes":{"name":"tx-a"}}]},
              {"id":1,"adds":[{"attributes":{"name":"tx-b"}}]}
            ]
            """;

        // Attempt 1: rollbackOnFailure=true (shared transaction) commits both layers.
        var (status1, body1) = await harness.PostServiceApplyEditsAsync(
            twoLayerBody, queryString: "?rollbackOnFailure=true", idempotencyKey: "svc-mode-k1");
        status1.Should().Be(StatusCodes.Status200OK, body1);
        harness.Writer.TransactionApplyCallCount.Should().Be(2);
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Attempt 2: reuse same key with rollbackOnFailure=false -> must return 409 Conflict, NOT double-apply!
        var (status2, body2) = await harness.PostServiceApplyEditsAsync(
            twoLayerBody, queryString: "?rollbackOnFailure=false", idempotencyKey: "svc-mode-k1");
        AssertGeoServicesConflict(status2, body2);
        harness.Writer.ApplyCallCount.Should().Be(0);
        harness.Writer.TransactionApplyCallCount.Should().Be(2);

        // Attempt 3: reuse same key with single layer [layer 0] -> must return 409 Conflict!
        const string singleLayerBody = """[{"id":0,"adds":[{"attributes":{"name":"tx-a"}}]}]""";
        var (status3, body3) = await harness.PostServiceApplyEditsAsync(
            singleLayerBody, queryString: "?rollbackOnFailure=true", idempotencyKey: "svc-mode-k1");
        AssertGeoServicesConflict(status3, body3);
        harness.Writer.TransactionCommitCount.Should().Be(1);
    }

    [UnitTest]
    public async Task HandleServiceApplyEdits_SingleLayerDoesNotCollideWithStandaloneLayerKey()
    {
        using var harness = new FeatureServerWave3Harness();

        const string serviceSingleLayer = """[{"id":0,"adds":[{"attributes":{"name":"from-service"}}]}]""";
        var (svcStatus, svcBody) = await harness.PostServiceApplyEditsAsync(
            serviceSingleLayer, queryString: "?rollbackOnFailure=false", idempotencyKey: "same-raw-key");
        svcStatus.Should().Be(StatusCodes.Status200OK, svcBody);
        harness.Writer.TransactionCommitCount.Should().Be(1);

        // Standalone layer 0 applyEdits with the exact same raw key must NOT collide with the service-level receipt.
        var standaloneResult = await harness.InvokeStandaloneLayerApplyEditsAsync(
            layerId: 0,
            new ApplyEditsRequest
            {
                Adds = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["name"] = "from-layer" } }]
            },
            idempotencyKey: "same-raw-key");

        standaloneResult.Status.Should().Be(StatusCodes.Status200OK, standaloneResult.Body);
        var layerResp = JsonSerializer.Deserialize(standaloneResult.Body, FeatureServerJsonContext.Default.ApplyEditsResponse)!;
        layerResp.Success.Should().BeTrue();
        harness.Writer.TransactionCommitCount.Should().Be(2);
    }

    // ─── Helpers ───────────────────────────────────────────────────────────────

    private static void AssertGeoServicesConflict(int httpStatusCode, string body)
        => AssertGeoServicesError(httpStatusCode, body, StatusCodes.Status409Conflict);

    private static void AssertGeoServicesError(int httpStatusCode, string body, int expectedErrorCode)
    {
        // GeoServices REST returns errors either as matching HTTP status or GSR envelope { error: { code: N } }.
        if (httpStatusCode == expectedErrorCode)
        {
            return;
        }

        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue($"expected error envelope, got: {body}");
        error.GetProperty("code").GetInt32().Should().Be(expectedErrorCode, body);
    }

    private sealed class FeatureServerWave3Harness : IDisposable
    {
        private readonly LimitsOptions _limits;
        private readonly DistributedApplyEditsIdempotencyStore _idempotencyStore;
        private readonly IMetadataV2GraphProvider _graphProvider;
        private readonly IResourceValidator _resourceValidator;
        private readonly ILicenseEntitlementService _licenseService;
        private readonly ICommonQueryValidator _queryValidator;
        private readonly IFilterExpressionService _filterService;
        private readonly IFeatureReader _reader;
        private readonly HttpContextAccessor _httpContextAccessor = new();
        private readonly FeatureServerEditsHandler _editsHandler;
        private readonly ServiceProvider _services;
        private Feature[] _queryItems = [];

        public StubFeatureWriter Writer { get; } = new();

        public int QueryCallCount { get; private set; }

        public FeatureServerWave3Harness(LimitsOptions? limits = null)
        {
            _limits = limits ?? new LimitsOptions();
            _idempotencyStore = new DistributedApplyEditsIdempotencyStore(
                new InMemoryIdempotencyReservationStore(),
                NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

            var service = new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = ServiceId, Name = ServiceId },
                AccessPolicy = new AccessPolicy { AllowAnonymous = true },
                EnabledProtocols = [ServiceProtocols.FeatureServer],
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
            };

            var resources = new MetadataV2Object[3];
            var bindings = new MetadataV2StorageBinding[3];
            var publications = new MetadataV2Layer[3];
            for (var i = 0; i < 3; i++)
            {
                resources[i] = new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = $"res-{i}", Name = $"layer_{i}" },
                    AccessPolicy = new AccessPolicy { AllowAnonymous = true },
                    StorageBindingIds = [$"bind-{i}"],
                    PrimaryStorageBindingId = $"bind-{i}",
                    SchemaFields =
                    [
                        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }
                    ],
                    Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.None },
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
                };
                bindings[i] = new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = $"bind-{i}", Name = $"bind-{i}" },
                    ResourceId = $"res-{i}",
                    Locator = "features",
                    StorageLayerId = 100 + i,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
                };
                publications[i] = new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{i}", Name = $"layer_{i}" },
                    ServiceId = ServiceId,
                    ResourceId = $"res-{i}",
                    StorageBindingId = $"bind-{i}",
                    LayerIndex = i,
                    Capabilities = ["Query", "Create", "Update", "Delete", "Editing"],
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
                };
            }

            var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
            {
                Revision = 1,
                Services = [service],
                Resources = resources,
                StorageBindings = bindings,
                Publications = publications
            }, "wave3-test", DateTimeOffset.UnixEpoch);

            _graphProvider = Substitute.For<IMetadataV2GraphProvider>();
            _graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

            _resourceValidator = Substitute.For<IResourceValidator>();
            _resourceValidator.ValidateServiceV2Async(ServiceId, Arg.Any<CancellationToken>())
                .Returns(ResourceValidationResult.Success(service, snapshot));
            _resourceValidator.ValidateServiceV2Async(ServiceId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(ResourceValidationResult.Success(service, snapshot));
            for (var i = 0; i < 3; i++)
            {
                var idx = i;
                var triple = new MetadataV2ServiceLayerTriple(service, publications[idx], resources[idx])
                {
                    StorageLayerId = 100 + idx,
                    Snapshot = snapshot
                };
                var valid = ResourceValidationResult.Success(triple, snapshot);
                _resourceValidator.ValidateServiceLayerV2Async(ServiceId, idx, Arg.Any<CancellationToken>()).Returns(valid);
                _resourceValidator.ValidateServiceLayerV2Async(ServiceId, idx, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(valid);
            }

            _licenseService = Substitute.For<ILicenseEntitlementService>();
            _licenseService.CheckEntitlement(Arg.Any<string>())
                .Returns(call => new LicenseEntitlementDecision(
                    call.Arg<string>(),
                    IsActive: true,
                    HonuaEdition.Enterprise,
                    LicenseValidationState.Valid,
                    RequiredEdition: null,
                    UpgradeMessage: string.Empty));

            _queryValidator = Substitute.For<ICommonQueryValidator>();
            _queryValidator.ValidateAllowedParameters(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlySet<string>>())
                .Returns(ValidationResult.Success());

            _filterService = Substitute.For<IFilterExpressionService>();
            _filterService.Parse(FilterLanguage.GeoServicesSql, Arg.Any<string>())
                .Returns(call => FilterParseResult.Success(new BinaryExpression(
                    new PropertyReference("name"), BinaryOperator.Equal, new Literal(call.Arg<string>(), LiteralType.Text))));
            _filterService.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
                .Returns(call => FilterTranslationResult.Success(call.Arg<FilterExpression>(), new SqlFragment("name = @p0", ["x"])));

            _reader = Substitute.For<IFeatureReader>();
            _reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    QueryCallCount++;
                    return Task.FromResult(QueryResult<Feature>.Create(_queryItems.Length, [.. _queryItems], hasMoreResults: false));
                });

            var editLocks = new InMemoryFeatureLockService();
            var pluginPipeline = Substitute.For<IPluginEditPipeline>();
            pluginPipeline.HasPlugins.Returns(false);

            _editsHandler = new FeatureServerEditsHandler(
                new FeatureServerEditsDependencies(
                    _resourceValidator,
                    Writer,
                    _reader,
                    Substitute.For<IFeatureServerGeometryServices>(),
                    new GeoServicesEditParameterAdapter(NullLogger<GeoServicesEditParameterAdapter>.Instance),
                    new EditProcessor(NullLogger<EditProcessor>.Instance),
                    new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                    _filterService,
                    _httpContextAccessor,
                    new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()),
                    pluginPipeline,
                    _idempotencyStore,
                    new FeatureEditGuard(editLocks),
                    editLocks),
                NullLogger<FeatureServerEditsHandler>.Instance);

            _services = new ServiceCollection()
                .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                .AddSingleton(_graphProvider)
                .AddSingleton(_resourceValidator)
                .AddSingleton(_licenseService)
                .AddSingleton(_queryValidator)
                .AddSingleton(_filterService)
                .AddSingleton(_reader)
                .AddSingleton<IFeatureWriter>(Writer)
                .AddSingleton<IApplyEditsIdempotencyStore>(_idempotencyStore)
                .AddSingleton(_editsHandler)
                .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
                .AddSingleton<IRouteParameterValidator>(new RouteParameterValidator())
                .AddSingleton(Options.Create(new RbacOptions()))
                .AddSingleton(Options.Create(_limits))
                .BuildServiceProvider();
        }

        public void SetQueryResults(params Feature[] items) => _queryItems = items;

        public async Task<(int Status, string Body)> PostServiceApplyEditsAsync(
            string jsonBody,
            string queryString = "",
            string? idempotencyKey = null)
        {
            var context = CreateContext(
                $"/rest/services/{ServiceId}/FeatureServer/applyEdits",
                queryString,
                jsonBody,
                "application/json",
                idempotencyKey);
            var result = await (Task<IResult>)HandleServiceApplyEditsMethod.Invoke(
                null, [ServiceId, context, Options.Create(_limits)])!;
            return await ExecuteResultAsync(context, result);
        }

        public async Task<(int Status, string Body)> PostFilteredDeleteAsync(
            string where,
            string? idempotencyKey = null)
        {
            var context = CreateContext(
                $"/rest/services/{ServiceId}/FeatureServer/0/deleteFeatures",
                $"?where={Uri.EscapeDataString(where)}&f=json",
                body: null,
                contentType: null,
                idempotencyKey);
            var result = await (Task<IResult>)HandleDeleteFeaturesMethod.Invoke(
                null, [ServiceId, 0, context, Options.Create(_limits)])!;
            return await ExecuteResultAsync(context, result);
        }

        public async Task<(int Status, string Body)> PostCalculateAsync(
            string where,
            string calcExpression,
            string? idempotencyKey = null)
        {
            var context = CreateContext(
                $"/rest/services/{ServiceId}/FeatureServer/0/calculate",
                string.Empty,
                body: null,
                contentType: null,
                idempotencyKey);
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                ["where"] = where,
                ["calcExpression"] = calcExpression,
                ["f"] = "json"
            });
            var result = await (Task<IResult>)HandleCalculateMethod.Invoke(
                null, [ServiceId, 0, context])!;
            return await ExecuteResultAsync(context, result);
        }

        public async Task<(int Status, string Body)> InvokeStandaloneLayerApplyEditsAsync(
            int layerId,
            ApplyEditsRequest request,
            string? idempotencyKey = null)
        {
            var context = CreateContext(
                $"/rest/services/{ServiceId}/FeatureServer/{layerId}/applyEdits",
                string.Empty,
                body: null,
                contentType: null,
                idempotencyKey);
            var result = await _editsHandler.HandleApplyEditsAsync(
                ServiceId, layerId, request, _limits.Edits, cancellationToken: CancellationToken.None);
            return await ExecuteResultAsync(context, result);
        }

        private DefaultHttpContext CreateContext(
            string path,
            string queryString,
            string? body,
            string? contentType,
            string? idempotencyKey)
        {
            var context = new DefaultHttpContext { RequestServices = _services };
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = path;
            if (!string.IsNullOrEmpty(queryString))
            {
                context.Request.QueryString = new QueryString(queryString);
            }

            if (body is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Request.ContentType = contentType;
                context.Request.ContentLength = bytes.Length;
                context.Request.Body = new MemoryStream(bytes);
            }

            if (idempotencyKey is not null)
            {
                context.Request.Headers[ApplyEditsIdempotency.HeaderName] = idempotencyKey;
            }

            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "admin")],
                "test"));
            context.Response.Body = new MemoryStream();
            _httpContextAccessor.HttpContext = context;
            return context;
        }

        private static async Task<(int Status, string Body)> ExecuteResultAsync(HttpContext context, IResult result)
        {
            await result.ExecuteAsync(context);
            context.Response.Body.Position = 0;
            using var responseReader = new StreamReader(context.Response.Body);
            var body = await responseReader.ReadToEndAsync();
            return (context.Response.StatusCode, body);
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class StubFeatureWriter : IFeatureWriter
    {
        private long _nextObjectId = 1000;

        public int ApplyCallCount { get; private set; }

        public int TransactionApplyCallCount { get; private set; }

        public int TransactionCommitCount { get; private set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            ApplyCallCount++;
            return Task.FromResult(BuildSuccessResult(editBatch));
        }

        public Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IFeatureWriterTransaction>(new StubTransaction(this));

        private FeatureEditResult BuildSuccessResult(FeatureEditBatch batch)
        {
            var createdIds = new long[batch.Creates.Length];
            var createResults = new EditOperationResult[batch.Creates.Length];
            for (var i = 0; i < batch.Creates.Length; i++)
            {
                var id = Interlocked.Increment(ref _nextObjectId);
                createdIds[i] = id;
                createResults[i] = EditOperationResult.Success(id);
            }

            var updateResults = batch.Updates
                .Select(feature => EditOperationResult.Success(feature.Id))
                .ToImmutableArray();
            var deleteResults = batch.Deletes
                .Select(static id => EditOperationResult.Success(id))
                .ToImmutableArray();

            return FeatureEditResult.Success(
                batch.Creates.Length,
                batch.Updates.Length,
                batch.Deletes.Length,
                [.. createdIds],
                [.. createResults],
                updateResults,
                deleteResults);
        }

        private sealed class StubTransaction(StubFeatureWriter owner) : IFeatureWriterTransaction
        {
            public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
            {
                owner.TransactionApplyCallCount++;
                return Task.FromResult(owner.BuildSuccessResult(editBatch));
            }

            public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
            {
                owner.TransactionCommitCount++;
                return Task.FromResult(FeatureWriterTransactionCommitOutcome.Committed);
            }

            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
