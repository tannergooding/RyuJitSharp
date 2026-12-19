// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.gtCallTypes;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;
using static RyuJitSharp.VNFunc;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class LoopHoistingTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "optHoistLoopCode")]
    private static extern PhaseStatus Hoist(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "optPerformHoistExpr")]
    private static extern void HoistExpression(Compiler compiler, GenTree tree, BasicBlock block,
        FlowGraphNaturalLoop loop);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "optCopyLoopMemoryDependence")]
    private static extern void CopyMemoryDependence(Compiler compiler, GenTree source, GenTree clone);

    private static ref int HoistLimit(ref JitConfigValues config)
        => ref TestConfiguration.GetJitConfigDebugDataForWrite(ref config)._jitHoistLimit;

    private static ref int NoHoist(ref JitConfigValues config)
        => ref TestConfiguration.GetJitConfigDebugDataForWrite(ref config)._jitNoHoist;

    [TestCase(CORINFO_HELP_READYTORUN_GENERIC_STATIC_BASE)]
    [TestCase(CORINFO_HELP_READYTORUN_GCSTATIC_BASE)]
    [TestCase(CORINFO_HELP_READYTORUN_NONGCSTATIC_BASE)]
    [TestCase(CORINFO_HELP_READYTORUN_THREADSTATIC_BASE)]
    [TestCase(CORINFO_HELP_READYTORUN_THREADSTATIC_BASE_NOCTOR)]
    [TestCase(CORINFO_HELP_READYTORUN_NONGCTHREADSTATIC_BASE)]
    public static void ReadyToRunStaticBaseHelpersAreSharedStaticHelpers(CorInfoHelpFunc helper)
    {
        WithCompiler(_ =>
        {
            var call = new GenTreeCall(TYP_VOID)
            {
                _callType = CT_HELPER,
                _callMethHnd = Compiler.eeFindHelper(helper),
            };

            Assert.That(Compiler.IsSharedStaticHelper(call), Is.EqualTo(Configuration.FEATURE_READYTORUN));
        });
    }

    [Test]
    public static void NoLoopsDoesNotAccessSideEffectAnalysis()
    {
        WithCompiler(compiler => {
            var entry = BasicBlock.New(compiler, BBJ_RETURN);
            compiler.fgFirstBB = entry;
            compiler.fgLastBB = entry;
            compiler._loops = FlowGraphNaturalLoops.Find(compiler.fgComputeDfs(false));
            if (TestConfiguration.IsDebug)
            {
                TestConfiguration.EnableVerbose(compiler);
                var output = CodeGenLifeTransitionTests.Capture(() =>
                    Assert.That(Hoist(compiler), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING)));
                Assert.That(output, Does.Contain("No loops; no hoisting"));
            }
            else
            {
                Assert.That(Hoist(compiler), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));
            }
            Assert.That(compiler._loopSideEffects, Is.Null);
        });
    }

    [Test]
    public static void EmptyLoopPreservesGraphAndReportsNoHoisting()
    {
        WithLoop((compiler, preheader, header, latch) => {
            var first = preheader.FirstStmt;
            var traits = compiler._dfsTree!.PostOrderTraits();
            var empty = VarSetOps.MakeEmpty(compiler);
            compiler._loopSideEffects = [new LoopSideEffects
            {
                VarInOut = empty,
                VarUseDef = VarSetOps.MakeEmpty(compiler),
            }];
            Assert.That(traits, Is.Not.Null);

            Assert.That(Hoist(compiler), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));
            Assert.That(preheader.FirstStmt, Is.SameAs(first));
            Assert.That(header.FirstStmt, Is.Null);
            Assert.That(latch.FirstStmt, Is.Null);
            Assert.That(compiler.Metrics.HoistedExpressions, Is.Zero);
        });
    }

    [Test]
    public static void CopyingHoistedExpressionPreservesMemoryDependenceForEachOperand()
    {
        WithCompiler(compiler => {
            var block = BasicBlock.New(compiler, BBJ_RETURN);
            var left = compiler.gtNewIconNode(TYP_INT, 3);
            var right = compiler.gtNewIconNode(TYP_INT, 4);
            var source = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, left, right);
            var clone = compiler.gtCloneExpr(source)!;
            var map = compiler.NodeToLoopMemoryBlockMap;
            map.Add(source, block);
            map.Add(right, block);

            CopyMemoryDependence(compiler, source, clone);

            Assert.That(map[clone], Is.SameAs(block));
            Assert.That(map[clone.AsOp().Op2], Is.SameAs(block));
            Assert.That(map.ContainsKey(clone.AsOp().Op1), Is.False);
        });
    }

    [Test]
    public static void InsertionMarksHoistedCloneForCseAndDoesNotReplaceOriginal()
    {
        WithLoop((compiler, preheader, header, unusedLatch) => {
            var tree = compiler.gtNewIconNode(TYP_INT, 73);
            var loop = compiler._loops!.GetLoopByIndex(0);

            HoistExpression(compiler, tree, header, loop);

            Assert.That(preheader.FirstStmt, Is.Not.Null);
            Assert.That(preheader.FirstStmt!.RootNode.Oper, Is.EqualTo(GT_COMMA));
            var clone = preheader.FirstStmt.RootNode.AsOp().Op1;
            Assert.That(clone, Is.Not.SameAs(tree));
            Assert.That(clone.Flags & GTF_MAKE_CSE, Is.EqualTo(GTF_MAKE_CSE));
            Assert.That(tree.Flags & GTF_MAKE_CSE, Is.EqualTo(GTF_EMPTY));
            Assert.That(compiler.Metrics.HoistedExpressions, Is.Zero);
        });
    }

    [Test]
    public static void InvariantExpressionInDefinitelyExecutedHeaderIsHoisted()
    {
        WithLoop((compiler, preheader, header, unusedLatch) => {
            var tree = AddInvariantCandidate(compiler, header);

            if (TestConfiguration.IsDebug)
            {
                TestConfiguration.EnableVerbose(compiler);
                var status = PhaseStatus.MODIFIED_NOTHING;
                var output = TestConfiguration.CaptureDebugOutput(() => status = Hoist(compiler));
                Assert.That(status, Is.EqualTo(PhaseStatus.MODIFIED_EVERYTHING), output);
                Assert.That(output, Does.Contain($"PostOrderVisit for [{tree.TreeId:D6}] MUL"));
            }
            else
            {
                Assert.That(Hoist(compiler), Is.EqualTo(PhaseStatus.MODIFIED_EVERYTHING));
            }
            Assert.That(compiler.Metrics.HoistedExpressions, Is.EqualTo(1));
            Assert.That(preheader.FirstStmt!.RootNode.AsOp().Op1.Flags & GTF_MAKE_CSE,
                Is.EqualTo(GTF_MAKE_CSE));
            Assert.That(header.FirstStmt!.RootNode, Is.SameAs(tree));
        });
    }

    [Test]
    public static void CheapInvariantExpressionIsNotHoistedUnderRegisterPressure()
    {
        WithLoop((compiler, preheader, header, unusedLatch) => {
            var tree = AddInvariantCandidate(compiler, header);
            tree.SetCosts(1, 1);
            compiler._loopSideEffects![0].ContainsCall = true;

            Assert.That(Hoist(compiler), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));
            Assert.That(preheader.FirstStmt, Is.Null);
            Assert.That(compiler.Metrics.HoistedExpressions, Is.Zero);
        });
    }

    [TestCase(TYP_DOUBLE, false)]
    [TestCase(TYP_DOUBLE, true)]
    [TestCase(TYP_SIMD16, false)]
    [TestCase(TYP_SIMD16, true)]
    [TestCase(TYP_SIMD32, false)]
    [TestCase(TYP_SIMD32, true)]
    [TestCase(TYP_SIMD64, true)]
    public static void HoistingDoesNotCountPartiallySavedVectorRegistersAcrossCalls(
        var_types type, bool containsCall)
    {
        Assume.That(Configuration.FEATURE_PARTIAL_SIMD_CALLEE_SAVE);
        if (type is TYP_SIMD32 or TYP_SIMD64)
        {
            Assume.That(Configuration.TARGET_AMD64);
        }
        WithLoop((compiler, unusedPreheader, unusedHeader, unusedLatch) => {
            compiler._loopSideEffects = [new LoopSideEffects { ContainsCall = containsCall }];
            var loop = compiler._loops!.GetLoopByIndex(0);
            compiler.lvaTable = [new LclVarDsc { Type = type }];
            compiler.lvaCount = 1;
            var tree = compiler.gtNewLclvNode(type, 0);
            tree.SetCosts(1, 1);
            var contextType = typeof(Compiler).GetNestedType("LoopHoistContext", BindingFlags.NonPublic)
                ?? throw new InvalidOperationException();
            var context = Activator.CreateInstance(contextType, nonPublic: true)
                ?? throw new InvalidOperationException();
            var profitable = typeof(Compiler).GetMethod("optIsProfitableToHoistTree",
                BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new InvalidOperationException();
            var expected = !containsCall ||
                ((CNT_CALLEE_SAVED_FLOAT > 0) && !Compiler.varTypeNeedsPartialCalleeSave(type));

            Assert.That(profitable.Invoke(compiler, [tree, loop, context, true]), Is.EqualTo(expected));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void AllocationSideEffectsPreventHoistingLaterThrowingExpression(bool sideEffects)
    {
        WithLoop((compiler, preheader, header, unusedLatch) => {
            var store = new ValueNumStore(compiler);
            store.SetLoops(compiler._loops!);
            compiler.vnStore = store;
            var call = compiler.gtNewCallNode(TYP_REF, gtCallTypes.CT_HELPER,
                Compiler.eeFindHelper(CorInfoHelpFunc.CORINFO_HELP_NEWSFAST));
            call.SetCosts(1, 1);
            Assert.That(call.HelperNum.MutatesHeap, Is.False);
            Assert.That(call.HelperNum.NoThrow, Is.True);
            if (sideEffects)
            {
                call._callMoreFlags |= GenTreeCallFlags.GTF_CALL_M_ALLOC_SIDE_EFFECTS;
            }
            call._vnPair.SetBoth(store.VNForExpr(header, TYP_REF));
            var address = compiler.gtNewIconNode(TYP_BYREF, 0);
            address._vnPair.SetBoth(ValueNumStore.VNForNull());
            var nullCheck = compiler.gtNewNullCheck(address);
            nullCheck._vnPair = ValueNumStore.VNPForVoid();
            nullCheck.SetCosts(20, 20);
            compiler.fgInsertStmtAtEnd(header, compiler.fgNewStmtFromTree(call));
            compiler.fgInsertStmtAtEnd(header, compiler.fgNewStmtFromTree(nullCheck));
            header.bbWeight = BB_UNITY_WEIGHT;
            compiler._loopSideEffects = [new LoopSideEffects
            {
                ContainsCall = true,
                VarInOut = VarSetOps.MakeEmpty(compiler),
                VarUseDef = VarSetOps.MakeEmpty(compiler),
            }];

            Assert.That(Hoist(compiler), Is.EqualTo(sideEffects
                ? PhaseStatus.MODIFIED_NOTHING : PhaseStatus.MODIFIED_EVERYTHING));
            Assert.That(compiler.Metrics.HoistedExpressions, Is.EqualTo(sideEffects ? 0 : 1));
            Assert.That(preheader.FirstStmt is not null, Is.EqualTo(!sideEffects));
        });
    }

    [TestCase(false, false, false, true)]
    [TestCase(true, false, false, false)]
    [TestCase(true, true, false, true)]
    [TestCase(true, true, true, false)]
    public static void HandlerVisibleLocalStoresPreventHoistingLaterThrowingExpression(
        bool hasEhSuccessors, bool tracked, bool liveInOutOfHandler, bool expectedHoist)
    {
        WithLoop((compiler, preheader, header, unusedLatch) => {
            if (hasEhSuccessors)
            {
                preheader.bbTryIndex = 1;
                header.bbTryIndex = 1;
            }

            compiler.lvaTable = [new LclVarDsc
            {
                Type = TYP_INT,
                lvTracked = tracked,
                _varIndex = 0,
                _lvLiveInOutOfHandler = liveInOutOfHandler,
            }];
            compiler.lvaCount = 1;
            var store = new ValueNumStore(compiler);
            store.SetLoops(compiler._loops!);
            compiler.vnStore = store;

            var value = compiler.gtNewIconNode(TYP_INT, 1);
            value._vnPair.SetBoth(store.VNForIntCon(1));
            var localStore = compiler.gtNewStoreLclVarNode(0, value);
            localStore._vnPair.SetBoth(store.VNForIntCon(1));
            compiler.fgInsertStmtAtEnd(header, compiler.fgNewStmtFromTree(localStore));

            var address = compiler.gtNewIconNode(TYP_BYREF, 0);
            address._vnPair.SetBoth(ValueNumStore.VNForNull());
            var nullCheck = compiler.gtNewNullCheck(address);
            nullCheck._vnPair = ValueNumStore.VNPForVoid();
            nullCheck.SetCosts(20, 20);
            compiler.fgInsertStmtAtEnd(header, compiler.fgNewStmtFromTree(nullCheck));
            header.bbWeight = BB_UNITY_WEIGHT;
            compiler._loopSideEffects = [new LoopSideEffects
            {
                VarInOut = VarSetOps.MakeEmpty(compiler),
                VarUseDef = VarSetOps.MakeEmpty(compiler),
            }];

            Assert.That(Hoist(compiler), Is.EqualTo(expectedHoist
                ? PhaseStatus.MODIFIED_EVERYTHING : PhaseStatus.MODIFIED_NOTHING));
            Assert.That(compiler.Metrics.HoistedExpressions, Is.EqualTo(expectedHoist ? 1 : 0));
            Assert.That(preheader.FirstStmt is not null, Is.EqualTo(expectedHoist));
        });
    }

    [TestCase(1)]
    [TestCase(-1)]
    [TestCase(int.MinValue)]
    public static void NonzeroNoHoistConfigurationDisablesHoisting(int configuration)
    {
        Assume.That(TestConfiguration.IsDebug);
        WithLoop((compiler, preheader, header, unusedLatch) => {
            _ = AddInvariantCandidate(compiler, header);
            NoHoist(ref JitConfig) = configuration;

            Assert.That(Hoist(compiler), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));
            Assert.That(preheader.FirstStmt, Is.Null);
            Assert.That(compiler.Metrics.HoistedExpressions, Is.Zero);
        });
    }

    [Test]
    public static void DuplicateValueNumberReportsNativeHexDiagnostic()
    {
        Assume.That(TestConfiguration.IsDebug);
        WithLoop((compiler, preheader, header, unusedLatch) => {
            var first = AddInvariantCandidate(compiler, header);
            var duplicate = compiler.gtCloneExpr(first)!;
            compiler.fgInsertStmtAtEnd(header, compiler.fgNewStmtFromTree(duplicate));
            TestConfiguration.EnableVerbose(compiler);

            var status = PhaseStatus.MODIFIED_NOTHING;
            var output = CodeGenLifeTransitionTests.Capture(() => status = Hoist(compiler));

            Assert.That(first._vnPair.Liberal, Is.GreaterThan(9));
            Assert.That(status, Is.EqualTo(PhaseStatus.MODIFIED_EVERYTHING), output);
            Assert.That(compiler.Metrics.HoistedExpressions, Is.EqualTo(1));
            Assert.That(preheader.FirstStmt!.NextStmt, Is.Null);
            Assert.That(output, Does.Contain(
                $"      [{duplicate.TreeId:D6}] ... already hoisted ${first._vnPair.Liberal:x} in L00"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void CandidateRespectsHoistLimitAndTryRegion(bool differentTry)
    {
        Assume.That(TestConfiguration.IsDebug);
        WithLoop((compiler, preheader, header, unusedLatch) => {
            _ = AddInvariantCandidate(compiler, header);
            if (differentTry)
            {
                header.bbTryIndex = 1;
            }
            else
            {
                HoistLimit(ref JitConfig) = 0;
            }
            TestConfiguration.EnableVerbose(compiler);
            var status = PhaseStatus.MODIFIED_EVERYTHING;
            var output = CodeGenLifeTransitionTests.Capture(() => status = Hoist(compiler));

            Assert.That(status, Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));
            Assert.That(preheader.FirstStmt, Is.Null);
            Assert.That(compiler.Metrics.HoistedExpressions, Is.Zero);
            Assert.That(output, Does.Contain(differentTry ? "eh region constraint" : "JitHoistLimit 0"));
        });
    }

    private static GenTreeOp AddInvariantCandidate(Compiler compiler, BasicBlock header)
    {
        compiler.vnStore = new ValueNumStore(compiler);
        compiler.vnStore.SetLoops(compiler._loops!);
        var left = compiler.gtNewIconNode(TYP_INT, 3);
        var right = compiler.gtNewIconNode(TYP_INT, 4);
        var tree = compiler.gtNewBinaryNode(GT_MUL, TYP_INT, left, right);
        left._vnPair.SetBoth(compiler.vnStore.VNForIntCon(3));
        right._vnPair.SetBoth(compiler.vnStore.VNForIntCon(4));
        tree._vnPair.SetBoth(compiler.vnStore.VNForFunc(TYP_INT, VNF_InitVal,
            compiler.vnStore.VNForIntCon(0)));
        tree.SetCosts(20, 20);
        header.bbWeight = BB_UNITY_WEIGHT;
        compiler.fgInsertStmtAtEnd(header, compiler.fgNewStmtFromTree(tree));
        compiler._loopSideEffects = [new LoopSideEffects
        {
            VarInOut = VarSetOps.MakeEmpty(compiler),
            VarUseDef = VarSetOps.MakeEmpty(compiler),
        }];
        return tree;
    }

    private static void WithLoop(Action<Compiler, BasicBlock, BasicBlock, BasicBlock> action)
    {
        WithCompiler(compiler => {
            var preheader = BasicBlock.New(compiler, BBJ_ALWAYS);
            var header = BasicBlock.New(compiler, BBJ_ALWAYS);
            var latch = BasicBlock.New(compiler, BBJ_COND);
            var exit = BasicBlock.New(compiler, BBJ_RETURN);
            preheader.Next = header;
            header.Prev = preheader;
            header.Next = latch;
            latch.Prev = header;
            latch.Next = exit;
            exit.Prev = latch;
            compiler.fgFirstBB = preheader;
            compiler.fgLastBB = exit;
            compiler.fgPredsComputed = true;
            preheader.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(header, preheader));
            header.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(latch, header));
            latch.SetCond(compiler.fgAddRefPred(header, latch), compiler.fgAddRefPred(exit, latch));
            compiler._dfsTree = compiler.fgComputeDfs(false);
            compiler._domTree = FlowGraphDominatorTree.Build(compiler._dfsTree);
            compiler._loops = FlowGraphNaturalLoops.Find(compiler._dfsTree);
            compiler._blockToLoop = BlockToNaturalLoopMap.Build(compiler._loops);
            action(compiler, preheader, header, latch);
        });
    }

    private static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var previousConfig = JitConfig;
        JitConfig = new JitConfigValues();
        if (TestConfiguration.IsDebug)
        {
            HoistLimit(ref JitConfig) = -1;
        }
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(false);
        compiler.compHndBBtab = [];
        compiler.info = new Compiler.Info();
        TestConfiguration.SetCompilerFullName(compiler, nameof(LoopHoistingTests));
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
            JitConfig = previousConfig;
        }
    }
}
