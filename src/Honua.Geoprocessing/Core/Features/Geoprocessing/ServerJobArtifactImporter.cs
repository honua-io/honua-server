// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Security;
using Honua.Geoprocessing.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Geoprocessing;

internal sealed record ServerJobArtifactImportCommand(
    string IntentId,
    string TenantId,
    string ActorId,
    string Schema,
    string Table,
    DatasetImportServerJobArtifactReference Reference,
    int TargetSrid,
    int? SourceSrid)
{
    internal ServerJobArtifactStagePreview? StagePreview { get; init; }
}

internal sealed class MemoryServerJobArtifactImportLedger : IServerJobArtifactImportLedger
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Func<string, string, bool>? _isReferenced;
    private readonly Func<string, string, bool>? _isOwned;

    internal MemoryServerJobArtifactImportLedger(
        Func<string, string, bool>? isReferenced = null,
        Func<string, string, bool>? isOwned = null)
    {
        _isReferenced = isReferenced;
        _isOwned = isOwned;
    }

    public async Task<ServerJobArtifactImportReceipt> GetOrImportAsync(
        ServerJobArtifactImportScope scope,
        Func<IServerJobArtifactImportAttempt, CancellationToken, Task<ServerJobArtifactImportReceipt>> import,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(import);
        var key = scope.TenantId + "\n" + scope.ActorId + "\n" + scope.IntentId;
        var gate = _gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                return ResolveExistingReceipt(existing, scope);
            }

            var receipt = await import(MemoryAttempt.Instance, cancellationToken).ConfigureAwait(false);
            var entry = new Entry { Fingerprint = scope.Fingerprint, LogicalTable = scope.Table, Receipt = receipt };
            if (!_entries.TryAdd(key, entry))
            {
                return _entries.TryGetValue(key, out existing)
                    ? ResolveExistingReceipt(existing, scope)
                    : throw new ServerJobArtifactImportConflictException(scope.IntentId);
            }

            return receipt;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ServerJobArtifactImportDiscardReceipt> DiscardAsync(
        ServerJobArtifactImportDiscardScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var key = scope.TenantId + "\n" + scope.ActorId + "\n" + scope.IntentId;
        var gate = _gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_entries.TryGetValue(key, out var existing))
            {
                throw new ServerJobArtifactImportNotFoundException(scope.IntentId);
            }

            if (existing.Discarded)
            {
                return BuildAlreadyDiscardedReceipt(existing);
            }

            EnsureDiscardPermitted(existing, scope);
            _entries[key] = existing with { Discarded = true };
            return BuildFreshDiscardReceipt(existing);
        }
        finally
        {
            gate.Release();
        }
    }

    private static ServerJobArtifactImportReceipt ResolveExistingReceipt(Entry existing, ServerJobArtifactImportScope scope)
    {
        if (existing.Discarded)
        {
            throw new ServerJobArtifactImportDiscardedException(scope.IntentId);
        }

        if (!string.Equals(existing.Fingerprint, scope.Fingerprint, StringComparison.Ordinal))
        {
            throw new ServerJobArtifactImportConflictException(scope.IntentId);
        }

        return existing.Receipt;
    }

    private void EnsureDiscardPermitted(Entry existing, ServerJobArtifactImportDiscardScope scope)
    {
        var ownedByName = existing.LogicalTable.StartsWith("staged_", StringComparison.Ordinal)
            && string.Equals(existing.LogicalTable, scope.ExpectedTable, StringComparison.Ordinal)
            && (string.Equals(existing.Receipt.PhysicalTable, scope.ExpectedTable, StringComparison.Ordinal)
                || string.Equals(existing.Receipt.PhysicalTable, "imported_" + scope.ExpectedTable, StringComparison.Ordinal));
        if (!ownedByName || (_isOwned is not null && !_isOwned(existing.Receipt.Schema, existing.Receipt.PhysicalTable)))
        {
            throw new ServerJobArtifactImportNotOwnedException(existing.Receipt.Schema, existing.Receipt.PhysicalTable);
        }

        if (_isReferenced is not null && _isReferenced(existing.Receipt.Schema, existing.Receipt.PhysicalTable))
        {
            throw new ServerJobArtifactImportReferencedException(existing.Receipt.Schema, existing.Receipt.PhysicalTable);
        }
    }

    private static ServerJobArtifactImportDiscardReceipt BuildFreshDiscardReceipt(Entry existing) => new()
    {
        IntentId = existing.Receipt.IntentId,
        Schema = existing.Receipt.Schema,
        Table = existing.LogicalTable,
        PhysicalTable = existing.Receipt.PhysicalTable,
        AlreadyDiscarded = false,
    };

    private static ServerJobArtifactImportDiscardReceipt BuildAlreadyDiscardedReceipt(Entry existing) => new()
    {
        IntentId = existing.Receipt.IntentId,
        Schema = existing.Receipt.Schema,
        Table = existing.LogicalTable,
        PhysicalTable = existing.Receipt.PhysicalTable,
        AlreadyDiscarded = true,
    };

    private sealed record Entry
    {
        public required string Fingerprint { get; init; }
        public required string LogicalTable { get; init; }
        public required ServerJobArtifactImportReceipt Receipt { get; init; }
        public bool Discarded { get; init; }
    }

    private sealed class MemoryAttempt : IServerJobArtifactImportAttempt
    {
        internal static readonly MemoryAttempt Instance = new();

        public ImportCommitParticipant Participant { get; } = static (_, _) => ValueTask.CompletedTask;

        public void Prepare(ServerJobArtifactImportReceiptPrototype prototype)
        {
            ArgumentNullException.ThrowIfNull(prototype);
        }
    }
}

internal static partial class ServerJobArtifactImporter
{
    internal const long MaximumInlineBytes = 16L * 1024 * 1024;
    internal const string ImportFileName = "job-artifact.geojson";

    internal static async Task<ServerJobArtifactImportReceipt> ImportAsync(
        ServerJobArtifactImportCommand command,
        ClaimsPrincipal principal,
        IGeoprocessingJobService jobs,
        IFileImportService imports,
        IServerJobArtifactImportLedger ledger,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(imports);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(services);
        ValidateCommand(command);
        ValidatePreviewBinding(command);
        var fingerprint = ImportFingerprint(command);
        try
        {
            var receipt = await ledger.GetOrImportAsync(
                new ServerJobArtifactImportScope(
                    command.TenantId,
                    command.ActorId,
                    command.IntentId,
                    fingerprint,
                    command.Schema,
                    command.Table),
                (attempt, token) => ImportNewAsync(command, principal, jobs, imports, services, attempt, token),
                cancellationToken).ConfigureAwait(false);
            await RefreshPublishedLayersAsync(receipt, services, cancellationToken).ConfigureAwait(false);
            return receipt;
        }
        catch (ServerJobArtifactImportConflictException)
        {
            throw new GeoprocessingIdempotencyConflictException(command.IntentId);
        }
        catch (ServerJobArtifactImportDiscardedException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
        catch (ServerJobArtifactImportInProgressException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
        catch (ServerJobArtifactImportIncompleteException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
    }

    // A replayed import refreshes too, so a refresh that failed after the first commit is retried.
    private static async Task RefreshPublishedLayersAsync(
        ServerJobArtifactImportReceipt receipt, IServiceProvider services, CancellationToken cancellationToken)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(ServerJobArtifactImporter)) ?? NullLogger.Instance;
        await ImportedSnapshotRefresher.RefreshAsync(
            new(services, exception => ServerJobArtifactImporterLog.PublishedLayersNotRefreshed(logger, exception, receipt.Schema, receipt.PhysicalTable)),
            new ImportedSnapshotRefresher.ImportedTable(receipt.Schema, receipt.PhysicalTable),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ServerJobArtifactImportDiscardReceipt> DiscardAsync(
        ServerJobArtifactImportDiscardScope scope,
        IServerJobArtifactImportLedger ledger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(ledger);
        RequireToken(scope.TenantId, "tenant");
        RequireToken(scope.ActorId, "actor");
        RequireToken(scope.IntentId, "intentId");
        RequireIdentifier(scope.ExpectedTable, "table");
        try
        {
            return await ledger.DiscardAsync(scope, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerJobArtifactImportNotFoundException exception)
        {
            throw new GeoprocessingNotFoundException(exception.Message);
        }
        catch (ServerJobArtifactImportInProgressException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
        catch (ServerJobArtifactImportIncompleteException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
        catch (ServerJobArtifactImportReferencedException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
        catch (ServerJobArtifactImportNotOwnedException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
        catch (ImportTableOwnershipException exception)
        {
            throw new GeoprocessingPreconditionFailedException(exception.Message);
        }
    }

    internal static int ResolveSourceSrid(string crsState, int? producerSrid, int? requested)
    {
        if (crsState == "known" && producerSrid is > 0)
        {
            if (requested is not null && requested != producerSrid)
            {
                throw new GeoprocessingValidationException(
                    "The source SRID conflicts with the verified producer output. Select a target SRID to transform it.");
            }

            return producerSrid.Value;
        }

        if (crsState == "unknown" && producerSrid is null && requested is > 0)
        {
            return requested.Value;
        }

        throw new GeoprocessingValidationException(
            "This output has no verified producer CRS. Explicitly choose its source SRID before importing.");
    }

    private static async Task<ServerJobArtifactImportReceipt> ImportNewAsync(
        ServerJobArtifactImportCommand command,
        ClaimsPrincipal principal,
        IGeoprocessingJobService jobs,
        IFileImportService imports,
        IServiceProvider services,
        IServerJobArtifactImportAttempt attempt,
        CancellationToken cancellationToken)
    {
        var authorized = await ReadAuthorizedAsync(
            command, principal, jobs, services, imports.Limits.MaxMemoryBytes, cancellationToken).ConfigureAwait(false);
        await using (authorized.Content.ConfigureAwait(false))
        {
            var latest = await ReadJobAsync(command.Reference.JobId, principal, jobs, cancellationToken).ConfigureAwait(false);
            if (!SameBinding(latest, authorized.Job, authorized.RawReference))
            {
                throw new GeoprocessingPreconditionFailedException(
                    "The job artifact changed before import. Read the original result again.");
            }

            var sourceSrid = ResolveSourceSrid(
                authorized.Summary.SpatialReference.State,
                authorized.Summary.SpatialReference.Srid,
                command.SourceSrid);
            ValidatePreviewContent(command.StagePreview, authorized.Summary, sourceSrid);
            attempt.Prepare(new ServerJobArtifactImportReceiptPrototype(
                sourceSrid,
                command.TargetSrid,
                authorized.Summary.Sha256,
                authorized.Summary.SpatialReference.State));
            authorized.Content.Position = 0;
            var result = await imports.ImportFileAsync(
                new ImportRequest
                {
                    FileStream = authorized.Content,
                    TenantId = command.TenantId,
                    FileName = ImportFileName,
                    TableName = command.Table,
                    TargetSchema = command.Schema,
                    SourceKind = DatasetImportSourceKinds.ServerJobArtifact,
                    SourceSrid = sourceSrid,
                    TargetSrid = command.TargetSrid,
                    LoadMode = ImportLoadMode.CreateValidated,
                    CommitParticipant = attempt.Participant,
                },
                cancellationToken).ConfigureAwait(false);
            if (!result.Success)
            {
                throw new GeoprocessingPreconditionFailedException(
                    result.ErrorMessage ?? "The job artifact could not be imported.");
            }

            if (result.FailedFeatureCount > 0)
            {
                throw new GeoprocessingPreconditionFailedException(
                    $"The job artifact import rejected {result.FailedFeatureCount} row(s); complete import is required.");
            }

            return new ServerJobArtifactImportReceipt(
                command.IntentId,
                result.Schema ?? command.Schema,
                result.PhysicalTableName ?? result.TableName,
                result.PhysicalTableName ?? result.TableName,
                result.FeatureCount,
                sourceSrid,
                command.TargetSrid,
                authorized.Summary.Sha256,
                authorized.Summary.SpatialReference.State);
        }
    }

    private static async Task<AuthorizedContent> ReadAuthorizedAsync(
        ServerJobArtifactImportCommand command,
        ClaimsPrincipal principal,
        IGeoprocessingJobService jobs,
        IServiceProvider services,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var reference = command.Reference;
        var job = await ReadJobAsync(reference.JobId, principal, jobs, cancellationToken).ConfigureAwait(false);
        if (job.Status != ExecutionJobStatus.Succeeded || job.Spec.Kind != ExecutionJobKind.Geoprocessing)
        {
            throw new GeoprocessingPreconditionFailedException(
                $"Job '{reference.JobId}' did not complete successfully; its artifact cannot be imported.");
        }

        if (job.Version <= 0 || $"{job.OperationId}:v{job.Version}" != reference.ResultPackageId)
        {
            throw new GeoprocessingNotFoundException(
                $"Result package '{reference.ResultPackageId}' does not match the completed job.");
        }

        if (!TryParseArtifactOrdinal(reference, out var ordinal)
            || ordinal > job.ArtifactReferences.Count)
        {
            throw new GeoprocessingNotFoundException(
                $"Artifact '{reference.ArtifactId}' was not found on the completed job.");
        }

        var raw = job.ArtifactReferences[ordinal - 1];
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        if (!string.Equals(digest, reference.ReferenceSha256, StringComparison.Ordinal))
        {
            var matched = job.ArtifactReferences.FirstOrDefault(candidate =>
                string.Equals(
                    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(candidate))),
                    reference.ReferenceSha256,
                    StringComparison.Ordinal));
            if (matched is null)
            {
                throw new GeoprocessingPreconditionFailedException(
                    "The artifact reference does not match the completed job output.");
            }

            raw = matched;
        }

        if (!SupportsImportEnvelope(raw))
        {
            throw new GeoprocessingValidationException(
                "The job artifact is not an inline feature document, verified brokered GeoJSON artifact, or shared feature stream. URIs and filesystem paths are not import sources.");
        }

        FileStream? stream = null;
        try
        {
#pragma warning disable CA2000 // Ownership moves to the returned AuthorizedContent; the finally block disposes it otherwise.
            stream = PrivateTempFile.CreateScratch("honua-job-artifact-", null, 65536);
#pragma warning restore CA2000
            var summary = await GeoprocessingImportArtifactWriter.WriteAsync(
                raw,
                job,
                stream,
                services.GetService<IGeoprocessingFeatureStreamReader>(),
                maximumBytes,
                MaximumInlineBytes,
                cancellationToken,
                services.GetService<Honua.Core.Features.Infrastructure.Abstractions.ICloudFileStorage>()).ConfigureAwait(false);
            if (summary.SpatialReference.State == "mixed" || summary.FeatureCount <= 0)
            {
                throw new GeoprocessingValidationException(
                    "A nonempty output with one coordinate frame is required. Mixed coordinate frames cannot be imported together.");
            }

            var content = new AuthorizedContent(job, raw, stream, summary);
            stream = null;
            return content;
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool SameBinding(ExecutionJobRecord latest, ExecutionJobRecord original, string rawReference)
        => latest.OperationId == original.OperationId
            && latest.Version == original.Version
            && latest.Status == ExecutionJobStatus.Succeeded
            && latest.ArtifactReferences.Contains(rawReference, StringComparer.Ordinal);

    private static async Task<ExecutionJobRecord> ReadJobAsync(
        string jobId,
        ClaimsPrincipal principal,
        IGeoprocessingJobService jobs,
        CancellationToken cancellationToken)
        => await jobs.GetJobAsync(jobId, principal, cancellationToken).ConfigureAwait(false);

    internal static bool SupportsImportEnvelope(string? reference)
        => !string.IsNullOrWhiteSpace(reference)
            && (reference.StartsWith(FeatureCollectionArtifact.DataUriPrefix, StringComparison.Ordinal)
                    && reference.Length <= FeatureCollectionArtifact.DataUriPrefix.Length + (MaximumInlineBytes + 2) / 3 * 4
                || DurableFeatureStream.TryParse(reference, out _)
                || IsImportableCustomGeoJsonArtifact(reference));

    private static bool IsImportableCustomGeoJsonArtifact(string reference)
        => Honua.Geoprocessing.CustomCode.CustomCodeArtifactDescriptor.TryParse(reference, out var custom)
            && custom is not null
            && string.Equals(custom.State, "available", StringComparison.Ordinal)
            && !string.Equals(custom.Name, Honua.Geoprocessing.CustomCode.HarnessEvents.FileName, StringComparison.Ordinal)
            && (custom.Name.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase)
                || string.Equals(custom.ContentType, "application/geo+json", StringComparison.OrdinalIgnoreCase));

    private static bool TryParseArtifactOrdinal(DatasetImportServerJobArtifactReference reference, out int ordinal)
    {
        ordinal = 0;
        var prefix = reference.JobId + ":artifact:";
        if (!reference.ArtifactId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = reference.ArtifactId.AsSpan(prefix.Length);
        if (suffix.Length == 0 || suffix.Length > 9 || suffix[0] == '0')
        {
            return false;
        }

        return int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out ordinal) && ordinal > 0;
    }

    private static void ValidateCommand(ServerJobArtifactImportCommand command)
    {
        RequireToken(command.IntentId, "intentId");
        RequireToken(command.TenantId, "tenant");
        RequireToken(command.ActorId, "actor");
        RequireToken(command.Reference.TargetId, "targetId");
        RequireJobId(command.Reference.JobId);
        if (command.Reference.ResultPackageId != command.Reference.JobId + ":v" + PositiveSuffix(command.Reference.ResultPackageId, command.Reference.JobId + ":v"))
        {
            throw new GeoprocessingValidationException("resultPackageId must be the job id plus a positive version.");
        }

        _ = TryParseArtifactOrdinal(command.Reference, out var ordinal);
        if (ordinal <= 0)
        {
            throw new GeoprocessingValidationException("artifactId must be the job id plus a positive artifact ordinal.");
        }

        if (command.Reference.ReferenceSha256 is not { Length: 64 }
            || command.Reference.ReferenceSha256.Any(static character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
        {
            throw new GeoprocessingValidationException("referenceSha256 must be a lowercase SHA-256 digest of the server artifact reference.");
        }

        RequireIdentifier(command.Schema, "schema");
        RequireIdentifier(command.Table, "table");
        if (command.TargetSrid <= 0)
        {
            throw new GeoprocessingValidationException("targetSrid must be a positive SRID.");
        }

        if (command.SourceSrid is <= 0)
        {
            throw new GeoprocessingValidationException("sourceSrid must be a positive SRID when it is set.");
        }
    }

    private static string PositiveSuffix(string value, string prefix)
    {
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new GeoprocessingValidationException("resultPackageId must be the job id plus a positive version.");
        }

        var suffix = value.AsSpan(prefix.Length);
        if (suffix.Length == 0 || suffix.Length > 9 || suffix[0] == '0'
            || !int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0)
        {
            throw new GeoprocessingValidationException("resultPackageId must be the job id plus a positive version.");
        }

        return version.ToString(CultureInfo.InvariantCulture);
    }

    private static void RequireJobId(string jobId)
    {
        if (jobId.Length is < 1 or > 128
            || !jobId.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw new GeoprocessingValidationException("jobId must be a canonical job identity, not a URI or path.");
        }
    }

    private static void RequireToken(string value, string name)
    {
        if (value.Length is < 1 or > 128
            || value.Contains('/', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Contains("..", StringComparison.Ordinal)
            || value.Any(static character => char.IsControl(character) || !char.IsAscii(character)))
        {
            throw new GeoprocessingValidationException($"{name} must be a bounded canonical identity.");
        }
    }

    private static void RequireIdentifier(string value, string name)
    {
        if (value.Length is < 1 or > 63
            || !char.IsAsciiLetter(value[0]) && value[0] != '_'
            || value.Any(static character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
        {
            throw new GeoprocessingValidationException($"{name} must be a SQL identifier, not a path.");
        }
    }

    private static string Fingerprint(ServerJobArtifactImportCommand command)
    {
        var text = string.Join(
            "\n",
            command.TenantId,
            command.Reference.TargetId,
            command.Reference.JobId,
            command.Reference.ResultPackageId,
            command.Reference.ArtifactId,
            command.Reference.ReferenceSha256,
            command.Schema,
            command.Table,
            command.TargetSrid.ToString(CultureInfo.InvariantCulture),
            command.SourceSrid?.ToString(CultureInfo.InvariantCulture) ?? "");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private sealed class AuthorizedContent(
        ExecutionJobRecord job,
        string rawReference,
        FileStream content,
        GeoprocessingImportContentSummary summary)
    {
        internal ExecutionJobRecord Job { get; } = job;
        internal string RawReference { get; } = rawReference;
        internal FileStream Content { get; } = content;
        internal GeoprocessingImportContentSummary Summary { get; } = summary;
    }
}
