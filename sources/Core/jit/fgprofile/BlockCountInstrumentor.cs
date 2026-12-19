// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, fgprofile.cpp.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Collections.Generic;
using static RyuJitSharp.BasicBlockFlags;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.Compiler;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;

namespace RyuJitSharp;

public sealed unsafe class BlockCountInstrumentor(Compiler compiler) : Instrumentor(compiler)
{
    private BasicBlock? _entryBlock;

    public override bool ShouldProcess(BasicBlock block)
        => block.HasFlag(BBF_IMPORTED) && !block.HasFlag(BBF_INTERNAL);

    public override void Prepare(bool preImport)
    {
        if (preImport)
        {
            return;
        }

        RelocateProbes();

        if (Configuration.DEBUG)
        {
            foreach (var block in Compiler.Blocks)
            {
                block.bbCountSchemaIndex = -1;
            }
        }
    }

    private void RelocateProbes()
    {
        if (!Compiler.opts.IsInstrumentedAndOptimized ||
            (Compiler.optMethodFlags & OMF_HAS_TAILCALL_SUCCESSOR) == 0)
        {
            return;
        }

        JITDUMP("Optimized + instrumented + potential tail calls --- preparing to relocate edge probes\n");
        var criticalPreds = new Stack<BasicBlock>();

        foreach (var block in Compiler.Blocks)
        {
            if (!ShouldProcess(block) || !block.HasFlag(BBF_TAILCALL_SUCCESSOR))
            {
                continue;
            }

            JITDUMP($"Return {FMT_BB(block.bbNum)} is successor of possible tail call\n");
            assert(block.Kind is BBJ_RETURN);
            criticalPreds.Clear();

            foreach (var pred in block.PredBlocks)
            {
                if (!ShouldProcess(pred))
                {
                    JITDUMP($"{FMT_BB(pred.bbNum)} -> {FMT_BB(block.bbNum)} is dead edge\n");
                    continue;
                }

                var succ = pred.UniqueSucc;
                if ((succ is null) || pred.isBBCallFinallyPairTail)
                {
                    JITDUMP($"{FMT_BB(pred.bbNum)} -> {FMT_BB(block.bbNum)} is critical edge\n");
                    criticalPreds.Push(pred);
                }
                else
                {
                    assert(pred.Kind is BBJ_ALWAYS);
                }
            }

            if (criticalPreds.Count > 0)
            {
                var intermediary = Compiler.fgNewBBbefore(BBJ_ALWAYS, block, extendRegion: true);
                intermediary.SetFlags(BBF_IMPORTED | BBF_MARKED);
                intermediary.inheritWeight(block);
                var newEdge = Compiler.fgAddRefPred(block, intermediary);
                intermediary.TargetEdge = newEdge;
                SetModifiedFlow();

                while (criticalPreds.Count > 0)
                {
                    Compiler.fgReplaceJumpTarget(criticalPreds.Pop(), block, intermediary);
                }
            }
        }
    }

    public override void BuildSchemaElements(BasicBlock block, List<ICorJitInfo.PgoInstrumentationSchema> schema)
    {
        var count = Compiler.opts.compPgoCounterSlots;
        assert(block.bbCountSchemaIndex == -1);
        block.bbCountSchemaIndex = schema.Count;
        assert(block.bbCodeOffs >= 0);

        schema.Add(new ICorJitInfo.PgoInstrumentationSchema {
            Count = count,
            Other = 0,
            InstrumentationKind = Compiler.opts.compCollect64BitCounts
                ? ICorJitInfo.PgoInstrumentationKind.BasicBlockLongCount
                : ICorJitInfo.PgoInstrumentationKind.BasicBlockIntCount,
            ILOffset = block.bbCodeOffs,
            Offset = 0,
        });
        SchemaCountValue++;

        if (block.bbCodeOffs == 0)
        {
            assert(_entryBlock is null);
            _entryBlock = block;
        }
    }

    public override void Instrument(BasicBlock block, List<ICorJitInfo.PgoInstrumentationSchema> schema, byte* profileMemory)
    {
        var entry = schema[block.bbCountSchemaIndex];
        assert(block.bbCodeOffs == entry.ILOffset);
        assert(entry.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.BasicBlockIntCount
            or ICorJitInfo.PgoInstrumentationKind.BasicBlockLongCount);

        if (Compiler.fgShouldWriteSynthesizedCounts())
        {
            var counter = profileMemory + entry.Offset;
            if (entry.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.BasicBlockIntCount)
            {
                *(uint*)counter = ConvertSynthesizedCount32(block.bbWeight);
            }
            else
            {
                *(ulong*)counter = ConvertSynthesizedCount64(block.bbWeight);
            }

            return;
        }

        var countType = entry.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.BasicBlockIntCount
            ? TYP_INT : TYP_LONG;
        var increment = CreateCounterIncrement(Compiler, profileMemory, entry.Offset, countType);

        if (block.HasFlag(BBF_TAILCALL_SUCCESSOR))
        {
            var first = true;
            foreach (var pred in block.PredBlocks)
            {
                if (!ShouldProcess(pred) && !pred.HasFlag(BBF_MARKED))
                {
                    continue;
                }

                JITDUMP($"Placing copy of block probe for {FMT_BB(block.bbNum)} in pred {FMT_BB(pred.bbNum)}\n");
                if (!first)
                {
                    increment = Compiler.gtCloneExpr(increment)!;
                }

                Compiler.fgInsertStmtAtBeg(pred, Compiler.gtNewStmt(increment));
                pred.RemoveFlags(BBF_MARKED);
                first = false;
            }
        }
        else
        {
            Compiler.fgInsertStmtAtBeg(block, Compiler.gtNewStmt(increment));
        }

        InstrCountValue++;
    }

    public static GenTree GetProfileAddress(Compiler compiler, byte* profileBase, nint offset)
    {
        if (!compiler.compR2RPgoInstrumentation())
        {
            return compiler.gtNewIconHandleNode((nint)(profileBase + offset), GTF_ICON_BBC_PTR);
        }

        return GetR2RProfileAddress(compiler, profileBase, offset);
    }

    internal static GenTree GetR2RProfileAddress(Compiler compiler, byte* profileBase, nint offset)
    {
        // The import cell is fixed up before execution; the counter data itself remains mutable.
        var cell = compiler.gtNewIconHandleNode((nint)profileBase, GTF_ICON_BBC_PTR);
        var baseAddress = compiler.gtNewIndir(TYP_I_IMPL, cell, GTF_IND_NONFAULTING | GTF_IND_INVARIANT);
        return offset == 0
            ? baseAddress
            : compiler.gtNewBinaryNode(GT_ADD, TYP_I_IMPL, baseAddress,
                compiler.gtNewIconNode(TYP_I_IMPL, offset));
    }

    public static GenTree CreateCounterIncrement(Compiler compiler, byte* counterBase, nint counterOffset,
        var_types countType)
    {
        var interlocked = compiler.opts.compPgoInterlocked;
        var scalable = compiler.opts.compPgoScalable;

        if (interlocked || scalable)
        {
            GenTree? result = null;
            if (interlocked)
            {
                var address = GetProfileAddress(compiler, counterBase, counterOffset);
                result = compiler.gtNewAtomicNode(GT_XADD, countType, address, compiler.gtNewIconNode(countType, 1));
            }

            if (scalable)
            {
                if (interlocked)
                {
                    counterOffset += countType is TYP_INT ? 4 : 8;
                }

                var address = GetProfileAddress(compiler, counterBase, counterOffset);
                var scalableIncrement = compiler.gtNewHelperCallNode(countType,
                    countType is TYP_INT ? CORINFO_HELP_COUNTPROFILE32 : CORINFO_HELP_COUNTPROFILE64, address);
                result = interlocked ? compiler.gtNewCommaNode(countType, result!, scalableIncrement)
                    : scalableIncrement;
            }

            assert(result is not null);
            return result;
        }

        var value = compiler.gtNewIndir(countType,
            GetProfileAddress(compiler, counterBase, counterOffset), GTF_IND_NONFAULTING);
        var incremented = compiler.gtNewBinaryNode(GT_ADD, countType, value, compiler.gtNewIconNode(countType, 1));
        var counterAddress = GetProfileAddress(compiler, counterBase, counterOffset);
        var update = compiler.gtNewStoreIndNode(countType, counterAddress, incremented);
        if (compiler.compR2RPgoInstrumentation())
        {
            update.Flags |= GTF_IND_NONFAULTING;
            update.Flags &= ~GTF_EXCEPT;
        }

        return update;
    }
}
