// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed class GenTreeLclVar : GenTreeLclVarCommon
{
    private InlineArrayMaxMultiregCountMinusOne<regNumber> _otherReg;

    private MultiRegSpillFlags _spillFlags;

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

    public bool IsMultiRegStore => (Flags & GTF_VAR_MULTIREG) != 0;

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

    public void ClearMultiRegStore()
    {
        Flags &= ~GTF_VAR_MULTIREG;
    }

    /// <summary>clear GTF_* flags associated with gtOtherRegs</summary>
    public void ClearOtherRegFlags()
    {
        _spillFlags = 0;
    }

    public void CopyOtherRegs(GenTreeLclVar tree)
    {
        for (byte i = 1; i < Configuration.MAX_MULTIREG_COUNT; i++)
        {
            var regNum = tree.GetRegNumByIdx(i);
            SetRegNumByIdx(regNum, i);
        }
        _spillFlags = tree._spillFlags;
    }

    /// <summary>Return the register count for a multi-reg lclVar.</summary>
    /// <param name="compiler">the current Compiler instance.</param>
    /// <returns>Returns the number of registers defined by this node.</returns>
    /// <remarks>This must be a multireg lclVar.</remarks>
    public byte GetFieldCount(Compiler compiler)
    {
        assert(IsMultiRegStore);
        ref var varDsc = ref compiler.lvaGetDesc(LclNum);
        return varDsc.lvFieldCnt;
    }

    public regNumber GetRegNumByIdx(byte regIndex)
    {
        assert(regIndex < Configuration.MAX_MULTIREG_COUNT);
        return (regIndex == 0) ? RegNum : _otherReg[regIndex - 1];
    }

    public GenTreeFlags GetRegSpillFlagByIdx(byte idx) => GetMultiRegSpillFlagsByIdx(_spillFlags, idx);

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

    public void SetMultiRegStore()
    {
        Flags |= GTF_VAR_MULTIREG;
        ClearOtherRegFlags();
    }

    public void SetRegNumByIdx(regNumber reg, byte regIndex)
    {
        assert(regIndex < Configuration.MAX_MULTIREG_COUNT);

        if (regIndex == 0)
        {
            RegNum = reg;
        }
        else
        {
            _otherReg[regIndex - 1] = reg;
        }
    }

    public void SetRegSpillFlagByIdx(GenTreeFlags flags, byte idx)
    {
        _spillFlags = SetMultiRegSpillFlagsByIdx(_spillFlags, flags, idx);
    }
}
