// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
        foreach (var item in expired)
        {
            if (await storage.DeleteAsync(item.BlobKey, cancellationToken).ConfigureAwait(false))
            {
                await operations.MarkCleaned(item.Id, cancellationToken).ConfigureAwait(false);
                removed++;
            }
            else if (!await storage.ExistsAsync(item.BlobKey, cancellationToken).ConfigureAwait(false))
            {
                await operations.MarkCleaned(item.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        return removed;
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
                await scope.ServiceProvider.GetRequiredService<WorkTaskAttachmentCleanup>().RunAsync(stoppingToken).ConfigureAwait(false);
                if (scope.ServiceProvider.GetService<WorkTaskRequestPhotoCleanup>() is { } requestPhotos)
                {
                    await requestPhotos.RunAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { CleanupFailed(logger, exception); }
        }
    }

    [LoggerMessage(EventId = 118460, Level = LogLevel.Warning, Message = "Task attachment cleanup failed; expired uploads remain scheduled for retry.")]
    private static partial void CleanupFailed(ILogger logger, Exception exception);
}
