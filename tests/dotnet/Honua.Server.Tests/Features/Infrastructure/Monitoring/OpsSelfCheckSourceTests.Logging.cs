// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Startup;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsSelfCheckSourceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task TestAsync_HostResolutionFailure_LogsFailureReasonAndReturnsResolutionMessage()
    {
        var providerId = Guid.Parse("7f2dc7b1-b71d-4d0e-9bf8-8a7409f68112");
        using var logCapture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logCapture));
        using var factory = new FakeClients("{}");
        var provider = new OidcProviderConfiguration
        {
            ProviderId = providerId,
            Name = "Unresolvable",
            ProviderType = "Generic",
            Authority = "https://idp.example.com",
            ClientId = "client",
            Enabled = true,
        };
        var context = new OidcDiscoveryProbeContext(
            factory,
            loggerFactory.CreateLogger<OpsSelfCheckSource>(),
            (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)));

        var result = await OidcProviderDiscoveryProbe.TestAsync(provider, context, CancellationToken.None);

        Assert.False(result.IsReachable);
        Assert.Equal("Identity provider host name could not be resolved.", result.Message);
        Assert.Equal(0, factory.Requests);
        var entry = Assert.Single(logCapture.Events, item => item.Level == LogLevel.Warning);
        Assert.Equal(OidcProviderDiscoveryProbe.DiscoveryProbeFailedEventId, entry.EventId.Id);
        Assert.Equal(providerId, entry.Properties["ProviderId"]);
        Assert.Equal("HostResolutionUnavailable", entry.Properties["FailureClass"]);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task AddPostgresConfigurationStores_WithoutDatabase_InMemoryOidcStoreLogsDiscoveryFailure()
    {
        var providerId = Guid.Parse("5f1d32a7-633c-4f2d-84a8-1938ef3f1d09");
        using var logCapture = new LogEventCapture();
        using var factory = new FakeClients("{}") { Status = HttpStatusCode.ServiceUnavailable };
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Debug);
            logging.AddProvider(logCapture);
        });
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IHttpClientFactory>(factory);
        services.AddPostgresConfigurationStores();
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOidcProviderStore>();
        await store.CreateProviderAsync(new OidcProviderConfiguration
        {
            ProviderId = providerId,
            Name = "Test",
            ProviderType = "Generic",
            Authority = "https://8.8.8.8",
            ClientId = "client",
            Enabled = true,
        });

        var result = await store.TestProviderAsync(providerId);

        Assert.False(result.IsReachable);
        var entry = Assert.Single(logCapture.Events, item => item.Level == LogLevel.Warning);
        Assert.Equal(OidcProviderDiscoveryProbe.DiscoveryProbeFailedEventId, entry.EventId.Id);
        Assert.Equal(providerId, entry.Properties["ProviderId"]);
        Assert.Equal("HTTP 503", entry.Properties["FailureClass"]);
    }

    [UnitTheory]
    [InlineData("invalid-operation", "InvalidOperationException")]
    [InlineData("timeout", "timeout")]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReadAlertDeliverySinksAsync_FailureOrTimeout_LogsEvent9499AndReturnsUnreachable(
        string failureKind, string expectedFailureClass)
    {
        using var logCapture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logCapture));
        using var factory = new FakeClients("{}");
        IAlertDeliverySelfCheck sinkCheck = failureKind == "timeout"
            ? new HangingAlertDeliverySelfCheck()
            : new FailingAlertDeliverySelfCheck(new InvalidOperationException("secret-sns-arn"));
        var env = new OpsSelfCheckEnvironment(null, "2026.1")
        {
            Logger = loggerFactory.CreateLogger<OpsSelfCheckSource>(),
            RequestTimeout = TimeSpan.FromMilliseconds(20),
            AlertDeliverySelfChecks = [sinkCheck],
        };
        var source = new OpsSelfCheckSource(factory, _ => Task.FromResult<IReadOnlyList<OidcProviderRegistration>>([]), env);

        var result = Assert.Single(await source.ReadAlertDeliverySinksAsync(CancellationToken.None));

        Assert.Equal(AlertSinkCheckStatus.Unreachable, result.Status);
        var entry = Assert.Single(logCapture.Events, item => item.Level == LogLevel.Warning);
        Assert.Equal(9499, entry.EventId.Id);
        Assert.Equal(OpsSelfChecks.AlertDeliverySinksComponent, entry.Properties["Component"]);
        Assert.Equal(expectedFailureClass, entry.Properties["FailureClass"]);
        Assert.Null(entry.Exception);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReadObjectStorageReachableAsync_BudgetTimeout_LogsEvent9499AndReturnsFalse()
    {
        using var logCapture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logCapture));
        using var factory = new FakeClients("{}");
        var env = new OpsSelfCheckEnvironment(null, "2026.1")
        {
            Logger = loggerFactory.CreateLogger<OpsSelfCheckSource>(),
            RequestTimeout = TimeSpan.FromMilliseconds(20),
            ObjectStorage = new HangingHealthCheck(),
        };
        var source = new OpsSelfCheckSource(factory, _ => Task.FromResult<IReadOnlyList<OidcProviderRegistration>>([]), env);

        var reachable = await source.ReadObjectStorageReachableAsync(CancellationToken.None);

        Assert.False(reachable);
        var entry = Assert.Single(logCapture.Events, item => item.Level == LogLevel.Warning);
        Assert.Equal(9499, entry.EventId.Id);
        Assert.Equal(OpsSelfChecks.ObjectStorageComponent, entry.Properties["Component"]);
        Assert.Equal("timeout", entry.Properties["FailureClass"]);
        Assert.Null(entry.Exception);
    }

    private sealed class FailingAlertDeliverySelfCheck(Exception failure) : IAlertDeliverySelfCheck
    {
        public AlertChannelType ChannelType => AlertChannelType.Webhook;

        public Task<AlertSinkSelfCheckResult> CheckAsync(CancellationToken cancellationToken = default)
            => Task.FromException<AlertSinkSelfCheckResult>(failure);
    }

    private sealed class HangingAlertDeliverySelfCheck : IAlertDeliverySelfCheck
    {
        public AlertChannelType ChannelType => AlertChannelType.Webhook;

        public async Task<AlertSinkSelfCheckResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new AlertSinkSelfCheckResult(ChannelType, AlertSinkCheckStatus.Reachable, "ok");
        }
    }

    private sealed class HangingHealthCheck : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }
}
