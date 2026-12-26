// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataWave18AuditTests
{
    [Fact]
    public void MultipartBatchResponseWriter_StripsCrLfAndSkipsColonKeys()
    {
        var writer = new ODataMultipartBatchResponseWriter("4.01\r\nInjected: yes");
        var response = new ODataBatchResponse
        {
            Responses =
            [
                new ODataBatchResponseItem
                {
                    Id = "1\r\nX-Injected: true",
                    Status = 200,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Test"] = "ok\r\nEvil: 1",
                        ["Bad:Key"] = "ignored",
                    },
                    Body = new Dictionary<string, object?> { ["ok"] = true },
                }
            ]
        };

        var payload = writer.Write(response, "batch_123");

        payload.Should().NotContain("\r\nInjected: yes");
        payload.Should().NotContain("\r\nX-Injected: true");
        payload.Should().NotContain("\r\nEvil: 1");
        payload.Should().NotContain("Bad:Key");
    }

    [Fact]
    public async Task HandleBatchRequest_NullRequestsArray_Returns400InsteadOf500()
    {
        var (context, sut, provider) = CreateHandler("application/json", "{\"requests\": null}");
        using (provider)
        {
            var result = await sut.HandleBatchRequestAsync(context);
            await result.ExecuteAsync(context);
        }

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task HandleBatchRequest_MultipartContentIdWithControlChars_Returns400()
    {
        var body = string.Join("\r\n",
            "--batch_abc",
            "Content-Type: application/http",
            "Content-Transfer-Encoding: binary",
            "Content-ID: req1\u0001bad",
            "",
            "GET Features HTTP/1.1",
            "",
            "--batch_abc--",
            "");
        var (context, sut, provider) = CreateHandler("multipart/mixed; boundary=batch_abc", body);
        using (provider)
        {
            var result = await sut.HandleBatchRequestAsync(context);
            await result.ExecuteAsync(context);
        }

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task HandleBatchRequest_TooManyEmptyChangesets_Returns400()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 1001; i++)
        {
            sb.Append("--batch_abc\r\n");
            sb.Append("Content-Type: multipart/mixed; boundary=cs_empty\r\n\r\n");
            sb.Append("--cs_empty--\r\n");
        }
        sb.Append("--batch_abc--\r\n");

        var (context, sut, provider) = CreateHandler("multipart/mixed; boundary=batch_abc", sb.ToString());
        using (provider)
        {
            var result = await sut.HandleBatchRequestAsync(context);
            await result.ExecuteAsync(context);
        }

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public void CreateBatchRequestContext_DropsSpoofedHeadersAndKeepsAllowedHeaders()
    {
        var parent = new DefaultHttpContext();
        parent.Request.Scheme = "https";
        parent.Request.Host = new HostString("legit.example.com");
        parent.Request.Protocol = "HTTP/1.1";

        var item = new ODataBatchRequestItem
        {
            Id = "1",
            Method = "GET",
            Url = "Features",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Host"] = "evil.example.com",
                ["X-Forwarded-For"] = "127.0.0.1",
                ["Forwarded"] = "host=evil.example.com",
                ["Cookie"] = "session=hijack",
                ["Authorization"] = "Bearer forged",
                ["X-Honua-Tenant"] = "other-tenant",
                ["Accept"] = "application/json",
                ["Prefer"] = "odata.maxpagesize=5",
                ["OData-Version"] = "4.01",
            },
        };

        var method = typeof(ODataBatchHandler).GetMethod(
            "CreateBatchRequestContext",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull();

        var subContext = (DefaultHttpContext)method!.Invoke(null, [parent, item, CancellationToken.None])!;

        subContext.Request.Host.Value.Should().Be("legit.example.com");
        subContext.Request.Headers.ContainsKey("X-Forwarded-For").Should().BeFalse();
        subContext.Request.Headers.ContainsKey("Forwarded").Should().BeFalse();
        subContext.Request.Headers.ContainsKey("Cookie").Should().BeFalse();
        subContext.Request.Headers.ContainsKey("Authorization").Should().BeFalse();
        subContext.Request.Headers.ContainsKey("X-Honua-Tenant").Should().BeFalse();
        subContext.Request.Headers["Accept"].ToString().Should().Be("application/json");
        subContext.Request.Headers["Prefer"].ToString().Should().Be("odata.maxpagesize=5");
        subContext.Request.Headers["OData-Version"].ToString().Should().Be("4.01");
    }

    private static (DefaultHttpContext Context, ODataBatchOperationHandler Handler, ServiceProvider Provider) CreateHandler(
        string contentType,
        string body)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IOptions<ODataOptions>>(Options.Create(new ODataOptions()));
        var provider = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();

        var deps = new ODataBatchDependencies(
            Substitute.For<IFeatureReader>(),
            Substitute.For<IFeatureWriter>(),
            Substitute.For<IGeometryService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<ICrsRegistry>(),
            new EditLimits(),
            new ODataValidationService(
                new CommonQueryValidator(Options.Create(new LimitsOptions())),
                Options.Create(new ODataOptions())),
            new ETagService(),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()));

        return (context, new ODataBatchOperationHandler(deps, NullLogger<ODataBatchOperationHandler>.Instance), provider);
    }
}
