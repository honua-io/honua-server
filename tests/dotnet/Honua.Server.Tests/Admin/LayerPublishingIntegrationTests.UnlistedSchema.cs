// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task ValidateAndPublish_TableInASchemaOutsideOperationalSchemas_NameTheSettingNotAMissingTable()
    {
        var schema = $"unlisted_{Guid.NewGuid():N}"[..24];
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.parcels (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
            INSERT INTO {schema}.parcels VALUES (1, 'one', ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326));
            """);
        try
        {
            var validation = await ValidateTableForPublishAsync(new ValidateTablePublishRequest
            {
                Schema = schema,
                Table = "parcels",
                LayerName = "Unlisted parcels",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                PrimaryKey = "id",
                Fields = ["id", "name"],
            });
            validation.IsValid.Should().BeFalse();
            var refusal = validation.Checks.Single(check => check.Code == "source-table" && check.Severity == "error").Message;
            refusal.Should().Contain("Database:OperationalSchemas").And.Contain(schema).And.NotContain("was not found");

            using var response = await _client.PostAsync(
                $"/api/v1/admin/connections/{_connectionId}/layers",
                JsonContent.Create(new PublishLayerRequest
                {
                    Schema = schema,
                    Table = "parcels",
                    LayerName = "Unlisted parcels",
                    GeometryColumn = "geom",
                    GeometryType = "Point",
                    Srid = 4326,
                    PrimaryKey = "id",
                    Fields = ["id", "name"],
                    ServiceName = _serviceName,
                }, options: _jsonOptions));
            var payload = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeFalse(payload);
            payload.Should().Contain("Database:OperationalSchemas").And.Contain(schema).And.NotContain("was not found");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE;");
        }
    }
}
