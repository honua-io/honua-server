// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Queries.Filters;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Npgsql;

namespace Honua.Geocoding.Features.Geocoding.Providers;

internal sealed partial class LocalPostgisGeocodeProvider : BaseGeocodeProvider, IDisposable
{
    public const string ProviderName = GeocodeProviderNames.Local;

    private const int MinimumRankingWindow = 50;

    private readonly NpgsqlDataSource _dataSource;
    private readonly LocalGeocoderProviderConfiguration _configuration;
    private readonly bool _ownsDataSource;
    private readonly string _qualifiedTable;

    public LocalPostgisGeocodeProvider(
        NpgsqlDataSource dataSource,
        LocalGeocoderProviderConfiguration configuration,
        bool ownsDataSource = false)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _ownsDataSource = ownsDataSource;
        _qualifiedTable = $"{QuoteIdentifier(configuration.Schema)}.{QuoteIdentifier(configuration.Table)}";
    }

    public override string Name => ProviderName;

    public override GeocodeProviderCapabilities Capabilities => new(
        SupportsForwardGeocode: true,
        SupportsReverseGeocode: true,
        SupportsSuggest: true,
        SupportsBatch: true, // Fanned out via the shared base batch implementation against local data.
        SupportsStructuredInput: true,
        SupportsBiasing: false)
    {
        SupportedSpatialReferences = [4326],
        SupportedStructuredFields = GeocodeStructuredFields.All(),
        MaxResultsPerRequest = _configuration.MaxCandidates,
        MaxBatchSize = _configuration.MaxBatchSize,
        RequiresAuthentication = false,
        DefaultTimeoutSeconds = _configuration.TimeoutSeconds
    };

    public override async Task<IReadOnlyList<GeocodeCandidate>> ForwardGeocodeAsync(
        ForwardGeocodeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!ValidateSpatialReference(request.SpatialReferenceWkid))
        {
            throw new GeocodeRequestException($"Unsupported spatial reference: {request.SpatialReferenceWkid}")
            {
                ParameterName = nameof(request.SpatialReferenceWkid)
            };
        }

        if (!GeocodeCountryCodes.TryParse(request.CountryCodes, out var countryCodes))
        {
            if (!GeocodeCountryCodes.TryParseGeoServicesCountry(request.CountryCodes, out var singleCode) || singleCode is null)
            {
                throw new GeocodeRequestException(GeocodeCountryCodes.InvalidMessage)
                {
                    ParameterName = "countryCodes"
                };
            }

            countryCodes = [singleCode];
        }

        // Structured input contributes discrete components; otherwise the single-line query is used.
        var searchText = ComposeSearchText(request, countryCodes);
        var tokens = Tokenize(searchText);
        if (tokens.Count == 0 && countryCodes is null)
        {
            return [];
        }

        var limit = ValidateMaxResults(request.MaxResults);

        // Each token must appear in the normalized search text (AND semantics); a number must appear as a
        // whole word, so a house number does not match inside a ZIP code. The SQL order only bounds the
        // ranking window: candidates are ranked by match score in code, then trimmed to the limit.
        await using var command = _dataSource.CreateCommand();
        var conditions = AddTokenConditions(command, tokens);

        if (countryCodes is not null)
        {
            // Imports preserve the supplied country value, including alpha-3 codes
            // and full names. Match only unambiguous equivalent representations,
            // before ordering and LIMIT.
            conditions.Add("upper(country) = ANY(@country_codes)");
            command.Parameters.AddWithValue("country_codes", GeocodeCountryCodes.StoredRepresentations(countryCodes));
        }

        var rankingWindow = Math.Max(limit, MinimumRankingWindow);
        var whereClause = string.Join(" AND ", conditions);
        command.CommandText = BuildForwardGeocodeSql(_qualifiedTable, whereClause);
        command.Parameters.AddWithValue("ranking_window", rankingWindow);

        var normalized = Normalize(searchText);
        var ranked = new List<RankedCandidate>();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var searchValue = reader.GetString(reader.GetOrdinal("search_text"));
            var score = ScoreMatch(normalized, searchValue);
            ranked.Add(new RankedCandidate(MapCandidate(reader, score, request.SpatialReferenceWkid), searchValue.Length));
        }

        return TopByScore(ranked, limit);
    }

    public override async Task<ReverseGeocodeMatch?> ReverseGeocodeAsync(
        ReverseGeocodeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!ValidateSpatialReference(request.SpatialReferenceWkid))
        {
            throw new GeocodeRequestException($"Unsupported spatial reference: {request.SpatialReferenceWkid}")
            {
                ParameterName = nameof(request.SpatialReferenceWkid)
            };
        }

        var radiusMeters = ValidateReverseRequest(request, _configuration.DefaultReverseRadiusMeters);
        var envelope = TryComputeSearchEnvelope(request, radiusMeters);
        var sql = envelope is not null
            ? BuildReverseGeocodeSqlWithEnvelope(_qualifiedTable)
            : BuildReverseGeocodeSql(_qualifiedTable);

        await using var command = _dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("x", request.X);
        command.Parameters.AddWithValue("y", request.Y);
        command.Parameters.AddWithValue("radius", radiusMeters);
        if (envelope is { } box)
        {
            command.Parameters.AddWithValue("min_x", box.Min.Lon);
            command.Parameters.AddWithValue("min_y", box.Min.Lat);
            command.Parameters.AddWithValue("max_x", box.Max.Lon);
            command.Parameters.AddWithValue("max_y", box.Max.Lat);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var distance = reader.IsDBNull(reader.GetOrdinal("distance_m"))
            ? (double?)null
            : reader.GetDouble(reader.GetOrdinal("distance_m"));

        var attributes = BuildAttributes(
            providerId: reader.GetInt64(reader.GetOrdinal("id")).ToString(CultureInfo.InvariantCulture),
            additionalAttributes: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["distance"] = distance?.ToString("F1", CultureInfo.InvariantCulture)
            });

        return new ReverseGeocodeMatch(
            Address: GetStringOrEmpty(reader, "display_name"),
            X: reader.GetDouble(reader.GetOrdinal("x")),
            Y: reader.GetDouble(reader.GetOrdinal("y")),
            Attributes: attributes,
            ProviderId: reader.GetInt64(reader.GetOrdinal("id")).ToString(CultureInfo.InvariantCulture),
            DistanceMeters: distance)
        {
            AddressType = GetStringOrNull(reader, "address_type"),
            SpatialReferenceWkid = request.SpatialReferenceWkid,
            StructuredAddress = MapStructuredAddress(reader)
        };
    }

    protected override async Task<IReadOnlyList<GeocodeSuggestion>> SuggestCoreAsync(
        SuggestGeocodeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return [];
        }

        GeocodeQueryLimits.EnsureBounded(request.Text, "text");

        var prefix = Normalize(request.Text);
        if (string.IsNullOrEmpty(prefix))
        {
            return [];
        }

        var limit = ValidateMaxResults(request.MaxResults);

        var sql = BuildSuggestSql(_qualifiedTable);

        await using var command = _dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("prefix", EscapeLike(prefix) + "%");
        command.Parameters.AddWithValue("limit", limit);

        var suggestions = new List<GeocodeSuggestion>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt64(reader.GetOrdinal("id")).ToString(CultureInfo.InvariantCulture);
            suggestions.Add(new GeocodeSuggestion(
                Text: GetStringOrEmpty(reader, "display_name"),
                MagicKey: id,
                IsCollection: false)
            {
                Category = GetStringOrNull(reader, "address_type")
            });
        }

        return suggestions;
    }

    internal static string BuildForwardGeocodeSql(string qualifiedTable, string whereClause)
        => $"""
            SELECT id, display_name, address_number, street_name, city, region, postal_code,
                   country, neighborhood, address_type, ST_X(geom) AS x, ST_Y(geom) AS y, search_text
            FROM {qualifiedTable}
            WHERE {whereClause}
            ORDER BY length(search_text) ASC, display_name ASC
            LIMIT @ranking_window
            """;

    internal static string BuildReverseGeocodeSql(string qualifiedTable)
        => $"""
            SELECT id, display_name, address_number, street_name, city, region, postal_code,
                   country, neighborhood, address_type, ST_X(geom) AS x, ST_Y(geom) AS y,
                   ST_Distance(geom::geography, ST_SetSRID(ST_MakePoint(@x, @y), 4326)::geography) AS distance_m
            FROM {qualifiedTable}
            WHERE ST_DWithin(geom::geography, ST_SetSRID(ST_MakePoint(@x, @y), 4326)::geography, @radius)
            ORDER BY distance_m ASC
            LIMIT 1
            """;

    internal static string BuildReverseGeocodeSqlWithEnvelope(string qualifiedTable)
        => $"""
            SELECT id, display_name, address_number, street_name, city, region, postal_code,
                   country, neighborhood, address_type, ST_X(geom) AS x, ST_Y(geom) AS y,
                   ST_Distance(geom::geography, ST_SetSRID(ST_MakePoint(@x, @y), 4326)::geography) AS distance_m
            FROM {qualifiedTable}
            WHERE geom && ST_MakeEnvelope(@min_x, @min_y, @max_x, @max_y, 4326)
              AND ST_DWithin(geom::geography, ST_SetSRID(ST_MakePoint(@x, @y), 4326)::geography, @radius)
            ORDER BY distance_m ASC
            LIMIT 1
            """;

    internal static string BuildSuggestSql(string qualifiedTable)
        => $"""
            SELECT id, display_name, address_type
            FROM {qualifiedTable}
            WHERE search_text LIKE @prefix
            ORDER BY length(search_text) ASC, display_name ASC
            LIMIT @limit
            """;

    protected override async Task CheckHealthCoreAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand($"SELECT 1 FROM {_qualifiedTable} LIMIT 1");
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsDataSource)
        {
            _dataSource.Dispose();
        }
    }

    private GeocodeCandidate MapCandidate(DbDataReader reader, double score, int wkid)
    {
        var id = reader.GetInt64(reader.GetOrdinal("id")).ToString(CultureInfo.InvariantCulture);
        var attributes = BuildAttributes(
            providerId: id,
            additionalAttributes: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["score"] = score.ToString("F1", CultureInfo.InvariantCulture)
            });

        return new GeocodeCandidate(
            Address: GetStringOrEmpty(reader, "display_name"),
            X: reader.GetDouble(reader.GetOrdinal("x")),
            Y: reader.GetDouble(reader.GetOrdinal("y")),
            Score: score,
            Attributes: attributes,
            ProviderId: id)
        {
            MatchLevel = score >= 100 ? "exact" : "approximate",
            AddressType = GetStringOrNull(reader, "address_type"),
            SpatialReferenceWkid = wkid,
            StructuredAddress = MapStructuredAddress(reader)
        };
    }

    private static StructuredAddress MapStructuredAddress(DbDataReader reader) => new()
    {
        AddressNumber = GetStringOrNull(reader, "address_number"),
        StreetName = GetStringOrNull(reader, "street_name"),
        City = GetStringOrNull(reader, "city"),
        Region = GetStringOrNull(reader, "region"),
        PostalCode = GetStringOrNull(reader, "postal_code"),
        Country = GetStringOrNull(reader, "country"),
        Neighborhood = GetStringOrNull(reader, "neighborhood")
    };

    private static string ComposeSearchText(ForwardGeocodeRequest request, string[]? countryCodes)
    {
        if (request.StructuredAddress is { } structured)
        {
            var streetLine = string.Join(' ', new[] { structured.AddressNumber, structured.StreetName }
                .Where(static p => !string.IsNullOrWhiteSpace(p)));

            var parts = new[]
            {
                streetLine,
                structured.Neighborhood,
                structured.City,
                structured.Region,
                structured.PostalCode,
                // The country predicate handles equivalent imported forms. Requiring
                // the request's spelling as a text token would discard a row that
                // stores the same country as a different code or full name.
                countryCodes is not null && GeocodeCountryCodes.Matches(structured.Country, countryCodes)
                    ? null
                    : structured.Country
            }
            .Where(static p => !string.IsNullOrWhiteSpace(p));

            var composed = string.Join(' ', parts);
            if (!string.IsNullOrWhiteSpace(composed))
            {
                return composed;
            }
        }

        return request.Query;
    }

    // Score is derived from match shape against the normalized record text so identical inputs are
    // deterministic across runs and platforms (no reliance on pg_trgm scoring): exact equality is
    // 100, a prefix match 90, otherwise an all-tokens-contained match scaled by length overlap.
    internal static double ScoreMatch(string normalizedQuery, string recordSearchText)
    {
        if (string.IsNullOrEmpty(normalizedQuery))
        {
            return 0.0;
        }

        if (string.Equals(normalizedQuery, recordSearchText, StringComparison.Ordinal))
        {
            return 100.0;
        }

        if (recordSearchText.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            return 90.0;
        }

        var ratio = recordSearchText.Length == 0
            ? 0.0
            : (double)normalizedQuery.Length / recordSearchText.Length;

        return Math.Clamp(50.0 + (ratio * 35.0), 50.0, 85.0);
    }

    internal static List<string> AddTokenConditions(NpgsqlCommand command, List<string> tokens)
    {
        var conditions = new List<string>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = EscapeLike(tokens[i]);
            if (IsNumberToken(tokens[i]))
            {
                // Keep a bare LIKE predicate on search_text so a trigram GIN index can
                // narrow candidates before the whole-word boundary check runs.
                conditions.Add($"(search_text LIKE @tp{i} AND (' ' || search_text || ' ') LIKE @t{i})");
                command.Parameters.AddWithValue($"tp{i}", "%" + token + "%");
                command.Parameters.AddWithValue($"t{i}", "% " + token + " %");
            }
            else
            {
                conditions.Add($"search_text LIKE @t{i}");
                command.Parameters.AddWithValue($"t{i}", "%" + token + "%");
            }
        }

        return conditions;
    }

    private static List<GeocodeCandidate> TopByScore(List<RankedCandidate> ranked, int limit)
        => ranked
            .OrderByDescending(entry => entry.Candidate.Score)
            .ThenBy(entry => entry.SearchTextLength)
            .ThenBy(entry => entry.Candidate.Address, StringComparer.Ordinal)
            .Take(limit)
            .Select(entry => entry.Candidate)
            .ToList();

    private static bool IsNumberToken(string token)
        => token.All(char.IsAsciiDigit);

    private static List<string> Tokenize(string text)
        => GeocodeQueryLimits.DistinctTokens(text, "singleLine");

    // Normalizes to a lowercase, single-spaced form matching the documented `search_text` column,
    // so the same normalization is applied on load (locator/reference import) and at query time.
    private static string Normalize(string text)
        => GeocodeReferenceText.Normalize(text);

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string GetStringOrEmpty(DbDataReader reader, string column)
        => GetStringOrNull(reader, column) ?? string.Empty;

    private static string? GetStringOrNull(DbDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    // PostgreSQL identifiers cannot be parameterized; the schema/table come from configuration, so
    // they are validated against a strict identifier pattern and double-quoted to prevent injection.
    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !IdentifierRegex().IsMatch(identifier))
        {
            throw new GeocodeProviderException(
                $"Invalid PostgreSQL identifier for the local geocoder reference table: '{identifier}'.")
            {
                ProviderName = ProviderName,
                ErrorCode = GeocodeErrorCodes.InvalidConfiguration
            };
        }

        return SqlIdentifier.QuoteIdentifier(identifier);
    }

    private static double ValidateReverseRequest(ReverseGeocodeRequest request, double defaultRadius)
    {
        if (!double.IsFinite(request.X) || request.X is < -180 or > 180)
        {
            throw new GeocodeRequestException("Longitude must be a finite value between -180 and 180.")
            {
                ParameterName = nameof(request.X)
            };
        }

        if (!double.IsFinite(request.Y) || request.Y is < -90 or > 90)
        {
            throw new GeocodeRequestException("Latitude must be a finite value between -90 and 90.")
            {
                ParameterName = nameof(request.Y)
            };
        }

        if (request.DistanceMeters is not { } distance)
        {
            return defaultRadius;
        }

        if (!double.IsFinite(distance))
        {
            throw new GeocodeRequestException("Distance must be a finite number.")
            {
                ParameterName = nameof(request.DistanceMeters)
            };
        }

        return distance > 0 ? distance : defaultRadius;
    }

    internal readonly record struct EnvelopeCoord(double Lon, double Lat);

    internal readonly record struct SearchEnvelope(EnvelopeCoord Min, EnvelopeCoord Max);

    internal static SearchEnvelope? TryComputeSearchEnvelope(
        ReverseGeocodeRequest request,
        double radiusMeters)
    {
        const double MaxEnvelopeRadiusMeters = 500_000.0;
        const double MinMetersPerLatDegree = 110_574.0;
        const double MaxMetersPerLonDegreeAtEquator = 111_320.0;
        const double SafetyFactor = 1.02;

        if (!double.IsFinite(radiusMeters) || radiusMeters <= 0 || radiusMeters > MaxEnvelopeRadiusMeters)
        {
            return null;
        }

        var deltaLat = (radiusMeters / MinMetersPerLatDegree) * SafetyFactor;
        var maxAbsLat = Math.Abs(request.Y) + deltaLat;
        if (maxAbsLat >= 89.0)
        {
            return null;
        }

        var metersPerLonDegree = MaxMetersPerLonDegreeAtEquator * Math.Cos(maxAbsLat * Math.PI / 180.0);
        var deltaLon = (radiusMeters / metersPerLonDegree) * SafetyFactor;
        if (Math.Abs(request.X) + deltaLon >= 180.0)
        {
            return null;
        }

        return new SearchEnvelope(
            new EnvelopeCoord(request.X - deltaLon, request.Y - deltaLat),
            new EnvelopeCoord(request.X + deltaLon, request.Y + deltaLat));
    }

    private readonly record struct RankedCandidate(GeocodeCandidate Candidate, int SearchTextLength);

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex IdentifierRegex();
}
