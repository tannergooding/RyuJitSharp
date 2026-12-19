// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class GenTree
{
    public bool IsEvexCompatibleHWIntrinsic(Compiler compiler)
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.TARGET_XARCH)
        {
            return false;
        }

        if (Oper.IsHWIntrinsic)
        {
            var intrinsic = AsHWIntrinsic().HWIntrinsicId;
            return intrinsic is NI_AES_CarrylessMultiply
                ? compiler.compOpportunisticallyDependsOn(InstructionSet_AES_V512)
                : HWIntrinsicInfo.HasEvexSemantics(intrinsic);
        }
        return false;
    }

    public bool IsEmbeddedMaskingCompatible()
    {
        if (!Configuration.FEATURE_HW_INTRINSICS ||
            (!Configuration.TARGET_XARCH && !Configuration.TARGET_ARM64) ||
            !Oper.IsHWIntrinsic)
        {
            return false;
        }

        var node = AsHWIntrinsic();
        var intrinsic = node.HWIntrinsicId;
        if (Configuration.TARGET_XARCH)
        {
            var baseType = node.SimdBaseType;
            if ((baseType is TYP_UNKNOWN) ||
                !HWIntrinsicInfo.genIsTableDrivenHWIntrinsic(intrinsic, HWIntrinsicInfo.lookupCategory(intrinsic)) ||
                node.IsMemoryLoadOrStore)
            {
                return false;
            }

            return CodeGen.instIsEmbeddedMaskingCompatible(HWIntrinsicInfo.lookupIns(intrinsic, baseType, null));
        }

        var flags = HWIntrinsicInfo.lookupFlags(intrinsic);
        return (flags & (HW_Flag_EmbeddedMaskedOperation | HW_Flag_OptionalEmbeddedMaskedOperation)) != 0;
    }

    public bool IsRmwHWIntrinsic(Compiler compiler)
    {
        assert(Oper.IsHWIntrinsic);
        assert(compiler is not null);
        var node = AsHWIntrinsic();
        var intrinsic = node.HWIntrinsicId;
        if (!Configuration.FEATURE_HW_INTRINSICS ||
            (!Configuration.TARGET_XARCH && !Configuration.TARGET_ARM64))
        {
            return false;
        }

        if (Configuration.TARGET_XARCH)
        {
            if (!compiler.canUseVexEncoding())
            {
                return HWIntrinsicInfo.HasRMWSemantics(intrinsic);
            }

            if (HWIntrinsicInfo.IsRmwIntrinsic(intrinsic))
            {
                return true;
            }

            switch (intrinsic)
            {
                case NI_AVX512_BlendVariableMask:
                {
                    if ((node.GetOp(2).Flags & GTF_HW_EM_OP) == 0)
                    {
                        return false;
                    }
                    goto case NI_AVX512_CompressMask;
                }

                case NI_AVX512_CompressMask:
                case NI_AVX512_ExpandMask:
                {
                    var first = node.GetOp(1);
                    if (first.IsContained)
                    {
                        assert(first.IsVectorZero);
                        return false;
                    }
                    return true;
                }

                case NI_AVX512_Fixup:
                case NI_AVX512_FixupScalar:
                {
                    var table = node.GetOp(3);
                    if ((node.GetOp(4).Oper is not GT_CNS_INT and not GT_CNS_LNG) || !table.Oper.IsCnsVec)
                    {
                        return true;
                    }

                    var count = intrinsic is NI_AVX512_FixupScalar ? 1 : node.SimdSize / sizeof(uint);
                    var stride = node.SimdBaseType is TYP_FLOAT ? 1 : 2;
                    for (var index = 0; index < count; index += stride)
                    {
                        var value = table.AsVecCon().SimdVal.u32[index];
                        if (((value & 0x0000000F) == 0) || ((value & 0x000000F0) == 0) ||
                            ((value & 0x00000F00) == 0) || ((value & 0x0000F000) == 0) ||
                            ((value & 0x000F0000) == 0) || ((value & 0x00F00000) == 0) ||
                            ((value & 0x0F000000) == 0) || ((value & 0xF0000000) == 0))
                        {
                            return true;
                        }
                    }
                    return false;
                }

                case NI_AVX512_TernaryLogic:
                {
                    var immediate = node.GetOp(4);
                    if (immediate.Oper is not GT_CNS_INT and not GT_CNS_LNG)
                    {
                        return true;
                    }

                    var control = unchecked((byte)immediate.AsIntConCommon().IntegralValue);
                    // A, B, and C select truth-table bits 4, 2, and 1. Each input is used
                    // precisely when flipping its bit changes at least one output.
                    return (((control ^ (control >> 4)) & 0x0F) != 0) &&
                        (((control ^ (control >> 2)) & 0x33) != 0) &&
                        (((control ^ (control >> 1)) & 0x55) != 0);
                }

                default:
                {
                    return false;
                }
            }
        }

        return HWIntrinsicInfo.HasRMWSemantics(intrinsic);
    }

    public bool IsEmbeddedMaskingCompatible(Compiler compiler, int targetSimdSize, int targetMaskSize,
        ref var_types targetBaseType)
    {
        return IsEmbeddedMaskingCompatible(compiler, targetSimdSize, targetMaskSize, ref targetBaseType, out _);
    }

    public bool IsEmbeddedMaskingCompatible(Compiler compiler, int targetSimdSize, int targetMaskSize,
        ref var_types targetBaseType, out int broadcastOperandIndex)
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.TARGET_XARCH)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.XarchEmbeddedMaskingCompatibilityIsUnsupportedOnThisTarget);
            broadcastOperandIndex = default!;
            return default!;
        }

        broadcastOperandIndex = 0;
        if (!IsEmbeddedMaskingCompatible() || !compiler.opts.Tier0OptimizationEnabled ||
            (JitConfig.EnableEmbeddedMasking == 0) || NodeOrContainedOperandsMayThrow(compiler) ||
            IsRmwHWIntrinsic(compiler))
        {
            return false;
        }

        var node = AsHWIntrinsic();
        var intrinsic = node.HWIntrinsicId;
        var baseType = node.SimdBaseType;
        var simdType = node.Type;

        if ((node.SimdSize != targetSimdSize) || (genTypeSize(simdType) != targetSimdSize))
        {
            return false;
        }

        var ins = HWIntrinsicInfo.lookupIns(intrinsic, baseType, compiler);
        var maskBaseSize = CodeGen.instKMaskBaseSize(ins);
        var laneCount = Type.Size / 16;
        var targetMaskBaseSize = targetMaskSize / laneCount;
        targetBaseType = TYP_UNDEF;

        switch (ins)
        {
            case INS_cvtpd2dq:
            case INS_cvtpd2ps:
            case INS_cvttpd2dq:
            case INS_vcvtdq2ph:
            case INS_vcvtneps2bf16:
            case INS_vcvtpd2ph:
            case INS_vcvtpd2udq:
            case INS_vcvtps2ph:
            case INS_vcvtps2phx:
            case INS_vcvtqq2ph:
            case INS_vcvtqq2ps:
            case INS_vcvttpd2dqs:
            case INS_vcvttpd2udq:
            case INS_vcvttpd2udqs:
            case INS_vcvtudq2ph:
            case INS_vcvtuqq2ph:
            case INS_vcvtuqq2ps:
            case INS_vpmovdb:
            case INS_vpmovdw:
            case INS_vpmovqb:
            case INS_vpmovqd:
            case INS_vpmovqw:
            case INS_vpmovsdb:
            case INS_vpmovsdw:
            case INS_vpmovsqb:
            case INS_vpmovsqd:
            case INS_vpmovsqw:
            case INS_vpmovswb:
            case INS_vpmovusdb:
            case INS_vpmovusdw:
            case INS_vpmovusqb:
            case INS_vpmovusqd:
            case INS_vpmovusqw:
            case INS_vpmovuswb:
            case INS_vpmovwb:
            {
                return false;
            }
        }

        if (maskBaseSize != targetMaskBaseSize)
        {
            var supportsTwoOrFour = false;
            var broadcastIndex = 0;
            switch (ins)
            {
                case INS_andpd:
                case INS_andps:
                case INS_andnpd:
                case INS_andnps:
                case INS_orpd:
                case INS_orps:
                case INS_pandd:
                case INS_pandnd:
                case INS_pord:
                case INS_pxord:
                case INS_vpandq:
                case INS_vpandnq:
                case INS_vporq:
                case INS_vpxorq:
                case INS_vshuff32x4:
                case INS_vshuff64x2:
                case INS_vshufi32x4:
                case INS_vshufi64x2:
                case INS_xorpd:
                case INS_xorps:
                {
                    broadcastIndex = 2;
                    break;
                }

                case INS_vpternlogd:
                case INS_vpternlogq:
                {
                    broadcastIndex = 3;
                    break;
                }

                case INS_vbroadcastf32x4:
                case INS_vbroadcastf32x8:
                case INS_vbroadcastf64x2:
                case INS_vbroadcastf64x4:
                case INS_vbroadcasti32x4:
                case INS_vbroadcasti32x8:
                case INS_vbroadcasti64x2:
                case INS_vbroadcasti64x4:
                case INS_vextractf32x4:
                case INS_vextractf32x8:
                case INS_vextractf64x2:
                case INS_vextractf64x4:
                case INS_vextracti32x4:
                case INS_vextracti32x8:
                case INS_vextracti64x2:
                case INS_vextracti64x4:
                case INS_vinsertf32x4:
                case INS_vinsertf32x8:
                case INS_vinsertf64x2:
                case INS_vinsertf64x4:
                case INS_vinserti32x4:
                case INS_vinserti32x8:
                case INS_vinserti64x2:
                case INS_vinserti64x4:
                {
                    assert(maskBaseSize is 2 or 4);
                    supportsTwoOrFour = true;
                    break;
                }
            }

            if (broadcastIndex != 0)
            {
                assert(maskBaseSize is 2 or 4);
                var codeGen = compiler.codeGen;
                assert(codeGen is not null);
                if (!codeGen.IsEmbeddedBroadcastEnabled(ins, node.GetOp(broadcastIndex)))
                {
                    supportsTwoOrFour = true;
                }
                else if (maskBaseSize == 4)
                {
                    supportsTwoOrFour = true;
                    broadcastOperandIndex = broadcastIndex;
                }
            }

            if (supportsTwoOrFour)
            {
                if (broadcastOperandIndex != 0)
                {
                    var broadcast = node.GetOp(broadcastOperandIndex).AsHWIntrinsic();
                    // Widening a memory broadcast changes its access; only constants may be duplicated.
                    if (broadcast.IsMemoryLoad() || !broadcast.GetOp(1).Oper.IsConst)
                    {
                        return false;
                    }
                }

                if (targetMaskBaseSize == 2)
                {
                    targetBaseType = varTypeIsFloating(baseType) ? TYP_DOUBLE :
                        varTypeIsSigned(baseType) ? TYP_LONG : TYP_ULONG;
                }
                else if (targetMaskBaseSize == 4)
                {
                    targetBaseType = varTypeIsFloating(baseType) ? TYP_FLOAT :
                        varTypeIsSigned(baseType) ? TYP_INT : TYP_UINT;
                }
            }
        }

        if (targetBaseType is not TYP_UNDEF)
        {
            var targetInstruction = HWIntrinsicInfo.lookupIns(intrinsic, targetBaseType, compiler);
            assert(ins != targetInstruction);
            maskBaseSize = CodeGen.instKMaskBaseSize(targetInstruction);
        }

        var maskSize = maskBaseSize * laneCount;
        assert(maskSize != 0);
        return maskSize == targetMaskSize;
    }
}
