// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Spec.Domain;
using Honua.Core.Features.Spec.Services;

namespace Honua.Core.Tests.Features.Spec;

public class SpecContentHashCalculatorTests
{
    private const string GrammarV1 = "grammar/1.0";
    private const string GrammarV2 = "grammar/2.0";
    private const string FamilyV1 = "family/1.0";
    private const string FamilyV2 = "family/2.0";

    [Trait("Tier", "Fast")]
    [Fact]
    public void SameInputs_ProduceSameHash()
    {
        var node = new CanonicalSpecNode
        {
            Id = "n1",
            Kind = SpecResourceKind.Compute,
            Op = "compute.buffer",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["distance"] = "100" }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, new Dictionary<string, string>());

        Assert.Equal(hashA, hashB);
        Assert.Matches("^[0-9a-f]{64}$", hashA);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void DifferentGrammarVersion_ProducesDifferentHash()
    {
        var node = MakeComputeNode("n1");

        var hashV1 = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, new Dictionary<string, string>());
        var hashV2 = SpecContentHashCalculator.Compute(GrammarV2, FamilyV1, node, new Dictionary<string, string>());

        Assert.NotEqual(hashV1, hashV2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void DifferentProcessFamilyVersion_ProducesDifferentHash()
    {
        var node = MakeComputeNode("n1");

        var hashV1 = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, new Dictionary<string, string>());
        var hashV2 = SpecContentHashCalculator.Compute(GrammarV1, FamilyV2, node, new Dictionary<string, string>());

        Assert.NotEqual(hashV1, hashV2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void DifferentCanonicalFragment_ProducesDifferentHash()
    {
        var nodeA = MakeComputeNode("n1") with { CanonicalFragment = "{\"op\":\"buffer\",\"distance\":100}" };
        var nodeB = MakeComputeNode("n1") with { CanonicalFragment = "{\"op\":\"buffer\",\"distance\":250}" };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void DifferentParameters_ProducesDifferentHash()
    {
        var nodeA = MakeComputeNode("n1") with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["distance"] = "100" }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["distance"] = "250" }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParameterOrder_DoesNotAffectHash()
    {
        var nodeA = MakeComputeNode("n1") with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a"] = "1",
                ["b"] = "2",
                ["c"] = "3"
            }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["c"] = "3",
                ["a"] = "1",
                ["b"] = "2"
            }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.Equal(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void InputHashOrder_DoesNotAffectHash()
    {
        var node = MakeComputeNode("n1");

        var inputsA = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["leftInput"] = "aaa111",
            ["rightInput"] = "bbb222"
        };
        var inputsB = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rightInput"] = "bbb222",
            ["leftInput"] = "aaa111"
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, inputsA);
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, inputsB);

        Assert.Equal(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void DifferentInputHashes_ProduceDifferentHash()
    {
        var node = MakeComputeNode("n1");

        var inputsA = new Dictionary<string, string>(StringComparer.Ordinal) { ["left"] = "aaa111" };
        var inputsB = new Dictionary<string, string>(StringComparer.Ordinal) { ["left"] = "ccc333" };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, inputsA);
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, node, inputsB);

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SourcePinChange_WithoutCanonicalFragment_ProducesDifferentHash()
    {
        var nodeA = MakeComputeNode("n1") with
        {
            SourcePins = new Dictionary<string, string>(StringComparer.Ordinal) { ["roads"] = "v1" }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            SourcePins = new Dictionary<string, string>(StringComparer.Ordinal) { ["roads"] = "v2" }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ScalarInputChange_WithoutCanonicalFragment_ProducesDifferentHash()
    {
        // Scalar inputs are not @-references, so SpecDagResolver never promotes
        // them to dependency hashes. The fallback hash must include the literal
        // value under its input key so that changing the scalar alone produces
        // a different cache identity.
        var nodeA = MakeComputeNode("n1") with
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["distance"] = "100" }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["distance"] = "250" }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SwappedInputBindings_WithoutCanonicalFragment_ProduceDifferentHash()
    {
        // SpecPlanner keys inputHashes by dependency node id, so {left:@a,
        // right:@b} and {left:@b, right:@a} would deliver the same {a,b} hash
        // set to the calculator. The fallback hash must key the input bindings
        // by parameter name to distinguish the two specs.
        var nodeA = MakeComputeNode("n1") with
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["left"] = "@a",
                ["right"] = "@b"
            }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["left"] = "@b",
                ["right"] = "@a"
            }
        };

        var inputHashes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["a"] = "aaa111",
            ["b"] = "bbb222"
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, inputHashes);
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, inputHashes);

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CanonicalFragment_SupersedesParametersAndSourcePins()
    {
        // Fragment is the canonical form; when it is present, the hash is
        // derived from it, and any local parameter/source-pin diffs stop
        // mattering. Upstream canonicalisation is responsible for encoding
        // parameter/source-pin differences INTO the fragment.
        var nodeA = MakeComputeNode("n1") with
        {
            CanonicalFragment = "{\"op\":\"buffer\",\"distance\":100}",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["extra"] = "X" }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            CanonicalFragment = "{\"op\":\"buffer\",\"distance\":100}",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["extra"] = "Y" }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.Equal(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParametersContainingDelimiters_DoNotCollide()
    {
        var nodeA = MakeComputeNode("n1") with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a"] = "1\x1Fb\x1E2"
            }
        };
        var nodeB = MakeComputeNode("n1") with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["a"] = "1",
                ["b"] = "2"
            }
        };

        var hashA = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeA, new Dictionary<string, string>());
        var hashB = SpecContentHashCalculator.Compute(GrammarV1, FamilyV1, nodeB, new Dictionary<string, string>());

        Assert.NotEqual(hashA, hashB);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void HashBytes_ReturnsLowercaseHex()
    {
        var bytes = "hello"u8;
        var hash = SpecContentHashCalculator.HashBytes(bytes);

        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        // SHA-256("hello") is a well-known value.
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", hash);
    }

    private static CanonicalSpecNode MakeComputeNode(string id) => new()
    {
        Id = id,
        Kind = SpecResourceKind.Compute,
        Op = "compute.buffer"
    };
}
