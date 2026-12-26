// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Protocols.Grpc;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.Query)]
public sealed partial class GrpcFeatureServiceTests
{
    private const string GrpcProtocolName = "Grpc";
    private const string FeatureServerProtocolName = "FeatureServer";

    private readonly IResourceValidator _resourceValidator = Substitute.For<IResourceValidator>();
    private readonly TestMetadataV2GraphProvider _graphProvider = new TestMetadataV2GraphBuilder().BuildProvider();
    private readonly IFeatureReader _featureReader = Substitute.For<IFeatureReader>();
    private readonly IFeatureWriter _featureWriter = Substitute.For<IFeatureWriter>();
    private readonly IStreamingFeatureStore _streamingStore = Substitute.For<IStreamingFeatureStore>();
    private readonly ICrsDetectionService _crsDetectionService = Substitute.For<ICrsDetectionService>();
    private readonly ICrsRegistry _crsRegistry = Substitute.For<ICrsRegistry>();
    private readonly IFeatureChangeEventPublisher _featureChangeEventPublisher = Substitute.For<IFeatureChangeEventPublisher>();
    private readonly IOutboxCapabilityProvider _outboxCapabilityProvider = Substitute.For<IOutboxCapabilityProvider>();
    private readonly HonuaFeatureService _sut;

    private static readonly MetadataV2Object _testResource = CreateResource();
    private static readonly MetadataV2Service _testService = CreateService("test");
    private static readonly MetadataV2ServiceLayerTriple _testTriple = CreateTriple(_testService, _testResource);

    public GrpcFeatureServiceTests()
    {
#pragma warning disable CA2012 // NSubstitute setup for ValueTask-returning members.
        _crsRegistry
            .IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(true));
#pragma warning restore CA2012

        _sut = new HonuaFeatureService(
            _resourceValidator, _featureReader, _featureWriter, _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(
                _featureChangeEventPublisher,
                outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            new GrpcApplyEditsReceipts());

        // Default: valid service/layer
        _resourceValidator
            .ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(_testTriple));

        // Default: every edit/delete target is visible to the caller through the RLS-enforced
        // reader, so ApplyEdits' pre-read guard passes. Tests that exercise an
        // RLS-hidden row override GetAsync to return null for that objectid.
        _featureReader
            .GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult<Feature?>(
                Feature.Create(callInfo.ArgAt<long>(1), geometry: null)));
    }

    public static TheoryData<int, bool> ApplyEditsAuthorizationCases()
    {
        var cases = new TheoryData<int, bool>();
        for (var editKinds = 1; editKinds <= 7; editKinds++)
        {
            cases.Add(editKinds, true);
            cases.Add(editKinds, false);
        }

        return cases;
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task SRV_GRPC_001_SourceBackedPublication_UsesValidatedSnapshotAndAuthorizesBeforeStorageCheck()
    {
        var routedReader = Substitute.For<IFeatureReader>();
        routedReader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(42, null)]));
        var provider = Substitute.For<IFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadOnlyAnalytical);
        provider.Reader.Returns(routedReader);

        var resource = CreateResource("source") with { StorageBindingIds = ["source-binding"] };
        var service = CreateService("source");
        var publication = CreateTriple(service, resource).Publication with
        {
            StorageBindingId = "source-binding"
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "source-binding", Name = "source-binding" },
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.source_features",
            StorageLayerId = 7,
            Options = new Dictionary<string, JsonElement>
            {
                [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(true)
            }
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Revision = 1,
                Environment = "test",
                Resources = [resource],
                StorageBindings = [binding],
                Services = [service],
                Publications = [publication]
            },
            "source-test",
            DateTimeOffset.UtcNow);
        var graphProvider = Substitute.For<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider>();
#pragma warning disable CA2012 // NSubstitute setup for a ValueTask-returning member.
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            ValueTask.FromException<MetadataV2GraphSnapshot>(
                new InvalidOperationException("Metadata changed after validation; use the validated snapshot.")));
#pragma warning restore CA2012
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([provider]));
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceLayerV2Async("source", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(new MetadataV2ServiceLayerTriple(service, publication, resource)
            {
                StorageLayerId = 7,
                Snapshot = snapshot
            }));
        var sut = new HonuaFeatureService(
            validator, _featureReader, _featureWriter, _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(_featureChangeEventPublisher, outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            new GrpcApplyEditsReceipts());
        void AddRouting(IServiceCollection services)
        {
            services.AddSingleton(router);
            services.AddSingleton(graphProvider);
        }

        var response = await sut.QueryFeatures(
            new Proto.QueryFeaturesRequest { ServiceId = "source", LayerId = 0 },
            CreateCallContext(user: null, tenantId: null, resolverGrants: null, AddRouting));

        response.Features.Should().ContainSingle();
        await routedReader.Received(1).QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await _featureReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());

        var editRequest = new Proto.ApplyEditsRequest { ServiceId = "source", LayerId = 0 };
        editRequest.Adds.Add(new Proto.Feature());
        foreach (var (user, status) in new[]
        {
            (CreateAnonymousUser(), StatusCode.Unauthenticated),
            (CreateAuthenticatedUser("viewer"), StatusCode.PermissionDenied)
        })
        {
            var denied = async () => await sut.ApplyEdits(editRequest,
                CreateCallContext(user, tenantId: null, resolverGrants: null, AddRouting));
            var deniedException = await denied.Should().ThrowAsync<RpcException>();
            deniedException.Which.StatusCode.Should().Be(status);
        }

        var edit = async () => await sut.ApplyEdits(editRequest,
            CreateCallContext(CreateAuthenticatedUser("data-editor"), tenantId: null, resolverGrants: null, AddRouting));
        var exception = await edit.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    [Theory]
    [MemberData(nameof(ApplyEditsAuthorizationCases))]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_PresentEditKinds_RequiresEveryMatchingGrant(
        int editKinds,
        bool allRequiredGrantsPresent)
    {
        var request = CreateApplyEditsRequest(editKinds);
        var operationNames = GetPresentOperationNames(editKinds);
        if (!allRequiredGrantsPresent)
        {
            operationNames.Remove(GetGrantToOmit(editKinds));
        }

        var grants = operationNames
            .Select(operation => new PermissionGrant
            {
                Service = "test",
                Layer = "*",
                Operation = operation
            })
            .ToArray();

        var result = FeatureEditResult.Success(
            createdCount: request.Adds.Count,
            updatedCount: request.Updates.Count,
            deletedCount: request.Deletes.Count);
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(result));

        var callContext = CreateCallContext(CreateAuthenticatedUser("granted-role"), grants);
        if (allRequiredGrantsPresent)
        {
            _ = await _sut.ApplyEdits(request, callContext);

            _featureWriter.ReceivedCalls()
                .Count(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
                .Should()
                .Be(1);
            return;
        }

        var act = async () => await _sut.ApplyEdits(request, callContext);

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        _featureReader.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.GetAsync));
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        _outboxCapabilityProvider.ReceivedCalls().Should().BeEmpty();
        _featureChangeEventPublisher.ReceivedCalls().Should().BeEmpty();
    }

    // the publication's declared edit capabilities bound gRPC ApplyEdits the same way
    // they bound FeatureServer applyEdits and OGC API Features, even for a caller whose
    // per-operation write grant would otherwise allow the edit.
    [UnitTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(7)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_QueryOnlyPublication_RejectsEveryEditKindBeforeReadWriteOrOutbox(int editKinds)
    {
        UseDeclaredCapabilities("Query");

        var act = async () => await _sut.ApplyEdits(
            CreateApplyEditsRequest(editKinds),
            CreateCallContext(CreateAuthenticatedUser("granted-role"), AllWriteGrants()));

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        AssertNoReadWriteOrOutbox();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_CreateOnlyPublication_RejectsDeleteAndAllowsCreate()
    {
        UseDeclaredCapabilities("Query", "Create");
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(createdCount: 1, updatedCount: 0, deletedCount: 0)));

        var deleteAct = async () => await _sut.ApplyEdits(
            CreateApplyEditsRequest(editKinds: 4),
            CreateCallContext(CreateAuthenticatedUser("granted-role"), AllWriteGrants()));

        var exception = await deleteAct.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        AssertNoReadWriteOrOutbox();

        _ = await _sut.ApplyEdits(
            CreateApplyEditsRequest(editKinds: 1),
            CreateCallContext(CreateAuthenticatedUser("granted-role"), AllWriteGrants()));

        _featureWriter.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
            .Should()
            .Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_UnspecifiedCapabilities_KeepsLegacyEditBehavior()
    {
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(createdCount: 1, updatedCount: 1, deletedCount: 1)));

        _ = await _sut.ApplyEdits(
            CreateApplyEditsRequest(editKinds: 7),
            CreateCallContext(CreateAuthenticatedUser("granted-role"), AllWriteGrants()));

        _featureWriter.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
            .Should()
            .Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_MoreFeaturesThanMaxFeaturesPerEdit_IsRejectedBeforeReadOrWrite()
    {
        var limits = new LimitsOptions();
        limits.Edits.MaxFeaturesPerEdit = 1;
        var sut = new HonuaFeatureService(
            _resourceValidator, _featureReader, _featureWriter, _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(_featureChangeEventPublisher, outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(limits),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            new GrpcApplyEditsReceipts());
        var request = CreateApplyEditsRequest(editKinds: 4);
        request.Deletes.Add(3);

        var act = async () => await sut.ApplyEdits(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        AssertNoReadWriteOrOutbox();
    }

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    [Operation(Operations.ApplyEdits)]
    public Task ApplyServiceEdits_SecondLayerAccessDenied_RejectsBeforeTransaction()
        => AssertSecondLayerRejectedBeforeTransactionAsync(
            CreateService("test", accessPolicy: new AccessPolicy { AllowedRoles = ["restricted-editor"] }),
            ["Query", "Create"],
            StatusCode.PermissionDenied);

    [UnitTest]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyServiceEdits")]
    [Operation(Operations.ApplyEdits)]
    public Task ApplyServiceEdits_SecondLayerMissingCapability_RejectsBeforeTransaction()
        => AssertSecondLayerRejectedBeforeTransactionAsync(
            _testService,
            ["Query"],
            StatusCode.FailedPrecondition);

    private async Task AssertSecondLayerRejectedBeforeTransactionAsync(
        MetadataV2Service secondService, string[] capabilities, StatusCode expectedStatus)
    {
        var second = CreateTriple(secondService, _testResource);
        second = second with
        {
            Publication = second.Publication with
            {
                Identifier = new MetadataV2LayerIdentifier { Value = "1", IsNumeric = true },
                Capabilities = capabilities
            },
            StorageLayerId = 1
        };
        _resourceValidator.ValidateServiceLayerV2Async("test", 1, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(second));
        var request = new Proto.ApplyServiceEditsRequest { ServiceId = "test" };
        foreach (var layerId in new[] { 0, 1 })
        {
            request.Edits.Add(new Proto.ServiceLayerEdits { LayerId = layerId, Adds = { new Proto.Feature() } });
        }

        var act = async () => await _sut.ApplyServiceEdits(request, CreateCallContext(CreateAuthenticatedUser("data-editor")));

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(expectedStatus);
        AssertNoReadWriteOrOutbox();
        _featureWriter.ReceivedCalls().Should().BeEmpty("every layer must pass preflight before opening a transaction");
    }

    private void UseDeclaredCapabilities(params string[] capabilities)
    {
        var triple = CreateTriple(_testService, _testResource);
        _resourceValidator
            .ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple with
            {
                Publication = triple.Publication with { Capabilities = capabilities }
            }));
    }

    private static PermissionGrant[] AllWriteGrants()
        => new[] { "insert", "update", "delete" }
            .Select(operation => new PermissionGrant { Service = "test", Layer = "*", Operation = operation })
            .ToArray();

    private void AssertNoReadWriteOrOutbox()
    {
        _featureReader.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.GetAsync));
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        _outboxCapabilityProvider.ReceivedCalls().Should().BeEmpty();
        _featureChangeEventPublisher.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("write:test/test", true)]
    [InlineData("write:test/other-layer", false)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_LayerScopedWriteKeyBehavior_RemainsTargetBound(
        string permission,
        bool shouldAllow)
    {
        var request = CreateApplyEditsRequest(editKinds: 7);
        var result = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 1,
            deletedCount: 1);
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(result));

        var callContext = CreateCallContext(CreateScopedWriteUser(permission));
        if (shouldAllow)
        {
            _ = await _sut.ApplyEdits(request, callContext);
            _featureWriter.ReceivedCalls()
                .Count(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
                .Should()
                .Be(1);
            return;
        }

        var act = async () => await _sut.ApplyEdits(request, callContext);
        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        _outboxCapabilityProvider.ReceivedCalls().Should().BeEmpty();
        _featureChangeEventPublisher.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_TenantInvisibleTarget_DeniesBeforeReadOutboxOrWrite()
    {
        var tenantService = CreateService("test", tenant: "tenant-b");
        var tenantResource = CreateResource(tenant: "tenant-b");
        _resourceValidator
            .ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(tenantService, tenantResource)));

        var act = async () => await _sut.ApplyEdits(
            CreateApplyEditsRequest(editKinds: 7),
            CreateCallContextForTenant(CreateAuthenticatedUser("admin"), "tenant-a"));

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        _featureReader.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.GetAsync));
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        _outboxCapabilityProvider.ReceivedCalls().Should().BeEmpty();
        _featureChangeEventPublisher.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(2)]
    [InlineData(4)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_OwnerPolicy_NonOwnerIsDeniedBeforeWriterAndOutbox(int editKinds)
    {
        ArrangeOwnerEditPolicy("another-user");
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"));

        var act = () => _sut.ApplyEdits(CreateApplyEditsRequest(editKinds), context);

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        exception.Which.Status.Detail.Should().NotContain("another-user");
        _featureWriter.ReceivedCalls().Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        _outboxCapabilityProvider.ReceivedCalls().Should().BeEmpty();
        _featureChangeEventPublisher.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(2, 1L)]
    [InlineData(4, 2L)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_OwnerPolicy_OwnerWriteCarriesAtomicOwnerGuard(int editKinds, long objectId)
    {
        ArrangeOwnerEditPolicy("test-user");
        _featureWriter.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(
                createdCount: 0, updatedCount: editKinds == 2 ? 1 : 0, deletedCount: editKinds == 4 ? 1 : 0)));
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"));

        await _sut.ApplyEdits(CreateApplyEditsRequest(editKinds), context);

        var writes = _featureWriter.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync)).ToArray();
        writes.Should().ContainSingle();
        var batch = (FeatureEditBatch)writes[0].GetArguments()[1]!;
        batch.OwnerGuards.Should().ContainSingle()
            .Which.Should().Be(new OwnerEditGuard(objectId, "owner", "test-user"));
        if (editKinds == 2)
        {
            batch.Updates.Should().ContainSingle();
            batch.Updates[0].Attributes["owner"].Should().Be("test-user");
            batch.Updates[0].Attributes["name"].Should().Be("updated");
        }
        else
        {
            batch.Deletes.Should().Equal(objectId);
        }
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_OwnerPolicy_InsertStampsAuthenticatedOwner()
    {
        ArrangeOwnerEditPolicy("another-user");
        _featureWriter.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(
                createdCount: 1, updatedCount: 0, deletedCount: 0)));
        using var context = CreateCallContext(CreateAuthenticatedUser("data-editor"));

        await _sut.ApplyEdits(CreateApplyEditsRequest(editKinds: 1), context);

        var writes = _featureWriter.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync)).ToArray();
        writes.Should().ContainSingle();
        var batch = (FeatureEditBatch)writes[0].GetArguments()[1]!;
        batch.Creates.Should().ContainSingle();
        batch.Creates[0].Attributes["owner"].Should().Be("test-user");
        batch.Creates[0].Attributes["name"].Should().Be("created");
        _featureReader.ReceivedCalls().Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.QueryAsync));
    }

    private void ArrangeOwnerEditPolicy(string storedOwner)
    {
        var resource = _testResource with
        {
            OwnerEditPolicy = new MetadataV2OwnerEditPolicy
            {
                Enabled = true,
                OwnerField = "owner",
                StampOwnerOnInsert = true
            },
            SchemaFields =
            [
                .. _testResource.SchemaFields,
                new MetadataV2Field { Name = "owner", Type = MetadataV2FieldType.String, Nullable = true }
            ]
        };
        _resourceValidator.ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(_testService, resource)));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2,
            [
                Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("owner", storedOwner)),
                Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("owner", storedOwner))
            ]));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithValidRequest_AppliesEditsAndReturnsResponse()
    {
        var applyResult = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 1,
            deletedCount: 1,
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)),
            updateResults: ImmutableArray.Create(EditOperationResult.Success(11)),
            deleteResults: ImmutableArray.Create(EditOperationResult.Success(12)));

        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(applyResult));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = true
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "new feature" } }
        });
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "updated feature" } }
        });
        request.Deletes.Add(12);

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.AddResults.Should().ContainSingle();
        response.UpdateResults.Should().ContainSingle();
        response.DeleteResults.Should().ContainSingle();
        response.AddResults[0].ObjectId.Should().Be(101);
        response.UpdateResults[0].ObjectId.Should().Be(11);
        response.DeleteResults[0].ObjectId.Should().Be(12);

        var applyEditsCalls = _featureWriter.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
            .ToArray();
        applyEditsCalls.Should().HaveCount(1);

        var arguments = applyEditsCalls[0].GetArguments();
        arguments[0].Should().Be(0);
        arguments[1].Should().NotBeNull();

        var batch = (FeatureEditBatch)arguments[1]!;
        batch.RollbackOnFailure.Should().BeTrue();
        batch.Creates.Length.Should().Be(1);
        batch.Updates.Length.Should().Be(1);
        batch.Deletes.SequenceEqual(new long[] { 12 }).Should().BeTrue();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_PointIntoPolygonLayer_IsRejected()
    {
        var polygon = CreateResource() with
        {
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = MetadataV2SpatialReference.Wgs84,
            },
        };
        _resourceValidator
            .ValidateServiceLayerV2Async("test", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(_testService, polygon)));

        var request = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0, RollbackOnFailure = true };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "point" } },
            Geometry = new Proto.Geometry
            {
                Point = new Proto.PointGeometry { X = -157.85, Y = 21.30 },
            },
        });

        var act = () => _sut.ApplyEdits(request, CreateCallContext());

        var exception = await act.Should().ThrowAsync<RpcException>();
        exception.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        exception.Which.Status.Detail.Should().Contain("Polygon");
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_UnknownOrInvalidAttribute_IsRejected()
    {
        var unknown = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0, RollbackOnFailure = true };
        unknown.Adds.Add(new Proto.Feature
        {
            Attributes = { ["not_a_field"] = new Proto.AttributeValue { StringValue = "nope" } },
        });

        var unknownAct = () => _sut.ApplyEdits(unknown, CreateCallContext());
        var unknownException = await unknownAct.Should().ThrowAsync<RpcException>();
        unknownException.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        unknownException.Which.Status.Detail.Should().Contain("not_a_field");

        var invalid = new Proto.ApplyEditsRequest { ServiceId = "test", LayerId = 0, RollbackOnFailure = true };
        invalid.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { Int32Value = 7 } },
        });

        var invalidAct = () => _sut.ApplyEdits(invalid, CreateCallContext());
        var invalidException = await invalidAct.Should().ThrowAsync<RpcException>();
        invalidException.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        invalidException.Which.Status.Detail.Should().Contain("name");
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_PartialUpdate_KeepsStoredGeometryAndOmittedAttributes()
    {
        var storedGeometry = new byte[] { 1, 2, 3, 4 };
        var stored = Feature.Create(
            11,
            storedGeometry,
            ImmutableDictionary<string, object?>.Empty
                .Add("name", "original")
                .Add("code", "kept"));
        _featureReader
            .GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<Feature?>(
                call.ArgAt<long>(1) == 11
                    ? stored
                    : Feature.Create(call.ArgAt<long>(1), geometry: null)));

        FeatureEditBatch? captured = null;
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                captured = call.ArgAt<FeatureEditBatch>(1);
                return Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 1,
                    deletedCount: 0,
                    updateResults: ImmutableArray.Create(EditOperationResult.Success(11))));
            });

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        captured.Should().NotBeNull();
        var update = captured!.Value.Updates.Should().ContainSingle().Subject;
        update.Geometry.Should().Equal(storedGeometry);
        update.Attributes["name"].Should().Be("renamed");
        // Omitted keys stay out of the payload. The writer merges them from the
        // locked row when this flag is set, including fields the caller cannot see.
        update.Attributes.ContainsKey("code").Should().BeFalse();
        update.PreserveOmittedMaskedAttributes.Should().BeTrue();
        var precondition = captured.Value.Preconditions.Should().ContainSingle().Subject;
        precondition.ObjectId.Should().Be(stored.Id);
        precondition.ExpectedStateToken.Should().Be(FeatureStateToken.FromReadSnapshot(stored));
        precondition.MaskedFields.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_EmptyGeometryMessage_KeepsStoredGeometry()
    {
        var storedGeometry = new byte[] { 1, 2, 3, 4 };
        var stored = Feature.Create(
            11,
            storedGeometry,
            ImmutableDictionary<string, object?>.Empty.Add("name", "original"));
        _featureReader
            .GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(stored));

        FeatureEditBatch? captured = null;
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                captured = call.ArgAt<FeatureEditBatch>(1);
                return Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 1,
                    deletedCount: 0,
                    updateResults: ImmutableArray.Create(EditOperationResult.Success(11))));
            });

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Geometry = new Proto.Geometry(),
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.Value.Updates.Should().ContainSingle().Subject.Geometry.Should().Equal(storedGeometry);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_PartialUpdate_UsesTheFullRowTokenAsAPrecondition()
    {
        var stored = Feature.Create(
            11,
            new byte[] { 9 },
            ImmutableDictionary<string, object?>.Empty.Add("name", "visible")) with
        {
            ReadStateToken = "full-row-token"
        };
        _featureReader
            .GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(stored));

        FeatureEditBatch? captured = null;
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                captured = call.ArgAt<FeatureEditBatch>(1);
                return Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 1,
                    deletedCount: 0,
                    updateResults: ImmutableArray.Create(EditOperationResult.Success(11))));
            });

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "renamed" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        var update = captured!.Value.Updates.Should().ContainSingle().Subject;
        update.PreserveOmittedMaskedAttributes.Should().BeTrue();
        update.Attributes.ContainsKey("name").Should().BeTrue();
        var precondition = captured.Value.Preconditions.Should().ContainSingle().Subject;
        precondition.ObjectId.Should().Be(11);
        precondition.ExpectedStateToken.Should().Be("full-row-token");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WhenDeleteTargetHiddenByRls_ThrowsNotFoundAndDoesNotWrite()
    {
        // RLS / permanent filters are enforced only on the read path; the edit SQL filters by
        // (layer_id, objectid) with no row-level predicate. A row RLS hides from the caller
        // resolves to null through the RLS-enforced reader, so the delete must fail closed and
        // never reach the writer — otherwise a low-privilege caller could delete a hidden row by
        // supplying its objectid.
        _featureReader
            .GetAsync(0, 999, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = true
        };
        request.Deletes.Add(999);

        var act = async () => await _sut.ApplyEdits(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.NotFound);
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WhenUpdateTargetHiddenByRls_ThrowsNotFoundAndDoesNotWrite()
    {
        // Same RLS bypass via the update path: an update keyed by an RLS-hidden objectid
        // must fail closed.
        _featureReader
            .GetAsync(0, 999, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = true
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 999,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "hidden row" } }
        });

        var act = async () => await _sut.ApplyEdits(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.NotFound);
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithoutRollback_DeletesExistingAndReportsMissingUpdate()
    {
        _featureReader
            .GetAsync(0, 1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(Feature.Create(1, geometry: null)));
        _featureReader
            .GetAsync(0, 999, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        FeatureEditBatch? captured = null;
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                captured = call.ArgAt<FeatureEditBatch>(1);
                return Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 0,
                    deletedCount: 1,
                    deleteResults: ImmutableArray.Create(EditOperationResult.Success(1))));
            });

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = false
        };
        request.Updates.Add(new Proto.Feature
        {
            Id = 999,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "missing row" } }
        });
        request.Deletes.Add(1);

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        captured.Should().NotBeNull();
        captured!.Value.Updates.Should().BeEmpty();
        captured.Value.Deletes.Should().Equal(1);
        response.UpdateResults.Should().ContainSingle();
        response.UpdateResults[0].Success.Should().BeFalse();
        response.UpdateResults[0].ObjectId.Should().Be(999);
        response.UpdateResults[0].Error.Message.Should().Contain("999").And.Contain("not found");
        response.DeleteResults.Should().ContainSingle();
        response.DeleteResults[0].Success.Should().BeTrue();
        response.DeleteResults[0].ObjectId.Should().Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithoutRollback_ReportsMissingDeleteAndAppliesExistingDelete()
    {
        _featureReader
            .GetAsync(0, 1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(Feature.Create(1, geometry: null)));
        _featureReader
            .GetAsync(0, 999, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        FeatureEditBatch? captured = null;
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                captured = call.ArgAt<FeatureEditBatch>(1);
                return Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 0,
                    deletedCount: 1,
                    deleteResults: ImmutableArray.Create(EditOperationResult.Success(1))));
            });

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = false,
            Deletes = { 999, 1 }
        };

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        captured.Should().NotBeNull();
        captured!.Value.Deletes.Should().Equal(1);
        response.DeleteResults.Should().HaveCount(2);
        response.DeleteResults[0].Success.Should().BeFalse();
        response.DeleteResults[0].ObjectId.Should().Be(999);
        response.DeleteResults[0].Error.Message.Should().Contain("999").And.Contain("not found");
        response.DeleteResults[1].Success.Should().BeTrue();
        response.DeleteResults[1].ObjectId.Should().Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_AddsOnly_DoesNotPreReadAndWrites()
    {
        // Adds carry no objectid and are not subject to the visibility pre-read; an add-only
        // batch must still reach the writer even when GetAsync would return null.
        _featureReader
            .GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(null));

        var applyResult = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 0,
            deletedCount: 0,
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)),
            updateResults: ImmutableArray<EditOperationResult>.Empty,
            deleteResults: ImmutableArray<EditOperationResult>.Empty);

        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(applyResult));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "new feature" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.AddResults.Should().ContainSingle();
        _featureReader.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.GetAsync));
        _featureWriter.ReceivedCalls()
            .Should()
            .Contain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WhenEventPublishFails_ReturnsResponse()
    {
        var applyResult = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 1,
            deletedCount: 1,
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)),
            updateResults: ImmutableArray.Create(EditOperationResult.Success(11)),
            deleteResults: ImmutableArray.Create(EditOperationResult.Success(12)));

        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(applyResult));
        _featureChangeEventPublisher
            .PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("publish failed"));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "new feature" } }
        });
        request.Updates.Add(new Proto.Feature
        {
            Id = 11,
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "updated feature" } }
        });
        request.Deletes.Add(12);

        var response = await _sut.ApplyEdits(request, CreateCallContext());

        response.AddResults.Should().ContainSingle();
        response.UpdateResults.Should().ContainSingle();
        response.DeleteResults.Should().ContainSingle();
        response.AddResults[0].ObjectId.Should().Be(101);
        response.UpdateResults[0].ObjectId.Should().Be(11);
        response.DeleteResults[0].ObjectId.Should().Be(12);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithMissingUpdateObjectId_ThrowsInvalidArgument()
    {
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Updates.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "missing id" } }
        });

        var act = async () => await _sut.ApplyEdits(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Contain("positive id");
        _featureWriter.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync));
        _featureReader.ReceivedCalls()
            .Should()
            .NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.GetAsync));
        _outboxCapabilityProvider.ReceivedCalls().Should().BeEmpty();
        _featureChangeEventPublisher.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_GrpcDisabled_ThrowsNotFoundRpcException()
    {
        var grpcDisabledService = CreateService("grpc-disabled", protocols: [FeatureServerProtocolName]);

        _resourceValidator
            .ValidateServiceLayerV2Async("grpc-disabled", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(grpcDisabledService, _testResource)));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "grpc-disabled",
            LayerId = 0
        };

        var act = async () => await _sut.ApplyEdits(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.NotFound);
        ex.Which.Status.Detail.Should().Be("Grpc is not enabled for this service.");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithoutAuthentication_ThrowsUnauthenticatedRpcException()
    {
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "test" } }
        });

        var act = async () => await _sut.ApplyEdits(request, CreateCallContext(CreateAnonymousUser()));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_WithoutDataEditorRole_ThrowsPermissionDeniedRpcException()
    {
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "test" } }
        });

        // Authenticated user with no matching roles
        var act = async () => await _sut.ApplyEdits(request, CreateCallContext(CreateAuthenticatedUser("viewer")));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_AnonymousWritePolicyWithoutAuthentication_AllowsWrite()
    {
        var anonymousWriteService = CreateService(
            "anonymous-write",
            accessPolicy: new AccessPolicy
            {
                AllowAnonymousWrite = true
            });
        var applyResult = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 0,
            deletedCount: 0,
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)));

        _resourceValidator
            .ValidateServiceLayerV2Async("anonymous-write", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(anonymousWriteService, _testResource)));
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(applyResult));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "anonymous-write",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "test" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext(CreateAnonymousUser()));

        response.AddResults.Should().ContainSingle();
        response.AddResults[0].ObjectId.Should().Be(101);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_AnonymousWriteLayerPolicyWithoutAuthentication_AllowsWrite()
    {
        var anonymousWriteResource = CreateResource(
            accessPolicy: new AccessPolicy
            {
                AllowAnonymousWrite = true
            });
        var anonymousWriteService = CreateService("anonymous-write-layer");
        var applyResult = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 0,
            deletedCount: 0,
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)));

        _resourceValidator
            .ValidateServiceLayerV2Async("anonymous-write-layer", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(anonymousWriteService, anonymousWriteResource)));
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(applyResult));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "anonymous-write-layer",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "test" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext(CreateAnonymousUser()));

        response.AddResults.Should().ContainSingle();
        response.AddResults[0].ObjectId.Should().Be(101);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_LayerWriteRolePolicyWithoutDataEditorRole_AllowsWrite()
    {
        var roleProtectedResource = CreateResource(
            accessPolicy: new AccessPolicy
            {
                AllowedWriteRoles = ["layer-writer"]
            });
        var roleProtectedService = CreateService("layer-write-role");
        var applyResult = FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 0,
            deletedCount: 0,
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)));

        _resourceValidator
            .ValidateServiceLayerV2Async("layer-write-role", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(roleProtectedService, roleProtectedResource)));
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(applyResult));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "layer-write-role",
            LayerId = 0
        };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "test" } }
        });

        var response = await _sut.ApplyEdits(request, CreateCallContext(CreateAuthenticatedUser("layer-writer")));

        response.AddResults.Should().ContainSingle();
        response.AddResults[0].ObjectId.Should().Be(101);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithWhereClause_ReturnsFeatures()
    {
        var features = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
                .Add("name", "A")));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "name = 'A'"
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.ObjectIdFieldName.Should().Be("objectid");
        response.Features.Should().HaveCount(1);
        response.Features[0].Id.Should().Be(1);
        response.Features[0].Attributes["name"].StringValue.Should().Be("A");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithWhereClauseLongerThan4000Chars_ReturnsFeatures()
    {
        var whereClause = $"objectid IN ({string.Join(",", Enumerable.Range(1, 1500))})";
        whereClause.Length.Should().BeGreaterThan(4000);

        var features = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
                .Add("name", "A")));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = whereClause
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.Features.Should().HaveCount(1);
        response.Features[0].Id.Should().Be(1);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_DoesNotRepeatTheObjectIdAsAnAttribute()
    {
        // The id travels in Feature.id; the storage primary-key
        // attribute is not repeated in the attribute map, in any casing.
        var features = ImmutableArray.Create(
            Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty
                .Add("OBJECTID", 7L)
                .Add("name", "A")));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var response = await _sut.QueryFeatures(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" },
            CreateCallContext());

        response.ObjectIdFieldName.Should().Be("objectid");
        response.Features[0].Id.Should().Be(7);
        response.Features[0].Attributes.Keys.Should().BeEquivalentTo(["name"]);
        response.Fields.Single(field => field.Name == "name").Alias.Should().NotBeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_ReturnDistinctObjectIds_KeepsTheIdAttribute()
    {
        // Distinct projections carry the requested values only in the attribute map
        // (Feature.Id is 0), so nothing is stripped.
        var features = ImmutableArray.Create(
            Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 7L)));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "1=1",
            ReturnDistinct = true,
            ReturnGeometry = false
        };
        request.OutFields.Add("objectid");

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.Features[0].Attributes.Keys.Should().BeEquivalentTo(["objectid"]);
        response.Features[0].Attributes["objectid"].Int64Value.Should().Be(7);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_DoesNotRepeatTheObjectIdAsAnAttribute()
    {
        var features = new[]
        {
            Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty
                .Add("objectid", 7L)
                .Add("name", "A")),
        }.ToAsyncEnumerable();
        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(features);

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        await _sut.QueryFeaturesStream(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" },
            writer,
            CreateCallContext());

        var feature = writer.Pages.SelectMany(page => page.Features).Single();
        feature.Id.Should().Be(7);
        feature.Attributes.Keys.Should().BeEquivalentTo(["name"]);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_ReturnsSpatialReferenceGeometryTypeAndFieldsFromMetadata()
    {
        // REST-parity contract: a standard feature query response carries the
        // layer's spatial reference, geometry type, object-id field name, and field
        // definitions so gRPC clients do not have to fall back to a separate metadata
        // lookup. The fixture layer is WGS84 / Point with objectid + name fields.
        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "1=1"
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.ObjectIdFieldName.Should().Be("objectid");
        response.GeometryType.Should().Be(Proto.GeometryType.Point);
        response.SpatialReference.Should().NotBeNull();
        response.SpatialReference.Wkid.Should().Be(SpatialReference.WGS84.Wkid);

        response.Fields.Should().HaveCount(2);
        response.Fields.Select(field => field.Name)
            .Should().BeEquivalentTo(["objectid", "name"]);
        var nameField = response.Fields.Single(field => field.Name == "name");
        nameField.FieldType.Should().Be(Proto.FieldType.String);
        nameField.Length.Should().Be(255);
        nameField.Nullable.Should().BeTrue();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_CountOnly_ReturnsCountWithNoFeatures()
    {
        _featureReader.CountAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(42L);

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "1=1",
            ReturnCountOnly = true
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.Count.Should().Be(42);
        response.Features.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_IdsOnly_ReturnsObjectIds()
    {
        _featureReader.QueryObjectIdsAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<long>(1, 2, 3));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnIdsOnly = true
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.ObjectIds.Should().BeEquivalentTo(new long[] { 1, 2, 3 });
        response.Features.Should().BeEmpty();
        await _featureReader.Received(1).QueryObjectIdsAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        _ = _featureReader.DidNotReceive().QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_IdsOnly_WithoutRecordCount_DoesNotTruncateAtDefaultPageSize()
    {
        FeatureQuery? captured = null;
        var allIds = Enumerable.Range(1, 1500).Select(i => (long)i).ToImmutableArray();
        _featureReader.QueryObjectIdsAsync(0, Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var limit = call.ArgAt<FeatureQuery>(1).Limit;
                return limit.HasValue ? allIds.Take(limit.Value).ToImmutableArray() : allIds;
            });

        var response = await _sut.QueryFeatures(new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnIdsOnly = true
        }, CreateCallContext());

        captured.Should().NotBeNull();
        captured!.Value.Limit.Should().BeNull("ids-only has no exceeded_transfer_limit signal, so it must match FeatureServer returnIdsOnly and stay unbounded");
        response.ObjectIds.Should().HaveCount(1500);
        response.ExceededTransferLimit.Should().BeFalse();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_IdsOnly_WithRecordCount_KeepsRequestedLimit()
    {
        FeatureQuery? captured = null;
        _featureReader.QueryObjectIdsAsync(0, Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<long>(1, 2));

        await _sut.QueryFeatures(new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnIdsOnly = true,
            ResultRecordCountLong = 2
        }, CreateCallContext());

        captured.Should().NotBeNull();
        captured!.Value.Limit.Should().Be(2);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_ExtentOnly_ReturnsExtent()
    {
        _featureReader.GetExtentAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(FeatureExtent.Create(-10, -20, 30, 40, 4326));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnExtentOnly = true
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.Extent.Should().NotBeNull();
        response.Extent.Xmin.Should().Be(-10);
        response.Extent.Ymin.Should().Be(-20);
        response.Extent.Xmax.Should().Be(30);
        response.Extent.Ymax.Should().Be(40);
        response.Features.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_InvalidService_ThrowsNotFoundRpcException()
    {
        _resourceValidator
            .ValidateServiceLayerV2Async("bad", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.NotFound<MetadataV2ServiceLayerTriple>(
                "Service 'bad' not found"));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "bad",
            LayerId = 0
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_GrpcDisabled_ThrowsNotFoundRpcException()
    {
        var grpcDisabledService = CreateService("grpc-disabled", protocols: [FeatureServerProtocolName]);

        _resourceValidator
            .ValidateServiceLayerV2Async("grpc-disabled", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(grpcDisabledService, _testResource)));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "grpc-disabled",
            LayerId = 0
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.NotFound);
        ex.Which.Status.Detail.Should().Be("Grpc is not enabled for this service.");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_AnonymousUserOnProtectedService_ThrowsUnauthenticatedRpcException()
    {
        var protectedService = CreateService("protected", accessPolicy: new AccessPolicy());

        _resourceValidator
            .ValidateServiceLayerV2Async("protected", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(protectedService, _testResource)));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "protected",
            LayerId = 0
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext(CreateAnonymousUser()));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        ex.Which.Status.Detail.Should().Be(AccessPolicyHelpers.AuthRequiredMessage);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_UserWithoutRequiredRole_ThrowsPermissionDeniedRpcException()
    {
        var protectedService = CreateService(
            "protected-role",
            accessPolicy: new AccessPolicy
            {
                AllowedRoles = ["reader"]
            });

        _resourceValidator
            .ValidateServiceLayerV2Async("protected-role", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(protectedService, _testResource)));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "protected-role",
            LayerId = 0
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext(CreateAuthenticatedUser("viewer")));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        ex.Which.Status.Detail.Should().Be(AccessPolicyHelpers.AccessForbiddenMessage);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_ExceededTransferLimit_SetsFlag()
    {
        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(100, features, hasMoreResults: true));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ResultRecordCountLong = 1
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.ExceededTransferLimit.Should().BeTrue();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_ReturnGeometryFalse_OmitsGeometryFromResponse()
    {
        var geometry = new WKBWriter().Write(new Point(10, 20));
        var features = ImmutableArray.Create(Feature.Create(1, geometry));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnGeometry = false
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.Features.Should().HaveCount(1);
        response.Features[0].Geometry.Should().BeNull();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithOutSr_UsesRequestedSpatialReference()
    {
        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutSr = new Proto.SpatialReference { Wkid = 3857 }
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.SpatialReference.Wkid.Should().Be(3857);
        response.SpatialReference.LatestWkid.Should().Be(3857);
        await _featureReader.Received(1).QueryAsync(
            0,
            Arg.Is<FeatureQuery>(q =>
                q.OutputSrid == 3857 &&
                q.SpatialReferenceSrid == SpatialReference.WGS84.ToSrid()),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithLegacyOutSrWkid_PreservesRequestedWkidAndResolvedLatestWkid()
    {
        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutSr = new Proto.SpatialReference { Wkid = 102100, LatestWkid = 3857 }
        };

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        response.SpatialReference.Wkid.Should().Be(102100);
        response.SpatialReference.LatestWkid.Should().Be(3857);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithOutFieldsSubset_FiltersResponseFieldsToMatchOutFields()
    {
        UseOrderingLayer();
        var features = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Park")));
        _featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = OrderingLayerId
        };
        request.OutFields.Add("name");

        using var callContext = CreateCallContext();
        var response = await _sut.QueryFeatures(request, callContext);

        response.Fields.Select(f => f.Name).Should().Equal("objectid", "name");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithWktOutSr_ResolvesSridViaCrsDetection()
    {
        _crsDetectionService.DetectFromWktAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(3857));

        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutSr = new Proto.SpatialReference { Wkt = "PROJCRS[\"WGS 84 / Pseudo-Mercator\"]" }
        };

        var response = await _sut.QueryFeatures(request, CreateCallContext());

        response.SpatialReference.Wkid.Should().Be(3857);
        response.SpatialReference.LatestWkid.Should().Be(3857);
        await _featureReader.Received(1).QueryAsync(
            0,
            Arg.Is<FeatureQuery>(q => q.OutputSrid == 3857),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithInvalidOutSr_ThrowsInvalidArgument()
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutSr = new Proto.SpatialReference()
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Be("Invalid out_sr value.");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithUnsupportedWkidOutSr_ThrowsInvalidArgument()
    {
#pragma warning disable CA2012 // NSubstitute setup for ValueTask-returning members.
        _crsRegistry
            .IsSridSupportedAsync(910001, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(false));
#pragma warning restore CA2012

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            OutSr = new Proto.SpatialReference { Wkid = 910001 }
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Be("Invalid out_sr value.");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithoutResultRecordCount_AppliesConfiguredDefaultLimit()
    {
        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0
        };

        await _sut.QueryFeatures(request, CreateCallContext());

        await _featureReader.Received(1).QueryAsync(
            0,
            Arg.Is<FeatureQuery>(q => q.Limit == new LimitsOptions().Query.DefaultRecordCount),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithOutStatistics_IsRefusedWithoutReadingFeatures()
    {
        // The geospatial.v1 response carries layer fields and feature rows only, so
        // an aggregate request must be refused rather than answered with ordinary features.
        var request = new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" };
        request.OutStatistics.Add(new Proto.StatisticDefinition
        {
            OnStatisticField = "population",
            StatisticType = Proto.StatisticType.Sum,
            OutStatisticFieldName = "total_pop"
        });
        request.GroupBy.Add("state");

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Contain("out_statistics").And.Contain("group_by");
        _featureReader.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_WithGroupBy_IsRefusedWithoutStreamingFeatures()
    {
        var request = new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" };
        request.GroupBy.Add("name");

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        var act = async () => await _sut.QueryFeaturesStream(request, writer, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        writer.Pages.Should().BeEmpty();
        _streamingStore.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_OrderBy_CarriesSchemaFieldTypes()
    {
        // Managed JSONB attributes only sort numerically when the clause carries the
        // declared field type; untyped, population 20 sorts before 3.
        UseOrderingLayer();
        FeatureQuery? captured = null;
        _featureReader.QueryAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty));

        await _sut.QueryFeatures(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = OrderingLayerId, OrderBy = "POPULATION DESC, name" },
            CreateCallContext());

        AssertTypedOrdering(captured);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_OrderBy_CarriesSchemaFieldTypes()
    {
        UseOrderingLayer();
        FeatureQuery? captured = null;
        _streamingStore.StreamFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<Feature>());

        await _sut.QueryFeaturesStream(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = OrderingLayerId, OrderBy = "POPULATION DESC, name" },
            new TestServerStreamWriter<Proto.FeaturePage>(),
            CreateCallContext());

        AssertTypedOrdering(captured);
    }

    private const int OrderingLayerId = 7;

    private void UseOrderingLayer()
    {
        var resource = _testResource with
        {
            SchemaFields =
            [
                .. _testResource.SchemaFields,
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer, Nullable = true }
            ]
        };
        _resourceValidator
            .ValidateServiceLayerV2Async("test", OrderingLayerId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(_testService, resource)));
    }

    private static void AssertTypedOrdering(FeatureQuery? query)
    {
        query.Should().NotBeNull();
        var orderBy = query!.Value.OrderBy!.Value;
        orderBy.Should().HaveCount(2);
        orderBy[0].Field.Should().Be("population", "the clause resolves to the declared field name");
        orderBy[0].FieldType.Should().Be(MetadataV2FieldType.Integer);
        orderBy[0].Ascending.Should().BeFalse();
        orderBy[1].Field.Should().Be("name");
        orderBy[1].FieldType.Should().Be(MetadataV2FieldType.String);
        orderBy[1].Ascending.Should().BeTrue();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_LimitAboveConfiguredMaximum_ThrowsInvalidArgument()
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ResultRecordCountLong = new LimitsOptions().Query.MaxRecordCount + 1
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Contain("resultRecordCount");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_StreamsPages()
    {
        var features = Enumerable.Range(1, 5)
            .Select(i => Feature.Create(i, null))
            .ToAsyncEnumerable();

        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(features);

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "1=1"
        };

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        await _sut.QueryFeaturesStream(request, writer, CreateCallContext());

        writer.Pages.Should().NotBeEmpty();
        writer.Pages.Last().IsLastPage.Should().BeTrue();

        // First page has metadata
        writer.Pages[0].ObjectIdFieldName.Should().Be("objectid");
        writer.Pages[0].GeometryType.Should().Be(Proto.GeometryType.Point);
        writer.Pages[0].Fields.Should().HaveCount(2); // objectid + name (both non-geometry)

        // All features accounted for
        var totalFeatures = writer.Pages.Sum(p => p.Features.Count);
        totalFeatures.Should().Be(5);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_WithGeoServicesParityOptions_NormalizesWildcardOutFields()
    {
        var features = new[]
        {
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "pump"))
        }.ToAsyncEnumerable();

        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(features);

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            Where = "1=1",
            ReturnGeometry = true,
            ResultRecordCountLong = 1
        };
        request.OutFields.Add("*");

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        await _sut.QueryFeaturesStream(request, writer, CreateCallContext());

        writer.Pages.Should().ContainSingle();
        writer.Pages[0].Features.Should().ContainSingle();
        _streamingStore.Received(1).StreamFeaturesAsync(
            0,
            Arg.Is<FeatureQuery>(query =>
                query.Where == "1=1" &&
                query.OutFields == null &&
                query.Limit == 1),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithUnsupportedSpatialFilterWkid_ThrowsInvalidArgument()
    {
#pragma warning disable CA2012 // NSubstitute setup for ValueTask-returning members.
        _crsRegistry
            .IsSridSupportedAsync(910001, Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<bool>(false));
#pragma warning restore CA2012

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            SpatialFilter = new Proto.SpatialFilter
            {
                SpatialRelationship = Proto.SpatialRelationship.Intersects,
                SpatialReference = new Proto.SpatialReference { Wkid = 910001 },
                Geometry = new Proto.Geometry
                {
                    Point = new Proto.PointGeometry { X = -157.85, Y = 21.30 }
                }
            }
        };

        var act = async () => await _sut.QueryFeatures(request, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Be("Invalid spatial_filter.spatial_reference value.");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_WithSpatialFilterLatestWkid_PrefersLatestWkidOverWkid()
    {
        var features = ImmutableArray.Create(Feature.Create(1, null));
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, features));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            SpatialFilter = new Proto.SpatialFilter
            {
                SpatialRelationship = Proto.SpatialRelationship.Intersects,
                SpatialReference = new Proto.SpatialReference
                {
                    Wkid = 3857,
                    LatestWkid = 4326
                },
                Geometry = new Proto.Geometry
                {
                    Point = new Proto.PointGeometry
                    {
                        X = -157.85,
                        Y = 21.30
                    }
                }
            }
        };

        _ = await _sut.QueryFeatures(request, CreateCallContext());

        await _featureReader.Received(1).QueryAsync(
            0,
            Arg.Is<FeatureQuery>(q =>
                q.SpatialFilter.HasValue &&
                q.SpatialFilter.Value.Srid == 4326),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_ExactBatchSize_DoesNotEmitEmptyTerminalPage()
    {
        var features = Enumerable.Range(1, 1000)
            .Select(i => Feature.Create(i, null))
            .ToAsyncEnumerable();

        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(features);

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnGeometry = true
        };

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        await _sut.QueryFeaturesStream(request, writer, CreateCallContext());

        writer.Pages.Should().HaveCount(1);
        writer.Pages[0].IsLastPage.Should().BeTrue();
        writer.Pages[0].Features.Should().HaveCount(1000);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task SRV_GRPC_002_QueryFeaturesStream_WithoutRequestedCount_HasNoQueryLimit()
    {
        FeatureQuery? capturedQuery = null;
        _streamingStore
            .StreamFeaturesAsync(0, Arg.Do<FeatureQuery>(query => capturedQuery = query), Arg.Any<CancellationToken>())
            .Returns(AsyncEnumerable.Empty<Feature>());

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0
        };

        await _sut.QueryFeaturesStream(
            request,
            new TestServerStreamWriter<Proto.FeaturePage>(),
            CreateCallContext());

        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.Limit.Should().BeNull();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_WithBatchSizeOne_WritesOneFeaturePerPage()
    {
        var streamBatchSizeOneSut = new HonuaFeatureService(
            _resourceValidator, _featureReader, _featureWriter, _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(
                _featureChangeEventPublisher,
                outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions { StreamBatchSize = 1 }),
            NullLogger<HonuaFeatureService>.Instance,
            new GrpcApplyEditsReceipts());

        var features = Enumerable.Range(1, 3)
            .Select(i => Feature.Create(i, null))
            .ToAsyncEnumerable();

        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(features);

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0
        };

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        await streamBatchSizeOneSut.QueryFeaturesStream(request, writer, CreateCallContext());

        writer.Pages.Should().HaveCount(3);
        writer.Pages[0].Features.Should().HaveCount(1);
        writer.Pages[1].Features.Should().HaveCount(1);
        writer.Pages[2].Features.Should().HaveCount(1);
        writer.Pages[0].IsLastPage.Should().BeFalse();
        writer.Pages[1].IsLastPage.Should().BeFalse();
        writer.Pages[2].IsLastPage.Should().BeTrue();
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_WithCountOnlyFlag_ThrowsInvalidArgument()
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "test",
            LayerId = 0,
            ReturnCountOnly = true
        };

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        var act = async () => await _sut.QueryFeaturesStream(request, writer, CreateCallContext());

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        ex.Which.Status.Detail.Should().Contain("QueryFeaturesStream");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_AnonymousUserOnProtectedService_ThrowsUnauthenticatedRpcException()
    {
        var protectedService = CreateService("protected-stream", accessPolicy: new AccessPolicy());

        _resourceValidator
            .ValidateServiceLayerV2Async("protected-stream", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(protectedService, _testResource)));

        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = "protected-stream",
            LayerId = 0
        };

        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        var act = async () => await _sut.QueryFeaturesStream(request, writer, CreateCallContext(CreateAnonymousUser()));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        ex.Which.Status.Detail.Should().Be(AccessPolicyHelpers.AuthRequiredMessage);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    [Operation(Operations.Query)]
    public async Task QueryFeatures_PerOperationQueryGrant_DoesNotSkipRoleList()
    {
        // Coarse policy requires a role the user lacks. A query grant must not skip it.
        var protectedService = CreateService(
            "protected",
            accessPolicy: new AccessPolicy { AllowedRoles = ["coarse-only"] });

        _resourceValidator
            .ValidateServiceLayerV2Async("protected", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(protectedService, _testResource)));

        var request = new Proto.QueryFeaturesRequest { ServiceId = "protected", LayerId = 0 };

        var grant = new PermissionGrant { Service = "protected", Layer = "*", Operation = "query" };
        var act = async () => await _sut.QueryFeatures(
            request,
            CreateCallContext(CreateAuthenticatedUser("granted-role"), grant));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    [Operation(Operations.Query)]
    public async Task QueryFeatures_NoGrant_FallsBackToCoarseDeny()
    {
        // Same coarse deny, resolver registered but the user's role carries no
        // matching grant → no-match → coarse AccessPolicy fallback denies (no
        // regression for ungranted principals).
        var protectedService = CreateService(
            "protected",
            accessPolicy: new AccessPolicy { AllowedRoles = ["coarse-only"] });

        _resourceValidator
            .ValidateServiceLayerV2Async("protected", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateTriple(protectedService, _testResource)));

        var request = new Proto.QueryFeaturesRequest { ServiceId = "protected", LayerId = 0 };

        var grant = new PermissionGrant { Service = "other-service", Layer = "*", Operation = "query" };
        var act = async () => await _sut.QueryFeatures(
            request,
            CreateCallContext(CreateAuthenticatedUser("granted-role"), grant));

        var ex = await act.Should().ThrowAsync<RpcException>();
        ex.Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    internal static MetadataV2Service CreateService(
        string name,
        AccessPolicy? accessPolicy = null,
        IReadOnlyList<string>? protocols = null,
        string? tenant = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"service-{name}",
                Name = name,
                Tenant = tenant
            },
            AccessPolicy = accessPolicy,
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            Protocols = protocols ?? [GrpcProtocolName]
        };

    private static Proto.ApplyEditsRequest CreateApplyEditsRequest(int editKinds)
    {
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "test",
            LayerId = 0,
            RollbackOnFailure = true
        };

        if ((editKinds & 1) != 0)
        {
            request.Adds.Add(new Proto.Feature
            {
                Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "created" } }
            });
        }

        if ((editKinds & 2) != 0)
        {
            request.Updates.Add(new Proto.Feature
            {
                Id = 1,
                Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "updated" } }
            });
        }

        if ((editKinds & 4) != 0)
        {
            request.Deletes.Add(2);
        }

        return request;
    }

    private static List<string> GetPresentOperationNames(int editKinds)
    {
        var operations = new List<string>(3);
        if ((editKinds & 1) != 0)
        {
            operations.Add("insert");
        }

        if ((editKinds & 2) != 0)
        {
            operations.Add("update");
        }

        if ((editKinds & 4) != 0)
        {
            operations.Add("delete");
        }

        return operations;
    }

    private static string GetGrantToOmit(int editKinds)
    {
        if ((editKinds & 1) != 0)
        {
            return "insert";
        }

        if ((editKinds & 4) != 0)
        {
            return "delete";
        }

        return "update";
    }

    private static MetadataV2Object CreateResource(
        string name = "test",
        AccessPolicy? accessPolicy = null,
        string? tenant = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"resource-{name}",
                Name = name,
                Tenant = tenant
            },
            AccessPolicy = accessPolicy,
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
                },
                new MetadataV2Field
                {
                    Name = "name",
                    Type = MetadataV2FieldType.String,
                    Length = 255,
                    Nullable = true
                }
            ]
        };

    internal static MetadataV2ServiceLayerTriple CreateTriple(
        MetadataV2Service service,
        MetadataV2Object resource)
        => new(
            service,
            new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata
                {
                    Id = $"publication-{service.Metadata.Name}-{resource.Metadata.Name}",
                    Name = resource.Metadata.Name
                },
                ServiceId = service.Metadata.Id,
                ResourceId = resource.Metadata.Id,
                Identifier = new MetadataV2LayerIdentifier
                {
                    Value = "0",
                    IsNumeric = true
                },
                IsPrimary = true
            },
            resource)
        {
            StorageLayerId = 0
        };

    private static TestServerCallContext CreateCallContext(ClaimsPrincipal? user = null)
        => CreateCallContext(user, resolverGrants: null);

    internal static TestServerCallContext CreateCallContext(
        ClaimsPrincipal? user,
        params PermissionGrant[]? resolverGrants)
        => CreateCallContext(user, tenantId: null, resolverGrants);

    private static TestServerCallContext CreateCallContextForTenant(
        ClaimsPrincipal? user,
        string tenantId,
        params PermissionGrant[]? resolverGrants)
        => CreateCallContext(user, tenantId, resolverGrants);

    internal static TestServerCallContext CreateCallContext(
        ClaimsPrincipal? user,
        string? tenantId,
        PermissionGrant[]? resolverGrants,
        Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);
        services.AddSingleton(tenantContext);
        services.Configure<RbacOptions>(opts =>
        {
            opts.DataEditorRoles = ["data-editor"];
        });

        // gRPC binds where clauses to the shared filter parser and translator;
        // the provider-specific SQL is not under test here.
        var sqlFilterTranslator = Substitute.For<ISqlFilterTranslator>();
        sqlFilterTranslator
            .Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(new SqlFragment("TRUE", []));
        services.AddSingleton<IFilterExpressionService>(
            new FilterExpressionService(new FilterExpressionTranslator(sqlFilterTranslator)));

        // Register the per-operation resolver so the gRPC read/write seams
        // consult grants first; when no grant matches they fall back to the coarse
        // AccessPolicy exactly as before. Omitting grants exercises that fallback.
        if (resolverGrants is { Length: > 0 })
        {
            services.AddSingleton<IRoleStore>(new GrpcMatrixRoleStore(resolverGrants));
            services.AddSingleton<IPermissionResolver>(sp =>
                new PermissionResolver(sp.GetRequiredService<IRoleStore>()));
        }

        configureServices?.Invoke(services);
        var serviceProvider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider,
            User = user ?? CreateAuthenticatedUser("admin")
        };

        var ctx = new TestServerCallContext();
        ctx.UserState["__HttpContext"] = httpContext;
        return ctx;
    }

    internal static ClaimsPrincipal CreateAuthenticatedUser(params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "test-user")
        };
        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var identity = new ClaimsIdentity(claims, "Test");
        return new ClaimsPrincipal(identity);
    }

    private static ClaimsPrincipal CreateAnonymousUser()
        => new(new ClaimsIdentity());

    private static ClaimsPrincipal CreateScopedWriteUser(string permission)
        => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "scoped-write-user"),
            new Claim(ClaimTypes.Role, LayerScopedWriteKey.Role),
            new Claim("auth_type", LayerScopedWriteKey.AuthType),
            new Claim("permission", permission)
        ],
        "Test"));

    internal sealed class TestServerCallContext : ServerCallContext, IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        public void Dispose() => _cts.Dispose();
        protected override string MethodCore => "/geospatial.v1.FeatureService/QueryFeatures";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => new();
        protected override CancellationToken CancellationTokenCore => _cts.Token;
        protected override Metadata ResponseTrailersCore => new();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, new Dictionary<string, List<AuthProperty>>());

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotImplementedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
            Task.CompletedTask;
    }

    private sealed class TestServerStreamWriter<T> : IServerStreamWriter<T>
    {
        public List<T> Pages { get; } = new();
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(T message)
        {
            Pages.Add(message);
            return Task.CompletedTask;
        }

        public Task WriteAsync(T message, CancellationToken cancellationToken)
        {
            Pages.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class GrpcMatrixRoleStore(PermissionGrant[] grants) : IRoleStore
    {
        public Task<EffectivePermissions> GetEffectivePermissionsAsync(
            string userId,
            IReadOnlyList<string> roles,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new EffectivePermissions
            {
                UserId = userId,
                Roles = roles,
                Permissions = roles.Count > 0 ? grants : [],
            });

        public Task<IReadOnlyList<RoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RoleDefinition>>([]);

        public Task<RoleDefinition?> GetRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult<RoleDefinition?>(null);

        public Task<RoleDefinition> CreateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
            => Task.FromResult(role);

        public Task<RoleDefinition?> UpdateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
            => Task.FromResult<RoleDefinition?>(role);

        public Task<bool> DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<PermissionGrant>> GetPermissionsAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PermissionGrant>>([]);

        public Task<IReadOnlyList<PermissionGrant>> SetPermissionsAsync(Guid roleId, IReadOnlyList<PermissionGrant> permissions, CancellationToken cancellationToken = default)
            => Task.FromResult(permissions);
    }


    // ---- Aliased publication: service-local index vs storage handle ------

    private const string AliasedServiceName = "aliased";

    private const int AliasedLayerIndex = 3;

    private const int AliasedStorageLayerId = 7;

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_AliasedPublication_ReadsTheBoundStorageLayer()
    {
        var (service, publication, resource) = ArrangeAliasedLayer();
        _ = service;
        _ = publication;
        _ = resource;
        _featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty));

        await _sut.QueryFeatures(
            new Proto.QueryFeaturesRequest { ServiceId = AliasedServiceName, LayerId = AliasedLayerIndex, Where = "1=1" },
            CreateCallContext());

        await _featureReader.Received(1).QueryAsync(
            AliasedStorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await _featureReader.DidNotReceive().QueryAsync(
            AliasedLayerIndex, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_AliasedPublication_CountsTheBoundStorageLayer()
    {
        ArrangeAliasedLayer();
        _featureReader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(4L);

        var response = await _sut.QueryFeatures(
            new Proto.QueryFeaturesRequest
            {
                ServiceId = AliasedServiceName,
                LayerId = AliasedLayerIndex,
                ReturnCountOnly = true
            },
            CreateCallContext());

        response.Count.Should().Be(4);
        await _featureReader.Received(1).CountAsync(
            AliasedStorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await _featureReader.DidNotReceive().CountAsync(
            AliasedLayerIndex, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_AliasedPublication_StreamsTheBoundStorageLayer()
    {
        ArrangeAliasedLayer();
        _streamingStore.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Feature>().ToAsyncEnumerable());

        await _sut.QueryFeaturesStream(
            new Proto.QueryFeaturesRequest { ServiceId = AliasedServiceName, LayerId = AliasedLayerIndex },
            new TestServerStreamWriter<Proto.FeaturePage>(),
            CreateCallContext());

        _streamingStore.Received(1).StreamFeaturesAsync(
            AliasedStorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        _streamingStore.DidNotReceive().StreamFeaturesAsync(
            AliasedLayerIndex, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task ApplyEdits_AliasedPublication_WritesTheBoundStorageLayer()
    {
        ArrangeAliasedLayer();
        _featureWriter
            .ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(
                createdCount: 0, updatedCount: 1, deletedCount: 0)));

        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = AliasedServiceName,
            LayerId = AliasedLayerIndex
        };
        request.Updates.Add(new Proto.Feature { Id = 42 });

        await _sut.ApplyEdits(request, CreateCallContext());

        var write = _featureWriter.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
            .Should().ContainSingle().Subject;
        write.GetArguments()[0].Should().Be(AliasedStorageLayerId);
        // The pre-write visibility read must resolve the same storage layer as the write.
        await _featureReader.Received().GetAsync(
            AliasedStorageLayerId, 42, Arg.Any<CancellationToken>());
        await _featureReader.DidNotReceive().GetAsync(
            AliasedLayerIndex, 42, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Tier", "Fast")]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    public async Task Request_WhenStorageBindingChangesAfterValidation_UsesValidatedStorage(bool edit)
    {
        ArrangeAliasedLayer();
        var graph = (await _graphProvider.GetCurrentAsync()).Graph;
        const int reboundStorageLayerId = 99;
        _graphProvider.ActivateAfterNextRead(graph with
        {
            Revision = graph.Revision + 1,
            StorageBindings = graph.StorageBindings.Select(binding => binding with
            {
                StorageLayerId = reboundStorageLayerId
            }).ToArray()
        });
        var sut = new HonuaFeatureService(
            new ResourceValidator(_graphProvider), _featureReader, _featureWriter, _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(
                _featureChangeEventPublisher,
                outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            new GrpcApplyEditsReceipts());

        if (edit)
        {
            _featureWriter.ApplyEditsAsync(default, default, default)
                .ReturnsForAnyArgs(Task.FromResult(FeatureEditResult.Success(
                    createdCount: 0, updatedCount: 1, deletedCount: 0)));
            var request = new Proto.ApplyEditsRequest
            {
                ServiceId = AliasedServiceName,
                LayerId = AliasedLayerIndex
            };
            request.Updates.Add(new Proto.Feature { Id = 42 });

            await sut.ApplyEdits(request, CreateCallContext());

            var write = _featureWriter.ReceivedCalls()
                .Where(call => call.GetMethodInfo().Name == nameof(IFeatureWriter.ApplyEditsAsync))
                .Should().ContainSingle().Subject;
            write.GetArguments()[0].Should().Be(AliasedStorageLayerId);
        }
        else
        {
            await sut.QueryFeatures(new Proto.QueryFeaturesRequest
            {
                ServiceId = AliasedServiceName,
                LayerId = AliasedLayerIndex,
                ReturnCountOnly = true
            }, CreateCallContext());

            await _featureReader.Received(1).CountAsync(
                AliasedStorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
            await _featureReader.DidNotReceive().CountAsync(
                reboundStorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        }

        var current = await _graphProvider.GetCurrentAsync();
        current.Graph.Revision.Should().Be(graph.Revision + 1);
        current.Graph.StorageBindings.Should().OnlyContain(binding => binding.StorageLayerId == reboundStorageLayerId);
    }

    private (MetadataV2Service Service, MetadataV2Layer Publication, MetadataV2Object Resource) ArrangeAliasedLayer()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("resource.aliased", "aliased")
            .AddResource("resource.neighbour", "neighbour")
            .AddStorageBinding("storage.aliased", "resource.aliased", "public.aliased", storageLayerId: AliasedStorageLayerId)
            .AddStorageBinding("storage.neighbour", "resource.neighbour", "public.neighbour", storageLayerId: AliasedLayerIndex)
            .AddService("service-aliased", AliasedServiceName, protocols: [GrpcProtocolName])
            .AddPublication(
                "pub.aliased",
                "service-aliased",
                "resource.aliased",
                layerIndex: AliasedLayerIndex,
                storageBindingId: "storage.aliased",
                isPrimary: true)
            .AddPublication(
                "pub.neighbour",
                "service-aliased",
                "resource.neighbour",
                layerIndex: 9,
                storageBindingId: "storage.neighbour",
                isPrimary: true)
            .Build();
        _graphProvider.SetGraph(graph);

        var service = CreateService(AliasedServiceName);
        var resource = CreateResource("aliased") with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "resource.aliased", Name = "aliased" }
        };
        var publication = graph.Publications.Single(p => p.Metadata.Id == "pub.aliased");

        _resourceValidator
            .ValidateServiceLayerV2Async(AliasedServiceName, AliasedLayerIndex, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(
                new MetadataV2ServiceLayerTriple(service, publication, resource)
                {
                    StorageLayerId = AliasedStorageLayerId
                }));

        return (service, publication, resource);
    }
}

internal static class AsyncEnumerableExtensions
{
    public static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(this IEnumerable<T> source)
    {
        foreach (var item in source)
        {
            yield return item;
        }
        await Task.CompletedTask;
    }
}
