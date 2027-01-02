// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Guardrails.Domain;

namespace Honua.Server.Features.Operations;

// Writes a JSON document for review. A document that is carried as text inside it is read in the same way.
internal sealed partial class ReviewContentWriter
{
    private const int MaxNestedDocuments = 8;

    private const int MaxCredentialLength = 128;

    private const int MatchTimeout = 1000;

    private const string ProposeAgain = "Reject it, and propose the change again";

    private const string CredentialAdvice = "with each credential in a field of its own";

    private const string PictureField = "imageData";

    private static readonly JsonWriterOptions ReadableText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A plan repeats values of the payload, and each one counts once.
    private readonly HashSet<string> _hiddenValues = new(StringComparer.Ordinal);

    private readonly HashSet<string> _opaqueValues = new(StringComparer.Ordinal);

    private bool _readsPlan;

    private int _nestedDocuments;

    private int _changedTexts;

    private string? _field;

    private enum Field
    {
        Setting,
        Credential,
        Target,
    }

    public string? FileField { get; init; }

    public string? TargetField { get; init; }

    public int ReplacedValues { get; private set; }

    public int Pictures { get; private set; }

    // Why a part of the change is not shown, for the first such part.
    public string? Refusal { get; private set; }

    public string? TryWriteDocument(string json) => TryWriteDocument(json, Field.Setting);

    // The summary and the lines of the plan follow after the payload.
    public void ReadPlan() => _readsPlan = true;

    public string ShowPlainText(string text, string field)
    {
        _field = field;
        return ShowText(ReplaceOpaque(text), Field.Setting);
    }

    // A line such as 'param.size: 2' names a setting and its value.
    public string ShowLine(string line, string field = "diff")
    {
        var setting = SettingLine().Match(line);
        if (!setting.Success)
        {
            return ShowPlainText(line, field);
        }

        return string.Concat(line.AsSpan(0, setting.Length), ShowSettingValue(setting.Groups["name"].Value, line[setting.Length..]));
    }

    public string ShowSettingValue(string name, string value)
    {
        _field = name;
        return ShowLineValue(value, FieldOf(name));
    }

    private string ShowLineValue(string value, Field field)
    {
        var changedBefore = _changedTexts;
        var shown = TryWriteDocument(value, field);
        if (shown is null)
        {
            return ShowText(value, field);
        }

        return _changedTexts == changedBefore ? value : shown;
    }

    private string? TryWriteDocument(string json, Field field)
    {
        var (values, pictures) = (ReplacedValues, Pictures);
        try
        {
            using var document = JsonDocument.Parse(json);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, ReadableText))
            {
                WriteValue(writer, document.RootElement, field);
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            (ReplacedValues, Pictures) = (values, pictures);
            return null;
        }
    }

    private void WriteValue(Utf8JsonWriter writer, JsonElement value, Field field)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(writer, value, field);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    WriteValue(writer, item, field);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                WriteText(writer, text, ShowText(text, field));
                break;
            case JsonValueKind.Number when field == Field.Credential:
                WriteText(writer, value.GetRawText(), Replaced(value.GetRawText()));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    // A repeated name has no single value to review.
    private void WriteObject(Utf8JsonWriter writer, JsonElement value, Field field)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject())
        {
            _field = property.Name;
            if (!names.Add(property.Name))
            {
                Refuse("with each name used once");
            }

            writer.WritePropertyName(property.Name);
            if (property.Value.ValueKind == JsonValueKind.String && ShowFile(value, property, field) is { } file)
            {
                WriteText(writer, property.Value.GetString()!, file);
            }
            else
            {
                WriteValue(writer, property.Value, field == Field.Credential ? field : FieldOf(property.Name));
            }
        }

        writer.WriteEndObject();
    }

    private Field FieldOf(string name)
    {
        if (CredentialText.IsCredentialName(name))
        {
            return Field.Credential;
        }

        return string.Equals(name, TargetField, StringComparison.OrdinalIgnoreCase) || TargetName().IsMatch(name) ? Field.Target : Field.Setting;
    }

    private void WriteText(Utf8JsonWriter writer, string text, string shown)
    {
        _changedTexts += shown == text ? 0 : 1;
        writer.WriteStringValue(shown);
    }

    private string? ShowFile(JsonElement owner, JsonProperty property, Field field)
    {
        var text = property.Value.GetString()!;
        if (property.Name == FileField)
        {
            return DescribeFile(text);
        }

        if (property.Name != PictureField || text.Length == 0)
        {
            return null;
        }

        var type = owner.TryGetProperty("contentType", out var declared) && declared.ValueKind == JsonValueKind.String ? declared.GetString() : null;
        return ShowPicture(text, PictureFile.Describe(type, text), field);
    }

    private string ShowPicture(string text, string? description, Field field)
    {
        if (description is null)
        {
            return NotShown(text, "with the picture saved as PNG, or as JPEG without a thumbnail", field);
        }

        Pictures += IsNew(text) ? 1 : 0;
        return description;
    }

    private string ShowText(string text, Field field)
    {
        if (text.Length == 0 || CredentialText.IsMarker(text))
        {
            return text;
        }

        if (text.AsSpan().TrimStart() is ['{' or '[', ..] && TryShowNested(text, field) is { } shown)
        {
            return shown;
        }

        if (_readsPlan && _opaqueValues.Count > 0)
        {
            text = ReplaceOpaque(text);
            if (CredentialText.IsMarker(text))
            {
                return text;
            }
        }

        if (field == Field.Credential)
        {
            return Replaced(text);
        }

        if (PictureFile.IsEmbedded(text))
        {
            return ShowPicture(text, PictureFile.DescribeEmbedded(text), field);
        }

        return field == Field.Setting && CredentialText.IsOpaque(text) ? ShowOpaque(text) : ShowReadable(text, field);
    }

    private string ShowReadable(string text, Field field)
    {
        var replacement = CredentialText.Replace(text);
        ReplacedValues += replacement.Values.Count(IsNew);
        if (!replacement.IsComplete || (field == Field.Target && replacement.Values.Count > 0))
        {
            Refuse(CredentialAdvice);
        }

        return replacement.Text;
    }

    private string ShowOpaque(string text)
    {
        if (text.Length > MaxCredentialLength || PictureFile.StartsLikePicture(text))
        {
            return NotShown(text, "with its content as readable text", Field.Setting);
        }

        _opaqueValues.Add(text);
        return Replaced(text);
    }

    // Text such as '{name}' or '[status]' is a label, not a document.
    private string? TryShowNested(string text, Field field)
    {
        var changedBefore = _changedTexts;
        _nestedDocuments++;
        var shown = _nestedDocuments <= MaxNestedDocuments ? TryWriteDocument(text, field) : null;
        _nestedDocuments--;
        if (shown is not null)
        {
            return _changedTexts == changedBefore ? text : shown;
        }

        return DocumentStart().IsMatch(text) ? NotShown(text, "with its content as valid JSON", field) : null;
    }

    private void Refuse(string advice)
        => Refusal ??= $"This proposal cannot be approved: {ReviewText.Escape(ApprovalSummaryText.Quote(_field))} cannot be shown in full. {ProposeAgain} {advice}.";

    private string NotShown(string text, string advice, Field field)
    {
        Refuse(advice);
        return field == Field.Credential ? CredentialText.Marker : DescribeFile(text);
    }

    private string Replaced(string value)
    {
        ReplacedValues += IsNew(value) ? 1 : 0;
        return CredentialText.Marker;
    }

    private string ReplaceOpaque(string text)
        => _opaqueValues.Aggregate(text, static (shown, value) => shown.Replace(value, CredentialText.Marker, StringComparison.Ordinal));

    private bool IsNew(string value) => _hiddenValues.Add(value) || !_readsPlan;

    private static string DescribeFile(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return string.Create(CultureInfo.InvariantCulture, $"[{bytes.Length:N0} bytes, sha256 {Convert.ToHexStringLower(SHA256.HashData(bytes))}]");
    }

    [GeneratedRegex(@"^\s*(\{\s*""|\[.*\{\s*"")", RegexOptions.CultureInvariant | RegexOptions.Singleline, MatchTimeout)]
    private static partial Regex DocumentStart();

    [GeneratedRegex(@"\A(param\.)?(?<name>[\w .\[\]-]+): ", RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex SettingLine();

    // The names that say what a change acts on.
    [GeneratedRegex(@"((id|name|slug|path)s?|service|layer|connection|publication|style|table|schema|column|bucket|objectKey)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout)]
    private static partial Regex TargetName();
}
