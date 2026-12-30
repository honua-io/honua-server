// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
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
    public async Task ImportLayerAsync_AutoPublishOverwriteCanceledAfterCommit_RefreshesPublishedSnapshot()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportAutoPublishCancelRefresh");
        try
        {
            await SeedPriorTargetAsync(schema);
            using var source = new ReplacementFeatureServerHandler(["CCC"]);
            using var cancellation = new CancellationTokenSource();
            var (service, tracker) = SnapshotTrackingPublishingProxy.Create(() => ReadCodesAsync(schema), () =>
            {
                cancellation.Cancel();
                throw new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27);
            });
            var request = BuildAutoPublishOverwriteRequest(schema);

            await CreateServiceWithPublishing(source, schema, service)
                .ImportLayerAsync(request, progress: null, cancellation.Token);

            tracker.SnapshotCodes.Should().Equal("CCC");
            tracker.RewriteObservedCancelableToken.Should().BeFalse();
            tracker.RefreshObservedCancelableToken.Should().BeFalse();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_AutoPublishOverwriteCanceledDuringPublish_RefreshesPublishedSnapshotWithoutRetry()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportAutoPublishCancelDuringPublish");
        try
        {
            await SeedPriorTargetAsync(schema);
            using var source = new ReplacementFeatureServerHandler(["CCC"]);
            using var cancellation = new CancellationTokenSource();
            var (service, tracker) = SnapshotTrackingPublishingProxy.Create(() => ReadCodesAsync(schema), () =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });

            var result = await CreateServiceWithPublishing(source, schema, service)
                .ImportLayerAsync(BuildAutoPublishOverwriteRequest(schema), progress: null, cancellation.Token);

            result.DataCommitted.Should().BeTrue();
            result.NeedsReview.Should().BeTrue();
            tracker.SnapshotCodes.Should().Equal("CCC");
            tracker.RefreshObservedCancelableToken.Should().BeFalse();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_AutoPublishOverwritePublicationFails_RefreshesPublishedSnapshot()
    {
        var (result, snapshotCodes) = await ImportWithRefusedPublicationAsync(ReadCodesAsync);

        result.DataCommitted.Should().BeTrue();
        snapshotCodes.Should().Equal("CCC");
        result.Warnings.Should().NotContain(ImportFailureCodes.PublishedLayerNotRefreshedMessage);
    }

    [Fact]
    public async Task ImportLayerAsync_AutoPublishOverwritePublicationAndRefreshFail_WarnsThatLayerIsStale()
    {
        var (result, snapshotCodes) = await ImportWithRefusedPublicationAsync(_ => throw new IOException("snapshot unavailable"));

        result.DataCommitted.Should().BeTrue();
        snapshotCodes.Should().Equal("AAA", "BBB");
        result.Warnings.Should().Contain(ImportFailureCodes.PublishedLayerNotRefreshedMessage);
    }

    private async Task<(GeoservicesImportResult Result, string[] SnapshotCodes)> ImportWithRefusedPublicationAsync(
        Func<string, Task<string[]>> readCodes)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportAutoPublishFailureRefresh");
        try
        {
            await SeedPriorTargetAsync(schema);
            using var source = new ReplacementFeatureServerHandler(["CCC"]);
            var (service, tracker) = SnapshotTrackingPublishingProxy.Create(
                () => readCodes(schema),
                () => throw new LayerPublishingException(LayerPublishingErrorKind.Validation, "The layer is not publishable."));

            var result = await CreateServiceWithPublishing(source, schema, service)
                .ImportLayerAsync(BuildAutoPublishOverwriteRequest(schema));
            return (result, tracker.SnapshotCodes);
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
            var (firstService, firstTracker) = SnapshotTrackingPublishingProxy.Create(() => throw new IOException("worker stopped"), () =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
            var request = BuildAutoPublishOverwriteRequest(schema);

            var first = await CreateServiceWithPublishing(firstSource, schema, firstService)
                .ImportLayerAsync(request, progress: null, cancellation.Token);
            first.DataCommitted.Should().BeTrue();
            first.NeedsReview.Should().BeTrue();
            firstTracker.SnapshotCodes.Should().Equal("AAA", "BBB");

            using var unavailableSource = new UnavailableRecoverySource();
            var (retryService, retryTracker) = SnapshotTrackingPublishingProxy.Create(() => ReadCodesAsync(schema));
            var recovered = await CreateServiceWithPublishing(unavailableSource, schema, retryService)
                .ImportLayerAsync(request);

            recovered.DataCommitted.Should().BeTrue();
            recovered.NeedsReview.Should().BeTrue();
            retryTracker.SnapshotCodes.Should().Equal("CCC");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private GeoservicesImportRequest BuildAutoPublishOverwriteRequest(string schema)
        => BuildRequest(schema, overwrite: true) with
        {
            JobId = Guid.NewGuid().ToString("N"),
            AutoPublish = true,
            ServiceName = "planning"
        };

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

#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class SnapshotTrackingPublishingProxy : DispatchProxy
    {
        private Func<Task<string[]>> _readLiveCodes = () => Task.FromResult(Array.Empty<string>());
        private Action? _onPublish;

        public string[] SnapshotCodes { get; private set; } = ["AAA", "BBB"];

        public bool RewriteObservedCancelableToken { get; private set; }

        public bool RefreshObservedCancelableToken { get; private set; }

        public static (ILayerPublishingService Service, SnapshotTrackingPublishingProxy Tracker) Create(
            Func<Task<string[]>> readLiveCodes, Action? onPublish = null)
        {
            var service = DispatchProxy.Create<ILayerPublishingService, SnapshotTrackingPublishingProxy>();
            var tracker = (SnapshotTrackingPublishingProxy)(object)service;
            tracker._readLiveCodes = readLiveCodes;
            tracker._onPublish = onPublish;
            return (service, tracker);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ILayerPublishingService.RequireImportCanBePublishedAsync) => Task.CompletedTask,
            nameof(ILayerPublishingService.RequireImportedTableCanBePublishedAsync) => Task.CompletedTask,
            nameof(ILayerPublishingService.RequirePublishedLayersAccessibleAsync) => Task.CompletedTask,
            nameof(ILayerPublishingService.PublishLayerAsync) => HandlePublish(),
            nameof(ILayerPublishingService.RewritePublishedLayerFieldsAsync) => HandleRewrite(args!),
            nameof(ILayerPublishingService.RefreshMaterializedFeaturesForSourceTableAsync) => HandleRefresh(args!),
            nameof(ILayerPublishingService.ListPublishedLayersAsync) => Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([]),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };

        private Task<PublishedLayerSummary> HandlePublish()
        {
            try
            {
                _onPublish?.Invoke();
                return Task.FromException<PublishedLayerSummary>(
                    new LayerPublishingException(LayerPublishingErrorKind.Conflict, "Already published.", 27));
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<PublishedLayerSummary>(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                return Task.FromException<PublishedLayerSummary>(ex);
            }
        }

        private Task<PublishedLayerSummary?> HandleRewrite(object?[] args)
        {
            var token = (CancellationToken)args[3]!;
            RewriteObservedCancelableToken = token.CanBeCanceled;
            if (token.IsCancellationRequested)
            {
                return Task.FromCanceled<PublishedLayerSummary?>(token);
            }

            var request = (LayerPublishRequest)args[2]!;
            return Task.FromResult<PublishedLayerSummary?>(new PublishedLayerSummary
            {
                StorageLayerId = (int)args[1]!,
                LayerName = request.LayerName,
                Schema = request.Schema,
                Table = request.Table,
                GeometryType = request.GeometryType ?? "POINT",
                Srid = request.Srid ?? 4326,
                ServiceName = request.ServiceName ?? "planning",
                Enabled = true
            });
        }

        private async Task<IReadOnlyList<MaterializedFeatureRefreshResult>> HandleRefresh(object?[] args)
        {
            var token = (CancellationToken)args[3]!;
            RefreshObservedCancelableToken = token.CanBeCanceled;
            token.ThrowIfCancellationRequested();
            SnapshotCodes = await _readLiveCodes();
            return
            [
                new MaterializedFeatureRefreshResult
                {
                    StorageLayerId = 27,
                    LayerName = "Replacement Layer",
                    Schema = (string?)args[1] ?? string.Empty,
                    Table = (string)args[2]!
                }
            ];
        }
    }
#pragma warning restore CA1852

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
