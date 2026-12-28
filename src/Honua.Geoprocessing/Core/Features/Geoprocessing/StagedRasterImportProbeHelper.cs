// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.IO;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Geoprocessing;

internal static partial class StagedRasterImportStagingHelper
{
    private const long MaxAdmittedDecodedBytes = 4L * 1024 * 1024 * 1024;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static SupportedRasterFormat ResolveFormat(string fileName)
        => RasterImportFormatDetector.DetectFormat(fileName)
            ?? throw new StagedRasterImportException(
                StagedRasterImportErrorKind.UnsupportedContent,
                $"Unsupported raster format for staged upload '{fileName}'. Supported: {string.Join(", ", RasterImportFormatDetector.SupportedExtensions)}.");

    private static void ValidateFormatHeader(byte[] header, SupportedRasterFormat format, string fileName)
    {
        if (header.Length < 4)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.UnsupportedContent,
                $"Staged upload '{fileName}' is empty or truncated.");
        }

        var valid = format switch
        {
            SupportedRasterFormat.GeoTiff or SupportedRasterFormat.CloudOptimizedGeoTiff => IsTiffHeader(header),
            SupportedRasterFormat.PngWorldFile => header.AsSpan().StartsWith(PngSignature),
            SupportedRasterFormat.JpegWorldFile => header[0] == 0xFF && header[1] == 0xD8,
            _ => false,
        };
        if (!valid)
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.UnsupportedContent,
                $"Staged upload '{fileName}' does not match its declared raster container signature.");
        }
    }

    private static bool IsTiffHeader(ReadOnlySpan<byte> h)
        => (h[0] == 0x49 && h[1] == 0x49 && h[2] is 0x2A or 0x2B && h[3] == 0x00)
            || (h[0] == 0x4D && h[1] == 0x4D && h[2] == 0x00 && h[3] is 0x2A or 0x2B);

    private static async Task<(RasterSourceDimensions Dimensions, RasterSourcePixelScale? Scale)> ProbeDimensionsAsync(
        StagedUploadStageRequest request,
        (string ObjectKey, SupportedRasterFormat Format, byte[] Header) source,
        CancellationToken cancellationToken)
    {
        if (source.Format == SupportedRasterFormat.PngWorldFile)
        {
            return (ReadPngDimensions(source.Header), null);
        }

        if (source.Format == SupportedRasterFormat.JpegWorldFile)
        {
            return (ReadJpegDimensions(source.Header), null);
        }

        return await ProbeTiffDimensionsAsync(request, source.ObjectKey, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(RasterSourceDimensions Dimensions, RasterSourcePixelScale? Scale)> ProbeTiffDimensionsAsync(
        StagedUploadStageRequest request,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var matchingCloud = request.CloudRangeReaders.FirstOrDefault(r => r.Provider == request.OutputStore.Provider);
        if (matchingCloud is not null)
        {
            var meta = await matchingCloud
                .GetObjectMetadataAsync(request.OutputStore.StoreReference, objectKey, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(meta.ETag))
            {
                var cloudProbe = await CogRasterHeaderProbe
                    .ReadAsync(matchingCloud, request.OutputStore.StoreReference, objectKey, meta.ETag, cancellationToken)
                    .ConfigureAwait(false);
                return (cloudProbe.Dimensions, cloudProbe.PixelScale);
            }
        }

        await using var stream = await request.OutputStore.OpenReadAsync(objectKey, cancellationToken).ConfigureAwait(false)
            ?? throw new StagedRasterImportException(StagedRasterImportErrorKind.ServiceUnavailable, "Staged input could not be reopened for header validation.");
        var probe = await CogRasterHeaderProbe
            .ReadAsync(new StagedStreamProbeReader(stream, request.OutputStore.Provider), request.OutputStore.StoreReference, objectKey, "staged-immutable", cancellationToken)
            .ConfigureAwait(false);
        return (probe.Dimensions, probe.PixelScale);
    }

    private static RasterSourceDimensions ReadPngDimensions(byte[] header)
    {
        if (header.Length < 26 || header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R')
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.UnsupportedContent, "Staged PNG header is invalid.");
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
        var bitDepth = header[24];
        var colorType = header[25];
        var bands = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 1 };
        return new RasterSourceDimensions(width, height, bands, Math.Max(8, (int)bitDepth));
    }

    private static RasterSourceDimensions ReadJpegDimensions(byte[] header)
    {
        var i = 2;
        while (i + 9 <= header.Length)
        {
            if (header[i] != 0xFF)
            {
                break;
            }

            while (i < header.Length && header[i] == 0xFF) i++;
            if (i >= header.Length) break;
            var marker = header[i++];
            if (marker is >= 0xC0 and <= 0xC3 && i + 7 <= header.Length)
            {
                var precision = header[i + 2];
                var height = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(i + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(i + 5, 2));
                var bands = header[i + 7];
                return new RasterSourceDimensions(width, height, Math.Max(1, (int)bands), Math.Max(8, (int)precision));
            }

            if (i + 2 > header.Length) break;
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(i, 2));
            if (segLen < 2) break;
            i += segLen;
        }

        throw new StagedRasterImportException(StagedRasterImportErrorKind.UnsupportedContent, "Staged JPEG header does not declare image dimensions.");
    }

    private static void ValidateDecodedFootprint(RasterSourceDimensions dimensions)
    {
        if (dimensions.Width <= 0 || dimensions.Height <= 0 || dimensions.BandCount <= 0)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.InvalidRequest, "Staged raster declares invalid dimensions.");
        }

        try
        {
            var bytesPerSample = Math.Max(1, (dimensions.BitsPerSample + 7) / 8);
            var decoded = checked(dimensions.Width * dimensions.Height * dimensions.BandCount * bytesPerSample);
            if (decoded > MaxAdmittedDecodedBytes)
            {
                throw new StagedRasterImportException(
                    StagedRasterImportErrorKind.TooLarge,
                    $"Staged raster decoded footprint ({decoded} bytes) exceeds the maximum admitted staging limit.");
            }
        }
        catch (OverflowException ex)
        {
            throw new StagedRasterImportException(StagedRasterImportErrorKind.TooLarge, "Staged raster decoded footprint overflows bounds.", ex);
        }
    }

    private static (bool SecondAlpha, bool FourthAlpha) DetectAlphaFromHeader(byte[] header, SupportedRasterFormat format)
    {
        if (format == SupportedRasterFormat.PngWorldFile && header.Length >= 26)
        {
            return (header[25] == 4, header[25] == 6);
        }

        return (false, false);
    }

    private static string MediaTypeFor(SupportedRasterFormat format) => format switch
    {
        SupportedRasterFormat.PngWorldFile => "image/png",
        SupportedRasterFormat.JpegWorldFile => "image/jpeg",
        _ => "image/tiff",
    };

    private static string SanitizeFileName(string fileName, SupportedRasterFormat format)
    {
        var ext = format switch
        {
            SupportedRasterFormat.PngWorldFile => ".png",
            SupportedRasterFormat.JpegWorldFile => ".jpg",
            _ => ".tif",
        };
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var safeStem = string.Concat(stem.Where(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        return (string.IsNullOrEmpty(safeStem) ? "source" : safeStem[..Math.Min(safeStem.Length, 48)]) + ext;
    }

    private sealed class HeaderCapturingStream(Stream inner, int captureLimit) : Stream
    {
        private readonly byte[] _captured = new byte[captureLimit];
        private int _capturedLength;

        public byte[] GetCapturedHeader() => _captured[.._capturedLength];

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Capture(buffer.AsSpan(offset, read));
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Capture(buffer.Span[..read]);
            return read;
        }

        private void Capture(ReadOnlySpan<byte> chunk)
        {
            if (chunk.Length == 0 || _capturedLength >= _captured.Length)
            {
                return;
            }

            var toCopy = Math.Min(chunk.Length, _captured.Length - _capturedLength);
            chunk[..toCopy].CopyTo(_captured.AsSpan(_capturedLength));
            _capturedLength += toCopy;
        }
    }

    private sealed class StagedStreamProbeReader(Stream stream, CloudStorageProvider provider) : BoundedCloudRangeReader
    {
        public override CloudStorageProvider Provider { get; } = provider;

        protected override string ProviderLabel => "staged-probe";

        public override Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(stream.Length);

        public override Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new CloudObjectMetadata { SizeBytes = stream.Length, ETag = "staged-immutable", MediaType = "image/tiff" });

        protected override async Task<OpenedCloudRange> OpenRangeAsync(CloudObjectRange range, CancellationToken cancellationToken)
        {
            if (!stream.CanSeek || range.Offset < 0 || range.Offset >= stream.Length)
            {
                return new OpenedCloudRange(new MemoryStream([], writable: false), 0);
            }

            stream.Position = range.Offset;
            var toRead = (int)Math.Min(range.Length, stream.Length - range.Offset);
            var buffer = new byte[toRead];
            var read = 0;
            while (read < toRead)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }

            return new OpenedCloudRange(new MemoryStream(buffer, 0, read, writable: false), read);
        }
    }
}
