// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

#pragma warning disable CA1859 // Tile-cache export helpers return IReadOnlyList<T>/IReadOnlySet<T> so callers can pass any compatible collection uniformly; the perf difference is not on a hot path.

using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Microsoft.Extensions.Logging;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.Migration.Services;

// Re-runs do not overwrite tiles the sink already has.
public sealed partial class OgcTileCacheExportService
{
    public const string HttpClientName = "ogc-tile-cache-export";

    private const string SourceKindOgcWmts = "ogc-wmts";
    private const string DefaultTileFormat = "image/png";
    private const string DefaultStyle = "default";
    private const int MaxTileBytes = 4 * 1024 * 1024;

    private readonly IOgcServiceMigrationScanner _scanner;
    private readonly IOgcTileCacheSink _sink;
    private readonly HttpClient _httpClient;
    private readonly ILogger<OgcTileCacheExportService> _logger;

    public OgcTileCacheExportService(
        IOgcServiceMigrationScanner scanner,
        IOgcTileCacheSink sink,
        HttpClient httpClient,
        ILogger<OgcTileCacheExportService> logger)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<OgcTileCacheExportResult> ExportAsync(
        OgcTileCacheExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ServiceUrl))
        {
            throw new ArgumentException("ServiceUrl is required.", nameof(request));
        }

        if (request.MinZoom < 0 || request.MaxZoom < 0 || request.MaxZoom < request.MinZoom)
        {
            throw new ArgumentException("MinZoom/MaxZoom must form a non-negative inclusive range.", nameof(request));
        }

        // The tile-fetch HttpClient shares the scanner's pinned-DNS handler, whose connect
        // callback reads the scanner's ambient allow-unsafe-local-URLs flag. The scanner only
        // scopes that flag around the scan itself, so without this scope every tile fetch
        // against an explicitly-allowed loopback/private WMTS would be rejected with
        // "disallowed network address" after a successful scan.
        using var unsafeLocalUrlScope = OgcServiceMigrationScanner.CreateUnsafeLocalUrlScope(request.AllowUnsafeLocalUrls);

        var stopwatch = Stopwatch.StartNew();
        var jobId = string.IsNullOrWhiteSpace(request.JobId)
            ? Guid.NewGuid().ToString("N")[..8]
            : request.JobId;
        var safeSourceUrl = ToSafeSourceUrl(request.ServiceUrl);
        var tileFormat = string.IsNullOrWhiteSpace(request.TileFormat) ? DefaultTileFormat : request.TileFormat;
        var styleIdentifier = string.IsNullOrWhiteSpace(request.StyleIdentifier) ? DefaultStyle : request.StyleIdentifier;

        Log.ExportStarting(_logger, safeSourceUrl, jobId, request.DryRun);

        MigrationSourceInventoryArtifact inventory;
        try
        {
            inventory = await _scanner.ScanSourceAsync(
                new OgcServiceScanRequest
                {
                    ServiceType = "WMTS",
                    ServiceUrl = request.ServiceUrl,
                    Version = request.Version,
                    TimeoutSeconds = request.RequestTimeoutSeconds,
                    AllowUnsafeLocalUrls = request.AllowUnsafeLocalUrls
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally broad: the WMTS scan can fail in many ways (HTTP, DNS/socket,
            // XML/JSON parsing, URL validation). Any failure here means the whole export
            // cannot proceed, so we log it and return a structured failure result instead
            // of letting an unhandled exception type escape the export API surface.
            Log.InventoryScanFailed(_logger, safeSourceUrl, ex);
            return CreateFailureResult(request, safeSourceUrl, "Failed to scan WMTS source for tile-cache export.", stopwatch.Elapsed);
        }

        if (!string.Equals(inventory.SourceKind, SourceKindOgcWmts, StringComparison.OrdinalIgnoreCase))
        {
            return CreateFailureResult(request, safeSourceUrl, "Source URL did not resolve to a WMTS endpoint.", stopwatch.Elapsed, inventory);
        }

        if (string.Equals(inventory.ScanCompleteness.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            var reason = inventory.ScanCompleteness.Warnings.FirstOrDefault() ?? "WMTS source scan failed.";
            return CreateFailureResult(request, safeSourceUrl, reason, stopwatch.Elapsed, inventory);
        }

        var manifest = MigrationManifestTranslator.Translate(inventory);
        var plans = ResolveWmtsPlans(manifest);

        var perTileSet = new List<OgcTileCacheExportedTileSet>();
        var topLevelWarnings = new List<string>();
        var tileSetsPlanned = 0;
        var tileSetsExported = 0;
        var tileSetsSkipped = 0;
        var tilesPersisted = 0;
        var tilesAlreadyPresent = 0;
        var tilesFailed = 0;

        var requestedLayers = ToOrdinalSet(request.LayerIdentifiers);
        var requestedTileMatrixSets = ToOrdinalSet(request.TileMatrixSetIdentifiers);

        foreach (var plan in plans)
        {
            var tileSetEntries = plan.PlanEntries
                .Where(entry => string.Equals(entry.Category, "tile-set", StringComparison.Ordinal))
                .OrderBy(static entry => entry.Id, StringComparer.Ordinal)
                .ToArray();

            var layerEntries = plan.PlanEntries
                .Where(entry => string.Equals(entry.Category, "layer-metadata", StringComparison.Ordinal))
                .OrderBy(static entry => entry.Id, StringComparer.Ordinal)
                .ToArray();

            foreach (var layerEntry in layerEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (requestedLayers != null && !requestedLayers.Contains(layerEntry.SourceId))
                {
                    continue;
                }

                var layerResource = inventory.Resources.FirstOrDefault(resource =>
                    string.Equals(resource.Id, layerEntry.SourceId, StringComparison.Ordinal));
                if (layerResource == null)
                {
                    continue;
                }

                var layerTileMatrixSetIds = new HashSet<string>(layerResource.ExternalDependencyIds, StringComparer.Ordinal);

                foreach (var tileSetEntry in tileSetEntries)
                {
                    if (!layerTileMatrixSetIds.Contains(tileSetEntry.SourceId))
                    {
                        continue;
                    }

                    if (requestedTileMatrixSets != null && !requestedTileMatrixSets.Contains(tileSetEntry.SourceId))
                    {
                        continue;
                    }

                    tileSetsPlanned++;

                    if (!string.Equals(tileSetEntry.AutomationStatus, MigrationFidelityAutomationStatuses.Automated, StringComparison.Ordinal))
                    {
                        perTileSet.Add(new OgcTileCacheExportedTileSet
                        {
                            LayerIdentifier = layerResource.Name,
                            TileMatrixSetIdentifier = tileSetEntry.Name ?? tileSetEntry.SourceId,
                            MinZoom = request.MinZoom,
                            MaxZoom = request.MaxZoom,
                            Classification = MigrationFidelityAutomationStatuses.ManualReview,
                            Code = ImportCompatibilityCodes.OgcWmtsTileCacheSkippedManualReview,
                            Warnings = ["Slice-3 plan entry was not classified as automated; tile-set export skipped."]
                        });
                        tileSetsSkipped++;
                        continue;
                    }

                    if (request.MaxZoom > OgcTileCacheExportSafetyLimits.MaxAutomatedZoomLevel)
                    {
                        perTileSet.Add(new OgcTileCacheExportedTileSet
                        {
                            LayerIdentifier = layerResource.Name,
                            TileMatrixSetIdentifier = tileSetEntry.Name ?? tileSetEntry.SourceId,
                            MinZoom = request.MinZoom,
                            MaxZoom = request.MaxZoom,
                            Classification = MigrationFidelityAutomationStatuses.ManualReview,
                            Code = ImportCompatibilityCodes.OgcWmtsTileCacheZoomThresholdExceeded,
                            Warnings =
                            [
                                string.Create(CultureInfo.InvariantCulture,
                                    $"Requested max zoom {request.MaxZoom} exceeds the slice-4 safety threshold of {OgcTileCacheExportSafetyLimits.MaxAutomatedZoomLevel}; reclassify as manual review.")
                            ]
                        });
                        tileSetsSkipped++;
                        continue;
                    }

                    var projectedTileCount = ProjectTileCount(request, ResolveZoomZeroColumnCount(inventory, tileSetEntry));
                    if (projectedTileCount > OgcTileCacheExportSafetyLimits.MaxAutomatedTileCount)
                    {
                        perTileSet.Add(new OgcTileCacheExportedTileSet
                        {
                            LayerIdentifier = layerResource.Name,
                            TileMatrixSetIdentifier = tileSetEntry.Name ?? tileSetEntry.SourceId,
                            MinZoom = request.MinZoom,
                            MaxZoom = request.MaxZoom,
                            Classification = MigrationFidelityAutomationStatuses.ManualReview,
                            Code = ImportCompatibilityCodes.OgcWmtsTileCacheZoomThresholdExceeded,
                            Warnings =
                            [
                                string.Create(CultureInfo.InvariantCulture,
                                    $"Projected tile count {projectedTileCount} exceeds the slice-4 safety cap of {OgcTileCacheExportSafetyLimits.MaxAutomatedTileCount}; reclassify as manual review.")
                            ]
                        });
                        tileSetsSkipped++;
                        continue;
                    }

                    OgcTileCacheExportedTileSet outcome;
                    try
                    {
                        outcome = await ExportTileSetAsync(
                            request,
                            inventory,
                            layerResource,
                            tileSetEntry,
                            tileFormat,
                            styleIdentifier,
                            safeSourceUrl,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Intentionally broad: one tile-set's export (many tile fetches + sink
                        // writes) must not abort the rest of the plan. Any failure is recorded as
                        // a manual-review outcome for this tile-set only; the loop continues.
                        Log.TileSetExportFailed(_logger, layerResource.Name, tileSetEntry.SourceId, ex);
                        outcome = new OgcTileCacheExportedTileSet
                        {
                            LayerIdentifier = layerResource.Name,
                            TileMatrixSetIdentifier = tileSetEntry.Name ?? tileSetEntry.SourceId,
                            MinZoom = request.MinZoom,
                            MaxZoom = request.MaxZoom,
                            Classification = MigrationFidelityAutomationStatuses.ManualReview,
                            Code = ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed,
                            Warnings = [ToSafeFailureReason(ex)]
                        };
                    }

                    perTileSet.Add(outcome);
                    tilesPersisted += outcome.TilesPersisted;
                    tilesAlreadyPresent += outcome.TilesAlreadyPresent;
                    tilesFailed += outcome.TilesFailed;

                    if (string.Equals(outcome.Classification, MigrationFidelityAutomationStatuses.Automated, StringComparison.Ordinal))
                    {
                        tileSetsExported++;
                    }
                    else
                    {
                        tileSetsSkipped++;
                    }
                }
            }
        }

        stopwatch.Stop();
        Log.ExportCompleted(_logger, safeSourceUrl, tileSetsExported, tileSetsSkipped, tilesPersisted, tilesAlreadyPresent, tilesFailed, stopwatch.Elapsed.TotalSeconds);

        return new OgcTileCacheExportResult
        {
            Success = true,
            WasDryRun = request.DryRun,
            SourceServiceUrl = safeSourceUrl,
            TileSetsPlanned = tileSetsPlanned,
            TileSetsExported = tileSetsExported,
            TileSetsSkipped = tileSetsSkipped,
            TilesPersisted = tilesPersisted,
            TilesAlreadyPresent = tilesAlreadyPresent,
            TilesFailed = tilesFailed,
            TileSets = perTileSet,
            Warnings = topLevelWarnings,
            Manifest = manifest,
            Duration = stopwatch.Elapsed
        };
    }

    private async Task<OgcTileCacheExportedTileSet> ExportTileSetAsync(
        OgcTileCacheExportRequest request,
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource layerResource,
        MigrationManifestPlanEntry tileSetEntry,
        string tileFormat,
        string styleIdentifier,
        string safeSourceUrl,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var zoomZeroColumnCount = ResolveZoomZeroColumnCount(inventory, tileSetEntry);
        var template = ResolveTileTemplate(inventory, layerResource, tileFormat);
        var descriptor = new OgcTileCacheDescriptor
        {
            LayerIdentifier = layerResource.Name,
            TileMatrixSetIdentifier = tileSetEntry.Name ?? tileSetEntry.SourceId,
            SourceServiceUrl = safeSourceUrl,
            TileFormat = tileFormat,
            StyleIdentifier = styleIdentifier,
            MinZoom = request.MinZoom,
            MaxZoom = request.MaxZoom
        };

        string? targetTileCacheId = null;
        if (!request.DryRun)
        {
            targetTileCacheId = await _sink.EnsureTileCacheAsync(descriptor, cancellationToken).ConfigureAwait(false);
        }

        var serviceUri = new Uri(request.ServiceUrl, UriKind.Absolute);
        var linkedUrlPolicy = new MigrationLinkedUrlPolicy(request.AllowUnsafeLocalUrls, request.AllowedServiceHostSuffixes);
        var (sampleMinCol, _, sampleMinRow, _) = ResolveWindow(request.Window, request.MinZoom, zoomZeroColumnCount);
        var sampleTileUri = BuildTileUri(
            template,
            serviceUri,
            layerResource.Name,
            descriptor.TileMatrixSetIdentifier,
            styleIdentifier,
            tileFormat,
            request.MinZoom,
            sampleMinCol,
            sampleMinRow);
        if (!linkedUrlPolicy.Allows(sampleTileUri))
        {
            warnings.Add(
                $"WMTS tile URL host '{sampleTileUri.Host}' is not allowed by the migration host policy. Tile fetches were skipped.");
            return new OgcTileCacheExportedTileSet
            {
                LayerIdentifier = layerResource.Name,
                TileMatrixSetIdentifier = descriptor.TileMatrixSetIdentifier,
                TargetTileCacheId = targetTileCacheId,
                MinZoom = request.MinZoom,
                MaxZoom = request.MaxZoom,
                TilesPersisted = 0,
                TilesAlreadyPresent = 0,
                TilesFailed = 0,
                Classification = MigrationFidelityAutomationStatuses.ManualReview,
                Code = ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed,
                Warnings = [.. warnings]
            };
        }

        var inserted = 0;
        var alreadyPresent = 0;
        var failed = 0;

        for (var z = request.MinZoom; z <= request.MaxZoom; z++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (minCol, maxCol, minRow, maxRow) = ResolveWindow(request.Window, z, zoomZeroColumnCount);
            for (var x = minCol; x <= maxCol; x++)
            {
                for (var y = minRow; y <= maxRow; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var tileUri = BuildTileUri(template, serviceUri, layerResource.Name, descriptor.TileMatrixSetIdentifier, styleIdentifier, tileFormat, z, x, y);
                    if (!linkedUrlPolicy.Allows(tileUri))
                    {
                        if (warnings.Count == 0)
                        {
                            warnings.Add(
                                $"WMTS tile URL host '{tileUri.Host}' is not allowed by the migration host policy. Tile fetches were skipped.");
                        }

                        failed++;
                        continue;
                    }

                    if (request.DryRun)
                    {
                        continue;
                    }

                    try
                    {
                        var bytes = await FetchTileAsync(
                            new TileFetchRequest(tileUri, tileFormat, request.RequestTimeoutSeconds),
                            cancellationToken).ConfigureAwait(false);
                        var status = await _sink.WriteTileAsync(new OgcTileCacheRecord
                        {
                            TileCacheId = targetTileCacheId!,
                            Z = z,
                            X = x,
                            Y = y,
                            ContentType = tileFormat,
                            Content = bytes,
                            SourceUrl = ToSafeSourceUrl(tileUri.AbsoluteUri)
                        }, cancellationToken).ConfigureAwait(false);

                        if (status == OgcTileCacheWriteStatus.Inserted)
                        {
                            inserted++;
                        }
                        else
                        {
                            alreadyPresent++;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Intentionally broad: a single tile fetch/write failure (HTTP, sink
                        // storage, decoding) must not abort the whole tile-set export; count it
                        // as failed and continue with the remaining tiles in the window.
                        Log.TileFetchFailed(_logger, layerResource.Name, z, x, y, ex);
                        if (warnings.Count == 0)
                        {
                            warnings.Add($"Tile fetch failed (z={z},x={x},y={y}): {ToSafeFailureReason(ex)}");
                        }

                        failed++;
                    }
                }
            }
        }

        var classification = failed == 0
            ? MigrationFidelityAutomationStatuses.Automated
            : MigrationFidelityAutomationStatuses.ManualReview;
        var code = failed == 0
            ? ImportCompatibilityCodes.OgcWmtsTileCacheExported
            : ImportCompatibilityCodes.OgcWmtsTileCacheFetchFailed;

        return new OgcTileCacheExportedTileSet
        {
            LayerIdentifier = layerResource.Name,
            TileMatrixSetIdentifier = descriptor.TileMatrixSetIdentifier,
            TargetTileCacheId = targetTileCacheId,
            MinZoom = request.MinZoom,
            MaxZoom = request.MaxZoom,
            TilesPersisted = inserted,
            TilesAlreadyPresent = alreadyPresent,
            TilesFailed = failed,
            Classification = classification,
            Code = code,
            Warnings = [.. warnings]
        };
    }

    private readonly record struct TileFetchRequest(Uri TileUri, string ExpectedFormat, int TimeoutSeconds);

    private async Task<byte[]> FetchTileAsync(TileFetchRequest request, CancellationToken cancellationToken)
    {
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, request.TileUri);
        requestMessage.Headers.Accept.Clear();
        requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        requestMessage.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds <= 0 ? 30 : request.TimeoutSeconds));

        using var response = await _httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        return await ReadValidatedTilePayloadAsync(response, request.ExpectedFormat, timeout.Token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadValidatedTilePayloadAsync(
        HttpResponseMessage response,
        string expectedFormat,
        CancellationToken cancellationToken)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!IsAllowedTileContentType(mediaType))
        {
            throw new InvalidOperationException(
                $"WMTS tile response returned unexpected content type '{mediaType}'.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var totalRead = 0;
        var pool = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(pool.AsMemory(0, pool.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxTileBytes)
            {
                throw new InvalidOperationException(
                    $"Tile response exceeded the slice-4 maximum tile size of {MaxTileBytes} bytes.");
            }

            await buffer.WriteAsync(pool.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        var payload = buffer.ToArray();
        if (payload.Length == 0)
        {
            throw new InvalidOperationException("WMTS tile response returned an empty body.");
        }

        if (IsRasterImageFormat(expectedFormat) && !HasImageSignature(payload))
        {
            throw new InvalidOperationException(
                $"WMTS tile response body did not match a supported image signature for '{expectedFormat}'.");
        }

        return payload;
    }

    private static bool IsAllowedTileContentType(string? mediaType)
        => string.IsNullOrWhiteSpace(mediaType)
            || mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/vnd.mapbox-vector-tile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/x-protobuf", StringComparison.OrdinalIgnoreCase);

    private static bool IsRasterImageFormat(string? format)
        => !string.IsNullOrWhiteSpace(format) && format.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static bool HasImageSignature(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return true;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return true;
        }

        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F'
            && bytes[3] == '8' && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a')
        {
            return true;
        }

        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
        {
            return true;
        }

        if (bytes.Length >= 4
            && ((bytes[0] == 'I' && bytes[1] == 'I' && bytes[2] == 0x2A && bytes[3] == 0x00)
                || (bytes[0] == 'M' && bytes[1] == 'M' && bytes[2] == 0x00 && bytes[3] == 0x2A)))
        {
            return true;
        }

        return bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M';
    }

    private static int ResolveZoomZeroColumnCount(
        MigrationSourceInventoryArtifact inventory,
        MigrationManifestPlanEntry tileSetEntry)
    {
        var dependency = inventory.ExternalDependencies.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, tileSetEntry.SourceId, StringComparison.Ordinal));
        return dependency is null ? 1 : OgcWmtsMigrationPlanner.ResolveZoomZeroColumnCount(dependency) ?? 1;
    }

    private static (int MinCol, int MaxCol, int MinRow, int MaxRow) ResolveWindow(
        OgcTileCacheTileWindow? window,
        int z,
        int zoomZeroColumnCount)
    {
        var rowCount = checked(1 << z);
        var columnCount = checked(rowCount * zoomZeroColumnCount);
        if (window == null)
        {
            return (0, columnCount - 1, 0, rowCount - 1);
        }

        var minCol = Math.Clamp(window.MinColumn, 0, columnCount - 1);
        var maxCol = Math.Clamp(window.MaxColumn, 0, columnCount - 1);
        var minRow = Math.Clamp(window.MinRow, 0, rowCount - 1);
        var maxRow = Math.Clamp(window.MaxRow, 0, rowCount - 1);
        return (Math.Min(minCol, maxCol), Math.Max(minCol, maxCol), Math.Min(minRow, maxRow), Math.Max(minRow, maxRow));
    }

    private static int ProjectTileCount(OgcTileCacheExportRequest request, int zoomZeroColumnCount)
    {
        long total = 0;
        for (var z = request.MinZoom; z <= request.MaxZoom; z++)
        {
            var (minCol, maxCol, minRow, maxRow) = ResolveWindow(request.Window, z, zoomZeroColumnCount);
            total += checked((long)(maxCol - minCol + 1) * (maxRow - minRow + 1));
            if (total > int.MaxValue)
            {
                return int.MaxValue;
            }
        }

        return (int)total;
    }

    private static string? ResolveTileTemplate(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource layerResource,
        string tileFormat)
    {
        foreach (var dependency in inventory.ExternalDependencies)
        {
            if (!string.Equals(dependency.ResourceId, layerResource.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(dependency.Kind, "ogc-endpoint", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!dependency.Metadata.TryGetValue("operation", out var operation) ||
                !string.Equals(operation, "ResourceURL", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (dependency.Metadata.TryGetValue("format", out var format) &&
                !string.IsNullOrWhiteSpace(format) &&
                !string.Equals(format, tileFormat, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(dependency.Address))
            {
                return dependency.Address;
            }
        }

        return null;
    }

    private static Uri BuildTileUri(
        string? template,
        Uri serviceUri,
        string layerIdentifier,
        string tileMatrixSetIdentifier,
        string styleIdentifier,
        string tileFormat,
        int z,
        int x,
        int y)
    {
        if (!string.IsNullOrWhiteSpace(template))
        {
            var resolved = template
                .Replace("{TileMatrixSet}", tileMatrixSetIdentifier, StringComparison.Ordinal)
                .Replace("{TileMatrix}", z.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{TileCol}", x.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{TileRow}", y.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{Style}", styleIdentifier, StringComparison.Ordinal)
                .Replace("{Layer}", layerIdentifier, StringComparison.Ordinal);
            if (!MigrationSourceUrls.IsSourceRelativeHref(resolved) && Uri.TryCreate(resolved, UriKind.Absolute, out var templateUri))
            {
                return templateUri;
            }
        }

        var query = string.Create(CultureInfo.InvariantCulture,
            $"service=WMTS&version=1.0.0&request=GetTile&layer={Uri.EscapeDataString(layerIdentifier)}&style={Uri.EscapeDataString(styleIdentifier)}&tilematrixset={Uri.EscapeDataString(tileMatrixSetIdentifier)}&tilematrix={z}&tilerow={y}&tilecol={x}&format={Uri.EscapeDataString(tileFormat)}");
        var builder = new UriBuilder(serviceUri) { Query = query };
        return builder.Uri;
    }

    private static IReadOnlySet<string>? ToOrdinalSet(string[]? values)
    {
        if (values == null || values.Length == 0)
        {
            return null;
        }

        return new HashSet<string>(values, StringComparer.Ordinal);
    }

    private static IReadOnlyList<MigrationManifestServicePlan> ResolveWmtsPlans(MigrationManifestArtifact manifest)
        => manifest.ServicePlans
            .Where(plan => string.Equals(plan.ServiceType, "WMTS", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static plan => plan.SourceContainerId, StringComparer.Ordinal)
            .ToArray();

    private static OgcTileCacheExportResult CreateFailureResult(
        OgcTileCacheExportRequest request,
        string safeSourceUrl,
        string errorMessage,
        TimeSpan duration,
        MigrationSourceInventoryArtifact? inventory = null)
    {
        inventory ??= new MigrationSourceInventoryArtifact
        {
            SourceKind = SourceKindOgcWmts,
            Source = new MigrationSourceIdentity
            {
                DisplayName = "WMTS",
                BaseUrl = safeSourceUrl,
                Product = "OGC Web Map Tile Service",
                ServiceType = "WMTS"
            },
            AuthPosture = new MigrationInventoryAuthPosture { Mode = "anonymous" },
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
        return new OgcTileCacheExportResult
        {
            Success = false,
            WasDryRun = request.DryRun,
            SourceServiceUrl = safeSourceUrl,
            ErrorMessage = errorMessage,
            TileSets = [],
            Warnings = [errorMessage],
            Manifest = manifest,
            Duration = duration
        };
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
            Fragment = string.Empty
        };
        return builder.Uri.AbsoluteUri;
    }

    private static string ToSafeFailureReason(Exception ex)
        => ex switch
        {
            HttpRequestException => "WMTS tile endpoint could not be reached or returned an error response.",
            TaskCanceledException => "WMTS tile request timed out.",
            InvalidOperationException io => io.Message,
            _ => "WMTS tile fetch failed."
        };

    private static partial class Log
    {
        [LoggerMessage(7950, LogLevel.Information,
            "Starting WMTS tile-cache export from {SafeUrl} (job {JobId}, dryRun {DryRun})")]
        public static partial void ExportStarting(ILogger logger, string safeUrl, string jobId, bool dryRun);

        [LoggerMessage(7951, LogLevel.Information,
            "WMTS tile-cache export complete for {SafeUrl}: exported {Exported}, skipped {Skipped}, tiles inserted {Inserted}, already-present {AlreadyPresent}, failed {Failed} in {ElapsedSeconds:F1}s")]
        public static partial void ExportCompleted(ILogger logger, string safeUrl, int exported, int skipped, int inserted, int alreadyPresent, int failed, double elapsedSeconds);

        [LoggerMessage(7952, LogLevel.Warning, "WMTS tile-cache inventory scan failed for {SafeUrl}")]
        public static partial void InventoryScanFailed(ILogger logger, string safeUrl, Exception exception);

        [LoggerMessage(7953, LogLevel.Warning,
            "WMTS tile-set export failed for layer {Layer} tile-matrix-set {TileMatrixSet}")]
        public static partial void TileSetExportFailed(ILogger logger, string layer, string tileMatrixSet, Exception exception);

        [LoggerMessage(7954, LogLevel.Warning,
            "WMTS tile fetch failed for layer {Layer} z={Zoom} x={Col} y={Row}")]
        public static partial void TileFetchFailed(ILogger logger, string layer, int zoom, int col, int row, Exception exception);
    }
}
