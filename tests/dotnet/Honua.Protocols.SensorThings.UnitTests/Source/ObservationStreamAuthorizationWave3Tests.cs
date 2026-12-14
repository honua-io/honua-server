// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Protocols.SensorThings.Streaming;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.SensorThings.UnitTests;

[Protocol(TestProtocols.SensorThings)]
[Operation(Operations.Security)]
public sealed class ObservationStreamAuthorizationWave3Tests
{
    [UnitTheory]
    [InlineData("read:Svc/0")]
    [InlineData("write:Svc/0")]
    [InlineData("execute:Svc/0")]
    [InlineData("admin:approve")]
    public async Task AuthorizeStreamRead_ScopeGovernedApiKey_IsDenied403(string permission)
    {
        await using var services = CreateServices();
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "scoped-key"),
            new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole),
            CanonicalSecurityActor.CreateStampedClaim(AdminApiKeyPermission.PermissionClaimType, permission),
        ], AuthenticationExtensions.ApiKeyScheme);
        var context = CreateContext(services, new ClaimsPrincipal(identity));

        var denied = ObservationStreamEndpoints.AuthorizeStreamRead(context);

        denied.Should().NotBeNull();
        var statusResult = denied.Should().BeAssignableTo<IStatusCodeHttpResult>().Subject;
        statusResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var revalidated = await ObservationStreamEndpoints.ObservationStreamResourceAuthorization.Instance
            .IsAuthorizedAsync(context, CancellationToken.None);
        revalidated.Should().BeFalse();
    }

    [UnitTest]
    public async Task AuthorizeStreamRead_UnscopedReaderAndAdmin_AreAdmitted()
    {
        await using var services = CreateServices();

        var readerContext = CreateContext(services, new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "reader-1"),
            new Claim(ClaimTypes.Role, "reader"),
        ], PortalTokenAuthenticationExtensions.PortalTokenScheme)));

        ObservationStreamEndpoints.AuthorizeStreamRead(readerContext).Should().BeNull();
        (await ObservationStreamEndpoints.ObservationStreamResourceAuthorization.Instance
            .IsAuthorizedAsync(readerContext, CancellationToken.None)).Should().BeTrue();

        var adminContext = CreateContext(services, new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "admin"),
            new Claim(ClaimTypes.Role, "admin"),
        ], AuthenticationExtensions.ApiKeyScheme)));

        ObservationStreamEndpoints.AuthorizeStreamRead(adminContext).Should().BeNull();
        (await ObservationStreamEndpoints.ObservationStreamResourceAuthorization.Instance
            .IsAuthorizedAsync(adminContext, CancellationToken.None)).Should().BeTrue();
    }

    [UnitTest]
    public async Task MapSensorThingsStreamEndpoints_AttachesLiveStreamResourceAuthorizationMetadata()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.MapSensorThingsStreamEndpoints();

        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(static candidate =>
                string.Equals(candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName, "StaObservationStream", StringComparison.Ordinal));

        var resourceAuth = endpoint.Metadata.GetMetadata<ILiveStreamResourceAuthorization>();
        resourceAuth.Should().NotBeNull();
        resourceAuth.Should().BeSameAs(ObservationStreamEndpoints.ObservationStreamResourceAuthorization.Instance);
    }

    private static ServiceProvider CreateServices()
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("default");
        tenant.Source.Returns(TenantContextSource.Default);
        return new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(tenant)
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = false }))
            .BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services, ClaimsPrincipal user) =>
        new()
        {
            RequestServices = services,
            User = user,
        };
}
