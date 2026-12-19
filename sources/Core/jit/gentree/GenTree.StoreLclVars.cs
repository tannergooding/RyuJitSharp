// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial class GenTree
{
    public uint GetSourceRegisterOffset(Compiler compiler, int registerIndex)
    {
        if (Oper.IsCall)
        {
            var call = AsCall();
            if (Configuration.SWIFT_SUPPORT &&
                call.UnmanagedCallConv is CorInfoCallConvExtension.Swift)
            {
                unsafe
                {
                    ref readonly var lowering = ref compiler.GetSwiftLowering(call.RetClsHnd);
                    assert(!lowering.byReference && ((uint)registerIndex < lowering.numLoweredElements));
                    return unchecked((uint)lowering.offsets[registerIndex]);
                }
            }

            if (Configuration.FEATURE_MULTIREG_RET)
            {
                return unchecked((uint)call.ReturnTypeDesc.GetReturnFieldOffset(unchecked((byte)registerIndex)));
            }

            assert(registerIndex == 0);
            return 0;
        }

        uint offset = 0;
        for (var index = 0; index < registerIndex; index++)
        {
            offset = unchecked(offset + genTypeSize(GetRegTypeByIndex(unchecked((byte)index))));
        }

        return offset;
    }
}
