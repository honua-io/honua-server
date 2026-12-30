// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private static partial class ImportLog
    {
        [LoggerMessage(
            EventId = 7400,
            Level = LogLevel.Information,
            Message = "Import started {JobId} table={TableName} format={Format} mode={Mode} bytes={TotalBytes}")]
        public static partial void ImportStarted(
            ILogger logger,
            string jobId,
            string tableName,
            string format,
            string mode,
            long? totalBytes);

        [LoggerMessage(
            EventId = 7401,
            Level = LogLevel.Information,
            Message = "Import completed {JobId} table={TableName} format={Format} mode={Mode} imported={Imported} failed={Failed} durationMs={DurationMs:F2} bytes={BytesRead}")]
        public static partial void ImportCompleted(
            ILogger logger,
            string jobId,
            string tableName,
            string format,
            string mode,
            int imported,
            int failed,
            double durationMs,
            long? bytesRead);

        [LoggerMessage(
            EventId = 7402,
            Level = LogLevel.Warning,
            Message = "Import cancelled {JobId} table={TableName} format={Format} mode={Mode} imported={Imported} failed={Failed} durationMs={DurationMs:F2} bytes={BytesRead}")]
        public static partial void ImportCancelled(
            ILogger logger,
            string jobId,
            string tableName,
            string format,
            string mode,
            int imported,
            int failed,
            double durationMs,
            long? bytesRead);

        [LoggerMessage(
            EventId = 7403,
            Level = LogLevel.Error,
            Message = "Import failed {JobId} table={TableName} format={Format} mode={Mode} imported={Imported} failed={Failed} error={ErrorMessage} durationMs={DurationMs:F2} bytes={BytesRead}")]
        public static partial void ImportFailed(
            ILogger logger,
            string jobId,
            string tableName,
            string format,
            string mode,
            int imported,
            int failed,
            string errorMessage,
            double durationMs,
            long? bytesRead);

        [LoggerMessage(
            EventId = 7407,
            Level = LogLevel.Warning,
            Message = "Import failed with exception {JobId} table={TableName}")]
        public static partial void ImportFailedWithException(
            ILogger logger,
            Exception exception,
            string jobId,
            string tableName);

        [LoggerMessage(
            EventId = 7408,
            Level = LogLevel.Debug,
            Message = "Feature insert failed table={TableName}")]
        public static partial void FeatureInsertFailed(
            ILogger logger,
            Exception exception,
            string tableName);

        [LoggerMessage(
            EventId = 7415,
            Level = LogLevel.Debug,
            Message = "Spilled non-seekable stream to temp file bytes={SpilledBytes}")]
        public static partial void SpilledToTempFile(
            ILogger logger,
            long spilledBytes);

        [LoggerMessage(
            EventId = 7416,
            Level = LogLevel.Warning,
            Message = "Skipped oversized geometry during import: {Reason}")]
        public static partial void GeometryTooLargeSkipped(
            ILogger logger,
            string reason);

        [LoggerMessage(
            EventId = 7417,
            Level = LogLevel.Debug,
            Message = "Skipped topologically-invalid geometry during import (validity mode=Strict)")]
        public static partial void GeometryInvalidSkipped(ILogger logger);

        [LoggerMessage(
            EventId = 7418,
            Level = LogLevel.Warning,
            Message = "Skipped geometry whose automatic repair failed during import")]
        public static partial void GeometryRepairFailedSkipped(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 7419,
            Level = LogLevel.Warning,
            Message = "Skipped geometry whose automatic repair collapsed to an empty geometry during import")]
        public static partial void GeometryRepairEmptySkipped(ILogger logger);

        [LoggerMessage(
            EventId = 7420,
            Level = LogLevel.Debug,
            Message = "Streaming CRS auto-detection failed for format {Format}; falling back to explicit source SRID or default")]
        public static partial void CrsDetectionFailed(ILogger logger, Exception exception, SupportedFileFormat format);

        [LoggerMessage(
            EventId = 7445,
            Level = LogLevel.Warning,
            Message = "Failed to drop orphaned staging table for {SchemaName}.{TableName} after a failed or cancelled load")]
        public static partial void StagingTableCleanupFailed(ILogger logger, Exception exception, string schemaName, string tableName);

        [LoggerMessage(
            EventId = 7446,
            Level = LogLevel.Warning,
            Message = "Failed to refresh statistics for {SchemaName}.{TableName} after the import was committed")]
        public static partial void AnalyzeAfterCommitFailed(ILogger logger, Exception exception, string schemaName, string tableName);

        [LoggerMessage(
            EventId = 7447,
            Level = LogLevel.Warning,
            Message = "Failed to refresh typed columns for {SchemaName}.{TableName} after an interrupted direct import")]
        public static partial void TypedColumnsRecoveryFailed(ILogger logger, Exception exception, string schemaName, string tableName);

        [LoggerMessage(
            EventId = 7449,
            Level = LogLevel.Warning,
            Message = "Failed to drop {SchemaName}.{TableName}, which a failed or cancelled import created")]
        public static partial void CreatedTargetCleanupFailed(ILogger logger, Exception exception, string schemaName, string tableName);

        [LoggerMessage(
            EventId = 7450,
            Level = LogLevel.Warning,
            Message = "Best-effort rollback of import transaction failed after an earlier error")]
        public static partial void TransactionRollbackFailed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 7451,
            Level = LogLevel.Warning,
            Message = "Batch insert failed for {JobId} table={TableName}; falling back to row-by-row insert")]
        public static partial void BatchInsertFallback(ILogger logger, Exception exception, string jobId, string tableName);

        [LoggerMessage(
            EventId = 7452,
            Level = LogLevel.Warning,
            Message = "Best-effort rollback of import savepoint {SavepointName} failed after an earlier error")]
        public static partial void SavepointRollbackFailed(ILogger logger, Exception exception, string savepointName);
    }

    private static partial class ShapefileLog
    {
        [LoggerMessage(
            EventId = 7404,
            Level = LogLevel.Warning,
            Message = "Failed to delete temporary zip file {ZipPath}")]
        public static partial void DeleteZipFailed(ILogger logger, Exception exception, string zipPath);

        [LoggerMessage(
            EventId = 7405,
            Level = LogLevel.Warning,
            Message = "Failed to clean up shapefile scratch directory {ScratchDir}")]
        public static partial void CleanupScratchFailed(ILogger logger, Exception exception, string scratchDir);
    }

    private static partial class GeoPackageLog
    {
        [LoggerMessage(
            EventId = 7406,
            Level = LogLevel.Warning,
            Message = "Failed to clean up GeoPackage scratch directory {ScratchDir}")]
        public static partial void CleanupScratchFailed(ILogger logger, Exception exception, string scratchDir);
    }

    private static partial class KmzLog
    {
        [LoggerMessage(
            EventId = 7409,
            Level = LogLevel.Warning,
            Message = "Failed to delete temporary KMZ file {ZipPath}")]
        public static partial void DeleteZipFailed(ILogger logger, Exception exception, string zipPath);

        [LoggerMessage(
            EventId = 7410,
            Level = LogLevel.Warning,
            Message = "Failed to clean up KMZ scratch directory {ScratchDir}")]
        public static partial void CleanupScratchFailed(ILogger logger, Exception exception, string scratchDir);
    }

    private static partial class FileGdbLog
    {
        [LoggerMessage(
            EventId = 7411,
            Level = LogLevel.Warning,
            Message = "Failed to clean up FileGDB scratch directory {ScratchDir}")]
        public static partial void CleanupScratchFailed(ILogger logger, Exception exception, string scratchDir);
    }

    private static partial class GeoParquetLog
    {
        [LoggerMessage(
            EventId = 7440,
            Level = LogLevel.Warning,
            Message = "Failed to clean up GeoParquet scratch directory {ScratchDir}")]
        public static partial void CleanupScratchFailed(ILogger logger, Exception exception, string scratchDir);

    }
}
