using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using RyuJitSharp.UnitTests;
using static RyuJitSharp.BBKinds;

namespace RyuJitSharp.Target.UnitTests;

internal static unsafe class WasmIntervalAccessorTests
{
    [Test]
    public static void IntervalAccessorsExposeBoundaryAndKindMetadata()
    {
        Assume.That(Configuration.TARGET_WASM);

        var block = new WasmInterval(2, 8, WasmInterval.Kind.Block);
        var loop = new WasmInterval(3, 7, WasmInterval.Kind.Loop);
        var tryInterval = new WasmInterval(4, 6, WasmInterval.Kind.Try);

        Assert.That(block.Start(), Is.EqualTo(2u));
        Assert.That(block.End(), Is.EqualTo(8u));
        Assert.That(block.ChainEnd(), Is.EqualTo(8u));
        Assert.That(block.IsBlock(), Is.True);
        Assert.That(block.IsLoop(), Is.False);
        Assert.That(block.IsTry(), Is.False);
        Assert.That(block.IsExnRefWrapper(), Is.False);

        Assert.That(loop.IsLoop(), Is.True);
        Assert.That(tryInterval.IsTry(), Is.True);
    }

    [Test]
    public static void IfFormsAndElseFallthroughRespectControlBoundaryInstructions()
    {
        Assume.That(Configuration.TARGET_WASM);

        var ifInterval = new WasmInterval(0, 6, WasmInterval.Kind.Block);
        ifInterval.SetIf();
        Assert.That(ifInterval.IsIf(), Is.True);
        Assert.That(ifInterval.IsIfElse(), Is.False);
        Assert.That(ifInterval.KindString(), Is.EqualTo("If"));

        var ifElseInterval = new WasmInterval(0, 6, WasmInterval.Kind.Block);
        ifElseInterval.SetIfElse(4);
        Assert.That(ifElseInterval.IsIf(), Is.True);
        Assert.That(ifElseInterval.IsIfElse(), Is.True);
        Assert.That(ifElseInterval.ElseIndex(), Is.EqualTo(4u));
        Assert.That(ifElseInterval.KindString(), Is.EqualTo("IfElse"));

        var activeIntervals = new ArrayStack<WasmInterval>();
        activeIntervals.Push(ifElseInterval);
        Assert.That(WasmInterval.CanFallThroughElse(activeIntervals, 4, 6), Is.True);

        activeIntervals.Push(new WasmInterval(3, 4, WasmInterval.Kind.Try));
        Assert.That(WasmInterval.CanFallThroughElse(activeIntervals, 4, 6), Is.False);
    }

    [Test]
    public static void IfInnerMarksTheSubsumedBlockInterval()
    {
        Assume.That(Configuration.TARGET_WASM);

        var interval = new WasmInterval(0, 4, WasmInterval.Kind.Block);
        interval.SetIfInner();

        Assert.That(interval.IsIf(), Is.False);
        Assert.That(interval.IsIfInner(), Is.True);
        Assert.That(interval.KindString(), Is.EqualTo("IfInner"));
    }

    [Test]
    public static void ExceptionWrapperFactoryCreatesABlockInterval()
    {
        Assume.That(Configuration.TARGET_WASM);

        var start = new BasicBlock(null, null) { bbPreorderNum = 3 };
        var end = new BasicBlock(null, null) { bbPreorderNum = 9 };
        var wrapper = WasmInterval.NewExnRefWrapper(start, end);

        Assert.That(wrapper.Start(), Is.EqualTo(3u));
        Assert.That(wrapper.End(), Is.EqualTo(9u));
        Assert.That(wrapper.IsBlock(), Is.True);
        Assert.That(wrapper.IsExnRefWrapper(), Is.True);
    }

    [Test]
    public static void ChainedIntervalsPropagateTheFarthestEndAndCompress()
    {
        Assume.That(Configuration.TARGET_WASM);

        var first = new WasmInterval(3, 5, WasmInterval.Kind.Block);
        var second = new WasmInterval(4, 8, WasmInterval.Kind.Loop);
        var root = new WasmInterval(1, 12, WasmInterval.Kind.Try);

        first.SetChain(second);
        second.SetChain(root);

        Assert.That(root.ChainEnd(), Is.EqualTo(12u));
        Assert.That(first.FetchAndUpdateChain(), Is.SameAs(root));
        Assert.That(first.Chain(), Is.SameAs(root));
    }

    [TestCase(BBJ_ALWAYS)]
    [TestCase(BBJ_CALLFINALLYRET)]
    public static void JumpElisionPreservesWasmIntervalBoundaries(BBKinds kind)
    {
        Assume.That(Configuration.TARGET_WASM);

        WithCompiler(compiler => {
            var jump = NewBlock(compiler, kind);
            var target = NewBlock(compiler, BBJ_RETURN);
            var otherTarget = NewBlock(compiler, BBJ_RETURN);
            jump.bbPreorderNum = 0;
            target.bbPreorderNum = 1;
            otherTarget.bbPreorderNum = 2;
            jump.Next = target;
            compiler.fgFirstBB = jump;
            compiler.fgLastBB = target;
            jump.TargetEdge = compiler.fgAddRefPred(target, jump);
            var intervals = new List<WasmInterval> {
                WasmInterval.NewBlock(jump, target)
            };
            compiler.fgWasmIntervals = intervals;

            Assert.That(jump.CanRemoveJumpToTarget(target, compiler), Is.True);

            intervals[0] = WasmInterval.NewLoop(jump, target);
            Assert.That(jump.CanRemoveJumpToTarget(target, compiler), Is.True);

            intervals[0] = WasmInterval.NewTry(jump, target);
            Assert.That(jump.CanRemoveJumpToTarget(target, compiler), Is.False);

            intervals[0] = WasmInterval.NewExnRefWrapper(jump, target);
            Assert.That(jump.CanRemoveJumpToTarget(target, compiler), Is.False);

            intervals[0] = WasmInterval.NewTry(jump, otherTarget);
            Assert.That(jump.CanRemoveJumpToTarget(target, compiler), Is.True);
        });
    }

    private static BasicBlock NewBlock(Compiler compiler, BBKinds kind)
    {
        var block = BasicBlock.New(compiler, kind);
        block.bbRefs = 0;
        return block;
    }

    private static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.fgPredsComputed = true;
        compiler.fgWasmIntervals = [];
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
