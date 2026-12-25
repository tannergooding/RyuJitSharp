// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT).
// See License.md in the repository root.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NUnit.Framework;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.SpecialCodeKind;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.instruction;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class WasmEmitterOutputTests
{
    [SetUp]
    public static void RequireWasmTarget()
    {
        Assume.That(Configuration.TARGET_WASM, "This fixture requires the Wasm target.");
    }

    [TestCase(CorInfoReloc.WASM_FUNCTION_INDEX_LEB)]
    [TestCase(CorInfoReloc.WASM_TABLE_INDEX_SLEB)]
    public static void FuncletRelocationPreservesCallbackWrittenAddend(CorInfoReloc relocationType)
    {
        WithEmitter((compiler, emitter) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.recordRelocation = &RecordRelocation;
            var callbacks = new CallbackContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            };

            compiler.info.compMatchedVM = true;
            emitter.emitCmpHandle = &callbacks.JitInfo;

            var buffer = stackalloc byte[16];
            new Span<byte>(buffer, 16).Fill(0xA5);
            emitter.writeableOffset = 8;
            emitter.emitCodeBlock = buffer;

            var descriptor = TestEmitter.Constant(7);
            var destination = buffer + 2;
            var size = EmitOutputConstantFunclet(emitter, destination, descriptor, relocationType);

            Assert.That(size, Is.EqualTo((nuint)5));
            Assert.That(callbacks.Relocations, Is.EqualTo(1));
            Assert.That((nuint)callbacks.Location, Is.EqualTo((nuint)destination));
            Assert.That((nuint)callbacks.WritableLocation, Is.EqualTo((nuint)(buffer + 10)));
            Assert.That((nuint)callbacks.Target, Is.EqualTo((nuint)buffer));
            Assert.That(callbacks.RelocationType, Is.EqualTo(relocationType));
            Assert.That(callbacks.AdditionalDelta, Is.EqualTo(7));
            Assert.That(new ReadOnlySpan<byte>(buffer + 10, 5).ToArray(),
                Is.EqualTo(new byte[] { 0x87, 0x80, 0x80, 0x80, 0x00 }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void FrameIdentityInstructionRecordsRuntimeSpecificRelocationTarget(bool nativeAot)
    {
        WithEmitter((compiler, emitter) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.recordRelocation = &RecordRelocation;
            var callbacks = new CallbackContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            };

            var method = (CORINFO_METHOD_STRUCT_*)0x1234;
            compiler.info.compMethodHnd = method;
            ConfigureAddressModel(compiler, nativeAot);
            compiler.info.compMatchedVM = true;
            emitter.emitCmpHandle = &callbacks.JitInfo;

            var buffer = stackalloc byte[16];
            new Span<byte>(buffer, 16).Fill(0xA5);
            emitter.writeableOffset = 8;
            emitter.emitCodeBlock = buffer;

            var descriptor = TestEmitter.Constant((nint)method);
            descriptor.idIns(INS_i32_const_frameidentity);
            descriptor.idInsFmt(Emitter.insFormat.IF_WASM_FRAMEIDENTITY);
            descriptor.idSetIsCnsReloc();
            var destination = buffer + 2;
            var next = destination;
            _ = EmitOutputInstrWasm(emitter, new insGroup(), descriptor, &next);

            Assert.That((nuint)next, Is.EqualTo((nuint)(destination + 6)));
            Assert.That(buffer[10], Is.EqualTo((byte)0x41));
            Assert.That(callbacks.Relocations, Is.EqualTo(1));
            Assert.That((nuint)callbacks.Location, Is.EqualTo((nuint)(destination + 1)));
            Assert.That((nuint)callbacks.WritableLocation, Is.EqualTo((nuint)(buffer + 11)));
            Assert.That((nuint)callbacks.Target, Is.EqualTo(nativeAot ? (nuint)buffer : (nuint)method));
            Assert.That(callbacks.RelocationType, Is.EqualTo(CorInfoReloc.WASM_METHOD_FRAME_IDENTITY_SLEB));
            Assert.That(callbacks.AdditionalDelta, Is.Zero);
            Assert.That(new ReadOnlySpan<byte>(buffer + 11, 5).ToArray(),
                Is.EqualTo(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x00 }));
        });
    }

    [Test]
    public static void DeferredCallRecordsFrameIdentitySignatureAndFunctionIndexInOrder()
    {
        WithEmitter((compiler, emitter) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.recordRelocation = &RecordDeferredCallRelocation;
            var callbacks = new DeferredCallCallbackContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            };

            ConfigureAddressModel(compiler, nativeAot: false);
            compiler.info.compMatchedVM = true;
            compiler.info.compCompHnd = &callbacks.JitInfo;
            emitter.emitCmpHandle = &callbacks.JitInfo;

            var buffer = stackalloc byte[32];
            new Span<byte>(buffer, 32).Fill(0xA5);
            emitter.writeableOffset = 8;
            emitter.emitCodeBlock = buffer;

            const nint frameIdentity = 0x1234;
            const nint signature = 0x5678;
            var descriptor = TestEmitter.Constant(frameIdentity);
            descriptor.idIns(INS_deferred_call);
            descriptor.idInsFmt(Emitter.insFormat.IF_WASM_DEFERRED_CALL);
            descriptor.idSetIsCnsReloc();
            descriptor.idAddr().iiaWasmSignature = signature;
            var destination = buffer + 2;
            var next = destination;
            _ = EmitOutputInstrWasm(emitter, new insGroup(), descriptor, &next);
            var relocationCount = callbacks.Relocations;
            var overflow = callbacks.Overflow;
            var firstRelocationType = callbacks.FirstRelocationType;
            var secondRelocationType = callbacks.SecondRelocationType;
            var thirdRelocationType = callbacks.ThirdRelocationType;
            var firstTarget = unchecked((nuint)callbacks.FirstTarget);
            var secondTarget = unchecked((nuint)callbacks.SecondTarget);
            var thirdTarget = unchecked((nuint)callbacks.ThirdTarget);
            var emittedSize = unchecked((nuint)(next - destination));

            Assert.Multiple(() =>
            {
                Assert.That(relocationCount, Is.EqualTo(3));
                Assert.That(overflow, Is.Zero);
                Assert.That(firstRelocationType,
                    Is.EqualTo(CorInfoReloc.WASM_METHOD_FRAME_IDENTITY_SLEB));
                Assert.That(secondRelocationType, Is.EqualTo(CorInfoReloc.WASM_DEFERRED_CALL));
                Assert.That(thirdRelocationType, Is.EqualTo(CorInfoReloc.WASM_FUNCTION_INDEX_LEB));
                Assert.That(firstTarget, Is.EqualTo((nuint)frameIdentity));
                Assert.That(secondTarget, Is.EqualTo((nuint)signature));
                Assert.That(thirdTarget, Is.EqualTo((nuint)frameIdentity));
                Assert.That(emittedSize, Is.EqualTo((nuint)12));
            });
        });
    }

    [TestCase(INS_i8x16_relaxed_swizzle, 0x100)]
    [TestCase(INS_i32x4_relaxed_trunc_f32x4_s, 0x101)]
    [TestCase(INS_i32x4_relaxed_trunc_f32x4_u, 0x102)]
    [TestCase(INS_i32x4_relaxed_trunc_f64x2_s_zero, 0x103)]
    [TestCase(INS_i32x4_relaxed_trunc_f64x2_u_zero, 0x104)]
    [TestCase(INS_f32x4_relaxed_madd, 0x105)]
    [TestCase(INS_f32x4_relaxed_nmadd, 0x106)]
    [TestCase(INS_f64x2_relaxed_madd, 0x107)]
    [TestCase(INS_f64x2_relaxed_nmadd, 0x108)]
    [TestCase(INS_i8x16_relaxed_laneselect, 0x109)]
    [TestCase(INS_i16x8_relaxed_laneselect, 0x10A)]
    [TestCase(INS_i32x4_relaxed_laneselect, 0x10B)]
    [TestCase(INS_i64x2_relaxed_laneselect, 0x10C)]
    [TestCase(INS_f32x4_relaxed_min, 0x10D)]
    [TestCase(INS_f32x4_relaxed_max, 0x10E)]
    [TestCase(INS_f64x2_relaxed_min, 0x10F)]
    [TestCase(INS_f64x2_relaxed_max, 0x110)]
    [TestCase(INS_i16x8_relaxed_q15mulr_s, 0x111)]
    [TestCase(INS_i16x8_relaxed_dot_i8x16_i7x16_s, 0x112)]
    [TestCase(INS_i32x4_relaxed_dot_i8x16_i7x16_add_s, 0x113)]
    public static void RelaxedSimdInstructionsUseTheirPinnedPrefixedOpcodes(instruction ins, int opcode)
    {
        WithEmitter((compiler, emitter) =>
        {
            var buffer = stackalloc byte[4];
            new Span<byte>(buffer, 4).Fill(0xA5);
            emitter.writeableOffset = 0;
            emitter.emitCodeBlock = buffer;

            var descriptor = TestEmitter.Constant(0);
            descriptor.idIns(ins);
            descriptor.idInsFmt(Emitter.insFormat.IF_WASM_OPCODE);
            var next = buffer;
            _ = EmitOutputInstrWasm(emitter, new insGroup(), descriptor, &next);

            Assert.That((nuint)next, Is.EqualTo((nuint)(buffer + 3)));
            Assert.That(new ReadOnlySpan<byte>(buffer, 3).ToArray(),
                Is.EqualTo(new byte[] { 0xFD, unchecked((byte)((opcode & 0x7F) | 0x80)), unchecked((byte)(opcode >> 7)) }));
        });
    }

    [TestCase(true, INS_i32_const)]
    [TestCase(false, INS_global_get)]
    public static void ContainedHandleIndirectionUsesTheTargetAddressBase(
        bool nativeAot, instruction expectedBaseInstruction)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getWasmWellKnownGlobals = &GetWasmWellKnownGlobals;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.eeInfoInitialized = true;
            compiler.eeInfo.targetAbi = nativeAot
                ? CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI
                : CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI;
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);
            compiler.opts.compReloc = true;

            var address = compiler.gtNewIconHandleNode(0x1234, Globals.GTF_ICON_CLASS_HDL);
            address.IsContained = true;
            var indir = new GenTreeIndir(GT_IND, TYP_INT, address)
            {
                RegNum = regNumberExtensions.MakeWasmReg(1, WasmValueType.I32),
            };
            indir.Flags |= GTF_IND_NONFAULTING;

            GenCodeForIndir(codeGen, indir);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            if (Configuration.TARGET_64BIT && expectedBaseInstruction == INS_i32_const)
            {
                expectedBaseInstruction = INS_i64_const;
            }

            Assert.That(descriptors[0].idIns(), Is.EqualTo(expectedBaseInstruction));
            Assert.That(descriptors[1].idIns(), Is.EqualTo(INS_i32_load));
            Assert.That(descriptors[2].idIns(), Is.EqualTo(INS_local_tee));
        });
    }

    [Test]
    public static void NullCheckOfContainedZeroUsesAnUnconditionalThrow()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getWasmTypeSymbol = &GetWasmTypeSymbol;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.opts.compDbgCode = true;
            compiler.compFuncInfos =
            [
                new FuncInfoDsc
                {
                    funKind = FuncKind.FUNC_ROOT,
                    funStackPointerReg = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt),
                },
            ];
            compiler.compFuncInfoCount = 1;
            compiler.compCurrFuncIdx = 0;
            compiler.fgFuncletsCreated = true;

            var address = compiler.gtNewIconNode(TYP_BYREF, 0);
            address.IsContained = true;
            var nullCheck = new GenTreeIndir(GT_NULLCHECK, TYP_INT, address);

            GenCodeForNullCheckWasm(codeGen, nullCheck);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            var actual = new instruction[descriptors.Count];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[index].idIns();
            }

            Assert.That(actual, Does.Not.Contain(INS_if));
            Assert.That(actual, Does.Not.Contain(INS_end));
            Assert.That(actual, Does.Contain(INS_call));
        });
    }

    [Test]
    public static void BoundsCheckedIndexAddressNullChecksBeforeLoadingItsLength()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getWasmTypeSymbol = &GetWasmTypeSymbol;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.opts.compDbgCode = true;
            compiler.compFuncInfos =
            [
                new FuncInfoDsc
                {
                    funKind = FuncKind.FUNC_ROOT,
                    funStackPointerReg = regNumberExtensions.MakeWasmReg(0, WasmValueType.I32),
                },
            ];
            compiler.compFuncInfoCount = 1;
            compiler.compCurrFuncIdx = 0;
            compiler.fgFuncletsCreated = true;

            var array = compiler.gtNewIconNode(TYP_REF, 0);
            array.RegNum = regNumberExtensions.MakeWasmReg(1, WasmValueTypes.NativeInt);
            var index = compiler.gtNewIconNode(TYP_INT, 0);
            index.RegNum = regNumberExtensions.MakeWasmReg(2, WasmValueType.I32);
            var indexAddress = new GenTreeIndexAddr(
                array, index, TYP_INT, null, new ValueSize(4), 8, 16, true)
            {
                RegNum = regNumberExtensions.MakeWasmReg(3, WasmValueTypes.NativeInt),
            };

            GenCodeForIndexAddrWasm(codeGen, indexAddress);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            var nullCheckIndex = -1;
            var arrayLengthLoadIndex = -1;
            for (var indexInSequence = 0; indexInSequence < descriptors.Count; indexInSequence++)
            {
                var instruction = descriptors[indexInSequence].idIns();
                if ((nullCheckIndex < 0) && instruction ==
                    (Configuration.TARGET_64BIT ? INS_i64_eqz : INS_i32_eqz))
                {
                    nullCheckIndex = indexInSequence;
                }
                else if ((arrayLengthLoadIndex < 0) && (instruction is INS_i32_load))
                {
                    arrayLengthLoadIndex = indexInSequence;
                }
            }

            Assert.That(nullCheckIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(arrayLengthLoadIndex, Is.GreaterThan(nullCheckIndex));
        });
    }

    [Test]
    public static void BoundsCheckedIndexAddressRegistersNullAndRangeThrowHelpers()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compDbgCode = false;
            codeGen.IsFramePointerRequired = false;
            TestConfiguration.EnableSafeBasicBlockCreation(compiler);
            var source = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            compiler.fgFirstBB = source;
            compiler.fgLastBB = source;
            compiler.compCurBB = source;
            compiler.fgBBcount = 1;
            var array = compiler.gtNewIconNode(TYP_REF, 0);
            var index = compiler.gtNewIconNode(TYP_INT, 0);
            var indexAddress = new GenTreeIndexAddr(
                array, index, TYP_INT, null, new ValueSize(4), 8, 16, boundsCheck: true);
            var phase = new StackLevelSetter(compiler);

            SetThrowHelperBlocks(phase, indexAddress, source);

            Assert.That(compiler.fgGetExcptnTarget(SCK_NULL_CHECK, source).acdUsed, Is.True);
            Assert.That(compiler.fgGetExcptnTarget(SCK_RNGCHK_FAIL, source).acdUsed, Is.True);
        });
    }

    [Test]
    public static void WasmSelectNodeEmitsSelectInstruction()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var condition = compiler.gtNewIconNode(TYP_INT, 1);
            var trueValue = compiler.gtNewIconNode(TYP_INT, 7);
            var falseValue = compiler.gtNewIconNode(TYP_INT, 9);
            var select = new GenTreeConditional(GT_WASM_SELECT, TYP_INT, condition, trueValue, falseValue);
            var useEdges = new GenTree[3];
            var iterator = new GenTreeUseEdgesList(select).GetEnumerator();
            for (var index = 0; index < useEdges.Length; index++)
            {
                Assert.That(iterator.MoveNext(), Is.True);
                useEdges[index] = iterator.Current;
            }
            Assert.That(iterator.MoveNext(), Is.False);
            GenTree[] expectedUseEdges = [trueValue, falseValue, condition];
            Assert.That(useEdges, Is.EqualTo(expectedUseEdges));

            var method = typeof(CodeGen).GetMethod(
                "genCodeForTreeNodeWasm",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("Wasm node dispatch is unavailable.");

            _ = method.Invoke(codeGen, [select]);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            Assert.That(descriptors, Has.Count.EqualTo(1));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(INS_select));
        });
    }

    [TestCase(true, CorInfoReloc.WASM_MEMORY_ADDR_SLEB, CorInfoReloc.WASM_MEMORY_ADDR_LEB)]
    [TestCase(false, CorInfoReloc.WASM_MEMORY_ADDR_REL_SLEB, CorInfoReloc.WASM_MEMORY_ADDR_REL_LEB)]
    public static void MemoryAddressRelocationsFollowTheNativeAotAddressModel(
        bool nativeAot, CorInfoReloc expectedSigned, CorInfoReloc expectedUnsigned)
    {
        WithEmitter((compiler, emitter) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.recordRelocation = &RecordRelocation;
            var callbacks = new CallbackContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            };
            ConfigureAddressModel(compiler, nativeAot);
            compiler.info.compMatchedVM = true;
            compiler.info.compCompHnd = &callbacks.JitInfo;
            emitter.emitCmpHandle = &callbacks.JitInfo;

            var buffer = stackalloc byte[32];
            new Span<byte>(buffer, 32).Fill(0xA5);
            emitter.writeableOffset = 8;
            emitter.emitCodeBlock = buffer;

            AssertMemoryAddressRelocation(
                emitter,
                buffer,
                INS_i32_const_address,
                Emitter.insFormat.IF_WASM_MEMADDR);
            Assert.That(callbacks.RelocationType, Is.EqualTo(expectedSigned));

            AssertMemoryAddressRelocation(
                emitter,
                buffer,
                INS_i32_load,
                Emitter.insFormat.IF_WASM_MEMARG);
            Assert.That(callbacks.RelocationType, Is.EqualTo(expectedUnsigned));
        });
    }

    [Test]
    public static void HelperCellLoadUsesRelocatableMemoryAddress()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getHelperFtn = &GetRelocatableHelper;
            vtable.Base.getWasmTypeSymbol = &GetWasmTypeSymbol;
            vtable.Base.Base.getWasmWellKnownGlobals = &GetWasmWellKnownGlobals;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.info.compMatchedVM = true;
            ConfigureAddressModel(compiler, nativeAot: false);
            compiler.fgFuncletsCreated = true;
            compiler.compFuncInfos = [new FuncInfoDsc { funKind = FuncKind.FUNC_ROOT }];
            compiler.compFuncInfoCount = 1;

            codeGen.genEmitHelperCall(CorInfoHelpFunc.CORINFO_HELP_ASSIGN_REF, 0, Globals.EA_PTRSIZE);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            var actual = new instruction[descriptors.Count];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[index].idIns();
            }

            instruction[] expected =
            [
                INS_global_get,
                Configuration.TARGET_64BIT ? INS_i64_load : INS_i32_load,
                Configuration.TARGET_64BIT ? INS_i64_load : INS_i32_load,
                INS_call_indirect,
            ];
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(descriptors[1].idInsFmt(), Is.EqualTo(Emitter.insFormat.IF_WASM_MEMARG));
            Assert.That(descriptors[1].idIsCnsReloc(), Is.True);
            Assert.That(descriptors[2].idIsCnsReloc(), Is.False);
        });
    }

    [TestCase(true, CorInfoReloc.WASM_MEMORY_ADDR_SLEB)]
    [TestCase(false, CorInfoReloc.WASM_MEMORY_ADDR_REL_SLEB)]
    public static void DataOffsetRelocationsFollowTheNativeAotAddressModel(
        bool nativeAot, CorInfoReloc expectedRelocation)
    {
        WithEmitter((compiler, emitter) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.recordRelocation = &RecordRelocation;
            var callbacks = new CallbackContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            };
            ConfigureAddressModel(compiler, nativeAot);
            compiler.info.compMatchedVM = true;
            compiler.info.compCompHnd = &callbacks.JitInfo;
            emitter.emitCmpHandle = &callbacks.JitInfo;

            var data = stackalloc byte[64];
            var chunk = stackalloc AllocMemChunk[1];
            var offsets = stackalloc int[1];
            chunk[0] = new AllocMemChunk { size = 64, block = data };
            offsets[0] = 0;
            emitter.emitConsDsc.dsdOffs = 64;
            emitter.emitDataChunks = chunk;
            emitter.emitDataChunkOffsets = offsets;
            emitter.emitNumDataChunks = 1;

            var buffer = stackalloc byte[16];
            new Span<byte>(buffer, 16).Fill(0xA5);
            emitter.writeableOffset = 8;
            emitter.emitCodeBlock = buffer;

            var descriptor = TestEmitter.Constant(32);
            descriptor.idSetIsCnsReloc();
            descriptor.idIns(INS_i32_const_dataoffs);
            descriptor.idInsFmt(Emitter.insFormat.IF_WASM_DATAOFFS);
            var destination = buffer + 2;
            var next = destination;
            _ = EmitOutputInstrWasm(emitter, new insGroup(), descriptor, &next);

            Assert.That(callbacks.Relocations, Is.EqualTo(1));
            Assert.That(callbacks.RelocationType, Is.EqualTo(expectedRelocation));
            Assert.That((nuint)callbacks.Target, Is.EqualTo((nuint)(data + 32)));
        });
    }

    [TestCase(true, 1, INS_i32_const_address)]
    [TestCase(false, 3, INS_global_get)]
    public static void AddressConstantUsesAnImageBaseOnlyForReadyToRun(
        bool nativeAot, int expectedInstructionCount, instruction expectedFirstInstruction)
    {
        if (expectedFirstInstruction == INS_i32_const_address && Configuration.TARGET_64BIT)
        {
            expectedFirstInstruction = INS_i64_const_address;
        }

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getWasmWellKnownGlobals = &GetWasmWellKnownGlobals;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            ConfigureAddressModel(compiler, nativeAot);

            emitter.emitAddressConstant(0x1234);

            var descriptors = CurrentDescriptors(emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            Assert.That(descriptors, Has.Count.EqualTo(expectedInstructionCount));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(expectedFirstInstruction));
            if (!nativeAot)
            {
                Assert.That(descriptors[1].idIns(), Is.EqualTo(Configuration.TARGET_64BIT ? INS_i64_const_address : INS_i32_const_address));
                Assert.That(descriptors[2].idIns(), Is.EqualTo(Configuration.TARGET_64BIT ? INS_i64_add : INS_i32_add));
            }
        });
    }

    [TestCase(true, 1, INS_i32_const_dataoffs)]
    [TestCase(false, 3, INS_global_get)]
    public static void DataOffsetConstantUsesAnImageBaseOnlyForReadyToRun(
        bool nativeAot, int expectedInstructionCount, instruction expectedFirstInstruction)
    {
        if (expectedFirstInstruction == INS_i32_const_dataoffs && Configuration.TARGET_64BIT)
        {
            expectedFirstInstruction = INS_i64_const_dataoffs;
        }

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getWasmWellKnownGlobals = &GetWasmWellKnownGlobals;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            ConfigureAddressModel(compiler, nativeAot);

            emitter.emitDataOffsetConstant(32);

            var descriptors = CurrentDescriptors(emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            Assert.That(descriptors, Has.Count.EqualTo(expectedInstructionCount));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(expectedFirstInstruction));
            if (!nativeAot)
            {
                Assert.That(descriptors[1].idIns(), Is.EqualTo(Configuration.TARGET_64BIT ? INS_i64_const_dataoffs : INS_i32_const_dataoffs));
                Assert.That(descriptors[2].idIns(), Is.EqualTo(Configuration.TARGET_64BIT ? INS_i64_add : INS_i32_add));
            }
        });
    }

    [Test]
    public static void FloatingDiagnosticsUseInvariantCrtFormatting()
    {
        WithEmitter((_, emitter) =>
        {
            var previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

                AssertFloatingDiagnostic(emitter, 1.25, "1.250000");
                AssertFloatingDiagnostic(emitter, double.PositiveInfinity, "inf");
                AssertFloatingDiagnostic(emitter, double.NegativeInfinity, "-inf");

                var nan = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000000));
                AssertFloatingDiagnostic(emitter, nan, OperatingSystem.IsWindows() ? "-nan(ind)" : "-nan");
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        });
    }

    [Test]
    public static void FixedRegisterZeroingFailsExplicitlyOnWasm()
    {
        WithCodeGen((_, codeGen) =>
        {
            var failure = Assert.Throws<FatalJitException>(
                () => codeGen.instGen_Set_Reg_To_Zero(Globals.EA_PTRSIZE, Globals.REG_NA));

            Assert.That(
                failure?.ErrorCode,
                Is.EqualTo(FatalJitErrorCode.RegisterZeroingRequiresAFixedRegisterSet));
            Assert.That(
                failure?.Message,
                Is.EqualTo(
                    Configuration.DETAILED_FATAL_ERROR_MESSAGES
                        ? "Register zeroing requires a fixed register set."
                        : "RJS-0523"));
        });
    }

    [Test]
    public static void PrologZeroInitializationUsesMemoryFill()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            SetUseBlockInit(codeGen, true);
            compiler.compFuncInfos = [new FuncInfoDsc
            {
                funFramePointerReg = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt),
            }];
            compiler.compFuncInfoCount = 1;
            compiler.compCurrFuncIdx = 0;

            var group = codeGen.Emitter.emitCurIG ??
                throw new AssertionException("Missing current instruction group.");
            group.igFlags |= InsGroupFlags.Prolog;

            var descriptors = CurrentDescriptors(codeGen.Emitter) ??
                throw new AssertionException("Missing Wasm instruction descriptors.");
            var initialCount = descriptors.Count;
            var zeroed = false;
            codeGen.genZeroInitFrame(40, 8, Globals.REG_NA, ref zeroed);

            var pointerConst = Configuration.TARGET_64BIT ? INS_i64_const : INS_i32_const;
            var pointerAdd = Configuration.TARGET_64BIT ? INS_i64_add : INS_i32_add;
            var expected = new instruction[]
            {
                INS_local_get, pointerConst, pointerAdd, INS_i32_const, pointerConst, INS_memory_fill,
            };
            var actual = new instruction[descriptors.Count - initialCount];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[initialCount + index].idIns();
            }

            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(zeroed, Is.False);
        });
    }

    [Test]
    public static void PrologScalarZeroInitializationUsesMemargOffset()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            SetUseBlockInit(codeGen, true);
            compiler.compFuncInfos = [new FuncInfoDsc
            {
                funFramePointerReg = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt),
            }];
            compiler.compFuncInfoCount = 1;
            compiler.compCurrFuncIdx = 0;

            var group = codeGen.Emitter.emitCurIG ??
                throw new AssertionException("Missing current instruction group.");
            group.igFlags |= InsGroupFlags.Prolog;

            var descriptors = CurrentDescriptors(codeGen.Emitter) ??
                throw new AssertionException("Missing Wasm instruction descriptors.");
            var initialCount = descriptors.Count;
            var zeroed = false;
            codeGen.genZeroInitFrame(16, 8, Globals.REG_NA, ref zeroed);

            Assert.That(descriptors.Count - initialCount, Is.EqualTo(3));
            Assert.That(descriptors[initialCount].idIns(), Is.EqualTo(INS_local_get));
            Assert.That(descriptors[initialCount + 1].idIns(), Is.EqualTo(INS_i64_const));
            Assert.That(descriptors[initialCount + 2].idIns(), Is.EqualTo(INS_i64_store));
            Assert.That(descriptors[initialCount + 2].idSmallCns(), Is.EqualTo(8));
            Assert.That(zeroed, Is.False);
        });
    }

    [Test]
    public static void WasmLocalMetricCountsRootAndFuncletDeclarations()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.compFuncInfos =
            [
                new FuncInfoDsc
                {
                    funKind = FuncKind.FUNC_ROOT,
                    funWasmLocalDecls =
                    [
                        new FuncInfoDsc.WasmLocalsDecl { Type = WasmValueType.I32, Count = 2 },
                        new FuncInfoDsc.WasmLocalsDecl { Type = WasmValueType.I64, Count = 3 },
                    ],
                },
                new FuncInfoDsc
                {
                    funKind = FuncKind.FUNC_HANDLER,
                    funWasmLocalDecls =
                    [
                        new FuncInfoDsc.WasmLocalsDecl { Type = WasmValueType.I32, Count = 4 },
                    ],
                },
            ];
            compiler.compFuncInfoCount = 2;
            compiler.fgFuncletsCreated = true;

            var beginProlog = typeof(CodeGen).GetMethod(
                "genBeginFnPrologWasm",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("Wasm root prolog is unavailable.");
            _ = beginProlog.Invoke(codeGen, null);
            Assert.That(compiler.Metrics.WasmLocals, Is.EqualTo(5));

            var handler = new BasicBlock(null, null) { HndIndex = 0 };
            compiler.compHndBBtab = [new EHblkDsc { ebdHndBeg = handler, ebdHndLast = handler }];
            compiler.compHndBBtabCount = 1;
            compiler.funSetCurrentFunc(1);
            codeGen.genFuncletProlog(handler);

            Assert.That(compiler.Metrics.WasmLocals, Is.EqualTo(9));
        });
    }

    [Test]
    public static void WasmBlockEndOmitsBranchToIfElseJoin()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            TestConfiguration.EnableSafeBasicBlockCreation(compiler);

            var thenBlock = BasicBlock.New(compiler, BBKinds.BBJ_ALWAYS);
            var elseBlock = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            var joinBlock = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            thenBlock.bbPreorderNum = 1;
            elseBlock.bbPreorderNum = 2;
            joinBlock.bbPreorderNum = 3;
            thenBlock.Next = elseBlock;
            elseBlock.Prev = thenBlock;
            elseBlock.Next = joinBlock;
            joinBlock.Prev = elseBlock;
            thenBlock.TargetEdge = new FlowEdge(thenBlock, joinBlock, null);
            compiler.fgFirstBB = thenBlock;
            compiler.fgLastBB = joinBlock;

            var ifElse = new WasmInterval(0, 3, WasmInterval.Kind.Block);
            ifElse.SetIfElse(2);
            var activeIntervals = new ArrayStack<WasmInterval>();
            activeIntervals.Push(ifElse);
            var controlFlowStack = typeof(CodeGen).GetField(
                "wasmControlFlowStack",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("Wasm control-flow stack is unavailable.");
            controlFlowStack.SetValue(codeGen, activeIntervals);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm instruction descriptors.");
            var initialCount = descriptors.Count;
            codeGen.genEmitEndBlock(thenBlock);

            Assert.That(descriptors.Count, Is.EqualTo(initialCount));
        });
    }

    [TestCase(1, INS_i32_const, INS_i32_store8)]
    [TestCase(2, INS_i32_const, INS_i32_store16)]
    [TestCase(4, INS_i32_const, INS_i32_store)]
    [TestCase(8, INS_i64_const, INS_i64_store)]
    [TestCase(3, INS_i32_const, INS_memory_fill)]
    public static void ZeroInitializationUsesScalarStoresForSmallSizes(
        int size, instruction valueInstruction, instruction storeInstruction)
    {
        WithCodeGen((_, codeGen) =>
        {
            var descriptors = CurrentDescriptors(codeGen.Emitter) ??
                throw new AssertionException("Missing Wasm instruction descriptors.");
            var initialCount = descriptors.Count;
            var addressInstruction = Configuration.TARGET_64BIT ? INS_i64_const : INS_i32_const;
            var pointerInstruction = Configuration.TARGET_64BIT ? INS_i64_const : INS_i32_const;
            codeGen.Emitter.emitIns_I(addressInstruction, Globals.EA_PTRSIZE, 16);
            GenWasmZeroInit(codeGen, unchecked((nuint)size), 0);

            instruction[] expected = (storeInstruction is INS_memory_fill)
                ? [addressInstruction, valueInstruction, pointerInstruction, INS_memory_fill]
                : [addressInstruction, valueInstruction, storeInstruction];
            var actual = new instruction[descriptors.Count - initialCount];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[initialCount + index].idIns();
            }

            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(descriptors[initialCount].idSmallCns(), Is.EqualTo(16));
            Assert.That(descriptors[initialCount + 1].idSmallCns(), Is.Zero);
            if (storeInstruction is INS_memory_fill)
            {
                Assert.That(descriptors[initialCount + 2].idSmallCns(), Is.EqualTo(size));
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void BlockInitializationLoopChecksTheDestinationBeforeZeroing(bool nonFaulting)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getHelperFtn = &GetRelocatableHelper;
            vtable.Base.Base.getWasmWellKnownGlobals = &GetWasmWellKnownGlobals;
            vtable.Base.getWasmTypeSymbol = &GetWasmTypeSymbol;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.info.compMatchedVM = true;
            ConfigureAddressModel(compiler, nativeAot: false);
            compiler.opts.compDbgCode = true;
            compiler.compFuncInfos = [new FuncInfoDsc
            {
                funKind = FuncKind.FUNC_ROOT,
                funStackPointerReg = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt),
                funFramePointerReg = regNumberExtensions.MakeWasmReg(1, WasmValueTypes.NativeInt),
            }];
            compiler.compFuncInfoCount = 1;
            compiler.compCurrFuncIdx = 0;
            compiler.fgFuncletsCreated = true;
            var addressReg = regNumberExtensions.MakeWasmReg(1, WasmValueTypes.NativeInt);
            var address = new GenTreePhysReg(addressReg, TYP_BYREF) { RegNum = addressReg };
            var initialization = new GenTreeIntCon(TYP_INT, 0) { IsContained = true };
            var block = new GenTreeBlk(TYP_STRUCT, address, initialization, new ClassLayout(3))
            {
                _kind = GenTreeBlk.BlkOpKindLoop,
            };
            if (nonFaulting)
            {
                block.Flags |= GTF_IND_NONFAULTING;
            }

            GenCodeForInitBlkLoopWasm(codeGen, block);

            var descriptors = CurrentDescriptors(codeGen.Emitter)
                ?? throw new AssertionException("Missing Wasm emitter instruction buffer.");
            var nullCheck = -1;
            var zeroing = -1;
            for (var index = 0; index < descriptors.Count; index++)
            {
                var instruction = descriptors[index].idIns();
                if (instruction is INS_i32_le_u or INS_i64_le_u)
                {
                    nullCheck = index;
                }
                else if (instruction is INS_memory_fill)
                {
                    zeroing = index;
                }
            }

            Assert.That(nullCheck >= 0, Is.EqualTo(!nonFaulting));
            Assert.That(zeroing, Is.GreaterThan(nullCheck));
        });
    }

    [Test]
    public static void SixteenByteZeroInitializationUsesSimdWhenAvailable()
    {
        WithCodeGen((_, codeGen) =>
        {
            var descriptors = CurrentDescriptors(codeGen.Emitter) ??
                throw new AssertionException("Missing Wasm instruction descriptors.");
            var initialCount = descriptors.Count;
            var addressInstruction = Configuration.TARGET_64BIT ? INS_i64_const : INS_i32_const;
            var pointerInstruction = Configuration.TARGET_64BIT ? INS_i64_const : INS_i32_const;
            codeGen.Emitter.emitIns_I(addressInstruction, Globals.EA_PTRSIZE, 16);
            GenWasmZeroInit(codeGen, 16, 0);

            instruction[] expected = Configuration.FEATURE_SIMD
                ? [addressInstruction, INS_i32_const, INS_i8x16_splat, INS_v128_store]
                : [addressInstruction, INS_i32_const, pointerInstruction, INS_memory_fill];
            var actual = new instruction[descriptors.Count - initialCount];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[initialCount + index].idIns();
            }

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [Test]
    public static void NativeAotPrologEmitsFrameIdentity()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getWasmWellKnownGlobals = &GetWasmWellKnownGlobals;
            var jitInfo = new ICorJitInfo { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            compiler.info.compMatchedVM = true;
            ConfigureAddressModel(compiler, nativeAot: true);

            compiler.lvaTable =
            [
                new LclVarDsc { Type = Globals.TYP_I_IMPL, lvOnFrame = true },
                new LclVarDsc { Type = Globals.TYP_I_IMPL, lvOnFrame = true },
                new LclVarDsc { Type = Globals.TYP_I_IMPL, lvOnFrame = true },
            ];
            compiler.lvaCount = 3;
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            compiler.lvaWasmSpArg = 0;
            compiler.lvaWasmFunctionIndex = 1;
            compiler.lvaWasmVirtualIP = 2;
            compiler.lvaWasmResumeIP = Globals.BAD_VAR_NUM;
            compiler.compFuncInfos =
            [
                new FuncInfoDsc
                {
                    funKind = FuncKind.FUNC_ROOT,
                    funStackPointerReg = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt),
                    funFramePointerReg = regNumberExtensions.MakeWasmReg(1, WasmValueTypes.NativeInt),
                    needsUnwindableFrame = true,
                },
            ];
            compiler.compFuncInfoCount = 1;
            compiler.compCurrFuncIdx = 0;
            compiler.fgFuncletsCreated = true;

            var group = codeGen.Emitter.emitCurIG ??
                throw new AssertionException("Missing current instruction group.");
            group.igFlags |= InsGroupFlags.Prolog;

            var zeroed = false;
            codeGen.genAllocLclFrameWasm(0, Globals.REG_NA, ref zeroed, default);

            var descriptors = CurrentDescriptors(codeGen.Emitter) ??
                throw new AssertionException("Missing Wasm instruction descriptors.");
            var emittedFrameIdentity = false;
            foreach (var descriptor in descriptors)
            {
                emittedFrameIdentity |= descriptor.idIns() ==
                    (Configuration.TARGET_64BIT ? INS_i64_const_frameidentity : INS_i32_const_frameidentity);
            }

            Assert.That(emittedFrameIdentity, Is.True);
        });
    }

    [Test]
    public static void NativeRegisterZeroingFailsExplicitlyOnWasm()
    {
        WithCodeGen((_, codeGen) =>
        {
            var zeroed = false;
            var zeroRegisterFailure = Assert.Throws<FatalJitException>(
                () => codeGen.genGetZeroReg(Globals.REG_NA, ref zeroed));
            var floatingRegistersFailure = Assert.Throws<FatalJitException>(
                () => codeGen.genZeroInitFltRegs(default, default, Globals.REG_NA));

            Assert.That(
                zeroRegisterFailure?.ErrorCode,
                Is.EqualTo(FatalJitErrorCode.WasmHasNoArchitecturalIntegerZeroRegister));
            Assert.That(
                zeroRegisterFailure?.Message,
                Is.EqualTo(
                    Configuration.DETAILED_FATAL_ERROR_MESSAGES
                        ? "Wasm has no architectural integer zero register."
                        : "RJS-0685"));
            Assert.That(
                floatingRegistersFailure?.ErrorCode,
                Is.EqualTo(FatalJitErrorCode.WasmHasNoArchitecturalFloatingPointRegisters));
            Assert.That(
                floatingRegistersFailure?.Message,
                Is.EqualTo(
                    Configuration.DETAILED_FATAL_ERROR_MESSAGES
                        ? "Wasm has no architectural floating-point registers."
                        : "RJS-0686"));
        });
    }

    [Test]
    public static void NativeGenericContextEmissionAdaptersFailExplicitlyOnWasm()
    {
        WithCodeGen((_, codeGen) =>
        {
            var loadMethod = typeof(CodeGen).GetMethod(
                "genLoadGenericContextArgFromStack",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("Native generic-context loading is unavailable.");
            var storeMethod = typeof(CodeGen).GetMethod(
                "genStoreGenericContextArgXarch",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new AssertionException("xarch generic-context storage is unavailable.");

            var loadFailure = Assert.Throws<TargetInvocationException>(
                () => loadMethod.Invoke(codeGen, [Globals.REG_NA, 0]));
            var storeFailure = Assert.Throws<TargetInvocationException>(
                () => storeMethod.Invoke(codeGen, [Globals.REG_NA, (nint)0]));

            Assert.That(loadFailure?.InnerException, Is.TypeOf<FatalJitException>());
            var loadException = (FatalJitException)loadFailure!.InnerException!;
            Assert.That(loadException.ErrorCode, Is.EqualTo(FatalJitErrorCode.NativeGenericContextLoadingIsUnavailableOnWasm));
            Assert.That(
                loadException.Message,
                Is.EqualTo(
                    Configuration.DETAILED_FATAL_ERROR_MESSAGES
                        ? "Native generic-context loading is unavailable on Wasm."
                        : "RJS-0695"));
            Assert.That(storeFailure?.InnerException, Is.TypeOf<FatalJitException>());
            var storeException = (FatalJitException)storeFailure!.InnerException!;
            Assert.That(storeException.ErrorCode, Is.EqualTo(FatalJitErrorCode.XarchGenericContextStorageIsUnavailable));
            Assert.That(
                storeException.Message,
                Is.EqualTo(
                    Configuration.DETAILED_FATAL_ERROR_MESSAGES
                        ? "xarch generic-context storage is unavailable."
                        : "RJS-0696"));
        });
    }

    [TestCase(GT_EQ, TYP_INT, false, false)]
    [TestCase(GT_EQ, TYP_INT, true, false)]
    [TestCase(GT_NE, TYP_INT, false, false)]
    [TestCase(GT_NE, TYP_INT, false, true)]
    [TestCase(GT_EQ, TYP_LONG, false, false)]
    [TestCase(GT_NE, TYP_LONG, true, true)]
    [TestCase(GT_NE, TYP_REF, false, true)]
    [TestCase(GT_NE, TYP_BYREF, true, true)]
    public static void ComparisonAgainstZeroUsesWasmEqz(
        genTreeOps oper, var_types type, bool zeroOnFirst, bool isBranch)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var descriptors = CurrentDescriptors(emitter) ??
                throw new AssertionException("Missing Wasm instruction descriptors.");
            var firstDescriptor = descriptors.Count;
            var wasmType = regNumberExtensions.ActualTypeToWasmValueType(type);
            var isI32 = wasmType is WasmValueType.I32;
            var constantInstruction = isI32 ? INS_i32_const : INS_i64_const;
            emitter.emitIns_I(constantInstruction, type.EmitSize, 1);

            var zero = compiler.gtNewIconNode(type, 0);
            zero.IsContained = true;
            var value = compiler.gtNewIconNode(type, 1);
            value.IsContained = true;
            var comparison = compiler.gtNewBinaryNode(oper, TYP_INT,
                zeroOnFirst ? zero : value, zeroOnFirst ? value : zero).AsOp();
            comparison.RegNum = Globals.REG_NA;
            if (isBranch)
            {
                comparison.Flags |= GTF_RELOP_JMP_USED;
            }

            GenCompareInt(codeGen, comparison);

            var expected = new List<instruction> { constantInstruction };
            if (oper is GT_EQ)
            {
                expected.Add(isI32 ? INS_i32_eqz : INS_i64_eqz);
            }
            else if (!isBranch || !isI32)
            {
                expected.Add(isI32 ? INS_i32_eqz : INS_i64_eqz);
                expected.Add(INS_i32_eqz);
            }

            var actual = new instruction[descriptors.Count - firstDescriptor];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[firstDescriptor + index].idIns();
            }

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [TestCase(INS_i32_const, INS_i32_add, INS_i32_sub)]
    [TestCase(INS_i64_const, INS_i64_add, INS_i64_sub)]
    public static void AddAndSubUseTheShorterSlebImmediate(
        instruction constantInstruction, instruction addInstruction, instruction expectedInstruction)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.canUseAllOpts = true;
            var emitter = codeGen.Emitter;
            var descriptors = CurrentDescriptors(emitter)
                ?? throw new AssertionException("Missing Wasm instruction descriptors.");
            var firstDescriptor = descriptors.Count;
            var constantAttribute = constantInstruction is INS_i32_const ? EA_4BYTE : EA_8BYTE;

            emitter.emitIns_I(constantInstruction, constantAttribute, 64);
            emitter.emitIns(addInstruction);

            Assert.That(descriptors.Count - firstDescriptor, Is.EqualTo(2));
            Assert.That(descriptors[firstDescriptor].idIns(), Is.EqualTo(constantInstruction));
            Assert.That(descriptors[firstDescriptor].idSmallCns(), Is.EqualTo(-64));
            Assert.That(descriptors[firstDescriptor].idCodeSize(), Is.EqualTo(2));
            Assert.That(descriptors[firstDescriptor + 1].idIns(), Is.EqualTo(expectedInstruction));
        });
    }

    [Test]
    public static void LocalGetAndSetOfTheSameValueAreElided()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.canUseAllOpts = true;
            var emitter = codeGen.Emitter;
            var descriptors = CurrentDescriptors(emitter)
                ?? throw new AssertionException("Missing Wasm instruction descriptors.");
            var firstDescriptor = descriptors.Count;

            emitter.emitIns_I(INS_local_get, Globals.EA_PTRSIZE, 3);
            emitter.emitIns_I(INS_local_set, Globals.EA_PTRSIZE, 3);

            Assert.That(descriptors.Count - firstDescriptor, Is.EqualTo(1));
            Assert.That(descriptors[firstDescriptor].idIns(), Is.EqualTo(INS_nop));
            Assert.That(descriptors[firstDescriptor].idInsFmt(), Is.EqualTo(Emitter.insFormat.IF_NONE));
        });
    }

    [TestCase(GT_LSH, TYP_INT, INS_i32_shl)]
    [TestCase(GT_LSH, TYP_LONG, INS_i64_shl)]
    [TestCase(GT_RSH, TYP_INT, INS_i32_shr_s)]
    [TestCase(GT_RSH, TYP_LONG, INS_i64_shr_s)]
    [TestCase(GT_RSZ, TYP_INT, INS_i32_shr_u)]
    [TestCase(GT_RSZ, TYP_LONG, INS_i64_shr_u)]
    [TestCase(GT_ROL, TYP_INT, INS_i32_rotl)]
    [TestCase(GT_ROL, TYP_LONG, INS_i64_rotl)]
    [TestCase(GT_ROR, TYP_INT, INS_i32_rotr)]
    [TestCase(GT_ROR, TYP_LONG, INS_i64_rotr)]
    public static void ShiftAndRotateUseMatchingWasmInstruction(
        genTreeOps oper, var_types type, instruction expectedInstruction)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var descriptors = CurrentDescriptors(emitter)
                ?? throw new AssertionException("Missing Wasm instruction descriptors.");
            var firstDescriptor = descriptors.Count;
            var valueInstruction = type is TYP_INT ? INS_i32_const : INS_i64_const;

            emitter.emitIns_I(valueInstruction, type.EmitSize, 7);
            emitter.emitIns_I(INS_i32_const, EA_4BYTE, 1);

            var value = compiler.gtNewIconNode(type, 7);
            value.IsContained = true;
            var amount = compiler.gtNewIconNode(TYP_INT, 1);
            amount.IsContained = true;
            var shift = new GenTreeOp(oper, type, value, amount) { RegNum = Globals.REG_NA };

            codeGen.genCodeForShiftWasm(shift);

            var expected = new List<instruction> { valueInstruction, INS_i32_const };
            if (type is TYP_LONG)
            {
                expected.Add(INS_i64_extend_i32_u);
            }
            expected.Add(expectedInstruction);

            var actual = new instruction[descriptors.Count - firstDescriptor];
            for (var index = 0; index < actual.Length; index++)
            {
                actual[index] = descriptors[firstDescriptor + index].idIns();
            }

            Assert.That(actual, Is.EqualTo(expected));
        });
    }

    [Test]
    public static void UnsupportedShiftTypeRemainsUnreachable()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var value = compiler.gtNewIconNode(TYP_INT, 1);
            value.IsContained = true;
            var amount = compiler.gtNewIconNode(TYP_INT, 1);
            amount.IsContained = true;
            var shift = new GenTreeOp(GT_LSH, TYP_SIMD16, value, amount) { RegNum = Globals.REG_NA };

            _ = Assert.Throws<System.Diagnostics.UnreachableException>(
                () => codeGen.genCodeForShiftWasm(shift));
        });
    }

    [Test]
    public static void NativeAotTryIntervalsUseTryTable()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getEEInfo = &GetNativeAotEEInfo;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            Assert.That(compiler.IsNativeAot, Is.True);
            var start = new BasicBlock(null, null) { bbPreorderNum = 0 };
            var end = new BasicBlock(null, null) { bbPreorderNum = 1 };
            var catchResume = new BasicBlock(null, null) { bbPreorderNum = 2 };
            start.MakeLir(null, null);
            start.InsertAtEnd(new GenTree(GT_WASM_JEXCEPT, TYP_VOID));
            start.Next = end;
            end.Prev = start;
            end.Next = catchResume;
            catchResume.Prev = end;
            compiler.fgPredsComputed = true;
            var trueEdge = compiler.fgAddRefPred(catchResume, start);
            trueEdge.Likelihood = 1.0;
            var falseEdge = compiler.fgAddRefPred(end, start);
            falseEdge.Likelihood = 1.0;
            start.SetCond(trueEdge, falseEdge);
            compiler.fgIndexToBlockMap = [start, end, catchResume];
            compiler.fgWasmIntervals =
            [
                WasmInterval.NewExnRefWrapper(start, catchResume),
                WasmInterval.NewTry(start, end),
            ];
            WasmControlFlowStack(codeGen) = new ArrayStack<WasmInterval>();

            EmitStartBlockWasm(codeGen, start);

            var emittedBlockCount = 0;
            var emittedTryTable = false;
            var emittedInstructions = new List<instruction>();
            for (var group = FirstInstructionGroup(codeGen.Emitter); group is not null; group = group.igNext)
            {
                var descriptors = group.igData;
                if (descriptors is null)
                {
                    continue;
                }

                foreach (var descriptor in descriptors)
                {
                    emittedInstructions.Add(descriptor.idIns());
                }
            }

            var currentDescriptors = CurrentDescriptors(codeGen.Emitter);
            if (currentDescriptors is not null)
            {
                foreach (var descriptor in currentDescriptors)
                {
                    emittedInstructions.Add(descriptor.idIns());
                }
            }

            foreach (var instruction in emittedInstructions)
            {
                emittedBlockCount += instruction is INS_block ? 1 : 0;
                emittedTryTable |= instruction is INS_try_table;
            }

            Assert.That(emittedBlockCount, Is.EqualTo(1),
                $"Expected only the exnref wrapper block, got {emittedBlockCount}: {string.Join(", ", emittedInstructions)}");
            Assert.That(emittedTryTable, Is.True);
        });
    }

    [Test]
    public static void EmitterUnitTestsExerciseAllWasmSimdInstructionFormats()
    {
        Assume.That(TestConfiguration.IsDebug);

        WithEmitter((compiler, _) =>
        {
            if (compiler.codeGen is not CodeGen codeGen)
            {
                throw new InvalidOperationException("Compiler has no code generator.");
            }

            var emitter = codeGen.Emitter;
            emitter.emitBegCG(compiler, default);
            compiler.compCurBB = new BasicBlock(null, null);
            var previousWriter = Globals.s_jitstdout;
            using var stream = new MemoryStream();
            using var writer = new JitTextWriter(stream, leaveOpen: true);
            try
            {
                Globals.s_jitstdout = writer;
                TestConfiguration.SetDspCode(compiler, true);
                emitter.emitBegFN(false, false);

                EmitWasmEmitterTestSkipBlock(codeGen);
                EmitWasmEmitterUnitTestsSimd(codeGen);
                emitter.emitIns(INS_end);

                writer.Flush();
                var diagnostic = Encoding.UTF8.GetString(stream.ToArray());
                Assert.That(diagnostic, Does.Contain("block"));
                Assert.That(diagnostic, Does.Contain("br"));
                Assert.That(diagnostic, Does.Contain("v128.const"));
                Assert.That(diagnostic, Does.Contain("i8x16.shuffle"));
                Assert.That(diagnostic, Does.Contain("v128.load8_lane"));
                Assert.That(diagnostic, Does.Contain("v128.store64_lane"));
                Assert.That(diagnostic, Does.Contain("i32x4.trunc_sat_f32x4_s"));
                Assert.That(diagnostic, Does.Contain("end"));
            }
            finally
            {
                Globals.s_jitstdout = previousWriter;
            }
        });
    }

    private static void AssertFloatingDiagnostic(Emitter emitter, double value, string expected)
    {
        var previousWriter = Globals.s_jitstdout;
        using var stream = new MemoryStream();
        using var writer = new JitTextWriter(stream, leaveOpen: true);
        try
        {
            Globals.s_jitstdout = writer;
            emitter.emitDispIns(TestEmitter.FloatConstant(value), true, false, false);
            writer.Flush();
            Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Does.Contain($" {expected}"));
        }
        finally
        {
            Globals.s_jitstdout = previousWriter;
        }
    }

    private static void ConfigureAddressModel(Compiler compiler, bool nativeAot)
    {
        compiler.eeInfoInitialized = true;
        compiler.eeInfo.targetAbi = nativeAot
            ? CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI
            : CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI;
        compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);
        compiler.opts.compReloc = true;
    }

    private static void AssertMemoryAddressRelocation(
        Emitter emitter,
        byte* buffer,
        instruction ins,
        Emitter.insFormat format)
    {
        var descriptor = TestEmitter.Constant(0x1234);
        descriptor.idSetIsCnsReloc();
        descriptor.idIns(ins);
        descriptor.idInsFmt(format);
        var destination = buffer + 2;
        var next = destination;
        _ = EmitOutputInstrWasm(emitter, new insGroup(), descriptor, &next);
    }

    private static void WithEmitter(Action<Compiler, TestEmitter> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previousCompiler = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        JitTls.Compiler = compiler;

        try
        {
            var codeGen = new CodeGen(compiler);
            compiler.codeGen = codeGen;
            var emitter = new TestEmitter(codeGen);
            emitter.emitBegCG(compiler, default);
            action(compiler, emitter);
        }
        finally
        {
            JitTls.Compiler = previousCompiler;
        }
    }

    private static void WithCodeGen(Action<Compiler, CodeGen> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previousCompiler = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        compiler.lvaTable = [new LclVarDsc { Type = TYP_INT }];
        compiler.lvaCount = 1;
        compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
        compiler.fgNodeThreading = NodeThreading.LIR;
        compiler.compCurBB = new BasicBlock(null, null);
        JitTls.Compiler = compiler;

        try
        {
            var codeGen = new CodeGen(compiler);
            compiler.codeGen = codeGen;
            codeGen.genPrepForCompiler();
            codeGen.Emitter.emitBegCG(compiler, default);
            codeGen.Emitter.emitBegFN(false, false);
            action(compiler, codeGen);
        }
        finally
        {
            JitTls.Compiler = previousCompiler;
        }
    }

    private struct CallbackContext
    {
        public ICorJitInfo JitInfo;
        public int Relocations;
        public void* Location;
        public void* WritableLocation;
        public void* Target;
        public CorInfoReloc RelocationType;
        public int AdditionalDelta;
    }

    private struct DeferredCallCallbackContext
    {
        public ICorJitInfo JitInfo;
        public int Relocations;
        public int Overflow;
        public CorInfoReloc FirstRelocationType;
        public CorInfoReloc SecondRelocationType;
        public CorInfoReloc ThirdRelocationType;
        public void* FirstTarget;
        public void* SecondTarget;
        public void* ThirdTarget;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void RecordDeferredCallRelocation(ICorJitInfo* self, void* location, void* locationRW, void* target,
        CorInfoReloc relocationType, int additionalDelta)
    {
        var callbacks = (DeferredCallCallbackContext*)self;
        switch (callbacks->Relocations++)
        {
            case 0:
            {
                callbacks->FirstRelocationType = relocationType;
                callbacks->FirstTarget = target;
                break;
            }
            case 1:
            {
                callbacks->SecondRelocationType = relocationType;
                callbacks->SecondTarget = target;
                break;
            }
            case 2:
            {
                callbacks->ThirdRelocationType = relocationType;
                callbacks->ThirdTarget = target;
                break;
            }
            default:
            {
                callbacks->Overflow = 1;
                break;
            }
        }

        if (relocationType is CorInfoReloc.WASM_DEFERRED_CALL)
        {
            return;
        }

        var writable = (byte*)locationRW;
        var value = unchecked((uint)additionalDelta);
        for (var index = 0; index < 4; index++)
        {
            writable[index] = unchecked((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        writable[4] = unchecked((byte)value);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void RecordRelocation(ICorJitInfo* self, void* location, void* locationRW, void* target,
        CorInfoReloc relocationType, int additionalDelta)
    {
        var callbacks = (CallbackContext*)self;
        callbacks->Relocations++;
        callbacks->Location = location;
        callbacks->WritableLocation = locationRW;
        callbacks->Target = target;
        callbacks->RelocationType = relocationType;
        callbacks->AdditionalDelta = additionalDelta;

        var writable = (byte*)locationRW;
        var value = unchecked((uint)additionalDelta);
        for (var index = 0; index < 4; index++)
        {
            writable[index] = unchecked((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        writable[4] = unchecked((byte)value);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "emitOutputConstantFunclet")]
    private static extern nuint EmitOutputConstantFunclet(Emitter emitter, byte* destination,
        Emitter.instrDesc descriptor, CorInfoReloc relocationType);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "emitOutputInstrWasm")]
    private static extern nuint EmitOutputInstrWasm(Emitter emitter, insGroup group,
        Emitter.instrDesc descriptor, byte** destination);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGfreeBase")]
    private static extern ref List<Emitter.instrDesc>? CurrentDescriptors(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_UseBlockInit")]
    private static extern void SetUseBlockInit(CodeGen codeGen, bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genWasmZeroInit")]
    private static extern void GenWasmZeroInit(CodeGen codeGen, nuint size, nuint offset);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitIGlist")]
    private static extern ref insGroup? FirstInstructionGroup(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genCompareInt")]
    private static extern void GenCompareInt(CodeGen codeGen, GenTreeOp comparison);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genEmitStartBlockWasm")]
    private static extern void EmitStartBlockWasm(CodeGen codeGen, BasicBlock block);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "wasmControlFlowStack")]
    private static extern ref ArrayStack<WasmInterval>? WasmControlFlowStack(CodeGen codeGen);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetNativeAotEEInfo(ICorJitInfo* self, CORINFO_EE_INFO* info)
    {
        *info = default;
        info->targetAbi = CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetWasmWellKnownGlobals(
        ICorJitInfo* self, CORINFO_WASM_WELLKNOWN_GLOBALS* result)
    {
        _ = self;
        *result = default;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetRelocatableHelper(
        ICorJitInfo* self,
        CorInfoHelpFunc helper,
        CORINFO_CONST_LOOKUP* lookup,
        CORINFO_METHOD_STRUCT_** method)
    {
        _ = self;
        _ = helper;
        _ = method;
        lookup->accessType = InfoAccessType.IAT_PVALUE;
        lookup->addr = (void*)0x1234;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_WASM_TYPE_SYMBOL_STRUCT_* GetWasmTypeSymbol(
        ICorJitInfo* self,
        CorInfoWasmType* types,
        nint typesSize)
    {
        _ = self;
        _ = types;
        _ = typesSize;
        return (CORINFO_WASM_TYPE_SYMBOL_STRUCT_*)0x1234;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genCodeForIndir")]
    private static extern void GenCodeForIndir(CodeGen codeGen, GenTreeIndir indir);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genCodeForNullCheckWasm")]
    private static extern void GenCodeForNullCheckWasm(CodeGen codeGen, GenTreeIndir indir);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genCodeForIndexAddrWasm")]
    private static extern void GenCodeForIndexAddrWasm(CodeGen codeGen, GenTreeIndexAddr indexAddress);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetThrowHelperBlocks")]
    private static extern void SetThrowHelperBlocks(StackLevelSetter phase, GenTree node, BasicBlock block);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genCodeForInitBlkLoopWasm")]
    private static extern void GenCodeForInitBlkLoopWasm(CodeGen codeGen, GenTreeBlk blkOp);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genEmitWasmEmitterTestSkipBlock")]
    private static extern void EmitWasmEmitterTestSkipBlock(CodeGen codeGen);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genWasmEmitterUnitTestsSimd")]
    private static extern void EmitWasmEmitterUnitTestsSimd(CodeGen codeGen);

    private sealed class TestEmitter(CodeGen codeGen) : Emitter(codeGen)
    {
        internal static Emitter.instrDesc Constant(nint value)
        {
            var descriptor = new instrDescCns { idcCnsVal = value };
            descriptor.idSetIsLargeCns();
            return descriptor;
        }

        internal static Emitter.instrDesc FloatConstant(double value)
        {
            var descriptor = new instrDescCns
            {
                idcCnsVal = unchecked((nint)BitConverter.DoubleToInt64Bits(value)),
            };
            descriptor.idSetIsLargeCns();
            descriptor.idIns(INS_f64_const);
            descriptor.idInsFmt(insFormat.IF_WASM_F64);
            return descriptor;
        }
    }
}
