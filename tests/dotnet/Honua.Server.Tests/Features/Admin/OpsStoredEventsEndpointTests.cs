// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.HealthCheck)]
public sealed class OpsStoredEventsEndpointTests : IAsyncLifetime
{
    private const string AdminPassword = "ops-stored-events-key";
    private const string Route = "/api/v1/admin/observability/ops-events";
    private const string AccountNumber = "123456789012";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        });

    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-events")]
    public async Task ListOpsEvents_AfterAnAlarmRecovered_ShowsBothEventsAndThenThePageBefore()
    {
        await StoreAlarmAsync("ALARM", DateTimeOffset.UtcNow.AddMinutes(-20));
        await StoreAlarmAsync("OK", DateTimeOffset.UtcNow.AddMinutes(-10));

        var newest = await GetAsync($"{Route}?pageSize=1");
        var older = await GetAsync($"{Route}?pageSize=1&cursor={Uri.EscapeDataString(newest.GetProperty("nextCursor").GetString()!)}");

        newest.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        newest.GetProperty("items")[0].GetProperty("id").GetString().Should().Be("alarm-OK");
        older.GetProperty("items")[0].GetProperty("id").GetString().Should().Be("alarm-ALARM");
        older.GetProperty("items")[0].GetProperty("alarm").GetString().Should().Be("stack-errors");
        older.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        older.TryGetProperty("nextCursor", out _).Should().BeFalse();
        older.GetRawText().Should().NotContain(AccountNumber);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-events")]
    public async Task ListOpsEvents_WithAnUnknownCursor_IsABadRequest()
    {
        using var response = await _client.GetAsync("/api/v1/admin/observability/ops-events?cursor=nothing");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/ops-events")]
    public async Task ListOpsEvents_WithoutACredential_IsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();

        using var response = await anonymous.GetAsync("/api/v1/admin/observability/ops-events");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("items");
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private async Task StoreAlarmAsync(string state, DateTimeOffset occurredAt)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = $"alarm-{state}",
            ["source"] = "aws.cloudwatch",
            ["detail-type"] = "CloudWatch Alarm State Change",
            ["time"] = occurredAt.ToString("O"),
            ["resources"] = new[] { $"arn:aws:cloudwatch:eu-north-1:{AccountNumber}:alarm:stack-errors" },
            ["detail"] = new { alarmName = "stack-errors", state = new { value = state } },
        });
        await using var scope = _fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IOpsExternalEventStore>().AppendAsync(OpsExternalEventMapper.Parse(body));
    }
}
