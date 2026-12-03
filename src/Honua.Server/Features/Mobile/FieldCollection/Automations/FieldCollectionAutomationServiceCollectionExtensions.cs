// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Mobile.FieldCollection;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Infrastructure.Events;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PinnedDnsConnector = Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector;

namespace Honua.Server.Features.Mobile.FieldCollection.Automations;

internal static class FieldCollectionAutomationServiceCollectionExtensions
{
    public static IServiceCollection AddFieldCollectionAutomations(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<FieldCollectionAutomationOptions>()
            .Bind(configuration.GetSection(FieldCollectionAutomationOptions.SectionName));

        services.TryAddSingleton<IFieldCollectionAutomationStore, OptionsFieldCollectionAutomationStore>();

        // The channel dispatcher is a singleton shared by the trigger (writer) and
        // the background service (reader); register the concrete type once and
        // expose it through the abstraction.
        services.TryAddSingleton<ChannelFieldCollectionActionDispatcher>();
        services.TryAddSingleton<IFieldCollectionActionDispatcher>(
            sp => sp.GetRequiredService<ChannelFieldCollectionActionDispatcher>());

        services.TryAddScoped<FieldCollectionAutomationTrigger>();

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IFieldCollectionActionHandler, WebhookFieldCollectionActionHandler>());

        // Same outbound posture as the alert and feature-change webhooks: no
        // redirects, DNS pinned at connect time, and a bounded client timeout.
        // An unregistered name would otherwise use SocketsHttpHandler defaults
        // (follow redirects, no connect callback, 100s timeout).
        services.AddResilientHttpClient(
            WebhookFieldCollectionActionHandler.HttpClientName,
            WebhookFieldCollectionActionHandler.HttpClientName,
            HttpResiliencePolicies.FastApiDefaults,
            configureClient: static client => client.Timeout = TimeSpan.FromSeconds(30),
            configureHandler: static () => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(WebhookDeliveryHelper.PinnedDnsOptions));

        services.AddHostedService<FieldCollectionAutomationDispatchBackgroundService>();

        return services;
    }
}
