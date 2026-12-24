// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Api.Styles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Styles;

public sealed class OgcStylesCaseAuthorizationTests
{
    [UnitTest]
    public async Task AuthorizeStyleAsync_CaseVariant_UsesTheOrdinalResourcePolicy()
    {
        var provider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "style-parcels",
                "Parcels",
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource(
                "style-parcels-lower",
                "parcels",
                accessPolicy: new AccessPolicy { AllowedRoles = ["gis-admin"] })
            .AddService("maps", "maps", protocols: [ServiceProtocols.OgcApiMaps])
            .AddPublication("pub-parcels", "maps", "style-parcels", serviceLocalId: "Parcels")
            .AddPublication("pub-parcels-lower", "maps", "style-parcels-lower", serviceLocalId: "parcels")
            .BuildProvider();
        var context = CreateViewerContext();

        var denied = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "style-parcels-lower", provider, CancellationToken.None);
        var allowed = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "style-parcels", provider, CancellationToken.None);
        var unmatched = await OgcStylesEndpoints.AuthorizeStyleAsync(context, "STYLE-PARCELS-LOWER", provider, CancellationToken.None);

        denied.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        allowed.Should().BeNull();
        unmatched.Should().BeNull();
    }

    [UnitTest]
    public void EncodeDiagnosticHeaderValue_ProducesHeaderSafeAscii()
    {
        OgcStylesEndpoints.EncodeDiagnosticHeaderValue("Warning (parcels): ok")
            .Should().Be("Warning (parcels): ok");

        var encoded = OgcStylesEndpoints.EncodeDiagnosticHeaderValue("Warning (par\u00e9cels\r\n100%\ud83d\uddfa): skipped");
        encoded.Should().Be("Warning (par%C3%A9cels 100%25%F0%9F%97%BA): skipped");
        encoded.All(static ch => ch is >= (char)0x20 and <= (char)0x7E).Should().BeTrue();
    }

    [UnitTest]
    public void FormatDiagnosticHeader_FewDiagnostics_ListsThemAll()
        => OgcStylesEndpoints.FormatDiagnosticHeader(["first", "second"]).Should().Be("first | second");

    [UnitTest]
    public void FormatDiagnosticHeader_MoreThanAHeaderCanCarry_StopsAndCountsTheRest()
    {
        var diagnostics = Enumerable.Range(0, 400)
            .Select(index => $"Warning (fill-color [layer-{index}]): Property 'fill-color' is a non-literal expression and was omitted from SLD output.")
            .ToArray();

        var parts = OgcStylesEndpoints.FormatDiagnosticHeader(diagnostics).Split(" | ");

        string.Join(" | ", parts).Length.Should().BeLessThan(5 * 1024);
        parts[0].Should().Be(diagnostics[0]);
        parts[^1].Should().Be($"{diagnostics.Length - (parts.Length - 1)} more diagnostics omitted");
    }

    private static DefaultHttpContext CreateViewerContext()
    {
        var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        return new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, "viewer")],
                "test"))
        };
    }
}
