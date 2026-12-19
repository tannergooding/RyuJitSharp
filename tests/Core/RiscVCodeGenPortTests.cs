// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using NUnit.Framework;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.BasicBlockFlags;
using static RyuJitSharp.CorJitResult;
using static RyuJitSharp.ManagedInstructionSet;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.GenTreeBlk;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.gtCallTypes;
using static RyuJitSharp.instruction;
using static RyuJitSharp.insOpts;
using static RyuJitSharp.BarrierKind;
using static RyuJitSharp.emitJumpKind;
using static RyuJitSharp.EmitCallType;
using static RyuJitSharp.NamedIntrinsic;
using static RyuJitSharp.regMask;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

internal static unsafe class RiscVCodeGenPortTests
{
    [SetUp]
    public static void RequireRiscV64Target()
    {
        Assume.That(Configuration.TARGET_RISCV64, "This fixture requires the RISC-V 64-bit target.");
    }

    private const string RiscVRecorderDebugBoundary = "Instruction sanity checking outside AMD64 is not ported.";

    internal static void EmitTargetLoadStoreOp(
        Emitter emitter,
        instruction ins,
        emitAttr attr,
        regNumber dataReg,
        GenTreeIndir indir)
    {
        if (Configuration.TARGET_RISCV64)
        {
            emitter.emitInsLoadStoreOpRiscV64(ins, attr, dataReg, indir);
        }
        else
        {
            emitter.emitInsLoadStoreOpLoongArch64(ins, attr, dataReg, indir);
        }
    }

    [Test]
    public static void ReservedRegisterSelectionReturnsT6()
    {
        WithCodeGen((_, codeGen) =>
        {
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);

            Assert.That(codeGen.rsGetRsvdReg(), Is.EqualTo(REG_OPT_RSVD_RISCV64));
        });
    }

    [Test]
    public static void GcInfoPublicationReachesTheRiscVEncoderBoundary()
    {
        WithCodeGen((_, codeGen) =>
        {
            var failure = Assert.Throws<PlatformNotSupportedException>(() =>
                codeGen.genCreateAndStoreGCInfo(16, 4, 4));

            Assert.That(
                failure?.Message,
                Is.EqualTo(ExpectedFatalMessage(
                    FatalJitErrorCode.OnlyTheAMD64GCInfoEncodingIsImplemented,
                    "Only the AMD64 GC info encoding is implemented.")));
        });
    }

    [Test]
    public static void SmallDescriptorSizeTakesPrecedenceOverInstructionOptions()
    {
        WithCodeGen((_, codeGen) =>
        {
            var descriptor = new DescriptorSizeProbe();
            descriptor.idInsOpt(INS_OPTS_RISCV64_I);
            descriptor.idSetIsSmallDsc();

            Assert.That(DescriptorSize(codeGen.Emitter, descriptor), Is.EqualTo(8));
        });
    }

    [TestCase(INS_OPTS_JUMP, 48)]
    [TestCase(INS_OPTS_RISCV64_C, 16)]
    [TestCase(INS_OPTS_RC, 16)]
    [TestCase(INS_OPTS_RL, 16)]
    [TestCase(INS_OPTS_RISCV64_RELOC, 16)]
    [TestCase(INS_OPTS_NONE, 16)]
    [TestCase(INS_OPTS_RISCV64_I, 88)]
    public static void DescriptorSizeMatchesRiscVInstructionOptions(insOpts options, int expectedSize)
    {
        WithCodeGen((_, codeGen) =>
        {
            var descriptor = new DescriptorSizeProbe();
            descriptor.idInsOpt(options);

            Assert.That(DescriptorSize(codeGen.Emitter, descriptor), Is.EqualTo(expectedSize));
        });
    }

    [Test]
    public static void LargeCallDescriptorUsesNativeRiscVSize()
    {
        WithCodeGen((_, codeGen) =>
        {
            var descriptor = new DescriptorSizeProbe();
            descriptor.idInsOpt(INS_OPTS_RISCV64_C);
            descriptor.idSetIsLargeCall();

            Assert.That(DescriptorSize(codeGen.Emitter, descriptor), Is.EqualTo(56));
        });
    }

    [Test]
    public static void UnexpectedDescriptorOptionFails()
    {
        WithCodeGen((_, codeGen) =>
        {
            var descriptor = new DescriptorSizeProbe();
            descriptor.idInsOpt((insOpts)63);

            var failure = CaptureFatalJitException(() => DescriptorSize(codeGen.Emitter, descriptor));
            var expectedResult = TestConfiguration.IsDebug
                ? CORJIT_RECOVERABLEERROR
                : CORJIT_INTERNALERROR;
            Assert.That(failure?.Result, Is.EqualTo(expectedResult));
        });
    }

    [TestCase(INS_sd, 16, false, REG_RISCV64_NA)]
    [TestCase(INS_sw, 2048, true, REG_RISCV64_NA)]
    [TestCase(INS_sh, 16, false, REG_RISCV64_A2)]
    public static void StackStoresRecordRiscVFrameBasesAndOffsets(
        instruction ins, int offset, bool framePointerBased, regNumber tempReg)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased, 32);
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);

            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
                emitter.emitIns_S_R_R(ins, EA_8BYTE, REG_A0, tempReg, 0, offset));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var expectedImmediate = tempReg == REG_RISCV64_NA ? 32 + offset : offset;
            var frameReg = framePointerBased ? REG_FPBASE : REG_SPBASE;
            var finalDescriptor = descriptors[^1];
            Assert.That(finalDescriptor.idIns(), Is.EqualTo(ins));
            Assert.That(finalDescriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(finalDescriptor.idReg2(),
                Is.EqualTo(Emitter.isValidSimm12(expectedImmediate)
                    ? tempReg == REG_RISCV64_NA ? frameReg : tempReg
                    : REG_OPT_RSVD_RISCV64));
            Assert.That(finalDescriptor.idIsLclVar(), Is.True);
            Assert.That(finalDescriptor.idAddr().iiaLclVar.lvaVarNum(), Is.Zero);
            Assert.That(finalDescriptor.idAddr().iiaLclVar.lvaOffset(), Is.EqualTo(unchecked((uint)offset)));

            if (Emitter.isValidSimm12(expectedImmediate))
            {
                Assert.That(finalDescriptor.idAddr().iiaInstrEncode,
                    Is.EqualTo(ExpectedStoreEncoding(ins, REG_A0,
                        tempReg == REG_RISCV64_NA ? frameReg : tempReg, expectedImmediate)));
            }
            else
            {
                Assert.That(descriptors.Skip(initialCount).Select(descriptor => descriptor.idIns()),
                    Is.EqualTo((instruction[])[INS_lui, INS_add, ins]));
                Assert.That(finalDescriptor.idAddr().iiaInstrEncode,
                    Is.EqualTo(ExpectedStoreEncoding(ins, REG_A0, REG_OPT_RSVD_RISCV64, expectedImmediate & 0xFFF)));
                Assert.That(CurrentInstructionGroupSize(emitter),
                    Is.EqualTo(initialSize + descriptors.Skip(initialCount).Sum(descriptor => (int)descriptor.idCodeSize())));
            }
        });
    }

    [Test]
    public static void SpilledIntegralConstantUsesRaWhileLargeStoreAddressUsesReservedRegister()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 2048);
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);
            var value = compiler.gtNewIconNode(TYP_LONG, 7);
            value.IsContained = true;
            var store = new GenTreeLclVar(TYP_LONG, 0, value) { RegNum = REG_RISCV64_NA };
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(codeGen.Emitter);

            var failure = CaptureFatalJitException(() => codeGen.genCodeForStoreLclVarRiscV64(store));
            AssertRiscVInstructionBoundary(
                codeGen, failure, RiscVRecorderDebugBoundary, initialCount, initialSize);

            var emitted = RecordedInstructions(codeGen.Emitter).Skip(initialCount).ToArray();
            Assert.That(emitted[0].idIns(), Is.EqualTo(INS_addi));
            Assert.That(emitted[0].idReg1(), Is.EqualTo(REG_RISCV64_RA));
            Assert.That(emitted[0].idSmallCns(), Is.EqualTo(7));
            Assert.That(emitted[^1].idIns(), Is.EqualTo(INS_sd));
            Assert.That(emitted[^1].idReg1(), Is.EqualTo(REG_RISCV64_RA));
            Assert.That(emitted[^1].idReg2(), Is.EqualTo(REG_OPT_RSVD_RISCV64));
        });
    }

    [Test]
    public static void MultiRegisterLocalLoadReadsItsStackHome()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 0);
            var load = compiler.gtNewLclvNode(TYP_LONG, 0);
            load.RegNum = REG_RISCV64_A2;
            load.Flags |= GTF_VAR_MULTIREG;

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;

            codeGen.genCodeForTreeNode(load);

            Assert.That(descriptors.Count, Is.EqualTo(initialCount + 1));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_ld));
            Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_RISCV64_A2));
            Assert.That(descriptors[^1].idAddr().iiaLclVar.lvaVarNum(), Is.Zero);
        });
    }

    [Test]
    public static void StoreLclVarsDispatchesToRiscVCodeGen()
    {
        Assume.That(Configuration.FEATURE_MULTIREG_RET);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaCount = 2;
            compiler.info.compLocalsCount = 2;
            compiler.lvaTable =
            [
                new() { Type = TYP_LONG },
                new() { Type = TYP_LONG },
            ];

            var source = new GenTreeCall(TYP_STRUCT);
            var returnType = new ReturnTypeDesc();
            ReturnTypes(ref returnType)[0] = TYP_LONG;
            ReturnTypes(ref returnType)[1] = TYP_LONG;
            source._returnTypeDesc = returnType;
            source.SetRegNumByIdx(REG_RISCV64_A0, 0);
            source.SetRegNumByIdx(REG_RISCV64_A1, 1);

            var store = compiler.gtNewStoreLclVarsNode(source,
            [
                new GenTreeStoreLclVars.Destination { LclNum = 0, RegNum = REG_RISCV64_A2 },
                new GenTreeStoreLclVars.Destination { LclNum = 1, RegNum = REG_RISCV64_A3 },
            ]);
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(codeGen.Emitter);

            Assert.DoesNotThrow(() => codeGen.genCodeForTreeNode(store));

            Assert.That(descriptors.Count, Is.EqualTo(initialCount + 2));
            Assert.That(descriptors[^2].idReg1(), Is.EqualTo(REG_RISCV64_A2));
            Assert.That(descriptors[^2].idReg2(), Is.EqualTo(REG_RISCV64_A0));
            Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_RISCV64_A3));
            Assert.That(descriptors[^1].idReg2(), Is.EqualTo(REG_RISCV64_A1));
            Assert.That(RiscVCodeGenPortTests.CurrentInstructionGroupSize(codeGen.Emitter), Is.GreaterThan(initialSize));
        });
    }

    [Test]
    public static void MultiRegisterLocalVariableStoreDispatchesToRiscVCodeGen()
    {
        Assume.That(Configuration.FEATURE_MULTIREG_RET);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.lvaCount = 3;
            compiler.info.compLocalsCount = 3;
            compiler.lvaEnregMultiRegVars = true;
            compiler.lvaTrackedCount = 2;
            compiler.lvaTrackedToVarNum = [1, 2];
            compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
            compiler.lvaTable =
            [
                new()
                {
                    Type = TYP_STRUCT,
                    Layout = new ClassLayout(16),
                    lvIsMultiRegDest = true,
                    lvPromoted = true,
                    lvFieldLclStart = 1,
                    lvFieldCnt = 2,
                },
                new() { Type = TYP_LONG, lvIsStructField = true, lvTracked = true, lvLRACandidate = true, _varIndex = 0 },
                new() { Type = TYP_LONG, lvIsStructField = true, lvTracked = true, lvLRACandidate = true, _varIndex = 1 },
            ];
            codeGen.GCInfo.gcTrkStkPtrLcls = VarSetOps.MakeEmpty(compiler);
            codeGen.GCInfo.gcVarPtrSetCur = VarSetOps.MakeEmpty(compiler);
            codeGen.initializeVariableLiveKeeper();

            var source = new GenTreeCall(TYP_STRUCT);
            source._returnTypeDesc.InitializeReturnType(
                compiler,
                TYP_LONG,
                null,
                CorInfoCallConvExtension.Managed);
            ReturnTypes(ref source._returnTypeDesc)[1] = TYP_LONG;
            source.SetRegNumByIdx(REG_RISCV64_A0, 0);
            source.SetRegNumByIdx(REG_RISCV64_A1, 1);

            var store = new GenTreeLclVar(TYP_STRUCT, 0, source) { Flags = GTF_VAR_DEF };
            store.SetMultiRegStore();
            store.SetRegNumByIdx(REG_RISCV64_A2, 0);
            store.SetRegNumByIdx(REG_RISCV64_A3, 1);

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;

            codeGen.genCodeForTreeNode(store);

            Assert.That(descriptors.Count, Is.EqualTo(initialCount + 2));
            Assert.That(descriptors[^2].idReg1(), Is.EqualTo(REG_RISCV64_A2));
            Assert.That(descriptors[^2].idReg2(), Is.EqualTo(REG_RISCV64_A0));
            Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_RISCV64_A3));
            Assert.That(descriptors[^1].idReg2(), Is.EqualTo(REG_RISCV64_A1));
        });
    }

    [Test]
    public static void SameRegisterGcStorePublishesItsGcStateLabel()
    {
        WithCodeGen((_, codeGen) =>
        {
            codeGen.Interruptible = true;
            codeGen.GCInfo.gcRegGCrefSetCur = new(SRBM_A2);
            var data = new GenTreeIntCon(TYP_I_IMPL, 1);

            ReportSameRegGCStore(codeGen, TYP_REF, data, REG_RISCV64_A2, REG_RISCV64_A2);

            Assert.That(CurrentGcRefRegs(codeGen.Emitter), Is.EqualTo(SRBM_A2));
        });
    }

    [Test]
    public static void CompareExchangeExtendsTheReloadedSpilledComparand()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);
            codeGen.IsFramePointerUsed = false;
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            var spilledComparand = compiler.gtNewIconNode(TYP_INT, 7);
            spilledComparand.RegNum = REG_A6;
            spilledComparand.Flags |= GTF_SPILL;
            codeGen.RegSet.tmpInit();
            codeGen.RegSet.tmpBeginPreAllocateTemps();
            codeGen.RegSet.tmpPreAllocateTemps(TYP_INT, 1);
            var temp = codeGen.RegSet.tmpGetTemp(TYP_INT);
            temp.tdTempOffs = -32;
            codeGen.RegSet.tmpRlsTemp(temp);
            codeGen.RegSet.rsSpillTree(REG_A6, spilledComparand);

            var comparand = new GenTreeCopyOrReload(GT_RELOAD, TYP_INT, spilledComparand)
            {
                RegNum = REG_A7,
            };
            var tree = new GenTreeCmpXchg(
                TYP_LONG,
                new GenTreePhysReg(REG_A4, TYP_BYREF) { RegNum = REG_A4 },
                new GenTreePhysReg(REG_A5, TYP_LONG) { RegNum = REG_A5 },
                comparand)
            {
                RegNum = REG_A3,
            };
            codeGen.InternalRegisters.Add(
                tree,
                regMaskTP.CreateFromRegNum(REG_A0, REG_A0.SingleTypeMask) |
                regMaskTP.CreateFromRegNum(REG_A1, REG_A1.SingleTypeMask));

            var emitter = codeGen.Emitter;
            var initialCount = RecordedInstructions(emitter).Count;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForCmpXchg(tree));
            AssertRiscVInstructionBoundary(
                codeGen, failure, RiscVRecorderDebugBoundary, initialCount, CurrentInstructionGroupSize(emitter));

            var emitted = RecordedInstructions(emitter).Skip(initialCount).ToArray();
            var reloadIndex = Array.FindIndex(emitted, descriptor => descriptor.idIns() == INS_lw);
            var extensionIndex = Array.FindIndex(emitted, descriptor => descriptor.idIns() == INS_sext_w);
            Assert.Multiple(() =>
            {
                Assert.That(reloadIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(extensionIndex, Is.GreaterThan(reloadIndex));
                Assert.That(emitted[reloadIndex].idReg1(), Is.EqualTo(REG_A7));
                Assert.That(emitted[extensionIndex].idReg1(), Is.EqualTo(REG_A0));
                Assert.That(emitted[extensionIndex].idReg2(), Is.EqualTo(REG_A7));
            });
        });
    }

    [TestCase(INS_ld, 8, false, 32)]
    [TestCase(INS_lw, 16, true, 32)]
    [TestCase(INS_lbu, 2048, false, 32)]
    [TestCase(INS_lea, 8, true, 32)]
    [TestCase(INS_lea, 2048, true, 32)]
    public static void StackLoadsRecordRiscVFrameBasesAndOffsets(
        instruction ins, int offset, bool framePointerBased, int baseOffset)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased, baseOffset);
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);

            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
                emitter.emitIns_R_S(ins, EA_8BYTE, REG_A0, 0, offset));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var imm = offset < 0 ? -offset - 8 : baseOffset + offset;
            var normalizedOffset = offset;
            var frameReg = framePointerBased ? REG_FPBASE : REG_SPBASE;
            var finalDescriptor = descriptors[^1];
            Assert.That(finalDescriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(finalDescriptor.idIsLclVar(), Is.True);
            Assert.That(finalDescriptor.idAddr().iiaLclVar.lvaVarNum(), Is.Zero);
            Assert.That(finalDescriptor.idAddr().iiaLclVar.lvaOffset(),
                Is.EqualTo(unchecked((uint)normalizedOffset)));

            if (Emitter.isValidSimm12(imm))
            {
                Assert.That(finalDescriptor.idIns(), Is.EqualTo(ins is INS_lea ? INS_addi : ins));
                Assert.That(finalDescriptor.idAddr().iiaInstrEncode,
                    Is.EqualTo(ExpectedLoadEncoding(ins is INS_lea ? INS_addi : ins, REG_A0, frameReg, imm)));
            }
            else
            {
                Assert.That(descriptors.Skip(initialCount).Select(descriptor => descriptor.idIns()),
                    Is.EqualTo(ins is INS_lea
                        ? (instruction[])[INS_lui, INS_addi, INS_add]
                        : [INS_lui, INS_add, ins]));
                var expectedCode = ins is INS_lea
                    ? Emitter.emitInsCodeRiscV64(INS_add) |
                        (unchecked((uint)REG_A0) << 7) |
                        (unchecked((uint)frameReg) << 15) |
                        (unchecked((uint)REG_OPT_RSVD_RISCV64) << 20)
                    : ExpectedLoadEncoding(ins, REG_A0, REG_OPT_RSVD_RISCV64, imm & 0xFFF);
                Assert.That(finalDescriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
                Assert.That(CurrentInstructionGroupSize(emitter),
                    Is.EqualTo(initialSize + descriptors.Skip(initialCount).Sum(descriptor => (int)descriptor.idCodeSize())));
            }
        });
    }

    [TestCase(INS_lui, 0x12345, 0x12345537u)]
    [TestCase(INS_auipc, -1, 0xFFFFF517u)]
    [TestCase(INS_jal, 2048, 0x0010056Fu)]
    public static void RegisterImmediateRecordingEncodesRiscVUpperImmediates(
        instruction ins, int immediate, uint expectedEncoding)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
                emitter.emitIns_R_I(ins, EA_PTRSIZE, REG_A0, immediate, INS_OPTS_NONE));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var descriptor = descriptors[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedEncoding));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [TestCase(TYP_INT, -2048, null, true)]
    [TestCase(TYP_INT, 2047, null, true)]
    [TestCase(TYP_BYREF, 42, null, true)]
    [TestCase(TYP_INT, -2049, null, true)]
    [TestCase(TYP_LONG, 2048, null, true)]
    public static void IntegerConstantNodeDispatchPreservesRiscVImmediateRecordingBoundary(
        var_types type,
        long immediate,
        string? expectedBoundary,
        bool recordsDescriptor)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var constant = compiler.gtNewIconNode(type, unchecked((nint)immediate));
            constant.RegNum = REG_A0;

            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            FatalJitException? failure = null;
            try
            {
                codeGen.genCodeForTreeNode(constant);
            }
            catch (FatalJitException exception)
            {
                failure = exception;
            }

            if (expectedBoundary is null or RiscVRecorderDebugBoundary)
            {
                Assert.That(failure, Is.Null);
            }
            else
            {
                Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
                Assert.That(failure?.Message, Does.Contain(expectedBoundary));
            }

            Assert.That(instructionBuffer.Count,
                Is.EqualTo(initialInstructionCount + (recordsDescriptor ? 1 : 0)));
            if (!recordsDescriptor)
            {
                Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
                return;
            }

            var descriptor = instructionBuffer[^1];
            var instructionCount = Emitter.emitLoadImmediate(
                false, descriptor.idOpSize(), REG_NA, unchecked((nint)immediate));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo((uint)(instructionCount * 4)));
            Assert.That(descriptor.idIns(), Is.Not.EqualTo(INS_invalid));
            Assert.That(CurrentInstructionGroupSize(emitter),
                Is.EqualTo(initialGroupSize + (failure is null ? instructionCount * 4 : 0)));
        });
    }

    [Test]
    public static void IntegerHandleConstantDoesNotRequireReleaseDebugData()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var constant = new GenTreeIntCon(TYP_I_IMPL, 0x1234) {
                Flags = GTF_ICON_CLASS_HDL,
                RegNum = REG_A0,
            };
            Assert.That(constant.ImmedValNeedsReloc(compiler), Is.True);
            if (TestConfiguration.IsDebug)
            {
                constant.TargetHandle = (nint)0x4321;
            }

            codeGen.genCodeForTreeNode(constant);

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors, Has.Count.EqualTo(1));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptors[0].idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptors[0].idReg2(), Is.EqualTo(REG_A0));
            Assert.That(descriptors[0].idInsOpt(), Is.EqualTo(INS_OPTS_RISCV64_RELOC));
            Assert.That(descriptors[0].idCodeSize(), Is.EqualTo(8u));
        });
    }

    [Test]
    public static void GenCallRecordsDirectRiscVCall()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            codeGen.GCInfo.gcVarPtrSetCur = VarSetOps.MakeEmpty(compiler);
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var call = new GenTreeCall(TYP_VOID)
            {
                _callSig = new StrongBox<CORINFO_SIG_INFO>(new CORINFO_SIG_INFO { numArgs = 0 }),
                _callType = CT_USER_FUNC,
                _callMethHnd = (CORINFO_METHOD_STRUCT_*)0x4000,
                _directCallAddress = (void*)0x1234,
                _returnType = TYP_VOID,
            };
            var failure = CaptureFatalJitException(() => codeGen.genCall(call));

            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(instructionBuffer, Has.Count.EqualTo(1), failure?.ToString());

            var descriptor = instructionBuffer[0];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_jalr));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8));
            Assert.That(descriptor.idIsCall(), Is.True);
            Assert.That(descriptor.idIsCallRegPtr(), Is.False);
            Assert.That(descriptor.idIsDspReloc(), Is.True);
            Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo((nint)0x1235));
            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialGroupSize + 8));
        });
    }

    [Test]
    public static void EmitterRecordsRelocatableRiscVDirectCallWithoutTargetRegister()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var parameters = new EmitCallParams
            {
                callType = EC_FUNC_TOKEN,
                ireg = REG_RISCV64_NA,
                addr = (void*)0x1234,
                ptrVars = VarSetOps.MakeEmpty(compiler),
            };
            var failure = CaptureFatalJitException(() => codeGen.Emitter.emitIns_Call(in parameters));

            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(instructionBuffer, Has.Count.EqualTo(1), failure?.ToString());

            var descriptor = instructionBuffer[0];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_jalr));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8));
            Assert.That(descriptor.idIsCall(), Is.True);
            Assert.That(descriptor.idIsCallRegPtr(), Is.False);
            Assert.That(descriptor.idIsDspReloc(), Is.True);
            Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo((nint)0x1235));
            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialGroupSize + 8));
        });
    }

    [Test]
    public static void EmitterRecordsIndirectRiscVTailCall()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var parameters = new EmitCallParams
            {
                callType = EC_INDIR_R,
                ireg = REG_A0,
                isJump = true,
                ptrVars = VarSetOps.MakeEmpty(compiler),
            };
            var failure = CaptureFatalJitException(() => codeGen.Emitter.emitIns_Call(in parameters));

            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(instructionBuffer, Has.Count.EqualTo(1), failure?.ToString());

            var descriptor = instructionBuffer[0];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_jalr));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4));
            Assert.That(descriptor.idIsCall(), Is.True);
            Assert.That(descriptor.idIsCallRegPtr(), Is.True);
            Assert.That(descriptor.idIsNoGC(), Is.True);
            Assert.That(descriptor.idReg3(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idReg4(), Is.EqualTo(REG_R0));
            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialGroupSize + 4));
        });
    }

    [TestCase(EC_FUNC_TOKEN_INDIR)]
    [TestCase(EC_INDIR_ARD)]
    [TestCase(EC_COUNT)]
    public static void EmitterRejectsUnsupportedRiscVCallKinds(EmitCallType callType)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var parameters = new EmitCallParams
            {
                callType = callType,
                ireg = REG_A0,
                ptrVars = VarSetOps.MakeEmpty(compiler),
            };
            var failure = CaptureFatalJitException(() => codeGen.Emitter.emitIns_Call(in parameters));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.RISCVCallRecordingDoesNotSupportCallKindArgument,
                $"RISC-V call recording does not support call kind {callType}.");
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialGroupSize));
        });
    }

    [Test]
    public static void EmitterRejectsArm32RegisterRecordingOnRiscV()
    {
        WithCodeGen((_, codeGen) =>
        {
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var failure = CaptureFatalJitException(() => codeGen.Emitter.emitIns_R_R(
                INS_addi, EA_4BYTE, REG_A0, REG_A1, insFlags.INS_FLAGS_DONT_CARE));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.ARM32RegisterRegisterInstructionFlagsAreNotSupportedForThisTarget,
                "ARM32 register-register instruction flags are not supported for this target.");
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialGroupSize));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public static void FinallyCallsRecordRiscVLabelJumps(bool retless)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var target = CreateLabel();
            var block = CreateTransfer(BBJ_CALLFINALLY, target);
            if (retless)
            {
                block.SetFlags(BBF_RETLESS_CALL);
                block.Next = new BasicBlock(null, null);
            }
            else
            {
                var continuation = CreateLabel();
                var finallyReturn = CreateTransfer(BBJ_CALLFINALLYRET, continuation);
                finallyReturn.Next = CreateLabel();
                block.Next = finallyReturn;
            }

            compiler.compCurBB = block;
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() => codeGen.genCallFinally(block));

            var expectedJumpCount = 1;
            if (!retless)
            {
                expectedJumpCount = 2;
            }
            Assert.That(descriptors.Count, Is.EqualTo(initialCount + expectedJumpCount));
            Assert.That(descriptors[initialCount].idIns(), Is.EqualTo(INS_jal));
            Assert.That(descriptors[initialCount].idCodeSize(), Is.EqualTo(8u));
            if (!retless)
            {
                Assert.That(descriptors[initialCount + 1].idIns(), Is.EqualTo(INS_j));
                Assert.That(descriptors[initialCount + 1].idCodeSize(), Is.EqualTo(8u));
            }

            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(emitter),
                Is.EqualTo(initialSize + (retless ? 8 : 16)));
        });
    }

    private static BasicBlock CreateLabel()
    {
        var block = new BasicBlock(null, null);
        block.SetFlags(BBF_HAS_LABEL);

        return block;
    }

    private static BasicBlock CreateTransfer(BBKinds kind, BasicBlock target)
    {
        var block = new BasicBlock(null, null);
        block.SetKindAndTargetEdge(kind, new FlowEdge(block, target, null));

        return block;
    }

    [Test]
    public static void StackArgumentScalarUsesTheRiscVLocalStoreBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 0);
            compiler.lvaOutgoingArgSpaceVar = 0;
            compiler.lvaOutgoingArgSpaceSize.Value = TARGET_POINTER_SIZE;
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);
            var source = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var argument = new GenTreePutArgStk(TYP_VOID, source, null, 0, TARGET_POINTER_SIZE, false);
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(codeGen.Emitter);

            var failure = CaptureFatalJitException(() => codeGen.genPutArgStk(argument));

            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialSize + 4));
            Assert.That(descriptors.Count, Is.EqualTo(initialCount + 1));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_sd));
            Assert.That(descriptors[^1].idAddr().iiaLclVar.lvaVarNum(), Is.Zero);
            Assert.That(descriptors[^1].idAddr().iiaInstrEncode,
                Is.EqualTo(ExpectedStoreEncoding(INS_sd, REG_A0, REG_SPBASE, 0)));
        });
    }

    [Test]
    public static void StackArgumentStructCopiesItsSourceBeforeTheRiscVLocalStoreBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 0);
            compiler.lvaOutgoingArgSpaceVar = 0;
            compiler.lvaOutgoingArgSpaceSize.Value = 16;
            codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);
            var address = new GenTreePhysReg(REG_A0, TYP_BYREF) { RegNum = REG_A0 };
            var source = new GenTreeBlk(TYP_STRUCT, address, new ClassLayout(16)) { IsContained = true };
            var argument = new GenTreePutArgStk(TYP_VOID, source, null, 0, 16, false);
            codeGen.InternalRegisters.Add(argument,
                regMaskTP.CreateFromRegNum(REG_A1, REG_A1.SingleTypeMask));
            var instructionBuffer = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(codeGen.Emitter);

            var failure = CaptureFatalJitException(() => codeGen.genPutArgStk(argument));

            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.GreaterThan(initialGroupSize));
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 4));
            Assert.That(instructionBuffer.Skip(initialInstructionCount).Select(id => id.idIns()),
                Is.EqualTo((instruction[])[INS_ld, INS_sd, INS_ld, INS_sd]));
        });
    }

    private static void WithEpilog(Action<Compiler, CodeGen> action)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var group = codeGen.Emitter.emitCurIG
                ?? throw new AssertionException("Missing instruction group.");
            group.igFlags |= InsGroupFlags.Epilog;
            action(compiler, codeGen);
        });
    }

    [TestCase(INS_add, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, REG_RISCV64_A2, INS_none, 4)]
    [TestCase(INS_add, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_R0, REG_RISCV64_A1, INS_c_mv, 2)]
    [TestCase(INS_add, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A0, REG_RISCV64_A1, INS_c_add, 2)]
    [TestCase(INS_and, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A0, REG_RISCV64_A1, INS_c_and, 2)]
    [TestCase(INS_fadd_s, EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_FA1, REG_RISCV64_FA2, INS_none, 4)]
    [TestCase(INS_sc_w, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, REG_RISCV64_A2, INS_none, 4)]
    [TestCase(INS_lr_w, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, REG_RISCV64_R0, INS_none, 4)]
    public static void ThreeRegisterInstructionRecordsItsDescriptor(
        instruction ins,
        emitAttr attr,
        regNumber reg1,
        regNumber reg2,
        regNumber reg3,
        instruction compressedIns,
        int codeSize)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            FatalJitException? failure = null;
            try
            {
                emitter.emitIns_R_R_R(ins, attr, reg1, reg2, reg3);
            }
            catch (FatalJitException exception)
            {
                failure = exception;
            }

            Assert.That(failure, Is.Null);

            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 1));
            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idReg1(), Is.EqualTo(reg1));
            Assert.That(descriptor.idReg2(), Is.EqualTo(reg2));
            Assert.That(descriptor.idReg3(), Is.EqualTo(reg3));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo((uint)codeSize));
            Assert.That(descriptor.idAddr().iiaInstrEncode,
                Is.EqualTo(ExpectedThreeRegisterEncoding(ins, reg1, reg2, reg3, compressedIns)));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize + codeSize));
        });
    }

    [TestCase(INS_add, 0x00000033u)]
    [TestCase(INS_fadd_s, 0x00000053u)]
    [TestCase(INS_sc_w, 0x1800202Fu)]
    [TestCase(INS_c_mv, 0x00008002u)]
    public static void InstructionCodeMatchesTheRiscVOpcodeTable(instruction ins, uint expectedCode)
    {
        Assert.That(Emitter.emitInsCodeRiscV64(ins), Is.EqualTo(expectedCode));
    }

    [TestCase(INS_mov, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0x00058513u)]
    [TestCase(INS_sext_w, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0x0005851Bu)]
    [TestCase(INS_not, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0xFFF5C513u)]
    [TestCase(INS_clz, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0x60059513u)]
    [TestCase(INS_rev8, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0x6B85D513u)]
    [TestCase(INS_fmv_x_w, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_FA1, 0xE0058553u)]
    [TestCase(INS_fclass_d, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_FA1, 0xE2059553u)]
    [TestCase(INS_fcvt_wu_d, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_FA1, 0xC2159553u)]
    [TestCase(INS_fmv_d_x, EA_8BYTE, REG_RISCV64_FA0, REG_RISCV64_A1, 0xF2058553u)]
    [TestCase(INS_fcvt_s_w, EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_A1, 0xD005F553u)]
    [TestCase(INS_fcvt_d_w, EA_8BYTE, REG_RISCV64_FA0, REG_RISCV64_A1, 0xD2058553u)]
    [TestCase(INS_fcvt_s_d, EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_FA1, 0x4015F553u)]
    [TestCase(INS_fcvt_d_s, EA_8BYTE, REG_RISCV64_FA0, REG_RISCV64_FA1, 0x42058553u)]
    [TestCase(INS_fsqrt_s, EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_FA1, 0x5805F553u)]
    public static void RegisterRegisterInstructionRecordsItsDescriptor(
        instruction ins,
        emitAttr attr,
        regNumber reg1,
        regNumber reg2,
        uint expectedCode)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(() => emitter.emitIns_R_R(ins, attr, reg1, reg2));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idReg1(), Is.EqualTo(reg1));
            Assert.That(descriptor.idReg2(), Is.EqualTo(reg2));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [Test]
    public static void UnsupportedRegisterRegisterInstructionStopsBeforeRecording()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_R(INS_nop, EA_8BYTE, REG_A0, REG_A1));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.IllegalInstructionWithinRISCVTwoRegisterInstructionRecording,
                "Illegal instruction within RISC-V two-register instruction recording.");
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
        });
    }

    [TestCase(INS_fence, EA_4BYTE, 0x33, 0x0330000Fu)]
    [TestCase(INS_fence, EA_4BYTE, 0x23, 0x0230000Fu)]
    [TestCase(INS_fence, EA_4BYTE, 0x31, 0x0310000Fu)]
    [TestCase(INS_j, EA_4BYTE, 8, 0x0080006Fu)]
    [TestCase(INS_j, EA_4BYTE, -4, 0xFFDFF06Fu)]
    [TestCase(INS_j, EA_4BYTE, -1048576, 0x8000006Fu)]
    [TestCase(INS_j, EA_4BYTE, 1048574, 0x7FFFF06Fu)]
    public static void ImmediateOnlyInstructionRecordsItsDescriptor(
        instruction ins,
        emitAttr attr,
        int immediate,
        uint expectedCode)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_I(ins, attr, immediate));

            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [TestCase(BARRIER_FULL, 0x0330000Fu)]
    [TestCase(BARRIER_LOAD_ONLY, 0x0230000Fu)]
    [TestCase(BARRIER_STORE_ONLY, 0x0310000Fu)]
    public static void MemoryBarrierRecordsItsRiscVFence(BarrierKind barrierKind, uint expectedCode)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => codeGen.instGen_MemoryBarrier(barrierKind));

            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_fence));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [TestCase(EJ_jmp, INS_j)]
    [TestCase(EJ_RISCV64_eq, INS_beq)]
    [TestCase(EJ_RISCV64_ne, INS_bne)]
    public static void JumpKindMapsToItsRiscVInstruction(emitJumpKind jumpKind, instruction expectedInstruction)
    {
        Assert.That(Emitter.emitJumpKindToIns(jumpKind), Is.EqualTo(expectedInstruction));
    }

    [TestCase(EJ_jmp, EJ_jmp)]
    [TestCase(EJ_RISCV64_eq, EJ_RISCV64_ne)]
    [TestCase(EJ_RISCV64_ne, EJ_RISCV64_eq)]
    public static void JumpKindMapsToItsRiscVReverse(emitJumpKind jumpKind, emitJumpKind expectedReverse)
    {
        Assert.That(Emitter.emitReverseJumpKind(jumpKind), Is.EqualTo(expectedReverse));
    }

    [Test]
    public static void JumpGenerationRecordsRiscVLabelDescriptor()
    {
        WithCodeGen((_, codeGen) =>
        {
            var target = CreateLabel();
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(
                () => codeGen.inst_JMP(EJ_jmp, target));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var descriptor = descriptors[^1] as Emitter.instrDescJmp
                ?? throw new AssertionException("Expected a jump descriptor.");
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_j));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_ZERO));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_ZERO));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_JUMP));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That(descriptor.idjTarget, Is.SameAs(target));
            Assert.That(descriptor.idjIG, Is.SameAs(CurrentGroup(emitter)));
            Assert.That(CurrentJumpList(emitter), Is.SameAs(descriptor));
        });
    }

    [Test]
    public static void ConditionalJumpRecordingPreservesRiscVRegisters()
    {
        WithCodeGen((_, codeGen) =>
        {
            var target = CreateLabel();
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(
                () => emitter.emitIns_J_cond_la(INS_bne, target, REG_A0, REG_A1));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var descriptor = descriptors[^1] as Emitter.instrDescJmp
                ?? throw new AssertionException("Expected a jump descriptor.");
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_bne));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_A1));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_JUMP));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(12u));
            Assert.That(descriptor.idjTarget, Is.SameAs(target));
        });
    }

    [Test]
    public static void OneRegisterConditionalJumpUsesRiscVZeroRegister()
    {
        WithCodeGen((_, codeGen) =>
        {
            var target = CreateLabel();
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(
                () => emitter.emitIns_J_cond_la(INS_beqz, target, REG_A0));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var descriptor = descriptors[^1] as Emitter.instrDescJmp
                ?? throw new AssertionException("Expected a jump descriptor.");
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_beqz));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_ZERO));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(12u));
        });
    }

    [TestCase(INS_jal, 1_048_576, 4u, true, false)]
    [TestCase(INS_jal, 1_048_577, 8u, false, false)]
    [TestCase(INS_beq, 4_096, 4u, true, true)]
    [TestCase(INS_beq, 4_097, 8u, false, true)]
    [TestCase(INS_beq, 1_048_572, 8u, false, true)]
    [TestCase(INS_beq, 1_048_573, 12u, false, true)]
    public static void BackwardRiscVJumpsSelectExactBranchSizes(
        instruction ins,
        int sourceOffset,
        uint expectedSize,
        bool expectedShort,
        bool conditional)
    {
        WithCodeGen((_, codeGen) =>
        {
            var target = CreateLabel();
            var emitter = codeGen.Emitter;
            var targetGroup = CurrentGroup(emitter)
                ?? throw new AssertionException("Missing current instruction group.");
            target.bbEmitCookie = targetGroup;
            targetGroup.igOffs = 0;
            CurrentCodeOffset(emitter) = sourceOffset;

            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
            {
                if (conditional)
                {
                    emitter.emitIns_J_cond_la(ins, target, REG_A0, REG_A1);
                }
                else
                {
                    emitter.emitIns_J(ins, target);
                }
            });

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(codeGen, failure, expectedBoundary, initialCount, initialSize);

            var descriptor = descriptors[^1] as Emitter.instrDescJmp
                ?? throw new AssertionException("Expected a jump descriptor.");
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(expectedSize));
            Assert.That(descriptor.idjShort, Is.EqualTo(expectedShort));
            Assert.That(descriptor.idjKeepLong, Is.False);
            Assert.That(descriptor.idjTarget, Is.SameAs(target));
        });
    }

    [TestCaseSource(nameof(DebugOnlyTestCases))]
    public static void RiscVLongAddressModeKeepsBackwardJumpLong(bool isDebug)
    {
        Assert.That(isDebug, Is.True);

        WithCodeGen((compiler, codeGen) =>
        {
            compiler.compLongAddress = true;
            var target = CreateLabel();
            var emitter = codeGen.Emitter;
            var targetGroup = CurrentGroup(emitter)
                ?? throw new AssertionException("Missing current instruction group.");
            target.bbEmitCookie = targetGroup;
            targetGroup.igOffs = 0;
            CurrentCodeOffset(emitter) = 0;

            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() => emitter.emitIns_J(INS_jal, target));

            AssertRiscVInstructionBoundary(
                codeGen, failure, RiscVRecorderDebugBoundary, initialCount, initialSize);

            var descriptor = descriptors[^1] as Emitter.instrDescJmp
                ?? throw new AssertionException("Expected a jump descriptor.");
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That(descriptor.idjShort, Is.False);
            Assert.That(descriptor.idjKeepLong, Is.True);
        });
    }

    private static IEnumerable<TestCaseData> DebugOnlyTestCases()
    {
        if (!Configuration.TARGET_RISCV64)
        {
            yield break;
        }

        if (TestConfiguration.IsDebug)
        {
            yield return new TestCaseData(TestConfiguration.IsDebug);
        }
    }

    [Test]
    public static void InstructionClassificationIdentifiesGCRegisterWrites()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            Assert.Multiple(() =>
            {
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_nop), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_j), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_lea), Is.True);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_sw), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fsd), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fence), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_beq), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fld), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fmadd_s), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_csrrw), Is.True);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_ecall), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_feq_s), Is.True);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fmv_x_w), Is.True);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fcvt_w_s), Is.True);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_fadd_s), Is.False);
                Assert.That(emitter.emitInsMayWriteToGCRegRiscV64(INS_add), Is.True);
            });
        });
    }

    [Test]
    public static void UnhookedProfilerCallbacksDoNotRecordInstructions()
    {
        Assume.That(Configuration.PROFILING_SUPPORTED, "Profiler callback tests require profiling support.");

        WithProfilerCallbacks((compiler, codeGen) =>
        {
            var initRegZeroed = true;
            codeGen.genProfilingEnterCallback(REG_T0, ref initRegZeroed);
            codeGen.genProfilingLeaveCallback(CORINFO_HELP_PROF_FCN_LEAVE);

            Assert.That(CurrentInstructionBuffer(codeGen.Emitter), Is.Empty);
            Assert.That(initRegZeroed, Is.True);
            Assert.That(compiler.info.compProfilerCallback, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void HookedProfilerEntryPreparesArgumentsBeforeTheCallBoundary(bool indirect)
    {
        Assume.That(Configuration.PROFILING_SUPPORTED, "Profiler callback tests require profiling support.");

        WithProfilerCallbacks((compiler, codeGen) =>
        {
            ProfilerHookNeeded(compiler) = true;
            compiler.compProfilerMethHndIndirected = indirect;
            compiler.compProfilerMethHnd = (void*)0x12345678;
            var initRegZeroed = true;

            var failure = CaptureFatalJitException(
                () => codeGen.genProfilingEnterCallback(REG_T0, ref initRegZeroed));

            AssertProfilerCallbackBoundary(failure);
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors.Any(descriptor => descriptor.idReg1() == REG_T0), Is.True);
            Assert.That(descriptors.Any(descriptor => descriptor.idReg1() == REG_T1), Is.True);
            Assert.That(initRegZeroed, Is.False);
        });
    }

    [TestCase(CORINFO_HELP_PROF_FCN_LEAVE)]
    [TestCase(CORINFO_HELP_PROF_FCN_TAILCALL)]
    public static void HookedProfilerLeavePreparesAndUntracksArgumentsBeforeTheCallBoundary(CorInfoHelpFunc helper)
    {
        Assume.That(Configuration.PROFILING_SUPPORTED, "Profiler callback tests require profiling support.");

        WithProfilerCallbacks((compiler, codeGen) =>
        {
            ProfilerHookNeeded(compiler) = true;
            compiler.compProfilerMethHnd = (void*)0x12345678;
            codeGen.GCInfo.gcRegGCrefSetCur = new regMaskTP(SRBM_T0 | SRBM_T1);
            codeGen.GCInfo.gcRegByrefSetCur = new regMaskTP(SRBM_T0 | SRBM_T1);

            var failure = CaptureFatalJitException(() => codeGen.genProfilingLeaveCallback(helper));

            AssertProfilerCallbackBoundary(failure);
            Assert.That(compiler.info.compProfilerCallback, Is.True);
            Assert.That(codeGen.GCInfo.gcRegGCrefSetCur, Is.EqualTo(RBM_NONE));
            Assert.That(codeGen.GCInfo.gcRegByrefSetCur, Is.EqualTo(RBM_NONE));
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors.Any(descriptor => descriptor.idReg1() == REG_T0), Is.True);
            Assert.That(descriptors.Any(descriptor => descriptor.idReg1() == REG_T1), Is.True);
        });
    }

    [TestCaseSource(nameof(FrameInstructionWithConstantCases))]
    public static void FrameInstructionWithConstantUsesTheSignedImmediateBoundary(
        int immediate,
        bool expectedImmediateFit,
        instruction expectedFinalInstruction)
    {
        WithCodeGen((_, codeGen) =>
        {
            var immediateFits = GenInstrWithConstant(
                codeGen, INS_addi, EA_PTRSIZE, REG_T0, REG_FP, immediate, REG_T2, false);

            Assert.That(immediateFits, Is.EqualTo(expectedImmediateFit));
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(expectedFinalInstruction));
            Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_T0));
            Assert.That(descriptors[^1].idCodeSize(), Is.EqualTo(4u));
        });
    }

    private static IEnumerable<TestCaseData> FrameInstructionWithConstantCases()
    {
        if (!Configuration.TARGET_RISCV64)
        {
            yield break;
        }

        if (!TestConfiguration.IsDebug)
        {
            yield return new TestCaseData(-2048, true, INS_addi);
            yield return new TestCaseData(2047, true, INS_addi);
            yield return new TestCaseData(-2049, false, INS_add);
            yield return new TestCaseData(2048, false, INS_add);
        }
    }

    [TestCaseSource(nameof(ReleaseOnlyTestCases))]
    public static void LargeFrameMemoryOperandUsesTemporaryBaseRegister(bool isDebug)
    {
        Assert.That(isDebug, Is.False);

        WithCodeGen((_, codeGen) =>
        {
            var immediateFits = GenInstrWithConstant(
                codeGen, INS_sd, EA_PTRSIZE, REG_A0, REG_SP, 2048, REG_T2, false);

            Assert.That(immediateFits, Is.False);
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors[^2].idIns(), Is.EqualTo(INS_add));
            Assert.That(descriptors[^2].idReg1(), Is.EqualTo(REG_T2));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_sd));
            Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptors[^1].idReg2(), Is.EqualTo(REG_T2));
        });
    }

    private static IEnumerable<TestCaseData> ReleaseOnlyTestCases()
    {
        if (!Configuration.TARGET_RISCV64)
        {
            yield break;
        }

        if (!TestConfiguration.IsDebug)
        {
            yield return new TestCaseData(TestConfiguration.IsDebug);
        }
    }

    [Test]
    public static void UnsupportedJmpVarargsStopsBeforeEmittingCode()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.info.compIsVarArgs = true;

            var failure = CaptureFatalJitException(() => codeGen.genJmpPlaceVarArgs());

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors, Is.Empty);
        });
    }

    [Test]
    public static void UnsupportedConditionCodeImmediateInstructionStopsBeforeEmission()
    {
        WithCodeGen((_, codeGen) =>
        {
            var failure = CaptureFatalJitException(
                () => codeGen.Emitter.emitIns_I_I(INS_add, EA_PTRSIZE, 0, 0));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors, Is.Empty);
        });
    }

    [TestCase(-2048, false)]
    [TestCase(0, false)]
    [TestCase(32, true)]
    [TestCase(2047, false)]
    public static void FramePointerSetupUsesRiscVAddiAndOptionalUnwind(int delta, bool reportUnwindData)
    {
        WithProlog((compiler, codeGen) =>
        {
            if (reportUnwindData)
            {
                compiler.compFuncInfos = [new FuncInfoDsc { funKind = FuncKind.FUNC_ROOT, uwi = new UnwindInfo() }];
                compiler.compFuncInfoCount = 1;
                compiler.fgFuncletsCreated = true;
                compiler.funCurrentFunc().GetUnwindInfo().InitUnwindInfo(compiler, null, null);
            }

            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = descriptors.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
                codeGen.genEstablishFramePointer(delta, reportUnwindData));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = descriptors[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_FPBASE));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_SPBASE));
            Assert.That(descriptor.idSmallCns(), Is.EqualTo(delta));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));

            if (failure is null && reportUnwindData)
            {
                Assert.That(compiler.funCurrentFunc().GetUnwindInfo().GetCurrentEmitterLocation(), Is.Not.Null);
            }
        });
    }

    [TestCase(0)]
    [TestCase(16)]
    [TestCase(2032)]
    public static void FuncletPrologSavesReturnAddressAndOutgoingSpace(int outgoingArgSpaceSize)
    {
        WithFunclet(outgoingArgSpaceSize, (compiler, codeGen, block) =>
        {
            codeGen.genCaptureFuncletPrologEpilogInfo();

            var prolog = codeGen.Emitter.emitGetFirstPrologIG();
            CurrentGroup(codeGen.Emitter) = prolog;
            prolog.igFlags = InsGroupFlags.FuncletProlog;

            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = descriptors.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() => codeGen.genFuncletProlog(block));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var firstDescriptor = descriptors[initialInstructionCount];
            Assert.That(firstDescriptor.idIns(), Is.EqualTo(INS_addi));
            Assert.That(firstDescriptor.idReg1(), Is.EqualTo(REG_SPBASE));
            Assert.That(firstDescriptor.idReg2(), Is.EqualTo(REG_SPBASE));
            Assert.That(firstDescriptor.idSmallCns(), Is.EqualTo(-Configuration.STACK_ALIGN));

            if (!TestConfiguration.IsDebug)
            {
                var expected = (outgoingArgSpaceSize == 0)
                    ? (instruction[])[INS_addi, INS_sd]
                    : [INS_addi, INS_sd, INS_addi];
                Assert.That(descriptors.Skip(initialInstructionCount).Select(descriptor => descriptor.idIns()),
                    Is.EqualTo(expected));
                Assert.That(descriptors[initialInstructionCount + 1].idReg1(), Is.EqualTo(REG_RA));
                Assert.That(descriptors[initialInstructionCount + 1].idSmallCns(),
                    Is.EqualTo(Configuration.REGSIZE_BYTES));
                if (outgoingArgSpaceSize > 0)
                {
                    Assert.That(descriptors[initialInstructionCount + 2].idSmallCns(),
                        Is.EqualTo(-outgoingArgSpaceSize));
                }

                Assert.That(compiler.funCurrentFunc().GetUnwindInfo().GetCurrentEmitterLocation(), Is.Not.Null);
            }
        });
    }

    [TestCase(0)]
    [TestCase(16)]
    [TestCase(2032)]
    public static void FuncletEpilogRestoresReturnAddressAndOutgoingSpace(int outgoingArgSpaceSize)
    {
        WithFunclet(outgoingArgSpaceSize, (compiler, codeGen, block) =>
        {
            codeGen.genCaptureFuncletPrologEpilogInfo();

            var group = CurrentGroup(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction group.");
            group.igFlags = InsGroupFlags.FuncletEpilog | InsGroupFlags.OutOfOrderHead;

            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = descriptors.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() => codeGen.genFuncletEpilog(block));
            Assert.That(descriptors.Count, Is.GreaterThan(initialInstructionCount), failure?.ToString());
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            if (TestConfiguration.IsDebug)
            {
                var firstDescriptor = descriptors[initialInstructionCount];
                Assert.That(firstDescriptor.idIns(),
                    Is.EqualTo((outgoingArgSpaceSize == 0) ? INS_ld : INS_addi));
                Assert.That(firstDescriptor.idSmallCns(),
                    Is.EqualTo((outgoingArgSpaceSize == 0) ? Configuration.REGSIZE_BYTES : outgoingArgSpaceSize));
            }
            else
            {
                var expected = (outgoingArgSpaceSize == 0)
                    ? (instruction[])[INS_ld, INS_addi, INS_jalr]
                    : [INS_addi, INS_ld, INS_addi, INS_jalr];
                Assert.That(descriptors.Skip(initialInstructionCount).Select(descriptor => descriptor.idIns()),
                    Is.EqualTo(expected));

                var returnAddressLoad = initialInstructionCount + ((outgoingArgSpaceSize == 0) ? 0 : 1);
                Assert.That(descriptors[returnAddressLoad].idReg1(), Is.EqualTo(REG_RA));
                Assert.That(descriptors[returnAddressLoad].idSmallCns(),
                    Is.EqualTo(Configuration.REGSIZE_BYTES));
                Assert.That(descriptors[^2].idSmallCns(), Is.EqualTo(Configuration.STACK_ALIGN));
                Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_R0));
                Assert.That(descriptors[^1].idReg2(), Is.EqualTo(REG_RA));
                Assert.That(compiler.compGeneratingUnwindEpilog, Is.False);
                Assert.That(compiler.funCurrentFunc().GetUnwindInfo().GetCurrentEmitterLocation(), Is.Not.Null);
            }
        });
    }

    [Test]
    public static void CalleeSavedRegisterPrologRecordsFrameSavesAndUnwind()
    {
        WithProlog((compiler, codeGen) =>
        {
            var modifiedRegs =
                regMaskTP.CreateFromRegNum(REG_S1, REG_S1.SingleTypeMask)
                | regMaskTP.CreateFromRegNum(REG_FS0, REG_FS0.SingleTypeMask);
            InitializeCalleeSavedFrame(compiler, codeGen, 64, modifiedRegs);

            var zeroed = true;
            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = descriptors.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(
                () => codeGen.genPushCalleeSavedRegisters(REG_NA, ref zeroed));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            Assert.That(zeroed, Is.True);

            var firstDescriptor = descriptors[initialInstructionCount];
            Assert.That(firstDescriptor.idIns(), Is.EqualTo(INS_addi));
            Assert.That(firstDescriptor.idReg1(), Is.EqualTo(REG_SPBASE));
            Assert.That(firstDescriptor.idReg2(), Is.EqualTo(REG_SPBASE));

            if (!TestConfiguration.IsDebug)
            {
                Assert.That(descriptors.Count, Is.EqualTo(initialInstructionCount + 6));
                Assert.That(descriptors[initialInstructionCount + 1].idIns(), Is.EqualTo(INS_sd));
                Assert.That(descriptors[initialInstructionCount + 1].idReg1(), Is.EqualTo(REG_FP));
                Assert.That(descriptors[initialInstructionCount + 1].idSmallCns(), Is.EqualTo(64));
                Assert.That(descriptors[initialInstructionCount + 2].idIns(), Is.EqualTo(INS_sd));
                Assert.That(descriptors[initialInstructionCount + 2].idReg1(), Is.EqualTo(REG_RA));
                Assert.That(descriptors[initialInstructionCount + 2].idSmallCns(), Is.EqualTo(72));
                Assert.That(descriptors[initialInstructionCount + 3].idIns(), Is.EqualTo(INS_sd));
                Assert.That(descriptors[initialInstructionCount + 3].idReg1(), Is.EqualTo(REG_S1));
                Assert.That(descriptors[initialInstructionCount + 3].idSmallCns(), Is.EqualTo(80));
                Assert.That(descriptors[initialInstructionCount + 4].idIns(), Is.EqualTo(INS_fsd));
                Assert.That(descriptors[initialInstructionCount + 4].idReg1(), Is.EqualTo(REG_FS0));
                Assert.That(descriptors[initialInstructionCount + 4].idSmallCns(), Is.EqualTo(88));
                Assert.That(descriptors[initialInstructionCount + 5].idIns(), Is.EqualTo(INS_addi));
                Assert.That(descriptors[initialInstructionCount + 5].idReg1(), Is.EqualTo(REG_FPBASE));
                Assert.That(descriptors[initialInstructionCount + 5].idReg2(), Is.EqualTo(REG_SPBASE));
                Assert.That(descriptors[initialInstructionCount + 5].idSmallCns(), Is.EqualTo(64));
                Assert.That(compiler.funCurrentFunc().GetUnwindInfo().GetCurrentEmitterLocation(), Is.Not.Null);
            }
        });
    }

    [TestCaseSource(nameof(ReleaseOnlyTestCases))]
    public static void LargeCalleeSavedRegisterPrologRejectsUnportedUnwindPadding(bool isDebug)
    {
        Assert.That(isDebug, Is.False);

        WithProlog((compiler, codeGen) =>
        {
            InitializeCalleeSavedFrame(compiler, codeGen, 4096, default);

            var zeroed = true;
            var failure = CaptureFatalJitException(
                () => codeGen.genPushCalleeSavedRegisters(REG_NA, ref zeroed));
            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.TargetPrologUnwindPaddingIsNotPorted,
                "Target prolog unwind padding is not ported.");
        });
    }

    [TestCaseSource(nameof(ReleaseOnlyTestCases))]
    public static void VarargsCalleeSavedRegisterPrologStopsAfterFrameSetup(bool isDebug)
    {
        Assert.That(isDebug, Is.False);

        WithProlog((compiler, codeGen) =>
        {
            compiler.info.compIsVarArgs = true;
            InitializeCalleeSavedFrame(compiler, codeGen, 64, default);

            var zeroed = true;
            var failure = CaptureFatalJitException(
                () => codeGen.genPushCalleeSavedRegisters(REG_NA, ref zeroed));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            Assert.That(descriptors.Count, Is.EqualTo(4));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptors[^1].idReg1(), Is.EqualTo(REG_FPBASE));
            Assert.That(zeroed, Is.True);
        });
    }

    [Test]
    public static void CalleeSavedRegisterEpilogRestoresFrameSavesAndReturns()
    {
        WithEpilog((compiler, codeGen) =>
        {
            var modifiedRegs =
                regMaskTP.CreateFromRegNum(REG_S1, REG_S1.SingleTypeMask)
                | regMaskTP.CreateFromRegNum(REG_FS0, REG_FS0.SingleTypeMask);
            InitializeCalleeSavedFrame(compiler, codeGen, 64, modifiedRegs);

            var block = new BasicBlock(null, null);
            block.SetFlags(BasicBlockFlags.BBF_IS_LIR);
            block.InsertAtEnd(new GenTreeUnOp(GT_RETURN, TYP_VOID, null));

            var emitter = codeGen.Emitter;
            var descriptors = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = descriptors.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() => codeGen.genFnEpilog(block));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            if (!TestConfiguration.IsDebug)
            {
                Assert.That(descriptors.Count, Is.EqualTo(initialInstructionCount + 6));
                Assert.That(descriptors[initialInstructionCount].idIns(), Is.EqualTo(INS_fld));
                Assert.That(descriptors[initialInstructionCount].idReg1(), Is.EqualTo(REG_FS0));
                Assert.That(descriptors[initialInstructionCount].idSmallCns(), Is.EqualTo(88));
                Assert.That(descriptors[initialInstructionCount + 1].idIns(), Is.EqualTo(INS_ld));
                Assert.That(descriptors[initialInstructionCount + 1].idReg1(), Is.EqualTo(REG_S1));
                Assert.That(descriptors[initialInstructionCount + 1].idSmallCns(), Is.EqualTo(80));
                Assert.That(descriptors[initialInstructionCount + 2].idIns(), Is.EqualTo(INS_ld));
                Assert.That(descriptors[initialInstructionCount + 2].idReg1(), Is.EqualTo(REG_RA));
                Assert.That(descriptors[initialInstructionCount + 2].idSmallCns(), Is.EqualTo(72));
                Assert.That(descriptors[initialInstructionCount + 3].idIns(), Is.EqualTo(INS_ld));
                Assert.That(descriptors[initialInstructionCount + 3].idReg1(), Is.EqualTo(REG_FP));
                Assert.That(descriptors[initialInstructionCount + 3].idSmallCns(), Is.EqualTo(64));
                Assert.That(descriptors[initialInstructionCount + 4].idIns(), Is.EqualTo(INS_addi));
                Assert.That(descriptors[initialInstructionCount + 4].idReg1(), Is.EqualTo(REG_SPBASE));
                Assert.That(descriptors[initialInstructionCount + 4].idReg2(), Is.EqualTo(REG_SPBASE));
                Assert.That(descriptors[initialInstructionCount + 4].idSmallCns(), Is.EqualTo(96));
                Assert.That(descriptors[initialInstructionCount + 5].idIns(), Is.EqualTo(INS_jalr));
                Assert.That(descriptors[initialInstructionCount + 5].idReg1(), Is.EqualTo(REG_R0));
                Assert.That(descriptors[initialInstructionCount + 5].idReg2(), Is.EqualTo(REG_RA));
                Assert.That(descriptors[initialInstructionCount + 5].idSmallCns(), Is.EqualTo(0));
                Assert.That(compiler.compGeneratingUnwindEpilog, Is.False);
                Assert.That(compiler.funCurrentFunc().GetUnwindInfo().GetCurrentEmitterLocation(), Is.Not.Null);
            }
        });
    }

    [TestCaseSource(nameof(ReleaseOnlyTestCases))]
    public static void LargeCalleeSavedRegisterEpilogRejectsUnportedUnwindPadding(bool isDebug)
    {
        Assert.That(isDebug, Is.False);

        WithEpilog((compiler, codeGen) =>
        {
            InitializeCalleeSavedFrame(compiler, codeGen, 4096, default);

            var block = new BasicBlock(null, null);
            block.SetFlags(BasicBlockFlags.BBF_IS_LIR);
            block.InsertAtEnd(new GenTreeUnOp(GT_RETURN, TYP_VOID, null));

            var failure = CaptureFatalJitException(() => codeGen.genFnEpilog(block));
            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.TargetPrologUnwindPaddingIsNotPorted,
                "Target prolog unwind padding is not ported.");
        });
    }

    [TestCase(EA_64BIT_PTRSIZE, REG_RISCV64_A0, REG_RISCV64_A1, INS_mov, 0x00058513u, false)]
    [TestCase(EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, INS_sext_w, 0x0005851Bu, false)]
    [TestCase(EA_64BIT_PTRSIZE, REG_RISCV64_A0, REG_RISCV64_FA1, INS_fmv_x_d, 0xE2058553u, false)]
    [TestCase(EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_FA1, INS_fmv_x_w, 0xE0058553u, false)]
    [TestCase(EA_64BIT_PTRSIZE, REG_RISCV64_FA0, REG_RISCV64_A1, INS_fmv_d_x, 0xF2058553u, false)]
    [TestCase(EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_A1, INS_fmv_w_x, 0xF0058553u, false)]
    [TestCase(EA_64BIT_PTRSIZE, REG_RISCV64_FA0, REG_RISCV64_FA1, INS_fsgnj_d, 0x22B58553u, true)]
    [TestCase(EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_FA1, INS_fsgnj_s, 0x20B58553u, true)]
    public static void RegisterMoveRecordsTheExpectedTransfer(
        emitAttr attr,
        regNumber dstReg,
        regNumber srcReg,
        instruction expectedInstruction,
        uint expectedCode,
        bool hasThirdRegister)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_Mov(attr, dstReg, srcReg, canSkip: false));

            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(expectedInstruction));
            Assert.That(descriptor.idReg1(), Is.EqualTo(dstReg));
            Assert.That(descriptor.idReg2(), Is.EqualTo(srcReg));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
            if (hasThirdRegister)
            {
                Assert.That(descriptor.idReg3(), Is.EqualTo(srcReg));
            }
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public static void RegisterMoveHonorsCanSkipForIdenticalRegisters(bool canSkip)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var expectedBoundary = canSkip ? null : RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_Mov(EA_PTRSIZE, REG_A0, REG_A0, canSkip));

            if (canSkip)
            {
                Assert.That(failure, Is.Null);
                Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount));
                Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
                return;
            }

            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 1));
            Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_mov));
            Assert.That(instructionBuffer[^1].idReg1(), Is.EqualTo(REG_A0));
            Assert.That(instructionBuffer[^1].idReg2(), Is.EqualTo(REG_A0));
        });
    }

    [TestCase(INS_addi, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 42, 0x02A58513u)]
    [TestCase(INS_addi, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, -2048, 0x80058513u)]
    [TestCase(INS_addi, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 2047, 0x7FF58513u)]
    [TestCase(INS_addi, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, -42, 0xFD658513u)]
    [TestCase(INS_addiw, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 42, 0x02A5851Bu)]
    [TestCase(INS_lw, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 42, 0x02A5A503u)]
    [TestCase(INS_flw, EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_A1, 42, 0x02A5A507u)]
    [TestCase(INS_jalr, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 42, 0x02A58567u)]
    [TestCase(INS_sw, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 42, 0x02A5A523u)]
    [TestCase(INS_sw, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, -2048, 0x80A5A023u)]
    [TestCase(INS_sw, EA_4BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 2047, 0x7EA5AFA3u)]
    [TestCase(INS_fsw, EA_4BYTE, REG_RISCV64_FA0, REG_RISCV64_A1, 42, 0x02A5A527u)]
    [TestCase(INS_csrrw, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0xC00, 0xC0059573u)]
    [TestCase(INS_csrrw, EA_8BYTE, REG_RISCV64_A0, REG_RISCV64_A1, 0xFFF, 0xFFF59573u)]
    public static void TwoRegisterImmediateInstructionRecordsItsDescriptor(
        instruction ins,
        emitAttr attr,
        regNumber reg1,
        regNumber reg2,
        int immediate,
        uint expectedCode)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_R_I(ins, attr, reg1, reg2, (nint)immediate));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idReg1(), Is.EqualTo(reg1));
            Assert.That(descriptor.idReg2(), Is.EqualTo(reg2));
            Assert.That(descriptor.idSmallCns(), Is.EqualTo(immediate));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void EmbeddedDataRegisterInstructionRecordsRelocationDescriptor(bool hasRelocation)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var fieldHandle = Compiler.eeFindJitDataOffs(64);
            var attr = hasRelocation
                ? EA_SET_FLG(EA_PTRSIZE, EA_CNS_RELOC_FLG)
                : EA_PTRSIZE;
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_C(INS_addi, attr, REG_A0, REG_NA, fieldHandle));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RC));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That(descriptor.idIsBound(), Is.True);
            Assert.That(descriptor.idIsCnsReloc(), Is.EqualTo(hasRelocation));
            Assert.That(descriptor.idIsDspReloc(), Is.False);
            Assert.That(descriptor.idAddr().iiaFieldHnd == fieldHandle, Is.True);
            Assert.That(CurrentInstructionGroupSize(emitter),
                Is.EqualTo(initialGroupSize + (failure is null ? 8 : 0)));
        });
    }

    [TestCase(INS_addi, REG_RISCV64_A0, REG_RISCV64_A0)]
    [TestCase(INS_ld, REG_RISCV64_A1, REG_RISCV64_A1)]
    [TestCase(INS_sd, REG_RISCV64_A0, REG_RISCV64_A1)]
    [TestCase(INS_fld, REG_RISCV64_FA0, REG_RISCV64_A1)]
    public static void RelocatableAddressInstructionRecordsTwoWordDescriptor(
        instruction ins,
        regNumber dataReg,
        regNumber addrReg)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const nint address = 0x12345678;
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_AI(ins, EA_PTR_DSP_RELOC, dataReg, addrReg, address));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idReg1(), Is.EqualTo(dataReg));
            Assert.That(descriptor.idReg2(), Is.EqualTo(addrReg));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RISCV64_RELOC));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That(descriptor.idIsDspReloc(), Is.True);
            Assert.That(descriptor.idIsCnsReloc(), Is.False);
            Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo(address));
            Assert.That(CurrentInstructionGroupSize(emitter),
                Is.EqualTo(initialGroupSize + (failure is null ? 8 : 0)));
        });
    }

    [Test]
    public static void RegisterAddressInstructionPreservesUnportedBoundary()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = Assert.Throws<FatalJitException>(
                () => emitter.emitIns_R_AR(INS_lw, EA_4BYTE, REG_A0, REG_A1, 8));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.RISCV64RegisterAddressInstructionRecordingIsNotPorted,
                "RISC-V64 register-address instruction recording is not ported.");
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
        });
    }

    [TestCase(INS_csrrwi, REG_RISCV64_A0, 0, 0, 0x00005573u)]
    [TestCase(INS_csrrwi, REG_RISCV64_R0, 31, 0xFFF, 0xFFFFD073u)]
    [TestCase(INS_csrrsi, REG_RISCV64_A0, 31, 0xFFF, 0xFFFFE573u)]
    [TestCase(INS_csrrsi, REG_RISCV64_R0, 0, 0, 0x00006073u)]
    [TestCase(INS_csrrci, REG_RISCV64_A0, 0, 0xFFF, 0xFFF07573u)]
    [TestCase(INS_csrrci, REG_RISCV64_R0, 31, 0, 0x000FF073u)]
    public static void RegisterTwoImmediateInstructionRecordsItsDescriptor(
        instruction ins,
        regNumber reg,
        int imm1,
        int imm2,
        uint expectedCode)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_I_I(ins, EA_8BYTE, reg, (nint)imm1, (nint)imm2));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(ins));
            Assert.That(descriptor.idReg1(), Is.EqualTo(reg));
            Assert.That(descriptor.idAddr().iiaInstrEncode, Is.EqualTo(expectedCode));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(4u));
        });
    }

    [Test]
    public static void UnsupportedRegisterTwoImmediateInstructionTerminatesWithoutRecording()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_I_I(INS_add, EA_8BYTE, REG_A0, 1, 0xC00));

            Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
        });
    }

    [Test]
    public static void UnsupportedThreeRegisterImmediateInstructionTerminatesWithoutRecording()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_R_R_I(
                    INS_add, EA_8BYTE, REG_A0, REG_A1, REG_A2, 1));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.ThreeRegisterImmediateInstructionRecordingRequiresXarch,
                "Three-register-immediate instruction recording requires xarch.");
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
        });
    }

    [Test]
    public static void UnsupportedFourRegisterInstructionTerminatesWithoutRecording()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitIns_R_R_R_R(
                    INS_add, EA_8BYTE, REG_A0, REG_A1, REG_A2, REG_A3));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.FourRegisterInstructionRecordingRequiresXarch,
                "Four-register instruction recording requires xarch.");
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize));
        });
    }

    private static uint ExpectedThreeRegisterEncoding(
        instruction ins,
        regNumber reg1,
        regNumber reg2,
        regNumber reg3,
        instruction compressedIns)
    {
        var code = Emitter.emitInsCodeRiscV64(compressedIns is INS_none ? ins : compressedIns);
        if (compressedIns is INS_c_mv or INS_c_add)
        {
            code |= (unchecked((uint)reg3) << 2) | (unchecked((uint)reg1) << 7);
        }
        else if (compressedIns is not INS_none)
        {
            code |= (Emitter.tryGetRvcRegisterNumber(reg3) << 2) |
                    (Emitter.tryGetRvcRegisterNumber(reg1) << 7);
        }
        else
        {
            code |= (unchecked((uint)reg1) & 0x1Fu) << 7;
            code |= (unchecked((uint)reg2) & 0x1Fu) << 15;
            code |= (unchecked((uint)reg3) & 0x1Fu) << 20;
            if (ins is INS_fadd_s or INS_fsub_s or INS_fmul_s or INS_fdiv_s or
                INS_fadd_d or INS_fsub_d or INS_fmul_d or INS_fdiv_d)
            {
                code |= 0x7u << 12;
            }
            else if (ins is INS_sc_w or INS_sc_d)
            {
                code |= 0b10u << 25;
            }
            else if (ins is INS_lr_w or INS_lr_d or INS_amoswap_w or INS_amoswap_d or
                     INS_amoadd_w or INS_amoadd_d or INS_amoxor_w or INS_amoxor_d or
                     INS_amoand_w or INS_amoand_d or INS_amoor_w or INS_amoor_d or
                     INS_amomin_w or INS_amomin_d or INS_amomax_w or INS_amomax_d or
                     INS_amominu_w or INS_amominu_d or INS_amomaxu_w or INS_amomaxu_d)
            {
                code |= 0b11u << 25;
            }
        }

        return code;
    }

    [Test]
    public static void RelocatableImmediateGenerationRecordsRiscVDescriptor()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;

            var failure = CaptureFatalJitException(
                () => codeGen.instGen_Set_Reg_To_Imm(EA_HANDLE_CNS_RELOC, REG_A0, 42));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RISCV64_RELOC));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo((nint)42));
            Assert.That(CurrentInstructionGroupSize(emitter),
                Is.EqualTo(initialGroupSize + (failure is null ? 8 : 0)));
        });
    }

    [TestCase(TYP_FLOAT, 0UL, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_DOUBLE, 0UL, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_FLOAT, 0x7FFUL, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_DOUBLE, 0x7FFUL, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_FLOAT, 0x12345000UL, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_DOUBLE, 0x12345000UL, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_FLOAT, 0x80000000UL, RiscVRecorderDebugBoundary)]
    public static void InlineFloatingConstantNodeDispatchPreservesRiscVInstructionRecordingBoundary(
        var_types type,
        ulong bits,
        string? expectedBoundary)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var value = type is TYP_FLOAT
                ? BitConverter.UInt32BitsToSingle(unchecked((uint)bits))
                : BitConverter.UInt64BitsToDouble(bits);
            var constant = compiler.gtNewDconNode(type, value);
            constant.RegNum = REG_FA0;
            if (bits != 0)
            {
                codeGen.InternalRegisters.Add(
                    constant, regMaskTP.CreateFromRegNum(REG_A2, REG_A2.SingleTypeMask));
            }

            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(constant));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(TYP_FLOAT, 0x7F800001UL)]
    [TestCase(TYP_FLOAT, 0x12345001UL)]
    [TestCase(TYP_DOUBLE, 0x8000000000000000UL)]
    [TestCase(TYP_DOUBLE, 0x3FF0000000000001UL)]
    public static void PooledFloatingConstantNodeDispatchRecordsRiscVEmbeddedDataDescriptor(
        var_types type,
        ulong bits)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var value = type is TYP_FLOAT
                ? BitConverter.UInt32BitsToSingle(unchecked((uint)bits))
                : BitConverter.UInt64BitsToDouble(bits);
            var constant = compiler.gtNewDconNode(type, value);
            constant.RegNum = REG_FA0;

            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(constant));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var descriptor = instructionBuffer[^1];
            Assert.That(descriptor.idIns(), Is.EqualTo(type is TYP_FLOAT ? INS_flw : INS_fld));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_FA0));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RC));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That(descriptor.idIsBound(), Is.True);
            Assert.That(Compiler.eeIsJitDataOffs(descriptor.idAddr().iiaFieldHnd), Is.True);
            Assert.That(emitter.emitConsDsc.dsdList, Is.Not.Null);
            Assert.That(CurrentInstructionGroupSize(emitter),
                Is.EqualTo(initialGroupSize + (failure is null ? 8 : 0)));
        });
    }

    [TestCaseSource(nameof(LocalAddressTypes))]
    public static void LocalAddressRecordsRiscVStackAddressing(var_types type)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 0);
            var localAddress = new GenTreeLclFld(GT_LCL_ADDR, type, 0, 24)
            {
                RegNum = REG_A0,
            };

            var descriptors = CurrentInstructionBuffer(codeGen.Emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialCount = descriptors.Count;
            var initialSize = CurrentInstructionGroupSize(codeGen.Emitter);
            var failure = CaptureFatalJitException(() => codeGen.genCodeForLclAddr(localAddress));

            Assert.That(failure, Is.Null);
            Assert.That(CurrentInstructionGroupSize(codeGen.Emitter), Is.EqualTo(initialSize + 4));
            var descriptor = descriptors[initialCount];
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_addi));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idAddr().iiaInstrEncode,
                Is.EqualTo(ExpectedLoadEncoding(INS_addi, REG_A0, REG_SPBASE, 24)));
            Assert.That(descriptor.idAddr().iiaLclVar.lvaVarNum(), Is.Zero);
            Assert.That(descriptor.idAddr().iiaLclVar.lvaOffset(), Is.EqualTo(24u));
        });
    }

    private static IEnumerable<TestCaseData> LocalAddressTypes()
    {
        if (!Configuration.TARGET_RISCV64)
        {
            yield break;
        }

        yield return new TestCaseData(TYP_BYREF);
        yield return new TestCaseData(TYP_I_IMPL);
    }

    [TestCase(TYP_INT, TYP_LONG, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_LONG, TYP_INT, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_LONG, TYP_LONG, RiscVRecorderDebugBoundary)]
    public static void RangeCheckNodeDispatchPreservesRiscVInstructionRecordingBoundary(
        var_types indexType,
        var_types lengthType,
        string? expectedBoundary)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            compiler.opts.compDbgCode = true;

            var index = new GenTreePhysReg(REG_A0, indexType) { RegNum = REG_A0 };
            var length = new GenTreePhysReg(REG_A1, lengthType) { RegNum = REG_A1 };
            var boundsCheck = new GenTreeBoundsChk(index, length, SpecialCodeKind.SCK_RNGCHK_FAIL);
            if ((indexType is TYP_INT) || (lengthType is TYP_INT))
            {
                codeGen.InternalRegisters.Add(
                    boundsCheck, regMaskTP.CreateFromRegNum(REG_A2, REG_A2.SingleTypeMask));
            }

            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(boundsCheck));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void NullCheckNodeDispatchPreservesRiscVIndirectLoadRecordingBoundary()
    {
        WithCodeGen((_, codeGen) =>
        {
            var address = new GenTreePhysReg(REG_A0, TYP_I_IMPL) { RegNum = REG_A0 };
            var nullCheck = new GenTreeIndir(GT_NULLCHECK, TYP_INT, address);
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(nullCheck));

            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void BinaryOperandRecordingRemainsUnsupportedOnRiscV()
    {
        WithCodeGen((_, codeGen) =>
        {
            var dst = new GenTreePhysReg(REG_A0, TYP_INT) { RegNum = REG_A0 };
            var src = new GenTreePhysReg(REG_A1, TYP_INT) { RegNum = REG_A1 };

            var failure = Assert.Throws<FatalJitException>(() =>
                codeGen.Emitter.emitInsBinary(INS_add, EA_4BYTE, dst, src));

            AssertFatalJitFailure(
                failure,
                FatalJitErrorCode.BinaryOperandRecordingIsNotSupportedForThisTarget,
                "Binary operand recording is not supported for this target.");
        });
    }

    [TestCase(8, RiscVRecorderDebugBoundary)]
    [TestCase(0x12345, RiscVRecorderDebugBoundary)]
    public static void LeaNodeDispatchRecordsRiscVImmediateInstruction(int offset, string? expectedBoundary)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var baseAddress = new GenTreePhysReg(REG_A0, TYP_BYREF) { RegNum = REG_A0 };
            var lea = new GenTreeAddrMode(TYP_BYREF, baseAddress, null, 0, offset) { RegNum = REG_A1 };
            if (!Emitter.isValidSimm12(offset))
            {
                codeGen.InternalRegisters.Add(
                    lea, regMaskTP.CreateFromRegNum(REG_A2, REG_A2.SingleTypeMask));
            }

            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(lea));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void LeaNodeDispatchSkipsAZeroOffsetWhenTheBaseIsTheTarget()
    {
        WithCodeGen((_, codeGen) =>
        {
            var baseAddress = new GenTreePhysReg(REG_A0, TYP_BYREF) { RegNum = REG_A0 };
            var lea = new GenTreeAddrMode(TYP_BYREF, baseAddress, null, 0, 0) { RegNum = REG_A0 };

            Assert.DoesNotThrow(() => codeGen.genCodeForTreeNode(lea));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void GSSecurityCookieInitializationSkipsWhenNotNeeded(bool initiallyZeroed)
    {
        WithProlog((compiler, codeGen) =>
        {
            compiler.compNeedsGSSecurityCookie = false;
            var zeroed = initiallyZeroed;

            codeGen.genSetGSSecurityCookie(REG_A0, ref zeroed);

            Assert.That(codeGen.Emitter.emitCurIG?.igInsCnt, Is.Zero);
            Assert.That(zeroed, Is.EqualTo(initiallyZeroed));
        });
    }

    [Test]
    public static void GSSecurityCookieInitializationSkipsWhenOsrFrameAlreadyHasCookie()
    {
        WithProlog((compiler, codeGen) =>
        {
            var storage = stackalloc byte[PatchpointInfo.ComputeSize(1)];
            var patchpoint = (PatchpointInfo*)storage;
            patchpoint->Initialize(1, 64);
            patchpoint->SecurityCookieOffset = -24;
            compiler.info.compPatchpointInfo = patchpoint;
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_OSR);
            compiler.compNeedsGSSecurityCookie = true;
            var zeroed = true;

            codeGen.genSetGSSecurityCookie(REG_A0, ref zeroed);

            Assert.That(codeGen.Emitter.emitCurIG?.igInsCnt, Is.Zero);
            Assert.That(zeroed, Is.True);
        });
    }

    [Test]
    public static void GSSecurityCookieInitializationRecordsImmediateInstruction()
    {
        WithProlog((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 0, TYP_BYREF);
            compiler.lvaGSSecurityCookie = 0;
            compiler.compNeedsGSSecurityCookie = true;
            compiler.gsGlobalSecurityCookieVal = 1;
            var zeroed = true;

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(
                () => codeGen.genSetGSSecurityCookie(REG_A0, ref zeroed));

            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
            Assert.That(zeroed, Is.False);
            Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_sd));
            Assert.That(instructionBuffer[^1].idCodeSize(), Is.EqualTo(4u));
        });
    }

    [Test]
    public static void GSSecurityCookieInitializationRecordsRelocatedLoadBeforeStoreBoundary()
    {
        WithProlog((compiler, codeGen) =>
        {
            InitializeStackRecorderLocal(compiler, codeGen, framePointerBased: false, stackOffset: 0, TYP_BYREF);
            compiler.lvaGSSecurityCookie = 0;
            compiler.opts.compReloc = true;
            compiler.compNeedsGSSecurityCookie = true;
            compiler.gsGlobalSecurityCookieAddr = (nint*)0x12345678;
            var zeroed = true;

            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(() =>
                codeGen.genSetGSSecurityCookie(REG_A0, ref zeroed));

            Assert.That(failure, Is.Null);
            Assert.That(instructionBuffer.Count, Is.EqualTo(initialInstructionCount + 2));
            Assert.That(CurrentInstructionGroupSize(emitter), Is.EqualTo(initialGroupSize + 12));
            var descriptor = instructionBuffer[initialInstructionCount];
            Assert.That(instructionBuffer[^1].idIns(), Is.EqualTo(INS_sd));
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_ld));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_A0));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_RISCV64_RELOC));
            Assert.That(descriptor.idCodeSize(), Is.EqualTo(8u));
            Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo((nint)compiler.gsGlobalSecurityCookieAddr));
            Assert.That(zeroed, Is.False);
        });
    }

    [Test]
    public static void SelectNodeDispatchPreservesRiscVThreeRegisterRecordingBoundary()
    {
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

            var condition = new GenTreePhysReg(REG_A0, TYP_INT) { RegNum = REG_A0 };
            var trueValue = new GenTreePhysReg(REG_A1, TYP_INT) { RegNum = REG_A1 };
            var falseValue = new GenTreePhysReg(REG_A2, TYP_INT) { RegNum = REG_A2 };
            var select = new GenTreeConditional(GT_SELECT, TYP_INT, condition, trueValue, falseValue)
            {
                RegNum = REG_A3,
            };
            codeGen.InternalRegisters.Add(select, regMaskTP.CreateFromRegNum(REG_A4, REG_A4.SingleTypeMask));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(select));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(GT_LSH, TYP_INT, true, false, RiscVRecorderDebugBoundary)]
    [TestCase(GT_RSH, TYP_LONG, false, false, RiscVRecorderDebugBoundary)]
    [TestCase(GT_ROR, TYP_INT, false, false, RiscVRecorderDebugBoundary)]
    [TestCase(GT_ROR, TYP_LONG, false, true, RiscVRecorderDebugBoundary)]
    [TestCase(GT_ROL, TYP_INT, true, true, RiscVRecorderDebugBoundary)]
    public static void ShiftNodeDispatchRecordsRiscVImmediateInstruction(
        genTreeOps oper,
        var_types type,
        bool useImmediate,
        bool useZbb,
        string? expectedBoundary)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            if (useZbb)
            {
                compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zbb);
                compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zbb);
                compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zbb);
            }

            var value = new GenTreePhysReg(REG_A0, type) { RegNum = REG_A0 };
            GenTree shiftBy;
            if (useImmediate)
            {
                shiftBy = compiler.gtNewIconNode(TYP_INT, 5);
                shiftBy.IsContained = true;
            }
            else
            {
                shiftBy = new GenTreePhysReg(REG_A1, TYP_INT) { RegNum = REG_A1 };
            }

            var shift = new GenTreeOp(oper, type, value, shiftBy) { RegNum = REG_A2 };
            if ((oper is GT_ROR or GT_ROL) && !useZbb)
            {
                codeGen.InternalRegisters.Add(
                    shift, regMaskTP.CreateFromRegNum(REG_A3, REG_A3.SingleTypeMask));
            }

            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(shift));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(GT_SH1ADD)]
    [TestCase(GT_SH2ADD)]
    [TestCase(GT_SH3ADD)]
    [TestCase(GT_SH1ADD_UW)]
    [TestCase(GT_SH2ADD_UW)]
    [TestCase(GT_SH3ADD_UW)]
    public static void ShxaddNodeDispatchPreservesRiscVInstructionRecordingBoundary(genTreeOps oper)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zba);
            compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zba);
            compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zba);

            var left = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var right = new GenTreePhysReg(REG_A1, TYP_LONG) { RegNum = REG_A1 };
            var tree = new GenTreeOp(oper, TYP_LONG, left, right) { RegNum = REG_A2 };

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void AddUwNodeDispatchPreservesRiscVInstructionRecordingBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zba);
            compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zba);
            compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zba);

            var left = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var right = new GenTreePhysReg(REG_A1, TYP_LONG) { RegNum = REG_A1 };
            var tree = new GenTreeOp(GT_ADD_UW, TYP_LONG, left, right) { RegNum = REG_A2 };

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void SlliUwNodeDispatchRecordsRiscVImmediateInstruction()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zba);
            compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zba);
            compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zba);

            var value = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var shiftBy = compiler.gtNewIconNode(TYP_INT, 7);
            shiftBy.IsContained = true;

            var tree = new GenTreeOp(GT_SLLI_UW, TYP_LONG, value, shiftBy) { RegNum = REG_A2 };

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForTreeNode(tree));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(8)]
    [TestCase(16)]
    public static void CopyBlockUnrollRecordsRiscVImmediateInstructions(int size)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var destination = new GenTreePhysReg(REG_A0, TYP_BYREF) { RegNum = REG_A0 };
            var sourceAddress = new GenTreePhysReg(REG_A1, TYP_BYREF) { RegNum = REG_A1 };
            var source = new GenTreeIndir(GT_IND, TYP_STRUCT, sourceAddress) { IsContained = true };
            var block = new GenTreeBlk(TYP_STRUCT, destination, source, new ClassLayout((uint)size))
            {
                _kind = BlkOpKindUnroll,
            };
            codeGen.InternalRegisters.Add(
                block, regMaskTP.CreateFromRegNum(REG_A2, REG_A2.SingleTypeMask));

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForCpBlkUnrollRiscV64(block));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void StoreBlkInitLoopDispatchRecordsRiscVInitialStore()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var destination = new GenTreePhysReg(REG_A0, TYP_BYREF) { RegNum = REG_A0 };
            var block = new GenTreeBlk(
                TYP_STRUCT,
                destination,
                new GenTreeIntCon(TYP_INT, 0),
                new ClassLayout((uint)TARGET_POINTER_SIZE))
            {
                _kind = BlkOpKindLoop,
            };

            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(() => codeGen.genCodeForStoreBlk(block));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(-32, 4, 0, 1, false)]
    [TestCase(-32, 16, 2, 0, false)]
    [TestCase(-28, 12, 1, 1, false)]
    [TestCase(-256, 96, 4, 0, true)]
    [TestCase(-256, 100, 4, 1, true)]
    [TestCase(-4096, 16, 2, 0, false)]
    [TestCase(-256, 2080, 4, 0, true)]
    public static void PrologBlockInitializationRecordsRiscVZeroStores(
        int low,
        int size,
        int expectedDoubleStores,
        int expectedWordStores,
        bool expectedLoop)
    {
        WithProlog((_, codeGen) =>
        {
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;
            SetUseBlockInit(codeGen, true);

            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initRegZeroed = true;
            var failure = CaptureFatalJitException(() => codeGen.genZeroInitFrame(
                low + size, low, REG_T0, ref initRegZeroed));

            Assert.That(initRegZeroed, Is.False);
            Assert.That(failure, Is.Null);
            var descriptors = instructionBuffer.Skip(initialInstructionCount).ToArray();
            Assert.That(descriptors.Count(id => id.idIns() == INS_sd), Is.EqualTo(expectedDoubleStores));
            Assert.That(descriptors.Count(id => id.idIns() == INS_sw), Is.EqualTo(expectedWordStores));
            if (expectedLoop)
            {
                Assert.That(descriptors.Any(id => id is Emitter.instrDescJmp), Is.True);
            }

            var storeOffsets = descriptors
                .Where(id => id.idIns() is INS_sd or INS_sw)
                .Select(id => unchecked((int)Emitter.emitGetInsSC(id)))
                .ToArray();
            if (expectedLoop)
            {
                var expectedLoopOffsets = Enumerable.Range(0, 4)
                    .Select(index => (low & 0x7) + (index * REGSIZE_BYTES))
                    .ToArray();
                Assert.That(storeOffsets.Take(4), Is.EqualTo(expectedLoopOffsets));
            }
            else
            {
                var cleared = descriptors
                    .Where(id => id.idIns() is INS_sd or INS_sw)
                    .SelectMany(id => Enumerable.Range(
                        unchecked((int)Emitter.emitGetInsSC(id)),
                        id.idIns() == INS_sd ? REGSIZE_BYTES : sizeof(int)))
                    .Order();
                Assert.That(cleared, Is.EqualTo(Enumerable.Range(0, size)));
            }
        });
    }

    [TestCase(false, RiscVRecorderDebugBoundary)]
    [TestCase(true, RiscVRecorderDebugBoundary)]
    public static void IntegerCastDispatchRecordsRiscVExtensionInstruction(
        bool useZba,
        string? expectedBoundary)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            if (useZba)
            {
                compiler.opts.compSupportsISA.AddInstructionSet(InstructionSet_Zba);
                compiler.opts.compSupportsISAExactly.AddInstructionSet(InstructionSet_Zba);
                compiler.opts.compSupportsISAReported.AddInstructionSet(InstructionSet_Zba);
            }

            var source = new GenTreePhysReg(REG_A0, TYP_INT) { RegNum = REG_A0 };
            var cast = new GenTreeCast(TYP_LONG, source, fromUnsigned: true, castType: TYP_ULONG)
            {
                RegNum = REG_A1,
            };

            var failure = CaptureFatalJitException(() => codeGen.genCodeForCast(cast));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(TYP_INT, true, INS_srliw, false)]
    [TestCase(TYP_LONG, true, INS_srli, false)]
    [TestCase(TYP_INT, false, INS_slli, true)]
    [TestCase(TYP_LONG, false, INS_slli, false)]
    public static void SmallCastOverflowCheckUsesSourceWidthAndComparison(
        var_types sourceType, bool fromUnsigned, instruction expectedFirst, bool expectsSubw)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compDbgCode = true;
            var source = new GenTreePhysReg(REG_A0, sourceType) { RegNum = REG_A0 };
            var cast = new GenTreeCast(TYP_INT, source, fromUnsigned, TYP_BYTE)
            {
                RegNum = REG_A1,
                Flags = GTF_OVERFLOW | (fromUnsigned ? GTF_UNSIGNED : GTF_EMPTY),
            };
            var desc = new CodeGen.GenIntCastDesc(cast);
            Assert.That(desc.Check, Is.EqualTo(CodeGen.GenIntCastDesc.CheckKind.CHECK_SMALL_INT_RANGE));
            codeGen.InternalRegisters.Add(cast,
                regMaskTP.CreateFromRegNum(REG_A2, REG_A2.SingleTypeMask));

            var emitter = codeGen.Emitter;
            var initialCount = CurrentInstructionBuffer(emitter)?.Count
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialSize = CurrentInstructionGroupSize(emitter);
            var failure = CaptureFatalJitException(
                () => EmitSmallCastOverflowCheck(codeGen, cast, in desc, REG_A0));
            AssertRiscVInstructionBoundary(
                codeGen, failure, RiscVRecorderDebugBoundary, initialCount, initialSize);

            var emitted = RecordedInstructions(emitter).Skip(initialCount).ToArray();
            Assert.That(emitted[0].idIns(), Is.EqualTo(expectedFirst));
            if (expectsSubw)
            {
                Assert.That(emitted[2].idIns(), Is.EqualTo(INS_subw));
            }

            var branchIndex = fromUnsigned ? 1 : expectsSubw ? 3 : 2;
            Assert.That(emitted[branchIndex].idIns(), Is.EqualTo(INS_beq));
            Assert.That(emitted[branchIndex].idReg1(), Is.EqualTo(REG_A2));
            Assert.That(emitted[branchIndex].idReg2(),
                Is.EqualTo(fromUnsigned || expectsSubw ? REG_RISCV64_R0 : REG_A0));
        });
    }

    [TestCase(GT_ADD, INS_addi, 17, false, 17)]
    [TestCase(GT_ADD, INS_addi, 17, true, 17)]
    [TestCase(GT_SUB, INS_sub, 17, false, -17)]
    public static void TernaryImmediateRecordingPreservesOperandAndSubtractionSelection(
        genTreeOps oper,
        instruction ins,
        long immediate,
        bool constantFirst,
        int expectedImmediate)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var register = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var constant = compiler.gtNewIconNode(TYP_LONG, unchecked((nint)immediate));
            constant.IsContained = true;

            GenTree src1 = constantFirst ? constant : register;
            GenTree src2 = constantFirst ? register : constant;
            var dst = new GenTreeOp(oper, TYP_LONG, src1, src2) { RegNum = REG_A1 };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var result = REG_NA;

            var failure = CaptureFatalJitException(
                () => result = emitter.emitInsTernary(ins, EA_8BYTE, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()), Is.EqualTo([INS_addi]));
            Assert.That(emitted[0].idSmallCns(), Is.EqualTo(expectedImmediate));

            if (failure is null)
            {
                Assert.That(result, Is.EqualTo(REG_A1));
            }
        });
    }

    [TestCase(GT_ADD, INS_add)]
    [TestCase(GT_SUB, INS_sub)]
    [TestCase(GT_MUL, INS_mul)]
    public static void TernaryRegisterRecordingPreservesRiscVInstructionSelection(genTreeOps oper, instruction ins)
    {
        WithCodeGen((_, codeGen) =>
        {
            var src1 = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var src2 = new GenTreePhysReg(REG_A1, TYP_LONG) { RegNum = REG_A1 };
            var dst = new GenTreeOp(oper, TYP_LONG, src1, src2) { RegNum = REG_A2 };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var result = REG_NA;

            var failure = CaptureFatalJitException(
                () => result = emitter.emitInsTernary(ins, EA_8BYTE, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()), Is.EqualTo([ins]));

            if (failure is null)
            {
                Assert.That(result, Is.EqualTo(REG_A2));
            }
        });
    }

    [Test]
    public static void TernaryFloatingPointRecordingUsesThreeRegisterInstruction()
    {
        WithCodeGen((_, codeGen) =>
        {
            var src1 = new GenTreePhysReg(REG_FA0, TYP_FLOAT) { RegNum = REG_FA0 };
            var src2 = new GenTreePhysReg(REG_FA1, TYP_FLOAT) { RegNum = REG_FA1 };
            var dst = new GenTreeOp(GT_ADD, TYP_FLOAT, src1, src2) { RegNum = REG_FA2 };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var result = REG_NA;

            var failure = CaptureFatalJitException(
                () => result = emitter.emitInsTernary(INS_fadd_s, EA_4BYTE, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()), Is.EqualTo([INS_fadd_s]));

            if (failure is null)
            {
                Assert.That(result, Is.EqualTo(REG_FA2));
            }
        });
    }

    [Test]
    public static void TernaryUnsignedWideAddZeroExtendsIntOperands()
    {
        WithCodeGen((_, codeGen) =>
        {
            var src1 = new GenTreePhysReg(REG_A0, TYP_INT) { RegNum = REG_A0 };
            var src2 = new GenTreePhysReg(REG_A1, TYP_INT) { RegNum = REG_A1 };
            var dst = new GenTreeOp(GT_ADD, TYP_LONG, src1, src2)
            {
                RegNum = REG_A2,
                Flags = GTF_UNSIGNED,
            };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitInsTernary(INS_add, EA_8BYTE, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            if (TestConfiguration.IsDebug)
            {
                Assert.That(emitted[0].idIns(), Is.EqualTo(INS_slli));
            }
            else
            {
                Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()),
                    Is.EqualTo([INS_slli, INS_srli, INS_slli, INS_srli, INS_add]));
            }
        });
    }

    [Test]
    public static void TernaryOverflowAddPreservesSignedOverflowCheckSequence()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compDbgCode = true;
            var src1 = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var src2 = new GenTreePhysReg(REG_A1, TYP_LONG) { RegNum = REG_A1 };
            var dst = new GenTreeOp(GT_ADD, TYP_LONG, src1, src2)
            {
                RegNum = REG_A2,
                Flags = GTF_OVERFLOW,
            };
            codeGen.InternalRegisters.Add(dst,
                regMaskTP.CreateFromRegNum(REG_A3, REG_A3.SingleTypeMask) |
                regMaskTP.CreateFromRegNum(REG_A4, REG_A4.SingleTypeMask));

            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitInsTernary(INS_add, EA_8BYTE, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            if (TestConfiguration.IsDebug)
            {
                Assert.That(emitted[0].idIns(), Is.EqualTo(INS_add));
            }
            else
            {
                Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()),
                    Is.EqualTo([INS_add, INS_slt, INS_slti, INS_beq, INS_jalr]));
            }
        });
    }

    [Test]
    public static void TernaryBitwiseIntResultPreservesRegisterExtensionBoundary()
    {
        WithCodeGen((_, codeGen) =>
        {
            var src1 = new GenTreePhysReg(REG_A0, TYP_INT) { RegNum = REG_A0 };
            var src2 = new GenTreePhysReg(REG_A1, TYP_INT) { RegNum = REG_A1 };
            var dst = new GenTreeOp(GT_AND, TYP_INT, src1, src2) { RegNum = REG_A2 };
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var failure = CaptureFatalJitException(
                () => emitter.emitInsTernary(INS_and, EA_4BYTE, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()),
                Is.EqualTo([INS_and, INS_sext_w]));
        });
    }

    [TestCase(TYP_LONG, EA_8BYTE, false, INS_mul)]
    [TestCase(TYP_INT, EA_4BYTE, true, INS_mulw)]
    public static void TernaryOverflowMultiplyPreservesHighPartAndThrowBoundary(
        var_types type,
        emitAttr attr,
        bool isUnsigned,
        instruction ins)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compDbgCode = true;
            var src1 = new GenTreePhysReg(REG_A0, type) { RegNum = REG_A0 };
            var src2 = new GenTreePhysReg(REG_A1, type) { RegNum = REG_A1 };
            var dst = new GenTreeOp(GT_MUL, type, src1, src2)
            {
                RegNum = REG_A2,
                Flags = GTF_OVERFLOW | (isUnsigned ? GTF_UNSIGNED : GTF_EMPTY),
            };

            var internalRegisters = regMaskTP.CreateFromRegNum(REG_A3, REG_A3.SingleTypeMask);
            if (!isUnsigned)
            {
                internalRegisters |= regMaskTP.CreateFromRegNum(REG_A4, REG_A4.SingleTypeMask);
            }

            codeGen.InternalRegisters.Add(dst, internalRegisters);

            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var result = REG_NA;

            var failure = CaptureFatalJitException(
                () => result = emitter.emitInsTernary(ins, attr, dst, src1, src2));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);

            var emitted = RecordedInstructions(emitter).Skip(initialInstructionCount).ToList();
            if (TestConfiguration.IsDebug)
            {
                Assert.That(emitted[0].idIns(), Is.EqualTo(isUnsigned ? INS_slli : INS_mulh));
            }
            else
            {
                instruction[] expectedInstructions = isUnsigned
                    ? [INS_slli, INS_slli, INS_mulhu, INS_srai, INS_mulw, INS_beq, INS_jalr]
                    : [INS_mulh, INS_mul, INS_srai, INS_beq, INS_jalr];
                Assert.That(emitted.ConvertAll(static descriptor => descriptor.idIns()), Is.EqualTo(expectedInstructions));
            }
        });
    }

    [Test]
    public static void IntegerCastOverflowDispatchPreservesRiscVTwoRegisterRecordingBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compDbgCode = true;
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var source = new GenTreePhysReg(REG_A0, TYP_INT) { RegNum = REG_A0 };
            var cast = new GenTreeCast(TYP_LONG, source, fromUnsigned: false, castType: TYP_ULONG)
            {
                RegNum = REG_A1,
                Flags = GTF_OVERFLOW,
            };
            codeGen.InternalRegisters.Add(
                cast, regMaskTP.CreateFromRegNum(REG_A2, REG_A2.SingleTypeMask));

            var failure = CaptureFatalJitException(() => codeGen.genCodeForCast(cast));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void IntegerCastCopyDispatchPreservesRiscVRegisterRecordingBoundary()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var source = new GenTreePhysReg(REG_A0, TYP_LONG) { RegNum = REG_A0 };
            var cast = new GenTreeCast(TYP_LONG, source, fromUnsigned: false, castType: TYP_LONG)
            {
                RegNum = REG_A1,
            };

            var failure = CaptureFatalJitException(() => codeGen.genCodeForCast(cast));
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(TYP_FLOAT, TYP_DOUBLE, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_DOUBLE, TYP_FLOAT, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_FLOAT, TYP_FLOAT, RiscVRecorderDebugBoundary)]
    [TestCase(TYP_DOUBLE, TYP_DOUBLE, RiscVRecorderDebugBoundary)]
    public static void FloatToFloatCastDispatchPreservesRiscVRecordingBoundary(
        var_types sourceType,
        var_types destinationType,
        string? expectedBoundary)
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);

            var source = new GenTreePhysReg(REG_FA0, sourceType) { RegNum = REG_FA0 };
            var cast = new GenTreeCast(destinationType, source, fromUnsigned: false, castType: destinationType)
            {
                RegNum = REG_FA1,
            };

            var failure = CaptureFatalJitException(() => codeGen.genCodeForCast(cast));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void FloatToFloatCastWithSameRegisterDoesNotRecordRiscVInstruction()
    {
        WithCodeGen((_, codeGen) =>
        {
            var source = new GenTreePhysReg(REG_FA0, TYP_FLOAT) { RegNum = REG_FA0 };
            var cast = new GenTreeCast(TYP_FLOAT, source, fromUnsigned: false, castType: TYP_FLOAT)
            {
                RegNum = REG_FA0,
            };

            Assert.DoesNotThrow(() => codeGen.genCodeForCast(cast));
        });
    }

    [Test]
    public static void CatchReturnDispatchPreservesRiscVBlockLabelRecordingBoundary()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var block = new BasicBlock(null, null);
            var target = new BasicBlock(null, null);
            target.SetFlags(BBF_HAS_LABEL);
            block.SetKindAndTargetEdge(BBKinds.BBJ_EHCATCHRET, new FlowEdge(block, target, null));
            compiler.compCurBB = block;

            var initialCount = RecordedInstructions(codeGen.Emitter).Count;

            Assert.DoesNotThrow(() => codeGen.genEmitEndBlock(block));

            var descriptors = RecordedInstructions(codeGen.Emitter);
            Assert.That(descriptors.Count, Is.EqualTo(initialCount + 1));
            Assert.That(descriptors[^1].idIns(), Is.EqualTo(INS_lea));
            Assert.That(descriptors[^1].RiscVBBlabel, Is.SameAs(target));
            Assert.That(descriptors[^1].idCodeSize(), Is.EqualTo(8u));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(descriptors[^1].idDebugOnlyInfo()?.idCatchRet, Is.True);
            }
        });
    }

    [Test]
    public static void BranchLabelDisassemblyPreservesBoundAndUnboundLabels()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var targetGroup = new insGroup();
            var targetBlock = new BasicBlock(null, null);
            targetBlock.SetFlags(BBF_HAS_LABEL);

            emitter.emitIns_R_LRiscV64(INS_lea, EA_4BYTE, targetGroup, REG_S1);
            var instructions = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var boundDescriptor = instructions[^1];

            emitter.emitIns_R_LRiscV64(INS_lea, EA_4BYTE, targetBlock, REG_S1);
            var unboundDescriptor = instructions[^1];

            Assert.That(DisassembleBranchLabel(emitter, boundDescriptor), Is.EqualTo(emitter.emitLabelString(targetGroup)));
            Assert.That(
                DisassembleBranchLabel(emitter, unboundDescriptor),
                Is.EqualTo($"L_M{compiler.compMethodID:D3}_{FMT_BB(targetBlock.bbNum)}"));
        });
    }

    [Test]
    public static void CalleeSavedRestoreRecordsRiscVImmediateInstruction()
    {
        WithCodeGen((_, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            var restoreMask = regMaskTP.CreateFromRegNum(REG_S1, REG_S1.SingleTypeMask);
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            var failure = CaptureFatalJitException(
                () => RestoreCalleeSavedRegisters(codeGen, restoreMask, REG_FP, 16, reportUnwindData: false));
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [Test]
    public static void OSRPrologRecordsRiscVImmediateInstruction()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var emitter = codeGen.Emitter;
            var instructionBuffer = CurrentInstructionBuffer(emitter)
                ?? throw new AssertionException("Missing current instruction buffer.");
            var initialInstructionCount = instructionBuffer.Count;
            var initialGroupSize = CurrentInstructionGroupSize(emitter);
            compiler.compFuncInfos = [new FuncInfoDsc { funKind = FuncKind.FUNC_ROOT, uwi = new UnwindInfo() }];
            compiler.compFuncInfoCount = 1;
            compiler.fgFuncletsCreated = true;
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_OSR);
            codeGen.Emitter.emitCurIG = codeGen.Emitter.emitGetFirstPrologIG();
            compiler.funCurrentFunc().GetUnwindInfo().InitUnwindInfo(compiler, null, null);

            var storage = stackalloc byte[PatchpointInfo.ComputeSize(1)];
            var patchpoint = (PatchpointInfo*)storage;
            patchpoint->Initialize(1, 96);
            patchpoint->CalleeSaveRegisters = (long)(SRBM_S1 | SRBM_FP | SRBM_RA);
            compiler.info.compPatchpointInfo = patchpoint;

            compiler.unwindBegProlog();

            var failure = CaptureFatalJitException(
                () => codeGen.genOSRHandleTier0CalleeSavedRegistersAndFrame());
            const string? expectedBoundary = RiscVRecorderDebugBoundary;
            AssertRiscVInstructionBoundary(
                codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
        });
    }

    [TestCase(NI_PRIMITIVE_SaturateToInt8)]
    [TestCase(NI_PRIMITIVE_SaturateToInt16)]
    [TestCase(NI_PRIMITIVE_SaturateToUInt8)]
    [TestCase(NI_PRIMITIVE_SaturateToUInt16)]
    public static void SaturationIntrinsicDispatchPreservesRiscVRegisterRecordingBoundary(
        NamedIntrinsic intrinsic)
    {
        const string? expectedBoundary = RiscVRecorderDebugBoundary;
        WithCodeGen((compiler, codeGen) => AssertIntrinsicBoundary(
            compiler, codeGen, intrinsic, TYP_INT, hasSecondOperand: false,
            expectedBoundary: expectedBoundary));
    }

    [TestCase(NI_System_Math_Abs, TYP_FLOAT, RiscVRecorderDebugBoundary)]
    [TestCase(NI_System_Math_Abs, TYP_DOUBLE, RiscVRecorderDebugBoundary)]
    [TestCase(NI_System_Math_Sqrt, TYP_FLOAT, RiscVRecorderDebugBoundary)]
    [TestCase(NI_System_Math_Sqrt, TYP_DOUBLE, RiscVRecorderDebugBoundary)]
    [TestCase(NI_PRIMITIVE_LeadingZeroCount, TYP_INT, RiscVRecorderDebugBoundary)]
    [TestCase(NI_PRIMITIVE_LeadingZeroCount, TYP_LONG, RiscVRecorderDebugBoundary)]
    [TestCase(NI_PRIMITIVE_TrailingZeroCount, TYP_INT, RiscVRecorderDebugBoundary)]
    [TestCase(NI_PRIMITIVE_TrailingZeroCount, TYP_LONG, RiscVRecorderDebugBoundary)]
    [TestCase(NI_PRIMITIVE_PopCount, TYP_INT, RiscVRecorderDebugBoundary)]
    [TestCase(NI_PRIMITIVE_PopCount, TYP_LONG, RiscVRecorderDebugBoundary)]
    public static void UnaryIntrinsicDispatchPreservesRiscVRegisterRecordingBoundary(
        NamedIntrinsic intrinsic,
        var_types type,
        string? expectedBoundary)
    {
        WithCodeGen((compiler, codeGen) => AssertIntrinsicBoundary(
            compiler, codeGen, intrinsic, type, hasSecondOperand: false,
            expectedBoundary: expectedBoundary));
    }

    [TestCase(NI_System_Math_MinNative, TYP_FLOAT)]
    [TestCase(NI_System_Math_MinNative, TYP_DOUBLE)]
    [TestCase(NI_System_Math_MaxNative, TYP_FLOAT)]
    [TestCase(NI_System_Math_MaxNative, TYP_DOUBLE)]
    [TestCase(NI_System_Math_Min, TYP_INT)]
    [TestCase(NI_System_Math_MinUnsigned, TYP_INT)]
    [TestCase(NI_System_Math_Max, TYP_INT)]
    [TestCase(NI_System_Math_MaxUnsigned, TYP_INT)]
    public static void BinaryIntrinsicDispatchPreservesRiscVThreeRegisterRecordingBoundary(
        NamedIntrinsic intrinsic,
        var_types type)
    {
        const string? expectedBoundary = RiscVRecorderDebugBoundary;
        WithCodeGen((compiler, codeGen) => AssertIntrinsicBoundary(
            compiler, codeGen, intrinsic, type, hasSecondOperand: true,
            expectedBoundary: expectedBoundary));
    }

    private static void AssertIntrinsicBoundary(
        Compiler compiler,
        CodeGen codeGen,
        NamedIntrinsic intrinsic,
        var_types type,
        bool hasSecondOperand,
        string? expectedBoundary)
    {
        var isFloating = type is TYP_FLOAT or TYP_DOUBLE;
        var sourceRegister = isFloating ? REG_FT0 : REG_A0;
        var secondSourceRegister = isFloating ? REG_FT1 : REG_A1;
        var targetRegister = isFloating ? REG_FT2 : REG_A2;
        var source = new GenTreePhysReg(sourceRegister, type) { RegNum = sourceRegister };
        GenTreeIntrinsic tree;
        if (hasSecondOperand)
        {
            var secondSource = new GenTreePhysReg(secondSourceRegister, type) { RegNum = secondSourceRegister };
            tree = new GenTreeIntrinsic(type, source, secondSource, intrinsic, null);
        }
        else
        {
            tree = new GenTreeIntrinsic(type, source, intrinsic, null);
        }

        tree.RegNum = targetRegister;

        if (intrinsic is NI_PRIMITIVE_SaturateToInt8 or NI_PRIMITIVE_SaturateToInt16
            or NI_PRIMITIVE_SaturateToUInt8 or NI_PRIMITIVE_SaturateToUInt16)
        {
            codeGen.InternalRegisters.Add(tree,
                regMaskTP.CreateFromRegNum(REG_A3, REG_A3.SingleTypeMask));
        }

        var emitter = codeGen.Emitter;
        var instructionBuffer = CurrentInstructionBuffer(emitter)
            ?? throw new AssertionException("Missing current instruction buffer.");
        var initialInstructionCount = instructionBuffer.Count;
        var initialGroupSize = CurrentInstructionGroupSize(emitter);
        var failure = CaptureFatalJitException(() => codeGen.genIntrinsic(tree));
        AssertRiscVInstructionBoundary(
            codeGen, failure, expectedBoundary, initialInstructionCount, initialGroupSize);
    }

    internal static FatalJitException? CaptureFatalJitException(Action action)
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

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genIntCastOverflowCheckRiscV64")]
    private static extern void EmitSmallCastOverflowCheck(
        CodeGen codeGen, GenTreeCast cast, in CodeGen.GenIntCastDesc desc, regNumber register);

    private static void AssertFatalJitFailure(
        FatalJitException? failure,
        FatalJitErrorCode errorCode,
        string detailedMessage)
    {
        Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        Assert.That(failure?.ErrorCode, Is.EqualTo(errorCode));
        Assert.That(
            failure?.Message,
            Is.EqualTo(ExpectedFatalMessage(errorCode, detailedMessage)));
    }

    internal static string ExpectedFatalMessage(FatalJitErrorCode errorCode, string detailedMessage)
        => Configuration.DETAILED_FATAL_ERROR_MESSAGES
            ? detailedMessage
            : string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"RJS-{(int)errorCode:D4}");

    private static void AssertProfilerCallbackBoundary(FatalJitException? failure)
    {
        Assert.That(failure, Is.Null);
    }

    private static void AssertRiscVInstructionBoundary(
        CodeGen codeGen,
        FatalJitException? failure,
        string? expectedBoundary,
        int initialInstructionCount,
        int initialGroupSize)
    {
        if (expectedBoundary is null or RiscVRecorderDebugBoundary)
        {
            var emitter = codeGen.Emitter;
            Assert.That(RecordedInstructions(emitter).Count, Is.GreaterThan(initialInstructionCount),
                failure?.ToString());
            Assert.That(failure, Is.Null);
            Assert.That(RecordedInstructionSize(emitter), Is.GreaterThan(initialGroupSize));
            return;
        }

        Assert.That(failure?.Result, Is.EqualTo(CORJIT_SKIPPED));
        Assert.That(failure?.Message, Does.Contain(expectedBoundary));
    }

    internal static void WithCodeGen(Action<Compiler, CodeGen> action)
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
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);
            codeGen.GCInfo.gcRegPtrSetInit();
            codeGen.GCInfo.gcVarPtrSetInit();
            codeGen.RegSet.rsClearRegsModified();
            codeGen.Emitter.emitBegCG(compiler, default);
            codeGen.Emitter.Init();
            codeGen.Emitter.emitBegFN(false, TestConfiguration.IsDebug);

            action(compiler, codeGen);
        }
        finally
        {
            JitTls.Compiler = previous;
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

    private static void WithProlog(Action<Compiler, CodeGen> action)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var group = codeGen.Emitter.emitCurIG
                ?? throw new AssertionException("Missing instruction group.");
            group.igFlags |= InsGroupFlags.Prolog;
            action(compiler, codeGen);
        });
    }

    private static void InitializeCalleeSavedFrame(
        Compiler compiler,
        CodeGen codeGen,
        int localFrameSize,
        regMaskTP modifiedRegs)
    {
        compiler.compLclFrameSize = localFrameSize;
        compiler.lvaMonAcquired = BAD_VAR_NUM;
        compiler.fgFuncletsCreated = true;
        compiler.compFuncInfos = [new FuncInfoDsc { funKind = FuncKind.FUNC_ROOT, uwi = new UnwindInfo() }];
        compiler.compFuncInfoCount = 1;
        compiler.funCurrentFunc().GetUnwindInfo().InitUnwindInfo(compiler, null, null);
        var framePointerMask = regMaskTP.CreateFromRegNum(REG_FPBASE, REG_FPBASE.SingleTypeMask);
        compiler.compCalleeRegsPushed = unchecked((int)genCountBits(modifiedRegs | framePointerMask | RBM_RA));
        codeGen.RegSet.rsSetRegsModified(modifiedRegs);
        codeGen.resetFramePointerUsedWritePhase();
        codeGen.IsFramePointerUsed = true;
    }

    internal static void InitializeStackRecorderLocal(
        Compiler compiler,
        CodeGen codeGen,
        bool framePointerBased,
        int stackOffset,
        var_types type = TYP_LONG,
        ClassLayout? layout = null)
    {
        compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
        compiler.lvaOutgoingArgSpaceVar = BAD_VAR_NUM;
        var local = new LclVarDsc
        {
            Type = type,
            lvOnFrame = true,
            lvFramePointerBased = framePointerBased,
            RegNum = REG_STK,
        };
        if (layout is not null)
        {
            local.Layout = layout;
        }
        local.StackOffset = stackOffset;
        compiler.lvaTable[0] = local;
        codeGen.resetFramePointerUsedWritePhase();
        codeGen.IsFramePointerUsed = framePointerBased;
        codeGen.RegSet.rsMaskResvd = new regMaskTP(SRBM_OPT_RSVD_RISCV64);
    }

    private static uint ExpectedStoreEncoding(instruction ins, regNumber sourceReg, regNumber baseReg, nint imm)
    {
        var code = Emitter.emitInsCodeRiscV64(ins);
        code |= (unchecked((uint)sourceReg) & 0x1F) << 20;
        code |= (unchecked((uint)baseReg) & 0x1F) << 15;
        code |= ((unchecked((uint)(imm >> 5)) & 0x7F) << 25) |
                ((unchecked((uint)imm) & 0x1F) << 7);

        return code;
    }

    private static uint ExpectedLoadEncoding(instruction ins, regNumber targetReg, regNumber baseReg, nint imm)
    {
        var code = Emitter.emitInsCodeRiscV64(ins);
        code |= (unchecked((uint)targetReg) & 0x1F) << 7;
        code |= (unchecked((uint)baseReg) & 0x1F) << 15;
        code |= (unchecked((uint)imm) & 0xFFF) << 20;

        return code;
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
                new EHblkDsc { ebdTyp = bbCatchType.BBCT_FINALLY, ebdHndBeg = block, ebdHndLast = block },
            ];
            compiler.compCurBB = block;

            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;
            codeGen.RegSet.rsSetCalleeSavedRegsMask(new regMaskTP(SRBM_FP | SRBM_RA | SRBM_S1));
            action(compiler, codeGen, block);
        });
    }

    private static void WithProfilerCallbacks(Action<Compiler, CodeGen> action)
    {
        WithProlog((compiler, codeGen) =>
        {
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            compiler.info.compMatchedVM = false;
            codeGen.GCInfo.gcVarPtrSetCur = [0];
            codeGen.GCInfo.gcRegGCrefSetCur = default;
            codeGen.GCInfo.gcRegByrefSetCur = default;
            codeGen.resetFramePointerUsedWritePhase();
            codeGen.IsFramePointerUsed = true;
            compiler.compLclFrameSize = 64;
            compiler.compCalleeRegsPushed = 2;

            action(compiler, codeGen);
        });
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "compProfilerHookNeeded")]
    private static extern ref bool ProfilerHookNeeded(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genInstrWithConstant")]
    private static extern bool GenInstrWithConstant(
        CodeGen codeGen,
        instruction ins,
        emitAttr attr,
        regNumber reg1,
        regNumber reg2,
        nint immediate,
        regNumber tempReg,
        bool inUnwindRegion);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "treeLifeUpdater")]
    private static extern ref TreeLifeUpdater? LifeUpdater(CodeGen codeGen);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGfreeBase")]
    internal static extern ref List<Emitter.instrDesc>? CurrentInstructionBuffer(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGsize")]
    internal static extern ref int CurrentInstructionGroupSize(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIG")]
    private static extern ref insGroup? CurrentGroup(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitIGlist")]
    private static extern ref insGroup? FirstGroup(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGjmpList")]
    private static extern ref Emitter.instrDescJmp? CurrentJumpList(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitThisGCrefRegs")]
    private static extern ref regMask CurrentGcRefRegs(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genReportSameRegGCStore")]
    private static extern void ReportSameRegGCStore(
        CodeGen codeGen, var_types targetType, GenTree data, regNumber dataReg, regNumber targetReg);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_regType")]
    private static extern ref InlineArrayMaxRetRegCount<var_types> ReturnTypes(ref ReturnTypeDesc descriptor);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurCodeOffset")]
    private static extern ref int CurrentCodeOffset(Emitter emitter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "genRestoreCalleeSavedRegistersHelpRiscV64")]
    private static extern void RestoreCalleeSavedRegisters(CodeGen codeGen, regMaskTP mask, regNumber baseReg,
        int offset, bool reportUnwindData);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_UseBlockInit")]
    private static extern void SetUseBlockInit(CodeGen codeGen, bool value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "emitSizeOfInsDsc")]
    private static extern int DescriptorSize(Emitter emitter, Emitter.instrDesc descriptor);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "emitDispBranchLabelRiscV64")]
    private static extern void EmitDispBranchLabel(Emitter emitter, Emitter.instrDesc id);

    private static string DisassembleBranchLabel(Emitter emitter, Emitter.instrDesc id)
    {
        using var stream = new MemoryStream();
        using var writer = new JitTextWriter(stream, leaveOpen: true);
        var previousWriter = s_jitstdout;

        try
        {
            s_jitstdout = writer;
            EmitDispBranchLabel(emitter, id);
            writer.Flush();
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        finally
        {
            s_jitstdout = previousWriter;
        }
    }

    private sealed class DescriptorSizeProbe : Emitter.instrDesc
    {
        public override int NativeLogicalSize
            => throw new AssertionException("RISC-V descriptor size must be selected by instruction options.");
    }
}
