// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Security;

namespace Honua.Geoprocessing.Execution;

internal sealed class SpillableKeySet : IDisposable
{
    private const int MaxRuns = 16;

    private readonly HashSet<Digest> _inMemory = new();
    private readonly long _inMemoryDigestLimit;
    private readonly int _pendingLimit;
    private readonly HashSet<Digest> _pending = new();
    private readonly List<SortedRun> _runs = new();
    private bool _spilled;

    public SpillableKeySet(long inMemoryDigestLimit = 2_000_000, int windowLimit = 1_000_000)
    {
        _inMemoryDigestLimit = inMemoryDigestLimit;
        _pendingLimit = (int)Math.Max(1, Math.Min(windowLimit, inMemoryDigestLimit));
    }

    public bool Add(string key)
    {
        var digest = Digest.From(key);

        if (!_spilled)
        {
            var added = _inMemory.Add(digest);
            if (added && _inMemory.Count >= _inMemoryDigestLimit)
            {
                SpillInMemoryToDisk();
            }

            return added;
        }

        // Spilled mode: check the bounded pending set first, then binary-search sorted run files.
        if (_pending.Contains(digest))
        {
            return false;
        }

        foreach (var run in _runs)
        {
            var (found, comparisons) = run.Contains(digest);
            DiskComparisons += comparisons;
            if (found)
            {
                return false;
            }
        }

        _pending.Add(digest);
        if (_pending.Count >= _pendingLimit)
        {
            FlushPendingToRun();
        }

        return true;
    }

    internal long DiskComparisons { get; private set; }

    private void SpillInMemoryToDisk()
    {
        WriteSortedRun(_inMemory);
        _inMemory.Clear();
        _inMemory.TrimExcess();
        _spilled = true;
    }

    private void FlushPendingToRun()
    {
        WriteSortedRun(_pending);
        _pending.Clear();
        CompactRuns();
    }

    private void WriteSortedRun(HashSet<Digest> source)
    {
        if (source.Count == 0)
        {
            return;
        }

        var sorted = new Digest[source.Count];
        source.CopyTo(sorted);
        Array.Sort(sorted);

        var path = PrivateTempFile.NewPath("honua-dedup-", ".keys");
        try
        {
            using (var stream = CreatePrivateStream(path))
            {
                Span<byte> scratch = stackalloc byte[Digest.Size];
                foreach (var digest in sorted)
                {
                    digest.WriteTo(scratch);
                    stream.Write(scratch);
                }

                stream.Flush();
            }

            _runs.Add(SortedRun.Open(path, sorted.Length));
        }
        catch
        {
            DeleteQuietly(path);
            throw;
        }
    }

    private void CompactRuns()
    {
        // Tiered merge keeps amortized write cost O(log N) and caps open run handles at MaxRuns.
        while (_runs.Count >= 2 &&
               (_runs.Count >= MaxRuns || _runs[^1].Count * 2 >= _runs[^2].Count))
        {
            var right = _runs[^1];
            var left = _runs[^2];
            var merged = MergeRuns(left, right);
            _runs.RemoveRange(_runs.Count - 2, 2);
            _runs.Add(merged);
            DisposeRuns(left, right);
        }
    }

    private static SortedRun MergeRuns(SortedRun left, SortedRun right)
    {
        var path = PrivateTempFile.NewPath("honua-dedup-", ".keys");
        try
        {
            long count;
            using (var output = CreatePrivateStream(path))
            {
                count = MergeToStream(left, right, output);
                output.Flush();
            }

            return SortedRun.Open(path, count);
        }
        catch
        {
            DeleteQuietly(path);
            throw;
        }
    }

    private static long MergeToStream(SortedRun left, SortedRun right, Stream output)
    {
        var leftCursor = new RunCursor(left);
        var rightCursor = new RunCursor(right);

        Span<byte> scratch = stackalloc byte[Digest.Size];
        var leftVal = leftCursor.ReadNext(scratch);
        var rightVal = rightCursor.ReadNext(scratch);
        long count = 0;

        while (leftVal.HasValue && rightVal.HasValue)
        {
            var cmp = leftVal.Value.CompareTo(rightVal.Value);
            var next = cmp <= 0 ? leftVal.Value : rightVal.Value;
            if (cmp <= 0)
            {
                leftVal = leftCursor.ReadNext(scratch);
            }

            if (cmp >= 0)
            {
                rightVal = rightCursor.ReadNext(scratch);
            }

            next.WriteTo(scratch);
            output.Write(scratch);
            count++;
        }

        count += DrainRemaining(leftCursor, leftVal, output);
        count += DrainRemaining(rightCursor, rightVal, output);
        leftCursor.EnsureConsumed();
        rightCursor.EnsureConsumed();
        return count;
    }

    private static long DrainRemaining(RunCursor cursor, Digest? pending, Stream output)
    {
        Span<byte> scratch = stackalloc byte[Digest.Size];
        long count = 0;
        for (var current = pending; current.HasValue; current = cursor.ReadNext(scratch))
        {
            current.Value.WriteTo(scratch);
            output.Write(scratch);
            count++;
        }

        return count;
    }

    private sealed class RunCursor
    {
        private readonly Stream _stream;
        private long _remaining;

        public RunCursor(SortedRun run)
        {
            _stream = run.Stream;
            _remaining = run.Count;
            _stream.Seek(0, SeekOrigin.Begin);
        }

        public Digest? ReadNext(Span<byte> buffer)
        {
            var read = ReadFull(_stream, buffer);
            if (read == 0)
            {
                if (_remaining != 0)
                {
                    throw new InvalidDataException("Spilled deduplication run ended before declared record count.");
                }

                return null;
            }

            if (read != Digest.Size)
            {
                throw new InvalidDataException("Spilled deduplication run contains a truncated record.");
            }

            if (--_remaining < 0)
            {
                throw new InvalidDataException("Spilled deduplication run exceeded declared record count.");
            }

            return Digest.From(buffer);
        }

        public void EnsureConsumed()
        {
            if (_remaining != 0)
            {
                throw new InvalidDataException("Spilled deduplication run record count did not match file contents.");
            }
        }
    }

    private static FileStream CreatePrivateStream(string path)
        => new(path, PrivateTempFile.ApplyPrivateCreateNew(new FileStreamOptions
        {
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 16 * 1024,
        }));

    private static void DeleteQuietly(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the temp spill file.
            }
        }
    }

    private static int ReadFull(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    public void Dispose()
    {
        var runs = _runs.ToArray();
        _runs.Clear();
        DisposeRuns(runs);
    }

    private static void DisposeRuns(params SortedRun[] runs)
    {
        List<Exception>? errors = null;
        foreach (var run in runs)
        {
            try
            {
                run.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors ??= [];
                errors.Add(ex);
            }
        }

        if (errors is { Count: 1 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }

        if (errors is { Count: > 1 })
        {
            throw new AggregateException(errors);
        }
    }

    private sealed class SortedRun : IDisposable
    {
        private readonly string _path;

        private SortedRun(string path, FileStream stream, long count)
        {
            _path = path;
            Stream = stream;
            Count = count;
        }

        public static SortedRun Open(string path, long count)
        {
            var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.None,
                BufferSize = 16 * 1024,
            });
            var expectedLength = checked(count * Digest.Size);
            var actualLength = stream.Length;
            if (actualLength != expectedLength)
            {
                stream.Dispose();
                throw new InvalidDataException(
                    $"Spilled deduplication run length {actualLength} did not match expected {expectedLength}.");
            }

            return new SortedRun(path, stream, count);
        }

        public FileStream Stream { get; }

        public long Count { get; }

        public (bool Found, long Comparisons) Contains(Digest target)
        {
            long comparisons = 0;
            long lo = 0;
            long hi = Count - 1;
            Span<byte> buffer = stackalloc byte[Digest.Size];

            while (lo <= hi)
            {
                comparisons++;
                var mid = lo + ((hi - lo) >> 1);
                Stream.Seek(mid * Digest.Size, SeekOrigin.Begin);
                if (ReadFull(Stream, buffer) != Digest.Size)
                {
                    throw new InvalidDataException("Spilled deduplication run is truncated.");
                }

                var cmp = Digest.From(buffer).CompareTo(target);
                if (cmp == 0)
                {
                    return (true, comparisons);
                }

                if (cmp < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return (false, comparisons);
        }

        public void Dispose()
        {
            try
            {
                Stream.Dispose();
            }
            finally
            {
                DeleteQuietly(_path);
            }
        }
    }

    private readonly struct Digest : IEquatable<Digest>, IComparable<Digest>
    {
        public const int Size = 16;

        private readonly ulong _hi;
        private readonly ulong _lo;

        private Digest(ulong hi, ulong lo)
        {
            _hi = hi;
            _lo = lo;
        }

        public int CompareTo(Digest other)
        {
            var hiCmp = _hi.CompareTo(other._hi);
            return hiCmp != 0 ? hiCmp : _lo.CompareTo(other._lo);
        }

        public static Digest From(string key)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
            return From(hash);
        }

        public static Digest From(ReadOnlySpan<byte> bytes)
            => new(
                BinaryPrimitives.ReadUInt64LittleEndian(bytes[..8]),
                BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8, 8)));

        public void WriteTo(Span<byte> destination)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination[..8], _hi);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8, 8), _lo);
        }

        public bool Equals(Digest other) => _hi == other._hi && _lo == other._lo;

        public override bool Equals(object? obj) => obj is Digest other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_hi, _lo);
    }
}
