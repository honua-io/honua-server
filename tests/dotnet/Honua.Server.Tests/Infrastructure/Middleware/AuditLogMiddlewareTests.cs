// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class AuditLogMiddlewareTests : IAsyncLifetime
{
    private readonly CapturingAuditLog _audit = new();
    private readonly WebAppFixture _fixture;

    public AuditLogMiddlewareTests()
    {
        _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog>(_audit);
        });
    }

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cache/invalidate")]
    public async Task AdminMutation_Authenticated_EmitsAdminActionEvent()
    {
        var client = _fixture.CreateAdminClient();

        var response = await client.PostAsJsonAsync(
            "/api/v1/admin/cache/invalidate",
            new { scope = "all" });

        // The middleware records after the response is written; wait deterministically
        // on the capturing audit log's signal instead of polling with Task.Delay.
        var evt = await _audit.WaitForEventAsync(TimeSpan.FromSeconds(5));
        evt.EventType.Should().Be(AuditEventType.AdminAction);
        evt.Action.Should().Be("cache.invalidate");
        evt.ResourceType.Should().Be("cache");
        evt.ResourceId.Should().Be("/api/v1/admin/cache/invalidate");
        evt.CorrelationId.Should().NotBeNullOrWhiteSpace();
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        private readonly ConcurrentQueue<AuditEvent> _events = new();
        private readonly TaskCompletionSource<AuditEvent> _adminAction =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AuditEvent> WaitForEventAsync(TimeSpan timeout)
            => _adminAction.Task.WaitAsync(timeout);

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(auditEvent);
            if (auditEvent.EventType == AuditEventType.AdminAction)
            {
                _adminAction.TrySetResult(auditEvent);
            }

            return Task.FromResult<string?>("audit-test");
        }
    }
}
