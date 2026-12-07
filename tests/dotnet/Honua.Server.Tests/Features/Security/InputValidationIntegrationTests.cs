// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Security;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class InputValidationIntegrationTests : IClassFixture<InputValidationIntegrationTests.ProductionApplication>
{
    private const string AdminPassword = "Valid-Test-Key123!";
    private readonly WebAppFixture _fixture;

    public InputValidationIntegrationTests(ProductionApplication application)
    {
        _fixture = application.Fixture;
    }

    // Every assertion on edited data filters by a name unique to that case, so one host serves the class.
    public sealed class ProductionApplication : IAsyncLifetime
    {
        public WebAppFixture Fixture { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .UseSeed("tests/seed/server.yaml")
            .UseEnvironment(Environments.Production)
            .UseInProcessTestKeyCustody()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("HONUA_DEV_AUTH", "false");
            });

        public async Task InitializeAsync()
        {
            await Fixture.InitializeAsync();
            Fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
            // Production ignores test schema headers; this isolated host reads the baseline graph.
            Fixture.GetService<TestMetadataV2GraphProvider>().SetGraph(Fixture.GetCurrentV2GraphSnapshot().Graph);
        }

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task SRV_INF_003_ApplyEdits_WithStructuredPayloadOverGenericLimit_ReachesHandler()
    {
        // The seeded layer accepts points. A large batch exercises the structured
        // payload budget without failing the independent geometry-type contract.
        const int featureCount = 128;
        var adds = JsonSerializer.Serialize(Enumerable.Range(0, featureCount).Select(index => new
        {
            geometry = new { x = -122.4, y = 37.7, spatialReference = new { wkid = 4326 } },
            attributes = new { name = $"large-edit-{index}" }
        }));
        Assert.True(adds.Length > 8192);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/rest/services/test/FeatureServer/0/applyEdits")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", ["adds"] = adds })
        };
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result.RootElement.TryGetProperty("error", out _).Should().BeFalse();
        var addResults = result.RootElement.GetProperty("addResults");
        addResults.GetArrayLength().Should().Be(featureCount);
        foreach (var added in addResults.EnumerateArray())
        {
            added.GetProperty("success").GetBoolean().Should().BeTrue(added.GetRawText());
        }
    }

    [Theory]
    [InlineData("form")]
    [InlineData("json")]
    [InlineData("multipart")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/{layerId}/query")]
    public async Task Query_DetailedGeometry_PreservesSpatialSelectionThroughInputValidation(string encoding)
    {
        var name = $"geometry-budget-{Guid.NewGuid():N}";
        var adds = JsonSerializer.Serialize(new[]
        {
            new { geometry = new { x = -122.4194, y = 37.7749 }, attributes = new { name } },
            new { geometry = new { x = -110.0, y = 20.0 }, attributes = new { name } }
        });
        using var editRequest = new HttpRequestMessage(HttpMethod.Post, "/rest/services/test/FeatureServer/0/applyEdits")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", ["adds"] = adds })
        };
        editRequest.Headers.Add("X-API-Key", AdminPassword);
        using var editResponse = await _fixture.Client.SendAsync(editRequest);
        using var edit = JsonDocument.Parse(await editResponse.Content.ReadAsStringAsync());
        var added = edit.RootElement.GetProperty("addResults");
        Assert.All(added.EnumerateArray(), result => Assert.True(result.GetProperty("success").GetBoolean()));
        var expectedId = added[0].GetProperty("objectId").GetInt64();

        var ring = Enumerable.Range(0, 401).Select(i =>
        {
            var angle = -(i % 400) * Math.PI * 2 / 400;
            return new[] { -122.4194 + Math.Cos(angle) / 100, 37.7749 + Math.Sin(angle) / 100 };
        }).ToArray();
        var geometry = JsonSerializer.Serialize(new { rings = new[] { ring }, spatialReference = new { wkid = 4326 } });
        Assert.True(geometry.Length > 8192);

        foreach (var protocol in new[] { "FeatureServer", "MapServer" })
        {
            foreach (var resultKind in new[] { "returnIdsOnly", "returnCountOnly" })
            {
                var parameters = new Dictionary<string, string>
                {
                    ["f"] = "json",
                    ["where"] = $"name = '{name}'",
                    ["geometry"] = geometry,
                    ["geometryType"] = "esriGeometryPolygon",
                    ["spatialRel"] = "esriSpatialRelIntersects",
                    [resultKind] = "true"
                };
                HttpContent content = encoding switch
                {
                    "json" => new StringContent(JsonSerializer.Serialize(parameters), System.Text.Encoding.UTF8, "application/json"),
                    "multipart" => new MultipartFormDataContent(),
                    _ => new FormUrlEncodedContent(parameters)
                };
                if (content is MultipartFormDataContent multipart)
                {
                    foreach (var parameter in parameters)
                    {
                        multipart.Add(new StringContent(parameter.Value), parameter.Key);
                    }
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/rest/services/test/{protocol}/0/query?geometry=0,0")
                {
                    Content = content
                };
                request.Headers.Add("X-API-Key", AdminPassword);
                using var response = await _fixture.Client.SendAsync(request);
                using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.False(result.RootElement.TryGetProperty("error", out _), result.RootElement.ToString());
                if (resultKind == "returnIdsOnly")
                {
                    Assert.Equal(new[] { expectedId }, result.RootElement.GetProperty("objectIds").EnumerateArray().Select(id => id.GetInt64()));
                }
                else
                {
                    Assert.Equal(1, result.RootElement.GetProperty("count").GetInt32());
                }
            }
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithSqlInjectionPattern_ReturnsBadRequest()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/rest/services/test/FeatureServer/1/query?where=1%3D1%20UNION%20SELECT%20*%20FROM%20pg_user");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        await response.AssertGeoServicesErrorAsync(400);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("SQL injection attempt detected");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithSqlKeywordInsideStringLiteral_IsAllowed()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/rest/services/test/FeatureServer/1/query?where=name%20%3D%20%27select%20cafe%27&f=json");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithSqlCommentTokensInsideStringLiteral_IsAllowed()
    {
        foreach (var where in new[]
        {
            "name = 'audit -- note'",
            "name LIKE '%/*%'",
            "name = 'O''Brien -- x'",
        })
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"/rest/services/test/FeatureServer/0/query?where={Uri.EscapeDataString(where)}&f=json");
            request.Headers.Add("X-API-Key", AdminPassword);

            using var response = await _fixture.Client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK, $"'{where}' is a quoted literal, not an injection");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithSqlCommentInjectionOutsideLiteral_ReturnsBadRequest()
    {
        // Masking literals must NOT weaken real injection: a comment token outside a
        // quoted literal still trips detection.
        var where = Uri.EscapeDataString("1=1 -- drop");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/test/FeatureServer/0/query?where={where}&f=json");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        await response.AssertGeoServicesErrorAsync(400);
        (await response.Content.ReadAsStringAsync()).Should().Contain("SQL injection attempt detected");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithNestedWhereExpression_IsAllowed()
    {
        var where = Uri.EscapeDataString("((name = 'a' OR name = 'b') AND objectid > 0) OR category = 'test'");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/test/FeatureServer/0/query?where={where}&f=json");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithPathTraversalPatternInQueryParameter_ReturnsBadRequest()
    {
        var format = Uri.EscapeDataString("../etc/passwd");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/test/FeatureServer/1/query?where=1%3D1&f={format}");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("Path traversal attempt detected");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task FeatureServer_WithSqlLikeBearerCredential_DoesNotReturnBadRequest()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/rest/services/test/FeatureServer");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer opaque--token");

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/live")]
    public async Task AdminLive_WithSqlInjectionInQuery_ReturnsBadRequest()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/admin/live?where=1%3D1--");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("SQL injection attempt detected");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithSqlKeywordInsideOpaqueCredentialHeader_IsNotRejectedByInputValidation()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/rest/services/test/FeatureServer/1/query?where=1%3D1&f=json");
        request.Headers.Add("X-API-Key", AdminPassword);
        request.Headers.Add("Authorization", "Bearer opaque-select-token-from-ci");

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().NotBe(HttpStatusCode.BadRequest);
    }

    // SQL-injection heuristics must NOT run over feature-edit attribute
    // DATA values. Values are bound as SQL parameters, so "--", "/* */", ";", and quotes
    // are harmless and must round-trip rather than being rejected as injection attempts.
    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_FormUrlEncoded_AttributeValuesWithSqlMetacharacters_AreNotRejected()
    {
        // Legitimate attribute values must pass SQL-injection content validation.
        const string addsJson =
            "[{\"geometry\":{\"x\":-122.4194,\"y\":37.7749}," +
            "\"attributes\":{\"name\":\"Paris--London\",\"description\":\"open 10--20 units; note /* internal */ ok 'quoted'\"}}]";

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/rest/services/test/FeatureServer/0/applyEdits")
        {
            Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("adds", addsJson),
                new KeyValuePair<string, string>("f", "json")
            })
        };
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        // Must not be rejected by the injection content filter.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotContain("SQL injection attempt detected");

        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("addResults", out var addResults).Should()
            .BeTrue("the edit response should contain results: {0}", content);
        addResults.GetArrayLength().Should().Be(1);
        addResults[0].GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithOrdinaryWordsAndPunctuationInExpressions_IsAllowed()
    {
        var where = Uri.EscapeDataString("(name = 'Water System' OR name LIKE '%...%') AND ((objectid > 0))");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/rest/services/test/FeatureServer/0/query?where={where}&outFields=objectid,name&orderByFields=name&f=json");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        content.Should().NotContain("\"error\"");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_FormUrlEncoded_OrdinaryAttributeText_IsSaved()
    {
        var name = $"Sewer System (north (east)) {Guid.NewGuid():N}...";
        var adds = JsonSerializer.Serialize(new[]
        {
            new { geometry = new { x = -122.4194, y = 37.7749 }, attributes = new { name } }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/rest/services/test/FeatureServer/0/applyEdits")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json", ["adds"] = adds })
        };
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("addResults", out var addResults).Should().BeTrue(content);
        addResults[0].GetProperty("success").GetBoolean().Should().BeTrue(content);
    }

    // A malicious where clause submitted via a
    // form-urlencoded POST must STILL be rejected. The edit-payload exemption must not
    // weaken where/SQL-context injection protection.
    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_FormUrlEncoded_MaliciousWhereClause_IsStillRejected()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/rest/services/test/FeatureServer/0/query")
        {
            Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("where", "1=1; DROP TABLE users--"),
                new KeyValuePair<string, string>("f", "json")
            })
        };
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        await response.AssertGeoServicesErrorAsync(400);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("SQL injection attempt detected");
    }
}

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
[Operation(Operations.Security)]
public sealed class InputValidationODataIntegrationTests : IAsyncLifetime
{
    private const string AdminPassword = "Valid-Test-Key123!";
    private readonly WebAppFixture _fixture;

    public InputValidationODataIntegrationTests()
    {
        _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .UseSeed("tests/seed/odata.yaml")
            .UseEnvironment(Environments.Production)
            .UseInProcessTestKeyCustody()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("HONUA_DEV_AUTH", "false");
            });
    }

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /odata/Features({layerId})?$expand=Landmarks($select=name)&$filter=ObjectId eq 1")]
    public async Task ODataExpand_WithNestedQueryOptionSyntax_IsAllowed()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/odata/Features(0)?$expand=Landmarks($select=name)&$filter=ObjectId eq 1");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        // This fixture seeds Landmarks only in the legacy relationship table, so the OData layer
        // may refuse the name; the input-validation guard must still let the syntax through.
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError, body);
        body.Should().NotContainEquivalentOf("injection");
    }

    [IntegrationTest]
    [Endpoint("GET /odata/Features({layerId})/$apply?$apply=groupby((state), aggregate(...));DROP TABLE")]
    public async Task ODataApply_WithSqlInjectionPayload_StillReturnsBadRequest()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/odata/Features(0)/$apply?$apply=groupby((state), aggregate(population with sum as TotalPop));DROP TABLE users");
        request.Headers.Add("X-API-Key", AdminPassword);

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("SQL injection attempt detected");
        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue();
        error.GetProperty("code").GetString().Should().Be("BadRequest");
    }
}
