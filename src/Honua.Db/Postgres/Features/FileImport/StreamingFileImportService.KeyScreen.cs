// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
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

    // Upsert and append write the live table batch by batch, so a key they set is recorded once their rows are in.
    // Returns the warning to report when the Dataset has no record to keep it on.
    private async Task<IReadOnlyList<string>> StoreKeyFieldAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, ImportKeyField? key)
    {
        if (key is not { IsStored: false })
        {
            return [];
        }

        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        var stored = await ImportKeyFields.WriteAsync(
            new(transaction, new(_schemaConfiguration.MetadataSchema, target.Schema, target.Table)), key, CancellationToken.None);
        if (stored)
        {
            await EnsureUpsertKeyAsync(connection, target.Schema, target.Table, [key.Name], CancellationToken.None, transaction);
        }
        await transaction.CommitAsync(CancellationToken.None);
        return stored ? [] : [$"The key field '{key.Name}' could not be recorded on the Dataset; name it again on the next import."];
    }

    // Key values compare exactly. An integer key matches a whole number; '1.0' counts as 1 only in a format
    // with no integer type, and text such as '01' never matches an integer key. A text key compares byte for
    // byte. A row with no key value, a value of the other type, or a value an earlier row already has is
    // rejected and reported. Accepted values are stored in their canonical form.
    private sealed partial class KeyScreen(KeyScreenSource source)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly bool _formatHasIntegers = source.Format is not
            (SupportedFileFormat.Csv or SupportedFileFormat.Kml or SupportedFileFormat.Gpx or SupportedFileFormat.Wkt);
        private bool _columnTypeRead;

        public ImportKeyField Key { get; private set; } = source.Key;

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
                var issue = new SourceRow(feature, row).Describe(rejection.Issue, recorder) with { Field = Key.Name };
                await recorder.RecordAsync(issue, cancellationToken).ConfigureAwait(false);
            }

            return source.Limits.ContinueOnError
                ? false
                : throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Row {row}: {rejection.Issue.Reason}"));
        }

        private RowRejection? Check(IFeature feature)
        {
            var value = Unwrap(feature.Attributes is { } attributes && attributes.Exists(Key.Name) ? attributes[Key.Name] : null);
            if (value is null or "")
            {
                return Refuse(ImportRowCategories.MissingRequired, $"The row has no value in key field '{Key.Name}'.");
            }

            var type = Key.Type ?? DecideType(value);
            object? canonical = type == ImportKeyType.Integer ? AsInteger(value) : value as string;
            if (canonical is null)
            {
                return Refuse(ImportRowCategories.TypeMismatch, type == ImportKeyType.Integer
                    ? $"Key field '{Key.Name}' holds whole numbers; {Describe(value)} is not one, so it never matches a key."
                    : $"Key field '{Key.Name}' holds text; {Describe(value)} is not text, so it never matches a key.");
            }

            var text = Convert.ToString(canonical, CultureInfo.InvariantCulture)!;
            if (!_seen.Add(text))
            {
                return Refuse(ImportRowCategories.DuplicateKey, $"Key value '{text}' repeats an earlier row of this file.");
            }

            feature.Attributes![Key.Name] = canonical;
            return null;
        }

        // A key set by this import takes the type the sampled first rows gave its column, or else the type of its first value.
        private ImportKeyType DecideType(object value)
        {
            if (!_columnTypeRead)
            {
                _columnTypeRead = true;
                Key = Key with { Type = ImportKeyField.FromColumnType(source.Inference.SampledPostgresType(Key.Name), Key.Name) };
            }

            Key = Key with { Type = Key.Type ?? TypeOfFirstValue(value) };
            return Key.Type!.Value;
        }

        private ImportKeyType TypeOfFirstValue(object value) => value switch
        {
            string text => IsIntegerText(text) ? ImportKeyType.Integer : ImportKeyType.Text,
            _ when AsInteger(value) is not null => ImportKeyType.Integer,
            _ => throw new InvalidDataException($"Field '{Key.Name}' holds {Describe(value)}; a key field holds whole numbers or text."),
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

        private static RowRejection Refuse(string category, string reason) => new(GateIssue.Rejected(category, reason), null);

        [GeneratedRegex(@"^(?<whole>-?(?:0|[1-9][0-9]*))(?:\.0+)?$", RegexOptions.CultureInvariant)]
        private static partial Regex IntegerText();
    }
}
