// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using NUnit.Framework;
using static RyuJitSharp.CorJitResult;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.instruction;
using static RyuJitSharp.insOpts;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

internal static class Arm64CodeGenSwitchTableTests
{
    [Test]
    public static void TableSwitchDispatchRecordsIndexedLoadThenFailsAtUnportedBlockAddress()
    {
        Assume.That(Configuration.TARGET_ARM64);
        Arm64CodeGenLocalVariableTests.WithCodeGen((compiler, codeGen) =>
        {
            var index = compiler.gtNewIconNode(TYP_I_IMPL, 2);
            index.RegNum = REG_ARM64_R1;
            var table = new GenTree(GT_JMPTABLE, TYP_I_IMPL)
            {
                RegNum = REG_ARM64_R2,
            };
            var tree = new GenTreeOp(GT_SWITCH_TABLE, TYP_VOID, index, table);
            codeGen.InternalRegisters.Add(tree,
                regMaskTP.CreateFromRegNum(REG_ARM64_R3, REG_ARM64_R3.SingleTypeMask));
            compiler.fgFirstBB = new BasicBlock(null, null);

            var failure = Assert.Throws<FatalJitException>(() => codeGen.genCodeForTreeNode(tree)) ??
                throw new AssertionException("The unported ARM64 block-address dependency did not fail.");

            Assert.That(failure.Result, Is.EqualTo(CORJIT_SKIPPED));
            Assert.That(failure.ErrorCode, Is.EqualTo(FatalJitErrorCode.ARM64BlockRelativeAddressRecordingIsNotPorted));

            var descriptors = Arm64CodeGenLocalVariableTests.Descriptors(codeGen.Emitter);
            Assert.That(descriptors, Has.Count.EqualTo(1));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(INS_ldr));
            Assert.That(descriptors[0].idOpSize(), Is.EqualTo(EA_4BYTE));
            Assert.That(descriptors[0].idReg1(), Is.EqualTo(REG_ARM64_R2));
            Assert.That(descriptors[0].idReg2(), Is.EqualTo(REG_ARM64_R2));
            Assert.That(descriptors[0].idReg3(), Is.EqualTo(REG_ARM64_R1));
            Assert.That(descriptors[0].idInsOpt(), Is.EqualTo(INS_OPTS_LSL));
            Assert.That(descriptors[0].idReg3Scaled(), Is.True);
        });
    }

    [Test]
    public static void JumpTableDispatchRecordsRelativeTargets()
    {
        Assume.That(Configuration.TARGET_ARM64);
        Arm64CodeGenLocalVariableTests.WithCodeGen((compiler, codeGen) =>
        {
            var block = BasicBlock.New(compiler, BBKinds.BBJ_SWITCH);
            var target = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            target.SetFlags(BasicBlockFlags.BBF_HAS_LABEL);
            var edge = new FlowEdge(block, target, null);
            var targets = new BBswtDesc([edge], [0], hasDefault: true);
            targets.Cases[0] = edge;
            block.SwitchTargets = targets;
            compiler.compCurBB = block;
            var tree = new GenTree(GT_JMPTABLE, TYP_I_IMPL)
            {
                RegNum = REG_ARM64_R3,
            };

            codeGen.genCodeForTreeNode(tree);

            var section = codeGen.Emitter.emitConsDsc.dsdList;
            Assert.That(section, Is.Not.Null);
            Assert.That(section!.Blocks[0], Is.SameAs(target));
            var descriptors = Arm64CodeGenLocalVariableTests.Descriptors(codeGen.Emitter);
            Assert.That(descriptors, Has.Count.EqualTo(1));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(INS_adr));
            Assert.That(descriptors[0].idReg1(), Is.EqualTo(REG_ARM64_R3));
        });
    }
}
