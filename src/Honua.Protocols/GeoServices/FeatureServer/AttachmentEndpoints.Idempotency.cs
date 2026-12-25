// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Infrastructure.Security;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class AttachmentEndpoints
{
    private static async Task<IResult?> ExecuteAddAttachmentAsync(
        AddAttachmentCall call,
        CancellationToken cancellationToken)
    {
        if (!HttpWriteIdempotency.HasHeader(call.Context))
        {
            return await AttachmentHandler.AddAttachmentAsync(
                call.Context, call.LayerId, call.FeatureId, call.File, call.Keywords,
                call.AttachmentStore, call.Limits, call.SecurityOptions, call.Logger,
                cancellationToken, call.StorageFeatureId).ConfigureAwait(false);
        }

        var metadata = HttpWriteIdempotency.BuildUploadMetadata(new AttachmentUploadMetadata
        {
            LayerId = call.LayerId,
            FeatureId = call.FeatureId,
            File = call.File,
            Keywords = call.Keywords,
        });
        var write = new HttpIdempotentWrite(
            $"gsr:attachments:add:{call.LayerId.ToString(CultureInfo.InvariantCulture)}:{call.FeatureId.ToString(CultureInfo.InvariantCulture)}",
            ct => HttpWriteIdempotency.HashUploadAsync(metadata, call.File, ct),
            async ct =>
            {
                var result = await AttachmentHandler.AddAttachmentAsync(
                    call.Context, call.LayerId, call.FeatureId, call.File, call.Keywords,
                    call.AttachmentStore, call.Limits, call.SecurityOptions, call.Logger,
                    ct, call.StorageFeatureId).ConfigureAwait(false);
                await result.ExecuteAsync(call.Context).ConfigureAwait(false);
            });
        await HttpWriteIdempotency.RunAsync(call.Context, write, cancellationToken).ConfigureAwait(false);
        return null;
    }

    private sealed class AddAttachmentCall
    {
        public required HttpContext Context { get; init; }
        public required int LayerId { get; init; }
        public required long FeatureId { get; init; }
        public required IFormFile File { get; init; }
        public string? Keywords { get; init; }
        public required IAttachmentStore AttachmentStore { get; init; }
        public required AttachmentLimits Limits { get; init; }
        public required FileUploadSecurityOptions SecurityOptions { get; init; }
        public required ILogger<AttachmentOperations> Logger { get; init; }
        public long? StorageFeatureId { get; init; }
    }
}
