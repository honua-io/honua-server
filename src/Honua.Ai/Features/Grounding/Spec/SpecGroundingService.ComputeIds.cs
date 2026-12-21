// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Spec.Domain;

namespace Honua.Ai.Grounding.Spec;

internal sealed partial class SpecGroundingService
{
    private ClausePlanResult PlanCompute(SpecDocument document, string? explicitComputeId, AddComputeMutation step)
    {
        if (explicitComputeId is null)
        {
            return ClausePlanResult.FromMutation(WithFreeComputeId(document, step));
        }

        var namedStep = step with { ComputeId = explicitComputeId };
        var existing = document.Compute.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, explicitComputeId, StringComparison.Ordinal));
        if (existing is not null && !IsSameComputeStep(document, existing, namedStep))
        {
            return ClausePlanResult.Error(
                SpecGroundingErrorKind.InvalidMutation,
                $"Compute '{explicitComputeId}' already exists with different settings.");
        }

        return ClausePlanResult.FromMutation(namedStep);
    }

    // Reuses the generated id when an identical step already has it; otherwise takes the next free suffix.
    private AddComputeMutation WithFreeComputeId(SpecDocument document, AddComputeMutation step)
    {
        var candidate = step;
        for (var suffix = 2; HasLocal(document, candidate.ComputeId); suffix++)
        {
            var existing = document.Compute.FirstOrDefault(other =>
                string.Equals(other.Id, candidate.ComputeId, StringComparison.Ordinal));
            if (existing is not null && IsSameComputeStep(document, existing, candidate))
            {
                return candidate;
            }

            candidate = step with { ComputeId = $"{step.ComputeId}_{suffix}" };
        }

        return candidate;
    }

    private bool IsSameComputeStep(SpecDocument document, ComputeStep existing, AddComputeMutation step)
    {
        var withoutCompute = document with { Compute = [] };
        return string.Equals(
            _canonicalizer.ToJson(withoutCompute with { Compute = [existing] }),
            _canonicalizer.ToJson(_applier.Apply(withoutCompute, [step])),
            StringComparison.Ordinal);
    }
}
