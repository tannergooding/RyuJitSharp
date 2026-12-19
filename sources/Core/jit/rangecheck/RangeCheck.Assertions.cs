// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using static RyuJitSharp.Compiler.optOp1Kind;
using static RyuJitSharp.Compiler.optAssertionKind;
using static RyuJitSharp.Compiler.optOp2Kind;

namespace RyuJitSharp;

public sealed partial class RangeCheck
{
    private struct ReachingAssertionRangeVisitor : Compiler.IAssertionVisitor<ReachingAssertionRangeVisitor>
    {
        private readonly Compiler _compiler;
        private readonly var_types _type;
        private readonly HashSet<ValueNum> _visited;
        private int _budget;

        public Range PhiRange;

        public ReachingAssertionRangeVisitor(
            Compiler compiler, var_types type, int budget, HashSet<ValueNum> visited)
        {
            _compiler = compiler;
            _type = type;
            _budget = budget;
            _visited = visited;
            PhiRange = new Range(new Limit(LimitType.Undef));
        }

        public Compiler.AssertVisit Visit(ValueNum reachingVN, ASSERT_TP? reachingAssertions)
        {
            var edgeRange = reachingVN == ValueNumStore.NoVN
                ? GetRangeFromType(_type)
                : GetRangeFromAssertionsWorker(
                    _compiler, reachingVN, reachingAssertions, --_budget, _visited);
            PhiRange = PhiRange.IsUndef() ? edgeRange : RangeOps.Merge(PhiRange, edgeRange, false);
            return edgeRange.IsConstantRange() && !edgeRange.IsFullRange()
                ? Compiler.AssertVisit.Continue : Compiler.AssertVisit.Abort;
        }
    }

    public static Range GetRange(Compiler comp, GenTree tree, BasicBlock block,
        ASSERT_TP? assertions, bool fast = true, ValueNum preferredBoundVN = ValueNumStore.NoVN)
    {
        var budget = 256;
        if (Configuration.DEBUG && comp.compStressCompile(Compiler.STRESS_GET_RANGE, 50))
        {
            fast = false;
            budget *= 16;
        }

        if (fast)
        {
            return GetRangeFromAssertions(comp, tree,
                BitVecOps.MaybeUninit(assertions) ? block.bbAssertionIn : assertions);
        }

        return comp.GetRangeCheck(budget).TryGetRange(block, tree, out var range, preferredBoundVN)
            ? range : new(new(LimitType.Unknown));
    }

    public static Range GetRangeFromType(var_types type) => type switch
    {
        TYP_UBYTE => new(new(LimitType.Constant, 0), new(LimitType.Constant, byte.MaxValue)),
        TYP_BYTE => new(new(LimitType.Constant, sbyte.MinValue), new(LimitType.Constant, sbyte.MaxValue)),
        TYP_USHORT => new(new(LimitType.Constant, 0), new(LimitType.Constant, ushort.MaxValue)),
        TYP_SHORT => new(new(LimitType.Constant, short.MinValue), new(LimitType.Constant, short.MaxValue)),
        TYP_INT => new(new(LimitType.Constant, int.MinValue), new(LimitType.Constant, int.MaxValue)),
        _ => new(new(LimitType.Unknown)),
    };

    public static Range GetRangeFromAssertions(Compiler comp, GenTree tree, ASSERT_TP? assertions, int budget = 10)
    {
        var type = tree.Type;
        if (!varTypeIsIntegral(type))
        {
            return new(new(LimitType.Unknown));
        }

        var store = comp.vnStore;
        assert(store is not null);
        var vn = store.VNNormalValue(tree._vnPair.Conservative);
        return vn == ValueNumStore.NoVN
            ? GetRangeFromType(type)
            : GetRangeFromAssertionsWorker(comp, vn, assertions, budget, []);
    }

    public static Range GetRangeFromAssertions(Compiler comp, ValueNum vn, ASSERT_TP? assertions,
        int budget = 10, ValueNum preferredBoundVN = ValueNumStore.NoVN)
    {
        if (vn == ValueNumStore.NoVN)
        {
            return new(new(LimitType.Unknown));
        }

        var range = GetRangeFromAssertionsWorker(comp, vn, assertions, budget, []);
        if (preferredBoundVN != ValueNumStore.NoVN)
        {
            var store = comp.vnStore;
            assert(store is not null);
            if (range.LowerLimit.IsUnknown)
            {
                range = GetRangeFromType(store.TypeOfVN(vn));
            }

            MergeEdgeAssertions(comp, vn, preferredBoundVN, assertions, ref range);
        }

        return range;
    }

    private static Range GetRangeFromAssertionsWorker(
        Compiler comp, ValueNum vn, ASSERT_TP? assertions, int budget, HashSet<ValueNum> visited)
    {
        assert(vn != ValueNumStore.NoVN);
        var store = comp.vnStore;
        assert(store is not null);
        var type = store.TypeOfVN(vn);
        var result = GetRangeFromType(type);
        if (budget <= 0)
        {
            return result;
        }

        if (varTypeIsGC(type))
        {
            return Configuration.TARGET_64BIT
                ? new(new(LimitType.Unknown))
                : GetRangeFromType(TYP_INT);
        }

        if (store.IsVNConstant(vn))
        {
            return store.IsVNIntegralConstant(vn, out int constant)
                ? new(new(LimitType.Constant, constant))
                : new(new(LimitType.Unknown));
        }

        if (varTypeIsFloating(type))
        {
            // Integer ranges don't describe floating point values (e.g. int->float casts may round).
            return new(new(LimitType.Unknown));
        }

        var app = new VNFuncApp();
        if (store.GetVNFunc(vn, ref app))
        {
            if (Configuration.FEATURE_HW_INTRINSICS)
            {
                var intrinsic = default(NamedIntrinsic);
                var simdSize = 0;
                var simdBaseType = TYP_UNDEF;
                if (store.IsVNHWIntrinsicFunc(vn, ref app, ref intrinsic, ref simdSize, ref simdBaseType))
                {
                    if (HWIntrinsicInfo.ReturnsBoolean(intrinsic))
                    {
                        result = new(new(LimitType.Constant, 0), new(LimitType.Constant, 1));
                    }
                    else if (HWIntrinsicInfo.ReturnsScalarT(intrinsic) && varTypeIsSmall(simdBaseType))
                    {
                        result = GetRangeFromType(simdBaseType);
                    }
                }
            }
            switch (app.Func)
            {
                case VNF_Cast:
                {
                    store.GetCastOperFromVN(app.GetArg(1), out var toType, out var sourceUnsigned);
                    var fromVN = app.GetArg(0);
                    var fromType = store.TypeOfVN(fromVN);
                    var castFromType = sourceUnsigned ? varTypeToUnsigned(fromType) : fromType;
                    if (sourceUnsigned && varTypeIsSigned(fromType) && (fromType.Size < TYP_INT.Size))
                    {
                        castFromType = varTypeToUnsigned(fromType.ActualType);
                    }

                    var widensToSmallUnsigned = varTypeIsUnsigned(toType) &&
                        (toType.Size < TYP_INT.Size) && varTypeIsSigned(castFromType);
                    result = (castFromType.Size < toType.Size) && !widensToSmallUnsigned
                        ? GetRangeFromType(castFromType)
                        : GetRangeFromType(toType is TYP_UINT ? TYP_INT : toType);
                    var sourceRange = GetRangeFromAssertionsWorker(comp, fromVN, assertions, --budget, visited);
                    if (sourceRange.IsConstantRange())
                    {
                        if (!result.IsConstantRange())
                        {
                            if (!sourceUnsigned || (sourceRange.LowerLimit.Constant >= 0))
                            {
                                result = sourceRange;
                            }
                        }
                        else if ((sourceRange.LowerLimit.Constant >= result.LowerLimit.Constant) &&
                            (sourceRange.UpperLimit.Constant <= result.UpperLimit.Constant))
                        {
                            result = sourceRange;
                        }
                    }
                    break;
                }

                case VNF_NEG:
                {
                    var operand = GetRangeFromAssertionsWorker(comp, app.GetArg(0), assertions, --budget, visited);
                    var negated = RangeOps.Negate(operand);
                    result = negated.IsConstantRange() ? negated : result;
                    break;
                }

                case VNF_LSH:
                case VNF_ADD:
                case VNF_MUL:
                case VNF_SUB:
                case VNF_AND:
                case VNF_OR:
                case VNF_RSH:
                case VNF_RSZ:
                case VNF_UMOD:
                case VNF_UDIV:
                {
                    var left = GetRangeFromAssertionsWorker(comp, app.GetArg(0), assertions, --budget, visited);
                    var right = GetRangeFromAssertionsWorker(comp, app.GetArg(1), assertions, --budget, visited);
                    if (varTypeIsLong(type) && (app.Func is VNF_LSH or VNF_RSH or VNF_RSZ))
                    {
                        if (app.Func is VNF_LSH || !right.IsSingleValueConstant(out var amount) ||
                            (amount < (app.Func is VNF_RSZ ? 33 : 32)) || (amount >= 64))
                        {
                            return new(new(LimitType.Unknown));
                        }

                        if (app.Func is VNF_RSH)
                        {
                            result = GetRangeFromType(TYP_INT);
                            break;
                        }

                        left = new(new(LimitType.Constant, 0), new(LimitType.Constant, int.MaxValue));
                        right = new(new(LimitType.Constant, amount - 33));
                    }

                    Range computed;
                    switch (app.Func)
                    {
                        case VNF_ADD:
                        {
                            computed = RangeOps.Add(left, right);
                            break;
                        }

                        case VNF_MUL:
                        {
                            computed = RangeOps.Multiply(left, right);
                            break;
                        }

                        case VNF_SUB:
                        {
                            computed = RangeOps.Subtract(left, right);
                            break;
                        }

                        case VNF_AND:
                        {
                            computed = RangeOps.And(left, right);
                            break;
                        }

                        case VNF_OR:
                        {
                            computed = RangeOps.Or(left, right);
                            break;
                        }

                        case VNF_LSH:
                        {
                            computed = RangeOps.ShiftLeft(left, right);
                            break;
                        }

                        case VNF_RSH:
                        {
                            computed = RangeOps.ShiftRight(left, right, false);
                            break;
                        }

                        case VNF_RSZ:
                        {
                            computed = RangeOps.ShiftRight(left, right, true);
                            break;
                        }

                        case VNF_UMOD:
                        {
                            computed = RangeOps.UnsignedMod(left, right);
                            break;
                        }

                        case VNF_UDIV:
                        {
                            computed = RangeOps.UnsignedDivide(left, right);
                            break;
                        }

                        default:
                        {
                            JitExceptionHelpers.ThrowInvalidOperationException();
                            return default;
                        }
                    }
                    result = computed.IsConstantRange() ? computed : result;
                    break;
                }

                case VNF_MDARR_LENGTH:
                case VNF_ARR_LENGTH:
                {
                    result = new(new(LimitType.Constant, 0), new(LimitType.Constant, CORINFO_Array_MaxLength));
                    break;
                }

                case VNF_GT:
                case VNF_GT_UN:
                case VNF_GE:
                case VNF_GE_UN:
                case VNF_LT:
                case VNF_LT_UN:
                case VNF_LE:
                case VNF_LE_UN:
                case VNF_EQ:
                case VNF_NE:
                {
                    result = new(new(LimitType.Constant, 0), new(LimitType.Constant, 1));
                    var left = GetRangeFromAssertionsWorker(comp, app.GetArg(0), assertions, --budget, visited);
                    var right = GetRangeFromAssertionsWorker(comp, app.GetArg(1), assertions, --budget, visited);
                    if (left.IsConstantRange() && right.IsConstantRange())
                    {
                        var unsigned = app.Func is VNF_GT_UN or VNF_GE_UN or VNF_LT_UN or VNF_LE_UN;
                        var op = app.Func switch
                        {
                            VNF_GT_UN => GT_GT,
                            VNF_GE_UN => GT_GE,
                            VNF_LT_UN => GT_LT,
                            VNF_LE_UN => GT_LE,
                            _ => (genTreeOps)app.Func,
                        };
                        result = RangeOps.EvalRelop(op, unsigned, left, right);

                        var op1VN = app.GetArg(0);
                        var op2VN = app.GetArg(1);
                        var base1 = op1VN;
                        var base2 = op2VN;
                        var constant1 = 0;
                        var constant2 = 0;
                        if (!result.IsSingleValueConstant(out _))
                        {
                            _ = store.IsVNBinFuncWithConst(op1VN, VNF_ADD, ref base1, ref constant1);
                            _ = store.IsVNBinFuncWithConst(op2VN, VNF_ADD, ref base2, ref constant2);

                            if ((base1 != base2) && (base1 == op2VN))
                            {
                                base2 = op2VN;
                                constant2 = 0;
                            }
                            else if ((base1 != base2) && (base2 == op1VN))
                            {
                                base1 = op1VN;
                                constant1 = 0;
                            }
                        }

                        if (!result.IsSingleValueConstant(out _) && (base1 == base2) &&
                            (store.TypeOfVN(base1) is TYP_INT))
                        {
                            var baseRange = (base1 == op1VN) ? left : right;
                            if ((base1 != op1VN) && (base1 != op2VN))
                            {
                                baseRange = GetRangeFromAssertionsWorker(
                                    comp, base1, assertions, --budget, []);
                            }

                            if (baseRange.IsConstantRange())
                            {
                                var minimumConstant = constant1 < constant2 ? constant1 : constant2;
                                var maximumConstant = constant1 > constant2 ? constant1 : constant2;
                                var lower = (long)baseRange.LowerLimit.Constant + minimumConstant;
                                var upper = (long)baseRange.UpperLimit.Constant + maximumConstant;
                                if ((lower >= (unsigned ? 0 : int.MinValue)) && (upper <= int.MaxValue))
                                {
                                    result = RangeOps.EvalRelop(
                                        op, false,
                                        new(new(LimitType.Constant, constant1)),
                                        new(new(LimitType.Constant, constant2)));
                                }
                            }
                        }
                    }
                    break;
                }

                case VNF_HWI_Vector_ExtractMostSignificantBits when Configuration.FEATURE_HW_INTRINSICS:
                case VNF_HWI_X86Base_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX512_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                {
                    var baseType = TYP_UNDEF;
                    var size = store.GetVNHWIntrinsicSizeAndBaseType(app, ref baseType);
                    var count = size / baseType.Size;
                    if (count <= 16)
                    {
                        result = new(new(LimitType.Constant, 0), new(LimitType.Constant, (1 << count) - 1));
                    }
                    break;
                }

                case VNF_HWI_AVX2_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_TrailingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_X64_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_X64_TrailingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_X86Base_PopCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_X86Base_X64_PopCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_ArmBase_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_ARM64:
                case VNF_HWI_ArmBase_Arm64_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_ARM64:
                case VNF_HWI_ArmBase_Arm64_LeadingSignCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_ARM64:
                case VNF_LeadingZeroCount:
                case VNF_TrailingZeroCount:
                case VNF_PopCount:
                {
                    var baseType = store.TypeOfVN(app.GetArg(0));
                    result = new(new(LimitType.Constant, 0),
                        new(LimitType.Constant, varTypeIsLong(baseType) ? 64 : 32));
                    break;
                }
            }
        }

        if (result.IsSingleValueConstant(out _))
        {
            return result;
        }

        var visitor = new ReachingAssertionRangeVisitor(comp, type, budget, visited);

        if (store.IsPhiDef(vn) && visited.Add(vn) &&
            (comp.optVisitReachingAssertions(vn, ref visitor) is Compiler.AssertVisit.Continue) &&
            !visitor.PhiRange.IsUndef())
        {
            assert(visitor.PhiRange.IsConstantRange());
            result = visitor.PhiRange;
        }

        MergeEdgeAssertionsWorker(comp, vn, ValueNumStore.NoVN, assertions, ref result,
            false, Math.Min(3, budget), visited);
        return result.IsConstantRange() ? result : new(new(LimitType.Unknown));
    }

    private static Limit TightenLimit(Limit first, Limit second, ValueNum preferredBound, bool isLower)
    {
        if (first.IsUndef || second.IsUndef)
        {
            return first.IsUndef ? second : first;
        }

        if (first.IsUnknown || second.IsUnknown)
        {
            return first.IsUnknown ? second : first;
        }

        if (first.IsDependent || second.IsDependent)
        {
            return first.IsDependent ? second : first;
        }

        if (first.IsConstant && second.IsConstant)
        {
            return isLower
                ? (first.Constant > second.Constant ? first : second)
                : (first.Constant < second.Constant ? first : second);
        }

        if (first.IsBinOpArray && second.IsBinOpArray)
        {
            if ((first.VN == preferredBound) && (second.VN != preferredBound))
            {
                return first;
            }

            if ((second.VN == preferredBound) && (first.VN != preferredBound))
            {
                return second;
            }

            return isLower
                ? (first.Constant > second.Constant ? first : second)
                : (first.Constant < second.Constant ? first : second);
        }

        if (first.IsConstant)
        {
            (first, second) = (second, first);
        }

        assert(first.IsBinOpArray && second.IsConstant);
        return (first.VN != preferredBound) || isLower ? second : first;
    }

    private static void MergeEdgeAssertions(Compiler comp, ValueNum vn, ValueNum preferredBound,
        ASSERT_TP? assertions, ref Range range, bool canUseCheckedBounds = true)
    {
        MergeEdgeAssertionsWorker(comp, vn, preferredBound, assertions, ref range,
            canUseCheckedBounds, 3, []);
    }
}
