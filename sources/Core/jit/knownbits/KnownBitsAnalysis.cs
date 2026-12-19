// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
//
// Based on the RyuJIT known-bits analysis from dotnet/runtime.

using System;
using System.Collections.Generic;
using static RyuJitSharp.Compiler.optAssertionKind;
using static RyuJitSharp.Compiler.optOp1Kind;
using static RyuJitSharp.Compiler.optOp2Kind;
using static RyuJitSharp.Globals;
using static RyuJitSharp.VNFunc;

namespace RyuJitSharp;

internal sealed class KnownBitsAnalysis
{
    private const int Budget = 16;
    private const int MaxPhiDepth = 3;

    private readonly Compiler _compiler;
    private readonly ValueNumStore _vnStore;
    private int _budget;
    private readonly int _phiDepth;
    private int _maxPhiDepth;
    private bool _followVNAssertions;

    private struct Bounds
    {
        public APInt UMin;
        public APInt UMax;
        public APInt SMin;
        public APInt SMax;

        public Bounds(KnownBits known)
        {
            UMin = known.GetMinValue();
            UMax = known.GetMaxValue();
            SMin = known.GetSignedMinValue();
            SMax = known.GetSignedMaxValue();
        }

        public readonly bool IsUnknown() =>
            UMin.IsZero() && UMax.IsAllOnes() && SMin.IsMinSignedValue() && SMax.IsMaxSignedValue();

        public void IntersectWith(Bounds other)
        {
            UMin = APInt.UnsignedMax(UMin, other.UMin);
            UMax = APInt.UnsignedMin(UMax, other.UMax);
            SMin = APInt.SignedMax(SMin, other.SMin);
            SMax = APInt.SignedMin(SMax, other.SMax);
        }

        public void ApplyRelop(Compiler.optAssertionKind kind, Bounds other)
        {
            switch (kind)
            {
                case OAK_EQUAL:
                {
                    UMin = APInt.UnsignedMax(UMin, other.UMin);
                    UMax = APInt.UnsignedMin(UMax, other.UMax);
                    SMin = APInt.SignedMax(SMin, other.SMin);
                    SMax = APInt.SignedMin(SMax, other.SMax);
                    break;
                }

                case OAK_LT_UN:
                {
                    if (!other.UMax.IsZero())
                    {
                        UMax = APInt.UnsignedMin(UMax, other.UMax - 1UL);
                    }

                    break;
                }

                case OAK_LE_UN:
                {
                    UMax = APInt.UnsignedMin(UMax, other.UMax);
                    break;
                }

                case OAK_GT_UN:
                {
                    if (!other.UMin.IsAllOnes())
                    {
                        UMin = APInt.UnsignedMax(UMin, other.UMin + 1UL);
                    }

                    break;
                }

                case OAK_GE_UN:
                {
                    UMin = APInt.UnsignedMax(UMin, other.UMin);
                    break;
                }

                case OAK_LT:
                {
                    if (!other.SMax.IsMinSignedValue())
                    {
                        SMax = APInt.SignedMin(SMax, other.SMax - 1UL);
                    }

                    break;
                }

                case OAK_LE:
                {
                    SMax = APInt.SignedMin(SMax, other.SMax);
                    break;
                }

                case OAK_GT:
                {
                    if (!other.SMin.IsMaxSignedValue())
                    {
                        SMin = APInt.SignedMax(SMin, other.SMin + 1UL);
                    }

                    break;
                }

                case OAK_GE:
                {
                    SMin = APInt.SignedMax(SMin, other.SMin);
                    break;
                }

                case OAK_NOT_EQUAL:
                {
                    if (other.UMin == other.UMax)
                    {
                        var constant = other.UMin;
                        if ((UMin == constant) && UMin.UnsignedLessThan(UMax))
                        {
                            UMin += new APInt(UMin.GetBitWidth(), 1);
                        }
                        else if ((UMax == constant) && UMin.UnsignedLessThan(UMax))
                        {
                            UMax -= new APInt(UMax.GetBitWidth(), 1);
                        }

                        if ((SMin == constant) && SMin.SignedLessThan(SMax))
                        {
                            SMin += new APInt(SMin.GetBitWidth(), 1);
                        }
                        else if ((SMax == constant) && SMin.SignedLessThan(SMax))
                        {
                            SMax -= new APInt(SMax.GetBitWidth(), 1);
                        }
                    }

                    break;
                }

                default:
                {
                    break;
                }
            }
        }

        public void Normalize()
        {
            if (UMax.IsNonNegative() || UMin.IsNegative())
            {
                SMin = APInt.SignedMax(SMin, UMin);
                SMax = APInt.SignedMin(SMax, UMax);
            }

            if (SMin.IsNonNegative() || SMax.IsNegative())
            {
                UMin = APInt.UnsignedMax(UMin, SMin);
                UMax = APInt.UnsignedMin(UMax, SMax);
                SMin = APInt.SignedMax(SMin, UMin);
                SMax = APInt.SignedMin(SMax, UMax);
            }
        }
    }

    private struct PhiAssertionVisitor : Compiler.IAssertionVisitor<PhiAssertionVisitor>
    {
        private readonly KnownBitsAnalysis _analysis;
        private readonly int _width;

        public PhiAssertionVisitor(KnownBitsAnalysis analysis, int width)
        {
            _analysis = analysis;
            _width = width;
            Result = new KnownBits(width);
        }

        public KnownBits Result;

        public Compiler.AssertVisit Visit(ValueNum reachingVN, ASSERT_TP? reachingAssertions)
        {
            Result = Result.IntersectWith(_analysis.Compute(reachingVN, _width, reachingAssertions, out _));
            return Result.IsUnknown() ? Compiler.AssertVisit.Abort : Compiler.AssertVisit.Continue;
        }
    }

    public KnownBitsAnalysis(Compiler compiler, int phiDepth = 0)
    {
        _compiler = compiler;
        _vnStore = compiler.vnStore ?? throw new InvalidOperationException("Value numbering is unavailable.");
        _budget = Budget;
        _phiDepth = phiDepth;
        _maxPhiDepth = MaxPhiDepth;
        _followVNAssertions = true;

        if (Configuration.DEBUG && compiler.compStressCompile(Compiler.STRESS_KNOWNBITS_BUDGET, 50))
        {
            _budget *= 16;
            _maxPhiDepth *= 4;
        }
    }

    public RelopEvaluationResult EvalRelop(GenTreeOp relop, ASSERT_TP? assertions)
    {
        assert(relop.Oper.IsCompare);
        var op1 = relop.Op1;
        var op2 = relop.Op2;
        var width = GetWidth(op1.Type);
        if ((width == 0) || (GetWidth(op2.Type) != width) || !op2.Oper.IsIntegralConst || op2.IsIconHandle())
        {
            return RelopEvaluationResult.Unknown;
        }

        var op1VN = _compiler.optConservativeNormalVN(op1);
        if ((relop.Oper is GT_EQ or GT_NE) &&
            !(Configuration.DEBUG && _compiler.compStressCompile(Compiler.STRESS_KNOWNBITS_RELOPS, 50)))
        {
            var funcApp = new VNFuncApp();
            if (!_vnStore.GetVNFunc(op1VN, ref funcApp) ||
                !funcApp.FuncIs(
                    VNF_AND,
                    VNF_OR,
                    VNF_XOR,
                    VNF_Cast,
                    VNF_CastOvf,
                    VNF_LSH,
                    VNF_RSH,
                    VNF_RSZ,
                    VNF_UMOD,
                    VNF_ARR_LENGTH,
                    VNF_MDArrLength,
                    VNF_LeadingZeroCount,
                    VNF_TrailingZeroCount,
                    VNF_PopCount))
            {
                if ((width != 64) || !_compiler.optAssertionHasAssertionsForVN(op1VN))
                {
                    return RelopEvaluationResult.Unknown;
                }
            }
        }

        var known1 = Compute(op1VN, width, assertions, out var bounds1);
        if (known1.IsUnknown() && bounds1.IsUnknown())
        {
            return RelopEvaluationResult.Unknown;
        }

        var constant = new APInt(width, unchecked((ulong)op2.AsIntConCommon().IntegralValue));
        var known2 = KnownBits.MakeConstant(constant);
        var bounds2 = new Bounds(known2);
        if (relop.Oper is GT_EQ or GT_NE)
        {
            var isEqual = KnownBits.Equal(known1, known2);
            if ((isEqual == RelopEvaluationResult.Unknown) &&
                (constant.UnsignedLessThan(bounds1.UMin) || constant.UnsignedGreaterThan(bounds1.UMax) ||
                 constant.SignedLessThan(bounds1.SMin) || constant.SignedGreaterThan(bounds1.SMax)))
            {
                isEqual = RelopEvaluationResult.False;
            }

            if ((isEqual == RelopEvaluationResult.Unknown) || (relop.Oper is GT_EQ))
            {
                return isEqual;
            }

            return isEqual == RelopEvaluationResult.True
                ? RelopEvaluationResult.False
                : RelopEvaluationResult.True;
        }

        var swap = relop.Oper is GT_GT or GT_GE;
        var isStrict = relop.Oper is GT_LT or GT_GT;
        var low = swap ? bounds2 : bounds1;
        var high = swap ? bounds1 : bounds2;
        if (relop.IsUnsigned)
        {
            if (isStrict
                    ? low.UMax.UnsignedLessThan(high.UMin)
                    : low.UMax.UnsignedLessThanOrEqual(high.UMin))
            {
                return RelopEvaluationResult.True;
            }

            if (isStrict
                    ? low.UMin.UnsignedGreaterThanOrEqual(high.UMax)
                    : low.UMin.UnsignedGreaterThan(high.UMax))
            {
                return RelopEvaluationResult.False;
            }
        }
        else
        {
            if (isStrict
                    ? low.SMax.SignedLessThan(high.SMin)
                    : low.SMax.SignedLessThanOrEqual(high.SMin))
            {
                return RelopEvaluationResult.True;
            }

            if (isStrict
                    ? low.SMin.SignedGreaterThanOrEqual(high.SMax)
                    : low.SMin.SignedGreaterThan(high.SMax))
            {
                return RelopEvaluationResult.False;
            }
        }

        return RelopEvaluationResult.Unknown;
    }

    public bool IsInRange(GenTree tree, long low, long high, ASSERT_TP? assertions)
    {
        if (!ComputeBounds(tree, assertions, out var bounds))
        {
            return false;
        }

        var width = bounds.SMin.GetBitWidth();
        assert((width == 64) ||
            ((low >= int.MinValue) && (low <= int.MaxValue) && (high >= int.MinValue) && (high <= int.MaxValue)));
        return bounds.SMin.SignedGreaterThanOrEqual(new APInt(width, unchecked((ulong)low))) &&
            bounds.SMax.SignedLessThanOrEqual(new APInt(width, unchecked((ulong)high)));
    }

    public bool IsAlwaysLessUnsigned(GenTree op1, GenTree op2, ASSERT_TP? assertions)
    {
        if (GetWidth(op1.Type) != GetWidth(op2.Type) ||
            !ComputeBounds(op2, assertions, out var bounds2) || bounds2.UMin.IsZero() ||
            !ComputeBounds(op1, assertions, out var bounds1))
        {
            return false;
        }

        return bounds1.UMax.UnsignedLessThan(bounds2.UMin);
    }

    private static int GetWidth(var_types type) => genActualType(type) switch
    {
        TYP_INT => 32,
        TYP_LONG => 64,
        _ => 0,
    };

    private KnownBits Compute(ValueNum vn, int width, ASSERT_TP? assertions, out Bounds bounds)
    {
        assert((width == 32) || (width == 64));
        var known = new KnownBits(width);
        var vnType = vn == ValueNumStore.NoVN ? TYP_UNDEF : _vnStore.TypeOfVN(vn);
        var isDone = GetWidth(vnType) != width;
        if (!isDone && _vnStore.IsVNConstant(vn))
        {
            if (_vnStore.IsVNIntegralConstant(vn, out long constant))
            {
                known = KnownBits.MakeConstant(new APInt(width, unchecked((ulong)constant)));
            }

            isDone = true;
        }

        if (isDone || (_budget <= 0))
        {
            bounds = new Bounds(known);
            return known;
        }

        _budget--;
        if (varTypeIsSmall(vnType) && varTypeIsUnsigned(vnType))
        {
            known.Zero.SetBitsFrom((int)(genTypeSize(vnType) * BITS_PER_BYTE));
        }

        var signExtensionBits = (varTypeIsSmall(vnType) && !varTypeIsUnsigned(vnType))
            ? (int)(genTypeSize(vnType) * BITS_PER_BYTE)
            : 0;
        var functionBounds = new Bounds(new KnownBits(width));
        var funcApp = new VNFuncApp();
        if (_vnStore.GetVNFunc(vn, ref funcApp))
        {
            known = known.UnionWith(ComputeForFunc(funcApp, width, assertions, out functionBounds));
            if (funcApp.FuncIs(VNF_Cast, VNF_CastOvf))
            {
                _vnStore.GetCastOperFromVN(funcApp.GetArg(1), out var castToType, out var sourceIsUnsigned);
                var sourceWidth = GetWidth(_vnStore.TypeOfVN(funcApp.GetArg(0)));
                if (varTypeIsSmall(castToType) && !varTypeIsUnsigned(castToType))
                {
                    signExtensionBits = (int)(genTypeSize(castToType) * BITS_PER_BYTE);
                }
                else if ((sourceWidth != 0) && (sourceWidth < width) && !sourceIsUnsigned)
                {
                    signExtensionBits = sourceWidth;
                }
            }
        }
        else if (_vnStore.IsPhiDef(vn))
        {
            known = known.UnionWith(ComputeForPhi(vn, width));
        }

        bounds = new Bounds(known);
        if ((signExtensionBits != 0) && (signExtensionBits < width))
        {
            bounds.SMin = APInt.SignedMax(
                bounds.SMin,
                APInt.GetSignedMinValue(signExtensionBits).SignExtend(width));
            bounds.SMax = APInt.SignedMin(
                bounds.SMax,
                APInt.GetSignedMaxValue(signExtensionBits).SignExtend(width));
            bounds.Normalize();
        }

        if (!functionBounds.IsUnknown())
        {
            bounds.IntersectWith(functionBounds);
            bounds.Normalize();
            if (bounds.UMin.UnsignedLessThanOrEqual(bounds.UMax))
            {
                known = known.UnionWith(KnownBitsRange.ToKnownBits(bounds.UMin, bounds.UMax));
            }
        }

        MergeAssertions(vn, width, assertions, ref known, ref bounds);
        if (known.HasConflict())
        {
            known.ResetAll();
            bounds = new Bounds(known);
        }

        bounds.IntersectWith(new Bounds(known));
        return known;
    }

    private KnownBits Compute(ValueNum vn, int width, ASSERT_TP? assertions) =>
        Compute(vn, width, assertions, out _);

    private KnownBits ComputeForPhi(ValueNum vn, int width)
    {
        var cache = _compiler.optKnownBitsPhiCache ??= [];
        if (cache.TryGetValue(vn, out var cached))
        {
            assert(cached.GetBitWidth() == width);
            return cached.HasConflict() ? new KnownBits(width) : cached;
        }

        if (_phiDepth >= _maxPhiDepth)
        {
            return new KnownBits(width);
        }

        var result = new KnownBits(width);
        result.SetAllConflict();
        cache[vn] = result;

        var analysis = new KnownBitsAnalysis(_compiler, _phiDepth + 1);
        var visitor = new PhiAssertionVisitor(analysis, width);
        if ((_compiler.optVisitReachingAssertions(vn, ref visitor) is not Compiler.AssertVisit.Continue) ||
            visitor.Result.HasConflict())
        {
            visitor.Result.ResetAll();
        }

        cache[vn] = visitor.Result;
        return visitor.Result;
    }

    private KnownBits ComputeForFunc(
        VNFuncApp funcApp, int width, ASSERT_TP? assertions, out Bounds bounds)
    {
        var known = new KnownBits(width);
        bounds = new Bounds(new KnownBits(width));
        var func = funcApp.Func;
        if (ValueNumStore.VNFuncIsComparison(func))
        {
            known.Zero.SetBitsFrom(1);
            return known;
        }

        switch (func)
        {
            case VNF_ARR_LENGTH:
            case VNF_MDArrLength:
            case VNF_MDARR_LENGTH:
            {
                var maxArrayLength = new APInt(width, CORINFO_Array_MaxLength);
                bounds.UMin = bounds.SMin = new APInt(width, 0);
                bounds.UMax = bounds.SMax = maxArrayLength;
                known.Zero.SetBitsFrom(31);
                return known;
            }

            case VNF_AND:
            case VNF_OR:
            case VNF_XOR:
            {
                var op1 = Compute(funcApp.GetArg(0), width, assertions);
                var op2 = Compute(funcApp.GetArg(1), width, assertions);
                return func is VNF_AND ? op1 & op2 : func is VNF_OR ? op1 | op2 : op1 ^ op2;
            }

            case VNF_NOT:
            {
                var op1 = Compute(funcApp.GetArg(0), width, assertions, out var bounds1);
                bounds.UMin = ~bounds1.UMax;
                bounds.UMax = ~bounds1.UMin;
                bounds.SMin = ~bounds1.SMax;
                bounds.SMax = ~bounds1.SMin;
                (op1.Zero, op1.One) = (op1.One, op1.Zero);
                return op1;
            }

            case VNF_NEG:
            {
                var op1 = Compute(funcApp.GetArg(0), width, assertions, out var bounds1);
                if (!bounds1.SMin.IsMinSignedValue())
                {
                    bounds.SMin = -bounds1.SMax;
                    bounds.SMax = -bounds1.SMin;
                }

                return KnownBits.Sub(KnownBits.MakeConstant(new APInt(width, 0)), op1);
            }

            case VNF_ADD:
            case VNF_SUB:
            {
                var op1 = Compute(funcApp.GetArg(0), width, assertions, out var bounds1);
                if (!op1.IsUnknown() || !bounds1.IsUnknown())
                {
                    var isAdd = func is VNF_ADD;
                    var op2 = Compute(funcApp.GetArg(1), width, assertions, out var bounds2);
                    var signedLow = isAdd
                        ? bounds1.SMin.SignedAddOverflow(bounds2.SMin, out var signedLowOverflow)
                        : bounds1.SMin.SignedSubtractOverflow(bounds2.SMax, out signedLowOverflow);
                    var signedHigh = isAdd
                        ? bounds1.SMax.SignedAddOverflow(bounds2.SMax, out var signedHighOverflow)
                        : bounds1.SMax.SignedSubtractOverflow(bounds2.SMin, out signedHighOverflow);
                    if (!signedLowOverflow && !signedHighOverflow)
                    {
                        bounds.SMin = signedLow;
                        bounds.SMax = signedHigh;
                    }

                    var unsignedLow = isAdd
                        ? bounds1.UMin.UnsignedAddOverflow(bounds2.UMin, out var unsignedLowOverflow)
                        : bounds1.UMin.UnsignedSubtractOverflow(bounds2.UMax, out unsignedLowOverflow);
                    var unsignedHigh = isAdd
                        ? bounds1.UMax.UnsignedAddOverflow(bounds2.UMax, out var unsignedHighOverflow)
                        : bounds1.UMax.UnsignedSubtractOverflow(bounds2.UMin, out unsignedHighOverflow);
                    if (!unsignedLowOverflow && !unsignedHighOverflow)
                    {
                        bounds.UMin = unsignedLow;
                        bounds.UMax = unsignedHigh;
                    }

                    if (!op1.IsUnknown() && !op2.IsUnknown())
                    {
                        return KnownBits.ComputeForAddSub(isAdd, nsw: false, nuw: false, op1, op2);
                    }
                }

                break;
            }

            case VNF_ADD_OVF:
            case VNF_ADD_UN_OVF:
            case VNF_SUB_OVF:
            case VNF_SUB_UN_OVF:
            {
                var isAdd = func is VNF_ADD_OVF or VNF_ADD_UN_OVF;
                var isUnsigned = func is VNF_ADD_UN_OVF or VNF_SUB_UN_OVF;
                var op1 = Compute(funcApp.GetArg(0), width, assertions);
                var op2 = Compute(funcApp.GetArg(1), width, assertions);
                return KnownBits.ComputeForAddSub(isAdd, nsw: !isUnsigned, nuw: isUnsigned, op1, op2);
            }

            case VNF_MUL:
            case VNF_MUL_OVF:
            case VNF_MUL_UN_OVF:
            {
                var isSelfMultiply = funcApp.GetArg(0) == funcApp.GetArg(1);
                var op1 = Compute(funcApp.GetArg(0), width, assertions);
                var op2 = isSelfMultiply ? op1 : Compute(funcApp.GetArg(1), width, assertions);
                return KnownBitsTracking.ComputeKnownBitsMultiply(
                    op1,
                    op2,
                    nsw: func is VNF_MUL_OVF,
                    nuw: func is VNF_MUL_UN_OVF,
                    selfMultiply: isSelfMultiply);
            }

            case VNF_DIV:
            case VNF_MOD:
            case VNF_UDIV:
            case VNF_UMOD:
            {
                var op1 = Compute(funcApp.GetArg(0), width, assertions);
                var op2 = Compute(funcApp.GetArg(1), width, assertions);
                return func switch
                {
                    VNF_DIV => KnownBits.SignedDivide(op1, op2),
                    VNF_MOD => KnownBits.SignedRemainder(op1, op2),
                    VNF_UDIV => KnownBits.UnsignedDivide(op1, op2),
                    _ => KnownBits.UnsignedRemainder(op1, op2),
                };
            }

            case VNF_LSH:
            case VNF_RSH:
            case VNF_RSZ:
            {
                var amountVN = funcApp.GetArg(1);
                var amountWidth = GetWidth(_vnStore.TypeOfVN(amountVN));
                if (amountWidth == 0)
                {
                    break;
                }

                var amount = Compute(amountVN, amountWidth, assertions);
                if (Configuration.TARGET_MASKS_SHIFTS)
                {
                    amount = amount.Truncate(32) &
                        KnownBits.MakeConstant(new APInt(32, (uint)(width - 1)));
                }
                else if (amount.GetMaxValue().GetZExtValue() >= (ulong)width)
                {
                    break;
                }

                var op1 = Compute(funcApp.GetArg(0), width, assertions);
                return func switch
                {
                    VNF_LSH => KnownBits.ShiftLeft(op1, amount),
                    VNF_RSH => KnownBits.ArithmeticShiftRight(op1, amount),
                    _ => KnownBits.LogicalShiftRight(op1, amount),
                };
            }

            case VNF_Cast:
            case VNF_CastOvf:
            {
                _vnStore.GetCastOperFromVN(funcApp.GetArg(1), out var castToType, out var sourceIsUnsigned);
                if (!varTypeIsIntegral(castToType))
                {
                    break;
                }

                var castBits = (int)(genTypeSize(castToType) * BITS_PER_BYTE);
                var sourceWidth = GetWidth(_vnStore.TypeOfVN(funcApp.GetArg(0)));
                if (sourceWidth == 0)
                {
                    if ((castBits < width) && varTypeIsUnsigned(castToType))
                    {
                        known.Zero.SetBitsFrom(castBits);
                    }

                    break;
                }

                var source = Compute(funcApp.GetArg(0), sourceWidth, assertions, out var sourceBounds);
                var fitBits = Math.Min(castBits, width);
                if (sourceBounds.SMin.IsNonNegative() &&
                    ((sourceWidth - sourceBounds.UMax.CountLeadingZeros()) < fitBits))
                {
                    bounds.UMin = sourceBounds.UMin.ZeroExtendOrTruncate(width);
                    bounds.UMax = sourceBounds.UMax.ZeroExtendOrTruncate(width);
                    bounds.SMin = bounds.UMin;
                    bounds.SMax = bounds.UMax;
                }

                if (castBits < sourceWidth)
                {
                    source = source.Truncate(castBits);
                    if (castBits < width)
                    {
                        source = varTypeIsUnsigned(castToType)
                            ? source.ZeroExtend(width)
                            : source.SignExtend(width);
                    }
                }
                else if (castBits > sourceWidth)
                {
                    source = sourceIsUnsigned ? source.ZeroExtend(width) : source.SignExtend(width);
                }

                if (source.GetBitWidth() != width)
                {
                    break;
                }

                known = source;
                if ((func is VNF_CastOvf) && (sourceIsUnsigned || varTypeIsUnsigned(castToType)))
                {
                    var castMaxBits = varTypeIsUnsigned(castToType) ? castBits : castBits - 1;
                    var sourceMaxBits = sourceIsUnsigned ? sourceWidth : sourceWidth - 1;
                    var maxBits = Math.Min(castMaxBits, sourceMaxBits);
                    if (maxBits < width)
                    {
                        known.Zero.SetBitsFrom(maxBits);
                    }
                }

                return known;
            }

            default:
            {
                break;
            }
        }

        return known;
    }

    private bool ComputeBounds(GenTree tree, ASSERT_TP? assertions, out Bounds bounds)
    {
        var width = GetWidth(tree.Type);
        if (width == 0)
        {
            bounds = default;
            return false;
        }

        bounds = new Bounds(new KnownBits(width));
        var known = Compute(_compiler.optConservativeNormalVN(tree), width, assertions, out bounds);
        return !known.IsUnknown() || !bounds.IsUnknown();
    }

    private void MergeAssertions(
        ValueNum vn, int width, ASSERT_TP? assertions, ref KnownBits known, ref Bounds bounds)
    {
        if (BitVecOps.MaybeUninit(assertions) || !_compiler.optAssertionHasAssertionsForVN(vn))
        {
            return;
        }

        var traits = _compiler.apTraits ?? throw new InvalidOperationException("Assertion traits are unavailable.");
        var mergedKnown = known;
        var mergedBounds = bounds;
        _ = BitVecOps.VisitBits(traits, assertions, bitIndex =>
        {
            var assertion = _compiler.optGetAssertion(GetAssertionIndex((ushort)bitIndex));
            if (!assertion.Op1.KindIs(O1K_VN))
            {
                return true;
            }

            ref readonly var op2 = ref assertion.Op2;
            if (assertion.Op1.VN != vn)
            {
                if (_followVNAssertions && op2.KindIs(O2K_VN_ADD_CNS) && (op2.VN == vn) &&
                    (op2.Cns == 0) && !assertion.KindIs(OAK_NOT_EQUAL))
                {
                    var followVNAssertions = _followVNAssertions;
                    _followVNAssertions = false;
                    KnownBits other;
                    Bounds otherBounds;
                    try
                    {
                        other = Compute(assertion.Op1.VN, width, assertions, out otherBounds);
                    }
                    finally
                    {
                        _followVNAssertions = followVNAssertions;
                    }

                    if (op2.IsVNNeverNegative)
                    {
                        mergedBounds.ApplyRelop(
                            OAK_GE,
                            new Bounds(KnownBits.MakeConstant(new APInt(width, 0))));
                    }

                    mergedBounds.ApplyRelop(SwapRelop(assertion.Kind), otherBounds);
                    if (assertion.KindIs(OAK_EQUAL))
                    {
                        mergedKnown = mergedKnown.UnionWith(other);
                    }
                }

                return true;
            }

            if (op2.KindIs(O2K_CONST_INT) && !op2.HasIconFlag)
            {
                mergedBounds.ApplyRelop(
                    assertion.Kind,
                    new Bounds(KnownBits.MakeConstant(new APInt(width, unchecked((ulong)op2.IntConstant)))));
            }
            else if (_followVNAssertions && op2.KindIs(O2K_VN_ADD_CNS) && (op2.Cns == 0) &&
                !assertion.KindIs(OAK_NOT_EQUAL))
            {
                var followVNAssertions = _followVNAssertions;
                _followVNAssertions = false;
                KnownBits other;
                Bounds otherBounds;
                try
                {
                    other = Compute(op2.VN, width, assertions, out otherBounds);
                }
                finally
                {
                    _followVNAssertions = followVNAssertions;
                }

                if (op2.IsVNNeverNegative)
                {
                    otherBounds.ApplyRelop(
                        OAK_GE,
                        new Bounds(KnownBits.MakeConstant(new APInt(width, 0))));
                    otherBounds.Normalize();
                }

                mergedBounds.ApplyRelop(assertion.Kind, otherBounds);
                if (assertion.KindIs(OAK_EQUAL))
                {
                    mergedKnown = mergedKnown.UnionWith(other);
                }
            }

            return true;
        });

        mergedBounds.Normalize();
        if (mergedBounds.UMin.UnsignedLessThanOrEqual(mergedBounds.UMax))
        {
            mergedKnown = mergedKnown.UnionWith(KnownBitsRange.ToKnownBits(mergedBounds.UMin, mergedBounds.UMax));
        }

        known = mergedKnown;
        bounds = mergedBounds;
    }

    private static Compiler.optAssertionKind SwapRelop(Compiler.optAssertionKind kind) => kind switch
    {
        OAK_LT => OAK_GT,
        OAK_LT_UN => OAK_GT_UN,
        OAK_LE => OAK_GE,
        OAK_LE_UN => OAK_GE_UN,
        OAK_GT => OAK_LT,
        OAK_GT_UN => OAK_LT_UN,
        OAK_GE => OAK_LE,
        OAK_GE_UN => OAK_LE_UN,
        OAK_EQUAL or OAK_NOT_EQUAL => kind,
        _ => throw new InvalidOperationException($"Unexpected relop assertion: {kind}."),
    };
}
