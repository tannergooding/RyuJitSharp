using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.Globals;
using static RyuJitSharp.NamedIntrinsic;
using static RyuJitSharp.RmwStatus;
using static RyuJitSharp.VNFunc;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;
using BitOps = RyuJitSharp.BitSetOps<RyuJitSharp.BitVecTraits, RyuJitSharp.BitVecTraits>;

namespace RyuJitSharp.UnitTests;

internal static unsafe class CompilerTargetConfigurationTests
{
    [Test]
    public static void LongConstantFactoryUsesTheTargetWidthRepresentation()
    {
        WithCompiler(compiler => {
            const long value = 0x1234567887654321L;
            var constant = compiler.gtNewLconNode(value);

            Assert.That(constant.Type, Is.EqualTo(TYP_LONG));
            Assert.That(constant.LngValue, Is.EqualTo(value));

            if (Configuration.TARGET_64BIT)
            {
                Assert.That(constant, Is.TypeOf<GenTreeIntCon>());
            }
            else
            {
                Assert.That(constant, Is.TypeOf<GenTreeLngCon>());
            }
        });
    }

    [Test]
    public static void MaximumGprTypeUsesLongWidthWhenLongsAreNotDecomposed()
    {
        Assume.That(!Configuration.LOWER_DECOMPOSE_LONGS);

        WithCompiler(compiler => Assert.That(compiler.roundDownMaxType(8), Is.EqualTo(TYP_LONG)));
    }

    [TestCase(long.MinValue)]
    [TestCase(long.MaxValue)]
    [TestCase(0x1234567887654321L)]
    [TestCase(-0x1234567887654321L)]
    public static void KnownBitsReadsFullWidthLongConstantsFor32BitTargets(long value)
    {
        Assume.That(!Configuration.TARGET_64BIT, "This test covers 32-bit target semantics.");
        WithCompiler(compiler => {
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var constant = compiler.gtNewLconNode(value);
            constant._vnPair.SetBoth(store.VNForLongCon(value));

            var isInRange = new KnownBitsAnalysis(compiler).IsInRange(constant, value, value, null);
            Assert.That(isInRange, Is.True);
        });
    }

    [Test]
    public static void KnownBitsComparisonUsesFullWidthLongConstantsFor32BitTargets()
    {
        Assume.That(!Configuration.TARGET_64BIT, "This test covers 32-bit target semantics.");
        WithCompiler(compiler => {
            compiler.optAssertionInit(isLocalProp: false);
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var left = compiler.gtNewLconNode(long.MinValue);
            left._vnPair.SetBoth(store.VNForLongCon(long.MinValue));
            var right = compiler.gtNewLconNode(long.MaxValue);
            right._vnPair.SetBoth(store.VNForLongCon(long.MaxValue));
            var relop = compiler.gtNewBinaryNode(GT_LT, TYP_INT, left, right);
            relop._vnPair.SetBoth(store.VNForExpr(null, TYP_INT));
            var statement = compiler.gtNewStmt(relop);
            var traits = compiler.apTraits ?? throw new InvalidOperationException();
            var assertions = BitOps.MakeEmpty(traits);

            var result = compiler.optAssertionPropGlobal_RelOp(
                assertions, relop, statement, new BasicBlock(null, null));

            Assert.That(result?.AsIntCon().IconValue, Is.EqualTo((nint)1));
            Assert.That(statement.RootNode, Is.SameAs(result));
        });
    }

    [Test]
    public static void LongComparisonBoundsUseTargetPointerWidth()
    {
        WithCompiler(compiler => {
            compiler.optAssertionInit(isLocalProp: false);
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var valueVN = store.VNForExpr(null, TYP_LONG);
            const long bound = (long)int.MaxValue + 1;
            var boundVN = store.VNForLongCon(bound);
            var relop = compiler.gtNewBinaryNode(
                GT_GT, TYP_INT, compiler.gtNewLconNode(0), compiler.gtNewLconNode(bound));
            relop._vnPair.SetBoth(store.VNForFuncNoFolding(TYP_INT, VNFunc.VNF_GT, valueVN, boundVN));
            var jump = compiler.gtNewUnaryNode(GT_JTRUE, TYP_VOID, relop);

            var info = compiler.optCreateJTrueBoundsAssertion(jump);

            Assert.That(info.HasAssertion, Is.EqualTo(Configuration.TARGET_64BIT));
            if (info.HasAssertion)
            {
                var assertion = compiler.optGetAssertion(info.AssertionIndex);
                Assert.That(assertion.Op2.IntConstant, Is.EqualTo(bound));
            }
        });
    }

    [Test]
    public static void LongConstantAdditionFoldingUsesTargetRepresentationAndFieldSequences()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseTier0Opts = true;
            compiler.opts.canUseAllOpts = true;

            var left = compiler.gtNewLconNode(1).AsIntConCommon();
            var right = compiler.gtNewLconNode(2).AsIntConCommon();
            FieldSeq? expectedFieldSeq = null;

            if (Configuration.TARGET_64BIT)
            {
                ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
                vtable.Base.Base.isFieldStatic = &IsInstanceFieldStatic;
                ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
                compiler.info.compCompHnd = &jitInfo;

                var field = (CORINFO_FIELD_STRUCT_*)0x1000;
                var fieldSeq = compiler.FieldSeqStore.Create(field, 8, FieldSeq.FieldKind.Instance);
                left.AsIntCon().FieldSeq = fieldSeq;
                expectedFieldSeq = fieldSeq;
            }

            var tree = compiler.gtNewBinaryNode(GT_ADD, TYP_LONG, left, right).AsOp();
            var result = compiler.gtFoldExprBinaryConstLng(tree, left, right);

            Assert.That(result.Oper.IsConst, Is.True);
            Assert.That(result.AsIntConCommon().LngValue, Is.EqualTo(3));

            if (Configuration.TARGET_64BIT)
            {
                Assert.That(result, Is.TypeOf<GenTreeIntCon>());
                Assert.That(result.AsIntCon().FieldSeq, Is.SameAs(expectedFieldSeq));
            }
            else
            {
                Assert.That(result, Is.TypeOf<GenTreeLngCon>());
            }
        });
    }

    [Test]
    public static void FrameOffsetFixupUsesArm32AndWasmPolicies()
    {
        if (!Configuration.TARGET_ARM && !Configuration.TARGET_WASM)
        {
            Assert.Ignore("This frame-offset fixup test covers ARM32 and Wasm policies.");
        }

        WithCompiler(compiler =>
        {
            var codeGen = new CodeGen(compiler);
            compiler.codeGen = codeGen;
            compiler.lvaCount = 0;
            compiler.lvaTable = [];
            compiler.lvaOutgoingArgSpaceVar = BAD_VAR_NUM;
            compiler.lvaRetAddrVar = BAD_VAR_NUM;
            compiler.lvaMonAcquired = BAD_VAR_NUM;
            compiler.lvaCachedGenericContextArgOffs = 0;
            compiler.compCalleeRegsPushed = 0;
            compiler.compLclFrameSize = 24;
            codeGen.IsFramePointerUsed = true;

            compiler.lvaFixVirtualFrameOffsets();

            var expectedDelta = Configuration.TARGET_ARM ? 2 * REGSIZE_BYTES : codeGen.genTotalFrameSize;
            Assert.That(compiler.lvaCachedGenericContextArgOffs, Is.EqualTo(expectedDelta));
        });
    }

    [Test]
    public static void XarchFrameOffsetFixupAccountsForReturnAndFramePointers()
    {
        if (!Configuration.TARGET_XARCH)
        {
            Assert.Ignore("This frame-offset fixup test covers xarch targets.");
        }

        WithCompiler(compiler =>
        {
            JitFlags flags = default;
            compiler.opts.jitFlags = &flags;

            var codeGen = new CodeGen(compiler);
            compiler.codeGen = codeGen;
            compiler.lvaCount = 0;
            compiler.lvaTable = [];
            compiler.lvaOutgoingArgSpaceVar = BAD_VAR_NUM;
            compiler.lvaRetAddrVar = BAD_VAR_NUM;
            compiler.lvaMonAcquired = BAD_VAR_NUM;
            compiler.lvaCachedGenericContextArgOffs = 0;
            compiler.compCalleeRegsPushed = 0;
            compiler.compLclFrameSize = 24;
            codeGen.IsFramePointerUsed = true;

            compiler.lvaFixVirtualFrameOffsets();

            var expectedDelta = 2 * REGSIZE_BYTES;
            if (Configuration.TARGET_AMD64)
            {
                expectedDelta += codeGen.genTotalFrameSize - codeGen.genSPtoFPdelta;
            }

            Assert.That(compiler.lvaCachedGenericContextArgOffs, Is.EqualTo(expectedDelta));
        });
    }

    [Test]
    public static void ReservedRegisterFrameCheckStopsOnUnsupportedTargets()
    {
        if (Configuration.TARGET_ARMARCH || Configuration.TARGET_RISCV64)
        {
            Assert.Ignore("This reserved-register frame check is supported on ARM and RISC-V targets.");
        }

        WithCompiler(compiler => _ = Assert.Throws<FatalJitException>(
            () => compiler.compRsvdRegCheck(Compiler.REGALLOC_FRAME_LAYOUT)));
    }

    [Test]
    public static void RegisterMaskQueriesStopWithoutFixedRegisterSet()
    {
        if (Configuration.HAS_FIXED_REGISTER_SET)
        {
            Assert.Ignore("Register masks are available on targets with a fixed register set.");
        }

        WithCompiler(compiler =>
        {
            var codeGen = new CodeGen(compiler);
            var local = default(LclVarDsc);
            _ = Assert.Throws<FatalJitException>(() => codeGen.genGetRegMask(in local));
        });
    }

    [Test]
    public static void CallPopArgsFlagUsesWindowsX86Conventions()
    {
        WithCompiler(compiler => {
            var helperHandle = Compiler.eeFindHelper(CorInfoHelpFunc.CORINFO_HELP_THROW);
            var indirectCall = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_INDIRECT, null);
            var helperCall = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_HELPER, helperHandle);
            var source = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
            var helperReplacement = compiler.gtNewHelperCallNode(source, CorInfoHelpFunc.CORINFO_HELP_THROW);

            Assert.That(indirectCall.CallerPop, Is.False);
            Assert.That(helperCall.CallerPop, Is.False);
            Assert.That(helperReplacement.CallerPop, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void IntegerConstantCloningUsesConfiguredLateDisassembly(bool isHandle)
    {
        WithCompiler(compiler => {
            var original = new GenTreeIntCon(TYP_INT, 123) {
                CompileTimeHandle = 456,
            };

            if (isHandle)
            {
                original.Flags |= GTF_ICON_STATIC_HDL;
            }

            if (TestConfiguration.IsDebug)
            {
                original.TargetHandle = 789;
            }

            var copy = compiler.gtCloneCnsInt(original);

            Assert.That(copy, Is.Not.SameAs(original));
            Assert.That(copy.Type, Is.EqualTo(original.Type));
            Assert.That(copy.IconVal, Is.EqualTo(original.IconVal));
            Assert.That(copy.CompileTimeHandle, Is.EqualTo(original.CompileTimeHandle));
            var preservesHandle = Configuration.LATE_DISASM && isHandle;
            Assert.That(copy.IsIconHandle(), Is.EqualTo(preservesHandle));
            Assert.That(copy.IconHandleFlag, Is.EqualTo(preservesHandle ? original.IconHandleFlag : GenTreeFlags.GTF_EMPTY));

            if (TestConfiguration.IsDebug)
            {
                var expectedTargetHandle = (Configuration.LATE_DISASM && isHandle) ? 0 : original.TargetHandle;
                Assert.That(copy.TargetHandle, Is.EqualTo(expectedTargetHandle));
            }
        });
    }

    [Test]
    public static void DisabledLateDisassemblerHooksDoNotRequireInitialization()
    {
        Assume.That(!Configuration.LATE_DISASM);

        var disassembler = default(Disassembler);
        Assert.DoesNotThrow(() => disassembler.disDone());
        Assert.DoesNotThrow(() => disassembler.disOpenForLateDisAsm(string.Empty, string.Empty, null));
        Assert.DoesNotThrow(() => disassembler.disAsmCode(null, null, 0, null, null, 0));
        Assert.DoesNotThrow(() => disassembler.disRecordRelocation(0, 0));
        Assert.DoesNotThrow(() => disassembler.disSetMethod(0, default));
    }

    [Test]
    public static void NullCheckTypeUsesTheTargetArchitecture()
    {
        WithCompiler(compiler => {
            var type = compiler.gtTypeForNullCheck(compiler.gtNewLconNode(0));

            Assert.That(type, Is.EqualTo(Configuration.TARGET_XARCH ? TYP_INT : TYP_LONG));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void CallArgumentSizeCostUsesTheTargetFormula(bool late)
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            CallArgs arguments = default;
            var node = compiler.gtNewIconNode(TYP_INT, 1);
            _ = compiler.gtSetEvalOrder(node);
            var nodeCostSize = node.CostSz;
            var argument = arguments.PushBack(NewCallArg.CreateForPrimitive(node));
            if (late)
            {
                argument.LateNode = argument.EarlyNode;
                arguments.PushLateBack(argument);
            }

            var execution = 0;
            var size = 0;
            _ = compiler.gtSetCallArgsOrder(ref arguments, late, ref execution, ref size);

            var addsOneForNonZeroCost = (late == Configuration.TARGET_XARCH) && (nodeCostSize is not 0);
            var expectedSize = nodeCostSize + (addsOneForNonZeroCost ? 1 : 0);
            Assert.That(size, Is.EqualTo(expectedSize));
        });
    }

    [Test]
    public static void IndirectStoreEvaluationOrderUsesTheConfiguredTarget()
    {
        WithCompiler(compiler => {
            var address = compiler.gtNewIconNode(TYP_I_IMPL, 4096);
            var data = compiler.gtNewIconNode(TYP_INT, 1);
            var store = new GenTreeStoreInd(TYP_INT, address, data);

            Compiler.gtSetEvalOrderIndirectStore(compiler, store, out var allowReversal);

            Assert.That(allowReversal, Is.False);
            Assert.That(store.IsReverseOp, Is.EqualTo(!Configuration.TARGET_WASM));
        });
    }

    [Test]
    public static void StoreIndCloningPreservesTargetReadModifyWriteStatus()
    {
        WithCompiler(compiler => {
            var address = compiler.gtNewIconNode(TYP_I_IMPL, 4096);
            var data = compiler.gtNewIconNode(TYP_INT, 1);
            var store = new GenTreeStoreInd(TYP_INT, address, data);
            var expectedStatus = STOREIND_RMW_STATUS_UNKNOWN;

            if (Configuration.TARGET_XARCH)
            {
                store.RmwStatus = STOREIND_RMW_DST_IS_OP1;
                expectedStatus = STOREIND_RMW_DST_IS_OP1;
            }

            var clone = compiler.gtCloneExpr(store).AsStoreInd();

            Assert.That(clone.RmwStatus, Is.EqualTo(expectedStatus));
        });
    }

    [Test]
    public static void LongMultiplyCloningIsLimitedToThirtyTwoBitTargets()
    {
        Assume.That(Configuration.TARGET_32BIT, "GT_MUL_LONG is a 32-bit-only node.");

        WithCompiler(compiler => {
            var left = new GenTree(GT_NOP, TYP_INT);
            var right = new GenTree(GT_NOP, TYP_INT);
            var multiply = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, left, right);

            var clone = compiler.gtCloneExpr(multiply).AsMultiRegOp();

            Assert.That(clone.Oper, Is.EqualTo(GT_MUL_LONG));
            Assert.That(clone.Op1, Is.Not.SameAs(left));
            Assert.That(clone.Op2, Is.Not.SameAs(right));
        });
    }

    [Test]
    public static void LongMultiplyValueNumberFoldingIncludesThirtyTwoBitNode()
    {
        Assume.That(Configuration.TARGET_32BIT, "GT_MUL_LONG is a 32-bit-only node.");

        WithCompiler(compiler => {
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var left = compiler.gtNewIconNode(TYP_INT, 2);
            var right = compiler.gtNewIconNode(TYP_INT, 3);
            var multiply = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, left, right);
            multiply._vnPair.SetBoth(store.VNForLongCon(6));
            var statement = compiler.gtNewStmt(multiply);

            _ = compiler.optVNBasedFoldCurStmt(new BasicBlock(null, null), statement, null, multiply);

            Assert.That(statement.RootNode.IsIntegralConst(6), Is.True);
            Assert.That(multiply.Oper, Is.EqualTo(GT_MUL_LONG));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void LongMultiplyValueNumberPreservesOperandExceptions(bool isUnsigned)
    {
        Assume.That(Configuration.TARGET_32BIT, "GT_MUL_LONG value numbering is a 32-bit target path.");

        WithCompiler(compiler => {
            var store = new ValueNumStore(compiler);
            compiler.vnStore = store;
            var leftNormal = store.VNForExpr(null, TYP_INT);
            var rightNormal = store.VNForExpr(null, TYP_INT);
            var leftExceptions = store.VNExcSetSingleton(
                store.VNForFunc(TYP_REF, VNF_OverflowExc, leftNormal));
            var rightExceptions = store.VNExcSetSingleton(
                store.VNForFunc(TYP_REF, VNF_HelperOpaqueExc, rightNormal));
            var left = compiler.gtNewIconNode(TYP_INT, 2);
            left._vnPair.SetBoth(store.VNWithExc(leftNormal, leftExceptions));
            var right = compiler.gtNewIconNode(TYP_INT, 3);
            right._vnPair.SetBoth(store.VNWithExc(rightNormal, rightExceptions));
            var multiply = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, left, right)
            {
                IsUnsigned = isUnsigned,
            };

            compiler.fgValueNumberTree(multiply);

            var normal = store.VNNormalValue(multiply._vnPair.Liberal);
            var app = new VNFuncApp();
            Assert.That(store.GetVNFunc(normal, ref app), Is.True);
            Assert.That(app.Func, Is.EqualTo(VNF_MUL));
            Assert.That(store.TypeOfVN(normal), Is.EqualTo(TYP_LONG));
            Assert.That(app.GetArg(0), Is.EqualTo(store.VNForCast(leftNormal, TYP_LONG, TYP_INT, isUnsigned)));
            Assert.That(app.GetArg(1), Is.EqualTo(store.VNForCast(rightNormal, TYP_LONG, TYP_INT, isUnsigned)));
            Assert.That(store.VNExceptionSet(multiply._vnPair.Liberal),
                Is.EqualTo(store.VNExcSetUnion(leftExceptions, rightExceptions)));
        });
    }

    [Test]
    public static void IntegerConstantCostUsesTargetImmediateEncodings()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var constant = compiler.gtNewIconNode(TYP_INT, 0xffff);
            _ = compiler.gtSetEvalOrder(constant);

            var expectedExecutionCost = Configuration.TARGET_RISCV64 ? 2u : 1u;
            var expectedSizeCost = Configuration.TARGET_RISCV64 ? 8u : 4u;
            Assert.That(constant.CostEx, Is.EqualTo(expectedExecutionCost));
            Assert.That(constant.CostSz, Is.EqualTo(expectedSizeCost));
        });
    }

    [Test]
    public static void ThirtyTwoBitLongConstantCostUsesTargetImmediateEncodings()
    {
        Assume.That(!Configuration.TARGET_64BIT, "The long-constant cost path is target-width specific.");

        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var constant = compiler.gtNewLconNode(0x123456789abcdef0L);
            _ = compiler.gtSetEvalOrder(constant);

            var expectedExecutionCost = Configuration.TARGET_ARM ? 4u :
                Configuration.TARGET_WASM ? 1u : 2u;
            var expectedSizeCost = Configuration.TARGET_ARM ? 16u :
                Configuration.TARGET_WASM ? 10u : 8u;
            Assert.That(constant.CostEx, Is.EqualTo(expectedExecutionCost));
            Assert.That(constant.CostSz, Is.EqualTo(expectedSizeCost));
        });
    }

    [Test]
    public static void Arm64FloatingConstantCostUsesTheImmediateEncoding()
    {
        Assume.That(Configuration.TARGET_ARM64, "This immediate encoding is specific to ARM64.");

        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var constant = compiler.gtNewDconNode(TYP_DOUBLE, 0.125);
            _ = compiler.gtSetEvalOrder(constant);

            Assert.That(constant.CostEx, Is.EqualTo(1u));
            Assert.That(constant.CostSz, Is.EqualTo(2u));
        });
    }

    [Test]
    public static void IntegerCastCostUsesTheConfiguredTargetModel()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var operand = compiler.gtNewIconNode(TYP_INT, 42);
            _ = compiler.gtSetEvalOrder(operand);
            var operandExecutionCost = (int)operand.CostEx;
            var operandSizeCost = (int)operand.CostSz;

            var cast = compiler.gtNewCastNode(TYP_LONG, operand, fromUnsigned: false, TYP_LONG);
            _ = compiler.gtSetEvalOrder(cast);

            var expectedCosts = Configuration.TARGET_ARM ? (1, 1) :
                Configuration.TARGET_ARM64 || Configuration.TARGET_XARCH ? (1, 2) :
                Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64 ? (1, 4) :
                Configuration.TARGET_WASM ? (2, 1) :
                throw new InvalidOperationException("Unsupported target for cast-cost test.");
            Assert.That(((int)cast.CostEx - operandExecutionCost, (int)cast.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [Test]
    public static void FloatingCastCostUsesTheConfiguredTargetModel()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var operand = compiler.gtNewDconNode(TYP_FLOAT, 1.25);
            _ = compiler.gtSetEvalOrder(operand);
            var operandExecutionCost = (int)operand.CostEx;
            var operandSizeCost = (int)operand.CostSz;

            var cast = compiler.gtNewCastNode(TYP_DOUBLE, operand, fromUnsigned: false, TYP_DOUBLE);
            _ = compiler.gtSetEvalOrder(cast);

            var expectedCosts = Configuration.TARGET_ARM ? (3, 4) :
                Configuration.TARGET_ARM64 ? (2, 4) :
                Configuration.TARGET_XARCH ? (4, 4) :
                Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64 ? (1, 4) :
                Configuration.TARGET_WASM ? (2, 1) :
                throw new InvalidOperationException("Unsupported target for cast-cost test.");
            Assert.That(((int)cast.CostEx - operandExecutionCost, (int)cast.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [Test]
    public static void FloatingAbsoluteIntrinsicCostUsesTheConfiguredTargetModel()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var operand = compiler.gtNewDconNode(TYP_FLOAT, 1.25);
            _ = compiler.gtSetEvalOrder(operand);
            var operandExecutionCost = (int)operand.CostEx;
            var operandSizeCost = (int)operand.CostSz;

            var intrinsic = new GenTreeIntrinsic(TYP_FLOAT, operand, NI_System_Math_Abs, methodHandle: null);
            _ = compiler.gtSetEvalOrder(intrinsic);

            var expectedCosts = Configuration.TARGET_XARCH
                ? (1 + FLT_IND_COST_EX, 8)
                : (5, 15);
            Assert.That(
                ((int)intrinsic.CostEx - operandExecutionCost, (int)intrinsic.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [TestCase(NI_PRIMITIVE_SaturateToInt8)]
    [TestCase(NI_PRIMITIVE_SaturateToInt16)]
    [TestCase(NI_PRIMITIVE_SaturateToUInt8)]
    [TestCase(NI_PRIMITIVE_SaturateToUInt16)]
    public static void SaturatingIntrinsicCostUsesTheConfiguredTargetModel(NamedIntrinsic intrinsicName)
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var operand = compiler.gtNewIconNode(TYP_INT, 42);
            _ = compiler.gtSetEvalOrder(operand);
            var operandExecutionCost = (int)operand.CostEx;
            var operandSizeCost = (int)operand.CostSz;

            var intrinsic = new GenTreeIntrinsic(TYP_INT, operand, intrinsicName, methodHandle: null);
            _ = compiler.gtSetEvalOrder(intrinsic);

            var expectedCosts = Configuration.TARGET_ARM ? (1, 4) : (7, 28);
            Assert.That(
                ((int)intrinsic.CostEx - operandExecutionCost, (int)intrinsic.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [Test]
    public static void FloatingNegationCostUsesTheConfiguredTargetModel()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var operand = compiler.gtNewDconNode(TYP_FLOAT, 1.25);
            _ = compiler.gtSetEvalOrder(operand);
            var operandExecutionCost = (int)operand.CostEx;
            var operandSizeCost = (int)operand.CostSz;

            var negation = compiler.gtNewUnaryNode(GT_NEG, TYP_FLOAT, operand);
            _ = compiler.gtSetEvalOrder(negation);

            var expectedCosts = Configuration.TARGET_XARCH ? (1 + FLT_IND_COST_EX, 8) : (1, 1);
            Assert.That(
                ((int)negation.CostEx - operandExecutionCost, (int)negation.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [Test]
    public static void UpperSaveIntrinsicCostUsesTheConfiguredTargetModel()
    {
        Assume.That(Configuration.FEATURE_SIMD, "Upper-save intrinsics require SIMD support.");

        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var operand = compiler.gtNewDconNode(TYP_DOUBLE, 1.0);
            _ = compiler.gtSetEvalOrder(operand);
            var operandExecutionCost = (int)operand.CostEx;
            var operandSizeCost = (int)operand.CostSz;

            var intrinsic = new GenTreeIntrinsic(TYP_DOUBLE, operand, NI_SIMD_UpperSave, methodHandle: null);
            _ = compiler.gtSetEvalOrder(intrinsic);

            var expectedCosts = Configuration.TARGET_XARCH ? (3, 6) : (1, 1);
            Assert.That(
                ((int)intrinsic.CostEx - operandExecutionCost, (int)intrinsic.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [TestCase(GT_DIV)]
    [TestCase(GT_MUL)]
    [TestCase(GT_ADD)]
    [TestCase(GT_SUB)]
    public static void FloatingArithmeticCostUsesTheConfiguredTargetModel(genTreeOps operation)
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var left = compiler.gtNewDconNode(TYP_FLOAT, 1.25);
            var right = compiler.gtNewDconNode(TYP_FLOAT, 2.5);
            _ = compiler.gtSetEvalOrder(left);
            _ = compiler.gtSetEvalOrder(right);
            var operandExecutionCost = (int)left.CostEx + right.CostEx;
            var operandSizeCost = (int)left.CostSz + right.CostSz;

            var operationNode = new GenTreeOp(operation, TYP_FLOAT, left, right);
            _ = compiler.gtSetEvalOrder(operationNode);

            var expectedExecutionCost = operation is GT_DIV
                ? (Configuration.TARGET_XARCH ? 11 : 36)
                : (Configuration.TARGET_XARCH ? 4 : 5);
            var expectedSizeCost = 4 + (Configuration.TARGET_ARM ? 2 : 0);
            Assert.That(
                ((int)operationNode.CostEx - operandExecutionCost, (int)operationNode.CostSz - operandSizeCost),
                Is.EqualTo((expectedExecutionCost, expectedSizeCost)));
        });
    }

    [Test]
    public static void LongMultiplyCostUsesTheConfiguredTargetWidth()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var left = compiler.gtNewLconNode(7);
            var right = compiler.gtNewLconNode(9);
            _ = compiler.gtSetEvalOrder(left);
            _ = compiler.gtSetEvalOrder(right);
            var operandExecutionCost = (int)left.CostEx + right.CostEx;
            var operandSizeCost = (int)left.CostSz + right.CostSz;

            var multiply = new GenTreeOp(GT_MUL, TYP_LONG, left, right);
            _ = compiler.gtSetEvalOrder(multiply);

            var expectedExecutionCost = Configuration.TARGET_X86 ? 11 :
                Configuration.TARGET_64BIT ? 4 : 7;
            var expectedSizeCost = Configuration.TARGET_64BIT ? 3 : 6;
            Assert.That(
                ((int)multiply.CostEx - operandExecutionCost, (int)multiply.CostSz - operandSizeCost),
                Is.EqualTo((expectedExecutionCost, expectedSizeCost)));
        });
    }

    [Test]
    public static void FloatingComparisonCostUsesTheConfiguredTargetModel()
    {
        WithCompiler(compiler => {
            compiler.opts.compMinOptsIsSet = true;
            compiler.opts.compMinOpts = false;
            compiler.opts.canUseAllOpts = true;

            var left = compiler.gtNewDconNode(TYP_FLOAT, 1.25);
            var right = compiler.gtNewDconNode(TYP_FLOAT, 2.5);
            _ = compiler.gtSetEvalOrder(left);
            _ = compiler.gtSetEvalOrder(right);
            var operandExecutionCost = (int)left.CostEx + right.CostEx;
            var operandSizeCost = (int)left.CostSz + right.CostSz;

            var comparison = new GenTreeOp(GT_EQ, TYP_INT, left, right);
            _ = compiler.gtSetEvalOrder(comparison);

            var expectedCosts = Configuration.TARGET_XARCH ? (6, 4) : (4, 1);
            Assert.That(
                ((int)comparison.CostEx - operandExecutionCost, (int)comparison.CostSz - operandSizeCost),
                Is.EqualTo(expectedCosts));
        });
    }

    [TestCase(TYP_SIMD32)]
    [TestCase(TYP_SIMD64)]
    public static void OneConstantFactorySupportsWideXarchVectors(var_types type)
    {
        Assume.That(Configuration.TARGET_XARCH && Configuration.FEATURE_SIMD,
            "Wide fixed-size SIMD constants are supported only on xarch.");

        WithCompiler(compiler => {
            var constant = compiler.gtNewOneConNode(type, TYP_INT).AsVecCon();

            Assert.That(constant.Type, Is.EqualTo(type));
            Assert.That(constant.IsBroadcast(TYP_INT), Is.True);
        });
    }

    [TestCase(TYP_SIMD16)]
    [TestCase(TYP_SIMD32)]
    [TestCase(TYP_SIMD64)]
    public static void SimdPatternConstantsUseConfiguredTargetStorage(var_types type)
    {
        if (!Configuration.FEATURE_SIMD ||
            ((type is TYP_SIMD32 or TYP_SIMD64) && !Configuration.TARGET_XARCH))
        {
            Assert.Ignore("This vector type is unsupported on the configured target.");
        }

        WithCompiler(compiler => {
            var constant = compiler.gtNewConWithPattern(type, 0xA5).AsVecCon();
            Assert.That(constant.SimdVal.AsSpan<byte>()[..SimdStorageSize].ToArray(),
                Is.All.EqualTo((byte)0xA5));
            Assert.That(constant.SimdVal.AsSpan<byte>()[SimdStorageSize..].ToArray(),
                Is.All.EqualTo((byte)0));
        });
    }

    [Test]
    public static void SimdAbsoluteValueUsesTheTargetIntrinsic()
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.FEATURE_SIMD ||
            !(Configuration.TARGET_XARCH || Configuration.TARGET_ARM64 || Configuration.TARGET_WASM))
        {
            Assert.Ignore("SIMD absolute value intrinsics are unsupported on this target.");
        }

        var method = typeof(Compiler).GetMethod("gtNewSimdAbsNode", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new AssertionException("The SIMD absolute value helper is unavailable.");

        WithCompiler(compiler => {
            var operand = compiler.gtNewVconNode(TYP_SIMD16);
            var result = method.Invoke(compiler, [TYP_SIMD16, operand, TYP_INT, (byte)16]) as GenTreeHWIntrinsic
                ?? throw new AssertionException("The SIMD absolute value helper did not return an intrinsic.");
            var expectedIntrinsic = Configuration.TARGET_XARCH
                ? NI_X86Base_Abs
                : Configuration.TARGET_ARM64 ? NI_AdvSimd_Abs : NI_PackedSimd_Abs;

            Assert.That(result.HWIntrinsicId, Is.EqualTo(expectedIntrinsic));
        });
    }

    [Test]
    public static void SimdSqrtComparisonAndSelectUseTargetIntrinsics()
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.FEATURE_SIMD ||
            !(Configuration.TARGET_XARCH || Configuration.TARGET_ARM64 || Configuration.TARGET_WASM))
        {
            Assert.Ignore("SIMD hardware intrinsics are unsupported on this target.");
        }

        WithCompiler(compiler => {
            var operand = compiler.gtNewVconNode(TYP_SIMD16);
            var sqrt = compiler.gtNewSimdSqrtNode(TYP_SIMD16, operand, TYP_FLOAT, 16).AsHWIntrinsic();
            var expectedSqrt = Configuration.TARGET_XARCH
                ? NI_X86Base_Sqrt
                : Configuration.TARGET_ARM64 ? NI_AdvSimd_Arm64_Sqrt : NI_PackedSimd_Sqrt;
            Assert.That(sqrt.HWIntrinsicId, Is.EqualTo(expectedSqrt));
            Assert.That(sqrt.GetOp(1), Is.SameAs(operand));

            var left = compiler.gtNewVconNode(TYP_SIMD16);
            var right = compiler.gtNewVconNode(TYP_SIMD16);
            var comparison = compiler.gtNewSimdCmpOpNode(GT_EQ, TYP_SIMD16, left, right, TYP_FLOAT, 16)
                .AsHWIntrinsic();
            var expectedComparison = Configuration.TARGET_XARCH
                ? NI_X86Base_CompareEqual
                : Configuration.TARGET_ARM64 ? NI_AdvSimd_CompareEqual : NI_PackedSimd_CompareEqual;
            Assert.That(comparison.HWIntrinsicId, Is.EqualTo(expectedComparison));
            Assert.That(comparison.GetOp(1), Is.SameAs(left));
            Assert.That(comparison.GetOp(2), Is.SameAs(right));

            var reduction = compiler.gtNewSimdCmpOpAllNode(GT_EQ, TYP_INT, left, right, TYP_FLOAT, 16)
                .AsHWIntrinsic();
            Assert.That(reduction.HWIntrinsicId, Is.EqualTo(NI_Vector_op_Equality));

            var selectMask = compiler.gtNewVconNode(TYP_SIMD16);
            var select = compiler.gtNewSimdCndSelNode(TYP_SIMD16, selectMask, left, right, TYP_INT, 16)
                .AsHWIntrinsic();
            var expectedSelect = Configuration.TARGET_ARM64
                ? NI_AdvSimd_BitwiseSelect
                : NI_Vector_ConditionalSelect;
            Assert.That(select.HWIntrinsicId, Is.EqualTo(expectedSelect));
        });
    }

    [Test]
    public static void HardwareIntrinsicOperationMappingUsesConfiguredTarget()
    {
        var xarchOperation = GenTreeHWIntrinsic.GetOperForHWIntrinsicId(
            NI_AVX2_And, TYP_INT, out var xarchIsScalar);
        Assert.That(xarchOperation, Is.EqualTo(Configuration.TARGET_XARCH ? GT_AND : GT_NONE));
        Assert.That(xarchIsScalar, Is.False);

        var arm64Operation = GenTreeHWIntrinsic.GetOperForHWIntrinsicId(
            NI_AdvSimd_AddScalar, TYP_INT, out var arm64IsScalar);
        Assert.That(arm64Operation, Is.EqualTo(Configuration.TARGET_ARM64 ? GT_ADD : GT_NONE));
        Assert.That(arm64IsScalar, Is.EqualTo(Configuration.TARGET_ARM64));
    }

    [Test]
    public static void MaskConversionsUseTheTargetIntrinsic()
    {
        if (!Configuration.FEATURE_MASKED_HW_INTRINSICS ||
            !(Configuration.TARGET_XARCH || Configuration.TARGET_ARM64))
        {
            Assert.Ignore("Masked hardware intrinsics are unsupported on this target.");
        }

        WithCompiler(compiler => {
            var mask = new GenTreeMskCon(default);
            var expanded = compiler.gtNewSimdCvtMaskToVectorNode(TYP_SIMD16, mask, TYP_INT, 16).AsHWIntrinsic();
            var expectedExpansion = Configuration.TARGET_XARCH
                ? NI_AVX512_ConvertMaskToVector
                : NI_Sve_ConvertMaskToVector;
            Assert.That(expanded.HWIntrinsicId, Is.EqualTo(expectedExpansion));

            var vector = compiler.gtNewVconNode(TYP_SIMD16);
            var converted = compiler.gtNewSimdCvtVectorToMaskNode(TYP_MASK, vector, TYP_INT, 16).AsHWIntrinsic();
            var expectedConversion = Configuration.TARGET_XARCH
                ? NI_AVX512_ConvertVectorToMask
                : NI_Sve_ConvertVectorToMask;
            Assert.That(converted.HWIntrinsicId, Is.EqualTo(expectedConversion));
            if (Configuration.TARGET_ARM64)
            {
                Assert.That(converted.GetOp(1).AsHWIntrinsic().HWIntrinsicId, Is.EqualTo(NI_Sve_ConversionTrueMask));
            }
        });
    }

    [Test]
    public static void SimdLowerAndUpperPreserveTargetSupportBoundaries()
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.FEATURE_SIMD ||
            !(Configuration.TARGET_XARCH || Configuration.TARGET_ARM64 || Configuration.TARGET_WASM))
        {
            Assert.Ignore("SIMD hardware intrinsics are unsupported on this target.");
        }

        WithCompiler(compiler => {
            if (Configuration.TARGET_WASM)
            {
                var input = compiler.gtNewVconNode(TYP_SIMD16);
                var lowerFailure = Assert.Throws<FatalJitException>(
                    () => _ = compiler.gtNewSimdGetLowerNode(TYP_SIMD8, input, TYP_INT, 16));
                Assert.That(lowerFailure?.Result, Is.EqualTo(CorJitResult.CORJIT_SKIPPED));

                var upperFailure = Assert.Throws<FatalJitException>(
                    () => _ = compiler.gtNewSimdGetUpperNode(TYP_SIMD8, input, TYP_INT, 16));
                Assert.That(upperFailure?.Result, Is.EqualTo(CorJitResult.CORJIT_SKIPPED));
                return;
            }

            var size = Configuration.TARGET_XARCH ? (byte)32 : (byte)16;
            var inputType = Configuration.TARGET_XARCH ? TYP_SIMD32 : TYP_SIMD16;
            var resultType = Configuration.TARGET_XARCH ? TYP_SIMD16 : TYP_SIMD8;
            var source = compiler.gtNewVconNode(inputType);
            var lower = compiler.gtNewSimdGetLowerNode(resultType, source, TYP_INT, size).AsHWIntrinsic();
            var upper = compiler.gtNewSimdGetUpperNode(resultType, source, TYP_INT, size).AsHWIntrinsic();

            Assert.That(lower.HWIntrinsicId, Is.EqualTo(NI_Vector_GetLower));
            Assert.That(upper.HWIntrinsicId, Is.EqualTo(NI_Vector_GetUpper));
            Assert.That(lower.Type, Is.EqualTo(resultType));
            Assert.That(upper.Type, Is.EqualTo(resultType));
        });
    }

    [Test]
    public static void SimdConstructionFailsExplicitlyWhenHardwareIntrinsicsAreUnavailable()
    {
        if (Configuration.TARGET_XARCH || Configuration.TARGET_ARM64 || Configuration.TARGET_WASM)
        {
            Assert.Ignore("SIMD construction is supported on this target.");
        }

        WithCompiler(compiler => {
            var left = new GenTreeLclVar(TYP_SIMD16, 0);
            var right = new GenTreeLclVar(TYP_SIMD16, 1);
            var failure = Assert.Throws<FatalJitException>(() =>
                compiler.gtNewSimdNarrowNode(TYP_SIMD16, left, right, TYP_INT, 16));
            Assert.That(failure?.Result, Is.EqualTo(CorJitResult.CORJIT_IMPLLIMITATION));

            Assert.That(compiler.IsValidForShuffle(right, 16, TYP_INT, out var canBecomeValid, false), Is.False);
            Assert.That(canBecomeValid, Is.False);
            var constantShuffleFailure = Assert.Throws<FatalJitException>(() =>
                compiler.gtNewSimdShuffleNode(TYP_SIMD16, left, right, TYP_INT, 16, false));
            Assert.That(constantShuffleFailure?.Result, Is.EqualTo(CorJitResult.CORJIT_IMPLLIMITATION));

            var variableShuffleFailure = Assert.Throws<FatalJitException>(() =>
                compiler.gtNewSimdShuffleVariableNode(TYP_SIMD16, left, right, TYP_INT, 16, false));
            Assert.That(variableShuffleFailure?.Result, Is.EqualTo(CorJitResult.CORJIT_IMPLLIMITATION));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void SimdMinMaxUsesTheTargetIntrinsicOrFailsExplicitly(bool isMax)
    {
        if (!Configuration.FEATURE_HW_INTRINSICS || !Configuration.FEATURE_SIMD)
        {
            Assert.Ignore("SIMD hardware intrinsics are unsupported on this target.");
        }

        WithCompiler(compiler => {
            var op1 = new GenTreeLclVar(TYP_SIMD16, 0);
            var op2 = new GenTreeLclVar(TYP_SIMD16, 1);

            if (!(Configuration.TARGET_XARCH || Configuration.TARGET_ARM64 || Configuration.TARGET_WASM))
            {
                var failure = Assert.Throws<FatalJitException>(
                    () => _ = compiler.gtNewSimdMinMaxNativeNode(TYP_SIMD16, op1, op2, TYP_INT, 16, isMax));
                Assert.That(failure?.Result, Is.EqualTo(CorJitResult.CORJIT_IMPLLIMITATION));
                return;
            }

            var expectedIntrinsic = Configuration.TARGET_XARCH
                ? (isMax ? NI_X86Base_Max : NI_X86Base_Min)
                : Configuration.TARGET_ARM64
                    ? (isMax ? NI_AdvSimd_Max : NI_AdvSimd_Min)
                    : (isMax ? NI_PackedSimd_Max : NI_PackedSimd_Min);

            var nativeResult = compiler.gtNewSimdMinMaxNativeNode(TYP_SIMD16, op1, op2, TYP_INT, 16, isMax)
                .AsHWIntrinsic();
            Assert.That(nativeResult.HWIntrinsicId, Is.EqualTo(expectedIntrinsic));

            var result = compiler.gtNewSimdMinMaxNode(
                TYP_SIMD16, new GenTreeLclVar(TYP_SIMD16, 0), new GenTreeLclVar(TYP_SIMD16, 1),
                TYP_INT, 16, isMax, isMagnitude: false, isNumber: false).AsHWIntrinsic();
            Assert.That(result.HWIntrinsicId, Is.EqualTo(expectedIntrinsic));

            var expectedFloatIntrinsic = Configuration.TARGET_XARCH
                ? (isMax ? NI_X86Base_Max : NI_X86Base_Min)
                : Configuration.TARGET_ARM64
                    ? (isMax ? NI_AdvSimd_Max : NI_AdvSimd_Min)
                    : (isMax ? NI_PackedSimd_PseudoMax : NI_PackedSimd_PseudoMin);
            var floatNativeResult = compiler.gtNewSimdMinMaxNativeNode(
                TYP_SIMD16, new GenTreeLclVar(TYP_SIMD16, 2), new GenTreeLclVar(TYP_SIMD16, 3),
                TYP_FLOAT, 16, isMax).AsHWIntrinsic();
            Assert.That(floatNativeResult.HWIntrinsicId, Is.EqualTo(expectedFloatIntrinsic));

            var floatResult = compiler.gtNewSimdMinMaxNode(
                TYP_SIMD16, compiler.gtNewVconNode(TYP_SIMD16), compiler.gtNewVconNode(TYP_SIMD16),
                TYP_FLOAT, 16, isMax, isMagnitude: false, isNumber: false);
            Assert.That(floatResult.Type, Is.EqualTo(TYP_SIMD16));
            if (Configuration.TARGET_ARM64)
            {
                Assert.That(floatResult.AsHWIntrinsic().HWIntrinsicId, Is.EqualTo(expectedFloatIntrinsic));
            }
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsInstanceFieldStatic(ICorJitInfo* info, CORINFO_FIELD_STRUCT_* handle) => 0;

    private static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();

        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitTls.Compiler = compiler;

        try
        {
            action(compiler);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }
}
