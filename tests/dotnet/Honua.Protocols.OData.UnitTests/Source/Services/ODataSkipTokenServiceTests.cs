// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Protocols.OData.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Honua.Protocols.OData.Tests.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataSkipTokenServiceTests
{
    [Fact]
    public void ResolveSkipTokenDiscriminator_TenantAndAuthenticatedUser_ReturnsStableScopedValue()
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-a");
        using var services = new ServiceCollection()
            .AddSingleton(tenantContext)
            .BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "operator-1")],
                authenticationType: "test"))
        };

        var discriminator = ODataRequestValidation.ResolveSkipTokenDiscriminator(context);

        discriminator.Should().Be("tenant:tenant-a|subject:user:operator-1");
    }

    [Fact]
    public void TryDecode_SameQueryDifferentRequestDiscriminator_ReturnsFalse()
    {
        var token = ODataSkipTokenService.Encode(
            offset: 25,
            filter: "ObjectId gt 0",
            orderby: "ObjectId asc",
            requestDiscriminator: "tenant:alpha|subject:user:one");

        var decoded = ODataSkipTokenService.TryDecode(
            token,
            filter: "ObjectId gt 0",
            orderby: "ObjectId asc",
            requestDiscriminator: "tenant:alpha|subject:user:two",
            out _,
            out var error);

        decoded.Should().BeFalse();
        error.Should().Contain("tenant");
    }

    [Fact]
    public void TryDecode_SameQuerySameRequestDiscriminator_ReturnsOffset()
    {
        var token = ODataSkipTokenService.Encode(
            offset: 25,
            filter: "ObjectId gt 0",
            orderby: "ObjectId asc",
            requestDiscriminator: "tenant:alpha|subject:user:one");

        var decoded = ODataSkipTokenService.TryDecode(
            token,
            filter: "ObjectId gt 0",
            orderby: "ObjectId asc",
            requestDiscriminator: "tenant:alpha|subject:user:one",
            out var offset,
            out var error);

        decoded.Should().BeTrue(error);
        offset.Should().Be(25);
    }

    [Fact]
    public void DecodeKeyset_SameScope_ReturnsCursor()
    {
        var scope = new ODataSkipTokenScope("name ne null", "tenant:alpha|subject:user:one", Bbox: null);
        var token = ODataSkipTokenService.EncodeKeyset(1_000_123, scope);

        ODataSkipTokenService.IsKeysetToken(token).Should().BeTrue();
        ODataSkipTokenService.DecodeKeyset(token, scope).Should().Be(1_000_123);
    }

    [Fact]
    public void DecodeKeyset_DifferentFilter_ReturnsNull()
    {
        var token = ODataSkipTokenService.EncodeKeyset(
            42,
            new ODataSkipTokenScope("name ne null", "tenant:alpha|subject:user:one", Bbox: null));

        ODataSkipTokenService.DecodeKeyset(
            token,
            new ODataSkipTokenScope(Filter: null, "tenant:alpha|subject:user:one", Bbox: null)).Should().BeNull();
    }

    [Fact]
    public void TryDecode_FilterOrderByDelimiterCollision_ReturnsFalse()
    {
        var token = ODataSkipTokenService.Encode(
            offset: 25,
            filter: "a:b",
            orderby: "c",
            requestDiscriminator: "tenant:alpha|subject:user:one");

        var decoded = ODataSkipTokenService.TryDecode(
            token,
            filter: "a",
            orderby: "b:c",
            requestDiscriminator: "tenant:alpha|subject:user:one",
            out _,
            out var error);

        decoded.Should().BeFalse();
        error.Should().Contain("different filter");
    }

    [Fact]
    public void DecodeKeyset_FilterDiscriminatorDelimiterCollision_ReturnsNull()
    {
        var token = ODataSkipTokenService.EncodeKeyset(
            42,
            new ODataSkipTokenScope("a:", "b", Bbox: null));

        ODataSkipTokenService.DecodeKeyset(
            token,
            new ODataSkipTokenScope("a", ":b", Bbox: null)).Should().BeNull();
    }

    [Fact]
    public void IsKeysetToken_OffsetToken_ReturnsFalse()
    {
        var offsetToken = ODataSkipTokenService.Encode(25, filter: null, orderby: null, requestDiscriminator: "tenant:alpha");

        ODataSkipTokenService.IsKeysetToken(offsetToken).Should().BeFalse();
        ODataSkipTokenService.IsKeysetToken("10").Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "objectid gt 7")]
    [InlineData("name eq 'a' or name eq 'b'", "(name eq 'a' or name eq 'b') and objectid gt 7")]
    public void ApplyCursor_WithCursor_AppendsObjectIdPredicate(string? filter, string expected)
    {
        ODataKeysetPaging.ApplyCursor(filter, 7).Should().Be(expected);
    }
}
