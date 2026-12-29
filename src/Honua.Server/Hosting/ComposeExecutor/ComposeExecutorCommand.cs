// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Honua.ControlPlane;

namespace Honua.Server.Hosting.ComposeExecutor;

internal enum ComposeExecutorSwitch
{
    NotRequested = 0,

    // The socket server does not build the web host.
    Requested = 1,

    Invalid = 2
}

// Migrate-only wins when both switches are set, because that path returns first.
internal static class ComposeExecutorMode
{
    internal const string SwitchKey = "HONUA_COMPOSE_EXECUTOR";

    internal static ComposeExecutorSwitch Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[SwitchKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ComposeExecutorSwitch.NotRequested;
        }

        return raw.Trim() switch
        {
            var value when bool.TryParse(value, out var enabled) =>
                enabled ? ComposeExecutorSwitch.Requested : ComposeExecutorSwitch.NotRequested,
            "1" => ComposeExecutorSwitch.Requested,
            "0" => ComposeExecutorSwitch.NotRequested,
            _ => ComposeExecutorSwitch.Invalid
        };
    }
}

internal static class ComposeExecutorCommand
{
    private const int MaxConcurrentConnections = 8;
    private static readonly TimeSpan DefaultConnectionIoTimeout = TimeSpan.FromSeconds(5);

    internal static async Task<int> RunFromEntryPointAsync(IConfiguration configuration)
    {
        var mode = ComposeExecutorMode.Resolve(configuration);
        if (mode == ComposeExecutorSwitch.Invalid)
        {
            WriteFailure(ComposeExecutorCodes.ConfigUnsupported, "HONUA_COMPOSE_EXECUTOR is neither true nor false.");
            return 2;
        }

        var options = new ComposeExecutorOptions();
        configuration.GetSection(ComposeExecutorOptions.SectionName).Bind(options);
        var problem = options.ValidateForCommand();
        if (problem is { } invalid)
        {
            WriteFailure(invalid.Code, invalid.Message);
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
        try
        {
            return await ServeAsync(options, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

    internal static Task<int> ServeAsync(ComposeExecutorOptions options, CancellationToken cancellationToken)
        => ServeAsync(options, ioTimeout: null, cancellationToken);

    internal static async Task<int> ServeAsync(
        ComposeExecutorOptions options,
        TimeSpan? ioTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var controller = new ComposeProjectController(options, new DockerComposeProcess());
        var effectiveIoTimeout = ioTimeout ?? DefaultConnectionIoTimeout;
        var socketPath = options.SocketPath;
        var directory = Path.GetDirectoryName(socketPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            WriteFailure(ComposeExecutorCodes.ExecutorUnconfigured, "The executor socket path has no directory.");
            return 2;
        }

        Directory.CreateDirectory(directory);
        if (Directory.Exists(socketPath))
        {
            WriteFailure(ComposeExecutorCodes.ExecutorUnconfigured, "The executor socket path is a directory.");
            return 1;
        }

        if (File.Exists(socketPath))
        {
            File.Delete(socketPath);
        }

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (!BindRestrictedSocket(listener, socketPath))
        {
            return 1;
        }

        using var concurrencyGate = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);
        var activeConnections = new ConcurrentDictionary<long, Task>();
        long nextConnectionId = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Socket accepted;
                try
                {
                    await concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        accepted = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        concurrencyGate.Release();
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Dispatch each connection concurrently so a stalled or slow client cannot
                // deadlock the accept loop for healthy callers. Register the tracking entry
                // before Task.Run so fast disconnects can never race with TryRemove.
                var connectionId = Interlocked.Increment(ref nextConnectionId);
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeConnections[connectionId] = completed.Task;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleAsync(controller, accepted, effectiveIoTimeout, cancellationToken).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // Disconnected client must not stop the listener.
                    }
                    catch (SocketException)
                    {
                        // Reset socket must not stop the listener.
                    }
                    catch (OperationCanceledException)
                    {
                        // Client timed out or server is shutting down.
                    }
                    finally
                    {
                        concurrencyGate.Release();
                        activeConnections.TryRemove(connectionId, out _);
                        completed.TrySetResult();
                    }
                }, CancellationToken.None);
            }
        }
        finally
        {
            if (!activeConnections.IsEmpty)
            {
                try
                {
                    await Task.WhenAll(activeConnections.Values).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Proceed with socket cleanup on shutdown timeout.
                }
                catch (OperationCanceledException)
                {
                    // Shutdown already canceled in-flight connections.
                }
            }

            try
            {
                if (File.Exists(socketPath))
                {
                    File.Delete(socketPath);
                }
            }
            catch (IOException)
            {
                // The process is exiting. A leftover socket is removed on the next start.
            }
        }

        return 0;
    }

    private static async Task HandleAsync(
        ComposeProjectController controller,
        Socket accepted,
        TimeSpan ioTimeout,
        CancellationToken cancellationToken)
    {
        using (accepted)
        {
            await using var stream = new NetworkStream(accepted, ownsSocket: false);
            string? line;
            using (var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readTimeoutCts.CancelAfter(ioTimeout);
                line = await ReadLineAsync(stream, readTimeoutCts.Token).ConfigureAwait(false);
            }

            ComposeExecutorResponse response;
            if (line == null)
            {
                response = ComposeExecutorProtocol.Refuse(null, ComposeExecutorCodes.ScopeViolation, "The executor request is too long.");
            }
            else if (!ComposeExecutorProtocol.TryReadRequest(line, out var request, out var failure) || request == null)
            {
                response = failure ?? ComposeExecutorProtocol.Refuse(null, ComposeExecutorCodes.ConfigUnsupported, "The executor request was refused.");
            }
            else
            {
                try
                {
                    response = await controller.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    response = ComposeExecutorProtocol.Refuse(
                        request.RequestId,
                        ComposeExecutorCodes.ReadbackIncomplete,
                        "The executor request failed before readback completed.");
                }
            }

            var payload = Encoding.UTF8.GetBytes(ComposeExecutorProtocol.Serialize(response) + "\n");
            using var writeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeTimeoutCts.CancelAfter(ioTimeout);
            await stream.WriteAsync(payload, writeTimeoutCts.Token).ConfigureAwait(false);
        }
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        while (buffer.Length <= ComposeExecutorProtocol.MaxRequestBytes)
        {
            var read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (one[0] == (byte)'\n')
            {
                return Encoding.UTF8.GetString(buffer.ToArray());
            }

            if (buffer.Length == ComposeExecutorProtocol.MaxRequestBytes)
            {
                return null;
            }

            buffer.WriteByte(one[0]);
        }

        return null;
    }

    private static bool BindRestrictedSocket(Socket listener, string socketPath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            WriteFailure(ComposeExecutorCodes.ExecutorUnconfigured, "The executor socket requires a Unix host.");
            return false;
        }

        var directory = Path.GetDirectoryName(socketPath)!;
        var stagedDir = Path.Join(directory, ".ce" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            BindStagedUnixSocket(listener, stagedDir, socketPath);
            return true;
        }
        catch (SocketException)
        {
            WriteFailure(ComposeExecutorCodes.ExecutorUnconfigured, "The executor socket could not be bound.");
            return false;
        }
        finally
        {
            CleanupStagingDirectory(stagedDir);
        }
    }

    private static void BindStagedUnixSocket(Socket listener, string stagedDir, string socketPath)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var stagedSocket = Path.Join(stagedDir, "s");
        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode socketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        Directory.CreateDirectory(stagedDir);
        File.SetUnixFileMode(stagedDir, dirMode);
        listener.Bind(new UnixDomainSocketEndPoint(stagedSocket));
        File.SetUnixFileMode(stagedSocket, socketMode);
        File.Move(stagedSocket, socketPath, overwrite: true);
        listener.Listen(8);
    }

    private static void CleanupStagingDirectory(string stagedDir)
    {
        try
        {
            if (Directory.Exists(stagedDir))
            {
                Directory.Delete(stagedDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the private staging directory.
        }
    }

    private static void WriteFailure(string code, string message)
    {
        var response = ComposeExecutorProtocol.Refuse(null, code, message);
        Console.Out.WriteLine(ComposeExecutorProtocol.Serialize(response));
    }
}
