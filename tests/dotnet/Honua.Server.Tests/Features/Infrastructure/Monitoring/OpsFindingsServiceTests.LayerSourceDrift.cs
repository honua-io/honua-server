// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PublishedLayerWithRenamedColumn_RaisesCriticalFindingNamingLayerAndColumnAndClearsWhenFixed()
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult(
                [new LayerSourceDriftEntry(42, "parcels")
                {
                    QualifiedTableName = "public.parcels",
                    SourceMissing = false,
                    ChangedColumns = ["owner_name"],
                }]));

        var service = CreateDriftService(probe);
        var evaluation = await service.EvaluateWithEvidenceAsync();

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("parcels", finding.Title, StringComparison.Ordinal);
        Assert.Contains("owner_name", finding.Explanation, StringComparison.Ordinal);
        Assert.Contains("column:owner_name", finding.EvidenceRefs, StringComparer.Ordinal);
        Assert.Equal([OpsFindingsService.LayerSourceDriftSourceId], OpsFindingEvidenceMap.RequiredSourceIds(finding));

        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([]));

        var cleared = await service.EvaluateWithEvidenceAsync();
        Assert.DoesNotContain(cleared.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_LayerSourceDriftScanTruncatedOrPartiallyFailed_PublishesPartialEvidence()
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([]) { Truncated = true, UncheckedLayerIds = [42] });

        var evaluation = await CreateDriftService(probe).EvaluateWithEvidenceAsync();

        var source = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == OpsFindingsService.LayerSourceDriftSourceId);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.Truncated, source.ReasonCodes);
        Assert.Equal(
            [OpsFindingId.Create(OpsFindingsService.RuleLayerSourceDrift, new OpsFindingSubject { WorkloadId = "layer:42" })],
            evaluation.UncheckedFindingIds);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_LayerSourceDriftProbeUnavailable_PublishesUnavailableEvidence()
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LayerSourceDriftScanResult>(new InvalidOperationException("catalog down")));

        var evaluation = await CreateDriftService(probe).EvaluateWithEvidenceAsync();

        var source = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == OpsFindingsService.LayerSourceDriftSourceId);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, source.ReasonCodes);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ColumnRenamedOnlyByCase_RaisesCriticalLayerSourceDriftFinding()
    {
        var table = new TableInfo
        {
            Schema = "public",
            Table = "parcels",
            Columns = [new() { Name = "id", DataType = "integer", IsPrimaryKey = true }, new() { Name = "Owner_Name", DataType = "text" }],
        };
        var extraField = new MetadataV2Field { Name = "owner_name", Type = MetadataV2FieldType.String };

        var evaluation = await EvaluateRealDriftProbeAsync(
            BuildSingleLayerDriftGraph(new DriftLayerSpec(42, "parcels") { ExtraFields = [extraField] }),
            new RealDriftProbeOptions { Table = table });

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("owner_name", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_ColumnTypeFamilyChanged_RaisesCriticalLayerSourceDriftFinding()
    {
        var table = new TableInfo
        {
            Schema = "public",
            Table = "parcels",
            Columns = [new() { Name = "id", DataType = "integer", IsPrimaryKey = true }, new() { Name = "population", DataType = "text" }],
        };
        var extraField = new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer };

        var evaluation = await EvaluateRealDriftProbeAsync(
            BuildSingleLayerDriftGraph(new DriftLayerSpec(42, "parcels") { ExtraFields = [extraField] }),
            new RealDriftProbeOptions { Table = table });

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("population", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_BrokenSqlQueryLayerBinding_RaisesCriticalLayerSourceDriftFinding()
    {
        var graph = BuildSingleLayerDriftGraph(new DriftLayerSpec(42, "parcels_query")
        {
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding { Sql = "SELECT id FROM parcels" },
        });
        Func<DbConnection, SqlQueryIntrospectionRequest, CancellationToken, Task<SqlQueryIntrospectionResult>> introspector =
            (_, _, _) =>
            {
                var pgEx = new PostgresException("relation \"parcels\" does not exist", "ERROR", "ERROR", "42P01");
                return Task.FromException<SqlQueryIntrospectionResult>(
                    new LayerPublishingException(LayerPublishingErrorKind.Validation, pgEx.MessageText, pgEx));
            };

        var evaluation = await EvaluateRealDriftProbeAsync(
            graph,
            new RealDriftProbeOptions { SqlQueryIntrospector = introspector });

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("parcels_query", finding.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(finding.EvidenceRefs, item => item.StartsWith("source-table:", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_RecordedSourceChangeInLog_RaisesCriticalLayerSourceDriftFinding()
    {
        var table = new TableInfo
        {
            Schema = "public",
            Table = "parcels",
            Columns = [new() { Name = "id", DataType = "integer", IsPrimaryKey = true }],
        };
        var fixedClock = new FixedDriftClock(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero));
        var changeLog = new LayerSourceDriftProbeTests.InMemoryLayerSourceChangeLog();
        await changeLog.RecordAsync(
            new LayerSourceChange(42, ["owner_name"]) { DetectedAt = fixedClock.GetUtcNow() },
            CancellationToken.None);

        var evaluation = await EvaluateRealDriftProbeAsync(
            BuildSingleLayerDriftGraph(new DriftLayerSpec(42, "parcels")),
            new RealDriftProbeOptions { Table = table, ChangeLog = changeLog, Clock = fixedClock });

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("owner_name", finding.Explanation, StringComparison.Ordinal);
    }

    private sealed record RealDriftProbeOptions
    {
        public TableInfo? Table { get; init; }

        public ILayerSourceChangeLog? ChangeLog { get; init; }

        public Func<DbConnection, SqlQueryIntrospectionRequest, CancellationToken, Task<SqlQueryIntrospectionResult>>? SqlQueryIntrospector { get; init; }

        public TimeProvider? Clock { get; init; }
    }

    private static async Task<OpsFindingsEvaluation> EvaluateRealDriftProbeAsync(
        MetadataV2Graph graph,
        RealDriftProbeOptions options)
    {
        using var provider = BuildRealDriftServiceProvider(graph, options);
        using var scope = provider.CreateScope();
        var probe = scope.ServiceProvider.GetRequiredService<OpsFindingsExtendedSignals>().LayerSourceDriftProbe!;
        return await CreateDriftService(probe).EvaluateWithEvidenceAsync();
    }

    private static ServiceProvider BuildRealDriftServiceProvider(
        MetadataV2Graph graph,
        RealDriftProbeOptions options)
    {
        var discovery = Substitute.For<ITableDiscoveryService>();
        discovery.DiscoverTableAsync(Arg.Any<DbConnection>(), Arg.Any<TableDiscoveryLookup>(), Arg.Any<CancellationToken>())
            .Returns(options.Table);
        discovery.DiscoverPostGisTablesAsync(Arg.Any<DbConnection>(), Arg.Any<CancellationToken>()).Returns([]);

        var services = new ServiceCollection();
        services.AddLogging();
        if (options.Clock is not null)
        {
            services.AddSingleton(options.Clock);
        }

        services.AddSingleton(Substitute.For<IComposeExecutorClient>());
        services.AddSingleton<IOptionsMonitor<ControlPlaneOptions>>(new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()));
        services.AddSingleton(Options.Create(new ComposeExecutorOptions()));
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(discovery);
        services.AddSingleton(Substitute.For<IAdoNetDatabaseConnectionProvider>());
        services.AddSingleton(Substitute.For<IFilterExpressionService>());
        services.AddScoped(sp => new LayerValidationDependencies(
            sp.GetRequiredService<ITableDiscoveryService>(),
            sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>())
        {
            SqlQueryIntrospector = options.SqlQueryIntrospector,
        });
        services.AddScoped<LayerValidationService>();
        if (options.ChangeLog is not null)
        {
            services.AddSingleton(options.ChangeLog);
        }

        services.AddObservability(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    private sealed class FixedDriftClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record DriftLayerSpec(int LayerId, string Name)
    {
        public IReadOnlyList<MetadataV2Field>? ExtraFields { get; init; }

        public MetadataV2StorageType StorageType { get; init; } = MetadataV2StorageType.RelationalTable;

        public MetadataV2SqlQueryBinding? SqlQuery { get; init; }
    }

    private static MetadataV2Graph BuildSingleLayerDriftGraph(DriftLayerSpec spec)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var idText = spec.LayerId.ToString(CultureInfo.InvariantCulture);
        return new MetadataV2Graph
        {
            Resources = [BuildDriftResource(spec, active)],
            StorageBindings = [BuildDriftBinding(spec, active)],
            Services = [new() { Metadata = new() { Id = "service.parcels", Name = "Parcels" }, Status = active, Route = "/parcels" }],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new() { Id = $"publication.{spec.LayerId}", Name = spec.Name },
                    ServiceId = "service.parcels",
                    ResourceId = $"resource.{spec.LayerId}",
                    StorageBindingId = $"storage.{spec.LayerId}",
                    Status = active,
                    Identifier = new() { Value = idText, IsNumeric = true },
                    PublicationType = MetadataV2LayerType.OgcCollection,
                    IsPrimary = true,
                },
            ],
        };
    }

    private static MetadataV2Object BuildDriftResource(DriftLayerSpec spec, MetadataV2Status active) => new()
    {
        Metadata = new() { Id = $"resource.{spec.LayerId}", Name = spec.Name },
        Type = MetadataV2ObjectType.Table,
        Status = active,
        StorageBindingIds = [$"storage.{spec.LayerId}"],
        SchemaFields = [new() { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] }, .. spec.ExtraFields ?? []],
    };

    private static MetadataV2StorageBinding BuildDriftBinding(DriftLayerSpec spec, MetadataV2Status active) => new()
    {
        Metadata = new() { Id = $"storage.{spec.LayerId}", Name = $"storage.{spec.LayerId}" },
        ResourceId = $"resource.{spec.LayerId}",
        Status = active,
        StorageType = spec.StorageType,
        Locator = $"public.{spec.Name}",
        StorageLayerId = spec.LayerId,
        SqlQuery = spec.SqlQuery,
        Options = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("id"),
            ["storageSrid"] = JsonSerializer.SerializeToElement(4326),
            ["sourceBacked"] = JsonSerializer.SerializeToElement("true"),
        },
    };

    private static OpsFindingsService CreateDriftService(ILayerSourceDriftProbe probe)
        => new(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals { LayerSourceDriftProbe = probe });
}
