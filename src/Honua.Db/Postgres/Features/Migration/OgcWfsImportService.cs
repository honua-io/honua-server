// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Geometry;
using Honua.Db.Postgres.Features.Geoprocessing;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class OgcWfsImportService : IOgcWfsImportService
{
    public const string HttpClientName = "ogc-wfs-import";

    private const string DefaultGeoJsonOutputFormat = "application/json";
    private const string SourceKind = "ogc-wfs";

    private const int MaxPagesPerFeatureType = 10_000;

    private readonly IOgcServiceMigrationScanner _scanner;
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly PostgresSessionLockConnections _sessionLockConnections;
    private readonly HttpClient _httpClient;
    private readonly PostgresSchemaConfiguration _schemaConfiguration;
    private readonly ILogger<OgcWfsImportService> _logger;

    public OgcWfsImportService(
        IOgcServiceMigrationScanner scanner,
        IAdoNetDatabaseConnectionProvider connectionProvider,
        HttpClient httpClient,
        ILogger<OgcWfsImportService> logger,
        PostgresSchemaConfiguration? schemaConfiguration = null,
        Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>? sessionLockConnections = null)
    {
        _sessionLockConnections = sessionLockConnections?.Value ?? PostgresSessionLockConnections.Pooled;
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _schemaConfiguration = schemaConfiguration ?? new PostgresSchemaConfiguration(
            PostgresSchemaConfiguration.DefaultMetadataSchema,
            PostgresSchemaConfiguration.DefaultDataSchema,
            [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);
    }

    public async Task<OgcWfsImportResult> ImportFeaturesAsync(
        OgcWfsImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ServiceUrl))
        {
            throw new ArgumentException("ServiceUrl is required.", nameof(request));
        }

        if (request.PageSize <= 0)
        {
            throw new ArgumentException("PageSize must be greater than zero.", nameof(request));
        }

        if (request.RequestTimeoutSeconds <= 0)
        {
            throw new ArgumentException("RequestTimeoutSeconds must be greater than zero.", nameof(request));
        }

        request = request with { PageSize = OgcWfsImportRequest.ClampPageSize(request.PageSize) };

        var stopwatch = Stopwatch.StartNew();
        var jobId = string.IsNullOrWhiteSpace(request.JobId)
            ? Guid.NewGuid().ToString("N")[..8]
            : request.JobId;
        var targetSchema = ResolveTargetSchema(request.TargetSchema);
        var safeSourceUrl = ToSafeSourceUrl(request.ServiceUrl);

        Log.ImportStarting(_logger, safeSourceUrl, jobId, request.DryRun);

        MigrationSourceInventoryArtifact inventory;
        try
        {
            inventory = await _scanner.ScanSourceAsync(
                new OgcServiceScanRequest
                {
                    ServiceType = "WFS",
                    ServiceUrl = request.ServiceUrl,
                    Version = request.Version,
                    TimeoutSeconds = request.RequestTimeoutSeconds,
                    AllowUnsafeLocalUrls = request.AllowUnsafeLocalUrls,
                    Username = request.Username,
                    Password = request.Password
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally broad: this is the top-level source-scan boundary. Any failure
            // (network, malformed capabilities, etc.) must map to a sanitized failure result
            // rather than leaking source-URL/provider internals to the caller.
            Log.InventoryScanFailed(_logger, safeSourceUrl, ex);
            return CreateFailureResult(request, jobId, "Failed to scan WFS source for migration planning.", stopwatch.Elapsed);
        }

        if (!string.Equals(inventory.SourceKind, SourceKind, StringComparison.OrdinalIgnoreCase))
        {
            return CreateFailureResult(request, jobId, "Source URL did not resolve to a WFS endpoint.", stopwatch.Elapsed);
        }

        if (string.Equals(inventory.ScanCompleteness.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            var reason = inventory.ScanCompleteness.Warnings.FirstOrDefault()
                ?? "WFS source scan failed.";
            return CreateFailureResult(request, jobId, reason, stopwatch.Elapsed, inventory: inventory);
        }

        var version = inventory.Source.Version ?? request.Version ?? "2.0.0";
        var serviceUri = new Uri(request.ServiceUrl, UriKind.Absolute);
        var selection = SelectResources(inventory, request.FeatureTypeNames);
        var selectedResources = selection.Resources;
        var topLevelWarnings = new List<string>(selection.Warnings);
        if (selection.NoneMatched)
        {
            return CreateFailureResult(
                request,
                jobId,
                "None of the requested feature types were found in the WFS inventory.",
                stopwatch.Elapsed,
                inventory: inventory,
                warnings: topLevelWarnings);
        }

        var perFeatureType = new List<OgcWfsImportedFeatureType>();
        var featuresCopied = 0;
        var featuresFailed = 0;
        var imported = 0;
        var skipped = 0;
        string? targetFailure = null;
        string? targetFailureCode = null;
        var targetTables = CreateTargetTables(request, targetSchema, inventory);

        foreach (var resource in selectedResources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsUnsupported(resource))
            {
                perFeatureType.Add(new OgcWfsImportedFeatureType
                {
                    SourceName = resource.Name,
                    GeometryType = resource.GeometryType,
                    Classification = MigrationFidelityAutomationStatuses.Unsupported,
                    Warnings = [resource.Compatibility.Reason]
                });
                skipped++;
                continue;
            }

            var tableName = targetTables.DefaultName(resource.Name);
            var srid = request.TargetSrid is > 0 ? request.TargetSrid.Value : ResolveSourceSrid(resource);

            if (request.DryRun)
            {
                var planned = await PlanTargetTableAsync(targetTables, resource.Name, cancellationToken).ConfigureAwait(false);
                perFeatureType.Add(new OgcWfsImportedFeatureType
                {
                    SourceName = resource.Name,
                    TargetSchema = targetSchema,
                    TargetTable = planned.Table,
                    GeometryType = resource.GeometryType,
                    Srid = srid,
                    FeaturesCopied = 0,
                    FeaturesFailed = 0,
                    Classification = MigrationFidelityAutomationStatuses.Automated,
                    Warnings = planned.Warning is null ? [] : [planned.Warning]
                });
                imported++;
                continue;
            }

            try
            {
                var target = await ResolveTargetTableAsync(targetTables, resource.Name, cancellationToken).ConfigureAwait(false);
                tableName = target.Table;
                var outcome = await ImportFeatureTypeAsync(
                        request,
                        serviceUri,
                        version,
                        resource,
                        targetSchema,
                        target,
                        srid,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!await RefreshReplacedLayersAsync(request, outcome).ConfigureAwait(false))
                {
                    // Committed rows that a layer does not serve yet outrank an earlier type whose table was kept.
                    targetFailure = ImportFailureCodes.PublishedLayerNotRefreshedMessage;
                    targetFailureCode = ImportFailureCodes.PublishedLayerNotRefreshed;
                    outcome = outcome with { Warnings = [.. outcome.Warnings, ImportFailureCodes.PublishedLayerNotRefreshedMessage] };
                }

                perFeatureType.Add(target.Warning is null ? outcome : outcome with { Warnings = [target.Warning, .. outcome.Warnings] });
                featuresCopied += outcome.FeaturesCopied;
                featuresFailed += outcome.FeaturesFailed;
                if (string.Equals(outcome.Classification, MigrationFidelityAutomationStatuses.Automated, StringComparison.Ordinal))
                {
                    imported++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Intentionally broad: this is the per-feature-type import boundary — one resource's
                // failure is recorded as manual-review so the rest of the selected resources continue
                // importing instead of aborting the whole run.
                Log.FeatureTypeImportFailed(_logger, resource.Name, ex);
                if (TargetFailureCodeOf(ex) is { } failureCode)
                {
                    targetFailure ??= ToSafeFailureReason(ex);
                    targetFailureCode ??= failureCode;
                }

                perFeatureType.Add(new OgcWfsImportedFeatureType
                {
                    SourceName = resource.Name,
                    TargetSchema = targetSchema,
                    TargetTable = tableName,
                    GeometryType = resource.GeometryType,
                    Srid = srid,
                    Classification = MigrationFidelityAutomationStatuses.ManualReview,
                    Warnings = [ToSafeFailureReason(ex)]
                });
                skipped++;
            }
        }

        var manifest = MigrationManifestTranslator.Translate(inventory);
        var parityEvidence = MigrationParityEvidenceGenerator.Generate(inventory, manifest);

        stopwatch.Stop();
        Log.ImportCompleted(_logger, safeSourceUrl, imported, skipped, featuresCopied, featuresFailed, stopwatch.Elapsed.TotalSeconds);

        var everySelectedTypeImported = targetFailure is null && skipped == 0;
        return new OgcWfsImportResult
        {
            Success = everySelectedTypeImported,
            PartiallySucceeded = imported > 0 && skipped > 0,
            ErrorMessage = targetFailure ?? DescribeIncompleteImport(imported, skipped),
            ErrorCode = targetFailureCode,
            WasDryRun = request.DryRun,
            SourceServiceUrl = safeSourceUrl,
            SourceVersion = version,
            FeatureTypesPlanned = selectedResources.Length,
            FeatureTypesImported = imported,
            FeatureTypesSkipped = skipped,
            FeaturesCopied = featuresCopied,
            FeaturesFailed = featuresFailed,
            FeatureTypes = perFeatureType,
            Warnings = topLevelWarnings,
            Manifest = manifest,
            ParityEvidence = parityEvidence,
            Duration = stopwatch.Elapsed
        };
    }

    private async Task<OgcWfsImportedFeatureType> ImportFeatureTypeAsync(
        OgcWfsImportRequest request,
        Uri serviceUri,
        string version,
        MigrationInventoryResource resource,
        string targetSchema,
        WfsTargetTable target,
        int srid,
        CancellationToken cancellationToken)
    {
        var tableName = target.Table;
        var perTypeWarnings = new List<string>();
        var classification = MigrationFidelityAutomationStatuses.Automated;

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        // The import holds a session advisory lock. On Lambda it runs on an unpooled connection,
        // so closing it ends the RDS Proxy-pinned session.
        await using var session = await _sessionLockConnections
            .OpenAsync(lease, cancellationToken, hasCallerTransaction: lease.Transaction is not null)
            .ConfigureAwait(false);
        var connection = session.Connection;

        await EnsureSchemaAsync(connection, targetSchema, cancellationToken).ConfigureAwait(false);
        await ImportSourceScopes.EnsureCreatedAsync(connection, targetSchema, cancellationToken).ConfigureAwait(false);

        var fields = resource.Fields
            .Where(field => !IsGeometryField(field))
            .ToArray();
        // Rows are visible under the target name only once all of them are loaded, so a stopped server never leaves
        // a partial target that a later run takes for a finished import.
        var loadTableName = BuildStagingTableName(tableName);
        var targetLockRequested = false;
        var loadTableExists = false;

        try
        {
            // A cancelled request may still have been granted, so the release does not wait for confirmation.
            targetLockRequested = true;
            await AcquireTargetLockAsync(connection, targetSchema, tableName, cancellationToken).ConfigureAwait(false);
            await WfsTargetTables.RequireNotTakenAsync(connection, target, cancellationToken).ConfigureAwait(false);
            await DropTableAsync(connection, targetSchema, loadTableName, cancellationToken).ConfigureAwait(false);
            if (!request.OverwriteExisting &&
                await TableExistsAsync(connection, targetSchema, tableName, cancellationToken).ConfigureAwait(false))
            {
                Log.IdempotentSkip(_logger, targetSchema, tableName);
                return new OgcWfsImportedFeatureType
                {
                    SourceName = resource.Name,
                    TargetSchema = targetSchema,
                    TargetTable = tableName,
                    GeometryType = resource.GeometryType,
                    Srid = srid,
                    Classification = classification,
                    Warnings = ["Target table already exists; idempotent re-run skipped data copy. Use overwriteExisting=true to recreate."]
                };
            }

            if (request.OverwriteExisting
                && target.RecordedSignature is null
                && await TableExistsAsync(connection, targetSchema, tableName, cancellationToken).ConfigureAwait(false))
            {
                perTypeWarnings.Add(
                    $"Table '{targetSchema}.{tableName}' already exists with no recorded source service; "
                    + "overwriteExisting=true will replace it.");
            }

            await CreateTableAsync(connection, targetSchema, loadTableName, fields, resource.GeometryType, srid, cancellationToken).ConfigureAwait(false);
            loadTableExists = true;
            AddSystemColumnWarnings(fields, perTypeWarnings);

            var inserted = 0;
            var failed = 0;
            var startIndex = 0;
            var pageSize = request.PageSize;
            var hasMore = true;
            var pageNumber = 0;
            var mixedGeometryDetected = false;
            int? reportedTotal = null;

            // Track the raw JSON of the first feature of the previous page. Non-conformant
            // WFS servers that ignore startIndex return the same page on every request; when we
            // detect two consecutive pages with the same first-feature text we abort the loop
            // rather than inserting unbounded duplicates (the hard page cap provides backstop).
            string? previousFirstFeatureRaw = null;

            while (hasMore)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (pageNumber >= MaxPagesPerFeatureType)
                {
                    perTypeWarnings.Add(
                        $"WFS paging stopped after {MaxPagesPerFeatureType} pages for feature type '{resource.Name}'. " +
                        "The server may have returned more features than expected or ignored startIndex; " +
                        "classify as ManualReview and re-run with a smaller page range if needed.");
                    classification = MigrationFidelityAutomationStatuses.ManualReview;
                    break;
                }

                pageNumber++;
                var url = BuildGetFeatureUrl(serviceUri, version, resource.Name, startIndex, pageSize);
                FeaturePage page;
                try
                {
                    page = await FetchFeaturePageAsync(url, request, cancellationToken).ConfigureAwait(false);
                }
                catch (FormatException ex)
                {
                    perTypeWarnings.Add(ex.Message);
                    classification = MigrationFidelityAutomationStatuses.ManualReview;
                    break;
                }

                reportedTotal = CredibleTotal(page.NumberMatched, startIndex + page.Features.Count) ?? reportedTotal;
                if (page.Features.Count == 0)
                {
                    break;
                }

                // Detect a server that ignores startIndex by comparing the first feature of
                // this page against the first feature of the previous page. If they are
                // identical the server is returning the same response regardless of offset.
                var currentFirstFeatureRaw = page.Features[0].GetRawText();
                if (pageNumber > 1 && currentFirstFeatureRaw == previousFirstFeatureRaw)
                {
                    perTypeWarnings.Add(
                        $"WFS server for feature type '{resource.Name}' appears to ignore the startIndex parameter " +
                        "(consecutive pages returned the same first feature). Paging stopped to prevent duplicate inserts. " +
                        "Use a WFS 2.0-compliant server or import with a where-clause filter to retrieve specific feature ranges.");
                    classification = MigrationFidelityAutomationStatuses.ManualReview;
                    break;
                }
                previousFirstFeatureRaw = currentFirstFeatureRaw;

                var (pageInserted, pageFailed, pageMixed) = await InsertFeaturesAsync(
                        connection,
                        targetSchema,
                        loadTableName,
                        fields,
                        page.Features,
                        resource.GeometryType,
                        new WfsGeometryProjection(page.Srid ?? ResolveSourceSrid(resource), srid),
                        cancellationToken)
                    .ConfigureAwait(false);

                inserted += pageInserted;
                failed += pageFailed;
                mixedGeometryDetected |= pageMixed;

                startIndex += page.Features.Count;

                // Do NOT infer "done" from a short page: many WFS servers cap the page size below
                // the requested count (e.g. GeoServer maxFeatures), so a page smaller than pageSize
                // is the norm, not the final page. Terminate only on a reliable signal: an empty
                // page (handled above) or, when the server reports numberMatched, once we have
                // advanced past the total. Otherwise keep paging until an empty page arrives (the
                // repeated-first-feature guard and MaxPagesPerFeatureType cap above protect against
                // non-advancing servers).
                hasMore = page.NumberMatched == null || startIndex < page.NumberMatched;
                Log.BatchInserted(_logger, resource.Name, pageNumber, pageInserted, pageFailed, inserted);
            }

            if (mixedGeometryDetected)
            {
                perTypeWarnings.Add("Source features contained mixed geometry types; coercion to declared geometry type may have occurred.");
            }

            if (classification == MigrationFidelityAutomationStatuses.Automated && DescribeIncompleteRead(reportedTotal, startIndex) is { } incompleteRead &&
                (reportedTotal is not null || await TableExistsAsync(connection, targetSchema, tableName, cancellationToken).ConfigureAwait(false)))
            {
                perTypeWarnings.Add($"{incompleteRead}, so nothing was imported and any existing table was kept.");
                classification = MigrationFidelityAutomationStatuses.ManualReview;
            }

            if (failed > 0)
            {
                perTypeWarnings.Add($"{failed} feature(s) failed to insert.");
                classification = MigrationFidelityAutomationStatuses.ManualReview;
            }

            if (classification == MigrationFidelityAutomationStatuses.Automated)
            {
                await CreateSpatialIndexAsync(connection, targetSchema, loadTableName, cancellationToken).ConfigureAwait(false);
                var promotion = new StagingPromotion
                {
                    Schema = targetSchema,
                    StagingTable = loadTableName,
                    TargetTable = tableName,
                    Source = target.Source,
                    MetadataSchema = _schemaConfiguration.MetadataSchema,
                    Srid = srid,
                    ExistingTarget = request.OverwriteExisting ? ExistingTarget.Replace : ExistingTarget.Keep
                };
                await PromoteStagingTableAsync(connection, promotion, cancellationToken).ConfigureAwait(false);
                loadTableExists = false;
            }
            else
            {
                inserted = 0;
            }

            return new OgcWfsImportedFeatureType
            {
                SourceName = resource.Name,
                TargetSchema = targetSchema,
                TargetTable = tableName,
                GeometryType = resource.GeometryType,
                Srid = srid,
                FeaturesCopied = inserted,
                FeaturesFailed = failed,
                Classification = classification,
                Warnings = [.. perTypeWarnings]
            };
        }
        finally
        {
            try
            {
                if (loadTableExists)
                {
                    await CleanUpAsync(() => DropTableAsync(connection, targetSchema, loadTableName, CancellationToken.None)).ConfigureAwait(false);
                }
            }
            finally
            {
                if (targetLockRequested)
                {
                    await CleanUpAsync(() => ReleaseTargetLockAsync(connection, targetSchema, tableName)).ConfigureAwait(false);
                }
            }
        }

        // A lost connection has already ended the session and its lock, and the next run drops a leftover staging
        // table, so that cleanup failure must not replace the original error. Any other cleanup failure is reported.
        async Task CleanUpAsync(Func<Task> cleanUp)
        {
            if (connection.State != ConnectionState.Open)
            {
                return;
            }

            try
            {
                await cleanUp().ConfigureAwait(false);
            }
            catch (NpgsqlException ex) when (connection.State != ConnectionState.Open)
            {
                Log.CleanupFailed(_logger, targetSchema, tableName, ex);
            }
        }
    }

    private async Task<FeaturePage> FetchFeaturePageAsync(
        Uri url,
        OgcWfsImportRequest request,
        CancellationToken cancellationToken)
    {
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
        requestMessage.Headers.Accept.Clear();
        requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/geo+json"));
        requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(request.Username))
        {
            requestMessage.Headers.Authorization = BasicAuthenticationHeader.Create(request.Username, request.Password);
        }

        var idleTimeout = TimeSpan.FromSeconds(request.RequestTimeoutSeconds <= 0 ? 120 : request.RequestTimeoutSeconds);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(idleTimeout);

        using var response = await _httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var payload = await MigrationHttpContentReader
            .ReadStringWithLimitAsync(
                response,
                new MigrationContentReadLimits
                {
                    MaxBytes = MigrationHttpContentReader.DefaultMaxResponseBytes,
                    IdleTimeout = idleTimeout
                },
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var page = ParseFeatureCollection(document);
            OgcWfsImportRequest.EnsurePageWithinRequest(page.Features.Count, request.PageSize);
            return page;
        }
        catch (JsonException)
        {
            throw new FormatException(
                "WFS GetFeature response was not a valid GeoJSON FeatureCollection. The source may not advertise the GeoJSON output format.");
        }
    }

    private static FeaturePage ParseFeatureCollection(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("features", out var features) ||
            features.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("WFS GetFeature GeoJSON payload did not contain a FeatureCollection.features array.");
        }

        int? numberMatched = null;
        if (root.TryGetProperty("numberMatched", out var matched) &&
            matched.ValueKind == JsonValueKind.Number && matched.TryGetInt32(out var value))
        {
            numberMatched = value;
        }

        var list = new List<JsonElement>(features.GetArrayLength());
        foreach (var feature in features.EnumerateArray())
        {
            list.Add(feature.Clone());
        }

        return new FeaturePage(list, numberMatched, ParseDeclaredSrid(root));
    }

    private async Task<(int inserted, int failed, bool mixedGeometry)> InsertFeaturesAsync(
        NpgsqlConnection connection,
        string targetSchema,
        string tableName,
        MigrationInventoryField[] fields,
        IReadOnlyList<JsonElement> features,
        string? declaredGeometryType,
        WfsGeometryProjection projection,
        CancellationToken cancellationToken)
    {
        var hasGeometry = !string.IsNullOrWhiteSpace(declaredGeometryType);
        var columns = fields.Select(WfsFieldColumn.For).ToArray();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = BuildInsertSql(
            $"{SqlIdentifier.QuoteIdentifier(targetSchema)}.{SqlIdentifier.QuoteIdentifier(tableName)}",
            fields,
            hasGeometry ? BuildGeometryInsertExpression(declaredGeometryType!, projection) : null);

        for (var i = 0; i < fields.Length; i++)
        {
            cmd.Parameters.Add($"p{i}", columns[i].ParameterType).Value = DBNull.Value;
        }

        if (hasGeometry)
        {
            cmd.Parameters.Add("geom", NpgsqlDbType.Text).Value = DBNull.Value;
        }

        await cmd.PrepareAsync(cancellationToken).ConfigureAwait(false);

        var inserted = 0;
        var failed = 0;
        var mixed = false;
        string? firstError = null;

        foreach (var feature in features)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                feature.TryGetProperty("properties", out var properties);
                for (var i = 0; i < fields.Length; i++)
                {
                    cmd.Parameters[$"p{i}"].Value =
                        properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(fields[i].Name, out var source)
                            ? columns[i].ToParameterValue(source)
                            : DBNull.Value;
                }

                if (hasGeometry)
                {
                    if (feature.TryGetProperty("geometry", out var geometry) &&
                        geometry.ValueKind == JsonValueKind.Object)
                    {
                        var geomJson = geometry.GetRawText();
                        var sourceType = geometry.TryGetProperty("type", out var typeElement)
                            ? typeElement.GetString()
                            : null;
                        if (sourceType != null && !GeometryTypeMatches(declaredGeometryType!, sourceType))
                        {
                            mixed = true;
                        }

                        cmd.Parameters["geom"].Value = geomJson;
                    }
                    else
                    {
                        cmd.Parameters["geom"].Value = DBNull.Value;
                    }
                }

                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                inserted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && connection.State == ConnectionState.Open)
            {
                firstError ??= ex.Message;
                failed++;
            }
        }

        if (firstError != null)
        {
            Log.FeatureInsertFailures(_logger, tableName, failed, firstError);
        }

        return (inserted, failed, mixed);
    }

    private async Task CreateTableAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        MigrationInventoryField[] fields,
        string? geometryType,
        int srid,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"CREATE TABLE {SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)} (");
        sb.AppendLine("    honua_objectid BIGSERIAL PRIMARY KEY");

        foreach (var field in fields)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"    , \"{SanitizeColumnName(field.Name)}\" {WfsFieldColumn.For(field).SqlType}");
        }

        if (!string.IsNullOrWhiteSpace(geometryType))
        {
            var pgGeometryType = MapGeometryType(geometryType);
            sb.AppendLine(CultureInfo.InvariantCulture, $"    , geom geometry({pgGeometryType}, {srid})");
        }

        sb.AppendLine(");");

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sb.ToString() + ImportTableOwnership.MarkSql(schemaName, tableName);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        Log.TableCreated(_logger, schemaName, tableName);
    }

    private static async Task EnsureSchemaAsync(NpgsqlConnection connection, string schemaName, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"CREATE SCHEMA IF NOT EXISTS {SqlIdentifier.QuoteIdentifier(schemaName)}";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DropTableAsync(NpgsqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await ImportTableOwnership.AssertOwnedAsync(connection, schemaName, tableName, cancellationToken).ConfigureAwait(false))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"DROP TABLE {SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)}";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildStagingTableName(string tableName)
    {
        const string stagingPrefix = "__honua_wfs_stage_";
        const int maxIdentifierLength = 63;
        const int hashLength = 8;
        var maxNameLength = maxIdentifierLength - stagingPrefix.Length - hashLength - 1;
        if (tableName.Length <= maxNameLength)
        {
            return stagingPrefix + tableName;
        }

        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tableName)))
            [..hashLength]
            .ToLowerInvariant();
        return stagingPrefix + tableName[..maxNameLength] + "_" + suffix;
    }

    // A total below what has been received cannot describe the result.
    private static int? CredibleTotal(int? reportedTotal, int received) => reportedTotal >= received ? reportedTotal : null;

    private static string? DescribeIncompleteRead(int? reportedTotal, int received) => reportedTotal switch
    {
        { } total when total > received => $"The source reported {total} feature(s) but returned {received}",
        null when received == 0 => "The source returned no features and did not report how many it holds",
        _ => null
    };

    private static async Task AcquireTargetLockAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT pg_advisory_lock(hashtextextended(@target, 0))";
        command.Parameters.AddWithValue("target", $"wfs-overwrite:{schemaName}.{tableName}");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReleaseTargetLockAsync(
        NpgsqlConnection connection,
        string schemaName,
        string tableName)
    {
        await SessionAdvisoryLock.ReleaseAsync(connection, $"wfs-overwrite:{schemaName}.{tableName}").ConfigureAwait(false);
    }

    private async Task PromoteStagingTableAsync(
        NpgsqlConnection connection,
        StagingPromotion promotion,
        CancellationToken cancellationToken)
    {
        var schema = SqlIdentifier.QuoteIdentifier(promotion.Schema);
        var target = SqlIdentifier.QuoteIdentifier(promotion.TargetTable);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // A publish of this table finishes first, or waits until the import has committed. Every import takes this
        // lock before the table's own.
        await ImportedDatasetSpatialMetadata.LockTargetAsync(
            transaction, (promotion.Schema, promotion.TargetTable), cancellationToken).ConfigureAwait(false);
        var targetExists = await ImportTableOwnership.AssertOwnedAsync(connection, promotion.Schema, promotion.TargetTable, cancellationToken).ConfigureAwait(false);
        await ImportTableOwnership.AssertExistingOwnedAsync(connection, promotion.Schema, promotion.StagingTable, cancellationToken).ConfigureAwait(false);
        if (targetExists && promotion.ExistingTarget == ExistingTarget.Replace)
        {
            await RequirePublishedLayersKeepTheirContractAsync(transaction, promotion, cancellationToken).ConfigureAwait(false);
        }

        var familyScope = new GeometryFamilyViews.TableScope
        {
            Connection = connection,
            Transaction = transaction,
            Schema = promotion.Schema,
            Table = promotion.TargetTable
        };
        await GeometryFamilyViews.ReplaceAsync(
            familyScope,
            (targetExists && promotion.ExistingTarget == ExistingTarget.Replace ? $"DROP TABLE {schema}.{target} RESTRICT; " : string.Empty) +
            $"ALTER TABLE {schema}.{SqlIdentifier.QuoteIdentifier(promotion.StagingTable)} RENAME TO {target}; " +
            $"ALTER INDEX {schema}.{SqlIdentifier.QuoteIdentifier(BuildSpatialIndexName(promotion.StagingTable))} RENAME TO {SqlIdentifier.QuoteIdentifier(BuildSpatialIndexName(promotion.TargetTable))}",
            cancellationToken).ConfigureAwait(false);
        await ImportSourceScopes.RecordAsync(
            new ImportSourceScopeWrite(transaction, promotion.Schema, promotion.Source),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TableExistsAsync(NpgsqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM information_schema.tables WHERE table_schema = @schema AND table_name = @table LIMIT 1";
        cmd.Parameters.AddWithValue("schema", schemaName);
        cmd.Parameters.AddWithValue("table", tableName);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result != null && result != DBNull.Value;
    }

    private static async Task CreateSpatialIndexAsync(NpgsqlConnection connection, string schemaName, string tableName, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ImportStatementBudget.ApplyToStatementsAsync(transaction, cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = ImportStatementBudget.CommandTimeoutSeconds;
        cmd.CommandText = $"CREATE INDEX IF NOT EXISTS {SqlIdentifier.QuoteIdentifier(BuildSpatialIndexName(tableName))} ON {SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)} USING GIST (geom)";
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildSpatialIndexName(string tableName)
        => PostgresDerivedRelationNames.BuildUnique(tableName, "geom_idx");

    private readonly record struct ResourceSelection(
        MigrationInventoryResource[] Resources,
        IReadOnlyList<string> Warnings,
        bool NoneMatched);

    private static ResourceSelection SelectResources(
        MigrationSourceInventoryArtifact inventory,
        string[]? requestedFeatureTypes)
    {
        var allFeatureTypes = inventory.Resources
            .Where(r => string.Equals(r.Kind, "feature-type", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (requestedFeatureTypes == null || requestedFeatureTypes.Length == 0)
        {
            return new ResourceSelection(allFeatureTypes, [], false);
        }

        var requested = new HashSet<string>(requestedFeatureTypes, StringComparer.OrdinalIgnoreCase);
        var selected = allFeatureTypes.Where(r => requested.Contains(r.Name)).ToArray();
        var matched = new HashSet<string>(selected.Select(static resource => resource.Name), StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        foreach (var name in requestedFeatureTypes)
        {
            if (string.IsNullOrWhiteSpace(name) || matched.Contains(name))
            {
                continue;
            }

            warnings.Add($"Requested feature type '{name}' was not found in the WFS inventory.");
        }

        return new ResourceSelection(selected, warnings, selected.Length == 0);
    }

    private static bool IsUnsupported(MigrationInventoryResource resource)
        => string.Equals(resource.Compatibility.Level, "incompatible", StringComparison.OrdinalIgnoreCase) ||
           string.IsNullOrWhiteSpace(resource.GeometryType);

    private static bool IsGeometryField(MigrationInventoryField field)
    {
        var type = (field.FieldType ?? string.Empty).ToLowerInvariant();
        return type.Contains("gml:") || type.Contains("geometry") || type.Contains("point") ||
               type.Contains("line") || type.Contains("polygon") || type.Contains("surface") ||
               type.Contains("curve");
    }

    private static int? ParseDeclaredSrid(JsonElement featureCollection)
    {
        if (!featureCollection.TryGetProperty("crs", out var crs) || crs.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return GeoJsonPageReader.ParseCrsSrid(featureCollection)
            ?? throw new FormatException("WFS GetFeature response declares a coordinate reference system that is not a recognised EPSG code, so its coordinates cannot be placed.");
    }

    private static int ResolveSourceSrid(MigrationInventoryResource resource)
    {
        var resolved = resource.SpatialReferences
            .Select(sr => sr.Srid)
            .FirstOrDefault(srid => srid is > 0);
        return resolved ?? 4326;
    }

    private string ResolveTargetSchema(string? requestedSchema)
        => _schemaConfiguration.ResolveImportTargetSchema(requestedSchema);

    private static Uri BuildGetFeatureUrl(Uri serviceUri, string version, string featureTypeName, int startIndex, int pageSize)
    {
        var useV2 = version.StartsWith("2.", StringComparison.Ordinal);
        var query = new List<KeyValuePair<string, string?>>
        {
            new("service", "WFS"),
            new("version", version),
            new("request", "GetFeature"),
            new(useV2 ? "typeNames" : "typeName", featureTypeName),
            new("outputFormat", DefaultGeoJsonOutputFormat),
            new(useV2 ? "count" : "maxFeatures", pageSize.ToString(CultureInfo.InvariantCulture)),
            new("startIndex", startIndex.ToString(CultureInfo.InvariantCulture))
        };

        var builder = new UriBuilder(serviceUri)
        {
            Query = MergeQuery(serviceUri.Query, query)
        };
        return builder.Uri;
    }

    private static string MergeQuery(string existingQuery, IReadOnlyList<KeyValuePair<string, string?>> overrides)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        var trimmed = existingQuery.TrimStart('?');
        if (trimmed.Length > 0)
        {
            foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = part.IndexOf('=', StringComparison.Ordinal);
                var key = separator < 0 ? Uri.UnescapeDataString(part) : Uri.UnescapeDataString(part[..separator]);
                if (overrides.Any(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var value = separator < 0 ? string.Empty : Uri.UnescapeDataString(part[(separator + 1)..]);
                pairs.Add(new KeyValuePair<string, string>(key, value));
            }
        }

        foreach (var pair in overrides.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)))
        {
            // The Where clause above already excludes null/whitespace values, but the compiler
            // can't propagate that narrowing across the LINQ lambda boundary back into this loop.
            pairs.Add(new KeyValuePair<string, string>(pair.Key, pair.Value!));
        }

        return string.Join("&", pairs.Select(p =>
            $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
    }

    private static string ToSafeSourceUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri.AbsoluteUri;
    }

    internal static string BuildTableName(string featureTypeName)
    {
        var withoutPrefix = featureTypeName;
        var colonIndex = withoutPrefix.LastIndexOf(':');
        if (colonIndex >= 0 && colonIndex < withoutPrefix.Length - 1)
        {
            withoutPrefix = withoutPrefix[(colonIndex + 1)..];
        }

        var slug = WfsIdentifierPattern().Replace(withoutPrefix, "_").Trim('_').ToLowerInvariant();
        if (slug.Length == 0)
        {
            slug = "wfs_layer";
        }

        if (!char.IsLetter(slug[0]) && slug[0] != '_')
        {
            slug = "wfs_" + slug;
        }

        // Leave room for the "wfs_" prefix so the full table name stays within PostgreSQL's 63-byte identifier limit.
        const int MaxIdentifierLength = 59;
        if (slug.Length > MaxIdentifierLength)
        {
            slug = slug[..MaxIdentifierLength];
        }

        return $"wfs_{slug}";
    }

    private static readonly HashSet<string> PostgresSystemColumns = new(StringComparer.Ordinal)
    {
        "xmin", "xmax", "cmin", "cmax", "ctid", "tableoid"
    };

    private static void AddSystemColumnWarnings(MigrationInventoryField[] fields, List<string> warnings)
    {
        foreach (var field in fields)
        {
            var raw = SanitizeRawColumnName(field.Name);
            if (PostgresSystemColumns.Contains(raw))
            {
                warnings.Add($"Source field '{field.Name}' was imported as column '{raw}_src' because '{raw}' is a PostgreSQL system column.");
            }
        }
    }

    internal static string SanitizeColumnName(string fieldName)
    {
        var slug = SanitizeRawColumnName(fieldName);
        return PostgresSystemColumns.Contains(slug) ? slug + "_src" : slug;
    }

    private static string SanitizeRawColumnName(string fieldName)
    {
        var slug = WfsIdentifierPattern().Replace(fieldName, "_").Trim('_');
        if (slug.Length == 0)
        {
            slug = "field";
        }

        if (!char.IsLetter(slug[0]) && slug[0] != '_')
        {
            slug = "_" + slug;
        }

        const int MaxIdentifierLength = 60;
        if (slug.Length > MaxIdentifierLength)
        {
            slug = slug[..MaxIdentifierLength];
        }

        return slug;
    }

    [GeneratedRegex("[^A-Za-z0-9_]+")]
    private static partial Regex WfsIdentifierPattern();

    private static string MapGeometryType(string sourceType)
    {
        var normalized = (sourceType ?? "GEOMETRY").ToLowerInvariant();
        if (normalized.Contains("multipoint")) return "MULTIPOINT";
        if (normalized.Contains("point")) return "POINT";
        if (normalized.Contains("multilinestring") || normalized.Contains("multicurve")) return "MULTILINESTRING";
        if (normalized.Contains("linestring") || normalized.Contains("curve")) return "LINESTRING";
        if (normalized.Contains("multipolygon") || normalized.Contains("multisurface")) return "MULTIPOLYGON";
        if (normalized.Contains("polygon") || normalized.Contains("surface")) return "POLYGON";
        return "GEOMETRY";
    }

    private static bool GeometryTypeMatches(string declared, string actual)
    {
        var d = MapGeometryType(declared);
        var a = MapGeometryType(actual);
        if (string.Equals(d, a, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (d == "GEOMETRY" || a == "GEOMETRY")
        {
            return true;
        }

        return false;
    }

    private static string BuildInsertSql(string qualifiedTable, MigrationInventoryField[] fields, string? geometryExpression)
    {
        var columnNames = fields.Select(field => $"\"{SanitizeColumnName(field.Name)}\"");
        var values = fields.Select((field, index) => WfsFieldColumn.For(field).ParameterExpression($"p{index}"));
        if (geometryExpression is not null)
        {
            columnNames = columnNames.Append("geom");
            values = values.Append(geometryExpression);
        }

        return $"INSERT INTO {qualifiedTable} ({string.Join(", ", columnNames)}) VALUES ({string.Join(", ", values)})";
    }

    private static string BuildGeometryInsertExpression(string geometryType, WfsGeometryProjection projection)
    {
        var projected = projection.ProjectSql("ST_GeomFromGeoJSON(@geom)");
        var declared = MapGeometryType(geometryType);
        return declared switch
        {
            "MULTIPOLYGON" => $"ST_Multi(ST_CollectionExtract({GeometryRepairSql.RepairedWhenInvalid(projected)}, 3))",
            "MULTILINESTRING" => $"ST_Multi(ST_CollectionExtract({GeometryRepairSql.RepairedWhenInvalid(projected)}, 2))",
            "MULTIPOINT" => $"ST_Multi({projected})",
            _ => projected
        };
    }

    private static string? TargetFailureCodeOf(Exception ex) => ex switch
    {
        ImportTableOwnershipException => ImportTableOwnershipException.Code,
        WfsTargetTableTakenException => WfsTargetTableTakenException.Code,
        WfsPublishedContractException => WfsPublishedContractException.Code,
        _ => ImportTargetDependencies.IsFailure(ex) ? ImportTargetDependencies.Code : null
    };

    internal static string ToSafeFailureReason(Exception ex)
        => ex switch
        {
            ImportTableOwnershipException or WfsTargetTableTakenException or WfsPublishedContractException => ex.Message,
            PostgresException { SqlState: PostgresErrorCodes.DependentObjectsStillExist } => ImportTargetDependencies.Message,
            PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable } =>
                "Another import or publish is currently using the target table; retry after it finishes.",
            HttpRequestException => "WFS endpoint could not be reached or returned an unsupported response.",
            TaskCanceledException => "WFS request timed out.",
            JsonException => "WFS response could not be parsed.",
            NpgsqlException => "PostGIS write failed for this feature type.",
            FormatException => ex.Message,
            _ => "WFS feature type import failed."
        };

    private static string? DescribeIncompleteImport(int imported, int skipped)
    {
        if (skipped == 0)
        {
            return null;
        }

        return imported == 0
            ? "No selected feature type was imported; see the per-feature-type warnings."
            : $"{skipped} selected feature type(s) were not imported; see the per-feature-type warnings.";
    }

    private static OgcWfsImportResult CreateFailureResult(
        OgcWfsImportRequest request,
        string jobId,
        string errorMessage,
        TimeSpan duration,
        MigrationSourceInventoryArtifact? inventory = null,
        IReadOnlyList<string>? warnings = null)
    {
        var safeSourceUrl = ToSafeSourceUrl(request.ServiceUrl);
        inventory ??= new MigrationSourceInventoryArtifact
        {
            SourceKind = SourceKind,
            Source = new MigrationSourceIdentity
            {
                DisplayName = "WFS",
                BaseUrl = safeSourceUrl,
                Product = "OGC Web Feature Service",
                ServiceType = "WFS"
            },
            AuthPosture = new MigrationInventoryAuthPosture
            {
                Mode = string.IsNullOrEmpty(request.Username) ? "anonymous" : "basic"
            },
            ScanCompleteness = new MigrationInventoryCompleteness
            {
                Status = "failed",
                Warnings = [errorMessage]
            },
            Summary = new MigrationInventorySummary(),
            OverallCompatibility = new MigrationCompatibilityAssessment
            {
                Level = "incompatible",
                Reason = errorMessage
            }
        };

        var manifest = MigrationManifestTranslator.Translate(inventory);
        return new OgcWfsImportResult
        {
            Success = false,
            WasDryRun = request.DryRun,
            SourceServiceUrl = safeSourceUrl,
            ErrorMessage = errorMessage,
            FeatureTypes = [],
            Warnings = warnings is { Count: > 0 } ? [errorMessage, .. warnings] : [errorMessage],
            Manifest = manifest,
            ParityEvidence = MigrationParityEvidenceGenerator.Generate(inventory, manifest),
            Duration = duration
        };
    }

    private sealed record FeaturePage(IReadOnlyList<JsonElement> Features, int? NumberMatched, int? Srid);

    private enum ExistingTarget
    {
        Keep,
        Replace,
    }

    private sealed record StagingPromotion
    {
        public required string Schema { get; init; }

        public required string StagingTable { get; init; }

        public required string TargetTable { get; init; }

        public required ImportSourceScope Source { get; init; }

        public required string MetadataSchema { get; init; }

        public required int Srid { get; init; }

        public required ExistingTarget ExistingTarget { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(7900, LogLevel.Information,
            "Starting WFS import from {SafeUrl} (job {JobId}, dryRun {DryRun})")]
        public static partial void ImportStarting(ILogger logger, string safeUrl, string jobId, bool dryRun);

        [LoggerMessage(7911, LogLevel.Error, "The layers published from replaced WFS table {TableName} were not refreshed")]
        public static partial void PublishedLayersNotRefreshed(ILogger logger, string tableName, Exception exception);

        [LoggerMessage(7901, LogLevel.Information,
            "WFS import complete for {SafeUrl}: imported {Imported}, skipped {Skipped}, features {Copied}/{Failed} in {ElapsedSeconds:F1}s")]
        public static partial void ImportCompleted(ILogger logger, string safeUrl, int imported, int skipped, int copied, int failed, double elapsedSeconds);

        [LoggerMessage(7902, LogLevel.Warning, "WFS inventory scan failed for {SafeUrl}")]
        public static partial void InventoryScanFailed(ILogger logger, string safeUrl, Exception exception);

        [LoggerMessage(7903, LogLevel.Warning, "WFS feature type import failed for {FeatureType}")]
        public static partial void FeatureTypeImportFailed(ILogger logger, string featureType, Exception exception);

        [LoggerMessage(7904, LogLevel.Information,
            "WFS table {Schema}.{Table} created")]
        public static partial void TableCreated(ILogger logger, string schema, string table);

        [LoggerMessage(7905, LogLevel.Information,
            "WFS batch {FeatureType} #{Page}: inserted {Inserted}, failed {Failed}, running total {RunningTotal}")]
        public static partial void BatchInserted(ILogger logger, string featureType, int page, int inserted, int failed, int runningTotal);

        [LoggerMessage(7906, LogLevel.Warning,
            "WFS feature insert produced {FailedCount} failures into {Table}. First error: {FirstError}")]
        public static partial void FeatureInsertFailures(ILogger logger, string table, int failedCount, string firstError);

        [LoggerMessage(7907, LogLevel.Information,
            "WFS import skipped data copy for existing table {Schema}.{Table}")]
        public static partial void IdempotentSkip(ILogger logger, string schema, string table);

        [LoggerMessage(7908, LogLevel.Warning,
            "WFS import could not clean up after loading {Schema}.{Table}")]
        public static partial void CleanupFailed(ILogger logger, string schema, string table, Exception exception);

        [LoggerMessage(7909, LogLevel.Warning,
            "WFS dry run could not read earlier imports to plan the target table of {FeatureType}")]
        public static partial void TargetTableNotChecked(ILogger logger, string featureType, Exception exception);
    }
}
