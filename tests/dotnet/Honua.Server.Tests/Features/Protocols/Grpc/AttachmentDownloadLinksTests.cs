// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.Query)]
public sealed class AttachmentDownloadLinksTests
{
    private static readonly AttachmentDownloadTarget Target = new()
    {
        LayerId = 7,
        FeatureId = 42,
        AttachmentId = 23,
        StoragePath = "attachments/7/42/photo.jpg"
    };

    private readonly AttachmentDownloadLinks _links = new(new EphemeralDataProtectionProvider());

    [UnitTest]
    public void IssuedToken_ReadsBackItsTarget()
    {
        var token = _links.Issue(Target, DateTimeOffset.UtcNow.AddMinutes(5));

        _links.Read(token).Should().Be(Target);
        token.Should().NotContain("photo");
    }

    [UnitTest]
    public void ExpiredToken_IsRefused()
    {
        var token = _links.Issue(Target, DateTimeOffset.UtcNow.AddSeconds(-1));

        _links.Read(token).Should().BeNull();
    }

    [UnitTest]
    public void TokenFromAnotherKeyRingOrAlteredOrMalformed_IsRefused()
    {
        var token = _links.Issue(Target, DateTimeOffset.UtcNow.AddMinutes(5));
        var other = new AttachmentDownloadLinks(new EphemeralDataProtectionProvider());
        var altered = token[..5] + (token[5] == 'A' ? 'B' : 'A') + token[6..];

        other.Read(token).Should().BeNull();
        _links.Read(altered).Should().BeNull();
        _links.Read("not-a-token").Should().BeNull();
    }

    [UnitTest]
    public void CreateUrl_HttpsRequestNeverGetsPlainHttpLink()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);

        _links.CreateUrl(Request("https", "https://maps.example.test/"), Target, expires)
            .Should().StartWith("https://maps.example.test/api/v1/attachments/downloads/");
        _links.CreateUrl(Request("http", "http://localhost:8080"), Target, expires)
            .Should().StartWith("http://localhost:8080/api/v1/attachments/downloads/");
        _links.CreateUrl(Request("https", "http://maps.example.test"), Target, expires).Should().BeNull();
    }

    [UnitTest]
    public void CreateUrl_WithoutConfiguredBaseUrl_UsesTheOriginTheCallerCalled()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);

        _links.CreateUrl(Request("http", null), Target, expires)
            .Should().StartWith("http://maps.example.test:8080/api/v1/attachments/downloads/");
        _links.CreateUrl(Request("https", null), Target, expires)
            .Should().StartWith("https://maps.example.test:8080/api/v1/attachments/downloads/");
    }

    [UnitTest]
    public void IssuedToken_PreservesTenantIdAndSchemaNameWithSpecialCharactersAndRejectsLegacyFormat()
    {
        var scoped = Target with
        {
            TenantId = "acme:prod@example",
            SchemaName = "tenant_acme",
            StoragePath = "attachments/7/42/photo:v1\nline.jpg",
        };

        var token = _links.Issue(scoped, DateTimeOffset.UtcNow.AddMinutes(5));

        _links.Read(token).Should().Be(scoped);
        AttachmentDownloadTarget.Decode("7\n42\n23\nattachments/7/42/photo.jpg").Should().BeNull();
    }

    [UnitTest]
    public void CreateUrl_CapturesRequestTenantAndSchemaOntoSignedToken()
    {
        var context = Request(new UrlRequestOptions { Scheme = "https", PublicBaseUrl = "https://maps.example.test", TenantId = "tenant-a", SchemaName = "tenant_a" });
        var url = _links.CreateUrl(context, Target, DateTimeOffset.UtcNow.AddMinutes(5));

        url.Should().NotBeNull();
        var token = url![(url.IndexOf(AttachmentDownloadLinks.RoutePrefix, StringComparison.Ordinal) + AttachmentDownloadLinks.RoutePrefix.Length)..];
        var decoded = _links.Read(token);

        decoded.Should().NotBeNull();
        decoded!.TenantId.Should().Be("tenant-a");
        decoded.SchemaName.Should().Be("tenant_a");
    }

    [UnitTest]
    public async Task HandleDownload_AnonymousRedeemOfSchemaRoutedToken_PinsAndRestoresSchemaContext()
    {
        var scoped = Target with { TenantId = "tenant-a", SchemaName = "tenant_a" };
        var token = _links.Issue(scoped, DateTimeOffset.UtcNow.AddMinutes(5));
        var schemaContext = new SchemaContext { CurrentSchema = "public" };
        string? observedSchemaDuringDownload = null;
        var store = CreateStubAttachmentStore(scoped, () => observedSchemaDuringDownload = schemaContext.CurrentSchema);

        var context = BuildRedeemContext(new RedeemContextOptions
        {
            Store = store,
            SchemaContext = schemaContext,
            RequestTenantId = "public",
            RequestTenantSource = TenantContextSource.Default,
            ResolvedSchemaForTenant = ("tenant-a", "tenant_a"),
        });

        var result = await AttachmentDownloadEndpoints.HandleDownload(token, context);

        result.Should().NotBeAssignableTo<IStatusCodeHttpResult>();
        observedSchemaDuringDownload.Should().Be("tenant_a");
        schemaContext.CurrentSchema.Should().Be("public");
        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        context.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");
    }

    [UnitTest]
    public async Task HandleDownload_ConflictingRequestTenantOrMissingBinding_Returns404WithoutDownloading()
    {
        var scoped = Target with { TenantId = "tenant-a", SchemaName = "tenant_a" };
        var scopedToken = _links.Issue(scoped, DateTimeOffset.UtcNow.AddMinutes(5));
        var unboundToken = _links.Issue(Target, DateTimeOffset.UtcNow.AddMinutes(5));
        var store = Substitute.For<IAttachmentStore>();

        AssertNotFound(await AttachmentDownloadEndpoints.HandleDownload(scopedToken, BuildRedeemContext(new RedeemContextOptions
        { Store = store, SchemaContext = new(), RequestTenantId = "tenant-b", RequestTenantSource = TenantContextSource.Claim, ResolvedSchemaForTenant = ("tenant-a", "tenant_a") })));
        AssertNotFound(await AttachmentDownloadEndpoints.HandleDownload(scopedToken, BuildRedeemContext(new RedeemContextOptions
        { Store = store, SchemaContext = new(), RequestTenantId = "public", RequestTenantSource = TenantContextSource.Default, ResolvedSchemaForTenant = ("tenant-a", "tenant_a"), TenantHeader = "tenant-b" })));
        AssertNotFound(await AttachmentDownloadEndpoints.HandleDownload(unboundToken, BuildRedeemContext(new RedeemContextOptions
        { Store = store, SchemaContext = new(), RequestTenantId = "public", RequestTenantSource = TenantContextSource.Default, ResolvedSchemaForTenant = ("tenant-a", "tenant_a") })));
        AssertNotFound(await AttachmentDownloadEndpoints.HandleDownload(scopedToken, BuildRedeemContext(new RedeemContextOptions
        { Store = store, SchemaContext = new(), RequestTenantId = "public", RequestTenantSource = TenantContextSource.Default, ResolvedSchemaForTenant = ("tenant-a", "tenant_a_v2") })));

        await store.DidNotReceiveWithAnyArgs().DownloadAsync(default, default, default, default);
    }

    private static void AssertNotFound(IResult result)
        => result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);

    private static IAttachmentStore CreateStubAttachmentStore(AttachmentDownloadTarget target, Action onDownload)
    {
        var store = Substitute.For<IAttachmentStore>();
        store.DownloadAsync(target.LayerId, target.FeatureId, target.AttachmentId, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                onDownload();
                var attachment = Attachment.Create(
                    target.AttachmentId, target.FeatureId, target.LayerId,
                    "photo.jpg", "image/jpeg", 4, DateTime.UtcNow, target.StoragePath);
                return Task.FromResult<AttachmentContent?>(AttachmentContent.Create(
                    attachment, new MemoryStream(Encoding.UTF8.GetBytes("data"), writable: false)));
            });
        return store;
    }

    private sealed class RedeemContextOptions
    {
        public required IAttachmentStore Store { get; init; }
        public required SchemaContext SchemaContext { get; init; }
        public string? RequestTenantId { get; init; }
        public TenantContextSource RequestTenantSource { get; init; }
        public bool MultiTenancyEnabled { get; init; } = true;
        public bool SchemaRoutingEnabled { get; init; } = true;
        public (string TenantId, string SchemaName) ResolvedSchemaForTenant { get; init; }
        public string? TenantHeader { get; init; }
    }

    private sealed class UrlRequestOptions
    {
        public required string Scheme { get; init; }
        public string? PublicBaseUrl { get; init; }
        public string? TenantId { get; init; }
        public string? SchemaName { get; init; }
    }

    private DefaultHttpContext BuildRedeemContext(RedeemContextOptions opt)
    {
        var tenantContext = new RequestTenantContext();
        tenantContext.Set(opt.RequestTenantId, opt.RequestTenantSource);
        var resolver = Substitute.For<ITenantSchemaResolver>();
        resolver.TryResolveSchema(opt.ResolvedSchemaForTenant.TenantId, out Arg.Any<string>())
            .Returns(call => { call[1] = opt.ResolvedSchemaForTenant.SchemaName; return true; });

        var services = new ServiceCollection()
            .AddSingleton(_links).AddSingleton(opt.Store).AddSingleton(opt.SchemaContext)
            .AddSingleton<ISchemaContext>(opt.SchemaContext).AddSingleton<ITenantContext>(tenantContext)
            .AddSingleton(resolver)
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = opt.MultiTenancyEnabled }))
            .AddSingleton(Options.Create(new TenantSchemaOptions { Enabled = opt.SchemaRoutingEnabled }))
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };
        if (opt.TenantHeader is not null)
        {
            context.Request.Headers[TenantContextOptions.TenantHeaderName] = opt.TenantHeader;
        }

        return context;
    }

    private static DefaultHttpContext Request(string scheme, string? publicBaseUrl)
        => Request(new UrlRequestOptions { Scheme = scheme, PublicBaseUrl = publicBaseUrl });

    private static DefaultHttpContext Request(UrlRequestOptions opt)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Public:BaseUrl"] = opt.PublicBaseUrl })
            .Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        if (opt.TenantId is not null)
        {
            var tenantContext = new RequestTenantContext();
            tenantContext.Set(opt.TenantId, TenantContextSource.Claim);
            services.AddSingleton<ITenantContext>(tenantContext);
        }

        if (opt.SchemaName is not null)
        {
            var schemaContext = Substitute.For<ISchemaContext>();
            schemaContext.CurrentSchema.Returns(opt.SchemaName);
            services.AddSingleton(schemaContext);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), User = new ClaimsPrincipal(new ClaimsIdentity()) };
        context.Request.Scheme = opt.Scheme;
        context.Request.Host = new HostString("maps.example.test", 8080);
        return context;
    }
}
