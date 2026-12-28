// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class RowLevelSecurityEndpointsTests
{
    // protects=row policy and field mask apply over an HTTP-published parameterized SQL layer alongside view parameters; fails_when=a caller bypasses RLS or field masks via SQL parameters; no_claim=database-side RLS roles
    [IntegrationTest]
    [Protocol(TestProtocols.Admin, TestProtocols.Wfs20, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/rls-policies")]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task RowPolicyAndFieldMask_OnAPublishedSqlQueryLayer_ApplyAlongsideSqlParameters()
    {
        var name = $"policy_sqlq_{Guid.NewGuid():N}";
        using var admin = CreateAdminClient();
        Guid? rowPolicyId = null;
        Guid? maskPolicyId = null;
        try
        {
            await SeedSqlQueryPolicyTableAsync(name);
            var layer = await PublishParameterizedSqlLayerAsync(admin, name);
            string[] reads =
            [
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={name}:{name}&OUTPUTFORMAT=application/json&VIEWPARAMS=min_score:20",
                $"/ogc/features/collections/{layer.StorageLayerId}/items?f=json&min_score=20",
            ];
            using var caller = CreateRestrictedSqlQueryCaller();

            await AssertUnfilteredSqlQueryReadsAsync(caller, reads);

            rowPolicyId = await CreatePolicyAsync(admin, name);
            maskPolicyId = await CreateViewMaskAsync(admin, name);

            await AssertPolicyFilteredSqlQueryReadsAsync(caller, reads);
        }
        finally
        {
            await DeletePolicyAsync(admin, "rls-policies", rowPolicyId);
            await DeletePolicyAsync(admin, "field-mask-policies", maskPolicyId);
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{name}_base;");
        }
    }

    private HttpClient CreateRestrictedSqlQueryCaller()
    {
        var caller = _fixture.CreateClient();
        caller.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.UserHeader, "restricted-user");
        caller.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.CategoryHeader, "test");
        return caller;
    }

    private static async Task AssertUnfilteredSqlQueryReadsAsync(HttpClient caller, string[] reads)
    {
        foreach (var read in reads)
        {
            var unfiltered = await ReadPropertiesAsync(caller, read);
            unfiltered.Should().HaveCount(2, read);
            unfiltered.Should().OnlyContain(static properties => CarriesMaskedColumn(properties), read);
        }
    }

    private static async Task AssertPolicyFilteredSqlQueryReadsAsync(HttpClient caller, string[] reads)
    {
        foreach (var read in reads)
        {
            var restricted = await ReadPropertiesAsync(caller, read);
            restricted.Should().ContainSingle(read);
            restricted[0].GetProperty("category").GetString().Should().Be("test");
            restricted[0].GetProperty("score").GetInt32().Should().Be(30);
            CarriesMaskedColumn(restricted[0]).Should().BeFalse(read);
        }
    }

    private Task SeedSqlQueryPolicyTableAsync(string name) => _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
        CREATE TABLE public.{name}_base (
            id integer PRIMARY KEY,
            category text NOT NULL,
            score integer NOT NULL,
            {MaskedViewColumn} text NOT NULL,
            geom geometry(Point, 4326) NOT NULL
        );
        INSERT INTO public.{name}_base VALUES
            (1, 'test', 10, 'private one', ST_SetSRID(ST_Point(1, 1), 4326)),
            (2, 'sample', 25, 'private two', ST_SetSRID(ST_Point(2, 2), 4326)),
            (3, 'test', 30, 'private three', ST_SetSRID(ST_Point(3, 3), 4326));
        """);

    private async Task<PublishedLayerSummary> PublishParameterizedSqlLayerAsync(HttpClient admin, string name)
    {
        var connectionId = await _fixture.GetTestSecureConnectionIdAsync();
        using var response = await admin.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers",
            new PublishLayerRequest
            {
                LayerName = name,
                ServiceName = name,
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 4326,
                PrimaryKey = "id",
                StorageMode = "source",
                Enabled = true,
                SqlQuery = new MetadataV2SqlQueryBinding
                {
                    Sql = $"SELECT id, category, score, {MaskedViewColumn}, geom FROM public.{name}_base WHERE score >= :min_score",
                    Parameters =
                    [
                        new SqlQueryParameterDefinition
                        {
                            Name = "min_score",
                            DefaultValue = "0",
                            ValidationPattern = "[0-9]+",
                            DataType = SqlQueryParameterType.Int
                        }
                    ]
                }
            },
            JsonSerializerOptions.Web);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("data").Deserialize<PublishedLayerSummary>(JsonSerializerOptions.Web)!;
    }
}
