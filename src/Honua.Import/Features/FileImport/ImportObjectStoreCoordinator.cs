// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Security;

namespace Honua.Import.FileImport;

internal static partial class ImportObjectStoreCoordinator
{
    internal const string ReaderUnavailableDetail = "Object store import is not available on this host.";

    internal const string UnsupportedExtensionDetail = "The object does not have a supported import extension.";

    internal sealed record Command
    {
        public required ImportObjectLocation Location { get; init; }

        public required string TableName { get; init; }

        public string? TargetSchema { get; init; }

        public int? SourceSrid { get; init; }

        public int? DatumTransformationWkid { get; init; }

        public string? DatumTransformationName { get; init; }

        public double? CoordinateEpoch { get; init; }

        public int? TargetSrid { get; init; }

        public string? SourceLayer { get; init; }

        public ImportLoadMode LoadMode { get; init; } = ImportLoadMode.CreateOnly;

        public string? KeyField { get; init; }

        public string? OperationInstanceId { get; init; }

        public string? CorrelationId { get; init; }

        public string? AuditId { get; init; }

        public string? ProposalId { get; init; }
    }

    internal sealed record Admission
    {
        public ImportObjectStoreProblem? Problem { get; init; }

        public ImportRequest? Request { get; init; }

        public bool Background { get; init; }

        public long? SizeBytes { get; init; }

        public string? ETag { get; init; }

        public string? AuditSourceUri { get; init; }

        public string? AuditConnectionId { get; init; }

        public required string Outcome { get; init; }

        public bool DeleteLocalFile { get; init; }

        public ImportObjectStoreAudit.Entry ToAudit(string outcome, string? jobId = null) => new()
        {
            SourceUri = AuditSourceUri,
            ETag = ETag,
            SizeBytes = SizeBytes,
            ConnectionId = AuditConnectionId,
            JobId = jobId,
            Outcome = outcome,
        };
    }

    internal sealed record Host
    {
        public required ImportLimits Limits { get; init; }

        public IImportObjectStoreReader? Reader { get; init; }

        public bool CanAcceptBackground { get; init; }

        public required Func<string, SupportedFileFormat?> DetectFormat { get; init; }

        public long? MaxScanBytes { get; init; }
    }

    public static async Task<Admission> EvaluateAsync(
        Command command,
        Host host,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(host);
        if (host.Reader is null)
        {
            return Denied(command.Location, Unavailable(ReaderUnavailableDetail), ImportObjectStoreAudit.Unavailable);
        }

        var (head, headFailure) = await TryHeadAsync(command.Location, host.Reader, cancellationToken)
            .ConfigureAwait(false);
        if (headFailure is not null)
        {
            return headFailure;
        }

        var fileName = ImportObjectStoreFormats.FileNameFor(command.Location.Key, head!.ContentType);
        if (ValidateHeadAndPolicy(command.Location, new ObjectMetadata(head, fileName), host) is { } policyFailure)
        {
            return policyFailure;
        }

        var context = new AdmittedObject(command, fileName, head);
        if (ShouldQueueBackground(fileName, head, host.Limits))
        {
            return BuildBackgroundAdmission(context, host);
        }

        return await StageSynchronousAsync(context, host, cancellationToken).ConfigureAwait(false);
    }

    private sealed record ObjectMetadata(ImportObjectHead Head, string FileName);

    private sealed record AdmittedObject(Command Command, string FileName, ImportObjectHead Head);

    private static async Task<(ImportObjectHead? Head, Admission? Failure)> TryHeadAsync(
        ImportObjectLocation admitted,
        IImportObjectStoreReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await reader.HeadAsync(admitted, cancellationToken).ConfigureAwait(false), null);
        }
        catch (ImportObjectStoreException ex)
        {
            return (null, Denied(admitted, ProblemFor(ex), OutcomeFor(ex)));
        }
    }

    private static Admission? ValidateHeadAndPolicy(
        ImportObjectLocation admitted,
        ObjectMetadata metadata,
        Host host)
    {
        var (head, fileName) = metadata;
        var limits = host.Limits;
        if (head.SizeBytes > limits.MaxObjectStoreImportBytes)
        {
            return DeniedTooLarge(
                admitted,
                head,
                $"The object is {head.SizeBytes} bytes, which exceeds MaxObjectStoreImportBytes ({limits.MaxObjectStoreImportBytes}).");
        }

        if (NameRefusal(fileName) is { } nameRefusal)
        {
            return Denied(admitted, nameRefusal, ImportObjectStoreAudit.Failed, head);
        }

        if (host.DetectFormat(fileName) is not { } format)
        {
            return DeniedUnsupportedFormat(admitted, head);
        }

        return MemoryRefusal(format, head.SizeBytes, limits) is { } refusal
            ? Denied(admitted, refusal, ImportObjectStoreAudit.Failed, head)
            : null;
    }

    private static Admission DeniedUnsupportedFormat(ImportObjectLocation admitted, ImportObjectHead head)
        => Denied(
            admitted,
            new ImportObjectStoreProblem
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Title = "Unsupported import format",
                Detail = UnsupportedExtensionDetail,
            },
            ImportObjectStoreAudit.Failed,
            head);

    private static bool ShouldQueueBackground(string fileName, ImportObjectHead head, ImportLimits limits)
        => ImportObjectStoreFormats.IsArchive(fileName)
            || head.SizeBytes > limits.BackgroundJobThresholdBytes;

    private static Admission BuildBackgroundAdmission(AdmittedObject context, Host host)
    {
        var admitted = context.Command.Location;
        if (!host.CanAcceptBackground)
        {
            return Denied(
                admitted,
                Unavailable(ImportEndpoints.BackgroundImportUnavailableMessage),
                ImportObjectStoreAudit.Unavailable,
                context.Head);
        }

        return new Admission
        {
            Background = true,
            Request = BaseRequest(context.Command, context.FileName, admitted, context.Head),
            SizeBytes = context.Head.SizeBytes,
            ETag = context.Head.ETag,
            AuditSourceUri = admitted.SourceUri,
            AuditConnectionId = admitted.Connection.Id.ToString(),
            Outcome = ImportObjectStoreAudit.Queued,
        };
    }

    private static async Task<Admission> StageSynchronousAsync(
        AdmittedObject context,
        Host host,
        CancellationToken cancellationToken)
    {
        var admitted = context.Command.Location;
        var head = context.Head;
        var fileName = context.FileName;

        var (tempPath, stageFailure) = await CopyToTempFileAsync(context, host, cancellationToken)
            .ConfigureAwait(false);
        if (stageFailure is not null)
        {
            return stageFailure;
        }

        if (await ContentRefusalAsync(new StagedObject(tempPath!, fileName, head), host.MaxScanBytes, cancellationToken)
            .ConfigureAwait(false) is { } contentRefusal)
        {
            return Denied(admitted, contentRefusal, ImportObjectStoreAudit.Failed, head);
        }

        return new Admission
        {
            Request = ClearObjectStore(BaseRequest(context.Command, fileName, admitted, head)) with { LocalFilePath = tempPath },
            SizeBytes = head.SizeBytes,
            ETag = head.ETag,
            AuditSourceUri = admitted.SourceUri,
            AuditConnectionId = admitted.Connection.Id.ToString(),
            Outcome = ImportObjectStoreAudit.Succeeded,
            DeleteLocalFile = true,
        };
    }

    private static async Task<(string? TempPath, Admission? Failure)> CopyToTempFileAsync(
        AdmittedObject context,
        Host host,
        CancellationToken cancellationToken)
    {
        var admitted = context.Command.Location;
        Stream stream;
        try
        {
            stream = await host.Reader!.OpenReadAsync(admitted, context.Head.ETag, cancellationToken).ConfigureAwait(false);
        }
        catch (ImportObjectStoreException ex)
        {
            return (null, Denied(admitted, ProblemFor(ex), OutcomeFor(ex), context.Head));
        }

        var syncLimit = Math.Min(host.Limits.MaxObjectStoreImportBytes, host.Limits.BackgroundJobThresholdBytes);
        var tempPath = PrivateTempFile.NewPath("honua-import-object-", Path.GetExtension(context.FileName));
        var copiedBytes = await CopyStreamAndDisposeAsync(stream, new BoundedCopyTarget(tempPath, syncLimit), cancellationToken)
            .ConfigureAwait(false);
        if (copiedBytes is null)
        {
            TryDelete(tempPath);
            return (null, DeniedTooLarge(admitted, context.Head, $"The object stream exceeded the synchronous limit ({syncLimit} bytes)."));
        }

        return (tempPath, null);
    }

    private sealed record BoundedCopyTarget(string TempPath, long Limit);

    private static async Task<long?> CopyStreamAndDisposeAsync(
        Stream source,
        BoundedCopyTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var file = PrivateTempFile.Create(target.TempPath, FileOptions.Asynchronous, bufferSize: 4096);
            return await BoundedStreamCopy.CopyAsync(
                new BoundedStreamCopyRequest(source, file, target.Limit),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(target.TempPath);
            throw;
        }
        finally
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static Admission DeniedTooLarge(ImportObjectLocation admitted, ImportObjectHead head, string detail)
        => Denied(
            admitted,
            new ImportObjectStoreProblem
            {
                StatusCode = StatusCodes.Status413PayloadTooLarge,
                Title = "Object store source is too large",
                Detail = detail,
                Code = ImportObjectStoreProblems.TooLarge,
            },
            ImportObjectStoreAudit.TooLarge,
            head);

    private static Admission Denied(
        ImportObjectLocation location,
        ImportObjectStoreProblem problem,
        string outcome,
        ImportObjectHead? head = null)
        => new()
        {
            Problem = problem,
            SizeBytes = head?.SizeBytes,
            ETag = head?.ETag,
            AuditSourceUri = location.SourceUri,
            AuditConnectionId = location.Connection.Id.ToString(),
            Outcome = outcome,
        };

    private static ImportRequest BaseRequest(
        Command command,
        string fileName,
        ImportObjectLocation location,
        ImportObjectHead head)
        => new()
        {
            OperationInstanceId = command.OperationInstanceId,
            CorrelationId = command.CorrelationId,
            AuditId = command.AuditId,
            ProposalId = command.ProposalId,
            FileName = fileName,
            SourceKind = "object-store",
            SourceUrl = location.SourceUri,
            TableName = command.TableName,
            TargetSchema = command.TargetSchema,
            SourceSrid = command.SourceSrid,
            DatumTransformationWkid = command.DatumTransformationWkid,
            DatumTransformationName = command.DatumTransformationName,
            CoordinateEpoch = command.CoordinateEpoch,
            TargetSrid = command.TargetSrid,
            SourceLayer = command.SourceLayer,
            LoadMode = command.LoadMode,
            KeyColumns = ImportEndpoints.SplitKeyColumns(command.KeyField),
            ObjectStoreUri = location.SourceUri,
            ObjectStoreETag = head.ETag,
            ObjectStoreConnectionId = location.Connection.Id.ToString(),
            ObjectStoreContentType = head.ContentType,
        };

    private static ImportRequest ClearObjectStore(ImportRequest request)
        => request with
        {
            ObjectStoreUri = null,
            ObjectStoreETag = null,
            ObjectStoreConnectionId = null,
            ObjectStoreContentType = null,
        };

    private static ImportObjectStoreProblem Unavailable(string detail)
        => new()
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable,
            Title = "Service Unavailable",
            Detail = detail,
        };

    private static ImportObjectStoreProblem ProblemFor(ImportObjectStoreException exception)
    {
        var status = exception.Code switch
        {
            ImportObjectStoreProblems.NotFound => StatusCodes.Status404NotFound,
            ImportObjectStoreProblems.Changed => StatusCodes.Status409Conflict,
            ImportObjectStoreProblems.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status403Forbidden,
        };
        var title = exception.Code switch
        {
            ImportObjectStoreProblems.NotFound => "Object store source was not found",
            ImportObjectStoreProblems.Changed => "Object store source changed",
            ImportObjectStoreProblems.Unavailable => "Object store source is temporarily unavailable",
            _ => "Object store source forbidden",
        };
        return new ImportObjectStoreProblem
        {
            StatusCode = status,
            Title = title,
            Detail = exception.Message,
            Code = exception.Code,
        };
    }

    private static string OutcomeFor(ImportObjectStoreException exception)
        => exception.Code switch
        {
            ImportObjectStoreProblems.NotFound => ImportObjectStoreAudit.NotFound,
            ImportObjectStoreProblems.Changed => ImportObjectStoreAudit.Changed,
            ImportObjectStoreProblems.Forbidden or ImportObjectStoreProblems.RequesterPays => ImportObjectStoreAudit.Forbidden,
            _ => ImportObjectStoreAudit.Failed,
        };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort. The caller is already propagating the failure that required this delete.
            _ = ex;
        }
    }
}
