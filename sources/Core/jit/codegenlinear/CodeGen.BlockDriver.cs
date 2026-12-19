// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    private struct LiveInRegisterSetVisitor : IBitSetVisitor<LiveInRegisterSetVisitor>
    {
        private readonly CodeGen _codeGen;
        private readonly nint[]? _removedGCVars;
        private readonly nint[]? _addedGCVars;

        public regMaskTP NewLiveRegSet;
        public regMaskTP NewRegGCrefSet;
        public regMaskTP NewRegByrefSet;

        public LiveInRegisterSetVisitor(CodeGen codeGen, nint[]? removedGCVars, nint[]? addedGCVars)
        {
            _codeGen = codeGen;
            _removedGCVars = removedGCVars;
            _addedGCVars = addedGCVars;
            NewLiveRegSet = RBM_NONE;
            NewRegGCrefSet = RBM_NONE;
            NewRegByrefSet = RBM_NONE;
        }

        public bool Visit(int varIndex)
        {
            var compiler = _codeGen._compiler;
            ref var varDsc = ref compiler.lvaGetDesc(compiler.lvaTrackedIndexToLclNum(varIndex));

            if (varDsc.lvIsInReg)
            {
                var regMask = _codeGen.genGetRegMask(in varDsc);
                NewLiveRegSet |= regMask;
                if (varDsc.Type == TYP_REF)
                {
                    NewRegGCrefSet |= regMask;
                }
                else if (varDsc.Type == TYP_BYREF)
                {
                    NewRegByrefSet |= regMask;
                }

                if (!varDsc.IsAlwaysAliveInMemory)
                {
                    if (Configuration.DEBUG && _codeGen._verbose &&
                        VarSetOps.IsMember(compiler, _codeGen._gcInfo.gcVarPtrSetCur, varIndex))
                    {
                        VarSetOps.AddElemD(compiler, _removedGCVars!, varIndex);
                    }
                    VarSetOps.RemoveElemD(compiler, _codeGen._gcInfo.gcVarPtrSetCur, varIndex);
                }
            }

            if ((!varDsc.lvIsInReg || varDsc.IsAlwaysAliveInMemory) && compiler.lvaIsGCTracked(in varDsc))
            {
                if (Configuration.DEBUG && _codeGen._verbose &&
                    !VarSetOps.IsMember(compiler, _codeGen._gcInfo.gcVarPtrSetCur, varIndex))
                {
                    VarSetOps.AddElemD(compiler, _addedGCVars!, varIndex);
                }
                VarSetOps.AddElemD(compiler, _codeGen._gcInfo.gcVarPtrSetCur, varIndex);
            }

            return true;
        }
    }

    private struct MismatchedLiveRegVarsVisitor : IBitSetVisitor<MismatchedLiveRegVarsVisitor>
    {
        private readonly CodeGen _codeGen;
        private readonly BasicBlock _block;

        public bool Found;

        public MismatchedLiveRegVarsVisitor(CodeGen codeGen, BasicBlock block, bool found)
        {
            _codeGen = codeGen;
            _block = block;
            Found = found;
        }

        public bool Visit(int varIndex)
        {
            var compiler = _codeGen._compiler;
            var varNum = compiler.lvaTrackedIndexToLclNum(varIndex);
            ref var varDsc = ref compiler.lvaGetDesc(varNum);

            if (varDsc.lvIsRegCandidate)
            {
                if (!Found)
                {
                    JITDUMP($"Mismatched live reg vars after {FMT_BB(_block.bbNum)}:");
                    Found = true;
                }
                JITDUMP($" V{varNum:D2}");
            }

            return true;
        }
    }

    public unsafe void genCodeForBBlist()
    {
        if (Configuration.DEBUG)
        {
            Compiler.DebugData.Get(_compiler).CodeGenInterruptibleUsed = true;
            _compiler.fgSafeBasicBlockCreation = false;
            if (Configuration.TARGET_X86 && Interruptible && _compiler.compStackCheckOnCall)
            {
                _compiler.compStackCheckOnCall = false;
            }
            if (Configuration.TARGET_XARCH && (Interruptible || _compiler.compTailCallUsed) &&
                _compiler.compStackCheckOnRet)
            {
                _compiler.compStackCheckOnRet = false;
            }
        }
        genMarkLabelsForCodegen();
        genInitialize();

        foreach (ref readonly var funcInfo in _compiler.Funcs)
        {
            genCodeForFunclet(in funcInfo);
        }

        // Keep-alive locals can still be live after the final block.
        genUpdateLife(VarSetOps.MakeEmpty(_compiler));
        _regSet.rsSpillEnd();
        _regSet.tmpEnd();
        if (Configuration.DEBUG && _compiler.verbose)
        {
            jitprintf($"\n# compCycleEstimate = {unchecked((nuint)_compiler.compCycleEstimate),6}, " +
                $"compSizeEstimate = {unchecked((nuint)_compiler.compSizeEstimate),5} {_compiler.info.compFullName}\n");
        }
    }

    public void genCodeForFunclet(in FuncInfoDsc funcInfo)
    {
        JITDUMP(funcInfo.funKind == FuncKind.FUNC_ROOT
            ? "\n=============== Generating code for main function\n"
            : "\n=============== Generating code for funclet\n");
        foreach (var block in funcInfo.Blocks(_compiler))
        {
            genCodeForBlock(block);
        }
    }

    public unsafe void genCodeForBlock(BasicBlock block)
    {
        if (block.Kind == BBJ_CALLFINALLYRET)
        {
            return;
        }

        JITDUMP("\n=============== Generating ");
        if (Configuration.DEBUG && _compiler.verbose)
        {
            block.dspBlockHeader(showFlags: true, showPreds: true);
            _compiler.fgDispBBLiveness(block);
        }
        _regSet.ClearMaskVars();
        _gcInfo.gcRegGCrefSetCur = RBM_NONE;
        _gcInfo.gcRegByrefSetCur = RBM_NONE;
        var allocator = _compiler.RegisterAllocator;
        assert(allocator is not null);
        allocator.recordVarLocationsAtStartOfBB(block);
        genUpdateLife(block.bbLiveIn);
        var newLiveRegSet = RBM_NONE;
        if (Configuration.HAS_FIXED_REGISTER_SET)
        {
            // Liveness transitions alone do not restore unchanged register roots after the reset.
            var removedGCVars = Configuration.DEBUG ? VarSetOps.MakeEmpty(_compiler) : null;
            var addedGCVars = Configuration.DEBUG ? VarSetOps.MakeEmpty(_compiler) : null;
            var visitor = new LiveInRegisterSetVisitor(this, removedGCVars, addedGCVars);
            _ = VarSetOps.VisitBits(_compiler, block.bbLiveIn, ref visitor);
            newLiveRegSet = visitor.NewLiveRegSet;
            var newRegGCrefSet = visitor.NewRegGCrefSet;
            var newRegByrefSet = visitor.NewRegByrefSet;
            _regSet.SetMaskVars(newLiveRegSet);
            if (Configuration.DEBUG && _compiler.verbose)
            {
                if (!VarSetOps.IsEmpty(_compiler, addedGCVars!))
                {
                    jitprintf("\t\t\t\t\t\t\tAdded GCVars: ");
                    dumpConvertedVarSet(_compiler, addedGCVars!);
                    jitprintf("\n");
                }
                if (!VarSetOps.IsEmpty(_compiler, removedGCVars!))
                {
                    jitprintf("\t\t\t\t\t\t\tRemoved GCVars: ");
                    dumpConvertedVarSet(_compiler, removedGCVars!);
                    jitprintf("\n");
                }
            }
            _gcInfo.gcMarkRegSetGCref(newRegGCrefSet, forceOutput: Configuration.DEBUG);
            _gcInfo.gcMarkRegSetByref(newRegByrefSet, forceOutput: Configuration.DEBUG);

            if (handlerGetsXcptnObj(block.CatchType))
            {
                foreach (var node in block)
                {
                    if (node.Oper == GT_CATCH_ARG)
                    {
                        _gcInfo.gcMarkRegSetGCref(new regMaskTP(SRBM_EXCEPTION_OBJECT));
                        break;
                    }
                }
            }
        }

        genLogLabel(block);
        _compiler.compCurBB = block;
        block.bbEmitCookie = null;
        var needLabel = block.HasFlag(BBF_HAS_LABEL);
        if (block.IsFirstColdBlock(_compiler))
        {
            JITDUMP("\nThis is the start of the cold region of the method\n");
            noway_assert(!block.isBBCallFinallyPairTail);
            needLabel = true;
        }
        if (!block.IsFirst && (block.Prev.Kind == BBJ_COND) && (block.bbWeight != block.Prev.bbWeight))
        {
            JITDUMP($"Adding label due to BB weight difference: BBJ_COND {FMT_BB(block.Prev.bbNum)} " +
                $"with weight {FMT_WT(block.Prev.bbWeight)} different from {FMT_BB(block.bbNum)} " +
                $"with weight {FMT_WT(block.bbWeight)}\n");
            needLabel = true;
        }
        if (Configuration.FEATURE_LOOP_ALIGN && Emitter.emitEndsWithAlignInstr())
        {
            needLabel = true;
        }
        if (needLabel)
        {
            block.bbEmitCookie = Emitter.emitAddLabel(_gcInfo.gcVarPtrSetCur, _gcInfo.gcRegGCrefSetCur,
                _gcInfo.gcRegByrefSetCur, block.Prev);
        }
        if (block.IsFirstColdBlock(_compiler))
        {
            noway_assert(block.bbEmitCookie is not null);
            Emitter.emitSetFirstColdIGCookie(block.bbEmitCookie);
        }

        assert(genStackLevel == 0);
        genAdjustStackLevel(block);
        var savedStkLvl = genStackLevel;
        siBeginBlock(block);
        if (_compiler.opts.compDbgInfo && block.HasFlag(BBF_INTERNAL) && !block.IsFirst)
        {
            genIPmappingAdd(IPmappingDscKind.NoMapping, default, true);
        }
        if (_compiler.bbIsFuncletBeg(block))
        {
            genUpdateCurrentFunclet(block);
            genReserveFuncletProlog(block);
        }

        genEmitStartBlock(block);
        _compiler.compCurStmt = null;
        _compiler.compCurLifeTree = null;
        if (Configuration.SWIFT_SUPPORT)
        {
            // Reassembly can require arbitrary amounts of code, so it belongs in the first block after the prolog.
            if (block.IsFirst && _compiler.lvaHasAnySwiftStackParamToReassemble())
            {
                genHomeSwiftStructStackParameters();
            }
        }
        if (Configuration.TARGET_ARM64 && _compiler.compUsesUnknownSizeFrame && block.IsFirst)
        {
            genZeroInitializeUnknownSizeFrame();
        }
        if (!Configuration.TARGET_WASM && _compiler.compShouldPoisonFrame() && block.IsFirst)
        {
            genPoisonFrame(newLiveRegSet);
        }
        if (Configuration.DEBUG)
        {
            var useNum = 0;
            foreach (var node in block)
            {
                assert((node._debugFlags & GTF_DEBUG_NODE_CG_CONSUMED) == 0);
                node.UseNum = -1;
                if (node.IsContained || node.Oper.IsCopyOrReload)
                {
                    continue;
                }
                foreach (var operand in node.Operands)
                {
                    genNumberOperandUse(operand, ref useNum);
                }
            }
        }
        var producedLabelMapping = false;
        var addRichMappings = JitConfig.RichDebugInfo != 0;
        if (Configuration.DEBUG)
        {
            addRichMappings |= JitConfig.JitDisasmWithDebugInfo != 0;
            addRichMappings |= JitConfig.WriteRichDebugInfoFile is not null;
        }
        DebugInfo currentDI = default;
        foreach (var node in block)
        {
            if (node.Oper == GT_IL_OFFSET)
            {
                var ilOffset = node.AsILOffset();
                var rootDI = ilOffset.StmtDebugInfo.GetRoot();
                if (rootDI.IsValid)
                {
                    genEnsureCodeEmitted(in currentDI);
                    currentDI = rootDI;
                    // Joins use the earliest mapping; synthetic async offsets are not join points.
                    var isLabel = !producedLabelMapping && !currentDI.Location.IsAsync;
                    genIPmappingAdd(IPmappingDscKind.Normal, in currentDI, isLabel);
                    producedLabelMapping |= isLabel;
                }
                if (addRichMappings && ilOffset.StmtDebugInfo.IsValid)
                {
                    genAddRichIPMappingHere(in ilOffset.StmtDebugInfo);
                }
                if (Configuration.DEBUG)
                {
                    assert((ilOffset.StmtLastILOffset <= _compiler.info.compILCodeSize) ||
                        (ilOffset.StmtLastILOffset == BAD_IL_OFFSET));
                    if (_compiler.dspCode && _compiler.dspInstrs &&
                        ilOffset.StmtLastILOffset != BAD_IL_OFFSET)
                    {
                        var debugData = Compiler.DebugData.Get(_compiler);
                        while ((debugData.CodeGenCurrentDisplayOffset <= ilOffset.StmtLastILOffset) &&
                            (debugData.CodeGenCurrentDisplayOffset < (uint)_compiler.info.compILCodeSize))
                        {
                            debugData.CodeGenCurrentDisplayOffset = unchecked(debugData.CodeGenCurrentDisplayOffset +
                                (uint)dumpSingleInstr(_compiler.info.compCode, _compiler.info.compILCodeSize,
                                    (IL_OFFSET)debugData.CodeGenCurrentDisplayOffset, ">    "));
                        }
                    }
                }
            }
            if (Configuration.TARGET_WASM)
            {
                genCodeForTreeNodeWasm(node);
            }
            else
            {
                genCodeForTreeNode(node);
            }
            if (node.HasReg(_compiler) && node.IsUnusedValue)
            {
                _ = genConsumeReg(node);
            }
        }
        if (Configuration.DEBUG)
        {
            _regSet.rsSpillChk();
            if (Configuration.HAS_FIXED_REGISTER_SET)
            {
                var ptrRegs = _gcInfo.gcRegGCrefSetCur | _gcInfo.gcRegByrefSetCur;
                var nonVarPtrRegs = ptrRegs & ~_regSet.GetMaskVars();
                if (_compiler.compMethodReturnsRetBufAddr)
                {
                    nonVarPtrRegs &= ~new regMaskTP(TargetRuntimeMetadata.IntegerReturnMask);
                }
                else
                {
                    ref readonly var retTypeDesc = ref _compiler.compRetTypeDesc;
                    var regCount = retTypeDesc.ReturnRegCount;
                    for (byte i = 0; i < regCount; i++)
                    {
                        var reg = retTypeDesc.GetAbiReturnReg(i, _compiler.info.compCallConv);
                        nonVarPtrRegs &= ~regMaskTP.CreateFromRegNum(reg, reg.SingleTypeMask);
                    }
                }
                if (_compiler.compIsAsync)
                {
                    nonVarPtrRegs &= ~regMaskTP.CreateFromRegNum(TargetRuntimeMetadata.AsyncContinuationReturnRegister,
                        TargetRuntimeMetadata.AsyncContinuationReturnRegister.SingleTypeMask);
                }
                if (block.HasFlag(BBF_HAS_JMP))
                {
                    nonVarPtrRegs = RBM_NONE;
                }
                if (nonVarPtrRegs.IsNonEmpty)
                {
                    jitprintf($"Regset after {FMT_BB(block.bbNum)} gcr=");
                    printRegMaskInt(_gcInfo.gcRegGCrefSetCur & ~_regSet.GetMaskVars());
                    Emitter.emitDispRegSet(_gcInfo.gcRegGCrefSetCur & ~_regSet.GetMaskVars());
                    jitprintf(", byr=");
                    printRegMaskInt(_gcInfo.gcRegByrefSetCur & ~_regSet.GetMaskVars());
                    Emitter.emitDispRegSet(_gcInfo.gcRegByrefSetCur & ~_regSet.GetMaskVars());
                    jitprintf(", regVars=");
                    printRegMaskInt(_regSet.GetMaskVars());
                    Emitter.emitDispRegSet(_regSet.GetMaskVars());
                    jitprintf("\n");
                }
                noway_assert(nonVarPtrRegs.IsEmpty);
            }
        }
        if (block.IsLast)
        {
            genEmitterUnitTests();
        }
        genEnsureCodeEmitted(in currentDI);
        var isLastBlockProcessed = block.IsLast;
        if (block.isBBCallFinallyPair)
        {
            assert(block.Next is not null);
            isLastBlockProcessed = block.Next.IsLast;
        }
        if (_compiler.opts.compDbgInfo && isLastBlockProcessed)
        {
            getVariableLiveKeeper().siEndAllVariableLiveRange(_compiler.compCurLife);
        }
        if (_compiler.opts.compScopeInfo && (_compiler.info.compVarScopesCount > 0))
        {
            siEndBlock(block);
        }
        SubtractStackLevel(savedStkLvl);
        var foundMismatchedRegVar = false;
        genCheckMismatchedLiveRegVars(block, ref foundMismatchedRegVar);
        if (foundMismatchedRegVar)
        {
            JITDUMP("\n");
            assert(false, "Found mismatched live reg var(s) after block");
        }

        noway_assert(genStackLevel == 0);
        genEmitEndBlock(block);
        if (Configuration.DEBUG && _compiler.verbose)
        {
            getVariableLiveKeeper().dumpBlockVariableLiveRanges(block);
        }
        _compiler.compCurBB = null;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void genCheckMismatchedLiveRegVars(BasicBlock block, ref bool foundMismatchedRegVar)
    {
        var mismatchLiveVars = VarSetOps.Diff(_compiler, block.bbLiveOut, _compiler.compCurLife);
        VarSetOps.UnionD(_compiler, mismatchLiveVars, VarSetOps.Diff(_compiler, _compiler.compCurLife, block.bbLiveOut));
        var visitor = new MismatchedLiveRegVarsVisitor(this, block, foundMismatchedRegVar);
        _ = VarSetOps.VisitBits(_compiler, mismatchLiveVars, ref visitor);
        foundMismatchedRegVar = visitor.Found;
    }

    private void genEmitStartBlock(BasicBlock block)
    {
        if (Configuration.TARGET_WASM)
        {
            genEmitStartBlockWasm(block);
        }
    }

    private void SubtractStackLevel(uint adjustment)
    {
        assert(genStackLevel >= adjustment);
        var newStackLevel = genStackLevel - adjustment;
        if (genStackLevel != newStackLevel)
        {
            JITDUMP($"Adjusting stack level from {genStackLevel} to {newStackLevel}\n");
        }
        genStackLevel = newStackLevel;
    }
}
