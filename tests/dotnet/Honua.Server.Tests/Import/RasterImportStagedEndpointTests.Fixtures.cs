// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Raster.CogParser;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Import;

public sealed partial class RasterImportStagedEndpointTests
{
    // Streams a valid multi-overview tiled GeoTIFF directly to disk with O(1 tile) RAM so
    // >50 MiB integration tests never allocate a 50+ MiB byte[] in the test process either.
    private sealed class TiledGeoTiffFixtureFile : IAsyncDisposable
    {
        private const int TileSize = 256;

        public string FilePath { get; }
        public long SizeBytes { get; }

        private TiledGeoTiffFixtureFile(string filePath, long sizeBytes)
        {
            FilePath = filePath;
            SizeBytes = sizeBytes;
        }

        public static async Task<TiledGeoTiffFixtureFile> CreateAsync(FixtureImageSpec image)
        {
            var path = Path.Join(Path.GetTempPath(), $"honua-tiled-fixture-{Guid.NewGuid():N}.tif");
            var sampleBytes = image.BitsPerSample / 8;
            var sampleFormat = image.BitsPerSample == 64 ? (ushort)3 : (ushort)1;
            var levels = BuildPyramidLevels(image.Width, image.Height);
            var tileBytes = checked(TileSize * TileSize * image.Bands * sampleBytes);
            var singleTile = CreateSyntheticTilePayload(tileBytes, image.BitsPerSample);

            await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await WriteMultiLevelTiledTiffAsync(fs, levels, new TileFixtureSpec
                {
                    Bands = image.Bands,
                    BitsPerSample = image.BitsPerSample,
                    SampleFormat = sampleFormat,
                    TilePayload = singleTile,
                });
            }

            return new TiledGeoTiffFixtureFile(path, new FileInfo(path).Length);
        }

        private static List<(int Width, int Height)> BuildPyramidLevels(int width, int height)
        {
            var levels = new List<(int, int)> { (width, height) };
            var w = width;
            var h = height;
            while (Math.Max(w, h) > TileSize)
            {
                w = Math.Max(1, (w + 1) / 2);
                h = Math.Max(1, (h + 1) / 2);
                levels.Add((w, h));
            }

            return levels;
        }

        private static byte[] CreateSyntheticTilePayload(int tileBytes, int bitsPerSample)
        {
            var payload = new byte[tileBytes];
            if (bitsPerSample == 64)
            {
                for (var i = 0; i + 8 <= payload.Length; i += 8)
                {
                    BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(i, 8), 42.5 + ((i / 8) % 16));
                }
            }
            else
            {
                for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(32 + (i % 180));
            }

            return payload;
        }

        private static async Task WriteMultiLevelTiledTiffAsync(
            FileStream fs,
            List<(int Width, int Height)> levels,
            TileFixtureSpec spec)
        {
            var header = new byte[8];
            header[0] = (byte)'I';
            header[1] = (byte)'I';
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2, 2), 42);
            await fs.WriteAsync(header);

            var levelTiles = await WriteAllLevelTilesAsync(fs, levels, spec);
            var firstIfdOffset = checked((uint)fs.Position);
            for (var idx = 0; idx < levels.Count; idx++)
            {
                WriteIfd(fs, new IfdWriteRequest
                {
                    Width = levels[idx].Width,
                    Height = levels[idx].Height,
                    Spec = spec,
                    TileOffsets = levelTiles[idx].Offsets,
                    TileCounts = levelTiles[idx].Counts,
                    LevelIndex = idx,
                    LevelCount = levels.Count,
                });
            }

            fs.Position = 4;
            var offsetBuf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(offsetBuf, firstIfdOffset);
            await fs.WriteAsync(offsetBuf);
        }

        private static async Task<List<(uint[] Offsets, uint[] Counts)>> WriteAllLevelTilesAsync(
            FileStream fs,
            List<(int Width, int Height)> levels,
            TileFixtureSpec spec)
        {
            var results = new List<(uint[], uint[])>(levels.Count);
            foreach (var (w, h) in levels)
            {
                var tileCount = ((w + TileSize - 1) / TileSize) * ((h + TileSize - 1) / TileSize);
                var offsets = new uint[tileCount];
                var counts = new uint[tileCount];
                for (var t = 0; t < tileCount; t++)
                {
                    offsets[t] = checked((uint)fs.Position);
                    counts[t] = checked((uint)spec.TilePayload.Length);
                    await fs.WriteAsync(spec.TilePayload);
                }

                results.Add((offsets, counts));
            }

            return results;
        }

        private static void WriteIfd(FileStream fs, IfdWriteRequest req)
        {
            var entries = BuildIfdEntries(req);
            var externalStart = fs.Position + 2 + (entries.Count * 12) + 4;
            var externalBytes = entries.Where(static e => e.Data.Length > 4).Sum(static e => (e.Data.Length + 1) & ~1);
            var nextIfdOffset = req.LevelIndex == req.LevelCount - 1 ? 0u : checked((uint)(externalStart + externalBytes));

            using var bw = new BinaryWriter(fs, System.Text.Encoding.ASCII, leaveOpen: true);
            bw.Write((ushort)entries.Count);
            WriteIfdDirectoryEntries(bw, entries, checked((uint)externalStart));
            bw.Write(nextIfdOffset);
            foreach (var e in entries.Where(static e => e.Data.Length > 4))
            {
                bw.Write(e.Data);
                if (e.Data.Length % 2 != 0) bw.Write((byte)0);
            }
        }

        private static void WriteIfdDirectoryEntries(
            BinaryWriter bw,
            List<(ushort Tag, ushort Type, uint Count, byte[] Data)> entries,
            uint extCursor)
        {
            foreach (var e in entries)
            {
                bw.Write(e.Tag);
                bw.Write(e.Type);
                bw.Write(e.Count);
                if (e.Data.Length <= 4)
                {
                    bw.Write(e.Data);
                    for (var pad = e.Data.Length; pad < 4; pad++) bw.Write((byte)0);
                }
                else
                {
                    bw.Write(extCursor);
                    extCursor += (uint)((e.Data.Length + 1) & ~1);
                }
            }
        }

        private static List<(ushort Tag, ushort Type, uint Count, byte[] Data)> BuildIfdEntries(IfdWriteRequest req)
        {
            var bps = Enumerable.Repeat((ushort)req.Spec.BitsPerSample, req.Spec.Bands).ToArray();
            var sf = Enumerable.Repeat(req.Spec.SampleFormat, req.Spec.Bands).ToArray();
            var entries = new List<(ushort, ushort, uint, byte[])>
            {
                (TiffConstants.TagImageWidth, TiffConstants.TypeLong, 1, TiffFieldValues.Long(req.Width)),
                (TiffConstants.TagImageLength, TiffConstants.TypeLong, 1, TiffFieldValues.Long(req.Height)),
                (TiffConstants.TagBitsPerSample, TiffConstants.TypeShort, (uint)bps.Length, TiffFieldValues.Shorts(bps)),
                (TiffConstants.TagCompression, TiffConstants.TypeShort, 1, TiffFieldValues.Shorts(TiffConstants.CompressionNone)),
                (TiffConstants.TagPhotometricInterpretation, TiffConstants.TypeShort, 1, TiffFieldValues.Shorts((ushort)(req.Spec.Bands >= 3 ? 2 : 1))),
                (TiffConstants.TagSamplesPerPixel, TiffConstants.TypeShort, 1, TiffFieldValues.Shorts((ushort)req.Spec.Bands)),
                (284, TiffConstants.TypeShort, 1, TiffFieldValues.Shorts(1)),
                (TiffConstants.TagTileWidth, TiffConstants.TypeLong, 1, TiffFieldValues.Long(TileSize)),
                (TiffConstants.TagTileLength, TiffConstants.TypeLong, 1, TiffFieldValues.Long(TileSize)),
                (TiffConstants.TagTileOffsets, TiffConstants.TypeLong, (uint)req.TileOffsets.Length, ToLongBytes(req.TileOffsets)),
                (TiffConstants.TagTileByteCounts, TiffConstants.TypeLong, (uint)req.TileCounts.Length, ToLongBytes(req.TileCounts)),
                (TiffConstants.TagSampleFormat, TiffConstants.TypeShort, (uint)sf.Length, TiffFieldValues.Shorts(sf)),
            };
            if (req.LevelIndex == 0)
            {
                entries.Add((TiffConstants.TagModelPixelScaleTag, TiffConstants.TypeDouble, 3,
                    TiffFieldValues.Doubles(0.5 / req.Width, 0.5 / req.Height, 0)));
                entries.Add((TiffConstants.TagModelTiepointTag, TiffConstants.TypeDouble, 6,
                    TiffFieldValues.Doubles(0, 0, 0, -122.5, 38.0, 0)));
                entries.Add((TiffConstants.TagGeoKeyDirectoryTag, TiffConstants.TypeShort, 16,
                    TiffFieldValues.Shorts(1, 1, 0, 3, 1024, 0, 1, 2, 1025, 0, 1, 1, 2048, 0, 1, 4326)));
            }

            entries.Sort(static (a, b) => a.Item1.CompareTo(b.Item1));
            return entries;
        }

        private static byte[] ToLongBytes(uint[] values)
        {
            var bytes = new byte[values.Length * 4];
            for (var i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
            }

            return bytes;
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (IOException)
            {
                // Best-effort temp fixture cleanup.
            }

            return ValueTask.CompletedTask;
        }

        internal sealed class FixtureImageSpec
        {
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required int Bands { get; init; }
            public required int BitsPerSample { get; init; }
        }

        private sealed class TileFixtureSpec
        {
            public required int Bands { get; init; }
            public required int BitsPerSample { get; init; }
            public required ushort SampleFormat { get; init; }
            public required byte[] TilePayload { get; init; }
        }

        private sealed class IfdWriteRequest
        {
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required TileFixtureSpec Spec { get; init; }
            public required uint[] TileOffsets { get; init; }
            public required uint[] TileCounts { get; init; }
            public required int LevelIndex { get; init; }
            public required int LevelCount { get; init; }
        }
    }
}
