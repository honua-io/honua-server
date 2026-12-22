// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Features;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private sealed record KeyScreenSource(ImportKeyField Key, SupportedFileFormat Format, ImportRequest Request)
    {
        public required ImportLimits Limits { get; init; }

        public required ImportTypedColumnInference Inference { get; init; }
    }

    // Upsert and direct append write the live table batch by batch, so a key they set is recorded once their rows are in.
    // Returns the warning to report when the Dataset has no record to keep it on.
    private async Task<IReadOnlyList<string>> StoreKeyFieldAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, ImportKeyField? key)
    {
        if (key is not { IsStored: false })
        {
            return [];
        }

        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        var stored = await WriteKeyFieldAsync(transaction, target, key, CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return stored ? [] : [$"The key field '{key.Name}' could not be recorded on the Dataset; name it again on the next import."];
    }

    private async Task<bool> WriteKeyFieldAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, ImportKeyField key, CancellationToken cancellationToken)
    {
        if (!await ImportKeyFields.WriteAsync(
            new(transaction, new(_schemaConfiguration.MetadataSchema, target.Schema, target.Table)), key, cancellationToken))
        {
            return false;
        }

        await EnsureUpsertKeyAsync(transaction.Connection!, target.Schema, target.Table, [.. key.Names], cancellationToken, transaction);
        return true;
    }

    // Key values compare exactly per part. An integer part matches a whole number; '1.0' counts as 1 only in a
    // format with no integer type, and text such as '01' never matches an integer part. A text part compares byte
    // for byte. A row missing any part, with a mistyped part, or repeating an earlier tuple is rejected and reported.
    private sealed partial class KeyScreen(KeyScreenSource source)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly bool _formatHasIntegers = source.Format is not
            (SupportedFileFormat.Csv or SupportedFileFormat.Kml or SupportedFileFormat.Gpx or SupportedFileFormat.Wkt);
        private readonly bool[] _columnTypeRead = new bool[source.Key.Parts.Count];
        private readonly ImportKeyPart[] _parts = [.. source.Key.Parts];

        public ImportKeyField Key => source.Key with { Parts = _parts };

        public int Rejected { get; private set; }

        public async ValueTask<bool> PassesAsync(IFeature feature, int row, CancellationToken cancellationToken)
        {
            if (Check(feature) is not { } rejection)
            {
                return true;
            }

            Rejected++;
            if (source.Request.RowRecorder is { } recorder)
            {
                var issue = new SourceRow(feature, row).Describe(rejection.Issue, recorder) with { Field = rejection.Field };
                await recorder.RecordAsync(issue, cancellationToken).ConfigureAwait(false);
            }

            return source.Limits.ContinueOnError
                ? false
                : throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Row {row}: {rejection.Issue.Reason}"));
        }

        private (GateIssue Issue, string Field)? Check(IFeature feature)
        {
            var canonicalValues = new object[_parts.Length];
            var displayParts = new string[_parts.Length];
            var seenKey = new StringBuilder();
            for (var i = 0; i < _parts.Length; i++)
            {
                var (canonical, rejection) = CheckPart(feature, i);
                if (rejection is not null)
                {
                    return rejection;
                }

                canonicalValues[i] = canonical!;
                var text = Convert.ToString(canonical, CultureInfo.InvariantCulture)!;
                displayParts[i] = text;
                seenKey.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text).Append('|');
            }

            if (!_seen.Add(seenKey.ToString()))
            {
                var label = string.Join(',', displayParts);
                return (GateIssue.Rejected(ImportRowCategories.DuplicateKey, $"Key value '{label}' repeats an earlier row of this file."), Key.Name);
            }

            for (var i = 0; i < _parts.Length; i++)
            {
                feature.Attributes![_parts[i].Name] = canonicalValues[i];
            }

            return null;
        }

        private (object? Canonical, (GateIssue Issue, string Field)? Rejection) CheckPart(IFeature feature, int index)
        {
            var part = _parts[index];
            var value = Unwrap(feature.Attributes is { } attributes && attributes.Exists(part.Name) ? attributes[part.Name] : null);
            if (value is null or "")
            {
                return (null, (GateIssue.Rejected(ImportRowCategories.MissingRequired, $"The row has no value in key field '{part.Name}'."), part.Name));
            }

            var type = part.Type ?? DecideType(index, value);
            object? canonical = type == ImportKeyType.Integer ? AsInteger(value) : value as string;
            if (canonical is null)
            {
                var message = type == ImportKeyType.Integer
                    ? $"Key field '{part.Name}' holds whole numbers; {Describe(value)} is not one, so it never matches a key."
                    : $"Key field '{part.Name}' holds text; {Describe(value)} is not text, so it never matches a key.";
                return (null, (GateIssue.Rejected(ImportRowCategories.TypeMismatch, message), part.Name));
            }

            return (canonical, null);
        }

        private ImportKeyType DecideType(int index, object value)
        {
            var part = _parts[index];
            if (!_columnTypeRead[index])
            {
                _columnTypeRead[index] = true;
                part = part with { Type = ImportKeyField.FromColumnType(source.Inference.SampledPostgresType(part.Name), part.Name) };
            }

            part = part with { Type = part.Type ?? TypeOfFirstValue(part.Name, value) };
            _parts[index] = part;
            return part.Type!.Value;
        }

        private ImportKeyType TypeOfFirstValue(string name, object value) => value switch
        {
            string text => IsIntegerText(text) ? ImportKeyType.Integer : ImportKeyType.Text,
            _ when AsInteger(value) is not null => ImportKeyType.Integer,
            _ => throw new InvalidDataException($"Field '{name}' holds {Describe(value)}; a key field holds whole numbers or text."),
        };

        private bool IsIntegerText(string text) => !_formatHasIntegers && IntegerText().IsMatch(text);

        private long? AsInteger(object value) => value switch
        {
            byte or sbyte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            ulong unsigned when unsigned <= long.MaxValue => (long)unsigned,
            JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var integer) => integer,
            JsonElement { ValueKind: JsonValueKind.Number } number when !_formatHasIntegers && number.TryGetDouble(out var real) => WholeNumber(real),
            double real when !_formatHasIntegers => WholeNumber(real),
            float real when !_formatHasIntegers => WholeNumber(real),
            decimal real when !_formatHasIntegers && real == decimal.Truncate(real) && real >= long.MinValue && real <= long.MaxValue => (long)real,
            string text when !_formatHasIntegers && IntegerText().Match(text) is { Success: true } match
                && long.TryParse(match.Groups["whole"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };

        private static long? WholeNumber(double value)
            => double.IsInteger(value) && value >= long.MinValue && value < long.MaxValue ? (long)value : null;

        private static object? Unwrap(object? value) => value switch
        {
            DBNull => null,
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
            _ => value,
        };

        private static string Describe(object value) => value switch
        {
            string text => $"the text '{text}'",
            JsonElement element => $"the value {element.GetRawText()}",
            _ => string.Create(CultureInfo.InvariantCulture, $"the value {value}"),
        };

        [GeneratedRegex(@"^(?<whole>-?(?:0|[1-9][0-9]*))(?:\.0+)?$", RegexOptions.CultureInvariant)]
        private static partial Regex IntegerText();
    }
}
