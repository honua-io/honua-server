// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Import.Reports;

// Counts every row outcome exactly and lists the first MaxListedRows of them. Listed rows are written to the
// report store in small batches as the import streams, so memory stays bounded whatever the file size; the
// source data kept for rejected rows is capped per row and per import. A store failure stops the listing,
// never the import.
public sealed partial class ImportReportRecorder(IImportReportStore store, string reportId, ILogger logger)
{
    internal const int MaxListedRows = 10_000;
    internal const int MaxRowSourceBytes = 256 * 1024;
    internal const long MaxRejectedSourceBytes = 32L * 1024 * 1024;
    private const int FlushRowCount = 500;
    private const long FlushBytes = 4L * 1024 * 1024;

    private readonly Dictionary<string, int> _categories = new(StringComparer.Ordinal);
    private readonly List<ImportRowIssue> _pending = [];
    private long _pendingBytes;
    private long _keptSourceBytes;
    private int _listed;
    private int _flushed;
    private int _rejected;
    private int _repaired;
    private int? _rowsRead;
    private int _rowsKept;
    private bool _rowListTruncated;
    private bool _rejectedRowsTruncated;
    private bool _storeFailed;

    public async ValueTask RecordAsync(ImportRowIssue issue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(issue);
        Count(issue);
        if (_listed >= MaxListedRows || _storeFailed)
        {
            _rowListTruncated = true;
            _rejectedRowsTruncated |= issue.IsRejected;
            return;
        }

        var listed = KeepWithinSourceBudget(issue);
        _pending.Add(listed);
        _pendingBytes += SourceBytes(listed);
        _listed++;
        if (_pending.Count >= FlushRowCount || _pendingBytes >= FlushBytes)
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Rows the reader could not turn into a feature at all, so there is no row to list.
    public void RecordUnlisted(string category, int count)
    {
        _categories[category] = _categories.GetValueOrDefault(category) + count;
        _rejected += count;
        _rowListTruncated = true;
        _rejectedRowsTruncated = true;
    }

    // Counts a stored-row transformation (such as splitting at the antimeridian) in the report's
    // category summary without marking the row rejected or repaired.
    public void RecordInformationalCategory(string category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        _categories[category] = _categories.GetValueOrDefault(category) + 1;
    }

    public void RecordRowsRead(int count) => _rowsRead = count;

    // Rows committed straight to the live table; they stay there even if a later batch fails.
    public void RecordRowsKept(int count) => _rowsKept += count;

    // Called when a newly created target table is dropped after a failed direct import.
    public void ClearRowsKept() => _rowsKept = 0;

    // False once the report keeps no more source data, so callers can skip capturing it.
    public bool KeepsRowSource => !_storeFailed && _listed < MaxListedRows && _keptSourceBytes < MaxRejectedSourceBytes;

    public int Rejected => _rejected;

    public int Repaired => _repaired;

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_pending.Count == 0 || _storeFailed)
        {
            return;
        }

        var batch = new ImportReportRowBatch { ReportId = reportId, FirstEntry = _flushed + 1, Rows = [.. _pending] };
        _pending.Clear();
        _pendingBytes = 0;
        try
        {
            await store.AppendRowsAsync(batch, cancellationToken).ConfigureAwait(false);
            _flushed += batch.Rows.Count;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            _storeFailed = true;
            _listed = _flushed;
            _rowListTruncated = true;
            _rejectedRowsTruncated = true;
            Log.RowListingFailed(logger, exception, reportId);
        }
    }

    public ImportReport ApplyTo(ImportReport report) => WithRowsKept(report) with
    {
        RowsRead = _rowsRead,
        RowsRejected = _rejected,
        RowsRepaired = _repaired,
        Categories = new Dictionary<string, int>(_categories, StringComparer.Ordinal),
        RowsListed = _flushed,
        RowListTruncated = _rowListTruncated,
        RejectedRowsTruncated = _rejectedRowsTruncated,
    };

    private ImportReport WithRowsKept(ImportReport report)
        => report.Outcome == ImportReportOutcomes.Succeeded || _rowsKept == 0
            ? report
            : report with
            {
                RowsStored = _rowsKept,
                Warnings = [.. report.Warnings, FormattableString.Invariant(
                    $"{_rowsKept} row(s) written before the import stopped were kept. Check the table before running the import again.")],
            };

    private void Count(ImportRowIssue issue)
    {
        _categories[issue.Category] = _categories.GetValueOrDefault(issue.Category) + 1;
        if (issue.IsRejected)
        {
            _rejected++;
        }
        else
        {
            _repaired++;
        }
    }

    private ImportRowIssue KeepWithinSourceBudget(ImportRowIssue issue)
    {
        var bytes = SourceBytes(issue);
        if (bytes == 0)
        {
            _rejectedRowsTruncated |= issue.SourceOmitted;
            return issue;
        }

        if (bytes > MaxRowSourceBytes || _keptSourceBytes + bytes > MaxRejectedSourceBytes)
        {
            _rejectedRowsTruncated = true;
            return issue with { SourcePropertiesJson = null, SourceGeometryWkt = null };
        }

        _keptSourceBytes += bytes;
        return issue;
    }

    private static long SourceBytes(ImportRowIssue issue)
        => ByteCount(issue.SourcePropertiesJson) + ByteCount(issue.SourceGeometryWkt);

    private static int ByteCount(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Import report {ReportId} stopped listing rows because the report store failed")]
        public static partial void RowListingFailed(ILogger logger, Exception exception, string reportId);
    }
}
