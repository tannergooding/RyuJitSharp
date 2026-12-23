// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Diagnostics;
using System.Numerics;
using static RyuJitSharp.GenTreeDebugFlags;

namespace RyuJitSharp;

public partial class Compiler
{
    [Conditional("DEBUG")]
    public void fgDebugCheckLinks()
    {
        if (compIsForInlining && compInlineResult.IsFailure)
        {
            return;
        }

        if (Configuration.DEBUG && (fgBBcount > 10000) && (expensiveDebugCheckLevel < 1))
        {
            return;
        }

        fgDebugCheckBlockLinks();

        foreach (var block in Blocks)
        {
            if (block.IsLIR)
            {
                _ = block.CheckLir(this, block, (activePhaseChecks & PhaseChecks.CHECK_LIR_UNUSED_VALUES) != 0);
            }
            else
            {
                fgDebugCheckStmtsList(block);
            }
        }

        fgDebugCheckSsa();
    }

    [Conditional("DEBUG")]
    public void fgDebugCheckStmtsList(BasicBlock block)
    {
        if ((block.FirstStmt is null) && (compPostImportationCleanupDone || block.HasFlag(BBF_IMPORTED)))
        {
            assert(!block.HasTerminator || (compIsForInlining && (block.Kind is BBJ_RETURN)));
        }

        foreach (var stmt in block.Statements)
        {
            noway_assert(stmt.PrevStmt is not null);

            if (stmt == block.FirstStmt)
            {
                noway_assert(stmt.PrevStmt.NextStmt is null);
            }
            else
            {
                noway_assert(stmt.PrevStmt.NextStmt == stmt);
            }

            if (stmt.NextStmt is not null)
            {
                noway_assert(stmt.NextStmt.PrevStmt == stmt);
            }
            else
            {
                noway_assert(block.LastStmt == stmt);
            }

            var tree = stmt.RootNode;
            noway_assert(tree is not null);
            fgDebugCheckFlagsAndTypes(tree, block);
            fgDebugCheckTerminator(block, tree, stmt.NextStmt is null);

            if (fgNodeThreading is NodeThreading.AllTrees or NodeThreading.LIR)
            {
                fgDebugCheckNodeLinks(block, stmt);
            }
        }
    }

    [Conditional("DEBUG")]
    public void fgDebugCheckTerminator(BasicBlock block, GenTree node, bool isLastNode)
    {
        if (isLastNode && block.HasTerminator && (!compIsForInlining || (block.Kind is not BBJ_RETURN)))
        {
            switch (block.Kind)
            {
                case BBJ_COND:
                {
                    assert(node.Oper.IsConditionalJump);
                    break;
                }

                case BBJ_SWITCH:
                {
                    assert(node.Oper is GT_SWITCH or GT_SWITCH_TABLE);
                    break;
                }

                case BBJ_RETURN:
                {
                    assert((node.Oper is GT_RETURN or GT_SWIFT_ERROR_RET or GT_RETURN_SUSPEND or GT_JMP) ||
                        ((node.Oper is GT_CALL) && node.AsCall().IsFastTailCall));
                    assert((node.Oper is GT_JMP or GT_CALL) == block.HasFlag(BBF_HAS_JMP));
                    break;
                }

                case BBJ_EHFILTERRET:
                {
                    assert((node.Oper is GT_RETFILT) && (node.Type is TYP_INT));
                    break;
                }

                default:
                {
                    unreached();
                    break;
                }
            }
        }
        else
        {
            assert(!node.Oper.IsConditionalJump &&
                (node.Oper is not GT_SWITCH and not GT_SWITCH_TABLE and not GT_RETURN and not GT_SWIFT_ERROR_RET and not GT_JMP and not GT_RETFILT));
        }
    }

    [Conditional("DEBUG")]
    public void fgDebugCheckFlagsAndTypes(GenTree tree, BasicBlock block)
    {
        fgDebugCheckType(tree);

        if (fgGlobalMorphDone && tree.Oper.IsAnyLocal)
        {
            ref var descriptor = ref lvaGetDesc(tree.AsLclVarCommon().LclNum);
            assert(!descriptor.lvPromoted || descriptor.lvDoNotEnregister ||
                (descriptor.IsImplicitByRef && (descriptor.lvFieldCnt == 0)));
        }

        var actualFlags = tree.Flags & GTF_ALL_EFFECT;
        var expectedFlags = GTF_EMPTY;

        if (tree.MayThrow(this))
        {
            expectedFlags |= GTF_EXCEPT;
        }

        if (tree.RequiresAsgFlag)
        {
            expectedFlags |= GTF_ASG;
        }

        if (tree.HasAnyLocalDefsInternal(this))
        {
            expectedFlags |= GTF_ASG;
        }

        if (tree.RequiresCallFlag(this))
        {
            expectedFlags |= GTF_CALL;
        }

        if (fgGlobalMorphDone && tree.RequiresGlobRefFlag(this))
        {
            expectedFlags |= GTF_GLOB_REF;
        }

        if ((tree.Flags & GTF_REVERSE_OPS) != 0)
        {
            assert(fgOperSupportsReverseOpEvalOrder(tree));
        }

        var op1 = tree.Oper.IsSimple ? tree.AsUnOp().Op1 : null;

        switch (tree.Oper)
        {
            case GT_STORE_LCL_VARS:
            {
                var store = tree.AsStoreLclVars();
                assert((store.Type is TYP_VOID) && (store.Count > 0));
                assert((tree.Flags & GTF_VAR_DEF) != 0);
                var sourceSize = store.Data.GetLayout(this).Size;

                for (var index = 0; index < store.Count; index++)
                {
                    ref var destination = ref store.GetDestination(index);
                    ref var local = ref lvaGetDesc(destination.LclNum);
                    var destinationSize = genTypeSize(local.Type);

                    assert((local.Type is not TYP_STRUCT) && !local.lvPromoted);
                    assert((destination.Flags & (GTF_VAR_DEF | GTF_VAR_USEASG)) == GTF_VAR_DEF);
                    assert((destination.Offset <= sourceSize) &&
                        (destinationSize <= sourceSize - destination.Offset));
                }

                fgDebugCheckStoreLclVarsDisjoint(store);
                break;
            }

            case GT_STORE_LCL_VAR:
            case GT_STORE_LCL_FLD:
            {
                assert((tree.Flags & GTF_VAR_DEF) != 0);

                if (Configuration.DEBUG &&
                    (!fgImplicitByRefLclFldsStale || (tree.Oper is not GT_STORE_LCL_FLD) ||
                     (lvaGetDesc(tree.AsLclFld().LclNum).Type != lvaGetImplicitByRefParamType()) ||
                     !lvaIsImplicitByRefLocal(tree.AsLclFld().LclNum)))
                {
                    assert(((tree.Flags & GTF_VAR_USEASG) != 0) ==
                        ((tree.Oper is GT_STORE_LCL_FLD) && tree.AsLclFld().IsPartial(this)));
                }
                break;
            }

            case GT_CATCH_ARG:
            case GT_ASYNC_CONTINUATION:
            {
                expectedFlags |= GTF_ORDER_SIDEEFF;
                break;
            }

            case GT_MEMORYBARRIER:
            {
                expectedFlags |= GTF_GLOB_REF | GTF_ASG;
                break;
            }

            case GT_QMARK:
            {
                if (op1 is not GenTree condition)
                {
                    NO_WAY("GT_QMARK has no condition");
                    break;
                }

                assert(((activePhaseChecks & PhaseChecks.CHECK_IR_RELAXED) != 0) || !condition.CanCse);
                assert(condition.Oper.IsCompare || condition.IsIntegralConst(0) || condition.IsIntegralConst(1));
                break;
            }

            case GT_RET_EXPR:
            {
                expectedFlags |= GTF_CALL;
                break;
            }

            case GT_IND:
            {
                assert(((tree.Flags & GTF_IND_TGT_NOT_HEAP) == 0) || ((tree.Flags & GTF_IND_TGT_HEAP) == 0));
                break;
            }

            case GT_CALL:
            {
                var call = tree.AsCall();

                if (!fgGlobalMorphDone && call.CanTailCall && gtIsRecursiveCall(call))
                {
                    assert((optMethodFlags & OMF_HAS_RECURSIVE_TAILCALL) != 0);
                    assert(block.HasFlag(BBF_RECURSIVE_TAILCALL));
                }
                break;
            }

            case GT_CMPXCHG:
            {
                expectedFlags |= GTF_GLOB_REF | GTF_ASG;
                break;
            }

            case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
            {
                var intrinsic = tree.AsHWIntrinsic();
                var intrinsicId = intrinsic.HWIntrinsicId;

                if (intrinsic.IsMemoryLoad())
                {
                    assert(tree.MayThrow(this));
                    expectedFlags |= GTF_GLOB_REF;
                }
                else if (intrinsic.IsMemoryStore(out _))
                {
                    assert(tree.RequiresAsgFlag);
                    assert(tree.MayThrow(this));
                    expectedFlags |= GTF_GLOB_REF;
                }
                else if (HWIntrinsicInfo.HasSpecialSideEffect(intrinsicId))
                {
                    switch (intrinsicId)
                    {
                        case NI_X86Base_LoadFence when Configuration.TARGET_XARCH:
                        case NI_X86Base_MemoryFence when Configuration.TARGET_XARCH:
                        case NI_X86Base_StoreFence when Configuration.TARGET_XARCH:
                        case NI_X86Serialize_Serialize when Configuration.TARGET_XARCH:
                        {
                            assert(tree.RequiresAsgFlag);
                            expectedFlags |= GTF_GLOB_REF;
                            break;
                        }

                        case NI_X86Base_Pause when Configuration.TARGET_XARCH:
                        case NI_X86Base_Prefetch0 when Configuration.TARGET_XARCH:
                        case NI_X86Base_Prefetch1 when Configuration.TARGET_XARCH:
                        case NI_X86Base_Prefetch2 when Configuration.TARGET_XARCH:
                        case NI_X86Base_PrefetchNonTemporal when Configuration.TARGET_XARCH:
                        {
                            assert(tree.RequiresCallFlag(this));
                            expectedFlags |= GTF_GLOB_REF;
                            break;
                        }

                        case NI_Vector_op_Division when Configuration.TARGET_XARCH:
                        {
                            assert(intrinsic.SimdSize is 16 or 32);
                            break;
                        }
                        case NI_X86Base_DivRem or NI_X86Base_X64_DivRem when Configuration.TARGET_XARCH:
                        {
                            break;
                        }
                        case NI_ArmBase_Yield when Configuration.TARGET_ARM64:
                        case NI_Sve_GatherPrefetch16Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_GatherPrefetch32Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_GatherPrefetch64Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_GatherPrefetch8Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_Prefetch16Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_Prefetch32Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_Prefetch64Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_Prefetch8Bit when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrByte when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrDouble when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrInt16 when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrInt32 when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrInt64 when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrSByte when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrSingle when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrUInt16 when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrUInt32 when Configuration.TARGET_ARM64:
                        case NI_Sve_GetFfrUInt64 when Configuration.TARGET_ARM64:
                        case NI_Sve_SetFfr when Configuration.TARGET_ARM64:
                        {
                            assert(tree.RequiresCallFlag(this));
                            expectedFlags |= GTF_GLOB_REF;
                            break;
                        }
                        default:
                        {
                            assert(false, "Unhandled HWIntrinsic with special side effect");
                            break;
                        }
                    }
                }
                break;
            }
            default:
            {
                break;
            }
        }

        _ = tree.VisitOperands(operand => {
            fgDebugCheckFlagsAndTypes(operand, block);
            expectedFlags |= operand.Flags & GTF_ALL_EFFECT;
            return GenTree.VisitResult.Continue;
        });

        fgDebugCheckFlagsHelper(tree, actualFlags, expectedFlags);
    }

    [Conditional("DEBUG")]
    public void fgDebugCheckStoreLclVarsDisjoint(GenTreeStoreLclVars store)
    {
        for (var index = 0; index < store.Count; index++)
        {
            var destination = store.GetDestination(index);
            var start = destination.Offset;
            var end = unchecked(start + genTypeSize(lvaGetDesc(destination.LclNum).Type));

            for (var otherIndex = 0; otherIndex < index; otherIndex++)
            {
                var other = store.GetDestination(otherIndex);
                var otherStart = other.Offset;
                var otherEnd = unchecked(otherStart + genTypeSize(lvaGetDesc(other.LclNum).Type));
                assert((end <= otherStart) || (otherEnd <= start));
            }
        }
    }

    [Conditional("DEBUG")]
    public void fgDebugCheckType(GenTree node)
    {
        if (node.Type is TYP_ULONG or TYP_UINT)
        {
            gtDispTree(node);
            assert(false, "TYP_ULONG and TYP_UINT are not legal in IR");
        }

        switch (node.Oper)
        {
            case GT_NOP:
            case GT_JTRUE:
            case GT_BOUNDS_CHECK:
            {
                if (node.Type is not TYP_VOID)
                {
                    gtDispTree(node);
                    assert(false, "The tree is expected to be of TYP_VOID type");
                }
                break;
            }
        }

        if (varTypeIsSmall(node.Type))
        {
            if (node.Oper is GT_COMMA)
            {
                return;
            }

            if (node.Oper.IsIndir || (node.Oper is GT_PHI or GT_PHI_ARG) ||
                node.IsPhiDefn || node.Oper.IsAnyLocal)
            {
                return;
            }

            gtDispTree(node);
            assert(false, "Unexpected small type in IR");
        }
    }

    private bool fgOperSupportsReverseOpEvalOrder(GenTree tree)
    {
        if (Configuration.TARGET_WASM)
        {
            return false;
        }

        if (tree.Oper.IsBinary)
        {
            var op = tree.AsOp();

            if ((op.Op1 is null) || (op.Op2 is null) || (tree.Oper is GT_COMMA or GT_BOUNDS_CHECK))
            {
                return false;
            }

            return (tree.Oper is not GT_INTRINSIC) ||
                !IsIntrinsicImplementedByUserCall(tree.AsIntrinsic().IntrinsicName);
        }

        if (tree.Oper.IsMultiOp)
        {
            var multiOp = tree.AsMultiOp();
            return (multiOp.Operands.Length == 2) && !multiOp.IsUserCall;
        }
        return false;
    }

    [Conditional("DEBUG")]
    private static void fgDebugCheckDispFlags(GenTree tree, GenTreeFlags dispFlags)
    {
        if (tree.Oper is GT_IND)
        {
            jitprintf($"{(((dispFlags & GTF_IND_INVARIANT) != 0) ? '#' : '-')}");
            jitprintf($"{(((dispFlags & GTF_IND_NONFAULTING) != 0) ? 'n' : '-')}");
            jitprintf($"{(((dispFlags & GTF_IND_NONNULL) != 0) ? '@' : '-')}");
        }

        _ = GenTree.gtDispFlags(dispFlags);
    }

    [Conditional("DEBUG")]
    public void fgDebugCheckFlagsHelper(GenTree tree, GenTreeFlags actualFlags, GenTreeFlags expectedFlags)
    {
        if ((expectedFlags & ~actualFlags) != 0)
        {
            PrintFlags("Missing", expectedFlags & ~actualFlags);
            noway_assert(false, "Missing flags on tree");
            PrintFlags("Missing", expectedFlags & ~actualFlags);
        }
        else if ((actualFlags & ~expectedFlags) != 0)
        {
            var flagsToCheck = ~GTF_GLOB_REF;

            if (tree.SupportsOrderingSideEffect())
            {
                flagsToCheck &= ~GTF_ORDER_SIDEEFF;
            }

            if ((tree.Oper is GT_IND or GT_STOREIND) &&
                tree.AsIndir().Addr.IsIconHandle() &&
                tree.AsIndir().Addr.AsIntCon().IsIconHandle(GTF_ICON_FTN_ADDR))
            {
                flagsToCheck &= ~GTF_IND_INVARIANT;
            }

            var extraFlags = actualFlags & ~expectedFlags & flagsToCheck;

            if (extraFlags != 0)
            {
                var isRelaxed = (activePhaseChecks & PhaseChecks.CHECK_IR_RELAXED) != 0;

                if (!isRelaxed || verbose)
                {
                    PrintFlags("Extra", extraFlags);
                }

                if (isRelaxed)
                {
                    Metrics.IRExtraFlags += BitOperations.PopCount((uint)extraFlags);
                    return;
                }

                noway_assert(false, "Extra flags on tree");
                PrintFlags("Extra", extraFlags);
            }
        }

        void PrintFlags(string kind, GenTreeFlags flags)
        {
            jitprintf($"{kind} flags on tree [{tree.TreeId:D6}]: ");
            fgDebugCheckDispFlags(tree, flags);
            jitprintf("\n");
            gtDispTree(tree);
        }
    }
}
