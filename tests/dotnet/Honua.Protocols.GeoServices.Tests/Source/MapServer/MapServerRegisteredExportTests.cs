// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Providers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database.GeoServicesMapServer")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerRegisteredExportTests : IAsyncLifetime
{
    private const string ExportUrl = $"/rest/services/{ProviderSmokeGraph.ServiceName}/MapServer/export" +
        "?bbox=-122.391,37.779,-122.389,37.781&bboxSR=4326&imageSR=4326&size=64,64" +
        "&layers=show:1&format=png&transparent=true&f=image";
    private const string Table = "registered_map_parcels";
    private const string MaskTable = "rbac_field_mask_policies";
    private const string StyleTable = "layer_style_refs";
    private readonly WebAppFixture _fixture = new();
    private readonly ConcurrentQueue<string> _roundTrips = new();

    public async Task InitializeAsync()
    {
        _fixture.ConfigureWebHost(builder => builder.UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false"))
            .ConfigureServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName);
                services.Replace(ServiceDescriptor.Singleton<NpgsqlDataSource>(_ => CreateDataSource()));
            });
        await _fixture.InitializeAsync();
        (await _fixture.GetTestSecureConnectionIdAsync()).Should().NotBeNull();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {Table} (
                objectid bigint PRIMARY KEY, geom geometry(Point, 4326) NOT NULL,
                name text, area double precision, type text
            );
            INSERT INTO {Table} VALUES (1, ST_SetSRID(ST_MakePoint(-122.39, 37.78), 4326), 'parcel', 1, 'office');
            """;
        await command.ExecuteNonQueryAsync();
        BindRegisteredSource();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_RegisteredSource_BatchesStyleAndRegistrationAndRechecksMasks()
    {
        using var client = _fixture.CreateClient();
        await WithMaskAsync("name", async () =>
        {
            await AssertRenderedAsync(client, 32);
            await WithMaskAsync("objectid", () => AssertRefusedAsync(client));

            // Move the only feature before retrying to verify the registered source is read again.
            await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE {Table} SET geom = ST_Translate(geom, -0.0005, 0)";
            await command.ExecuteNonQueryAsync();
            await AssertRenderedAsync(client, 16);
        });
    }

    private async Task AssertRenderedAsync(HttpClient client, int expectedX)
    {
        using var listener = CaptureRoundTrips();
        using var response = await client.GetAsync(ExportUrl);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        bitmap.Should().NotBeNull();
        bitmap!.GetPixel(expectedX, 32).Alpha.Should().BePositive();
        bitmap.GetPixel(48 - expectedX, 32).Alpha.Should().Be(0);
        _roundTrips.Should().ContainSingle(sql => sql.Contains("data_connections", StringComparison.Ordinal))
            .Which.Should().Contain(MaskTable).And.Contain(StyleTable);
        _roundTrips.Should().ContainSingle(sql => sql.Contains(StyleTable, StringComparison.Ordinal));
        _roundTrips.Should().ContainSingle(sql => sql.Contains("rbac_rls_policies", StringComparison.Ordinal))
            .Which.Should().Contain(MaskTable);
        _roundTrips.Count(sql => sql.Contains(MaskTable, StringComparison.Ordinal)).Should().Be(2);
    }

    private async Task AssertRefusedAsync(HttpClient client)
    {
        using var listener = CaptureRoundTrips();
        using var response = await client.GetAsync(ExportUrl);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("error").GetProperty("code").GetInt32()
            .Should().Be((int)HttpStatusCode.Forbidden, body);
        body.Should().NotContain("objectid").And.NotContain(Table);
        _roundTrips.Should().ContainSingle(sql => sql.Contains(MaskTable, StringComparison.Ordinal))
            .Which.Should().Contain("data_connections").And.Contain(StyleTable);
        _roundTrips.Should().NotContain(sql => sql.Contains("rbac_rls_policies", StringComparison.Ordinal));
    }

    private async Task WithMaskAsync(string attribute, Func<Task> check)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = ProviderSmokeGraph.ServiceName,
            Layer = "parcels",
            Attribute = attribute
        });
        try
        {
            await check();
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    private void BindRegisteredSource()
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
            tracing.ConfigureCommandEnrichmentCallback((_, command) => _roundTrips.Enqueue(command.CommandText));
            tracing.ConfigureBatchEnrichmentCallback((_, batch) =>
                _roundTrips.Enqueue(string.Join('\n', batch.BatchCommands.Cast<NpgsqlBatchCommand>().Select(c => c.CommandText))));
        });
        return builder.Build();
    }

    private ActivityListener CaptureRoundTrips()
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
