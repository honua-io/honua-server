// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Abstractions;

// Marks a read or edit that is restricted by the published layer it is made for. The caller enters
// LayerDefinitionFilterScope before the call, or carries this attribute itself and passes the duty to its own caller.
// Analyzer HN0008 fails the build when neither is true.
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, Inherited = false)]
public sealed class RequiresPublishedLayerScopeAttribute : Attribute;
