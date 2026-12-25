// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Infrastructure.Helpers;
using Honua.Server.Features.Identity.Saml;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Identity;

public sealed class ExclusiveCanonicalizerTests
{
    [UnitTheory]
    [InlineData(1, 10)]
    [InlineData(1, 1_000)]
    [InlineData(20, 10)]
    public void Canonicalize_ManyNamespacedAttributes_AllocatesInProportionToTheText(int elements, int namespaceLength)
    {
        var names = string.Join(' ', Enumerable.Range(0, 1_000).Select(index => $"p:zz{index}=''"));
        var element = SecureXmlDocumentParser.Parse(
            $"<r xmlns:p='{new string('n', namespaceLength)}'>{string.Concat(Enumerable.Repeat($"<e {names}/>", elements))}</r>").Root!;
        ExclusiveCanonicalizer.Canonicalize(element, []);
        var before = GC.GetAllocatedBytesForCurrentThread();

        ExclusiveCanonicalizer.Canonicalize(element, []);

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2_000_000L * elements);
    }

    [UnitTest]
    public void Canonicalize_PrefixDeclaredAgain_WritesTheNearestDeclaration()
    {
        var root = SecureXmlDocumentParser.Parse(
            "<a:r xmlns:a='urn:one' xmlns:b='urn:one'><a:c xmlns:a='urn:two' b:y='1' a:x='2'/></a:r>").Root!;

        var text = Encoding.UTF8.GetString(ExclusiveCanonicalizer.Canonicalize(root, []));

        Assert.Equal(
            "<a:r xmlns:a=\"urn:one\"><a:c xmlns:a=\"urn:two\" xmlns:b=\"urn:one\" b:y=\"1\" a:x=\"2\"></a:c></a:r>", text);
    }
}
