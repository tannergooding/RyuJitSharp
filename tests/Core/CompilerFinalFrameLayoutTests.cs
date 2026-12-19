// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using NUnit.Framework;
using static RyuJitSharp.Globals;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

internal static unsafe class CompilerFinalFrameLayoutTests
{
    [TestCase(-24, 8, 4294967272u, 4294967280u)]
    [TestCase(-8, 8, 4294967288u, 0u)]
    [TestCase(24, 8, 24u, 32u)]
    public static void PromotedFieldOffsetsUseNativeUnsignedDiagnostics(
        int parentOffset, byte fieldOffset, uint displayedParent, uint displayedOffset)
    {
        Assume.That(TestConfiguration.IsDebug, "Frame-layout diagnostics are available only in Debug.");

        WithFrame((compiler, _) =>
        {
            compiler.lvaTable =
            [
                new LclVarDsc
                {
                    Type = TYP_STRUCT,
                    Layout = new ClassLayout(16),
                    lvPromoted = true,
                    lvDoNotEnregister = true,
                    lvFieldCnt = 1,
                    lvFieldLclStart = 1,
                    lvOnFrame = true,
                    StackOffset = parentOffset,
                },
                new LclVarDsc
                {
                    Type = TYP_LONG,
                    lvIsStructField = true,
                    lvParentLcl = 0,
                    lvFldOffset = fieldOffset,
                    lvOnFrame = true,
                },
            ];
            TestConfiguration.EnableVerbose(compiler);

            var text = CodeGenLifeTransitionTests.Capture(compiler.lvaAssignFrameOffsetsToPromotedStructs);

            Assert.That(text, Is.EqualTo(
                $"Adjusting offset of dependent V01 of V00: parent {displayedParent} " +
                $"field {fieldOffset} net {displayedOffset}{Environment.NewLine}"));
            Assert.That(compiler.lvaTable[1].StackOffset, Is.EqualTo(parentOffset + fieldOffset));

            TestConfiguration.SetVerbose(compiler, false);
            Assert.That(CodeGenLifeTransitionTests.Capture(compiler.lvaAssignFrameOffsetsToPromotedStructs), Is.Empty);
        });
    }

    [TestCase(false, 0, 0, "[rsp+0x00] ")]
    [TestCase(false, 8, 11, "[rsp+0x08] ")]
    [TestCase(false, 0x1234, 20, "[rsp+0x1234] ")]
    [TestCase(true, -8, 20, "[rbp-0x08] ")]
    [TestCase(true, -0x1234, -1, "[rbp-0x1234] ")]
    public static void FrameLocationPaddingFollowsTheLocation(bool framePointer, int offset, int width, string location)
    {
        Assume.That(TestConfiguration.IsDebug, "Frame-layout diagnostics are available only in Debug.");

        WithFrame((compiler, codeGen) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            compiler.lvaTable[0].StackOffset = offset;
            compiler.lvaTable[0].lvFramePointerBased = framePointer;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = framePointer;

            var text = CodeGenLifeTransitionTests.Capture(() => compiler.lvaDumpFrameLocation(0, width));

            Assert.That(text, Is.EqualTo(location.PadRight(int.Max(width, location.Length))));
        });
    }

    [TestCase(Compiler.TENTATIVE_FRAME_LAYOUT, -20, -35, 15)]
    [TestCase(Compiler.FINAL_FRAME_LAYOUT, -20, -32, 12)]
    [TestCase(Compiler.FINAL_FRAME_LAYOUT, -24, -32, 8)]
    public static void LocalAlignmentKeepsTentativeOffsetsConservative(
        Compiler.FrameLayoutState state, int initialOffset, int expectedOffset, int expectedSize)
    {
        WithFrame((compiler, _) =>
        {
            compiler.lvaDoneFrameLayout = state;
            var offset = compiler.lvaAllocLocalAndSetVirtualOffset(0, 8, initialOffset);
            Assert.That(offset, Is.EqualTo(expectedOffset));
            Assert.That(compiler.lvaTable[0].StackOffset, Is.EqualTo(expectedOffset));
            Assert.That(compiler.compLclFrameSize, Is.EqualTo(expectedSize));
        });
    }

    [TestCase(false, Compiler.FINAL_FRAME_LAYOUT, 0, 0)]
    [TestCase(false, Compiler.TENTATIVE_FRAME_LAYOUT, 0, 16)]
    [TestCase(true, Compiler.FINAL_FRAME_LAYOUT, 8, 16)]
    [TestCase(true, Compiler.FINAL_FRAME_LAYOUT, 16, 16)]
    public static void FrameAlignmentIncludesRegisterParityAndTentativePadding(
        bool framePointer, Compiler.FrameLayoutState state, int initialSize, int expectedSize)
    {
        WithFrame((compiler, codeGen) =>
        {
            compiler.lvaDoneFrameLayout = state;
            compiler.compCalleeRegsPushed = 0;
            compiler.compLclFrameSize = initialSize;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = framePointer;

            compiler.lvaAlignFrame();

            Assert.That(compiler.compLclFrameSize, Is.EqualTo(expectedSize));
        });
    }

    [Test]
    public static void VirtualLocalsIncludeSavedRegistersAndSkipOutgoingArgumentHome()
    {
        WithFrame((compiler, codeGen) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            compiler.compCalleeRegsPushed = 0;
            compiler.lvaTable[0].Type = TYP_LONG;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;

            compiler.lvaAssignVirtualFrameOffsetsToLocals();

            Assert.That(compiler.lvaTable[0].StackOffset, Is.EqualTo(-24));
            Assert.That(compiler.compLclFrameSize, Is.EqualTo(8));
        });
    }

    [Test]
    public static void FinalLayoutFixesLocalOffsetsAndPinsOutgoingAreaToStackPointer()
    {
        WithFrame((compiler, codeGen) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.TENTATIVE_FRAME_LAYOUT;
            compiler.compCalleeRegsPushed = 0;
            compiler.lvaTable[0].Type = TYP_LONG;
            compiler.lvaTable[1] = new LclVarDsc
            {
                Type = TYP_STRUCT,
                lvOnFrame = true,
                RegNum = REG_STK,
                Layout = new ClassLayout(32),
            };
            compiler.lvaOutgoingArgSpaceSize.ResetWritePhase();
            compiler.lvaOutgoingArgSpaceSize.Value = 32;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;

            compiler.lvaAssignFrameOffsets(Compiler.FINAL_FRAME_LAYOUT);

            Assert.That(compiler.compLclFrameSize, Is.EqualTo(48));
            Assert.That(compiler.lvaTable[0].StackOffset, Is.EqualTo(-8));
            Assert.That(compiler.lvaTable[1].StackOffset, Is.Zero);
            Assert.That(compiler.lvaTable[1].lvFramePointerBased, Is.False);
        });
    }

    [Test]
    public static void TentativeTempsReserveTheNativeUpperBound()
    {
        WithFrame((compiler, _) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.TENTATIVE_FRAME_LAYOUT;
            var size = compiler.lvaMaxSpillTempSize;

            var offset = compiler.lvaAllocateTemps(-16, mustDoubleAlign: false);

            Assert.That(offset, Is.EqualTo(-16 - size));
            Assert.That(compiler.compLclFrameSize, Is.EqualTo(size));
        });
    }

    [Test]
    public static void AsyncFrameHeaderPrecedesOrdinaryLocals()
    {
        WithFrame((compiler, _) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            compiler.lvaResumedIndicator = 0;
            compiler.lvaAsyncThreadObjectVar = 1;
            compiler.lvaTable[0].Type = TYP_I_IMPL;
            compiler.lvaTable[1].Type = TYP_REF;

            var offset = compiler.lvaAllocAsyncContexts(-16);

            Assert.That(compiler.lvaTable[0].StackOffset, Is.EqualTo(-24));
            Assert.That(compiler.lvaTable[1].StackOffset, Is.EqualTo(-32));
            Assert.That(offset, Is.EqualTo(-32));
            Assert.That(compiler.compLclFrameSize, Is.EqualTo(16));
        });
    }

    [Test]
    public static void OSRLocalOffsetsUseTheRootFrameSlot()
    {
        WithFrame((compiler, _) =>
        {
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_OSR);
            compiler.lvaTable[0].lvIsOSRLocal = true;
            var patchpointBytes = stackalloc byte[PatchpointInfo.ComputeSize(2)];
            var patchpoint = (PatchpointInfo*)patchpointBytes;
            patchpoint->Initialize(2, 64);
            patchpoint->SetOffsetAndExposure(0, -40, true);
            patchpoint->MonitorAcquiredOffset = -24;
            patchpoint->ResumedIndicatorOffset = -40;
            patchpoint->AsyncThreadOffset = -32;
            compiler.info.compPatchpointInfo = patchpoint;

            Assert.That(compiler.lvaOSRLocalTier0FrameOffset(0), Is.EqualTo(-40));
            compiler.lvaResumedIndicator = 0;
            Assert.That(compiler.lvaOSRLocalTier0FrameOffset(0), Is.EqualTo(-40));
            compiler.lvaResumedIndicator = BAD_VAR_NUM;
            compiler.lvaMonAcquired = 0;
            Assert.That(compiler.lvaOSRLocalTier0FrameOffset(0), Is.EqualTo(-24));
            compiler.lvaMonAcquired = BAD_VAR_NUM;
            compiler.lvaAsyncThreadObjectVar = 0;
            Assert.That(compiler.lvaOSRLocalTier0FrameOffset(0), Is.EqualTo(-32));
        });
    }

    [TestCase(false, false, 16)]
    [TestCase(true, false, 16)]
    [TestCase(true, true, 12)]
    public static void OsrSimd12FieldsKeepTheirExactFrameHome(
        bool isOsrLocal, bool isStructField, int expectedSize)
    {
        Assume.That(Configuration.FEATURE_SIMD && Configuration.TARGET_64BIT);

        WithFrame((compiler, _) =>
        {
            compiler.lvaTable[0] = new LclVarDsc
            {
                Type = TYP_SIMD12,
                lvIsOSRLocal = isOsrLocal,
                lvIsStructField = isStructField,
            };

            Assert.That(compiler.lvaLclStackHomeSize(0), Is.EqualTo(expectedSize));
        });
    }

    [Test]
    public static void OSRLayoutReusesTheOriginalFrameWithoutAllocatingAnotherLocal()
    {
        WithFrame((compiler, codeGen) =>
        {
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_OSR);
            compiler.lvaDoneFrameLayout = Compiler.TENTATIVE_FRAME_LAYOUT;
            compiler.compCalleeRegsPushed = 0;
            compiler.lvaTable[0].Type = TYP_LONG;
            compiler.lvaTable[0].lvIsOSRLocal = true;
            var patchpointBytes = stackalloc byte[PatchpointInfo.ComputeSize(2)];
            var patchpoint = (PatchpointInfo*)patchpointBytes;
            patchpoint->Initialize(2, 64);
            patchpoint->SetOffsetAndExposure(0, -40, true);
            compiler.info.compPatchpointInfo = patchpoint;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;

            compiler.lvaAssignFrameOffsets(Compiler.FINAL_FRAME_LAYOUT);

            Assert.That(compiler.compLclFrameSize, Is.Zero);
            Assert.That(compiler.lvaTable[0].StackOffset, Is.EqualTo(32));
        });
    }

    internal static void WithFrame(Action<Compiler, CodeGen> action)
    {
        CodeGenBinaryTests.WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaTable = [new LclVarDsc { Type = TYP_INT, lvOnFrame = true, RegNum = REG_STK },
                                 new LclVarDsc { Type = TYP_STRUCT, lvOnFrame = true, RegNum = REG_STK,
                                                 Layout = new ClassLayout(0) }];
            compiler.lvaCount = 2;
            compiler.lvaOutgoingArgSpaceVar = 1;
            compiler.lvaOutgoingArgSpaceSize.ResetWritePhase();
            compiler.lvaOutgoingArgSpaceSize.Value = 0;
            compiler.lvaRetAddrVar = BAD_VAR_NUM;
            compiler.lvaMonAcquired = BAD_VAR_NUM;
            compiler.lvaResumedIndicator = BAD_VAR_NUM;
            compiler.lvaAsyncThreadObjectVar = BAD_VAR_NUM;
            compiler.lvaAsyncExecutionContextVar = BAD_VAR_NUM;
            compiler.lvaAsyncSynchronizationContextVar = BAD_VAR_NUM;
            compiler.lvaGSSecurityCookie = BAD_VAR_NUM;
            compiler.compCalleeFPRegsSavedMask = 0;
            compiler.compLclFrameSize = 0;
            action(compiler, codeGen);
        });
    }
}
