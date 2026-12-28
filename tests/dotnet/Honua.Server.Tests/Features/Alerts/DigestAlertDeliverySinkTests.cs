// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Alerts;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class DigestAlertDeliverySinkTests
{
    [UnitTest]
    public async Task FlushAsync_WithSuccessfulBatch_MarksDispatchItemsDelivered()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItems = new[]
        {
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 11, EventId = 101 },
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 12, EventId = 102 }
        };

        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(dispatchItems);
        eventStore.GetAsync(101, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-101"));
        eventStore.GetAsync(102, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-102"));

        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-digest").Returns(httpClient);

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions()),
            NullLogger<DigestFlushBackgroundService>.Instance);

        await service.FlushAsync(CancellationToken.None);

        await dispatchStore.Received(1).MarkDeliveredAsync(11, dispatchItems[0].ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await dispatchStore.Received(1).MarkDeliveredAsync(12, dispatchItems[1].ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await dispatchStore.DidNotReceiveWithAnyArgs().MarkFailedAsync(default, default, default, default, default, default, default);
        handler.RequestBody.Should().Contain("evt-101");
        handler.RequestBody.Should().Contain("evt-102");
        handler.EventTimestampHeader.Should().NotBeNullOrWhiteSpace();
        var expectedSignature = "sha256=" + WebhookDeliveryHelper.ComputeSignature("digest-secret", handler.EventTimestampHeader!, handler.RequestBody);
        handler.SignatureHeader.Should().Be(expectedSignature);
        handler.DigestCountHeader.Should().Be(2.ToString(CultureInfo.InvariantCulture));
    }

    [UnitTest]
    public async Task FlushAsync_ClaimsSignsAndMarksWithTheInjectedClock()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 31, EventId = 301 };
        var clock = new AdjustableAlertClock();

        dispatchStore.ClaimPendingDigestAsync(2, clock.Now, Arg.Any<CancellationToken>())
            .Returns([dispatchItem]);
        eventStore.GetAsync(301, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-301"));

        using var handler = new CapturingHandler(HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-digest").Returns(httpClient);

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        using var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions()),
            NullLogger<DigestFlushBackgroundService>.Instance,
            time: clock);

        await service.FlushAsync(CancellationToken.None);

        handler.EventTimestampHeader.Should().Be(clock.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        await dispatchStore.Received(1).MarkDeliveredAsync(31, dispatchItem.ClaimToken, clock.Now, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task FlushAsync_WhenCustomerAlertsOff_DeliversOpsNoticesAndDefersCustomerAlerts()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var opsItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 41, EventId = 401 };
        var customerItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with { DispatchId = 42, EventId = 402 };
        var clock = new AdjustableAlertClock();

        dispatchStore.ClaimPendingDigestAsync(2, clock.Now, Arg.Any<CancellationToken>())
            .Returns([opsItem, customerItem]);
        eventStore.GetAsync(401, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "ops-evt") with { Source = AlertEventSources.Ops });
        eventStore.GetAsync(402, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "cust-evt"));

        using var handler = new CapturingHandler(HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-digest").Returns(httpClient);

        var options = CreateDigestOptions();
        options.Enabled = false;
        options.Ops = new AlertOpsOptions { Enabled = true, Channels = ["digest"] };

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        using var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(options),
            NullLogger<DigestFlushBackgroundService>.Instance,
            time: clock);

        await service.FlushAsync(CancellationToken.None);

        await dispatchStore.Received(1).MarkDeliveredAsync(41, opsItem.ClaimToken, clock.Now, Arg.Any<CancellationToken>());
        await dispatchStore.Received(1).RescheduleAsync(42, customerItem.ClaimToken, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        handler.RequestBody.Should().Contain("ops-evt");
        handler.RequestBody.Should().NotContain("cust-evt");
    }

    [UnitTest]
    public async Task FlushAsync_WithServerError_MarksDispatchItemsFailedForRetry()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with
        {
            DispatchId = 21,
            EventId = 201,
            MaxAttempts = 4
        };

        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([dispatchItem]);
        eventStore.GetAsync(201, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-201"));

        using var httpClient = new HttpClient(new CapturingHandler(HttpStatusCode.InternalServerError));
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-digest")
            .Returns(httpClient);

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions()),
            NullLogger<DigestFlushBackgroundService>.Instance);

        await service.FlushAsync(CancellationToken.None);

        await dispatchStore.Received(1).MarkFailedAsync(
            21,
            dispatchItem.ClaimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            false,
            Arg.Is<string?>(value => value != null && value.Contains("500", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await dispatchStore.DidNotReceiveWithAnyArgs().MarkDeliveredAsync(default, default, default, default);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task FlushAsync_RetriesEndpointRefusalStatuses(HttpStatusCode statusCode)
    {
        var (dispatchStore, claimToken) = await FlushWithStatusAsync(statusCode);

        await dispatchStore.Received(1).MarkFailedAsync(
            41,
            claimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            false,
            Arg.Is<string?>(value => value != null && value.Contains(((int)statusCode).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task FlushAsync_DeadLettersClientRejectionStatuses(HttpStatusCode statusCode)
    {
        var (dispatchStore, claimToken) = await FlushWithStatusAsync(statusCode);

        await dispatchStore.Received(1).MarkFailedAsync(
            41,
            claimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            true,
            Arg.Is<string?>(value => value != null && value.Contains(((int)statusCode).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    private static async Task<(IAlertDispatchStore DispatchStore, Guid ClaimToken)> FlushWithStatusAsync(HttpStatusCode statusCode)
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with
        {
            DispatchId = 41,
            EventId = 401,
            Attempts = 0,
            MaxAttempts = 3
        };

        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([dispatchItem]);
        eventStore.GetAsync(401, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-401"));

        var handler = new CapturingHandler(statusCode);
        using var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-digest").Returns(httpClient);

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions()),
            NullLogger<DigestFlushBackgroundService>.Instance);

        await service.FlushAsync(CancellationToken.None);
        return (dispatchStore, dispatchItem.ClaimToken);
    }

    [UnitTest]
    public async Task FlushAsync_WithTransientResolutionFailure_MarksBatchFailedForRetry()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with
        {
            DispatchId = 31,
            EventId = 301,
            Attempts = 0,
            MaxAttempts = 3
        };

        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([dispatchItem]);
        eventStore.GetAsync(301, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-301"));

        var handler = new CapturingHandler(HttpStatusCode.OK);
        using var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("alerts-digest").Returns(httpClient);

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions(AlertTestFixtures.HostnameWebhookBaseUrl + "/digest")),
            NullLogger<DigestFlushBackgroundService>.Instance,
            AlertTestFixtures.GuardWithUnavailableResolver());

        await service.FlushAsync(CancellationToken.None);

        // Blocked (nothing was sent) but scheduled for another attempt rather than dead-lettered.
        await dispatchStore.Received(1).MarkFailedAsync(
            31,
            dispatchItem.ClaimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            false,
            Arg.Is<string?>(value => value != null && value.Contains("resolution", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        httpClientFactory.DidNotReceive().CreateClient("alerts-digest");
    }

    [UnitTest]
    public async Task FlushAsync_WithTransientResolutionFailureOnFinalAttempt_DeadLettersBatch()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with
        {
            DispatchId = 32,
            EventId = 302,
            Attempts = 2,
            MaxAttempts = 3
        };

        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([dispatchItem]);
        eventStore.GetAsync(302, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-302"));

        var httpClientFactory = Substitute.For<IHttpClientFactory>();

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions(AlertTestFixtures.HostnameWebhookBaseUrl + "/digest")),
            NullLogger<DigestFlushBackgroundService>.Instance,
            AlertTestFixtures.GuardWithUnavailableResolver());

        await service.FlushAsync(CancellationToken.None);

        // Retries stay bounded by MaxAttempts: a permanently broken resolver still dead-letters.
        await dispatchStore.Received(1).MarkFailedAsync(
            32,
            dispatchItem.ClaimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            true,
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task FlushAsync_WithDestinationResolvingToPrivateAddress_DeadLettersBatch()
    {
        var dispatchStore = Substitute.For<IAlertDispatchStore>();
        var eventStore = Substitute.For<IAlertEventStore>();
        var dispatchItem = AlertTestFixtures.CreateDispatchItem(AlertChannelType.Digest) with
        {
            DispatchId = 33,
            EventId = 303,
            Attempts = 0,
            MaxAttempts = 3
        };

        dispatchStore.ClaimPendingDigestAsync(2, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([dispatchItem]);
        eventStore.GetAsync(303, Arg.Any<CancellationToken>())
            .Returns(AlertTestFixtures.CreateAlertEvent(dedupeKey: "evt-303"));

        var httpClientFactory = Substitute.For<IHttpClientFactory>();

        using var provider = CreateServiceProvider(dispatchStore, eventStore);
        var service = new DigestFlushBackgroundService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(CreateDigestOptions(AlertTestFixtures.HostnameWebhookBaseUrl + "/digest")),
            NullLogger<DigestFlushBackgroundService>.Instance,
            AlertTestFixtures.GuardResolvingTo("10.0.0.5"));

        await service.FlushAsync(CancellationToken.None);

        await dispatchStore.Received(1).MarkFailedAsync(
            33,
            dispatchItem.ClaimToken,
            Arg.Any<DateTimeOffset>(),
            Arg.Any<DateTimeOffset>(),
            true,
            Arg.Is<string?>(value => value != null && value.Contains("not allowed", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        httpClientFactory.DidNotReceive().CreateClient("alerts-digest");
    }

    private static AlertOptions CreateDigestOptions(string? webhookUrl = null) =>
        new()
        {
            Enabled = true,
            Dispatch = new AlertDispatchOptions
            {
                Digest = new DigestAlertOptions
                {
                    // IP literal keeps the outbound SSRF guard off live DNS; see
                    // AlertTestFixtures.RoutableWebhookBaseUrl. Tests that exercise host
                    // resolution pass a host name here and inject a resolver instead.
                    WebhookUrl = webhookUrl ?? AlertTestFixtures.RoutableWebhookBaseUrl + "/digest",
                    WebhookSecret = "digest-secret",
                    MaxBatchSize = 2
                }
            }
        };

    private static ServiceProvider CreateServiceProvider(
        IAlertDispatchStore dispatchStore,
        IAlertEventStore eventStore)
    {
        var services = new ServiceCollection();
        services.AddSingleton(dispatchStore);
        services.AddSingleton(eventStore);
        return services.BuildServiceProvider();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;

        public CapturingHandler(HttpStatusCode statusCode)
        {
            _statusCode = statusCode;
        }

        public string RequestBody { get; private set; } = string.Empty;

        public string? EventTimestampHeader { get; private set; }

        public string? SignatureHeader { get; private set; }

        public string? DigestCountHeader { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            EventTimestampHeader = Assert.Single(request.Headers.GetValues("X-Honua-Event-Timestamp"));
            SignatureHeader = Assert.Single(request.Headers.GetValues("X-Honua-Signature"));
            DigestCountHeader = Assert.Single(request.Headers.GetValues("X-Honua-Digest-Count"));

            // Ownership transfers to the HttpClient pipeline that invoked SendAsync;
            // it disposes the response after the caller finishes with it.
            return new HttpResponseMessage(_statusCode);
        }
    }
}
