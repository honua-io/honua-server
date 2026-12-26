// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Caching;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SecurityHardeningMiddlewareTests
{
    [UnitTest]
    public async Task Limits_ReadOnlyMetadataPost_EnforcesConfiguredReadOnlyCeiling()
    {
        var limits = new LimitsOptions();
        var called = false;
        var middleware = new LimitsEnforcementMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));
        var context = CreatePostContext("/stac/search", "application/json", limits.Query.MaxReadOnlyPayloadSize + 1);
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(ReadOnlyRequestMetadata.Instance, new AllowAnonymousAttribute()),
            "stac-search"));

        await middleware.InvokeAsync(context);

        called.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    public async Task Limits_AnonymousNonEditPost_UsesReadOnlyCeiling()
    {
        var limits = new LimitsOptions();
        var called = false;
        var middleware = new LimitsEnforcementMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));
        var context = CreatePostContext("/wfs", "application/xml", limits.Query.MaxReadOnlyPayloadSize + 1);
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute()),
            "wfs"));

        await middleware.InvokeAsync(context);

        called.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    public async Task Limits_ApplyEditsPost_KeepsEditCeiling()
    {
        var limits = new LimitsOptions();
        var called = false;
        var middleware = new LimitsEnforcementMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));
        var context = CreatePostContext(
            "/rest/services/test/FeatureServer/0/applyEdits",
            "application/x-www-form-urlencoded",
            limits.Query.MaxReadOnlyPayloadSize + 1024);
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute()),
            "applyEdits"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
    }

    [UnitTest]
    public async Task InputValidation_MultipartWfsDeepFilterXml_Returns400()
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        var depth = RemoteXmlDocumentParser.DefaultMaxElementDepth + 20;
        var deepFilter = string.Concat(Enumerable.Repeat("<a>", depth)) +
                         "x" +
                         string.Concat(Enumerable.Repeat("</a>", depth));
        var context = CreateMultipartContext("/wfs", [("service", "WFS"), ("FILTER", deepFilter)]);
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AllowAnonymousAttribute()), "wfs"));

        await middleware.InvokeAsync(context);

        called.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task InputValidation_TruncatedMultipartForm_Returns400()
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        const string truncated = "--b9486\r\nContent-Disposition: form-data; name=\"refresh_token\"\r\n\r\nrefresh-tok";
        var bytes = Encoding.UTF8.GetBytes(truncated);
        var context = CreatePostContext("/oauth/token", "multipart/form-data; boundary=b9486", bytes.Length);
        context.Request.Body = new MemoryStream(bytes);
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AllowAnonymousAttribute()), "oauth-token"));

        await middleware.InvokeAsync(context);

        called.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task InputValidation_MultipartStreamingImportRoute_SkipsFormBuffering()
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        var context = CreateMultipartContext("/api/v1/admin/import/upload", [("table", "parcels")]);
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "import"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
        context.Features.Get<IFormFeature>()?.Form.Should().BeNull();
        context.Request.Body.Position.Should().Be(0);
    }

    [UnitTheory]
    [InlineData("/api/v1/admin/scenes/ingest/archive")]
    [InlineData("/api/v1/admin/scenes/ingest/model")]
    [InlineData("/api/v1/admin/scenes/ingest/citygml")]
    [InlineData("/api/v1/admin/scenes/ingest/pointcloud")]
    [InlineData("/api/v1/admin/geocoding/reference-data/import")]
    [InlineData("/api/v1/admin/forms/import")]
    [InlineData("/rest/services/test/FeatureServer/0/1/addAttachment")]
    public async Task InputValidation_AuthenticatedHandlerOwnedMultipartUpload_SkipsFormBuffering(string path)
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        var context = CreateMultipartContext(path, [("file", "payload")]);
        context.Request.Headers["X-API-Key"] = "test-admin-key";
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute()),
            "handler-upload"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
        context.Features.Get<IFormFeature>()?.Form.Should().BeNull();
        context.Request.Body.Position.Should().Be(0);
    }

    [UnitTest]
    public async Task InputValidation_MultipartEndpointAcceptingFormFile_SkipsFormBuffering()
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        var context = CreateMultipartContext("/api/v1/custom/upload", [("file", "payload")]);
        context.Request.Headers["X-API-Key"] = "test-admin-key";
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute(), new AcceptsFormFileMetadata()),
            "accepts-form-file"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
        context.Features.Get<IFormFeature>()?.Form.Should().BeNull();
        context.Request.Body.Position.Should().Be(0);
    }

    private sealed class AcceptsFormFileMetadata : IAcceptsMetadata
    {
        public IReadOnlyList<string> ContentTypes { get; } = ["multipart/form-data"];

        public Type? RequestType => typeof(IFormFile);

        public bool IsOptional => false;
    }

    [UnitTest]
    public async Task InputValidation_UnauthenticatedAuthorizedEndpointLargeForm_SkipsPreAuthBuffering()
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        var context = CreatePostContext("/api/v1/admin/items", "application/x-www-form-urlencoded", 2_000_000);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("a=b"));
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute()),
            "admin-items"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
        context.Features.Get<IFormFeature>()?.Form.Should().BeNull();
        context.Request.Body.Position.Should().Be(0);
    }

    public static IEnumerable<object[]> JunkCredentialHeaders()
    {
        yield return ["Authorization", "Bearer junk-token"];
        yield return ["X-API-Key", "junk-key"];
        yield return [PortalTokenAuthenticationHandler.GeoServicesAuthorizationHeader, "junk-token"];
    }

    [UnitTheory]
    [MemberData(nameof(JunkCredentialHeaders))]
    public async Task Limits_WfsPostWithJunkCredentialHeader_StillEnforcesReadOnlyCeiling(string headerName, string headerValue)
    {
        var limits = new LimitsOptions();
        var called = false;
        var middleware = new LimitsEnforcementMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));
        var context = CreatePostContext("/wfs", "application/xml", limits.Query.MaxReadOnlyPayloadSize + 1);
        context.Request.Headers[headerName] = headerValue;
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "wfs"));

        await middleware.InvokeAsync(context);

        called.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTheory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task Limits_GetAndDeleteWithOversizedBody_EnforcesReadOnlyCeiling(string method)
    {
        var limits = new LimitsOptions();
        var called = false;
        var middleware = new LimitsEnforcementMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));
        var context = CreatePostContext("/ogc/features/collections/roads/items", "application/x-www-form-urlencoded", limits.Query.MaxReadOnlyPayloadSize + 1);
        context.Request.Method = method;
        var bodyLimitFeature = new MutableBodyLimitFeature();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(bodyLimitFeature);

        await middleware.InvokeAsync(context);

        called.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        bodyLimitFeature.MaxRequestBodySize.Should().Be(limits.Query.MaxReadOnlyPayloadSize);
    }

    [UnitTheory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task InputValidation_GetAndDeleteFormContentType_DoesNotReadFormBody(string method)
    {
        var called = false;
        var middleware = CreateInputValidationMiddleware(() => called = true);
        var bytes = Encoding.UTF8.GetBytes("where=1%3D1--");
        var context = CreatePostContext("/rest/services/test/FeatureServer/0/query", "application/x-www-form-urlencoded", bytes.Length);
        context.Request.Method = method;
        context.Request.Body = new MemoryStream(bytes);
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AllowAnonymousAttribute()), "query"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
        context.Features.Get<IFormFeature>()?.Form.Should().BeNull();
        context.Request.Body.Position.Should().Be(0);
    }

    [UnitTheory]
    [InlineData("/ogc/features/collections/roads/items", StatusCodes.Status413PayloadTooLarge)]
    [InlineData("/geospatial.v1.FeatureService/ApplyEdits", StatusCodes.Status413PayloadTooLarge)]
    [InlineData("/geospatial.v1.ProcessService/SubmitJob", StatusCodes.Status413PayloadTooLarge)]
    [InlineData("/rest/services/roads/FeatureServer/0/applyEdits", StatusCodes.Status200OK)]
    public async Task LimitsAndClamp_HandlerAuthorizedRoute_AllowsAuthenticatedOverOneMibAndClampsAnonymous(string path, int refusalStatus)
    {
        var limits = new LimitsOptions();
        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute(), HandlerAuthorizedEndpointMetadata.Instance),
            "HandlerAuthorized");

        var limitsPassed = false;
        var limitsMiddleware = new LimitsEnforcementMiddleware(
            _ => { limitsPassed = true; return Task.CompletedTask; },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));

        var tokenContext = CreatePostContext(path, "application/geo+json", limits.Query.MaxReadOnlyPayloadSize + 4096);
        tokenContext.Request.QueryString = new QueryString("?token=valid-portal-token");
        tokenContext.SetEndpoint(endpoint);
        await limitsMiddleware.InvokeAsync(tokenContext);
        limitsPassed.Should().BeTrue();

        var clampPassedForAuth = false;
        var clampMiddleware = new AnonymousImportPayloadClampMiddleware(
            _ => { clampPassedForAuth = true; return Task.CompletedTask; },
            Options.Create(limits));
        tokenContext.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "user-1")], "PortalToken"));
        await clampMiddleware.InvokeAsync(tokenContext);
        clampPassedForAuth.Should().BeTrue();

        var clampPassedForAnon = false;
        var anonClamp = new AnonymousImportPayloadClampMiddleware(
            _ => { clampPassedForAnon = true; return Task.CompletedTask; },
            Options.Create(limits));
        var anonContext = CreatePostContext(path, "application/geo+json", limits.Query.MaxReadOnlyPayloadSize + 4096);
        anonContext.SetEndpoint(endpoint);
        await anonClamp.InvokeAsync(anonContext);
        clampPassedForAnon.Should().BeFalse();
        anonContext.Response.StatusCode.Should().Be(refusalStatus, "GeoServices reports its errors in a successful response");
    }

    [UnitTest]
    public async Task InputValidation_ChunkedFormOnAuthorizedRoute_ValidatesBothAuthenticatedAndUnauthenticated()
    {
        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute(), HandlerAuthorizedEndpointMetadata.Instance),
            "submitJob");
        var payload = Encoding.UTF8.GetBytes("where=1+UNION+SELECT+password+FROM+users");

        var anonCalled = false;
        var anonMiddleware = CreateInputValidationMiddleware(() => anonCalled = true);
        var anonContext = CreatePostContext("/ogc/processes/buffer/execution", "application/x-www-form-urlencoded", 0);
        anonContext.Request.ContentLength = null;
        anonContext.Request.Body = new MemoryStream(payload);
        anonContext.SetEndpoint(endpoint);

        await anonMiddleware.InvokeAsync(anonContext);

        anonCalled.Should().BeFalse();
        anonContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var authCalled = false;
        var authMiddleware = CreateInputValidationMiddleware(() => authCalled = true);
        var authContext = CreatePostContext("/ogc/processes/buffer/execution", "application/x-www-form-urlencoded", 0);
        authContext.Request.ContentLength = null;
        authContext.Request.Body = new MemoryStream(payload);
        authContext.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "operator")], "PortalToken"));
        authContext.SetEndpoint(endpoint);

        await authMiddleware.InvokeAsync(authContext);

        authCalled.Should().BeFalse();
        authContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task Limits_LinksRequestTimeoutIntoRequestAbortedAndRestoresOriginalToken()
    {
        var limits = new LimitsOptions
        {
            Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(50) },
        };
        using var originalCts = new CancellationTokenSource();
        CancellationToken observedDuringNext = default;
        var middleware = new LimitsEnforcementMiddleware(
            async ctx =>
            {
                observedDuringNext = ctx.RequestAborted;
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
            },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));

        var context = CreatePostContext("/stac/search", "application/json", 2);
        context.RequestAborted = originalCts.Token;

        await middleware.InvokeAsync(context);

        observedDuringNext.IsCancellationRequested.Should().BeTrue();
        context.RequestAborted.Should().Be(originalCts.Token);
        context.Response.StatusCode.Should().Be(StatusCodes.Status408RequestTimeout);
        context.Response.Body.Position = 0;
        using var bodyReader = new StreamReader(context.Response.Body, Encoding.UTF8);
        (await bodyReader.ReadToEndAsync()).Should().Contain("Request timeout");
    }

    [UnitTest]
    public async Task Limits_StreamedMultipartUpload_DoesNotCancelRequestAbortedOnRequestTimeout()
    {
        var limits = new LimitsOptions
        {
            Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(40) },
        };
        using var originalCts = new CancellationTokenSource();
        var completed = false;
        var middleware = new LimitsEnforcementMiddleware(
            async ctx =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(120), ctx.RequestAborted);
                completed = !ctx.RequestAborted.IsCancellationRequested;
            },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));

        var context = CreatePostContext("/api/v1/admin/import/preview", "multipart/form-data; boundary=abc", 128);
        context.RequestAborted = originalCts.Token;
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(StreamedUploadEndpointMetadata.Instance),
            "import-preview"));

        await middleware.InvokeAsync(context);

        completed.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task Limits_StreamedUploadWithUrlEncodedForm_StillCancelsRequestAbortedOnRequestTimeout()
    {
        var limits = new LimitsOptions
        {
            Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(40) },
        };
        CancellationToken observedDuringNext = default;
        var middleware = new LimitsEnforcementMiddleware(
            async ctx =>
            {
                observedDuringNext = ctx.RequestAborted;
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
            },
            NullLogger<LimitsEnforcementMiddleware>.Instance,
            Options.Create(limits));

        var context = CreatePostContext("/rest/services/test/FeatureServer/0/1/addAttachment", "application/x-www-form-urlencoded", 64);
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(StreamedUploadEndpointMetadata.Instance),
            "add-attachment"));

        await middleware.InvokeAsync(context);

        observedDuringNext.IsCancellationRequested.Should().BeTrue();
        context.Response.Body.Position = 0;
        using var bodyReader = new StreamReader(context.Response.Body, Encoding.UTF8);
        var responseBody = await bodyReader.ReadToEndAsync();
        responseBody.Should().Contain("408").And.Contain("Request timeout");
    }

    private sealed class MutableBodyLimitFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;

        public long? MaxRequestBodySize { get; set; }
    }

    private static InputValidationMiddleware CreateInputValidationMiddleware(Action onNext)
        => new(
            _ => { onNext(); return Task.CompletedTask; },
            NullLogger<InputValidationMiddleware>.Instance,
            Options.Create(new InputValidationOptions()),
            Options.Create(new LimitsOptions()));

    private static DefaultHttpContext CreatePostContext(string path, string contentType, long contentLength)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = contentType;
        context.Request.ContentLength = contentLength;
        context.Response.Body = new MemoryStream();
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        return context;
    }

    private static DefaultHttpContext CreateMultipartContext(string path, (string Name, string Value)[] fields)
    {
        const string boundary = "test-boundary-123";
        var body = new StringBuilder();
        foreach (var (name, value) in fields)
        {
            body.Append("--").Append(boundary).Append("\r\n");
            body.Append("Content-Disposition: form-data; name=\"").Append(name).Append("\"\r\n\r\n");
            body.Append(value).Append("\r\n");
        }

        body.Append("--").Append(boundary).Append("--\r\n");
        var bytes = Encoding.UTF8.GetBytes(body.ToString());
        var context = CreatePostContext(path, $"multipart/form-data; boundary={boundary}", bytes.Length);
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }
}
