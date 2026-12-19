// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    private void genReportSameRegGCStore(var_types targetType, GenTree data, regNumber dataReg, regNumber targetReg)
    {
        if (Interruptible && (targetReg != regNumberExtensions.NotAvailable) && (dataReg == targetReg) &&
            varTypeIsGC(targetType) && !varTypeIsGC(data.Type))
        {
            _ = Emitter.emitAddLabel(GCInfo.gcVarPtrSetCur, GCInfo.gcRegGCrefSetCur, GCInfo.gcRegByrefSetCur);
        }
    }

    public void genUpdateLife(nint[] newLife)
    {
        _compiler.compUpdateLife(newLife, forCodeGen: true);
    }
}
