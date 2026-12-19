// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class LinearScan
{
    internal void resolveRegistersWithLocals()
    {
        if (!_enregisterLocalVars)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.LocalRegisterResolutionRequiresEnregisteredLocals
    );
            return;
        }
        // Reconstruct assignments from entry definitions rather than trusting allocation's final register state.
        for (var index = 0; (int)_regIndices[index] < _availableRegCount; index++)
        {
            var record = getRegisterRecord(_regIndices[index]);
            var assigned = record.assignedInterval;
            if (assigned is not null)
            {
                assigned.assignedReg = null;
                assigned.physReg = REG_NA;
            }
            record.assignedInterval = null;
            record.recentRefPosition = null;
        }

        assert(localVarIntervals is not null);
        for (var index = 0; index < _compiler.lvaTrackedCount; index++)
        {
            var interval = localVarIntervals[index];
            if (interval is not null)
            {
                interval.recentRefPosition = null;
                interval.isActive = false;
            }
            else
            {
                assert(!getTrackedLocal(index).lvLRACandidate);
            }
        }

        var referenceIndex = 0;
        var firstBlock = _compiler.fgFirstBB;
        if (firstBlock is null)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.LocalRegisterResolutionRequiresAnEntryBlock
    );
            return;
        }
        var entryMap = getInVarToRegMap(checked((uint)firstBlock.bbNum));
        if (entryMap is null)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.LocalRegisterResolutionRequiresAnEntryVariableMap
    );
            return;
        }
        for (; referenceIndex < refPositions.Count; referenceIndex++)
        {
            var reference = refPositions[referenceIndex];
            if (reference.refType is not RefType.RefTypeParamDef and not RefType.RefTypeZeroInit)
            {
                break;
            }

            var interval = reference.getInterval();
            assert(interval.isLocalVar);
            resolveLocalRef(null, null, reference);
            var register = REG_STK;
            if (!reference.spillAfter && (reference.registerAssignment != SRBM_NONE))
            {
                register = reference.assignedReg();
            }
            else
            {
                interval.isActive = false;
            }
            setVarReg(entryMap, interval.getVarIndex(_compiler), register);
        }

        for (var block = startBlockSequence(); block is not null; block = moveToNextBlock())
        {
            assert(_currentBlockNumber == block.bbNum);
            if (referenceIndex >= refPositions.Count)
            {
                FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.LocalRegisterResolutionRequiresABlockReference
    );
                return;
            }
            _currentBlockStartLocation = refPositions[referenceIndex].nodeLocation;
            if (block != firstBlock)
            {
                processBlockStartLocations(block);
            }

            for (; referenceIndex < refPositions.Count; referenceIndex++)
            {
                var reference = refPositions[referenceIndex];
                if (reference.refType is not RefType.RefTypeDummyDef)
                {
                    break;
                }

                assert(reference.isIntervalRef());
                reference.reload = false;
                resolveLocalRef(null, null, reference);
                var interval = reference.getInterval();
                var register = reference.registerAssignment != SRBM_NONE ? reference.assignedReg() : REG_STK;
                if (register == REG_STK)
                {
                    interval.isActive = false;
                }
                setInVarRegForBB(_currentBlockNumber, interval.varNum, register);
            }

            if (referenceIndex >= refPositions.Count || refPositions[referenceIndex].refType is not RefType.RefTypeBB)
            {
                FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.LocalRegisterResolutionRequiresAnOrderedBlockReference
    );
                return;
            }
            referenceIndex++;

            for (; referenceIndex < refPositions.Count; referenceIndex++)
            {
                var reference = refPositions[referenceIndex];
                var kind = reference.refType;
                if (kind is RefType.RefTypeBB or RefType.RefTypeDummyDef)
                {
                    break;
                }

                assert(!reference.reload || (!reference.copyReg && !reference.moveReg));
                assert(!reference.copyReg || !reference.moveReg);
                switch (kind)
                {
                    case RefType.RefTypeUpperVectorSave:
                    case RefType.RefTypeUpperVectorRestore:
                    {
                        if (!Configuration.FEATURE_PARTIAL_SIMD_CALLEE_SAVE)
                        {
                            if (Configuration.DETAILED_FATAL_ERROR_MESSAGES)
                            {
                                FatalJitException.ThrowFatalJitException(
                                    FatalJitErrorCode.UnexpectedLocalResolutionReferenceArgument,
                                    kind);
                            }
                            else
                            {
                                FatalJitException.ThrowFatalJitException(
                                    FatalJitErrorCode.UnexpectedLocalResolutionReferenceArgument);
                            }

                            return;
                        }
                        break;
                    }

                    case RefType.RefTypeUse:
                    case RefType.RefTypeDef:
                    {
                        break;
                    }

                    case RefType.RefTypeFixedReg:
                    case RefType.RefTypeExpUse:
                    {
                        if (kind is RefType.RefTypeExpUse)
                        {
                            var nextBlock = getNextBlock();
                            assert(nextBlock is null ||
                                !VarSetOps.IsMember(_compiler, nextBlock.bbLiveIn,
                                    checked((int)reference.getInterval().getVarIndex(_compiler))));
                        }
                        assert(reference.referent is not null);
                        reference.referent.recentRefPosition = reference;
                        continue;
                    }

                    case RefType.RefTypeKill:
                    case RefType.RefTypeKillGCRefs:
                    {
                        continue;
                    }

                    default:
                    {
                        if (Configuration.DETAILED_FATAL_ERROR_MESSAGES)
                        {
                            FatalJitException.ThrowFatalJitException(
                                FatalJitErrorCode.UnexpectedLocalResolutionReferenceArgument,
                                kind);
                        }
                        else
                        {
                            FatalJitException.ThrowFatalJitException(
                                FatalJitErrorCode.UnexpectedLocalResolutionReferenceArgument);
                        }

                        return;
                    }
                }

                updateMaxSpill(reference);
                var tree = reference.treeNode;
                var interval = reference.getInterval();
                if (Configuration.FEATURE_PARTIAL_SIMD_CALLEE_SAVE &&
                    kind is RefType.RefTypeUpperVectorSave)
                {
                    if (tree is null)
                    {
                        FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.UpperVectorSavesRequireAKillNode);
                        return;
                    }
                    if (interval.isUpperVector)
                    {
                        var local = interval.relatedInterval;
                        if (local is null)
                        {
                            FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.UpperVectorIntervalRequiresItsLocal);
                            return;
                        }
                        if (local.physReg != REG_NA && !local.isPartiallySpilled)
                        {
                            if (!reference.skipSaveRestore)
                            {
                                assert((regMaskTP.CreateFromRegNum(local.physReg,
                                    genSingleTypeRegMask(local.physReg)) & getKillSetForNode(tree)).IsEmpty);
                                var referent = reference.referent;
                                if (referent is null)
                                {
                                    FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.UpperVectorSaveRequiresItsInterval);
                                    return;
                                }
                                referent.recentRefPosition = reference;
                                insertUpperVectorSave(tree, reference, interval, block);
                            }
                            if (!reference.IsExtraUpperVectorSave())
                            {
                                local.isPartiallySpilled = true;
                            }
                            else
                            {
                                assert(!reference.liveVarUpperSave);
                            }
                        }
                    }
                    else
                    {
                        assert(!interval.isLocalVar && interval.firstRefPosition!.spillAfter);
                    }
                    continue;
                }
                if (kind is RefType.RefTypeUpperVectorRestore)
                {
                    var local = interval.relatedInterval;
                    if (local is null)
                    {
                        FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.UpperVectorRestoresRequireALocal);
                        return;
                    }
                    assert(interval.isUpperVector);
                    if (local.physReg != REG_NA)
                    {
                        assert(local.isPartiallySpilled);
                        assert(local.assignedReg is not null &&
                            local.assignedReg.regNum == local.physReg &&
                            ReferenceEquals(local.assignedReg.assignedInterval, local));
                        if (!reference.skipSaveRestore)
                        {
                            insertUpperVectorRestore(tree, reference, interval, block);
                        }
                    }
                    local.isPartiallySpilled = false;
                    continue;
                }
                if (tree is null)
                {
                    continue;
                }

                assert(reference.isIntervalRef());
                if (interval.isInternal)
                {
                    _compiler.codeGen!.InternalRegisters.Add(tree, new regMaskTP(reference.registerAssignment));
                    continue;
                }

                writeRegisters(reference, tree);
                if (interval.isLocalVar && (tree.Oper is GT_STORE_LCL_VARS))
                {
                    resolveLocalRef(block, tree, reference);
                }
                else if (interval.isLocalVar && (tree.Oper is GT_LCL_VAR or GT_STORE_LCL_VAR))
                {
                    resolveLocalRef(block, tree.AsLclVar(), reference);
                }
                else if (reference.spillAfter || reference.nextRefPosition?.moveReg == true)
                {
                    if (Configuration.TARGET_XARCH && varTypeIsSimd(tree.Type))
                    {
                        setContainsAVXFlags((uint)tree.Type.Size);
                    }

                    if (reference.spillAfter)
                    {
                        tree.Flags |= GTF_SPILL;
                        if (tree.IsReuseRegVal)
                        {
                            tree.IsReuseRegVal = false;
                        }
                        if (tree.IsMultiRegNode)
                        {
                            tree.SetRegSpillFlagByIdx(GTF_SPILL, checked((int)reference.getMultiRegIdx()));
                        }
                    }

                    var nextReference = reference.nextRefPosition;
                    if (nextReference is null)
                    {
                        FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.SpilledOrMovedTemporaryRequiresItsNextReference
    );
                        return;
                    }
                    if ((Configuration.DEBUG && alwaysInsertReload()) ||
                        (nextReference.assignedReg() != reference.assignedReg()))
                    {
                        if (Configuration.FEATURE_PARTIAL_SIMD_CALLEE_SAVE &&
                            !interval.isUpperVector &&
                            nextReference.refType is RefType.RefTypeUpperVectorSave)
                        {
                            assert(!interval.isLocalVar);
                            var nextVectorReference = nextReference.nextRefPosition;
                            if (nextVectorReference is null)
                            {
                                FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.SavedTemporaryRequiresALaterUse);
                                return;
                            }

                            nextReference = nextVectorReference;
                            assert(nextReference.refType is not RefType.RefTypeUpperVectorSave);
                        }
                        if (!Configuration.FEATURE_PARTIAL_SIMD_CALLEE_SAVE || !interval.isUpperVector)
                        {
                            if (nextReference.assignedReg() != REG_NA)
                            {
                                insertCopyOrReload(block, tree, reference.getMultiRegIdx(), nextReference);
                            }
                            else
                            {
                                assert(nextReference.RegOptional());
                                if (reference.spillAfter && kind is RefType.RefTypeDef &&
                                    nextReference.refType is RefType.RefTypeUse)
                                {
                                    assert(nextReference.treeNode is null);
                                    tree.Flags |= GTF_NOREG_AT_USE;
                                }
                            }
                        }
                    }
                }

                if (Configuration.TARGET_XARCH &&
                    varTypeIsSimd(tree.Type) && tree.Oper.IsLocalStore && (tree.RegNum != REG_NA))
                {
                    var source = tree.AsLclVarCommon().Data;
                    if (!source.IsContained && (source.RegNum != tree.RegNum))
                    {
                        setContainsAVXFlags((uint)tree.Type.Size);
                    }
                }
            }

            processBlockEndLocations(block);
        }

        if (Configuration.DEBUG && VERBOSE)
        {
            dumpLocalResolutionBoundaries();
        }
        resolveEdges();
        finalizeLocalRegisterAssignments();

        if (Configuration.DEBUG && VERBOSE)
        {
            jitprintf("Trees after linear scan register allocator (LSRA)\n");
            _compiler.fgDispBasicBlocks(true);
        }
        verifyFinalAllocationWithLocals();
        _compiler.raMarkStkVars();
        recordMaxSpill();
    }
}
