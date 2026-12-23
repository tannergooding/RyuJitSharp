// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed class GenTreeLclVar : GenTreeLclVarCommon
{

    internal GenTreeLclVar(var_types type, int lclNum, IL_OFFSET offs = BAD_IL_OFFSET)
        : base(GT_LCL_VAR, type, lclNum)
    {
        SetLclILOffs(offs);
    }

    internal GenTreeLclVar(var_types type, int lclNum, GenTree data)
        : base(GT_STORE_LCL_VAR, type, lclNum, data)
    {
    }

    internal GenTreeLclVar(genTreeOps oper, var_types type, int lclNum, GenTree? data, GenTree source, NodeThreading threading)
        : base(oper, type, lclNum, data, source, threading)
    {
        assert(oper is GT_LCL_VAR or GT_STORE_LCL_VAR);
        Flags = source.Flags;
    }

    /// <summary>instr offset of ref (only for JIT dumps)</summary>
    public IL_OFFSET LclIlOffs
    {
        get
        {
            return Configuration.DEBUG ? GetDebugLocalILOffset() : BAD_IL_OFFSET;
        }

        set
        {
            SetDebugLocalILOffset(value);
        }
    }

    /// <summary>Gets true if the lcl var is never negative; otherwise false.</summary>
    /// <param name="compiler">the compiler instance</param>
    /// <returns>true if the lcl var is never negative; otherwise false.</returns>
    public new bool IsNeverNegative(Compiler compiler)
    {
        assert(Oper is GT_LCL_VAR);
        return compiler.lvaGetDesc(LclNum).IsNeverNegative;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    public void ResetLclILOffs()
    {
        SetDebugLocalILOffset(BAD_IL_OFFSET);
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void SetLclILOffs(IL_OFFSET offs)
    {
        SetDebugLocalILOffset(offs);
    }
}
