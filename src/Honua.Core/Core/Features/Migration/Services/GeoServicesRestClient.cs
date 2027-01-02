// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.Logging;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer.Models;

namespace Honua.Core.Features.Migration.Services;

internal sealed partial class GeoServicesRestClient
{
    private const string DisallowedNetworkAddressMessage = "ArcGIS service URL resolves to a disallowed network address.";

    // A slow GSR endpoint must not exhaust the local socket pool during import discovery.
    private const int MaxConnectionsPerArcGisHost = 32;

    private static readonly PinnedDnsFailureMessages PinnedConnectionFailures = new(
        DisallowedNetworkAddressMessage,
        "Unable to establish a secure connection to the ArcGIS service host.");
    private const string InvalidServiceRootUrlMessage =
        "ArcGIS service URL must target a service root URL (FeatureServer or MapServer).";

    private readonly HttpClient _httpClient;
    private readonly ILogger<GeoServicesRestClient> _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _hostAddressResolver;
    private readonly ConcurrentDictionary<string, CachedGeoServicesToken> _mintedTokens = new(StringComparer.Ordinal);

    public GeoServicesRestClient(
        HttpClient httpClient,
        ILogger<GeoServicesRestClient> logger,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostAddressResolver = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hostAddressResolver = hostAddressResolver ?? MigrationPinnedDns.SystemHostAddressResolver;
    }

    internal static PinnedDnsHandlerOptions PinnedDnsOptions { get; } = new()
    {
        Messages = PinnedConnectionFailures,
        MaxConnectionsPerServer = MaxConnectionsPerArcGisHost,
    };

    public async Task<GeoservicesServiceInfo> DiscoverServiceAsync(
        string serviceUrl,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        Log.DiscoveringService(_logger, normalizedUrl);

        var serviceResponse = await ExecuteSourceRequestAsync(
            normalizedUrl,
            $"{normalizedUrl}?f=json",
            timeoutSeconds,
            maxRetries,
            credentials,
            static (client, serviceId, ct) => client.GetServiceInfoAsync(serviceId, ct),
            cancellationToken).ConfigureAwait(false);

        var layers = new List<GeoservicesLayerInfo>();

        // GSR lists nonspatial resources separately, but they use the same
        // metadata/query endpoints and must be available to the import planner.
        var resources = (serviceResponse.Layers ?? [])
            .Concat(serviceResponse.Tables ?? [])
            .DistinctBy(resource => resource.Id);
        foreach (var layer in resources)
        {
            try
            {
                var layerInfo = await GetLayerInfoAsync(
                    normalizedUrl,
                    layer.Id,
                    timeoutSeconds,
                    maxRetries,
                    cancellationToken,
                    credentials);
                layers.Add(layerInfo);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Per-resource failures (including per-request timeouts) degrade to a
                // warning, but caller cancellation must abort the whole discovery
                // instead of logging every remaining resource as failed.
                Log.LayerDiscoveryFailed(_logger, layer.Id, layer.Name ?? "unknown", ex);
            }
        }

        return new GeoservicesServiceInfo
        {
            ServiceUrl = normalizedUrl,
            ServiceName = string.IsNullOrWhiteSpace(serviceResponse.ServiceDescription)
                ? ExtractServiceName(normalizedUrl)
                : serviceResponse.ServiceDescription,
            Description = serviceResponse.Description,
            SpatialReferenceWkid = AdvertisedOrNull(serviceResponse.SpatialReference?.Wkid),
            MaxRecordCount = AdvertisedOrNull(serviceResponse.MaxRecordCount),
            Capabilities = ParseCapabilities(serviceResponse.Capabilities),
            Layers = layers.ToArray(),
            Version = FormatVersion(serviceResponse.CurrentVersion),
            SupportedQueryFormats = ParseQueryFormats(serviceResponse.SupportedQueryFormats)
        };
    }

    public async Task<GeoservicesLayerInfo> GetLayerInfoAsync(
        string serviceUrl,
        int layerId,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        var layerUrl = $"{normalizedUrl}/{layerId}?f=json";

        var layerResponse = await ExecuteSourceRequestAsync(
            normalizedUrl,
            layerUrl,
            timeoutSeconds,
            maxRetries,
            credentials,
            (client, serviceId, ct) => client.GetLayerInfoAsync(serviceId, layerId, ct),
            cancellationToken).ConfigureAwait(false);

        // Try to get feature count
        int? featureCount = null;
        try
        {
            var count = await QueryFeatureCountAsync(
                normalizedUrl,
                layerId,
                whereClause: null,
                timeoutSeconds,
                maxRetries,
                cancellationToken,
                credentials).ConfigureAwait(false);
            featureCount = checked((int)count);
        }
        // Best-effort enrichment only: a failed or timed-out count query still surfaces the rest of the
        // layer metadata. Cancellation by the caller must propagate rather than be swallowed as a
        // "count unavailable" result.
        catch (InvalidOperationException ex)
            when (ex.Message.StartsWith("ArcGIS response error", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Log.FeatureCountFailed(_logger, layerId, ex);
        }

        var subtypeResult = GeoServicesSubtypeParser.Parse(
            layerResponse.SubtypeField, layerResponse.DefaultSubtypeCode, layerResponse.Subtypes);
        if (subtypeResult.Subtypes is null && !subtypeResult.Truncated)
        {
            subtypeResult = GeoServicesSubtypeParser.ParseFeatureTypes(layerResponse.TypeIdField, layerResponse.Types);
        }

        var ruleResult = GeoServicesAttributeRuleParser.Parse(layerResponse.AttributeRules);

        return new GeoservicesLayerInfo
        {
            Id = layerResponse.Id,
            Name = layerResponse.Name ?? $"Layer {layerResponse.Id}",
            Description = layerResponse.Description,
            GeometryType = layerResponse.GeometryType,
            HasZ = layerResponse.HasZ ?? false,
            HasM = layerResponse.HasM ?? false,
            SupportsPagination = layerResponse.SupportsPagination
                ?? GetOptionalSourceBoolean(layerResponse.AdvancedQueryCapabilities, "supportsPagination"),
            SpatialReferenceWkid = AdvertisedOrNull(layerResponse.Extent?.SpatialReference?.Wkid),
            MaxRecordCount = AdvertisedOrNull(layerResponse.MaxRecordCount),
            Fields = ParseFields(layerResponse.Fields),
            Relationships = layerResponse.Relationships is { ValueKind: JsonValueKind.Array } relationships
                ? relationships.Deserialize(GeoServicesJsonContext.Default.GeoservicesRelationshipInfoArray) ?? []
                : [],
            Type = layerResponse.Type,
            HasAttachments = layerResponse.HasAttachments,
            GlobalIdField = layerResponse.GlobalIdField,
            MinScale = layerResponse.MinScale,
            MaxScale = layerResponse.MaxScale,
            Extent = ParseExtent(layerResponse.Extent),
            FeatureCount = featureCount,
            DrawingInfoJson = layerResponse.DrawingInfo is { ValueKind: JsonValueKind.Object } drawingInfo
                ? drawingInfo.GetRawText()
                : null,
            // Persisted through publish so the subtype field + subtype labels/overrides
            // survive to the served FeatureServer surface. A subtype set over the cap is
            // carried via SubtypesTruncated into fidelity evaluation.
            Subtypes = subtypeResult.Subtypes,
            SubtypesTruncated = subtypeResult.Truncated,
            SubtypesUnsupportedDetail = subtypeResult.UnsupportedDetail,
            // Persisted through publish so calculation/constraint/validation rules survive
            // to the served FeatureServer surface and fire on applyEdits. An over-cap rule
            // set is carried via AttributeRulesTruncated into fidelity evaluation.
            AttributeRules = ruleResult.Rules,
            AttributeRulesTruncated = ruleResult.Truncated,
            EditFieldsInfo = ParseEditFieldsInfo(layerResponse.AdditionalProperties)
        };
    }

    public async Task<long[]> QueryObjectIdsAsync(
        string serviceUrl,
        int layerId,
        string? whereClause,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        var query = new FeatureServerQueryParams { Where = whereClause ?? "1=1" };
        var objectIds = await ExecuteSourceRequestAsync(
            normalizedUrl,
            $"{normalizedUrl}/{layerId}/query",
            timeoutSeconds,
            maxRetries,
            credentials,
            (client, serviceId, ct) => client.QueryIdsAsync(serviceId, layerId, query, ct),
            cancellationToken).ConfigureAwait(false);

        return [.. objectIds];
    }

    public async Task<long> QueryFeatureCountAsync(
        string serviceUrl,
        int layerId,
        string? whereClause,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        var query = new FeatureServerQueryParams
        {
            Where = string.IsNullOrWhiteSpace(whereClause) ? "1=1" : whereClause
        };

        return await ExecuteSourceRequestAsync(
            normalizedUrl,
            $"{normalizedUrl}/{layerId}/query",
            timeoutSeconds,
            maxRetries,
            credentials,
            (client, serviceId, ct) => client.QueryCountAsync(serviceId, layerId, query, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<BoundingBox?> QueryFeatureExtentAsync(
        string serviceUrl,
        int layerId,
        string? whereClause,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        var query = new FeatureServerQueryParams
        {
            // QueryExtentAsync supplies the extent flag. Setting it here as well sends
            // duplicate parameters, which source services reject instead of returning an extent.
            Where = string.IsNullOrWhiteSpace(whereClause) ? "1=1" : whereClause
        };

        var extent = await ExecuteSourceRequestAsync(
            normalizedUrl,
            $"{normalizedUrl}/{layerId}/query",
            timeoutSeconds,
            maxRetries,
            credentials,
            (client, serviceId, ct) => client.QueryExtentAsync(serviceId, layerId, query, ct),
            cancellationToken).ConfigureAwait(false);

        if (extent is null)
        {
            return null;
        }

        // LatestWkid is a non-nullable int, so a response that only sends wkid leaves it at 0.
        // Prefer a positive latest wkid, then the advertised wkid. An all-zero envelope with no
        // SRID is an empty answer, not a real extent at the origin.
        var srid = 0;
        if (extent.SpatialReference is { } spatial)
        {
            srid = spatial.LatestWkid > 0 ? spatial.LatestWkid : spatial.Wkid;
        }

        // codeql[cs/equality-on-floats]: all-zero envelope is the empty-answer sentinel, not an extent near the origin
        if (srid <= 0 && extent.Xmin == 0d && extent.Ymin == 0d && extent.Xmax == 0d && extent.Ymax == 0d)
        {
            return null;
        }

        return BoundingBox.Create(
            extent.Xmin,
            extent.Ymin,
            extent.Xmax,
            extent.Ymax,
            srid > 0 ? srid : null);
    }

    public async Task<GeoServicesAttachmentQueryResponse> QueryAttachmentsAsync(
        string serviceUrl,
        int layerId,
        IReadOnlyCollection<long> objectIds,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(objectIds);

        if (objectIds.Count == 0)
        {
            return new GeoServicesAttachmentQueryResponse { AttachmentGroups = [] };
        }

        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        var objectIdList = objectIds as IReadOnlyList<long> ?? [.. objectIds];
        var response = await ExecuteSourceRequestAsync(
            normalizedUrl,
            $"{normalizedUrl}/{layerId}/queryAttachments",
            timeoutSeconds,
            maxRetries,
            credentials,
            (client, serviceId, ct) => client.QueryAttachmentsAsync(serviceId, layerId, objectIdList, ct),
            cancellationToken).ConfigureAwait(false);

        return new GeoServicesAttachmentQueryResponse
        {
            AttachmentGroups = response.AttachmentGroups
                .Select(static group => new GeoServicesAttachmentGroup
                {
                    ParentObjectId = group.ParentObjectId,
                    ParentGlobalId = group.ParentGlobalId,
                    AttachmentInfos = group.AttachmentInfos
                        .Select(static info => new GeoServicesAttachmentInfo
                        {
                            Id = info.Id ?? 0,
                            Name = info.Name,
                            ContentType = info.ContentType,
                            Size = info.Size ?? 0,
                            Keywords = info.Keywords
                        })
                        .ToArray()
                })
                .ToArray()
        };
    }

    public async Task<GeoServicesAttachmentDownload> DownloadAttachmentAsync(
        string serviceUrl,
        int layerId,
        long featureObjectId,
        long attachmentId,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);
        var request = new FeatureAttachmentDownloadRequest
        {
            Source = new FeatureSource { LayerId = layerId },
            ObjectId = featureObjectId,
            AttachmentId = attachmentId
        };

        // The attachment stream outlives this call, so the per-call source client is handed to the
        // download wrapper instead of being disposed here.
        return await ExecuteWithMintedTokenEvictionAsync(
            new TokenMintTarget(normalizedUrl, timeoutSeconds, maxRetries) { Credentials = credentials },
            async (effectiveCredentials, ct) =>
            {
                var sourceHttpClient = CreateSourceHttpClient(effectiveCredentials);
                try
                {
                    var content = await ExecuteSourceRequestAsync(
                        sourceHttpClient,
                        normalizedUrl,
                        $"{normalizedUrl}/{layerId}/{featureObjectId}/attachments/{attachmentId}",
                        timeoutSeconds,
                        maxRetries,
                        effectiveCredentials,
                        (client, serviceId, innerCt) => client.DownloadAttachmentAsync(
                            request with { Source = request.Source with { ServiceId = serviceId } },
                            innerCt),
                        ct).ConfigureAwait(false);

                    return new GeoServicesAttachmentDownload(new GeoServicesAttachmentDownloadOptions
                    {
                        Content = content.Content,
                        ContentType = content.Info.ContentType ?? "application/octet-stream",
                        ContentLength = content.Info.Size,
                        Owner = sourceHttpClient,
                        IdleTimeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null
                    });
                }
                catch
                {
                    sourceHttpClient.Dispose();
                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GeoServicesQueryResult> QueryFeaturesAsync(
        string serviceUrl,
        int layerId,
        int offset,
        int batchSize,
        string? whereClause,
        string[]? outFields,
        int? outSrid,
        int timeoutSeconds,
        int maxRetries,
        CancellationToken cancellationToken,
        GeoservicesCredentialDescriptor? credentials = null,
        IReadOnlyCollection<long>? objectIds = null)
    {
        var normalizedUrl = NormalizeServiceUrl(serviceUrl);

        // An empty objectIds window selects nothing. Sending it would drop the objectIds filter and
        // page the whole layer instead.
        if (objectIds is { Count: 0 })
        {
            return new GeoServicesQueryResult { Features = [] };
        }

        var query = new FeatureServerQueryParams
        {
            Where = whereClause ?? "1=1",
            OutFields = outFields != null ? string.Join(",", outFields) : "*",
            ReturnGeometry = true,
            // GSR omits elevation and measures unless explicitly requested,
            // even when the layer advertises them. Preserve both on every page.
            ReturnZ = true,
            ReturnM = true,
            ObjectIds = objectIds is null ? null : objectIds as IReadOnlyList<long> ?? [.. objectIds],
            ResultOffset = objectIds is null ? offset : null,
            ResultRecordCount = objectIds is null ? batchSize : null,
            OutSR = outSrid
        };

        Log.QueryingFeatures(_logger, layerId, offset, batchSize);

        var response = await ExecuteSourceRequestAsync(
            normalizedUrl,
            $"{normalizedUrl}/{layerId}/query",
            timeoutSeconds,
            maxRetries,
            credentials,
            (client, serviceId, ct) => client.QueryAsync(serviceId, layerId, query, ct),
            cancellationToken).ConfigureAwait(false);

        return new GeoServicesQueryResult
        {
            Features = response.Features is { Count: > 0 } features
                ? features.Select(static feature => new GeoServicesSourceFeature
                {
                    Attributes = feature.Attributes,
                    Geometry = feature.Geometry
                }).ToArray()
                : [],
            ExceededTransferLimit = response.ExceededTransferLimit,
            SpatialReferenceWkid = AdvertisedOrNull(response.SpatialReference?.Wkid)
        };
    }

    private static void ApplyAuthorizationHeader(
        HttpRequestMessage request,
        GeoservicesCredentialDescriptor? credentials)
    {
        EnsureSecretPermittedFor(request, credentials);
        var mode = credentials?.GetNormalizedMode();
        if (credentials is { } credential &&
            (mode == GeoservicesAuthenticationModes.Token || mode == GeoservicesAuthenticationModes.OAuth) &&
            !string.IsNullOrWhiteSpace(credential.AccessToken))
        {
            request.Headers.TryAddWithoutValidation(
                "X-Esri-Authorization",
                $"Bearer {credential.AccessToken}");
            if (!string.IsNullOrWhiteSpace(credential.Referer))
            {
                request.Headers.TryAddWithoutValidation("Referer", credential.Referer.Trim());
            }
            return;
        }

        if (credentials?.GetNormalizedMode() != GeoservicesAuthenticationModes.Basic ||
            string.IsNullOrWhiteSpace(credentials.Username) ||
            string.IsNullOrWhiteSpace(credentials.Password))
        {
            return;
        }

        request.Headers.Authorization = BasicAuthenticationHeader.Create(credentials.Username, credentials.Password);
    }

    private static void EnsureSecretPermittedFor(HttpRequestMessage request, GeoservicesCredentialDescriptor? credentials)
    {
        var usesReference = !string.IsNullOrWhiteSpace(credentials?.AccessTokenSecretReference) ||
                            !string.IsNullOrWhiteSpace(credentials?.PasswordSecretReference) ||
                            credentials?.ResolvedSecretOrigins.Count > 0;
        if (usesReference &&
            credentials!.HasPlaintextSecret &&
            !RequestSecretDestination.IsAmong(credentials.ResolvedSecretOrigins, request.RequestUri))
        {
            throw new RequestSecretReferenceException(RequestSecretReferenceException.UnboundDestinationMessage);
        }
    }

    private static ResiliencePolicyOptions BuildHttpOptions(int maxRetries)
    {
        return new ResiliencePolicyOptions
        {
            MaxRetryAttempts = Math.Max(0, maxRetries),
            BaseDelay = TimeSpan.FromSeconds(1),
            JitterPercentage = 0.2
        };
    }

    private static Exception CreateGeoServicesResponseException(
        GeoServicesSourceError error,
        string url,
        GeoservicesCredentialDescriptor? credentials = null)
    {
        if (error.Code is 401 or 403 or 498 or 499)
        {
            return CreateAuthenticationException(error.Code, url, credentials);
        }

        var details = error.Details is { Length: > 0 }
            ? $" Details: {string.Join("; ", error.Details)}"
            : string.Empty;
        return new InvalidOperationException(
            $"ArcGIS response error {error.Code} for '{RedactGeoServicesTokenParameters(url)}': {error.Message ?? "Unknown error"}.{details}");
    }

    private static GeoServicesAuthenticationException CreateAuthenticationException(
        int statusCode,
        string url,
        GeoservicesCredentialDescriptor? credentials)
    {
        var credentialsSupplied = !string.IsNullOrWhiteSpace(credentials?.AccessToken)
            || (credentials is { } c
                && !string.IsNullOrWhiteSpace(c.Username)
                && !string.IsNullOrWhiteSpace(c.Password));

        var kind = statusCode switch
        {
            498 => GeoServicesAuthenticationFailureKind.CredentialExpired,
            499 => GeoServicesAuthenticationFailureKind.CredentialRequired,
            403 => GeoServicesAuthenticationFailureKind.CredentialDenied,
            401 => credentialsSupplied
                ? GeoServicesAuthenticationFailureKind.CredentialDenied
                : GeoServicesAuthenticationFailureKind.CredentialRequired,
            _ => GeoServicesAuthenticationFailureKind.CredentialDenied
        };

        var redactedUrl = RedactGeoServicesTokenParameters(url);
        var message = kind switch
        {
            GeoServicesAuthenticationFailureKind.CredentialExpired =>
                $"ArcGIS credential expired (HTTP {statusCode}) for '{redactedUrl}'.",
            GeoServicesAuthenticationFailureKind.CredentialRequired =>
                $"ArcGIS service requires authentication (HTTP {statusCode}) for '{redactedUrl}'.",
            _ =>
                $"ArcGIS credential denied (HTTP {statusCode}) for '{redactedUrl}'."
        };

        return new GeoServicesAuthenticationException(kind, statusCode, message);
    }

    private static string RedactGeoServicesTokenParameters(string value)
    {
        const string TokenParameter = "token=";
        const string Redacted = "<redacted>";

        var searchStart = 0;
        while (true)
        {
            var tokenIndex = value.IndexOf(TokenParameter, searchStart, StringComparison.OrdinalIgnoreCase);
            if (tokenIndex < 0)
            {
                return value;
            }

            var valueStart = tokenIndex + TokenParameter.Length;
            var valueEnd = valueStart;
            while (valueEnd < value.Length && value[valueEnd] is not '&' and not ' ' and not '\'' and not '"')
            {
                valueEnd++;
            }

            value = string.Concat(value.AsSpan(0, valueStart), Redacted, value.AsSpan(valueEnd));
            searchStart = valueStart + Redacted.Length;
        }
    }

    internal static string NormalizeServiceUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var normalizedUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (!IsServiceRootUrl(normalizedUrl))
            {
                throw new HttpRequestException(InvalidServiceRootUrlMessage);
            }

            return normalizedUrl;
        }

        return url.TrimEnd('/');
    }

    private static bool IsServiceRootUrl(string normalizedUrl)
    {
        var segments = normalizedUrl.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 &&
            (segments[^1].Equals("FeatureServer", StringComparison.OrdinalIgnoreCase)
             || segments[^1].Equals("MapServer", StringComparison.OrdinalIgnoreCase));
    }

    private async Task EnsureSafeOutboundUriAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new HttpRequestException("ArcGIS service URL must be a valid HTTPS URL.");
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            throw new HttpRequestException("ArcGIS service URL must not include embedded credentials.");
        }

        if (uri.IsLoopback || OutboundHttpUrlValidator.IsLocalhostHostName(uri.Host))
        {
            throw new HttpRequestException(DisallowedNetworkAddressMessage);
        }

        _ = await ResolveAllowedAddressesAsync(uri.DnsSafeHost, _hostAddressResolver, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IPAddress[]> ResolveAllowedAddressesAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        CancellationToken cancellationToken)
        => await PinnedDnsConnector.TryResolveAllowedAddressesAsync(host, hostAddressResolver, cancellationToken).ConfigureAwait(false)
           ?? throw new HttpRequestException(DisallowedNetworkAddressMessage);

    private static string ExtractServiceName(string url)
    {
        var segments = url.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Find FeatureServer or MapServer and get the previous segment
        for (int i = segments.Length - 1; i >= 0; i--)
        {
            if (segments[i].Equals("FeatureServer", StringComparison.OrdinalIgnoreCase) ||
                segments[i].Equals("MapServer", StringComparison.OrdinalIgnoreCase))
            {
                return i > 0 ? segments[i - 1] : "Unknown Service";
            }
        }

        return segments.Length > 0 ? segments[^1] : "Unknown Service";
    }

    private static string[] ParseCapabilities(string? capabilities)
    {
        if (string.IsNullOrWhiteSpace(capabilities))
            return [];

        return capabilities.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string[] ParseQueryFormats(string? formats)
    {
        if (string.IsNullOrWhiteSpace(formats))
            return ["JSON"];

        return formats.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static GeoservicesFieldInfo[] ParseFields(IReadOnlyList<FeatureServerField>? fields)
    {
        if (fields == null || fields.Count == 0)
            return [];

        return fields.Select(f =>
        {
            var parsedDomain = GeoServicesFieldDomainParser.ParseDomain(f.Domain);
            return new GeoservicesFieldInfo
            {
                Name = string.IsNullOrEmpty(f.Name) ? "unknown" : f.Name,
                Type = string.IsNullOrEmpty(f.Type) ? "esriFieldTypeString" : f.Type,
                Alias = f.Alias,
                Length = f.Length,
                Nullable = f.IsNullable ?? true,
                Domain = parsedDomain.Domain,
                DomainTruncated = parsedDomain.Truncated,
                TruncatedDomainName = parsedDomain.DomainName
            };
        }).ToArray();
    }

    private static GeoServicesExtent? ParseExtent(FeatureServerExtent? extent)
    {
        if (extent == null)
            return null;

        return new GeoServicesExtent
        {
            Xmin = extent.Xmin,
            Ymin = extent.Ymin,
            Xmax = extent.Xmax,
            Ymax = extent.Ymax,
            SpatialReferenceWkid = AdvertisedOrNull(extent.SpatialReference?.Wkid)
        };
    }

    private static string? FormatVersion(JsonElement? version)
    {
        if (version is null)
        {
            return null;
        }

        var element = version.Value;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString(),
            _ => element.ToString()
        };
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 7500,
            Level = LogLevel.Information,
            Message = "Discovering ArcGIS service at {ServiceUrl}")]
        public static partial void DiscoveringService(ILogger logger, string serviceUrl);

        [LoggerMessage(
            EventId = 7501,
            Level = LogLevel.Warning,
            Message = "Failed to discover layer {LayerId} ({LayerName})")]
        public static partial void LayerDiscoveryFailed(
            ILogger logger, int layerId, string layerName, Exception exception);

        [LoggerMessage(
            EventId = 7502,
            Level = LogLevel.Debug,
            Message = "Querying features from layer {LayerId}, offset={Offset}, batchSize={BatchSize}")]
        public static partial void QueryingFeatures(
            ILogger logger, int layerId, int offset, int batchSize);

        [LoggerMessage(
            EventId = 7503,
            Level = LogLevel.Debug,
            Message = "Failed to get feature count for layer {LayerId}")]
        public static partial void FeatureCountFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(
            EventId = 7504,
            Level = LogLevel.Warning,
            Message = "ArcGIS request attempt {Attempt}/{MaxRetries} failed, retrying in {DelaySeconds}s: {ErrorMessage}")]
        public static partial void RetryingRequest(
            ILogger logger, int attempt, int maxRetries, double delaySeconds, string errorMessage);
    }
}

// Auth failures are classified without copying raw token material into logs or job state.
internal enum GeoServicesAuthenticationFailureKind
{
    CredentialRequired,
    CredentialExpired,
    CredentialDenied
}

internal sealed class GeoServicesAuthenticationException : HttpRequestException
{
    public GeoServicesAuthenticationException(
        GeoServicesAuthenticationFailureKind kind,
        int upstreamStatusCode,
        string message)
        : base(message)
    {
        Kind = kind;
        UpstreamStatusCode = upstreamStatusCode;
    }

    public GeoServicesAuthenticationFailureKind Kind { get; }

    public int UpstreamStatusCode { get; }
}

internal sealed record GeoServicesQueryResult
{
    public required GeoServicesSourceFeature[] Features { get; init; }
    public bool ExceededTransferLimit { get; init; }
    public int? SpatialReferenceWkid { get; init; }
}

// JSON response models for GeoServices REST API
#pragma warning disable CA1812 // Internal class is never instantiated (used for JSON deserialization)

internal sealed record GeoServicesSourceFeature
{
    [JsonPropertyName("attributes")]
    public Dictionary<string, JsonElement>? Attributes { get; init; }

    [JsonPropertyName("geometry")]
    public JsonElement? Geometry { get; init; }
}

internal sealed record GeoServicesSourceError
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("details")]
    public string[]? Details { get; init; }
}

internal sealed record GeoServicesAttachmentQueryResponse
{
    [JsonPropertyName("attachmentGroups")]
    public GeoServicesAttachmentGroup[]? AttachmentGroups { get; init; }
}

internal sealed record GeoServicesAttachmentGroup
{
    [JsonPropertyName("parentObjectId")]
    public long ParentObjectId { get; init; }

    [JsonPropertyName("parentGlobalId")]
    public string? ParentGlobalId { get; init; }

    [JsonPropertyName("attachmentInfos")]
    public GeoServicesAttachmentInfo[]? AttachmentInfos { get; init; }
}

internal sealed record GeoServicesAttachmentInfo
{
    [JsonPropertyName("id")]
    public long Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("keywords")]
    public string? Keywords { get; init; }
}

#pragma warning restore CA1812

internal sealed class GeoServicesAttachmentDownloadOptions
{
    public required Stream Content { get; init; }
    public string ContentType { get; init; } = "application/octet-stream";
    public long? ContentLength { get; init; }
    public required IDisposable Owner { get; init; }
    public TimeSpan? IdleTimeout { get; init; }
}

internal sealed class GeoServicesAttachmentDownload : IAsyncDisposable, IDisposable
{
    private readonly IDisposable _owner;
    private bool _disposed;

    public GeoServicesAttachmentDownload(GeoServicesAttachmentDownloadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Content);
        Content = options.IdleTimeout is { } limit && limit > TimeSpan.Zero
            ? new IdleTimeoutReadStream(options.Content, limit)
            : options.Content;
        ContentType = string.IsNullOrWhiteSpace(options.ContentType) ? "application/octet-stream" : options.ContentType;
        ContentLength = options.ContentLength;
        _owner = options.Owner ?? throw new ArgumentNullException(nameof(options), "Attachment owner is required.");
    }

    public Stream Content { get; }
    public string ContentType { get; }
    public long? ContentLength { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Content.Dispose();
        _owner.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await Content.DisposeAsync().ConfigureAwait(false);
        _owner.Dispose();
    }
}

[JsonSerializable(typeof(GeoservicesRelationshipInfo[]))]
[JsonSerializable(typeof(GeoServicesGenerateTokenResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class GeoServicesJsonContext : JsonSerializerContext
{
}
