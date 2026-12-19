// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using NUnit.Framework;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.Globals;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.genTreeOps;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class RedundantBranchTests
{
    private static readonly MethodInfo s_implies = typeof(Compiler).GetMethod(
        "IsCmp2ImpliedByCmp1", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new MissingMethodException(nameof(Compiler), "IsCmp2ImpliedByCmp1");

    private static readonly MethodInfo s_reachable = typeof(Compiler).GetMethod(
        "optReachableWithBudget", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingMethodException(nameof(Compiler), "optReachableWithBudget");

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors |
        DynamicallyAccessedMemberTypes.PublicFields)]
    private static readonly Type s_threadInfo = typeof(Compiler).GetNestedType(
        "JumpThreadInfo", BindingFlags.NonPublic)
        ?? throw new MissingMemberException(nameof(Compiler), "JumpThreadInfo");

    private static readonly MethodInfo s_threadCore = typeof(Compiler).GetMethod(
        "optJumpThreadCore", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingMethodException(nameof(Compiler), "optJumpThreadCore");

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors |
        DynamicallyAccessedMemberTypes.PublicFields)]
    private static readonly Type s_relopInfo = typeof(Compiler).GetNestedType(
        "RelopImplicationInfo", BindingFlags.NonPublic)
        ?? throw new MissingMemberException(nameof(Compiler), "RelopImplicationInfo");

    private static readonly MethodInfo s_relopImplies = typeof(Compiler).GetMethod(
        "optRelopImpliesRelop", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingMethodException(nameof(Compiler), "optRelopImpliesRelop");

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "optRedundantBranch")]
    private static extern bool OptRedundantBranch(Compiler compiler, BasicBlock block);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "optRboBlockHasSideEffects")]
    private static extern bool BlockHasSideEffects(Compiler? _, BasicBlock block);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "optRboNeedsSsaRebuild")]
    private static extern ref bool NeedsSsaRebuild(Compiler compiler);

    [TestCase(false)]
    [TestCase(true)]
    public static void PhaseFoldsConstantBranchAndInvalidatesAnalysis(bool taken)
    {
        WithCompiler(compiler =>
        {
            var entry = BasicBlock.New(compiler, BBJ_RETURN);
            var trueTarget = BasicBlock.New(compiler, BBJ_RETURN);
            var falseTarget = BasicBlock.New(compiler, BBJ_RETURN);
            entry.Next = trueTarget;
            trueTarget.Next = falseTarget;
            compiler.fgFirstBB = entry;
            compiler.fgLastBB = falseTarget;
            compiler.fgPredsComputed = true;
            entry.bbRefs = 1;
            trueTarget.bbRefs = 0;
            falseTarget.bbRefs = 0;
            entry.SetCond(compiler.fgAddRefPred(trueTarget, entry),
                compiler.fgAddRefPred(falseTarget, entry));
            trueTarget.SetFlags(BasicBlockFlags.BBF_STALE_PREDICATE);
            falseTarget.SetFlags(BasicBlockFlags.BBF_STALE_PREDICATE);
            compiler.fgNodeThreading = NodeThreading.AllTrees;
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var left = compiler.gtNewIconNode(var_types.TYP_INT, 1);
            var right = compiler.gtNewIconNode(var_types.TYP_INT, taken ? 1 : 0);
            left._vnPair.SetBoth(store.VNForIntCon(1));
            right._vnPair.SetBoth(store.VNForIntCon(taken ? 1 : 0));
            var comparison = compiler.gtNewBinaryNode(GT_EQ, var_types.TYP_INT, left, right);
            comparison.Flags |= GenTreeFlags.GTF_RELOP_JMP_USED;
            comparison._vnPair.SetBoth(store.VNForIntCon(taken ? 1 : 0));
            var statement = compiler.gtNewStmt(
                compiler.gtNewUnaryNode(GT_JTRUE, var_types.TYP_VOID, comparison));
            compiler.fgInsertStmtAtEnd(entry, statement);
            compiler.fgSetStmtSeq(statement);
            compiler._domTree = FlowGraphDominatorTree.Build(compiler.fgComputeDfs());
            compiler.fgSsaValid = true;

            Assert.That(compiler.optRedundantBranches(), Is.EqualTo(PhaseStatus.MODIFIED_EVERYTHING));
            Assert.That(entry.Kind, Is.EqualTo(BBJ_ALWAYS));
            Assert.That(entry.Target, Is.SameAs(taken ? trueTarget : falseTarget));
            Assert.That((taken ? falseTarget : trueTarget).CountOfInEdges, Is.Zero);
            var rewrittenCondition = statement.RootNode.AsUnOp().Op1;
            Assert.That(rewrittenCondition._vnPair.Liberal, Is.EqualTo(ValueNumStore.NoVN));
            Assert.That(rewrittenCondition._vnPair.Conservative, Is.EqualTo(ValueNumStore.NoVN));
            Assert.That(trueTarget.HasFlag(BasicBlockFlags.BBF_STALE_PREDICATE), Is.False);
            Assert.That(falseTarget.HasFlag(BasicBlockFlags.BBF_STALE_PREDICATE), Is.False);
            Assert.That(compiler._domTree, Is.Null);
            Assert.That(compiler.fgSsaValid, Is.False);
        });
    }

    [Test]
    public static void UnchangedPhasePreservesAnalysis()
    {
        WithCompiler(compiler =>
        {
            var entry = BasicBlock.New(compiler, BBJ_RETURN);
            compiler.fgFirstBB = entry;
            compiler.fgLastBB = entry;
            entry.bbRefs = 1;
            compiler._domTree = FlowGraphDominatorTree.Build(compiler.fgComputeDfs());
            compiler.fgSsaValid = true;

            Assert.That(compiler.optRedundantBranches(), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));
            Assert.That(compiler._domTree, Is.Not.Null);
            Assert.That(compiler.fgSsaValid, Is.True);
        });
    }

    [TestCase(0, false)]
    [TestCase(1, true)]
    public static void DominatorCompareInspectionHonorsConfiguredLimit(int limit, bool expected)
    {
        Assume.That(TestConfiguration.IsDebug, "This test requires the debug RBO limit.");

        var previousConfig = JitConfig;
        try
        {
            TestConfiguration.SetJitConfigValue(ref JitConfig, "_jitRboDominatorLimit", limit);

            WithCompiler(compiler => {
                var blocks = new[] {
                    BasicBlock.New(compiler, BBJ_COND),
                    BasicBlock.New(compiler, BBJ_COND),
                    BasicBlock.New(compiler, BBJ_RETURN),
                    BasicBlock.New(compiler, BBJ_RETURN),
                };
                for (var i = 1; i < blocks.Length; i++)
                {
                    blocks[i - 1].Next = blocks[i];
                    blocks[i].Prev = blocks[i - 1];
                }

                compiler.fgFirstBB = blocks[0];
                compiler.fgLastBB = blocks[^1];
                compiler.fgPredsComputed = true;
                blocks[0].bbRefs = 1;
                blocks[1].bbRefs = 0;
                blocks[2].bbRefs = 0;
                blocks[3].bbRefs = 0;
                compiler.lvaCount = 2;
                compiler.lvaTable = [new LclVarDsc { Type = var_types.TYP_INT }, new LclVarDsc { Type = var_types.TYP_INT }];
                blocks[0].SetCond(compiler.fgAddRefPred(blocks[1], blocks[0]),
                    compiler.fgAddRefPred(blocks[2], blocks[0]));
                blocks[1].SetCond(compiler.fgAddRefPred(blocks[2], blocks[1]),
                    compiler.fgAddRefPred(blocks[3], blocks[1]));
                compiler.fgNodeThreading = NodeThreading.AllTrees;

                var store = new ValueNumStore(compiler);
                compiler.vnStore = store;
                var leftVN = store.VNForExpr(null, var_types.TYP_INT);
                var rightVN = store.VNForExpr(null, var_types.TYP_INT);
                var comparisonVN = store.VNForFunc(var_types.TYP_INT, VNFunc.VNF_EQ, leftVN, rightVN);

                for (var i = 0; i < 2; i++)
                {
                    var block = blocks[i];
                    var left = compiler.gtNewLclvNode(var_types.TYP_INT, 0);
                    var right = compiler.gtNewLclvNode(var_types.TYP_INT, 1);
                    left._vnPair.SetBoth(leftVN);
                    right._vnPair.SetBoth(rightVN);
                    var comparison = compiler.gtNewBinaryNode(GT_EQ, var_types.TYP_INT, left, right);
                    comparison.Flags |= GenTreeFlags.GTF_RELOP_JMP_USED;
                    comparison._vnPair.SetBoth(comparisonVN);
                    var statement = compiler.gtNewStmt(
                        compiler.gtNewUnaryNode(GT_JTRUE, var_types.TYP_VOID, comparison));
                    compiler.fgInsertStmtAtEnd(block, statement);
                    compiler.fgSetStmtSeq(statement);
                }

                compiler._domTree = FlowGraphDominatorTree.Build(compiler.fgComputeDfs());

                Assert.That(OptRedundantBranch(compiler, blocks[1]), Is.EqualTo(expected));
                Assert.That(blocks[1].Kind == BBJ_ALWAYS, Is.EqualTo(expected));
            });
        }
        finally
        {
            JitConfig = previousConfig;
        }
    }

    [TestCase(GT_GE, 100L, GT_LE, 10L, "AlwaysFalse")]
    [TestCase(GT_GE, 100L, GT_GE, 10L, "AlwaysTrue")]
    [TestCase(GT_GT, 100L, GT_GT, 100L, "AlwaysTrue")]
    [TestCase(GT_EQ, 100L, GT_NE, 100L, "AlwaysFalse")]
    [TestCase(GT_EQ, 100L, GT_NE, 101L, "AlwaysTrue")]
    [TestCase(GT_NE, 100L, GT_NE, 100L, "AlwaysTrue")]
    [TestCase(GT_NE, 100L, GT_NE, 101L, "Unknown")]
    [TestCase(GT_GT, 100L, GT_NE, 10L, "AlwaysTrue")]
    [TestCase(GT_GT, 100L, GT_NE, 101L, "Unknown")]
    [TestCase(GT_GE, 10L, GT_GE, 100L, "Unknown")]
    [TestCase(GT_LT, long.MinValue, GT_GE, 0L, "Unknown")]
    [TestCase(GT_GT, long.MaxValue, GT_LE, 0L, "Unknown")]
    public static void IntegralCompareImplicationPreservesNativeBounds(
        genTreeOps first, long firstBound, genTreeOps second, long secondBound, string expected)
    {
        var result = s_implies.Invoke(null,
            [first, (nint)firstBound, second, (nint)secondBound]);
        Assert.That(result?.ToString(), Is.EqualTo(expected));
    }

    [TestCase(VNFunc.VNF_LT_UN, false)]
    [TestCase(VNFunc.VNF_LE_UN, false)]
    [TestCase(VNFunc.VNF_GE_UN, false)]
    [TestCase(VNFunc.VNF_GT_UN, false)]
    [TestCase(VNFunc.VNF_LT_UN, true)]
    [TestCase(VNFunc.VNF_GT_UN, true)]
    public static void ExtendedValueNumberFunctionsDoNotOverflowImplication(VNFunc func, bool wrapped)
    {
        WithCompiler(compiler => {
            TestConfiguration.SetCompilerFullName(compiler, nameof(RedundantBranchTests));
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var left = store.VNForExpr(null, var_types.TYP_INT);
            var right = store.VNForExpr(null, var_types.TYP_INT);
            var other = store.VNForExpr(null, var_types.TYP_INT);
            var zero = store.VNForIntCon(0);
            var dom = store.VNForFunc(var_types.TYP_INT, func, left, right);
            if (wrapped)
            {
                dom = store.VNForFuncNoFolding(var_types.TYP_INT, VNFunc.VNF_EQ, dom, zero);
            }
            var tree = store.VNForFunc(var_types.TYP_INT, VNFunc.VNF_EQ, other, zero);
            var info = Activator.CreateInstance(s_relopInfo)
                ?? throw new InvalidOperationException("Could not construct implication state.");
            (s_relopInfo.GetField("DomCmpNormVN") ?? throw new MissingFieldException("DomCmpNormVN")).SetValue(info, dom);
            (s_relopInfo.GetField("TreeNormVN") ?? throw new MissingFieldException("TreeNormVN")).SetValue(info, tree);
            object[] arguments = [info];

            Assert.That((int)func, Is.GreaterThan(byte.MaxValue));
            _ = s_relopImplies.Invoke(compiler, arguments);
            Assert.That((s_relopInfo.GetField("CanInfer") ?? throw new MissingFieldException("CanInfer")).GetValue(arguments[0]),
                Is.EqualTo(false));
        });
    }

    [TestCase(8, false, "Reachable")]
    [TestCase(8, true, "Unreachable")]
    [TestCase(1, false, "BudgetExceeded")]
    public static void ReachabilityHonorsExcludedBlockAndEdgeBudget(
        int budgetValue, bool excludeIntermediate, string expected)
    {
        WithCompiler(compiler => {
            var entry = BasicBlock.New(compiler, BBJ_RETURN);
            var intermediate = BasicBlock.New(compiler, BBJ_RETURN);
            var target = BasicBlock.New(compiler, BBJ_RETURN);
            entry.Next = intermediate;
            intermediate.Next = target;
            compiler.fgFirstBB = entry;
            compiler.fgLastBB = target;
            compiler.fgPredsComputed = true;
            entry.bbRefs = 1;
            intermediate.bbRefs = 0;
            target.bbRefs = 0;
            entry.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(intermediate, entry));
            intermediate.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(target, intermediate));

            var budget = new[] { budgetValue };
            var result = s_reachable.Invoke(compiler,
                [entry, target, excludeIntermediate ? intermediate : null, budget]);
            Assert.That(result?.ToString(), Is.EqualTo(expected));
        });
    }

    [Test]
    public static void ThreadingRedirectsClassifiedPredecessorsToTheirRespectiveSuccessors()
    {
        WithCompiler(compiler => {
            var truePred = BasicBlock.New(compiler, BBJ_RETURN);
            var falsePred = BasicBlock.New(compiler, BBJ_RETURN);
            var test = BasicBlock.New(compiler, BBJ_RETURN);
            var trueTarget = BasicBlock.New(compiler, BBJ_RETURN);
            var falseTarget = BasicBlock.New(compiler, BBJ_RETURN);
            truePred.Next = falsePred;
            falsePred.Next = test;
            test.Next = trueTarget;
            trueTarget.Next = falseTarget;
            compiler.fgFirstBB = truePred;
            compiler.fgLastBB = falseTarget;
            compiler.fgPredsComputed = true;
            truePred.bbRefs = 1;
            falsePred.bbRefs = 0;
            test.bbRefs = 0;
            trueTarget.bbRefs = 0;
            falseTarget.bbRefs = 0;
            truePred.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(test, truePred));
            falsePred.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(test, falsePred));
            test.SetCond(compiler.fgAddRefPred(trueTarget, test),
                compiler.fgAddRefPred(falseTarget, test));

            var info = Activator.CreateInstance(s_threadInfo, [test])
                ?? throw new InvalidOperationException("Could not construct jump-thread classification.");
            (s_threadInfo.GetField("NumPreds") ?? throw new MissingFieldException("NumPreds")).SetValue(info, 2);
            (s_threadInfo.GetField("NumTruePreds") ?? throw new MissingFieldException("NumTruePreds")).SetValue(info, 1);
            (s_threadInfo.GetField("NumFalsePreds") ?? throw new MissingFieldException("NumFalsePreds")).SetValue(info, 1);
            var truePreds = s_threadInfo.GetField("TruePreds")?.GetValue(info) as HashSet<BasicBlock>
                ?? throw new MissingFieldException("JumpThreadInfo.TruePreds");
            _ = truePreds.Add(truePred);
            compiler.vnStore = new ValueNumStore(compiler);

            Assert.That(s_threadCore.Invoke(compiler, [info]), Is.EqualTo(true));
            Assert.Multiple(() => {
                Assert.That(truePred.Target, Is.SameAs(trueTarget));
                Assert.That(falsePred.Target, Is.SameAs(falseTarget));
                Assert.That(test.CountOfInEdges, Is.Zero);
                Assert.That(compiler.fgModified, Is.True);
                Assert.That(NeedsSsaRebuild(compiler), Is.True);
            });
        });
    }

    [Test]
    public static void SideEffectFreeBlockTraversalInspectsLirNodes()
    {
        WithCompiler(compiler => {
            var empty = BasicBlock.New(compiler, BBJ_RETURN);
            empty.MakeLir(null, null);
            Assert.That(BlockHasSideEffects(null, empty), Is.False);

            var check = compiler.gtNewNullCheck(compiler.gtNewIconNode(var_types.TYP_REF, 0));
            var checkedBlock = BasicBlock.New(compiler, BBJ_RETURN);
            checkedBlock.MakeLir(check, check);
            Assert.That(BlockHasSideEffects(null, checkedBlock), Is.True);

            var orderingSideEffect = compiler.gtNewIconNode(var_types.TYP_INT, 0);
            orderingSideEffect.Flags |= GTF_ORDER_SIDEEFF;
            var orderingBlock = BasicBlock.New(compiler, BBJ_RETURN);
            orderingBlock.MakeLir(orderingSideEffect, orderingSideEffect);
            Assert.That(BlockHasSideEffects(null, orderingBlock), Is.True);

            var statementOrderingSideEffect = compiler.gtNewIconNode(var_types.TYP_INT, 0);
            statementOrderingSideEffect.Flags |= GTF_ORDER_SIDEEFF;
            var statementBlock = BasicBlock.New(compiler, BBJ_RETURN);
            compiler.fgInsertStmtAtEnd(statementBlock, compiler.gtNewStmt(statementOrderingSideEffect));
            Assert.That(BlockHasSideEffects(null, statementBlock), Is.True);
        });
    }

    private static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.compHndBBtab = [];
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(false);
        TestConfiguration.EnableSafeBasicBlockCreation(compiler);
        TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
        JitTls.Compiler = compiler;
        try
        {
            action(compiler);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }
}
