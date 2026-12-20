// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Honua.ProviderSmoke.Tests;

internal sealed partial class StubDatabricksHttpMessageHandler : HttpMessageHandler
{
    private readonly IReadOnlyList<ProviderSmokeData.Parcel> _parcels;
    private int _requestCount;

    public StubDatabricksHttpMessageHandler(IReadOnlyList<ProviderSmokeData.Parcel> parcels)
    {
        _parcels = parcels ?? throw new ArgumentNullException(nameof(parcels));
    }

    public int RequestCount => Volatile.Read(ref _requestCount);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);

        if (request.Method != HttpMethod.Post
            || request.RequestUri?.AbsolutePath != "/api/2.0/sql/statements/")
        {
            return BuildJsonResponse(
                HttpStatusCode.NotFound,
                """{"error_code":"NOT_FOUND","message":"unexpected stub route"}""");
        }

        if (request.Headers.Authorization?.Scheme != "Bearer"
            || string.IsNullOrWhiteSpace(request.Headers.Authorization.Parameter))
        {
            return BuildJsonResponse(
                HttpStatusCode.Unauthorized,
                """{"error_code":"UNAUTHORIZED","message":"missing bearer token"}""");
        }

        var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var sql = root.GetProperty("statement").GetString() ?? string.Empty;
        var parameters = ReadParameters(root);

        var rows = FilterParcels(sql, parameters);
        return BuildJsonResponse(HttpStatusCode.OK, BuildStatementResponse(sql, rows));
    }

    private static Dictionary<string, string?> ReadParameters(JsonElement root)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("parameters", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in array.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                result[name] = item.TryGetProperty("value", out var value) && value.ValueKind != JsonValueKind.Null
                    ? value.GetString()
                    : null;
            }
        }

        return result;
    }

    private List<ProviderSmokeData.Parcel> FilterParcels(string sql, Dictionary<string, string?> parameters)
    {
        IEnumerable<ProviderSmokeData.Parcel> query = _parcels;
        query = ApplyTypeFilter(query, sql, parameters);
        query = ApplyObjectIdFilter(query, sql, parameters);
        query = ApplyEnvelopeFilter(query, sql);

        return ApplyPaging(query.OrderBy(p => p.Id).ToList(), sql);
    }

    private static IEnumerable<ProviderSmokeData.Parcel> ApplyTypeFilter(
        IEnumerable<ProviderSmokeData.Parcel> query,
        string sql,
        Dictionary<string, string?> parameters)
    {
        var typeMatch = TypeEqualsRegex().Match(sql);
        if (typeMatch.Success
            && parameters.TryGetValue(typeMatch.Groups[1].Value, out var typeValue)
            && typeValue is not null)
        {
            return query.Where(p => string.Equals(p.Type, typeValue, StringComparison.OrdinalIgnoreCase));
        }

        var literalMatch = TypeLiteralRegex().Match(sql);
        if (!literalMatch.Success)
        {
            return query;
        }

        var literal = literalMatch.Groups[1].Value;
        return query.Where(p => string.Equals(p.Type, literal, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<ProviderSmokeData.Parcel> ApplyObjectIdFilter(
        IEnumerable<ProviderSmokeData.Parcel> query,
        string sql,
        Dictionary<string, string?> parameters)
    {
        var oidMatch = ObjectIdInRegex().Match(sql);
        if (!oidMatch.Success)
        {
            return query;
        }

        var ids = ParseObjectIds(oidMatch.Groups[1].Value, parameters);
        return ids.Count > 0 ? query.Where(p => ids.Contains(p.Id)) : query;
    }

    private static HashSet<long> ParseObjectIds(string clause, Dictionary<string, string?> parameters)
    {
        var ids = new HashSet<long>();
        foreach (var token in clause.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = token.TrimStart(':');
            if (parameters.TryGetValue(name, out var raw)
                && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static IEnumerable<ProviderSmokeData.Parcel> ApplyEnvelopeFilter(
        IEnumerable<ProviderSmokeData.Parcel> query,
        string sql)
    {
        var polygonMatch = EnvelopePolygonRegex().Match(sql);
        if (!polygonMatch.Success)
        {
            return query;
        }

        var minX = ParseDouble(polygonMatch.Groups[1].Value);
        var minY = ParseDouble(polygonMatch.Groups[2].Value);
        var maxX = ParseDouble(polygonMatch.Groups[3].Value);
        var maxY = ParseDouble(polygonMatch.Groups[4].Value);
        return query.Where(p => p.Longitude >= minX && p.Longitude <= maxX && p.Latitude >= minY && p.Latitude <= maxY);
    }

    private static List<ProviderSmokeData.Parcel> ApplyPaging(List<ProviderSmokeData.Parcel> results, string sql)
    {
        var offsetMatch = OffsetRegex().Match(sql);
        if (offsetMatch.Success
            && int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset)
            && offset > 0)
        {
            results = results.Skip(offset).ToList();
        }

        var limitMatch = LimitRegex().Match(sql);
        if (limitMatch.Success
            && int.TryParse(limitMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit)
            && limit >= 0)
        {
            results = results.Take(limit).ToList();
        }

        return results;
    }

    private static string BuildStatementResponse(string sql, List<ProviderSmokeData.Parcel> rows)
    {
        if (sql.Contains("__honua_count", StringComparison.OrdinalIgnoreCase))
        {
            return BuildCountResponse(rows.Count);
        }

        if (sql.Contains("__honua_minx", StringComparison.OrdinalIgnoreCase))
        {
            return BuildExtentResponse(rows);
        }

        if (!sql.Contains("__honua_geom_hex", StringComparison.OrdinalIgnoreCase))
        {
            return BuildObjectIdsResponse(rows);
        }

        return BuildSelectResponse(rows);
    }

    private static string BuildCountResponse(int count)
        => JsonSerializer.Serialize(new
        {
            statement_id = "smoke-count",
            status = new { state = "SUCCEEDED" },
            manifest = new { schema = new { columns = new[] { new { name = "__honua_count", type_name = "LONG", position = 0 } } } },
            result = new { data_array = new[] { new[] { count.ToString(CultureInfo.InvariantCulture) } } },
        });

    private static string BuildExtentResponse(List<ProviderSmokeData.Parcel> rows)
    {
        var dataArray = rows.Count == 0
            ? []
            : new[]
            {
                new[]
                {
                    rows.Min(p => p.Longitude).ToString("R", CultureInfo.InvariantCulture),
                    rows.Min(p => p.Latitude).ToString("R", CultureInfo.InvariantCulture),
                    rows.Max(p => p.Longitude).ToString("R", CultureInfo.InvariantCulture),
                    rows.Max(p => p.Latitude).ToString("R", CultureInfo.InvariantCulture),
                },
            };

        return JsonSerializer.Serialize(new
        {
            statement_id = "smoke-extent",
            status = new { state = "SUCCEEDED" },
            manifest = new
            {
                schema = new
                {
                    columns = new[]
                    {
                        new { name = "__honua_minx", type_name = "DOUBLE", position = 0 },
                        new { name = "__honua_miny", type_name = "DOUBLE", position = 1 },
                        new { name = "__honua_maxx", type_name = "DOUBLE", position = 2 },
                        new { name = "__honua_maxy", type_name = "DOUBLE", position = 3 },
                    },
                },
            },
            result = new { data_array = dataArray },
        });
    }

    private static string BuildObjectIdsResponse(List<ProviderSmokeData.Parcel> rows)
        => JsonSerializer.Serialize(new
        {
            statement_id = "smoke-oids",
            status = new { state = "SUCCEEDED" },
            manifest = new { schema = new { columns = new[] { new { name = "__honua_id", type_name = "LONG", position = 0 } } } },
            result = new
            {
                data_array = rows.Select(p => new[] { p.Id.ToString(CultureInfo.InvariantCulture) }).ToArray(),
            },
        });

    private static string BuildSelectResponse(List<ProviderSmokeData.Parcel> rows)
        => JsonSerializer.Serialize(new
        {
            statement_id = "smoke-select",
            status = new { state = "SUCCEEDED" },
            manifest = new
            {
                schema = new
                {
                    columns = new[]
                    {
                        new { name = "__honua_id", type_name = "LONG", position = 0 },
                        new { name = "__honua_geom_hex", type_name = "STRING", position = 1 },
                        new { name = "name", type_name = "STRING", position = 2 },
                        new { name = "area", type_name = "DOUBLE", position = 3 },
                        new { name = "type", type_name = "STRING", position = 4 },
                    },
                },
            },
            result = new
            {
                data_array = rows.Select(p => new[]
                {
                    p.Id.ToString(CultureInfo.InvariantCulture),
                    EncodePointWkbHex(p.Longitude, p.Latitude),
                    p.Name,
                    p.Area.ToString("R", CultureInfo.InvariantCulture),
                    p.Type,
                }).ToArray(),
            },
        });

    private static string EncodePointWkbHex(double longitude, double latitude)
    {
        Span<byte> bytes = stackalloc byte[21];
        bytes[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[1..5], 1);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[5..13], longitude);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[13..21], latitude);
        return Convert.ToHexString(bytes);
    }

    private static double ParseDouble(string value)
        => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static HttpResponseMessage BuildJsonResponse(HttpStatusCode status, string json)
    {
        var content = new StringContent(json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(status) { Content = content };
    }

    [GeneratedRegex("`type`\\s*=\\s*:([A-Za-z0-9_]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TypeEqualsRegex();

    [GeneratedRegex("`type`\\s*=\\s*'([^']*)'", RegexOptions.IgnoreCase)]
    private static partial Regex TypeLiteralRegex();

    [GeneratedRegex("`objectid`\\s+IN\\s*\\(([^)]+)\\)", RegexOptions.IgnoreCase)]
    private static partial Regex ObjectIdInRegex();

    [GeneratedRegex(
        "POLYGON\\(\\(([-0-9.eE+]+)\\s+([-0-9.eE+]+),\\s*([-0-9.eE+]+)\\s+[-0-9.eE+]+,\\s*[-0-9.eE+]+\\s+([-0-9.eE+]+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex EnvelopePolygonRegex();

    [GeneratedRegex("\\bLIMIT\\s+(\\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex LimitRegex();

    [GeneratedRegex("\\bOFFSET\\s+(\\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetRegex();
}
