// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Providers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

public abstract class WmsRegisteredGetMapTestBase : IAsyncLifetime
{
    protected const string ParcelsLayer = $"{ProviderSmokeGraph.ServiceName}:parcels";
    protected const string RoadsLayer = $"{ProviderSmokeGraph.ServiceName}:roads";
    protected const string GetMapUrl = $"/rest/services/{ProviderSmokeGraph.ServiceName}/MapServer/WMS" +
        "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&STYLES=" +
        "&CRS=CRS:84&BBOX=-122.391,37.779,-122.389,37.781&WIDTH=64&HEIGHT=64&FORMAT=image/png&TRANSPARENT=TRUE&LAYERS=";
    protected const string ParcelsUrl = GetMapUrl + ParcelsLayer;
    protected const int ParcelsStorageId = 711_242;
    private const int RoadsStorageId = 711_243;
    private const int Slots = 4;
    protected const int QueuedOperations = 4;
    private const string Table = "registered_wms_parcels";
    protected const string MaskTable = "rbac_field_mask_policies";
    protected const string RowPolicyTable = "rbac_rls_policies";
    protected const string StyleTable = "layer_style_refs";
    protected const string RegistrationTable = "data_connections";
    protected static readonly SKColor ParcelsColor = new(0, 0, 255);
    protected static readonly SKColor RoadsColor = new(255, 0, 0);
    protected WebAppFixture Fixture { get; } = new();
    private readonly ConcurrentQueue<string> _roundTrips = new();

    public async Task InitializeAsync()
    {
        Fixture.OverrideConfiguration(new Dictionary<string, string?>
        {
            ["Limits:HeavyWork:MaxConcurrentOperations"] = $"{Slots}",
            ["Limits:HeavyWork:MaxQueuedOperations"] = $"{QueuedOperations}",
            ["Limits:HeavyWork:AcquireTimeoutMs"] = "30000"
        });
        Fixture.ConfigureWebHost(ConfigureHost)
            .ConfigureServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName);
                // Without OIDC, a signed-in caller keeps an empty role set instead of gaining the default role.
                services.Replace(ServiceDescriptor.Scoped<IClaimsTransformation, ManagedMembershipClaimsTransformation>());
                services.Replace(ServiceDescriptor.Singleton<NpgsqlDataSource>(
                    provider => CreateDataSource(provider.GetRequiredService<IHttpContextAccessor>())));
                ConfigureAdditionalServices(services);
            });
        await Fixture.InitializeAsync();
        (await Fixture.GetTestSecureConnectionIdAsync()).Should().NotBeNull();
        await using var connection = await Fixture.Postgres.GetConnectionAsync(Fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {Table} (
                objectid bigint PRIMARY KEY, geom geometry(Point, 4326) NOT NULL,
                name text, area double precision, type text
            );
            INSERT INTO {Table} VALUES (1, ST_SetSRID(ST_MakePoint(-122.39, 37.78), 4326), 'parcel', 1, 'office');
            DELETE FROM honua.layers WHERE layer_id IN ({ParcelsStorageId}, {RoadsStorageId});
            INSERT INTO honua.layers (layer_id, layer_name, table_name, geometry_type, maplibre_style) VALUES
                ({ParcelsStorageId}, 'parcels', '{Table}', 'Point', '{CircleStyle("#0000ff")}'::jsonb),
                ({RoadsStorageId}, 'roads', '{Table}', 'Point', '{CircleStyle("#ff0000")}'::jsonb);
            """;
        await command.ExecuteNonQueryAsync();
        PublishGraph(BuildParcelsGraph());
    }

    public async Task DisposeAsync()
    {
        await using (var connection = await Fixture.Postgres.GetConnectionAsync(Fixture.CurrentSchema!))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"DELETE FROM honua.layers WHERE layer_id IN ({ParcelsStorageId}, {RoadsStorageId})";
            await command.ExecuteNonQueryAsync();
        }

        await Fixture.DisposeAsync();
    }

    private static void ConfigureHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        => builder.UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false")
            .UseSetting("Limits:Connections:AnonymousPressureAdmissionEnabled", "false");

    protected virtual void ConfigureAdditionalServices(IServiceCollection services)
    {
    }

    protected static async Task AssertServiceExceptionAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        XDocument.Parse(await response.Content.ReadAsStringAsync()).Descendants()
            .Should().ContainSingle(static element => element.Name.LocalName == "ServiceException")
            .Which.Attribute("code")!.Value.Should().Be(code);
    }

    protected Task<HttpResponseMessage> GetMapBehindFullSlotsAsync(HttpClient client, string url, Action whileWaiting)
        => GetMapBehindFullSlotsAsync(client, url, () =>
        {
            whileWaiting();
            return Task.CompletedTask;
        });

    protected async Task<HttpResponseMessage> GetMapBehindFullSlotsAsync(HttpClient client, string url, Func<Task> whileWaiting)
    {
        var gate = Fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        var active = await OccupySlotsAsync(gate);
        var pending = client.GetAsync(url);
        try
        {
            while (!pending.IsCompleted && gate.WaitingOperations == 0)
            {
                await Task.Delay(1);
            }

            gate.WaitingOperations.Should().Be(1);
            await whileWaiting();
        }
        finally
        {
            active.ForEach(static slot => slot.Dispose());
        }

        return await pending;
    }

    private protected static async Task<List<HeavyWorkAdmissionDecision>> OccupySlotsAsync(HeavyWorkAdmissionGate gate)
    {
        var active = new List<HeavyWorkAdmissionDecision>(Slots);
        while (active.Count < Slots)
        {
            active.Add(await gate.TryAcquireAsync("mapserver.export"));
        }

        active.Should().OnlyContain(static slot => slot.IsAdmitted);
        return active;
    }

    // A request may load the shared configuration, the isolated test schema sets its path on each connection,
    // and the realtime tail background service reads its log heads through the same data source.
    private static bool IsNonRequestQuery(string sql)
        => sql.StartsWith("SET search_path", StringComparison.Ordinal)
            || sql.Contains("configuration_generation", StringComparison.Ordinal)
            || sql.Contains("publish_feature_change_prefix", StringComparison.Ordinal)
            || sql.Contains("feature_change_read_horizon", StringComparison.Ordinal)
            || sql.Contains("realtime_log_heads", StringComparison.Ordinal)
            || sql.Contains("realtime_events", StringComparison.Ordinal)
            || sql.Contains("honua.sync_generation", StringComparison.Ordinal);

    protected string[] RequestRoundTrips()
        => [.. _roundTrips.Where(static sql => !IsNonRequestQuery(sql))];

    protected string[] TripsReading(string table)
        => [.. _roundTrips.Where(sql => sql.Contains(table, StringComparison.Ordinal))];

    protected void AssertStyleReadOnceWithMasks()
        => TripsReading(StyleTable).Should().ContainSingle()
            .Which.Should().ContainAll(MaskTable, RegistrationTable).And.NotContain(RowPolicyTable);

    protected static async Task<SKColor> ReadCentrePixelAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png", await response.Content.ReadAsStringAsync());
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync())!;
        return bitmap.GetPixel(32, 32);
    }

    protected static string CircleStyle(string color) => $$$"""
        {"version":8,"sources":{},"layers":[{"id":"points","type":"circle","source":"features",
          "paint":{"circle-radius":8,"circle-color":"{{{color}}}","circle-opacity":1,"circle-stroke-width":0}}]}
        """;

    protected void PublishGraph(MetadataV2Graph graph)
        => Fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(graph, schema: Fixture.CurrentSchema!);

    protected MetadataV2Graph BuildParcelsGraph()
    {
        var graph = ProviderSmokeGraph.Build(Table, "test", "postgis");
        var binding = graph.StorageBindings.Single();
        var options = new Dictionary<string, JsonElement>(binding.Options)
        {
            ["schemaName"] = JsonSerializer.SerializeToElement(Fixture.CurrentSchema!),
            ["tableName"] = JsonSerializer.SerializeToElement(Table),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(true)
        };
        return graph with { StorageBindings = [binding with { Options = options, StorageLayerId = ParcelsStorageId }] };
    }

    protected static MetadataV2Graph AddRoads(MetadataV2Graph graph)
    {
        const string ResourceId = "res-roads";
        const string BindingId = "binding-roads";
        var resource = graph.Resources.Single();
        var binding = graph.StorageBindings.Single();
        var roads = resource with
        {
            Metadata = resource.Metadata with { Id = ResourceId, Name = "roads" },
            StorageBindingIds = [BindingId]
        };
        var publications = graph.Publications.Select(publication => publication with
        {
            Metadata = publication.Metadata with { Id = $"{publication.Metadata.Id}-roads", Name = "2" },
            ResourceId = ResourceId,
            StorageBindingId = BindingId,
            Identifier = publication.Identifier with { Value = "2" }
        });
        return graph with
        {
            Resources = [resource, roads],
            StorageBindings =
            [
                binding,
                binding with
                {
                    Metadata = binding.Metadata with { Id = BindingId, Name = BindingId },
                    ResourceId = ResourceId,
                    StorageLayerId = RoadsStorageId
                }
            ],
            Publications = [.. graph.Publications, .. publications]
        };
    }

    // Background services of the host read through the same data source; only a request's own reads have an HTTP context.
    private NpgsqlDataSource CreateDataSource(IHttpContextAccessor request)
    {
        var builder = new NpgsqlDataSourceBuilder(Fixture.Postgres.ConnectionString);
        builder.ConfigureTracing(tracing =>
        {
            tracing.ConfigureCommandEnrichmentCallback((_, command) => Record(command.CommandText));
            tracing.ConfigureBatchEnrichmentCallback((_, batch) =>
                Record(string.Join('\n', batch.BatchCommands.Cast<NpgsqlBatchCommand>().Select(c => c.CommandText))));
        });
        return builder.Build();

        void Record(string sql)
        {
            if (request.HttpContext is not null)
            {
                _roundTrips.Enqueue(sql);
            }
        }
    }

    protected ActivityListener CaptureRoundTrips()
    {
        _roundTrips.Clear();
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
