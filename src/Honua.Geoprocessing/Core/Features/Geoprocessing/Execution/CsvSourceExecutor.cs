// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed class CsvSourceExecutor(IOptionsMonitor<GeoprocessingExecutorOptions> options) : IProcessExecutor
{
    internal const string HandledProcessId = "source.csv";

    private static readonly FrozenSet<string> WktColumnNames =
        new[] { "wkt", "geomwkt", "geometrywkt", "thegeom", "geom", "geometry", "shape" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> LongitudeColumnNames =
        new[] { "lon", "lng", "long", "longitude", "x" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> LatitudeColumnNames =
        new[] { "lat", "latitude", "y" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options = options;

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var resolved = GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters);
        if (!string.Equals(resolved, HandledProcessId, StringComparison.Ordinal))
        {
            return JobExecutionResult.Failed(
                $"Process id '{resolved ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(10, "Parsing CSV source", cancellationToken).ConfigureAwait(false);

        var (parsedInputs, inputError) = ReadCsvInputs(job.Spec.Parameters);
        if (inputError is not null)
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {inputError}");
        }

        CsvParseResult parsed;
        try
        {
            parsed = ParseCsv(parsedInputs!, cancellationToken);
        }
        catch (TransformInputException ex)
        {
            return JobExecutionResult.InvalidInput($"Invalid {HandledProcessId} inputs: {ex.PublicMessage}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobExecutionResult.Failed($"{HandledProcessId} parse failed: {ex.GetType().Name}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(70, "Encoding source artifact", cancellationToken).ConfigureAwait(false);

        // Publish through the spillable publisher: small results stay inline (back-compat),
        // large results spill to an NDJSON stream so the 50 MiB inline cap does not apply.
        var published = await FeatureStreamPublisher.PublishAsync(
            FeatureStreamArtifact.ToAsync(parsed.Features, cancellationToken),
            HandledProcessId,
            inputCount: parsed.Features.Count,
            _options.CurrentValue.OutputRootDirectory,
            job.OperationId,
            cancellationToken, executionContext: context).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await context.PublishArtifactAsync(published.ArtifactReference, cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(100, $"{HandledProcessId} completed", cancellationToken).ConfigureAwait(false);

        return JobExecutionResult.Succeeded(FormatWarnings(parsed.InvalidWktRows));
    }

    private sealed record CsvParseRequest(string Body, char Delimiter, int? ExplicitSrid);

    private static (CsvParseRequest? Request, string? Error) ReadCsvInputs(IReadOnlyDictionary<string, string> parameters)
    {
        var inputs = new StepInputReader(parameters);
        if (!inputs.TryGet("inline", out var inline) || string.IsNullOrWhiteSpace(inline))
        {
            return (null, "requires an 'inline' CSV document.");
        }

        var (delimiter, delimiterError) = ReadDelimiter(parameters);
        if (delimiterError is not null)
        {
            return (null, delimiterError);
        }

        try
        {
            return (new CsvParseRequest(inline!, delimiter, inputs.OptionalSrid("srid")), null);
        }
        catch (TransformInputException ex)
        {
            return (null, ex.PublicMessage);
        }
    }

    private static (char Delimiter, string? Error) ReadDelimiter(IReadOnlyDictionary<string, string> parameters)
    {
        var key = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.delimiter";
        if (!parameters.TryGetValue(key, out var raw) || raw.Length == 0)
        {
            return (',', null);
        }

        return raw.Length != 1 || raw[0] is '\r' or '\n'
            ? (',', "'delimiter' must be a single non-newline character.")
            : (raw[0], null);
    }

    private static string[]? FormatWarnings(int invalidWktRows)
        => invalidWktRows > 0
            ? [string.Create(CultureInfo.InvariantCulture, $"{invalidWktRows} CSV row(s) had invalid WKT geometry.")]
            : null;

    private readonly record struct CsvParseResult(List<IFeature> Features, int InvalidWktRows);

    private static CsvParseResult ParseCsv(CsvParseRequest request, CancellationToken cancellationToken)
    {
        var factory = new GeometryFactory(new PrecisionModel(), request.ExplicitSrid ?? 4326);

        string[]? headers = null;
        int? wktIndex = null;
        int? lonIndex = null;
        int? latIndex = null;

        var features = new List<IFeature>();
        var invalidWktRows = 0;

        foreach (var fields in ReadRecords(request.Body, request.Delimiter, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fields.Count == 0)
            {
                continue;
            }

            if (headers is null)
            {
                headers = fields.Select(f => f.Trim()).ToArray();
                for (var i = 0; i < headers.Length; i++)
                {
                    if (wktIndex is null && WktColumnNames.Contains(headers[i]))
                    {
                        wktIndex = i;
                    }
                    else if (lonIndex is null && LongitudeColumnNames.Contains(headers[i]))
                    {
                        lonIndex = i;
                    }
                    else if (latIndex is null && LatitudeColumnNames.Contains(headers[i]))
                    {
                        latIndex = i;
                    }
                }

                if (lonIndex is null || latIndex is null)
                {
                    lonIndex = null;
                    latIndex = null;
                }

                continue;
            }

            var attributes = new AttributesTable();
            for (var i = 0; i < headers.Length; i++)
            {
                if (i == wktIndex || i == lonIndex || i == latIndex)
                {
                    continue;
                }

                var value = i < fields.Count ? fields[i] : null;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    attributes.Add(headers[i], value);
                }
            }

            var (geometry, invalidWkt) = ParseGeometry(fields, wktIndex, lonIndex, latIndex, factory, request.ExplicitSrid);
            if (invalidWkt)
            {
                invalidWktRows++;
            }

            if (geometry is null && attributes.Count == 0)
            {
                continue;
            }

            features.Add(new Feature(geometry, attributes));
        }

        return new CsvParseResult(features, invalidWktRows);
    }

    private static (NtsGeometry? Geometry, bool InvalidWkt) ParseGeometry(
        List<string> fields,
        int? wktIndex,
        int? lonIndex,
        int? latIndex,
        GeometryFactory factory,
        int? explicitSrid)
    {
        var invalidWkt = false;
        if (wktIndex.HasValue && wktIndex.Value < fields.Count)
        {
            var wkt = fields[wktIndex.Value];
            if (!string.IsNullOrWhiteSpace(wkt))
            {
                try
                {
                    return (ReadWktWithSrid(wkt.Trim(), explicitSrid), false);
                }
                catch (Exception ex) when (ex is ParseException or ArgumentException)
                {
                    invalidWkt = true;
                }
            }
        }

        if (lonIndex.HasValue && latIndex.HasValue
            && lonIndex.Value < fields.Count && latIndex.Value < fields.Count
            && double.TryParse(fields[lonIndex.Value], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
            && double.TryParse(fields[latIndex.Value], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            && double.IsFinite(lon)
            && double.IsFinite(lat))
        {
            return (factory.CreatePoint(new Coordinate(lon, lat)), invalidWkt);
        }

        return (null, invalidWkt);
    }

    private static NtsGeometry ReadWktWithSrid(string text, int? explicitSrid)
    {
        int? srid = explicitSrid;
        var wkt = text;
        if (text.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase))
        {
            var separator = text.IndexOf(';', StringComparison.Ordinal);
            if (separator <= 5
                || !int.TryParse(text.AsSpan(5, separator - 5), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSrid)
                || parsedSrid <= 0)
            {
                throw new ParseException("Invalid EWKT SRID prefix.");
            }

            srid = parsedSrid;
            wkt = text[(separator + 1)..].Trim();
        }

        var geometry = GeometryExecutorSupport.ReadBoundedWkt(wkt, "CSV WKT geometry");
        if (srid is > 0)
        {
            geometry.SRID = srid.Value;
        }

        return geometry;
    }

    private sealed class CsvRecordParser(string body, char delimiter)
    {
        private readonly List<string> _fields = [];
        private readonly StringBuilder _current = new();
        private bool _inQuotes;
        private bool _fieldWasQuoted;
        private bool _recordHasField;
        private int _index;
        private int _line = 1;
        private int _quoteOpenedOnLine;

        public List<string>? ReadNext(CancellationToken cancellationToken)
        {
            while (_index < body.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var completed = _inQuotes ? StepQuoted() : StepUnquoted();
                if (completed is not null)
                {
                    return completed;
                }
            }

            return _inQuotes ? throw UnbalancedQuote() : FlushPending();
        }

        // Reading on would fold the rows after the stray quote into one field and lose them.
        private TransformInputException UnbalancedQuote()
            => new(string.Create(
                CultureInfo.InvariantCulture,
                $"the quote opened on line {_quoteOpenedOnLine} is not balanced; close it, or double each quote inside a quoted field."));

        private char ReadCharacter()
        {
            var c = body[_index++];
            if (c == '\n' || (c == '\r' && (_index == body.Length || body[_index] != '\n')))
            {
                _line++;
            }

            return c;
        }

        private List<string>? StepQuoted()
        {
            var c = ReadCharacter();
            if (c != '"')
            {
                _current.Append(c);
                return null;
            }

            if (_index < body.Length && body[_index] == '"')
            {
                _current.Append('"');
                _index++;
            }
            else
            {
                _inQuotes = false;
            }

            return null;
        }

        private List<string>? StepUnquoted()
        {
            var c = ReadCharacter();
            if (c == '"' && !_fieldWasQuoted && IsBlank(_current))
            {
                _inQuotes = true;
                _fieldWasQuoted = true;
                _quoteOpenedOnLine = _line;
                _recordHasField = true;
                return null;
            }

            if (c == delimiter)
            {
                CompleteField();
                _recordHasField = true;
                return null;
            }

            if (c is not ('\r' or '\n'))
            {
                if (_fieldWasQuoted && _line > _quoteOpenedOnLine && !char.IsWhiteSpace(c))
                {
                    throw UnbalancedQuote();
                }

                _current.Append(c);
                return null;
            }

            if (c == '\r' && _index < body.Length && body[_index] == '\n')
            {
                _ = ReadCharacter();
            }

            return FlushPending();
        }

        private static bool IsBlank(StringBuilder text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (!char.IsWhiteSpace(text[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private void CompleteField()
        {
            _fields.Add(_current.ToString());
            _current.Clear();
            _fieldWasQuoted = false;
        }

        private List<string>? FlushPending()
        {
            if (!_recordHasField && _current.Length == 0)
            {
                return null;
            }

            CompleteField();
            var result = _fields.Count > 1 || !string.IsNullOrWhiteSpace(_fields[0])
                ? new List<string>(_fields)
                : null;
            _fields.Clear();
            _recordHasField = false;
            return result;
        }
    }

    private static IEnumerable<List<string>> ReadRecords(
        string body,
        char delimiter,
        CancellationToken cancellationToken)
    {
        var parser = new CsvRecordParser(body, delimiter);
        while (parser.ReadNext(cancellationToken) is { } record)
        {
            yield return record;
        }
    }
}
