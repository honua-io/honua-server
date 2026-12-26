// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Google.Protobuf.Reflection;
using Grpc.Core;
using Honua.Core.Configuration;
using Honua.Infrastructure.Grpc;
using Honua.Infrastructure.Validation;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

// Applies the edit limits while the edits are still bytes. The edits of all layers in a service call count together.
internal sealed class EditEntryCounter(GrpcMessageLimits limits) : GrpcEntryCounter(limits)
{
    private static readonly MessageDescriptor _serviceEdits = Proto.ApplyServiceEditsRequest.Descriptor;

    private readonly EditLimits _editLimits = limits.Edits;
    private EditCounts _edits;
    private int _layers;

    public override void CountEntry(FieldDescriptor? field)
    {
        base.CountEntry(field);
        if (field is not null)
        {
            CountEdits(field, count: 1);
        }
    }

    public override void CountPackedValues(PackedField packed)
    {
        if (IsEditList(packed.Field) && packed.Field.Name == "deletes")
        {
            CountEdits(packed.Field, packed.CountVarints());
        }
    }

    private void CountEdits(FieldDescriptor field, int count)
    {
        if (field.ContainingType == _serviceEdits && field.Name == "edits")
        {
            CountLayer();
            return;
        }

        if (!IsEditList(field))
        {
            return;
        }

        _edits = field.Name switch
        {
            "adds" => _edits with { Adds = _edits.Adds + count },
            "updates" => _edits with { Updates = _edits.Updates + count },
            "deletes" or "delete_global_ids" => _edits with { Deletes = _edits.Deletes + count },
            _ => _edits,
        };
        GrpcEditLimits.EnsureWithin(_edits, _editLimits);
    }

    // A layer entry carries at least one edit, so a request never needs more layers than edits.
    private void CountLayer()
    {
        if (++_layers > _editLimits.MaxEditsPerTransaction)
        {
            throw GrpcEditLimits.Refusal(
                new EditLimitViolation(EditLimitViolationKind.EditsPerRequest, _editLimits.MaxEditsPerTransaction));
        }
    }

    private static bool IsEditList(FieldDescriptor field)
        => field.ContainingType == Proto.ApplyEditsRequest.Descriptor
           || field.ContainingType == Proto.ServiceLayerEdits.Descriptor;
}
