// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    private static readonly AuthorizationOperation[] _submissionOperations =
        [AuthorizationOperation.Insert, AuthorizationOperation.Update, AuthorizationOperation.Delete];

    // The body names the version and the operation, so until it is read a caller is refused only when no
    // released version of the form accepts any operation from them.
    private async Task<IResult?> FindRefusalBeforeReadingAsync(HttpContext context, string formId)
    {
        var current = await _store.GetCurrentVersionAsync(formId, FormPackageStatus.Published, context.RequestAborted)
            .ConfigureAwait(false);
        if (current is null)
        {
            return FormNotFound(context, formId);
        }

        if (await FindTargetRefusalAsync(context, current).ConfigureAwait(false) is not { } refusal)
        {
            return null;
        }

        // An earlier released version can write to another layer.
        foreach (var version in await _store.ListVersionsAsync(formId, context.RequestAborted).ConfigureAwait(false))
        {
            if (version.Version != current.Version && IsReleased(version)
                && await FindTargetRefusalAsync(context, version).ConfigureAwait(false) is null)
            {
                return null;
            }
        }

        if (refusal.Reason == RefusalReason.AccessDenied)
        {
            await RecordDeniedSubmissionAsync(context, current).ConfigureAwait(false);
        }

        return refusal.Result;
    }

    private enum RefusalReason
    {
        TargetNotFound,

        AccessDenied,
    }

    private sealed record TargetRefusal(IResult Result, RefusalReason Reason);

    private async Task<TargetRefusal?> FindTargetRefusalAsync(HttpContext context, FormPackageVersion version)
    {
        var target = await _targetMetadataResolver.ResolveAsync(version.Package.Target, context.RequestAborted)
            .ConfigureAwait(false);
        if (!IsVisibleTarget(context, target))
        {
            return new TargetRefusal(TargetNotFound(context), RefusalReason.TargetNotFound);
        }

        TargetRefusal? refusal = null;
        foreach (var operation in _submissionOperations)
        {
            var denied = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context, target.Resource!, target.Service, operation, context.RequestAborted).ConfigureAwait(false);
            if (denied is null)
            {
                return null;
            }

            refusal ??= new TargetRefusal(denied, RefusalReason.AccessDenied);
        }

        return refusal;
    }

    private static bool IsReleased(FormPackageVersion version)
        => string.Equals(version.Status, FormPackageStatus.Published, StringComparison.OrdinalIgnoreCase);

    private static bool IsVisibleTarget(HttpContext context, FormTargetMetadataResolution target)
        => target is { Service: not null, Publication: not null, Resource: not null, StorageLayerId: not null }
           && TenantScopeHelpers.IsTenantVisible(context, target.Publication, target.Resource, target.Service);

    private static IResult FormNotFound(HttpContext context, string formId)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context, StatusCodes.Status404NotFound, $"Published form package '{formId}' was not found.");

    private static IResult TargetNotFound(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context, StatusCodes.Status404NotFound, "Target service or layer for the form package was not found.");

    private async Task RecordDeniedSubmissionAsync(HttpContext context, FormPackageVersion version)
        => await RecordAuditAsync(
            context,
            "forms.submission.create",
            version.FormId,
            AuditOutcome.Denied,
            $"{{\"version\":{version.Version}}}",
            context.RequestAborted).ConfigureAwait(false);
}
