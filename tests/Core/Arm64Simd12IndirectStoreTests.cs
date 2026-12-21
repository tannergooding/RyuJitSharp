// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using NUnit.Framework;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.CorJitResult;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.emitAttr;
using static RyuJitSharp.instruction;
using static RyuJitSharp.regNumber;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class Arm64Simd12IndirectStoreTests
{
    [TestCase(false)]
    [TestCase(true)]
    public static void StoresEightBytesThenExtractsAndStoresTheUpperFourBytes(bool isVolatile)
    {
        Assume.That(Configuration.TARGET_ARM64 && Configuration.FEATURE_SIMD);
        Arm64CodeGenLocalVariableTests.WithCodeGen((compiler, codeGen) =>
        {
            var address = compiler.gtNewIconNode(TYP_BYREF, 0);
            address.RegNum = REG_ARM64_R2;
            var data = new GenTreeVecCon(TYP_SIMD12)
            {
                RegNum = REG_ARM64_V1,
            };
            var store = new GenTreeStoreInd(TYP_SIMD12, address, data);
            if (isVolatile)
            {
                store.Flags |= GTF_IND_VOLATILE;
            }
            codeGen.InternalRegisters.Add(store, RBM_ARM64_R10);

            codeGen.genCodeForStoreInd(store);

            var descriptors = Arm64CodeGenLocalVariableTests.Descriptors(codeGen.Emitter);
            Assert.That(descriptors, Has.Count.EqualTo(isVolatile ? 4 : 3));
            var firstStoreIndex = isVolatile ? 1 : 0;
            if (isVolatile)
            {
                Assert.That(descriptors[0].idIns(), Is.EqualTo(INS_dmb));
            }

            Assert.That(descriptors[firstStoreIndex].idIns(), Is.EqualTo(INS_str));
            Assert.That(descriptors[firstStoreIndex].idOpSize(), Is.EqualTo(EA_8BYTE));
            Assert.That(descriptors[firstStoreIndex].idReg1(), Is.EqualTo(REG_ARM64_V1));
            Assert.That(descriptors[firstStoreIndex].idReg2(), Is.EqualTo(REG_ARM64_R2));

            Assert.That(descriptors[firstStoreIndex + 1].idIns(), Is.EqualTo(INS_mov));
            Assert.That(descriptors[firstStoreIndex + 1].idOpSize(), Is.EqualTo(EA_4BYTE));
            Assert.That(descriptors[firstStoreIndex + 1].idReg1(), Is.EqualTo(REG_ARM64_R10));
            Assert.That(descriptors[firstStoreIndex + 1].idReg2(), Is.EqualTo(REG_ARM64_V1));
            Assert.That(descriptors[firstStoreIndex + 1].idSmallCns(), Is.EqualTo(2));

            Assert.That(descriptors[firstStoreIndex + 2].idIns(), Is.EqualTo(INS_str));
            Assert.That(descriptors[firstStoreIndex + 2].idOpSize(), Is.EqualTo(EA_4BYTE));
            Assert.That(descriptors[firstStoreIndex + 2].idReg1(), Is.EqualTo(REG_ARM64_R10));
            Assert.That(descriptors[firstStoreIndex + 2].idReg2(), Is.EqualTo(REG_ARM64_R2));
            // A 4-byte store encodes an 8-byte offset as two words.
            Assert.That(descriptors[firstStoreIndex + 2].idSmallCns(), Is.EqualTo(2));
            Assert.That(store.Addr, Is.SameAs(address));
        });
    }

    [Test]
    public static void ScalarStoresRecordTheIndirectStore()
    {
        Assume.That(Configuration.TARGET_ARM64);
        Arm64CodeGenLocalVariableTests.WithCodeGen((compiler, codeGen) =>
        {
            var address = compiler.gtNewIconNode(TYP_BYREF, 0);
            address.RegNum = REG_ARM64_R2;
            var data = compiler.gtNewIconNode(TYP_INT, 7);
            data.RegNum = REG_ARM64_R3;
            var store = new GenTreeStoreInd(TYP_INT, address, data);

            codeGen.genCodeForStoreInd(store);

            var descriptors = Arm64CodeGenLocalVariableTests.Descriptors(codeGen.Emitter);
            Assert.That(descriptors, Has.Count.EqualTo(1));
            Assert.That(descriptors[0].idIns(), Is.EqualTo(INS_str));
            Assert.That(descriptors[0].idOpSize(), Is.EqualTo(EA_4BYTE));
            Assert.That(descriptors[0].idReg1(), Is.EqualTo(REG_ARM64_R3));
            Assert.That(descriptors[0].idReg2(), Is.EqualTo(REG_ARM64_R2));
        });
    }
}
