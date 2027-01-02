// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Configuration;
using Honua.Core.Features.Assets;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Server.Features.Assets;
using Honua.Server.Features.Protocols.Grpc;
using Honua.Server.Features.Protocols.SpatialAnalytics;
using Honua.Server.Features.Protocols.SpatialAnalytics.Models;
using Honua.Server.Hosting.ComposeExecutor;
using Honua.Server.Hosting.KeyRingReset;
using Honua.Server.Startup;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.Admin)]
public sealed class AuditFixServer_Batch4ServerOpsGrpcTests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task SOPS01_KeyRingResetCommand_RefusesMalformedOrUnresolvedAuditChainKeyBeforeTouchingDatabase()
    {
        // 1. Malformed base64 audit chain key must be refused in preflight (exit code 2),
        //    never reaching Postgres (which would fail with exit code 1 on unreachable port).
        var malformedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KeyRingResetMode.SwitchKey] = "true",
                [KeyRingResetMode.ConfirmKey] = KeyRingResetMode.ExpectedConfirmation,
                ["DataSource:Provider"] = "postgis",
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=honua;Username=postgres;Password=x;Timeout=1",
                [AuditChainVerificationOptions.SectionName + ":Key"] = "not-valid-base64!!!",
            })
            .Build();

        using var malformedOut = new StringWriter();
        var malformedExit = await KeyRingResetCommand.RunAsync(
            new KeyRingResetCommand.Context(malformedConfig)
            {
                KeyRequirement = ManagedKeyRequirement.AllowEphemeral,
            },
            malformedOut);

        malformedExit.Should().Be(KeyRingResetOutcome.Refused.ExitCode,
            "malformed AuditLog:ChainVerification:Key must be refused before discarding protected state");
        malformedOut.ToString().Should().Contain("before any state was modified");

        // 2. Unresolved env: reference must also be refused before touching Postgres.
        var envRefConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KeyRingResetMode.SwitchKey] = "true",
                [KeyRingResetMode.ConfirmKey] = KeyRingResetMode.ExpectedConfirmation,
                ["DataSource:Provider"] = "postgis",
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=honua;Username=postgres;Password=x;Timeout=1",
                [AuditChainVerificationOptions.SectionName + ":Key"] = "env:HONUA_MISSING_AUDIT_CHAIN_KEY",
            })
            .Build();

        using var envOut = new StringWriter();
        var envExit = await KeyRingResetCommand.RunAsync(
            new KeyRingResetCommand.Context(envRefConfig)
            {
                KeyRequirement = ManagedKeyRequirement.AllowEphemeral,
                GetEnvironmentVariable = _ => null,
            },
            envOut);

        envExit.Should().Be(KeyRingResetOutcome.Refused.ExitCode,
            "unresolved env: reference for AuditLog:ChainVerification:Key must be refused in preflight");
        envOut.ToString().Should().Contain("HONUA_MISSING_AUDIT_CHAIN_KEY");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task SOPS03_ComposeExecutorCommand_StalledClientDoesNotDeadlockSecondClient()
    {
        var tempDir = Path.Join(Path.GetTempPath(), "honua-compose-exec-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var socketPath = Path.Join(tempDir, "exec.sock");
        var options = new ComposeExecutorOptions
        {
            SocketPath = socketPath,
            ProjectDirectory = tempDir,
            ProjectName = "honua-test",
        };

        // The server holds the stalled client for longer than the test waits, so an answer to the
        // second client proves that it did not queue behind the first.
        var stalledClientHold = TimeSpan.FromMinutes(5);
        var responseLimit = TimeSpan.FromSeconds(60);
        using var cts = new CancellationTokenSource();
        var serverTask = ComposeExecutorCommand.ServeAsync(options, ioTimeout: stalledClientHold, cts.Token);

        try
        {
            // Wait until Unix domain socket is bound.
            var deadline = DateTime.UtcNow.Add(responseLimit);
            while (!File.Exists(socketPath) && !serverTask.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }
            File.Exists(socketPath).Should().BeTrue("executor socket should be created");

            // Client 1 connects and stalls without sending newline.
            using var stalledClient = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await stalledClient.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await stalledClient.SendAsync(Encoding.UTF8.GetBytes("{\"partial\":"), SocketFlags.None, cts.Token);

            // Client 2 connects while Client 1 is still stalled and sends a complete (invalid JSON) line.
            // It must get a response without blocking behind Client 1.
            using var healthyClient = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await healthyClient.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await healthyClient.SendAsync(Encoding.UTF8.GetBytes("{invalid}\n"), SocketFlags.None, cts.Token);

            var responseBuffer = new byte[4096];
            var received = await healthyClient
                .ReceiveAsync(responseBuffer, SocketFlags.None, cts.Token)
                .AsTask()
                .WaitAsync(responseLimit);

            received.Should().BeGreaterThan(0, "healthy client must receive a response while client 1 is stalled");
            var responseText = Encoding.UTF8.GetString(responseBuffer, 0, received);
            responseText.Should().Contain("\"ok\":false");
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask.WaitAsync(responseLimit);
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp socket directory.
            }
        }
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SOPS04_Migration264_AddsRealtimeSecurityTriggersForSecurityConfigurationDocumentKinds()
    {
        var sql = ReadEmbeddedMigration("264_AddRealtimeSecurityTriggersForConfigurationDocuments.sql");

        sql.Should().Contain("realtime_security_configuration_document()");
        sql.Should().Contain("$HonuaSchema$.configuration_documents");
        sql.Should().Contain("$HonuaSchema$.realtime_append('security'");
        sql.Should().Contain("CREATE OR REPLACE TRIGGER");

        foreach (var kind in new[]
        {
            "oidc-provider",
            "client-certificate-trust",
            "client-certificate-trust-configured",
            "embed-key",
            "agent-authority-ceiling",
            "console-share",
        })
        {
            sql.Should().Contain($"'{kind}'", $"migration 264 must trigger realtime security invalidation for '{kind}'");
        }
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SOPS05_Migration265_FixesBulkUpsertOrderingNullKeyPreservationAndNullDatumSourceSrid()
    {
        var sql = ReadEmbeddedMigration("265_FixBulkUpsertImportFeaturesOrderingAndDatumSrid.sql");

        sql.Should().Contain("CREATE OR REPLACE FUNCTION honua.bulk_upsert_import_features(");
        sql.Should().Contain("WITH ORDINALITY AS t(wkb, srid, props, ord)");
        sql.Should().Contain("ORDER BY %s, ord DESC", "duplicate keyed rows must resolve deterministically last-write-wins");
        sql.Should().Contain("IS NULL", "rows with NULL key columns must be separated from DISTINCT ON");
        sql.Should().Contain("UNION ALL", "NULL-keyed rows must be preserved alongside deduplicated keyed rows");
        sql.Should().Contain("IF datum_source_srid IS NULL THEN", "NULL datum_source_srid must be guarded before SQL format()");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SOPS06_AuthenticationOptionsRegistration_EnforcesHttpsForBasicAuthInNonDevNonTestEnvironments()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:BasicCompatibility:RequireHttps"] = "false",
                ["HONUA_REQUIRE_HTTPS_FOR_BASIC_AUTH"] = "false",
            })
            .Build();

        foreach (var envName in new[] { "Staging", "Production", "QA", "PreProd" })
        {
            var services = new ServiceCollection();
            services.AddHonuaAuthenticationOptions(config, new StubHostEnvironment(envName));
            using var sp = services.BuildServiceProvider();
            var options = sp.GetRequiredService<IOptions<ApiKeyAuthenticationOptions>>().Value;

            options.RequireHttpsForBasicAuth.Should().BeTrue(
                $"Basic auth HTTPS must be strictly enforced in '{envName}' environment");
        }

        foreach (var relaxedEnv in new[] { "Development", "Test" })
        {
            var services = new ServiceCollection();
            services.AddHonuaAuthenticationOptions(config, new StubHostEnvironment(relaxedEnv));
            using var sp = services.BuildServiceProvider();
            var options = sp.GetRequiredService<IOptions<ApiKeyAuthenticationOptions>>().Value;

            options.RequireHttpsForBasicAuth.Should().BeFalse(
                $"Development/Test ('{relaxedEnv}') may still honor explicit HTTPS override");
        }
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task SOPS07_AssetProfileActivationValidator_RoutesThroughBoundProviderReaderAndFilterService()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddConnection("conn-ext", "ExternalWarehouse", MetadataV2ConnectionType.Database, provider: DataProviderNames.SqlServer)
            .AddResource(
                "res-assets",
                "Assets",
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Editable = false },
                    new MetadataV2Field { Name = "asset_code", Type = MetadataV2FieldType.String, Editable = true },
                ])
            .AddStorageBinding("bind-assets", "res-assets", "dbo.assets", connectionId: "conn-ext", storageLayerId: 77)
            .AddService("svc-assets", "assets")
            .AddPublication("pub-assets", "svc-assets", "res-assets", layerIndex: 0)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
        var service = snapshot.Graph.Services.Single();
        var resource = snapshot.Graph.Resources.Single();
        var publication = snapshot.Graph.Publications.Single();

        var defaultReader = Substitute.For<IFeatureReader>();
        var boundReader = Substitute.For<IFeatureReader>();
        FeatureQuery? capturedCountQuery = null;
        boundReader.CountAsync(77, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedCountQuery = call.Arg<FeatureQuery>();
                return Task.FromResult(0L);
            });
        boundReader.QueryStatisticsAsync(77, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty));

        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.SqlServer);
        provider.Capabilities.Returns(new FeatureProviderCapabilities
        {
            SupportsQuery = true,
            SupportsCount = true,
            SupportsStatistics = true,
        });
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(boundReader);

        var connectionRegistry = Substitute.For<ISecureConnectionRegistry>();
        connectionRegistry.GetConnectionAsync("conn-ext")
            .Returns(new DataConnection
            {
                Id = "conn-ext",
                Name = "ExternalWarehouse",
                Provider = DataProviderNames.SqlServer,
                ConnectionString = "Server=localhost;Database=assets;",
            });

        var providerRegistry = Substitute.For<IFeatureDataProviderRegistry>();
        providerRegistry.TryGetProvider(DataProviderNames.SqlServer, out Arg.Any<IFeatureDataProvider>())
            .Returns(call =>
            {
                call[1] = provider;
                return true;
            });

        var router = new FeatureProviderQueryRouter(connectionRegistry, providerRegistry);

        var sqlTranslator = Substitute.For<ISqlFilterTranslator>();
        sqlTranslator.Translate(Arg.Any<FilterExpression>(), resource)
            .Returns(new SqlFragment("(attributes->>'asset_code') IS NULL", Array.Empty<object?>()));
        var filterService = new FilterExpressionService(new FilterExpressionTranslator(sqlTranslator));

        var validator = new AssetProfileActivationValidator(defaultReader, router, filterService);
        var target = new FormTargetMetadataResolution(service, publication, resource, 77)
        {
            Snapshot = snapshot,
        };

        var errors = await validator.ValidateAsync(
            target,
            new AssetProfileFieldMap { AssetId = "asset_code" },
            CancellationToken.None);

        errors.Should().BeEmpty();
        defaultReader.ReceivedCalls().Should().BeEmpty("validator must route through FeatureProviderQueryRouter, not default IFeatureReader");
        await boundReader.Received(1).CountAsync(77, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await boundReader.Received(1).QueryStatisticsAsync(77, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        // Non-Postgres providers (such as SQL Server and Oracle) reject Postgres-dialect SqlFilter
        // fragments and require canonical Where predicates instead.
        capturedCountQuery.Should().NotBeNull();
        capturedCountQuery!.Value.Where.Should().Be("asset_code IS NULL");
        capturedCountQuery.Value.SqlFilter.Should().BeNull();
        sqlTranslator.DidNotReceiveWithAnyArgs().Translate(default!, default!);

        var postgresReader = Substitute.For<IFeatureReader>();
        FeatureQuery? capturedPostgresCountQuery = null;
        postgresReader.CountAsync(77, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedPostgresCountQuery = call.Arg<FeatureQuery>();
                return Task.FromResult(0L);
            });
        postgresReader.QueryStatisticsAsync(77, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty));

        var postgresProvider = Substitute.For<IFeatureDataProvider>();
        postgresProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgresProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadOnlyAnalytical);
        postgresProvider.Reader.Returns(postgresReader);

        var postgresGraph = new TestMetadataV2GraphBuilder()
            .AddConnection("conn-pg", "PostgresWarehouse", MetadataV2ConnectionType.Database, provider: DataProviderNames.Postgis)
            .AddResource("res-assets", "Assets", fields: resource.SchemaFields)
            .AddStorageBinding("bind-assets", "res-assets", "public.assets", connectionId: "conn-pg", storageLayerId: 77)
            .AddService("svc-assets", "assets")
            .AddPublication("pub-assets", "svc-assets", "res-assets", layerIndex: 0)
            .Build();
        var postgresSnapshot = new MetadataV2GraphSnapshot(postgresGraph, "etag-2", DateTimeOffset.UtcNow);
        var postgresResource = postgresSnapshot.Graph.Resources.Single();
        sqlTranslator.Translate(Arg.Any<FilterExpression>(), postgresResource)
            .Returns(new SqlFragment("(attributes->>'asset_code') IS NULL", Array.Empty<object?>()));

        var postgresRegistry = Substitute.For<ISecureConnectionRegistry>();
        postgresRegistry.GetConnectionAsync("conn-pg", Arg.Any<CancellationToken>())
            .Returns(new DataConnection
            {
                Id = "conn-pg",
                Name = "PostgresWarehouse",
                Provider = DataProviderNames.Postgis,
                ConnectionString = "Host=localhost;Database=assets;",
            });
        var postgresRouter = new FeatureProviderQueryRouter(
            postgresRegistry,
            new FeatureDataProviderRegistry([postgresProvider]));
        var postgresValidator = new AssetProfileActivationValidator(defaultReader, postgresRouter, filterService);
        var postgresTarget = new FormTargetMetadataResolution(
            postgresSnapshot.Graph.Services.Single(),
            postgresSnapshot.Graph.Publications.Single(),
            postgresResource,
            77)
        {
            Snapshot = postgresSnapshot,
        };

        var postgresErrors = await postgresValidator.ValidateAsync(
            postgresTarget,
            new AssetProfileFieldMap { AssetId = "asset_code" },
            CancellationToken.None);

        postgresErrors.Should().BeEmpty();
        capturedPostgresCountQuery.Should().NotBeNull();
        capturedPostgresCountQuery!.Value.SqlFilter.Should().NotBeNull("Postgres layers use IFilterExpressionService translated SqlFilter");
        capturedPostgresCountQuery.Value.SqlFilter!.Sql.Should().Be("(attributes->>'asset_code') IS NULL");
        capturedPostgresCountQuery.Value.Where.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task PROTO03_GrpcApplyEdits_PublishesChangeEventsWithStorageLayerIdNotPublicLayerIndex()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-parcels",
                "Parcels",
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, Editable = false },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
                ])
            .AddStorageBinding("bind-parcels", "res-parcels", "honua.features", storageLayerId: 42)
            .AddService("svc-parcels", "parcels", protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.Grpc])
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels", layerIndex: 0)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
        var service = snapshot.Graph.Services.Single();
        var resource = snapshot.Graph.Resources.Single();
        var publication = snapshot.Graph.Publications.Single();

        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceLayerV2Async("parcels", 0, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(
                new MetadataV2ServiceLayerTriple(service, publication, resource)
                {
                    StorageLayerId = 42,
                    Snapshot = snapshot,
                }));

        var reader = Substitute.For<IFeatureReader>();
        IFeatureWriter writer = new StubFeatureWriter(42, FeatureEditResult.Success(
            createdCount: 1,
            updatedCount: 0,
            deletedCount: 0,
            createdIds: [101L],
            createResults: [EditOperationResult.Success(101L)]));

        var capturedEvents = new List<FeatureChangeEventRequest>();
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        publisher.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedEvents.Add(call.Arg<FeatureChangeEventRequest>());
                return Task.CompletedTask;
            });

        var crsRegistry = Substitute.For<ICrsRegistry>();

        using var receipts = new GrpcApplyEditsReceipts();
        var grpcService = new HonuaFeatureService(
            resourceValidator,
            reader,
            writer,
            Substitute.For<IStreamingFeatureStore>(),
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(Substitute.For<ICrsDetectionService>(), crsRegistry),
            new FeatureMutationEventService(publisher, outboxCapabilityProvider: Substitute.For<IOutboxCapabilityProvider>()),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            receipts);

        await using var sp = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Substitute.For<ITenantContext>())
            .Configure<RbacOptions>(_ => { })
            .BuildServiceProvider();

        var callContext = new GrpcTestServerCallContext(sp);
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "parcels",
            LayerId = 0,
            Adds =
            {
                new Proto.Feature
                {
                    Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "Parcel A" } },
                },
            },
        };

        var response = await grpcService.ApplyEdits(request, callContext);

        response.AddResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        capturedEvents.Should().ContainSingle();
        capturedEvents[0].LayerId.Should().Be(42,
            "gRPC change events must publish StorageLayerId (42), not public LayerIndex (0)");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void PROTO04_StampResultGlobalIds_UsesResolvedUpdateObjectIdWhenProtoIdIsZero()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "globalid", Type = MetadataV2FieldType.String },
            ],
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" },
        };
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "parcels" } };
        var publication = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" }, ServiceId = "svc-1", ResourceId = "res-1", LayerIndex = 0 };
        var layer = new HonuaFeatureService.GrpcLayerContext(
            service, publication, resource, StorageLayerId: 42, Snapshot: null,
            SpatialReference.WGS84, MetadataV2GeometryType.Point,
            resource.SchemaFields, "objectid", new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        // Update proto carries Id = 0 (real objectId came from attributes), while resolved UpdateObjectIds has 555.
        var request = new Proto.ApplyEditsRequest
        {
            ServiceId = "parcels",
            LayerId = 0,
            UseGlobalIds = false,
            Updates =
            {
                new Proto.Feature
                {
                    Id = 0,
                    Attributes = { ["objectid"] = new Proto.AttributeValue { Int64Value = 555 } },
                },
            },
        };
        var response = new Proto.ApplyEditsResponse
        {
            UpdateResults =
            {
                new Proto.EditResult { ObjectId = 555, Success = true },
            },
        };

        const string expectedGlobalId = "{11111111-1111-1111-1111-111111111111}";
        using var sp = new ServiceCollection().BuildServiceProvider();
        var edit = new HonuaFeatureService.GlobalIdEdit(request, layer, sp)
        {
            Field = "globalid",
            UpdateObjectIds = [555L],
            ExistingGlobalIds = new Dictionary<long, string> { [555L] = expectedGlobalId },
        };

        HonuaFeatureService.StampResultGlobalIds(edit, response);

        response.UpdateResults[0].GlobalId.Should().Be(expectedGlobalId,
            "StampResultGlobalIds must look up ExistingGlobalIds by resolved update object ID, not raw proto Feature.Id");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void PROTO05_SpatialAnalyticsGeometry_PreservesGeometriesMemberOnGeometryCollection()
    {
        const string collectionJson = """
            {"type":"GeometryCollection","geometries":[{"type":"Point","coordinates":[1.0,2.0]},{"type":"LineString","coordinates":[[0.0,0.0],[1.0,1.0]]}]}
            """;
        var properties = new Dictionary<string, object?> { ["geom_json"] = collectionJson };

        var extracted = SpatialAnalyticsRequestHandlers.TryExtractGeoJsonGeometry(properties, "geom_json", out var geometry);

        extracted.Should().BeTrue();
        geometry.Should().NotBeNull();
        geometry!.Type.Should().Be("GeometryCollection");
        geometry.CoordinatesJson.Should().BeNull();
        geometry.GeometriesJson.Should().NotBeNullOrWhiteSpace();

        var serialized = JsonSerializer.Serialize(geometry, SpatialAnalyticsJsonContext.Default.SpatialAnalyticsGeometry);
        using var parsed = JsonDocument.Parse(serialized);
        parsed.RootElement.GetProperty("type").GetString().Should().Be("GeometryCollection");
        parsed.RootElement.TryGetProperty("coordinates", out _).Should().BeFalse("coordinates must be omitted on GeometryCollection");
        parsed.RootElement.TryGetProperty("geometries", out var geometriesEl).Should().BeTrue("geometries member must be preserved");
        geometriesEl.GetArrayLength().Should().Be(2);
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void PROTO06_SetAttachmentParentSelector_MatchesGlobalIdFieldCaseInsensitivelyAndUsesGlobalIdsSelector()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "globalid", Type = MetadataV2FieldType.String },
            ],
            // Deliberately different casing than schema field "globalid".
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "GlobalID", SupportsAttachments = true },
        };
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "parcels" } };
        var publication = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" }, ServiceId = "svc-1", ResourceId = "res-1", LayerIndex = 0 };
        var layer = new HonuaFeatureService.GrpcLayerContext(
            service, publication, resource, StorageLayerId: 42, Snapshot: null,
            SpatialReference.WGS84, MetadataV2GeometryType.Point,
            resource.SchemaFields, "objectid", new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var queryRequest = new Proto.QueryFeaturesRequest { ServiceId = "parcels", LayerId = 0 };
        var parent = new Proto.AttachmentParent
        {
            ServiceId = "parcels",
            LayerId = 0,
            GlobalId = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}",
        };

        HonuaFeatureService.SetAttachmentParentSelector(queryRequest, parent, layer);

        queryRequest.Where.Should().BeEmpty("attachment parent global ID lookup must route through GlobalIds, not hand-rolled Where SQL");
        queryRequest.GlobalIds.Should().ContainSingle()
            .Which.Should().Be("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    }

    private static string ReadEmbeddedMigration(string fileName)
    {
        var assembly = typeof(Program).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith(fileName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Honua.Server.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class GrpcTestServerCallContext : ServerCallContext
    {
        private readonly Dictionary<object, object> _userState = [];

        public GrpcTestServerCallContext(IServiceProvider services)
        {
            _userState["__HttpContext"] = new DefaultHttpContext
            {
                RequestServices = services,
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "editor"),
                    new Claim(ClaimTypes.Role, "admin"),
                ], "Bearer")),
            };
        }

        protected override IDictionary<object, object> UserStateCore => _userState;
        protected override string MethodCore => "/geospatial.v1.FeatureService/ApplyEdits";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "ipv4:127.0.0.1:1234";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("test", new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }

    private sealed class StubFeatureWriter(int expectedLayerId, FeatureEditResult result) : IFeatureWriter
    {
        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            layerId.Should().Be(expectedLayerId);
            return Task.FromResult(result);
        }
    }
}
