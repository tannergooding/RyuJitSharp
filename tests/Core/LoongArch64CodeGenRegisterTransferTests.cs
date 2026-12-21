// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.instruction;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class LoongArch64CodeGenRegisterTransferTests
{
    [TestCase(REG_LOONGARCH64_T0, REG_LOONGARCH64_T1, TYP_LONG, INS_mov)]
    [TestCase(REG_LOONGARCH64_F0, REG_LOONGARCH64_F1, TYP_FLOAT, INS_fmov_s)]
    [TestCase(REG_LOONGARCH64_T0, REG_LOONGARCH64_F0, TYP_FLOAT, INS_movgr2fr_d)]
    [TestCase(REG_LOONGARCH64_F0, REG_LOONGARCH64_T0, TYP_FLOAT, INS_movfr2gr_d)]
    public static void RegisterArgumentMoveReachesLoongArchInstructionRecording(
        regNumber sourceReg, regNumber targetReg, var_types type, instruction expected)
    {
        WithCodeGen(codeGen =>
        {
            var operand = new GenTreePhysReg(sourceReg, type) { RegNum = sourceReg };
            var tree = new GenTreeUnOp(GT_PUTARG_REG, type, operand) { RegNum = targetReg };

            codeGen.genPutArgReg(tree);
            var descriptor = LastInstruction(codeGen.Emitter);
            Assert.That(descriptor?.idIns(), Is.EqualTo(expected));
            Assert.That(descriptor!.idReg1(), Is.EqualTo(targetReg));
            Assert.That(descriptor.idReg2(), Is.EqualTo(sourceReg));
        });
    }

    [Test]
    public static void PhysicalRegisterMoveReachesLoongArchInstructionRecording()
    {
        WithCodeGen(codeGen =>
        {
            var tree = new GenTreePhysReg(REG_LOONGARCH64_T0, TYP_BYREF) { RegNum = REG_LOONGARCH64_T1 };

            codeGen.genCodeForPhysReg(tree);
            var descriptor = LastInstruction(codeGen.Emitter);
            Assert.That(descriptor?.idIns(), Is.EqualTo(INS_mov));
            Assert.That(descriptor!.idReg1(), Is.EqualTo(REG_LOONGARCH64_T1));
            Assert.That(descriptor.idReg2(), Is.EqualTo(REG_LOONGARCH64_T0));
        });
    }

    private static void WithCodeGen(Action<CodeGen> action)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64);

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
            codeGen.RegSet.rsClearRegsModified();
            codeGen.Emitter.emitBegCG(compiler, default);
            codeGen.Emitter.Init();
            codeGen.Emitter.emitBegFN(false, TestConfiguration.IsDebug);
            action(codeGen);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "treeLifeUpdater")]
    private static extern ref TreeLifeUpdater? LifeUpdater(CodeGen codeGen);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "emitLastIns")]
    private static extern ref Emitter.instrDesc? LastInstruction(Emitter emitter);
}
