// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class AdminResponseContentTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/operations/{operationId}")]
    [Endpoint("GET /api/v1/admin/operations/type/{operationType}")]
    [Endpoint("GET /api/v1/admin/operations/active")]
    public async Task OperationStatus_ImportMessages_QuoteSourceValuesForAFullAdministratorOnly()
    {
        var import = new ImportProgress
        {
            JobId = $"import-{Guid.NewGuid():N}",
            Status = ImportStatus.Processing,
            TableName = "inspections",
            Format = SupportedFileFormat.Csv,
            StartedAt = DateTimeOffset.UtcNow,
            SourceUrl = $"https://{StoredLinkHost}/inspections.csv",
            ErrorCode = ImportValidationErrorCodes.SourceFileInvalid,
            ErrorMessage = $"Row 2: Column 'name' holds '{RowValue}'.",
            Warnings = [$"Column 'name' holds the repeated value '{RowValue}'."],
        };
        await StoreAsync(import);
        using var key = await CreateKeyClientAsync("admin:read");

        foreach (var path in new[] { $"operations/{import.JobId}", $"operations/type/{nameof(OperationType.Import)}", "operations/active" })
        {
            (await ReadAsync(_admin, path)).Should().Contain(RowValue, path).And.Contain(StoredLinkHost);
            (await ReadAsync(key, path)).Should().Contain(import.JobId)
                .And.Contain(ImportValidationErrorCodes.SourceFileInvalid).And.NotContain(RowValue, path).And.NotContain(StoredLinkHost);
        }
    }

    [IntegrationTheory]
    [InlineData(ExecutionJobKind.FileImport, "file-import")]
    [InlineData(ExecutionJobKind.Geoprocessing, "import.dataset")]
    [Endpoint("GET /api/v1/admin/jobs")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}/diagnostics")]
    public async Task JobMessages_OfAnImport_QuoteSourceValuesForAFullAdministratorOnly(ExecutionJobKind kind, string process)
    {
        var job = await StoreJobAsync(kind, job => job with
        {
            Status = ExecutionJobStatus.Failed,
            ErrorMessage = $"Row 2: Column 'name' holds '{RowValue}'.",
            Warnings = [$"Column 'name' holds the repeated value '{RowValue}'."],
            Spec = job.Spec with
            {
                Parameters = new Dictionary<string, string> { [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = process },
            },
        });
        using var key = await CreateKeyClientAsync("admin:read");

        foreach (var path in new[] { "jobs", $"jobs/{job}", $"jobs/{job}/diagnostics" })
        {
            (await ReadAsync(_admin, path)).Should().Contain(RowValue, path);
            (await ReadAsync(key, path)).Should().Contain(job).And.NotContain(RowValue, path);
        }
    }
}
