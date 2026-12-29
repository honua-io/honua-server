// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Protocols.OData;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.MultiTenancy;

[Protocol(TestProtocols.TestQuality)]
public sealed class TenantDenialContractMatrixTests
{
    private const string CorrelationId = "tenant-denial-correlation";

    public static TheoryData<string, string> ContractCells
    {
        get
        {
            var cells = new TheoryData<string, string>();
            foreach (var route in Routes)
            {
                foreach (var denial in Denials)
                {
                    cells.Add(route.Name, denial.Name);
                }
            }

            return cells;
        }
    }

    [UnitTest]
    public void ContractCells_ContainsExactEightByFourDenominator()
    {
        Routes.Should().HaveCount(8);
        Denials.Should().HaveCount(4);
        ContractCells.Count.Should().Be(32);
    }

    [Theory]
    [MemberData(nameof(ContractCells))]
    [Trait("Category", "Integration")]
    [Trait("Tier", "Integration")]
    [Operation(Operations.Security)]
    public async Task TenantDenial_RouteAndCause_UsesNativeEnvelopeWithoutHandlerSideEffects(
        string routeName,
        string denialName)
    {
        var route = Routes.Single(candidate => candidate.Name == routeName);
        var denial = Denials.Single(candidate => candidate.Name == denialName);
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = CreateRequest(route, denial);

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0, "tenant denial must terminate before endpoint execution");
        response.Headers.GetValues("X-Correlation-ID").Should().ContainSingle(CorrelationId);
        AssertNativeContract(route, denial, response, body);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /rest/services/{id}/ImageServer/WCS")]
    public async Task TenantDenial_ImageServerWcs_UsesOws20EnvelopeWithoutHandlerSideEffects()
    {
        var route = new RouteCase("WCS", "/rest/services/7/ImageServer/WCS");
        var denial = Denials.Single(candidate => candidate.Name == "unauthorized override");
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = CreateRequest(route, denial);

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        response.Headers.GetValues("X-Correlation-ID").Should().ContainSingle(CorrelationId);
        body.Should().Contain("http://www.opengis.net/ows/2.0");
        body.Should().Contain("exceptionCode=\"AccessDenied\"");
        body.Should().Contain($"CorrelationId: {CorrelationId}");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /wps")]
    public async Task TenantDenial_Wps_UsesOws20EnvelopeWithoutHandlerSideEffects()
    {
        var route = new RouteCase("WPS", "/wps");
        var denial = Denials.Single(candidate => candidate.Name == "unauthorized override");
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = CreateRequest(route, denial);

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        body.Should().Contain("http://www.opengis.net/ows/2.0");
        body.Should().Contain("exceptionCode=\"AccessDenied\"");
        body.Should().Contain($"CorrelationId: {CorrelationId}");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /ogc/services/{id}/wmts")]
    public async Task TenantDenial_Wmts_UsesOws10EnvelopeWithoutHandlerSideEffects()
    {
        var route = new RouteCase("WMTS", "/ogc/services/example/wmts");
        var denial = Denials.Single(candidate => candidate.Name == "unauthorized override");
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = CreateRequest(route, denial);

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        body.Should().Contain("http://www.opengis.net/ows/1.1");
        body.Should().Contain("version=\"1.0.0\"");
        body.Should().Contain("exceptionCode=\"AccessDenied\"");
        body.Should().Contain($"CorrelationId: {CorrelationId}");
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /ogc/features/collections")]
    public async Task TenantDenial_AuthenticationRequired_AdvertisesBearerChallenge()
    {
        var route = Routes.Single(candidate => candidate.Name == "OGC API");
        var denial = Denials.Single(candidate => candidate.Name == "missing bearer tenant");
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = CreateRequest(route, denial);

        var response = await app.GetTestClient().SendAsync(request);

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("WWW-Authenticate").Should().Contain("Bearer");
    }

    [IntegrationTheory]
    [InlineData("GET", "unauthorized override")]
    [InlineData("GET", "missing bearer tenant")]
    [InlineData("DELETE", "unauthorized override")]
    [InlineData("DELETE", "missing bearer tenant")]
    [Operation(Operations.Security)]
    [Endpoint("GET /mcp")]
    [Endpoint("DELETE /mcp")]
    public async Task TenantDenial_McpTransportVerb_UsesHttpDenialWithoutHandlerSideEffects(
        string method,
        string denialName)
    {
        var route = new RouteCase("MCP transport", "/mcp");
        var denial = Denials.Single(candidate => candidate.Name == denialName);
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = new HttpRequestMessage(new HttpMethod(method), route.Path);
        if (denial.Name == "unauthorized override")
        {
            request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");
        }

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(denial.HttpStatus);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        response.Headers.GetValues("X-Correlation-ID").Should().ContainSingle(CorrelationId);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("code").GetString().Should().Be(denial.Code);
        document.RootElement.GetProperty("correlationId").GetString().Should().Be(CorrelationId);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp")]
    public async Task TenantDenial_McpNotification_SuppressesJsonRpcResponseWithoutHandlerSideEffects()
    {
        var route = Routes.Single(candidate => candidate.Name == "MCP JSON-RPC");
        var denial = Denials.Single(candidate => candidate.Name == "unauthorized override");
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = new HttpRequestMessage(HttpMethod.Post, route.Path)
        {
            Content = new StringContent(
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        response.Headers.GetValues("X-Correlation-ID").Should().ContainSingle(CorrelationId);
        body.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp batch")]
    public async Task TenantDenial_McpBatch_PreservesResponseFramingAndRequestIds()
    {
        var route = Routes.Single(candidate => candidate.Name == "MCP JSON-RPC");
        var denial = Denials.Single(candidate => candidate.Name == "unauthorized override");
        var handlerCalls = new StrongBox<int>();
        await using var app = await CreateAppAsync(route, denial, handlerCalls);
        using var request = new HttpRequestMessage(HttpMethod.Post, route.Path)
        {
            Content = new StringContent(
                "[{\"jsonrpc\":\"2.0\",\"id\":\"first\",\"method\":\"tools/call\"},{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"},{\"jsonrpc\":\"2.0\",\"id\":true,\"method\":\"tools/call\"},{\"jsonrpc\":\"2.0\",\"method\":\"tools/call\"}]",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");

        var response = await app.GetTestClient().SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        handlerCalls.Value.Should().Be(0);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var responses = document.RootElement.EnumerateArray().ToArray();
        responses.Should().HaveCount(3);
        responses[0].GetProperty("id").GetString().Should().Be("first");
        responses[1].GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        responses[2].GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp batch")]
    public async Task TenantDenial_McpOversizedBatch_CapsAnonymousErrorsAndReadsBoundedPrefix()
    {
        const int itemCount = 8_000;
        var payload = Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat("{}", itemCount)) + "]");
        payload.Length.Should().BeGreaterThan(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        var body = new CountingRequestBody(payload);
        var context = CreateDirectMcpContext(body);

        await TenantDenialResponseWriter.WriteAsync(context, TenantDenialKind.AuthenticationRequired);

        body.BytesRead.Should().BeLessOrEqualTo(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        var responseBytes = ((MemoryStream)context.Response.Body).ToArray();
        responseBytes.Length.Should().BeLessThan(4 * 1024);
        using var document = JsonDocument.Parse(responseBytes);
        var responses = document.RootElement;
        responses.ValueKind.Should().Be(JsonValueKind.Array);
        responses.GetArrayLength().Should().Be(TenantDenialResponseWriter.MaxAnonymousMcpBatchErrors + 1);
        var summary = responses[responses.GetArrayLength() - 1];
        summary.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        summary.GetProperty("error").GetProperty("message").GetString()
            .Should().Contain("or more additional batch items were refused");
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp batch")]
    public async Task TenantDenial_McpOversizedBatch_CapsAuthenticatedErrorsAndReadsBoundedPrefix()
    {
        const int itemCount = 8_000;
        var payload = Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat("{}", itemCount)) + "]");
        var body = new CountingRequestBody(payload);
        var context = CreateDirectMcpContext(body);
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "caller-1")], "Bearer"));

        await TenantDenialResponseWriter.WriteAsync(context, TenantDenialKind.PermissionDenied);

        body.BytesRead.Should().BeLessOrEqualTo(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        var responseBytes = ((MemoryStream)context.Response.Body).ToArray();
        using var document = JsonDocument.Parse(responseBytes);
        var responses = document.RootElement;
        responses.ValueKind.Should().Be(JsonValueKind.Array);
        responses.GetArrayLength().Should().Be(TenantDenialResponseWriter.MaxAuthenticatedMcpBatchErrors + 1);
        var summary = responses[responses.GetArrayLength() - 1];
        summary.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        summary.GetProperty("error").GetProperty("message").GetString()
            .Should().Contain("or more additional batch items were refused");
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp batch")]
    public async Task TenantDenial_McpCompleteOversizedCountBatch_CapsErrorsWithExactOmittedCount()
    {
        const int itemCount = 200;
        var payload = Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat("{}", itemCount)) + "]");
        payload.Length.Should().BeLessThan(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        var context = CreateDirectMcpContext(new MemoryStream(payload));

        await TenantDenialResponseWriter.WriteAsync(context, TenantDenialKind.AuthenticationRequired);

        using var document = JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray());
        var responses = document.RootElement;
        responses.GetArrayLength().Should().Be(TenantDenialResponseWriter.MaxAnonymousMcpBatchErrors + 1);
        var expectedOmitted = itemCount - TenantDenialResponseWriter.MaxAnonymousMcpBatchErrors;
        var summaryMessage = responses[responses.GetArrayLength() - 1]
            .GetProperty("error").GetProperty("message").GetString();
        summaryMessage.Should().Contain($"{expectedOmitted} additional batch items were refused.");
        summaryMessage.Should().NotContain("or more");
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp")]
    public async Task IsTenantBoundMcpRequestAsync_OversizedPayload_ReadsBoundedPrefixAndFailsClosed()
    {
        var payload = Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"padding\":\""
            + new string('x', 32 * 1024) + "\"}");
        var body = new CountingRequestBody(payload);
        var context = CreateDirectMcpContext(body);

        var isTenantBound = await TenantDenialResponseWriter.IsTenantBoundMcpRequestAsync(context.Request);

        isTenantBound.Should().BeTrue();
        body.BytesRead.Should().BeLessOrEqualTo(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        body.Position.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /mcp")]
    public async Task TenantDenial_McpOversizedMalformedNonArray_WritesSingleJsonRpcErrorObject()
    {
        var payload = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",invalid:" + new string('x', 20 * 1024));
        payload.Length.Should().BeGreaterThan(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        var body = new CountingRequestBody(payload);
        var context = CreateDirectMcpContext(body);

        await TenantDenialResponseWriter.WriteAsync(context, TenantDenialKind.AuthenticationRequired);

        body.BytesRead.Should().BeLessOrEqualTo(TenantDenialResponseWriter.MaxMcpInspectionBytes);
        using var document = JsonDocument.Parse(((MemoryStream)context.Response.Body).ToArray());
        var root = document.RootElement;
        root.ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
        root.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
            .Should().Be("authentication_required");
    }

    private static DefaultHttpContext CreateDirectMcpContext(Stream body)
    {
        var context = new DefaultHttpContext { TraceIdentifier = CorrelationId };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/mcp";
        context.Request.Body = body;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class CountingRequestBody(byte[] payload) : MemoryStream(payload)
    {
        public int BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = base.Read(buffer.Span);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
    }

    private static void AssertNativeContract(
        RouteCase route,
        DenialCase denial,
        HttpResponseMessage response,
        string body)
    {
        switch (route.Name)
        {
            case "OGC API":
            case "Admin":
                {
                    response.StatusCode.Should().Be(denial.HttpStatus);
                    response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
                    using var document = JsonDocument.Parse(body);
                    var problem = document.RootElement;
                    problem.GetProperty("code").GetString().Should().Be(denial.Code);
                    problem.GetProperty("correlationId").GetString().Should().Be(CorrelationId);
                    break;
                }

            case "OData":
                {
                    response.StatusCode.Should().Be(denial.HttpStatus);
                    response.Headers.GetValues("OData-Version").Should().ContainSingle("4.01");
                    using var document = JsonDocument.Parse(body);
                    var error = document.RootElement.GetProperty("error");
                    error.GetProperty("code").GetString().Should().Be(denial.Code);
                    error.GetProperty("details").EnumerateArray().Should().Contain(detail =>
                        detail.GetProperty("code").GetString() == "CorrelationId"
                        && detail.GetProperty("message").GetString() == CorrelationId);
                    break;
                }

            case "GeoServices":
                {
                    response.StatusCode.Should().Be(HttpStatusCode.OK);
                    using var document = JsonDocument.Parse(body);
                    var error = document.RootElement.GetProperty("error");
                    error.GetProperty("code").GetInt32().Should().Be(
                        denial.HttpStatus == HttpStatusCode.Unauthorized ? 499 : 403);
                    var details = error.GetProperty("details").EnumerateArray()
                        .Select(value => value.GetString())
                        .ToArray();
                    details.Should().Contain($"Code: {denial.Code}");
                    details.Should().Contain($"CorrelationId: {CorrelationId}");
                    break;
                }

            case "WFS":
                {
                    response.StatusCode.Should().Be(denial.HttpStatus);
                    response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
                    body.Should().Contain($"exceptionCode=\"{denial.XmlCode}\"");
                    body.Should().Contain($"CorrelationId: {CorrelationId}");
                    break;
                }

            case "WMS alias":
                {
                    response.StatusCode.Should().Be(HttpStatusCode.OK);
                    response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
                    body.Should().Contain($"code=\"{denial.XmlCode}\"");
                    body.Should().Contain($"CorrelationId: {CorrelationId}");
                    break;
                }

            case "MCP JSON-RPC":
                {
                    response.StatusCode.Should().Be(HttpStatusCode.OK);
                    using var document = JsonDocument.Parse(body);
                    var root = document.RootElement;
                    root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
                    root.GetProperty("id").GetInt32().Should().Be(3904);
                    var error = root.GetProperty("error");
                    error.GetProperty("code").GetInt32().Should().Be(-32000);
                    error.GetProperty("data").GetProperty("code").GetString().Should().Be(denial.Code);
                    error.GetProperty("data").GetProperty("correlationId").GetString().Should().Be(CorrelationId);
                    break;
                }

            case "gRPC":
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                response.Content.Headers.ContentType?.MediaType.Should().Be("application/grpc");
                response.Headers.GetValues("grpc-status").Should().ContainSingle(
                    denial.HttpStatus == HttpStatusCode.Unauthorized ? "16" : "7");
                response.Headers.GetValues("honua-error-code").Should().ContainSingle(denial.Code);
                response.Headers.GetValues("correlation-id").Should().ContainSingle(CorrelationId);
                body.Should().BeEmpty();
                break;

            default:
                throw new InvalidOperationException($"Unknown route family {route.Name}.");
        }

        body.Should().NotBe("{\"error\":\"forbidden\",\"message\":\"Forbidden\"}");
    }

    private static async Task<WebApplication> CreateAppAsync(
        RouteCase route,
        DenialCase denial,
        StrongBox<int> handlerCalls)
    {
        StandardErrorResponseFormatter.ODataErrorFormatterOverride = ODataErrorFormatter.Format;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHonuaTenantContext(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{TenantContextOptions.SectionName}:{nameof(TenantContextOptions.Enabled)}"] = "true"
            })
            .Build());
        builder.Services.AddSingleton<ITenantCatalog>(new StubTenantCatalog(denial.TenantStatus));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.TraceIdentifier = CorrelationId;
            context.User = CreatePrincipal(denial);
            await next();
        });
        app.UseHonuaTenantContext();
        app.UseHonuaTenantStatusEnforcement();
        app.MapMethods(route.Path, [HttpMethods.Get, HttpMethods.Post], () =>
        {
            Interlocked.Increment(ref handlerCalls.Value);
            return Results.Text("handler-called");
        });

        await app.StartAsync();
        return app;
    }

    private static HttpRequestMessage CreateRequest(RouteCase route, DenialCase denial)
    {
        var request = new HttpRequestMessage(
            route.Name is "MCP JSON-RPC" or "gRPC" ? HttpMethod.Post : HttpMethod.Get,
            route.Path);

        if (denial.Name == "unauthorized override")
        {
            request.Headers.Add(TenantContextOptions.TenantHeaderName, "tenant-target");
        }

        if (route.Name == "MCP JSON-RPC")
        {
            request.Content = new StringContent(
                "{\"jsonrpc\":\"2.0\",\"id\":3904,\"method\":\"tools/call\",\"params\":{\"name\":\"honua_query_features\",\"arguments\":{}}}",
                Encoding.UTF8,
                "application/json");
        }
        else if (route.Name == "gRPC")
        {
            request.Version = HttpVersion.Version20;
            request.Content = new ByteArrayContent([]);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        }

        return request;
    }

    private static ClaimsPrincipal CreatePrincipal(DenialCase denial)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "matrix-user"),
        };

        if (denial.Name != "missing bearer tenant")
        {
            claims.Add(new Claim("tid", "tenant-home"));
        }

        var identity = new ClaimsIdentity(claims, "Bearer");
        CanonicalSecurityActor.StampFrameworkClaim(
            identity,
            CanonicalSecurityActor.AuthenticationSchemeClaim,
            "Bearer");
        return new ClaimsPrincipal(identity);
    }

    private static readonly RouteCase[] Routes =
    [
        new("OGC API", "/ogc/features/collections"),
        new("WFS", "/wfs"),
        new("WMS alias", "/ogc/services/example/wms"),
        new("OData", "/odata/Features"),
        new("GeoServices", "/rest/services/example/FeatureServer"),
        new("Admin", "/api/v1/admin/metadata/services"),
        new("MCP JSON-RPC", "/mcp"),
        new("gRPC", "/honua.v1.FeatureService/GetFeature"),
    ];

    private static readonly DenialCase[] Denials =
    [
        new("unauthorized override", "permission_denied", "AccessDenied", HttpStatusCode.Forbidden, null),
        new("missing bearer tenant", "authentication_required", "AuthenticationRequired", HttpStatusCode.Unauthorized, null),
        new("suspended tenant", "tenant_suspended", "TenantSuspended", HttpStatusCode.Forbidden, TenantStatus.Suspended),
        new("deleted tenant", "tenant_deleted", "TenantDeleted", HttpStatusCode.Forbidden, TenantStatus.Deleted),
    ];

    private sealed record RouteCase(string Name, string Path);

    private sealed record DenialCase(
        string Name,
        string Code,
        string XmlCode,
        HttpStatusCode HttpStatus,
        TenantStatus? TenantStatus);

    private sealed class StubTenantCatalog(TenantStatus? blockedStatus) : ITenantCatalog
    {
        private readonly ConcurrentDictionary<string, TenantRecord> _tenants = CreateTenants(blockedStatus);

        public Task<TenantRecord?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            _tenants.TryGetValue(tenantId, out var record);
            return Task.FromResult(record);
        }

        public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TenantRecord>>([.. _tenants.Values]);

        public Task<bool> TryAddAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
            => Task.FromResult(_tenants.TryAdd(tenant.TenantId, tenant));

        public Task<TenantRecord?> UpdateAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
        {
            _tenants[tenant.TenantId] = tenant;
            return Task.FromResult<TenantRecord?>(tenant);
        }

        private static ConcurrentDictionary<string, TenantRecord> CreateTenants(TenantStatus? status)
        {
            var tenants = new ConcurrentDictionary<string, TenantRecord>(StringComparer.OrdinalIgnoreCase);
            if (status.HasValue)
            {
                tenants["tenant-home"] = new TenantRecord
                {
                    TenantId = "tenant-home",
                    DisplayName = "Tenant home",
                    Status = status.Value,
                };
            }

            return tenants;
        }
    }
}
