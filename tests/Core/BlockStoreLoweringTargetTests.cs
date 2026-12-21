// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT).
// See License.md in the repository root for more information.

using System;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class BlockStoreLoweringTargetTests
{
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(4)]
    [TestCase(8)]
    [TestCase(16)]
    public static void WasmZeroInitializationContainsTheFillValue(int size)
    {
        Assume.That(Configuration.TARGET_WASM, "This test requires the Wasm target.");

        WithCompiler(compiler => {
            var destination = compiler.gtNewLclvNode(TYP_BYREF, 0);
            var fill = compiler.gtNewIconNode(TYP_INT, 0);
            var initialization = new GenTreeUnOp(GT_INIT_VAL, TYP_INT, fill);
            var store = new GenTreeBlk(TYP_STRUCT, destination, initialization, new ClassLayout(size));
            var block = NewBlock(destination, fill, initialization, store);
            compiler.compCurBB = block;
            compiler.fgNodeThreading = NodeThreading.LIR;
            var lowering = new Lowering(compiler, new LinearScan(compiler));
            LoweringBlock(lowering) = block;

            LowerInitBlockStore(lowering, store);

            Assert.That(store._kind, Is.EqualTo(GenTreeBlk.BlkOpKindNativeOpcode));
            Assert.That(initialization.IsContained, Is.True);
            Assert.That(fill.IsContained, Is.True);
        });
    }

    [Test]
    public static void RelocatableOffsetIsNotContainedInBlockStoreAddress()
    {
        Assume.That(Configuration.TARGET_ARM || Configuration.TARGET_ARM64 ||
            Configuration.TARGET_RISCV64 || Configuration.TARGET_LOONGARCH64);

        WithCompiler(compiler => {
            compiler.opts.compReloc = true;
            var baseAddress = compiler.gtNewLclvNode(TYP_BYREF, 0);
            var offsetNode = compiler.gtNewIconHandleNode((nint)4, GTF_ICON_OBJ_HDL);
            var address = new GenTreeOp(GT_ADD, TYP_BYREF, baseAddress, offsetNode);
            address._vnPair.SetBoth(123);
            var data = compiler.gtNewIconNode(TYP_INT, 0);
            var store = new GenTreeBlk(TYP_STRUCT, address, data, new ClassLayout(16)) {
                _kind = GenTreeBlk.BlkOpKindUnroll,
            };
            var block = NewBlock(baseAddress, offsetNode, address, data, store);
            compiler.compCurBB = block;
            compiler.fgNodeThreading = NodeThreading.LIR;
            var lowering = new Lowering(compiler, new LinearScan(compiler));
            LoweringBlock(lowering) = block;

            ContainBlockStoreAddress(lowering, store, 16, address, null);

            Assert.That(store.Addr, Is.SameAs(address));
            Assert.That(address.AsOp().Op2, Is.SameAs(offsetNode));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(block.CheckLir(compiler, checkUnusedValues: true), Is.True);
            }
        });
    }

    [Test]
    public static void UnaddressableLocalFieldBlockSourceUsesNonFaultingAddressLoads()
    {
        WithCompiler(compiler => {
            const int sourceOffset = 65_528;
            const int blockSize = 16;
            var blockLayoutBuilder = new ClassLayoutBuilder(compiler, blockSize);
            blockLayoutBuilder.SetGCPtrType(0, TYP_REF);
            var blockLayout = ClassLayout.Create(compiler, blockLayoutBuilder);
            var localLayoutBuilder = new ClassLayoutBuilder(compiler, sourceOffset + blockSize);
            localLayoutBuilder.SetGCPtrType(sourceOffset / TARGET_POINTER_SIZE, TYP_REF);
            var localLayout = ClassLayout.Create(compiler, localLayoutBuilder);
            compiler.lvaCount = 3;
            compiler.lvaSetStruct(2, localLayout, unsafeValueClsCheck: false);

            var lastByte = checked(sourceOffset + (int)blockLayout.Size - 1);
            Assert.That(compiler.IsValidLclAddr(2, lastByte), Is.False);

            var destination = compiler.gtNewLclvNode(TYP_BYREF, 0);
            var source = compiler.gtNewLclFldNode(TYP_STRUCT, 2, checked((ushort)sourceOffset), blockLayout);
            source.IsContained = true;
            var store = new GenTreeBlk(TYP_STRUCT, destination, source, blockLayout) {
                Flags = GTF_ASG,
            };
            var block = NewBlock(destination, source, store);
            compiler.compCurBB = block;
            compiler.fgNodeThreading = NodeThreading.LIR;
            var lowering = new Lowering(compiler, new LinearScan(compiler));
            LoweringBlock(lowering) = block;

            _ = LowerNode(lowering, store);

            var addressStoreFound = false;
            var nonFaultingReferenceLoadFound = false;
            var referenceLoadUsesAddressTemp = false;
            for (var node = block.FirstNode; node is not null; node = node.Next)
            {
                if ((node.Oper is GT_STORE_LCL_VAR) &&
                    (node.AsLclVarCommon().Data.Oper is GT_LCL_ADDR))
                {
                    addressStoreFound = true;
                }

                if ((node.Oper is GT_IND) && (node.Type is TYP_REF))
                {
                    nonFaultingReferenceLoadFound |= (node.Flags & GTF_IND_NONFAULTING) is not 0;
                    referenceLoadUsesAddressTemp |= node.AsIndir().Addr.Oper is GT_LCL_VAR;
                }
            }

            Assert.That(addressStoreFound, Is.True);
            Assert.That(nonFaultingReferenceLoadFound, Is.True);
            Assert.That(referenceLoadUsesAddressTemp, Is.True);
            if (TestConfiguration.IsDebug)
            {
                Assert.That(block.CheckLir(compiler, checkUnusedValues: true), Is.True);
            }
        });
    }

    [Test]
    public static void WasmGcBlockStoreUsesLongAccessForAnEightByteNonGcRun()
    {
        Assume.That(Configuration.TARGET_WASM, "This test requires the Wasm target.");

        WithCompiler(compiler => {
            var layoutBuilder = new ClassLayoutBuilder(compiler, (uint)(TARGET_POINTER_SIZE + 8));
            layoutBuilder.SetGCPtrType(0, TYP_REF);
            var layout = ClassLayout.Create(compiler, layoutBuilder);
            compiler.lvaTable[1].Type = TYP_STRUCT;
            compiler.lvaSetStruct(1, layout, unsafeValueClsCheck: false);

            var destination = compiler.gtNewLclvNode(TYP_BYREF, 0);
            var source = compiler.gtNewLclvNode(TYP_STRUCT, 1);
            var store = new GenTreeBlk(TYP_STRUCT, destination, source, layout) {
                Flags = GTF_ASG,
            };
            var block = NewBlock(destination, source, store);
            compiler.compCurBB = block;
            compiler.fgNodeThreading = NodeThreading.LIR;
            var lowering = new Lowering(compiler, new LinearScan(compiler));
            LoweringBlock(lowering) = block;

            Assert.That(TryDecomposeBlockStoreAsIndirs(lowering, store), Is.True);
            var longStore = block.FirstNode;
            while ((longStore is not null) &&
                ((longStore.Oper is not GT_STOREIND) || (longStore.AsStoreInd().Data.Type is not TYP_LONG)))
            {
                longStore = longStore.Next;
            }

            Assert.That(longStore, Is.Not.Null);
            Assert.That(longStore!.Flags & GTF_IND_NONFAULTING, Is.Not.Zero);
            Assert.That(longStore.HasOrderingSideEffect, Is.True);
        });
    }

    private static BasicBlock NewBlock(params ReadOnlySpan<GenTree> nodes)
    {
        var block = new BasicBlock(null, null);
        block.MakeLir(null, null);
        foreach (var node in nodes)
        {
            block.InsertAtEnd(node);
        }

        return block;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_block")]
    private static extern ref BasicBlock? LoweringBlock(Lowering lowering);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerNode")]
    private static extern GenTree? LowerNode(Lowering lowering, GenTree node);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerInitBlockStore")]
    private static extern void LowerInitBlockStore(Lowering lowering, GenTreeBlk block);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ContainBlockStoreAddress")]
    private static extern void ContainBlockStoreAddress(
        Lowering lowering, GenTreeBlk block, uint size, GenTree address, GenTree? addressParent);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryDecomposeBlockStoreAsIndirs")]
    private static extern bool TryDecomposeBlockStoreAsIndirs(Lowering lowering, GenTreeBlk block);

    private static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.info.compRetBuffArg = BAD_VAR_NUM;
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        compiler.lvaTable = new LclVarDsc[4];
        compiler.lvaCount = 2;
        compiler.lvaTable[0].Type = TYP_BYREF;
        compiler.lvaTable[1].Type = TYP_BYREF;
        JitTls.Compiler = compiler;
        compiler.codeGen = new CodeGen(compiler);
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
