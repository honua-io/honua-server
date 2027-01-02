// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed class GeoServerImportWorkspaceScopingTests
{
    [Fact]
    public async Task ImportConfigurationAsync_WhenWorkspaceNamesIsSet_OnlyWritesCatalogEntriesForScopedWorkspaces()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var request = new GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            ImportStyles = false,
            AutoPublishLayers = true,
            WorkspaceNames = new[] { "ops" },
            RequestTimeoutSeconds = 5
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(request);

        result.Success.Should().BeTrue();
        result.ApplyExecution.Should().NotBeNull();

        // Scoped workspace 'ops' is written.
        catalogWriter.Requests.Select(r => r.ServiceName).Should().Contain("ops");

        // The out-of-scope workspace 'team-b' (and its layer-group / layer rows) MUST
        // never be persisted to honua.services even though the fixture exposes them.
        catalogWriter.Requests.Should().OnlyContain(r =>
            !r.ServiceName.Contains("team-b", StringComparison.OrdinalIgnoreCase));

        // Apply execution must not include 'applied' steps for team-b.
        result.ApplyExecution!.StepResults.Should().NotContain(step =>
            step.Outcome == "applied" &&
            step.SourceId.Contains("team-b", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ImportConfigurationAsync_WhenWorkspaceNamesIsSet_DoesNotIncludeOutOfScopeWorkspaceStep()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var request = new GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            ImportStyles = false,
            AutoPublishLayers = true,
            WorkspaceNames = new[] { "ops" },
            RequestTimeoutSeconds = 5
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(request);

        var workspaceSteps = result.ApplyExecution!.StepResults
            .Where(step => step.Kind == "workspace")
            .ToArray();

        workspaceSteps.Should().ContainSingle(step => step.SourceId == "workspace:ops");
        workspaceSteps.Should().NotContain(step => step.SourceId == "workspace:team-b",
            "filter must exclude out-of-scope workspaces from the apply plan and the apply execution");
    }

    [Fact]
    public async Task ImportConfigurationAsync_WhenAllWorkspacesRequested_WritesEveryWorkspace()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var request = new GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            ImportStyles = false,
            AutoPublishLayers = true,
            // Without a WorkspaceNames filter, import all workspaces.
            RequestTimeoutSeconds = 5
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(request);

        result.Success.Should().BeTrue();
        catalogWriter.Requests.Select(r => r.ServiceName)
            .Should().Contain("ops")
            .And.Contain("team-b");
    }

    [Fact]
    public async Task ImportConfigurationAsync_WhenScopedToTeamB_OnlyWritesTeamB()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var request = new GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            ImportStyles = false,
            AutoPublishLayers = true,
            WorkspaceNames = new[] { "team-b" },
            RequestTimeoutSeconds = 5
        };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(request);

        result.Success.Should().BeTrue();
        catalogWriter.Requests.Select(r => r.ServiceName).Should().Contain("team-b");
        catalogWriter.Requests.Should().OnlyContain(r => r.ServiceName != "ops",
            "writes for the 'ops' workspace must not be issued when scope is limited to 'team-b'");
    }

    [Fact]
    public async Task ImportConfigurationAsync_WhenCrossWorkspaceWriteRejected_LogsEvidence()
    {
        var logger = new RecordingLogger();
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var service = CreateService(new FixtureHttpHandler(new Dictionary<string, string>()), publisher, catalogWriter, logger);
        var filteredResources = CreateOutOfScopeFilteredResources("ops", "team-b");
        var request = new GeoServerImportRequest
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            AutoPublishLayers = true,
            WorkspaceNames = ["ops"],
            RequestTimeoutSeconds = 5
        };

        var workspaceResults = await InvokeWorkspaceGuardAsync(service, filteredResources, request);
        var layerGroupResult = await InvokeStepGuardAsync(service, CreateReadyStep("layer-group", "layergroup:team-b:ops-base"), CreateStepScope(filteredResources, request));
        var layerResult = await InvokeStepGuardAsync(service, CreateReadyStep("layer", "layer:team-b:soils"), CreateStepScope(filteredResources, request));

        workspaceResults.Should().ContainSingle().Which.Outcome.Should().Be("manual-review");
        layerGroupResult.Outcome.Should().Be("manual-review");
        layerResult.Outcome.Should().Be("manual-review");
        catalogWriter.Requests.Should().BeEmpty();

        var rejectedEntries = logger.Entries.Where(static entry => entry.EventId.Id == 8018).ToArray();
        rejectedEntries.Should().HaveCount(3);
        rejectedEntries.Should().OnlyContain(static entry =>
            entry.Level == LogLevel.Warning &&
            entry.EventId.Name == "WorkspaceWriteRejected" &&
            entry.Message.Contains("team-b", StringComparison.Ordinal));
        rejectedEntries.Select(static entry => entry.Message).Should().Contain(m => m.Contains("write: workspace owned by", StringComparison.Ordinal));
        rejectedEntries.Select(static entry => entry.Message).Should().Contain(m => m.Contains("write: layer-group owned by", StringComparison.Ordinal));
        rejectedEntries.Select(static entry => entry.Message).Should().Contain(m => m.Contains("write: layer owned by", StringComparison.Ordinal));
    }

    private static object CreateOutOfScopeFilteredResources(string scopedWorkspace, string rejectedWorkspace)
    {
        var type = typeof(GeoServerImportService).GetNestedType("FilteredResources", BindingFlags.NonPublic)!;
        var instance = Activator.CreateInstance(type)!;
        type.GetProperty("Workspaces")!.SetValue(instance, new[] { new GeoServerWorkspaceInfo { Name = rejectedWorkspace } });
        type.GetProperty("ScopedWorkspaceNames")!.SetValue(instance, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { scopedWorkspace });
        return instance;
    }

    private static object CreateStepScope(object filteredResources, GeoServerImportRequest request)
    {
        var type = typeof(GeoServerImportService).GetNestedType("ApplyStepScope", BindingFlags.NonPublic)!;
        var instance = Activator.CreateInstance(type)!;
        type.GetProperty("FilteredResources")!.SetValue(instance, filteredResources);
        type.GetProperty("Request")!.SetValue(instance, request);
        type.GetProperty("LayersById")!.SetValue(instance, new Dictionary<string, GeoServerLayerInfo>(StringComparer.Ordinal)
        {
            ["layer:team-b:soils"] = new GeoServerLayerInfo { Name = "soils", WorkspaceName = "team-b" }
        });
        type.GetProperty("DataStoresByKey")!.SetValue(
            instance,
            Array.Empty<GeoServerDataStoreInfo>().ToLookup(static store => store.Name, StringComparer.OrdinalIgnoreCase));
        type.GetProperty("CollidingServiceNames")!.SetValue(instance, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        type.GetProperty("LayerGroupsById")!.SetValue(instance, new Dictionary<string, GeoServerLayerGroupInfo>(StringComparer.Ordinal)
        {
            ["layergroup:team-b:ops-base"] = new GeoServerLayerGroupInfo { Name = "ops-base", WorkspaceName = "team-b" }
        });
        type.GetProperty("PublishedLayerIdsBySourceId")!.SetValue(instance, new Dictionary<string, int>(StringComparer.Ordinal));
        return instance;
    }

    private static MigrationApplyPlanStep CreateReadyStep(string kind, string sourceId) => new()
    {
        Sequence = 1,
        StepId = $"{kind}:{sourceId}",
        SourceId = sourceId,
        Kind = kind,
        Action = "apply",
        Disposition = "ready",
        Compatibility = new MigrationCompatibilityAssessment { Level = "compatible", Reason = "Ready for apply." }
    };

    private static Task<IReadOnlyList<MigrationApplyExecutionStepResult>> InvokeWorkspaceGuardAsync(
        GeoServerImportService service,
        object filteredResources,
        GeoServerImportRequest request)
    {
        var method = typeof(GeoServerImportService).GetMethod("ApplyWorkspaceCatalogStepsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var emptyPlan = new MigrationApplyPlanArtifact
        {
            SourceKind = "geoserver-rest",
            Source = new MigrationSourceIdentity { DisplayName = "GeoServer", BaseUrl = request.GeoServerRestUrl },
            ReplayToken = "sha256:0",
            PlanFingerprint = "sha256:0",
            Summary = new MigrationApplyPlanSummary()
        };
        return (Task<IReadOnlyList<MigrationApplyExecutionStepResult>>)method.Invoke(
            service, [CreateWorkspaceApplyContext(filteredResources, request, emptyPlan), CancellationToken.None])!;
    }

    private static object CreateWorkspaceApplyContext(
        object filteredResources,
        GeoServerImportRequest request,
        MigrationApplyPlanArtifact plan)
    {
        var type = typeof(GeoServerImportService).GetNestedType("WorkspaceCatalogApplyContext", BindingFlags.NonPublic)!;
        var instance = Activator.CreateInstance(type)!;
        type.GetProperty("FilteredResources")!.SetValue(instance, filteredResources);
        type.GetProperty("Request")!.SetValue(instance, request);
        type.GetProperty("ApplyPlan")!.SetValue(instance, plan);
        type.GetProperty("CollidingServiceNames")!.SetValue(instance, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return instance;
    }

    private static Task<MigrationApplyExecutionStepResult> InvokeStepGuardAsync(
        GeoServerImportService service,
        MigrationApplyPlanStep step,
        object stepScope)
    {
        var method = typeof(GeoServerImportService).GetMethod("ExecuteApplyStepAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (Task<MigrationApplyExecutionStepResult>)method.Invoke(
            service, [step, stepScope, CancellationToken.None])!;
    }

    [Collection("Database")]
    public sealed class PostgresIntegration(PostgresFixture postgresFixture)
    {
        [Fact]
        public async Task ImportConfigurationAsync_WithRealPostgres_OnlyPersistsScopedWorkspaceRow()
        {
            var fixture = LoadFixture("CatalogApplySlice");
            var publisher = new RecordingLayerPublishingService();
            var catalogWriter = new PostgresMigrationCatalogWriter(NullLogger<PostgresMigrationCatalogWriter>.Instance);

            // Use a unique suffix so this test does not collide with parallel runs
            // sharing the same honua.services table. The catalog writer normalizes
            // names via NormalizeCatalogServiceName so we cannot inject the suffix
            // into the request directly; instead we sandbox the test by cleaning up
            // the rows we expect to see when the run finishes.

            // Snapshot which service rows already exist so we can compare deltas.
            var preexisting = await ListServiceNamesAsync(postgresFixture);

            var connectionProvider = new FixtureConnectionProvider(postgresFixture);
            var request = new GeoServerImportRequest
            {
                GeoServerRestUrl = fixture.ServiceUrl,
                TargetHonuaUrl = "https://honua.example.test",
                DryRun = false,
                ApplyMode = true,
                ImportStyles = false,
                AutoPublishLayers = false,
                WorkspaceNames = new[] { "ops" },
                RequestTimeoutSeconds = 5
            };

            try
            {
                var result = await CreateServiceWithRealConnection(
                        new FixtureHttpHandler(fixture.Responses),
                        publisher,
                        catalogWriter,
                        connectionProvider)
                    .ImportConfigurationAsync(request);

                result.Success.Should().BeTrue();

                var after = await ListServiceNamesAsync(postgresFixture);
                var added = after.Except(preexisting, StringComparer.OrdinalIgnoreCase).ToArray();

                added.Should().Contain("ops",
                    "the scoped workspace catalog row must be written to honua.services");
                added.Should().NotContain("team-b",
                    "the out-of-scope workspace must never produce a honua.services row");
                added.Should().NotContain(name => name.Contains("team-b", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                await CleanupDataSourceRowsAsync(postgresFixture, "datastore:ops:pg", "datastore:team-b:pg-b");
                await CleanupServiceNamesAsync(postgresFixture, "ops", "team-b");
                // Layer-group rows from this fixture have workspace-qualified names.
                await CleanupServiceNamesAsync(postgresFixture, "ops-ops-base", "team-b-ops-base");
            }
        }

        private static async Task<HashSet<string>> ListServiceNamesAsync(PostgresFixture postgresFixture)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var connection = await postgresFixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT service_name FROM honua.services";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(0));
            }

            return names;
        }

        private static async Task CleanupServiceNamesAsync(PostgresFixture postgresFixture, params string[] serviceNames)
        {
            // Honua.services is a literal, process-global catalog table (not
            // search_path isolated), so route this DELETE through the shared seed advisory
            // lock to keep parallel [Collection("Database")] tests off the 40P01 deadlock path.
            await postgresFixture.ApplyGlobalSeedSqlAsync(
                "DELETE FROM honua.services WHERE service_name = ANY(@names)",
                command => command.Parameters.Add(new NpgsqlParameter("@names", serviceNames)));
        }

        private static async Task CleanupDataSourceRowsAsync(PostgresFixture postgresFixture, params string[] sourceIds)
        {
            // Honua.migration_data_sources is a literal, process-global catalog table
            // (not search_path isolated), so route this DELETE through the shared seed advisory
            // lock to keep parallel [Collection("Database")] tests off the 40P01 deadlock path.
            await postgresFixture.ApplyGlobalSeedSqlAsync(
                "DELETE FROM honua.migration_data_sources WHERE source_id = ANY(@sourceIds)",
                command => command.Parameters.Add(new NpgsqlParameter("@sourceIds", sourceIds)));
        }

        private static GeoServerImportService CreateServiceWithRealConnection(
            HttpMessageHandler handler,
            ILayerPublishingService layerPublishingService,
            IMigrationCatalogWriter catalogWriter,
            IAdoNetDatabaseConnectionProvider connectionProvider)
        {
            var httpClient = new HttpClient(handler);
            var restClient = new GeoServerRestClient(
                httpClient,
                NullLogger<GeoServerRestClient>.Instance,
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

            var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Strict);
            crsRegistry.Setup(registry => registry.ResolveBySridAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int srid, CancellationToken _) => new ValueTask<CrsDefinition?>(
                    srid switch
                    {
                        3857 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth, false),
                        4326 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/4326", 4326, AxisOrder.EastNorth, true),
                        _ => null
                    }));

            return new GeoServerImportService(
                restClient,
                connectionProvider,
                crsRegistry.Object,
                NullLogger<GeoServerImportService>.Instance,
                layerPublishingService: layerPublishingService,
                catalogWriter: catalogWriter);
        }
    }

    private static FixtureScenario LoadFixture(string scenario)
    {
        // All segments after AppContext.BaseDirectory are fixed literals or a test-scenario name
        // (always a short identifier, never containing '/' or a drive letter), so Path.Combine
        // cannot drop earlier segments here (cs/path-combine false positive).
        var fixturePath = Path.Join(
            AppContext.BaseDirectory,
            "Features",
            "Import",
            "Fixtures",
            "GeoServer",
            $"{scenario}.json");

        using var document = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var root = document.RootElement;
        var serviceUrl = root.GetProperty("serviceUrl").GetString()
            ?? throw new InvalidDataException($"Fixture {scenario} is missing serviceUrl.");
        var responses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in root.GetProperty("responses").EnumerateObject())
        {
            responses[entry.Name] = entry.Value.ValueKind == JsonValueKind.String
                ? entry.Value.GetString() ?? string.Empty
                : entry.Value.GetRawText();
        }

        return new FixtureScenario(serviceUrl, responses);
    }

    private static GeoServerImportService CreateService(
        HttpMessageHandler handler,
        ILayerPublishingService? layerPublishingService = null,
        IMigrationCatalogWriter? catalogWriter = null,
        ILogger<GeoServerImportService>? logger = null)
    {
        var httpClient = new HttpClient(handler);
        var restClient = new GeoServerRestClient(
            httpClient,
            NullLogger<GeoServerRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var connectionProvider = new Mock<IAdoNetDatabaseConnectionProvider>(MockBehavior.Strict);
        var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Strict);

        if (layerPublishingService != null || catalogWriter != null)
        {
            connectionProvider.Setup(provider => provider.GetConnectionString())
                .Returns("Host=localhost;Database=honua");
        }

        crsRegistry.Setup(registry => registry.ResolveBySridAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((int srid, CancellationToken _) => new ValueTask<CrsDefinition?>(
                srid switch
                {
                    3857 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth, false),
                    4326 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/4326", 4326, AxisOrder.EastNorth, true),
                    _ => null
                }));

        return new GeoServerImportService(
            restClient,
            connectionProvider.Object,
            crsRegistry.Object,
            logger ?? NullLogger<GeoServerImportService>.Instance,
            layerPublishingService: layerPublishingService,
            catalogWriter: catalogWriter);
    }

    private sealed record FixtureScenario(string ServiceUrl, IReadOnlyDictionary<string, string> Responses);

    private sealed class FixtureHttpHandler : HttpMessageHandler
    {
        private readonly IReadOnlyDictionary<string, string> _responses;

        public FixtureHttpHandler(IReadOnlyDictionary<string, string> responses)
        {
            _responses = responses;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            if (!_responses.TryGetValue(pathAndQuery, out var body))
            {
                throw new InvalidOperationException(
                    $"Fixture has no response for {pathAndQuery}. Add it to the fixture JSON or correct the request path.");
            }

            var contentType = pathAndQuery.EndsWith(".xml", StringComparison.Ordinal)
                ? "application/xml"
                : pathAndQuery.EndsWith(".sld", StringComparison.Ordinal)
                    ? "application/vnd.ogc.sld+xml"
                    : "application/json";

            // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that invokes
            // this handler; it is disposed by the caller, not here (cs/local-not-disposed false positive).
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType)
            });
        }
    }

    private sealed class RecordingLayerPublishingService : ILayerPublishingService
    {
        public Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
            string connectionString,
            string serviceName,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<PublishedLayerSummary> PublishLayerAsync(
            string connectionString,
            LayerPublishRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PublishedLayerSummary
            {
                StorageLayerId = 200,
                LayerName = request.LayerName ?? request.Table,
                Schema = request.Schema,
                Table = request.Table,
                Description = request.Description,
                GeometryType = request.GeometryType ?? "LineString",
                Srid = request.Srid ?? 4326,
                PrimaryKey = request.PrimaryKey,
                FieldCount = 0,
                Enabled = request.Enabled,
                ServiceName = request.ServiceName ?? "default"
            });

        public Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
            string connectionString,
            int layerId,
            string serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PublishedLayerSummary?>(null);

        public Task<TablePublishValidationResult> ValidateTableForPublishAsync(
            string connectionString,
            TablePublishValidationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TablePublishValidationResult
            {
                IsValid = true,
                Status = "valid",
                Schema = request.Schema,
                Table = request.Table,
                ServiceName = request.ServiceName ?? "default"
            });

        public Task<PublishedLayerSummary?> SetLayerEnabledAsync(
            string connectionString,
            int layerId,
            string? serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PublishedLayerSummary?>(null);

        public Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
            string connectionString,
            string serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
            string connectionString,
            string serviceName,
            CancellationToken cancellationToken = default)
            => Task.FromResult<LayerExtentRefreshResult?>(null);

        public Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
            string connectionString,
            int layerId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<MaterializedFeatureRefreshResult?>(null);

        public Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
            string connectionString,
            string? schema,
            string table,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([]);
    }

    private sealed class RecordingMigrationCatalogWriter : IMigrationCatalogWriter
    {
        private readonly HashSet<string> _existing = new(StringComparer.OrdinalIgnoreCase);

        public List<MigrationCatalogServiceRequest> Requests { get; } = [];

        public Task<MigrationCatalogWriteOutcome> EnsureCatalogServiceAsync(
            string connectionString,
            MigrationCatalogServiceRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var outcome = _existing.Add(request.ServiceName)
                ? MigrationCatalogWriteOutcome.Created
                : MigrationCatalogWriteOutcome.AlreadyExists;
            return Task.FromResult(outcome);
        }

        // Workspace-scoping tests only exercise catalog-service writes; the
        // data-source / feature-copy / style writers are no-op stubs here so this
        // double satisfies the contract.
        public Task<MigrationCatalogWriteOutcome> EnsureDataSourceAsync(
            string connectionString,
            MigrationDataSourceRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(MigrationCatalogWriteOutcome.Created);

        public Task<MigrationFeatureCopyOutcome> CopyFeatureDataAsync(
            string connectionString,
            MigrationFeatureCopyRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new MigrationFeatureCopyOutcome
            {
                Status = MigrationFeatureCopyStatus.AlreadyApplied,
                RowCount = 0
            });

        public Task<MigrationCatalogWriteOutcome> EnsureStyleAsync(
            string connectionString,
            MigrationStyleRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(MigrationCatalogWriteOutcome.Created);

        public Task<MigrationRelationshipApplyOutcome[]> EnsureRelationshipsAsync(
            string connectionString,
            Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphStore? graphStore,
            MigrationRelationshipApplyRequest[] requests,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<MigrationRelationshipApplyOutcome>());

        public Task<MigrationTableColumn[]?> ReadTableColumnsAsync(string connectionString, MigrationTableName table, CancellationToken cancellationToken = default)
            => Task.FromResult<MigrationTableColumn[]?>(null);
    }

    private sealed class RecordingLogger : ILogger<GeoServerImportService>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, eventId, formatter(state, exception)));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class FixtureConnectionProvider(PostgresFixture postgresFixture) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => postgresFixture.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await postgresFixture.DataSource.OpenConnectionAsync(cancellationToken);

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => operation();
    }
}
