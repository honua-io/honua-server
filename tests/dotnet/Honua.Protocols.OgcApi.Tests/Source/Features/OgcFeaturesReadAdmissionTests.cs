// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class OgcFeaturesReadAdmissionTests : IAsyncLifetime
{
    private const string Page = "/ogc/features/collections/1/items?f=json&limit=100&offset=0&sortby=objectid" +
        "&bbox=-122.391,37.779,-122.389,37.781";
    private const string Table = "admission_parcels";
    private const string MaskTable = "rbac_field_mask_policies";
    private const string RivalAdmitted = "rival";
    private const string Answered = "answered";
    private const int Rivals = 6;

    // Stays below two full rounds of the other rivals, with room for rivals admitted while the runner stalls.
    private const int MostRivalsAhead = (2 * (Rivals - 1)) - 1;
    private static readonly TimeSpan RivalHold = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(3);

    private readonly WebAppFixture _fixture = new();
    private readonly ConcurrentQueue<string> _events = new();

    public async Task InitializeAsync()
    {
        _fixture.ConfigureWebHost(builder => builder
                .UseSetting("HONUA_DEV_AUTH", "false")
                .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false")
                .UseSetting("Limits:Connections:AnonymousPressureAdmissionEnabled", "false"))
            .ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<NpgsqlDataSource>(_ => CreateDataSource()));
                UseGatedConnections(services);
            });
        await _fixture.InitializeAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {Table} (
                objectid bigint PRIMARY KEY, geom geometry(Point, 4326) NOT NULL,
                name text, area double precision, type text
            );
            INSERT INTO {Table} VALUES
                (1, ST_SetSRID(ST_MakePoint(-122.39, 37.78), 4326), 'inside parcel', 1, 'office');
            """;
        await command.ExecuteNonQueryAsync();
        BindSource();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_BusyGate_QueuesBehindArrivalsOnce()
    {
        using var client = _fixture.CreateClient();
        (await client.GetStringAsync(Page)).Should().Contain("inside parcel");
        using var listener = CaptureCommands();
        using var stop = new CancellationTokenSource();
        var rivals = Enumerable.Range(0, Rivals).Select(_ => OccupyRepeatedlyAsync(stop.Token)).ToArray();

        var body = await client.GetStringAsync(Page);

        _events.Enqueue(Answered);
        await stop.CancelAsync();
        await Task.WhenAll(rivals);
        body.Should().Contain("inside parcel");
        RivalsAdmittedAfterFirstLookup().Should().BeInRange(
            1, MostRivalsAhead, "a request that starts again at the back waits for every other rival at each step");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_NoSlotInTime_ReturnsRetryableServiceUnavailable()
    {
        using var client = _fixture.CreateClient();
        (await client.GetStringAsync(Page)).Should().Contain("inside parcel");
        await using var scope = _fixture.Services.CreateAsyncScope();
        await using (await OpenConnectionAsync(scope, CancellationToken.None))
        {
            using var refused = await client.GetAsync(Page);

            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            refused.Headers.RetryAfter!.Delta.Should().Be(AdmissionTimeout);
            (await refused.Content.ReadAsStringAsync()).Should().NotContain("inside parcel").And.NotContain("query slot");
        }

        (await client.GetStringAsync(Page)).Should().Contain("inside parcel");
    }

    private async Task OccupyRepeatedlyAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await using var scope = _fixture.Services.CreateAsyncScope();
            await using var connection = await OpenConnectionAsync(scope, CancellationToken.None);
            _events.Enqueue(RivalAdmitted);
            await Task.Delay(RivalHold, CancellationToken.None);
        }
    }

    private static Task<System.Data.Common.DbConnection> OpenConnectionAsync(
        AsyncServiceScope scope, CancellationToken cancellationToken)
        => scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()
            .OpenConnectionAsync(cancellationToken);

    private int RivalsAdmittedAfterFirstLookup()
    {
        var events = _events.ToArray();
        var firstLookup = Array.FindIndex(events, entry => entry.Contains(MaskTable, StringComparison.Ordinal));
        var answered = Array.IndexOf(events, Answered);
        firstLookup.Should().BeGreaterThanOrEqualTo(0);
        answered.Should().BeGreaterThan(firstLookup);
        return events[firstLookup..answered].Count(entry => entry == RivalAdmitted);
    }

    // The shared fixture opens connections without the gate.
    private static void UseGatedConnections(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton(_ => new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 1,
            ConnectionAcquisitionTimeoutSeconds = (int)AdmissionTimeout.TotalSeconds
        })));
        services.Replace(ServiceDescriptor.Scoped<IDatabaseConnectionProvider>(Gated));
        services.Replace(ServiceDescriptor.Scoped<IAdoNetDatabaseConnectionProvider>(Gated));
        services.Replace(ServiceDescriptor.Scoped<IPrimaryDatabaseConnectionProvider>(Gated));

        static CachingDatabaseConnectionProvider Gated(IServiceProvider provider)
            => provider.GetRequiredService<CachingDatabaseConnectionProvider>();
    }

    private void BindSource()
    {
        var schema = _fixture.CurrentSchema!;
        var graph = ProviderSmokeGraph.Build(Table, "test", "postgis");
        var binding = graph.StorageBindings.Single();
        var options = new Dictionary<string, JsonElement>(binding.Options)
        {
            ["schemaName"] = JsonSerializer.SerializeToElement(schema),
            ["tableName"] = JsonSerializer.SerializeToElement(Table),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(true)
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { StorageBindings = [binding with { Options = options }] }, schema: schema);
    }

    private NpgsqlDataSource CreateDataSource()
    {
        var builder = new NpgsqlDataSourceBuilder(_fixture.Postgres.ConnectionString);
        builder.ConfigureTracing(tracing =>
        {
            tracing.ConfigureCommandEnrichmentCallback((_, command) => _events.Enqueue(command.CommandText));
            tracing.ConfigureBatchEnrichmentCallback((_, batch) => _events.Enqueue(
                string.Join('\n', batch.BatchCommands.Cast<NpgsqlBatchCommand>().Select(command => command.CommandText))));
        });
        return builder.Build();
    }

    private ActivityListener CaptureCommands()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        _events.Clear();
        return listener;
    }
}
