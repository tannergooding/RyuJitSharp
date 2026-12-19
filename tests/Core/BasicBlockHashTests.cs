// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.BasicBlockFlags;
using static RyuJitSharp.BBKinds;

namespace RyuJitSharp.UnitTests;

internal static class BasicBlockHashTests
{
    [TestCase(BBF_SPLIT_LOST)]
    [TestCase(BBF_SPLIT_GAINED)]
    public static void SplitFlagsExcludeFlagsForbiddenBeforeSplitting(BasicBlockFlags splitFlags)
    {
        Assert.That(BBF_SPLIT_NONEXIST & splitFlags, Is.EqualTo((BasicBlockFlags)0));
    }

    [Test]
    public static void SplitGainedDoesNotPreserveDontRemove()
    {
        Assert.That(BBF_SPLIT_GAINED & BBF_DONT_REMOVE, Is.EqualTo((BasicBlockFlags)0));
    }

    [TestCase(BBJ_EHFINALLYRET, false)]
    [TestCase(BBJ_EHFAULTRET, false)]
    [TestCase(BBJ_EHFILTERRET, true)]
    [TestCase(BBJ_COND, true)]
    [TestCase(BBJ_SWITCH, true)]
    [TestCase(BBJ_RETURN, true)]
    [TestCase(BBJ_ALWAYS, false)]
    public static void HasTerminatorMatchesBlockKindsWithExplicitTerminators(BBKinds kind, bool expected)
    {
        var block = new BasicBlock(null, null);
        JumpKind(block) = kind;

        Assert.That(block.HasTerminator, Is.EqualTo(expected));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(42)]
    public static void HashCodeUsesStableBlockId(int blockId)
    {
        var block = new BasicBlock(null, null) {
            bbID = blockId
        };

        Assert.That(block.GetHashCode(), Is.EqualTo(blockId));
    }

    [Test]
    public static void DebugOnlyBlockHelpersRejectReleaseCalls()
    {
        if (TestConfiguration.IsDebug)
        {
            return;
        }

        var block = new BasicBlock(null, null);
        var node = new GenTree(genTreeOps.GT_NOP, var_types.TYP_VOID);

        _ = Assert.Throws<System.InvalidOperationException>(() => block.Contains(node));
        Assert.DoesNotThrow(() => block.dspBlockILRange());
        _ = Assert.Throws<System.InvalidOperationException>(() => _ = Globals.ShuffleHelper(1, null));
        _ = Assert.Throws<System.InvalidOperationException>(() => _ = Globals.SsaStressHashHelper());
    }

    [Test]
    public static void EqualityUsesReferenceIdentity()
    {
        var block = new BasicBlock(null, null) {
            bbID = 1
        };
        var other = new BasicBlock(null, null) {
            bbID = 1
        };

        Assert.That(block.Equals(block), Is.True);
        Assert.That(block.Equals(other), Is.False);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_kind")]
    private static extern ref BBKinds JumpKind(BasicBlock block);
}
