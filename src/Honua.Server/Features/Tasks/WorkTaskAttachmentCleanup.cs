// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.ExceptionServices;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Features.Tasks;

internal readonly record struct ExpiredTaskBlob(Guid Id, string BlobKey);

internal static class TaskEvidenceCleanup
{
    public static async Task<int> RunAsync(
        ICloudFileStorage storage,
        (Func<CancellationToken, Task<ExpiredTaskBlob[]>> Schedule, Func<Guid, CancellationToken, Task> MarkCleaned) operations,
        CancellationToken cancellationToken)
    {
        var expired = await operations.Schedule(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        var failures = new List<Exception>();
        foreach (var item in expired)
        {
            try
            {
                removed += await CleanItemAsync(storage, (operations.MarkCleaned, item), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        return removed;
    }

    private static async Task<int> CleanItemAsync(
        ICloudFileStorage storage,
        (Func<Guid, CancellationToken, Task> MarkCleaned, ExpiredTaskBlob Item) target,
        CancellationToken cancellationToken)
    {
        if (await storage.DeleteAsync(target.Item.BlobKey, cancellationToken).ConfigureAwait(false))
        {
            await target.MarkCleaned(target.Item.Id, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        if (!await storage.ExistsAsync(target.Item.BlobKey, cancellationToken).ConfigureAwait(false))
        {
            await target.MarkCleaned(target.Item.Id, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }
}

internal sealed class WorkTaskAttachmentCleanup(IWorkTaskAttachmentStore attachments, ICloudFileStorage storage)
{
    public Task<int> RunAsync(CancellationToken cancellationToken)
        => TaskEvidenceCleanup.RunAsync(
            storage,
            (async ct => [.. (await attachments.ScheduleCleanupAsync(ct).ConfigureAwait(false))
                .Select(static item => new ExpiredTaskBlob(item.AttachmentId, item.BlobKey))],
             attachments.MarkCleanedAsync),
            cancellationToken);
}

internal sealed partial class WorkTaskAttachmentCleanupWorker(IServiceScopeFactory scopes, ILogger<WorkTaskAttachmentCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetService<IWorkTaskAttachmentStore>() is null)
                {
                    return;
                }

                await RunPassAsync(
                    () => scope.ServiceProvider.GetRequiredService<WorkTaskAttachmentCleanup>().RunAsync(stoppingToken),
                    stoppingToken).ConfigureAwait(false);
                if (scope.ServiceProvider.GetService<WorkTaskRequestPhotoCleanup>() is { } requestPhotos)
                {
                    await RunPassAsync(() => requestPhotos.RunAsync(stoppingToken), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task RunPassAsync(Func<Task> pass, CancellationToken stoppingToken)
    {
        try
        {
            await pass().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CleanupFailed(logger, exception);
        }
    }

    [LoggerMessage(EventId = 118460, Level = LogLevel.Warning, Message = "Task attachment cleanup failed; expired uploads remain scheduled for retry.")]
    private static partial void CleanupFailed(ILogger logger, Exception exception);
}
