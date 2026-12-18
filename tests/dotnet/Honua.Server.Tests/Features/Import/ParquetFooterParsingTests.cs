// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Import;

[Protocol(TestProtocols.TestQuality)]
public sealed class ParquetFooterParsingTests
{
    private const byte ListFieldOne = 0x19;
    private const byte OneListElement = 0x19;

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_ListsNestedPastTheDepthLimit_IsRefusedAsInvalidData()
    {
        var footer = new byte[100_000];
        footer[0] = ListFieldOne;
        footer.AsSpan(1).Fill(OneListElement);

        var act = () => ThriftCompactStruct.Read(footer);

        act.Should().Throw<InvalidDataException>().WithMessage("*nesting is too deep*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_FooterFromAnotherWriter_EncodesBackByteForByte()
    {
        var file = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "TestData", "GeoParquet", "v2-gdal-native-3857.parquet"));
        using var stream = new MemoryStream(file);
        var (metadata, footerStart) = ParquetFooter.Read(stream);

        ParquetFooter.Encode(metadata).Should().Equal(file[(int)footerStart..]);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_OversizedFooterDeclaredInTrailer_RefusesBeforeAllocatingFooterBuffer()
    {
        var oversizedFooterLength = ParquetFooter.MaxFooterBytes + 1;
        using var stream = new SparseFooterStream(oversizedFooterLength);

        var act = () => ParquetFooter.Read(stream);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*exceeds the maximum allowed size*");
        stream.ReadFooterBodyAttempted.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Read_ThriftPayloadExceedingElementBudget_ThrowsInvalidDataException()
    {
        // A compact list header with 0xF0 | ByteType (0xF3) followed by a varint count above MaxElementCount.
        var payload = new List<byte> { 0x19, 0xF3 };
        var count = (ulong)(ThriftCompactStruct.MaxElementCount + 1);
        while (count >= 0x80)
        {
            payload.Add((byte)(count | 0x80));
            count >>= 7;
        }

        payload.Add((byte)count);

        var act = () => ThriftCompactStruct.Read(payload.ToArray());

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*maximum allowed element count*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void CreateAnnotatedAndPhysicalStreams_ProducesValidFooterStreamsInSinglePass()
    {
        var file = File.ReadAllBytes(Path.Join(AppContext.BaseDirectory, "TestData", "GeoParquet", "v2-gdal-native-3857.parquet"));
        using var stream = new MemoryStream(file);

        var (annotated, physical) = ParquetNetCompatibleFooter.CreateAnnotatedAndPhysicalStreams(stream);
        using var annotatedScope = annotated;
        using var physicalScope = physical;

        ParquetFooter.Read(annotated).Metadata.Should().NotBeNull();
        ParquetFooter.Read(physical).Metadata.Should().NotBeNull();
    }

    private sealed class SparseFooterStream : Stream
    {
        private readonly long _length;
        private readonly byte[] _trailer;
        private long _position;

        public SparseFooterStream(int declaredFooterLength)
        {
            _length = 4L + declaredFooterLength + 8L;
            _trailer = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(_trailer.AsSpan(0, 4), declaredFooterLength);
            "PAR1"u8.CopyTo(_trailer.AsSpan(4, 4));
        }

        public bool ReadFooterBodyAttempted { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var trailerStart = _length - _trailer.Length;
            if (_position < trailerStart)
            {
                ReadFooterBodyAttempted = true;
                throw new InvalidOperationException("Footer body should never be read when declared size exceeds cap.");
            }

            var available = (int)Math.Min(count, _length - _position);
            Buffer.BlockCopy(_trailer, (int)(_position - trailerStart), buffer, offset, available);
            _position += available;
            return available;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
