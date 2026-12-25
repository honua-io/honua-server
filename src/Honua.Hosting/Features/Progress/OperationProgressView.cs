// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Authentication;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Progress;

internal static class OperationProgressView
{
    // Direct file links and quoted source values are part of a full administrator's view of a job.
    public static Task<TProgress> ForCallerAsync<TProgress>(
        HttpContext context, TProgress progress, CancellationToken cancellationToken)
        where TProgress : IOperationProgress
        => AdminDataReadAuthority.CoversEveryLayer(context)
            ? ProgressDownloadLinks.SignAsync(ProgressLinkSigner.From(context.RequestServices), progress, cancellationToken)
            : Task.FromResult((TProgress)WithoutDataContent(progress));

    private static IOperationProgress WithoutDataContent(IOperationProgress progress)
        => progress is ImportProgress import
            ? import.WithoutSourceValues()
            : ProgressDownloadLinks.WithoutDirectLinks(progress);
}
