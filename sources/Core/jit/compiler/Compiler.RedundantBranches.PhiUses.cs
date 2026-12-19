// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, redundantbranchopts.cpp.

using System.Collections.Generic;

namespace RyuJitSharp;

public partial class Compiler
{
    private struct JumpThreadPhiUseVisitor(
        int localNumber, int ssaNumber, BasicBlock block, List<JumpThreadInfo.PhiUse> uses)
        : IGenTreeVisitor<JumpThreadPhiUseVisitor>
    {
        public static bool DoPreOrder => true;
        public static bool DoLclVarsOnly => true;

        public readonly fgWalkResult PreOrderVisit(ref GenTree use, GenTree? user)
        {
            if (use.Oper.IsLocalRead)
            {
                var local = use.AsLclVarCommon();
                if ((local.LclNum == localNumber) && (local.SsaNum == ssaNumber))
                {
                    uses.Add(new JumpThreadInfo.PhiUse(block, local));
                }
            }

            return WALK_CONTINUE;
        }

        public readonly fgWalkResult PostOrderVisit(ref GenTree use, GenTree? user) => WALK_CONTINUE;

        public fgWalkResult WalkTree(ref GenTree use, GenTree? user)
            => IGenTreeVisitor<JumpThreadPhiUseVisitor>.WalkTree(ref this, ref use, user);
    }

    private static bool optPhiArgsAgreeForPreds(GenTreeLclVar phiDef, HashSet<BasicBlock> predecessors)
    {
        var covered = new HashSet<BasicBlock>();
        var found = false;
        var ssaNumber = SsaConfig.RESERVED_SSA_NUM;
        foreach (var use in phiDef.Data.AsPhi().Uses)
        {
            var arg = use.Node.AsPhiArg();
            if (!predecessors.Contains(arg.PredBB))
            {
                continue;
            }

            _ = covered.Add(arg.PredBB);
            if (!found)
            {
                ssaNumber = arg.SsaNum;
                found = true;
            }
            else if (ssaNumber != arg.SsaNum)
            {
                return false;
            }
        }

        return found && covered.SetEquals(predecessors);
    }

    private static HashSet<BasicBlock> optPredsReachingSuccessor(JumpThreadInfo info, BasicBlock successor)
    {
        var predecessors = new HashSet<BasicBlock>(info.AmbiguousPreds);
        foreach (var predecessor in info.Block.PredBlocks)
        {
            if (info.AmbiguousPreds.Contains(predecessor))
            {
                continue;
            }

            var target = info.TruePreds.Contains(predecessor) ? info.TrueTarget : info.FalseTarget;
            if (target == successor)
            {
                _ = predecessors.Add(predecessor);
            }
        }

        return predecessors;
    }

    private bool optFindPhiUsesInBlockAndSuccessors(
        BasicBlock block, GenTreeLclVar phiDef, JumpThreadInfo info)
    {
        ref var ssaDef = ref lvaGetDesc(phiDef.LclNum).GetPerSsaData(phiDef.SsaNum);
        if (ssaDef.NumUses == ushort.MaxValue)
        {
            return false;
        }

        var initialCount = info.PhiUses.Count;
        var blockVisitor = new JumpThreadPhiUseVisitor(
            phiDef.LclNum, phiDef.SsaNum, block, info.PhiUses);
        foreach (var statement in block.Statements)
        {
            _ = blockVisitor.WalkTree(ref statement.RootNodeRef, null);
        }

        foreach (var successor in block.Succs)
        {
            if (successor == block)
            {
                continue;
            }

            var successorVisitor = new JumpThreadPhiUseVisitor(
                phiDef.LclNum, phiDef.SsaNum, successor, info.PhiUses);
            foreach (var statement in successor.Statements)
            {
                _ = successorVisitor.WalkTree(ref statement.RootNodeRef, null);
            }
        }

        return info.PhiUses.Count - initialCount == ssaDef.NumUses;
    }

    private bool optPhiUsesAllowThreading(JumpThreadInfo info)
    {
        foreach (var statement in info.Block.Statements)
        {
            if (!statement.IsPhiDefnStmt)
            {
                break;
            }

            var phiDef = statement.RootNode.AsLclVar();
            if (!lvaGetDesc(phiDef.LclNum).GetPerSsaData(phiDef.SsaNum).HasGlobalUse)
            {
                continue;
            }

            if (!optFindPhiUsesInBlockAndSuccessors(info.Block, phiDef, info))
            {
                JITDUMP($"Could not find all uses for V{phiDef.LclNum:D2}.{phiDef.SsaNum} " +
                    $"in {FMT_BB(info.Block.bbNum)} or its successors\n");
                return false;
            }

            bool hasUseIn(BasicBlock useBlock)
            {
                foreach (var use in info.PhiUses)
                {
                    if ((use.Block == useBlock) && (use.Use.LclNum == phiDef.LclNum) &&
                        (use.Use.SsaNum == phiDef.SsaNum))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (hasUseIn(info.Block) && (info.NumAmbiguousPreds != 0) &&
                !optPhiArgsAgreeForPreds(phiDef, info.AmbiguousPreds))
            {
                JITDUMP($"Ambiguous preds do not agree on a reaching SSA for " +
                    $"V{phiDef.LclNum:D2}.{phiDef.SsaNum} in {FMT_BB(info.Block.bbNum)}\n");
                return false;
            }

            foreach (var successor in info.Block.Succs)
            {
                if (!hasUseIn(successor))
                {
                    continue;
                }

                if (successor.GetUniquePred(this) != info.Block)
                {
                    JITDUMP($"{FMT_BB(info.Block.bbNum)} successor {FMT_BB(successor.bbNum)} " +
                        "is a join with phi uses; cannot rewrite phi uses\n");
                    return false;
                }

                if (!optPhiArgsAgreeForPreds(phiDef, optPredsReachingSuccessor(info, successor)))
                {
                    JITDUMP($"{FMT_BB(info.Block.bbNum)} successor {FMT_BB(successor.bbNum)} " +
                        $"incoming defs for V{phiDef.LclNum:D2}.{phiDef.SsaNum} do not agree\n");
                    return false;
                }
            }
        }

        return true;
    }
}
