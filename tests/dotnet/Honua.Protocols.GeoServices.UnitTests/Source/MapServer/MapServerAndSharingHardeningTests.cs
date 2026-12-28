// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Protocols.GeoServices.Sharing;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.Source.MapServer;

public sealed class MapServerAndSharingHardeningTests
{
    [UnitTest]
    public void ResolveEffectiveTimeParameters_OpenEndedStart_EmitsTrailingComma()
    {
        var request = new EffectiveTimeRequest
        {
            GlobalTime = "1700000000000,null",
            Target = new LayerTimeTarget(0, 0),
            LayerTimeOptions = new Dictionary<int, LayerTimeOptions>()
        };

        var resolution = GeoServicesLayerTimeResolver.ResolveEffectiveTimeParameters(request);

        resolution.IsValid.Should().BeTrue();
        resolution.EffectiveTime.Should().Be("1700000000000,");
    }

    [UnitTest]
    public void ResolveEffectiveTimeParameters_CumulativeWithNullBounds_ReturnsNullEffectiveTime()
    {
        var request = new EffectiveTimeRequest
        {
            GlobalTime = "null,null",
            Target = new LayerTimeTarget(0, 0),
            LayerTimeOptions = new Dictionary<int, LayerTimeOptions>
            {
                [0] = new LayerTimeOptions { TimeDataCumulative = true }
            }
        };

        var resolution = GeoServicesLayerTimeResolver.ResolveEffectiveTimeParameters(request);

        resolution.IsValid.Should().BeTrue();
        resolution.EffectiveTime.Should().BeNull();
    }

    [UnitTest]
    public async Task TryReadMapServerRequestValuesAsync_ChunkedJsonPost_ReadsBody()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = null;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"f":"json","time":"1700000000000,"}"""));

        var (values, error) = await MapServerEndpoints.TryReadMapServerRequestValuesAsync(context);

        error.Should().BeNull();
        values.Should().NotBeNull();
        values!["f"].ToString().Should().Be("json");
        values["time"].ToString().Should().Be("1700000000000,");
    }

    [UnitTest]
    public async Task EnforcePortalOAuth2GateAsync_HttpWhenRequireHttps_ReturnsForbidden()
    {
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement(SharingRestEndpoints.EntitlementKey).Returns(
            new LicenseEntitlementDecision(
                SharingRestEndpoints.EntitlementKey,
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                HonuaEdition.Enterprise,
                string.Empty));

        var context = BuildOAuthContext("http", licensing);
        var nextCalled = false;

        var result = await SharingOAuth2Endpoints.EnforcePortalOAuth2GateAsync(
            new DefaultEndpointFilterInvocationContext(context),
            _ =>
            {
                nextCalled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });

        nextCalled.Should().BeFalse();
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task EnforcePortalOAuth2GateAsync_MissingEntitlement_RejectsRequest()
    {
        var licensing = Substitute.For<ILicenseEntitlementService>();
        licensing.CheckEntitlement(SharingRestEndpoints.EntitlementKey).Returns(
            new LicenseEntitlementDecision(
                SharingRestEndpoints.EntitlementKey,
                IsActive: false,
                HonuaEdition.Community,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                "Upgrade required."));

        var context = BuildOAuthContext("https", licensing);
        var nextCalled = false;

        var result = await SharingOAuth2Endpoints.EnforcePortalOAuth2GateAsync(
            new DefaultEndpointFilterInvocationContext(context),
            _ =>
            {
                nextCalled = true;
                return ValueTask.FromResult<object?>(Results.Ok());
            });

        nextCalled.Should().BeFalse();
        result.Should().NotBeNull();
    }

    private static DefaultHttpContext BuildOAuthContext(
        string scheme,
        ILicenseEntitlementService licensing)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new PortalTokenAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = true
        }));
        services.AddSingleton<ILogger<SharingRestLog>>(NullLogger<SharingRestLog>.Instance);
        services.AddSingleton(licensing);

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Request.Scheme = scheme;
        return context;
    }
}
