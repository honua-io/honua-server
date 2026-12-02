// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerBoundWriterEventsTests
{
    [UnitTest]
    public async Task HandleApplyEditsAsync_BoundNonOutboxWriterOnOutboxHost_PublishesPostCommitEvents()
    {
        var connectionId = Guid.NewGuid();
        var (snapshot, service, resource, publication) = CreateSourceBackedSnapshot(connectionId);

        var hostWriter = new RecordingWriter(supportsOutbox: true);

        var boundReader = Substitute.For<IFeatureReader>();
        boundReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(
                1,
                [Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 42L))]));

        var boundWriter = new RecordingWriter(
            supportsOutbox: false,
            result: FeatureEditResult.Success(
                createdCount: 0,
                updatedCount: 0,
                deletedCount: 1,
                createdIds: [],
                deleteResults: [EditOperationResult.Success(42)]));

        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.SqlServer);
        provider.Capabilities.Returns(new FeatureProviderCapabilities { SupportsQuery = true });
        provider.Reader.Returns(boundReader);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(boundReader);
        ((IBindableFeatureDataProvider)provider).CreateWriterForBinding(Arg.Any<FeatureProviderBinding>()).Returns(boundWriter);

        var connectionRegistry = Substitute.For<ISecureConnectionRegistry>();
        connectionRegistry.GetConnectionAsync(connectionId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new DataConnection
            {
                ConnectionId = connectionId,
                Provider = DataProviderNames.SqlServer,
                Name = "rds-sqlserver",
                IsActive = true,
                SecretType = "aws",
                SecretRef = "aws:secretsmanager:test"
            });

        var router = new FeatureProviderQueryRouter(
            connectionRegistry,
            new FeatureDataProviderRegistry([provider]),
            DataProviderNames.Postgis);

        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var entitlementService = CreateEntitlementService();

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(snapshotProvider)
            .AddSingleton(router)
            .AddSingleton(entitlementService)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            TraceIdentifier = "trace-bound-sqlserver",
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")], "Test"))
        };
        var httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

        var validator = Substitute.For<IResourceValidator>();
        var triple = new MetadataV2ServiceLayerTriple(service, publication, resource) { StorageLayerId = 7, Snapshot = snapshot };
        var validResult = ResourceValidationResult.Success(triple, snapshot);
        validator.ValidateServiceLayerV2Async("svc", 0, Arg.Any<CancellationToken>()).Returns(validResult);
        validator.ValidateServiceLayerV2Async("svc", 0, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(validResult);

        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("objectid = @p0", [42L])));

        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var mutationEvents = new FeatureMutationEventService(
            publisher,
            outboxCapabilityProvider: hostWriter);
        mutationEvents.OutboxEnabled.Should().BeTrue("the host writer uses a transactional outbox");

        var editLocks = new InMemoryFeatureLockService();
        var editGuard = new FeatureEditGuard(editLocks);
        var pluginPipeline = Substitute.For<IPluginEditPipeline>();
        pluginPipeline.HasPlugins.Returns(false);

        var handler = new FeatureServerEditsHandler(
            new FeatureServerEditsDependencies(
                validator,
                hostWriter,
                Substitute.For<IFeatureReader>(),
                Substitute.For<IFeatureServerGeometryServices>(),
                new GeoServicesEditParameterAdapter(NullLogger<GeoServicesEditParameterAdapter>.Instance),
                new EditProcessor(NullLogger<EditProcessor>.Instance),
                new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                filters,
                httpContextAccessor,
                mutationEvents,
                pluginPipeline,
                Substitute.For<IApplyEditsIdempotencyStore>(),
                editGuard,
                editLocks),
            NullLogger<FeatureServerEditsHandler>.Instance);

        var request = new ApplyEditsRequest
        {
            Deletes = [42L],
            RollbackOnFailure = true
        };

        await handler.HandleApplyEditsAsync("svc", 0, request, new EditLimits(), cancellationToken: CancellationToken.None);

        boundWriter.ApplyCalls.Should().Be(1);
        hostWriter.ApplyCalls.Should().Be(0);
        await publisher.Received(1).PublishAsync(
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
        var connectionId = Guid.NewGuid();
        var (snapshot, service, resource, publication) = CreateSourceBackedSnapshot(
            connectionId,
            extraFieldJson: ", { \"name\": \"globalid\", \"type\": \"uuid\", \"nullable\": false }",
            editingJson: ", \"editing\": { \"globalIdField\": \"globalid\" }");

        var response = FeatureServerEndpoints.MapLayerToResponseV2(
            service,
            resource,
            publication,
            new PublicationEditAvailability(snapshot, new HashSet<string> { publication.Metadata.Id }),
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
        var connectionId = Guid.NewGuid();
        var (snapshot, service, resource, publication) = CreateSourceBackedSnapshot(connectionId);
        var managedReader = Substitute.For<IFeatureReader>();
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var validator = Substitute.For<IResourceValidator>();
        var triple = new MetadataV2ServiceLayerTriple(service, publication, resource) { StorageLayerId = 7, Snapshot = snapshot };
        var validResult = ResourceValidationResult.Success(triple, snapshot);
        validator.ValidateServiceLayerV2Async("svc", 0, Arg.Any<CancellationToken>()).Returns(validResult);
        validator.ValidateServiceLayerV2Async("svc", 0, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(validResult);

        var entitlementService = CreateEntitlementService();

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(validator)
            .AddSingleton(snapshotProvider)
            .AddSingleton(managedReader)
            .AddSingleton(entitlementService)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Substitute.For<IFilterExpressionService>())
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")], "Test"))
        };
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.ContentType = "application/x-www-form-urlencoded";
        httpContext.Request.Form = new FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["edits"] = "[{\"attributes\":{\"name\":\"alpha\"}}]",
            ["upsert"] = "true",
            ["upsertMatchingField"] = "name"
        });

        var result = await FeatureServerEndpoints.HandleLayerAppend("svc", 0, httpContext);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        await managedReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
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

    private static (MetadataV2GraphSnapshot Snapshot, MetadataV2Service Service, MetadataV2Object Resource, MetadataV2Layer Publication)
        CreateSourceBackedSnapshot(Guid connectionId, string extraFieldJson = "", string editingJson = "")
    {
        var graphJson = $$"""
            {
              "services": [
                {
                  "metadata": { "id": "svc", "name": "svc" },
                  "protocols": ["FeatureServer"],
                  "options": { "capabilities": ["Query", "Create", "Update", "Delete", "Editing"] }
                }
              ],
              "connections": [
                { "metadata": { "id": "{{connectionId}}" }, "type": "database", "provider": "sqlserver" }
              ],
              "resources": [
                {
                  "metadata": { "id": "res-sql", "name": "parcels" },
                  "type": "feature-dataset",
                  "storageBindingIds": ["bind-sql"]{{editingJson}},
                  "schemaFields": [
                    { "name": "objectid", "type": "biginteger", "nullable": false, "semanticRoles": ["id.primary"] },
                    { "name": "name", "type": "string", "nullable": true }{{extraFieldJson}}
                  ]
                }
              ],
              "storageBindings": [
                {
                  "metadata": { "id": "bind-sql" },
                  "resourceId": "res-sql",
                  "connectionId": "{{connectionId}}",
                  "storageType": "relational-table",
                  "locator": "dbo.parcels",
                  "storageLayerId": 7,
                  "options": { "sourceBacked": true }
                }
              ],
              "publications": [
                {
                  "metadata": { "id": "pub-sql", "name": "parcels" },
                  "resourceId": "res-sql",
                  "serviceId": "svc",
                  "storageBindingId": "bind-sql",
                  "identifier": { "value": "0", "isNumeric": true }
                }
              ]
            }
            """;

        var graph = JsonSerializer.Deserialize(graphJson, MetadataV2JsonContext.Default.MetadataV2Graph)!;
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch);
        return (snapshot, graph.Services.Single(), graph.Resources.Single(), graph.Publications.Single());
    }

    private sealed class RecordingWriter(bool supportsOutbox, FeatureEditResult result = default)
        : IFeatureWriter, IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => supportsOutbox;
        public string? CapabilityLimitationDescription => null;
        public int ApplyCalls { get; private set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            return Task.FromResult(result);
        }
    }
}
