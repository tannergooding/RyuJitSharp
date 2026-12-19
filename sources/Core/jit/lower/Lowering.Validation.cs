// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class Lowering
{
    private static void CheckCallArg(GenTree arg)
    {
        if (!arg.IsValue && !arg.Oper.IsPutArgStk)
        {
            assert(arg.Oper.IsStore);
            return;
        }

        switch (arg.Oper)
        {
            case GT_FIELD_LIST:
            {
                var list = arg.AsFieldList();
                assert(list.IsContained);
                foreach (var use in list.Uses)
                {
                    if (Configuration.HAS_FIXED_REGISTER_SET)
                    {
                        assert(use.Node.Oper.IsPutArg);
                    }
                }
                break;
            }

            default:
            {
                if (Configuration.HAS_FIXED_REGISTER_SET)
                {
                    assert(arg.Oper.IsPutArg);
                }
                break;
            }
        }
    }

    private static void CheckCall(GenTreeCall call)
    {
        foreach (var arg in call.Args.EarlyArgs)
        {
            CheckCallArg(arg.EarlyNodeRef);
        }
        foreach (var arg in call.Args.LateArgs)
        {
            CheckCallArg(arg.LateNodeRef);
        }
    }

    private static void CheckNode(Compiler compiler, GenTree node)
    {
        switch (node.Oper)
        {
            case GT_STORE_LCL_VARS:
            {
                var store = node.AsStoreLclVars();
                var source = store.Data.SkipCopyOrReload;
                assert(source.IsMultiRegNode);
                assert((source.Oper is not GT_CALL) || !source.AsCall().ShouldHaveRetBufArg);
                assert(store.Count == source.GetMultiRegCount(compiler));
                for (var index = 0; index < store.Count; index++)
                {
                    ref var destination = ref store.GetDestination(index);
                    assert(destination.Offset == source.GetSourceRegisterOffset(compiler, index));
                    var type = compiler.lvaGetDesc(destination.LclNum).Type;
                    assert(IsReturnRegisterCaptureType(type, source.GetRegTypeByIndex(checked((byte)index))));
                }
                break;
            }

            case GT_CALL:
            {
                CheckCall(node.AsCall());
                break;
            }

            case GT_HWINTRINSIC:
            {
                if (Configuration.FEATURE_SIMD && !Configuration.TARGET_WASM)
                {
                    assert(node.Type is not TYP_SIMD12);
                }
                break;
            }

            case GT_LCL_VAR:
            case GT_STORE_LCL_VAR:
            {
                ref var descriptor = ref compiler.lvaGetDesc(node.AsLclVar().LclNum);
                if (Configuration.FEATURE_SIMD && Configuration.TARGET_64BIT && (node.Type is TYP_SIMD12))
                {
                    assert(compiler.lvaIsFieldOfDependentlyPromotedStruct(in descriptor) ||
                        (compiler.lvaLclStackHomeSize(node.AsLclVar().LclNum) == 12));
                }
                if (descriptor.lvPromoted)
                {
                    assert(descriptor.lvDoNotEnregister || ((node.Oper is GT_STORE_LCL_VAR) && descriptor.lvIsMultiRegDest));
                }
                break;
            }

            case GT_LCL_ADDR:
            {
                var address = node.AsLclVarCommon();
                ref var descriptor = ref compiler.lvaGetDesc(address.LclNum);
                if (!Configuration.TARGET_WASM &&
                    ((address.Flags & GTF_VAR_DEF) != 0) &&
                    descriptor.HasGCPtr)
                {
                    // An uncontained address definition cannot report a tracked
                    // scalar GC local becoming live through the indirect store.
                    assert(address.IsContained || !descriptor.lvTracked || varTypeIsStruct(descriptor.Type));
                }
                assert(descriptor.lvDoNotEnregister);
                break;
            }

            case GT_PHI:
            case GT_PHI_ARG:
            {
                assert(false, "Should not see phi nodes after rationalize");
                break;
            }

            case GT_LCL_FLD:
            case GT_STORE_LCL_FLD:
            {
                ref var descriptor = ref compiler.lvaGetDesc(node.AsLclFld().LclNum);
                assert(descriptor.lvDoNotEnregister);
                break;
            }
        }
    }

    private static bool CheckBlock(Compiler compiler, BasicBlock block)
    {
        assert(block.IsEmpty || block.IsLIR);
        foreach (var node in block)
        {
            CheckNode(compiler, node);
        }

        return true;
    }
}
