// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;

namespace Honua.Core.Features.Raster.Multidimensional.Services;

// The gdalmdiminfo pass used here reports structure and leaves extent, resolution, and axis bounds unset.
public static class GdalMultidimensionalMetadataMapper
{
    private const int MaxGroupDepth = 16;

    public static MultidimensionalCoverageMetadata Map(
        string gdalMdimInfoJson,
        MultidimensionalCoverageFormat format,
        IReadOnlyList<string> selectedVariables)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gdalMdimInfoJson);
        ArgumentNullException.ThrowIfNull(selectedVariables);

        using var document = ParseDocument(gdalMdimInfoJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException("gdalmdiminfo output is not a JSON object.");
        }

        var (rawConventions, cfVersion) = GdalMultidimensionalConventionExtractor.ValidateAndParseConventions(root);
        var state = new TraversalState(selectedVariables);
        TraverseGroup(root, new GroupCursor { Path = "/", Name = "/", Depth = 0 }, state);
        ValidateDiscoveredVariables(state, selectedVariables);

        return BuildMetadata(format, (rawConventions, cfVersion), state);
    }

    private static MultidimensionalCoverageMetadata BuildMetadata(
        MultidimensionalCoverageFormat format,
        (string? RawConventions, string? CfVersion) parsedConventions,
        TraversalState state)
    {
        var conventions = GdalMultidimensionalConventionExtractor.BuildConventions(
            new GdalMultidimensionalConventionExtractor.ConventionInputs
            {
                RawConventions = parsedConventions.RawConventions,
                CfVersion = parsedConventions.CfVersion,
                SrsElements = state.SrsElements,
                GridMappingName = state.GridMappingName,
                Dimensions = state.AllDimensions.Values,
                Omissions = state.Omissions,
            });

        return new MultidimensionalCoverageMetadata
        {
            Format = format,
            Srid = conventions.Crs?.Srid ?? 0,
            Extent = null,
            Resolution = (0d, 0d),
            Temporal = null,
            Vertical = null,
            Variables = state.Variables,
            Groups = state.Groups,
            Conventions = conventions,
            Omissions = state.Omissions.Count > 0 ? state.Omissions : null,
        };
    }

    private static JsonDocument ParseDocument(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException(
                "gdalmdiminfo output is not valid JSON.", ex);
        }
    }

    private static void ValidateDiscoveredVariables(
        TraversalState state,
        IReadOnlyList<string> selectedVariables)
    {
        if (state.Variables.Count > 0)
        {
            return;
        }

        if (state.RejectedUnsupportedDataTypes > 0 && selectedVariables.Count == 0)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException(
                MultidimensionalCoverageProblemCodes.UnsupportedDataType,
                "The source exposes only variables with unsupported multidimensional data types.");
        }

        if (state.SkippedScalarVariables > 0 && selectedVariables.Count == 0)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException(
                MultidimensionalCoverageProblemCodes.UnsupportedStructure,
                "The source exposes only scalar variables and no gridded multidimensional arrays.");
        }

        throw new MultidimensionalCoverageUnsupportedLayoutException(
            selectedVariables.Count > 0
                ? "None of the declared variables match a data variable in the source."
                : "The source exposes no multidimensional data variables.");
    }

    private static void TraverseGroup(JsonElement group, GroupCursor cursor, TraversalState state)
    {
        if (cursor.Depth > MaxGroupDepth)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException(
                MultidimensionalCoverageProblemCodes.UnsupportedStructure,
                $"Multidimensional group hierarchy exceeds maximum supported nesting depth of {MaxGroupDepth}.");
        }

        var localDimensions = ReadGroupDimensions(group, cursor.Path, state);
        var groupVariables = ReadGroupArrays(group, cursor.Path, state);
        var childPaths = CollectChildGroupPaths(group, cursor.Path);

        state.Groups.Add(new MultidimensionalCoverageGroup
        {
            Path = cursor.Path,
            Name = cursor.Name,
            ParentPath = cursor.ParentPath,
            Dimensions = localDimensions,
            Variables = groupVariables,
            ChildGroups = childPaths,
        });

        TraverseChildGroups(group, cursor, state);
    }

    private static void TraverseChildGroups(JsonElement group, GroupCursor cursor, TraversalState state)
    {
        if (!group.TryGetProperty("groups", out var subGroups) || subGroups.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var entry in subGroups.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var childPath = JoinGroupPath(cursor.Path, entry.Name);
            TraverseGroup(entry.Value, new GroupCursor { Path = childPath, Name = entry.Name, ParentPath = cursor.Path, Depth = cursor.Depth + 1 }, state);
        }
    }

    private static List<string> CollectChildGroupPaths(JsonElement group, string groupPath)
    {
        var paths = new List<string>();
        if (!group.TryGetProperty("groups", out var subGroups) || subGroups.ValueKind != JsonValueKind.Object)
        {
            return paths;
        }

        foreach (var entry in subGroups.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
        {
            if (entry.Value.ValueKind == JsonValueKind.Object)
            {
                paths.Add(JoinGroupPath(groupPath, entry.Name));
            }
        }

        return paths;
    }

    private static List<MultidimensionalCoverageDimension> ReadGroupDimensions(
        JsonElement group,
        string groupPath,
        TraversalState state)
    {
        var local = new List<MultidimensionalCoverageDimension>();
        if (!group.TryGetProperty("dimensions", out var dims) || dims.ValueKind != JsonValueKind.Array)
        {
            return local;
        }

        foreach (var dim in dims.EnumerateArray())
        {
            if (dim.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var info = ParseDimension(dim, groupPath);
            state.RegisterDimension(info);
            local.Add(new MultidimensionalCoverageDimension(info.Name, info.Size) { Axis = info.Axis });
        }

        return local;
    }

    private static GdalMultidimensionalConventionExtractor.DimensionMetadata ParseDimension(
        JsonElement dim,
        string groupPath)
    {
        var name = GetString(dim, "name") ?? string.Empty;
        var fullName = GetString(dim, "full_name") ?? JoinGroupPath(groupPath, name);
        var size = dim.TryGetProperty("size", out var sizeEl) && sizeEl.TryGetInt64(out var s) ? s : 0L;
        var axis = ClassifyAxis(dim);
        var unit = ReadIndexingVariableUnit(dim);
        var calendar = GdalMultidimensionalConventionExtractor.ReadIndexingAttribute(dim, "calendar");
        var positive = GdalMultidimensionalConventionExtractor.NormalizePositive(
            GdalMultidimensionalConventionExtractor.ReadIndexingAttribute(dim, "positive"),
            GetString(dim, "direction"));
        var standardName = GdalMultidimensionalConventionExtractor.ReadIndexingAttribute(dim, "standard_name");
        var indexingFullName = GdalMultidimensionalConventionExtractor.ReadIndexingFullName(dim);

        return new GdalMultidimensionalConventionExtractor.DimensionMetadata
        {
            Name = name,
            FullName = fullName,
            Size = size,
            Axis = axis,
            Unit = unit,
            Calendar = calendar,
            Positive = positive,
            StandardName = standardName,
            IndexingFullName = indexingFullName,
        };
    }

    private static List<string> ReadGroupArrays(JsonElement group, string groupPath, TraversalState state)
    {
        var groupVarNames = new List<string>();
        if (!group.TryGetProperty("arrays", out var arrays) || arrays.ValueKind != JsonValueKind.Object)
        {
            return groupVarNames;
        }

        var gridMappingVars = CollectGridMappingNames(arrays);
        foreach (var array in arrays.EnumerateObject())
        {
            if (array.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            TryInspectArray(array, new ArrayGroupContext(groupPath, gridMappingVars, groupVarNames), state);
        }

        return groupVarNames;
    }

    private static void TryInspectArray(
        JsonProperty array,
        ArrayGroupContext groupCtx,
        TraversalState state)
    {
        var element = array.Value;
        var name = array.Name;
        var fullName = GetString(element, "full_name") ?? JoinGroupPath(groupCtx.GroupPath, name);

        if (CaptureSrsAndGridMapping(array, groupCtx, state) || !ShouldIncludeArray(name, fullName, state))
        {
            return;
        }

        if (GdalMultidimensionalConventionExtractor.GetUnsupportedDataTypeName(element) is { } rawType)
        {
            HandleUnsupportedDataType(new UnsupportedVariableInfo { Name = name, FullName = fullName, RawType = rawType }, state);
            return;
        }

        var variable = ReadVariable(new VariableReadInput { Name = name, FullName = fullName, GroupPath = groupCtx.GroupPath, Element = element }, state);
        if (IsScalarAuxiliary(element, variable, state))
        {
            state.SkippedScalarVariables++;
            state.Omissions.Add(new MultidimensionalCoverageOmission
            {
                Code = "scalar_variable_omitted",
                Category = "variable",
                Target = $"variables.{fullName}",
                Reason = $"Scalar variable '{name}' has no gridded dimensions and was omitted.",
            });
            return;
        }

        state.Variables.Add(variable);
        groupCtx.GroupVariables.Add(name);
    }

    private static bool CaptureSrsAndGridMapping(
        JsonProperty array,
        ArrayGroupContext groupCtx,
        TraversalState state)
    {
        if (array.Value.TryGetProperty("srs", out var srs) && srs.ValueKind == JsonValueKind.Object)
        {
            state.SrsElements.Add(srs);
        }

        if (!groupCtx.GridMappingVars.Contains(array.Name))
        {
            return false;
        }

        state.GridMappingName ??= GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(
            array.Value, "grid_mapping_name");
        return true;
    }

    private static bool ShouldIncludeArray(string name, string fullName, TraversalState state)
    {
        if (state.SelectedVariables is null)
        {
            return !state.IsCoordinateVariable(fullName);
        }

        return state.SelectedVariables.Contains(name)
            || state.SelectedVariables.Contains(fullName)
            || state.SelectedVariables.Contains(fullName.TrimStart('/'));
    }

    private static void HandleUnsupportedDataType(UnsupportedVariableInfo info, TraversalState state)
    {
        state.RejectedUnsupportedDataTypes++;
        if (state.SelectedVariables is not null)
        {
            throw new MultidimensionalCoverageUnsupportedLayoutException(
                MultidimensionalCoverageProblemCodes.UnsupportedDataType,
                $"Variable '{info.Name}' declares unsupported multidimensional data type '{info.RawType}'.");
        }

        state.Omissions.Add(new MultidimensionalCoverageOmission
        {
            Code = "unsupported_variable_datatype",
            Category = "variable",
            Target = $"variables.{info.FullName}",
            Reason = $"Variable '{info.Name}' uses unsupported data type '{info.RawType}' and was omitted.",
        });
    }

    private static bool IsScalarAuxiliary(
        JsonElement element,
        MultidimensionalCoverageVariable variable,
        TraversalState state)
        => state.SelectedVariables is null
           && variable.Dimensions.Count == 0
           && element.TryGetProperty("dimensions", out var dims)
           && dims.ValueKind == JsonValueKind.Array
           && dims.GetArrayLength() == 0;

    private static HashSet<string> CollectGridMappingNames(JsonElement arrays)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var array in arrays.EnumerateObject())
        {
            if (array.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(array.Value, "grid_mapping") is { Length: > 0 } mapping)
            {
                names.Add(mapping.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
            }

            if (GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(array.Value, "grid_mapping_name") is { Length: > 0 })
            {
                names.Add(array.Name);
            }
        }

        return names;
    }

    private static MultidimensionalCoverageVariable ReadVariable(VariableReadInput input, TraversalState state)
    {
        var element = input.Element;
        var dataType = GetString(element, "datatype") ?? "Unknown";
        var variableDimensions = ReadVariableDimensions(element, state);
        var chunkLayout = ReadChunkLayout(element);
        var units = GetString(element, "unit")
            ?? GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(element, "units");
        var longName = GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(element, "long_name");
        var standardName = GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(element, "standard_name");

        var isPacked = IsPacked(element);
        double? noData = !isPacked && element.TryGetProperty("nodata_value", out var noDataEl) && noDataEl.ValueKind == JsonValueKind.Number
            ? noDataEl.GetDouble()
            : null;

        return new MultidimensionalCoverageVariable(
            input.Name,
            isPacked ? "Float64" : dataType,
            variableDimensions,
            chunkLayout,
            units,
            longName,
            standardName,
            noData)
        {
            GroupPath = input.GroupPath,
            FullName = input.FullName,
        };
    }

    private static List<MultidimensionalCoverageDimension> ReadVariableDimensions(JsonElement element, TraversalState state)
    {
        var variableDimensions = new List<MultidimensionalCoverageDimension>();
        if (!element.TryGetProperty("dimensions", out var dimRefs) || dimRefs.ValueKind != JsonValueKind.Array)
        {
            return variableDimensions;
        }

        var sizes = ReadInt64Array(element, "dimension_size");
        var index = 0;
        foreach (var dimRef in dimRefs.EnumerateArray())
        {
            var fullName = dimRef.ValueKind == JsonValueKind.String ? dimRef.GetString() ?? string.Empty : string.Empty;
            var size = index < sizes.Count ? sizes[index] : 0L;
            var found = state.AllDimensions.TryGetValue(fullName, out var info);
            var dimName = found ? info!.Name : ShortName(fullName);
            if (size == 0 && found)
            {
                size = info!.Size;
            }

            variableDimensions.Add(new MultidimensionalCoverageDimension(dimName, size)
            {
                Axis = found ? info!.Axis : MultidimensionalAxisKind.Unknown,
            });
            index++;
        }

        return variableDimensions;
    }

    // Packed variables are served as unpacked floating point, where the stored nodata sentinel has no meaning.
    private static bool IsPacked(JsonElement element)
        => HasFiniteNumber(element, "scale") || HasFiniteNumber(element, "offset") ||
           (element.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object &&
            (HasFiniteNumber(attributes, "scale_factor") || HasFiniteNumber(attributes, "add_offset")));

    private static bool HasFiniteNumber(JsonElement container, string propertyName)
        => container.TryGetProperty(propertyName, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetDouble(out var number)
           && double.IsFinite(number);

    private static MultidimensionalChunkLayout? ReadChunkLayout(JsonElement element)
    {
        if (!element.TryGetProperty("block_size", out var blockEl) || blockEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var chunkShape = blockEl.EnumerateArray()
            .Select(entry => entry.TryGetInt64(out var value) ? (long?)value : null)
            .Where(static value => value.HasValue)
            .Select(static value => value.GetValueOrDefault())
            .ToList();

        if (chunkShape.Count == 0)
        {
            return null;
        }

        var compression = "none";
        if (element.TryGetProperty("structural_info", out var structural)
            && structural.ValueKind == JsonValueKind.Object
            && GetString(structural, "COMPRESS") is { Length: > 0 } compress)
        {
            compression = compress.ToLowerInvariant();
        }

        return new MultidimensionalChunkLayout(chunkShape, compression, ShuffleFilter: false);
    }

    private static MultidimensionalAxisKind ClassifyAxis(JsonElement dimension)
    {
        var fromType = GetString(dimension, "type") switch
        {
            "HORIZONTAL_X" => MultidimensionalAxisKind.HorizontalX,
            "HORIZONTAL_Y" => MultidimensionalAxisKind.HorizontalY,
            "TEMPORAL" => MultidimensionalAxisKind.Temporal,
            "VERTICAL" => MultidimensionalAxisKind.Vertical,
            _ => MultidimensionalAxisKind.Unknown,
        };
        if (fromType != MultidimensionalAxisKind.Unknown)
        {
            return fromType;
        }

        return ClassifyCfAttribute(
            GdalMultidimensionalConventionExtractor.ReadIndexingAttribute(dimension, "axis"),
            GdalMultidimensionalConventionExtractor.ReadIndexingAttribute(dimension, "standard_name"));
    }

    private static MultidimensionalAxisKind ClassifyCfAttribute(string? axis, string? standardName)
    {
        if (string.Equals(axis, "X", StringComparison.OrdinalIgnoreCase) ||
            standardName is "longitude" or "projection_x_coordinate")
        {
            return MultidimensionalAxisKind.HorizontalX;
        }

        if (string.Equals(axis, "Y", StringComparison.OrdinalIgnoreCase) ||
            standardName is "latitude" or "projection_y_coordinate")
        {
            return MultidimensionalAxisKind.HorizontalY;
        }

        if (string.Equals(axis, "T", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(standardName, "time", StringComparison.Ordinal))
        {
            return MultidimensionalAxisKind.Temporal;
        }

        if (string.Equals(axis, "Z", StringComparison.OrdinalIgnoreCase) ||
            standardName is "altitude" or "depth" or "height" or "air_pressure")
        {
            return MultidimensionalAxisKind.Vertical;
        }

        return MultidimensionalAxisKind.Unknown;
    }

    private static string? ReadIndexingVariableUnit(JsonElement dimension)
    {
        if (!dimension.TryGetProperty("indexing_variable", out var indexing)
            || indexing.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var variable in indexing.EnumerateObject().Where(static v => v.Value.ValueKind == JsonValueKind.Object))
        {
            return GetString(variable.Value, "unit")
                ?? GdalMultidimensionalConventionExtractor.ReadAttributeIgnoreCase(variable.Value, "units");
        }

        return null;
    }

    private static List<long> ReadInt64Array(JsonElement element, string property)
    {
        var values = new List<long>();
        if (element.TryGetProperty(property, out var arrayEl) && arrayEl.ValueKind == JsonValueKind.Array)
        {
            values.AddRange(arrayEl.EnumerateArray()
                .Select(entry => entry.TryGetInt64(out var value) ? (long?)value : null)
                .Where(static value => value.HasValue)
                .Select(static value => value.GetValueOrDefault()));
        }

        return values;
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string JoinGroupPath(string parentPath, string childName)
    {
        var normalized = childName.Trim('/');
        if (normalized.Length == 0)
        {
            return parentPath;
        }

        return parentPath == "/" ? "/" + normalized : parentPath + "/" + normalized;
    }

    private static string ShortName(string fullName)
    {
        var slash = fullName.LastIndexOf('/');
        return slash >= 0 && slash < fullName.Length - 1 ? fullName[(slash + 1)..] : fullName;
    }

    private readonly record struct GroupCursor
    {
        public required string Path { get; init; }
        public required string Name { get; init; }
        public string? ParentPath { get; init; }
        public required int Depth { get; init; }
    }

    private readonly record struct UnsupportedVariableInfo
    {
        public required string Name { get; init; }
        public required string FullName { get; init; }
        public required string RawType { get; init; }
    }

    private readonly record struct ArrayGroupContext(
        string GroupPath,
        HashSet<string> GridMappingVars,
        List<string> GroupVariables);

    private readonly record struct VariableReadInput
    {
        public required string Name { get; init; }
        public required string FullName { get; init; }
        public required string GroupPath { get; init; }
        public required JsonElement Element { get; init; }
    }

    private sealed class TraversalState
    {
        private readonly HashSet<string> _coordinateFullNames = new(StringComparer.Ordinal);

        public TraversalState(IReadOnlyList<string> selectedVariables)
        {
            SelectedVariables = selectedVariables.Count > 0
                ? new HashSet<string>(selectedVariables, StringComparer.Ordinal)
                : null;
        }

        public HashSet<string>? SelectedVariables { get; }
        public Dictionary<string, GdalMultidimensionalConventionExtractor.DimensionMetadata> AllDimensions { get; } = new(StringComparer.Ordinal);
        public List<MultidimensionalCoverageVariable> Variables { get; } = [];
        public List<MultidimensionalCoverageGroup> Groups { get; } = [];
        public List<MultidimensionalCoverageOmission> Omissions { get; } = [];
        public List<JsonElement> SrsElements { get; } = [];
        public string? GridMappingName { get; set; }
        public int RejectedUnsupportedDataTypes { get; set; }
        public int SkippedScalarVariables { get; set; }

        public void RegisterDimension(GdalMultidimensionalConventionExtractor.DimensionMetadata info)
        {
            AllDimensions[info.FullName] = info;
            _coordinateFullNames.Add(info.FullName);
            if (!string.IsNullOrWhiteSpace(info.IndexingFullName))
            {
                _coordinateFullNames.Add(info.IndexingFullName);
            }
        }

        public bool IsCoordinateVariable(string fullName) => _coordinateFullNames.Contains(fullName);
    }
}
