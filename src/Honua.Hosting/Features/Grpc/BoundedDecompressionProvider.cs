// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using Grpc.Net.Compression;

namespace Honua.Infrastructure.Grpc;

// The framework checks the size of a compressed message only before it expands, so the expanded bytes are bounded here.
internal sealed class BoundedDecompressionProvider(ICompressionProvider provider) : ICompressionProvider
{
    public string EncodingName => provider.EncodingName;

    public Stream CreateCompressionStream(Stream stream, CompressionLevel? compressionLevel)
        => provider.CreateCompressionStream(stream, compressionLevel);

    public Stream CreateDecompressionStream(Stream stream)
        => new BoundedReadStream(
            provider.CreateDecompressionStream(stream), GrpcMessageLimits.ForCurrentRequest().MaxMessageBytes);

    private sealed class BoundedReadStream(Stream expanded, long maxBytes) : ForwardOnlyStream(expanded)
    {
        private long _read;

        public override int Read(Span<byte> buffer)
        {
            var count = Source.Read(buffer);
            _read += count;
            return _read <= maxBytes ? count : throw CountedRequestBinder.MessageTooLarge(maxBytes);
        }
    }
}
