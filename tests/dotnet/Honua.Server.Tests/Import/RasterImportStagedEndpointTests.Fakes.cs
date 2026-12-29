// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.IO;

namespace Honua.Server.Tests.Import;

public sealed partial class RasterImportStagedEndpointTests
{
    private sealed class LocalCloudRangeReader : BoundedCloudRangeReader
    {
        private const string StubETag = "\"etag-stub-cog-v1\"";

        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public override CloudStorageProvider Provider => CloudStorageProvider.AwsS3;
        protected override string ProviderLabel => "stub-s3";

        public override Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new FileInfo(Files[key]).Length);

        public override Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new CloudObjectMetadata
            {
                SizeBytes = new FileInfo(Files[key]).Length,
                ETag = StubETag,
                MediaType = "image/tiff",
            });

        protected override async Task<OpenedCloudRange> OpenRangeAsync(CloudObjectRange range, CancellationToken cancellationToken)
        {
            if (range.ExpectedETag is not null && !string.Equals(range.ExpectedETag, StubETag, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("ETag mismatch.");
            }

            await using var fs = File.OpenRead(Files[range.Key]);
            if (range.Offset < 0 || range.Offset >= fs.Length)
            {
                return new OpenedCloudRange(new MemoryStream([], writable: false), 0);
            }

            fs.Position = range.Offset;
            var toRead = (int)Math.Min(range.Length, fs.Length - range.Offset);
            var buf = new byte[toRead];
            await fs.ReadExactlyAsync(buf, cancellationToken);
            return new OpenedCloudRange(new MemoryStream(buf, writable: false), buf.Length);
        }
    }

    private sealed class FailingBlockInsertConnectionProvider(
        IAdoNetDatabaseConnectionProvider inner,
        int failOnBlockInsert) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => inner.GetConnectionString();

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => inner.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => inner.ExecuteWithDeadlockRetryAsync(operation, cancellationToken);

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => new FailingBlockInsertConnection(await inner.OpenConnectionAsync(cancellationToken), failOnBlockInsert);

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var (conn, tx) = await inner.OpenTransactionAsync(isolationLevel, cancellationToken);
            return (new FailingBlockInsertConnection(conn, failOnBlockInsert), tx);
        }
    }

    private sealed class FailingBlockInsertConnection(DbConnection inner, int failOnBlockInsert) : DbConnection
    {
        private int _blockInsertCount;

        [AllowNull]
        public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value; }
        public override string Database => inner.Database;
        public override string DataSource => inner.DataSource;
        public override string ServerVersion => inner.ServerVersion;
        public override ConnectionState State => inner.State;
        public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public override void Close() => inner.Close();
        public override void Open() => inner.Open();
        public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => inner.BeginTransaction(isolationLevel);
        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
            => inner.BeginTransactionAsync(isolationLevel, cancellationToken);
        protected override DbCommand CreateDbCommand() => new FailingBlockInsertCommand(inner.CreateCommand(), this);

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }

        internal void OnCommandExecute(string? sql)
        {
            if (sql is not null && sql.Contains("raster_blocks", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _blockInsertCount) == failOnBlockInsert)
            {
                throw new InvalidOperationException("Simulated injected tile insert failure.");
            }
        }
    }

    private sealed class FailingBlockInsertCommand(DbCommand inner, FailingBlockInsertConnection owner) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
        protected override DbConnection? DbConnection { get => owner; set => inner.Connection = value; }
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }
        public override void Cancel() => inner.Cancel();
        public override void Prepare() => inner.Prepare();
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        public override int ExecuteNonQuery() { owner.OnCommandExecute(CommandText); return inner.ExecuteNonQuery(); }
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) { owner.OnCommandExecute(CommandText); return inner.ExecuteNonQueryAsync(cancellationToken); }
        public override object? ExecuteScalar() { owner.OnCommandExecute(CommandText); return inner.ExecuteScalar(); }
        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) { owner.OnCommandExecute(CommandText); return inner.ExecuteScalarAsync(cancellationToken); }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => inner.ExecuteReader(behavior);
        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) => inner.ExecuteReaderAsync(behavior, cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
