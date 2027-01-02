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

internal sealed record ProbeLayer
{
    public required string TableName { get; init; }
    public required string ServiceName { get; init; }
    public required int ServiceLayerIndex { get; init; }
    public required int StorageLayerId { get; init; }
    public required string LayerName { get; init; }
    public required string WfsTypeName { get; init; }
    public required string IdField { get; init; }
}

internal sealed record ProbeLayerOptions
{
    public bool AddRejectConstraint { get; init; }
    public bool EnableAttachments { get; init; }
    public string SeedWkt { get; init; } = "POINT (1 2)";

    public string GeometryType => SeedWkt.StartsWith("LINESTRING", StringComparison.Ordinal) ? "LineString" : "Point";
}

internal sealed record ProbePublishSpec(string TableName, string ServiceName, string[] Capabilities)
{
    public bool EnableAttachments { get; init; }
    public required string GeometryType { get; init; }
}

internal sealed record ProbeMaskScope(AsyncServiceScope Scope, Guid PolicyId) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await Scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(PolicyId);
        await Scope.DisposeAsync();
    }
}

internal sealed class ProbeLayerHarness(ProtocolParityFixture fixture)
{
    public const string SecretValue = "TOP-SECRET-123";
    public const string RejectedNote = "REJECT_BY_DB";
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private string FeaturesTable => fixture.Host.CurrentSchema is { Length: > 0 } schema ? $"{schema}.features" : "features";

    public async Task<ProbeLayer> PublishProbeLayerAsync(string[] capabilities, ProbeLayerOptions? options = null)
    {
        var opts = options ?? new ProbeLayerOptions();
        var runId = Guid.NewGuid().ToString("N")[..8];
        var tableName = $"probe_write_{runId}";
        var serviceName = $"probe_write_{runId}";
        await CreateSeedTableAsync(tableName, opts);
        var connectionId = await fixture.Host.GetTestSecureConnectionIdAsync()
            ?? throw new InvalidOperationException("No test secure connection.");
        var summary = await PublishLayerAsync(connectionId, new ProbePublishSpec(tableName, serviceName, capabilities)
        {
            EnableAttachments = opts.EnableAttachments,
            GeometryType = opts.GeometryType
        });
        var serviceLayerIndex = summary.ServiceLayerIndex ?? 0;
        if (opts.AddRejectConstraint)
        {
            await InstallRejectTriggerAsync(summary.StorageLayerId);
        }

        return new ProbeLayer
        {
            TableName = tableName,
            ServiceName = serviceName,
            ServiceLayerIndex = serviceLayerIndex,
            StorageLayerId = summary.StorageLayerId,
            LayerName = $"Probe {tableName}",
            WfsTypeName = await fixture.FindWfsTypeNameAsync(summary.StorageLayerId),
            IdField = await fixture.FindObjectIdFieldAsync(serviceName, serviceLayerIndex)
        };
    }

    public async Task<long> InsertRowAsync(ProbeLayer layer, string name, string secretCode)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {FeaturesTable} (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(1.0, 2.0), 4326), @attrs::jsonb)
            RETURNING objectid
            """;
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        cmd.Parameters.AddWithValue("attrs", JsonSerializer.Serialize(new
        {
            name,
            secret_code = secretCode,
            owner = "alice",
            note = "ok"
        }));
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<long> CountByNameAsync(ProbeLayer layer, string name)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {FeaturesTable} WHERE layer_id = @layerId AND attributes->>'name' = @name";
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        cmd.Parameters.AddWithValue("name", name);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<IReadOnlyDictionary<long, string>> ReadStoredShapesAsync(ProbeLayer layer)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT objectid, ST_AsText(geometry) FROM {FeaturesTable} WHERE layer_id = @layerId";
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var shapes = new Dictionary<long, string>();
        while (await reader.ReadAsync())
        {
            shapes.Add(reader.GetInt64(0), reader.GetString(1));
        }

        return shapes;
    }

    public async Task<string?> ReadStoredSecretAsync(ProbeLayer layer, long objectId)
    {
        await using var conn = new NpgsqlConnection(fixture.Host.Postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT attributes->>'secret_code' FROM {FeaturesTable} WHERE layer_id = @layerId AND objectid = @id";
        cmd.Parameters.AddWithValue("layerId", layer.StorageLayerId);
        cmd.Parameters.AddWithValue("id", objectId);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull ? null : (string?)result;
    }

    public async Task<ProbeMaskScope> MaskFieldAsync(ProbeLayer layer, string fieldName)
    {
        var scope = fixture.Host.Services.CreateAsyncScope();
        var policyId = Guid.NewGuid();
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
        {
            PolicyId = policyId,
            Role = "*",
            Service = "*",
            Layer = layer.LayerName,
            Attribute = fieldName
        });
        return new ProbeMaskScope(scope, policyId);
    }

    private async Task CreateSeedTableAsync(string tableName, ProbeLayerOptions options)
    {
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE public.{tableName} (
                id integer PRIMARY KEY,
                name text,
                secret_code text,
                owner text,
                note text,
                geom geometry({options.GeometryType}, 4326) NOT NULL
            );
            INSERT INTO public.{tableName} (id, name, secret_code, owner, note, geom)
            VALUES (1, 'seed-initial', '{SecretValue}', 'alice', 'ok', ST_GeomFromText('{options.SeedWkt}', 4326));
            """);
    }

    private async Task<PublishedLayerSummary> PublishLayerAsync(Guid connectionId, ProbePublishSpec spec)
    {
        var request = new PublishLayerRequest
        {
            Schema = "public",
            Table = spec.TableName,
            LayerName = $"Probe {spec.TableName}",
            GeometryColumn = "geom",
            GeometryType = spec.GeometryType,
            Srid = 4326,
            PrimaryKey = "id",
            Fields = ["id", "name", "secret_code", "owner", "note"],
            ServiceName = spec.ServiceName,
            Enabled = true,
            CreateEditableCopy = true,
            SupportsAttachments = spec.EnableAttachments,
            Capabilities = spec.Capabilities,
        };
        using var response = await fixture.Client.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers", request, JsonOptions);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        return JsonSerializer.Deserialize<ApiResponse<PublishedLayerSummary>>(payload, JsonOptions)!.Data!;
    }

    private async Task InstallRejectTriggerAsync(int storageLayerId)
    {
        var schema = fixture.Host.CurrentSchema is { Length: > 0 } current ? current : "public";
        var triggerName = $"trg_probe_reject_{storageLayerId}";
        var fnName = $"{schema}.fn_probe_reject_{storageLayerId}";
        await fixture.Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE OR REPLACE FUNCTION {fnName}() RETURNS trigger AS $$
            BEGIN
                IF NEW.layer_id = {storageLayerId} AND NEW.attributes->>'note' = '{RejectedNote}' THEN
                    RAISE EXCEPTION 'rejected note value' USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER {triggerName}
                BEFORE UPDATE ON {FeaturesTable}
                FOR EACH ROW
                EXECUTE FUNCTION {fnName}();
            """);
    }
}
