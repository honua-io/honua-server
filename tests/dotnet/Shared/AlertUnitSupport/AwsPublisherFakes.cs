// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;

namespace Honua.Server.Tests.Features.Alerts;

internal sealed class FakeSnsPublisher : ISnsPublisher
{
    public SnsMessage? LastMessage { get; private set; }

    public string? LastTopicArn => LastMessage?.TopicArn;

    public Dictionary<string, string>? LastAttributes => LastMessage?.Attributes;

    public Func<SnsMessage, CancellationToken, Task<SnsPublishResult>>? PublishAsyncHandler { get; init; }

    public Task<SnsPublishResult> PublishAsync(SnsMessage message, CancellationToken cancellationToken)
    {
        LastMessage = message;

        return PublishAsyncHandler is null
            ? Task.FromResult(new SnsPublishResult(true, false, null))
            : PublishAsyncHandler(message, cancellationToken);
    }
}

internal sealed class FakeSqsPublisher : ISqsPublisher
{
    public string? LastQueueUrl { get; private set; }

    public Dictionary<string, string>? LastAttributes { get; private set; }

    public Func<string, string, Dictionary<string, string>, CancellationToken, Task<SqsPublishResult>>? SendMessageAsyncHandler { get; init; }

    public Task<SqsPublishResult> SendMessageAsync(
        string queueUrl,
        string messageBody,
        Dictionary<string, string> attributes,
        CancellationToken cancellationToken)
    {
        LastQueueUrl = queueUrl;
        LastAttributes = attributes;

        return SendMessageAsyncHandler is null
            ? Task.FromResult(new SqsPublishResult(true, false, null))
            : SendMessageAsyncHandler(queueUrl, messageBody, attributes, cancellationToken);
    }
}
