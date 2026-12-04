// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Import.Reports;

// Saves a report for every import that reaches the import service, whichever surface started it (upload, URL,
// object storage, synchronous or background) and however it ends. The report never changes the import: if
// the report store is unavailable the import runs without one.
internal sealed partial class ReportingFileImportService(
    IFileImportService inner,
    IImportReportStore store,
    ILogger<ReportingFileImportService> logger) : IFileImportService
{
    private const string UnexpectedFailureMessage = "The import failed before it finished.";

    // Every composition that builds an import service wraps it here, so reports do not depend on the order
    // services are registered in. Without a report store (no system database) imports run unreported.
    public static IFileImportService Decorate(IServiceProvider provider, IFileImportService importService)
        => provider.GetService<IImportReportStore>() is { } store
            ? new ReportingFileImportService(importService, store, provider.GetRequiredService<ILogger<ReportingFileImportService>>())
            : importService;

    public ImportLimits Limits => inner.Limits;

    public SupportedFileFormat? DetectFormat(string fileName) => inner.DetectFormat(fileName);

    public string[] GetSupportedExtensions() => inner.GetSupportedExtensions();

    public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
        => inner.PreviewFileAsync(fileStream, fileName, cancellationToken);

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

        var recorder = new ImportReportRecorder(store, report.ReportId, logger);
        var reported = request with { ReportId = report.ReportId, RowRecorder = recorder };
        ImportResult result;
        try
        {
            result = await inner.ImportFileAsync(reported, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(recorder, report with { Outcome = ImportReportOutcomes.Cancelled }).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await FinishAsync(recorder, report with
            {
                Outcome = ImportReportOutcomes.Failed,
                ErrorMessage = UnexpectedFailureMessage,
            }).ConfigureAwait(false);
            throw;
        }

        await FinishAsync(recorder, Completed(report, result)).ConfigureAwait(false);
        return result with { ReportUrl = ImportReportRoutes.Report(report.ReportId) };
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
        LoadMode = request.EffectiveLoadMode.ToString(),
        StartedAt = TimeProvider.System.GetUtcNow(),
    };

    private static ImportReport Completed(ImportReport report, ImportResult result) => report with
    {
        Outcome = result.Success ? ImportReportOutcomes.Succeeded : ImportReportOutcomes.Failed,
        Dataset = report.Dataset with { PhysicalTable = result.PhysicalTableName },
        RowsStored = result.Success ? result.FeatureCount : 0,
        Warnings = result.Warnings,
        ErrorCode = result.ErrorCode,
        ErrorMessage = result.ErrorMessage,
    };

    private async Task<bool> TryBeginAsync(ImportReport report)
    {
        try
        {
            await store.BeginAsync(report, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ReportUnavailable(logger, exception, report.ReportId);
            return false;
        }
    }

    private async Task FinishAsync(ImportReportRecorder recorder, ImportReport report)
    {
        try
        {
            await recorder.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            var finished = recorder.ApplyTo(report) with { FinishedAt = TimeProvider.System.GetUtcNow() };
            if (finished.Outcome == ImportReportOutcomes.Succeeded && (finished.RowsRejected > 0 || finished.RowsRepaired > 0))
            {
                finished = finished with { Outcome = ImportReportOutcomes.SucceededWithIssues };
            }

            finished = finished with { RowsRead = finished.RowsRead ?? ReadFromCounts(finished) };
            await store.CompleteAsync(finished, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ReportUnavailable(logger, exception, report.ReportId);
        }
    }

    private static int? ReadFromCounts(ImportReport report)
        => report.Outcome == ImportReportOutcomes.Failed ? null : report.RowsStored + report.RowsRejected;

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Import report {ReportId} could not be saved; the import is unaffected")]
        public static partial void ReportUnavailable(ILogger logger, Exception exception, string reportId);
    }
}
