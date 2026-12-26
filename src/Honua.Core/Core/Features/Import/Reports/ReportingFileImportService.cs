// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Import.Reports;

// Saves a report, and an audit record of how it ended, for every import that reaches the import service, whichever
// surface started it (upload, URL, object storage, synchronous or background) and however it ends. Neither changes
// the import: if the report store is unavailable the import runs without one.
internal sealed partial class ReportingFileImportService(
    IFileImportService inner,
    ImportRecordStores stores,
    ILogger<ReportingFileImportService> logger) : IFileImportService
{
    private const string UnexpectedOutcome = "The import failed before it finished";

    // Every composition that builds an import service wraps it here, so reports do not depend on the order
    // services are registered in. Without a report store (no system database) imports run unreported.
    public static IFileImportService Decorate(IServiceProvider provider, IFileImportService importService)
        => provider.GetService<IImportReportStore>() is { } store
            ? new ReportingFileImportService(importService, new ImportRecordStores(store, provider.GetService<IAuditLog>()),
                provider.GetRequiredService<ILogger<ReportingFileImportService>>())
            : importService;

    public ImportLimits Limits => inner.Limits;

    public SupportedFileFormat? DetectFormat(string fileName) => inner.DetectFormat(fileName);

    public string[] GetSupportedExtensions() => inner.GetSupportedExtensions();

    public Task<ImportResult?> CheckImportAsync(ImportRequest request, CancellationToken cancellationToken = default)
        => inner.CheckImportAsync(request, cancellationToken);

    public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
        => inner.PreviewFileAsync(fileStream, fileName, cancellationToken);

    public Task<FilePreview> PreviewFileAsync(FilePreviewRequest request, CancellationToken cancellationToken = default)
        => inner.PreviewFileAsync(request, cancellationToken);

    public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
        => ImportFileAsync(request, null, cancellationToken);

    public async Task<ImportResult> ImportFileAsync(
        ImportRequest request,
        IProgress<ImportProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var report = Start(request);
        if (!await TryBeginAsync(report).ConfigureAwait(false))
        {
            return await inner.ImportFileAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }

        var recorder = new ImportReportRecorder(stores.Reports, report.ReportId, logger);
        var reported = request with { ReportId = report.ReportId, RowRecorder = recorder };
        ImportResult result;
        try
        {
            result = await inner.ImportFileAsync(reported, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(request, recorder, report with { Outcome = ImportReportOutcomes.Cancelled }).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await FinishAsync(request, recorder, report with
            {
                Outcome = ImportReportOutcomes.Failed,
                ErrorMessage = FailureText.Unexpected(UnexpectedOutcome, exception),
            }).ConfigureAwait(false);
            throw;
        }

        return await FinalizeResultAsync(request, (report, recorder), result).ConfigureAwait(false);
    }

    internal async Task RecordUnreadSourceAsync(ImportRequest request, BackgroundImportFailure failure)
    {
        var report = Start(request);
        if (!await TryBeginAsync(report).ConfigureAwait(false))
        {
            return;
        }

        await FinishAsync(request, new ImportReportRecorder(stores.Reports, report.ReportId, logger), report with
        {
            Outcome = ImportReportOutcomes.Failed,
            ErrorCode = failure.Code,
            ErrorMessage = failure.Message,
        }).ConfigureAwait(false);
    }

    private async Task<ImportResult> FinalizeResultAsync(
        ImportRequest request,
        (ImportReport Report, ImportReportRecorder Recorder) tracking,
        ImportResult result)
    {
        if (!result.Success && string.Equals(result.ErrorCode, ImportValidationErrorCodes.TargetExists, StringComparison.Ordinal))
        {
            await TryDeleteAsync(tracking.Report.ReportId).ConfigureAwait(false);
            return result;
        }

        await FinishAsync(request, tracking.Recorder, Completed(tracking.Report, result)).ConfigureAwait(false);
        return result with { ReportId = tracking.Report.ReportId, ReportUrl = ImportReportRoutes.Report(tracking.Report.ReportId) };
    }

    private ImportReport Start(ImportRequest request) => new()
    {
        ReportId = string.IsNullOrWhiteSpace(request.ReportId) ? Guid.NewGuid().ToString("N") : request.ReportId,
        TenantId = request.TenantId,
        Dataset = new ImportReportDataset
        {
            Schema = string.IsNullOrWhiteSpace(request.TargetSchema) ? null : request.TargetSchema,
            Table = request.TableName,
        },
        RunBy = request.RequestedBy,
        SourceName = request.FileName,
        SourceKind = request.SourceKind,
        SourceFormat = inner.DetectFormat(request.FileName)?.ToString(),
        LoadMode = request.LoadMode.ToString(),
        StartedAt = TimeProvider.System.GetUtcNow(),
    };

    private static ImportReport Completed(ImportReport report, ImportResult result) => report with
    {
        Outcome = result.Success ? ImportReportOutcomes.Succeeded : ImportReportOutcomes.Failed,
        Dataset = report.Dataset with { PhysicalTable = result.PhysicalTableName, KeyField = result.KeyField },
        RowsStored = result.Success ? result.FeatureCount : 0,
        Warnings = result.Warnings,
        ErrorCode = result.ErrorCode,
        ErrorMessage = result.ErrorMessage,
    };

    private async Task<bool> TryBeginAsync(ImportReport report)
    {
        try
        {
            await stores.Reports.BeginAsync(report, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ReportUnavailable(logger, exception, report.ReportId);
            return false;
        }
    }

    private async Task TryDeleteAsync(string reportId)
    {
        try
        {
            await stores.Reports.DeleteAsync(reportId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ReportUnavailable(logger, exception, reportId);
        }
    }

    private async Task FinishAsync(ImportRequest request, ImportReportRecorder recorder, ImportReport report)
    {
        var finished = report with { FinishedAt = TimeProvider.System.GetUtcNow() };
        try
        {
            await recorder.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            finished = Tally(recorder.ApplyTo(finished));
            await stores.Reports.CompleteAsync(finished, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ReportUnavailable(logger, exception, report.ReportId);
        }

        await RecordAuditAsync(request, finished).ConfigureAwait(false);
    }

    private static ImportReport Tally(ImportReport report)
    {
        var finished = report.Outcome == ImportReportOutcomes.Succeeded && (report.RowsRejected > 0 || report.RowsRepaired > 0)
            ? report with { Outcome = ImportReportOutcomes.SucceededWithIssues }
            : report;
        return finished with { RowsRead = finished.RowsRead ?? ReadFromCounts(finished) };
    }

    private async Task RecordAuditAsync(ImportRequest request, ImportReport finished)
    {
        if (stores.Audit is null)
        {
            return;
        }

        try
        {
            await stores.Audit.RecordAsync(ImportAuditRecord.Finished(request, finished), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.AuditUnavailable(logger, exception, finished.ReportId);
        }
    }

    private static int? ReadFromCounts(ImportReport report)
        => report.Outcome == ImportReportOutcomes.Failed ? null : report.RowsStored + report.RowsRejected;

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Import report {ReportId} could not be saved; the import is unaffected")]
        public static partial void ReportUnavailable(ILogger logger, Exception exception, string reportId);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The audit record for import {ReportId} could not be saved; the import is unaffected")]
        public static partial void AuditUnavailable(ILogger logger, Exception exception, string reportId);
    }
}

// Where an import's outcome is kept: the import report and, when audit logging is configured, the audit log.
internal sealed record ImportRecordStores(IImportReportStore Reports, IAuditLog? Audit);
