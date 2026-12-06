// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.SimpleNotificationService.Model;
using Honua.Alerts;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AwsSnsTopicSubscriptionReaderTests
{
    private const string TopicArn = "arn:aws:sns:us-east-1:123456789012:ops";

    [UnitTest]
    public async Task ReadAsync_TopicAttributes_ReportsPendingAndConfirmedCounts()
    {
        GetTopicAttributesRequest? captured = null;
        var reader = new AwsSnsTopicSubscriptionReader((request, _) =>
        {
            captured = request;
            return Task.FromResult(new GetTopicAttributesResponse
            {
                Attributes = new Dictionary<string, string>
                {
                    [AwsSnsTopicSubscriptionReader.PendingAttribute] = "1",
                    [AwsSnsTopicSubscriptionReader.ConfirmedAttribute] = "0",
                },
            });
        }, TopicArn);

        var health = await reader.ReadAsync(CancellationToken.None);

        Assert.Equal(TopicArn, captured!.TopicArn);
        Assert.Equal(1, health!.Pending);
        Assert.Equal(0, health.Confirmed);
    }

    [UnitTest]
    public async Task ReadAsync_NotAllowedToReadTopic_ReportsUnknown()
    {
        var reader = new AwsSnsTopicSubscriptionReader(
            (_, _) => throw new AuthorizationErrorException("denied"), TopicArn);

        Assert.Null(await reader.ReadAsync(CancellationToken.None));
    }

    [UnitTest]
    public async Task ReadAsync_CountsMissing_FailsTheCheck()
    {
        var reader = new AwsSnsTopicSubscriptionReader(
            (_, _) => Task.FromResult(new GetTopicAttributesResponse()), TopicArn);

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(CancellationToken.None));
    }
}
