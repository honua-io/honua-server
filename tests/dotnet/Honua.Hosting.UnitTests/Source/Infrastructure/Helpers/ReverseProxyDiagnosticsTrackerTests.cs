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

namespace Honua.Server.Tests.Infrastructure.Helpers;

public sealed class ReverseProxyDiagnosticsTrackerTests
{
    [UnitTest]
    public void ObserveRequest_ForwardedProtoHttpsWithDisabledForwardedHeaders_DetectsMismatchWithoutWeakeningTrust()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "false",
        });
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Parse("172.17.0.2"));
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "gis.customer.example";

        tracker.ObserveRequest(context);

        // Trust rules must remain strictly unchanged.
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
        snapshot.EffectiveScheme.Should().Be("http");
        snapshot.ResolvedBaseUrl.Should().Be("http://172.17.0.2:8080");
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__Enabled=true");
        snapshot.RemediationHint.Should().Contain("PUBLIC_BASE_URL");
        snapshot.RemediationHint.Should().Contain("do not blindly trust all proxies");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
    }

    [UnitTest]
    public void ObserveRequest_ForwardedHostOnlyWithoutPublicBaseUrl_FlagsInternalHostWithHint()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/16",
        });
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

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
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        var context = CreateHttpContext(config, scheme: "https", localIp: IPAddress.Parse("10.0.1.5"));
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "maps.acme.example";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeFalse();
        snapshot.MismatchCount.Should().Be(0);
        snapshot.RemediationHint.Should().BeNull();
        logger.Entries.Should().BeEmpty();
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
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Parse("10.20.1.9"));
        context.Request.Headers["CloudFront-Forwarded-Proto"] = "https";

        tracker.ObserveRequest(context);

        var snapshot = tracker.GetSnapshot();
        snapshot.HasMismatch.Should().BeTrue();
        snapshot.MismatchReasons.Should().Contain("forwarded_proto_https_ignored");
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__ProtoHeaderName");
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__ForwardLimit");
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
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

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
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "false",
        });
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger, clock);

        var context = CreateHttpContext(config, scheme: "http", localIp: IPAddress.Loopback);
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        tracker.ObserveRequest(context);
        tracker.ObserveRequest(context);
        clock.Advance(TimeSpan.FromMinutes(4));
        tracker.ObserveRequest(context);

        logger.Entries.Should().HaveCount(1, "warning logs must be rate-limited within the 5-minute cooldown");
        tracker.GetSnapshot().MismatchCount.Should().Be(3);

        clock.Advance(TimeSpan.FromMinutes(2));
        tracker.ObserveRequest(context);
        logger.Entries.Should().HaveCount(2);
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
        var logger = new CapturingLogger<ReverseProxyDiagnosticsTracker>();
        var tracker = new ReverseProxyDiagnosticsTracker(config, logger);

        tracker.EvaluateStartupConfiguration();

        var snapshot = tracker.GetSnapshot();
        snapshot.StartupWarnings.Should().Contain([
            "forwarded_headers_without_trusted_proxies",
            "oidc_without_public_base_url",
        ]);
        snapshot.RemediationHint.Should().Contain("ForwardedHeaders__KnownProxies");
        snapshot.RemediationHint.Should().Contain("PUBLIC_BASE_URL");
        logger.Entries.Should().HaveCount(2);
    }

    [UnitTheory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("10.0.1.5", true)]
    [InlineData("172.17.0.2", true)]
    [InlineData("192.168.1.25", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("honua-server", true)]
    [InlineData("honua.default.svc.cluster.local", true)]
    [InlineData("gis.internal", true)]
    [InlineData("maps.customer.example", false)]
    [InlineData("198.51.100.42", false)]
    public void IsInternalOrLocalHost_ClassifiesInternalContainerAndExternalHosts(string host, bool expectedInternal)
    {
        ReverseProxyHostClassifier.IsInternalOrLocalHost(host).Should().Be(expectedInternal);
    }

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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
