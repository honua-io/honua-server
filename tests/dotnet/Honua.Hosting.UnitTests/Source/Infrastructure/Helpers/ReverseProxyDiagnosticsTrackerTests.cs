// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Infrastructure.Helpers;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Helpers;

public sealed class ReverseProxyDiagnosticsTrackerTests
{
    [UnitTest]
    public void ObserveRequest_ForwardedProtoHttpsWithDisabledForwardedHeaders_DetectsMismatchWithoutWeakeningTrust()
    {
        var config = BuildConfig(new Dictionary<string, string?> { ["ForwardedHeaders:Enabled"] = "false" });
        var logger = CreateWarningLogger();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Parse("172.17.0.2"));
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "gis.customer.example";

        tracker.ObserveRequest(context);

        context.Request.Scheme.Should().Be("http");
        BaseUrlResolver.GetBaseUrl(context).Should().Be("http://172.17.0.2:8080");

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeTrue();
        snapshot.MismatchCount.Should().Be(1);
        snapshot.MismatchReasons.Should().Contain([
            "forwarded_proto_https_ignored",
            "resolved_base_url_http",
            "resolved_base_url_internal_host",
        ]);
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__Enabled=true")
            .And.Contain("PUBLIC_BASE_URL")
            .And.Contain("do not blindly trust all proxies");
        CountLogCalls(logger).Should().Be(1);
    }

    [UnitTest]
    public void ObserveRequest_ForwardedHostOnlyWithoutPublicBaseUrl_FlagsInternalHostWithHint()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/16",
        });
        var tracker = new ReverseProxyDiagnosticsTracker(config, CreateWarningLogger());

        var context = CreateHttpContext(config, scheme: "https", localIp: IPAddress.Loopback);
        context.Request.Headers["X-Forwarded-Host"] = "maps.acme.example";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeTrue();
        snapshot.MismatchReasons.Should().ContainSingle().Which.Should().Be("resolved_base_url_internal_host");
        snapshot.RemediationHint.Should().Contain("PUBLIC_BASE_URL");
    }

    [UnitTest]
    public void ObserveRequest_ProperlyConfiguredHttpsProxyAndPublicBaseUrl_ReportsHealthy()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/16",
            ["Public:BaseUrl"] = "https://maps.acme.example",
        });
        var logger = CreateWarningLogger();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        var context = CreateHttpContext(config, scheme: "https", localIp: IPAddress.Parse("10.0.1.5"));
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "maps.acme.example";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeFalse();
        snapshot.MismatchCount.Should().Be(0);
        snapshot.RemediationHint.Should().BeNull();
        CountLogCalls(logger).Should().Be(0);
    }

    [UnitTest]
    public void ObserveRequest_CustomCloudFrontProtoHeaderIgnored_DetectsMismatchAndMentionsProtoHeader()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.20.0.0/16",
            ["ForwardedHeaders:ProtoHeaderName"] = "CloudFront-Forwarded-Proto",
            ["Public:BaseUrl"] = "https://edge.acme.example",
        });
        var tracker = new ReverseProxyDiagnosticsTracker(config, CreateWarningLogger());

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Parse("10.20.1.9"));
        context.Request.Headers["CloudFront-Forwarded-Proto"] = "https";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeTrue();
        snapshot.MismatchReasons.Should().Contain("forwarded_proto_https_ignored");
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__ProtoHeaderName")
            .And.Contain("ForwardedHeaders__ForwardLimit");
    }

    [UnitTest]
    public void ObserveRequest_PublicBaseUrlConfiguredAsHttpBehindHttpsProxy_FlagsSchemeMismatch()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/16",
            ["Public:BaseUrl"] = "http://maps.acme.example",
        });
        var tracker = new ReverseProxyDiagnosticsTracker(config, CreateWarningLogger());

        var context = CreateHttpContext(config, scheme: "https", localIp: IPAddress.Parse("10.0.1.5"));
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeTrue();
        snapshot.MismatchReasons.Should().Contain("resolved_base_url_http");
        snapshot.RemediationHint.Should().Contain("http:// to https://");
    }

    [UnitTest]
    public void ObserveRequest_WarningLoggingIsRateLimitedByTimeProvider()
    {
        var config = BuildConfig(new Dictionary<string, string?> { ["ForwardedHeaders:Enabled"] = "false" });
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var logger = CreateWarningLogger();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger, clock);

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Loopback);
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        tracker.ObserveRequest(context);
        tracker.ObserveRequest(context);
        clock.Advance(TimeSpan.FromMinutes(4));
        tracker.ObserveRequest(context);

        CountLogCalls(logger).Should().Be(1, "warning logs must be rate-limited within the 5-minute cooldown");
        tracker.GetSnapshot().MismatchCount.Should().Be(3);

        clock.Advance(TimeSpan.FromMinutes(2));
        tracker.ObserveRequest(context);
        CountLogCalls(logger).Should().Be(2);
    }

    [UnitTest]
    public void EvaluateStartupConfiguration_FlagsMissingTrustedProxiesAndMissingPublicBaseUrlForOidc()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["Oidc:Enabled"] = "true",
            ["Oidc:Generic:Enabled"] = "true",
            ["Oidc:Generic:Authority"] = "https://idp.example.com",
            ["Oidc:Generic:ClientId"] = "honua-web",
        });
        var logger = CreateWarningLogger();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        tracker.EvaluateStartupConfiguration();

        var snapshot = tracker.GetSnapshot();
        snapshot.StartupWarnings.Should().Contain([
            "forwarded_headers_without_trusted_proxies",
            "oidc_without_public_base_url",
        ]);
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__KnownProxies")
            .And.Contain("PUBLIC_BASE_URL");
        CountLogCalls(logger).Should().Be(2);
    }

    [UnitTest]
    public void ObserveRequest_TrustedProxyConsumesForwardedHeaders_PreservesPreForwardedObservationAndFlagsInternalHost()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/16",
        });
        var tracker = new ReverseProxyDiagnosticsTracker(config, CreateWarningLogger());

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Parse("10.0.1.5"));
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "maps.acme.example";

        // Capture before UseForwardedHeaders consumes single-hop headers and updates Request.Scheme.
        tracker.CapturePreForwardedHeaders(context);
        context.Request.Headers.Remove("X-Forwarded-Proto");
        context.Request.Headers.Remove("X-Forwarded-Host");
        context.Request.Scheme = "https";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeTrue();
        snapshot.MismatchReasons.Should().ContainSingle().Which.Should().Be("resolved_base_url_internal_host");
        snapshot.ObservedForwardedProtoHttps.Should().BeTrue();
        snapshot.ObservedForwardedHost.Should().BeTrue();
        snapshot.RemediationHint.Should().Contain("PUBLIC_BASE_URL");
    }

    [UnitTheory]
    [InlineData("localhost")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("127.0.0.1")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("10.0.1.5")]
    [InlineData("100.64.0.1")]
    [InlineData("172.17.0.2")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.1.25")]
    [InlineData("169.254.169.254")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.42")]
    [InlineData("203.0.113.10")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::10.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("::ffff:198.18.0.1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")]
    [InlineData("2002:0a00:0001::1")]
    [InlineData("64:ff9b::10.0.0.1")]
    [InlineData("honua-server")]
    [InlineData("honua.default.svc.cluster.local")]
    [InlineData("gis.internal")]
    public void IsInternalOrLocalHost_InternalAndContainerHosts_ReturnsTrue(string host)
    {
        ReverseProxyHostClassifier.IsInternalOrLocalHost(host).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("maps.customer.example")]
    [InlineData("93.184.216.34")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2002:0808:0808::1")]
    [InlineData("64:ff9b::808:808")]
    public void IsInternalOrLocalHost_ExternalHosts_ReturnsFalse(string host)
    {
        ReverseProxyHostClassifier.IsInternalOrLocalHost(host).Should().BeFalse();
    }

    private static ILogger<ReverseProxyDiagnosticsTracker> CreateWarningLogger()
    {
        var logger = Substitute.For<ILogger<ReverseProxyDiagnosticsTracker>>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        return logger;
    }

    private static int CountLogCalls(ILogger<ReverseProxyDiagnosticsTracker> logger)
        => logger.ReceivedCalls().Count(static call => call.GetMethodInfo().Name == nameof(ILogger.Log));

    private static IConfiguration BuildConfig(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static DefaultHttpContext CreateHttpContext(
        IConfiguration configuration,
        string scheme,
        IPAddress localIp)
    {
        var services = new ServiceCollection()
            .AddSingleton(configuration)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = scheme;
        context.Connection.LocalIpAddress = localIp;
        context.Connection.LocalPort = 8080;
        return context;
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
