// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.ProtocolParity;

internal sealed record ReadProbeLayer
{
    public required string TableName { get; init; }
    public required string ServiceName { get; init; }
    public required int ServiceLayerIndex { get; init; }
    public required int StorageLayerId { get; init; }
    public required string LayerName { get; init; }
    public required string WfsTypeName { get; init; }
}

internal sealed record ReadProbePolicyScope(
    AsyncServiceScope Scope,
    Guid? MaskPolicyId,
    Guid? RlsPolicyId) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        if (MaskPolicyId is { } maskId)
        {
            await Scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(maskId);
        }

        if (RlsPolicyId is { } rlsId)
        {
            await Scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().DeletePolicyAsync(rlsId);
        }

        await Scope.DisposeAsync();
    }
}

internal sealed class ReadParityProbeHarness(ProtocolParityFixture fixture)
{
    public const string SecretSentinel = "MASKED_SENTINEL_7731";
    public const string InternalMarker = "INTERNAL_ROW_8842";
    public const string UnknownField = "no_such_field_xyz";
    public const long SafeIntEdge = 9007199254740993L;
    public static readonly byte[] SampleBytes = [0x00, 0x01, 0x7F, 0xFF];
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ReadProbeLayer> PublishMainDatasetAsync()
    {
        var runId = Guid.NewGuid().ToString("N")[..8];
        var anchorTable = $"probe_anchor_{runId}";
        var mainTable = $"probe_read_{runId}";
        var serviceName = $"probe_read_{runId}";
        await CreateAnchorTableAsync(anchorTable);
        await CreateMainTableAsync(mainTable);
        await SeedMainRowsAsync(mainTable);

        var connectionId = await fixture.Host.GetTestSecureConnectionIdAsync()
            ?? throw new InvalidOperationException("No test secure connection.");
        await PublishAsync(connectionId, CreatePointSpec(anchorTable, serviceName, ["id", "name"]));
        string[] mainFields = ["id", "name", "secret_code", "pub_flag", "big_val", "dbl_val", "raw_bytes", "survey_date", "observed_at"];
        var summary = await PublishAsync(connectionId, CreatePointSpec(mainTable, serviceName, mainFields));

        var index = summary.ServiceLayerIndex ?? throw new InvalidOperationException("Missing service layer index.");
        index.Should().NotBe(0, "aliased probe layer must have ServiceLayerIndex != 0");
        index.Should().NotBe(summary.StorageLayerId, "aliased probe layer must have ServiceLayerIndex != StorageLayerId");

        return await BuildProbeLayerAsync(mainTable, serviceName, summary);
    }

    public async Task<ReadProbeLayer> PublishGeometryEdgeLayerAsync(string geometryType, string columnDef, string wktSql)
    {
        var runId = Guid.NewGuid().ToString("N")[..8];
        var tableName = $"probe_geom_{runId}";
        var serviceName = $"probe_geom_{runId}";
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE public.{tableName} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom {columnDef}
            );
            {wktSql.Replace("__TABLE__", $"public.{tableName}", StringComparison.Ordinal)}
            """);

        var connectionId = await fixture.Host.GetTestSecureConnectionIdAsync()
            ?? throw new InvalidOperationException("No test secure connection.");
        var dimension = columnDef.Contains('Z', StringComparison.OrdinalIgnoreCase)
            ? GeometryDimension.WithZ
            : GeometryDimension.TwoD;
        var summary = await PublishAsync(
            connectionId,
            new LayerSeedSpec
            {
                Table = tableName,
                ServiceName = serviceName,
                GeometryType = geometryType,
                Fields = ["id", "name"],
                Srid = 4326,
                Dimension = dimension,
            });
        return await BuildProbeLayerAsync(tableName, serviceName, summary);
    }

    private async Task<ReadProbeLayer> BuildProbeLayerAsync(
        string tableName,
        string serviceName,
        PublishedLayerSummary summary) => new()
        {
            TableName = tableName,
            ServiceName = serviceName,
            ServiceLayerIndex = summary.ServiceLayerIndex ?? 0,
            StorageLayerId = summary.StorageLayerId,
            LayerName = $"Probe {tableName}",
            WfsTypeName = await fixture.FindWfsTypeNameAsync(summary.StorageLayerId),
        };

    public async Task<ReadProbePolicyScope> ApplyFieldMaskAsync(ReadProbeLayer layer, string fieldName)
    {
        var scope = fixture.Host.Services.CreateAsyncScope();
        var policyId = Guid.NewGuid();
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
        {
            PolicyId = policyId,
            Role = "*",
            Service = "*",
            Layer = layer.LayerName,
            Attribute = fieldName,
        });
        return new ReadProbePolicyScope(scope, policyId, null);
    }

    public async Task<ReadProbePolicyScope> ApplyDenyAllRlsAsync(ReadProbeLayer layer, string fieldName)
    {
        var scope = fixture.Host.Services.CreateAsyncScope();
        var policyId = Guid.NewGuid();
        await scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().CreatePolicyAsync(new RlsPolicy
        {
            PolicyId = policyId,
            Role = "*",
            Service = "*",
            Layer = layer.LayerName,
            Attribute = fieldName,
            ClaimType = "probe-read-parity-missing-claim",
        });
        return new ReadProbePolicyScope(scope, null, policyId);
    }

    public async Task SetPermanentFilterAsync(ReadProbeLayer layer, string expression)
    {
        var body = new LayerFilterConfigurationUpdateRequest
        {
            PermanentFilter = new LayerPermanentFilterConfiguration
            {
                Expression = expression,
                Language = "cql2-text",
            },
        };
        using var content = JsonContent.Create(body, LayerFieldConfigurationJsonContext.Default.LayerFilterConfigurationUpdateRequest);
        using var resp = await fixture.Client.PutAsync($"/api/v1/admin/metadata/layers/{layer.StorageLayerId}/filter", content);
        var payload = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, payload);
    }

    private static LayerSeedSpec CreatePointSpec(string table, string serviceName, string[] fields) => new()
    {
        Table = table,
        ServiceName = serviceName,
        GeometryType = "Point",
        Fields = fields,
        Srid = 4326,
        Dimension = GeometryDimension.TwoD,
    };

    private enum GeometryDimension
    {
        TwoD,
        WithZ,
    }

    private sealed record LayerSeedSpec
    {
        public required string Table { get; init; }
        public required string ServiceName { get; init; }
        public required string GeometryType { get; init; }
        public required string[] Fields { get; init; }
        public required int Srid { get; init; }
        public required GeometryDimension Dimension { get; init; }
    }

    private async Task CreateAnchorTableAsync(string tableName)
    {
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE public.{tableName} (
                id integer PRIMARY KEY,
                name text,
                geom geometry(Point, 4326) NOT NULL
            );
            INSERT INTO public.{tableName} VALUES (1, 'anchor', ST_SetSRID(ST_MakePoint(0, 0), 4326));
            """);
    }

    private async Task CreateMainTableAsync(string tableName)
    {
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE public.{tableName} (
                id integer PRIMARY KEY,
                name text,
                secret_code text,
                pub_flag text NOT NULL,
                big_val bigint,
                dbl_val double precision,
                raw_bytes bytea,
                survey_date date,
                observed_at timestamptz,
                geom geometry(Point, 4326) NOT NULL
            );
            """);
    }

    private async Task SeedMainRowsAsync(string tableName)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        var rows = new (int Id, string? Name, string Secret, string PubFlag, long? Big, double? Dbl, byte[]? Bytes, string? Date, string? Ts, double X, double Y)[]
        {
            (1, "Mānoa ☕🚀 line1\r\nline2", $"{SecretSentinel}-1", "public", SafeIntEdge, 3.14159, SampleBytes, "2024-02-29", "2024-03-01T10:15:30Z", -157.85, 21.30),
            (2, "", $"{SecretSentinel}-2", "public", long.MaxValue, double.PositiveInfinity, [], "9999-12-31", "9999-12-31T23:59:59Z", -156.25, 20.70),
            (3, null, $"{SecretSentinel}-3", "public", long.MinValue, double.NegativeInfinity, null, "0001-01-01", "1970-01-01T00:00:00Z", -155.08, 19.72),
            (4, "nan-row", $"{SecretSentinel}-4", "public", 42L, double.NaN, [0x41, 0x42], "2000-01-01", "2000-01-01T00:00:00Z", 10.0, 20.0),
            (5, InternalMarker, $"{SecretSentinel}-5", "internal", 99L, 1.5, [0x0A], "2020-06-15", "2020-06-15T12:00:00Z", 10.001, 20.001),
            (6, "edge-row", $"{SecretSentinel}-6", "public", -42L, 0.0, [0x7E], "2022-05-05", "2022-05-05T05:05:05Z", 179.9, 0.0),
        };
        foreach (var r in rows)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO public.{tableName}
                    (id, name, secret_code, pub_flag, big_val, dbl_val, raw_bytes, survey_date, observed_at, geom)
                VALUES
                    (@id, @name, @secret, @pub, @big, @dbl, @bytes, @date::date, @ts::timestamptz, ST_SetSRID(ST_MakePoint(@x, @y), 4326));
                """;
            cmd.Parameters.AddWithValue("id", r.Id);
            cmd.Parameters.AddWithValue("name", (object?)r.Name ?? DBNull.Value);
            cmd.Parameters.AddWithValue("secret", r.Secret);
            cmd.Parameters.AddWithValue("pub", r.PubFlag);
            cmd.Parameters.AddWithValue("big", ToDbValue(r.Big));
            cmd.Parameters.AddWithValue("dbl", ToDbValue(r.Dbl));
            cmd.Parameters.AddWithValue("bytes", (object?)r.Bytes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("date", (object?)r.Date ?? DBNull.Value);
            cmd.Parameters.AddWithValue("ts", (object?)r.Ts ?? DBNull.Value);
            cmd.Parameters.AddWithValue("x", r.X);
            cmd.Parameters.AddWithValue("y", r.Y);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static object ToDbValue(object? value) => value ?? DBNull.Value;

    private async Task<PublishedLayerSummary> PublishAsync(Guid connectionId, LayerSeedSpec spec)
    {
        var request = new PublishLayerRequest
        {
            Schema = "public",
            Table = spec.Table,
            LayerName = $"Probe {spec.Table}",
            GeometryColumn = "geom",
            GeometryType = spec.GeometryType,
            HasZ = spec.Dimension == GeometryDimension.WithZ,
            Srid = spec.Srid,
            PrimaryKey = "id",
            Fields = spec.Fields,
            ServiceName = spec.ServiceName,
            Enabled = true,
            CreateEditableCopy = false,
            Capabilities = ["Query"],
        };
        using var resp = await fixture.Client.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers", request, JsonOptions);
        var payload = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        return JsonSerializer.Deserialize<ApiResponse<PublishedLayerSummary>>(payload, JsonOptions)!.Data!;
    }
}
