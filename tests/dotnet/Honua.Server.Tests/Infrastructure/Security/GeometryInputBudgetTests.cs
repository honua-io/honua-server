// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Infrastructure.Security;

[Trait("Category", "Unit")]
[Trait("Tier", "Fast")]
public sealed class GeometryInputBudgetTests
{
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task DeclaredGeometry_OverTextLimit_PreservesCompleteValue(string method)
    {
        var geometry = DetailedPolygon();
        Assert.True(geometry.Length > 8192);
        var result = await InvokeAsync(geometry, method);
        Assert.True(result.Passed);
        Assert.Equal(geometry, result.ForwardedValue);
    }

    [Fact]
    public async Task GeometryNameWithoutEndpointDeclaration_RetainsTextLimit()
    {
        var result = await InvokeAsync(DetailedPolygon(), declared: false);
        Assert.False(result.Passed);
        Assert.Contains("8192", result.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gdbVersion")]
    [InlineData("Authorization")]
    public async Task OtherParametersAndHeaders_RetainTextLimit(string name)
    {
        var result = await InvokeAsync(new string('a', 8193), name: name);
        Assert.False(result.Passed);
        Assert.Contains("8192", result.Body, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("POST")]
    [InlineData("GET")]
    public async Task FeatureServerWhere_OverGenericTextLimit_IsAccepted(string method)
    {
        var where = "name='" + new string('a', 9000) + "'";

        var result = await InvokeAsync(where, method, name: "where");

        Assert.True(result.Passed, result.Body);
        Assert.Equal(where, result.ForwardedValue);
    }

    [UnitTest]
    public async Task NonFeatureServerWhere_OverGenericTextLimit_IsRejected()
    {
        var where = "name='" + new string('a', 9000) + "'";

        var result = await InvokeAsync(where, name: "where", path: "/rest/services/test/GPServer/query");

        Assert.False(result.Passed);
        Assert.Contains("8192", result.Body, StringComparison.Ordinal);
    }

    private const string GeometryServerPath = "/rest/services/Utilities/Geometry/GeometryServer/";

    [UnitTheory]
    [InlineData("intersect", "geometries", "POST")]
    [InlineData("intersect", "geometry", "POST")]
    [InlineData("cut", "cutter", "POST")]
    [InlineData("relation", "geometries2", "GET")]
    public async Task GeometryServerGeometryField_OverTextLimit_IsBoundedByGeometrySize(string operation, string name, string method)
    {
        var geometry = DetailedPolygon();
        Assert.True(geometry.Length > 8192);
        var path = GeometryServerPath + operation;

        var admitted = await InvokeAsync(geometry, method, declared: false, name: name, path: path);
        var oversized = await InvokeAsync(geometry, method, declared: false, name: name, path: path, maxBytes: 8193);

        Assert.True(admitted.Passed, admitted.Body);
        Assert.Equal(geometry, admitted.ForwardedValue);
        Assert.False(oversized.Passed);
        Assert.Contains("Limits:Geometry:MaxGeometrySize", oversized.Body, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("<script>")]
    [InlineData("$(")]
    public async Task GeometryServerGeometryField_RepeatedUnclosedTokens_InspectedInLinearTime(string token)
    {
        // A backtracking engine rescans the rest of the value from every unclosed token, which is
        // quadratic; at 2 MB that takes minutes instead of milliseconds.
        var value = string.Concat(Enumerable.Repeat(token, 2_000_000 / token.Length));
        var timer = System.Diagnostics.Stopwatch.StartNew();

        var result = await InvokeAsync(value, declared: false, name: "geometries", path: GeometryServerPath + "intersect");

        Assert.True(result.Passed, result.Body);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"Inspection took {timer.Elapsed}.");
    }

    [UnitTheory]
    [InlineData(GeometryServerPath + "buffer", "distances")]
    [InlineData("/rest/services/test/GPServer/execute", "geometries")]
    public async Task NonGeometryServerGeometryField_OverTextLimit_IsRejected(string path, string name)
    {
        var result = await InvokeAsync(new string('1', 8193), declared: false, name: name, path: path);

        Assert.False(result.Passed);
        Assert.Contains("8192", result.Body, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task FeatureServerWhere_OverProtocolPayloadLimit_IsRejected()
    {
        var where = "name='" + new string('a', 200) + "'";

        var result = await InvokeAsync(where, name: "where", maxPayloadSize: 100);

        Assert.False(result.Passed);
        Assert.Contains("maximum length of 100", result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeometryBudget_MeasuresUtf8BytesAndHonorsExactBoundary()
    {
        const string geometry = "{\"x\":1,\"y\":2,\"label\":\"東京\"}";
        var bytes = Encoding.UTF8.GetByteCount(geometry);
        Assert.True(bytes > geometry.Length);
        Assert.True((await InvokeAsync(geometry, maxBytes: bytes)).Passed);
        var result = await InvokeAsync(geometry, maxBytes: bytes - 1);
        Assert.False(result.Passed);
        Assert.Contains("Limits:Geometry:MaxGeometrySize", result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VertexBudget_AppliesAcrossAllPartsIncludingClosingPositions()
    {
        const string geometry = "{\"paths\":[[[1,2],[3,4]],[[5,6],[7,8]]]}";
        Assert.True((await InvokeAsync(geometry, maxVertices: 4)).Passed);
        var result = await InvokeAsync(geometry, maxVertices: 3);
        Assert.False(result.Passed);
        Assert.Contains("MaxVerticesPerGeometry", result.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VertexBudget_AllowsMissingOptionalZOrMOrdinate()
    {
        const string geometry = "{\"hasZ\":true,\"hasM\":true,\"points\":[[1,2,null,4]]}";

        var result = await InvokeAsync(geometry);

        Assert.True(result.Passed, result.Body);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{}")]
    [InlineData("{\"x\":1}")]
    [InlineData("{\"x\":1,\"y\":1e999}")]
    [InlineData("{\"points\":[]}")]
    [InlineData("{\"paths\":[null]}")]
    [InlineData("{\"points\":[[1]]}")]
    [InlineData("{\"points\":[[1,1e999]]}")]
    public async Task InvalidGeometry_IsRejectedBeforeDispatch(string geometry)
    {
        Assert.False((await InvokeAsync(geometry)).Passed);
    }

    [Fact]
    public async Task ExcessiveJsonDepth_IsRejectedBeforeDispatch()
    {
        var geometry = "{\"paths\":" + new string('[', 80) + "0" + new string(']', 80) + "}";
        Assert.False((await InvokeAsync(geometry)).Passed);
    }

    [Fact]
    public async Task GeometryDeclaration_DoesNotSkipInjectionChecks()
    {
        var result = await InvokeAsync("{\"x\":1,\"y\":2,\"label\":\"<script>alert(1)</script>\"}");
        Assert.False(result.Passed);
        Assert.Contains("XSS", result.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/vnd.honua+json")]
    [InlineData("multipart/form-data")]
    public async Task SupportedBodyEncodings_ValidateAndPreserveCompleteGeometry(string contentType)
    {
        var geometry = DetailedPolygon();
        var result = await InvokeAsync(geometry, contentType: contentType);
        Assert.True(result.Passed, result.Body);
        Assert.Equal(geometry, result.ForwardedValue);
    }

    [Fact]
    public async Task JsonObjectGeometry_UsesTheSameParserAndBudgetAsEncodedGeometry()
    {
        var geometry = DetailedPolygon();
        var body = $"{{\"geometry\":{geometry}}}";
        var accepted = await InvokeAsync(geometry, contentType: "application/json", rawBody: body);
        Assert.True(accepted.Passed, accepted.Body);
        Assert.Equal(geometry, accepted.ForwardedValue);
        var rejected = await InvokeAsync(geometry, contentType: "application/json", rawBody: body, maxVertices: 400);
        Assert.False(rejected.Passed);
        Assert.Contains("MaxVerticesPerGeometry", rejected.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("multipart/form-data")]
    public async Task BodyGeometry_OverridesQueryWithoutBypassingByteAndVertexBudgets(string contentType)
    {
        const string geometry = "{\"paths\":[[[1,2],[3,4]],[[5,6],[7,8]]]}";
        const string queryGeometry = "{\"x\":1,\"y\":2}";
        Assert.True((await InvokeAsync(geometry, contentType: contentType, queryGeometry: queryGeometry,
            maxBytes: Encoding.UTF8.GetByteCount(geometry), maxVertices: 4)).Passed);
        var bytes = await InvokeAsync(geometry, contentType: contentType, queryGeometry: queryGeometry,
            maxBytes: Encoding.UTF8.GetByteCount(geometry) - 1);
        Assert.False(bytes.Passed);
        Assert.Contains("MaxGeometrySize", bytes.Body, StringComparison.Ordinal);
        var vertices = await InvokeAsync(geometry, contentType: contentType, queryGeometry: queryGeometry, maxVertices: 3);
        Assert.False(vertices.Passed);
        Assert.Contains("MaxVerticesPerGeometry", vertices.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("multipart/form-data")]
    public async Task StructuredBody_OtherParametersRetainLimitsAndInjectionChecks(string contentType)
    {
        Assert.False((await InvokeAsync(new string('a', 8193), name: "gdbVersion", contentType: contentType)).Passed);
        var injection = await InvokeAsync("<script>alert(1)</script>", name: "where", contentType: contentType);
        Assert.False(injection.Passed);
        Assert.Contains("XSS", injection.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("[]")]
    [InlineData("{\"geometry\":{\"x\":1}}")]
    public async Task InvalidJsonBody_IsRejectedBeforeDispatch(string rawBody)
    {
        Assert.False((await InvokeAsync("", contentType: "application/json", rawBody: rawBody)).Passed);
    }

    [Theory]
    [InlineData("curvePaths", "[[1,0],{\"c\":[[0,1],[0,0]]}]")]
    [InlineData("curvePaths", "[[0,0],{\"b\":[[1,1],[0,1],[1,0]]}]")]
    [InlineData("curvePaths", "[[1,0],{\"a\":[[0,1],[0,0],1,0]}]")]
    [InlineData("curveRings", "[[1,0],{\"c\":[[-1,0],[0,1]]},{\"c\":[[1,0],[0,-1]]}]")]
    public async Task TrueCurves_AreAdmittedWithoutChangingTheirDefinition(string property, string part)
    {
        var geometry = $"{{\"{property}\":[{part}]}}";
        var result = await InvokeAsync(geometry);
        Assert.True(result.Passed, result.Body);
        Assert.Equal(geometry, result.ForwardedValue);
    }

    [Fact]
    public async Task TrueCurveRings_WithEmptyPaths_RespectBudgetAndPreserveDefinition()
    {
        const string geometry = """
            {"curvePaths":[],"curveRings":[[[1,0],{"c":[[-1,0],[0,1]]},{"c":[[1,0],[0,-1]]}]]}
            """;
        var accepted = await InvokeAsync(geometry);
        Assert.True(accepted.Passed, accepted.Body);
        Assert.Equal(geometry, accepted.ForwardedValue);
        var rejected = await InvokeAsync(geometry, maxVertices: 1);
        Assert.False(rejected.Passed);
        Assert.Contains("MaxVerticesPerGeometry", rejected.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrueCurveBudget_CountsExpandedVerticesAcrossParts()
    {
        // Each fixed-sampling Bezier produces its start plus 32 generated vertices.
        const string part = "[[0,0],{\"b\":[[1,1],[0,1],[1,0]]}]";
        var geometry = $"{{\"curvePaths\":[{part},{part}]}}";
        Assert.True((await InvokeAsync(geometry, maxVertices: 66)).Passed);
        var rejected = await InvokeAsync(geometry, maxVertices: 65);
        Assert.False(rejected.Passed);
        Assert.Contains("MaxVerticesPerGeometry", rejected.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"curvePaths\":[[ {\"c\":[[0,1],[0,0]]} ]]}")]
    [InlineData("{\"curvePaths\":[[[0,0],{\"unsupported\":[]}]]}")]
    [InlineData("{\"curvePaths\":[[[0,0],{\"b\":[[1,1],[0,\"invalid\"],[1,0]]}]]}")]
    [InlineData("{\"curvePaths\":[[[0,0],{\"c\":[[1,1e999],[1,0]]}]]}")]
    [InlineData("{\"curvePaths\":[null]}")]
    public async Task MalformedTrueCurves_AreValidationFailures(string geometry)
    {
        Assert.False((await InvokeAsync(geometry)).Passed);
    }

    [Fact]
    public async Task EmptyNonFormPostBody_ReturnsNoBodyParameters()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = new MemoryStream();
        context.Request.ContentLength = 0;

        var (values, error) = await GeoServicesQueryGeometryMetadata.Instance.ReadBodyParametersAsync(
            context.Request,
            CancellationToken.None);

        Assert.Null(values);
        Assert.Null(error);
    }

    [Fact]
    public async Task StructuredBody_ObservesRequestCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InvokeAsync(DetailedPolygon(), contentType: "application/json", cancellationToken: cancelled.Token));
    }

    private static string DetailedPolygon()
    {
        var ring = Enumerable.Range(0, 401).Select(i =>
        {
            var angle = -(i % 400) * Math.PI * 2 / 400;
            return new[] { -74 + Math.Cos(angle) / 100, 40.7 + Math.Sin(angle) / 100 };
        }).ToArray();
        return JsonSerializer.Serialize(new { rings = new[] { ring }, spatialReference = new { wkid = 4326 } });
    }

    private static async Task<(bool Passed, string? ForwardedValue, string Body)> InvokeAsync(
        string value,
        string method = "POST",
        bool declared = true,
        string name = "geometry",
        long maxBytes = 5 * 1024 * 1024,
        int maxVertices = 50_000,
        string? contentType = null,
        string? queryGeometry = null,
        string? rawBody = null,
        string? path = null,
        long? maxPayloadSize = null,
        CancellationToken cancellationToken = default)
    {
        using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path ?? "/rest/services/test/FeatureServer/1/query";
        context.Request.Method = method;
        context.RequestAborted = cancellationToken;
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new Endpoint(null,
            declared
                ? new EndpointMetadataCollection(GeoServicesQueryGeometryMetadata.Instance)
                : new EndpointMetadataCollection(),
            "geometry query"));
        if (name == "Authorization")
        {
            context.Request.Headers.Authorization = value;
        }
        else if (method == "POST" && contentType != null)
        {
            if (contentType == "multipart/form-data")
            {
                using var multipart = new MultipartFormDataContent("geometry-budget-boundary");
                multipart.Add(new StringContent(value, Encoding.UTF8), name);
                context.Request.ContentType = multipart.Headers.ContentType!.ToString();
                var bytes = await multipart.ReadAsByteArrayAsync(CancellationToken.None);
                context.Request.Body = new MemoryStream(bytes);
                context.Request.ContentLength = bytes.Length;
            }
            else
            {
                context.Request.ContentType = contentType;
                var json = rawBody ?? JsonSerializer.Serialize(new Dictionary<string, string> { [name] = value });
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Request.Body = new MemoryStream(bytes);
                context.Request.ContentLength = bytes.Length;
            }
        }
        else if (method == "POST")
        {
            context.Request.ContentType = "application/x-www-form-urlencoded";
            context.Request.Form = new FormCollection(new Dictionary<string, StringValues> { [name] = value });
        }
        else
        {
            context.Request.QueryString = QueryString.Create(name, value);
        }
        if (queryGeometry != null)
        {
            context.Request.QueryString = QueryString.Create("geometry", queryGeometry);
        }
        var passed = false;
        string? forwarded = null;
        var middleware = new InputValidationMiddleware(
            async next =>
            {
                passed = true;
                if (method == "POST")
                {
                    var parsed = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(next.Request, next.RequestAborted);
                    Assert.Null(parsed.Error);
                    forwarded = parsed.Values?[name].ToString();
                }
                else
                {
                    forwarded = next.Request.Query[name].ToString();
                }
            },
            NullLogger<InputValidationMiddleware>.Instance,
            Options.Create(new InputValidationOptions()),
            Options.Create(new LimitsOptions
            {
                Geometry = new GeometryLimits { MaxGeometrySize = maxBytes, MaxVerticesPerGeometry = maxVertices },
                Edits = maxPayloadSize is long payload
                    ? new EditLimits { MaxPayloadSize = payload }
                    : new EditLimits()
            }));
        await middleware.InvokeAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (passed, forwarded, await reader.ReadToEndAsync(CancellationToken.None));
    }
}
