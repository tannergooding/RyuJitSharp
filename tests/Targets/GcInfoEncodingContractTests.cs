// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.GcSlotFlags;
using static RyuJitSharp.GcStackSlotBase;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class GcInfoEncodingContractTests
{
    [Test]
    public static void InterruptibleRangeCapabilityMatchesNativeTargetFormat()
    {
        var expected = !Configuration.TARGET_WASM;
        Assert.That(GcInfoEncoder.HAS_INTERRUPTIBLE_RANGES, Is.EqualTo(expected));
    }

    [Test]
    public static void FormatCapabilityDoesNotEnableUnimplementedEncoder()
    {
        Assume.That(!Configuration.TARGET_AMD64 && !Configuration.TARGET_WASM,
            "the AMD64 and WebAssembly encoders are implemented");

        static unsafe void CreateEncoder()
        {
            ICorJitInfo jitInfo = default;
            CORINFO_METHOD_INFO methodInfo = default;
            using var encoder = new GcInfoEncoder(&jitInfo, &methodInfo);
        }

        if (Configuration.TARGET_ARM || Configuration.TARGET_ARMARCH)
        {
            var exception = Assert.Throws<FatalJitException>(CreateEncoder)
                ?? throw new AssertionException("Missing GC-info encoder failure.");
            Assert.That(exception.Result, Is.EqualTo(CorJitResult.CORJIT_SKIPPED));
        }
        else
        {
            _ = Assert.Throws<PlatformNotSupportedException>(CreateEncoder);
        }
    }

    [Test]
    public static void WasmEncodingUsesByteOffsetsAndOmitsFixedStackArea()
    {
        Assume.That(Configuration.TARGET_WASM);
        Assert.That(GcInfoEncoder.HAS_FIXED_STACK_PARAMETER_SCRATCH_AREA, Is.False);
        Assert.That(GcInfoEncoder.HAS_INTERRUPTIBLE_RANGES, Is.False);

        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.allocGCInfo = &AllocGCInfo;
        if (TestConfiguration.IsDebug)
        {
            vtable.Base.Base.printMethodName = &PrintMethodName;
            vtable.Base.Base.printClassName = &PrintClassName;
            vtable.Base.Base.getMethodClass = &GetMethodClass;
        }
        var output = stackalloc byte[128];
        var context = new MockContext
        {
            JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            Buffer = output,
        };
        var method = default(CORINFO_METHOD_INFO);
        using var encoder = new GcInfoEncoder(&context.JitInfo, &method);

        _ = encoder.GetStackSlotId(24, GC_SLOT_UNTRACKED, GC_SP_REL);
        encoder.SetCodeLength(16);
        encoder.SetIsVarArg();
        encoder.SetSizeOfStackOutgoingAndScratchArea(24);
        encoder.FinalizeSlotIds();
        encoder.Build();

        var result = encoder.Emit();
        Assert.That(context.Size, Is.EqualTo((nint)6));
        Assert.That(new ReadOnlySpan<byte>(result, 6).ToArray(),
                    Is.EqualTo(new byte[] { 0x03, 0x80, 0x00, 0x81, 0x20, 0x0C }));
    }

    [Test]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "The test inspects a private GC-info slot descriptor in the untrimmed test host.")]
    public static void WasmStackRootsAreForcedToPinnedUntrackedSlots()
    {
        Assume.That(Configuration.TARGET_WASM);

        CodeGenTestSupport.WithCompiler(TYP_BYREF,
            regNumberExtensions.MakeWasmReg(4, WasmValueType.I32),
            (_, codeGen, _) =>
            {
                ICorJitInfo jitInfo = default;
                CORINFO_METHOD_INFO methodInfo = default;
                using var encoder = new GcInfoEncoder(&jitInfo, &methodInfo);
                var callCount = 0u;

                codeGen.GCInfo.gcMakeRegPtrTable(encoder, 20, 1,
                    GCInfo.MakeRegPtrMode.MAKE_REG_PTR_MODE_ASSIGN_SLOTS, ref callCount);

                var slots = (IList)(typeof(GcInfoEncoder)
                    .GetField("m_SlotTable", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(encoder)
                    ?? throw new AssertionException("Missing GC-info slot table."));
                Assert.That(slots, Has.Count.EqualTo(1));

                var slot = slots[0] ?? throw new AssertionException("Missing Wasm stack root.");
                var flags = (GcSlotFlags)(slot.GetType()
                    .GetField("Flags", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                    .GetValue(slot)
                    ?? throw new AssertionException("Missing Wasm stack-root flags."));
                Assert.That(flags, Is.EqualTo(GC_SLOT_UNTRACKED | GC_SLOT_INTERIOR | GC_SLOT_PINNED));
            },
            minopts: false);
    }

    [Test]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "The test inspects a private GC-info slot descriptor in the untrimmed test host.")]
    public static void WasmStructFieldsAreForcedToPinnedUntrackedSlots()
    {
        Assume.That(Configuration.TARGET_WASM);

        CodeGenTestSupport.WithCompiler(TYP_BYREF,
            regNumberExtensions.MakeWasmReg(4, WasmValueType.I32),
            (compiler, codeGen, _) =>
            {
                var layoutBuilder = new ClassLayoutBuilder(compiler, Configuration.TARGET_POINTER_SIZE);
                layoutBuilder.SetGCPtrType(0, TYP_REF);
                ref var local = ref compiler.lvaTable[0];
                local.Type = TYP_STRUCT;
                local.Layout = ClassLayout.Create(compiler, in layoutBuilder);

                ICorJitInfo jitInfo = default;
                CORINFO_METHOD_INFO methodInfo = default;
                using var encoder = new GcInfoEncoder(&jitInfo, &methodInfo);
                var callCount = 0u;

                codeGen.GCInfo.gcMakeRegPtrTable(encoder, 20, 1,
                    GCInfo.MakeRegPtrMode.MAKE_REG_PTR_MODE_ASSIGN_SLOTS, ref callCount);

                var slots = (IList)(typeof(GcInfoEncoder)
                    .GetField("m_SlotTable", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(encoder)
                    ?? throw new AssertionException("Missing GC-info slot table."));
                Assert.That(slots, Has.Count.EqualTo(1));

                var slot = slots[0] ?? throw new AssertionException("Missing Wasm struct-field root.");
                var flags = (GcSlotFlags)(slot.GetType()
                    .GetField("Flags", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                    .GetValue(slot)
                    ?? throw new AssertionException("Missing Wasm struct-field flags."));
                Assert.That(flags, Is.EqualTo(GC_SLOT_UNTRACKED | GC_SLOT_PINNED));
            },
            minopts: false);
    }

    private struct MockContext
    {
        public ICorJitInfo JitInfo;
        public byte* Buffer;
        public nint Size;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void* AllocGCInfo(ICorJitInfo* jitInfo, nint size)
    {
        var context = (MockContext*)jitInfo;
        context->Size = size;
        return context->Buffer;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_CLASS_STRUCT_* GetMethodClass(ICorJitInfo* jitInfo, CORINFO_METHOD_STRUCT_* method)
        => default;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static nint PrintMethodName(ICorJitInfo* jitInfo, CORINFO_METHOD_STRUCT_* method,
                                        byte* buffer, nint bufferSize, nint* requiredBufferSize)
    {
        buffer[0] = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static nint PrintClassName(ICorJitInfo* jitInfo, CORINFO_CLASS_STRUCT_* cls,
                                       byte* buffer, nint bufferSize, nint* requiredBufferSize)
    {
        buffer[0] = 0;
        return 0;
    }
}
