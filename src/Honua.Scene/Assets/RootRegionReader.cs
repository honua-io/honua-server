// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Scene.Assets;

// Finds the heights in root.boundingVolume.region of tileset JSON that arrives in blocks, and
// finishes as soon as they are known or cannot follow.
internal sealed class RootRegionReader
{
    private const int MinHeightIndex = 4;

    private static readonly string[] RegionPath = ["root", "boundingVolume", "region"];

    private JsonReaderState _state;
    private int _enteredNames;
    private bool _nextTokenIsPathValue;
    private int _coordinates;
    private double _minHeight;

    public bool IsFinished { get; private set; }

    public TilesetVerticalRange? Range { get; private set; }

    // Returns the bytes it has used; the caller sends the rest again at the start of the next block.
    public int Read(ReadOnlySpan<byte> block) => Advance(new Utf8JsonReader(block, isFinalBlock: false, _state));

    public void ReadLast(ReadOnlySpan<byte> block) => Advance(new Utf8JsonReader(block, isFinalBlock: true, _state));

    private int Advance(Utf8JsonReader reader)
    {
        while (!IsFinished && reader.Read())
        {
            if (_enteredNames == RegionPath.Length)
            {
                AcceptCoordinate(reader.TokenType == JsonTokenType.Number ? reader.GetDouble() : null);
            }
            else if (_nextTokenIsPathValue)
            {
                EnterPathValue(reader.TokenType);
            }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == _enteredNames + 1)
            {
                _nextTokenIsPathValue = reader.ValueTextEquals(RegionPath[_enteredNames]);
            }
            else if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == _enteredNames)
            {
                IsFinished = true;
            }
        }

        _state = reader.CurrentState;
        return (int)reader.BytesConsumed;
    }

    private void EnterPathValue(JsonTokenType token)
    {
        _nextTokenIsPathValue = false;
        _enteredNames++;
        IsFinished = token != (_enteredNames == RegionPath.Length ? JsonTokenType.StartArray : JsonTokenType.StartObject);
    }

    private void AcceptCoordinate(double? coordinate)
    {
        if (coordinate is not { } value)
        {
            IsFinished = true;
        }
        else if (_coordinates++ == MinHeightIndex)
        {
            _minHeight = value;
        }
        else if (_coordinates > MinHeightIndex + 1)
        {
            Range = ToRange(_minHeight, value);
            IsFinished = true;
        }
    }

    private static TilesetVerticalRange? ToRange(double minHeight, double maxHeight)
        => double.IsFinite(minHeight) && double.IsFinite(maxHeight) && minHeight <= maxHeight
            ? new TilesetVerticalRange(minHeight, maxHeight)
            : null;
}
