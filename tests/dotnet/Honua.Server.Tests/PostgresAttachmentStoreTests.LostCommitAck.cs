// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Server.Tests;

public partial class PostgresAttachmentStoreTests
{
    [IntegrationTest]
    [Operation(Operations.AddAttachment)]
    public async Task UploadAsync_WhenCommitAcknowledgementIsLost_RetainsCommittedObject()
    {
        var upstream = new NpgsqlConnectionStringBuilder(_database.ConnectionString);
        await using var proxy = new LostCommitAckPostgresProxy(upstream.Host!, upstream.Port, "INSERT INTO ");
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var storage = new DeleteFailingFileStorage(_fileStorage, (fileId, ct) => _fileStorage.DeleteAsync(fileId, ct));
        var store = CreateAttachmentStore(proxiedDataSource, storage);

        await using var stream = new MemoryStream("committed add payload"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => store.UploadAsync(
            TestLayerId, TestFeatureId, "committed-add.txt", "text/plain", stream, "kept"));

        Assert.Equal(1, proxy.DropCount);
        var committed = Assert.Single(await _attachmentStore.ListAsync(TestLayerId, TestFeatureId), a => a.Filename == "committed-add.txt");
        Assert.DoesNotContain(committed.StoragePath, storage.AttemptedDeletes);
        Assert.True(await _fileStorage.ExistsAsync(committed.StoragePath));

        await AssertRetainedAfterMaintenanceAsync(committed.Id, committed.StoragePath, "committed add payload");
    }

    [IntegrationTest]
    [Operation(Operations.UpdateAttachment)]
    public async Task ReplaceAsync_WhenCommitAcknowledgementIsLost_RetainsCommittedReplacementObject()
    {
        var original = await CreateTestAttachment("original-before-lost-ack.txt");
        var upstream = new NpgsqlConnectionStringBuilder(_database.ConnectionString);
        await using var proxy = new LostCommitAckPostgresProxy(upstream.Host!, upstream.Port, "SET filename = ");
        await using var proxiedDataSource = BuildProxiedDataSource(proxy.Port);
        var storage = new DeleteFailingFileStorage(_fileStorage, (fileId, ct) => _fileStorage.DeleteAsync(fileId, ct));
        var store = CreateAttachmentStore(proxiedDataSource, storage);

        await using var stream = new MemoryStream("committed replace payload"u8.ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => store.ReplaceAsync(
            TestLayerId, TestFeatureId, original.Id, "replaced-after-lost-ack.txt", "text/plain", stream, "updated"));

        Assert.Equal(1, proxy.DropCount);
        var committed = await _attachmentStore.GetAsync(TestLayerId, TestFeatureId, original.Id);
        Assert.NotNull(committed);
        Assert.Equal("replaced-after-lost-ack.txt", committed.Value.Filename);
        Assert.NotEqual(original.StoragePath, committed.Value.StoragePath);
        Assert.DoesNotContain(committed.Value.StoragePath, storage.AttemptedDeletes);
        Assert.True(await _fileStorage.ExistsAsync(committed.Value.StoragePath));

        await AssertRetainedAfterMaintenanceAsync(original.Id, committed.Value.StoragePath, "committed replace payload");
    }

    private PostgresAttachmentStore CreateAttachmentStore(NpgsqlDataSource dataSource, ICloudFileStorage storage) => new(
        new TestDatabaseConnectionProvider(dataSource),
        storage,
        NullLogger<PostgresAttachmentStore>.Instance,
        _schemaName,
        migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!,
        schemaOptions: new AttachmentStoreSchemaOptions(null, _schemaName));

    private async Task AssertRetainedAfterMaintenanceAsync(long attachmentId, string storagePath, string expectedText)
    {
        var maintenance = new PostgresAttachmentMaintenance(
            new TestDatabaseConnectionProvider(_database.DataSource), _schemaName, _attachmentStore);
        await maintenance.RunOnceAsync();

        Assert.True(await _fileStorage.ExistsAsync(storagePath));
        var downloaded = await _attachmentStore.DownloadAsync(TestLayerId, TestFeatureId, attachmentId);
        Assert.NotNull(downloaded);
        using var content = downloaded.Value.Content;
        using var reader = new StreamReader(content);
        Assert.Equal(expectedText, await reader.ReadToEndAsync());
    }

    private NpgsqlDataSource BuildProxiedDataSource(int proxyPort)
    {
        var builder = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            Host = IPAddress.Loopback.ToString(),
            Port = proxyPort,
            SslMode = Npgsql.SslMode.Disable,
            Pooling = false
        };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private sealed class LostCommitAckPostgresProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly string _upstreamHost;
        private readonly int _upstreamPort;
        private readonly string _triggerSqlSubstring;
        private readonly Task _acceptLoop;
        private int _dropped;

        public LostCommitAckPostgresProxy(string upstreamHost, int upstreamPort, string triggerSqlSubstring)
        {
            _upstreamHost = upstreamHost;
            _upstreamPort = upstreamPort;
            _triggerSqlSubstring = triggerSqlSubstring;
            _listener.Start();
            _acceptLoop = Task.Run(AcceptConnectionsAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int DropCount => Volatile.Read(ref _dropped);

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _shutdown.Dispose();
                return;
            }

            _shutdown.Dispose();
        }

        private async Task AcceptConnectionsAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => ProxyConnectionAsync(client));
            }
        }

        private async Task ProxyConnectionAsync(TcpClient client)
        {
            using var ownedClient = client;
            using var upstream = new TcpClient();
            try
            {
                await upstream.ConnectAsync(_upstreamHost, _upstreamPort, _shutdown.Token).ConfigureAwait(false);
                var clientStream = ownedClient.GetStream();
                var upstreamStream = upstream.GetStream();
                var state = new ConnectionState();
                var clientToUpstream = ForwardClientAsync(clientStream, upstreamStream, state);
                await ForwardUpstreamAsync(upstreamStream, clientStream, state).ConfigureAwait(false);
                ownedClient.Client.Close();
                upstream.Client.Close();
                await clientToUpstream.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }
        }

        private async Task ForwardClientAsync(NetworkStream client, NetworkStream upstream, ConnectionState state)
        {
            try
            {
                if (!await ForwardStartupMessageAsync(client, upstream).ConfigureAwait(false))
                {
                    return;
                }

                var header = new byte[5];
                while (await ReadWireMessageAsync(client, header).ConfigureAwait(false) is { } payload)
                {
                    if (ContainsTriggerSql(header[0], payload))
                    {
                        Volatile.Write(ref state.TriggerArmed, 1);
                    }

                    await WriteFrameAsync(upstream, header, payload).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }
        }

        private async Task<bool> ForwardStartupMessageAsync(Stream client, Stream upstream)
        {
            var lengthBytes = new byte[4];
            if (!await ReadExactAsync(client, lengthBytes).ConfigureAwait(false))
            {
                return false;
            }

            var length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);
            var payload = new byte[length - 4];
            if (!await ReadExactAsync(client, payload).ConfigureAwait(false))
            {
                return false;
            }

            await WriteFrameAsync(upstream, lengthBytes, payload).ConfigureAwait(false);
            return true;
        }

        private async Task ForwardUpstreamAsync(NetworkStream upstream, NetworkStream client, ConnectionState state)
        {
            var header = new byte[5];
            var startupComplete = false;
            var sawCommandComplete = false;
            using var batch = new MemoryStream();

            while (await ReadWireMessageAsync(upstream, header).ConfigureAwait(false) is { } payload)
            {
                if (!startupComplete)
                {
                    await WriteFrameAsync(client, header, payload).ConfigureAwait(false);
                    startupComplete = header[0] == (byte)'Z';
                    continue;
                }

                batch.Write(header);
                batch.Write(payload);
                sawCommandComplete |= header[0] == (byte)'C';
                if (header[0] != (byte)'Z')
                {
                    continue;
                }

                if (sawCommandComplete && Volatile.Read(ref state.TriggerArmed) != 0 && TryClaimIdleCommitDrop(payload))
                {
                    return;
                }

                await FlushBatchAsync(client, batch).ConfigureAwait(false);
                sawCommandComplete = false;
            }
        }

        private async Task<byte[]?> ReadWireMessageAsync(Stream stream, byte[] header)
        {
            if (!await ReadExactAsync(stream, header).ConfigureAwait(false))
            {
                return null;
            }

            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
            var payload = new byte[length - 4];
            return await ReadExactAsync(stream, payload).ConfigureAwait(false) ? payload : null;
        }

        private async Task<bool> ReadExactAsync(Stream stream, byte[] buffer)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), _shutdown.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }

        private async Task WriteFrameAsync(Stream client, byte[] header, byte[] payload)
        {
            await client.WriteAsync(header, _shutdown.Token).ConfigureAwait(false);
            await client.WriteAsync(payload, _shutdown.Token).ConfigureAwait(false);
            await client.FlushAsync(_shutdown.Token).ConfigureAwait(false);
        }

        private async Task FlushBatchAsync(Stream client, MemoryStream batch)
        {
            batch.Position = 0;
            await batch.CopyToAsync(client, _shutdown.Token).ConfigureAwait(false);
            await client.FlushAsync(_shutdown.Token).ConfigureAwait(false);
            batch.SetLength(0);
        }

        private bool ContainsTriggerSql(byte messageType, byte[] payload)
        {
            if (messageType is not ((byte)'P' or (byte)'Q') || payload.Length == 0)
            {
                return false;
            }

            var sql = Encoding.UTF8.GetString(payload);
            return sql.Contains(_triggerSqlSubstring, StringComparison.OrdinalIgnoreCase);
        }

        private bool TryClaimIdleCommitDrop(byte[] payload)
            => payload.Length == 1
                && payload[0] == (byte)'I'
                && Interlocked.CompareExchange(ref _dropped, 1, 0) == 0;

        private sealed class ConnectionState
        {
            public int TriggerArmed;
        }
    }
}
