// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private IRuntimeTunableAdmissionGate? _admissionGate;
    private bool? _preferSerialSourceSpatialCounts;
    private PostgresBoundConnectionProvider? _boundProvider;
    private DataConnection? _boundConnection;

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.Polygon)]
    [InlineData(MetadataV2GeometryType.LineString)]
    public async Task QueryAsync_QueuedOrderedViewport_OnlyCountConservesWorkersWhileSaturated(
        MetadataV2GeometryType geometryType)
    {
        await CreateCountProbeAsync(geometryType);
        _admissionGate = Substitute.For<IRuntimeTunableAdmissionGate>();
        var reader = CreateReader("probed_shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2);
        var backend = await ReadBackendSettingsAsync();

        for (var pass = 0; pass < 8; pass++)
        {
            var waiting = pass % 2;
            _admissionGate.GetPressure().Returns(new DatabaseAdmissionPressure(6, 6, waiting, 0, 0));
            var page = await reader.QueryAsync(1, query);

            page.TotalCount.Should().Be(150);
            page.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
            page.Items[0].Attributes["name"].Should().Be("force_custom_plan 2 on");
            (await ReadCountProbeAsync()).Should().Be(waiting == 1 ? "force_custom_plan 0 off" : "force_custom_plan 2 on");
            await AssertSessionRestoredAsync();
            (await ReadBackendSettingsAsync()).Should().Be(backend);
        }

        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("/* honua:custom-ordered-viewport */ COUNT(*)", StringComparison.Ordinal));
        statements.Should().Contain(sql => sql.Contains("/* honua:serial-ordered-viewport-count */ COUNT(*)", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task CountAsync_QueuedOrderedViewport_SourceBindingUsesSharedGate()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.serial_shapes AS SELECT * FROM {_schema}.shapes
            WHERE current_setting('max_parallel_workers_per_gather') = '0' AND current_setting('jit') = 'off';
            """);
        using var gate = new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 2,
            AdaptiveConcurrencyEnabled = false,
            ConnectionAcquisitionTimeoutSeconds = 30
        });
        using var primary = new CachingDatabaseConnectionProvider(_source,
            NullLogger<CachingDatabaseConnectionProvider>.Instance, concurrencyGate: gate);
        using var cache = new SecureConnectionDataSourceCache(new ConfigurationBuilder().Build());
        _boundProvider = new PostgresBoundConnectionProvider(cache, primary);
        _boundConnection = new DataConnection { Id = _schema, IsEncrypted = false, ConnectionString = fixture.ConnectionString };
        _admissionGate = gate;
        var reader = CreateReader("serial_shapes", Reads.OnePass);
        var query = OrderedViewport(49, 2);

        (await reader.CountAsync(1, query)).Should().Be(0);
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        (await gate.WaitAsync(CancellationToken.None)).Should().BeTrue();
        var count = reader.CountAsync(1, query);
        gate.GetPressure().QueuedWaiters.Should().Be(1);
        var next = gate.WaitAsync(CancellationToken.None);
        gate.GetPressure().QueuedWaiters.Should().Be(2);

        // The count acquires the first released slot with another request still waiting.
        gate.Release();
        (await count).Should().Be(150);
        (await next).Should().BeTrue();
        gate.Release(2);
        (await reader.CountAsync(1, query)).Should().Be(0);
        gate.GetPressure().InFlight.Should().Be(0);
    }

    [IntegrationTest]
    public async Task CountAsync_QueuedOrderedViewport_PreservesExplicitGenericPlanAndRestoresSettings()
    {
        await CreateCountProbeAsync(MetadataV2GeometryType.LineString);
        await ForceGenericPlanAsync();
        QueueDatabaseRequests();
        var reader = CreateReader("probed_shapes", Reads.OnePass);
        var backend = await ReadBackendSettingsAsync();

        (await reader.CountAsync(1, OrderedViewport(49, 2) with { Limit = 1000 })).Should().Be(150);
        (await ReadCountProbeAsync()).Should().Be("force_generic_plan 0 off");
        await AssertSessionRestoredAsync();
        (await ReadBackendSettingsAsync()).Should().Be(backend);
    }

    [IntegrationTheory]
    [InlineData(5, 6, null)]
    [InlineData(1, 1, null)]
    [InlineData(6, 6, false)]
    public async Task CountAsync_QueuedOrderedViewport_RespectsHeadroomSingleReaderAndOptOut(
        int inFlight, int limit, bool? preference)
    {
        await CreateCountProbeAsync(MetadataV2GeometryType.Polygon);
        _preferSerialSourceSpatialCounts = preference;
        _admissionGate = Substitute.For<IRuntimeTunableAdmissionGate>();
        _admissionGate.GetPressure().Returns(new DatabaseAdmissionPressure(inFlight, limit, 1, 0, 0));
        var reader = CreateReader("probed_shapes", Reads.OnePass);

        (await reader.CountAsync(1, OrderedViewport(49, 2))).Should().Be(150);
        (await ReadCountProbeAsync()).Should().Be("force_custom_plan 2 on");
    }

    private void QueueDatabaseRequests()
    {
        _admissionGate = Substitute.For<IRuntimeTunableAdmissionGate>();
        _admissionGate.GetPressure().Returns(new DatabaseAdmissionPressure(6, 6, 12, 0, 0));
    }

    private async Task CreateCountProbeAsync(MetadataV2GeometryType geometryType)
    {
        await CreateShapesAsync(geometryType);
        // The count projects no attributes. A volatile predicate records its settings on the single pooled backend.
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.probed_shapes AS SELECT * FROM {_schema}.shapes
            WHERE set_config('probe.viewport_plan', name, false) IS NOT NULL;
            """);
    }

    private async Task<string> ReadCountProbeAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT current_setting('probe.viewport_plan')", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
