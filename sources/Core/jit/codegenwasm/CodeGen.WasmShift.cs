// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Diagnostics;

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    public void genCodeForShiftWasm(GenTree tree)
    {
        assert(tree.Oper.IsShiftOrRotate);

        var treeNode = tree.AsOp();
        genConsumeOperands(treeNode);

        // Wasm requires the shift count and the value being shifted to have the same width.
        var shiftType = genActualType(treeNode.Op2.Type);
        assert(shiftType is TYP_INT or TYP_LONG);
        if (treeNode.Type is TYP_LONG && shiftType is TYP_INT)
        {
            GetEmitter().emitIns(INS_i64_extend_i32_u);
        }
        else if (treeNode.Type is TYP_INT && shiftType is TYP_LONG)
        {
            GetEmitter().emitIns(INS_i32_wrap_i64);
        }

        instruction ins;
        switch (treeNode.Oper, treeNode.Type)
        {
            case (GT_LSH, TYP_INT):
                ins = INS_i32_shl;
                break;
            case (GT_LSH, TYP_LONG):
                ins = INS_i64_shl;
                break;
            case (GT_RSH, TYP_INT):
                ins = INS_i32_shr_s;
                break;
            case (GT_RSH, TYP_LONG):
                ins = INS_i64_shr_s;
                break;
            case (GT_RSZ, TYP_INT):
                ins = INS_i32_shr_u;
                break;
            case (GT_RSZ, TYP_LONG):
                ins = INS_i64_shr_u;
                break;
            case (GT_ROL, TYP_INT):
                ins = INS_i32_rotl;
                break;
            case (GT_ROL, TYP_LONG):
                ins = INS_i64_rotl;
                break;
            case (GT_ROR, TYP_INT):
                ins = INS_i32_rotr;
                break;
            case (GT_ROR, TYP_LONG):
                ins = INS_i64_rotr;
                break;
            default:
                JitExceptionHelpers.ThrowUnreachableException();
                ins = default;
                break;
        }

        GetEmitter().emitIns(ins);
        WasmProduceReg(treeNode);
    }
}
