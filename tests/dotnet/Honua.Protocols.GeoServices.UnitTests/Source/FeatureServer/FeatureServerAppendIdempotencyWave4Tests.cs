// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Security.Claims;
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

public sealed class FeatureServerAppendIdempotencyWave4Tests
{
    private const string ServiceId = "wave4-append-svc";

    [UnitTest]
    public async Task DistributedApplyEditsIdempotencyStore_AppendReceipt_RoundTripsAndDetectsCrossFormatReuse()
    {
        var store = new DistributedApplyEditsIdempotencyStore(
            new InMemoryIdempotencyReservationStore(),
            NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);
        var caller = new IdempotencyCaller("none", "alice");
        var appendFp = ApplyEditsRequestFingerprint.Of("append", new Dictionary<string, StringValues>
        {
            ["upsert"] = "true",
            ["upsertMatchingField"] = "code",
            ["edits"] = "[]",
        });
        var appendScope = new ApplyEditsIdempotencyScope(
            ServiceId,
            0,
            caller,
            new ApplyEditsRequestIdentity("append-key-1", appendFp));

        var token = await store.TryReserveAsync(appendScope);
        token.Should().NotBeNull();
        var original = new AppendResponse
        {
            Success = false,
            NumFeaturesAppended = 2,
            NumFeaturesFailed = 2,
            Errors =
            [
                new AppendFeatureError { Index = 1, Code = 1000, Description = "bad row 1" },
                new AppendFeatureError { Index = 3, Code = 1000, Description = "bad row 3" },
            ],
        };
        (await store.SetAppendAsync(appendScope, token!, original)).Should().BeTrue();

        var replayed = await store.TryGetAppendAsync(appendScope);
        replayed.Should().NotBeNull();
        replayed!.IsFor(appendScope).Should().BeTrue();
        replayed.Response.NumFeaturesAppended.Should().Be(2);
        replayed.Response.Errors.Should().NotBeNull();
        replayed.Response.Errors!.Select(static e => e.Index).Should().Equal(1, 3);

        var applyScope = new ApplyEditsIdempotencyScope(
            ServiceId,
            0,
            caller,
            new ApplyEditsRequestIdentity("append-key-1", ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest())));
        var crossFormat = await store.TryGetAsync(applyScope);
        crossFormat.Should().NotBeNull();
        crossFormat!.IsFor(applyScope).Should().BeFalse();
    }

    [UnitTest]
    public async Task HandleLayerAppend_UpsertPartialFailureRetry_ReplaysExactOriginalErrorIndicesWithoutRequerying()
    {
        using var harness = new AppendIdempotencyHarness();
        const string editsJson = """
            [
              {"attributes":{"code":"A","valid":true}},
              {"attributes":{"code":"B","valid":false}},
              {"attributes":{"code":"C","valid":true}},
              {"attributes":{"code":"D","valid":false}}
            ]
            """;

        // Attempt 1: none of A/B/C/D exist yet. f0(A) and f2(C) succeed; f1(B) and f3(D) fail.
        var (status1, body1) = await harness.PostLayerAppendAsync(
            editsJson,
            upsert: true,
            upsertMatchingField: "code",
            rollbackOnFailure: false,
            idempotencyKey: "append-upsert-k1");

        status1.Should().Be(StatusCodes.Status200OK, body1);
        var resp1 = JsonSerializer.Deserialize(body1, FeatureServerJsonContext.Default.AppendResponse)!;
        resp1.NumFeaturesAppended.Should().Be(2);
        resp1.NumFeaturesFailed.Should().Be(2);
        resp1.Errors!.Select(static e => e.Index).Should().Equal(1, 3);
        var queriesBeforeReplay = harness.QueryCallCount;
        harness.Writer.ApplyCallCount.Should().Be(1);

        // Simulate committed f0(A) and f2(C) now present in storage.
        harness.SetQueryResults(
            Feature.Create(1001, null, new Dictionary<string, object?> { ["objectid"] = 1001L, ["code"] = "A" }.ToImmutableDictionary()),
            Feature.Create(1002, null, new Dictionary<string, object?> { ["objectid"] = 1002L, ["code"] = "C" }.ToImmutableDictionary()));

        // Attempt 2: retry identical request with same Idempotency-Key.
        // Must replay [1, 3] (NOT recomputed [3, 3]) and must NOT re-query or re-write.
        var (status2, body2) = await harness.PostLayerAppendAsync(
            editsJson,
            upsert: true,
            upsertMatchingField: "code",
            rollbackOnFailure: false,
            idempotencyKey: "append-upsert-k1");

        status2.Should().Be(StatusCodes.Status200OK, body2);
        var resp2 = JsonSerializer.Deserialize(body2, FeatureServerJsonContext.Default.AppendResponse)!;
        resp2.NumFeaturesAppended.Should().Be(2);
        resp2.NumFeaturesFailed.Should().Be(2);
        resp2.Errors!.Select(static e => e.Index).Should().Equal(1, 3);
        harness.QueryCallCount.Should().Be(queriesBeforeReplay, "idempotent replay must happen before LoadAppendUpsertMatchesAsync");
        harness.Writer.ApplyCallCount.Should().Be(1, "idempotent replay must not re-apply edits");

        // Reusing the same key for different edits must fail with 409 Conflict.
        var (conflictStatus, conflictBody) = await harness.PostLayerAppendAsync(
            """[{"attributes":{"code":"Z","valid":true}}]""",
            upsert: true,
            upsertMatchingField: "code",
            rollbackOnFailure: false,
            idempotencyKey: "append-upsert-k1");
        AssertGeoServicesConflict(conflictStatus, conflictBody);
    }

    [UnitTheory]
    [InlineData(3)]
    [InlineData(1)]
    public async Task HandleLayerAppend_StoreKeepsRefusingANewKey_Returns409AndFreesTheIdempotencyKey(int attempts)
    {
        using var harness = new AppendIdempotencyHarness();
        harness.Writer.Refusal = new ExpectedAbsenceException("Refused.") { LookAgain = attempts > 1 };
        Task<(int Status, string Body)> AppendAsync() => harness.PostLayerAppendAsync(
            """[{"attributes":{"code":"A","valid":true}}]""",
            upsert: true,
            upsertMatchingField: "code",
            rollbackOnFailure: false,
            idempotencyKey: "append-refused");

        var refused = await AppendAsync();

        AssertGeoServicesConflict(refused.Status, refused.Body);
        harness.Writer.ApplyCallCount.Should().Be(attempts);

        harness.Writer.Refusal = null;
        var retried = await AppendAsync();
        JsonSerializer.Deserialize(retried.Body, FeatureServerJsonContext.Default.AppendResponse)!
            .NumFeaturesAppended.Should().Be(1, retried.Body);
    }

    [UnitTest]
    public async Task HandleLayerAppend_UpsertOfANewKeyIsCancelled_FreesTheIdempotencyKey()
    {
        using var harness = new AppendIdempotencyHarness();
        using var request = new CancellationTokenSource();
        harness.RequestAborted = request.Token;
        harness.Writer.Cancelling = request;
        Task<(int Status, string Body)> AppendAsync() => harness.PostLayerAppendAsync(
            """[{"attributes":{"code":"A","valid":true}}]""",
            upsert: true,
            upsertMatchingField: "code",
            rollbackOnFailure: false,
            idempotencyKey: "append-cancelled");

        await ((Func<Task>)AppendAsync).Should().ThrowAsync<OperationCanceledException>();

        harness.RequestAborted = CancellationToken.None;
        harness.Writer.Cancelling = null;
        var retried = await AppendAsync();
        JsonSerializer.Deserialize(retried.Body, FeatureServerJsonContext.Default.AppendResponse)!
            .NumFeaturesAppended.Should().Be(1, retried.Body);
    }

    [UnitTest]
    public async Task HandleLayerAppend_ConcurrentInFlightIdempotencyKey_Returns409BeforeUpsertLookup()
    {
        using var harness = new AppendIdempotencyHarness();
        var scope = new ApplyEditsIdempotencyScope(
            ServiceId,
            0,
            harness.ResolveCaller(),
            new ApplyEditsRequestIdentity("append-inflight-k1", new string('a', 64)));
        (await harness.IdempotencyStore.TryReserveAsync(scope)).Should().NotBeNull();

        var (status, body) = await harness.PostLayerAppendAsync(
            """[{"attributes":{"code":"A","valid":true}}]""",
            upsert: true,
            upsertMatchingField: "code",
            rollbackOnFailure: false,
            idempotencyKey: "append-inflight-k1");

        AssertGeoServicesConflict(status, body);
        harness.QueryCallCount.Should().Be(0, "concurrent duplicate request must fail before LoadAppendUpsertMatchesAsync");
        harness.Writer.ApplyCallCount.Should().Be(0);
    }

    private static void AssertGeoServicesConflict(int httpStatusCode, string body)
    {
        if (httpStatusCode == StatusCodes.Status409Conflict)
        {
            return;
        }

        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue($"expected error envelope, got: {body}");
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status409Conflict, body);
    }

    private sealed class AppendIdempotencyHarness : IDisposable
    {
        private readonly HttpContextAccessor _httpContextAccessor = new();
        private readonly ServiceProvider _services;
        private Feature[] _queryItems = [];

        public DistributedApplyEditsIdempotencyStore IdempotencyStore { get; }

        public PartialFailureFeatureWriter Writer { get; } = new();

        public int QueryCallCount { get; private set; }

        public AppendIdempotencyHarness()
        {
            var limits = new LimitsOptions();
            IdempotencyStore = new DistributedApplyEditsIdempotencyStore(
                new InMemoryIdempotencyReservationStore(),
                NullLogger<DistributedApplyEditsIdempotencyStore>.Instance);

            var service = new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = ServiceId, Name = ServiceId },
                AccessPolicy = new AccessPolicy { AllowAnonymous = true },
                EnabledProtocols = [ServiceProtocols.FeatureServer],
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            };
            var resource = new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "res-0", Name = "layer_0" },
                AccessPolicy = new AccessPolicy { AllowAnonymous = true },
                StorageBindingIds = ["bind-0"],
                PrimaryStorageBindingId = "bind-0",
                SchemaFields =
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "valid", Type = MetadataV2FieldType.Boolean },
                ],
                Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.None },
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            };
            var binding = new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "bind-0", Name = "bind-0" },
                ResourceId = "res-0",
                Locator = "features",
                StorageLayerId = 100,
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            };
            var publication = new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "pub-0", Name = "layer_0" },
                ServiceId = ServiceId,
                ResourceId = "res-0",
                StorageBindingId = "bind-0",
                LayerIndex = 0,
                Capabilities = ["Query", "Create", "Update", "Delete", "Editing"],
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            };

            var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
            {
                Revision = 1,
                Services = [service],
                Resources = [resource],
                StorageBindings = [binding],
                Publications = [publication],
            }, "wave4-append-test", DateTimeOffset.UnixEpoch);

            var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
            graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

            var resourceValidator = Substitute.For<IResourceValidator>();
            var triple = new MetadataV2ServiceLayerTriple(service, publication, resource)
            {
                StorageLayerId = 100,
                Snapshot = snapshot,
            };
            var valid = ResourceValidationResult.Success(triple, snapshot);
            resourceValidator.ValidateServiceLayerV2Async(ServiceId, 0, Arg.Any<CancellationToken>()).Returns(valid);
            resourceValidator.ValidateServiceLayerV2Async(ServiceId, 0, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(valid);

            var licenseService = Substitute.For<ILicenseEntitlementService>();
            licenseService.CheckEntitlement(Arg.Any<string>())
                .Returns(call => new LicenseEntitlementDecision(
                    call.Arg<string>(),
                    IsActive: true,
                    HonuaEdition.Enterprise,
                    LicenseValidationState.Valid,
                    RequiredEdition: null,
                    UpgradeMessage: string.Empty));

            var queryValidator = Substitute.For<ICommonQueryValidator>();
            queryValidator.ValidateAllowedParameters(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlySet<string>>())
                .Returns(ValidationResult.Success());

            var filterService = Substitute.For<IFilterExpressionService>();
            filterService.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
                .Returns(call => FilterTranslationResult.Success(call.Arg<FilterExpression>(), new SqlFragment("code IN (@p0)", ["A"])));

            var reader = Substitute.For<IFeatureReader>();
            reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    QueryCallCount++;
                    return Task.FromResult(QueryResult<Feature>.Create(_queryItems.Length, [.. _queryItems], hasMoreResults: false));
                });

            var editLocks = new InMemoryFeatureLockService();
            var pluginPipeline = Substitute.For<IPluginEditPipeline>();
            pluginPipeline.HasPlugins.Returns(false);

            var editsHandler = new FeatureServerEditsHandler(
                new FeatureServerEditsDependencies(
                    resourceValidator,
                    Writer,
                    reader,
                    Substitute.For<IFeatureServerGeometryServices>(),
                    new GeoServicesEditParameterAdapter(NullLogger<GeoServicesEditParameterAdapter>.Instance),
                    new EditProcessor(NullLogger<EditProcessor>.Instance),
                    new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                    filterService,
                    _httpContextAccessor,
                    new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()),
                    pluginPipeline,
                    IdempotencyStore,
                    new FeatureEditGuard(editLocks),
                    editLocks),
                NullLogger<FeatureServerEditsHandler>.Instance);

            _services = new ServiceCollection()
                .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
                .AddSingleton(graphProvider)
                .AddSingleton(resourceValidator)
                .AddSingleton(licenseService)
                .AddSingleton(queryValidator)
                .AddSingleton(filterService)
                .AddSingleton(reader)
                .AddSingleton<IFeatureWriter>(Writer)
                .AddSingleton<IApplyEditsIdempotencyStore>(IdempotencyStore)
                .AddSingleton(editsHandler)
                .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
                .AddSingleton<IRouteParameterValidator>(new RouteParameterValidator())
                .AddSingleton(Options.Create(new RbacOptions()))
                .AddSingleton(Options.Create(limits))
                .BuildServiceProvider();
        }

        public void SetQueryResults(params Feature[] items) => _queryItems = items;

        public IdempotencyCaller ResolveCaller()
        {
            var context = new DefaultHttpContext
            {
                RequestServices = _services,
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "admin")],
                    "test")),
            };
            return IdempotencyCaller.Resolve(context)!;
        }

        public CancellationToken RequestAborted { get; set; }

        public async Task<(int Status, string Body)> PostLayerAppendAsync(
            string editsJson,
            bool upsert,
            string upsertMatchingField,
            bool rollbackOnFailure,
            string idempotencyKey)
        {
            var context = new DefaultHttpContext { RequestServices = _services, RequestAborted = RequestAborted };
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = $"/rest/services/{ServiceId}/FeatureServer/0/append";
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
            {
                ["edits"] = editsJson,
                ["upsert"] = upsert ? "true" : "false",
                ["upsertMatchingField"] = upsertMatchingField,
                ["rollbackOnFailure"] = rollbackOnFailure ? "true" : "false",
                ["f"] = "json",
            });
            context.Request.Headers[ApplyEditsIdempotency.HeaderName] = idempotencyKey;
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "admin")],
                "test"));
            context.Response.Body = new MemoryStream();
            _httpContextAccessor.HttpContext = context;

            var result = await FeatureServerEndpoints.HandleLayerAppend(ServiceId, 0, context);
            await result.ExecuteAsync(context);
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body);
            return (context.Response.StatusCode, await reader.ReadToEndAsync());
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class PartialFailureFeatureWriter : IFeatureWriter
    {
        private long _nextId = 1000;

        public int ApplyCallCount { get; private set; }

        public ExpectedAbsenceException? Refusal { get; set; }

        public CancellationTokenSource? Cancelling { get; set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            ApplyCallCount++;
            Cancelling?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (Refusal is not null)
            {
                throw Refusal;
            }

            var createdIds = new List<long>();
            var createResults = new EditOperationResult[editBatch.Creates.Length];
            var createdCount = 0;
            for (var i = 0; i < editBatch.Creates.Length; i++)
            {
                var feature = editBatch.Creates[i];
                var isValid = feature.Attributes.TryGetValue("valid", out var raw)
                    && (raw is true || raw is JsonElement { ValueKind: JsonValueKind.True });
                if (isValid)
                {
                    var id = Interlocked.Increment(ref _nextId);
                    createdIds.Add(id);
                    createResults[i] = EditOperationResult.Success(id);
                    createdCount++;
                }
                else
                {
                    createResults[i] = EditOperationResult.Failure("validation failed", 1000);
                }
            }

            var updateResults = editBatch.Updates
                .Select(feature => EditOperationResult.Success(feature.Id))
                .ToImmutableArray();
            var deleteResults = editBatch.Deletes
                .Select(static id => EditOperationResult.Success(id))
                .ToImmutableArray();

            return Task.FromResult(FeatureEditResult.Success(
                createdCount,
                editBatch.Updates.Length,
                editBatch.Deletes.Length,
                [.. createdIds],
                [.. createResults],
                updateResults,
                deleteResults));
        }

        public Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
