// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public sealed partial class Lowering
{
    private unsafe void LowerCallStruct(GenTreeCall call)
    {
        assert(varTypeIsStruct(call.Type));
        if (call.HasMultiRegRetVal)
        {
            return;
        }

        var compiler = CompilerInstance;
        if (GlobalJitOptions.compFeatureHfa && compiler.IsHfa(call.RetClsHnd))
        {
            if (Configuration.TARGET_ARM64)
            {
                assert(compiler.GetHfaCount(call.RetClsHnd) == 1);
            }
            else if (Configuration.TARGET_ARM)
            {
                assert(compiler.GetHfaCount(call.RetClsHnd) <= 2);
            }
            else
            {
                FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.HFAStructCallLoweringIsNotSupportedForThisTarget
    );
                return;
            }

            var hfaType = compiler.GetHfaType(call.RetClsHnd);
            if (call.Type == hfaType)
            {
                return;
            }
        }
        var returnType = compiler.GetReturnTypeForStruct(call.RetClsHnd, call.UnmanagedCallConv, out _);
        assert(returnType is not TYP_STRUCT and not TYP_UNKNOWN);
        var originalType = call.Type;
        call.Type = returnType.ActualType;

        if (BlockRange().TryGetUse(call, out var callUse))
        {
            var user = callUse.User();
            switch (user.Oper)
            {
                case GT_RETURN:
                case GT_STORE_LCL_VAR:
                case GT_STORE_LCL_VARS:
                case GT_STORE_BLK:
                {
                    // The user's lowering handles its remaining struct representation.
                    assert((user.Oper is GT_STORE_LCL_VARS) ||
                        (user.Type == originalType) || varTypeIsSimd(user.Type));
                    break;
                }

                case GT_STORE_LCL_FLD:
                {
                    assert((user.Type == originalType) || (returnType == user.Type));
                    break;
                }

                case GT_CALL:
                case GT_FIELD_LIST:
                {
                    assert(varTypeIsSimd(originalType));
                    break;
                }

                case GT_STOREIND:
                {
                    if (Configuration.FEATURE_SIMD && varTypeIsSimd(user.Type))
                    {
                        user.ChangeType(returnType);
                        break;
                    }

                    // The importer separately retypes helper-call results.
                    assert((user.Type is TYP_REF) ||
                        (((user.Type == TYP_I_IMPL)) && compiler.IsTargetAbi(CORINFO_NATIVEAOT_ABI)));
                    assert(call.IsHelperCall());
                    assert(returnType == user.Type);
                    break;
                }

                case GT_HWINTRINSIC:
                {
                    if (!Configuration.FEATURE_HW_INTRINSICS)
                    {
                        FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.HardwareIntrinsicStructCallLoweringIsNotAvailable
    );
                        return;
                    }

                    if (!varTypeUsesSameRegType(returnType, originalType))
                    {
                        var bitCast = compiler.gtNewBitCastNode(originalType, call);
                        BlockRange().InsertAfter(call, bitCast);
                        callUse.ReplaceWith(bitCast);
                        ContainCheckBitCast(bitCast);
                    }
                    break;
                }

                default:
                {
                    unreached();
                    break;
                }
            }
        }
    }
}
