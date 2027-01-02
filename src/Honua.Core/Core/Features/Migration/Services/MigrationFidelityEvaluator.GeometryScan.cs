// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public static partial class MigrationFidelityEvaluator
{
    private static void CollectCappedGeometryScans(
        MigrationFidelityEvaluationInput input,
        string subject,
        List<MigrationFidelityDifference> differences)
    {
        var artifact = input.DataReconciliation;
        if (artifact is null)
        {
            return;
        }

        foreach (var layer in artifact.Layers)
        {
            if (!layer.Geometry.ScanCapped)
            {
                continue;
            }

            var differenceSubject = artifact.Layers.Length == 1 ? subject : layer.SourceLayerId;
            var summary = string.IsNullOrWhiteSpace(layer.Geometry.Reason)
                ? $"Target geometry comparison stopped after inspecting {Format(layer.Geometry.Sampled)} feature(s); remaining features were not verified."
                : layer.Geometry.Reason;
            differences.Add(new MigrationFidelityDifference
            {
                Code = MigrationFidelityDifferenceCodes.GeometryScanCapped,
                Severity = MigrationFidelityDifferenceSeverities.Unverified,
                Subject = differenceSubject,
                Expected = "every imported feature geometry verified against the source census",
                Actual = $"{Format(layer.Geometry.Sampled)} feature(s) inspected before scan page cap",
                Summary = summary
            });
        }
    }
}
