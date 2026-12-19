// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, redundantbranchopts.cpp, flowgraph.cpp and block.cpp.

using System.Collections.Generic;

namespace RyuJitSharp;

public partial class Compiler
{
    private enum ReachabilityResult
    {
        BudgetExceeded,
        Unreachable,
        Reachable,
    }

    private bool optReachable(BasicBlock fromBlock, BasicBlock toBlock, BasicBlock? excludedBlock)
    {
        var result = optReachableWithBudget(fromBlock, toBlock, excludedBlock, null);
        assert(result is not ReachabilityResult.BudgetExceeded);
        return result is ReachabilityResult.Reachable;
    }

    private ReachabilityResult optReachableWithBudget(
        BasicBlock? fromBlock, BasicBlock toBlock, BasicBlock? excludedBlock, int[]? budget)
    {
        if (budget is null)
        {
            var unusedBudget = 0;
            return optReachableWithBudgetCore(fromBlock, toBlock, excludedBlock, ref unusedBudget, enforceBudget: false);
        }

        return optReachableWithBudgetCore(fromBlock, toBlock, excludedBlock, ref budget[0], enforceBudget: true);
    }

    private ReachabilityResult optReachableWithBudgetCore(
        BasicBlock? fromBlock, BasicBlock toBlock, BasicBlock? excludedBlock, ref int budget, bool enforceBudget)
    {
        if (fromBlock == toBlock)
        {
            return ReachabilityResult.Reachable;
        }

        if (optReachableBitVecTraits is null)
        {
            optReachableBitVecTraits = new BitVecTraits(this, fgBBNumMax + 1);
            optReachableBitVec = BitVecOps.MakeEmpty(optReachableBitVecTraits);
        }
        else
        {
            assert(optReachableBitVec is not null);
            assert(BitVecTraits.GetSize(optReachableBitVecTraits) == fgBBNumMax + 1);
            BitVecOps.ClearD(optReachableBitVecTraits, optReachableBitVec);
        }

        var stack = new Stack<BasicBlock?>();
        stack.Push(fromBlock);
        var remainingBudget = budget;

        while (stack.Count != 0)
        {
            var nextBlock = stack.Pop();
            assert(nextBlock != toBlock);
            if (nextBlock == excludedBlock)
            {
                continue;
            }

            assert(nextBlock is not null);
            var budgetExceeded = false;
            var visit = nextBlock.VisitAllSuccs(this, successor => {
                if (successor == toBlock)
                {
                    return BasicBlockVisit.Abort;
                }

                if (enforceBudget && (--remainingBudget <= 0))
                {
                    budgetExceeded = true;
                    return BasicBlockVisit.Abort;
                }

                if (BitVecOps.TryAddElemD(optReachableBitVecTraits, optReachableBitVec,
                    successor.bbNum))
                {
                    stack.Push(successor);
                }

                return BasicBlockVisit.Continue;
            });
            budget = remainingBudget;

            if (visit is BasicBlockVisit.Abort)
            {
                return budgetExceeded ? ReachabilityResult.BudgetExceeded : ReachabilityResult.Reachable;
            }
        }

        return ReachabilityResult.Unreachable;
    }

    private BasicBlock? fgGetDomSpeculatively(BasicBlock block)
    {
        assert(_domTree is not null);
        BasicBlock? lastReachablePred = null;

        for (var edge = block.bbPreds; edge is not null; edge = edge.NextPredEdge)
        {
            var predecessor = edge.SourceBlock;
            if (predecessor == block)
            {
                continue;
            }

            if (predecessor.CountOfInEdges > 0)
            {
                if (lastReachablePred is not null)
                {
                    return block.bbIDom;
                }

                lastReachablePred = predecessor;
            }
            else if (predecessor == block.bbIDom)
            {
                return null;
            }
        }

        return lastReachablePred ?? block.bbIDom;
    }

    private static bool optRboBlockHasSideEffects(BasicBlock block)
    {
        const GenTreeFlags sideEffectFlags = GTF_SIDE_EFFECT | GTF_ORDER_SIDEEFF;

        if (block.IsLIR)
        {
            foreach (var node in block)
            {
                if ((node.Flags & sideEffectFlags) != 0)
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var statement in block.Statements)
        {
            if (statement.IsPhiDefnStmt)
            {
                continue;
            }

            if ((statement.RootNode.Flags & sideEffectFlags) != 0)
            {
                return true;
            }
        }

        return false;
    }
}
