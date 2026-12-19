// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;

namespace RyuJitSharp;

public sealed partial class Rationalizer
{
    private readonly record struct ParameterUse(GenTree? Node, BasicBlock Block)
    {
        public override string ToString()
        {
            if (!Configuration.DETAILED_FATAL_ERROR_MESSAGES)
            {
                return base.ToString()!;
            }

            var builder = new System.Text.StringBuilder();
            _ = builder.Append(nameof(ParameterUse));
            _ = builder.Append(" { ");
            if (PrintMembers(builder))
            {
                _ = builder.Append(' ');
            }
            _ = builder.Append('}');
            return builder.ToString();
        }
    }

    private sealed class ParameterUses
    {
        public readonly List<ParameterUse> Uses = [];
        public bool HasKills;
        public bool HasReads;
    }

    private readonly struct ParameterUseDefVisitor(Rationalizer rationalizer, GenTree node) : ILocalDefVisitor
    {
        public GenTree.VisitResult Visit<TDef>(TDef def) where TDef : struct, ILocalDef
        {
            rationalizer.RecordParameterUse(node, def.LclNum, isFieldRead: false);
            return GenTree.VisitResult.Continue;
        }
    }

    private bool ShouldRecordParameterUse(int localNumber)
    {
        if (localNumber >= CompilerInstance.info.compArgsCount)
        {
            return false;
        }

        ref var parameter = ref CompilerInstance.lvaGetDesc(localNumber);
        if (parameter.lvPromoted || ((parameter.Type is not TYP_STRUCT) && !parameter.lvDoNotEnregister) ||
            !CompilerInstance.lvaGetParameterAbiInfo(localNumber).HasAnyRegisterSegment)
        {
            return false;
        }

        return true;
    }

    private void RecordParameterUse(GenTree node)
    {
        assert(_parameterUses is not null);
        var local = node.AsLclVarCommon();
        RecordParameterUse(node, local.LclNum, isFieldRead: node.Oper is GT_LCL_FLD);
    }

    private void RecordParameterUse(GenTree node, int localNumber, bool isFieldRead)
    {
        assert(_parameterUses is not null);
        if (!ShouldRecordParameterUse(localNumber))
        {
            return;
        }

        assert(_block is not null);
        var uses = _parameterUses[localNumber] ??= new ParameterUses();
        uses.Uses.Add(new(node, _block));
        uses.HasKills |= !isFieldRead;
        uses.HasReads |= isFieldRead;
    }

    private void ForgetParameterUses(LIR.ReadOnlyRange range)
    {
        if (_parameterUses is null)
        {
            return;
        }

        foreach (var node in range)
        {
            if ((node.Oper is not GT_LCL_FLD and not GT_LCL_ADDR) || (node.Type is TYP_STRUCT) ||
                !ShouldRecordParameterUse(node.AsLclVarCommon().LclNum))
            {
                continue;
            }

            var uses = _parameterUses[node.AsLclVarCommon().LclNum];
            assert(uses is not null);
            var found = false;
            for (var index = uses.Uses.Count - 1; index >= 0; index--)
            {
                var use = uses.Uses[index];
                if (use.Node == node)
                {
                    uses.Uses[index] = use with { Node = null };
                    found = true;
                    break;
                }
            }
            assert(found);
        }
    }

    private void RewriteParameterUses()
    {
        assert(_parameterUses is not null);
        var traits = new BitVecTraits(CompilerInstance, CompilerInstance.fgBBNumMax + 1);
        var killedOnEntry = BitVecOps.UninitVal();
        var haveKilledSet = false;
        var worklist = new Stack<BasicBlock>();
        foreach (var uses in _parameterUses)
        {
            if ((uses is null) || !uses.HasReads)
            {
                continue;
            }

            if (uses.HasKills)
            {
                if (!haveKilledSet)
                {
                    killedOnEntry = BitVecOps.MakeEmpty(traits);
                    haveKilledSet = true;
                }
                else
                {
                    BitVecOps.ClearD(traits, killedOnEntry);
                }

                BasicBlockVisit QueueSuccessor(BasicBlock successor)
                {
                    if (BitVecOps.TryAddElemD(traits, killedOnEntry, successor.bbNum))
                    {
                        worklist.Push(successor);
                    }
                    return BasicBlockVisit.Continue;
                }

                // Include exceptional edges and backedges: a kill on any
                // reaching path invalidates the incoming register value.
                BasicBlock? lastKillBlock = null;
                foreach (var use in uses.Uses)
                {
                    if ((use.Node is not null) && (use.Node.Oper is not GT_LCL_FLD) && (use.Block != lastKillBlock))
                    {
                        foreach (var successor in CompilerInstance.fgGetAllSuccessors(use.Block))
                        {
                            _ = QueueSuccessor(successor);
                        }
                        lastKillBlock = use.Block;
                    }
                }
                while (worklist.TryPop(out var block))
                {
                    foreach (var successor in CompilerInstance.fgGetAllSuccessors(block))
                    {
                        _ = QueueSuccessor(successor);
                    }
                }
            }

            BasicBlock? currentBlock = null;
            var killed = false;
            foreach (var use in uses.Uses)
            {
                if (use.Node is null)
                {
                    continue;
                }
                if (use.Block != currentBlock)
                {
                    currentBlock = use.Block;
                    killed = uses.HasKills && BitVecOps.IsMember(traits, killedOnEntry, currentBlock.bbNum);
                }
                if (use.Node.Oper is not GT_LCL_FLD)
                {
                    killed = true;
                }
                else if (!killed)
                {
                    assert(currentBlock is not null);
                    RewriteParameterField(currentBlock, use.Node.AsLclFld());
                }
            }
        }
    }

    private void RewriteParameterField(BasicBlock block, GenTreeLclFld field)
    {
        CompilerInstance.compCurBB = block;
        var abiInfo = CompilerInstance.lvaGetParameterAbiInfo(field.LclNum);
        AbiPassingSegment? registerSegment = null;
        foreach (var segment in abiInfo.Segments)
        {
            if (!segment.IsPassedInRegister)
            {
                continue;
            }
            assert(field.LclOffs <= CompilerInstance.lvaLclExactSize(field.LclNum));
            var accessedSize = Math.Min(field.Type.Size, CompilerInstance.lvaLclExactSize(field.LclNum) - field.LclOffs);
            if ((field.LclOffs < segment.Offset) || (field.LclOffs + accessedSize > segment.Offset + segment.Size))
            {
                continue;
            }
            if (!Compiler.gtCanExtractRegisterField(genIsValidFloatReg(segment.Register), field.Type,
                checked((uint)(field.LclOffs - segment.Offset))))
            {
                continue;
            }
            registerSegment = segment;
            break;
        }
        if (registerSegment is not AbiPassingSegment selected)
        {
            return;
        }

        JITDUMP($"LCL_FLD use [{field.TreeId:D6}] in {FMT_BB(block.bbNum)} of parameter V{field.LclNum:D2} is contained in ");
        if (Configuration.DEBUG && CompilerInstance.verbose)
        {
            selected.Dump();
        }
        JITDUMP("\n");
        if (!block.TryGetUse(field, out var use))
        {
            JITDUMP("  ..but no use was found\n");
            return;
        }

        CompilerInstance._paramRegLocalMappings ??= [];
        var mapping = CompilerInstance.FindParameterRegisterLocalMappingByRegister(selected.Register);
        int remappedLocal;
        if (mapping is not ParameterRegisterLocalMapping existing)
        {
            if (!CompilerInstance.lvaGetDesc(field.LclNum).lvDoNotEnregister)
            {
                CompilerInstance.lvaSetVarDoNotEnregister(field.LclNum, DoNotEnregisterReason.LocalField);
            }
            remappedLocal = CompilerInstance.lvaGrabTemp(false, $"V{field.LclNum:D2}.{selected.Register.Name}");
            var fullWidthType = Configuration.TARGET_WASM
                ? selected.GetRegisterType().ActualType
                : TYP_I_IMPL;
            var registerType = genIsValidIntReg(selected.Register) ? fullWidthType : selected.GetRegisterType();
            if ((registerType == TYP_I_IMPL) && varTypeIsGC(field.Type))
            {
                registerType = field.Type;
            }
            ref var descriptor = ref CompilerInstance.lvaGetDesc(remappedLocal);
            descriptor.Type = registerType.ActualType;
            JITDUMP($"Created new local V{remappedLocal:D2} for the mapping\n");
            CompilerInstance._paramRegLocalMappings.Add(new(selected, remappedLocal, 0));
            descriptor.lvIsParamRegTarget = true;
            JITDUMP("New mapping: ");
            if (Configuration.DEBUG && CompilerInstance.verbose)
            {
                selected.Dump();
            }
            JITDUMP($" -> V{remappedLocal:D2}\n");
        }
        else
        {
            remappedLocal = existing.LclNum;
        }

        var value = CompilerInstance.gtNewRegisterFieldExtraction(remappedLocal, field.Type,
            checked((uint)(field.LclOffs - selected.Offset)));

        _ = CompilerInstance.gtSetEvalOrder(value);
        block.InsertAfter(field, new LIR.Range(CompilerInstance.fgSetTreeSeq(value, isLIR: true), value));
        use.ReplaceWith(value);
        JITDUMP("New user tree range:\n");
        DISPTREERANGE(block, use.User());
        block.Remove(field);
    }
}
