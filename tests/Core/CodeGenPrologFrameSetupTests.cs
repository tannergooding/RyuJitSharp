// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.Globals;
using static RyuJitSharp.instruction;
using static RyuJitSharp.regMask;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.UnitTests.CodeGenShiftTests;

namespace RyuJitSharp.UnitTests;

internal static unsafe class CodeGenPrologFrameSetupTests
{
    [Test]
    public static void VarargsHomesAllIncomingIntegerRegistersAboveTheReturnAddress()
    {
        Assume.That(Configuration.WINDOWS_AMD64_ABI, "This fixture requires the Windows AMD64 ABI.");
        WithProlog((_, codeGen) =>
        {
            codeGen.Emitter.spillIntArgRegsToShadowSlots();

            var ids = Descriptors(codeGen);
            Assert.That(ids.Select(id => id.idReg1()), Is.EqualTo(IntArgRegs.ToArray()));
            Assert.That(ids.Select(id => Displacement(codeGen.Emitter, id)),
                Is.EqualTo(Enumerable.Range(1, MAX_REG_ARG).Select(index => (nint)(index * TARGET_POINTER_SIZE))));
            Assert.That(ids.All(id => id.idIns() == INS_mov && id.idOpSize() == EA_8BYTE
                && id.idAddr().iiaAddrMode.amBaseReg == REG_SPBASE
                && id.idAddr().iiaAddrMode.amIndxReg == REG_X64_NA), Is.True);
        });
    }

    [TestCase(0, false)]
    [TestCase(0, true)]
    [TestCase(32, false)]
    [TestCase(32, true)]
    [TestCase(240, true)]
    public static void FramePointerSetupUsesMoveOrLeaAndOptionalUnwind(int delta, bool report)
    {
        WithProlog((_, codeGen) =>
        {
            codeGen.genEstablishFramePointer(delta, report);

            var id = Descriptors(codeGen).Single();
            Assert.That(id.idIns(), Is.EqualTo(delta == 0 ? INS_mov : INS_lea));
            Assert.That(id.idReg1(), Is.EqualTo(REG_X64_RBP));
            if (delta == 0)
            {
                Assert.That(id.idReg2(), Is.EqualTo(REG_X64_RSP));
            }
            else
            {
                Assert.That(id.idAddr().iiaAddrMode.amBaseReg, Is.EqualTo(REG_X64_RSP));
                Assert.That(Displacement(codeGen.Emitter, id), Is.EqualTo((nint)delta));
            }
        });
    }

    [TestCase(false, REG_X64_RSP)]
    [TestCase(true, REG_X64_RBP)]
    public static void FramePointerRegisterTracksFramePointerUsage(bool framePointerUsed, regNumber expected)
    {
        WithProlog((_, codeGen) =>
        {
            codeGen.IsFramePointerUsed = framePointerUsed;

            Assert.That(codeGen.genFramePointerReg(), Is.EqualTo(expected));
        });
    }

    [TestCase(0u)]
    [TestCase(8u)]
    [TestCase(16u)]
    [TestCase(32u)]
    [TestCase(4088u)]
    public static void SmallFramesPreserveScratchAndUseTheNativeSinglePushOptimization(uint size)
    {
        WithProlog((_, codeGen) =>
        {
            var zeroed = true;
            codeGen.genAllocLclFrame(size, REG_X64_RAX, ref zeroed, RBM_NONE);

            var ids = Descriptors(codeGen);
            Assert.That(ids, Has.Count.EqualTo(size == 0 ? 0 : 1));
            Assert.That(zeroed, Is.True);
            if (size != 0)
            {
                Assert.That(ids[0].idIns(), Is.EqualTo(size == 8 ? INS_push : INS_sub));
                Assert.That(ids[0].idReg1(), Is.EqualTo(size == 8 ? REG_X64_RAX : REG_X64_RSP));
                if (size != 8)
                {
                    Assert.That(InstructionConstant(codeGen.Emitter, ids[0]), Is.EqualTo((nint)size));
                }
            }
        });
    }

    [TestCase(4096u, REG_X64_RAX, false)]
    [TestCase(8192u, REG_X64_R11, false)]
    [TestCase(8192u, REG_X64_R10, true)]
    public static void LargeFramesProbeBeforeMovingSpAndInvalidateOnlyNativeScratchRegisters(
        uint size, regNumber scratch, bool expectedZero)
    {
        WithProlog((_, codeGen) =>
        {
            var zeroed = true;
            var first = codeGen.Emitter.emitCurIG;
            codeGen.genAllocLclFrame(size, scratch, ref zeroed, TestConfiguration.XarchRcxMask | RBM_RDX);

            var ids = CodeGenLocalHeapTests.AllDescriptors(first, codeGen);
            Assert.That(ids.Select(id => id.idIns()), Is.EqualTo((instruction[])[INS_lea, INS_call, INS_mov]));
            Assert.That(ids[0].idReg1(), Is.EqualTo(REG_STACK_PROBE_HELPER_ARG));
            Assert.That(Displacement(codeGen.Emitter, ids[0]), Is.EqualTo(-(nint)size));
            Assert.That(ids[^1].idReg1(), Is.EqualTo(REG_X64_RSP));
            Assert.That(ids[^1].idReg2(), Is.EqualTo(REG_STACK_PROBE_HELPER_ARG));
            Assert.That(zeroed, Is.EqualTo(expectedZero));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void IntegerPushesDescendAndExcludeTheSeparatelySavedFramePointer(bool framePointer)
    {
        Assume.That(Configuration.WINDOWS_AMD64_ABI, "This fixture checks Windows AMD64 ABI behavior.");

        WithProlog((compiler, codeGen) =>
        {
            codeGen.IsFramePointerUsed = framePointer;
            codeGen.RegSet.rsSetRegsModified(TestConfiguration.XarchRbxMask | RBM_RBP | RBM_R12 | RBM_X64_XMM6);
            compiler.compCalleeRegsPushed = framePointer ? 2 : 3;
            var zeroed = true;

            codeGen.genPushCalleeSavedRegisters(REG_X64_RAX, ref zeroed);

            Assert.That(Descriptors(codeGen).Select(id => id.idReg1()), Is.EqualTo(framePointer
                ? (regNumber[])[REG_X64_R12, REG_X64_RBX] : [REG_X64_R12, REG_X64_RBP, REG_X64_RBX]));
            Assert.That(Descriptors(codeGen).All(id => id.idIns() == INS_push), Is.True);
            Assert.That(zeroed, Is.True);
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static void ApxPairsKeepAlignmentAndNativeRegisterOrder(bool framePointer, bool includesRbp)
    {
        WithProlog((_, codeGen) =>
        {
            codeGen.IsFramePointerUsed = framePointer;
            codeGen.Emitter.UsePromotedEvexEncodings = true;
            var mask = TestConfiguration.XarchRbxMask | RBM_R12 | RBM_R13;
            if (includesRbp)
            {
                mask |= RBM_RBP;
            }

            codeGen.genPushCalleeSavedRegistersFromMaskAPX(mask);

            var ids = Descriptors(codeGen);
            var registers = ids.SelectMany(id => id.idIns() == INS_push2
                ? new[] { id.idReg1(), id.idReg2() } : [id.idReg1()]).ToArray();
            var expected = framePointer
                ? (includesRbp ? (regNumber[])[REG_X64_R13, REG_X64_R12, REG_X64_RBP, REG_X64_RBX] : [REG_X64_R13, REG_X64_R12, REG_X64_RBX])
                : (includesRbp ? (regNumber[])[REG_X64_RBP, REG_X64_R13, REG_X64_R12, REG_X64_RBX] : [REG_X64_RBX, REG_X64_R13, REG_X64_R12]);
            Assert.That(registers, Is.EqualTo(expected));
            Assert.That(ids.Count(id => id.idIns() == INS_push2), Is.EqualTo(framePointer && includesRbp ? 2 : 1));
        });
    }

    [TestCase(false, 0, 88, 64)]
    [TestCase(true, 0, 80, 64)]
    [TestCase(true, 1, 88, 64)]
    public static void FloatingSavesUseDescendingAlignedOffsetsWithoutWideningToYmm(
        bool framePointer, int integerSaves, int frameSize, int expectedOffset)
    {
        Assume.That(Configuration.WINDOWS_AMD64_ABI, "This fixture requires the Windows AMD64 ABI.");
        WithProlog((compiler, codeGen) =>
        {
            codeGen.IsFramePointerUsed = framePointer;
            compiler.compCalleeRegsPushed = integerSaves;
            compiler.compLclFrameSize = frameSize;
            compiler.compCalleeFPRegsSavedMask = SRBM_XMM6 | SRBM_XMM8;

            codeGen.genPreserveCalleeSavedFltRegs();

            var ids = Descriptors(codeGen);
            Assert.That(ids.Select(id => id.idReg1()), Is.EqualTo((regNumber[])[REG_X64_XMM6, REG_X64_XMM8]));
            Assert.That(ids.All(id => id.idOpSize() == EA_16BYTE), Is.True);
            Assert.That(ids.Select(id => Displacement(codeGen.Emitter, id)),
                Is.EqualTo((nint[])[expectedOffset, expectedOffset - 16]));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void FloatingRestoreUsesFramePointerOnlyForLocalloc(bool localloc)
    {
        Assume.That(Configuration.WINDOWS_AMD64_ABI, "This fixture requires the Windows AMD64 ABI.");
        WithProlog((compiler, codeGen) =>
        {
            compiler.compLocallocUsed = localloc;
            compiler.compLclFrameSize = 80;
            compiler.compCalleeRegsPushed = 0;
            compiler.compCalleeFPRegsSavedMask = SRBM_XMM6;
            compiler.lvaOutgoingArgSpaceSize.ResetWritePhase();
            compiler.lvaOutgoingArgSpaceSize.Value = 32;

            codeGen.genRestoreCalleeSavedFltRegs();

            var id = Descriptors(codeGen).Single();
            Assert.That(id.idAddr().iiaAddrMode.amBaseReg, Is.EqualTo(localloc ? REG_X64_RBP : REG_X64_RSP));
            Assert.That(Displacement(codeGen.Emitter, id), Is.EqualTo((nint)(localloc ? 32 : 64)));
        });
    }

    [TestCase(false, false, 0, 0)]
    [TestCase(true, false, 1, 0)]
    [TestCase(false, true, 0, 1)]
    [TestCase(true, true, 0, 1)]
    public static void AvxClearingDistinguishesCallsFromWideInstructions(bool call, bool wide, int prolog, int epilog)
    {
        WithProlog((_, codeGen) =>
        {
            codeGen.Emitter.ContainsCallNeedingVzeroupper = call;
            codeGen.Emitter.Contains256BitOrMoreAvxInstruction = wide;
            codeGen.Emitter.UseVexEncodings = true;

            codeGen.genClearAvxStateInProlog();
            Assert.That(Descriptors(codeGen), Has.Count.EqualTo(prolog));
            codeGen.genClearAvxStateInEpilog();
            Assert.That(Descriptors(codeGen), Has.Count.EqualTo(prolog + epilog));
            Assert.That(Descriptors(codeGen).All(id => id.idIns() == INS_vzeroupper), Is.True);
        });
    }

    private static void WithProlog(Action<Compiler, CodeGen> action)
    {
        UnwindPrologRecordingTests.WithProlog((compiler, codeGen) =>
        {
            compiler.eeInfoInitialized = true;
            compiler.eeInfo.osPageSize = 4096;
            LastIntegerRegister(compiler) = REG_X64_R15;
            codeGen.CopyRegisterInfo();
            codeGen.resetFramePointerUsedWritePhase();
            action(compiler, codeGen);
        });
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "emitGetInsAmdAny")]
    private static extern nint Displacement(Emitter emitter, Emitter.instrDesc descriptor);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "regIntLast")]
    private static extern ref regNumber LastIntegerRegister(Compiler compiler);
}
