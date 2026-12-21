// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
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

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class OgcFeaturesRegisteredReadTests : IAsyncLifetime
{
    private const string Page = "/ogc/features/collections/1/items?f=json&limit=100&offset=0&sortby=objectid" +
        "&bbox=-122.391,37.779,-122.389,37.781";
    private const string Table = "registered_parcels";
    private const string MaskTable = "rbac_field_mask_policies";
    private const string RegistrationTable = "data_connections";
    private const string RowPolicyTable = "rbac_rls_policies";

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
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE {Table} (
                objectid bigint PRIMARY KEY, geom geometry(Point, 4326) NOT NULL,
                name text, area double precision, type text
            );
            INSERT INTO {Table} VALUES
                (1, ST_SetSRID(ST_MakePoint(-122.39, 37.78), 4326), 'inside parcel', 1, 'office'),
                (2, ST_SetSRID(ST_MakePoint(-122.38, 37.79), 4326), 'outside parcel', 2, 'store');
            """;
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("test")]
    [InlineData("unregistered")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_ExplicitSource_BatchesRegistrationAndRechecksMasks(string connectionId)
    {
        BindSource(connectionId);
        using var client = _fixture.CreateClient();
        var first = await client.GetStringAsync(Page);
        first.Should().Contain("inside parcel").And.NotContain("outside parcel");
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = ProviderSmokeGraph.ServiceName,
            Layer = "parcels",
            Attribute = "name"
        });
        try
        {
            using var excluded = await client.GetAsync(Page + "&properties=name");
            excluded.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var listener = CaptureRoundTrips();
            var body = await client.GetStringAsync(Page);
            body.Should().NotContain("inside parcel");
            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("numberMatched").GetInt64().Should().Be(1);
            var properties = json.RootElement.GetProperty("features")[0].GetProperty("properties");
            properties.GetProperty("type").GetString().Should().Be("office");
            properties.TryGetProperty("name", out _).Should().BeFalse();
            _roundTrips.Should().ContainSingle(sql => sql.Contains(RegistrationTable, StringComparison.Ordinal))
                .Which.Should().Contain(MaskTable);
            _roundTrips.Should().ContainSingle(sql => sql.Contains(RowPolicyTable, StringComparison.Ordinal))
                .Which.Should().Contain(MaskTable);
            _roundTrips.Count(sql => sql.Contains(MaskTable, StringComparison.Ordinal)).Should().Be(2);
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    [IntegrationTheory]
    [InlineData("-5,-5,5,5", 0)]
    [InlineData("-122.391,37.779,-122.389,37.781", 1)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_ExhaustedBufferedViewport_ResolvesSourceOnce(string bbox, int matches)
    {
        BindSource("test");
        using var client = _fixture.CreateClient();
        using var listener = CaptureRoundTrips();
        var body = await client.GetStringAsync(
            $"/ogc/features/collections/1/items?f=json&limit=100&offset=100&sortby=objectid&bbox={bbox}");
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        root.GetProperty("numberMatched").GetInt64().Should().Be(matches);
        root.GetProperty("numberReturned").GetInt32().Should().Be(0);
        root.GetProperty("features").GetArrayLength().Should().Be(0);
        var relations = root.GetProperty("links").EnumerateArray().Select(link => link.GetProperty("rel").GetString());
        relations.Should().Contain("prev").And.NotContain("next");
        _roundTrips.Should().ContainSingle(sql => sql.Contains(RowPolicyTable, StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_InactiveSource_ValidatesQueryBeforeRejectingRegistration()
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var source = DataConnection.CreateWithSecretReference($"inactive-{Guid.NewGuid():N}", "localhost", 5432,
            "testdb", "testuser", "env:TEST_DB_CONNECTION", "environment", "test-user");
        source.IsActive = false;
        await registry.CreateConnectionAsync(source);
        try
        {
            BindSource(source.Name);
            using var client = _fixture.CreateClient();
            using var invalid = await client.GetAsync(Page + "&properties=missing_field");
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var valid = await client.GetAsync(Page);
            valid.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await valid.Content.ReadAsStringAsync()).Should().NotContain(source.Name);
        }
        finally
        {
            await registry.DeleteConnectionAsync(source.ConnectionId);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CallerWithRole_ResolvesRegistrationSeparately()
    {
        BindSource("test");
        using var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "parcel-reader");
        client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, "reader");
        using var listener = CaptureRoundTrips();
        (await client.GetStringAsync(Page)).Should().Contain("inside parcel");
        _roundTrips.Should().ContainSingle(sql => sql.Contains(RegistrationTable, StringComparison.Ordinal))
            .Which.Should().NotContain(MaskTable);
    }

    private void BindSource(string connectionId)
    {
        var schema = _fixture.CurrentSchema!;
        var graph = ProviderSmokeGraph.Build(Table, connectionId, "postgis");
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
            {
                var statements = new List<string>(batch.BatchCommands.Count);
                foreach (var command in batch.BatchCommands)
                {
                    statements.Add(command.CommandText);
                }

                _roundTrips.Enqueue(string.Join('\n', statements));
            });
        });
        return builder.Build();
    }

    private ActivityListener CaptureRoundTrips()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        _roundTrips.Clear();
        return listener;
    }
}
