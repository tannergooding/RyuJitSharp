// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class LinearScan
{
    private void addLocalRefFlags(GenTree tree, uint index, GenTreeFlags flags)
    {
        if (tree.Oper is GT_STORE_LCL_VARS)
        {
            tree.AsStoreLclVars().GetDestination(checked((int)index)).Flags |= flags;
        }
        else
        {
            tree.Flags |= flags;
        }
    }

    private void removeLocalRefFlags(GenTree tree, uint index, GenTreeFlags flags)
    {
        if (tree.Oper is GT_STORE_LCL_VARS)
        {
            tree.AsStoreLclVars().GetDestination(checked((int)index)).Flags &= ~flags;
        }
        else
        {
            tree.Flags &= ~flags;
        }
    }

    private void writeLocalReg(GenTree tree, uint localNumber, regNumber register, uint index = 0)
    {
        if (tree.Oper is GT_STORE_LCL_VARS)
        {
            ref var destination = ref tree.AsStoreLclVars().GetDestination(checked((int)index));
            assert(destination.LclNum == localNumber);
            destination.RegNum = register;
            return;
        }

        var localTree = tree.AsLclVar();
        assert((localTree.LclNum == localNumber) == !localTree.IsMultiRegStore);
        if (localTree.LclNum == localNumber)
        {
            localTree.RegNum = register;
        }
        else
        {
            assert(_compiler.lvaEnregMultiRegVars);
            ref var parent = ref _compiler.lvaGetDesc(localTree.LclNum);
            assert(parent.lvPromoted);
            var registerIndex = checked((int)localNumber - parent.lvFieldLclStart);
            assert((uint)registerIndex < Configuration.MAX_MULTIREG_COUNT);
            localTree.SetRegNumByIdx(register, checked((byte)registerIndex));
        }
    }
}
