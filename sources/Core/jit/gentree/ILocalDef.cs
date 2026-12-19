// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public interface ILocalDef
{
    GenTree DefNode { get; }

    int LclNum { get; }

    int MultiDefIndex { get; }

    GenTreeFlags Flags { get; set; }

    bool IsEntire(Compiler compiler);

    nint GetOffset(Compiler compiler);

    ValueSize GetSize(Compiler compiler);

    nint GetValueOffset(Compiler compiler);

    ValueSize GetStoreSize(Compiler compiler);
}

public interface ILocalDefVisitor
{
    GenTree.VisitResult Visit<TDef>(TDef def) where TDef : struct, ILocalDef;
}

public static class LocalDefExtensions
{
    public static bool HasMultiDefIndex<TDef>(this TDef def) where TDef : struct, ILocalDef
        => def.MultiDefIndex != BAD_VAR_NUM;

    public static int GetSsaNum<TDef>(this TDef def, Compiler compiler) where TDef : struct, ILocalDef
    {
        if (def.DefNode.Oper is GT_STORE_LCL_VARS)
        {
            return def.DefNode.AsStoreLclVars().GetDestination(def.MultiDefIndex).SsaNum;
        }

        var local = def.DefNode.AsLclVarCommon();
        return def.MultiDefIndex == BAD_VAR_NUM ? local.SsaNum : local.GetSsaNum(compiler, def.MultiDefIndex);
    }

    public static void SetSsaNum<TDef>(this TDef def, Compiler compiler, int ssaNum) where TDef : struct, ILocalDef
    {
        if (def.DefNode.Oper is GT_STORE_LCL_VARS)
        {
            def.DefNode.AsStoreLclVars().GetDestination(def.MultiDefIndex).SsaNum = ssaNum;
            return;
        }

        var local = def.DefNode.AsLclVarCommon();
        if (def.MultiDefIndex == BAD_VAR_NUM)
        {
            local.SsaNum = ssaNum;
        }
        else
        {
            local.SetSsaNum(compiler, def.MultiDefIndex, ssaNum);
        }
    }
}
