// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.SimpleNotificationService;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Aws.UnitTests.Source.Features.Alerts;

public sealed class AwsAlertDeliveryServiceCollectionExtensionsTests
{
    [UnitTest]
    public void AddAwsAlertDeliveryChannels_WithSnsConfigured_RegistersSingleSharedSnsClient()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{AlertDeliveryOptions.SectionName}:Dispatch:AwsSns:TopicArn"] = "arn:aws:sns:us-east-1:123456789012:ops",
                [$"{AlertDeliveryOptions.SectionName}:Dispatch:AwsSns:Region"] = "us-east-1"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<AlertDeliveryOptions>();
        services.AddAwsAlertDeliveryChannels(configuration);

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IAmazonSimpleNotificationService>();
        var publisher = provider.GetRequiredService<ISnsPublisher>();
        var healthReader = provider.GetRequiredService<IAlertSubscriptionHealthReader>();

        Assert.NotNull(client);
        Assert.NotNull(publisher);
        Assert.NotNull(healthReader);

        var snsClientRegistrations = services.Where(d => d.ServiceType == typeof(IAmazonSimpleNotificationService)).ToList();
        Assert.Single(snsClientRegistrations);
        Assert.Equal(ServiceLifetime.Singleton, snsClientRegistrations[0].Lifetime);
    }
}
