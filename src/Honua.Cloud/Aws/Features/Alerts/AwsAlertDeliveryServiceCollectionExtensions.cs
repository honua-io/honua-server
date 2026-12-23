// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Alerts;

internal static class AwsAlertDeliveryServiceCollectionExtensions
{
    public static IServiceCollection AddAwsAlertDeliveryChannels(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        RegisterAwsSns(services, configuration);
        RegisterAwsSqs(services, configuration);

        return services;
    }

    private static void RegisterAwsSns(IServiceCollection services, IConfiguration configuration)
    {
        var snsSection = configuration.GetSection($"{AlertDeliveryOptions.SectionName}:Dispatch:AwsSns");
        var topicArn = snsSection.GetValue<string>("TopicArn");

        if (!string.IsNullOrWhiteSpace(topicArn))
        {
            var region = snsSection.GetValue<string>("Region");
            services.AddSingleton<IAmazonSimpleNotificationService>(_ =>
            {
                var config = new AmazonSimpleNotificationServiceConfig();
                if (!string.IsNullOrWhiteSpace(region))
                {
                    config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
                }

                return new AmazonSimpleNotificationServiceClient(config);
            });
            services.AddSingleton<ISnsPublisher>(provider =>
                new AwsSnsPublisher(provider.GetRequiredService<IAmazonSimpleNotificationService>()));
            services.AddSingleton<IAlertSubscriptionHealthReader>(provider =>
                new AwsSnsTopicSubscriptionReader(
                    provider.GetRequiredService<IAmazonSimpleNotificationService>().GetTopicAttributesAsync,
                    topicArn));
            services.AddSingleton<AwsSnsAlertDeliverySink>();
            services.AddSingleton<IAlertDeliverySink>(static sp => sp.GetRequiredService<AwsSnsAlertDeliverySink>());
            services.AddSingleton<IAlertDeliverySelfCheck>(static sp => sp.GetRequiredService<AwsSnsAlertDeliverySink>());
        }
        else
        {
            services.AddSingleton<IAlertDeliverySink>(_ => new UnsupportedAlertDeliverySink(AlertChannelType.AwsSns));
        }
    }

    private static void RegisterAwsSqs(IServiceCollection services, IConfiguration configuration)
    {
        var sqsSection = configuration.GetSection($"{AlertDeliveryOptions.SectionName}:Dispatch:AwsSqs");
        var queueUrl = sqsSection.GetValue<string>("QueueUrl");

        if (!string.IsNullOrWhiteSpace(queueUrl))
        {
            var region = sqsSection.GetValue<string>("Region");
            services.AddSingleton<ISqsPublisher>(_ =>
            {
                var config = new AmazonSQSConfig();
                if (!string.IsNullOrWhiteSpace(region))
                {
                    config.RegionEndpoint = RegionEndpoint.GetBySystemName(region);
                }

                return new AwsSqsPublisher(new AmazonSQSClient(config));
            });
            services.AddSingleton<AwsSqsAlertDeliverySink>();
            services.AddSingleton<IAlertDeliverySink>(static sp => sp.GetRequiredService<AwsSqsAlertDeliverySink>());
            services.AddSingleton<IAlertDeliverySelfCheck>(static sp => sp.GetRequiredService<AwsSqsAlertDeliverySink>());
        }
        else
        {
            services.AddSingleton<IAlertDeliverySink>(_ => new UnsupportedAlertDeliverySink(AlertChannelType.AwsSqs));
        }
    }
}
