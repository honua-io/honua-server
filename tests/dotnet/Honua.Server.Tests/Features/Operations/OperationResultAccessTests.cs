// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using ProgressStatus = Honua.Core.Features.Infrastructure.Domain.OperationStatus;

namespace Honua.Server.Tests.Features.OperationsToolset;

// A stored operation result is for its submitter and for a full administrator; other callers follow the operation.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.OperationsProgress)]
public sealed class OperationResultAccessTests : IAsyncLifetime
{
    private const string RowValue = "row-value";

    private readonly WebAppFixture _app = PostgresJobHost.Create()
        .UseKestrel()
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("Licensing:DevGrantEdition", "Pro");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        await _app.InitializeAsync();
        _admin = _app.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        await _app.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [Endpoint("GET /api/v1/operations/handles/{handleId}")]
    public async Task FilePreviewResult_IsForAFullAdministrator()
    {
        var csv = $"id,name\n1,{RowValue}\n";
        var handleId = await SubmitAsync(_admin, "admin.import.preview", new Dictionary<string, string>
        {
            ["file"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(csv)),
            ["fileName"] = "inspections.csv",
        });
        using var reader = await CreateKeyClientAsync("admin:read");
        using var approver = await CreateKeyClientAsync("admin:approve");

        (await ReadHandleAsync(_admin, handleId)).Should().Contain(RowValue);
        foreach (var caller in new[] { reader, approver })
        {
            (await ReadHandleAsync(caller, handleId)).Should().Contain("\"status\":\"Completed\"")
                .And.Contain("\"statusCode\":\"200\"").And.Contain(handleId).And.NotContain(RowValue);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [Endpoint("GET /api/v1/operations/handles/{handleId}")]
    public async Task ImportJobResult_IsForItsSubmitterAndForAFullAdministrator()
    {
        var jobId = await StoreFailedImportAsync();
        var parameters = new Dictionary<string, string> { ["jobId"] = jobId };
        using var submitter = await CreateKeyClientAsync("admin:read");
        using var reader = await CreateKeyClientAsync("admin:read");

        var adminHandle = await SubmitAsync(_admin, "admin.import.jobs.get", parameters);
        (await ReadHandleAsync(_admin, adminHandle)).Should().Contain(RowValue);
        (await ReadHandleAsync(submitter, adminHandle)).Should().Contain("Completed").And.NotContain(RowValue);

        var ownHandle = await SubmitAsync(submitter, "admin.import.jobs.get", parameters);
        (await ReadHandleAsync(submitter, ownHandle)).Should().Contain(ImportValidationErrorCodes.SourceFileInvalid).And.NotContain(RowValue);
        (await ReadHandleAsync(reader, ownHandle)).Should().Contain("Completed").And.NotContain(ImportValidationErrorCodes.SourceFileInvalid);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/operations/handles/{handleId}")]
    public async Task ToolCallResult_MessagesAreForAFullAdministrator()
    {
        var message = $"Row 2: Column 'name' holds '{RowValue}'.";
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["jobId"] = "import-job",
            ["errorCode"] = ImportValidationErrorCodes.SourceFileInvalid,
            ["rowErrorCount"] = "1",
            ["rowErrors"] = message,
            ["warnings"] = message,
            ["errorMessage"] = message,
        };
        var handle = Handle(McpApprovedToolCall.OperationId) with
        {
            Status = OperationHandleStatus.Failed,
            Reason = message,
            ResourceIds = values,
            Result = new OperationResultSummary { Summary = $"honua_ingest_dataset did not run: {message}", Details = values },
        };
        await StoreAsync(handle);
        using var reader = await CreateKeyClientAsync("admin:read");

        (await ReadHandleAsync(_admin, handle.OperationInstanceId)).Should().Contain(RowValue);
        (await ReadHandleAsync(reader, handle.OperationInstanceId)).Should().Contain("import-job")
            .And.Contain(ImportValidationErrorCodes.SourceFileInvalid).And.Contain("rowErrorCount").And.NotContain(RowValue);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/operations/handles/{handleId}")]
    public async Task RunningPublishResult_MessagesAreForAFullAdministrator()
    {
        var jobId = $"publish-{Guid.NewGuid():N}";
        await _app.GetService<IUniversalProgressStore>().SetProgressAsync(jobId, new LayerPublishJobProgress
        {
            OperationId = jobId,
            Status = ProgressStatus.Failed,
            TenantId = new TenantContextOptions().DefaultTenantId,
            RowsTotal = 42,
            StartedAt = DateTimeOffset.UtcNow,
            ErrorMessage = $"The value '{RowValue}' could not be converted.",
        });
        var handle = Handle(AdminApiOperationExecutor.LayerPublishOperationId) with { Status = OperationHandleStatus.Queued, JobId = jobId };
        await StoreAsync(handle);
        using var reader = await CreateKeyClientAsync("admin:read");

        (await ReadHandleAsync(_admin, handle.OperationInstanceId)).Should().Contain(RowValue);
        (await ReadHandleAsync(reader, handle.OperationInstanceId)).Should().Contain("\"status\":\"Failed\"")
            .And.Contain(jobId).And.Contain("\"rowsTotal\":\"42\"").And.NotContain(RowValue);
    }

    private async Task<string> StoreFailedImportAsync()
    {
        var jobId = $"import-{Guid.NewGuid():N}";
        await _app.GetService<IUniversalProgressStore>().SetProgressAsync(jobId, new ImportProgress
        {
            JobId = jobId,
            Status = ImportStatus.Failed,
            TableName = "inspections",
            Format = SupportedFileFormat.Csv,
            StartedAt = DateTimeOffset.UtcNow,
            ErrorCode = ImportValidationErrorCodes.SourceFileInvalid,
            ErrorMessage = $"Row 2: Column 'name' holds '{RowValue}'.",
        });
        return jobId;
    }

    private static OperationHandle Handle(string operationId) => new()
    {
        OperationInstanceId = $"opinst-{Guid.NewGuid():N}",
        OperationId = operationId,
        TenantId = new TenantContextOptions().DefaultTenantId,
        CorrelationId = $"corr-{Guid.NewGuid():N}",
        Status = OperationHandleStatus.Completed,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private async Task StoreAsync(OperationHandle handle)
        => (await _app.GetService<IOperationInstanceStore>().TryCreateAsync(handle)).Should().BeTrue();

    private static async Task<string> SubmitAsync(HttpClient client, string operationId, Dictionary<string, string> parameters)
    {
        using var response = await client.PostAsJsonAsync($"/api/v1/operations/{operationId}/submit", new { parameters });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").GetProperty("operationInstanceId").GetString()!;
    }

    private static async Task<string> ReadHandleAsync(HttpClient client, string handleId)
    {
        using var response = await client.GetAsync($"/api/v1/operations/handles/{handleId}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private Task<HttpClient> CreateKeyClientAsync(string permission)
        => HumanApprovedOperation.CreateKeyClientAsync(_app, [permission]);
}
