// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane.Security;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsSelfCheckRegistrationTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Registration_ManagedKeyAndDisabledOidc_AreReflectedInSource()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => new ManagedKeyRingProtection(new EphemeralWrappingKey()));
        services.Configure<OidcAuthenticationOptions>(options => options.Enabled = false);
        services.AddOpsSelfChecks(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        var source = provider.GetRequiredService<IOpsSelfCheckSource>();
        Assert.True(source.HasManagedKey);
        Assert.True(await source.ReadManagedKeyHealthAsync(default));
        Assert.Empty(await source.ReadIdentityProvidersAsync(default));
        Assert.Same(provider.GetRequiredService<OpsSelfChecks>(), provider.GetRequiredService<OpsSelfChecks>());
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is OpsSelfCheckSampler);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Registration_AlertTopicIsTheSoleOpsChannel_ChecksTheTopic()
    {
        Assert.True(MonitorsAlertTopic(new AlertOpsOptions { Enabled = true, Channels = ["aws_sns"] }));
    }

    [UnitTheory]
    [InlineData("aws_sns,email")]
    [InlineData("email")]
    [Operation(Operations.TestInfrastructure)]
    public void Registration_AnotherChannelCarriesOpsNotices_SkipsTheTopicCheck(string channels)
    {
        var ops = new AlertOpsOptions { Enabled = true, Channels = channels.Split(',') };
        Assert.False(MonitorsAlertTopic(ops));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Registration_OpsNoticesDisabled_SkipsTheTopicCheck()
    {
        Assert.False(MonitorsAlertTopic(new AlertOpsOptions { Channels = ["aws_sns"] }));
    }

    private static bool MonitorsAlertTopic(AlertOpsOptions ops)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IAlertSubscriptionHealthReader>());
        services.Configure<AlertOptions>(options => options.Ops = ops);
        services.AddOpsSelfChecks(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOpsSelfCheckSource>().MonitorsAlertSubscription;
    }
}
