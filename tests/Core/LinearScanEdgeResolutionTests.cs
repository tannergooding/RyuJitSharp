// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.regMask;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using SetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static class LinearScanEdgeResolutionTests
{
    private static readonly string[] s_expectedResolveTypeNames = ["Split", "Join", "Critical", "SharedCritical"];

    [Test]
    public static void ResolveTypeDiagnosticNamesMatchEnumOrder()
    {
        var resolveTypes = Enum.GetValues<LinearScan.ResolveType>();
        var names = new string[resolveTypes.Length];
        for (var i = 0; i < resolveTypes.Length; i++)
        {
            names[i] = ResolveTypeName(null, resolveTypes[i]);
        }

        Assert.That(names, Is.EqualTo(s_expectedResolveTypeNames));
    }

    [TestCase(REG_X64_STK, REG_X64_RCX, GT_LCL_VAR, GTF_SPILLED)]
    [TestCase(REG_X64_RCX, REG_X64_STK, GT_LCL_VAR, GTF_SPILL)]
    [TestCase(REG_X64_RCX, REG_X64_RDX, GT_COPY, GTF_EMPTY)]
    public static void JoinMovesPreserveStackAndRegisterHomes(
        regNumber from, regNumber to, genTreeOps expectedOper, GenTreeFlags expectedFlag)
    {
        WithEdge(1, (compiler, allocator, source, target, _) =>
        {
            SetOps.AddElemD(compiler, target.bbLiveIn, 0);
            var interval = MapInterval(compiler, allocator, 0);
            interval.isSpilled = true;
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, from);
            allocator.setInVarRegForBB((uint)target.bbNum, 0, to);
            var liveSet = SetOps.MakeEmpty(compiler);
            SetOps.AddElemD(compiler, liveSet, 0);

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin, liveSet, RBM_NONE);

            var inserted = source.LastNode
                ?? throw new AssertionException("Join resolution did not insert a node.");
            Assert.That(inserted.Oper, Is.EqualTo(expectedOper));
            Assert.That((inserted.Flags & expectedFlag) == expectedFlag, Is.True);
            Assert.That(compiler.lvaTable[0].RegNum, Is.EqualTo(REG_X64_STK));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(to));
            Assert.That((regNumber)allocator.getInVarToRegMap((uint)target.bbNum)![0], Is.EqualTo(to));
            if (to is REG_X64_RDX)
            {
                Assert.That(inserted.AsCopyOrReload().Op1.RegNum, Is.EqualTo(REG_X64_RCX));
                Assert.That(inserted.RegNum, Is.EqualTo(REG_X64_RDX));
            }
        });
    }

    [Test]
    public static void RegisterCycleUsesSwapWhenNoIntegerScratchRegisterIsFree()
    {
        WithEdge(2, (compiler, allocator, source, target, _) =>
        {
            AvailableIntegerRegisters(allocator) = SRBM_X64_RCX | SRBM_X64_RDX;
            var liveSet = SetOps.MakeEmpty(compiler);
            for (var index = 0; index < 2; index++)
            {
                MapInterval(compiler, allocator, index).isSplit = true;
                SetOps.AddElemD(compiler, liveSet, index);
                SetOps.AddElemD(compiler, target.bbLiveIn, index);
            }
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 1, REG_X64_RDX);
            allocator.setInVarRegForBB((uint)target.bbNum, 0, REG_X64_RDX);
            allocator.setInVarRegForBB((uint)target.bbNum, 1, REG_X64_RCX);

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin, liveSet, RBM_NONE);

            var swap = source.LastNode ?? throw new AssertionException("Missing register swap.");
            Assert.That(swap.Oper, Is.EqualTo(GT_SWAP));
            Assert.That(swap.AsOp().Op1.RegNum, Is.EqualTo(REG_X64_RCX));
            Assert.That(swap.AsOp().Op2!.RegNum, Is.EqualTo(REG_X64_RDX));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(REG_X64_RDX));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![1], Is.EqualTo(REG_X64_RCX));
        });
    }

    [Test]
    public static void ThreeWayRegisterCycleUsesFreeCallerTrasherAsScratch()
    {
        WithEdge(3, (compiler, allocator, source, target, _) =>
        {
            AvailableIntegerRegisters(allocator) = SRBM_X64_RAX | SRBM_X64_RCX | SRBM_X64_RDX | SRBM_X64_RBX;
            var liveSet = SetOps.MakeEmpty(compiler);
            var registers = new[] { REG_X64_RCX, REG_X64_RDX, REG_X64_RBX };
            for (var index = 0; index < registers.Length; index++)
            {
                MapInterval(compiler, allocator, index).isSplit = true;
                SetOps.AddElemD(compiler, liveSet, index);
                SetOps.AddElemD(compiler, target.bbLiveIn, index);
                LinearScanTestSupport.SetOutVarRegForBB(
                    compiler, allocator, (uint)source.bbNum, (uint)index, registers[index]);
                allocator.setInVarRegForBB((uint)target.bbNum, (uint)index,
                    registers[(index + 1) % registers.Length]);
            }

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin, liveSet, RBM_NONE);

            var moveCount = 0;
            for (var node = source.FirstNode; node is not null; node = node.Next)
            {
                if (node.Oper is GT_COPY)
                {
                    moveCount++;
                }
                Assert.That(node.Oper, Is.Not.EqualTo(GT_SWAP));
                Assert.That((node.Flags & (GTF_SPILL | GTF_SPILLED)) == 0, Is.True);
            }
            Assert.That(moveCount, Is.EqualTo(4));
            Assert.That((compiler.codeGen!.RegSet.rsGetModifiedRegsMask().Lower & SRBM_X64_RAX) != 0, Is.True);
            for (var index = 0; index < registers.Length; index++)
            {
                Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![index],
                    Is.EqualTo(registers[(index + 1) % registers.Length]));
            }
        });
    }

    [Test]
    public static void FloatingCycleSpillsOneMemberThenReloadsAfterOtherMoves()
    {
        WithEdge(2, (compiler, allocator, source, target, _) =>
        {
            compiler.compFloatingPointUsed = true;
            AvailableFloatingRegisters(allocator) = SRBM_X64_XMM0 | SRBM_XMM1;
            var liveSet = SetOps.MakeEmpty(compiler);
            for (var index = 0; index < 2; index++)
            {
                compiler.lvaTable[index].Type = TYP_FLOAT;
                var interval = MapInterval(compiler, allocator, index, TYP_FLOAT);
                interval.isSplit = true;
                SetOps.AddElemD(compiler, liveSet, index);
                SetOps.AddElemD(compiler, target.bbLiveIn, index);
            }
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_XMM0);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 1, REG_X64_XMM1);
            allocator.setInVarRegForBB((uint)target.bbNum, 0, REG_X64_XMM1);
            allocator.setInVarRegForBB((uint)target.bbNum, 1, REG_X64_XMM0);

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin, liveSet, RBM_NONE);

            var spilled = false;
            var reloaded = false;
            for (var node = source.FirstNode; node is not null; node = node.Next)
            {
                spilled |= (node.Flags & GTF_SPILL) != 0;
                reloaded |= (node.Flags & GTF_SPILLED) != 0;
            }
            Assert.That(spilled && reloaded, Is.True);
            Assert.That(source.LastNode!.RegNum, Is.EqualTo(REG_X64_XMM1));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(REG_X64_XMM1));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![1], Is.EqualTo(REG_X64_XMM0));
        });
    }

    [Test]
    public static void RegisterSourceIsMovedBeforeItsDestinationReloadsFromStack()
    {
        WithEdge(2, (compiler, allocator, source, target, _) =>
        {
            var liveSet = SetOps.MakeEmpty(compiler);
            for (var index = 0; index < 2; index++)
            {
                MapInterval(compiler, allocator, index).isSpilled = true;
                SetOps.AddElemD(compiler, liveSet, index);
                SetOps.AddElemD(compiler, target.bbLiveIn, index);
            }
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 1, REG_X64_STK);
            allocator.setInVarRegForBB((uint)target.bbNum, 0, REG_X64_RDX);
            allocator.setInVarRegForBB((uint)target.bbNum, 1, REG_X64_RCX);

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin, liveSet, RBM_NONE);

            Assert.That(source.FirstNode!.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That(source.FirstNode.Next!.Oper, Is.EqualTo(GT_COPY));
            Assert.That(source.FirstNode.Next.Next!.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That((source.LastNode!.Flags & GTF_SPILLED) != 0, Is.True);
            Assert.That(source.LastNode.RegNum, Is.EqualTo(REG_X64_RCX));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(REG_X64_RDX));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![1], Is.EqualTo(REG_X64_RCX));
        });
    }

    [Test]
    public static void ScratchSelectionExcludesLiveSourceDestinationAndTerminatorRegisters()
    {
        Assume.That(TestConfiguration.IsDebug, "This test validates Debug-only register-allocation behavior.");
        WithEdge(2, (compiler, allocator, source, target, _) =>
        {
            AvailableIntegerRegisters(allocator) = SRBM_X64_RAX | SRBM_X64_RCX | SRBM_X64_RDX | SRBM_X64_RBX;
            for (var index = 0; index < 2; index++)
            {
                MapInterval(compiler, allocator, index).isSplit = true;
                SetOps.AddElemD(compiler, target.bbLiveIn, index);
            }
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 1, REG_X64_RBX);
            allocator.setInVarRegForBB((uint)target.bbNum, 0, REG_X64_RDX);
            allocator.setInVarRegForBB((uint)target.bbNum, 1, REG_X64_RBX);

            var free = TempReg(allocator, source, target, TYP_INT,
                SetOps.MakeEmpty(compiler), RBM_NONE);
            var consumed = TempReg(allocator, source, target, TYP_INT,
                SetOps.MakeEmpty(compiler), new regMaskTP(SRBM_X64_RAX));

            Assert.That(free, Is.EqualTo(REG_X64_RAX));
            Assert.That(consumed, Is.EqualTo(REG_X64_NA));
        });
    }

    [Test]
    public static void WriteThroughSplitRetainsValidMemoryHome()
    {
        WithEdge(1, (compiler, allocator, source, target, _) =>
        {
            var interval = MapInterval(compiler, allocator, 0);
            interval.isWriteThru = true;
            interval.isSpilled = true;
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);
            SetOps.AddElemD(compiler, target.bbLiveIn, 0);
            var liveSet = SetOps.MakeEmpty(compiler);
            SetOps.AddElemD(compiler, liveSet, 0);

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveSplit, liveSet, RBM_NONE);

            Assert.That(target.FirstNode, Is.Null);
            Assert.That((regNumber)allocator.getInVarToRegMap((uint)target.bbNum)![0], Is.EqualTo(REG_X64_STK));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(REG_X64_RCX));
        });
    }

    [Test]
    public static void JoinEmitsVirtualEhMoveForExtraLiveWriteThroughLocal()
    {
        WithEdge(1, (compiler, allocator, source, target, _) =>
        {
            compiler.compHndBBtabCount = 1;
            var interval = MapInterval(compiler, allocator, 0);
            interval.isWriteThru = true;
            interval.isSpilled = true;
            SetOps.AddElemD(compiler, source.bbLiveOut, 0);
            SetOps.AddElemD(compiler, ExceptVars(allocator), 0);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);

            ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin,
                SetOps.MakeEmpty(compiler), RBM_NONE);

            Assert.That(source.LastNode!.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That((source.LastNode.Flags & GTF_SPILL) != 0, Is.True);
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(REG_X64_STK));
        });
    }

    [Test]
    public static void VerboseJoinReportsSourceDestinationAndResolutionKind()
    {
        Assume.That(TestConfiguration.IsDebug, "This test validates Debug-only register-allocation diagnostics.");
        WithEdge(1, (compiler, allocator, source, target, _) =>
        {
            TestConfiguration.EnableVerbose(compiler);
            MapInterval(compiler, allocator, 0).isSplit = true;
            SetOps.AddElemD(compiler, target.bbLiveIn, 0);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);
            allocator.setInVarRegForBB((uint)target.bbNum, 0, REG_X64_RDX);
            var liveSet = SetOps.MakeEmpty(compiler);
            SetOps.AddElemD(compiler, liveSet, 0);

            var dump = CodeGenLifeTransitionTests.Capture(() =>
                ResolveEdge(allocator, source, target, LinearScan.ResolveType.ResolveJoin, liveSet, RBM_NONE));

            Assert.That(dump, Does.Contain(
                $"{FMT_BB(source.bbNum)} bottom ({FMT_BB(source.bbNum)}->{FMT_BB(target.bbNum)}): " +
                $"move V00 from {REG_X64_RCX.Name} to {REG_X64_RDX.Name} (Join)"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void CriticalEdgeGetsItsOwnResolutionBlockAndMappedLocations(bool duplicateSwitchTarget)
    {
        LinearScanLocalCandidatesTests.WithCandidates(1, (compiler, allocator) =>
        {
            compiler.compRationalIRForm = true;
            compiler.fgPredsComputed = true;
            TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
            var source = BasicBlock.New(compiler, duplicateSwitchTarget ? BBJ_SWITCH : BBJ_COND);
            var splitSuccessor = BasicBlock.New(compiler, BBJ_RETURN);
            var other = BasicBlock.New(compiler, BBJ_ALWAYS);
            var join = BasicBlock.New(compiler, BBJ_RETURN);
            source.Next = splitSuccessor;
            splitSuccessor.Next = other;
            other.Next = join;
            compiler.fgFirstBB = source;
            compiler.fgLastBB = join;
            var first = compiler.fgAddRefPred(join, source);
            var second = compiler.fgAddRefPred(splitSuccessor, source);
            other.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(join, other));
            other.TargetEdge.Likelihood = 1;
            var operand = new GenTreeLclVar(TYP_INT, 0) { RegNum = REG_X64_RAX };
            source.InsertAtEnd(operand);
            if (duplicateSwitchTarget)
            {
                var duplicate = compiler.fgAddRefPred(join, source, first);
                first.Likelihood = 2.0 / 3;
                second.Likelihood = 1.0 / 3;
                var switchTargets = new BBswtDesc([first, second], [0, 0, 1], hasDefault: true);
                switchTargets.Cases[0] = first;
                switchTargets.Cases[1] = duplicate;
                switchTargets.Cases[2] = second;
                source.SwitchTargets = switchTargets;
                var table = new GenTreeIntCon(TYP_INT, 0) { RegNum = REG_X64_RDX };
                source.InsertAtEnd(table);
                source.InsertAtEnd(new GenTreeOp(GT_SWITCH_TABLE, TYP_VOID, operand, table));
            }
            else
            {
                first.Likelihood = 0.5;
                second.Likelihood = 0.5;
                source.SetCond(first, second);
                source.InsertAtEnd(new GenTreeUnOp(GT_JTRUE, TYP_VOID, operand));
            }

            Setup(compiler, allocator);
            var interval = MapInterval(compiler, allocator, 0);
            interval.isSplit = true;
            SetOps.AddElemD(compiler, ResolutionCandidates(allocator), 0);
            SetOps.AddElemD(compiler, SplitOrSpilled(allocator)!, 0);
            SetOps.AddElemD(compiler, source.bbLiveOut, 0);
            SetOps.AddElemD(compiler, other.bbLiveOut, 0);
            SetOps.AddElemD(compiler, join.bbLiveIn, 0);
            SetOps.AddElemD(compiler, splitSuccessor.bbLiveIn, 0);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_X64_RCX);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)other.bbNum, 0, REG_X64_RDX);
            allocator.setInVarRegForBB((uint)join.bbNum, 0, REG_X64_RDX);
            allocator.setInVarRegForBB((uint)splitSuccessor.bbNum, 0, REG_X64_RBX);
            HasCriticalEdges(allocator) = true;
            BlockInfo(allocator)![source.bbNum].hasCriticalOutEdge = true;
            var originalMaximum = compiler.fgBBNumMax;

            ResolveEdges(allocator);

            Assert.That(compiler.fgBBNumMax, Is.GreaterThan(originalMaximum));
            var resolution = duplicateSwitchTarget
                ? source.SwitchTargets.Cases[0].DestinationBlock : source.TrueTarget;
            Assert.That(resolution, Is.Not.SameAs(join));
            if (duplicateSwitchTarget)
            {
                Assert.That(source.SwitchTargets.Cases[1].DestinationBlock, Is.SameAs(resolution));
            }
            Assert.That(resolution.UniqueSucc, Is.SameAs(join));
            Assert.That(resolution.FirstNode, Is.Not.Null);
            Assert.That((regNumber)allocator.getInVarToRegMap((uint)resolution.bbNum)![0], Is.EqualTo(REG_X64_RCX));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)resolution.bbNum)![0], Is.EqualTo(REG_X64_RDX));
            Assert.That(SetOps.IsMember(compiler, resolution.bbLiveIn, 0), Is.True);
            Assert.That(SetOps.IsMember(compiler, resolution.bbLiveOut, 0), Is.True);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public static unsafe void CriticalSwitchRequiresBothOperandsWithRecoverableError(bool missingFirst)
    {
        Assume.That(TestConfiguration.IsDebug && Configuration.TARGET_AMD64,
            "This test validates Debug-only AMD64 behavior.");
        LinearScanLocalCandidatesTests.WithCandidates(1, (compiler, allocator) =>
        {
            compiler.compRationalIRForm = true;
            compiler.fgPredsComputed = true;
            TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
            var source = BasicBlock.New(compiler, BBJ_SWITCH);
            var firstTarget = BasicBlock.New(compiler, BBJ_RETURN);
            var secondTarget = BasicBlock.New(compiler, BBJ_RETURN);
            source.Next = firstTarget;
            firstTarget.Next = secondTarget;
            compiler.fgFirstBB = source;
            compiler.fgLastBB = secondTarget;
            var firstEdge = compiler.fgAddRefPred(firstTarget, source);
            var secondEdge = compiler.fgAddRefPred(secondTarget, source);
            source.SwitchTargets = new BBswtDesc([firstEdge, secondEdge], [0, 1], hasDefault: true);
            var first = new GenTreeIntCon(TYP_INT, 0) { RegNum = REG_X64_RAX };
            var second = new GenTreeIntCon(TYP_INT, 0) { RegNum = REG_X64_RDX };
            var table = new GenTreeOp(GT_SWITCH_TABLE, TYP_VOID, first, second);
            source.InsertAtEnd(table);
            Setup(compiler, allocator);
            _ = MapInterval(compiler, allocator, 0);
            SetOps.AddElemD(compiler, ResolutionCandidates(allocator), 0);
            SetOps.AddElemD(compiler, source.bbLiveOut, 0);
            if (missingFirst)
            {
                FirstOperand(table) = null;
            }
            else
            {
                SecondOperand(table) = null;
            }

            var vtable = default(ICorJitInfo.Vtbl<ICorJitInfo>);
            vtable.doAssert = &ContinueOperandAssertion;
            var jitInfo = default(ICorJitInfo);
            jitInfo.lpVtbl = &vtable;
            var originalFlags = compiler.opts.jitFlags;
            var flags = *originalFlags;
            compiler.opts.jitFlags = &flags;
            try
            {
                using var tls = new JitTls(&jitInfo);
                JitTls.Compiler = compiler;
                var exception = Assert.Throws<FatalJitException>(
                    () => HandleOutgoingCriticalEdges(allocator, source));

                Assert.That(exception?.Result, Is.EqualTo(CorJitResult.CORJIT_RECOVERABLEERROR));
                Assert.That(source.LastNode, Is.SameAs(table));
                Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0], Is.EqualTo(REG_X64_STK));
            }
            finally
            {
                compiler.opts.jitFlags = originalFlags;
            }
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static unsafe int ContinueOperandAssertion(
        ICorJitInfo* info, byte* filePath, int lineNumber, byte* expression) => 0;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_op1")]
    private static extern ref GenTree? FirstOperand(GenTreeUnOp node);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_op2")]
    private static extern ref GenTree? SecondOperand(GenTreeOp node);

    [TestCase(TYP_FLOAT, false)]
    [TestCase(TYP_DOUBLE, true)]
    public static void CriticalSharedTargetAccountsForLiveSecondFloatHalf(var_types type, bool reloadAtJoin)
    {
        Assume.That(Configuration.TARGET_ARM, "This test requires ARM32 target semantics.");
        LinearScanLocalCandidatesTests.WithCandidates(2, (compiler, allocator) =>
        {
            compiler.compRationalIRForm = true;
            compiler.fgPredsComputed = true;
            compiler.compHndBBtabCount = 1;
            compiler.lvaTable[0].Type = type;
            compiler.lvaTable[1].Type = TYP_FLOAT;
            TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
            var source = BasicBlock.New(compiler, BBJ_COND);
            var split = BasicBlock.New(compiler, BBJ_RETURN);
            var other = BasicBlock.New(compiler, BBJ_ALWAYS);
            var join = BasicBlock.New(compiler, BBJ_RETURN);
            source.Next = split;
            split.Next = other;
            other.Next = join;
            compiler.fgFirstBB = source;
            compiler.fgLastBB = join;
            var joinEdge = compiler.fgAddRefPred(join, source);
            var splitEdge = compiler.fgAddRefPred(split, source);
            source.SetCond(joinEdge, splitEdge);
            other.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(join, other));
            var operand = new GenTreeIntCon(TYP_INT, 1) { RegNum = REG_R0 };
            var branch = new GenTreeUnOp(GT_JTRUE, TYP_VOID, operand);
            source.InsertAtEnd(operand);
            source.InsertAtEnd(branch);
            Setup(compiler, allocator);
            var interval = new Interval(type, SRBM_F2)
            {
                isLocalVar = true,
                varNum = 0,
                isWriteThru = true,
                isSpilled = true,
                isSplit = true,
            };
            allocator.localVarIntervals![0] = interval;
            allocator.localVarIntervals[1] = new Interval(TYP_FLOAT, SRBM_F1)
            {
                isLocalVar = true,
                varNum = 1,
            };
            SetOps.AddElemD(compiler, ResolutionCandidates(allocator), 0);
            SetOps.AddElemD(compiler, ExceptVars(allocator), 0);
            SetOps.AddElemD(compiler, source.bbLiveOut, 0);
            SetOps.AddElemD(compiler, source.bbLiveOut, 1);
            SetOps.AddElemD(compiler, split.bbLiveIn, 1);
            SetOps.AddElemD(compiler, join.bbLiveIn, 0);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 0, REG_F2);
            LinearScanTestSupport.SetOutVarRegForBB(compiler, allocator, (uint)source.bbNum, 1, REG_F1);
            allocator.setInVarRegForBB((uint)join.bbNum, 0, REG_F0);
            allocator.setInVarRegForBB((uint)split.bbNum, 1, REG_F1);

            HandleOutgoingCriticalEdges(allocator, source);

            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![0],
                Is.EqualTo(reloadAtJoin ? REG_F2 : REG_F0));
            Assert.That((regNumber)allocator.getOutVarToRegMap((uint)source.bbNum)![1], Is.EqualTo(REG_F1));
            Assert.That((regNumber)allocator.getInVarToRegMap((uint)join.bbNum)![0],
                Is.EqualTo(reloadAtJoin ? REG_STK : REG_F0));
            Assert.That(join.FirstNode is not null, Is.EqualTo(reloadAtJoin));
            if (reloadAtJoin)
            {
                var reload = join.FirstNode ?? throw new AssertionException("Missing EH reload.");
                Assert.That(reload.RegNum, Is.EqualTo(REG_F0));
                Assert.That((reload.Flags & GTF_SPILLED) != 0, Is.True);
                Assert.That(branch.Prev, Is.SameAs(operand));
            }
            else
            {
                Assert.That(branch.Prev?.Oper, Is.EqualTo(GT_COPY));
                Assert.That(branch.Prev?.RegNum, Is.EqualTo(REG_F0));
            }
        });
    }

    [Test]
    public static void CriticalEdgeWithOnlyEhVariablesReloadsAtJoinWithoutSplitting()
    {
        Assume.That(Configuration.TARGET_XARCH, "This fixture uses xarch register names.");
        LinearScanLocalCandidatesTests.WithCandidates(1, (compiler, allocator) =>
        {
            compiler.compRationalIRForm = true;
            compiler.fgPredsComputed = true;
            compiler.compHndBBtabCount = 1;
            TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
            var source = BasicBlock.New(compiler, BBJ_COND);
            var other = BasicBlock.New(compiler, BBJ_ALWAYS);
            var join = BasicBlock.New(compiler, BBJ_RETURN);
            source.Next = other;
            other.Next = join;
            compiler.fgFirstBB = source;
            compiler.fgLastBB = join;
            var joinEdge = compiler.fgAddRefPred(join, source);
            joinEdge.Likelihood = 0.5;
            var otherEdge = compiler.fgAddRefPred(other, source);
            otherEdge.Likelihood = 0.5;
            source.SetCond(joinEdge, otherEdge);
            other.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(join, other));
            other.TargetEdge.Likelihood = 1;
            var operand = new GenTreeLclVar(TYP_INT, 0) { RegNum = REG_X64_RCX };
            source.InsertAtEnd(operand);
            source.InsertAtEnd(new GenTreeUnOp(GT_JTRUE, TYP_VOID, operand));

            Setup(compiler, allocator);
            var interval = MapInterval(compiler, allocator, 0);
            interval.isWriteThru = true;
            interval.isSpilled = true;
            SetOps.AddElemD(compiler, ResolutionCandidates(allocator), 0);
            SetOps.AddElemD(compiler, SplitOrSpilled(allocator)!, 0);
            SetOps.AddElemD(compiler, ExceptVars(allocator), 0);
            SetOps.AddElemD(compiler, source.bbLiveOut, 0);
            SetOps.AddElemD(compiler, join.bbLiveIn, 0);
            allocator.setInVarRegForBB((uint)join.bbNum, 0, REG_X64_RCX);
            HasCriticalEdges(allocator) = true;
            BlockInfo(allocator)![source.bbNum].hasCriticalOutEdge = true;
            var originalMaximum = compiler.fgBBNumMax;

            ResolveEdges(allocator);

            Assert.That(compiler.fgBBNumMax, Is.EqualTo(originalMaximum));
            Assert.That(join.FirstNode!.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That((join.FirstNode.Flags & GTF_SPILLED) != 0, Is.True);
            Assert.That(join.FirstNode.RegNum, Is.EqualTo(REG_X64_RCX));
            Assert.That((regNumber)allocator.getInVarToRegMap((uint)join.bbNum)![0], Is.EqualTo(REG_X64_STK));
        });
    }

    [Test]
    public static void DisabledLocalAllocationRejectsResolutionBeforeChangingMaps()
    {
        WithEdge(1, (compiler, allocator, source, target, _) =>
        {
            EnregisterLocals(allocator) = false;
            var originalMaximum = compiler.fgBBNumMax;
            var exception = Assert.Throws<FatalJitException>(() => ResolveEdges(allocator));
            Assert.That(exception!.ErrorCode, Is.EqualTo(FatalJitErrorCode.LSRAEdgeResolutionRequiresAllocatedLocalMapsAndBlockSequence));
            if (Configuration.DETAILED_FATAL_ERROR_MESSAGES)
            {
                Assert.That(exception.Message, Does.Contain("requires allocated local maps"));
            }
            Assert.That(compiler.fgBBNumMax, Is.EqualTo(originalMaximum));
            Assert.That(SetOps.IsEmpty(compiler, ResolutionCandidates(allocator)), Is.True);
        });
    }

    [TestCase(0x1, TYP_INT, SRBM_X64_RAX | SRBM_X64_RBX, SRBM_X64_RBX)]
    [TestCase(0x1, TYP_INT, SRBM_X64_RAX, SRBM_X64_RAX)]
    [TestCase(0x2, TYP_INT, SRBM_X64_RAX | SRBM_X64_RBX, SRBM_X64_RAX)]
    [TestCase(0x2, TYP_FLOAT, SRBM_X64_XMM0 | SRBM_X64_XMM6, SRBM_X64_XMM0)]
    [TestCase(0x3, TYP_INT, SRBM_X64_RAX | SRBM_X64_RBX, SRBM_X64_RAX | SRBM_X64_RBX)]
    [TestCase(0x2000, TYP_FLOAT, SRBM_X64_XMM0 | SRBM_X64_XMM16, SRBM_X64_XMM16)]
    [TestCase(0x2000, TYP_INT, SRBM_X64_RAX | SRBM_X64_RBX, SRBM_X64_RAX | SRBM_X64_RBX)]
    [TestCase(0x4000, TYP_INT, SRBM_X64_RAX | SRBM_X64_R16, SRBM_X64_R16)]
    [TestCase(0x4000, TYP_FLOAT, SRBM_X64_XMM0 | SRBM_X64_XMM6, SRBM_X64_XMM0 | SRBM_X64_XMM6)]
    public static void NullResolutionStressUsesOneCandidateWithoutFixedRegister(
        int stressMask, var_types type, regMask candidates, regMask expected)
    {
        Assume.That(TestConfiguration.IsDebug, "This test validates Debug-only register-allocation stress.");
        WithEdge(1, (_, allocator, _, _, _) =>
        {
            TestConfiguration.SetLinearScanStressMask(allocator, stressMask);
            var expectedMask = Configuration.UNIX_AMD64_ABI && stressMask == 2 && type == TYP_FLOAT
                ? candidates : expected;
            Assert.That(StressLimit(allocator, null, type, candidates), Is.EqualTo(expectedMask));
        });
    }

    [TestCase(1u, false, SRBM_X64_RAX)]
    [TestCase(2u, false, SRBM_X64_RAX | SRBM_X64_RBX)]
    [TestCase(1u, true, SRBM_X64_RAX | SRBM_X64_RBX)]
    public static void NonnullStressStillRespectsMinimumCandidatesAndFixedRegister(
        uint minimumCount, bool fixedReference, regMask expected)
    {
        Assume.That(TestConfiguration.IsDebug, "This test validates Debug-only register-allocation stress.");
        WithEdge(1, (_, allocator, _, _, _) =>
        {
            TestConfiguration.SetLinearScanStressMask(allocator, 0x2);
            var reference = new RefPosition(1, 2, null, RefType.RefTypeUse)
            {
                registerAssignment = SRBM_X64_RBX,
                isFixedRegRef = fixedReference,
                minRegCandidateCount = minimumCount,
            };
            Assert.That(StressLimit(allocator, reference, TYP_INT, SRBM_X64_RAX | SRBM_X64_RBX),
                Is.EqualTo(expected));
        });
    }

    [TestCase(0x1, REG_X64_RBX)]
    [TestCase(0x2, REG_X64_RAX)]
    [TestCase(0x3, REG_X64_NA)]
    public static void ScratchSelectionUsesNullableStressContract(int stressMask, regNumber expected)
    {
        Assume.That(TestConfiguration.IsDebug, "This test validates Debug-only register-allocation stress.");
        WithEdge(1, (compiler, allocator, source, target, _) =>
        {
            TestConfiguration.SetLinearScanStressMask(allocator, stressMask);
            AvailableIntegerRegisters(allocator) = SRBM_X64_RAX | SRBM_X64_RBX;
            var scratch = TempReg(allocator, source, target, TYP_INT,
                SetOps.MakeEmpty(compiler), RBM_NONE);
            Assert.That(scratch, Is.EqualTo(expected));
        });
    }

    private static void WithEdge(int localCount,
        Action<Compiler, LinearScan, BasicBlock, BasicBlock, BasicBlock> action)
    {
        Assume.That(Configuration.TARGET_XARCH, "These edge fixtures use xarch registers.");
        LinearScanLocalCandidatesTests.WithCandidates(localCount, (compiler, allocator) =>
        {
            compiler.compRationalIRForm = true;
            compiler.fgPredsComputed = true;
            TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
            var source = BasicBlock.New(compiler, BBJ_ALWAYS);
            var other = BasicBlock.New(compiler, BBJ_ALWAYS);
            var target = BasicBlock.New(compiler, BBJ_RETURN);
            source.Next = other;
            other.Next = target;
            compiler.fgFirstBB = source;
            compiler.fgLastBB = target;
            source.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(target, source));
            other.SetKindAndTargetEdge(BBJ_ALWAYS, compiler.fgAddRefPred(target, other));
            Setup(compiler, allocator);
            action(compiler, allocator, source, target, other);
        });
    }

    private static void Setup(Compiler compiler, LinearScan allocator)
    {
        compiler.lvaTrackedFixed = true;
        compiler.fgLocalVarLivenessDone = true;
        compiler.fgNodeThreading = NodeThreading.LIR;
        compiler.srbmIntCalleeTrash = SRBM_INT_CALLEE_TRASH_INIT;
        compiler.srbmFltCalleeTrash = SRBM_FLT_CALLEE_TRASH_INIT;
        compiler.codeGen!.RegSet.rsClearRegsModified();
        foreach (ref var local in compiler.lvaTable.AsSpan())
        {
            local.RegNum = REG_X64_STK;
            local.lvLRACandidate = true;
        }
        EnregisterLocals(allocator) = true;
        BlockSequencingDone(allocator) = true;
        MaxBlockBeforeResolution(allocator) = (uint)compiler.fgBBNumMax;
        BlockInfo(allocator) = new LsraBlockInfo[compiler.fgBBNumMax + 1];
        TestConfiguration.InitializeLsraStatistics(allocator, BlockInfo(allocator)!.Length);
        ResolutionCandidates(allocator) = SetOps.MakeEmpty(compiler);
        SplitOrSpilled(allocator) = SetOps.MakeEmpty(compiler);
        ExceptVars(allocator) = SetOps.MakeEmpty(compiler);
        allocator.localVarIntervals = new Interval?[compiler.lvaTrackedCount];
        allocator.initVarRegMaps();
    }

    private static Interval MapInterval(Compiler compiler, LinearScan allocator, int index,
        var_types type = TYP_INT)
    {
        var interval = new Interval(type, SRBM_X64_RCX | SRBM_X64_RDX)
        {
            isLocalVar = true,
            varNum = (uint)index,
        };
        allocator.localVarIntervals![index] = interval;
        return interval;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "resolveEdge")]
    private static extern void ResolveEdge(LinearScan allocator, BasicBlock from, BasicBlock? to,
        LinearScan.ResolveType type, nint[] liveSet, regMaskTP consumedRegs);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "resolveEdges")]
    private static extern void ResolveEdges(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "handleOutgoingCriticalEdges")]
    private static extern void HandleOutgoingCriticalEdges(LinearScan allocator, BasicBlock block);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "stressLimitRegs")]
    private static extern regMask StressLimit(
        LinearScan allocator, RefPosition? reference, var_types type, regMask candidates);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "getTempRegForResolution")]
    private static extern regNumber TempReg(LinearScan allocator, BasicBlock from, BasicBlock? to,
        var_types type, nint[] sharedCriticalLiveSet, regMaskTP consumedRegisters);

[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_enregisterLocalVars")]
    private static extern ref bool EnregisterLocals(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_blockSequencingDone")]
    private static extern ref bool BlockSequencingDone(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bbNumMaxBeforeResolution")]
    private static extern ref uint MaxBlockBeforeResolution(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_blockInfo")]
    private static extern ref LsraBlockInfo[]? BlockInfo(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_hasCriticalEdges")]
    private static extern ref bool HasCriticalEdges(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_resolutionCandidateVars")]
    private static extern ref nint[] ResolutionCandidates(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_splitOrSpilledVars")]
    private static extern ref nint[]? SplitOrSpilled(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_exceptVars")]
    private static extern ref nint[] ExceptVars(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_availableIntRegs")]
    private static extern ref regMask AvailableIntegerRegisters(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_availableFloatRegs")]
    private static extern ref regMask AvailableFloatingRegisters(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetResolveTypeName")]
    private static extern string ResolveTypeName(LinearScan? _, LinearScan.ResolveType resolveType);
}
