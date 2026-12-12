// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Compare unescaped names from the reader without allocating a string for each attribute.
internal sealed class RawAttributeSelection
{
    internal const int MaxDecodedNameLength = 256;
    private const int MaxUncachedPageSize = 8;
    private const int MaxCachedNames = 256;

    private readonly record struct CachedAttribute(byte[]? RawName, RawAttributeChoice? Choice);

    private readonly CachedAttribute[] _ordinals = [];

    private readonly HashSet<string> _allowedAttributeNames;
    private readonly Dictionary<string, MetadataV2FieldType> _temporalFieldTypes;
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _allowedLookup;
    private readonly Dictionary<string, MetadataV2FieldType>.AlternateLookup<ReadOnlySpan<char>> _temporalLookup;
    private readonly char[] _nameBuffer = new char[MaxDecodedNameLength];

    internal RawAttributeSelection(
        HashSet<string> allowedAttributeNames,
        Dictionary<string, MetadataV2FieldType> temporalFieldTypes,
        string objectIdFieldName)
    {
        _allowedAttributeNames = allowedAttributeNames;
        _temporalFieldTypes = temporalFieldTypes;
        _allowedLookup = allowedAttributeNames.GetAlternateLookup<ReadOnlySpan<char>>();
        _temporalLookup = temporalFieldTypes.GetAlternateLookup<ReadOnlySpan<char>>();
        ObjectIdFieldName = objectIdFieldName;
    }

    internal string ObjectIdFieldName { get; }

    internal int PageSize
    {
        init => _ordinals = value > MaxUncachedPageSize
            ? new CachedAttribute[Math.Min(_allowedAttributeNames.Count, MaxCachedNames)]
            : [];
    }

    internal RawAttributeChoice? Choose(ref Utf8JsonReader reader, int ordinal)
    {
        var rawName = reader.ValueSpan;
        // Stored rows can omit, reorder or add keys. An ordinal alone never determines visibility.
        var canCache = (uint)ordinal < (uint)_ordinals.Length;
        if (canCache && _ordinals[ordinal].RawName is { } nameAtOrdinal && rawName.SequenceEqual(nameAtOrdinal))
        {
            return _ordinals[ordinal].Choice;
        }

        if (rawName.Length > _nameBuffer.Length || reader.ValueIsEscaped)
        {
            // Escaped or unusually long names are decoded; the written name is the same.
            var name = reader.GetString()!;
            if (IsReserved(name) || !_allowedAttributeNames.Contains(name))
            {
                return null;
            }

            return new RawAttributeChoice(_temporalFieldTypes.TryGetValue(name, out var type) ? type : null, name);
        }

        var choice = ChooseUnescaped(rawName);
        if (canCache && _ordinals[ordinal].RawName is null)
        {
            _ordinals[ordinal] = new CachedAttribute(rawName.ToArray(), choice);
        }

        return choice;
    }

    private RawAttributeChoice? ChooseUnescaped(ReadOnlySpan<byte> rawName)
    {
        ReadOnlySpan<char> chars = _nameBuffer.AsSpan(0, Encoding.UTF8.GetChars(rawName, _nameBuffer));
        if (IsReserved(chars) || !_allowedLookup.Contains(chars))
        {
            return null;
        }

        return new RawAttributeChoice(_temporalLookup.TryGetValue(chars, out var spanType) ? spanType : null, null);
    }

    internal static void WriteName(Utf8JsonWriter writer, ReadOnlySpan<byte> rawName, RawAttributeChoice choice)
    {
        if (choice.DecodedName is { } name)
        {
            writer.WritePropertyName(name);
            return;
        }

        writer.WritePropertyName(rawName);
    }

    private bool IsReserved(ReadOnlySpan<char> name)
        => name.StartsWith("__", StringComparison.Ordinal)
            || name.Equals(ObjectIdFieldName, StringComparison.OrdinalIgnoreCase);
}

// DecodedName is set only for names that had to be decoded; other names are written from their raw UTF-8.
internal readonly record struct RawAttributeChoice(MetadataV2FieldType? TemporalType, string? DecodedName);
