// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial class GenTree
{
    public static VisitResult VisitPromotedRangeLocalDefs<TVisitor>(Compiler compiler, GenTreeLclVarCommon def,
        in LclVarDsc varDsc, nint offset, ValueSize storeSize, out bool needsBaseDef, ref TVisitor visitor)
        where TVisitor : struct, ILocalDefVisitor
    {
        needsBaseDef = false;
        var coveredSize = 0u;
        for (var index = 0; index < varDsc.lvFieldCnt; index++)
        {
            var fieldLclNum = varDsc.lvFieldLclStart + index;
            ref var fieldVarDsc = ref compiler.lvaGetDesc(fieldLclNum);

            if (!compiler.gtStoreMayDefineField(fieldVarDsc, offset, storeSize, out var fieldStoreOffset, out var fieldStoreSize))
            {
                continue;
            }

            if (fieldStoreSize.IsExact)
            {
                coveredSize = unchecked(coveredSize + fieldStoreSize.ExactSize);
            }

            var isEntire = (fieldStoreOffset == 0) && (fieldStoreSize == fieldVarDsc.lvValueSize);
            var valueOffset = nint.Max(fieldVarDsc.lvFldOffset, offset) - offset;

            if (visitor.Visit(new PromotedRangeLocalDef(def, fieldLclNum, index, isEntire,
                fieldStoreOffset, fieldStoreSize, valueOffset, storeSize)) == VisitResult.Abort)
            {
                return VisitResult.Abort;
            }
        }

        needsBaseDef = varDsc.lvContainsHoles && (new ValueSize(coveredSize) != storeSize) && varDsc.lvDoNotEnregister;
        return VisitResult.Continue;
    }

    public VisitResult VisitLocalDef<TVisitor>(Compiler compiler, GenTreeLclVarCommon def, ref TVisitor visitor)
        where TVisitor : struct, ILocalDefVisitor
    {
        assert(Oper is GT_STORE_LCL_VAR);
        ref var varDsc = ref compiler.lvaGetDesc(def.LclNum);

        if (!varDsc.lvPromoted)
        {
            return visitor.Visit(new StoreLclVarDef(def));
        }

        for (var index = 0; index < varDsc.lvFieldCnt; index++)
        {
            var fieldLclNum = varDsc.lvFieldLclStart + index;

            if (visitor.Visit(new PromotedStoreLclVarDef(def, fieldLclNum, index)) == VisitResult.Abort)
            {
                return VisitResult.Abort;
            }
        }

        if (varDsc.lvContainsHoles && varDsc.lvDoNotEnregister)
        {
            return visitor.Visit(new StoreLclVarDef(def));
        }

        return VisitResult.Continue;
    }

    public VisitResult VisitLocalDef<TVisitor>(Compiler compiler, GenTreeLclVarCommon def, bool isEntire,
        nint offset, ValueSize size, ref TVisitor visitor) where TVisitor : struct, ILocalDefVisitor
    {
        assert(Oper is GT_CALL);
        ref var varDsc = ref compiler.lvaGetDesc(def.LclNum);
        var needsBaseDef = true;

        if (varDsc.lvPromoted)
        {
            if (VisitPromotedRangeLocalDefs(compiler, def, varDsc, offset, size, out needsBaseDef, ref visitor) ==
                VisitResult.Abort)
            {
                return VisitResult.Abort;
            }
        }

        if (needsBaseDef)
        {
            return visitor.Visit(new CallLocalDef(def, isEntire, offset, size));
        }

        return VisitResult.Continue;
    }

    /// <summary>Visit logical definitions, including promoted fields and locals defined via call arguments.</summary>
    /// <remarks>Must recognize a superset of stores transformed by LocalAddressVisitor.</remarks>
    public unsafe VisitResult VisitLogicalLocalDefs<TVisitor>(Compiler compiler, ref TVisitor visitor)
        where TVisitor : struct, ILocalDefVisitor
    {
        return (Flags & GenTreeFlags.GTF_ASG) != 0
            ? VisitLogicalLocalDefsInternal(compiler, ref visitor)
            : VisitResult.Continue;
    }

    public unsafe VisitResult VisitLogicalLocalDefsInternal<TVisitor>(Compiler compiler, ref TVisitor visitor)
        where TVisitor : struct, ILocalDefVisitor
    {
        if (Oper is GT_STORE_LCL_VARS)
        {
            var store = AsStoreLclVars();
            for (var index = 0; index < store.Count; index++)
            {
                if (visitor.Visit(new StoreLclVarsDef(store, index)) == VisitResult.Abort)
                {
                    return VisitResult.Abort;
                }
            }

            return VisitResult.Continue;
        }

        if (Oper is GT_STORE_LCL_VAR)
        {
            return VisitLocalDef(compiler, AsLclVarCommon(), ref visitor);
        }

        if (Oper is GT_STORE_LCL_FLD)
        {
            var fld = AsLclFld();
            ref var varDsc = ref compiler.lvaGetDesc(fld.LclNum);
            var needsBaseDef = true;

            if (varDsc.lvPromoted)
            {
                if (VisitPromotedRangeLocalDefs(compiler, fld, varDsc, fld.LclOffs, fld.ValueSize,
                    out needsBaseDef, ref visitor) == VisitResult.Abort)
                {
                    return VisitResult.Abort;
                }
            }

            return needsBaseDef ? visitor.Visit(new StoreLclFldDef(fld)) : VisitResult.Continue;
        }

        if (Oper is GT_CALL)
        {
            var call = AsCall();
            var asyncResumedLclAddr = compiler.gtCallGetDefinedAsyncResumedLclAddr(call);

            if (asyncResumedLclAddr is not null)
            {
                var isEntire = compiler.lvaLclExactSize(asyncResumedLclAddr.LclNum) ==
                    Configuration.TARGET_POINTER_SIZE;

                if (VisitLocalDef(compiler, asyncResumedLclAddr, isEntire, asyncResumedLclAddr.LclOffs,
                    new ValueSize(Configuration.TARGET_POINTER_SIZE), ref visitor) == VisitResult.Abort)
                {
                    return VisitResult.Abort;
                }
            }

            var retBufLclAddr = compiler.gtCallGetDefinedRetBufLclAddr(call);

            if (retBufLclAddr is not null)
            {
                var storeSize = new ValueSize(compiler.typGetObjLayout(call.RetClsHnd).Size);
                var isEntire = compiler.IsEntireAccess(retBufLclAddr.LclNum, retBufLclAddr.LclOffs, storeSize);
                return VisitLocalDef(compiler, retBufLclAddr, isEntire, retBufLclAddr.LclOffs, storeSize, ref visitor);
            }
        }

        return VisitResult.Continue;
    }

    private struct HasAnyLocalDefVisitor : ILocalDefVisitor
    {
        public readonly VisitResult Visit<TDef>(TDef def) where TDef : struct, ILocalDef => VisitResult.Abort;
    }

    public bool HasAnyLocalDefs(Compiler compiler)
    {
        var visitor = default(HasAnyLocalDefVisitor);
        return VisitLogicalLocalDefs(compiler, ref visitor) == VisitResult.Abort;
    }

    internal bool HasAnyLocalDefsInternal(Compiler compiler)
    {
        var visitor = default(HasAnyLocalDefVisitor);
        return VisitLogicalLocalDefsInternal(compiler, ref visitor) == VisitResult.Abort;
    }
}
