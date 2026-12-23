// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class RowLevelSecurityEndpointsTests
{
    private const string MaskedViewColumn = "appraiser_note";

    // protects=a row policy and a field mask bind a layer published over a database view; fails_when=a caller reads a row or a column of the view that the policies withhold; no_claim=grants inside the database or edits through a view
    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/rls-policies")]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task RowPolicyAndFieldMask_OnAPublishedView_WithholdItsRowsAndColumn()
    {
        var view = $"policy_view_{Guid.NewGuid():N}";
        using var admin = CreateAdminClient();
        Guid? rowPolicyId = null;
        Guid? maskPolicyId = null;
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{view}_base (id integer PRIMARY KEY, category text, {MaskedViewColumn} text, geom geometry(Point, 4326));
                INSERT INTO public.{view}_base VALUES
                    (1, 'test', 'private one', ST_SetSRID(ST_Point(1, 1), 4326)),
                    (2, 'sample', 'private two', ST_SetSRID(ST_Point(2, 2), 4326)),
                    (3, 'test', 'private three', ST_SetSRID(ST_Point(3, 3), 4326));
                CREATE VIEW public.{view} AS SELECT id, category, {MaskedViewColumn}, geom FROM public.{view}_base;
                """);
            var layer = await PublishViewAsync(admin, view);
            string[] reads =
            [
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={view}:{view}&OUTPUTFORMAT=application/json",
                $"/ogc/features/collections/{layer.StorageLayerId}/items?f=json",
            ];
            using var caller = _fixture.CreateClient();
            caller.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.UserHeader, "restricted-user");
            caller.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.CategoryHeader, "test");
            foreach (var read in reads)
            {
                var before = await ReadPropertiesAsync(caller, read);
                before.Should().HaveCount(3, read);
                before.Should().OnlyContain(static properties => CarriesMaskedColumn(properties), read);
            }

            rowPolicyId = await CreatePolicyAsync(admin, view);
            maskPolicyId = await CreateViewMaskAsync(admin, view);

            foreach (var read in reads)
            {
                var visible = await ReadPropertiesAsync(caller, read);
                visible.Select(static properties => properties.GetProperty("category").GetString())
                    .Should().Equal(["test", "test"], read);
                visible.Should().OnlyContain(static properties => !CarriesMaskedColumn(properties), read);
            }
        }
        finally
        {
            await DeletePolicyAsync(admin, "rls-policies", rowPolicyId);
            await DeletePolicyAsync(admin, "field-mask-policies", maskPolicyId);
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"DROP VIEW IF EXISTS public.{view}; DROP TABLE IF EXISTS public.{view}_base;");
        }
    }

    private async Task<PublishedLayerSummary> PublishViewAsync(HttpClient admin, string view)
    {
        var connectionId = await _fixture.GetTestSecureConnectionIdAsync();
        using var response = await admin.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers",
            new PublishLayerRequest
            {
                Schema = "public",
                Table = view,
                LayerName = view,
                ServiceName = view,
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = 4326,
                PrimaryKey = "id",
                StorageMode = "source",
                Enabled = true,
            },
            JsonSerializerOptions.Web);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("data").Deserialize<PublishedLayerSummary>(JsonSerializerOptions.Web)!;
    }

    private static async Task<Guid> CreateViewMaskAsync(HttpClient admin, string layer)
    {
        using var content = JsonContent.Create(
            new CreateFieldMaskPolicyRequest { Role = "*", Service = "*", Layer = layer, Attribute = MaskedViewColumn },
            FieldMaskPolicyJsonContext.Default.CreateFieldMaskPolicyRequest);
        using var response = await admin.PostAsync("/api/v1/admin/field-mask-policies", content);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("data").GetProperty("policyId").GetGuid();
    }

    private static async Task<JsonElement[]> ReadPropertiesAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return [.. document.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("properties").Clone())];
    }

    private static async Task DeletePolicyAsync(HttpClient admin, string collection, Guid? policyId)
    {
        if (policyId is { } id)
        {
            using var response = await admin.DeleteAsync($"/api/v1/admin/{collection}/{id}");
        }
    }

    private static bool CarriesMaskedColumn(JsonElement properties) => properties.TryGetProperty(MaskedViewColumn, out _);
}
