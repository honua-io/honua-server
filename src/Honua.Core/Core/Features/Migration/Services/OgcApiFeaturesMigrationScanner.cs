// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;
using Microsoft.Extensions.Logging;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcApiFeaturesMigrationScanner : IOgcApiFeaturesMigrationScanner
{
    private const string SourceKind = "ogc-api-features";

    private static readonly AsyncLocal<bool> UnsafeLocalUrlsAllowed = new();

    private static readonly MigrationServiceUrlPolicy ServiceUrlPolicy = new(
        "OGC API Features URL must be a valid HTTP or HTTPS URL.",
        "OGC API Features URL must be a valid HTTPS URL.",
        "OGC API Features URL must not include embedded credentials.",
        "OGC API Features URL resolves to a disallowed network address.",
        "Unable to establish a connection to the OGC API Features host.");

    private const int MaxConnectionsPerOgcHost = 16;

    private static readonly MigrationPinnedDnsClient PinnedDnsClient = new(ServiceUrlPolicy, UnsafeLocalUrlsAllowed, MaxConnectionsPerOgcHost);

    private readonly HttpClient _httpClient;
    private readonly ILogger<OgcApiFeaturesMigrationScanner> _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _hostAddressResolver;

    public OgcApiFeaturesMigrationScanner(
        HttpClient httpClient,
        ILogger<OgcApiFeaturesMigrationScanner> logger,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostAddressResolver = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hostAddressResolver = hostAddressResolver ?? MigrationPinnedDns.SystemHostAddressResolver;
    }

    public static PinnedDnsHandlerOptions PinnedDnsOptions { get; }
        = MigrationPinnedDns.ToHandlerOptions(PinnedDnsClient);

    public async Task<MigrationSourceInventoryArtifact> ScanSourceAsync(
        OgcApiFeaturesScanRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var serviceUri = MigrationPinnedDns.ValidateServiceUri(request.ServiceUrl, request.AllowUnsafeLocalUrls, ServiceUrlPolicy);

        try
        {
            _ = await MigrationPinnedDns.ResolveAllowedAddressesAsync(serviceUri.DnsSafeHost, _hostAddressResolver, request.AllowUnsafeLocalUrls, ServiceUrlPolicy, cancellationToken)
                .ConfigureAwait(false);

            var previousUnsafeLocalUrlsAllowed = UnsafeLocalUrlsAllowed.Value;
            var previousLinkedUrlPolicy = MigrationLinkedUrlPolicy.Current;
            UnsafeLocalUrlsAllowed.Value = request.AllowUnsafeLocalUrls;
            MigrationLinkedUrlPolicy.Current = new MigrationLinkedUrlPolicy(
                request.AllowUnsafeLocalUrls,
                request.AllowedServiceHostSuffixes);

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds <= 0 ? 60 : request.TimeoutSeconds));

                var snapshot = await BuildSnapshotAsync(serviceUri, request, timeout.Token).ConfigureAwait(false);
                var artifact = OgcApiFeaturesMigrationInventoryScanner.BuildInventory(snapshot);
                return artifact with
                {
                    AuthPosture = new MigrationInventoryAuthPosture
                    {
                        Mode = "anonymous",
                        CredentialsSupplied = false,
                        AccessConfirmed = true
                    }
                };
            }
            finally
            {
                UnsafeLocalUrlsAllowed.Value = previousUnsafeLocalUrlsAllowed;
                MigrationLinkedUrlPolicy.Current = previousLinkedUrlPolicy;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException ||
                                   ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                Log.ScanFailed(_logger, MigrationSourceUrls.ToSafeSourceUrl(serviceUri), ex);
            }

            return CreateFailedArtifact(serviceUri, ToSafeScanFailureReason(ex));
        }
    }

    private async Task<OgcApiFeaturesMigrationSourceSnapshot> BuildSnapshotAsync(
        Uri serviceUri,
        OgcApiFeaturesScanRequest request,
        CancellationToken cancellationToken)
    {
        using var landingDocument = await GetJsonDocumentAsync(serviceUri, cancellationToken).ConfigureAwait(false);
        var landing = landingDocument.RootElement;
        var landingLinks = ReadLinks(landing).ToArray();
        var baseUrl = MigrationSourceUrls.ToSafeSourceUrl(serviceUri);
        var collectionsUri = FindLinkUri(landingLinks, serviceUri, static link => IsRel(link, "data") || LinkLooksLikeCollections(link))
            ?? MigrationSourceUrls.AppendPath(serviceUri, "collections");
        var conformanceUri = FindLinkUri(landingLinks, serviceUri, static link => IsRel(link, "conformance"))
            ?? MigrationSourceUrls.AppendPath(serviceUri, "conformance");
        var sourceCrs = ReadCrsDeclarations(landing, "source").ToArray();

        var conformanceClasses = await TryReadConformanceClassesAsync(conformanceUri, cancellationToken).ConfigureAwait(false);
        var collections = await ReadCollectionsAsync(
                collectionsUri,
                serviceUri,
                request,
                cancellationToken)
            .ConfigureAwait(false);

        return new OgcApiFeaturesMigrationSourceSnapshot
        {
            BaseUrl = baseUrl,
            Title = ReadString(landing, "title"),
            Description = ReadString(landing, "description"),
            Version = ReadString(landing, "version") ?? ReadString(landing, "apiVersion"),
            LandingPageLinks = landingLinks,
            ConformanceClasses = conformanceClasses,
            Collections = collections,
            CrsDeclarations = sourceCrs,
            VendorExtensions = ReadVendorExtensions(landing)
        };
    }

    private async Task<string[]> TryReadConformanceClassesAsync(Uri conformanceUri, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonDocumentAsync(conformanceUri, cancellationToken).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("conformsTo", out var conformsTo) ||
                conformsTo.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return conformsTo.EnumerateArray()
                .Select(static item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static value => value, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var conformanceUrl = MigrationSourceUrls.ToSafeSourceUrl(conformanceUri);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                Log.OptionalDocumentUnavailable(_logger, "conformance", conformanceUrl, ex);
            }

            return [];
        }
    }

    private async Task<OgcApiFeaturesCollectionSnapshot[]> ReadCollectionsAsync(
        Uri collectionsUri,
        Uri serviceUri,
        OgcApiFeaturesScanRequest request,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonDocumentAsync(collectionsUri, cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("collections", out var collectionsElement) ||
            collectionsElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var maxCollections = request.MaxCollections <= 0 ? 100 : request.MaxCollections;
        var sharedCrs = ReadStringArray(document.RootElement, "crs");
        var collections = new List<OgcApiFeaturesCollectionSnapshot>();

        foreach (var collectionElement in collectionsElement.EnumerateArray().Take(maxCollections))
        {
            var id = ReadString(collectionElement, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            collections.Add(await ReadCollectionAsync(
                    BuildCollectionRequest(collectionElement, id, new CollectionScanScope(serviceUri, request, sharedCrs)),
                    cancellationToken)
                .ConfigureAwait(false));
        }

        return collections
            .OrderBy(static collection => collection.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private readonly record struct CollectionScanScope(
        Uri ServiceUri,
        OgcApiFeaturesScanRequest ScanRequest,
        IReadOnlyList<string> SharedCrs);

    private static CollectionReadRequest BuildCollectionRequest(
        JsonElement element,
        string id,
        CollectionScanScope scope) => new()
        {
            Element = element,
            Id = id,
            ServiceUri = scope.ServiceUri,
            ScanRequest = scope.ScanRequest,
            SharedCrs = scope.SharedCrs
        };

    private readonly record struct CollectionReadRequest
    {
        public required JsonElement Element { get; init; }
        public required string Id { get; init; }
        public required Uri ServiceUri { get; init; }
        public required OgcApiFeaturesScanRequest ScanRequest { get; init; }
        public required IReadOnlyList<string> SharedCrs { get; init; }
    }

    private async Task<OgcApiFeaturesCollectionSnapshot> ReadCollectionAsync(
        CollectionReadRequest input,
        CancellationToken cancellationToken)
    {
        var links = ReadLinks(input.Element).ToArray();
        var itemEncodings = links
            .Where(static link => IsRel(link, "items") || LinkLooksLikeItems(link))
            .Select(static link => link.Type)
            .Where(static type => !string.IsNullOrWhiteSpace(type))
            .Select(static type => type!)
            .ToArray();
        var fields = await ReadCollectionFieldsAsync(links, input.ServiceUri, cancellationToken).ConfigureAwait(false);
        var itemsProbe = await ProbeItemsAsync(input.Id, links, input.ServiceUri, input.ScanRequest, cancellationToken).ConfigureAwait(false);

        return new OgcApiFeaturesCollectionSnapshot
        {
            Id = input.Id,
            Title = ReadString(input.Element, "title"),
            Description = ReadString(input.Element, "description"),
            GeometryType = itemsProbe.GeometryType,
            FeatureCount = itemsProbe.FeatureCount ?? ReadNullableInt32(input.Element, "itemCount"),
            Links = links,
            PaginationLinks = itemsProbe.PaginationLinks,
            CrsDeclarations = ReadCrsDeclarations(input.Element, "collection", input.SharedCrs).ToArray(),
            ItemEncodings = itemEncodings.Concat(itemsProbe.ItemEncodings).ToArray(),
            Fields = fields,
            VendorExtensions = ReadVendorExtensions(input.Element)
        };
    }

    private async Task<MigrationInventoryField[]> ReadCollectionFieldsAsync(
        OgcApiFeaturesLink[] links,
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        var fieldDocuments = links
            .Where(static link => IsRel(link, "queryables") ||
                                  IsRel(link, "http://www.opengis.net/def/rel/ogc/1.0/queryables") ||
                                  IsRel(link, "describedby") ||
                                  IsRel(link, "schema") ||
                                  IsRel(link, "http://www.opengis.net/def/rel/ogc/1.0/schema"))
            .Select(link => MigrationSourceUrls.ResolveUri(link.Href, baseUri))
            .Where(static uri => uri != null)
            .Select(static uri => uri!)
            .DistinctBy(static uri => uri.ToString(), StringComparer.Ordinal)
            .ToArray();

        var fields = new List<MigrationInventoryField>();
        foreach (var uri in fieldDocuments)
        {
            try
            {
                using var document = await GetJsonDocumentAsync(uri, cancellationToken).ConfigureAwait(false);
                fields.AddRange(ReadFields(document.RootElement));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                       ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                var documentUrl = MigrationSourceUrls.ToSafeSourceUrl(uri);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    Log.OptionalDocumentUnavailable(_logger, "schema-queryables", documentUrl, ex);
                }
            }
        }

        return fields
            .GroupBy(static field => field.Name, StringComparer.Ordinal)
            .Select(static group => group.OrderByDescending(static field => field.Alias != null).First())
            .OrderBy(static field => field.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<ItemsProbeResult> ProbeItemsAsync(
        string collectionId,
        OgcApiFeaturesLink[] links,
        Uri baseUri,
        OgcApiFeaturesScanRequest request,
        CancellationToken cancellationToken)
    {
        var itemsUri = FindLinkUri(links, baseUri, static link => IsRel(link, "items") || LinkLooksLikeItems(link))
            ?? MigrationSourceUrls.AppendPath(baseUri, $"collections/{Uri.EscapeDataString(collectionId)}/items");
        itemsUri = AddMissingQueryParameter(itemsUri, "limit", Math.Max(request.ItemsProbeLimit, 1).ToString(CultureInfo.InvariantCulture));

        try
        {
            using var document = await GetJsonDocumentAsync(itemsUri, cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            var paginationLinks = ReadLinks(root)
                .Where(static link => IsRel(link, "next") || IsRel(link, "prev") || IsRel(link, "previous"))
                .ToArray();
            var geometryType = ReadFirstFeatureGeometryType(root);
            var featureCount = ReadNullableInt32(root, "numberMatched");
            var encodings = new[] { "application/geo+json" };

            return new ItemsProbeResult(featureCount, geometryType, paginationLinks, encodings);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var itemsUrl = MigrationSourceUrls.ToSafeSourceUrl(itemsUri);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                Log.OptionalDocumentUnavailable(_logger, "items", itemsUrl, ex);
            }

            return new ItemsProbeResult(null, null, [], []);
        }
    }

    private Task<JsonDocument> GetJsonDocumentAsync(Uri uri, CancellationToken cancellationToken)
        => OgcApiFeaturesImportService.GetJsonDocumentAsync(
            _httpClient,
            new OgcApiFeaturesImportService.JsonDocumentFetchRequest
            {
                Uri = uri,
                PrimaryAccept = "application/json",
                SecondaryAccept = "application/geo+json",
            },
            cancellationToken);


    private static IEnumerable<MigrationInventoryField> ReadFields(JsonElement root)
    {
        var properties = FindPropertiesObject(root);
        if (properties == null)
        {
            yield break;
        }

        foreach (var property in properties.Value.EnumerateObject()
                     .OrderBy(static property => property.Name, StringComparer.Ordinal))
        {
            if (string.Equals(property.Name, "geometry", StringComparison.OrdinalIgnoreCase) ||
                property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            yield return new MigrationInventoryField
            {
                Name = property.Name,
                Alias = ReadString(property.Value, "title"),
                FieldType = ReadJsonSchemaType(property.Value),
                Nullable = ReadNullable(property.Value)
            };
        }
    }

    private static JsonElement? FindPropertiesObject(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("properties", out var properties) &&
            properties.ValueKind == JsonValueKind.Object)
        {
            return properties;
        }

        if (root.TryGetProperty("schema", out var schema) &&
            schema.ValueKind == JsonValueKind.Object &&
            schema.TryGetProperty("properties", out var schemaProperties) &&
            schemaProperties.ValueKind == JsonValueKind.Object)
        {
            return schemaProperties;
        }

        return null;
    }

    private static string ReadJsonSchemaType(JsonElement property)
    {
        if (!property.TryGetProperty("type", out var type))
        {
            return "unknown";
        }

        if (type.ValueKind == JsonValueKind.String)
        {
            return type.GetString() ?? "unknown";
        }

        if (type.ValueKind == JsonValueKind.Array)
        {
            var types = type.EnumerateArray()
                .Select(static item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
                .Where(static value => !string.IsNullOrWhiteSpace(value) && value != "null")
                .Select(static value => value!)
                .ToArray();
            return types.Length == 0 ? "unknown" : string.Join("|", types);
        }

        return "unknown";
    }

    private static bool? ReadNullable(JsonElement property)
    {
        if (property.TryGetProperty("nullable", out var nullable) &&
            nullable.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return nullable.GetBoolean();
        }

        if (!property.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return type.EnumerateArray()
            .Any(static item => item.ValueKind == JsonValueKind.String &&
                                string.Equals(item.GetString(), "null", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<OgcApiFeaturesCrsDeclaration> ReadCrsDeclarations(
        JsonElement element,
        string defaultRole,
        IReadOnlyList<string>? sharedCrs = null)
    {
        if (element.TryGetProperty("storageCrs", out var storageCrs) &&
            storageCrs.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(storageCrs.GetString()))
        {
            yield return new OgcApiFeaturesCrsDeclaration
            {
                Role = "storage",
                Value = storageCrs.GetString()!
            };
        }

        if (element.TryGetProperty("crs", out var crs) &&
            crs.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in ExpandSupportedCrs(crs, sharedCrs))
            {
                yield return new OgcApiFeaturesCrsDeclaration
                {
                    Role = "supported",
                    Value = value
                };
            }
        }

        if (element.TryGetProperty("extent", out var extent) &&
            extent.ValueKind == JsonValueKind.Object &&
            extent.TryGetProperty("spatial", out var spatial) &&
            spatial.ValueKind == JsonValueKind.Object &&
            spatial.TryGetProperty("crs", out var spatialCrs) &&
            spatialCrs.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(spatialCrs.GetString()))
        {
            yield return new OgcApiFeaturesCrsDeclaration
            {
                Role = "extent",
                Value = spatialCrs.GetString()!
            };
        }

        if (!element.TryGetProperty("crs", out _) &&
            !element.TryGetProperty("storageCrs", out _) &&
            !element.TryGetProperty("extent", out _) &&
            string.Equals(defaultRole, "source", StringComparison.Ordinal))
        {
            yield break;
        }
    }

    private static IEnumerable<string> ExpandSupportedCrs(JsonElement crsArray, IReadOnlyList<string>? sharedCrs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in crsArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var value = item.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (string.Equals(value, "#/crs", StringComparison.Ordinal) && sharedCrs is { Count: > 0 })
            {
                foreach (var shared in sharedCrs)
                {
                    if (seen.Add(shared))
                    {
                        yield return shared;
                    }
                }

                continue;
            }

            if (seen.Add(value))
            {
                yield return value;
            }
        }
    }

    private static string[] ReadStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            .Select(static item => item.GetString()!)
            .ToArray();
    }

    private static OgcApiFeaturesLink[] ReadLinks(JsonElement element)
    {
        if (!element.TryGetProperty("links", out var links) ||
            links.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return links.EnumerateArray()
            .Where(static link => link.ValueKind == JsonValueKind.Object)
            .Select(static link => new OgcApiFeaturesLink
            {
                Rel = ReadString(link, "rel") ?? "related",
                Href = ReadString(link, "href") ?? string.Empty,
                Type = ReadString(link, "type"),
                Title = ReadString(link, "title")
            })
            .Where(static link => !string.IsNullOrWhiteSpace(link.Href))
            .OrderBy(static link => link.Rel, StringComparer.Ordinal)
            .ThenBy(static link => link.Href, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] ReadVendorExtensions(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return element.EnumerateObject()
            .Select(static property => property.Name)
            .Where(static name => name.StartsWith("x-", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static string? ReadFirstFeatureGeometryType(JsonElement root)
    {
        if (!root.TryGetProperty("features", out var features) ||
            features.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return features.EnumerateArray()
            .Select(static feature => ReadFeatureGeometryType(feature))
            .FirstOrDefault(static geometryType => geometryType is not null);
    }

    private static string? ReadFeatureGeometryType(JsonElement feature)
    {
        if (feature.ValueKind == JsonValueKind.Object &&
            feature.TryGetProperty("geometry", out var geometry) &&
            geometry.ValueKind == JsonValueKind.Object &&
            geometry.TryGetProperty("type", out var type) &&
            type.ValueKind == JsonValueKind.String)
        {
            return type.GetString();
        }

        return null;
    }

    private static Uri? FindLinkUri(
        IEnumerable<OgcApiFeaturesLink> links,
        Uri baseUri,
        Func<OgcApiFeaturesLink, bool> predicate)
        => links.Where(predicate)
            .Select(link => MigrationSourceUrls.ResolveUri(link.Href, baseUri))
            .FirstOrDefault(static uri => uri != null);

    private static bool IsRel(OgcApiFeaturesLink link, string rel)
        => string.Equals(link.Rel, rel, StringComparison.OrdinalIgnoreCase);

    private static bool LinkLooksLikeCollections(OgcApiFeaturesLink link)
        => link.Href.Contains("/collections", StringComparison.OrdinalIgnoreCase);

    private static bool LinkLooksLikeItems(OgcApiFeaturesLink link)
        => link.Href.Contains("/items", StringComparison.OrdinalIgnoreCase);

    private static Uri AddMissingQueryParameter(Uri uri, string name, string value)
    {
        var parameters = uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (parameters.Any(parameter =>
                parameter.Split('=', 2)[0].Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return uri;
        }

        parameters.Add($"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(value)}");
        var builder = new UriBuilder(uri)
        {
            Query = string.Join("&", parameters)
        };
        return builder.Uri;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadNullableInt32(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String &&
               int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    private static MigrationSourceInventoryArtifact CreateFailedArtifact(Uri serviceUri, string reason)
        => new()
        {
            SourceKind = SourceKind,
            Source = new MigrationSourceIdentity
            {
                DisplayName = "OGC API Features",
                BaseUrl = MigrationSourceUrls.ToSafeSourceUrl(serviceUri),
                Product = "OGC API Features",
                ServiceType = "OGC API Features"
            },
            AuthPosture = new MigrationInventoryAuthPosture
            {
                Mode = "anonymous-or-auth-required",
                CredentialsSupplied = false,
                AccessConfirmed = false,
                Notes = [reason]
            },
            ScanCompleteness = MigrationInventoryHelpers.BuildCompleteness("failed", [reason], ["source-inventory"]),
            Summary = new MigrationInventorySummary(),
            OverallCompatibility = MigrationInventoryHelpers.Partial(
                "The OGC API Features scan did not complete successfully.",
                [reason],
                ["Verify OGC API Features landing page reachability, JSON support, and access requirements, then rerun the scan."],
                OgcApiFeaturesImportCompatibilityCodes.ManualReview)
        };

    private static string ToSafeScanFailureReason(Exception exception)
        => exception switch
        {
            TaskCanceledException => "OGC API Features scan timed out.",
            HttpRequestException => "OGC API Features endpoint could not be reached or returned an unsupported response.",
            JsonException => "OGC API Features metadata could not be parsed as JSON.",
            _ => "OGC API Features metadata could not be scanned."
        };


    private sealed record ItemsProbeResult(
        int? FeatureCount,
        string? GeometryType,
        OgcApiFeaturesLink[] PaginationLinks,
        string[] ItemEncodings);

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 21001,
            Level = LogLevel.Warning,
            Message = "OGC API Features migration scan failed for {SourceUrl}.",
            SkipEnabledCheck = true)]
        public static partial void ScanFailed(ILogger logger, string sourceUrl, Exception exception);

        [LoggerMessage(
            EventId = 21002,
            Level = LogLevel.Debug,
            Message = "Optional OGC API Features {DocumentKind} document was unavailable at {DocumentUrl}.",
            SkipEnabledCheck = true)]
        public static partial void OptionalDocumentUnavailable(
            ILogger logger,
            string documentKind,
            string documentUrl,
            Exception exception);
    }
}
