// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class UnavailableAdminHost : IAsyncLifetime
{
    internal const string Cause = "stored context unreadable";

    internal WebAppFixture App { get; }

    internal LogEventCapture Logs { get; } = new();

    public UnavailableAdminHost()
    {
        var incidents = Substitute.For<IOpsIncidentContextReader>();
        incidents.ReadAsync(default!, default).ReturnsForAnyArgs<Task<Core.Features.Observability.Domain.OpsIncidentContext?>>(
            _ => throw new TimeoutException(Cause));
        var prevalidation = Substitute.For<IMetadataCompatibilityPrevalidationService>();
        prevalidation.PrevalidateAsync(default!, default).ReturnsForAnyArgs<Task<Core.Features.Metadata.Domain.V2.MetadataCompatibilityReport>>(
            _ => throw new TimeoutException(Cause));
        App = new WebAppFixture()
            .ReplaceService(incidents)
            .ReplaceService(prevalidation)
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(Logs));
    }

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class AdminServerErrorLogTests(UnavailableAdminHost host) : IClassFixture<UnavailableAdminHost>
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/incidents/{incidentId}")]
    [Endpoint("POST /api/v1/admin/metadata/prevalidate")]
    public async Task AdminRequestThatCannotBeAnswered_LogsTheCauseUnderTheCorrelationIdOfTheAnswer()
    {
        using var client = host.App.CreateAdminClient();
        using var body = new StringContent("""{"targetEnvironment":"test"}""", Encoding.UTF8, "application/json");

        using var incident = await client.GetAsync($"/api/v1/admin/observability/incidents/{Guid.NewGuid()}");
        await AssertLoggedOnceAsync(incident, HttpStatusCode.ServiceUnavailable);
        using var prevalidation = await client.PostAsync("/api/v1/admin/metadata/prevalidate", body);
        await AssertLoggedOnceAsync(prevalidation, HttpStatusCode.InternalServerError);
    }

    [UnitTest]
    public void UnavailableAnswerWithoutRequestServices_StillAnswers()
        => Assert.NotNull(StandardErrorHelpers.CreateRetryableUnavailable(new DefaultHttpContext(), new TimeoutException(), "Retry later."));

    private async Task AssertLoggedOnceAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain(UnavailableAdminHost.Cause, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        var logged = Assert.Single(host.Logs.Events, entry =>
            entry.Exception is not null && entry.Properties.GetValueOrDefault("CorrelationId")?.ToString()?.Trim('"') == correlationId);
        Assert.Contains(UnavailableAdminHost.Cause, logged.Exception!.ToString(), StringComparison.Ordinal);
    }
}
