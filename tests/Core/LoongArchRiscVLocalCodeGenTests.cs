// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.BasicBlockFlags;
using static RyuJitSharp.CorJitResult;
using static RyuJitSharp.ManagedInstructionSet;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.InfoAccessType;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.instruction;
using static RyuJitSharp.insOpts;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

internal static unsafe class LoongArchRiscVLocalCodeGenTests
{
    private const string RiscVRecorderDebugBoundary = "Instruction sanity checking outside AMD64 is not ported.";

    private static regNumber REG_S0 => Configuration.TARGET_RISCV64
        ? regNumber.REG_RISCV64_FP
        : regNumber.REG_LOONGARCH64_S0;

    private static regNumber REG_F0 => Configuration.TARGET_RISCV64
        ? regNumber.REG_RISCV64_FT0
        : regNumber.REG_LOONGARCH64_F0;

    private static regNumber REG_F1 => Configuration.TARGET_RISCV64
        ? regNumber.REG_RISCV64_FT1
        : regNumber.REG_LOONGARCH64_F1;

    private static regNumber REG_F2 => Configuration.TARGET_RISCV64
        ? regNumber.REG_RISCV64_FT2
        : regNumber.REG_LOONGARCH64_F2;

    private static int LoongArchImmediate(Emitter.instrDesc descriptor)
    {
        return unchecked((int)(descriptor.idAddr().iiaGetInstrEncode() << 10)) >> 20;
    }

    [SetUp]
    public static void SetUp()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64);
    }

    [TestCase(0)]
    [TestCase(16)]
    [TestCase(2032)]
    public static void LoongArch64FuncletPrologSavesReturnAddressAndOutgoingSpace(int outgoingArgSpaceSize)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithFunclet(outgoingArgSpaceSize, (compiler, codeGen, block) =>
        {
            codeGen.genCaptureFuncletPrologEpilogInfo();
            var prolog = codeGen.Emitter.emitGetFirstPrologIG();
            CurrentGroup(codeGen.Emitter) = prolog;
            prolog.igFlags = InsGroupFlags.FuncletProlog;

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            codeGen.genFuncletProlog(block);

            Assert.That(descriptors[initialCount].idIns(), Is.EqualTo(INS_addi_d));
            Assert.That(LoongArchImmediate(descriptors[initialCount]), Is.EqualTo(-Configuration.STACK_ALIGN));
            Assert.That(descriptors[initialCount + 1].idIns(), Is.EqualTo(INS_st_d));
            Assert.That(descriptors[initialCount + 1].idReg1(), Is.EqualTo(REG_LOONGARCH64_RA));
            Assert.That(LoongArchImmediate(descriptors[initialCount + 1]), Is.EqualTo(Configuration.REGSIZE_BYTES));
            Assert.That(descriptors.Count - initialCount, Is.EqualTo(outgoingArgSpaceSize == 0 ? 2 : 3));
            if (outgoingArgSpaceSize > 0)
            {
                Assert.That(descriptors[initialCount + 2].idIns(), Is.EqualTo(INS_addi_d));
                Assert.That(LoongArchImmediate(descriptors[initialCount + 2]), Is.EqualTo(-outgoingArgSpaceSize));
            }
        });
    }

    [TestCase(0)]
    [TestCase(16)]
    [TestCase(2032)]
    public static void LoongArch64FuncletEpilogRestoresReturnAddressAndOutgoingSpace(int outgoingArgSpaceSize)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithFunclet(outgoingArgSpaceSize, (_, codeGen, block) =>
        {
            codeGen.genCaptureFuncletPrologEpilogInfo();
            var group = CurrentGroup(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction group.");
            group.igFlags = InsGroupFlags.FuncletEpilog | InsGroupFlags.OutOfOrderHead;

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            codeGen.genFuncletEpilog(block);

            var returnAddressLoad = initialCount + ((outgoingArgSpaceSize == 0) ? 0 : 1);
            if (outgoingArgSpaceSize > 0)
            {
                Assert.That(descriptors[initialCount].idIns(), Is.EqualTo(INS_addi_d));
                Assert.That(LoongArchImmediate(descriptors[initialCount]), Is.EqualTo(outgoingArgSpaceSize));
            }

            Assert.That(descriptors[returnAddressLoad].idIns(), Is.EqualTo(INS_ld_d));
            Assert.That(descriptors[returnAddressLoad].idReg1(), Is.EqualTo(REG_LOONGARCH64_RA));
            Assert.That(LoongArchImmediate(descriptors[returnAddressLoad]), Is.EqualTo(Configuration.REGSIZE_BYTES));
            Assert.That(descriptors[^2].idIns(), Is.EqualTo(INS_addi_d));
            Assert.That(LoongArchImmediate(descriptors[^2]), Is.EqualTo(Configuration.STACK_ALIGN));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_jirl));
        });
    }

    [Test]
    public static void FrameOffsetFixupAccountsForSavedFrameAndReturnAddresses()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaCount = 0;
            compiler.lvaTable = [];
            compiler.lvaOutgoingArgSpaceVar = BAD_VAR_NUM;
            compiler.lvaRetAddrVar = BAD_VAR_NUM;
            compiler.lvaMonAcquired = BAD_VAR_NUM;
            compiler.lvaCachedGenericContextArgOffs = 0;
            compiler.compCalleeRegsPushed = 2;
            codeGen.IsFramePointerUsed = true;

            compiler.lvaFixVirtualFrameOffsets();

            Assert.That(compiler.lvaCachedGenericContextArgOffs, Is.EqualTo(16));
        });
    }

    [Test]
    public static void ImmediateMaterializationRecordsLargeConstantDescriptor()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);

            codeGen.instGen_Set_Reg_To_Imm(EA_PTRSIZE, REG_S0, 0x1234);

            Assert.That(descriptors.Count, Is.EqualTo(initialCount + 1));
            Assert.That(descriptors[initialCount].idIns(), Is.EqualTo(INS_lu12i_w));
            Assert.That(descriptors[initialCount].idReg1(), Is.EqualTo(REG_S0));
            Assert.That(descriptors[initialCount].idCodeSize(), Is.EqualTo(8u));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialSize + 8));
        });
    }

    [Test]
    public static void ExplicitZeroingUsesTheLoongArchZeroRegister()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((_, codeGen) =>
        {
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;

            codeGen.instGen_Set_Reg_To_Zero(EA_PTRSIZE, REG_S0);

            Assert.That(descriptors, Has.Count.EqualTo(initialCount + 1));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_ori));
            Assert.That(descriptors[^1].idReg2(), Is.EqualTo(REG_LOONGARCH64_R0));
            Assert.That(Emitter.emitGetInsSC(descriptors[^1]), Is.EqualTo((nint)0));
        });
    }

    [Test]
    public static void RelocatableHelperLookupForwardsDebugMetadata()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getHelperFtn = &GetHelperFtn;
            var context = new HelperContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
                Address = (void*)0x1234,
            };
            compiler.info.compCompHnd = &context.JitInfo;
            compiler.info.compMatchedVM = true;
            compiler.opts.compReloc = true;
            codeGen.GCInfo.gcVarPtrSetCur = [0];
            codeGen.GCInfo.gcRegGCrefSetCur = default;
            codeGen.GCInfo.gcRegByrefSetCur = default;

            codeGen.genEmitHelperCallLoongArch64(CORINFO_HELP_STOP_FOR_GC, 0, EA_UNKNOWN);

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing helper instructions.");
            var relocation = descriptors[0];
            Assert.That(relocation.idIns(), Is.EqualTo(INS_bl));
            var debugInfo = relocation.idDebugOnlyInfo();
            if (TestConfiguration.IsDebug)
            {
                var requiredDebugInfo = debugInfo ?? throw new AssertionException("Missing helper metadata.");
                Assert.That(requiredDebugInfo.idMemCookie,
                    Is.EqualTo((nint)Compiler.eeFindHelper(CORINFO_HELP_STOP_FOR_GC)));
                Assert.That(requiredDebugInfo.idFlags, Is.EqualTo(GTF_ICON_METHOD_HDL));
            }
            else if (debugInfo is not null)
            {
                Assert.That(debugInfo.idMemCookie, Is.Zero);
                Assert.That(debugInfo.idFlags, Is.EqualTo(GTF_EMPTY));
            }
        });
    }

    [Test]
    public static void RelocatedImmediateMaterializationReachesTheLoongArchEmitterBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var address = (nint)0x1234;
            var targetHandle = (nuint)0x4321;

            codeGen.instGen_Set_Reg_To_Imm(
                EA_PTR_DSP_RELOC, REG_S0, address, targetHandle: targetHandle, gtFlags: GTF_ICON_CLASS_HDL);

            Assert.That(descriptors, Has.Count.EqualTo(initialCount + 1));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialSize + 8));
            var descriptor = descriptors[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_bl));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_S0));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_LOONGARCH64_RELOC));
            Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo(address));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));

            var debugInfo = descriptor.idDebugOnlyInfo();
            if (TestConfiguration.IsDebug)
            {
                var requiredDebugInfo = debugInfo ?? throw new AssertionException("Missing relocation metadata.");
                Assert.That(requiredDebugInfo.idMemCookie, Is.EqualTo((nint)targetHandle));
                Assert.That(requiredDebugInfo.idFlags, Is.EqualTo(GTF_ICON_CLASS_HDL));
            }
            else if (debugInfo is not null)
            {
                Assert.That(debugInfo.idMemCookie, Is.Zero);
                Assert.That(debugInfo.idFlags, Is.EqualTo(GenTreeFlags.GTF_EMPTY));
            }
        });
    }

    [Test]
    public static void StackArgumentDispatchReachesTheLoongArchStoreBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            var source = new GenTreePhysReg(REG_S0, TYP_LONG) { RegNum = REG_S0 };
            var argument = new GenTreePutArgStk(TYP_VOID, source, null, 0, 8, false);
            compiler.lvaOutgoingArgSpaceVar = 0;
            compiler.lvaOutgoingArgSpaceSize.ResetWritePhase();
            compiler.lvaOutgoingArgSpaceSize.Value = 8;

            codeGen.genCodeForTreeNode(argument);
            AssertLoongArchInstruction(codeGen, INS_st_d);
        });
    }

    [Test]
    public static void SimdStackArgumentPreservesTheLoongArchNyiBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD);

        WithCodeGen((compiler, codeGen) =>
        {
            var source = new GenTreePhysReg(REG_F0, TYP_SIMD16) { RegNum = REG_F0 };
            var argument = new GenTreePutArgStk(TYP_VOID, source, null, 0, 16, false);

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForTreeNode(argument));

            Assert.That(failure?.Message, Does.Contain("unimplemented on LOONGARCH64 yet"));
        });
    }
    [Test]
    public static void GSCookieCheckReachesTheLoongArchEmissionBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.gsGlobalSecurityCookieVal = 0x1234;

            WithHelperLookup(compiler, () => codeGen.genEmitGSCookieCheck(false));
            AssertLoongArchInstruction(codeGen, INS_beq);
        });
    }

    [TestCase(NamedIntrinsic.NI_PRIMITIVE_SaturateToInt8)]
    [TestCase(NamedIntrinsic.NI_PRIMITIVE_SaturateToInt16)]
    [TestCase(NamedIntrinsic.NI_PRIMITIVE_SaturateToUInt8)]
    [TestCase(NamedIntrinsic.NI_PRIMITIVE_SaturateToUInt16)]
    public static void IntrinsicSaturationDispatchReachesTheLoongArchImmediateBoundary(NamedIntrinsic intrinsic)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            var operand = Register(compiler, TYP_INT, REG_S0);
            var tree = new GenTreeIntrinsic(TYP_INT, operand, intrinsic, null)
            {
                RegNum = REG_S1,
            };
            codeGen.InternalRegisters.Add(tree, regMaskTP.CreateFromRegNum(REG_S2, REG_S2.SingleTypeMask));

            codeGen.genCodeForTreeNode(tree);
            AssertLoongArchInstruction(codeGen, INS_slli_w);
            AssertLoongArchInstruction(codeGen, INS_bge);
        });
    }

    [TestCase(NamedIntrinsic.NI_System_Math_MaxNative, TYP_FLOAT)]
    [TestCase(NamedIntrinsic.NI_System_Math_MaxNative, TYP_DOUBLE)]
    [TestCase(NamedIntrinsic.NI_System_Math_MinNative, TYP_FLOAT)]
    [TestCase(NamedIntrinsic.NI_System_Math_MinNative, TYP_DOUBLE)]
    public static void FloatingIntrinsicDispatchReachesTheLoongArchInstructionBoundary(
        NamedIntrinsic intrinsic,
        var_types type)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            var op1 = compiler.gtNewDconNode(type, 1.0);
            op1.RegNum = REG_F0;
            var op2 = compiler.gtNewDconNode(type, 2.0);
            op2.RegNum = REG_F1;
            var tree = new GenTreeIntrinsic(type, op1, op2, intrinsic, null)
            {
                RegNum = REG_F2,
            };

            codeGen.genCodeForTreeNode(tree);
            var expected = intrinsic == NamedIntrinsic.NI_System_Math_MaxNative
                ? type == TYP_FLOAT ? INS_fmax_s : INS_fmax_d
                : type == TYP_FLOAT ? INS_fmin_s : INS_fmin_d;
            AssertLoongArchInstruction(codeGen, expected);
        });
    }

    [Test]
    public static void TreeNodeDispatchReachesTheSharedConstantMaterializationBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((_, codeGen) =>
        {
            var tree = new GenTreeIntCon(TYP_INT, 1) { RegNum = REG_S0 };
            codeGen.genCodeForTreeNode(tree);
            AssertLoongArchInstruction(codeGen, INS_addi_w);
        });
    }

    [Test]
    public static void ConstantNodeIntegerHandleForwardsDebugMetadata()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var tree = new GenTreeIntCon(TYP_I_IMPL, 0x1234) {
                Flags = GTF_ICON_CLASS_HDL,
                RegNum = REG_S0,
            };
            Assert.That(tree.ImmedValNeedsReloc(compiler), Is.True);
            if (TestConfiguration.IsDebug)
            {
                tree.TargetHandle = (nint)0x4321;
                Assert.That(tree.TargetHandle, Is.EqualTo((nint)0x4321));
            }

            codeGen.genCodeForTreeNode(tree);

            var instructions = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(instructions, Has.Count.EqualTo(1));
            var relocation = instructions[0];
            Assert.That(relocation.idIns(), Is.EqualTo(INS_bl));
            var debugInfo = relocation.idDebugOnlyInfo();
            if (TestConfiguration.IsDebug)
            {
                var requiredInfo = debugInfo ?? throw new AssertionException("Missing handle metadata.");
                Assert.That(requiredInfo.idMemCookie, Is.EqualTo((nint)0x4321));
                Assert.That(requiredInfo.idFlags, Is.EqualTo(GTF_ICON_CLASS_HDL));
            }
            else if (debugInfo is not null)
            {
                Assert.That(debugInfo.idMemCookie, Is.Zero);
                Assert.That(debugInfo.idFlags, Is.EqualTo(GTF_EMPTY));
            }
        });
    }
    [Test]
    public static void ExplicitZeroingUsesTheRiscVZeroRegister()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((_, codeGen) =>
        {
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;

            codeGen.instGen_Set_Reg_To_Zero(EA_PTRSIZE, REG_S0);

            Assert.That(descriptors, Has.Count.EqualTo(initialCount + 1));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptors[^1].idReg2(), Is.EqualTo(REG_RISCV64_R0));
            Assert.That(Emitter.emitGetInsSC(descriptors[^1]), Is.EqualTo((nint)0));
        });
    }

    [TestCase(false, null)]
    [TestCase(true, "Absolute-address instruction recording requires xarch.")]
    public static void GSCookieCheckReachesTheRiscVEmissionBoundary(bool useCookieAddress, string? expectedBoundary)
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            RiscVCodeGenPortTests.InitializeStackRecorderLocal(
                compiler, codeGen, framePointerBased: false, stackOffset: 0, TYP_BYREF);
            compiler.lvaGSSecurityCookie = 0;
            compiler.compNeedsGSSecurityCookie = true;
            if (useCookieAddress)
            {
                compiler.gsGlobalSecurityCookieAddr = (nint*)0x12345678;
            }
            else
            {
                compiler.gsGlobalSecurityCookieVal = 0x1234;
            }

            var failure = CaptureFatalJitException(() => codeGen.genEmitGSCookieCheck(false));
            if (expectedBoundary is null)
            {
                Assert.That(failure, Is.Null);
                Assert.That(RecordedInstructions(codeGen.Emitter).Count, Is.GreaterThan(0));
            }
            else
            {
                Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
                Assert.That(
                    failure?.ErrorCode,
                    Is.EqualTo(FatalJitErrorCode.AbsoluteAddressInstructionRecordingRequiresXarch));
                Assert.That(
                    failure?.Message,
                    Is.EqualTo(RiscVCodeGenPortTests.ExpectedFatalMessage(
                        FatalJitErrorCode.AbsoluteAddressInstructionRecordingRequiresXarch,
                        expectedBoundary)));
            }
        });
    }
    [Test]
    public static void LocalLoadsSkipAllocatorManagedRegisters()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaTable[0].Type = TYP_INT;
            compiler.lvaTable[0].lvLRACandidate = true;
            var tree = new GenTreeLclVar(TYP_INT, 0) { RegNum = REG_S0 };

            Assert.DoesNotThrow(() => codeGen.genCodeForLclVar(tree));
        });
    }

    [Test]
    public static void StackLocalLoadUsesTheRiscVRecorder()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            List<Emitter.instrDesc>? descriptors = null;
            var initialCount = 0;
            var initialSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                RiscVCodeGenPortTests.InitializeStackRecorderLocal(
                    compiler, codeGen, framePointerBased: false, stackOffset: 0, TYP_INT);
                descriptors = RiscVCodeGenPortTests.CurrentInstructionBuffer(codeGen.Emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialCount = descriptors.Count;
                initialSize = RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter);
            }
            else
            {
                compiler.lvaTable[0].Type = TYP_INT;
            }

            var tree = new GenTreeLclVar(TYP_INT, 0) { RegNum = REG_S0 };

            if (Configuration.TARGET_RISCV64)
            {
                var failure = RiscVCodeGenPortTests.CaptureFatalJitException(
                    () => codeGen.genCodeForLclVar(tree));
                Assert.That(failure, Is.Null);
                Assert.That(RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter),
                    Is.EqualTo(initialSize + 4));
                var instructionBuffer = descriptors
                    ?? throw new AssertionException("Missing current instruction buffer.");
                Assert.That(instructionBuffer.Count, Is.EqualTo(initialCount + 1));
                Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_lw));
                Assert.That(instructionBuffer[^1].idAddr().iiaLclVar.lvaOffset(), Is.Zero);
            }
            else
            {
                codeGen.genCodeForLclVar(tree);
                AssertLoongArchInstruction(codeGen, INS_ld_w);
            }
        });
    }

    [Test]
    public static void LocalFieldStoreUsesTheRiscVRecorder()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            List<Emitter.instrDesc>? descriptors = null;
            var initialCount = 0;
            var initialSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                RiscVCodeGenPortTests.InitializeStackRecorderLocal(
                    compiler, codeGen, framePointerBased: false, stackOffset: 0, TYP_LONG);
                descriptors = RiscVCodeGenPortTests.CurrentInstructionBuffer(codeGen.Emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialCount = descriptors.Count;
                initialSize = RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter);
            }
            else
            {
                compiler.lvaTable[0].Type = TYP_LONG;
            }

            var zero = new GenTreeIntCon(TYP_INT, 0) { IsContained = true };
            var tree = new GenTreeLclFld(TYP_INT, 0, 4, zero, null) { RegNum = REG_NA };

            if (Configuration.TARGET_RISCV64)
            {
                var failure = RiscVCodeGenPortTests.CaptureFatalJitException(
                    () => codeGen.genCodeForStoreLclFld(tree));
                Assert.That(failure, Is.Null);
                Assert.That(RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter),
                    Is.EqualTo(initialSize + 4));
                var instructionBuffer = descriptors
                    ?? throw new AssertionException("Missing current instruction buffer.");
                Assert.That(instructionBuffer.Count, Is.EqualTo(initialCount + 1));
                Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_sw));
                Assert.That(instructionBuffer[^1].idAddr().iiaLclVar.lvaOffset(), Is.EqualTo(4u));
            }
            else
            {
                codeGen.genCodeForStoreLclFld(tree);
                AssertLoongArchInstruction(codeGen, INS_st_w);
            }
        });
    }

    [Test]
    public static void LocalVariableStoreUsesTheRiscVRecorder()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            List<Emitter.instrDesc>? descriptors = null;
            var initialCount = 0;
            var initialSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                RiscVCodeGenPortTests.InitializeStackRecorderLocal(
                    compiler, codeGen, framePointerBased: false, stackOffset: 0, TYP_INT);
                descriptors = RiscVCodeGenPortTests.CurrentInstructionBuffer(codeGen.Emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialCount = descriptors.Count;
                initialSize = RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter);
            }
            else
            {
                compiler.lvaTable[0].Type = TYP_INT;
            }

            var zero = new GenTreeIntCon(TYP_INT, 0) { IsContained = true };
            var tree = new GenTreeLclVar(TYP_INT, 0, zero) { RegNum = REG_NA };

            if (Configuration.TARGET_RISCV64)
            {
                var failure = RiscVCodeGenPortTests.CaptureFatalJitException(
                    () => codeGen.genCodeForStoreLclVar(tree));
                Assert.That(failure, Is.Null);
                Assert.That(RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter),
                    Is.EqualTo(initialSize + 4));
                var instructionBuffer = descriptors
                    ?? throw new AssertionException("Missing current instruction buffer.");
                Assert.That(instructionBuffer.Count, Is.EqualTo(initialCount + 1));
                Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_sw));
                Assert.That(instructionBuffer[^1].idAddr().iiaLclVar.lvaOffset(), Is.Zero);
            }
            else
            {
                codeGen.genCodeForStoreLclVar(tree);
                AssertLoongArchInstruction(codeGen, INS_st_w);
            }
        });
    }

    [TestCase(false, 0)]
    [TestCase(false, 1)]
    [TestCase(false, 2)]
    [TestCase(true, 0)]
    public static void InitBlockUnrollPreservesVolatileAndAddressBoundaries(bool isVolatile, int destinationKind)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            List<Emitter.instrDesc>? instructionBuffer = null;
            var initialInstructionCount = 0;
            var initialGroupSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialInstructionCount = instructionBuffer.Count;
                initialGroupSize = CurrentInstructionGroupSize(emitter);
            }

            compiler.lvaTable[0].Type = TYP_STRUCT;
            if (Configuration.TARGET_LOONGARCH64)
            {
                compiler.lvaTable[0].Layout = new ClassLayout(16);
            }
            if (Configuration.TARGET_RISCV64)
            {
                RiscVCodeGenPortTests.InitializeStackRecorderLocal(
                    compiler, codeGen, framePointerBased: false, stackOffset: 0,
                    TYP_STRUCT, new ClassLayout(16));
            }

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            GenTree destination;
            if (destinationKind is 2)
            {
                var baseAddress = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 0);
                baseAddress.RegNum = REG_S0;

                destination = new GenTreeAddrMode(TYP_BYREF, baseAddress, null, 0, 8)
                {
                    IsContained = true,
                };
            }
            else
            {
                var localAddress = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 0);
                localAddress.IsContained = destinationKind is 0;
                localAddress.RegNum = destinationKind is 0 ? REG_NA : REG_S0;
                destination = localAddress;
            }

            var zero = new GenTreeIntCon(TYP_INT, 0) { IsContained = true };
            var tree = new GenTreeBlk(TYP_STRUCT, destination, zero, new ClassLayout(16)) { RegNum = REG_NA };
            if (isVolatile)
            {
                tree.Flags |= GenTreeFlags.GTF_IND_VOLATILE;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.genCodeForInitBlkUnrollLoongArch64(tree);
                AssertLoongArchInstruction(codeGen, INS_st_d);
                if (isVolatile)
                {
                    AssertLoongArchInstruction(codeGen, INS_dbar);
                }
            }
            else
            {
                var failure = CaptureFatalJitException(() => codeGen.genCodeForInitBlkUnrollRiscV64(tree));
                if (isVolatile)
                {
                    const string? expectedBoundary = RiscVRecorderDebugBoundary;
                    AssertRiscVRecorderOutcome(
                        codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

                    var barrier = instructionBuffer![initialInstructionCount];
                    Assert.That(barrier.idIns(), Is.EqualTo(INS_fence));
                    Assert.That(barrier.idAddr().iiaInstrEncode, Is.EqualTo(0x0330000Fu));
                }
                else if (destinationKind is 0)
                {
                    Assert.That(failure, Is.Null);
                }
                else
                {
                    const string? expectedBoundary = RiscVRecorderDebugBoundary;
                    AssertRiscVRecorderOutcome(
                        codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
                }
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void TableBasedSwitchPreservesTargetFeatureBranches(bool useZba)
    {
        Assume.That(Configuration.TARGET_RISCV64 || !useZba);

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            List<Emitter.instrDesc>? instructionBuffer = null;
            var initialInstructionCount = 0;
            var initialGroupSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialInstructionCount = instructionBuffer.Count;
                initialGroupSize = CurrentInstructionGroupSize(emitter);
            }

            if (useZba && Configuration.TARGET_RISCV64)
            {
                compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zba);
                compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zba);
                compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zba);
            }

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            compiler.fgFirstBB = new BasicBlock(null, null);
            compiler.fgFirstBB.SetFlags(BBF_HAS_LABEL);
            var index = Register(compiler, TYP_I_IMPL, REG_S0);
            var table = Register(compiler, TYP_I_IMPL, REG_S1);
            var tree = new GenTreeOp(GT_SWITCH_TABLE, TYP_VOID, index, table);
            codeGen.InternalRegisters.Add(tree, regMaskTP.CreateFromRegNum(REG_S2, REG_S2.SingleTypeMask));

            if (Configuration.TARGET_RISCV64)
            {
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                const string? expectedBoundary = null;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForTreeNode(tree);
                AssertLoongArchInstruction(codeGen, INS_jirl);
            }
        });
    }

    [Test]
    public static void SwitchTableBlockAddressStopsAtTheTargetEmitterBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var target = new BasicBlock(null, null);
            if (Configuration.TARGET_LOONGARCH64)
            {
                target.SetFlags(BBF_HAS_LABEL);
                codeGen.Emitter.emitIns_R_L(INS_lea, EA_PTRSIZE, target, REG_S2);
                var descriptor = RecordedInstructions(codeGen.Emitter)[^1];
                Assert.That(descriptor.idIns(), Is.EqualTo(INS_lea));
                Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RL));
                Assert.That(descriptor.idReg1(), Is.EqualTo(REG_S2));
            }
            else
            {
                target.SetFlags(BBF_HAS_LABEL);
                var emitter = codeGen.Emitter;
                var descriptors = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialCount = descriptors.Count;
                var initialSize = CurrentInstructionGroupSize(emitter);

                codeGen.Emitter.emitIns_R_L(INS_lea, EA_PTRSIZE, target, REG_S2);

                Assert.That(descriptors.Count, Is.EqualTo(initialCount + 1));
                Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_lea));
                Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_S2));
                Assert.That(descriptors[^1].idInsOpt(), Is.EqualTo(INS_OPTS_RL));
                Assert.That(descriptors[^1].idCodeSize(), Is.EqualTo(8u));
                Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialSize + 8));
            }
        });
    }

    [Test]
    public static void JumpTableGenerationPreservesTargetEmbeddedDataBehavior()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var current = compiler.compCurBB ?? throw new AssertionException("Missing current block.");
            current.SetKindAndTargetEdge(BBJ_SWITCH, null);
            var target = new BasicBlock(null, null);
            target.SetFlags(BBF_HAS_LABEL);
            var edge = new FlowEdge(current, target, null);
            current.SwitchTargets = new BBswtDesc([edge], [0], hasDefault: false);
            current.SwitchTargets.Cases[0] = edge;

            var tree = new GenTree(GT_JMPTABLE, TYP_I_IMPL) { RegNum = REG_S0 };
            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.genCodeForTreeNode(tree);
                var descriptor = RecordedInstructions(codeGen.Emitter)[^1];
                Assert.That(descriptor.idIns(), Is.EqualTo(INS_bl));
                Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RC));
                Assert.That(descriptor.idIsBound(), Is.True);
            }
            else
            {
                var emitter = codeGen.Emitter;
                var instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialInstructionCount = instructionBuffer.Count;
                var initialGroupSize = CurrentInstructionGroupSize(emitter);
                const string? expectedBoundary = RiscVRecorderDebugBoundary;

                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

                var descriptor = instructionBuffer[^1];
                var section = emitter.emitConsDsc.dsdLast
                    ?? throw new AssertionException("Missing jump-table data section.");
                Assert.That(descriptor.idIns(), Is.EqualTo(INS_addi));
                Assert.That(descriptor.idReg1(), Is.EqualTo(REG_S0));
                Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RC));
                Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
                Assert.That(descriptor.idIsBound(), Is.True);
                Assert.That(descriptor.idAddr().iiaFieldHnd == Compiler.eeFindJitDataOffs(section.dsOffset), Is.True);
                Assert.That(CurrentInstructionGroupSize(emitter),
                    Is.EqualTo(initialGroupSize + (failure is null ? 8 : 0)));
            }
        });
    }

    [Test]
    public static void AsyncResumeInfoDispatchRecordsATargetEmbeddedDataAddress()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getAsyncResumptionStub = &GetAsyncResumptionStub;
            CORINFO_METHOD_STRUCT_ method = default;
            var context = new AsyncResumeInfoContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
                Method = &method,
                EntryPoint = (void*)(delegate* unmanaged<void>)&AsyncResumeStub,
            };
            compiler.info.compCompHnd = &context.JitInfo;
            compiler.compSuspensionPoints = [new ICorDebugInfo.AsyncSuspensionPoint()];
            codeGen.Emitter.emitCmpHandle = &context.JitInfo;

            var tree = new GenTreeVal(GT_ASYNC_RESUME_INFO, TYP_I_IMPL, 0) { RegNum = REG_S0 };
            var emitter = codeGen.Emitter;
            var instructions = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialSize = CurrentInstructionGroupSize(emitter);

            codeGen.genCodeForTreeNode(tree);

            Assert.That(instructions, Has.Count.EqualTo(1));
            Assert.That(instructions[0].idReg1(), Is.EqualTo(REG_S0));
            Assert.That(instructions[0].idInsOpt(), Is.EqualTo(INS_OPTS_RC));
            Assert.That(instructions[0].idIsBound(), Is.True);
            Assert.That(Compiler.eeIsJitDataOffs(instructions[0].idAddr().iiaFieldHnd), Is.True);
            Assert.That(emitter.emitConsDsc.dsdLast?.dsType,
                Is.EqualTo(Emitter.dataSection.sectionType.asyncResumeInfo));
            Assert.That(context.Queries, Is.EqualTo(1));
            if (Configuration.TARGET_LOONGARCH64)
            {
                Assert.That(instructions[0].idIns(), Is.EqualTo(INS_bl));
                Assert.That(instructions[0].idCodeSize(), Is.EqualTo(12u));
                Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialSize + 12));
            }
            else
            {
                Assert.That(instructions[0].idIns(), Is.EqualTo(INS_addi));
                Assert.That(instructions[0].idCodeSize(), Is.EqualTo(8u));
                Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialSize + 8));
            }
        });
    }

    [TestCase(0, INS_beqz)]
    [TestCase(1, INS_beq)]
    public static void JumpCompareDispatchSelectsBranchForImmediate(
        long immediate, instruction expectedBranch)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            var trueTarget = new BasicBlock(null, null);
            trueTarget.SetFlags(BBF_HAS_LABEL);
            var falseTarget = new BasicBlock(null, null);
            falseTarget.SetFlags(BBF_HAS_LABEL);
            var block = new BasicBlock(null, null);
            block.SetCond(new FlowEdge(block, trueTarget, null), new FlowEdge(block, falseTarget, null));
            block.Next = falseTarget;
            compiler.compCurBB = block;
            var value = Register(compiler, TYP_LONG, REG_S0);
            var constant = new GenTreeIntCon(TYP_LONG, unchecked((nint)immediate)) { IsContained = true };
            var tree = new GenTreeOpCC(GT_JCMP, TYP_VOID, new GenCondition(GenCondition.CodeKind.EQ),
                value, constant);
            codeGen.genCodeForTreeNode(tree);

            var instructions = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(instructions[^1].idIns(), Is.EqualTo(expectedBranch));
        });
    }

    [Test]
    public static void JumpCompareIntegerHandleForwardsDebugMetadata()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var trueTarget = new BasicBlock(null, null);
            trueTarget.SetFlags(BBF_HAS_LABEL);
            var falseTarget = new BasicBlock(null, null);
            falseTarget.SetFlags(BBF_HAS_LABEL);
            var block = new BasicBlock(null, null);
            block.SetCond(new FlowEdge(block, trueTarget, null), new FlowEdge(block, falseTarget, null));
            block.Next = falseTarget;
            compiler.compCurBB = block;
            var value = Register(compiler, TYP_LONG, REG_S0);
            var constant = new GenTreeIntCon(TYP_LONG, 0x1234) {
                Flags = GTF_ICON_CLASS_HDL,
                IsContained = true,
            };
            var expectedFlags = constant.Flags;
            Assert.That(constant.ImmedValNeedsReloc(compiler), Is.True);
            if (TestConfiguration.IsDebug)
            {
                constant.TargetHandle = (nint)0x4321;
                Assert.That(constant.TargetHandle, Is.EqualTo((nint)0x4321));
            }

            var tree = new GenTreeOpCC(GT_JCMP, TYP_VOID, new GenCondition(GenCondition.CodeKind.EQ),
                value, constant);
            codeGen.genCodeForTreeNode(tree);

            var instructions = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(instructions[0].idIns(), Is.EqualTo(INS_bl));
            var debugInfo = instructions[0].idDebugOnlyInfo();
            if (TestConfiguration.IsDebug)
            {
                var requiredInfo = debugInfo ?? throw new AssertionException("Missing handle metadata.");
                Assert.That(requiredInfo.idMemCookie, Is.EqualTo((nint)0x4321));
                Assert.That(requiredInfo.idFlags, Is.EqualTo(expectedFlags));
            }
            else if (debugInfo is not null)
            {
                Assert.That(debugInfo.idMemCookie, Is.Zero);
                Assert.That(debugInfo.idFlags, Is.EqualTo(GTF_EMPTY));
            }
        });
    }
    [TestCase(GenCondition.CodeKind.EQ)]
    [TestCase(GenCondition.CodeKind.SGT)]
    [TestCase(GenCondition.CodeKind.ULE)]
    public static void JumpCompareDispatchPreservesRiscVConditionalBranchBoundary(
        GenCondition.CodeKind conditionCode)
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var trueTarget = new BasicBlock(null, null);
            var falseTarget = new BasicBlock(null, null);
            trueTarget.SetFlags(BBF_HAS_LABEL);
            falseTarget.SetFlags(BBF_HAS_LABEL);
            var block = new BasicBlock(null, null);
            block.SetCond(new FlowEdge(block, trueTarget, null), new FlowEdge(block, falseTarget, null));
            compiler.compCurBB = block;
            var first = Register(compiler, TYP_LONG, REG_S0);
            var second = Register(compiler, TYP_LONG, REG_S1);
            var tree = new GenTreeOpCC(GT_JCMP, TYP_VOID, new GenCondition(conditionCode), first, second);
            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);

            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }
    [Test]
    public static void SimdInstructionOptionsPreserveTheLoongArchNyiBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var failure = Assert.Throws<FatalJitException>(() =>
                codeGen.genGetSimdInsOptLoongArch64(EA_16BYTE, TYP_SIMD16));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdUpperSavePreservesTheLoongArchNyiBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaTable[0].Type = TYP_SIMD16;
            var source = compiler.gtNewLclvNode(TYP_SIMD16, 0);
            var node = new GenTreeIntrinsic(TYP_SIMD16, source, NamedIntrinsic.NI_SIMD_UpperSave, null);

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSimdUpperSave(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdUpperRestorePreservesTheLoongArchNyiBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaTable[0].Type = TYP_SIMD16;
            var source = compiler.gtNewLclvNode(TYP_SIMD16, 0);
            var node = new GenTreeIntrinsic(TYP_SIMD16, source, NamedIntrinsic.NI_SIMD_UpperRestore, null);

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSimdUpperRestore(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }
    [Test]
    public static void HelperCallGenerationReachesTheTargetCallRecordingBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            if (Configuration.TARGET_RISCV64)
            {
                var emitter = codeGen.Emitter;
                var initialInstructionCount = CurrentInstructionBuffer(emitter)?.Count ?? 0;
                var initialGroupSize = CurrentInstructionGroupSize(emitter);
                var failure = CaptureFatalJitException(
                    () => codeGen.genEmitHelperCall(CORINFO_HELP_ASSIGN_REF, 0, EA_PTRSIZE));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, RiscVRecorderDebugBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                WithHelperLookup(compiler, () => codeGen.genEmitHelperCall(CORINFO_HELP_ASSIGN_REF, 0, EA_PTRSIZE));
                AssertLoongArchInstruction(codeGen, INS_jirl);
            }
        });
    }

    [TestCase(true, false, false, 0x1234)]
    [TestCase(false, false, false, 0x1234)]
    [TestCase(false, true, true, 0x1234)]
    [TestCase(false, true, false, 0x1234)]
    [TestCase(false, false, false, 0x1ABC)]
    public static void IndirectHelperLookupPreservesRiscVAddressBoundaries(
        bool useRelocation,
        bool useRelocationHint,
        bool enablePcRelAddr,
        int helperAddress)
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.getHelperFtn = &GetHelperFtn;
            vtable.getRelocTypeHint = &GetRelocTypeHint;
            var context = new HelperContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
                Address = (void*)helperAddress,
                RelocHint = useRelocationHint ? CorInfoReloc.RELATIVE32 : CorInfoReloc.NONE,
            };
            compiler.info.compCompHnd = &context.JitInfo;
            compiler.info.compMatchedVM = true;
            compiler.opts.compReloc = useRelocation;
            if (TestConfiguration.IsDebug)
            {
                TestConfiguration.SetCompEnablePCRelAddr(compiler, enablePcRelAddr);
            }
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(() =>
                codeGen.genEmitHelperCall(CORINFO_HELP_ASSIGN_REF, 0, EA_PTRSIZE));

            var addressInRange = useRelocation ||
                (useRelocationHint && (!TestConfiguration.IsDebug || enablePcRelAddr));
            if (addressInRange)
            {
                Assert.That(failure, Is.Null);
                Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 2));
                Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize + 12));
                var descriptor = instructionBuffer[initialInstructionCount];
                Assert.That(descriptor.idIns(), Is.EqualTo(INS_ld));
                Assert.That(descriptor.idReg1(), Is.EqualTo(REG_DEFAULT_HELPER_CALL_TARGET));
                Assert.That(descriptor.idReg2(), Is.EqualTo(REG_DEFAULT_HELPER_CALL_TARGET));
                Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RISCV64_RELOC));
                Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
                Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo((nint)context.Address));
                Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_jalr));
            }
            else
            {
                var address = (nint)context.Address;
                var lo12 = unchecked((address << (64 - 12)) >> (64 - 12));
                var immediate = unchecked(address - lo12);
                var loadImmediateCount = Emitter.emitLoadImmediate(
                    false, EA_PTRSIZE, REG_NA, immediate);
                Assert.That(failure, Is.Null);
                Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 3));
                Assert.That(CurrentInstructionGroupSize(emitter),
                    Is.EqualTo(initialGroupSize + (loadImmediateCount * 4) + 8));
                var immediateDescriptor = instructionBuffer[initialInstructionCount];
                Assert.That(immediateDescriptor.idReg1(), Is.EqualTo(REG_DEFAULT_HELPER_CALL_TARGET));
                Assert.That(immediateDescriptor.idCodeSize(), Is.EqualTo((uint)(loadImmediateCount * 4)));
                var loadDescriptor = instructionBuffer[initialInstructionCount + 1];
                Assert.That(loadDescriptor.idIns(), Is.EqualTo(INS_ld));
                Assert.That(loadDescriptor.idReg1(), Is.EqualTo(REG_DEFAULT_HELPER_CALL_TARGET));
                Assert.That(loadDescriptor.idReg2(), Is.EqualTo(REG_DEFAULT_HELPER_CALL_TARGET));
                Assert.That(loadDescriptor.idSmallCns(), Is.EqualTo(unchecked((int)lo12)));
                Assert.That(loadDescriptor.idCodeSize(), Is.EqualTo(4u));
                Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_jalr));
            }
        });
    }

    [Test]
    public static void ZicondSelectDispatchReachesRiscVInstructionRecordingBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zicond);
            compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zicond);
            compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zicond);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var condition = Register(compiler, TYP_INT, REG_S0);
            var trueValue = Register(compiler, TYP_INT, REG_S1);
            var falseValue = new GenTreeIntCon(TYP_INT, 0) { IsContained = true };
            var tree = new GenTreeConditional(GT_SELECT, TYP_INT, condition, trueValue, falseValue)
            {
                RegNum = REG_S2,
            };

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void FunctionEntryDispatchReachesTheInstructionGroupRecordingBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var tree = new GenTree(GT_FTN_ENTRY, TYP_I_IMPL) { RegNum = REG_S0 };
            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.genCodeForTreeNode(tree);
                Assert.That(RecordedInstructions(codeGen.Emitter), Is.Not.Empty);
            }
            else
            {
                var emitter = codeGen.Emitter;
                var descriptors = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialCount = descriptors.Count;
                var initialSize = CurrentInstructionGroupSize(emitter);

                Assert.DoesNotThrow(() => codeGen.genCodeForTreeNode(tree));

                Assert.That(descriptors.Count, Is.GreaterThan(initialCount));
                Assert.That(CurrentInstructionGroupSize(emitter), Is.GreaterThan(initialSize));
            }
        });
    }

    [Test]
    public static void NonlocalJumpDispatchPreservesTailCallStateAtTheRecorderBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            List<Emitter.instrDesc>? instructionBuffer = null;
            var initialInstructionCount = 0;
            var initialGroupSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialInstructionCount = instructionBuffer.Count;
                initialGroupSize = CurrentInstructionGroupSize(emitter);
            }

            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var operand = Register(compiler, TYP_I_IMPL, REG_S0);
            var tree = new GenTreeUnOp(GT_NONLOCAL_JMP, TYP_VOID, operand);

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForTreeNode(tree);
                AssertLoongArchInstruction(codeGen, INS_jirl);
            }
            Assert.That(codeGen.HasTailCalls, Is.True);
        });
    }

    [TestCase(GT_XADD)]
    [TestCase(GT_XCHG)]
    [TestCase(GT_XORR)]
    [TestCase(GT_XAND)]
    public static void LockedInstructionDispatchReachesTheTargetBoundary(genTreeOps oper)
    {
        Assume.That(Configuration.TARGET_RISCV64 || oper is GT_XADD or GT_XCHG);

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            List<Emitter.instrDesc>? instructionBuffer = null;
            var initialInstructionCount = 0;
            var initialGroupSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialInstructionCount = instructionBuffer.Count;
                initialGroupSize = CurrentInstructionGroupSize(emitter);
            }

            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var address = Register(compiler, TYP_BYREF, REG_S0);
            var data = Register(compiler, TYP_INT, REG_S1);
            var tree = new GenTreeIndir(oper, TYP_INT, address, data) { RegNum = REG_S2 };

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForTreeNode(tree));
                Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
            }
        });
    }

    [TestCase(TYP_LONG, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_INT, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_LONG, "unimplemented on LOONGARCH64 yet")]
    public static void CompareExchangeDispatchPreservesTargetAtomicBoundaries(
        var_types comparandType,
        string? expectedBoundary)
    {
        Assume.That(
            Configuration.TARGET_RISCV64
                ? expectedBoundary == RiscVRecorderDebugBoundary
                : expectedBoundary != RiscVRecorderDebugBoundary);

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            List<Emitter.instrDesc>? instructionBuffer = null;
            var initialInstructionCount = 0;
            var initialGroupSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialInstructionCount = instructionBuffer.Count;
                initialGroupSize = CurrentInstructionGroupSize(emitter);
            }

            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            codeGen.GCInfo.gcRegPtrSetInit();
            codeGen.GCInfo.gcVarPtrSetInit();

            var address = Register(compiler, TYP_BYREF, REG_S0);
            var value = Register(compiler, TYP_LONG, REG_S1);
            var comparand = Register(compiler, comparandType, REG_S2);
            var tree = new GenTreeCmpXchg(TYP_LONG, address, value, comparand) { RegNum = REG_S4 };
            var internalRegisters = regMaskTP.CreateFromRegNum(REG_S3, REG_S3.SingleTypeMask);
            if (comparandType is TYP_INT)
            {
                internalRegisters |= regMaskTP.CreateFromRegNum(REG_S5, REG_S5.SingleTypeMask);
            }
            codeGen.InternalRegisters.Add(tree, internalRegisters);

            if (Configuration.TARGET_RISCV64)
            {
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForTreeNode(tree));
                Assert.That(failure?.ErrorCode, Is.EqualTo(FatalJitErrorCode.UnimplementedOnLOONGARCH64Yet));
                if (TestConfiguration.IsDebug)
                {
                    Assert.That(failure?.Message, Does.Contain(expectedBoundary));
                }
            }
        });
    }

    [Test]
    public static void SimdInstructionOptionsPreserveTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var failure = Assert.Throws<FatalJitException>(() =>
                codeGen.genGetSimdInsOptRiscV64(EA_16BYTE, TYP_SIMD16));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdOpcodeLookupPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var failure = Assert.Throws<FatalJitException>(() =>
                codeGen.getOpForSIMDIntrinsic(0, TYP_INT));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdIntrinsicInitializationPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicInit(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdIntrinsicMultiInitializationPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicInitN(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdUnaryIntrinsicPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicUnOp(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdWidenPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicWiden(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdNarrowPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicNarrow(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdBinaryIntrinsicPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicBinOp(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdGetItemPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicGetItem(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdSetItemPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicSetItem(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdRelationalIntrinsicPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicRelOp(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }

    [Test]
    public static void SimdDotProductIntrinsicPreservesTheRiscVNyiBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64 && Configuration.FEATURE_SIMD);

        WithCodeGen((_, codeGen) =>
        {
            var node = new GenTreeVecCon(TYP_SIMD16);
            var failure = Assert.Throws<FatalJitException>(() => codeGen.genSIMDIntrinsicDotProduct(node));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        });
    }
    [Test]
    public static void CompareExchangeRetryBranchStopsAtTheTargetConditionalBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var target = new BasicBlock(null, null);
            target.SetFlags(BBF_HAS_LABEL);
            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var failure = CaptureFatalJitException(
                () => codeGen.Emitter.emitIns_J_cond_la(INS_bnez, target, REG_S3));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1] as Emitter.instrDescJmp
                ?? throw new AssertionException("Expected a jump descriptor.");
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_bnez));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_S3));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_ZERO));
        });
    }

    [Test]
    public static void ReturnTrapDispatchStopsAtTheTargetConditionalBranchBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var data = Register(compiler, TYP_I_IMPL, REG_S0);
            var tree = new GenTreeUnOp(GT_RETURNTRAP, TYP_VOID, data);

            if (Configuration.TARGET_RISCV64)
            {
                var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialInstructionCount = instructionBuffer.Count;
                var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                WithHelperLookup(compiler, () => codeGen.genCodeForTreeNode(tree));
                AssertLoongArchInstruction(codeGen, INS_jirl);
            }
        });
    }

    [Test]
    public static void ReturnTrapRelocatedAddressStopsAtTheTargetEmitterBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            codeGen.Emitter.emitIns_R_AI(INS_bl, EA_PTR_DSP_RELOC, REG_S3, 0);
            var descriptor = RecordedInstructions(codeGen.Emitter)[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_bl));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_LOONGARCH64_RELOC));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
        });
    }

    [Test]
    public static void ReturnTrapHelperAddressLoadUsesImmediateFallback()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
                emitter.emitIns_R_R_Addr(INS_ld, EA_PTRSIZE, REG_S3, REG_S3, null));

            Assert.That(failure, Is.Null);
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 2));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize + 8));
            var loadDescriptor = instructionBuffer[^1];
            Assert.That(loadDescriptor.idIns(), Is.EqualTo(INS_ld));
            Assert.That(loadDescriptor.idReg1(), Is.EqualTo(REG_S3));
            Assert.That(loadDescriptor.idReg2(), Is.EqualTo(REG_S3));
            Assert.That(loadDescriptor.idSmallCns(), Is.Zero);
            Assert.That(loadDescriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [Test]
    public static void JumpTableAddressRecordingUsesTheTargetEmitterContract()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var fieldHandle = Compiler.eeFindJitDataOffs(0);
            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.Emitter.emitIns_R_CLoongArch64(INS_bl, EA_PTRSIZE, REG_S0, REG_NA, fieldHandle, 0);
                var descriptor = RecordedInstructions(codeGen.Emitter)[^1];
                Assert.That(descriptor.idIns(), Is.EqualTo(INS_bl));
                Assert.That(descriptor.idAddr().iiaFieldHnd == fieldHandle, Is.True);
                Assert.That(descriptor.idIsBound(), Is.True);
            }
            else
            {
                var emitter = codeGen.Emitter;
                var instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialInstructionCount = instructionBuffer.Count;
                var initialGroupSize = CurrentInstructionGroupSize(emitter);
                const string? expectedBoundary = RiscVRecorderDebugBoundary;

                var failure = CaptureFatalJitException(() => emitter.emitIns_R_C(
                    INS_addi, EA_PTRSIZE, REG_S0, REG_NA, fieldHandle));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

                var descriptor = instructionBuffer[^1];
                Assert.That(descriptor.idIns(), Is.EqualTo(INS_addi));
                Assert.That(descriptor.idReg1(), Is.EqualTo(REG_S0));
                Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RC));
                Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
                Assert.That(descriptor.idIsBound(), Is.True);
                Assert.That(descriptor.idAddr().iiaFieldHnd == fieldHandle, Is.True);
                Assert.That(CurrentInstructionGroupSize(emitter),
                    Is.EqualTo(initialGroupSize + (failure is null ? 8 : 0)));
            }
        });
    }

    [Test]
    public static void LocalVariableStoreRecordsImmediateConstant()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            List<Emitter.instrDesc>? instructionBuffer = null;
            var initialInstructionCount = 0;
            var initialGroupSize = 0;
            if (Configuration.TARGET_RISCV64)
            {
                instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                initialInstructionCount = instructionBuffer.Count;
                initialGroupSize = CurrentInstructionGroupSize(emitter);
            }

            compiler.lvaTable[0].Type = TYP_INT;
            var constant = new GenTreeIntCon(TYP_INT, 12) { IsContained = true };
            var tree = new GenTreeLclVar(TYP_INT, 0, constant)
            {
                RegNum = Configuration.TARGET_LOONGARCH64 ? REG_NA : REG_S0,
            };

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = null;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForStoreLclVar(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForStoreLclVar(tree);
                AssertLoongArchInstruction(codeGen, INS_st_w);
            }
        });
    }

    [Test]
    public static void LocalHeapDispatchReachesTheTargetEmitterBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;
            compiler.compLocallocUsed = true;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;
            var size = new GenTreeIntCon(TYP_I_IMPL, 16) { IsContained = true };
            var tree = compiler.gtNewUnaryNode(GT_LCLHEAP, TYP_I_IMPL, size);
            tree.RegNum = REG_S0;

            if (Configuration.TARGET_RISCV64)
            {
                var failure = CaptureFatalJitException(() => codeGen.genLclHeap(tree));
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genLclHeap(tree);
                AssertLoongArchInstruction(codeGen, INS_addi_d);
            }
        });
    }

    [TestCase(GT_NEG, TYP_INT)]
    [TestCase(GT_NOT, TYP_INT)]
    [TestCase(GT_NEG, TYP_FLOAT)]
    [TestCase(GT_NEG, TYP_DOUBLE)]
    public static void UnaryCodegenReachesTheTargetInstructionBoundary(genTreeOps oper, var_types type)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 || type is not (TYP_FLOAT or TYP_DOUBLE));

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;

            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var isFloating = type is TYP_FLOAT or TYP_DOUBLE;
            GenTree operand = isFloating
                ? compiler.gtNewDconNode(type, 1.0)
                : compiler.gtNewIconNode(type, 1);
            operand.RegNum = isFloating ? REG_F0 : REG_S0;
            var tree = compiler.gtNewUnaryNode(oper, type, operand);
            tree.RegNum = isFloating ? REG_F2 : REG_S1;

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForNegNot(tree.AsUnOp()));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForNegNot(tree.AsUnOp());
                var expected = oper == GT_NOT ? INS_not :
                    type == TYP_FLOAT ? INS_fneg_s :
                    type == TYP_DOUBLE ? INS_fneg_d : INS_neg;
                AssertLoongArchInstruction(codeGen, expected);
            }
        });
    }

    [TestCase(TYP_FLOAT, TYP_DOUBLE)]
    [TestCase(TYP_DOUBLE, TYP_FLOAT)]
    public static void FloatingWidthCastReachesTheLoongArchTwoRegisterBoundary(var_types sourceType, var_types targetType)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var source = compiler.gtNewDconNode(sourceType, 1.0);
            source.RegNum = REG_F0;
            var cast = new GenTreeCast(targetType, source, false, targetType) { RegNum = REG_F1 };

            codeGen.genFloatToFloatCast(cast);
            AssertLoongArchInstruction(codeGen, sourceType == TYP_FLOAT ? INS_fcvt_d_s : INS_fcvt_s_d);
        });
    }

    [TestCase(GT_BSWAP, TYP_INT)]
    [TestCase(GT_BSWAP16, TYP_INT)]
    [TestCase(GT_BSWAP, TYP_LONG)]
    public static void ByteSwapCodegenReachesTheTargetInstructionBoundary(genTreeOps oper, var_types type)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;
            if (Configuration.TARGET_RISCV64)
            {
                compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zbb);
                compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zbb);
                compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zbb);
            }

            var operand = compiler.gtNewIconNode(type, 1);
            operand.RegNum = REG_S0;
            var tree = compiler.gtNewUnaryNode(oper, type, operand);
            tree.RegNum = REG_S1;

            if (Configuration.TARGET_RISCV64)
            {
                var failure = CaptureFatalJitException(() => codeGen.genCodeForBswap(tree));
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForBswap(tree);
                var expected = oper == GT_BSWAP16 ? INS_revb_4h :
                    type == TYP_LONG ? INS_revb_d : INS_revb_2w;
                AssertLoongArchInstruction(codeGen, expected);
            }
        });
    }

    [TestCase(GT_DIV, TYP_DOUBLE)]
    [TestCase(GT_UDIV, TYP_LONG)]
    public static void DivisionCodegenReachesTheTargetInstructionBoundary(genTreeOps oper, var_types type)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;

            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var isFloating = type is TYP_FLOAT or TYP_DOUBLE;
            GenTree dividend = isFloating
                ? compiler.gtNewDconNode(type, 1.0)
                : compiler.gtNewLconNode(7);
            GenTree divisor = isFloating
                ? compiler.gtNewDconNode(type, 2.0)
                : compiler.gtNewLconNode(3);

            dividend.RegNum = isFloating ? REG_F0 : REG_S0;
            divisor.RegNum = isFloating ? REG_F1 : REG_S1;

            var tree = compiler.gtNewBinaryNode(oper, type, dividend, divisor);
            tree.RegNum = isFloating ? REG_F2 : REG_S2;
            if (oper is GT_UDIV)
            {
                tree.Flags |= GenTreeFlags.GTF_DIV_MOD_NO_BY_ZERO;
            }

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForDivMod(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForDivMod(tree);
                AssertLoongArchInstruction(codeGen, oper == GT_DIV ? INS_fdiv_d : INS_div_du);
            }
        });
    }

    [TestCase(TYP_INT, TYP_FLOAT, false)]
    [TestCase(TYP_LONG, TYP_DOUBLE, false)]
    [TestCase(TYP_UINT, TYP_FLOAT, true)]
    [TestCase(TYP_ULONG, TYP_DOUBLE, true)]
    public static void IntToFloatCastDispatchReachesTheTargetInstructionBoundary(
        var_types sourceType, var_types destinationType, bool isUnsigned)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var source = Register(compiler, sourceType, REG_S0);
            var cast = new GenTreeCast(destinationType, source, isUnsigned, destinationType)
            {
                RegNum = REG_F0,
            };

            if (Configuration.TARGET_RISCV64)
            {
                var failure = CaptureFatalJitException(() => codeGen.genCodeForCast(cast));
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForCast(cast);
                var expected = destinationType == TYP_DOUBLE ? INS_ffint_d_l :
                    isUnsigned ? INS_ffint_s_l : INS_ffint_s_w;
                AssertLoongArchInstruction(codeGen, expected);
            }
        });
    }

    [TestCase(TYP_FLOAT, TYP_INT, false)]
    [TestCase(TYP_DOUBLE, TYP_LONG, false)]
    [TestCase(TYP_FLOAT, TYP_UINT, true)]
    [TestCase(TYP_DOUBLE, TYP_ULONG, true)]
    public static void FloatToIntCastDispatchReachesTheTargetInstructionBoundary(
        var_types sourceType, var_types destinationType, bool isUnsigned)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var source = compiler.gtNewDconNode(sourceType, 1.5);
            source.RegNum = REG_F0;

            var cast = new GenTreeCast(destinationType, source, fromUnsigned: false, destinationType)
            {
                RegNum = REG_S0,
            };

            if (Configuration.TARGET_RISCV64)
            {
                codeGen.InternalRegisters.Add(cast, regMaskTP.CreateFromRegNum(REG_S2, REG_S2.SingleTypeMask));

                var failure = CaptureFatalJitException(() => codeGen.genCodeForCast(cast));
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForCast(cast);
                var expected = sourceType == TYP_FLOAT ? INS_ftintrz_w_s :
                    destinationType is TYP_LONG or TYP_ULONG ? INS_ftintrz_l_d : INS_ftintrz_w_d;
                AssertLoongArchInstruction(codeGen, expected);
            }
        });
    }

    [TestCase(TYP_FLOAT)]
    [TestCase(TYP_DOUBLE)]
    public static void CkfiniteDispatchReachesTheTargetInstructionBoundary(var_types type)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;
            if (Configuration.TARGET_RISCV64)
            {
                compiler.opts.compDbgCode = true;
            }
            else
            {
                var block = compiler.compCurBB ?? throw new AssertionException("Missing current block.");
                var helper = compiler.fgGetExcptnTarget(SpecialCodeKind.SCK_ARITH_EXCPN, block);
                helper.acdUsed = true;
                helper.acdStkLvlInit = true;
                helper.acdDstBlk = new BasicBlock(null, null);
                helper.acdDstBlk.SetFlags(BBF_THROW_HELPER | BBF_HAS_LABEL);
            }

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            var operand = compiler.gtNewDconNode(type, -0.0);
            operand.RegNum = REG_F0;

            var tree = compiler.gtNewUnaryNode(GT_CKFINITE, type, operand);
            tree.RegNum = REG_F1;
            var internalRegister = Configuration.TARGET_LOONGARCH64 ? REG_R21 : REG_S2;
            codeGen.InternalRegisters.Add(
                tree, regMaskTP.CreateFromRegNum(internalRegister, internalRegister.SingleTypeMask));

            if (Configuration.TARGET_RISCV64)
            {
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                const string? expectedBoundary = null;
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForTreeNode(tree);
                AssertLoongArchInstruction(codeGen, type == TYP_FLOAT ? INS_bstrpick_w : INS_bstrpick_d);
                AssertLoongArchInstruction(codeGen, INS_beq);
            }
        });
    }

    [Test]
    public static void IntegerCompareDispatchRecordsImmediateComparison()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var op1 = Register(compiler, TYP_LONG, REG_S0);
            var op2 = new GenTreeIntCon(TYP_LONG, 5) { IsContained = true };
            var tree = compiler.gtNewBinaryNode(GT_LT, TYP_INT, op1, op2);
            tree.RegNum = REG_S1;

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForTreeNode(tree);
                AssertLoongArchInstruction(codeGen, INS_slti);
            }
        });
    }

    [TestCase(TYP_FLOAT)]
    [TestCase(TYP_DOUBLE)]
    public static void FloatingCompareDispatchRecordsUnorderedCompare(var_types type)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = Configuration.TARGET_RISCV64
                ? CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.")
                : null;
            var initialInstructionCount = instructionBuffer?.Count ?? 0;
            var initialGroupSize = Configuration.TARGET_RISCV64
                ? CurrentInstructionGroupSize(emitter)
                : 0;

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var op1 = compiler.gtNewDconNode(type, 1.0);
            op1.RegNum = REG_F0;
            var op2 = compiler.gtNewDconNode(type, 2.0);
            op2.RegNum = REG_F1;
            var tree = compiler.gtNewBinaryNode(GT_LT, TYP_INT, op1, op2);
            tree.RegNum = REG_S1;
            tree.Flags |= GTF_RELOP_NAN_UN;

            if (Configuration.TARGET_RISCV64)
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
            else
            {
                codeGen.genCodeForTreeNode(tree);
                AssertLoongArchInstruction(codeGen, type == TYP_FLOAT ? INS_fcmp_cult_s : INS_fcmp_cult_d);
            }
        });
    }

    [Test]
    public static void Simd12LocalVariableStoreStopsAtTheTargetBoundary()
    {
        Assume.That(Configuration.FEATURE_SIMD);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaTable[0].Type = TYP_SIMD12;
            var zero = new GenTreeIntCon(TYP_INT, 0) { IsContained = true };
            var tree = new GenTreeLclVar(TYP_SIMD12, 0, zero) { RegNum = REG_NA };

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForStoreLclVar(tree));

            var expectedBoundary = Configuration.TARGET_LOONGARCH64
                ? "LoongArch64 SIMD12 local-store recording is not ported."
                : "RISC-V SIMD12 local-store recording is not ported.";
            Assert.That(failure?.Message, Does.Contain(expectedBoundary));
        });
    }

    [TestCase(true, FatalJitErrorCode.BlockCopyDestinationAddressModeRequiresABase)]
    [TestCase(false, FatalJitErrorCode.BlockCopySourceAddressModeRequiresABase)]
    public static void BlockCopyAddressModeRequiresBase(
        bool missingDestinationBase, FatalJitErrorCode expectedErrorCode)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

        WithCodeGen((compiler, codeGen) =>
        {
            var address = new GenTreeAddrMode(
                TYP_BYREF, Register(compiler, TYP_BYREF, REG_S0), null, 0, 8)
            {
                IsContained = true,
                BaseAddress = null,
            };

            GenTree destination;
            GenTree source;
            if (missingDestinationBase)
            {
                destination = address;
                source = new GenTreeIntCon(TYP_INT, 0)
                {
                    IsContained = true,
                };
            }
            else
            {
                destination = Register(compiler, TYP_BYREF, REG_S0);
                source = new GenTreeIndir(GT_IND, TYP_STRUCT, address)
                {
                    IsContained = true,
                };
            }

            var block = new GenTreeBlk(TYP_STRUCT, destination, source, new ClassLayout(8))
            {
                _kind = GenTreeBlk.BlkOpKindUnroll,
            };
            var failure = Assert.Throws<InvalidOperationException>(() => codeGen.genCodeForCpBlkUnrollLoongArch64(block));

            Assert.That(failure?.Message,
                Is.EqualTo(FatalJitException.GetOptionalFailureMessage(expectedErrorCode)));
        });
    }

    [Test]
    public static void IndirectStorePreservesVolatileBarrierBeforeTargetRecording()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var address = Register(compiler, TYP_BYREF, REG_S0);
            var data = Register(compiler, TYP_INT, REG_S1);
            var store = new GenTreeStoreInd(TYP_INT, address, data)
            {
                Flags = GTF_IND_VOLATILE,
            };
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.genCodeForStoreInd(store);
                AssertLoongArchInstruction(codeGen, INS_dbar);
                AssertLoongArchInstruction(codeGen, INS_st_w);
            }
            else
            {
                var emitter = codeGen.Emitter;
                var instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialInstructionCount = instructionBuffer.Count;
                var initialGroupSize = CurrentInstructionGroupSize(emitter);
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForStoreInd(store));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

                var barrier = instructionBuffer[initialInstructionCount];
                Assert.That(barrier.idIns(), Is.EqualTo(INS_fence));
                Assert.That(barrier.idAddr().iiaInstrEncode, Is.EqualTo(0x0330000Fu));
                if (!TestConfiguration.IsDebug)
                {
                    var storeInstruction = instructionBuffer[initialInstructionCount + 1];
                    Assert.That(storeInstruction.idIns(), Is.EqualTo(INS_sw));
                }
            }
        });
    }

    [Test]
    public static void IndirectLoadReachesTheTargetRecordingBoundary()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var address = Register(compiler, TYP_BYREF, REG_S0);
            var load = new GenTreeIndir(GT_IND, TYP_INT, address) { RegNum = REG_S1 };
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForIndir(load));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(8, false, 1)]
    [TestCase(0x12345, true, 2)]
    [TestCase(-0x12345, true, 2)]
    public static void ContainedAddressModeLoadRecordsTheExpectedInstructionSequence(
        int offset,
        bool requiresTemporary,
        int minimumInstructionCount)
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var baseAddress = Register(compiler, TYP_BYREF, REG_S0);
            var address = new GenTreeAddrMode(TYP_BYREF, baseAddress, null, 1, offset)
            {
                IsContained = true,
            };
            var load = new GenTreeIndir(GT_IND, TYP_INT, address) { RegNum = REG_S1 };
            if (requiresTemporary)
            {
                codeGen.InternalRegisters.Add(
                    load, regMaskTP.CreateFromRegNum(REG_A1, REG_A1.SingleTypeMask));
            }

            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() =>
                RiscVCodeGenPortTests.EmitTargetLoadStoreOp(emitter, INS_lw, EA_4BYTE, REG_S1, load));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            if (!TestConfiguration.IsDebug)
            {
                Assert.That(instructionBuffer.Count - initialInstructionCount,
                    Is.GreaterThanOrEqualTo(minimumInstructionCount));
            }
        });
    }

    [TestCase(8, 1)]
    [TestCase(0x12345, 2)]
    public static void ContainedAbsoluteAddressLoadUsesImmediateOrMaterialization(
        int addressValue,
        int minimumInstructionCount)
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var address = new GenTreeIntCon(TYP_I_IMPL, addressValue) { IsContained = true };
            var load = new GenTreeIndir(GT_IND, TYP_INT, address) { RegNum = REG_S1 };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() =>
                RiscVCodeGenPortTests.EmitTargetLoadStoreOp(emitter, INS_lw, EA_4BYTE, REG_S1, load));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            if (!TestConfiguration.IsDebug)
            {
                Assert.That(instructionBuffer.Count - initialInstructionCount,
                    Is.GreaterThanOrEqualTo(minimumInstructionCount));
            }
        });
    }

    [Test]
    public static void ContainedAbsoluteAddressStoreUsesAnInternalAddressRegister()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var address = new GenTreeIntCon(TYP_I_IMPL, 0x12345) { IsContained = true };
            var data = new GenTreePhysReg(REG_S1, TYP_INT) { RegNum = REG_S1 };
            var store = new GenTreeStoreInd(TYP_INT, address, data);
            codeGen.InternalRegisters.Add(
                store, regMaskTP.CreateFromRegNum(REG_A1, REG_A1.SingleTypeMask));
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() =>
                RiscVCodeGenPortTests.EmitTargetLoadStoreOp(emitter, INS_sw, EA_4BYTE, REG_S1, store));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            if (!TestConfiguration.IsDebug)
            {
                Assert.That(instructionBuffer.Count - initialInstructionCount, Is.GreaterThan(1));
            }
        });
    }

    [Test]
    public static void RelocatableContainedAddressLoadUsesTheRelocationDescriptor()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.getRelocTypeHint = &GetRelocTypeHint;
            var context = new HelperContext
            {
                JitInfo = new ICorJitInfo { lpVtbl = &vtable },
                Address = (void*)0x1234,
                RelocHint = CorInfoReloc.RELATIVE32,
            };
            compiler.info.compCompHnd = &context.JitInfo;
            compiler.info.compMatchedVM = true;
            compiler.opts.compReloc = true;
            if (TestConfiguration.IsDebug)
            {
                TestConfiguration.SetCompEnablePCRelAddr(compiler, true);
            }
            var address = compiler.gtNewIconHandleNode((nint)context.Address, GTF_ICON_CONST_PTR);
            address.IsContained = true;
            var load = new GenTreeIndir(GT_IND, TYP_INT, address) { RegNum = REG_S1 };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() =>
                RiscVCodeGenPortTests.EmitTargetLoadStoreOp(emitter, INS_lw, EA_4BYTE, REG_S1, load));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            if (!TestConfiguration.IsDebug)
            {
                Assert.That(instructionBuffer.Count - initialInstructionCount, Is.EqualTo(1));
            }
        });
    }
    [Test]
    public static void IndexAddressRecordsRiscVImmediateInstruction()
    {
        Assume.That(Configuration.TARGET_RISCV64);

        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var baseAddress = Register(compiler, TYP_REF, REG_S0);
            var index = Register(compiler, TYP_INT, REG_S1);
            var tree = new GenTreeIndexAddr(
                baseAddress, index, TYP_INT, NO_CLASS_HANDLE, new ValueSize(1), 8, 16, boundsCheck: false)
            {
                RegNum = REG_A0,
            };
            codeGen.InternalRegisters.Add(
                tree, regMaskTP.CreateFromRegNum(REG_A1, REG_A1.SingleTypeMask));
            codeGen.GCInfo.gcMarkRegPtrVal(REG_S0, TYP_REF);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForIndexAddr(tree));
            AssertRiscVRecorderOutcome(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }
    [Test]
    public static void IndirectStoreReachesTheTargetRecordingBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var address = Register(compiler, TYP_BYREF, REG_S0);
            var data = Register(compiler, TYP_INT, REG_S1);
            var store = new GenTreeStoreInd(TYP_INT, address, data);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.genCodeForStoreInd(store);
                AssertLoongArchInstruction(codeGen, INS_st_w);
            }
            else
            {
                const string? expectedBoundary = RiscVRecorderDebugBoundary;
                var emitter = codeGen.Emitter;
                var instructionBuffer = CurrentInstructionBuffer(emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialInstructionCount = instructionBuffer.Count;
                var initialGroupSize = CurrentInstructionGroupSize(emitter);
                var failure = CaptureFatalJitException(() => codeGen.genCodeForStoreInd(store));
                AssertRiscVRecorderOutcome(
                    codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            }
        });
    }

    [Test]
    public static void GcIndirectStorePreservesWriteBarrierHelperDispatch()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var address = Register(compiler, TYP_BYREF, REG_WRITE_BARRIER_DST);
            var data = Register(compiler, TYP_REF, REG_WRITE_BARRIER_SRC);
            var store = new GenTreeStoreInd(TYP_REF, address, data)
            {
                Flags = GTF_IND_TGT_HEAP,
            };
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            if (Configuration.TARGET_LOONGARCH64)
            {
                ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
                vtable.Base.getHelperFtn = &GetHelperFtn;
                var context = new HelperContext
                {
                    JitInfo = new ICorJitInfo { lpVtbl = &vtable },
                    Address = (void*)0x1234,
                };
                compiler.info.compCompHnd = &context.JitInfo;
                compiler.info.compMatchedVM = true;
                compiler.opts.compReloc = true;
                codeGen.genCodeForStoreInd(store);
                AssertLoongArchInstruction(codeGen, INS_jirl);
            }
            else
            {
                var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                    ?? throw new AssertionException("Missing current instruction buffer.");
                var initialCount = descriptors.Count;
                var failure = CaptureFatalJitException(() => codeGen.genCodeForStoreInd(store));

                Assert.That(failure, Is.Null);
                Assert.That(descriptors.Count, Is.GreaterThan(initialCount));
            }
        });
    }

    [Test]
    public static void Simd12IndirectStoreRetainsTheTargetDependencyBoundary()
    {
        Assume.That(Configuration.FEATURE_SIMD);

        WithCodeGen((compiler, codeGen) =>
        {
            var address = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 0);
            var data = new GenTreeVecCon(TYP_SIMD12);
            var store = new GenTreeStoreInd(TYP_SIMD12, address, data);

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForStoreInd(store));

            var expectedBoundary = Configuration.TARGET_LOONGARCH64
                ? "LoongArch64 SIMD12 indirect stores are not ported."
                : "RISC-V64 SIMD12 indirect stores are not ported.";
            Assert.That(failure?.Message, Does.Contain(expectedBoundary));
        });
    }

    [Test]
    public static void Simd12IndirectLoadRetainsTheTargetDependencyBoundary()
    {
        Assume.That(Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD);

        WithCodeGen((compiler, codeGen) =>
        {
            var address = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 0);
            var load = new GenTreeIndir(GT_IND, TYP_SIMD12, address);

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForIndir(load));

            Assert.That(failure?.Message, Does.Contain("LoongArch64 SIMD12 indirect loads are not ported."));
        });
    }

    private static GenTreeIntCon Register(Compiler compiler, var_types type, regNumber reg)
    {
        var node = compiler.gtNewIconNode(type, 7);
        node.RegNum = reg;
        return node;
    }

    private static void WithHelperLookup(Compiler compiler, Action action)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.getHelperFtn = &GetHelperFtn;
        var context = new HelperContext
        {
            JitInfo = new ICorJitInfo { lpVtbl = &vtable },
            Address = (void*)0x1234,
        };
        var previousHandle = compiler.info.compCompHnd;
        var previousMatched = compiler.info.compMatchedVM;
        var previousReloc = compiler.opts.compReloc;
        compiler.info.compCompHnd = &context.JitInfo;
        compiler.info.compMatchedVM = true;
        compiler.opts.compReloc = true;
        try
        {
            action();
        }
        finally
        {
            compiler.info.compCompHnd = previousHandle;
            compiler.info.compMatchedVM = previousMatched;
            compiler.opts.compReloc = previousReloc;
        }
    }

    private static void WithCodeGen(Action<Compiler, CodeGen> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        compiler.lvaCount = 1;
        compiler.lvaTable = [new LclVarDsc()];
        compiler.lvaTrackedCount = 1;
        compiler.lvaTrackedCountInSizeTUnits = 1;
        if (Configuration.TARGET_LOONGARCH64)
        {
            compiler.lvaOutgoingArgSpaceVar = BAD_VAR_NUM;
            compiler.lvaTable[0].Type = TYP_INT;
            compiler.lvaTable[0].lvOnFrame = true;
        }
        compiler.eeInfoInitialized = true;
        compiler.eeInfo.osPageSize = 4096;
        compiler.lvaOutgoingArgSpaceSize.Value = 0;
        compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
        compiler.compCurBB = new BasicBlock(null, null);
        JitTls.Compiler = compiler;

        try
        {
            var codeGen = new CodeGen(compiler);
            compiler.codeGen = codeGen;
            codeGen.GCInfo.gcRegPtrSetInit();
            codeGen.GCInfo.gcVarPtrSetInit();

            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            codeGen.RegSet.rsClearRegsModified();
            codeGen.Emitter.emitBegCG(compiler, default);
            codeGen.Emitter.Init();
            codeGen.Emitter.emitBegFN(false, TestConfiguration.IsDebug);

            if (Configuration.TARGET_LOONGARCH64)
            {
                codeGen.RegSet.rsSetRegsModified(new regMaskTP(SRBM_CALLEE_SAVED_LOONGARCH64));
                compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            }

            action(compiler, codeGen);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    private static void WithFunclet(
        int outgoingArgSpaceSize, Action<Compiler, CodeGen, BasicBlock> action)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            compiler.lvaMonAcquired = BAD_VAR_NUM;
            compiler.lvaResumedIndicator = BAD_VAR_NUM;
            compiler.lvaAsyncThreadObjectVar = BAD_VAR_NUM;
            compiler.lvaAsyncExecutionContextVar = BAD_VAR_NUM;
            compiler.lvaAsyncSynchronizationContextVar = BAD_VAR_NUM;
            compiler.lvaOutgoingArgSpaceSize.ResetWritePhase();
            compiler.lvaOutgoingArgSpaceSize.Value = outgoingArgSpaceSize;
            compiler.compHndBBtabCount = 1;
            compiler.compFuncInfos = [new FuncInfoDsc { funKind = FuncKind.FUNC_ROOT, uwi = new UnwindInfo() }];
            compiler.compFuncInfoCount = 1;
            compiler.fgFuncletsCreated = true;
            compiler.funCurrentFunc().GetUnwindInfo().InitUnwindInfo(compiler, null, null);

            var block = new BasicBlock(null, null)
            {
                CatchType = bbCatchType.BBCT_FINALLY,
                HndIndex = 0,
            };
            compiler.compHndBBtab = [
                new EHblkDsc {
                    ebdTyp = bbCatchType.BBCT_FINALLY,
                    ebdHndBeg = block,
                    ebdHndLast = block,
                },
            ];
            compiler.compCurBB = block;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;

            action(compiler, codeGen, block);
        });
    }

    private static FatalJitException? CaptureFatalJitException(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (FatalJitException exception)
        {
            return exception;
        }
    }

    private struct AsyncResumeInfoContext
    {
        public ICorJitInfo JitInfo;
        public CORINFO_METHOD_STRUCT_* Method;
        public void* EntryPoint;
        public int Queries;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_METHOD_STRUCT_* GetAsyncResumptionStub(ICorJitInfo* self, void** entryPoint)
    {
        var context = (AsyncResumeInfoContext*)self;
        context->Queries++;
        *entryPoint = context->EntryPoint;

        return context->Method;
    }

    [UnmanagedCallersOnly]
    private static void AsyncResumeStub()
    {
    }

    private static void AssertLoongArchInstruction(CodeGen codeGen, instruction expected)
    {
        var buffer = RecordedInstructions(codeGen.Emitter);
        Assert.That(buffer.Exists(descriptor => descriptor.idIns() == expected), Is.True,
            $"Expected {expected} in the instruction buffer. Recorded {string.Join(", ", buffer.ConvertAll(descriptor => descriptor.idIns()))}.");
    }

    private static void AssertRiscVRecorderOutcome(
        CodeGen codeGen,
        FatalJitException? failure,
        string? expectedBoundary,
        int initialInstructionCount,
        int initialGroupSize)
    {
        var emitter = codeGen.Emitter;
        Assert.That(RecordedInstructions(emitter).Count, Is.GreaterThan(initialInstructionCount), failure?.ToString());

        if (expectedBoundary is null or RiscVRecorderDebugBoundary)
        {
            Assert.That(failure, Is.Null);
            Assert.That(RecordedInstructionSize(emitter), Is.GreaterThan(initialGroupSize));
        }
        else
        {
            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
            Assert.That(failure?.Message, Does.Contain(expectedBoundary));
        }
    }

    private static List<Emitter.instrDesc> RecordedInstructions(Emitter emitter)
    {
        var currentGroup = CurrentGroup(emitter);
        var instructions = new List<Emitter.instrDesc>();
        for (var group = FirstGroup(emitter); group is not null; group = group.igNext)
        {
            if (ReferenceEquals(group, currentGroup))
            {
                if (CurrentInstructionBuffer(emitter) is { } currentBuffer)
                {
                    instructions.AddRange(currentBuffer);
                }
            }
            else if (group.igData is { } groupData)
            {
                instructions.AddRange(groupData);
            }
        }

        return instructions;
    }

    private static int RecordedInstructionSize(Emitter emitter)
    {
        var currentGroup = CurrentGroup(emitter);
        var size = 0;
        for (var group = FirstGroup(emitter); group is not null; group = group.igNext)
        {
            size = ReferenceEquals(group, currentGroup)
                ? unchecked(size + CurrentInstructionGroupSize(emitter))
                : unchecked(size + group.igSize);
        }

        return size;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIG")]
    private static extern ref insGroup? CurrentGroup(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitIGlist")]
    private static extern ref insGroup? FirstGroup(Emitter emitter);

    private struct HelperContext
    {
        public ICorJitInfo JitInfo;
        public void* Address;
        public CorInfoReloc RelocHint;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetHelperFtn(ICorJitInfo* self, CorInfoHelpFunc helper,
        CORINFO_CONST_LOOKUP* lookup, CORINFO_METHOD_STRUCT_** method)
    {
        var context = (HelperContext*)self;
        lookup->accessType = IAT_PVALUE;
        lookup->addr = context->Address;

    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoReloc GetRelocTypeHint(ICorJitInfo* self, void* address)
    {
        var context = (HelperContext*)self;
        return context->RelocHint;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGfreeBase")]
    private static extern ref List<Emitter.instrDesc>? CurrentInstructionBuffer(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGsize")]
    private static extern ref int CurrentInstructionGroupSize(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "treeLifeUpdater")]
    private static extern ref TreeLifeUpdater? LifeUpdater(CodeGen codeGen);

}
