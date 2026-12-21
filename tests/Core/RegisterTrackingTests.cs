// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Runtime.CompilerServices;
using System.IO;
using System.Text;
using NUnit.Framework;
using static RyuJitSharp.Globals;
using static RyuJitSharp.LsraGlobals;
using static RyuJitSharp.regMask;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.GenTreeFlags;
using VarSetOps = RyuJitSharp.BitSetOps<RyuJitSharp.Compiler, RyuJitSharp.TrackedVarBitSetTraits>;

namespace RyuJitSharp.UnitTests;

internal static unsafe class RegisterTrackingTests
{
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public static void LocalRegisterLifeGivesDeathPriorityOverBirth(bool born, bool dying)
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            compiler.lvaTable = [new() { Type = TYP_INT, lvTracked = true, lvLRACandidate = true, RegNum = REG_X64_RAX }];
            compiler.lvaCount = 1;
            compiler.lvaTrackedCount = 1;
            GenTree? tree = TestConfiguration.IsDebug ? compiler.gtNewLclvNode(TYP_INT, 0) : null;
            var rbxMask = TestConfiguration.XarchRbxMask;
            codeGen.RegSet.SetMaskVars(dying ? RBM_RAX | rbxMask : rbxMask);

            codeGen.genUpdateRegLife(in compiler.lvaTable[0], born, dying, tree);

            Assert.That(codeGen.RegSet.GetMaskVars(), Is.EqualTo(dying ? rbxMask : RBM_RAX | rbxMask));
        });
    }

    [Test]
    public static void AlwaysAliveMemoryLocalMayAlreadyOccupyItsRegisterAtBirth()
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            compiler.lvaTable = [
                new() { Type = TYP_REF, lvTracked = true, lvLRACandidate = true, RegNum = REG_X64_RAX, lvSpillAtSingleDef = true },
            ];
            compiler.lvaCount = 1;
            compiler.lvaTrackedCount = 1;
            GenTree? tree = TestConfiguration.IsDebug ? compiler.gtNewLclvNode(TYP_REF, 0) : null;
            codeGen.RegSet.SetMaskVars(RBM_RAX);

            codeGen.genUpdateRegLife(in compiler.lvaTable[0], true, false, tree);

            Assert.That(codeGen.RegSet.GetMaskVars(), Is.EqualTo(RBM_RAX));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void ScalarLocalLocationUsesTheDefinitionOrCopyRegister(bool copy)
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            compiler.lvaTable = [new() { Type = TYP_INT, lvLRACandidate = true, RegNum = REG_X64_STK }];
            compiler.lvaCount = 1;
            GenTree tree = compiler.gtNewLclvNode(TYP_INT, 0);
            if (copy)
            {
                tree = new GenTreeCopyOrReload(GT_COPY, TYP_INT, tree);
            }
            tree.RegNum = REG_X64_R8;

            codeGen.genUpdateVarReg(ref compiler.lvaTable[0], tree);

            Assert.That(compiler.lvaTable[0].RegNum, Is.EqualTo(REG_X64_R8));
            Assert.That(codeGen.genGetRegMask(in compiler.lvaTable[0]), Is.EqualTo(RBM_R8));
        });
    }

    [Test]
    public static void PromotedLocalMaskOnlyIncludesRegisterResidentFields()
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            compiler.lvaEnregMultiRegVars = true;
            compiler.lvaTable = [
                new() { Type = TYP_STRUCT, lvPromoted = true, lvFieldLclStart = 1, lvFieldCnt = 2 },
                new() { Type = TYP_INT, lvIsStructField = true, lvLRACandidate = true, RegNum = REG_X64_RAX },
                new() { Type = TYP_DOUBLE, lvIsStructField = true, lvLRACandidate = true, RegNum = REG_X64_STK },
            ];
            compiler.lvaCount = 3;
            var tree = compiler.gtNewLclvNode(TYP_STRUCT, 0).AsLclVar();
            tree.Flags |= GTF_VAR_MULTIREG;
            tree.SetRegNumByIdx(REG_X64_XMM1, 1);
            Assert.That(codeGen.genGetRegMask(tree), Is.EqualTo(RBM_RAX));

            var source = compiler.gtNewLclvNode(TYP_STRUCT, 0);
            var store = new GenTreeLclVar(TYP_STRUCT, 0, source);
            store.Flags |= GTF_VAR_MULTIREG;
            store.SetRegNumByIdx(REG_X64_XMM1, 1);
            codeGen.genUpdateVarReg(ref compiler.lvaTable[2], store, 1);

            Assert.That(compiler.lvaTable[2].RegNum, Is.EqualTo(REG_X64_XMM1));
            Assert.That(codeGen.genGetRegMask(tree), Is.EqualTo(RBM_RAX | RBM_X64_XMM1));
        });
    }

    [Test]
    public static void LocalRegisterMaskPreservesVectorAndMaskRegisterBanks()
    {
        Assume.That(Configuration.TARGET_AMD64 && Configuration.FEATURE_MASKED_HW_INTRINSICS,
            "This test requires AMD64 masked hardware intrinsics.");

        WithCompiler(minOpts: true, (compiler, codeGen) => {
            compiler.lvaTable = [
                new() { Type = TYP_SIMD16, lvLRACandidate = true, RegNum = REG_X64_XMM31 },
                new() { Type = TYP_MASK, lvLRACandidate = true, RegNum = REG_X64_K1 },
            ];
            compiler.lvaCount = 2;

            Assert.That(codeGen.genGetRegMask(in compiler.lvaTable[0]), Is.EqualTo(RBM_X64_XMM31));
            Assert.That(codeGen.genGetRegMask(in compiler.lvaTable[1]), Is.EqualTo(RBM_X64_K1));
        });
    }

    [Test]
    public static void GcRegisterStatePreservesLiveVariablesAndReclassifiesReferences()
    {
        WithCompiler(minOpts: true, (_, codeGen) => {
            ref var gc = ref codeGen.GCInfo;
            ref var registers = ref codeGen.RegSet;
            var pointers = new regMaskTP(SRBM_X64_RAX | SRBM_X64_RBX);
            gc.gcMarkRegSetGCref(pointers);
            gc.gcMarkRegPtrVal(REG_X64_RAX, TYP_BYREF);
            registers.SetMaskVars(pointers);
            gc.gcMarkRegSetNpt(pointers);
            Assert.That(gc.gcRegGCrefSetCur, Is.EqualTo(TestConfiguration.XarchRbxMask));
            Assert.That(gc.gcRegByrefSetCur, Is.EqualTo(RBM_RAX));

            registers.RemoveMaskVars(RBM_RAX);
            gc.gcMarkRegPtrVal(REG_X64_RAX, TYP_INT);
            Assert.That(gc.gcRegByrefSetCur, Is.EqualTo(RBM_NONE));
            Assert.That(gc.gcRegGCrefSetCur, Is.EqualTo(TestConfiguration.XarchRbxMask));

            registers.ClearMaskVars();
            gc.gcMarkRegSetNpt(pointers);
            Assert.That(gc.gcRegGCrefSetCur, Is.EqualTo(RBM_NONE));
        });
    }

    [Test]
    public static void GcBlockResetDoesNotDiscardTrackedStackPointerClassification()
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            compiler.lvaTrackedCount = 2;
            compiler.lvaTrackedCountInSizeTUnits = 1;
            ref var gc = ref codeGen.GCInfo;
            gc.gcTrkStkPtrLcls = VarSetOps.MakeEmpty(compiler);
            VarSetOps.AddElemD(compiler, gc.gcTrkStkPtrLcls, 0);
            gc.gcVarPtrSetCur = VarSetOps.MakeEmpty(compiler);
            VarSetOps.AddElemD(compiler, gc.gcVarPtrSetCur, 1);
            gc.gcRegGCrefSetCur = RBM_RAX;
            gc.gcRegByrefSetCur = TestConfiguration.XarchRbxMask;

            gc.gcResetForBB();

            Assert.That(gc.gcRegGCrefSetCur, Is.EqualTo(RBM_NONE));
            Assert.That(gc.gcRegByrefSetCur, Is.EqualTo(RBM_NONE));
            Assert.That(VarSetOps.IsMember(compiler, gc.gcTrkStkPtrLcls, 0), Is.True);
            Assert.That(VarSetOps.IsMember(compiler, gc.gcVarPtrSetCur, 1), Is.False);
        });
    }

    [TestCase(REG_X64_RAX, EA_1BYTE, "al")]
    [TestCase(REG_X64_RAX, EA_2BYTE, "ax")]
    [TestCase(REG_X64_RAX, EA_4BYTE, "eax")]
    [TestCase(REG_X64_RAX, EA_64BIT_GCREF, "rax")]
    [TestCase(REG_X64_RSI, EA_1BYTE, "sil")]
    [TestCase(REG_X64_R8, EA_1BYTE, "r8b")]
    [TestCase(REG_X64_R15, EA_2BYTE, "r15w")]
    [TestCase(REG_X64_R16, EA_4BYTE, "r16d")]
    [TestCase(REG_X64_XMM0, EA_8BYTE, "xmm0")]
    [TestCase(REG_X64_XMM15, EA_32BYTE, "ymm15")]
    [TestCase(REG_X64_XMM31, EA_64BYTE, "zmm31")]
    [TestCase(REG_X64_K1, EA_64BYTE, "k1")]
    public static void EmitterRegisterNamesMatchNativeSizeAndRegisterClass(
        regNumber reg, emitAttr attr, string expected)
    {
        WithCompiler(minOpts: true, (_, codeGen) =>
            Assert.That(codeGen.Emitter.emitRegName(reg, attr, varName: false), Is.EqualTo(expected)));
    }

    [Test]
    public static void GcRegisterDiagnosticsPreserveTransitionsAndForcedUnchangedOutput()
    {
        Assume.That(TestConfiguration.IsDebug, "This test requires Debug GC diagnostics.");

        WithCompiler(minOpts: true, (compiler, codeGen) => {
            TestConfiguration.EnableVerbose(compiler);
            using var stream = new MemoryStream();
            using var writer = new JitTextWriter(stream, leaveOpen: true);
            var previous = s_jitstdout;
            try
            {
                s_jitstdout = writer;
                codeGen.GCInfo.gcMarkRegSetGCref(RBM_RAX);
                codeGen.GCInfo.gcMarkRegSetByref(RBM_RAX);
                codeGen.GCInfo.gcMarkRegSetByref(RBM_RAX, forceOutput: true);
                writer.Flush();
            }
            finally
            {
                s_jitstdout = previous;
            }

            var indent = new string('\t', 7);
            Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo(
                $"{indent}GC regs: 0000 {{}} => 0001 {{rax}}{Environment.NewLine}" +
                $"{indent}GC regs: 0001 {{rax}} => 0000 {{}}{Environment.NewLine}" +
                $"{indent}Byref regs: 0000 {{}} => 0001 {{rax}}{Environment.NewLine}" +
                $"{indent}Byref regs: (unchanged) 0001 {{rax}}{Environment.NewLine}"));
        });
    }

    [TestCase(TYP_INT)]
    [TestCase(TYP_LONG)]
    [TestCase(TYP_REF)]
    [TestCase(TYP_BYREF)]
    [TestCase(TYP_FLOAT)]
    [TestCase(TYP_DOUBLE)]
    [TestCase(TYP_SIMD16)]
    [TestCase(TYP_SIMD32)]
    [TestCase(TYP_SIMD64)]
    [TestCase(TYP_MASK)]
    public static void TypeSelectsTheNativeRegisterMaskBankWithoutFiltering(var_types type)
    {
        if (type is TYP_SIMD8 or TYP_SIMD12 or TYP_SIMD16 or TYP_SIMD32 or TYP_SIMD64)
        {
            Assume.That(Configuration.FEATURE_SIMD, "SIMD register types require SIMD support.");
        }
        else if (type == TYP_MASK)
        {
            Assume.That(Configuration.FEATURE_MASKED_HW_INTRINSICS,
                "Mask register types require masked hardware intrinsics.");
        }

        var mask = new regMaskTP(SRBM_X64_RAX | SRBM_XMM6);
        if (Configuration.FEATURE_MASKED_HW_INTRINSICS)
        {
            mask |= regMaskTP.CreateFromRegNum(REG_X64_K1, genSingleTypeRegMask(REG_X64_K1));
        }
        var expected = varTypeIsMask(type) ? mask.MskRegSet : mask.Lower;

        Assert.That(mask.GetRegSetForType(type), Is.EqualTo(expected));
    }

    [Test]
    public static void ModifiedMaskAccumulatesAndClassifiesRegisters()
    {
        WithCompiler(minOpts: true, (_, codeGen) => {
            ref var registers = ref codeGen.RegSet;
            registers.rsClearRegsModified();

            var modified = new regMaskTP(SRBM_X64_RAX | SRBM_X64_RBX | SRBM_XMM6);
            registers.rsSetRegsModified(modified);
            registers.rsSetRegsModified(new regMaskTP(SRBM_X64_RBX), suppressDump: true);

            var savedFloat = Configuration.UNIX_AMD64_ABI ? RBM_NONE : new regMaskTP(SRBM_XMM6);
            Assert.That(registers.rsGetModifiedRegsMask(), Is.EqualTo(modified));
            Assert.That(registers.rsGetModifiedCalleeSavedRegsMask(),
                Is.EqualTo(new regMaskTP(SRBM_X64_RBX) | savedFloat));
            Assert.That(registers.rsGetModifiedIntCalleeSavedRegsMask(), Is.EqualTo(new regMaskTP(SRBM_X64_RBX)));
            Assert.That(registers.rsGetModifiedOsrIntCalleeSavedRegsMask(), Is.EqualTo(new regMaskTP(SRBM_X64_RBX)));
            Assert.That(registers.rsGetModifiedFltCalleeSavedRegsMask(), Is.EqualTo(savedFloat));
            Assert.That(registers.rsRegsModified(new regMaskTP(SRBM_X64_RBX)), Is.True);
            Assert.That(registers.rsRegsModified(new regMaskTP(SRBM_X64_RCX)), Is.False);

            registers.rsClearRegsModified();
            Assert.That(registers.rsGetModifiedRegsMask(), Is.EqualTo(RBM_NONE));
        });
    }

    [Test]
    public static void VerifyRegisterUsedAddsRegisterToModifiedMask()
    {
        WithCompiler(minOpts: true, (_, codeGen) => {
            ref var registers = ref codeGen.RegSet;
            registers.rsClearRegsModified();

            registers.verifyRegUsed(REG_X64_RBX);

            Assert.That(registers.rsGetModifiedRegsMask(), Is.EqualTo(new regMaskTP(SRBM_X64_RBX)));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public static void VerifyRegistersUsedSkipsMinOptsButMarksOptimizedRegisters(bool minOpts)
    {
        WithCompiler(minOpts, (_, codeGen) => {
            ref var registers = ref codeGen.RegSet;
            registers.rsClearRegsModified();

            registers.verifyRegistersUsed(RBM_NONE);
            registers.verifyRegistersUsed(new regMaskTP(SRBM_X64_RBX | SRBM_X64_RAX));

            Assert.That(registers.rsGetModifiedRegsMask(),
                Is.EqualTo(minOpts ? RBM_NONE : new regMaskTP(SRBM_X64_RBX | SRBM_X64_RAX)));
        });
    }

    [Test]
    public static void FinalFrameLayoutAllowsAlreadySavedAndCallerSavedRegisters()
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            ref var registers = ref codeGen.RegSet;
            registers.rsClearRegsModified();
            registers.rsSetRegsModified(new regMaskTP(SRBM_X64_RBX));
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;

            registers.rsSetRegsModified(new regMaskTP(SRBM_X64_RBX | SRBM_X64_RAX));

            Assert.That(registers.rsGetModifiedRegsMask(), Is.EqualTo(new regMaskTP(SRBM_X64_RBX | SRBM_X64_RAX)));
        });
    }

    [TestCase(InsGroupFlags.Prolog)]
    [TestCase(InsGroupFlags.FuncletProlog)]
    [TestCase(InsGroupFlags.Epilog)]
    [TestCase(InsGroupFlags.FuncletEpilog)]
    public static void FinalFrameLayoutAllowsCalleeSavedChangesInPrologAndEpilogGroups(InsGroupFlags phase)
    {
        WithCompiler(minOpts: true, (compiler, codeGen) => {
            ref var registers = ref codeGen.RegSet;
            registers.rsClearRegsModified();
            compiler.lvaDoneFrameLayout = Compiler.FINAL_FRAME_LAYOUT;
            codeGen.Emitter.emitCurIG = new insGroup { igFlags = phase };

            registers.rsSetRegsModified(new regMaskTP(SRBM_X64_RBX));
            Assert.That(registers.rsGetModifiedCalleeSavedRegsMask(), Is.EqualTo(new regMaskTP(SRBM_X64_RBX)));
            Assert.That(registers.rsGetModifiedRegsMask(), Is.EqualTo(new regMaskTP(SRBM_X64_RBX)));
        });
    }

    private static void WithCompiler(bool minOpts, Action<Compiler, CodeGen> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(minOpts);
        var codeGen = new CodeGen(compiler);
        compiler.codeGen = codeGen;
        if (TestConfiguration.IsDebug)
        {
            JitTls.Compiler = compiler;
        }
        try
        {
            action(compiler, codeGen);
        }
        finally
        {
            if (TestConfiguration.IsDebug)
            {
                JitTls.Compiler = previous;
            }
        }
    }
}
