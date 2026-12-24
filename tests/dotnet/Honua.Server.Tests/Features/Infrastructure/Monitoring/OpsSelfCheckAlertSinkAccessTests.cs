// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#if !HONUA_EXCLUDE_AWS
using System.Net;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class OpsSelfCheckAlertSinkAccessTests
{
    private static readonly IOptions<AlertDeliveryOptions> Options = Microsoft.Extensions.Options.Options.Create(new AlertDeliveryOptions
    {
        Dispatch = new()
        {
            AwsSns = new() { TopicArn = "arn:aws:sns:eu-north-1:123456789012:alerts" },
            AwsSqs = new() { QueueUrl = "https://sqs.eu-north-1.amazonaws.com/123456789012/alerts" },
        },
    });

    [UnitTheory]
    [InlineData(AlertChannelType.AwsSns)]
    [InlineData(AlertChannelType.AwsSqs)]
    public async Task Evaluate_SinkCannotBeReadButDelivers_IsHealthy(AlertChannelType channel)
    {
        var tracker = new AlertDeliveryOutcomeTracker(TimeProvider.System);
        tracker.RecordSuccess(channel, TimeProvider.System.GetUtcNow());

        Assert.Equal(EvidencePostureVocabulary.Completeness.Complete, await CompletenessWithoutFindingAsync(channel, tracker));
    }

    [UnitTheory]
    [InlineData(AlertChannelType.AwsSns)]
    [InlineData(AlertChannelType.AwsSqs)]
    public async Task Evaluate_SinkCannotBeReadAndNothingWasDelivered_IsUnknown(AlertChannelType channel)
    {
        var tracker = new AlertDeliveryOutcomeTracker(TimeProvider.System);

        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, await CompletenessWithoutFindingAsync(channel, tracker));
    }

    private static async Task<string> CompletenessWithoutFindingAsync(AlertChannelType channel, AlertDeliveryOutcomeTracker tracker)
    {
        var environment = new OpsSelfCheckEnvironment(null, "2026.1")
        {
            AlertDeliveryHealth = tracker,
            AlertDeliverySelfChecks = [SendOnlySink(channel)],
        };
        using var checks = new OpsSelfChecks(TimeProvider.System, new OpsSelfCheckSource(
            Substitute.For<IHttpClientFactory>(), _ => Task.FromResult<IReadOnlyList<OidcProviderRegistration>>([]), environment));

        var evaluation = await checks.EvaluateWithEvidenceAsync();

        Assert.DoesNotContain(evaluation.Findings, finding => finding.Rule == OpsSelfChecks.AlertSinkUnhealthyRule);
        return Assert.Single(
            evaluation.Sources, source => source.SourceId == OpsSelfChecks.SourceIdByRule[OpsSelfChecks.AlertSinkUnhealthyRule]).Completeness;
    }

    private static IAlertDeliverySelfCheck SendOnlySink(AlertChannelType channel)
    {
        if (channel == AlertChannelType.AwsSns)
        {
            var topics = Substitute.For<IAmazonSimpleNotificationService>();
            topics.GetTopicAttributesAsync(Arg.Any<GetTopicAttributesRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<GetTopicAttributesResponse>(new AuthorizationErrorException("not authorized")));
            return new AwsSnsAlertDeliverySink(new AwsSnsPublisher(topics), Options, NullLogger<AwsSnsAlertDeliverySink>.Instance);
        }

        var queues = Substitute.For<IAmazonSQS>();
        queues.GetQueueAttributesAsync(Arg.Any<GetQueueAttributesRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<GetQueueAttributesResponse>(
                new AmazonSQSException("not authorized", ErrorType.Sender, "AccessDenied", "request", HttpStatusCode.Forbidden)));
        return new AwsSqsAlertDeliverySink(new AwsSqsPublisher(queues), Options, NullLogger<AwsSqsAlertDeliverySink>.Instance);
    }
}
#endif
