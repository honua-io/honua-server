// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Amazon.SimpleNotificationService.Model;
using Honua.Core.Features.Alerts.Abstractions;

namespace Honua.Alerts;

internal sealed class AwsSnsTopicSubscriptionReader(
    Func<GetTopicAttributesRequest, CancellationToken, Task<GetTopicAttributesResponse>> getTopicAttributes,
    string topicArn) : IAlertSubscriptionHealthReader
{
    internal const string PendingAttribute = "SubscriptionsPending";
    internal const string ConfirmedAttribute = "SubscriptionsConfirmed";

    public async Task<AlertSubscriptionHealth?> ReadAsync(CancellationToken cancellationToken)
    {
        GetTopicAttributesResponse response;
        try
        {
            response = await getTopicAttributes(new GetTopicAttributesRequest { TopicArn = topicArn }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AuthorizationErrorException)
        {
            return null;
        }

        var attributes = response.Attributes ?? [];
        return new AlertSubscriptionHealth(Count(attributes, PendingAttribute), Count(attributes, ConfirmedAttribute));
    }

    private static int Count(Dictionary<string, string> attributes, string name)
        => attributes.TryGetValue(name, out var value)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : throw new InvalidDataException($"The alert topic did not report {name}.");
}
