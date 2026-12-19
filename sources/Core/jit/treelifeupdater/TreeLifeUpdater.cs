// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public sealed class TreeLifeUpdater
{
    private readonly Compiler _compiler;
    private readonly bool _forCodeGen;

    public TreeLifeUpdater(Compiler compiler, bool forCodeGen)
    {
        _compiler = compiler;
        _forCodeGen = forCodeGen;

        if (Configuration.DEBUG)
        {
            _ = Compiler.DebugData.Get(this, compiler);
        }
    }

    private Compiler.DebugData.TreeLifeUpdaterDebugData GetDebugData()
        => Compiler.DebugData.Get(this, _compiler);

    public void UpdateLifeScalar(GenTree tree, int localNumber, ref GenTreeFlags flags, regNumber register)
    {
        ref var descriptor = ref _compiler.lvaGetDesc(localNumber);
        _compiler.compCurLifeTree = tree;
        if (!descriptor.lvTracked)
        {
            return;
        }

        assert(!descriptor.lvPromoted);
        StoreCurrentLifeForDump();
        var isBorn = ((flags & GTF_VAR_DEF) != 0) && ((flags & GTF_VAR_USEASG) == 0);
        var isDying = (flags & GTF_VAR_DEATH) != 0;
        if (isBorn || isDying)
        {
            var previouslyLive = _forCodeGen &&
                VarSetOps.IsMember(_compiler, _compiler.compCurLife, descriptor._varIndex);
            UpdateLifeBit(_compiler.compCurLife, in descriptor, isBorn, isDying);
            if (_forCodeGen)
            {
                assert(_compiler.codeGen is not null);
                if (isBorn && descriptor.lvIsRegCandidate && (register != REG_NA))
                {
                    descriptor.RegNum = register;
                }

                var isInReg = descriptor.lvIsInReg && (register != REG_NA);
                var isInMemory = !isInReg || descriptor.IsAlwaysAliveInMemory;
                if (isInReg)
                {
                    _compiler.codeGen.genUpdateRegLife(in descriptor, isBorn, isDying, tree);
                }

                if (isInMemory &&
                    VarSetOps.IsMember(_compiler, _compiler.codeGen.GCInfo.gcTrkStkPtrLcls, descriptor._varIndex))
                {
                    UpdateLifeBit(_compiler.codeGen.GCInfo.gcVarPtrSetCur, in descriptor, isBorn, isDying);
                }

                if (isDying == previouslyLive)
                {
                    _compiler.codeGen.getVariableLiveKeeper().siStartOrCloseVariableLiveRange(
                        in descriptor, localNumber, !isDying, isDying);
                }
            }
        }

        if (_forCodeGen && Configuration.HAS_FIXED_REGISTER_SET && ((flags & GTF_SPILL) != 0))
        {
            assert(_compiler.codeGen is not null);
            _compiler.codeGen.genSpillVar(tree, localNumber, ref flags);

            if (VarSetOps.IsMember(_compiler, _compiler.codeGen.GCInfo.gcTrkStkPtrLcls, descriptor._varIndex))
            {
                VarSetOps.AddElemD(_compiler, _compiler.codeGen.GCInfo.gcVarPtrSetCur, descriptor._varIndex);
            }
        }

        DumpLifeDelta(tree);
    }

    private void UpdateLifeVar(GenTree tree, GenTreeLclVarCommon lclVarTree)
    {
        assert(lclVarTree.Oper.IsNonPhiLocal || (lclVarTree.Oper == GT_LCL_ADDR));
        var lclNum = lclVarTree.LclNum;
        ref var varDsc = ref _compiler.lvaGetDesc(lclNum);
        _compiler.compCurLifeTree = tree;

        // Codegen can retype a promoted struct, so its fields are selected by the descriptor.
        if (!varDsc.lvTracked && !varDsc.lvPromoted)
        {
            return;
        }

        StoreCurrentLifeForDump();
        var isBorn = ((lclVarTree.Flags & GTF_VAR_DEF) != 0) && ((lclVarTree.Flags & GTF_VAR_USEASG) == 0);

        if (varDsc.lvTracked)
        {
            assert(!varDsc.lvPromoted && !lclVarTree.IsMultiRegStoreLclVar);
            UpdateLifeScalar(tree, lclNum, ref lclVarTree.FlagsRef, _forCodeGen ? tree.RegNum : REG_NA);
        }
        else if (varDsc.lvPromoted)
        {
            var isMultiRegLocal = lclVarTree.IsMultiRegStoreLclVar;

            if (Configuration.DEBUG && isMultiRegLocal)
            {
                assert(lclVarTree == tree);
                assert((lclVarTree.Flags & GTF_VAR_USEASG) == 0);
            }

            var isAnyFieldDying = lclVarTree.HasLastUse;

            if (isBorn || isAnyFieldDying)
            {
                var firstFieldVarNum = varDsc.lvFieldLclStart;

                for (byte i = 0; i < varDsc.lvFieldCnt; i++)
                {
                    var fldLclNum = firstFieldVarNum + i;
                    ref var fldVarDsc = ref _compiler.lvaGetDesc(fldLclNum);
                    assert(fldVarDsc.lvIsStructField);

                    if (!fldVarDsc.lvTracked)
                    {
                        assert(!isMultiRegLocal);
                        continue;
                    }

                    var previouslyLive = _forCodeGen &&
                        VarSetOps.IsMember(_compiler, _compiler.compCurLife, fldVarDsc._varIndex);
                    var isDying = lclVarTree.IsLastUse(i);
                    UpdateLifeBit(_compiler.compCurLife, in fldVarDsc, isBorn, isDying);

                    if (!_forCodeGen)
                    {
                        continue;
                    }

                    assert(_compiler.codeGen is not null);
                    assert(isMultiRegLocal || !fldVarDsc.lvIsInReg);
                    var isInReg = fldVarDsc.lvIsInReg && (lclVarTree.AsLclVar().GetRegNumByIdx(i) != REG_NA);
                    var isInMemory = !isInReg || fldVarDsc.IsAlwaysAliveInMemory;

                    if (isInReg)
                    {
                        if (isBorn)
                        {
                            _compiler.codeGen.genUpdateVarReg(ref fldVarDsc, tree, i);
                        }

                        _compiler.codeGen.genUpdateRegLife(in fldVarDsc, isBorn, isDying, tree);

                        if (Configuration.DEBUG)
                        {
                            // genProduceReg must have spilled a field marked for spill before this point.
                            var fieldNeedsSpill = ((lclVarTree.Flags & GTF_SPILL) != 0) &&
                                ((lclVarTree.AsLclVar().GetRegSpillFlagByIdx(i) & GTF_SPILL) != 0);
                            assert(!fieldNeedsSpill);
                        }
                    }

                    if (isInMemory &&
                        VarSetOps.IsMember(_compiler, _compiler.codeGen.GCInfo.gcTrkStkPtrLcls, fldVarDsc._varIndex))
                    {
                        UpdateLifeBit(_compiler.codeGen.GCInfo.gcVarPtrSetCur, in fldVarDsc, isBorn, isDying);
                    }

                    if (isDying == previouslyLive)
                    {
                        _compiler.codeGen.getVariableLiveKeeper().siStartOrCloseVariableLiveRange(
                            in fldVarDsc, fldLclNum, !isDying, isDying);
                    }
                }
            }
        }

        DumpLifeDelta(tree);
    }

    public void UpdateLife(GenTree tree, bool generalLclAddrHandling = false)
    {
        if (Configuration.DEBUG)
        {
            assert(_compiler.CurLVEpoch == GetDebugData().Epoch);
        }

        if (tree == _compiler.compCurLifeTree)
        {
            return;
        }

        if (tree.Oper == GT_STORE_LCL_VARS)
        {
            assert(!_forCodeGen);
            var store = tree.AsStoreLclVars();
            for (var index = 0; index < store.Count; index++)
            {
                ref var definition = ref store.GetDestination(index);
                UpdateLifeScalar(tree, definition.LclNum, ref definition.Flags, REG_NA);
            }
        }
        else if (tree.Oper.IsNonPhiLocal)
        {
            UpdateLifeVar(tree, tree.AsLclVarCommon());
        }
        else if (!generalLclAddrHandling && tree.Oper.IsIndir && (tree.IndirOrArrMetaDataAddr.Oper == GT_LCL_ADDR))
        {
            UpdateLifeVar(tree, tree.IndirOrArrMetaDataAddr.AsLclVarCommon());
        }
        else if (tree.Oper == GT_CALL)
        {
            _ = tree.AsCall().VisitCallLocalDefNodes(_compiler, local =>
            {
                UpdateLifeVar(tree, local.AsLclVarCommon());
                return GenTree.VisitResult.Continue;
            });
        }
        else if (generalLclAddrHandling && (tree.Oper == GT_LCL_ADDR))
        {
            UpdateLifeVar(tree, tree.AsLclVarCommon());
        }
    }

    private void UpdateLifeBit(Span<nint> set, in LclVarDsc dsc, bool isBorn, bool isDying)
    {
        if (isDying)
        {
            VarSetOps.RemoveElemD(_compiler, set, dsc._varIndex);
        }
        else if (isBorn)
        {
            VarSetOps.AddElemD(_compiler, set, dsc._varIndex);
        }
    }

    private void StoreCurrentLifeForDump()
    {
        if (Configuration.DEBUG && _compiler.verbose)
        {
            var debugData = GetDebugData();
            VarSetOps.Assign(_compiler, ref debugData.OldLife, _compiler.compCurLife);

            if (_forCodeGen)
            {
                assert(_compiler.codeGen is not null);
                VarSetOps.Assign(_compiler, ref debugData.OldStackPtrsLife, _compiler.codeGen.GCInfo.gcVarPtrSetCur);
            }
        }
    }

    private void DumpLifeDelta(GenTree tree)
    {
        if (!Configuration.DEBUG || !_compiler.verbose)
        {
            return;
        }

        var debugData = GetDebugData();
        if (!VarSetOps.Equal(_compiler, debugData.OldLife, _compiler.compCurLife))
        {
            jitprintf($"\t\t\t\t\t\t\tLive vars after [{tree.TreeId:D6}]: ");
            dumpConvertedVarSet(_compiler, debugData.OldLife);
            var deadSet = VarSetOps.Diff(_compiler, debugData.OldLife, _compiler.compCurLife);
            var bornSet = VarSetOps.Diff(_compiler, _compiler.compCurLife, debugData.OldLife);

            if (!VarSetOps.IsEmpty(_compiler, deadSet))
            {
                jitprintf(" -");
                dumpConvertedVarSet(_compiler, deadSet);
            }

            if (!VarSetOps.IsEmpty(_compiler, bornSet))
            {
                jitprintf(" +");
                dumpConvertedVarSet(_compiler, bornSet);
            }

            jitprintf(" => ");
            dumpConvertedVarSet(_compiler, _compiler.compCurLife);
            jitprintf("\n");
        }

        if (_forCodeGen)
        {
            assert(_compiler.codeGen is not null);

            if (!VarSetOps.Equal(_compiler, debugData.OldStackPtrsLife, _compiler.codeGen.GCInfo.gcVarPtrSetCur))
            {
                jitprintf($"\t\t\t\t\t\t\tGC vars after [{tree.TreeId:D6}]: ");
                dumpConvertedVarSet(_compiler, debugData.OldStackPtrsLife);
                jitprintf(" => ");
                dumpConvertedVarSet(_compiler, _compiler.codeGen.GCInfo.gcVarPtrSetCur);
                jitprintf("\n");
            }
        }
    }
}
