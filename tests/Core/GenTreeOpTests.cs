// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using NUnit.Framework;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static class GenTreeOpTests
{
    [Test]
    public static void GetOp2IfPresentReturnsTheSecondOperandWhenPresent()
    {
        SsaLivenessTests.WithCompiler(2, compiler => {
            var op1 = compiler.gtNewIconNode(TYP_INT, 1);
            var op2 = compiler.gtNewIconNode(TYP_INT, 2);
            var binary = new GenTreeOp(GT_ADD, TYP_INT, op1, op2);
            var unary = new GenTreeUnOp(GT_NEG, TYP_INT, op1);

            Assert.That(binary.GetOp2IfPresent(), Is.SameAs(op2));
            Assert.That(unary.GetOp2IfPresent(), Is.Null);
        });
    }

    [Test]
    public static void ReturnFilterRequiresAnOperand()
    {
        SsaLivenessTests.WithCompiler(1, compiler => {
            var operand = compiler.gtNewIconNode(TYP_INT, 1);
            var returnFilter = new GenTreeUnOp(GT_RETFILT, TYP_INT, operand);

            Assert.That(returnFilter.IsNullOp1Legal, Is.False);
        });
    }

    [Test]
    public static void CompareStoreLclVarsIncludesDestinationLocalsAndOffsets()
    {
        SsaLivenessTests.WithCompiler(2, compiler => {
            var firstSource = compiler.gtNewLclvNode(TYP_INT, 0);
            var secondSource = compiler.gtNewLclvNode(TYP_INT, 0);
            var destinations = new[] {
                new GenTreeStoreLclVars.Destination { LclNum = 0, Offset = 0 },
                new GenTreeStoreLclVars.Destination { LclNum = 1, Offset = 4 },
            };
            var first = compiler.gtNewStoreLclVarsNode(firstSource, destinations);
            var same = compiler.gtNewStoreLclVarsNode(secondSource, [
                new GenTreeStoreLclVars.Destination { LclNum = 0, Offset = 0 },
                new GenTreeStoreLclVars.Destination { LclNum = 1, Offset = 4 },
            ]);
            var differentLocal = compiler.gtNewStoreLclVarsNode(secondSource, [
                new GenTreeStoreLclVars.Destination { LclNum = 0, Offset = 0 },
                new GenTreeStoreLclVars.Destination { LclNum = 0, Offset = 4 },
            ]);
            var differentOffset = compiler.gtNewStoreLclVarsNode(secondSource, [
                new GenTreeStoreLclVars.Destination { LclNum = 0, Offset = 0 },
                new GenTreeStoreLclVars.Destination { LclNum = 1, Offset = 8 },
            ]);
            var differentCount = compiler.gtNewStoreLclVarsNode(secondSource, [
                new GenTreeStoreLclVars.Destination { LclNum = 0, Offset = 0 },
            ]);

            Assert.That(GenTree.Compare(first, same), Is.True);
            Assert.That(GenTree.Compare(first, differentLocal), Is.False);
            Assert.That(GenTree.Compare(first, differentOffset), Is.False);
            Assert.That(GenTree.Compare(first, differentCount), Is.False);
        });
    }
}
