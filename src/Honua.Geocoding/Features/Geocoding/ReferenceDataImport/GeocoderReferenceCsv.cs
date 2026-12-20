// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;

namespace Honua.Geocoding.Features.Geocoding.ReferenceDataImport;

internal static class GeocoderReferenceCsv
{
    internal const int MaxFieldLength = 64 * 1024;
    internal const int MaxColumnsPerRecord = 1_024;
    internal const int MaxRecordLength = 256 * 1024;

    public static async IAsyncEnumerable<string[]> ReadRecordsAsync(
        TextReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var buffer = new char[8192];
        var field = new StringBuilder();
        var fields = new List<string>();
        var inQuotes = false;
        var quotedField = false;
        var pendingQuote = false;
        var previousWasCarriageReturn = false;
        var recordHasContent = false;
        var recordLength = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];

                if (pendingQuote)
                {
                    pendingQuote = false;
                    if (c == '"')
                    {
                        // Escaped quote inside a quoted field.
                        recordLength = AppendBounded(field, '"', recordLength);
                        continue;
                    }

                    // Closing quote: only a delimiter or record terminator may follow. Anything
                    // else ("380 Main"oops,...) is malformed input that must not be silently
                    // folded into the field value.
                    inQuotes = false;
                    if (c is not (',' or '\r' or '\n'))
                    {
                        throw new GeocoderReferenceDataImportException(
                            "The reference data CSV is malformed: a closing quote must be followed " +
                            "by a comma or end of record.");
                    }
                }

                if (inQuotes)
                {
                    if (c == '"')
                    {
                        pendingQuote = true;
                    }
                    else
                    {
                        recordLength = AppendBounded(field, c, recordLength);
                    }

                    continue;
                }

                switch (c)
                {
                    case '"' when field.Length == 0 && !quotedField:
                        inQuotes = true;
                        quotedField = true;
                        recordHasContent = true;
                        break;

                    case ',':
                        AddBoundedField(fields, field);
                        quotedField = false;
                        recordHasContent = true;
                        break;

                    case '\r':
                        previousWasCarriageReturn = true;
                        if (TryCompleteRecord(fields, field, ref quotedField, ref recordHasContent, out var crRecord))
                        {
                            recordLength = 0;
                            yield return crRecord;
                        }

                        break;

                    case '\n':
                        if (previousWasCarriageReturn)
                        {
                            previousWasCarriageReturn = false;
                            break;
                        }

                        if (TryCompleteRecord(fields, field, ref quotedField, ref recordHasContent, out var lfRecord))
                        {
                            recordLength = 0;
                            yield return lfRecord;
                        }

                        break;

                    default:
                        recordLength = AppendBounded(field, c, recordLength);
                        recordHasContent = true;
                        break;
                }

                if (c != '\r')
                {
                    previousWasCarriageReturn = false;
                }
            }
        }

        if (inQuotes && !pendingQuote)
        {
            throw new GeocoderReferenceDataImportException(
                "The reference data CSV ends inside an unterminated quoted field.");
        }

        if (TryCompleteRecord(fields, field, ref quotedField, ref recordHasContent, out var finalRecord))
        {
            yield return finalRecord;
        }
    }

    private static int AppendBounded(StringBuilder field, char value, int recordLength)
    {
        if (field.Length >= MaxFieldLength)
        {
            throw new GeocoderReferenceDataImportException(
                $"The reference data CSV contains a field exceeding {MaxFieldLength:N0} characters.");
        }

        if (recordLength >= MaxRecordLength)
        {
            throw new GeocoderReferenceDataImportException(
                $"The reference data CSV contains a record exceeding {MaxRecordLength:N0} characters.");
        }

        field.Append(value);
        return recordLength + 1;
    }

    private static void AddBoundedField(List<string> fields, StringBuilder field)
    {
        if (fields.Count >= MaxColumnsPerRecord)
        {
            throw new GeocoderReferenceDataImportException(
                $"The reference data CSV contains a record exceeding {MaxColumnsPerRecord:N0} columns.");
        }

        fields.Add(field.ToString());
        field.Clear();
    }

    private static bool TryCompleteRecord(
        List<string> fields,
        StringBuilder field,
        ref bool quotedField,
        ref bool recordHasContent,
        out string[] record)
    {
        if (!recordHasContent && fields.Count == 0 && field.Length == 0)
        {
            record = [];
            return false;
        }

        AddBoundedField(fields, field);
        record = [.. fields];
        fields.Clear();
        quotedField = false;
        recordHasContent = false;
        return true;
    }
}
