// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using NUnit.Framework;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

internal static class KnownBitsTargetTests
{
    [Test]
    public static void KnownBitsPreservesFullWidthLongConstants()
    {
        TargetCompilerTestSupport.WithCompiler(compiler => {
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var value = compiler.gtNewLconNode(long.MinValue);
            value._vnPair.SetBoth(store.VNForLongCon(long.MinValue));

            var isInRange = new KnownBitsAnalysis(compiler)
                .IsInRange(value, long.MinValue, long.MinValue, null);

            Assert.That(isInRange, Is.True);
        });
    }
}
