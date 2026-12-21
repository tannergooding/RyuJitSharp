// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.instruction;
using static RyuJitSharp.insOpts;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class Arm64CodeGenBinaryTargetTests
{
    [Test]
    public static void RegisterOperandsUseTheMappedArithmeticInstruction()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var right = Register(compiler, TYP_LONG, REG_ARM64_R1);
            var tree = new GenTreeOp(GT_ADD, TYP_LONG, left, right)
            {
                RegNum = REG_ARM64_R2,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_add));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_ARM64_R2));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void CommutativeTernaryAcceptsAContainedIntegerImmediateOnEitherSide(bool immediateIsFirst)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var register = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var immediate = compiler.gtNewIconNode(TYP_LONG, 7);
            immediate.IsContained = true;
            var src1 = immediateIsFirst ? immediate : register;
            var src2 = immediateIsFirst ? register : immediate;
            var tree = new GenTreeOp(GT_ADD, TYP_LONG, src1, src2)
            {
                RegNum = REG_ARM64_R2,
            };

            var result = codeGen.Emitter.emitInsTernary(INS_add, EA_8BYTE, tree, src1, src2);

            Assert.That(result, Is.EqualTo(REG_ARM64_R2));
            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_add));
            Assert.That(descriptor.idInsFmt(), Is.EqualTo(Emitter.insFormat.IF_ARM64_DI_2A));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_ARM64_R2));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_ARM64_R0));
            Assert.That(descriptor.idSmallCns(), Is.EqualTo(7));
        });
    }

    [TestCase(GT_ADD, INS_madd)]
    [TestCase(GT_SUB, INS_msub)]
    public static void ContainedMultiplyUsesTheFusedArithmeticInstruction(genTreeOps oper, instruction expected)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var addend = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var left = Register(compiler, TYP_LONG, REG_ARM64_R1);
            var right = Register(compiler, TYP_LONG, REG_ARM64_R2);
            var multiply = new GenTreeOp(GT_MUL, TYP_LONG, left, right)
            {
                IsContained = true,
            };
            var tree = new GenTreeOp(oper, TYP_LONG, addend, multiply)
            {
                RegNum = REG_ARM64_R3,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(expected));
            Assert.That(descriptor.idReg1(), Is.EqualTo(REG_ARM64_R3));
        });
    }

    [Test]
    public static void ContainedShiftUsesFlagSettingArithmeticAndTheShiftOption()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var shiftedValue = Register(compiler, TYP_LONG, REG_ARM64_R1);
            var amount = compiler.gtNewIconNode(TYP_INT, 7);
            amount.IsContained = true;
            var shift = new GenTreeOp(GT_LSH, TYP_LONG, shiftedValue, amount)
            {
                IsContained = true,
            };
            var tree = new GenTreeOp(GT_ADD, TYP_LONG, left, shift)
            {
                RegNum = REG_ARM64_R2,
                Flags = GTF_SET_FLAGS,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_adds));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_LSL));
        });
    }

    [Test]
    public static void ContainedRotateUsesTheRotateOperandForm()
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var rotatedValue = Register(compiler, TYP_LONG, REG_ARM64_R1);
            var amount = compiler.gtNewIconNode(TYP_INT, 11);
            amount.IsContained = true;
            var rotate = new GenTreeOp(GT_ROR, TYP_LONG, rotatedValue, amount)
            {
                IsContained = true,
            };
            var tree = new GenTreeOp(GT_XOR, TYP_LONG, left, rotate)
            {
                RegNum = REG_ARM64_R2,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_eor));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(INS_OPTS_ROR));
        });
    }

    [TestCase(false, INS_OPTS_SXTB)]
    [TestCase(true, INS_OPTS_UXTB)]
    public static void ContainedCastUsesItsSignednessForTheExtendedOperand(bool isUnsigned, insOpts expected)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var castOperand = Register(compiler, TYP_INT, REG_ARM64_R1);
            var castType = isUnsigned ? TYP_UBYTE : TYP_BYTE;
            var cast = compiler.gtNewCastNode(TYP_LONG, castOperand, isUnsigned, castType);
            cast.IsContained = true;
            var tree = new GenTreeOp(GT_ADD, TYP_LONG, left, cast)
            {
                RegNum = REG_ARM64_R2,
                Flags = GTF_SET_FLAGS,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_adds));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(expected));
        });
    }

    [TestCase(GT_ADD, false, INS_OPTS_SXTW)]
    [TestCase(GT_ADD, true, INS_OPTS_UXTW)]
    [TestCase(GT_SUB, false, INS_OPTS_SXTW)]
    [TestCase(GT_SUB, true, INS_OPTS_UXTW)]
    public static void ContainedBitfieldInsertUsesExtendedOperandAndShift(
        genTreeOps oper, bool isUnsigned, insOpts expected)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var castOperand = Register(compiler, TYP_INT, REG_ARM64_R1);
            var cast = compiler.gtNewCastNode(TYP_LONG, castOperand, isUnsigned, TYP_LONG);
            cast.IsContained = true;
            var shift = compiler.gtNewIconNode(TYP_INT, 2);
            shift.IsContained = true;
            var bitfield = new GenTreeOp(GT_BFIZ, TYP_LONG, cast, shift)
            {
                IsContained = true,
            };
            var tree = new GenTreeOp(oper, TYP_LONG, left, bitfield)
            {
                RegNum = REG_ARM64_R2,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptor = Descriptors(codeGen.Emitter).Single();
            Assert.That(descriptor.idIns(), Is.EqualTo(oper is GT_ADD ? INS_add : INS_sub));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(expected));
            Assert.That(descriptor.idSmallCns(), Is.EqualTo(2));
        });
    }

    [TestCase(false, INS_OPTS_SXTW)]
    [TestCase(true, INS_OPTS_UXTW)]
    public static void CompareUsesContainedBitfieldInsertExtensionAndShift(
        bool isUnsigned, insOpts expected)
    {
        WithCodeGen((compiler, codeGen) =>
        {
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var castOperand = Register(compiler, TYP_INT, REG_ARM64_R1);
            var cast = compiler.gtNewCastNode(TYP_LONG, castOperand, isUnsigned, TYP_LONG);
            cast.IsContained = true;
            var shift = compiler.gtNewIconNode(TYP_INT, 2);
            shift.IsContained = true;
            var bitfield = new GenTreeOp(GT_BFIZ, TYP_LONG, cast, shift)
            {
                IsContained = true,
            };
            var tree = new GenTreeOp(GT_LT, TYP_INT, left, bitfield)
            {
                RegNum = REG_ARM64_R2,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForCompare(tree);

            var descriptor = Descriptors(codeGen.Emitter).First();
            Assert.That(descriptor.idIns(), Is.EqualTo(INS_cmp));
            Assert.That(descriptor.idInsOpt(), Is.EqualTo(expected));
            Assert.That(descriptor.idSmallCns(), Is.EqualTo(2));
        });
    }

    [Test]
    public static void WindowsNativeAotSectionRelocationRecordsTheTwoTlsAdds()
    {
        Assume.That(Configuration.TARGET_WINDOWS, "Section-relative TLS relocations are Windows-specific.");
        WithCodeGen((compiler, codeGen) =>
        {
            compiler.opts.compReloc = true;
            var left = Register(compiler, TYP_LONG, REG_ARM64_R0);
            var offset = compiler.gtNewIconNode(TYP_LONG, 8);
            offset.Flags |= GTF_ICON_SECREL_OFFSET;
            offset.IsContained = true;
            var tree = new GenTreeOp(GT_ADD, TYP_LONG, left, offset)
            {
                RegNum = REG_ARM64_R1,
            };

            codeGen.genConsumeOperands(tree);
            codeGen.genCodeForBinary(tree);

            var descriptors = Descriptors(codeGen.Emitter);
            Assert.That(descriptors.Select(descriptor => descriptor.idIns()).ToArray(),
                Is.EqualTo([INS_add, INS_add]));
            Assert.That(descriptors[0].idInsFmt(), Is.EqualTo(Emitter.insFormat.IF_ARM64_DI_2A));
            Assert.That(descriptors[0].idInsOpt(), Is.EqualTo(INS_OPTS_LSL12));
            Assert.That(descriptors[0].idIsCnsReloc(), Is.True);
            Assert.That(descriptors[1].idIsCnsReloc(), Is.False);
            foreach (var descriptor in descriptors)
            {
                Assert.That(descriptor.idReg1(), Is.EqualTo(REG_ARM64_R1));
                Assert.That(descriptor.idReg2(), Is.EqualTo(REG_ARM64_R0));
                Assert.That(descriptor.idOpSize(), Is.EqualTo(EA_8BYTE));
                Assert.That(descriptor.idIsTlsGD(), Is.True);
                Assert.That((nint)descriptor.idAddr().iiaAddr, Is.EqualTo(offset.IconValue));
            }
            if (TestConfiguration.IsDebug)
            {
                foreach (var descriptor in descriptors)
                {
                    var debugInfo = descriptor.idDebugOnlyInfo()
                        ?? throw new AssertionException("Missing TLS relocation debug information.");
                    Assert.That(debugInfo.idMemCookie, Is.EqualTo(offset.IconValue));
                    Assert.That(debugInfo.idFlags, Is.EqualTo(GTF_EMPTY));
                }
            }
        }, CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI);
    }

    [Test]
    public static void TlsDescriptorRecordingForwardsDebugMetadata()
    {
        if (!TargetOS.IsUnix)
        {
            Assert.Ignore("The TLSDESC recording path is only supported on Unix targets.");
        }

        WithCodeGen((_, codeGen) =>
        {
            var address = (nint)0x1234;
            var targetHandle = (nuint)0x4321;
            var targetFlags = GTF_ICON_TLS_HDL | GTF_ICON_TLSGD_OFFSET;
            codeGen.Emitter.emitIns_Adrp_Ldr_Add(
                EA_8BYTE | EA_CNS_RELOC_FLG | EA_CNS_TLSGD_RELOC,
                REG_ARM64_R0,
                REG_ARM64_R1,
                address,
                targetHandle,
                targetFlags);

            var descriptors = Descriptors(codeGen.Emitter);
            var relocation = descriptors[0];
            Assert.That(relocation.idIns(), Is.EqualTo(INS_adrp));
            Assert.That(relocation.idIsDspReloc(), Is.True);
            Assert.That(relocation.idIsTlsGD(), Is.True);

            var debugInfo = relocation.idDebugOnlyInfo();
            if (TestConfiguration.IsDebug)
            {
                var requiredDebugInfo = debugInfo
                    ?? throw new AssertionException("Missing TLS descriptor debug information.");
                Assert.That(requiredDebugInfo.idMemCookie, Is.EqualTo((nint)targetHandle));
                Assert.That(requiredDebugInfo.idFlags, Is.EqualTo(targetFlags));
            }
            else if (debugInfo is not null)
            {
                Assert.That(debugInfo.idMemCookie, Is.Zero);
                Assert.That(debugInfo.idFlags, Is.EqualTo(GTF_EMPTY));
            }
        }, CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI);
    }

    private static GenTreeIntCon Register(Compiler compiler, var_types type, regNumber reg)
    {
        var node = compiler.gtNewIconNode(type, 7);
        node.RegNum = reg;

        return node;
    }

    private static void WithCodeGen(Action<Compiler, CodeGen> action,
        CORINFO_RUNTIME_ABI targetAbi = CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI)
    {
        Assume.That(Configuration.TARGET_ARM64);

        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        compiler.eeInfoInitialized = true;
        compiler.eeInfo.targetAbi = targetAbi;
        compiler.compCurLife = VarSetOps.MakeEmpty(compiler);
        JitTls.Compiler = compiler;
        try
        {
            var codeGen = new CodeGen(compiler);
            compiler.codeGen = codeGen;
            codeGen.RegSet.rsClearRegsModified();
            codeGen.Emitter.emitBegCG(compiler, default);
            codeGen.Emitter.Init();
            codeGen.Emitter.emitBegFN(false, TestConfiguration.IsDebug);
            LifeUpdater(codeGen) = new TreeLifeUpdater(compiler, forCodeGen: true);

            action(compiler, codeGen);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    private static List<Emitter.instrDesc> Descriptors(Emitter emitter)
    {
        return CurrentDescriptors(emitter) ?? throw new AssertionException("No instructions were recorded.");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "treeLifeUpdater")]
    private static extern ref TreeLifeUpdater? LifeUpdater(CodeGen codeGen);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitCurIGfreeBase")]
    private static extern ref List<Emitter.instrDesc>? CurrentDescriptors(Emitter emitter);
}
