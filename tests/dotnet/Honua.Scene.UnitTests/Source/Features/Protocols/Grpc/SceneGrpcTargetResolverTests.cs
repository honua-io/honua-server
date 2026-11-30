// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class SceneGrpcTargetResolverTests
{
    [UnitTest]
    public void ResolveTargets_WithNativeAndWebTargets_ReturnsBothNormalized()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Public:Grpc:TargetUri"] = "https://GRPC.Maps.Example.Test",
            ["Public:Grpc:WebTargetUri"] = "https://web.maps.example.test:8443/",
        });

        var targets = SceneGrpcTargetResolver.ResolveTargets(config);

        targets.Should().HaveCount(2);
        targets[0].TargetUri.Should().Be("https://grpc.maps.example.test:443");
        targets[0].Authority.Should().Be("grpc.maps.example.test:443");
        targets[0].TransportProfile.Should().Be(Proto.SceneGrpcTransportProfile.Grpc);
        targets[0].TlsRequired.Should().BeTrue();
        targets[0].MediaType.Should().Be("application/grpc");

        targets[1].TargetUri.Should().Be("https://web.maps.example.test:8443");
        targets[1].Authority.Should().Be("web.maps.example.test:8443");
        targets[1].TransportProfile.Should().Be(Proto.SceneGrpcTransportProfile.GrpcWeb);
        targets[1].TlsRequired.Should().BeTrue();
        targets[1].MediaType.Should().Be("application/grpc-web");
    }

    [UnitTest]
    public void ResolveTargets_WithExplicitGrpcWebPrimaryProfile_DeduplicatesDuplicateWebTarget()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Public:Grpc:TargetUri"] = "https://web.maps.example.test:8443",
            ["Public:Grpc:TransportProfile"] = "grpc-web",
            ["Public:Grpc:WebTargetUri"] = "https://web.maps.example.test:8443",
        });

        var targets = SceneGrpcTargetResolver.ResolveTargets(config);

        targets.Should().ContainSingle();
        targets[0].TransportProfile.Should().Be(Proto.SceneGrpcTransportProfile.GrpcWeb);
    }

    [UnitTest]
    public void ResolveTargets_WhenUnconfigured_FailsClosedWithEmptyList()
    {
        var targets = SceneGrpcTargetResolver.ResolveTargets(BuildConfig(new Dictionary<string, string?>()));

        targets.Should().BeEmpty();
    }

    [UnitTest]
    public void ResolveTargetOrNull_WithPlaintextPublicPort_AllowsNonTls()
    {
        var target = SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = "http://grpc.maps.example.test:8081",
            RawProfile = "grpc",
            ExplicitTls = false,
        });

        target.Should().NotBeNull();
        target!.TargetUri.Should().Be("http://grpc.maps.example.test:8081");
        target.Authority.Should().Be("grpc.maps.example.test:8081");
        target.TlsRequired.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("grpc.maps.example.test:443")]
    [InlineData("/geospatial.v1.TileService")]
    [InlineData("dns:///grpc.maps.example.test:443")]
    [InlineData("ftp://grpc.maps.example.test:21")]
    [InlineData("https://user:pass@grpc.maps.example.test:443")]
    [InlineData("https://token@grpc.maps.example.test:443")]
    [InlineData("https://grpc.maps.example.test:443?token=secret")]
    [InlineData("https://grpc.maps.example.test:443#fragment")]
    [InlineData("https://grpc.maps.example.test:443/prefix")]
    [InlineData("https://grpc.maps.example.test:80")]
    [InlineData("http://grpc.maps.example.test:443")]
    public void ResolveTargetOrNull_WithMalformedOrUnsafeUri_FailsClosed(string rawUri)
    {
        var target = SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = rawUri,
            RawProfile = "grpc",
        });

        target.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("https://0.0.0.0:443")]
    [InlineData("https://[::]:443")]
    [InlineData("https://127.0.0.1:8081")]
    [InlineData("https://[::1]:8081")]
    [InlineData("https://localhost:8443")]
    [InlineData("https://api.localhost:8443")]
    [InlineData("https://honua-server:8081")]
    [InlineData("https://10.0.0.5:443")]
    [InlineData("https://172.16.0.1:443")]
    [InlineData("https://192.168.1.10:443")]
    [InlineData("https://100.64.0.1:443")]
    [InlineData("https://169.254.169.254:443")]
    [InlineData("https://[fe80::1]:443")]
    [InlineData("https://[fc00::1]:443")]
    [InlineData("https://[::ffff:127.0.0.1]:443")]
    [InlineData("https://[::ffff:10.0.0.1]:443")]
    [InlineData("https://[::ffff:93.184.216.34]:443")]
    [InlineData("https://[::ffff:0:127.0.0.1]:443")]
    [InlineData("https://[::127.0.0.1]:443")]
    [InlineData("https://[::10.0.0.1]:443")]
    [InlineData("https://[64:ff9b::127.0.0.1]:443")]
    [InlineData("https://[64:ff9b::169.254.169.254]:443")]
    [InlineData("https://[64:ff9b:1::1]:443")]
    [InlineData("https://[2002:7f00:1::1]:443")]
    [InlineData("https://[2002:a9fe:a9fe::1]:443")]
    [InlineData("https://[100::1]:443")]
    [InlineData("https://[2001:db8::1]:443")]
    [InlineData("https://[2001::1]:443")]
    [InlineData("https://scene.internal:443")]
    [InlineData("https://scene.local:443")]
    [InlineData("https://scene.default.svc.cluster.local:443")]
    public void ResolveTargetOrNull_WithInternalOrBindAddress_FailsClosed(string rawUri)
    {
        var target = SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = rawUri,
            RawProfile = "grpc",
        });

        target.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("https://[2606:4700:4700::1111]:443")]
    [InlineData("https://93.184.216.34:443")]
    public void ResolveTargetOrNull_WithGloballyRoutableIpLiteral_Succeeds(string rawUri)
    {
        var target = SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = rawUri,
            RawProfile = "grpc",
        });

        target.Should().NotBeNull();
    }

    [UnitTest]
    public void ResolveTargetOrNull_WithInconsistentExplicitTlsOrProfile_FailsClosed()
    {
        SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = "http://grpc.maps.example.test:8081",
            RawProfile = "grpc",
            ExplicitTls = true,
        }).Should().BeNull();

        SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = "https://grpc.maps.example.test:443",
            RawProfile = "grpc",
            ExplicitTls = false,
        }).Should().BeNull();

        SceneGrpcTargetResolver.ResolveTargetOrNull(new GrpcTargetCandidate
        {
            RawUri = "https://grpc.maps.example.test:443",
            RawProfile = "http3",
            ExplicitTls = true,
        }).Should().BeNull();
    }

    [UnitTest]
    public void ResolveSafeHttpBaseUrl_IgnoresUntrustedHostAndRejectsUserInfo()
    {
        var unsafeConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["Public:BaseUrl"] = "https://user:pass@maps.example.test",
        });

        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(unsafeConfig).BuildServiceProvider(),
        };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("evil.example.com");

        SceneGrpcTargetResolver.ResolveSafeHttpBaseUrl(httpContext, unsafeConfig).Should().BeNull();

        var emptyConfig = BuildConfig(new Dictionary<string, string?>());
        httpContext.RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(emptyConfig).BuildServiceProvider();

        var fallback = SceneGrpcTargetResolver.ResolveSafeHttpBaseUrl(httpContext, emptyConfig);
        fallback.Should().NotBeNull();
        fallback.Should().NotContain("evil.example.com");
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
