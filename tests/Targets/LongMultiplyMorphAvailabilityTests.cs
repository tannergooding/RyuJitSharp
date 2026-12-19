// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

internal static unsafe class LongMultiplyMorphAvailabilityTests
{
    [Test]
    public static void LongMultiplyRecognizerHasTheNativeSignature()
    {
        Assume.That(!Configuration.TARGET_64BIT && !Configuration.TARGET_WASM);

        var method = typeof(Compiler).GetMethod(
            "fgRecognizeAndMorphLongMul",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertionException("Long multiply recognizer is not available for this target.");

        Assert.That(method.ReturnType, Is.EqualTo(typeof(GenTreeMultiRegOp)));
        var parameters = method.GetParameters();
        Assert.That(parameters, Has.Length.EqualTo(1));
        Assert.That(parameters[0].ParameterType, Is.EqualTo(typeof(GenTreeOp)));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public static void MorphRecognizesValidLongMultiply(bool zeroExtend, bool constantSecondOperand)
    {
        WithCompiler(compiler =>
        {
            var firstValue = compiler.gtNewLclvNode(TYP_INT, 0);
            var first = new GenTreeCast(TYP_LONG, firstValue, zeroExtend, TYP_LONG);
            GenTree second = constantSecondOperand
                ? compiler.gtNewIconNode(TYP_LONG, 7)
                : new GenTreeCast(
                    TYP_LONG,
                    compiler.gtNewLclvNode(TYP_INT, 1),
                    zeroExtend,
                    TYP_LONG);
            var multiply = new GenTreeOp(GT_MUL, TYP_LONG, first, second);

            var result = compiler.fgMorphTree(multiply);

            Assert.That(result, Is.InstanceOf<GenTreeMultiRegOp>());
            Assert.That(result, Is.Not.SameAs(multiply));
            Assert.That(result?.Oper, Is.EqualTo(GT_MUL_LONG));
            Assert.That(result?.Type, Is.EqualTo(TYP_LONG));
            Assert.That(result?.AsOp().Op1, Is.SameAs(firstValue));
            Assert.That(result?.AsOp().Op2.Type, Is.EqualTo(TYP_INT));
            Assert.That(result?.AsOp().IsUnsigned, Is.EqualTo(zeroExtend));
            if (constantSecondOperand)
            {
                Assert.That(result?.AsOp().Op2.IsIntegralConst(7), Is.True);
            }
        });
    }

    [Test]
    public static void MorphSwapsAConstantFirstOperandBeforeRecognizingLongMultiply()
    {
        WithCompiler(compiler =>
        {
            var constant = compiler.gtNewIconNode(TYP_LONG, 7);
            var cast = new GenTreeCast(
                TYP_LONG,
                compiler.gtNewLclvNode(TYP_INT, 0),
                false,
                TYP_LONG);
            var multiply = new GenTreeOp(GT_MUL, TYP_LONG, constant, cast);

            var result = compiler.fgMorphTree(multiply);

            Assert.That(result, Is.InstanceOf<GenTreeMultiRegOp>());
            Assert.That(result, Is.Not.SameAs(multiply));
            Assert.That(result?.Oper, Is.EqualTo(GT_MUL_LONG));
            Assert.That(result?.AsOp().Op1, Is.SameAs(cast.AsCast().CastOp));
            Assert.That(result?.AsOp().Op2.IsIntegralConst(7), Is.True);
        });
    }

    [Test]
    public static void LongMultiplyCostIncludesWideningInstruction()
    {
        WithCompiler(compiler =>
        {
            var first = compiler.gtNewLclvNode(TYP_INT, 0);
            var second = compiler.gtNewLclvNode(TYP_INT, 1);
            var multiply = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, first, second);

            _ = compiler.gtSetEvalOrder(multiply);

            Assert.That(multiply.CostEx - first.CostEx - second.CostEx,
                Is.EqualTo(Configuration.TARGET_X86 ? 8 : 4));
            Assert.That(multiply.CostSz - first.CostSz - second.CostSz, Is.EqualTo(3));
        });
    }

    [TestCase(int.MinValue, 2, false, -4294967296L)]
    [TestCase(-1, 2, true, 8589934590L)]
    public static void LongMultiplyConstantFoldPreservesOperandSignedness(
        int firstValue, int secondValue, bool isUnsigned, long expected)
    {
        WithCompiler(compiler =>
        {
            var first = compiler.gtNewIconNode(TYP_INT, firstValue);
            var second = compiler.gtNewIconNode(TYP_INT, secondValue);
            var multiply = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, first, second);
            if (isUnsigned)
            {
                multiply.Flags |= GTF_UNSIGNED;
            }

            var result = compiler.gtFoldExprBinaryConstInt(multiply, first.AsIntCon(), second.AsIntCon());

            Assert.That(result.Oper, Is.EqualTo(GT_CNS_LNG));
            Assert.That(result.AsLngCon().LconValue, Is.EqualTo(expected));
        });
    }

    [Test]
    public static void NarrowingCastOfLongMultiplyPreservesReverseEvaluationOrder()
    {
        WithCompiler(compiler =>
        {
            var first = compiler.gtNewLclvNode(TYP_INT, 0);
            var second = compiler.gtNewLclvNode(TYP_INT, 1);
            var multiply = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, first, second);
            multiply.Flags |= GTF_REVERSE_OPS;
            var cast = compiler.gtNewCastNode(TYP_INT, multiply, false, TYP_INT);

            var result = compiler.fgMorphTree(cast);

            Assert.That(result.Oper, Is.EqualTo(GT_MUL));
            Assert.That(result.Type, Is.EqualTo(TYP_INT));
            GenTree[] expectedOperands = [second, first];
            Assert.That(result.Operands, Is.EqualTo(expectedOperands));
        });
    }

    [Test]
    public static void LongMultiplyNarrowingRestoresOrdinaryMultiply()
    {
        WithCompiler(compiler =>
        {
            var first = compiler.gtNewLclvNode(TYP_INT, 0);
            var second = compiler.gtNewLclvNode(TYP_INT, 1);
            GenTree tree = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, first, second)
            {
                Flags = GTF_UNSIGNED,
            };
            var narrowedNumbers = new ValueNumPair(23, 24);

            Assert.That(compiler.optNarrowTree(ref tree, TYP_LONG, TYP_INT, narrowedNumbers, false), Is.True);
            Assert.That(tree.Oper, Is.EqualTo(GT_MUL_LONG));
            Assert.That(tree.Type, Is.EqualTo(TYP_LONG));

            Assert.That(compiler.optNarrowTree(ref tree, TYP_LONG, TYP_INT, narrowedNumbers, true), Is.True);
            Assert.That(tree.Oper, Is.EqualTo(GT_MUL));
            Assert.That(tree.Type, Is.EqualTo(TYP_INT));
            Assert.That(tree.AsOp().IsUnsigned, Is.False);
            Assert.That(tree._vnPair, Is.EqualTo(narrowedNumbers));
        });
    }

    private static void WithCompiler(Action<Compiler> action)
    {
        Assume.That(!Configuration.TARGET_64BIT && !Configuration.TARGET_WASM);

        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(false);
        compiler.opts.compFlags |= Globals.CLFLG_TREETRANS;
        compiler.fgGlobalMorph = true;
        compiler.lvaTable = [
            new LclVarDsc { Type = TYP_INT },
            new LclVarDsc { Type = TYP_INT },
        ];
        compiler.lvaCount = 2;
        JitTls.Compiler = compiler;
        try
        {
            action(compiler);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }
}
