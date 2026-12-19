// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace RyuJitSharp;

public sealed partial class ValueNumStore
{
    public enum VNVisit
    {
        Continue,
        Abort,
    }

    public ValueNum VNForPhiDef(var_types type, int lclNum, int ssaDef, ReadOnlySpan<int> ssaArgs)
    {
        var chunk = GetAllocChunk(type, ChunkExtraAttribs.CEA_PhiDef);
        var offset = chunk.AllocVN();
        ((VNPhiDef[])chunk.Defs)[offset] = new(lclNum, ssaDef, ssaArgs.ToArray());
        return unchecked(chunk.BaseVN + offset);
    }

    public bool GetPhiDef(ValueNum vn, ref VNPhiDef phiDef)
    {
        if (vn == NoVN)
        {
            return false;
        }

        var chunk = _chunks[GetChunkNum(vn)];
        var offset = ChunkOffset(vn);
        assert(offset < chunk.NumUsed);
        if (chunk.Attribs == ChunkExtraAttribs.CEA_PhiDef)
        {
            phiDef = ((VNPhiDef[])chunk.Defs)[offset];
            return true;
        }

        return false;
    }

    public bool IsPhiDef(ValueNum vn)
    {
        if (vn == NoVN)
        {
            return false;
        }

        var chunk = _chunks[GetChunkNum(vn)];
        assert(ChunkOffset(vn) < chunk.NumUsed);
        return chunk.Attribs == ChunkExtraAttribs.CEA_PhiDef;
    }

    public ValueNum VNPhiDefToVN(in VNPhiDef phiDef, int ssaArgNum)
        => _compiler.lvaGetDesc(phiDef.LclNum).GetPerSsaData(phiDef.SsaArgs.Span[ssaArgNum])._vnPair.Conservative;

    public ValueNum VNForMemoryPhiDef(BasicBlock block, ReadOnlySpan<int> ssaArgs)
    {
        var args = ssaArgs.ToArray();
        var chunk = GetAllocChunk(TYP_HEAP, ChunkExtraAttribs.CEA_MemoryPhiDef);
        var offset = chunk.AllocVN();
        ((VNMemoryPhiDef[])chunk.Defs)[offset] = new(block, args);
        return unchecked(chunk.BaseVN + offset);
    }

    public bool GetMemoryPhiDef(ValueNum vn, ref VNMemoryPhiDef memoryPhiDef)
    {
        if (vn == NoVN)
        {
            return false;
        }

        var chunk = _chunks[GetChunkNum(vn)];
        var offset = ChunkOffset(vn);
        assert(offset < chunk.NumUsed);
        if (chunk.Attribs == ChunkExtraAttribs.CEA_MemoryPhiDef)
        {
            memoryPhiDef = ((VNMemoryPhiDef[])chunk.Defs)[offset];
            return true;
        }

        return false;
    }

    public FlowGraphNaturalLoop? LoopOfVN(ValueNum vn)
    {
        VNFuncApp funcApp = default;
        VNMemoryPhiDef memoryPhiDef = default;
        if (GetVNFunc(vn, ref funcApp))
        {
            if (funcApp.Func is VNF_MemOpaque)
            {
                var index = funcApp.GetArg(0);
                if ((index == NoLoop) || (index == UnknownLoop))
                {
                    return null;
                }

                assert(_loops is not null);
                return _loops.GetLoopByIndex(index);
            }
            else if (funcApp.Func is VNF_MapStore)
            {
                var index = funcApp.GetArg(3);
                if (index == NoLoop)
                {
                    return null;
                }

                assert(_loops is not null);
                return _loops.GetLoopByIndex(index);
            }
            else if (funcApp.FuncIs(VNF_ByrefExposedStore))
            {
                return LoopOfVN(funcApp.GetArg(3));
            }
        }
        else if (GetMemoryPhiDef(vn, ref memoryPhiDef))
        {
            assert(_compiler._blockToLoop is not null);
            return _compiler._blockToLoop.GetLoop(memoryPhiDef.Block);
        }

        return null;
    }

    public FlowGraphNaturalLoops? GetLoops() => _loops;

    public void SetLoops(FlowGraphNaturalLoops loops) => _loops = loops;

    private readonly struct DelegateReachingVNVisitor(Func<ValueNum, VNVisit> visitor)
        : IValueNumVisitor<DelegateReachingVNVisitor>
    {
        public VNVisit Visit(ValueNum valueNum) => visitor(valueNum);
    }

    private readonly struct KnownNonNullVisitor(ValueNumStore store)
        : IValueNumVisitor<KnownNonNullVisitor>
    {
        public VNVisit Visit(ValueNum valueNum) => store.VisitKnownNonNull(valueNum);
    }

    private readonly struct NeverNegativeVisitor(ValueNumStore store)
        : IValueNumVisitor<NeverNegativeVisitor>
    {
        public VNVisit Visit(ValueNum valueNum) => store.VisitNeverNegative(valueNum);
    }

    public VNVisit VNVisitReachingVNs(ValueNum vn, Func<ValueNum, VNVisit> argVisitor)
    {
        var visitor = new DelegateReachingVNVisitor(argVisitor);
        return VNVisitReachingVNs(vn, ref visitor);
    }

    internal VNVisit VNVisitReachingVNs<TVisitor>(ValueNum vn, ref TVisitor visitor)
        where TVisitor : struct, IValueNumVisitor<TVisitor>
    {
        if (!IsPhiDef(vn))
        {
            return visitor.Visit(vn);
        }

        return VNVisitReachingVNsWorker(vn, ref visitor);
    }

    private VNVisit VNVisitReachingVNsWorker<TVisitor>(ValueNum vn, ref TVisitor visitor)
        where TVisitor : struct, IValueNumVisitor<TVisitor>
    {
        var toVisit = new Stack<ValueNum>();
        toVisit.Push(vn);
        var visited = new HashSet<ValueNum> { vn };
        while (toVisit.Count > 0)
        {
            var current = toVisit.Pop();
            VNPhiDef phiDef = default;
            if (GetPhiDef(current, ref phiDef))
            {
                for (var index = 0; index < phiDef.SsaArgs.Length; index++)
                {
                    var child = VNPhiDefToVN(phiDef, index);
                    if (visited.Add(child))
                    {
                        toVisit.Push(child);
                    }
                }
            }
            else if (visitor.Visit(current) == VNVisit.Abort)
            {
                return VNVisit.Abort;
            }
        }

        return VNVisit.Continue;
    }

    public int GetConstantInt32(ValueNum vn)
    {
        assert(IsVNConstant(vn));
        switch (TypeOfVN(vn))
        {
            case TYP_INT:
                return ConstantValue<int>(vn);
            case TYP_REF when !Configuration.TARGET_64BIT:
                return unchecked((int)ConstantValue<nuint>(vn));
            case TYP_BYREF when !Configuration.TARGET_64BIT:
                return unchecked((int)ConstantValue<nuint>(vn));
            default:
                JitExceptionHelpers.ThrowUnreachableException();
                return default;
        }
    }

    public void PeelOffsets(ref ValueNum vn, out target_ssize_t offset)
    {
        if (Configuration.DEBUG)
        {
            var type = TypeOfVN(vn);
            assert((type is var __targetAliasValue1 && ((__targetAliasValue1 == TYP_I_IMPL || __targetAliasValue1 is TYP_REF) || __targetAliasValue1 is TYP_BYREF)));
        }

        offset = 0;
        var app = new VNFuncApp();
        while (GetVNFunc(vn, ref app) && app.FuncIs(VNF_ADD, VNF_Cast))
        {
            if (app.FuncIs(VNF_Cast))
            {
                if ((TypeOfVN(vn) == TYP_I_IMPL))
                {
                    GetCastOperFromVN(app.GetArg(1), out var castToType, out _);
                    if (varTypeIsI(castToType) && varTypeIsI(TypeOfVN(app.GetArg(0))))
                    {
                        vn = app.GetArg(0);
                        continue;
                    }
                }

                break;
            }

            // Handles and the null reference are bases, not offsets.
            if (IsVNConstantNonHandle(app.GetArg(0)) && (app.GetArg(0) != VNForNull()))
            {
                offset = Target.CastToSignedSize(unchecked(offset + GetConstantInt64(app.GetArg(0))));
                vn = app.GetArg(1);
            }
            else if (IsVNConstantNonHandle(app.GetArg(1)) && (app.GetArg(1) != VNForNull()))
            {
                offset = Target.CastToSignedSize(unchecked(offset + GetConstantInt64(app.GetArg(1))));
                vn = app.GetArg(0);
            }
            else
            {
                break;
            }
        }
    }

    public void PeelOffsetsI32(ref ValueNum vn, out int offset)
    {
        offset = 0;
        var first = NoVN;
        var second = NoVN;
        while (IsVNBinFunc(vn, VNF_ADD, ref first, ref second))
        {
            if ((TypeOfVN(first) != TYP_INT) || (TypeOfVN(second) != TYP_INT))
            {
                break;
            }

            if (IsVNInt32Constant(first) && !IsVNHandle(first))
            {
                offset = unchecked(offset + ConstantValue<int>(first));
                vn = second;
            }
            else if (IsVNInt32Constant(second) && !IsVNHandle(second))
            {
                offset = unchecked(offset + ConstantValue<int>(second));
                vn = first;
            }
            else
            {
                break;
            }
        }
    }

    public bool IsKnownNonNull(ValueNum vn)
    {
        if (vn == NoVN)
        {
            return false;
        }

        var type = TypeOfVN(vn);
        if ((type is var __targetAliasValue0 && !((((__targetAliasValue0 == TYP_I_IMPL || __targetAliasValue0 is TYP_REF) || __targetAliasValue0 is TYP_BYREF)))))
        {
            return false;
        }

        PeelOffsets(ref vn, out var offset);
        if ((offset < 0) || _compiler.fgIsBigOffset(unchecked((nint)offset)))
        {
            return false;
        }

        var visitor = new KnownNonNullVisitor(this);
        return VNVisitReachingVNs(vn, ref visitor) is VNVisit.Continue;
    }

    private VNVisit VisitKnownNonNull(ValueNum vn)
    {
        if (vn != NoVN)
        {
            if (IsVNHandle(vn))
            {
                assert(CoercedConstantValue<nuint>(vn) != 0);
                return VNVisit.Continue;
            }

            var app = new VNFuncApp();
            if (GetVNFunc(vn, ref app) && ((VNFuncExtensions.GetAttributes(app.Func) & VNFOA_KnownNonNull) != 0))
            {
                return VNVisit.Continue;
            }
        }

        return VNVisit.Abort;
    }

    public long GetConstantInt64(ValueNum vn)
    {
        assert(IsVNConstant(vn));
        switch (TypeOfVN(vn))
        {
            case TYP_INT:
                return ConstantValue<int>(vn);
            case TYP_LONG:
                return ConstantValue<long>(vn);
            case TYP_REF or TYP_BYREF:
                return unchecked((long)ConstantValue<nuint>(vn));
            default:
                JitExceptionHelpers.ThrowUnreachableException();
                return default;
        }
    }

    public bool IsVNArrLen(ValueNum vn)
    {
        var app = new VNFuncApp();
        return GetVNFunc(vn, ref app) && app.FuncIs(VNF_ARR_LENGTH, VNF_MDArrLength);
    }

    public bool IsVNHWIntrinsicFunc(ValueNum vn, ref VNFuncApp app, ref NamedIntrinsic id, ref int simdSize, ref var_types simdBaseType)
    {
        if (!Configuration.FEATURE_HW_INTRINSICS ||
            !GetVNFunc(vn, ref app) || (app.Func < VNF_HWI_FIRST) || (app.Func > VNF_HWI_LAST))
        {
            return false;
        }

        id = (NamedIntrinsic)((app.Func - VNF_HWI_FIRST) + ((int)NI_HW_INTRINSIC_START + 1));
        simdSize = GetVNHWIntrinsicSizeAndBaseType(app, ref simdBaseType);
        return true;
    }

    public bool IsVectorPerElementMask(ValueNum vn, var_types simdBaseType, byte simdSize)
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.FEATURE_SIMD)
        {
            return false;
        }

        HashSet<ValueNum> knownMasks = [];
        return IsVectorPerElementMask(vn, simdBaseType, simdSize, knownMasks, 0);
    }

    private bool IsVectorPerElementMask(ValueNum vn, var_types simdBaseType, byte simdSize,
        HashSet<ValueNum> knownMasks, int depth)
    {
        // Keep in sync with GenTree.IsVectorPerElementMask.
        if (knownMasks.Contains(vn))
        {
            return true;
        }

        if (depth >= 64)
        {
            return false;
        }

        var type = TypeOfVN(vn);
        var elementCount = GenTreeVecCon.ElementCount(simdSize, simdBaseType);
        assert(varTypeIsSimd(type) && (type.Size == simdSize));
        if (IsVNConstant(vn))
        {
            var value = GetConstantSimd(vn);
            return ElementsAreAllBitsSetOrZero(value.AsSpan<byte>(), simdBaseType, elementCount);
        }

        var app = new VNFuncApp();
        NamedIntrinsic id = default;
        var intrinsicSize = 0;
        var intrinsicBaseType = TYP_UNDEF;
        if (!IsVNHWIntrinsicFunc(vn, ref app, ref id, ref intrinsicSize, ref intrinsicBaseType) ||
            (intrinsicSize != simdSize))
        {
            return false;
        }

        if (HWIntrinsicInfo.ReturnsPerElementMask(id))
        {
            // A wider mask lane also supplies narrower masks, but not vice versa:
            // two byte lanes may form 0x00FF rather than a ushort mask.
            return intrinsicBaseType.Size >= simdBaseType.Size;
        }

        var oper = GenTreeHWIntrinsic.GetOperForHWIntrinsicId(id, simdBaseType, out var isScalar);
        if (Configuration.TARGET_ARM64 && !isScalar &&
            (oper is GT_EQ or GT_NE or GT_GT or GT_GE or GT_LT or GT_LE))
        {
            return intrinsicBaseType.Size >= simdBaseType.Size;
        }

        bool isMask;
        switch (oper)
        {
            case GT_AND:
            case GT_AND_NOT:
            case GT_OR:
            case GT_OR_NOT:
            case GT_XOR:
            case GT_XOR_NOT:
            {
                isMask = IsVectorPerElementMask(app.GetArg(0), simdBaseType, simdSize, knownMasks, depth + 1) &&
                    IsVectorPerElementMask(app.GetArg(1), simdBaseType, simdSize, knownMasks, depth + 1);
                break;
            }

            case GT_NOT:
            {
                isMask = IsVectorPerElementMask(app.GetArg(0), simdBaseType, simdSize, knownMasks, depth + 1);
                break;
            }

            default:
            {
                assert(!GenTreeHWIntrinsic.OperIsBitwiseHWIntrinsic(oper));
                isMask = false;
                break;
            }
        }

        if (isMask)
        {
            _ = knownMasks.Add(vn);
        }

        return isMask;
    }

    public int GetVNHWIntrinsicSizeAndBaseType(VNFuncApp app, ref var_types simdBaseType)
    {
        EnsureHardwareIntrinsicsSupported();
        assert((app.Func >= VNF_HWI_FIRST) && (app.Func <= VNF_HWI_LAST));
        assert(app.Arity != 0);
        var simdType = new VNFuncApp();
        var succeeded = GetVNFunc(app.GetArg(app.Arity - 1), ref simdType);
        assert(succeeded && simdType.FuncIs(VNF_SimdType) && (simdType.Arity == 2));
        assert(IsVNConstant(simdType.GetArg(0)) && IsVNConstant(simdType.GetArg(1)));
        simdBaseType = var_typesExtensions.FromNativeOrdinal(
            GetConstantInt32(simdType.GetArg(1)) & SimdTypeMask);
        return GetConstantInt32(simdType.GetArg(0));
    }

    public bool IsVNLog2(ValueNum vn)
    {
        var upperBound = 0;
        return IsVNLog2(vn, ref upperBound);
    }

    public bool IsVNLog2(ValueNum vn, ref int upperBound)
    {
        if (Configuration.FEATURE_HW_INTRINSICS && (Configuration.TARGET_XARCH || Configuration.TARGET_ARM64))
        {
            var xorBy = 0;
            var op = NoVN;
            if (IsVNBinFuncWithConst(vn, VNF_XOR, ref op, ref xorBy) && (xorBy is 31 or 63))
            {
                var unused = NoVN;
                _ = IsVNBinFunc(op, VNF_Cast, ref op, ref unused);
                var lzcntFunc = Configuration.TARGET_XARCH
                    ? xorBy == 31 ? VNF_HWI_AVX2_LeadingZeroCount : VNF_HWI_AVX2_X64_LeadingZeroCount
                    : xorBy == 31 ? VNF_HWI_ArmBase_LeadingZeroCount : VNF_HWI_ArmBase_Arm64_LeadingZeroCount;
                var orBy = 0;
                if (IsVNBinFunc(op, lzcntFunc, ref op, ref unused) &&
                    IsVNBinFuncWithConst(op, VNF_OR, ref op, ref orBy) && (orBy == 1))
                {
                    upperBound = xorBy;
                    return true;
                }
            }
        }
        return false;
    }

    // Signed non-negativity visits conservative reaching values, not the phi itself.
    public bool IsVNNeverNegative(ValueNum vn)
    {
        var visitor = new NeverNegativeVisitor(this);
        return VNVisitReachingVNs(vn, ref visitor) == VNVisit.Continue;
    }

    private VNVisit VisitNeverNegative(ValueNum vn)
    {
        if ((vn == NoVN) || !varTypeIsIntegral(TypeOfVN(vn)) || IsVNHandle(vn))
        {
            return VNVisit.Abort;
        }

        if (IsVNConstant(vn))
        {
            return TypeOfVN(vn) switch {
                TYP_INT => GetConstantInt32(vn) >= 0 ? VNVisit.Continue : VNVisit.Abort,
                TYP_LONG => GetConstantInt64(vn) >= 0 ? VNVisit.Continue : VNVisit.Abort,
                _ => VNVisit.Abort,
            };
        }

        // TODO-VN: Recognize Span.Length and intrinsics such as Max of nonnegative values.
        var app = new VNFuncApp();
        if (GetVNFunc(vn, ref app))
        {
            if (app.FuncIs(VNF_ARR_LENGTH, VNF_MDArrLength))
            {
                return VNVisit.Continue;
            }

            if (Configuration.FEATURE_HW_INTRINSICS &&
                (app.Func >= VNF_HWI_FIRST) && (app.Func <= VNF_HWI_LAST))
            {
                var id = NI_Illegal;
                var simdSize = 0;
                var simdBaseType = TYP_UNDEF;
                if (IsVNHWIntrinsicFunc(vn, ref app, ref id, ref simdSize, ref simdBaseType))
                {
                    if (HWIntrinsicInfo.ReturnsBoolean(id) ||
                        (HWIntrinsicInfo.ReturnsScalarT(id) && (simdBaseType is TYP_UBYTE or TYP_USHORT)))
                    {
                        return VNVisit.Continue;
                    }
                }
            }
            switch (app.Func)
            {
                case VNF_GT:
                case VNF_GE:
                case VNF_LT:
                case VNF_LE:
                case VNF_EQ:
                case VNF_NE:
                case VNF_GE_UN:
                case VNF_GT_UN:
                case VNF_LE_UN:
                case VNF_LT_UN:
                    return VNVisit.Continue;

                case VNF_HWI_Vector_ExtractMostSignificantBits when Configuration.FEATURE_HW_INTRINSICS:
                case VNF_HWI_X86Base_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX512_MoveMask when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                {
                    var baseType = TYP_UNDEF;
                    var size = GetVNHWIntrinsicSizeAndBaseType(app, ref baseType);
                    // One bit per element; the native proof is limited to at most 16 bits.
                    if ((size / baseType.Size) <= 16)
                    {
                        return VNVisit.Continue;
                    }
                    break;
                }

                case VNF_HWI_X86Base_PopCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_X86Base_X64_PopCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_TrailingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_X64_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_AVX2_X64_TrailingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_XARCH:
                case VNF_HWI_ArmBase_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_ARM64:
                case VNF_HWI_ArmBase_Arm64_LeadingZeroCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_ARM64:
                case VNF_HWI_ArmBase_Arm64_LeadingSignCount when Configuration.FEATURE_HW_INTRINSICS && Configuration.TARGET_ARM64:
                    return VNVisit.Continue;

                case VNF_XOR when Configuration.FEATURE_HW_INTRINSICS:
                {
                    if (IsVNLog2(vn))
                    {
                        return VNVisit.Continue;
                    }
                    break;
                }
                case VNF_LeadingZeroCount:
                case VNF_PopCount:
                case VNF_TrailingZeroCount:
                    return VNVisit.Continue;
            }
        }

        return VNVisit.Abort;
    }
}
