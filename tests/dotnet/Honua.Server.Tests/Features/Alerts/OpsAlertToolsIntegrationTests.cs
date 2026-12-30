// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Alerts;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Features.Alerts;

// What an agent can tell a person about an operations alert, read from the stored alert through /mcp.
[Collection("Database")]
[Operation(Operations.Query)]
public sealed class OpsAlertToolsIntegrationTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().UsePrivateDatabase();
    private readonly string _table = $"sidewalks_{Guid.NewGuid():N}";
    private HttpClient _admin = null!;

    private string Title => $"The import into {_table} failed";

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _admin = _fixture.CreateAdminClient();
        await RaiseAsync(OpsJobTerminalCallback.FailedImportNotice(FailedImport()));
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task AlertEvents_FailedImport_NamesTheDatasetTheNextStepAndTheDelivery()
    {
        var alert = (await CallToolAsync("honua_alert_events", new { source = "ops" })).GetProperty("items").EnumerateArray()
            .Should().ContainSingle().Subject;

        AssertDescribesTheFailedImport(alert);
        alert.GetProperty("title").GetString().Should().Be(Title);
        var delivery = alert.GetProperty("deliveries").EnumerateArray().Should().ContainSingle().Subject;
        delivery.GetProperty("channel").GetString().Should().Be("webhook");
        delivery.GetProperty("status").GetString().Should().Be("pending");
        delivery.TryGetProperty("deliveredAt", out _).Should().BeFalse();

        await MarkDeliveredAsync();

        delivery = (await CallToolAsync("honua_alert_events", new { source = "ops" })).GetProperty("items")[0].GetProperty("deliveries")[0];
        delivery.GetProperty("status").GetString().Should().Be("delivered");
        delivery.TryGetProperty("deliveredAt", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task OperateEvents_FailedImport_TellsTheSameAsTheAlert()
    {
        var alert = (await CallToolAsync("honua_operate_events", new { kind = new[] { "alert" } })).GetProperty("items").EnumerateArray()
            .Should().ContainSingle().Subject;

        alert.GetProperty("title").GetString().Should().Be(Title);
        alert.GetProperty("summary").GetString().Should().Contain("sidewalks.geojson").And.Contain(_table);
        alert.TryGetProperty("layerId", out _).Should().BeFalse();
        alert.TryGetProperty("objectId", out _).Should().BeFalse();
        using var details = JsonDocument.Parse(alert.GetProperty("detailsJson").GetString()!);
        AssertDescribesTheFailedImport(details.RootElement);
        details.RootElement.GetProperty("deliveries")[0].GetProperty("channel").GetString().Should().Be("webhook");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task AlertEvents_FindingReminder_NamesTheFinding()
    {
        var notice = OpsNotificationServiceTests.LatencyReminder(OpsFindingSeverity.Critical);
        await RaiseAsync(notice);

        var alert = (await CallToolAsync("honua_alert_events", new { source = "ops" })).GetProperty("items").EnumerateArray()
            .Where(static item => item.TryGetProperty("findingId", out _)).Should().ContainSingle().Subject;

        alert.GetProperty("title").GetString().Should().Be(notice.Title);
        alert.GetProperty("findingId").GetString().Should().Be(notice.FindingId).And.NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Endpoint("POST /mcp")]
    public async Task AlertEvents_UnreadableStoredNotice_IsListedWithoutItsText()
    {
        await using (var connection = await _fixture.Postgres.GetConnectionAsync())
        {
            await using var command = new NpgsqlCommand("UPDATE honua.alert_events SET payload = '{}'", connection);
            (await command.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var alert = (await CallToolAsync("honua_alert_events", new { source = "ops" })).GetProperty("items").EnumerateArray()
            .Should().ContainSingle().Subject;

        alert.GetProperty("source").GetString().Should().Be("ops");
        alert.TryGetProperty("title", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("GET /api/v1/admin/observability/alerts")]
    public async Task ListAlerts_ForLayerZero_LeavesOutAlertsThatHaveNoLayer()
    {
        var page = await _admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/observability/alerts?layerId=0");

        page.GetProperty("items").EnumerateArray().Should().BeEmpty();
    }

    private void AssertDescribesTheFailedImport(JsonElement alert)
    {
        alert.GetProperty("source").GetString().Should().Be("ops");
        alert.GetProperty("body").GetString().Should().Contain("sidewalks.geojson").And.Contain(_table);
        alert.GetProperty("whatToDo").GetString().Should().Contain("import report");
        alert.GetProperty("jobId").GetString().Should().Be("job-1");
        alert.GetProperty("attributes").GetProperty("importReport").GetString().Should().EndWith($"?table={_table}");
        alert.TryGetProperty("layerId", out _).Should().BeFalse();
        alert.TryGetProperty("objectId", out _).Should().BeFalse();
        alert.TryGetProperty("triggerType", out _).Should().BeFalse();
    }

    private async Task MarkDeliveredAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            UPDATE honua.alert_dispatch SET status = 1, claim_token = gen_random_uuid();
            UPDATE honua.alert_dispatch SET status = 2, claim_token = NULL, delivered_at = now();
            """,
            connection);
        (await command.ExecuteNonQueryAsync()).Should().Be(2);
    }

    private async Task RaiseAsync(OpsNotification notice)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var options = Options.Create(new AlertOptions { Ops = new AlertOpsOptions { Enabled = true, Channels = ["webhook"] } });
        await ActivatorUtilities.CreateInstance<OpsNotificationService>(scope.ServiceProvider, options)
            .NotifyAsync(notice, CancellationToken.None);
    }

    private ExecutionJobRecord FailedImport() => new()
    {
        OperationId = "job-1",
        Status = ExecutionJobStatus.Failed,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo { OperationInstanceId = "operation-1", CorrelationId = "correlation-1", AuditId = "audit-1" },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.FileImport,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "test",
            WorkloadName = "file-import",
            Parameters = new Dictionary<string, string>
            {
                ["import.table_name"] = _table,
                ["import.file_name"] = "sidewalks.geojson",
            },
        },
    };

    private async Task<JsonElement> CallToolAsync(string name, object arguments)
    {
        using var response = await _admin.PostAsJsonAsync(
            "/mcp?view=operate",
            new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        document.RootElement.TryGetProperty("result", out var result).Should().BeTrue(payload);
        result.TryGetProperty("structuredContent", out var content).Should().BeTrue(payload);
        return content.Clone();
    }
}
