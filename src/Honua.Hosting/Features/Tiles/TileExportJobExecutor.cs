// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Tiles;

internal interface ITileExportPackageProducer
{
    bool CanProduce(TileExportJobPlan plan);

    Task ProduceAsync(TileExportJobPlan plan, Stream destination, CancellationToken cancellationToken);
}

internal interface ITileExportSourceFence
{
    TileExportSourceKind SourceKind { get; }

    ValueTask<bool> IsAvailableAsync(TileExportJobPlan plan, CancellationToken cancellationToken);

    // True when the source can change without a new metadata revision, so its package must not be reused by a later job.
    ValueTask<bool> ReadsLiveSourceAsync(TileExportJobPlan plan, CancellationToken cancellationToken)
        => ValueTask.FromResult(false);
}

internal sealed partial class TileExportJobExecutor(
    ICloudFileStorage storage,
    IEnumerable<ITileExportPackageProducer> producers,
    IEnumerable<ITileExportSourceFence> sourceFences,
    TimeProvider timeProvider,
    ILogger<TileExportJobExecutor> logger,
    IServiceScopeFactory? scopeFactory = null) : IJobExecutor
{
    public ExecutionJobKind Kind => ExecutionJobKind.TileExport;

    public IReadOnlySet<string> AcceptedRuntimeProfiles { get; } =
        ImmutableHashSet.Create(StringComparer.Ordinal, TileExportExecutionSpecBuilder.RuntimeProfile);

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        if (!TileExportExecutionSpecBuilder.TryParse(job.Spec.Parameters, out var plan, out var parseError))
            return JobExecutionResult.Failed(parseError ?? "Invalid tile-export job plan.");

        if (job.Audit.SubmitterSecurityContext is not { } submitter)
            return JobExecutionResult.Failed("Tile-export job has no submitter security context.");

        var security = await ResolveExecutionSecurityAsync(submitter, cancellationToken).ConfigureAwait(false);
        if (security.FailureReason is not null)
            return JobExecutionResult.Failed(security.FailureReason);

        var effectiveSubmitter = security.Submitter;
        using var securityScope = JobSecurityScope.Begin(effectiveSubmitter);

        var parsedPlan = plan!;
        var matchingFences = sourceFences.Where(candidate => candidate.SourceKind == parsedPlan.SourceKind).Take(2).ToArray();
        if (matchingFences.Length != 1 ||
            !await matchingFences[0].IsAvailableAsync(parsedPlan, cancellationToken).ConfigureAwait(false))
        {
            return JobExecutionResult.Failed("Pinned tile-export source is unavailable or has changed.");
        }

        var freshMapRender = await RequiresFreshMapRenderAsync(parsedPlan, cancellationToken).ConfigureAwait(false)
            || await matchingFences[0].ReadsLiveSourceAsync(parsedPlan, cancellationToken).ConfigureAwait(false);
        var artifactIdentity = TileExportArtifactIdentity.Compute(parsedPlan, effectiveSubmitter, security.ActiveSchema);
        if (freshMapRender)
        {
            // Policy-controlled map packages, and packages of layers read from a customer's table, are
            // rendered per job so current read policies and rows are used; their object keys retain
            // the submission boundary.
            artifactIdentity = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{artifactIdentity}:{job.OperationId}")));
        }
        var artifactKey = $"tile-exports/{artifactIdentity}.{TileExportArtifactIdentity.GetExtension(parsedPlan.PackageFormat)}";
        var existing = freshMapRender ? null
            : await storage.GetMetadataAsync(artifactKey, cancellationToken).ConfigureAwait(false);
        if (!freshMapRender && IsReusable(existing, parsedPlan, artifactIdentity))
        {
            await context.ReportProgressAsync(100, "Reused existing tile package", cancellationToken).ConfigureAwait(false);
            await context.PublishArtifactAsync(artifactKey, cancellationToken).ConfigureAwait(false);
            return JobExecutionResult.Succeeded();
        }

        var matchingProducers = producers.Where(candidate => candidate.CanProduce(parsedPlan)).Take(2).ToArray();
        if (matchingProducers.Length == 0)
            return JobExecutionResult.Failed("No tile-export package producer can execute this plan.");
        if (matchingProducers.Length > 1)
            return JobExecutionResult.Failed("Multiple tile-export package producers matched this plan.");

        var producer = matchingProducers[0];

        var temporaryPath = PrivateTempFile.NewPath("honua-tile-export-", ".tmp");
        try
        {
            await context.ReportProgressAsync(0, "Generating tile package", cancellationToken).ConfigureAwait(false);
            await using var temporaryFile = new FileStream(temporaryPath,
                PrivateTempFile.ApplyPrivateCreateNew(new FileStreamOptions
                {
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    BufferSize = 64 * 1024,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                }));
            await using (var bounded = new BoundedWriteStream(temporaryFile, parsedPlan.MaxArtifactBytes, leaveOpen: true))
            {
                await producer.ProduceAsync(parsedPlan, bounded, cancellationToken).ConfigureAwait(false);
                await bounded.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (temporaryFile.Length == 0)
                return JobExecutionResult.Failed("Tile-export package producer emitted an empty artifact.");

            temporaryFile.Position = 0;
            await context.ReportProgressAsync(90, "Publishing tile package", cancellationToken).ConfigureAwait(false);
            var upload = await storage.UploadAsync(new FileUploadRequest
            {
                Content = temporaryFile,
                FileName = Path.GetFileName(artifactKey),
                ContentType = parsedPlan.PackageFormat == TileExportPackageFormat.Zip
                    ? "application/zip"
                    : "application/octet-stream",
                SizeBytes = temporaryFile.Length,
                TimeToLive = TimeSpan.FromSeconds(parsedPlan.RetentionSeconds),
                ObjectKeyOverride = artifactKey,
                Metadata = ImmutableDictionary<string, string>.Empty
                    .Add(TileExportArtifactIdentity.IdentityMetadataKey, artifactIdentity)
                    .Add("honua-job-kind", ExecutionJobKind.TileExport.ToString())
            }, cancellationToken).ConfigureAwait(false);

            if (!upload.Success || upload.File is null)
                return JobExecutionResult.Failed(upload.ErrorMessage ?? "Tile-export artifact upload failed.");

            await context.PublishArtifactAsync(upload.File.FileId, cancellationToken).ConfigureAwait(false);
            await context.ReportProgressAsync(100, "Tile package ready", cancellationToken).ConfigureAwait(false);
            return JobExecutionResult.Succeeded();
        }
        catch (TileExportArtifactLimitExceededException exception)
        {
            return JobExecutionResult.Failed(exception.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional: this is the job-execution boundary; any producer/storage failure not
        // already handled above must resolve to a failed JobExecutionResult (per the
        // canonical job runtime contract) rather than throw out of the executor.
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.ExecutionFailed(logger, context.OperationId, exception);
            return JobExecutionResult.Failed("Tile-export package generation failed.");
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException exception)
            {
                Log.CleanupFailed(logger, context.OperationId, exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                Log.CleanupFailed(logger, context.OperationId, exception);
            }
        }
    }

    private async Task<bool> RequiresFreshMapRenderAsync(TileExportJobPlan plan, CancellationToken cancellationToken)
    {
        if (plan.SourceKind != TileExportSourceKind.Map)
            return false;
        if (scopeFactory is null)
            return true;
        await using var scope = scopeFactory.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetService<IRlsPolicyStore>();
        var masks = scope.ServiceProvider.GetService<IFieldMaskPolicyStore>();
        return rows is null || masks is null
            || (await rows.ListPoliciesAsync(cancellationToken).ConfigureAwait(false)).Count > 0
            || (await masks.ListPoliciesAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    private async Task<ResolvedExecutionSecurity> ResolveExecutionSecurityAsync(
        JobSecurityContext submitter,
        CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            return new ResolvedExecutionSecurity(submitter, TileExportArtifactIdentity.ResolveActiveSchema(submitter), null);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var revalidated = await RevalidateSubmitterMembershipAsync(scope.ServiceProvider, submitter, cancellationToken)
            .ConfigureAwait(false);
        if (revalidated.FailureReason is not null)
        {
            return revalidated;
        }

        var schemaContext = scope.ServiceProvider.GetService<ISchemaContext>();
        var activeSchema = TileExportArtifactIdentity.ResolveActiveSchema(revalidated.Submitter, schemaContext?.CurrentSchema);
        return revalidated with { ActiveSchema = activeSchema };
    }

    private static async Task<ResolvedExecutionSecurity> RevalidateSubmitterMembershipAsync(
        IServiceProvider services,
        JobSecurityContext submitter,
        CancellationToken cancellationToken)
    {
        var membershipSource = services.GetService<IPrincipalMembershipSource>();
        if (membershipSource is null)
        {
            return new ResolvedExecutionSecurity(submitter, null, null);
        }

        var rbacOptions = services.GetService<IOptions<RbacOptions>>()?.Value ?? new RbacOptions();
        var revalidation = await JobSecurityContextCapture
            .RevalidateRoleMembershipAsync(submitter, membershipSource, rbacOptions, cancellationToken)
            .ConfigureAwait(false);
        if (revalidation.Status == JobSecurityContextMembershipStatus.Inactive)
        {
            return new ResolvedExecutionSecurity(submitter, null, "The submitter identity is no longer active; tile export cannot proceed.");
        }

        if (revalidation.Status == JobSecurityContextMembershipStatus.ManagedUnresolved || revalidation.HasRemovedRoles)
        {
            return new ResolvedExecutionSecurity(submitter, null, "The submitter's current role membership no longer authorizes this tile export.");
        }

        return new ResolvedExecutionSecurity(revalidation.Context, null, null);
    }

    private readonly record struct ResolvedExecutionSecurity(
        JobSecurityContext Submitter,
        string? ActiveSchema,
        string? FailureReason);

    private bool IsReusable(CloudFile? file, TileExportJobPlan plan, string expectedIdentity)
    {
        var minimumExpiry = timeProvider.GetUtcNow().AddSeconds(plan.RetentionSeconds);
        return file is
        {
            SizeBytes: > 0,
            ExpiresAt: { } expiresAt
        } &&
        file.SizeBytes <= plan.MaxArtifactBytes &&
        // Retention is intentionally outside content identity. Reuse is safe only when the
        // existing object covers the complete requested horizon; equality is sufficient.
        expiresAt >= minimumExpiry &&
        file.Metadata.TryGetValue(TileExportArtifactIdentity.IdentityMetadataKey, out var identity) &&
        string.Equals(identity, expectedIdentity, StringComparison.Ordinal);
    }

    private sealed class BoundedWriteStream(Stream inner, long maximumBytes, bool leaveOpen) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken)
            => inner.FlushAsync(cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureCapacity(count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureCapacity(buffer.Length);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            EnsureCapacity(count);
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            EnsureCapacity(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !leaveOpen)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void EnsureCapacity(int writeCount)
        {
            if (writeCount < 0 || inner.Position > maximumBytes - writeCount)
                throw new TileExportArtifactLimitExceededException(maximumBytes);
        }
    }

    private sealed class TileExportArtifactLimitExceededException(long limit)
        : IOException($"Tile-export artifact limit of {limit} bytes was exceeded.");

    private static partial class Log
    {
        [LoggerMessage(9260, LogLevel.Error, "Tile-export job {OperationId} failed")]
        internal static partial void ExecutionFailed(ILogger logger, string operationId, Exception exception);

        [LoggerMessage(9261, LogLevel.Warning, "Could not delete tile-export temporary file for job {OperationId}")]
        internal static partial void CleanupFailed(ILogger logger, string operationId, Exception exception);
    }
}
