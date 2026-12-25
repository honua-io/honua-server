// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Admin.Jobs;

// The failure text and warnings of a job that imports a file quote values of the source.
internal static class ImportJobMessages
{
    public static ExecutionJobRecord ForCaller(ClaimsPrincipal caller, IServiceProvider services, ExecutionJobRecord job)
        => AdminDataReadAuthority.CoversEveryLayer(caller, services) ? job : WithoutSourceValues(job);

    public static ExecutionJobRecord WithoutSourceValues(ExecutionJobRecord job)
        => ImportsAFile(job)
            ? job with
            {
                ErrorMessage = ImportSourceValues.GenericFailure(job.ErrorMessage),
                Warnings = ImportSourceValues.CountOf(job.Warnings),
            }
            : job;

    public static bool ImportsAFile(ExecutionJobRecord job)
        => job.Spec.Kind == ExecutionJobKind.FileImport
            || (job.Spec.Kind == ExecutionJobKind.Geoprocessing
                && GeoprocessingDispatchHelper.ResolveProcessId(job.Spec.Parameters) == ImportDatasetJobExecutor.HandledProcessId);
}
