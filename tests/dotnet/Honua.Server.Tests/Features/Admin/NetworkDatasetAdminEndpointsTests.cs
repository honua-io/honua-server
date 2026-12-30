// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public class NetworkDatasetAdminEndpointsTests
    : IClassFixture<NetworkDatasetAdminEndpointsTests.SharedApplication>, IAsyncLifetime
{
    private const string AdminPassword = "netds-admin-key";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public NetworkDatasetAdminEndpointsTests(SharedApplication application)
    {
        _fixture = application.Fixture;
    }

    // Cases register datasets under random ids and assert only on their own rows.
    public sealed class SharedApplication : IAsyncLifetime
    {
        public WebAppFixture Fixture { get; } = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    public Task InitializeAsync()
    {
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        return Task.CompletedTask;
    }

    private static string NewId(string suffix) =>
        $"nd-{suffix}-{Guid.NewGuid():N}".Substring(0, 24).ToLowerInvariant();

    private static RegisterNetworkDatasetRequest BuildValidRequest(string id, string? name = null) => new()
    {
        Id = id,
        Name = name ?? $"Network {id}",
        EdgeTable = "public.ways",
        VertexTable = "public.ways_vertices_pgr",
        Srid = 4326,
        Status = "active",
        Description = "Integration test dataset",
    };

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_ValidPayload_Returns201WithDto()
    {
        var id = NewId("a");
        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<NetworkDatasetDto>(_jsonOptions);

        Assert.NotNull(dto);
        Assert.Equal(id, dto!.Id);
        Assert.Equal("public.ways", dto.EdgeTable);
        Assert.Equal("public.ways_vertices_pgr", dto.VertexTable);
        Assert.Equal(4326, dto.Srid);
        Assert.Equal("active", dto.Status);
        Assert.Equal(1, dto.TopologyVersion);
        Assert.False(dto.NeedsRebuild);
        Assert.Equal("admin", dto.CreatedBy);

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var generation = connection.CreateCommand();
        generation.CommandText = """
            SELECT generation, source_revision, state, row_version,
                   edge_table, vertex_table, srid, COUNT(*) OVER ()
            FROM honua.network_topology_generations
            WHERE dataset_id = @id
            """;
        generation.Parameters.AddWithValue("id", id);
        await using var reader = await generation.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal("active", reader.GetString(2));
        Assert.Equal(1, reader.GetInt64(3));
        Assert.Equal("public.ways", reader.GetString(4));
        Assert.Equal("public.ways_vertices_pgr", reader.GetString(5));
        Assert.Equal(4326, reader.GetInt32(6));
        Assert.Equal(1, reader.GetInt64(7));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_DuplicateId_Returns409()
    {
        var id = NewId("dup");
        var first = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.NotEmpty(await second.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_UnsafeEdgeTable_Returns400()
    {
        var id = NewId("unsafe");
        var request = BuildValidRequest(id);
        request.EdgeTable = "public.ways; DROP TABLE honua.network_datasets;--";

        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotEmpty(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/admin/network-datasets/{id}")).StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_BadIdSlug_Returns400()
    {
        var request = BuildValidRequest("Not A Slug");
        request.Id = "Not A Slug";

        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_ControlCharactersInNameOrDescription_Returns400()
    {
        var withCrlfName = BuildValidRequest(NewId("crlfn"));
        withCrlfName.Name = "net\r\n[INF] FORGED_NET_NAME";
        var nameResponse = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", withCrlfName, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, nameResponse.StatusCode);

        var withCrlfDescription = BuildValidRequest(NewId("crlfd"));
        withCrlfDescription.Description = "desc\u2028[INF] FORGED_NET_DESC";
        var descResponse = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", withCrlfDescription, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, descResponse.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    public async Task Update_ControlCharactersInNameOrDescription_Returns400()
    {
        var id = NewId("updcrlf");
        var created = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var badName = await _client.PutAsJsonAsync(
            $"/api/v1/admin/network-datasets/{id}",
            new UpdateNetworkDatasetRequest { Name = "net\r\n[INF] FORGED" },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, badName.StatusCode);

        var badDescription = await _client.PutAsJsonAsync(
            $"/api/v1/admin/network-datasets/{id}",
            new UpdateNetworkDatasetRequest { Description = "desc\n[INF] FORGED" },
            _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, badDescription.StatusCode);
    }

    [UnitTest]
    public void SanitizeForLog_StripsControlCharactersAndBoundsLength()
    {
        var sanitized = Honua.Server.Features.Admin.NetworkDatasetAdminEndpoints.SanitizeForLog(
            "net-crlf\r\n[ERR] FORGED_NET_ID\u0085\u2028\u2029tail");

        Assert.DoesNotContain('\r', sanitized);
        Assert.DoesNotContain('\n', sanitized);
        Assert.DoesNotContain('\u0085', sanitized);
        Assert.DoesNotContain('\u2028', sanitized);
        Assert.DoesNotContain('\u2029', sanitized);
        Assert.Equal("net-crlf__[ERR] FORGED_NET_ID___tail", sanitized);

        var oversized = Honua.Server.Features.Admin.NetworkDatasetAdminEndpoints.SanitizeForLog(new string('a', 100));
        Assert.Equal(67, oversized.Length);
        Assert.EndsWith("...", oversized, StringComparison.Ordinal);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_BadStatus_Returns400()
    {
        var id = NewId("status");
        var request = BuildValidRequest(id);
        request.Status = "archived";

        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotEmpty(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/admin/network-datasets/{id}")).StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_BadSrid_Returns400()
    {
        var id = NewId("srid");
        var request = BuildValidRequest(id);
        request.Srid = 0;

        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}")]
    public async Task Get_AfterRegister_ReturnsDataset()
    {
        var id = NewId("get");
        var register = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);

        var response = await _client.GetAsync($"/api/v1/admin/network-datasets/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<NetworkDatasetDto>(_jsonOptions);
        Assert.Equal(id, dto!.Id);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}")]
    public async Task Get_Missing_Returns404()
    {
        var response = await _client.GetAsync($"/api/v1/admin/network-datasets/{NewId("missing")}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets")]
    public async Task List_IncludesRegisteredDataset()
    {
        var id = NewId("list");
        await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);

        var response = await _client.GetAsync("/api/v1/admin/network-datasets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var datasets = await response.Content.ReadFromJsonAsync<NetworkDatasetDto[]>(_jsonOptions);
        Assert.NotNull(datasets);
        Assert.Contains(datasets!, d => d.Id == id);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    public async Task Update_ChangesMutableFields()
    {
        var id = NewId("upd");
        await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);

        var update = new UpdateNetworkDatasetRequest
        {
            Name = "Renamed dataset",
            Status = "disabled",
            Description = "Updated note",
        };

        var response = await _client.PutAsJsonAsync($"/api/v1/admin/network-datasets/{id}", update, _jsonOptions);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<NetworkDatasetDto>(_jsonOptions);
        Assert.Equal("Renamed dataset", dto!.Name);
        Assert.Equal("disabled", dto.Status);
        Assert.Equal("Updated note", dto.Description);
        // Unsupplied fields are preserved.
        Assert.Equal("public.ways", dto.EdgeTable);
    }

    [IntegrationTheory]
    [InlineData("disabled")]
    [InlineData("building")]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    [Endpoint("GET /rest/services/{serviceId}/NAServer")]
    public async Task Update_DefaultDatasetNotActive_TakesTheRoutingServiceOutOfUse(string status)
    {
        await SetDefaultStatusAsync(status);
        try
        {
            var body = await _fixture.Client.GetStringAsync("/rest/services/Routing/NAServer?f=json");

            using var answer = JsonDocument.Parse(body);
            Assert.True(answer.RootElement.TryGetProperty("error", out var error), body);
            Assert.Equal((int)HttpStatusCode.ServiceUnavailable, error.GetProperty("code").GetInt32());
        }
        finally
        {
            await SetDefaultStatusAsync("active");
        }
    }

    private async Task SetDefaultStatusAsync(string status)
    {
        using var response = await _client.PutAsJsonAsync(
            "/api/v1/admin/network-datasets/default", new UpdateNetworkDatasetRequest { Status = status }, _jsonOptions);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    public async Task Update_LegacyTopologyMapping_RecordsReplacementActiveGeneration()
    {
        var id = NewId("mapupd");
        await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);

        var update = new UpdateNetworkDatasetRequest
        {
            EdgeTable = "public.ways_v2",
            VertexTable = "public.ways_vertices_v2",
            Srid = 3857,
        };

        var response = await _client.PutAsJsonAsync($"/api/v1/admin/network-datasets/{id}", update, _jsonOptions);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var generations = connection.CreateCommand();
        generations.CommandText = """
            SELECT generation, source_revision, state, edge_table, vertex_table, srid, COUNT(*) OVER ()
            FROM honua.network_topology_generations
            WHERE dataset_id = @id
            ORDER BY generation
            """;
        generations.Parameters.AddWithValue("id", id);
        await using var reader = await generations.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal("retired", reader.GetString(2));
        Assert.Equal(2, reader.GetInt64(6));

        Assert.True(await reader.ReadAsync());
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal(1, reader.GetInt64(1));
        Assert.Equal("active", reader.GetString(2));
        Assert.Equal("public.ways_v2", reader.GetString(3));
        Assert.Equal("public.ways_vertices_v2", reader.GetString(4));
        Assert.Equal(3857, reader.GetInt32(5));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_GeographicTables_AddsOneGeographyIndexToEach()
    {
        var network = await CreateNetworkTablesAsync(srid: 4326);

        await RegisterAsync(network);
        await RegisterAsync(network);

        Assert.Equal(1, await CountGeographyIndexesAsync(network.EdgeTable));
        Assert.Equal(1, await CountGeographyIndexesAsync(network.VertexTable));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_ProjectedTables_SucceedsWithoutGeographyIndexes()
    {
        var network = await CreateNetworkTablesAsync(srid: 3857);

        await RegisterAsync(network);

        Assert.Equal(0, await CountGeographyIndexesAsync(network.EdgeTable));
        Assert.Equal(0, await CountGeographyIndexesAsync(network.VertexTable));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets")]
    public async Task Register_LargeTable_SucceedsAndLeavesItUnindexed()
    {
        var network = await CreateNetworkTablesAsync(srid: 4326);
        await ExecuteSqlAsync($"""
            ALTER TABLE {network.EdgeTable} ADD COLUMN filler char(1500) DEFAULT '', ALTER COLUMN filler SET STORAGE PLAIN, SET (fillfactor = 10);
            INSERT INTO {network.EdgeTable} (gid) SELECT generate_series(1, 17000);
            """);

        await RegisterAsync(network);

        Assert.Equal(0, await CountGeographyIndexesAsync(network.EdgeTable));
        Assert.Equal(1, await CountGeographyIndexesAsync(network.VertexTable));
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    public async Task Update_ToOtherTables_AddsGeographyIndexes()
    {
        var id = NewId("updidx");
        (await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions)).EnsureSuccessStatusCode();
        var network = await CreateNetworkTablesAsync(srid: 4326);

        var update = new UpdateNetworkDatasetRequest { EdgeTable = network.EdgeTable, VertexTable = network.VertexTable };
        (await _client.PutAsJsonAsync($"/api/v1/admin/network-datasets/{id}", update, _jsonOptions)).EnsureSuccessStatusCode();

        Assert.Equal(1, await CountGeographyIndexesAsync(network.EdgeTable));
        Assert.Equal(1, await CountGeographyIndexesAsync(network.VertexTable));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets")]
    public async Task IndexMigration_DatasetsAlreadyRegistered_AddsGeographyIndexesAndSkipsMissingTables()
    {
        var network = await CreateNetworkTablesAsync(srid: 4326);
        await ExecuteSqlAsync($"""
            INSERT INTO honua.network_datasets (id, name, edge_table, vertex_table)
            VALUES ('{NewId("migidx")}', 'indexed by migration', '{network.EdgeTable}', '{network.VertexTable}'),
                   ('{NewId("migmiss")}', 'tables not loaded', 'public.absent_edges', 'public.absent_vertices');
            """);

        await using var resource = typeof(Program).Assembly.GetManifestResourceStream(
            "Honua.Server.Migrations.295_IndexRegisteredNetworkGeography.sql")!;
        using var reader = new StreamReader(resource);
        await ExecuteSqlAsync(await reader.ReadToEndAsync());

        Assert.Equal(1, await CountGeographyIndexesAsync(network.EdgeTable));
        Assert.Equal(1, await CountGeographyIndexesAsync(network.VertexTable));
    }

    private async Task<(string EdgeTable, string VertexTable)> CreateNetworkTablesAsync(int srid)
    {
        var prefix = $"public.net_{Guid.NewGuid():N}"[..24];
        var network = (EdgeTable: prefix + "_edges", VertexTable: prefix + "_vertices");
        await ExecuteSqlAsync($"""
            CREATE TABLE {network.EdgeTable} (gid bigint PRIMARY KEY, source bigint, target bigint, the_geom geometry(LineString, {srid}));
            CREATE TABLE {network.VertexTable} (id bigint PRIMARY KEY, the_geom geometry(Point, {srid}));
            """);
        return network;
    }

    private async Task RegisterAsync((string EdgeTable, string VertexTable) network)
    {
        var request = BuildValidRequest(NewId("idx"));
        request.EdgeTable = network.EdgeTable;
        request.VertexTable = network.VertexTable;
        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountGeographyIndexesAsync(string table)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM pg_indexes
            WHERE schemaname || '.' || tablename = @table AND indexdef LIKE '%gist%geography%';
            """;
        command.Parameters.AddWithValue("table", table);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    public async Task Update_UnsafeVertexTable_Returns400()
    {
        var id = NewId("updbad");
        await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);

        var update = new UpdateNetworkDatasetRequest { VertexTable = "bad table name" };
        var response = await _client.PutAsJsonAsync($"/api/v1/admin/network-datasets/{id}", update, _jsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/network-datasets/{id}")]
    public async Task Update_Missing_Returns404()
    {
        var update = new UpdateNetworkDatasetRequest { Name = "x" };
        var response = await _client.PutAsJsonAsync($"/api/v1/admin/network-datasets/{NewId("updmiss")}", update, _jsonOptions);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/network-datasets/{id}")]
    public async Task Delete_RemovesDataset()
    {
        var id = NewId("del");
        await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", BuildValidRequest(id), _jsonOptions);

        var delete = await _client.DeleteAsync($"/api/v1/admin/network-datasets/{id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var get = await _client.GetAsync($"/api/v1/admin/network-datasets/{id}");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/network-datasets/{id}")]
    public async Task Delete_Missing_Returns404()
    {
        var response = await _client.DeleteAsync($"/api/v1/admin/network-datasets/{NewId("delmiss")}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets")]
    [SecurityTest]
    public async Task List_Anonymous_IsDenied()
    {
        using var anonymous = _fixture.CreateClient();
        var response = await anonymous.GetAsync("/api/v1/admin/network-datasets");
        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"expected 401/403 for anonymous admin access but got {(int)response.StatusCode}");
    }
}
