// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerBoundWriterEventsTests
{
    [UnitTest]
    public async Task HandleApplyEditsAsync_BoundNonOutboxWriterOnOutboxHost_PublishesPostCommitEvents()
    {
        var fixture = CreateApplyEditsFixture();
        var request = new ApplyEditsRequest { Deletes = [42L], RollbackOnFailure = true };

        await fixture.Handler.HandleApplyEditsAsync("svc", 0, request, new EditLimits(), cancellationToken: CancellationToken.None);

        fixture.BoundWriter.ApplyCalls.Should().Be(1);
        fixture.HostWriter.ApplyCalls.Should().Be(0);
        await fixture.Publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(evt =>
                evt.ServiceId == "svc" &&
                evt.LayerId == 0 &&
                evt.ObjectId == 42 &&
                evt.Operation == "delete"),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void MapLayerToResponseV2_WritableSourceBackedLayerWithGlobalId_SuppressesApplyEditsWithGlobalIds()
    {
        var bundle = BoundSqlServerEditFixture.CreateSnapshot(
            Guid.NewGuid(),
            new SourceBackedGraphSpec { IncludeGlobalId = true });

        var response = FeatureServerEndpoints.MapLayerToResponseV2(
            bundle.Service,
            bundle.Resource,
            bundle.Publication,
            new PublicationEditAvailability(bundle.Snapshot, new HashSet<string> { bundle.Publication.Metadata.Id }),
            new QueryLimits(),
            timeInfo: null,
            drawingInfo: null,
            popupInfo: null,
            extrusionInfo: null,
            supportsGeobufOutput: false,
            supportsAttachmentUploads: false,
            branchVersioningEnabled: false,
            offlineSyncEnabled: false);

        response.GlobalIdField.Should().Be("globalid");
        response.SupportsRollbackOnFailureParameter.Should().BeTrue();
        response.SupportsApplyEditsWithGlobalIds.Should().BeFalse();
    }

    [UnitTest]
    public async Task HandleAppend_UpsertTrueOnSourceBackedPublication_FailsClosedWithoutQueryingManagedReader()
    {
        var bundle = BoundSqlServerEditFixture.CreateSnapshot(Guid.NewGuid());
        var managedReader = Substitute.For<IFeatureReader>();
        var httpContext = CreateAppendContext(bundle, managedReader);

        var result = await FeatureServerEndpoints.HandleLayerAppend("svc", 0, httpContext);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        await managedReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    private static ApplyEditsFixture CreateApplyEditsFixture(FeatureEditResult? boundResult = null, Exception? boundFailure = null)
    {
        var connectionId = Guid.NewGuid();
        var bundle = BoundSqlServerEditFixture.CreateSnapshot(connectionId);
        var hostWriter = new StubOutboxFeatureWriter { SupportsTransactionalOutbox = true };
        var boundWriter = new StubOutboxFeatureWriter
        {
            SupportsTransactionalOutbox = false,
            Failure = boundFailure,
            FixedResult = boundResult ?? FeatureEditResult.Success(0, 0, 1, [], deleteResults: [EditOperationResult.Success(42)])
        };
        var boundReader = Substitute.For<IFeatureReader>();
        boundReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(
                1,
                [Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 42L))]));

        var router = BoundSqlServerEditFixture.CreateRouter(connectionId, boundReader, boundWriter);
        var services = BuildApplyEditsServices(bundle.Snapshot, router);
        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            TraceIdentifier = "trace-bound-sqlserver",
            User = BoundSqlServerEditFixture.CreateEditorPrincipal()
        };
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var mutationEvents = new FeatureMutationEventService(publisher, outboxCapabilityProvider: hostWriter);
        mutationEvents.OutboxEnabled.Should().BeTrue("the host writer uses a transactional outbox");
        var handler = BuildEditsHandler(CreateValidator(bundle), httpContext, (hostWriter, mutationEvents));
        return new ApplyEditsFixture { Handler = handler, HostWriter = hostWriter, BoundWriter = boundWriter, Publisher = publisher };
    }

    private static ServiceProvider BuildApplyEditsServices(
        MetadataV2GraphSnapshot snapshot, Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter router)
    {
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(snapshotProvider)
            .AddSingleton(router)
            .AddSingleton(CreateEntitlementService())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();
    }

    private static FeatureServerEditsHandler BuildEditsHandler(
        IResourceValidator validator,
        HttpContext context,
        (StubOutboxFeatureWriter HostWriter, FeatureMutationEventService Events) target)
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("objectid = @p0", [42L])));
        var editLocks = new InMemoryFeatureLockService();
        var pluginPipeline = Substitute.For<IPluginEditPipeline>();
        pluginPipeline.HasPlugins.Returns(false);

        return new FeatureServerEditsHandler(
            new FeatureServerEditsDependencies(
                validator,
                target.HostWriter,
                Substitute.For<IFeatureReader>(),
                Substitute.For<IFeatureServerGeometryServices>(),
                new GeoServicesEditParameterAdapter(NullLogger<GeoServicesEditParameterAdapter>.Instance),
                new EditProcessor(NullLogger<EditProcessor>.Instance),
                new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                filters,
                new HttpContextAccessor { HttpContext = context },
                target.Events,
                pluginPipeline,
                Substitute.For<IApplyEditsIdempotencyStore>(),
                new FeatureEditGuard(editLocks),
                editLocks),
            NullLogger<FeatureServerEditsHandler>.Instance);
    }

    private static DefaultHttpContext CreateAppendContext(SourceBackedGraphBundle bundle, IFeatureReader managedReader)
    {
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(bundle.Snapshot);
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(CreateValidator(bundle))
            .AddSingleton(snapshotProvider)
            .AddSingleton(managedReader)
            .AddSingleton(CreateEntitlementService())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Substitute.For<IFilterExpressionService>())
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();

        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = BoundSqlServerEditFixture.CreateEditorPrincipal()
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["edits"] = "[{\"attributes\":{\"name\":\"alpha\"}}]",
            ["upsert"] = "true",
            ["upsertMatchingField"] = "name"
        });
        return context;
    }

    private static IResourceValidator CreateValidator(SourceBackedGraphBundle bundle)
    {
        var validator = Substitute.For<IResourceValidator>();
        var triple = new MetadataV2ServiceLayerTriple(bundle.Service, bundle.Publication, bundle.Resource)
        {
            StorageLayerId = 7,
            Snapshot = bundle.Snapshot
        };
        var validResult = ResourceValidationResult.Success(triple, bundle.Snapshot);
        validator.ValidateServiceLayerV2Async("svc", 0, Arg.Any<CancellationToken>()).Returns(validResult);
        validator.ValidateServiceLayerV2Async("svc", 0, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(validResult);
        return validator;
    }

    private static ILicenseEntitlementService CreateEntitlementService()
    {
        var entitlementService = Substitute.For<ILicenseEntitlementService>();
        entitlementService.GetSnapshot().Returns(new LicenseSnapshot(
            HonuaEdition.Enterprise,
            IsValid: true,
            LicenseValidationState.Valid,
            ExpiresAt: null,
            LicensedTo: "test",
            LicenseId: "lic-test",
            IssuedAt: DateTimeOffset.UnixEpoch,
            Entitlements: [],
            ActiveEntitlementKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            SnapshotVersion: 1,
            KeyId: null));
        entitlementService.CheckEntitlement(Arg.Any<string>())
            .Returns(call => new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                string.Empty));
        return entitlementService;
    }

    private sealed record ApplyEditsFixture
    {
        public required FeatureServerEditsHandler Handler { get; init; }
        public required StubOutboxFeatureWriter HostWriter { get; init; }
        public required StubOutboxFeatureWriter BoundWriter { get; init; }
        public required IFeatureChangeEventPublisher Publisher { get; init; }
    }
}
