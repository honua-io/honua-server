// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Microsoft.Extensions.Logging;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Security;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcCoverageImportService
{
    private const string GeoTiffFormat = "GeoTIFF";
    private const string CogFormat = "CloudOptimizedGeoTIFF";

    private const long MaxCoverageDownloadBytes = 8L * 1024 * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly IRasterImportService _rasterImportService;
    private readonly ILogger<OgcCoverageImportService> _logger;

    public OgcCoverageImportService(
        HttpClient httpClient,
        IRasterImportService rasterImportService,
        ILogger<OgcCoverageImportService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _rasterImportService = rasterImportService ?? throw new ArgumentNullException(nameof(rasterImportService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<OgcCoverageImportResult> ImportAsync(
        OgcCoverageImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Inventory);

        var serviceType = NormalizeServiceType(request.ServiceType);
        var serviceUri = ValidateServiceUri(request.ServiceUrl, request.AllowUnsafeLocalUrls);
        var applyMode = request.ApplyMode && !request.DryRun;

        // The HTTP client is registered with the scanner's pinned-DNS handler, which blocks
        // loopback/private/reserved addresses at connect time unless this ambient flag is set
        // for the current async flow (SSRF guard for the operator-supplied service URL).
        using var unsafeLocalUrlScope = OgcServiceMigrationScanner.CreateUnsafeLocalUrlScope(request.AllowUnsafeLocalUrls);

        var inventoryResources = request.Inventory.Resources
            .Where(static resource => string.Equals(resource.Kind, "coverage", StringComparison.Ordinal))
            .ToArray();
        var selectedResources = SelectResources(inventoryResources, request.CoverageSelection);
        var styleDiagnostics = CoverageStyleDiagnosticBuilder.Build(selectedResources);

        var targets = new List<MigrationManifestTargetResource>();
        var manualReviewItems = new List<MigrationManifestReviewItem>();
        var unsupportedItems = new List<MigrationManifestReviewItem>();
        var identityRemaps = new List<MigrationManifestIdentityRemap>();
        var records = new List<OgcCoverageImportRecord>();

        var targetServiceName = NormalizeTargetServiceName(
            request.TargetServiceName,
            request.Inventory.Source.DisplayName);

        foreach (var resource in selectedResources.OrderBy(static r => r.Id, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var classification = ClassifyResource(resource);
            var sourceCoverageId = resource.Name;
            var target = LookupTarget(request.Targets, resource);
            var targetName = NormalizeTargetName(
                target?.Name,
                resource.Title,
                resource.Name);
            var targetResourceId = $"target:{targetServiceName}:{ToStableId(targetName)}";
            var declaredCrs = resource.SpatialReferences
                .Select(static sr => sr.SourceValue ?? sr.CrsUri ?? (sr.Srid is { } srid ? $"EPSG:{srid}" : string.Empty))
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static value => value, StringComparer.Ordinal)
                .ToArray();
            var declaredBands = resource.Fields
                .Select(static field => field.Name)
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static value => value, StringComparer.Ordinal)
                .ToArray();

            identityRemaps.Add(new MigrationManifestIdentityRemap
            {
                SourceId = resource.Id,
                SourceKind = resource.Kind,
                TargetId = targetResourceId,
                TargetKind = "raster-coverage",
                TargetName = targetName,
                Action = classification.Action
            });

            if (!classification.IsAutomated)
            {
                var review = new MigrationManifestReviewItem
                {
                    SourceId = resource.Id,
                    Kind = resource.Kind,
                    Code = classification.Code,
                    Severity = classification.Severity,
                    Reason = classification.Reason,
                    ManualSteps = classification.ManualSteps,
                    Warnings = resource.Compatibility.Warnings
                };

                if (string.Equals(classification.Severity, "unsupported", StringComparison.Ordinal))
                {
                    unsupportedItems.Add(review);
                }
                else
                {
                    manualReviewItems.Add(review);
                }

                records.Add(new OgcCoverageImportRecord
                {
                    SourceCoverageId = sourceCoverageId,
                    TargetCoverageName = targetName,
                    OutputFormat = classification.OutputFormat,
                    Classification = classification.Severity,
                    Action = "manual-review",
                    DeclaredCrs = declaredCrs,
                    DeclaredBands = declaredBands,
                    Warnings = classification.ManualSteps
                });

                targets.Add(new MigrationManifestTargetResource
                {
                    SourceResourceId = resource.Id,
                    SourceKind = resource.Kind,
                    Action = "manual-review",
                    TargetResourceId = targetResourceId,
                    TargetServiceName = targetServiceName,
                    TargetResourceName = targetName,
                    MigrationMode = "raster-coverage-import",
                    SourceProtocol = serviceType,
                    Capabilities = resource.Capabilities,
                    SpatialReferences = resource.SpatialReferences,
                    Fields = resource.Fields,
                    ExternalDependencyIds = resource.ExternalDependencyIds,
                    Compatibility = resource.Compatibility
                });

                continue;
            }

            // Automated path — GeoTIFF/COG.
            var manifestTarget = new MigrationManifestTargetResource
            {
                SourceResourceId = resource.Id,
                SourceKind = resource.Kind,
                Action = applyMode ? "imported" : "planned",
                TargetResourceId = targetResourceId,
                TargetServiceName = targetServiceName,
                TargetResourceName = targetName,
                MigrationMode = "raster-coverage-import",
                SourceProtocol = serviceType,
                Capabilities = resource.Capabilities,
                SpatialReferences = resource.SpatialReferences,
                Fields = resource.Fields,
                ExternalDependencyIds = resource.ExternalDependencyIds,
                Compatibility = resource.Compatibility
            };

            if (!applyMode)
            {
                targets.Add(manifestTarget);
                records.Add(new OgcCoverageImportRecord
                {
                    SourceCoverageId = sourceCoverageId,
                    TargetCoverageName = targetName,
                    OutputFormat = classification.OutputFormat,
                    Classification = classification.Severity,
                    Action = "planned",
                    DeclaredCrs = declaredCrs,
                    DeclaredBands = declaredBands,
                    TargetLayerId = target?.LayerId
                });
                continue;
            }

            // Apply mode — actually download and import.
            if (target?.LayerId == null)
            {
                var warning = $"Coverage {sourceCoverageId} cannot be imported: no target layer was supplied.";
                manualReviewItems.Add(new MigrationManifestReviewItem
                {
                    SourceId = resource.Id,
                    Kind = resource.Kind,
                    Code = "OGC_COVERAGE_TARGET_LAYER_MISSING",
                    Severity = "manual-review",
                    Reason = warning,
                    ManualSteps = ["Provide targets[<coverage>].layerId before applying this coverage import."]
                });
                records.Add(new OgcCoverageImportRecord
                {
                    SourceCoverageId = sourceCoverageId,
                    TargetCoverageName = targetName,
                    OutputFormat = classification.OutputFormat,
                    Classification = classification.Severity,
                    Action = "skipped",
                    DeclaredCrs = declaredCrs,
                    DeclaredBands = declaredBands,
                    Warnings = [warning]
                });
                targets.Add(manifestTarget with { Action = "manual-review" });
                continue;
            }

            var record = await DownloadAndImportAsync(
                    request,
                    serviceUri,
                    serviceType,
                    resource,
                    classification,
                    target,
                    targetName,
                    declaredCrs,
                    declaredBands,
                    cancellationToken)
                .ConfigureAwait(false);
            records.Add(record);
            targets.Add(manifestTarget with
            {
                Action = record.Action switch
                {
                    "imported" => "imported",
                    "failed" => "failed",
                    _ => manifestTarget.Action
                }
            });
        }

        var summary = new MigrationManifestSummary
        {
            SourceResourceCount = inventoryResources.Length,
            TargetResourceCount = targets.Count,
            ManualReviewCount = manualReviewItems.Count,
            UnsupportedCount = unsupportedItems.Count
        };

        var manifest = new MigrationManifestArtifact
        {
            SourceKind = request.Inventory.SourceKind,
            Source = new MigrationSourceIdentity
            {
                DisplayName = request.Inventory.Source.DisplayName,
                BaseUrl = ToSafeUrl(serviceUri),
                Product = request.Inventory.Source.Product,
                Version = request.Inventory.Source.Version,
                Build = request.Inventory.Source.Build,
                ServiceType = request.Inventory.Source.ServiceType
            },
            Summary = summary,
            TargetResources = targets
                .OrderBy(static t => t.TargetResourceId, StringComparer.Ordinal)
                .ToArray(),
            IdentityRemaps = identityRemaps
                .OrderBy(static remap => remap.SourceId, StringComparer.Ordinal)
                .ToArray(),
            ManualReviewItems = manualReviewItems
                .OrderBy(static item => item.SourceId, StringComparer.Ordinal)
                .ToArray(),
            UnsupportedItems = unsupportedItems
                .OrderBy(static item => item.SourceId, StringComparer.Ordinal)
                .ToArray()
        };

        return new OgcCoverageImportResult
        {
            Manifest = manifest,
            Records = records
                .OrderBy(static record => record.SourceCoverageId, StringComparer.Ordinal)
                .ToArray(),
            ApplyMode = applyMode,
            DryRun = !applyMode,
            StyleDiagnostics = styleDiagnostics
        };
    }

    private async Task<OgcCoverageImportRecord> DownloadAndImportAsync(
        OgcCoverageImportRequest request,
        Uri serviceUri,
        string serviceType,
        MigrationInventoryResource resource,
        CoverageClassification classification,
        OgcCoverageImportTarget target,
        string targetName,
        string[] declaredCrs,
        string[] declaredBands,
        CancellationToken cancellationToken)
    {
        var sourceCoverageId = resource.Name;
        var layerId = target.LayerId!.Value;
        var warnings = new List<string>();
        string? stagedFile = null;
        var downloading = true;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, request.TimeoutSeconds)));

            var coverageUri = BuildGetCoverageUri(new CoverageUriContext(
                serviceUri,
                serviceType,
                request.Inventory,
                resource)
            {
                Version = request.Version,
                OutputFormat = classification.OutputFormat
            });
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, coverageUri);
            if (!string.IsNullOrWhiteSpace(request.Username))
            {
                httpRequest.Headers.Authorization = BasicAuthenticationHeader.Create(request.Username, request.Password);
            }

            using var response = await _httpClient
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            stagedFile = await StageGeoTiffAsync(response, sourceCoverageId, timeout.Token).ConfigureAwait(false);
            downloading = false;
            var byteCount = new FileInfo(stagedFile).Length;

            var importRequest = new RasterImportRequest
            {
                LayerId = layerId,
                Name = targetName,
                Description = target.Description ?? resource.Description,
                FilePath = stagedFile,
                FileName = $"{ToStableId(targetName)}.tif",
                Format = classification.OutputFormat == CogFormat
                    ? SupportedRasterFormat.CloudOptimizedGeoTiff
                    : SupportedRasterFormat.GeoTiff,
                TileZoomLevels = []
            };

            var importResult = await _rasterImportService
                .ImportAsync(importRequest, progress: null, timeout.Token)
                .ConfigureAwait(false);

            if (!importResult.Success)
            {
                return new OgcCoverageImportRecord
                {
                    SourceCoverageId = sourceCoverageId,
                    TargetCoverageName = targetName,
                    OutputFormat = classification.OutputFormat,
                    Classification = classification.Severity,
                    Action = "failed",
                    DeclaredCrs = declaredCrs,
                    DeclaredBands = declaredBands,
                    ByteCount = byteCount,
                    TargetLayerId = layerId,
                    Warnings = importResult.Warnings.Concat(warnings).ToArray(),
                    ErrorMessage = importResult.ErrorMessage,
                    FailureKind = OgcCoverageFailureKinds.Data
                };
            }

            warnings.AddRange(importResult.Warnings);
            return new OgcCoverageImportRecord
            {
                SourceCoverageId = sourceCoverageId,
                TargetCoverageName = targetName,
                OutputFormat = classification.OutputFormat,
                Classification = classification.Severity,
                Action = "imported",
                DeclaredCrs = declaredCrs,
                DeclaredBands = declaredBands,
                ByteCount = byteCount,
                RasterId = importResult.RasterId,
                TargetLayerId = layerId,
                Warnings = warnings.ToArray()
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException)
        {
            Log.CoverageDownloadFailed(_logger, sourceCoverageId, ex);
            var (failureKind, message) = downloading
                ? DescribeSourceFailure(ex, request.TimeoutSeconds)
                : DescribeImportFailure(ex, request.TimeoutSeconds);
            return new OgcCoverageImportRecord
            {
                SourceCoverageId = sourceCoverageId,
                TargetCoverageName = targetName,
                OutputFormat = classification.OutputFormat,
                Classification = classification.Severity,
                Action = "failed",
                DeclaredCrs = declaredCrs,
                DeclaredBands = declaredBands,
                TargetLayerId = layerId,
                Warnings = [.. warnings],
                ErrorMessage = message,
                FailureKind = failureKind
            };
        }
        finally
        {
            if (stagedFile != null)
            {
                TryDelete(stagedFile);
            }
        }
    }

    private static (string FailureKind, string Message) DescribeSourceFailure(Exception exception, int timeoutSeconds)
        => exception switch
        {
            OperationCanceledException => (OgcCoverageFailureKinds.SourceTimeout, string.Create(CultureInfo.InvariantCulture,
                $"The source service did not answer within {Math.Max(1, timeoutSeconds)} seconds.")),
            HttpRequestException { StatusCode: { } status } => (OgcCoverageFailureKinds.SourceUnavailable, string.Create(CultureInfo.InvariantCulture,
                $"The source service answered HTTP {(int)status} ({status}).")),
            HttpRequestException or HttpIOException => (OgcCoverageFailureKinds.SourceUnavailable,
                "The source service could not be reached or closed the connection."),
            _ => DescribeImportFailure(exception, timeoutSeconds),
        };

    // A timeout or local write error after the download finished, or while writing the staging file, is the import's.
    private static (string FailureKind, string Message) DescribeImportFailure(Exception exception, int timeoutSeconds)
        => exception is OperationCanceledException
            ? (OgcCoverageFailureKinds.Data, string.Create(CultureInfo.InvariantCulture,
                $"The coverage was downloaded but could not be imported within {Math.Max(1, timeoutSeconds)} seconds."))
            : (OgcCoverageFailureKinds.Data, "The downloaded coverage could not be imported.");

    private static async Task<string> StageGeoTiffAsync(
        HttpResponseMessage response,
        string sourceCoverageId,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } declaredLength && declaredLength > MaxCoverageDownloadBytes)
        {
            throw new InvalidDataException(
                $"GetCoverage response for {sourceCoverageId} declares {declaredLength} bytes, exceeding the {MaxCoverageDownloadBytes}-byte import limit.");
        }

        // A GUID name directly under the temp path (no shared fixed directory another local
        // user could pre-create), created exclusively and owner-only.
        var path = PrivateTempFile.NewPath("honua-ogc-coverage-import-", ".tif");
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var destination = PrivateTempFile.Create(path, FileOptions.Asynchronous);

            // Copy with an explicit byte ceiling: the response stream is source-controlled
            // (chunked responses carry no Content-Length), so an unbounded CopyToAsync could
            // fill the temp volume.
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long totalBytes = 0;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxCoverageDownloadBytes)
                    {
                        throw new InvalidDataException(
                            $"GetCoverage response for {sourceCoverageId} exceeded the {MaxCoverageDownloadBytes}-byte import limit.");
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (destination.Length == 0)
            {
                throw new InvalidDataException($"GetCoverage response was empty for {sourceCoverageId}.");
            }
        }
        catch
        {
            TryDelete(path);
            throw;
        }

        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Intentional broad catch: best-effort temp-file cleanup. The caller has already
            // completed (or failed) its own operation, so a deletion failure here must not
            // surface as a new exception.
        }
    }

    private static MigrationInventoryResource[] SelectResources(
        MigrationInventoryResource[] resources,
        string[] selection)
    {
        if (selection.Length == 0)
        {
            return resources;
        }

        var normalized = new HashSet<string>(
            selection.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()),
            StringComparer.Ordinal);

        return resources
            .Where(resource => normalized.Contains(resource.Id) || normalized.Contains(resource.Name))
            .ToArray();
    }

    private static OgcCoverageImportTarget? LookupTarget(
        IReadOnlyDictionary<string, OgcCoverageImportTarget> targets,
        MigrationInventoryResource resource)
    {
        if (targets.TryGetValue(resource.Name, out var target))
        {
            return target;
        }

        return targets.TryGetValue(resource.Id, out target) ? target : null;
    }

    private static string NormalizeTargetServiceName(string? candidate, string? fallback)
        => ToStableId(candidate ?? fallback ?? "raster-coverages");

    private static string NormalizeTargetName(string? explicitName, string? title, string fallback)
        => ToStableId(explicitName ?? title ?? fallback);

    private static CoverageClassification ClassifyResource(MigrationInventoryResource resource)
    {
        var code = resource.Compatibility.Code ?? OgcCoverageMigrationCompatibilityCodes.ManualReview;
        return code switch
        {
            OgcCoverageMigrationCompatibilityCodes.CogSupported => new CoverageClassification(
                IsAutomated: true,
                Severity: "automated",
                Action: "import",
                OutputFormat: CogFormat,
                Code: code,
                Reason: resource.Compatibility.Reason,
                ManualSteps: []),
            OgcCoverageMigrationCompatibilityCodes.GeoTiffSupported => new CoverageClassification(
                IsAutomated: true,
                Severity: "automated",
                Action: "import",
                OutputFormat: GeoTiffFormat,
                Code: code,
                Reason: resource.Compatibility.Reason,
                ManualSteps: []),
            OgcCoverageMigrationCompatibilityCodes.NetCdfUnsupported
                or OgcCoverageMigrationCompatibilityCodes.HdfUnsupported
                or OgcCoverageMigrationCompatibilityCodes.ZarrUnsupported
                or OgcCoverageMigrationCompatibilityCodes.ScientificFormatUnsupported => new CoverageClassification(
                    IsAutomated: false,
                    Severity: "unsupported",
                    Action: "manual-review",
                    OutputFormat: GuessFormatFromCode(code),
                    Code: code,
                    Reason: resource.Compatibility.Reason,
                    ManualSteps: BuildManualSteps(code)),
            _ => new CoverageClassification(
                IsAutomated: false,
                Severity: "manual-review",
                Action: "manual-review",
                OutputFormat: GeoTiffFormat,
                Code: code,
                Reason: resource.Compatibility.Reason,
                ManualSteps: resource.Compatibility.ManualSteps.Length > 0
                    ? resource.Compatibility.ManualSteps
                    : ["Run pilot coverage import and verify metadata, CRS, and band parity before promotion."])
        };
    }

    private static string GuessFormatFromCode(string code) => code switch
    {
        OgcCoverageMigrationCompatibilityCodes.NetCdfUnsupported => "NetCDF",
        OgcCoverageMigrationCompatibilityCodes.HdfUnsupported => "HDF",
        OgcCoverageMigrationCompatibilityCodes.ZarrUnsupported => "Zarr",
        _ => "Unknown"
    };

    private static string[] BuildManualSteps(string code) => code switch
    {
        OgcCoverageMigrationCompatibilityCodes.NetCdfUnsupported =>
        [
            "NetCDF coverage import depends on multidimensional format support (issue #1010). Track that issue before automating this coverage."
        ],
        OgcCoverageMigrationCompatibilityCodes.HdfUnsupported =>
        [
            "HDF coverage import depends on multidimensional format support (issue #1010). Track that issue before automating this coverage."
        ],
        OgcCoverageMigrationCompatibilityCodes.ZarrUnsupported =>
        [
            "Zarr coverage import depends on the Zarr ingest pipeline (issue #1009). Track that issue before automating this coverage."
        ],
        _ =>
        [
            "Coverage output format is not supported by the slice-2 GeoTIFF/COG import path. Re-evaluate after additional format pipelines land."
        ]
    };

    internal static string? TryGetSupportedWcsVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var trimmed = version.Trim();
        return trimmed.StartsWith("1.", StringComparison.Ordinal)
               || trimmed.StartsWith("2.", StringComparison.Ordinal)
            ? trimmed
            : null;
    }

    internal static string ResolveWcsVersion(string? explicitVersion, string? inventoryVersion)
        => !string.IsNullOrWhiteSpace(explicitVersion)
            ? explicitVersion.Trim()
            : TryGetSupportedWcsVersion(inventoryVersion) ?? "2.0.1";

    private readonly record struct CoverageUriContext(
        Uri ServiceUri,
        string ServiceType,
        MigrationSourceInventoryArtifact Inventory,
        MigrationInventoryResource Resource)
    {
        public string? Version { get; init; }

        public required string OutputFormat { get; init; }
    }

    private static Uri BuildGetCoverageUri(CoverageUriContext context)
    {
        var coverageId = context.Resource.Name;
        if (string.Equals(context.ServiceType, "OGC API Coverages", StringComparison.Ordinal))
        {
            return BuildOgcApiCoverageUri(context.ServiceUri, coverageId, context.OutputFormat);
        }

        // WCS path (1.x or 2.x). Honor the inventory source version when the request omits one,
        // defaulting to 2.0.1 when neither specifies a supported WCS version.
        var resolvedVersion = ResolveWcsVersion(context.Version, context.Inventory.Source.Version);
        var query = BuildWcsGetCoverageQuery(context, resolvedVersion);
        return new UriBuilder(context.ServiceUri)
        {
            Query = MigrationSourceUrls.BuildQuery(context.ServiceUri.Query, query)
        }.Uri;
    }

    private static Uri BuildOgcApiCoverageUri(Uri serviceUri, string coverageId, string outputFormat)
    {
        var builder = new UriBuilder(serviceUri);
        var basePath = builder.Path.TrimEnd('/');
        if (basePath.EndsWith("/collections", StringComparison.OrdinalIgnoreCase))
        {
            basePath = basePath[..^"/collections".Length];
        }

        builder.Path = $"{basePath}/collections/{Uri.EscapeDataString(coverageId)}/coverage";
        builder.Query = MigrationSourceUrls.BuildQuery(
            builder.Query,
            new Dictionary<string, string?>
            {
                ["f"] = outputFormat == CogFormat ? "tif" : "geotiff"
            });
        return builder.Uri;
    }

    private static Dictionary<string, string?> BuildWcsGetCoverageQuery(CoverageUriContext context, string resolvedVersion)
    {
        var coverageId = context.Resource.Name;
        var format = context.OutputFormat == CogFormat
            ? "image/tiff;application=geotiff;profile=cloud-optimized"
            : "image/tiff";
        var query = new Dictionary<string, string?>
        {
            ["service"] = "WCS",
            ["version"] = resolvedVersion,
            ["request"] = "GetCoverage",
            ["format"] = format
        };

        if (resolvedVersion.StartsWith("2.", StringComparison.Ordinal))
        {
            query["coverageId"] = coverageId;
        }
        else if (resolvedVersion.StartsWith("1.1", StringComparison.Ordinal))
        {
            query["identifier"] = coverageId;
            AddWcs11CoverageParameters(query, context.Inventory, context.Resource);
        }
        else
        {
            query["coverage"] = coverageId;
            AddWcs10CoverageParameters(query, context.Inventory, context.Resource);
        }

        return query;
    }

    private static void AddWcs11CoverageParameters(
        Dictionary<string, string?> query,
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        var (xAxis, yAxis) = FindSpatialAxes(inventory, resource.Id);
        if (FormatBbox(xAxis, yAxis) is not { } bbox)
        {
            return;
        }

        var crs = ResolveWcs11Crs(resource);
        query["boundingbox"] = string.IsNullOrWhiteSpace(crs) ? bbox : $"{bbox},{crs}";
    }

    private static void AddWcs10CoverageParameters(
        Dictionary<string, string?> query,
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        var (xAxis, yAxis) = FindSpatialAxes(inventory, resource.Id);
        if (ResolveWcs10Crs(resource) is { } crs)
        {
            query["crs"] = crs;
        }

        if (FormatBbox(xAxis, yAxis) is { } bbox)
        {
            query["bbox"] = bbox;
        }

        if (ReadAxisValue(xAxis, "resolution") is { } resX && ReadAxisValue(yAxis, "resolution") is { } resY)
        {
            query["resx"] = resX;
            query["resy"] = resY;
        }
    }

    private static MigrationSpatialReferenceInfo? PrimarySpatialReference(MigrationInventoryResource resource)
        => resource.SpatialReferences.FirstOrDefault(
                static sr => string.Equals(sr.Role, "native", StringComparison.OrdinalIgnoreCase))
            ?? resource.SpatialReferences.FirstOrDefault();

    private static string? ResolveWcs10Crs(MigrationInventoryResource resource)
    {
        var spatialRef = PrimarySpatialReference(resource);
        if (spatialRef is null)
        {
            return null;
        }

        return spatialRef.Srid is { } srid
            ? string.Create(CultureInfo.InvariantCulture, $"EPSG:{srid}")
            : ResolveWcs11Crs(resource);
    }

    private static string? ResolveWcs11Crs(MigrationInventoryResource resource)
    {
        var spatialRef = PrimarySpatialReference(resource);
        if (spatialRef is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(spatialRef.SourceValue))
        {
            return spatialRef.SourceValue.Trim();
        }

        if (!string.IsNullOrWhiteSpace(spatialRef.CrsUri))
        {
            return spatialRef.CrsUri.Trim();
        }

        return spatialRef.Srid is { } srid
            ? string.Create(CultureInfo.InvariantCulture, $"EPSG:{srid}")
            : null;
    }

    private static (MigrationExternalDependency? X, MigrationExternalDependency? Y) FindSpatialAxes(
        MigrationSourceInventoryArtifact inventory,
        string resourceId)
    {
        MigrationExternalDependency? xAxis = null;
        MigrationExternalDependency? yAxis = null;
        foreach (var dep in inventory.ExternalDependencies)
        {
            if (!string.Equals(dep.ResourceId, resourceId, StringComparison.Ordinal)
                || !string.Equals(dep.Kind, "coverage-axis", StringComparison.Ordinal))
            {
                continue;
            }

            if (xAxis is null && IsAxisMatch(dep, "x", ["x", "lon", "long", "longitude", "easting"]))
            {
                xAxis = dep;
            }
            else if (yAxis is null && IsAxisMatch(dep, "y", ["y", "lat", "latitude", "northing"]))
            {
                yAxis = dep;
            }
        }

        return (xAxis, yAxis);
    }

    private static bool IsAxisMatch(MigrationExternalDependency dep, string expectedType, string[] names)
    {
        var axisType = dep.Metadata.GetValueOrDefault("axisType") ?? dep.DependencyType;
        return string.Equals(axisType, expectedType, StringComparison.OrdinalIgnoreCase)
            || names.Any(name => string.Equals(dep.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FormatBbox(MigrationExternalDependency? xAxis, MigrationExternalDependency? yAxis)
    {
        var minX = ReadAxisValue(xAxis, "lowerBound");
        var minY = ReadAxisValue(yAxis, "lowerBound");
        var maxX = ReadAxisValue(xAxis, "upperBound");
        var maxY = ReadAxisValue(yAxis, "upperBound");
        return minX is not null && minY is not null && maxX is not null && maxY is not null
            ? $"{minX},{minY},{maxX},{maxY}"
            : null;
    }

    private static string? ReadAxisValue(MigrationExternalDependency? axis, string key)
        => axis is not null && axis.Metadata.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw.Trim()
            : null;

    [SuppressMessage("Performance", "CA1308:Normalize strings to uppercase", Justification = "Stable ASCII slug for manifest target identities.")]
    private static string ToStableId(string value)
    {
        var sb = new StringBuilder(value.Length);
        var lastWasSeparator = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasSeparator = false;
            }
            else
            {
                if (sb.Length > 0 && !lastWasSeparator)
                {
                    sb.Append('-');
                    lastWasSeparator = true;
                }
            }
        }

        while (sb.Length > 0 && sb[^1] == '-')
        {
            sb.Length--;
        }

        return sb.Length == 0 ? "coverage" : sb.ToString();
    }

    private static string NormalizeServiceType(string serviceType)
    {
        if (string.IsNullOrWhiteSpace(serviceType))
        {
            throw new ArgumentException("ServiceType is required.", nameof(serviceType));
        }

        var normalized = serviceType.Trim();
        if (normalized.Equals("WCS", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Web Coverage Service", StringComparison.OrdinalIgnoreCase))
        {
            return "WCS";
        }

        if (normalized.Equals("OGC API Coverages", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("OGC API - Coverages", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("Coverages", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("ogc-api-coverages", StringComparison.OrdinalIgnoreCase))
        {
            return "OGC API Coverages";
        }

        throw new ArgumentException($"Unsupported coverage service type: {serviceType}", nameof(serviceType));
    }

    private static Uri ValidateServiceUri(string serviceUrl, bool allowUnsafeLocalUrls)
    {
        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Coverage service URL must be an absolute HTTP or HTTPS URL.", nameof(serviceUrl));
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("Coverage service URL must not include embedded credentials.", nameof(serviceUrl));
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !allowUnsafeLocalUrls)
        {
            throw new ArgumentException("Coverage service URL must be HTTPS unless allowUnsafeLocalUrls is true.", nameof(serviceUrl));
        }

        return uri;
    }

    private static string ToSafeUrl(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty
        };
        return builder.Uri.ToString();
    }

    private readonly record struct CoverageClassification(
        bool IsAutomated,
        string Severity,
        string Action,
        string OutputFormat,
        string Code,
        string Reason,
        string[] ManualSteps);

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 8810,
            Level = LogLevel.Warning,
            Message = "OGC coverage import: failed to download or stage coverage {SourceCoverageId}.")]
        public static partial void CoverageDownloadFailed(ILogger logger, string sourceCoverageId, Exception exception);
    }
}
