// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportReplacementTests
{
    public enum CommitRecoveryMode { Create, Overwrite }

    [Fact]
    public async Task ImportLayerAsync_AutoPublishOverwriteCanceledAfterCommit_RefreshesPublishedSnapshotAndRetryRefreshes()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportAutoPublishCancelRefresh");
        try
        {
            await SeedPriorTargetAsync(schema);
            using var cancelAfterCommitSource = new ReplacementFeatureServerHandler(["CCC"]);
            using var cancellation = new CancellationTokenSource();
            var publishing = new SnapshotTrackingLayerPublishingService(
                () => ReadCodesAsync(schema),
                onPublish: () =>
                {
                    cancellation.Cancel();
                    throw new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27);
                });
            var request = BuildRequest(schema, overwrite: true) with
            {
                JobId = Guid.NewGuid().ToString("N"),
                AutoPublish = true,
                ServiceName = "planning"
            };

            var service = CreateServiceWithPublishing(cancelAfterCommitSource, schema, publishing);
            await service.ImportLayerAsync(request, progress: null, cancellation.Token);

            publishing.SnapshotCodes.Should().Equal("CCC");
            publishing.RewriteObservedCancelableToken.Should().BeFalse();
            publishing.RefreshObservedCancelableToken.Should().BeFalse();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_AutoPublishOverwriteRestartedAfterCommit_RetryRefreshesPublishedSnapshot()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportAutoPublishRetryRefresh");
        try
        {
            await SeedPriorTargetAsync(schema);
            using var firstSource = new ReplacementFeatureServerHandler(["CCC"]);
            using var cancellation = new CancellationTokenSource();
            var firstPublishing = new SnapshotTrackingLayerPublishingService(
                () => ReadCodesAsync(schema),
                onPublish: () =>
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                });
            var request = BuildRequest(schema, overwrite: true) with
            {
                JobId = Guid.NewGuid().ToString("N"),
                AutoPublish = true,
                ServiceName = "planning"
            };

            var first = await CreateServiceWithPublishing(firstSource, schema, firstPublishing)
                .ImportLayerAsync(request, progress: null, cancellation.Token);
            first.DataCommitted.Should().BeTrue();
            first.NeedsReview.Should().BeTrue();
            firstPublishing.SnapshotCodes.Should().Equal("AAA", "BBB");

            using var unavailableSource = new UnavailableRecoverySource();
            var retryPublishing = new SnapshotTrackingLayerPublishingService(() => ReadCodesAsync(schema));
            var recovered = await CreateServiceWithPublishing(unavailableSource, schema, retryPublishing)
                .ImportLayerAsync(request);

            recovered.DataCommitted.Should().BeTrue();
            recovered.NeedsReview.Should().BeTrue();
            retryPublishing.SnapshotCodes.Should().Equal("CCC");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private GeoservicesImportService CreateServiceWithPublishing(
        HttpMessageHandler handler,
        string targetSchema,
        ILayerPublishingService publishingService)
    {
        var restClient = new GeoServicesRestClient(
            new HttpClient(handler),
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        return new GeoservicesImportService(
            restClient,
            new FixtureConnectionProvider(fixture),
            new NullCrsRegistry(),
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(
                NullLogger<GeoservicesLayerPublicationService>.Instance,
                publishingService),
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(targetSchema));
    }

    private sealed class NullCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    private sealed class SnapshotTrackingLayerPublishingService(
        Func<Task<string[]>> readLiveCodes,
        Action? onPublish = null) : ILayerPublishingService
    {
        public string[] SnapshotCodes { get; private set; } = ["AAA", "BBB"];

        public bool RewriteObservedCancelableToken { get; private set; }

        public bool RefreshObservedCancelableToken { get; private set; }

        public Task<PublishedLayerSummary> PublishLayerAsync(
            string connectionString, LayerPublishRequest request, CancellationToken cancellationToken = default)
        {
            onPublish?.Invoke();
            throw new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27);
        }

        public Task<PublishedLayerSummary?> RewritePublishedLayerFieldsAsync(
            string connectionString, int layerId, LayerPublishRequest request, CancellationToken cancellationToken = default)
        {
            RewriteObservedCancelableToken = cancellationToken.CanBeCanceled;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<PublishedLayerSummary?>(new PublishedLayerSummary
            {
                StorageLayerId = layerId,
                LayerName = request.LayerName,
                Schema = request.Schema,
                Table = request.Table,
                GeometryType = request.GeometryType ?? "POINT",
                Srid = request.Srid,
                ServiceName = request.ServiceName ?? "planning",
                Enabled = true
            });
        }

        public async Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
            string connectionString, string? schema, string table, CancellationToken cancellationToken = default)
        {
            RefreshObservedCancelableToken = cancellationToken.CanBeCanceled;
            cancellationToken.ThrowIfCancellationRequested();
            SnapshotCodes = await readLiveCodes();
            return
            [
                new MaterializedFeatureRefreshResult
                {
                    StorageLayerId = 27,
                    LayerName = "Replacement Layer",
                    Schema = schema ?? string.Empty,
                    Table = table
                }
            ];
        }

        public Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
            string connectionString, string serviceName, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]);

        public Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
            string connectionString, int layerId, string serviceName, bool enabled, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TablePublishValidationResult> ValidateTableForPublishAsync(
            string connectionString, TablePublishValidationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PublishedLayerSummary?> SetLayerEnabledAsync(
            string connectionString, int layerId, string? serviceName, bool enabled, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
            string connectionString, string serviceName, bool enabled, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
            string connectionString, string serviceName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
            string connectionString, int layerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(CommitRecoveryMode.Create)]
    [InlineData(CommitRecoveryMode.Overwrite)]
    public async Task ImportLayerAsync_RestartAfterCommit_ReportsCommittedRowsWithoutReplaying(CommitRecoveryMode mode)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportRestartAfterCommit");
        try
        {
            using var firstSource = new ReplacementFeatureServerHandler(["CCC"]);
            var request = BuildRequest(schema, mode == CommitRecoveryMode.Overwrite) with { JobId = Guid.NewGuid().ToString("N") };
            var first = await CreateService(firstSource, schema).ImportLayerAsync(request, new InterruptAfterCommit());
            first.DataCommitted.Should().BeTrue();

            // A new worker sees a changed source after losing the committed worker's final outcome.
            using var changedSource = new ReplacementFeatureServerHandler(["DDD"]);
            var recovered = await CreateService(changedSource, schema).ImportLayerAsync(request);

            recovered.DataCommitted.Should().BeTrue();
            recovered.NeedsReview.Should().BeTrue();
            recovered.FeatureCount.Should().Be(1);
            (await ReadCodesAsync(schema)).Should().Equal("CCC");
            changedSource.ObjectIdWindowsServed.Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_CommitRejected_RetryDoesNotSeeRolledBackReceipt()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportReceiptRollback");
        try
        {
            using var source = new ReplacementFeatureServerHandler(["CCC"]);
            var request = BuildRequest(schema, overwrite: false) with { JobId = Guid.NewGuid().ToString("N") };
            var rejected = await CreateService(source, schema).ImportLayerAsync(request with
            {
                CommitParticipant = (_, _) => throw new InvalidOperationException("Execution lease lost")
            });
            rejected.DataCommitted.Should().BeFalse();
            (await CreateService(source, schema).RecoverCommittedImportAsync(request)).Should().BeNull();

            using var retrySource = new ReplacementFeatureServerHandler(["DDD"]);
            var retried = await CreateService(retrySource, schema).ImportLayerAsync(request);

            retried.Success.Should().BeTrue(retried.ErrorMessage);
            (await ReadCodesAsync(schema)).Should().Equal("DDD");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task RecoverCommittedImportAsync_CommittedRows_RecoversWithoutSourceAccess()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportReceiptLookup");
        try
        {
            using var source = new ReplacementFeatureServerHandler(["CCC"]);
            var request = BuildRequest(schema, overwrite: false) with { JobId = Guid.NewGuid().ToString("N") };
            var imported = await CreateService(source, schema).ImportLayerAsync(request);
            imported.DataCommitted.Should().BeTrue();
            using var unavailableSource = new UnavailableRecoverySource();

            var recovered = await CreateService(unavailableSource, schema).RecoverCommittedImportAsync(request);

            recovered.Should().NotBeNull();
            recovered!.DataCommitted.Should().BeTrue();
            recovered.NeedsReview.Should().BeTrue();
            recovered.FeatureCount.Should().Be(1);
            (await ReadCodesAsync(schema)).Should().Equal("CCC");

            var mismatchedIdentity = async () => await CreateService(unavailableSource, schema)
                .RecoverCommittedImportAsync(request with { LayerId = request.LayerId + 1 });
            await mismatchedIdentity.Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task RecoverCommittedImportAsync_ActiveWriter_RefusesUncommittedClassification()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportRecoveryActiveWriter");
        try
        {
            await using var writer = await fixture.DataSource.OpenConnectionAsync();
            await using var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@key, 0))", writer);
            acquire.Parameters.AddWithValue("key", $"honua.geoservices-import:\"{schema}\".\"{TableName}\"");
            await acquire.ExecuteNonQueryAsync();
            try
            {
                using var source = new UnavailableRecoverySource();
                var request = BuildRequest(schema, overwrite: false) with { JobId = Guid.NewGuid().ToString("N") };
                var recover = async () => await CreateService(source, schema).RecoverCommittedImportAsync(request);
                await recover.Should().ThrowAsync<InvalidOperationException>().WithMessage("*active target writer*");
            }
            finally
            {
                await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", writer);
                await release.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private sealed class UnavailableRecoverySource : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Recovery must not contact the source.");
    }

    private sealed class InterruptAfterCommit : IProgress<GeoservicesImportProgress>
    {
        public void Report(GeoservicesImportProgress value)
        {
            if (value.Status is GeoservicesImportStatus.Completed or GeoservicesImportStatus.NeedsReview)
            {
                throw new IOException("Worker lost final outcome after data commit");
            }
        }
    }
}
