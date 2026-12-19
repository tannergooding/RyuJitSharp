// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, redundantbranchopts.cpp.

namespace RyuJitSharp;

public partial class Compiler
{
    private bool optJumpThreadCore(JumpThreadInfo info)
    {
        assert(info.NumPreds == info.NumTruePreds + info.NumFalsePreds + info.NumAmbiguousPreds);
        if ((info.NumTruePreds == 0) && (info.NumFalsePreds == 0))
        {
            JITDUMP($"{FMT_BB(info.Block.bbNum)} only has ambiguous preds, not jump threading\n");
            return false;
        }

        JITDUMP("Optimizing via jump threading\n");
        var setNoCseIn = false;
        if (info.IsPhiBased)
        {
            // Bypassing a memory phi must not let CSE propagate the old memory state.
            foreach (var kind in new AllMemoryKinds())
            {
                if ((kind is ByrefExposed) && byrefStatesMatchGcHeapStates)
                {
                    continue;
                }

                if (info.Block.bbMemorySsaPhiFunc[(int)kind] is not null)
                {
                    JITDUMP($"{FMT_BB(info.Block.bbNum)} has {kind} memory phi; will be marking blocks with BBF_NO_CSE_IN\n");
                    setNoCseIn = true;
                    break;
                }
            }
        }

        var modifiedProfile = false;
        // Save the next predecessor before redirecting, as redirecting edits this list.
        for (var edge = info.Block.bbPreds; edge is not null;)
        {
            var next = edge.NextPredEdge;
            var predecessor = edge.SourceBlock;
            if (info.AmbiguousPreds.Contains(predecessor))
            {
                if (setNoCseIn && !info.Block.HasFlag(BBF_NO_CSE_IN))
                {
                    JITDUMP($"{FMT_BB(info.Block.bbNum)} => BBF_NO_CSE_IN\n");
                    info.Block.SetFlags(BBF_NO_CSE_IN);
                }

                edge = next;
                continue;
            }

            var isTruePred = info.TruePreds.Contains(predecessor);
            var target = isTruePred ? info.TrueTarget : info.FalseTarget;
            JITDUMP($"Jump flow from pred {FMT_BB(predecessor.bbNum)} -> {FMT_BB(info.Block.bbNum)} " +
                $"implies predicate {(isTruePred ? "true" : "false")}; we can safely redirect flow to be " +
                $"{FMT_BB(predecessor.bbNum)} -> {FMT_BB(target.bbNum)}\n");
            fgReplaceJumpTarget(predecessor, info.Block, target);
            if (setNoCseIn && !target.HasFlag(BBF_NO_CSE_IN))
            {
                JITDUMP($"{FMT_BB(target.bbNum)} => BBF_NO_CSE_IN\n");
                target.SetFlags(BBF_NO_CSE_IN);
            }

            if (predecessor.hasProfileWeight)
            {
                target.increaseBBProfileWeight(edge.LikelyWeight);
                modifiedProfile = true;
            }

            edge = next;
        }

        if (modifiedProfile)
        {
            JITDUMP($"RBO: {FMT_BB(info.Block.bbNum)} is now unreachable, and flow into its successors needs to be removed. Data {(fgPgoConsistent ? "is now" : "was already")} inconsistent.\n");
            fgPgoConsistent = false;
        }

        var ambiguousBlock = info.AmbiguousVNBlock;
        if ((ambiguousBlock is not null) && (info.Block.Kind is BBJ_COND) &&
            (info.Block.GetUniquePred(this) == ambiguousBlock))
        {
            assert(vnStore is not null);
            JITDUMP($"{FMT_BB(info.Block.bbNum)} has just one remaining predecessor {FMT_BB(ambiguousBlock.bbNum)}\n");
            var statement = info.Block.LastStmt;
            assert(statement is not null && statement.RootNode.Oper is GT_JTRUE);
            var compare = statement.RootNode.AsUnOp().Op1;
            assert(compare.Oper.IsCompare);
            var oldVN = compare._vnPair.Liberal;
            vnStore.VNUnpackExc(oldVN, out _, out var exceptions);
            compare._vnPair.Liberal = vnStore.VNWithExc(info.AmbiguousVN, exceptions);
            // The sharpened VN only describes the surviving predecessor; old dominator
            // information cannot propagate it into the successors reached by threaded edges.
            info.Block.SetFlags(BBF_STALE_PREDICATE);
            JITDUMP($"Updating [{compare.TreeId:D6}] liberal VN from ${oldVN:x} to ${compare._vnPair.Liberal:x}\n");
        }

        optRboNeedsSsaRebuild = true;
        Metrics.JumpThreadingsPerformed++;
        fgModified = true;
        return true;
    }
}
