// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Compiler
{
    private const MemoryKindSet AllLoopMemoryKinds = (1 << (int)MemoryKindCount) - 1;

    private bool optVNLoopMayContainBlock(FlowGraphNaturalLoop loop, BasicBlock block)
    {
        assert(vnStore is not null);
        assert(_blockToLoop is not null);

        var blockToLoop = _blockToLoop!;
        assert(blockToLoop.GetLoops() == vnStore.GetLoops());

        if (!blockToLoop.IsKnownBlock(block))
        {
            assert(false);
            return true;
        }

        return blockToLoop.IsInLoop(loop, block);
    }

    public bool optVNIsLoopInvariant(ValueNum vn, FlowGraphNaturalLoop loop, VNSet loopVnInvariantCache)
    {
        assert(vnStore is not null);

        if (vn == ValueNumStore.NoVN)
        {
            return false;
        }

        if (vnStore.IsVNConstant(vn) || (vn == ValueNumStore.VNForVoid()))
        {
            return true;
        }

        if (loopVnInvariantCache.TryGetValue(vn, out var previousResult))
        {
            return previousResult;
        }

        var result = true;
        VNFuncApp funcApp = default;
        VNPhiDef phiDef = default;
        VNMemoryPhiDef memoryPhiDef = default;
        // Loop indices in memory and opaque VNs belong to the value-numbering snapshot.
        var vnLoops = vnStore.GetLoops();
        assert(vnLoops is not null);
        assert(loop.DfsTree == vnLoops.DfsTree);

        if (vnStore.GetVNFunc(vn, ref funcApp))
        {
            if (funcApp.FuncIs(VNF_MemOpaque))
            {
                var loopIndex = funcApp.GetArg(0);
                if (loopIndex == ValueNumStore.UnknownLoop)
                {
                    result = false;
                }
                else if (loopIndex != ValueNumStore.NoLoop)
                {
                    if (unchecked((uint)loopIndex) >= unchecked((uint)vnLoops.NumLoops))
                    {
                        assert(false);
                        result = false;
                    }
                    else
                    {
                        var otherLoop = vnLoops.GetLoopByIndex(loopIndex);
                        assert(otherLoop is not null);
                        result = !optVNLoopMayContainBlock(loop, otherLoop.Header);
                    }
                }
            }
            else if (funcApp.FuncIs(VNF_ByrefExposedStore))
            {
                result = optVNIsLoopInvariant(funcApp.GetArg(3), loop, loopVnInvariantCache);
            }
            else
            {
                for (var index = 0; index < funcApp.Arity; index++)
                {
                    if (funcApp.FuncIs(VNF_MapStore))
                    {
                        assert(funcApp.Arity == 4);
                        if (index == 3)
                        {
                            var loopIndex = funcApp.GetArg(3);
                            assert((loopIndex == ValueNumStore.NoLoop) ||
                                (unchecked((uint)loopIndex) < unchecked((uint)vnLoops.NumLoops)));
                            if (loopIndex == ValueNumStore.NoLoop)
                            {
                                result = true;
                            }
                            else if (unchecked((uint)loopIndex) >= unchecked((uint)vnLoops.NumLoops))
                            {
                                result = false;
                            }
                            else
                            {
                                var otherLoop = vnLoops.GetLoopByIndex(loopIndex);
                                assert(otherLoop is not null);
                                result = !optVNLoopMayContainBlock(loop, otherLoop.Header);
                            }
                            break;
                        }
                    }

                    if (!optVNIsLoopInvariant(funcApp.GetArg(index), loop, loopVnInvariantCache))
                    {
                        result = false;
                        break;
                    }
                }
            }
        }
        else if (vnStore.GetPhiDef(vn, ref phiDef))
        {
            var definitionBlock = lvaTable[phiDef.LclNum].GetPerSsaData(phiDef.SsaDef).Block;
            if (definitionBlock is not BasicBlock block)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.SSADefinitionBlockMustBeAssignedBeforeLoopInvarianceAnalysis);
                return false;
            }

            result = !optVNLoopMayContainBlock(loop, block);
        }
        else if (vnStore.GetMemoryPhiDef(vn, ref memoryPhiDef))
        {
            result = !optVNLoopMayContainBlock(loop, memoryPhiDef.Block);
        }

        loopVnInvariantCache[vn] = result;
        return result;
    }

    public void optComputeLoopSideEffects()
    {
        assert(_loops is not null);

        _loopSideEffects = _loops.NumLoops == 0 ? null : new LoopSideEffects[_loops.NumLoops];

        foreach (var loop in _loops.InReversePostOrder())
        {
            var effects = new LoopSideEffects
            {
                VarInOut = VarSetOps.MakeEmpty(this),
                VarUseDef = VarSetOps.MakeEmpty(this),
            };
            _loopSideEffects![loop.Index] = effects;
        }

        if (_loops.NumLoops == 0)
        {
            return;
        }

        if (_blockToLoop is not BlockToNaturalLoopMap blockToLoop)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.LoopSideEffectAnalysisRequiresABlockToLoopMap);
            return;
        }

        foreach (var loop in _loops.InReversePostOrder())
        {
            if (loop.Parent is not null)
            {
                continue;
            }

            _ = loop.VisitLoopBlocksReversePostOrder(block => {
                var mostNestedLoop = blockToLoop.GetLoop(block);
                assert(mostNestedLoop is not null);
                optComputeLoopSideEffectsOfBlock(block, mostNestedLoop);
                return BasicBlockVisit.Continue;
            });
        }
    }

    private unsafe void optComputeLoopSideEffectsOfBlock(BasicBlock block, FlowGraphNaturalLoop mostNestedLoop)
    {
        assert(_loopSideEffects is not null);
        assert(vnStore is not null);
        JITDUMP($"optComputeLoopSideEffectsOfBlock {FMT_BB(block.bbNum)}, mostNestedLoop L{mostNestedLoop.Index:D2}\n");
        AddVariableLivenessAllContainingLoops(mostNestedLoop, block);

        var memoryHavoc = 0;

        for (var stmt = block.GetFirstNonPhiDef(); stmt is not null; stmt = stmt.NextStmt)
        {
            foreach (var tree in stmt.TreeList)
            {
                var oper = tree.Oper;

                if (memoryHavoc == AllLoopMemoryKinds)
                {
                    if (oper is GT_CALL)
                    {
                        AddContainsCallAllContainingLoops(mostNestedLoop);
                    }

                    if (_loopSideEffects[mostNestedLoop.Index].ContainsCall)
                    {
                        break;
                    }

                    continue;
                }

                switch (oper)
                {
                    case GT_STORE_LCL_VAR:
                    case GT_STORE_LCL_FLD:
                    {
                        var local = tree.AsLclVarCommon();
                        var dataVN = local.Data._vnPair.Liberal;

                        if ((oper is GT_STORE_LCL_VAR) && (dataVN != ValueNumStore.NoVN))
                        {
                            dataVN = vnStore.VNNormalValue(dataVN);
                            if (local.HasSsaName)
                            {
                                ref var ssa = ref lvaGetDesc(local.LclNum).GetPerSsaData(local.SsaNum);
                                ssa._vnPair.Liberal = dataVN;
                            }
                        }

                        if (lvaGetDesc(local.LclNum).IsAddressExposed)
                        {
                            memoryHavoc |= 1 << (int)ByrefExposed;
                        }

                        break;
                    }

                    case GT_IND:
                    case GT_BLK:
                    {
                        if (tree.AsIndir().IsVolatile)
                        {
                            memoryHavoc |= AllLoopMemoryKinds;
                        }

                        break;
                    }

                    case GT_STOREIND:
                    case GT_STORE_BLK:
                    {
                        if (tree.AsIndir().IsVolatile)
                        {
                            memoryHavoc |= AllLoopMemoryKinds;
                            continue;
                        }

                        var addr = tree.AsIndir().Addr.EffectiveVal;
                        if ((addr.Type is TYP_BYREF) && (addr.Oper is GT_LCL_VAR))
                        {
                            var local = addr.AsLclVar();
                            if (local.HasSsaName)
                            {
                                var argVN = lvaGetDesc(local.LclNum).GetPerSsaData(local.SsaNum)._vnPair.Liberal;
                                VNFuncApp funcApp = default;
                                if ((argVN != ValueNumStore.NoVN) && vnStore.GetVNFunc(argVN, ref funcApp) &&
                                    funcApp.FuncIs(VNF_PtrToArrElem))
                                {
                                    assert(vnStore.IsVNHandle(funcApp.GetArg(0)));
                                    var elemType = (CORINFO_CLASS_HANDLE)
                                        (CORINFO_CLASS_STRUCT_*)vnStore.ConstantValue<nint>(funcApp.GetArg(0));
                                    AddModifiedElemTypeAllContainingLoops(mostNestedLoop, elemType);
                                    memoryHavoc |= 1 << (int)ByrefExposed;
                                    continue;
                                }
                            }

                            memoryHavoc |= AllLoopMemoryKinds;
                        }
                        else if (addr.IsArrayAddr(out var arrAddr))
                        {
                            var elemType = EncodeElemType(arrAddr.ElemType, arrAddr.ElemClassHandle);
                            AddModifiedElemTypeAllContainingLoops(mostNestedLoop, elemType);
                            memoryHavoc |= 1 << (int)ByrefExposed;
                        }
                        else if (addr.IsFieldAddr(this, out var baseAddr, out var fieldSeq, out _))
                        {
                            if (fieldSeq is null)
                            {
                                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.FieldAddressMustCarryAFieldSequence);
                            }

                            var fieldKind = baseAddr is not null
                                ? FieldKindForVN.WithBaseAddr : FieldKindForVN.SimpleStatic;
                            AddModifiedFieldAllContainingLoops(mostNestedLoop, fieldSeq.FieldHandle, fieldKind);
                            memoryHavoc |= 1 << (int)ByrefExposed;
                        }
                        else
                        {
                            memoryHavoc |= AllLoopMemoryKinds;
                        }

                        break;
                    }

                    case GT_COMMA:
                    {
                        tree._vnPair = tree.AsOp().Op2._vnPair;
                        break;
                    }

                    case GT_ARR_ADDR:
                    {
                        var arrAddr = tree.AsArrAddr();
                        var elemType = EncodeElemType(arrAddr.ElemType, arrAddr.ElemClassHandle);
                        var elemTypeVN = vnStore.VNForHandle((nint)elemType, GTF_ICON_CLASS_HDL);
                        var ptrToElemVN = vnStore.VNForFunc(TYP_BYREF, VNF_PtrToArrElem,
                            elemTypeVN, ValueNumStore.VNForNull(), ValueNumStore.VNForNull(),
                            ValueNumStore.VNForNull());
                        tree._vnPair.SetBoth(ptrToElemVN);
                        break;
                    }

                    case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
                    {
                        if (tree.AsHWIntrinsic().IsMemoryStoreOrBarrier)
                        {
                            memoryHavoc |= AllLoopMemoryKinds;
                        }

                        break;
                    }

                    case GT_LOCKADD:
                    case GT_XORR:
                    case GT_XAND:
                    case GT_XADD:
                    case GT_XCHG:
                    case GT_CMPXCHG:
                    case GT_MEMORYBARRIER:
                    {
                        memoryHavoc |= AllLoopMemoryKinds;
                        break;
                    }

                    case GT_CALL:
                    {
                        var call = tree.AsCall();
                        AddContainsCallAllContainingLoops(mostNestedLoop);

                        if (call.IsHelperCall())
                        {
                            var helper = call.HelperNum;
                            if (helper.MutatesHeap || helper.MayRunCctor)
                            {
                                memoryHavoc |= AllLoopMemoryKinds;
                            }
                        }
                        else
                        {
                            memoryHavoc |= AllLoopMemoryKinds;
                        }

                        break;
                    }

                    default:
                    {
                        assert(!tree.RequiresAsgFlag);
                        break;
                    }
                }
            }

            stmt.RootNode._vnPair.SetBoth(ValueNumStore.NoVN);
        }

        if (memoryHavoc != 0)
        {
            optRecordLoopNestsMemoryHavoc(mostNestedLoop, memoryHavoc);
        }
    }

    public void optRecordLoopNestsMemoryHavoc(FlowGraphNaturalLoop loop, MemoryKindSet memoryHavoc)
    {
        assert(_loopSideEffects is not null);

        for (var current = (FlowGraphNaturalLoop?)loop; current is not null; current = current.Parent)
        {
            for (var kind = ByrefExposed; kind < MemoryKindCount; kind++)
            {
                if ((memoryHavoc & (1 << (int)kind)) != 0)
                {
                    _loopSideEffects[current.Index].HasMemoryHavoc[(int)kind] = true;
                }
            }
        }
    }

    public void AddContainsCallAllContainingLoops(FlowGraphNaturalLoop loop)
    {
        assert(_loopSideEffects is not null);

        for (var current = (FlowGraphNaturalLoop?)loop; current is not null; current = current.Parent)
        {
            _loopSideEffects[current.Index].ContainsCall = true;
        }
    }

    public void AddVariableLivenessAllContainingLoops(FlowGraphNaturalLoop loop, BasicBlock block)
    {
        assert(_loopSideEffects is not null);

        for (var current = (FlowGraphNaturalLoop?)loop; current is not null; current = current.Parent)
        {
            _loopSideEffects[current.Index].AddVariableLiveness(this, block);
        }
    }

    public unsafe void AddModifiedFieldAllContainingLoops(FlowGraphNaturalLoop loop,
        CORINFO_FIELD_HANDLE fieldHandle, FieldKindForVN fieldKind)
    {
        assert(_loopSideEffects is not null);

        for (var current = (FlowGraphNaturalLoop?)loop; current is not null; current = current.Parent)
        {
            _loopSideEffects[current.Index].AddModifiedField(this, fieldHandle, fieldKind);
        }
    }

    public unsafe void AddModifiedElemTypeAllContainingLoops(FlowGraphNaturalLoop loop,
        CORINFO_CLASS_HANDLE classHandle)
    {
        assert(_loopSideEffects is not null);

        for (var current = (FlowGraphNaturalLoop?)loop; current is not null; current = current.Parent)
        {
            _loopSideEffects[current.Index].AddModifiedElemType(this, classHandle);
        }
    }
}
