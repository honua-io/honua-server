// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Spec.Abstractions;
using Honua.Core.Features.Spec.Domain;
using Honua.Core.Features.Spec.Operators;

namespace Honua.Core.Features.Spec.Validation;

internal sealed class ReferenceResolver
{
    private readonly SpecDocument _document;
    private readonly ISpecCatalogSnapshot _catalog;
    private readonly IOperatorCatalog _operators;
    private readonly Dictionary<string, (TypeRef Type, SourceSpan Span)> _locals = new(StringComparer.Ordinal);
    private readonly List<SpecDiagnostic> _diagnostics = [];
    private bool _catalogWarned;

    public ReferenceResolver(SpecDocument document, ISpecCatalogSnapshot catalog, IOperatorCatalog operators)
    {
        _document = document;
        _catalog = catalog;
        _operators = operators;
    }

    public IReadOnlyList<SpecDiagnostic> Diagnostics => _diagnostics;

    public IReadOnlyDictionary<string, TypeRef> Locals =>
        _locals.ToDictionary(kv => kv.Key, kv => kv.Value.Type, StringComparer.Ordinal);

    public void Resolve()
    {
        _diagnostics.Clear();
        _locals.Clear();
        _catalogWarned = false;

        RegisterSources();
        RegisterComputeSteps();
        RegisterOutputs();
        ValidateScopeReferences();
        ValidateComputeReferences();
        ValidateMapReferences();
        ValidateOutputReferences();
    }

    private void RegisterSources()
    {
        foreach (var source in _document.Sources)
        {
            if (_locals.ContainsKey(source.Id))
            {
                _diagnostics.Add(SpecDiagnostic.Error(
                    SpecDiagnosticCode.DuplicateIdentifier,
                    $"Duplicate source id '{source.Id}'.",
                    source.Span));
                continue;
            }

            _locals[source.Id] = (ResolveSource(source), source.Span);
        }
    }

    private void RegisterComputeSteps()
    {
        var computeById = new Dictionary<string, ComputeStep>(StringComparer.Ordinal);
        foreach (var step in _document.Compute)
        {
            computeById.TryAdd(step.Id, step);
        }

        var stepTypes = new Dictionary<string, TypeRef>(StringComparer.Ordinal);

        foreach (var step in _document.Compute)
        {
            if (_locals.ContainsKey(step.Id))
            {
                _diagnostics.Add(SpecDiagnostic.Error(
                    SpecDiagnosticCode.DuplicateIdentifier,
                    $"Duplicate compute id '{step.Id}' — shadows an earlier source or compute id.",
                    step.Span));
                continue;
            }

            _locals[step.Id] = (ResolveStepType(step, computeById, stepTypes), step.Span);
        }
    }

    private TypeRef ResolveStepType(
        ComputeStep step,
        IReadOnlyDictionary<string, ComputeStep> computeById,
        Dictionary<string, TypeRef> stepTypes)
    {
        var forwardingSteps = new HashSet<string>(StringComparer.Ordinal);
        var type = TypeRef.Intrinsic(SpecTypeKind.Unknown);
        ComputeStep? current = step;
        while (current is not null && forwardingSteps.Add(current.Id))
        {
            if (FindSettledType(current, stepTypes) is { } settled)
            {
                type = settled;
                break;
            }

            current = FindForwardedInput(current) is { } input ? computeById.GetValueOrDefault(input.Root) : null;
        }

        foreach (var id in forwardingSteps)
        {
            stepTypes[id] = type;
        }

        return type;
    }

    // Null while the type still depends on another compute step.
    private TypeRef? FindSettledType(ComputeStep step, Dictionary<string, TypeRef> stepTypes)
    {
        if (stepTypes.TryGetValue(step.Id, out var known))
        {
            return known;
        }

        var signature = _operators.Lookup(step.OperatorName);
        if (signature is null)
        {
            return TypeRef.Intrinsic(SpecTypeKind.Unknown);
        }

        if (signature.Output.Kind != SpecTypeKind.Unknown)
        {
            return signature.Output;
        }

        return FindForwardedInput(step) is { } input && _locals.TryGetValue(input.Root, out var local)
            ? local.Type
            : null;
    }

    private static ReferenceNode? FindForwardedInput(ComputeStep step)
        => step.Inputs?.Fields
            .Where(static field => string.Equals(field.Key, "input", StringComparison.Ordinal))
            .Select(static field => field.Value)
            .OfType<ReferenceNode>()
            .LastOrDefault();

    private void RegisterOutputs()
    {
        foreach (var output in _document.Outputs)
        {
            if (_locals.ContainsKey(output.Id))
            {
                _diagnostics.Add(SpecDiagnostic.Error(
                    SpecDiagnosticCode.DuplicateIdentifier,
                    $"Duplicate output id '{output.Id}' — shadows an earlier source, compute, or output id.",
                    output.Span));
                continue;
            }

            _locals[output.Id] = (TypeRef.Intrinsic(SpecTypeKind.Unknown), output.Span);
        }
    }

    private void ValidateScopeReferences()
    {
        foreach (var scope in _document.Scopes)
        {
            ValidateReference(scope.Target, scope.Span);
            if (scope.Where is not null)
            {
                ValidateReferencesInExpression(scope.Where);
            }
        }
    }

    private void ValidateComputeReferences()
    {
        foreach (var step in _document.Compute)
        {
            if (step.Inputs is not null)
            {
                ValidateReferencesInExpression(step.Inputs);
            }

            if (step.Parameters is not null)
            {
                ValidateReferencesInExpression(step.Parameters);
            }
        }
    }

    private void ValidateMapReferences()
    {
        if (_document.Map is null)
        {
            return;
        }

        if (_document.Map.Layers is not null)
        {
            ValidateReferencesInExpression(_document.Map.Layers);
        }

        if (_document.Map.Viewport is not null)
        {
            ValidateReferencesInExpression(_document.Map.Viewport);
        }

        if (_document.Map.Legend is not null)
        {
            ValidateReferencesInExpression(_document.Map.Legend);
        }
    }

    private void ValidateOutputReferences()
    {
        foreach (var output in _document.Outputs)
        {
            ValidateReferencesInExpression(output.Expression);
        }
    }

    private TypeRef ResolveSource(SourceBinding source)
    {
        var resolved = _catalog.ResolveSource(source);
        if (resolved is null)
        {
            if (ReferenceEquals(_catalog, StaticSpecCatalogSnapshot.Empty) && !_catalogWarned)
            {
                _diagnostics.Add(SpecDiagnostic.Warning(
                    SpecDiagnosticCode.CatalogUnavailable,
                    "Catalog snapshot is empty; external '@' references will be validated structurally only.",
                    source.Span));
                _catalogWarned = true;
            }

            resolved = InferStructuralType(source);
        }

        return resolved;
    }

    private static TypeRef InferStructuralType(SourceBinding source)
    {
        var typeField = source.Properties.Fields.FirstOrDefault(
            field => field.Key == "type" && field.Value is LiteralNode { Kind: SpecTypeKind.String });

        if (typeField?.Value is LiteralNode literal)
        {
            return literal.String switch
            {
                "raster" or "cog" => TypeRef.Intrinsic(SpecTypeKind.Raster),
                "layer" or "service" or "stac" or "parquet" => TypeRef.Intrinsic(SpecTypeKind.Dataset),
                _ => TypeRef.Intrinsic(SpecTypeKind.Dataset)
            };
        }

        return TypeRef.Intrinsic(SpecTypeKind.Dataset);
    }

    private void ValidateReferencesInExpression(SpecExpression expression)
    {
        switch (expression)
        {
            case ReferenceNode reference:
                ValidateReference(reference, reference.Span);
                break;

            case ArrayLiteral array:
                foreach (var item in array.Items)
                {
                    ValidateReferencesInExpression(item);
                }

                break;

            case ObjectExpression obj:
                foreach (var field in obj.Fields)
                {
                    ValidateReferencesInExpression(field.Value);
                }

                break;

            default:
                break;
        }
    }

    private void ValidateReference(ReferenceNode reference, SourceSpan fallback)
    {
        if (_locals.ContainsKey(reference.Root))
        {
            return;
        }

        _diagnostics.Add(SpecDiagnostic.Error(
            SpecDiagnosticCode.UnknownReference,
            $"Reference '{reference.Canonical}' does not match any declared source, compute, or output.",
            reference.Span.HasLocation ? reference.Span : fallback));
    }
}
