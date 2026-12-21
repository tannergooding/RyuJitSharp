// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class ArithmeticMorphTests
{
    [Test]
    public static void OrderedSideEffectOnSecondOperandPreventsSwapping()
    {
        WithCompiler(compiler => {
            var first = compiler.gtNewIconNode(TYP_INT, 1);
            first.Flags |= GTF_EXCEPT;
            var second = compiler.gtNewIconNode(TYP_INT, 2);
            second.Flags |= GTF_ORDER_SIDEEFF;

            Assert.That(compiler.gtCanSwapOrder(first, second), Is.False);
        });
    }

    [TestCase(TYP_INT, 2)]
    [TestCase(TYP_LONG, 4)]
    public static void RepeatedAdditionReplacesTheLeftSubtreeWithoutReusingItsManagedKind(var_types type, int count)
    {
        Assume.That(!Configuration.TARGET_32BIT || type is not TYP_LONG,
            "Long arithmetic is lowered on 32-bit targets.");

        WithCompiler(compiler => {
            GenTree tree = compiler.gtNewLclvNode(type, 0);
            for (var i = 1; i < count; i++)
            {
                tree = compiler.gtNewBinaryNode(GT_ADD, type, tree, compiler.gtNewLclvNode(type, 0));
            }

            var left = tree.AsOp().Op1;
            var right = tree.AsOp().Op2;
            left._vnPair.SetBoth(123);
            var nextId = TestConfiguration.IsDebug ? compiler.compGenTreeID : 0;
            var result = compiler.fgMorphReduceAddOps(tree);
            Assert.That(result.Oper, Is.EqualTo(GT_MUL));
            Assert.That(result.Type, Is.EqualTo(type));
            Assert.That(result.AsOp().Op1, Is.SameAs(right));
            var constant = result.AsOp().Op2;
            Assert.That(constant, Is.InstanceOf<GenTreeIntConCommon>());
            Assert.That(constant.Type, Is.EqualTo(type));
            Assert.That(constant.AsIntConCommon().IntegralValue, Is.EqualTo((long)count));
            Assert.That(constant._vnPair.BothDefined, Is.False);
            Assert.That(tree.AsOp().Op1, Is.SameAs(left));
            Assert.That(left.Oper, Is.EqualTo(count == 2 ? GT_LCL_VAR : GT_ADD));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(constant.TreeId, Is.EqualTo(left.TreeId));
                Assert.That(compiler.compGenTreeID, Is.EqualTo(nextId + 1));
            }
        });
    }

    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [TestCase(false, false, false)]
    public static void RepeatedAdditionRejectsCheckedNodesAndDifferentLocals(bool checkedRoot, bool checkedChild, bool sameLocal)
    {
        WithCompiler(compiler => {
            var left = compiler.gtNewBinaryNode(GT_ADD, TYP_INT,
                compiler.gtNewLclvNode(TYP_INT, 1), compiler.gtNewLclvNode(TYP_INT, sameLocal ? 1 : 0));
            var tree = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, left, compiler.gtNewLclvNode(TYP_INT, 1));
            if (checkedRoot)
            {
                tree.Flags |= GTF_OVERFLOW;
            }
            if (checkedChild)
            {
                left.Flags |= GTF_OVERFLOW;
            }

            Assert.That(compiler.fgMorphReduceAddOps(tree), Is.SameAs(tree));
            Assert.That(tree.Op1, Is.SameAs(left));
            Assert.That(left.Oper, Is.EqualTo(GT_ADD));
        });
    }

    [Test]
    public static void FreshNodesHaveUndefinedValueNumbersInEveryConfiguration()
    {
        WithCompiler(compiler => {
            var local = compiler.gtNewLclvNode(TYP_INT, 1);
            var constant = compiler.gtNewIconNode(TYP_INT, 1);
            var add = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, local, constant);
            GenTree[] nodes = [local, constant, add];
            foreach (var node in nodes)
            {
                Assert.That(node._vnPair, Is.EqualTo(new ValueNumPair()));
                Assert.That(node._vnPair.BothDefined, Is.False);
            }
        });
    }

    [TestCase(8L, false, 3, GT_LCL_VAR)]
    [TestCase(-8L, false, 3, GT_NEG)]
    [TestCase(long.MinValue, false, 63, GT_LCL_VAR)]
    [TestCase(12L, false, 2, GT_MUL)]
    [TestCase(12L, true, 2, GT_MUL)]
    [TestCase(7L, false, -1, GT_LCL_VAR)]
    public static void MultiplyStrengthReductionPreservesWidthsAndNativeCodePreference(long factor, bool smallCode, int shift, genTreeOps operand)
    {
        Assume.That(!Configuration.TARGET_32BIT,
            "Long multiplication is lowered on 32-bit targets.");

        WithCompiler(compiler => {
            compiler.opts.compCodeOpt = smallCode ? Compiler.SMALL_CODE : Compiler.BLENDED_CODE;
            Assert.That(compiler.compCodeOpt, Is.EqualTo(Compiler.BLENDED_CODE));
            var local = compiler.gtNewLclvNode(TYP_LONG, 0);
            var multiply = compiler.gtNewBinaryNode(GT_MUL, TYP_LONG, local, compiler.gtNewIconNode(TYP_LONG, (nint)factor));
            multiply._vnPair.SetBoth(42);
            var result = compiler.fgOptimizeMultiply(multiply);
            if (Configuration.TARGET_WASM || (!Configuration.TARGET_XARCH && factor == 12))
            {
                Assert.That(result, Is.Null);
                Assert.That(multiply.Oper, Is.EqualTo(GT_MUL));
                return;
            }

            if (shift < 0)
            {
                Assert.That(result, Is.Null);
                Assert.That(multiply.Oper, Is.EqualTo(GT_MUL));
                Assert.That(multiply.Op2.AsIntCon().IconValue, Is.EqualTo((nint)factor));
            }
            else
            {
                Assert.That(result, Is.SameAs(multiply));
                Assert.That(multiply.Oper, Is.EqualTo(GT_LSH));
                Assert.That(multiply.Op1.Oper, Is.EqualTo(operand));
                Assert.That(multiply.Op2.AsIntCon().IconValue, Is.EqualTo((nint)shift));
                Assert.That(multiply._vnPair.Liberal, Is.EqualTo(42));
                if (operand is GT_MUL)
                {
                    Assert.That(multiply.Op1.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)3));
                }
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void ZeroMultiplicationPreservesSideEffects(bool sideEffects)
    {
        WithCompiler(compiler => {
            GenTree value = sideEffects
                ? compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null)
                : compiler.gtNewLclvNode(TYP_INT, 1);
            var zero = compiler.gtNewIconNode(TYP_INT, 0);
            var multiply = compiler.gtNewBinaryNode(GT_MUL, TYP_INT, value, zero);
            var result = compiler.fgOptimizeMultiply(multiply);
            Assert.That(result, Is.SameAs(sideEffects ? multiply : zero));
            if (sideEffects)
            {
                Assert.That(multiply.Oper, Is.EqualTo(GT_COMMA));
                Assert.That(multiply.Op1, Is.SameAs(value));
                Assert.That(multiply.Flags & GTF_CALL, Is.EqualTo(GTF_CALL));
            }
        });
    }

    [TestCase(1.0, GT_LCL_VAR)]
    [TestCase(-1.0, GT_NEG)]
    [TestCase(2.0, GT_ADD)]
    public static void FloatingMultiplicationPreservesOperandOwnershipAndReplacementIdentity(double factor, genTreeOps operation)
    {
        WithCompiler(compiler => {
            var local = compiler.gtNewLclvNode(TYP_DOUBLE, 2);
            var multiply = compiler.gtNewBinaryNode(GT_MUL, TYP_DOUBLE, local, compiler.gtNewDconNode(TYP_DOUBLE, factor));
            multiply._vnPair.SetBoth(42);
            var result = compiler.fgOptimizeMultiply(multiply);
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.Oper, Is.EqualTo(operation));
            Assert.That(multiply.Oper, Is.EqualTo(GT_MUL));
            if (operation is GT_NEG)
            {
                Assert.That(result, Is.TypeOf<GenTreeUnOp>());
                Assert.That(result.AsUnOp().Op1, Is.SameAs(local));
                Assert.That(result._vnPair.Liberal, Is.EqualTo(42));
                if (TestConfiguration.IsDebug)
                {
                    Assert.That(result.TreeId, Is.EqualTo(multiply.TreeId));
                }
            }
            else if (operation is GT_ADD)
            {
                Assert.That(result.AsOp().Op1, Is.SameAs(local));
                Assert.That(result.AsOp().Op2, Is.Not.SameAs(local));
                Assert.That(result.AsOp().Op2.AsLclVar().LclNum, Is.EqualTo(local.LclNum));
            }
        });
    }

    [Test]
    public static void NegationMotionTruncatesIntConstantsAndDropsFieldAnnotations()
    {
        WithCompiler(compiler => {
            var local = compiler.gtNewLclvNode(TYP_INT, 1);
            var negation = compiler.gtNewUnaryNode(GT_NEG, TYP_INT, local);
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.isFieldStatic = &IsFieldStatic;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            var fields = new FieldSeq((CORINFO_FIELD_STRUCT_*)0x1000, 0, FieldSeq.FieldKind.SharedStatic);
            var constant = new GenTreeIntCon(TYP_INT, int.MinValue, fields);
            var multiply = compiler.gtNewBinaryNode(GT_MUL, TYP_INT, negation, constant);
            _ = compiler.fgOptimizeMultiply(multiply);
            Assert.That(constant.FieldSeq, Is.Null);
            Assert.That(multiply.Oper, Is.EqualTo(GT_LSH));
            Assert.That(multiply.Op1.Oper, Is.EqualTo(GT_NEG));
            Assert.That(multiply.Op1.AsUnOp().Op1, Is.SameAs(local));
            Assert.That(constant.IconValue, Is.EqualTo((nint)31));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void FloatingXorRecognizesOnlyNegativeZero(bool negative)
    {
        WithCompiler(compiler => {
            var local = compiler.gtNewLclvNode(TYP_DOUBLE, 2);
            var xor = compiler.gtNewBinaryNode(GT_XOR, TYP_DOUBLE, local,
                compiler.gtNewDconNode(TYP_DOUBLE, negative ? -0.0 : 0.0));
            xor._vnPair.SetBoth(42);
            var result = compiler.fgOptimizeBitwiseXor(xor);
            if (negative)
            {
                Assert.That(result, Is.TypeOf<GenTreeUnOp>());
                Assert.That(result!.Oper, Is.EqualTo(GT_NEG));
                Assert.That(result.AsUnOp().Op1, Is.SameAs(local));
                Assert.That(result._vnPair.Liberal, Is.EqualTo(42));
                Assert.That(xor.Oper, Is.EqualTo(GT_XOR));
            }
            else
            {
                Assert.That(result, Is.Null);
            }
        });
    }

    [Test]
    public static void BitwiseBooleanAndComplementTransformsKeepTheirNativeShapes()
    {
        WithCompiler(compiler => {
            var value = compiler.gtNewLclvNode(TYP_INT, 1);
            var complement = compiler.gtNewBinaryNode(GT_XOR, TYP_INT, value, compiler.gtNewIconNode(TYP_INT, -1));
            complement._vnPair.SetBoth(42);
            var result = compiler.fgOptimizeBitwiseXor(complement);
            Assert.That(result, Is.TypeOf<GenTreeUnOp>());
            Assert.That(result!.Oper, Is.EqualTo(GT_NOT));
            Assert.That(result.AsUnOp().Op1, Is.SameAs(value));
            Assert.That(result._vnPair.Liberal, Is.EqualTo(42));

            var comparison = compiler.gtNewBinaryNode(GT_EQ, TYP_INT, value, compiler.gtNewIconNode(TYP_INT, 0));
            var and = compiler.gtNewBinaryNode(GT_AND, TYP_INT, comparison, compiler.gtNewIconNode(TYP_INT, 1));
            Assert.That(Compiler.fgOptimizeBitwiseAnd(and), Is.SameAs(comparison));
            var xor = compiler.gtNewBinaryNode(GT_XOR, TYP_INT, comparison, compiler.gtNewIconNode(TYP_INT, 1));
            Assert.That(compiler.fgOptimizeBitwiseXor(xor), Is.SameAs(comparison));
            Assert.That(comparison.Oper, Is.EqualTo(GT_NE));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public static void CommaThrowPropagationPreservesPrecedingEffectsAndConditionalReachability(bool effects, bool conditional)
    {
        WithCompiler(compiler => {
            var throwing = compiler.gtNewHelperCallNode(TYP_VOID, CorInfoHelpFunc.CORINFO_HELP_OVERFLOW);
            var zero = compiler.gtNewIconNode(TYP_INT, 0);
            var comma = compiler.gtNewCommaNode(TYP_INT, throwing, zero);
            if (conditional)
            {
                comma.Flags |= GTF_COLON_COND;
            }

            var parent = compiler.gtNewCastNode(TYP_DOUBLE, comma, false, TYP_DOUBLE);
            var result = compiler.fgPropagateCommaThrow(parent, comma, effects ? GTF_CALL : GTF_EMPTY);
            Assert.That(compiler.fgRemoveRestOfBlock, Is.EqualTo(!conditional));
            if (effects)
            {
                Assert.That(result, Is.Null);
                Assert.That(comma.Op2, Is.SameAs(zero));
            }
            else
            {
                Assert.That(result, Is.SameAs(comma));
                Assert.That(comma.Type, Is.EqualTo(TYP_DOUBLE));
                Assert.That(comma.Op1, Is.SameAs(throwing));
                Assert.That(comma.Op2, Is.TypeOf<GenTreeDblCon>());
                Assert.That(comma.Op2.AsDblCon().DconVal, Is.Zero);
                Assert.That(zero.Type, Is.EqualTo(TYP_INT));
            }
        });
    }

    [Test]
    public static void CommaThrowDoesNotReplaceStructResultWithScalarZero()
    {
        WithCompiler(compiler => {
            var throwing = compiler.gtNewHelperCallNode(TYP_VOID, CorInfoHelpFunc.CORINFO_HELP_OVERFLOW);
            var zero = compiler.gtNewIconNode(TYP_INT, 0);
            var comma = compiler.gtNewCommaNode(TYP_INT, throwing, zero);
            var parent = compiler.gtNewUnaryNode(GT_RETURN, TYP_STRUCT, comma);

            Assert.That(compiler.fgPropagateCommaThrow(parent, comma, GTF_EMPTY), Is.Null);
            Assert.That(comma.Type, Is.EqualTo(TYP_INT));
            Assert.That(comma.Op2, Is.SameAs(zero));
        });
    }

    [TestCase(4, false)]
    [TestCase(8, true)]
    public static void ReturnedStructFieldsReplaceOnlyWholeLocals(int size, bool replace)
    {
        replace &= !Configuration.TARGET_32BIT || Configuration.TARGET_WASM || size <= Configuration.REGSIZE_BYTES;

        WithCompiler(compiler => {
            var field = new GenTreeLclFld(GT_LCL_FLD, TYP_STRUCT, 0, 0, new ClassLayout(size));
            field._vnPair.SetBoth(42);
            var ret = compiler.gtNewUnaryNode(GT_RETURN, TYP_STRUCT, field);
            ret.Op1 = compiler.fgMorphRetInd(ret);
            Assert.That(ret.Op1.Oper, Is.EqualTo(replace ? GT_LCL_VAR : GT_LCL_FLD));
            Assert.That(compiler.lvaTable[0].lvDoNotEnregister, Is.EqualTo(!replace));
            Assert.That(field.Oper, Is.EqualTo(GT_LCL_FLD));
            if (replace)
            {
                Assert.That(ret.Op1.Type, Is.EqualTo(TYP_LONG));
                Assert.That(ret.Op1._vnPair, Is.EqualTo(new ValueNumPair()));
                if (TestConfiguration.IsDebug)
                {
                    Assert.That(ret.Op1.TreeId, Is.EqualTo(field.TreeId));
                }
            }
        });
    }

    [TestCase(TYP_REF)]
    [TestCase(TYP_BYREF)]
    [TestCase(TYP_LONG)]
    public static void MorphReassociatesAddressOffsetsAndPreservesFieldSequence(var_types baseType)
    {
        WithCompiler(compiler =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.isFieldStatic = &IsInstanceFieldStatic;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.lvaTable[1].Type = baseType;
            if (Configuration.TARGET_32BIT && baseType is TYP_LONG)
            {
                baseType = TYP_INT;
            }
            var type = varTypeIsGC(baseType) ? TYP_BYREF : TYP_I_IMPL;
            var field = (CORINFO_FIELD_STRUCT_*)0x1000;
            var local = compiler.gtNewLclvNode(baseType, 1);
            var constant = compiler.gtNewIconNode(TYP_I_IMPL, 8);
            constant.FieldSeq = compiler.FieldSeqStore.Create(field, 8, FieldSeq.FieldKind.Instance);
            var inner = compiler.gtNewBinaryNode(GT_ADD, type, local, constant);
            var outer = compiler.gtNewBinaryNode(GT_ADD, type, inner, compiler.gtNewIconNode(TYP_I_IMPL, -8));

            var result = compiler.fgMorphTree(outer);

            Assert.That(result, Is.SameAs(inner));
            Assert.That(result.Type, Is.EqualTo(type));
            Assert.That(result.AsOp().Op1, Is.SameAs(local));
            Assert.That(result.AsOp().Op2, Is.Not.SameAs(constant));
            Assert.That(result.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)0));
            Assert.That(constant.IconValue, Is.EqualTo((nint)8));
            Assert.That(constant.FieldSeq,
                Is.SameAs(compiler.FieldSeqStore.Create(field, 8, FieldSeq.FieldKind.Instance)));
            Assert.That(result.AsOp().Op2.AsIntCon().FieldSeq,
                Is.SameAs(compiler.FieldSeqStore.Create(field, 8, FieldSeq.FieldKind.Instance)));
        });
    }

    [TestCase(true, false, false, true)]
    [TestCase(true, true, false, true)]
    [TestCase(false, true, false, false)]
    [TestCase(true, false, true, false)]
    public static void ConstantReassociationPreservesCommaEffectsAndOverflowGuards(bool global, bool comma, bool overflow, bool fold)
    {
        WithCompiler(compiler => {
            compiler.fgGlobalMorph = global;
            var local = compiler.gtNewLclvNode(TYP_INT, 1);
            var constant = compiler.gtNewIconNode(TYP_INT, int.MaxValue);
            var inner = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, local, constant);
            if (overflow)
            {
                inner.Flags |= GTF_OVERFLOW | GTF_EXCEPT;
            }

            GenTree left = comma
                ? compiler.gtNewCommaNode(TYP_INT, compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null), inner)
                : inner;
            var outer = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, left, compiler.gtNewIconNode(TYP_INT, 1));
            outer._vnPair.SetBoth(42);
            var result = compiler.fgMorphCommutative(outer);
            if (fold)
            {
                Assert.That(result, Is.SameAs(left));
                Assert.That(inner.Op2, Is.Not.SameAs(constant));
                Assert.That(inner.Op2.AsIntCon().IconValue, Is.EqualTo((nint)int.MinValue));
                Assert.That(constant.IconValue, Is.EqualTo((nint)int.MaxValue));
                Assert.That(result!._vnPair.Liberal, Is.EqualTo(42));
                if (comma)
                {
                    Assert.That(result.Oper, Is.EqualTo(GT_COMMA));
                    Assert.That(result.Op1.Oper, Is.EqualTo(GT_CALL));
                    Assert.That(result.Flags & GTF_CALL, Is.EqualTo(GTF_CALL));
                }
            }
            else
            {
                Assert.That(result, Is.Null);
                Assert.That(constant.IconValue, Is.EqualTo((nint)int.MaxValue));
                Assert.That(inner.Op2, Is.SameAs(constant));
            }
        });
    }

    [TestCase(-1, 33, true, true)]
    [TestCase(5, 27, true, true)]
    [TestCase(5, 27, false, true)]
    [TestCase(5, 26, true, false)]
    public static void ConstantRotationMasksCountsAndRespectsValueNumberOwnership(int leftCount, int rightCount, bool global, bool rotate)
    {
        WithCompiler(compiler => {
            compiler.fgGlobalMorph = global;
            var left = compiler.gtNewBinaryNode(GT_LSH, TYP_INT,
                compiler.gtNewLclvNode(TYP_INT, 1), compiler.gtNewIconNode(TYP_INT, leftCount));
            var right = compiler.gtNewBinaryNode(GT_RSZ, TYP_INT,
                compiler.gtNewLclvNode(TYP_INT, 1), compiler.gtNewIconNode(TYP_INT, rightCount));
            var root = compiler.gtNewBinaryNode(GT_OR, TYP_INT, left, right);
            root._vnPair.SetBoth(42);
            var result = compiler.fgRecognizeAndMorphBitwiseRotation(root);
            if (!rotate)
            {
                Assert.That(result, Is.Null);
                return;
            }

            Assert.That(result, Is.Not.Null);
            Assert.That(result!.Oper, Is.EqualTo(GT_ROL));
            Assert.That(result.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)(leftCount & 31)));
            Assert.That(ReferenceEquals(result, root), Is.EqualTo(global));
            Assert.That(result._vnPair, Is.EqualTo(global ? new ValueNumPair(42, 42) : new ValueNumPair()));
        });
    }

    [TestCase(31, false, true)]
    [TestCase(31, true, true)]
    [TestCase(15, false, false)]
    public static void VariableRotationRequiresAllLowCountBits(int mask, bool rightRotate, bool rotate)
    {
        WithCompiler(compiler => {
            var index = compiler.gtNewLclvNode(TYP_INT, 1);
            var complement = compiler.gtNewBinaryNode(GT_ADD, TYP_INT,
                compiler.gtNewUnaryNode(GT_NEG, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1)),
                compiler.gtNewIconNode(TYP_INT, 32));
            var maskedIndex = compiler.gtNewBinaryNode(GT_AND, TYP_INT, index, compiler.gtNewIconNode(TYP_INT, mask));
            var maskedComplement = compiler.gtNewBinaryNode(GT_AND, TYP_INT, complement, compiler.gtNewIconNode(TYP_INT, mask));
            var left = compiler.gtNewBinaryNode(GT_LSH, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1),
                rightRotate ? maskedComplement : maskedIndex);
            var right = compiler.gtNewBinaryNode(GT_RSZ, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1),
                rightRotate ? maskedIndex : maskedComplement);
            var root = compiler.gtNewBinaryNode(GT_OR, TYP_INT, left, right);
            var result = compiler.fgRecognizeAndMorphBitwiseRotation(root);
            if (rotate)
            {
                Assert.That(result, Is.SameAs(root));
                Assert.That(root.Oper, Is.EqualTo(rightRotate ? GT_ROR : GT_ROL));
                Assert.That(root.Op2.Oper, Is.EqualTo(GT_AND));
                Assert.That(root.Op2.AsOp().Op1, Is.SameAs(index));
                Assert.That(root.Op2.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)31));
            }
            else
            {
                Assert.That(result, Is.Null);
                Assert.That(root.Op1, Is.SameAs(left));
                Assert.That(root.Op2, Is.SameAs(right));
            }
        });
    }

    [TestCase(GT_OR, true, false)]
    [TestCase(GT_OR, true, true)]
    [TestCase(GT_XOR, false, false)]
    [TestCase(GT_XOR, false, true)]
    public static void VariableComplementaryShiftsRespectZeroCount(genTreeOps operation, bool rotate, bool maskCounts)
    {
        WithCompiler(compiler => {
            var count = compiler.gtNewLclvNode(TYP_INT, 1);
            var complement = compiler.gtNewBinaryNode(GT_ADD, TYP_INT,
                compiler.gtNewUnaryNode(GT_NEG, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1)),
                compiler.gtNewIconNode(TYP_INT, 32));
            GenTree leftIndex = count;
            GenTree rightIndex = complement;

            if (maskCounts)
            {
                var leftMask = compiler.gtNewIconNode(TYP_INT, 31);
                var rightMask = compiler.gtNewIconNode(TYP_INT, 31);
                leftIndex = compiler.gtNewBinaryNode(GT_AND, TYP_INT, leftIndex, leftMask);
                rightIndex = compiler.gtNewBinaryNode(GT_AND, TYP_INT, rightIndex, rightMask);
            }

            var leftValue = compiler.gtNewLclvNode(TYP_INT, 0);
            var rightValue = compiler.gtNewLclvNode(TYP_INT, 0);
            var left = compiler.gtNewBinaryNode(GT_LSH, TYP_INT, leftValue, leftIndex);
            var right = compiler.gtNewBinaryNode(GT_RSZ, TYP_INT, rightValue, rightIndex);
            var root = compiler.gtNewBinaryNode(operation, TYP_INT, left, right);

            var result = compiler.fgRecognizeAndMorphBitwiseRotation(root);
            Assert.That(result is not null, Is.EqualTo(rotate));
            Assert.That(root.Oper, Is.EqualTo(rotate ? GT_ROL : operation));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void RotationMayMergeThrowingReadsButNotVolatileReads(bool isVolatile)
    {
        WithCompiler(compiler => {
            var flags = isVolatile ? GTF_IND_VOLATILE : GTF_EMPTY;
            var first = compiler.gtNewIndir(TYP_INT, compiler.gtNewIconNode(TYP_I_IMPL, 0x1234), flags);
            var second = compiler.gtNewIndir(TYP_INT, compiler.gtNewIconNode(TYP_I_IMPL, 0x1234), flags);
            var left = compiler.gtNewBinaryNode(GT_LSH, TYP_INT, first, compiler.gtNewIconNode(TYP_INT, 5));
            var right = compiler.gtNewBinaryNode(GT_RSZ, TYP_INT, second, compiler.gtNewIconNode(TYP_INT, 27));
            var root = compiler.gtNewBinaryNode(GT_OR, TYP_INT, left, right);
            var result = compiler.fgRecognizeAndMorphBitwiseRotation(root);
            if (isVolatile)
            {
                Assert.That(result, Is.Null);
            }
            else
            {
                Assert.That(result, Is.SameAs(root));
                Assert.That(root.Op1, Is.SameAs(first));
                Assert.That(root.Flags & GTF_EXCEPT, Is.EqualTo(GTF_EXCEPT));
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void LeftDeepReassociationRecomputesEffectsAndPreservesOnlyValidNumbers(bool sameNumber)
    {
        WithCompiler(compiler => {
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var first = compiler.gtNewLclvNode(TYP_INT, 1);
            var second = compiler.gtNewLclvNode(TYP_INT, 1);
            var last = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            first._vnPair.SetBoth(store.VNForIntCon(1));
            last._vnPair.SetBoth(store.VNForIntCon(sameNumber ? 1 : 2));
            var inner = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, second, last);
            inner.Flags |= GTF_DONT_CSE | GTF_UNSIGNED;
            var oldNumber = store.VNForIntCon(42);
            inner._vnPair.SetBoth(oldNumber);
            var root = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, first, inner);
            compiler.fgMoveOpsLeft(root);
            Assert.That(root.Op1, Is.SameAs(inner));
            Assert.That(root.Op2, Is.SameAs(last));
            Assert.That(inner.Op1, Is.SameAs(first));
            Assert.That(inner.Op2, Is.SameAs(second));
            Assert.That(inner.Flags & (GTF_CALL | GTF_DONT_CSE | GTF_UNSIGNED), Is.EqualTo(GTF_DONT_CSE));
            Assert.That(root.Flags & GTF_CALL, Is.EqualTo(GTF_CALL));
            Assert.That(inner._vnPair.Liberal == oldNumber, Is.EqualTo(sameNumber));
            Assert.That(inner._vnPair.BothDefined, Is.True);
        });
    }

    [TestCase(GTF_OVERFLOW)]
    [TestCase(GTF_ADDRMODE_NO_CSE)]
    public static void LeftDeepReassociationRetainsCheckedAndAddressModeTrees(GenTreeFlags flags)
    {
        WithCompiler(compiler => {
            var inner = compiler.gtNewBinaryNode(GT_ADD, TYP_INT,
                compiler.gtNewLclvNode(TYP_INT, 1), compiler.gtNewIconNode(TYP_INT, 1));
            var root = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1), inner);
            root.Flags |= flags;
            compiler.fgMoveOpsLeft(root);
            Assert.That(root.Op2, Is.SameAs(inner));
            Assert.That(inner.Op2.IsIntegralConst(1), Is.True);
        });
    }

    [Test]
    public static void LeftDeepReassociationDoesNotExposeAnIntermediateByref()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0] = new LclVarDsc { Type = TYP_REF };
            var reference = compiler.gtNewLclvNode(TYP_REF, 0);
            var offsets = compiler.gtNewBinaryNode(GT_ADD, TYP_I_IMPL,
                compiler.gtNewIconNode(TYP_I_IMPL, -1), compiler.gtNewIconNode(TYP_I_IMPL, 2));
            var root = compiler.gtNewBinaryNode(GT_ADD, TYP_BYREF, reference, offsets);
            compiler.fgMoveOpsLeft(root);
            Assert.That(root.Op1, Is.SameAs(reference));
            Assert.That(root.Op2, Is.SameAs(offsets));
            Assert.That(offsets.Type, Is.EqualTo(TYP_I_IMPL));
        });
    }

    [TestCase(GT_DIV, TYP_INT, 0L, false)]
    [TestCase(GT_DIV, TYP_INT, -1L, false)]
    [TestCase(GT_DIV, TYP_INT, -8L, true)]
    [TestCase(GT_DIV, TYP_INT, -3L, true)]
    [TestCase(GT_MOD, TYP_INT, -5L, true)]
    [TestCase(GT_DIV, TYP_LONG, long.MinValue, true)]
    [TestCase(GT_UDIV, TYP_INT, -2147483648L, true)]
    [TestCase(GT_UMOD, TYP_INT, -1L, true)]
    public static void ConstantDivisionEligibilityRetainsThrowingCases(genTreeOps operation, var_types type, long divisor, bool eligible)
    {
        WithCompiler(compiler => {
            var numerator = compiler.gtNewLclvNode(type, type is TYP_LONG ? 0 : 1);
            var denominator = compiler.gtNewIconNode(type, (nint)divisor);
            var division = compiler.gtNewBinaryNode(operation, type, numerator, denominator);
            if ((Configuration.TARGET_ARM64 && operation is GT_MOD or GT_UMOD) ||
                (Configuration.TARGET_WASM && (divisor is -3 or -5 or -1)) ||
                (Configuration.TARGET_ARM && (divisor is -3 or -5 or -1) &&
                    operation is GT_DIV or GT_MOD) ||
                (Configuration.TARGET_ARM && operation is GT_UDIV or GT_UMOD && divisor == -1) ||
                (Configuration.TARGET_32BIT && type is TYP_LONG))
            {
                eligible = false;
            }

            Assert.That(division.UsesDivideByConstOptimized(compiler), Is.EqualTo(eligible));
            division.CheckDivideByConstOptimized(compiler);
            Assert.That(denominator.Flags & GTF_DONT_CSE, Is.EqualTo(eligible ? GTF_DONT_CSE : GTF_EMPTY));
        });
    }

    // 32-bit targets morph TYP_LONG division into a helper before this rewrite.
    [TestCaseSource(nameof(NegatedSignedDivisionCases))]
    public static void NegatedSignedDivisionPreservesMinimumDivisors(var_types type, long divisorValue, bool moveNegation)
    {
        WithCompiler(compiler => {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getEEInfo = &GetCoreClrEEInfo;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info = new Compiler.Info { compCompHnd = &jitInfo };
            var numerator = compiler.gtNewLclvNode(type, type is TYP_LONG ? 0 : 1);
            var divisor = type is TYP_LONG
                ? compiler.gtNewLconNode(divisorValue)
                : compiler.gtNewIconNode(type, checked((nint)divisorValue));
            var division = compiler.gtNewBinaryNode(GT_DIV, type, numerator, divisor);
            var negation = compiler.gtNewUnaryNode(GT_NEG, type, division);

            var result = compiler.fgMorphTree(negation);

            if (moveNegation)
            {
                Assert.That(result, Is.SameAs(division));
                Assert.That(divisor.AsIntConCommon().IntegralValue, Is.EqualTo(-divisorValue));
            }
            else
            {
                Assert.That(result, Is.SameAs(negation));
                Assert.That(divisor.AsIntConCommon().IntegralValue, Is.EqualTo(divisorValue));
            }
        });
    }

    private static IEnumerable<TestCaseData> NegatedSignedDivisionCases()
    {
        yield return new TestCaseData(TYP_INT, int.MinValue, false);
        if (Configuration.TARGET_64BIT)
        {
            yield return new TestCaseData(TYP_LONG, long.MinValue, false);
        }
        yield return new TestCaseData(TYP_INT, -1, false);
        yield return new TestCaseData(TYP_INT, 1, false);
        yield return new TestCaseData(TYP_INT, -3, !Configuration.TARGET_ARM && !Configuration.TARGET_WASM);
        if (Configuration.TARGET_64BIT)
        {
            yield return new TestCaseData(TYP_LONG, -3, true);
        }
    }

    [Test]
    public static void MinOptsDoesNotPrepareConstantDivision()
    {
        WithCompiler(compiler => {
            var constant = compiler.gtNewIconNode(TYP_INT, 8);
            var division = compiler.gtNewBinaryNode(GT_DIV, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1), constant);
            Assert.That(division.UsesDivideByConstOptimized(compiler), Is.False);
            division.CheckDivideByConstOptimized(compiler);
            Assert.That(constant.Flags & GTF_DONT_CSE, Is.EqualTo(GTF_EMPTY));
        }, minOpts: true);
    }

    [Test]
    public static void ConstantDivisionUsesValueNumbersWithoutMarkingNonliteralDivisors()
    {
        WithCompiler(compiler => {
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var numerator = compiler.gtNewUnaryNode(GT_NEG, TYP_INT, compiler.gtNewLclvNode(TYP_INT, 1));
            var denominator = compiler.gtNewLclvNode(TYP_INT, 1);
            denominator._vnPair.SetBoth(store.VNForIntCon(-3));
            var division = compiler.gtNewBinaryNode(GT_DIV, TYP_INT, numerator, denominator);
            Assert.That(division.UsesDivideByConstOptimized(compiler),
                Is.EqualTo(!Configuration.TARGET_WASM && !Configuration.TARGET_ARM));
            division.CheckDivideByConstOptimized(compiler);
            Assert.That(denominator.Flags & GTF_DONT_CSE, Is.EqualTo(GTF_EMPTY));

            division.Op1 = compiler.gtNewIconNode(TYP_INT, 5);
            Assert.That(division.UsesDivideByConstOptimized(compiler), Is.False);
        });
    }

    [TestCase(false, true, false)]
    [TestCase(false, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, true)]
    public static void RemainderByOnePreservesEffectsAndOptimizationGates(bool effects, bool global, bool minOpts)
    {
        WithCompiler(compiler => {
            compiler.fgGlobalMorph = global;
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            GenTree dividend = effects
                ? compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null)
                : compiler.gtNewLclvNode(TYP_INT, 1);
            var divisor = compiler.gtNewIconNodeWithVN(compiler, TYP_INT, 1);
            var remainder = compiler.gtNewBinaryNode(GT_MOD, TYP_INT, dividend, divisor);
            var result = compiler.fgMorphModToZero(remainder);
            if (minOpts || (effects && !global))
            {
                Assert.That(result, Is.Null);
                Assert.That(divisor.IntegralValue, Is.EqualTo(1));
                return;
            }

            Assert.That(result, Is.Not.Null);
            Assert.That(divisor.IntegralValue, Is.Zero);
            Assert.That(divisor._vnPair.Liberal, Is.EqualTo(store.VNForIntCon(0)));
            if (effects)
            {
                Assert.That(result!.Oper, Is.EqualTo(GT_COMMA));
                Assert.That(result.AsOp().Op1, Is.SameAs(dividend));
                Assert.That(result.AsOp().Op2, Is.SameAs(divisor));
                Assert.That(result.Flags & GTF_CALL, Is.EqualTo(GTF_CALL));
            }
            else
            {
                Assert.That(result, Is.SameAs(divisor));
            }
        }, minOpts);
    }

    [TestCase(TYP_INT, 1L, 0L)]
    [TestCase(TYP_INT, int.MinValue, int.MaxValue)]
    [TestCase(TYP_LONG, long.MinValue, long.MaxValue)]
    public static void UnsignedRemainderMasksPreserveWidthAndOperandEffects(var_types type, long divisor, long mask)
    {
        Assume.That(!Configuration.TARGET_32BIT || type is not TYP_LONG,
            "Long remainder is lowered to a helper on 32-bit targets.");

        WithCompiler(compiler => {
            compiler.vnStore = new ValueNumStore(compiler);
            var dividend = compiler.gtNewCallNode(type, gtCallTypes.CT_USER_FUNC, null);
            var constant = type is TYP_LONG ? compiler.gtNewLconNode(divisor) : compiler.gtNewIconNode(type, (nint)divisor);
            var remainder = compiler.gtNewBinaryNode(GT_UMOD, type, dividend, constant);
            var result = compiler.fgMorphUModToAndSub(remainder);
            Assert.That(result.Oper, Is.EqualTo(GT_AND));
            Assert.That(result.Type, Is.EqualTo(type));
            Assert.That(result.AsOp().Op1, Is.SameAs(dividend));
            Assert.That(result.AsOp().Op2.AsIntConCommon().IntegralValue, Is.EqualTo(mask));
            Assert.That(result.AsOp().Op2._vnPair.BothDefined, Is.True);
            Assert.That(result.Flags & GTF_CALL, Is.EqualTo(GTF_CALL));
        });
    }

    [TestCase(0, 2, false, 1)]
    [TestCase(1, 2, false, 2)]
    [TestCase(1, 2, true, 1)]
    [TestCase(2, 1, false, 1)]
    [TestCase(2, 1, true, 2)]
    [TestCase(2, 2, false, 2)]
    [TestCase(2, 2, true, 2)]
    [TestCase(1, 1, false, 0)]
    public static void RemainderExpansionSpillsOnceInExecutionOrder(int dividendKind, int divisorKind, bool reverse, int spills)
    {
        WithCompiler(compiler => {
            compiler.compCurBB = new BasicBlock(null, null);
            compiler.lvaTable[0].Type = TYP_INT;
            GenTree Operand(int kind, int local)
            {
                return kind switch {
                    0 => compiler.gtNewIconNode(TYP_INT, 7),
                    1 => compiler.gtNewLclvNode(TYP_INT, local),
                    _ => compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null),
                };
            }

            var dividend = Operand(dividendKind, 0);
            var divisor = Operand(divisorKind, 1);
            var remainder = compiler.gtNewBinaryNode(GT_MOD, TYP_INT, dividend, divisor);
            remainder._vnPair.SetBoth(42);
            if (reverse)
            {
                remainder.Flags |= GTF_REVERSE_OPS;
            }

            var result = compiler.fgMorphModToSubMulDiv(remainder);
            var current = result;
            for (var i = 0; i < spills; i++)
            {
                Assert.That(current.Oper, Is.EqualTo(GT_COMMA));
                var assignment = current.AsOp().Op1;
                Assert.That(assignment.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
                GenTree expected;
                if (spills == 2)
                {
                    expected = i == (reverse ? 1 : 0) ? dividend : divisor;
                }
                else
                {
                    expected = dividendKind == 2 ? dividend : divisor;
                }
                Assert.That(assignment.AsUnOp().Op1, Is.SameAs(expected));
                current = current.AsOp().Op2;
            }

            Assert.That(compiler.lvaCount, Is.EqualTo(3 + spills));
            Assert.That(current.Oper, Is.EqualTo(GT_SUB));
            var multiply = current.AsOp().Op2.AsOp();
            Assert.That(multiply.Oper, Is.EqualTo(GT_MUL));
            Assert.That(multiply.Op1, Is.SameAs(remainder));
            Assert.That(remainder.Oper, Is.EqualTo(GT_DIV));
            Assert.That(remainder._vnPair.BothDefined, Is.False);
            Assert.That(remainder.Op1, Is.Not.SameAs(current.AsOp().Op1));
            Assert.That(remainder.Op2, Is.Not.SameAs(multiply.Op2));
            if (remainder.Op1.Oper is GT_LCL_VAR)
            {
                Assert.That(remainder.Op1.AsLclVar().LclNum, Is.EqualTo(current.AsOp().Op1.AsLclVar().LclNum));
            }
            Assert.That(remainder.Op2.AsLclVar().LclNum, Is.EqualTo(multiply.Op2.AsLclVar().LclNum));
        });
    }

    [TestCase(GT_MOD, GT_DIV)]
    [TestCase(GT_UMOD, GT_UDIV)]
    public static void RemainderExpansionRecordsClonedSsaUsesAndPreparesOnlyTheDivisionConstant(genTreeOps operation, genTreeOps division)
    {
        WithCompiler(compiler => {
            var definingBlock = new BasicBlock(null, null);
            compiler.compCurBB = new BasicBlock(null, null);
            compiler.lvaTable[1].lvInSsa = true;
            var number = compiler.lvaTable[1].lvPerSsaData.AllocSsaNum();
            compiler.lvaTable[1].GetPerSsaData(number) = new LclSsaVarDsc(definingBlock);
            compiler.lvaTable[1].GetPerSsaData(number).AddUse(definingBlock);
            var dividend = compiler.gtNewLclvNode(TYP_INT, 1);
            dividend.SsaNum = number;
            var divisor = compiler.gtNewIconNode(TYP_INT, 3);
            var remainder = compiler.gtNewBinaryNode(operation, TYP_INT, dividend, divisor);
            var result = compiler.fgMorphModToSubMulDiv(remainder);
            Assert.That(result.Oper, Is.EqualTo(GT_SUB));
            Assert.That(remainder.Oper, Is.EqualTo(division));
            Assert.That(compiler.lvaTable[1].GetPerSsaData(number).NumUses, Is.EqualTo(3));
            Assert.That(compiler.lvaTable[1].GetPerSsaData(number).HasGlobalUse, Is.True);
            Assert.That(compiler.lvaTable[1].GetPerSsaData(number).HasPhiUse, Is.False);
            Assert.That(remainder.Op2.Flags & GTF_DONT_CSE,
                Is.EqualTo(Configuration.TARGET_WASM || Configuration.TARGET_ARM ? GTF_EMPTY : GTF_DONT_CSE));
            Assert.That(divisor.Flags & GTF_DONT_CSE, Is.EqualTo(GTF_EMPTY));
        });
    }

    [Test]
    public static void SsaUseRecordingIgnoresDefinitionsButVisitsTheirOperands()
    {
        WithCompiler(compiler => {
            var block = new BasicBlock(null, null);
            compiler.lvaTable[1].lvInSsa = true;
            var number = compiler.lvaTable[1].lvPerSsaData.AllocSsaNum();
            compiler.lvaTable[1].GetPerSsaData(number) = new LclSsaVarDsc(block);
            var load = compiler.gtNewLclvNode(TYP_INT, 1);
            load.SsaNum = number;
            var assignment = compiler.gtNewStoreLclVarNode(1, load);
            assignment.SsaNum = number;
            compiler.optRecordSsaUses(assignment, block);
            Assert.That(compiler.lvaTable[1].GetPerSsaData(number).NumUses, Is.EqualTo(1));
            Assert.That(compiler.lvaTable[1].GetPerSsaData(number).HasGlobalUse, Is.False);
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsFieldStatic(ICorJitInfo* info, CORINFO_FIELD_STRUCT_* handle) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsInstanceFieldStatic(ICorJitInfo* info, CORINFO_FIELD_STRUCT_* handle) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetCoreClrEEInfo(ICorJitInfo* info, CORINFO_EE_INFO* eeInfo)
    {
        *eeInfo = new CORINFO_EE_INFO { targetAbi = CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI };
    }

    private static void WithCompiler(Action<Compiler> action, bool minOpts = false)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(minOpts);
        compiler.opts.compFlags |= CLFLG_TREETRANS;
        compiler.fgGlobalMorph = true;
        compiler.lvaTable = [
            new LclVarDsc { Type = TYP_LONG },
            new LclVarDsc { Type = TYP_INT },
            new LclVarDsc { Type = TYP_DOUBLE },
        ];
        compiler.lvaCount = 3;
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
