// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.Validation;

public sealed class OutboundHttpUrlValidatorTests
{
    [UnitTest]
    public void ValidateConfiguration_WithNonHttpsScheme_ReturnsFailure()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration("http://example.com");

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("HTTPS");
    }

    [UnitTest]
    public void ValidateConfiguration_WithEmbeddedCredentials_ReturnsFailure()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration("https://user:pass@example.com");

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("credentials");
    }

    [UnitTest]
    public void ValidateConfiguration_WithLoopbackHostname_ReturnsFailure()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration("https://localhost:9090");

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("private");
    }

    [UnitTest]
    public void ValidateConfiguration_WithLiteralPrivateIp_ReturnsFailure()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration("https://10.0.0.1:9090");

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("private");
    }

    [UnitTest]
    public void ValidateConfiguration_WithHostnameResolvingToPrivateAddress_ReturnsFailure()
    {
        OutboundHttpUrlValidationResult result = OutboundHttpUrlValidator.ValidateConfiguration(
            "https://internal.example",
            host => [IPAddress.Parse("10.0.0.5")]);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("private");
    }

    [UnitTest]
    public void ValidateConfiguration_WithFailingResolver_FailsClosedAsResolutionUnavailable()
    {
        OutboundHttpUrlValidationResult result = OutboundHttpUrlValidator.ValidateConfiguration(
            "https://does-not-resolve.example",
            host => throw new System.Net.Sockets.SocketException());

        result.IsValid.Should().BeFalse("a host that cannot be vetted is still blocked");
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.HostResolutionUnavailable);
        result.IsHostResolutionUnavailable.Should().BeTrue();
        result.ErrorMessage.Should().Contain("resolution");
    }

    [UnitTest]
    public void ValidateConfiguration_WithMalformedHostname_ReturnsDisallowedAddress()
    {
        OutboundHttpUrlValidationResult result = OutboundHttpUrlValidator.ValidateConfiguration(
            "https://malformed.example",
            host => throw new ArgumentException("host name too long", nameof(host)));

        result.IsValid.Should().BeFalse();
        result.FailureReason.Should().Be(
            OutboundHttpUrlFailureReason.DisallowedAddress,
            "a malformed host name is a permanent property of the URL, not a resolver outage");
    }

    [UnitTest]
    public void ValidateConfiguration_WithEmptyResolverResult_ReturnsFailure()
    {
        OutboundHttpUrlValidationResult result = OutboundHttpUrlValidator.ValidateConfiguration(
            "https://no-records.example",
            host => System.Array.Empty<IPAddress>());

        result.IsValid.Should().BeFalse();
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.DisallowedAddress);
        result.ErrorMessage.Should().Contain("unresolvable");
    }

    [UnitTest]
    public async Task ValidateAsync_WithFailingResolver_FailsClosedAsResolutionUnavailable()
    {
        var result = await OutboundHttpUrlValidator.ValidateAsync(
            "https://does-not-resolve.example",
            (host, cancellationToken) => throw new System.Net.Sockets.SocketException());

        result.IsValid.Should().BeFalse("the destination is never contacted when it cannot be vetted");
        result.Uri.Should().BeNull();
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.HostResolutionUnavailable);
    }

    [UnitTest]
    public async Task ValidateAsync_WithHostnameResolvingToPrivateAddress_ReturnsDisallowedAddress()
    {
        var result = await OutboundHttpUrlValidator.ValidateAsync(
            "https://internal.example",
            (host, cancellationToken) => Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.5")]));

        result.IsValid.Should().BeFalse();
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.DisallowedAddress);
    }

    [UnitTest]
    public async Task ValidateAsync_WithHostnameResolvingToPublicAddress_ReturnsSuccess()
    {
        var result = await OutboundHttpUrlValidator.ValidateAsync(
            "https://public.example",
            (host, cancellationToken) => Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]));

        result.IsValid.Should().BeTrue();
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.None);
        result.Uri!.Host.Should().Be("public.example");
    }

    [UnitTest]
    public void OutboundHttpUrlValidationResult_LegacyThreeArgumentApi_StaysCompatibleAndNonRetryable()
    {
        // Honua.Core ships as a NuGet package: the three-argument constructor, the matching
        // Deconstruct, and the single-argument Failure factory must survive the classification
        // change so consumers do not break on an assembly-only upgrade.
        var result = new OutboundHttpUrlValidationResult(false, null, "must be a valid HTTPS URL.");
        var (isValid, uri, errorMessage) = result;

        isValid.Should().BeFalse();
        uri.Should().BeNull();
        errorMessage.Should().Be("must be a valid HTTPS URL.");

        var legacyFailure = OutboundHttpUrlValidationResult.Failure("must be a valid HTTPS URL.");

        legacyFailure.Should().Be(result, "the legacy factory still produces the unclassified shape");
        legacyFailure.FailureReason.Should().Be(OutboundHttpUrlFailureReason.None);
        legacyFailure.IsHostResolutionUnavailable.Should().BeFalse(
            "an unclassified failure must stay permanent rather than becoming retryable");
    }

    [UnitTest]
    public void ValidateConfiguration_WithHostnameResolvingToPublicAddress_ReturnsSuccess()
    {
        OutboundHttpUrlValidationResult result = OutboundHttpUrlValidator.ValidateConfiguration(
            "https://public.example",
            host => [IPAddress.Parse("8.8.8.8")]);

        result.IsValid.Should().BeTrue();
        result.Uri.Should().NotBeNull();
        result.Uri!.Host.Should().Be("public.example");
    }

    [UnitTest]
    public void ValidateConfiguration_WhenAnyResolvedAddressIsPrivate_ReturnsFailure()
    {
        OutboundHttpUrlValidationResult result = OutboundHttpUrlValidator.ValidateConfiguration(
            "https://mixed.example",
            host => [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.5")]);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("private");
    }

    [UnitTest]
    public void ValidateConfiguration_WithLoopback_AllowPrivateNetworks_ReturnsSuccess()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration(
            "http://localhost:9090",
            allowPrivateNetworks: true);

        result.IsValid.Should().BeTrue("the explicit private-network opt-in permits a loopback on-prem endpoint");
        result.Uri.Should().NotBeNull();
    }

    [UnitTest]
    public void ValidateConfiguration_WithLiteralPrivateIp_AllowPrivateNetworks_ReturnsSuccess()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration(
            "http://10.0.0.1:9090",
            allowPrivateNetworks: true);

        result.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void ValidateConfiguration_WithHttpScheme_WithoutOptIn_StillRejected()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration("http://prometheus.internal:9090");

        result.IsValid.Should().BeFalse("http is only allowed under the private-network opt-in");
        result.ErrorMessage.Should().Contain("HTTPS");
    }

    [UnitTest]
    public void ValidateConfiguration_WithEmbeddedCredentials_AllowPrivateNetworks_StillRejected()
    {
        var result = OutboundHttpUrlValidator.ValidateConfiguration(
            "http://user:pass@10.0.0.1:9090",
            allowPrivateNetworks: true);

        result.IsValid.Should().BeFalse("embedded credentials are rejected regardless of the network opt-in");
        result.ErrorMessage.Should().Contain("credentials");
    }

    [UnitTest]
    public async Task ValidateAsync_WithPrivateAddress_AllowPrivateNetworks_ReturnsSuccess()
    {
        var result = await OutboundHttpUrlValidator.ValidateAsync(
            "http://192.168.1.10:9090",
            allowPrivateNetworks: true);

        result.IsValid.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("100::1")]
    [InlineData("2001::1")]
    [InlineData("2001:10::1")]
    [InlineData("192.88.99.1")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("64:ff9b:1:a9fe:a9fe::0101:0101")]
    [InlineData("64:ff9b::169.254.169.254")]
    public void IsPrivateOrReservedAddress_WithRfc6890ReservedPrefixes_ReturnsTrue(string literal)
    {
        OutboundHttpUrlValidator.IsPrivateOrReservedAddress(IPAddress.Parse(literal)).Should().BeTrue();
    }

    [UnitTest]
    public void Nat64WellKnownPrefixWithPublicIpv4_IsAllowed_WhileLocalUsePrefixReturnsNoEmbeddedIpv4()
    {
        OutboundHttpUrlValidator.IsPrivateOrReservedAddress(IPAddress.Parse("64:ff9b::93.184.216.34")).Should().BeFalse();
        OutboundHttpUrlValidator.GetEmbeddedIpv4OrNull(IPAddress.Parse("64:ff9b:1:a9fe:a9fe::0101:0101")).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1")]
    [InlineData("::ffff:0:127.0.0.1", "127.0.0.1")]
    [InlineData("::127.0.0.1", "127.0.0.1")]
    [InlineData("64:ff9b::169.254.169.254", "169.254.169.254")]
    [InlineData("2002:7f00:1::1", "127.0.0.1")]
    public void GetEmbeddedIpv4OrNull_WithTransitionIpv6_ExtractsEmbeddedAddress(string literal, string expectedIpv4)
    {
        OutboundHttpUrlValidator.GetEmbeddedIpv4OrNull(IPAddress.Parse(literal))
            .Should().Be(IPAddress.Parse(expectedIpv4));
    }

    [UnitTheory]
    [InlineData("64:ff9b:1::7f:100:0")]
    [InlineData("64:ff9b:1::a:100:0")]
    [InlineData("64:ff9b:1:a9fe:a9:fe00:101:101")]
    [InlineData("64:ff9b:1:7f:0:100:101:101")]
    [InlineData("64:ff9b:1::8.8.8.8")]
    [InlineData("64:ff9b:0:1::8.8.8.8")]
    [InlineData("5f00::1")]
    [InlineData("3fff::1")]
    [InlineData("3fff:fff:ffff::1")]
    [InlineData("fe00::1")]
    [InlineData("::1:8.8.8.8")]
    [InlineData("4000::1")]
    public void IsPrivateOrReservedAddress_WithNonGlobalOrLocalNat64Ipv6_ReturnsTrue(string literal)
    {
        OutboundHttpUrlValidator.IsPrivateOrReservedAddress(IPAddress.Parse(literal)).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("64:ff9b:1::7f:100:0")]
    [InlineData("64:ff9b:1::8.8.8.8")]
    [InlineData("64:ff9b:0:1::8.8.8.8")]
    public void GetEmbeddedIpv4OrNull_WithNonWellKnownNat64Prefix_ReturnsNull(string literal)
    {
        OutboundHttpUrlValidator.GetEmbeddedIpv4OrNull(IPAddress.Parse(literal)).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("https://[64:ff9b:1::7f:100:0]/")]
    [InlineData("https://[64:ff9b:1:a9fe:a9:fe00:101:101]/")]
    [InlineData("https://[3fff::1]/")]
    [InlineData("https://[5f00::1]/")]
    public async Task ValidateAsync_WithDisallowedIpv6Literal_ReturnsDisallowedAddress(string url)
    {
        var result = await OutboundHttpUrlValidator.ValidateAsync(url);

        result.IsValid.Should().BeFalse();
        result.FailureReason.Should().Be(OutboundHttpUrlFailureReason.DisallowedAddress);
    }

    [UnitTheory]
    [InlineData("3fff:1000::1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("64:ff9b::8.8.8.8")]
    public void IsPrivateOrReservedAddress_WithPublicGlobalOrWellKnownNat64PublicIpv6_ReturnsFalse(string literal)
    {
        OutboundHttpUrlValidator.IsPrivateOrReservedAddress(IPAddress.Parse(literal)).Should().BeFalse();
    }
}
