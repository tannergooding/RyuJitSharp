// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.NamedIntrinsic;
using static RyuJitSharp.RefCountState;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class LocalMorphTests
{
    [TestCase(254u, 1u, 254, 1)]
    [TestCase(255u, 255u, 255, 255)]
    [TestCase(256u, 511u, 255, 255)]
    [TestCase(uint.MaxValue - 1, 0u, 255, 0)]
    public static void StoredCostsSaturateUnsignedInputs(uint execution, uint size, int expectedExecution, int expectedSize)
    {
        WithCompiler(compiler =>
        {
            var tree = compiler.gtNewIconNode(TYP_INT, 1);
            tree.SetCosts(execution, size);

            Assert.That((tree.CostEx, tree.CostSz), Is.EqualTo((expectedExecution, expectedSize)));
        });
    }

    [Test]
    public static void CompareExchangeCostRemainsSaturated([Values(false, true)] bool withParent)
    {
        WithCompiler(compiler =>
        {
            var atomic = new GenTreeCmpXchg(TYP_INT, compiler.gtNewIconNode(TYP_LONG, 8),
                compiler.gtNewIconNode(TYP_INT, 1), compiler.gtNewIconNode(TYP_INT, 0));
            GenTree tree = withParent ? compiler.gtNewUnaryNode(GT_NEG, TYP_INT, atomic) : atomic;

            _ = compiler.gtSetEvalOrder(tree);

            Assert.That(atomic.CostEx, Is.EqualTo(MAX_COST));
            Assert.That(tree.CostEx, Is.EqualTo(MAX_COST));
        });
    }

    [Test]
    public static void LargeTreeCostsDoNotWrap()
    {
        WithCompiler(compiler =>
        {
            GenTree tree = compiler.gtNewIconNode(TYP_INT, 1);
            for (var i = 0; i < 260; i++)
            {
                tree = compiler.gtNewUnaryNode(GT_NEG, TYP_INT, tree);
            }

            _ = compiler.gtSetEvalOrder(tree);

            Assert.That((tree.CostEx, tree.CostSz), Is.EqualTo((MAX_COST, MAX_COST)));
        });
    }

    [Test]
    public static void CallArgumentCostsStayWideUntilStored([Values(false, true)] bool late)
    {
        WithCompiler(compiler =>
        {
            var costProbe = compiler.gtNewIconNode(TYP_INT, 1);
            _ = compiler.gtSetEvalOrder(costProbe);

            CallArgs arguments = default;
            for (var i = 0; i < 6; i++)
            {
                var argument = arguments.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewIconNode(TYP_INT, 1)));
                if (late)
                {
                    argument.LateNode = argument.EarlyNode;
                    arguments.PushLateBack(argument);
                }
            }

            var execution = 250;
            var size = 250;
            _ = compiler.gtSetCallArgsOrder(ref arguments, late, ref execution, ref size);

            Assert.That(execution, Is.EqualTo(250 + (6 * (late ? 1 : 1 + IND_COST_EX))));
            var expectedSizePerArgument = costProbe.CostSz;
            if ((late == Configuration.TARGET_XARCH) && (expectedSizePerArgument is not 0))
            {
                expectedSizePerArgument++;
            }
            Assert.That(size, Is.EqualTo(250 + (6 * expectedSizePerArgument)));
        });
    }

    [TestCase(TYP_FLOAT, true, false, 1, 2)]
    [TestCase(TYP_DOUBLE, true, false, 1, 2)]
    [TestCase(TYP_FLOAT, false, false, IND_COST_EX, 4)]
    [TestCase(TYP_DOUBLE, false, false, IND_COST_EX, 4)]
    [TestCase(TYP_INT, true, false, 1, 1)]
    [TestCase(TYP_INT, false, false, IND_COST_EX, 2)]
    [TestCase(TYP_BYTE, true, false, 1, 1)]
    [TestCase(TYP_BYTE, true, true, 2, 2)]
    [TestCase(TYP_BYTE, false, false, IND_COST_EX + 1, 3)]
    [TestCase(TYP_BYTE, false, true, IND_COST_EX + 1, 3)]
    [TestCase(TYP_STRUCT, false, false, 3 * IND_COST_EX, 6)]
    public static void LocalNodeCostsPreserveNativeRegisterMemoryAndNormalizationRules(
        var_types type, bool likelyRegister, bool parameter, int execution, int size)
    {
        WithCompiler(compiler =>
        {
            compiler.lvaTable[0].Type = type;
            compiler.lvaTable[0].lvIsParam = parameter;

            ReadOnlySpan<bool> definitions = [false, true];

            foreach (var definition in definitions)
            {
                var node = definition
                    ? new GenTreeLclVar(type, 0, new GenTree(GT_NOP, type))
                    : compiler.gtNewLclvNode(type, 0);
                compiler.gtGetLclVarNodeCost(node, out var costEx, out var costSz, likelyRegister);

                Assert.That((costEx, costSz), Is.EqualTo((execution, size)), $"definition={definition}");
            }
        });
    }

    [TestCase(TYP_INT, IND_COST_EX, 4)]
    [TestCase(TYP_BYTE, IND_COST_EX + 1, 5)]
    [TestCase(TYP_STRUCT, 3 * IND_COST_EX, 8)]
    public static void LocalFieldNodeCostsPreserveNativeTypeRules(var_types type, int execution, int size)
    {
        WithCompiler(compiler =>
        {
            var node = type is TYP_STRUCT
                ? new GenTreeLclFld(GT_LCL_FLD, type, 0, 0, new ClassLayout(8))
                : new GenTreeLclFld(GT_LCL_FLD, type, 0, 0);
            compiler.gtGetLclFldNodeCost(node, out var costEx, out var costSz);

            Assert.That((costEx, costSz), Is.EqualTo((execution, size)));
        });
    }

    private static IEnumerable<TestCaseData> XarchIndirectionCostCases()
    {
        if (!Configuration.TARGET_XARCH)
        {
            yield break;
        }

        yield return new TestCaseData(TYP_INT, IND_COST_EX, 2);
        yield return new TestCaseData(TYP_BYTE, IND_COST_EX + 1, 3);
        yield return new TestCaseData(TYP_FLOAT, FLT_IND_COST_EX, 4);
        yield return new TestCaseData(TYP_DOUBLE, FLT_IND_COST_EX, 4);
        if (Configuration.FEATURE_SIMD)
        {
            yield return new TestCaseData(TYP_SIMD32, FLT_IND_COST_EX + 1, 4);
            yield return new TestCaseData(TYP_SIMD64, FLT_IND_COST_EX + 2, 6);
        }
    }

    [TestCaseSource(nameof(XarchIndirectionCostCases))]
    public static void IndirectionNodeCostsPreserveXarchTypeRules(var_types type, int execution, int size)
    {
        WithCompiler(compiler =>
        {
            var address = compiler.gtNewIconNode(TYP_LONG, 16);
            address.SetCosts(3, 4);
            var node = compiler.gtNewIndir(type, address);

            var includesAddressCost = compiler.gtGetIndNodeCost(node, out var costEx, out var costSz);

            Assert.That(includesAddressCost, Is.True);
            Assert.That((costEx, costSz), Is.EqualTo((execution + 2, size + 4)));
        });
    }

    [Test]
    public static void IndirectionNodeCostsExcludeUnmodeledAddress()
    {
        WithCompiler(compiler =>
        {
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 0);
            var node = compiler.gtNewIndir(TYP_INT, address);

            var includesAddressCost = compiler.gtGetIndNodeCost(node, out var costEx, out var costSz);

            Assert.That(includesAddressCost, Is.False);
            Assert.That((costEx, costSz), Is.EqualTo((IND_COST_EX, 2)));
        });
    }

    [TestCase(TYP_FLOAT, true, 1, 2)]
    [TestCase(TYP_DOUBLE, true, 1, 2)]
    [TestCase(TYP_FLOAT, false, IND_COST_EX, 4)]
    [TestCase(TYP_DOUBLE, false, IND_COST_EX, 4)]
    [TestCase(TYP_INT, true, 1, 1)]
    [TestCase(TYP_INT, false, IND_COST_EX, 2)]
    public static void EvaluationOrderPropagatesNativeLocalCostsToParent(
        var_types type, bool likelyRegister, int execution, int size)
    {
        WithCompiler(compiler =>
        {
            compiler.lvaRefCountState = RCS_NORMAL;
            compiler.lvaTable[0].Type = type;
            compiler.lvaTable[0].setLvRefCntWtd(likelyRegister ? 4 * BB_UNITY_WEIGHT : 0);
            var local = compiler.gtNewLclvNode(type, 0);
            var parent = compiler.gtNewUnaryNode(GT_RETURN, type, local);

            Assert.That(compiler.gtSetEvalOrder(parent), Is.EqualTo(1));
            Assert.That((local.CostEx, local.CostSz), Is.EqualTo((execution, size)));
            Assert.That((parent.CostEx, parent.CostSz), Is.EqualTo((execution + 1, size + 1)));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static void ImplicitByRefAccessIncludesPromotedFields(bool implicitByRef, bool field)
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_STRUCT;
            compiler.lvaTable[0].lvIsParam = true;
            compiler.lvaTable[0].IsImplicitByRef = implicitByRef;
            compiler.lvaTable[1].Type = TYP_INT;
            compiler.lvaTable[1].lvIsStructField = true;
            compiler.lvaTable[1].lvParentLcl = 0;

            Assert.That(compiler.lvaIsLocalImplicitlyAccessedByRef(field ? 1 : 0), Is.EqualTo(implicitByRef));
            Assert.That(compiler.lvaIsLocalImplicitlyAccessedByRef(2), Is.False);
        });
    }

    [TestCase(8, false, false)]
    [TestCase(8, true, false)]
    [TestCase(8, false, true)]
    [TestCase(-1, false, false)]
    [TestCase(0, false, false)]
    public static void InstanceFieldExpansionPreservesNullChecksAndFieldIdentity(int offset, bool nonfaulting, bool overlaps)
    {
        WithInstanceFieldCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_REF;
            var obj = compiler.gtNewLclvNode(TYP_REF, 0);
            var field = new GenTreeFieldAddr(TYP_BYREF, obj, (CORINFO_FIELD_STRUCT_*)4, offset) {
                Flags = nonfaulting ? GTF_FLD_TGT_NONFAULTING : GTF_EMPTY,
                MayOverlap = overlaps,
            };

            var result = compiler.fgMorphExpandInstanceField(field);
            Assert.That(compiler.lvaCount, Is.EqualTo(3));
            Assert.That(field.FldObj, Is.SameAs(obj));
            var address = result;
            if (!nonfaulting)
            {
                Assert.That(result.Oper, Is.EqualTo(GT_COMMA));
                var check = result.AsOp().Op1;
                Assert.That(check.Oper, Is.EqualTo(GT_NULLCHECK));
                Assert.That(check.AsIndir().Addr.AsLclVar().LclNum, Is.Zero);
                Assert.That(check.HasOrderingSideEffect, Is.True);
                address = result.AsOp().Op2;
            }
            if (offset != 0)
            {
                Assert.That(address.Oper, Is.EqualTo(GT_ADD));
                Assert.That(address.Type, Is.EqualTo(TYP_BYREF));
                Assert.That(address.HasOrderingSideEffect, Is.EqualTo(!nonfaulting));
                var constant = address.AsOp().Op2.AsIntCon();
                Assert.That(constant.IconValue, Is.EqualTo(unchecked((nint)(uint)offset)));
                Assert.That(constant.FieldSeq, overlaps ? Is.Null :
                    Is.SameAs(compiler.FieldSeqStore.Create(field.FldHnd, unchecked((nint)(uint)offset), FieldSeq.FieldKind.Instance)));
                address = address.AsOp().Op1;
            }
            Assert.That(address.AsLclVar().LclNum, Is.Zero);
            Assert.That(address.Type, Is.EqualTo(TYP_REF));
        });
    }

    [TestCase(0)]
    [TestCase(8)]
    public static void EffectfulFieldBasesAreStoredOnceWithTheNativeTempReuseRule(int offset)
    {
        WithInstanceFieldCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_REF;
            compiler.lvaTable[2].Type = TYP_INT;
            for (var i = 0; i < (int)TYP_SIMD_ARM64; i++)
            {
                BigOffsetMorphingTemps(compiler)[i] = BAD_VAR_NUM;
            }
            for (var i = 0; i < 2; i++)
            {
                var obj = compiler.gtNewBinaryNode(GT_COMMA, TYP_REF,
                    compiler.gtNewStoreLclVarNode(2, compiler.gtNewIconNode(TYP_INT, i)),
                    compiler.gtNewLclvNode(TYP_REF, 0));
                var field = new GenTreeFieldAddr(TYP_BYREF, obj, (CORINFO_FIELD_STRUCT_*)4, offset);
                var result = compiler.fgMorphExpandInstanceField(field).AsOp();
                var setup = result.Op1.AsOp();
                var store = setup.Op1.AsLclVar();
                var temp = offset == 0 ? 3 + i : 3;

                Assert.That(store.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
                Assert.That(store.Data, Is.SameAs(obj));
                Assert.That(store.LclNum, Is.EqualTo(temp));
                Assert.That(setup.Op2.AsIndir().Addr.AsLclVar().LclNum, Is.EqualTo(temp));
                var address = offset == 0 ? result.Op2 : result.Op2.AsOp().Op1;
                Assert.That(address.AsLclVar().LclNum, Is.EqualTo(temp));
                Assert.That(compiler.lvaCount, Is.EqualTo(temp + 1));
            }
        });
    }

    [Test]
    public static void LateBoundFieldOffsetsRemainOrderedAfterTheNullCheck()
    {
        WithInstanceFieldCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_REF;
            var field = new GenTreeFieldAddr(TYP_BYREF, compiler.gtNewLclvNode(TYP_REF, 0), (CORINFO_FIELD_STRUCT_*)4, 8) {
                FieldLookup = new CORINFO_CONST_LOOKUP { accessType = InfoAccessType.IAT_PVALUE, addr = (void*)0x123400 },
            };

            var result = compiler.fgMorphExpandInstanceField(field).AsOp();
            Assert.That(result.Op1.Oper, Is.EqualTo(GT_NULLCHECK));
            var address = result.Op2.AsOp();
            Assert.That(address.HasOrderingSideEffect, Is.True);
            Assert.That(address.Op2.AsIntCon().IconValue, Is.EqualTo((nint)8));
            var variableOffset = address.Op1.AsOp();
            Assert.That(variableOffset.HasOrderingSideEffect, Is.True);
            Assert.That(variableOffset.Op1.AsLclVar().LclNum, Is.Zero);
            var lookup = variableOffset.Op2.AsIndir().Addr.AsIntCon();
            Assert.That(lookup.IconValue, Is.EqualTo((nint)0x123400));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(lookup.TargetHandle, Is.EqualTo((nint)field.FldHnd));
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void ValuesKeepTheExactOwningSlotForSharedOperands(bool reversed)
    {
        WithCompiler(compiler => {
            var shared = compiler.gtNewIconNode(TYP_INT, 1);
            var tree = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, shared, shared);
            tree.Flags |= reversed ? GTF_REVERSE_OPS : GTF_EMPTY;
            var stmt = compiler.gtNewStmt(tree);
            var value = new LocalAddressVisitor.Value(stmt, ref tree.Op2Ref, tree);
            var replacement = compiler.gtNewIconNode(TYP_INT, 2);
            value.Use = replacement;

            Assert.That(tree.Op1, Is.SameAs(shared));
            Assert.That(tree.Op2, Is.SameAs(replacement));
            Assert.That(value.Node, Is.SameAs(replacement));

            var root = new LocalAddressVisitor.Value(stmt, ref stmt.RootNodeRef, owner: null) {
                Use = replacement,
            };
            Assert.That(stmt.RootNode, Is.SameAs(replacement));
            Assert.That(root.Node, Is.SameAs(replacement));

            var call = compiler.gtNewHelperCallNode(TYP_INT, CorInfoHelpFunc.CORINFO_HELP_UDIV, shared, shared);
            var callStmt = compiler.gtNewStmt(call);
            var secondArg = call.Args.GetUserArgByIndex(1);
            assert(secondArg is not null);
            var argument = new LocalAddressVisitor.Value(callStmt, ref secondArg.EarlyNodeRef, call) {
                Use = replacement,
            };

            Assert.That(call.Args.GetUserArgByIndex(0)?.Node, Is.SameAs(shared));
            Assert.That(secondArg.Node, Is.SameAs(replacement));
            Assert.That(argument.Node, Is.SameAs(replacement));
        });
    }

    [TestCase(uint.MaxValue, 0u, true)]
    [TestCase(uint.MaxValue, 1u, false)]
    [TestCase(uint.MaxValue - 1, 1u, true)]
    public static void AddressOffsetsDoNotWrap(uint offset, uint delta, bool succeeds)
    {
        WithCompiler(compiler => {
            var stmt = compiler.gtNewStmt(compiler.gtNewIconNode(TYP_LONG, 0));
            var source = new LocalAddressVisitor.Value(stmt, ref stmt.RootNodeRef, owner: null);
            source.Address(2, offset);
            var result = new LocalAddressVisitor.Value(stmt, ref stmt.RootNodeRef, owner: null);

            Assert.That(result.AddOffset(ref source, delta), Is.EqualTo(succeeds));
            Assert.That(result.IsAddress, Is.EqualTo(succeeds));

            if (succeeds)
            {
                Assert.That(result.LclNum, Is.EqualTo(2));
                Assert.That(result.Offset, Is.EqualTo(offset + delta));
            }
            if (TestConfiguration.IsDebug)
            {
                Assert.That(source.IsConsumed, Is.EqualTo(succeeds));
            }
        });
    }

    [TestCase(8, 0u, 8, false)]
    [TestCase(8, 4u, 4, false)]
    [TestCase(8, 4u, 8, true)]
    [TestCase(8, uint.MaxValue, 1, true)]
    [TestCase(65536, 65534u, 1, false)]
    [TestCase(65536, 65535u, 1, true)]
    public static void WideAccessChecksTheLastByteWithoutOverflow(int localSize, uint offset, int accessSize, bool wide)
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_STRUCT;
            compiler.lvaTable[0].Layout = new ClassLayout(localSize);

            Assert.That(compiler.IsWideAccess(0, offset, new ValueSize(accessSize)), Is.EqualTo(wide));
            Assert.That(compiler.IsWideAccess(0, offset, ValueSize.Unknown), Is.True);
        });
    }

    [Test]
    public static void HiddenReturnBuffersDisableEnregistrationWithoutEscapingTheLocal()
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            compiler.lvaSetHiddenBufferStructArg(0);

            for (var lclNum = 0; lclNum < compiler.lvaCount; lclNum++)
            {
                ref readonly var local = ref compiler.lvaTable[lclNum];
                Assert.That(local.lvDoNotEnregister, Is.True);
                Assert.That(local.IsAddressExposed, Is.False);
                if (TestConfiguration.IsDebug)
                {
                    Assert.That(compiler.GetLocalDebugFlag(lclNum, LocalDebugFlags.DefinedViaAddress), Is.True);
                }
            }
        });
    }

    [Test]
    public static void WiderHiddenReturnBufferExposesThePromotedFieldParent()
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            compiler.opts.compJitOptimizeStructHiddenBuffer = true;
            compiler.lvaTable[1].Type = TYP_STRUCT;
            compiler.lvaTable[1].Layout = new ClassLayout(sizeof(int));

            var handle = (CORINFO_CLASS_STRUCT_*)1;
            var layout = new ClassLayout(handle, true, 8, TYP_STRUCT, "WideReturn", "WideReturn");
            var layouts = new ClassLayoutTable();
            _ = layouts.AddObjLayout(compiler, layout);
            LayoutTable(compiler) = layouts;

            var call = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
            call.RetClsHnd = handle;
            call._callMoreFlags |= GenTreeCallFlags.GTF_CALL_M_RETBUFFARG;
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 1);
            var retBuffer = call.Args.PushBack(
                NewCallArg.CreateForPrimitive(address).WithWellKnownArg(WellKnownArg.RetBuffer));
            var statement = compiler.gtNewStmt(call);
            var value = new LocalAddressVisitor.Value(statement, ref retBuffer.EarlyNodeRef, call);
            value.Address(1, 0);
            Assert.That(compiler.IsWideAccess(1, 0, new ValueSize(8)), Is.True);
            var visitor = new LocalAddressVisitor(compiler);

            visitor.EscapeAddress(ref value, call);

            Assert.That(call.IsOptimizingRetBufAsLocal, Is.False);
            Assert.That(compiler.lvaTable[0].IsAddressExposed, Is.True);
            Assert.That(compiler.lvaTable[1].IsAddressExposed, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void MatchingPromotedFieldsBecomeScalarLocalNodes(bool store)
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            var data = compiler.gtNewIconNode(TYP_INT, 7);
            GenTree tree = store
                ? new GenTreeLclFld(TYP_INT, 0, 4, data, layout: null)
                : new GenTreeLclFld(GT_LCL_FLD, TYP_INT, 0, 4);
            tree.Flags |= GTF_DONT_CSE;

            if (store)
            {
                tree.Flags |= GTF_ASG | GTF_VAR_DEF | GTF_VAR_USEASG;
            }

            var original = tree;
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalField(ref tree, user: null);

            Assert.That(tree, Is.Not.SameAs(original));
            Assert.That(tree.Oper, Is.EqualTo(store ? GT_STORE_LCL_VAR : GT_LCL_VAR));
            Assert.That(tree.AsLclVar().LclNum, Is.EqualTo(2));
            Assert.That(tree.Flags & GTF_DONT_CSE, Is.EqualTo(GTF_DONT_CSE));
            Assert.That(tree.Flags & GTF_VAR_USEASG, Is.EqualTo(GTF_EMPTY));
            Assert.That(compiler.lvaTable[0].lvDoNotEnregister, Is.False);

            if (store)
            {
                Assert.That(tree.AsLclVar().Data, Is.SameAs(data));
                Assert.That(tree.Flags & (GTF_ASG | GTF_VAR_DEF), Is.EqualTo(GTF_ASG | GTF_VAR_DEF));
            }
            if (TestConfiguration.IsDebug)
            {
                Assert.That(tree.TreeId, Is.EqualTo(original.TreeId));
            }
        });
    }

    [TestCase(TYP_INT, (ushort)2)]
    [TestCase(TYP_FLOAT, (ushort)4)]
    public static void UnmatchedPromotedFieldsKeepTheAccessAndDisableEnregistration(var_types type, ushort offset)
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            GenTree tree = new GenTreeLclFld(GT_LCL_FLD, type, 0, offset);
            var original = tree;
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalField(ref tree, user: null);

            Assert.That(tree, Is.SameAs(original));
            Assert.That(compiler.lvaTable[0].lvDoNotEnregister, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void IndirectPromotedFieldsUpdateBothAddressAndAccessOwners(bool store)
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            var address = new GenTreeFieldAddr(TYP_BYREF, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0), null, 4);
            var data = compiler.gtNewIconNode(TYP_INT, 7);
            GenTree tree = store ? compiler.gtNewStoreIndNode(TYP_INT, address, data) : compiler.gtNewIndir(TYP_INT, address);
            var original = tree.AsIndir();
            var visitor = new LocalAddressVisitor(compiler);

            Assert.That(visitor.MorphStructField(ref tree, user: null), Is.True);
            Assert.That(tree.Oper, Is.EqualTo(store ? GT_STORE_LCL_VAR : GT_LCL_VAR));
            Assert.That(tree.AsLclVar().LclNum, Is.EqualTo(2));
            Assert.That(original.Addr.Oper, Is.EqualTo(GT_LCL_ADDR));
            Assert.That(original.Addr.AsLclFld().LclNum, Is.EqualTo(2));
            Assert.That(original.Addr, Is.Not.SameAs(address));

            if (store)
            {
                Assert.That(tree.AsLclVar().Data, Is.SameAs(data));
            }
            if (TestConfiguration.IsDebug)
            {
                Assert.That(tree.TreeId, Is.EqualTo(original.TreeId));
                Assert.That(original.Addr.TreeId, Is.EqualTo(address.TreeId));
            }
        });
    }

    [Test]
    public static void DifferentlyTypedIndirectionStillUsesThePromotedFieldAddress()
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            var address = new GenTreeFieldAddr(TYP_BYREF, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0), null, 4);
            GenTree tree = compiler.gtNewIndir(TYP_FLOAT, address);
            var original = tree;
            var visitor = new LocalAddressVisitor(compiler);

            Assert.That(visitor.MorphStructField(ref tree, user: null), Is.False);
            Assert.That(tree, Is.SameAs(original));
            Assert.That(tree.AsIndir().Addr.Oper, Is.EqualTo(GT_LCL_ADDR));
            Assert.That(tree.AsIndir().Addr.AsLclFld().LclNum, Is.EqualTo(2));
        });
    }

    [Test]
    public static void VolatileIndirectionsAlwaysRetainTheIndirection()
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            var address = new GenTreeFieldAddr(TYP_BYREF, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0), null, 4);
            GenTree tree = compiler.gtNewIndir(TYP_INT, address, GTF_IND_VOLATILE);
            var original = tree;
            var visitor = new LocalAddressVisitor(compiler);

            Assert.That(visitor.MorphStructField(ref tree, user: null), Is.False);
            Assert.That(tree, Is.SameAs(original));
            Assert.That(tree.AsIndir().Addr, Is.SameAs(address));

            address.Flags |= GTF_FLD_DEREFERENCED;
            Assert.That(visitor.MorphStructField(ref tree, user: null), Is.False);
            Assert.That(tree, Is.SameAs(original));
            Assert.That(tree.AsIndir().Addr, Is.SameAs(address));
        });
    }

    [TestCase(TYP_INT, TYP_INT, false, GT_LCL_VAR, TYP_INT)]
    [TestCase(TYP_INT, TYP_FLOAT, false, GT_BITCAST, TYP_FLOAT)]
    [TestCase(TYP_INT, TYP_SHORT, false, GT_CAST, TYP_INT)]
    [TestCase(TYP_INT, TYP_SHORT, true, GT_LCL_FLD, TYP_SHORT)]
    public static void LocalIndirectionsHonorTypeAndOptimizationGates(
        var_types localType, var_types accessType, bool minOpts, genTreeOps expectedOper, var_types expectedType)
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = localType;
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 0);
            var indir = compiler.gtNewIndir(accessType, address);
            var user = compiler.gtNewUnaryNode(GT_RETURN, accessType.ActualType, indir);
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalIndir(ref user.Op1Ref, 0, 0, user);
            var result = user.Op1;

            Assert.That(result.Oper, Is.EqualTo(expectedOper));
            Assert.That(result.Type, Is.EqualTo(expectedType));
            var local = result.Oper.IsAnyLocal ? result : result.AsUnOp().Op1;
            Assert.That(local.AsLclVarCommon().LclNum, Is.Zero);
            Assert.That(local.Flags, Is.EqualTo(GTF_EMPTY));
            Assert.That(compiler.lvaTable[0].lvDoNotEnregister, Is.EqualTo(expectedOper is GT_LCL_FLD));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(local.TreeId, Is.EqualTo(result.Oper.IsAnyLocal ? indir.TreeId : address.TreeId));

                if (expectedOper is GT_CAST)
                {
                    Assert.That(result.TreeId, Is.GreaterThan(user.TreeId));
                }
                else
                {
                    Assert.That(result.TreeId, Is.EqualTo(indir.TreeId));
                }
            }
        }, minOpts);
    }

    [Test]
    public static void UnusedIndirectLocalLoadsBecomeNopsWithoutAllocatingNodes()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_INT;
            GenTree tree = compiler.gtNewIndir(TYP_INT, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0));
            var original = tree;
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalIndir(ref tree, 0, 0, user: null);

            Assert.That(tree, Is.SameAs(original));
            Assert.That(tree.Oper, Is.EqualTo(GT_NOP));
            Assert.That(tree.Type, Is.EqualTo(TYP_VOID));
            Assert.That(tree.Flags & GTF_ALL_EFFECT, Is.EqualTo(GTF_EMPTY));
        });
    }

    [Test]
    public static void LocalIndirectionToPromotedFieldRefreshesTheReplacementAlias()
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            var data = compiler.gtNewIndir(TYP_INT, compiler.gtNewIconNode(TYP_LONG, 16));
            GenTree tree = compiler.gtNewStoreIndNode(TYP_INT, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0), data);
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalIndir(ref tree, 0, 4, user: null);

            Assert.That(tree.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
            Assert.That(tree.AsLclVar().LclNum, Is.EqualTo(2));
            Assert.That(tree.AsLclVar().Data, Is.SameAs(data));
            Assert.That(tree.Flags, Is.EqualTo((data.Flags & GTF_ALL_EFFECT) | GTF_ASG | GTF_VAR_DEF));
        });
    }

    [Test]
    public static void PartialSmallLocalStoresForceNormalizationOnLoad()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_SHORT;
            GenTree tree = compiler.gtNewStoreIndNode(TYP_BYTE, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0),
                compiler.gtNewIconNode(TYP_INT, 1));
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalIndir(ref tree, 0, 1, user: null);

            Assert.That(tree.Oper, Is.EqualTo(GT_STORE_LCL_FLD));
            Assert.That(tree.AsLclFld().LclOffs, Is.EqualTo(1));
            Assert.That(tree.Flags & GTF_VAR_USEASG, Is.EqualTo(GTF_VAR_USEASG));
            Assert.That(compiler.lvaTable[0].IsAddressExposed, Is.True);
            Assert.That(compiler.lvaTable[0].lvNormalizeOnLoad, Is.True);
        }, minOpts: true);
    }

    [TestCase(false, 0u, NI_Vector_ToScalar)]
    [TestCase(false, 4u, NI_Vector_GetElement)]
    [TestCase(true, 4u, NI_Vector_WithElement)]
    public static void VectorLocalFieldAccessesUseElementOperations(bool store, uint offset, NamedIntrinsic expectedId)
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_SIMD16;
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 0);
            GenTree tree = store
                ? compiler.gtNewStoreIndNode(TYP_FLOAT, address, compiler.gtNewDconNode(TYP_FLOAT, 1))
                : compiler.gtNewIndir(TYP_FLOAT, address);
            var user = compiler.gtNewUnaryNode(GT_RETURN, tree.Type, tree);
            var visitor = new LocalAddressVisitor(compiler);
            visitor.MorphLocalIndir(ref user.Op1Ref, 0, offset, user);
            var result = user.Op1;
            var intrinsic = (store ? result.AsLclVar().Data : result).AsHWIntrinsic();

            Assert.That(intrinsic.HWIntrinsicId, Is.EqualTo(expectedId));
            Assert.That(intrinsic.GetOp(1).AsLclVar().LclNum, Is.Zero);

            if (store)
            {
                Assert.That(result.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
                Assert.That(result.Type, Is.EqualTo(TYP_SIMD16));
                Assert.That(result.Flags, Is.EqualTo(GTF_ASG | GTF_VAR_DEF));
            }
        });
    }

    [Test]
    public static void VectorLocalFieldStorePreservesObservableValueEvaluation()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_SIMD16;
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 0);
            var value = compiler.gtNewCallNode(TYP_FLOAT, gtCallTypes.CT_USER_FUNC, null);
            Assert.That(value.Flags & GTF_OBS_EFFECT, Is.Not.EqualTo(GTF_EMPTY));
            GenTree tree = compiler.gtNewStoreIndNode(TYP_FLOAT, address, value);
            var visitor = new LocalAddressVisitor(compiler);

            visitor.MorphLocalIndir(ref tree, 0, 4, user: null);

            Assert.That(tree.Oper, Is.EqualTo(GT_STORE_LCL_FLD));
            Assert.That(tree.AsLclFld().LclOffs, Is.EqualTo(4));
            Assert.That(tree.AsLclFld().Data, Is.SameAs(value));
        });
    }

    [TestCase(false, -1)]
    [TestCase(false, 4)]
    [TestCase(true, 4)]
    public static void VectorElementFactoriesPreserveOutOfRangeChecks(bool store, int index)
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_SIMD16;
            var vector = compiler.gtNewLclVarNode(TYP_UNDEF, 0);
            var indexNode = compiler.gtNewIconNode(TYP_INT, index);
            var tree = store
                ? compiler.gtNewSimdWithElementNode(TYP_SIMD16, vector, indexNode,
                    compiler.gtNewDconNode(TYP_FLOAT, 1), TYP_FLOAT, 16)
                : compiler.gtNewSimdGetElementNode(TYP_FLOAT, vector, indexNode, TYP_FLOAT, 16);
            var intrinsic = tree.AsHWIntrinsic();
            GenTree checkNode;
            if (store)
            {
                Assert.That(intrinsic.GetOp(2).AsIntCon().IconValue, Is.EqualTo((nint)index));
                var sequencedValue = intrinsic.GetOp(3).AsOp();
                Assert.That(sequencedValue.Oper, Is.EqualTo(GT_COMMA));
                Assert.That(sequencedValue.Op2.Oper, Is.EqualTo(GT_CNS_DBL));
                checkNode = sequencedValue.Op1;
            }
            else
            {
                var checkedIndex = intrinsic.GetOp(2).AsOp();
                Assert.That(checkedIndex.Oper, Is.EqualTo(GT_COMMA));
                Assert.That(checkedIndex.Op2.AsIntCon().IconValue, Is.EqualTo((nint)index));
                checkNode = checkedIndex.Op1;
            }

            Assert.That(checkNode.Oper, Is.EqualTo(GT_BOUNDS_CHECK));
            var check = checkNode.AsBoundsChk();
            Assert.That(check.Index.AsIntCon().IconValue, Is.EqualTo((nint)index));
            Assert.That(check.ArrayLength.AsIntCon().IconValue, Is.EqualTo((nint)4));
            Assert.That(tree.Flags & GTF_EXCEPT, Is.EqualTo(GTF_EXCEPT));
        });
    }
    private static void InitializePromotedPair(Compiler compiler)
    {
        compiler.lvaTable[0].Type = TYP_STRUCT;
        compiler.lvaTable[0].Layout = new ClassLayout(8);
        compiler.lvaTable[0].lvPromoted = true;
        compiler.lvaTable[0].lvFieldLclStart = 1;
        compiler.lvaTable[0].lvFieldCnt = 2;

        for (var i = 1; i < 3; i++)
        {
            compiler.lvaTable[i].Type = TYP_INT;
            compiler.lvaTable[i].lvIsStructField = true;
            compiler.lvaTable[i].lvParentLcl = 0;
            compiler.lvaTable[i].lvFldOffset = (byte)((i - 1) * sizeof(int));
        }
    }

    [TestCase(0u, GT_LCL_ADDR)]
    [TestCase(uint.MaxValue, GT_ADD)]
    public static void EscapedAddressesPreserveUnsignedOffsetsAndUpdateTheirOwners(uint offset, genTreeOps expectedOper)
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_INT;
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 0);
            var constant = compiler.gtNewIconNode(TYP_LONG, unchecked((nint)(nuint)offset));
            var original = compiler.gtNewBinaryNode(GT_ADD, TYP_BYREF, address, constant);
            var stmt = compiler.gtNewStmt(original);
            var value = new LocalAddressVisitor.Value(stmt, ref stmt.RootNodeRef, owner: null);
            value.Address(0, offset);
            var visitor = new LocalAddressVisitor(compiler);
            visitor.EscapeValue(ref value, user: null);
            var result = stmt.RootNode;

            Assert.That(result, Is.Not.SameAs(original));
            Assert.That(result.Oper, Is.EqualTo(expectedOper));
            Assert.That(result.Flags, Is.EqualTo(GTF_EMPTY));
            Assert.That(compiler.lvaTable[0].IsAddressExposed, Is.True);

            if (expectedOper is GT_ADD)
            {
                Assert.That(result.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo(unchecked((nint)(nuint)offset)));
            }
            if (TestConfiguration.IsDebug)
            {
                Assert.That(result.TreeId, Is.EqualTo(original.TreeId));
                Assert.That(value.IsConsumed, Is.True);
            }
        });
    }

    [Test]
    public static void WideAccessesExposeTheParentOfPromotedFields()
    {
        WithCompiler(compiler => {
            InitializePromotedPair(compiler);
            var address = compiler.gtNewLclVarAddrNode(TYP_BYREF, 1);
            var indir = compiler.gtNewIndir(TYP_LONG, address);
            var stmt = compiler.gtNewStmt(indir);
            var value = new LocalAddressVisitor.Value(stmt, ref indir.AddrRef, indir);
            value.Address(1, 0);
            var visitor = new LocalAddressVisitor(compiler);
            visitor.ProcessIndirection(ref stmt.RootNodeRef, ref value, user: null);

            Assert.That(stmt.RootNode, Is.SameAs(indir));
            Assert.That(indir.Addr, Is.Not.SameAs(address));
            Assert.That(indir.Addr.AsLclFld().LclNum, Is.EqualTo(1));
            Assert.That(compiler.lvaTable[0].IsAddressExposed, Is.True);
            Assert.That(compiler.lvaTable[1].IsAddressExposed, Is.True);
            Assert.That(indir.Flags & GTF_GLOB_REF, Is.EqualTo(GTF_GLOB_REF));
        });
    }

    [Test]
    public static void EarlyReferenceCountsSaturate()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_INT;
            compiler.lvaTable[0].setLvRefCnt(ushort.MaxValue, RCS_EARLY);
            var visitor = new LocalAddressVisitor(compiler);
            visitor.UpdateEarlyRefCount(0, node: null, user: null);

            Assert.That(compiler.lvaTable[0].lvRefCnt(RCS_EARLY), Is.EqualTo(ushort.MaxValue));
        });
    }

    [Test]
    public static void ReplacingASequencedLocalTransfersLinksAndTheAppendCursor()
    {
        WithCompiler(compiler => {
            compiler.fgNodeThreading = NodeThreading.AllLocals;
            var first = compiler.gtNewLclvNode(TYP_INT, 0);
            var source = new GenTreeLclFld(GT_LCL_FLD, TYP_INT, 1, 0);
            source.Flags |= GTF_DONT_CSE;
            source._vnPair.SetBoth(42);
            var last = compiler.gtNewLclvNode(TYP_INT, 2);
            var left = compiler.gtNewBinaryNode(GT_ADD, TYP_INT, first, source);
            var stmt = compiler.gtNewStmt(compiler.gtNewBinaryNode(GT_ADD, TYP_INT, left, last));
            var sequencer = new LocalSequencer(compiler);
            sequencer.Start(stmt);
            sequencer.SequenceLocal(first);
            sequencer.SequenceLocal(source);
            var nextId = TestConfiguration.IsDebug ? compiler.compGenTreeID : 0;
            var replacement = new GenTreeLclVar(GT_LCL_VAR, TYP_INT, 1, data: null, source, NodeThreading.AllLocals);
            left.Op2Ref = replacement;
            sequencer.ReplaceNode(source, replacement);
            sequencer.SequenceLocal(last);
            sequencer.Finish(stmt);

            Assert.That(stmt.TreeListBegin, Is.SameAs(first));
            Assert.That(first.Next, Is.SameAs(replacement));
            Assert.That(replacement.Prev, Is.SameAs(first));
            Assert.That(replacement.Next, Is.SameAs(last));
            Assert.That(last.Prev, Is.SameAs(replacement));
            Assert.That(stmt.TreeListEnd, Is.SameAs(last));
            Assert.That(source.Prev, Is.Null);
            Assert.That(source.Next, Is.Null);
            Assert.That(replacement.Flags, Is.EqualTo(GTF_DONT_CSE));
            Assert.That(replacement._vnPair.Liberal, Is.EqualTo(ValueNumStore.NoVN));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(replacement.TreeId, Is.EqualTo(source.TreeId));
                Assert.That(compiler.compGenTreeID, Is.EqualTo(nextId));
            }
        });
    }

    [Test]
    public static void LocalSequencerIncludesStoreLclVarsAfterItsData()
    {
        WithCompiler(compiler => {
            compiler.fgNodeThreading = NodeThreading.AllLocals;
            var data = compiler.gtNewIconNode(TYP_INT, 0);
            var store = new GenTreeStoreLclVars(data, [new GenTreeStoreLclVars.Destination { LclNum = 0 }]);
            var statement = compiler.gtNewStmt(store);
            var sequencer = new LocalSequencer(compiler);

            sequencer.Sequence(statement);

            Assert.That(statement.TreeListBegin, Is.SameAs(store));
            Assert.That(statement.TreeListEnd, Is.SameAs(store));
            Assert.That(store.Prev, Is.Null);
            Assert.That(store.Next, Is.Null);
        });
    }

    [Test]
    public static void StoreLclVarsDefinitionsContributeToEarlyLocalReferences()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_INT;
            var data = compiler.gtNewIconNode(TYP_INT, 0);
            var store = new GenTreeStoreLclVars(data, [new GenTreeStoreLclVars.Destination { LclNum = 0 }]);
            var statement = compiler.gtNewStmt(store);
            var visitor = new LocalAddressVisitor(compiler);

            visitor.VisitStmt(statement);

            Assert.That(compiler.lvaTable[0].lvRefCnt(RCS_EARLY), Is.EqualTo(1));
        });
    }

    [Test]
    public static void ReplacingTheRootLocalPreservesTheTransientSentinel()
    {
        WithCompiler(compiler => {
            compiler.fgNodeThreading = NodeThreading.AllLocals;
            var source = compiler.gtNewLclvNode(TYP_BYREF, 0);
            var stmt = compiler.gtNewStmt(source);
            var sequencer = new LocalSequencer(compiler);
            sequencer.Start(stmt);
            sequencer.SequenceLocal(source);

            var replacement = new GenTreeLclFld(GT_LCL_ADDR, TYP_BYREF, 1, 0, data: null,
                layout: null, source, NodeThreading.AllLocals);
            stmt.RootNodeRef = replacement;
            sequencer.ReplaceNode(source, replacement);
            sequencer.Finish(stmt);

            Assert.That(stmt.TreeListBegin, Is.SameAs(replacement));
            Assert.That(stmt.TreeListEnd, Is.SameAs(replacement));
            Assert.That(replacement.Prev, Is.Null);
            Assert.That(replacement.Next, Is.Null);
            Assert.That(source.Prev, Is.Null);
            Assert.That(source.Next, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void StatementTraversalRewritesIndirectLoadsAndRebuildsEffectsAndLocals(bool sequenceLocals)
    {
        WithCompiler(compiler => {
            compiler.fgNodeThreading = sequenceLocals ? NodeThreading.AllLocals : NodeThreading.None;
            compiler.lvaTable[0].Type = TYP_INT;
            compiler.lvaTable[1].Type = TYP_INT;
            var indir = compiler.gtNewIndir(TYP_INT, compiler.gtNewLclVarAddrNode(TYP_BYREF, 0));
            var store = compiler.gtNewStoreLclVarNode(1, indir);
            var stmt = compiler.gtNewStmt(store);
            var visitor = new LocalAddressVisitor(compiler, sequenceLocals ? new LocalSequencer(compiler) : null);
            visitor.VisitStmt(stmt);

            Assert.That(visitor.MadeChanges, Is.True);
            Assert.That(store.Data.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That(store.Data.AsLclVar().LclNum, Is.Zero);
            Assert.That(store.Flags & GTF_EXCEPT, Is.EqualTo(GTF_EMPTY));
            Assert.That(store.Flags & GTF_ASG, Is.EqualTo(GTF_ASG));
            Assert.That(compiler.lvaTable[0].IsAddressExposed, Is.False);
            Assert.That(compiler.lvaTable[0].lvRefCnt(RCS_EARLY), Is.EqualTo(1));

            if (sequenceLocals)
            {
                Assert.That(stmt.TreeListBegin, Is.SameAs(store.Data));
                Assert.That(stmt.TreeListEnd, Is.SameAs(store));
                Assert.That(store.Data.Next, Is.SameAs(store));
                Assert.That(store.Prev, Is.SameAs(store.Data));
            }
            if (TestConfiguration.IsDebug)
            {
                Assert.That(store.Data.TreeId, Is.EqualTo(indir.TreeId));
            }
        }, minOpts: true);
    }

    [Test]
    public static void AddressDifferencesReplaceSequencedRootsWithoutExposingTheLocal()
    {
        WithCompiler(compiler => {
            compiler.fgNodeThreading = NodeThreading.AllLocals;
            compiler.lvaTable[0].Type = TYP_INT;
            var lhs = new GenTreeLclFld(GT_LCL_ADDR, TYP_BYREF, 0, 3);
            var rhs = new GenTreeLclFld(GT_LCL_ADDR, TYP_BYREF, 0, 0);
            var difference = compiler.gtNewBinaryNode(GT_SUB, TYP_BYREF, lhs, rhs);
            difference._vnPair.SetBoth(42);
            var stmt = compiler.gtNewStmt(difference);
            var visitor = new LocalAddressVisitor(compiler, new LocalSequencer(compiler));
            visitor.VisitStmt(stmt);

            Assert.That(stmt.RootNode.Oper, Is.EqualTo(GT_CNS_INT));
            Assert.That(stmt.RootNode.Type, Is.EqualTo(TYP_LONG));
            Assert.That(stmt.RootNode.AsIntCon().IconValue, Is.EqualTo((nint)3));
            Assert.That(stmt.RootNode._vnPair.Liberal, Is.EqualTo(ValueNumStore.NoVN));
            Assert.That(stmt.TreeListBegin, Is.Null);
            Assert.That(stmt.TreeListEnd, Is.Null);
            Assert.That(compiler.lvaTable[0].IsAddressExposed, Is.False);
            if (TestConfiguration.IsDebug)
            {
                Assert.That(stmt.RootNode.TreeId, Is.EqualTo(difference.TreeId));
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void ImplicitByRefRetypingChangesOnlyPointerParameters(bool implicitByRef)
    {
        WithCompiler(compiler => {
            compiler.info.compArgsCount = 1;
            ref var arg = ref compiler.lvaTable[0];
            arg.Type = TYP_STRUCT;
            arg.Layout = new ClassLayout(16);
            arg.lvIsParam = true;
            arg.IsImplicitByRef = implicitByRef;
            compiler.SetLocalAddressExposed(in arg, true, AddressExposedReason.ESCAPE_ADDRESS);
            arg.lvDoNotEnregister = true;
            compiler.lvaTable[1].Type = TYP_INT;

            var status = PhaseStatus.MODIFIED_NOTHING;
            if (TestConfiguration.IsDebug)
            {
                TestConfiguration.EnableVerbose(compiler);
                var output = InstructionRecordingTestSupport.Capture(() => status = compiler.fgRetypeImplicitByRefArgs());
                var diagnostic = $"Changing the lvType for struct parameter V00 to {TYP_LONG.Name}.";
                Assert.That(output, implicitByRef ? Does.Contain(diagnostic) : Does.Not.Contain("Changing the lvType"));
            }
            else
            {
                status = compiler.fgRetypeImplicitByRefArgs();
            }

            Assert.That(status, Is.EqualTo(implicitByRef ? PhaseStatus.MODIFIED_EVERYTHING : PhaseStatus.MODIFIED_NOTHING));
            Assert.That(arg.Type, Is.EqualTo(implicitByRef ? TYP_LONG : TYP_STRUCT));
            Assert.That(arg.IsAddressExposed, Is.EqualTo(!implicitByRef));
            Assert.That(arg.lvDoNotEnregister, Is.EqualTo(!implicitByRef));
            Assert.That(arg.IsImplicitByRef, Is.EqualTo(implicitByRef));
            Assert.That(compiler.lvaTable[1].Type, Is.EqualTo(TYP_INT));
            Assert.That(compiler.lvaCount, Is.EqualTo(3));
        }, minOpts: true);
    }

    [TestCase(false, TYP_LONG)]
    [TestCase(true, TYP_BYREF)]
    public static void AsyncImplicitByRefRetainsGcTrackedPointer(bool asyncMethod, var_types pointerType)
    {
        WithCompiler(compiler => {
            compiler.info.compArgsCount = 1;
            if (asyncMethod)
            {
                compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_ASYNC);
            }

            ref var arg = ref compiler.lvaTable[0];
            arg.Type = TYP_STRUCT;
            arg.Layout = new ClassLayout(16);
            arg.lvIsParam = true;
            arg.IsImplicitByRef = true;

            Assert.That(compiler.fgRetypeImplicitByRefArgs(), Is.EqualTo(PhaseStatus.MODIFIED_EVERYTHING));
            Assert.That(arg.Type, Is.EqualTo(pointerType));
        }, minOpts: true);
    }

    [TestCase(false, 2, 0, false)]
    [TestCase(false, 3, 0, true)]
    [TestCase(false, 4, 2, false)]
    [TestCase(true, 9, 0, false)]
    public static void ImplicitByRefRetypingPreservesPromotionOwnership(bool dependent, int totalUses, int callUses, bool keep)
    {
        WithCompiler(compiler => {
            compiler.info.compArgsCount = 1;
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_OSR);
            var originalTable = compiler.lvaTable;
            var layout = new ClassLayout(16);
            ref var arg = ref compiler.lvaTable[0];
            arg.Type = TYP_STRUCT;
            arg.Layout = layout;
            arg.lvIsParam = true;
            arg.IsImplicitByRef = true;
            arg.lvPromoted = true;
            arg.lvFieldLclStart = 1;
            arg.lvFieldCnt = 2;
            arg.lvContainsHoles = true;
            arg.lvDoNotEnregister = dependent;
            compiler.SetLocalAddressExposed(in arg, dependent, AddressExposedReason.ESCAPE_ADDRESS);
            arg.lvSingleDef = true;
            arg.lvSingleDefRegCandidate = true;
            arg.lvSpillAtSingleDef = true;
            arg.setLvRefCnt((ushort)totalUses, RCS_EARLY);
            arg.setLvRefCntWtd(callUses, RCS_EARLY);

            for (var i = 1; i < 3; i++)
            {
                ref var field = ref compiler.lvaTable[i];
                field.Type = TYP_LONG;
                field.lvIsStructField = true;
                field.lvParentLcl = 0;
                field.lvFldOffset = (byte)((i - 1) * 8);
                field.lvIsParam = true;
                field.lvIsRegArg = true;
                field.lvIsMultiRegArg = true;
                field.lvIsOSRLocal = true;
                field.lvIsOSRExposedLocal = true;
            }

            var block = new BasicBlock(null, null);
            compiler.fgFirstBB = block;
            var status = compiler.fgRetypeImplicitByRefArgs();

            Assert.That(status, Is.EqualTo(PhaseStatus.MODIFIED_EVERYTHING));
            Assert.That(compiler.lvaTable, Is.Not.SameAs(originalTable));
            Assert.That(compiler.lvaCount, Is.EqualTo(4));
            ref var pointer = ref compiler.lvaTable[0];
            Assert.That(pointer.Type, Is.EqualTo(TYP_LONG));
            Assert.That(pointer.lvPromoted, Is.EqualTo(keep));
            Assert.That(pointer.lvFieldLclStart, Is.EqualTo(3));
            Assert.That(pointer.lvFieldCnt, Is.Zero);
            Assert.That(pointer.IsAddressExposed, Is.False);
            Assert.That(pointer.lvDoNotEnregister, Is.False);
            ref var temp = ref compiler.lvaTable[3];
            Assert.That(temp.Layout, Is.SameAs(layout));
            Assert.That(temp.lvPromoted, Is.True);
            Assert.That(temp.lvFieldLclStart, Is.EqualTo(1));
            Assert.That(temp.lvFieldCnt, Is.EqualTo(2));
            Assert.That(temp.lvContainsHoles, Is.True);
            Assert.That(temp.IsAddressExposed, Is.EqualTo(dependent));
            Assert.That(temp.lvDoNotEnregister, Is.EqualTo(dependent));
            Assert.That(temp.lvSingleDef && temp.lvSingleDefRegCandidate && temp.lvSpillAtSingleDef, Is.True);

            for (var i = 1; i < 3; i++)
            {
                ref var field = ref compiler.lvaTable[i];
                Assert.That(field.lvParentLcl, Is.EqualTo(keep ? 3 : 0));
                Assert.That(field.lvIsParam || field.lvIsRegArg || field.lvIsMultiRegArg, Is.False);
                Assert.That(field.lvIsOSRLocal || field.lvIsOSRExposedLocal, Is.False);
            }

            if (keep)
            {
                var stmt = block.FirstStmt ?? throw new InvalidOperationException("Missing promotion initializer.");
                var store = stmt.RootNode.AsLclVarCommon();
                Assert.That(store.LclNum, Is.EqualTo(3));
                Assert.That(store.Data.Oper, Is.EqualTo(GT_BLK));
                Assert.That(store.Data.AsBlk().Layout, Is.SameAs(layout));
                Assert.That(store.Data.AsIndir().Addr.Type, Is.EqualTo(TYP_LONG));
                Assert.That(store.Data.AsIndir().Addr.AsLclVarCommon().LclNum, Is.Zero);
                Assert.That(stmt.NextStmt, Is.Null);
            }
            else
            {
                Assert.That(block.FirstStmt, Is.Null);
            }

            compiler.fgMarkDemotedImplicitByRefArgs();
            Assert.That(pointer.lvPromoted, Is.False);
            Assert.That(pointer.lvFieldLclStart, Is.Zero);
            Assert.That(compiler.lvaTable[1].lvParentLcl, Is.EqualTo(3));
            Assert.That(compiler.lvaTable[2].lvParentLcl, Is.EqualTo(3));
        });
    }

    [TestCase(GT_LCL_VAR, GT_BLK)]
    [TestCase(GT_STORE_LCL_VAR, GT_STORE_BLK)]
    [TestCase(GT_LCL_FLD, GT_IND)]
    [TestCase(GT_STORE_LCL_FLD, GT_STOREIND)]
    [TestCase(GT_LCL_ADDR, GT_ADD)]
    public static void ImplicitByRefExpansionReplacesOwnersAndPreservesPointerIdentity(genTreeOps oper, genTreeOps expectedOper)
    {
        WithCompiler(compiler => {
            var layout = new ClassLayout(16);
            ref var arg = ref compiler.lvaTable[0];
            arg.Type = TYP_STRUCT;
            arg.Layout = layout;
            arg.lvIsParam = true;
            arg.IsImplicitByRef = true;
            compiler.lvaTable[2].Type = TYP_STRUCT;
            compiler.lvaTable[2].Layout = layout;
            var structValue = compiler.gtNewLclvNode(TYP_STRUCT, 2);
            var scalarValue = compiler.gtNewIconNode(TYP_INT, 42);
            GenTreeLclVarCommon local = oper switch {
                GT_LCL_VAR => compiler.gtNewLclvNode(TYP_STRUCT, 0),
                GT_STORE_LCL_VAR => compiler.gtNewStoreLclVarNode(0, structValue),
                GT_LCL_FLD => new GenTreeLclFld(GT_LCL_FLD, TYP_INT, 0, 4),
                GT_STORE_LCL_FLD => new GenTreeLclFld(TYP_INT, 0, 4, scalarValue, layout: null),
                GT_LCL_ADDR => new GenTreeLclFld(GT_LCL_ADDR, TYP_BYREF, 0, 4),
                _ => throw new ArgumentOutOfRangeException(nameof(oper)),
            };
            local.Flags |= GTF_VAR_DEATH | GTF_GLOB_REF;
            local._vnPair.SetBoth(42);
            local.SsaNum = 9;
            var statement = compiler.gtNewStmt(local);
            arg.Type = TYP_LONG;
            compiler.fgGlobalMorph = true;

            statement.RootNodeRef = compiler.fgMorphExpandLocal(local) ??
                throw new InvalidOperationException("Missing implicit-byref expansion.");

            var result = statement.RootNode;
            Assert.That(result, Is.Not.SameAs(local));
            Assert.That(result.Oper, Is.EqualTo(expectedOper));
            var address = result.Oper is GT_ADD ? result : result.AsIndir().Addr;
            var pointer = address.Oper is GT_ADD ? address.AsOp().Op1 : address;
            Assert.That(pointer.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That(pointer.Type, Is.EqualTo(TYP_LONG));
            Assert.That(pointer.AsLclVarCommon().LclNum, Is.Zero);
            Assert.That(pointer.AsLclVarCommon().HasSsaName, Is.False);
            Assert.That(pointer.Flags & GTF_ALL_EFFECT, Is.EqualTo(GTF_EMPTY));
            Assert.That(pointer.Flags & GTF_VAR_DEATH, Is.EqualTo(GTF_VAR_DEATH));
            Assert.That(pointer._vnPair.Liberal, Is.EqualTo(ValueNumStore.NoVN));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(pointer.TreeId, Is.EqualTo(local.TreeId));
            }
            if (address.Oper is GT_ADD)
            {
                Assert.That(address.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)4));
            }

            if (result.Oper.IsIndir)
            {
                Assert.That(result.Flags & GTF_GLOB_REF, Is.EqualTo(GTF_GLOB_REF));
            }

            if (oper.IsLocalStore)
            {
                Assert.That(result.AsIndir().Data, Is.SameAs(local.Data));
                Assert.That(result.Flags & GTF_ASG, Is.EqualTo(GTF_ASG));
                Assert.That(result.Flags & GTF_IND_TGT_NOT_HEAP, Is.EqualTo(GTF_IND_TGT_NOT_HEAP));
            }

            if (result.Oper.IsBlk)
            {
                Assert.That(result.AsBlk().Layout, Is.SameAs(layout));
            }
        });
    }

    [Test]
    public static void ImplicitByRefExpansionRecognizesPointersAndKeptPromotion()
    {
        WithCompiler(compiler => {
            ref var arg = ref compiler.lvaTable[0];
            arg.Type = TYP_STRUCT;
            arg.Layout = new ClassLayout(16);
            arg.lvIsParam = true;
            arg.IsImplicitByRef = true;
            var original = compiler.gtNewLclvNode(TYP_STRUCT, 0);
            arg.Type = TYP_LONG;
            var pointer = compiler.gtNewLclvNode(TYP_LONG, 0);
            Assert.That(compiler.fgMorphExpandLocal(original), Is.Null);
            compiler.fgGlobalMorph = true;
            Assert.That(compiler.fgMorphExpandLocal(pointer), Is.Null);

            arg.lvPromoted = true;
            arg.lvFieldLclStart = 2;
            compiler.lvaTable[2].Type = TYP_STRUCT;
            compiler.lvaTable[2].Layout = arg.Layout;
            original.SsaNum = 9;
            Assert.That(compiler.fgMorphExpandLocal(original), Is.SameAs(original));
            Assert.That(original.LclNum, Is.EqualTo(2));
            Assert.That(original.Type, Is.EqualTo(TYP_STRUCT));
            Assert.That(original.HasSsaName, Is.False);
        });
    }

    [Test]
    public static void ImplicitByRefFieldExpansionCombinesOffsetsWithoutClaimingParentDeath()
    {
        WithCompiler(compiler => {
            compiler.lvaTable[0].Type = TYP_LONG;
            compiler.lvaTable[0].lvIsParam = true;
            compiler.lvaTable[0].IsImplicitByRef = true;
            compiler.lvaTable[1].Type = TYP_LONG;
            compiler.lvaTable[1].lvIsStructField = true;
            compiler.lvaTable[1].lvParentLcl = 0;
            compiler.lvaTable[1].lvFldOffset = 8;
            compiler.fgGlobalMorph = true;
            var field = new GenTreeLclFld(GT_LCL_FLD, TYP_INT, 1, 4) { Flags = GTF_VAR_DEATH };
            var expanded = compiler.fgMorphExpandLocal(field) ??
                throw new InvalidOperationException("Missing field expansion.");
            var address = expanded.AsIndir().Addr.AsOp();
            Assert.That(address.Oper, Is.EqualTo(GT_ADD));
            Assert.That(address.Op2.AsIntCon().IconValue, Is.EqualTo((nint)12));
            Assert.That(address.Op1.AsLclVarCommon().LclNum, Is.Zero);
            Assert.That(address.Op1.Flags & GTF_VAR_DEATH, Is.EqualTo(GTF_EMPTY));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void DemotedImplicitByRefDeathRequiresEveryField(bool allFieldsDying)
    {
        WithCompiler(compiler => {
            var layout = new ClassLayout(16);
            compiler.lvaTable[0].Type = TYP_STRUCT;
            compiler.lvaTable[0].Layout = layout;
            compiler.lvaTable[0].lvIsParam = true;
            compiler.lvaTable[0].IsImplicitByRef = true;
            compiler.lvaTable[0].lvFieldLclStart = 2;
            compiler.lvaTable[2].Type = TYP_STRUCT;
            compiler.lvaTable[2].Layout = layout;
            compiler.lvaTable[2].lvPromoted = true;
            compiler.lvaTable[2].lvFieldCnt = 2;
            var local = compiler.gtNewLclvNode(TYP_STRUCT, 0);
            compiler.lvaTable[0].Type = TYP_LONG;
            local.Flags = allFieldsDying ? compiler.lvaTable[2].AllFieldDeathFlags : GTF_VAR_DEATH;
            var expanded = compiler.fgMorphExpandImplicitByRefArg(local) ??
                throw new InvalidOperationException("Missing demoted-parameter expansion.");
            Assert.That((expanded.AsIndir().Addr.Flags & GTF_VAR_DEATH) != 0, Is.EqualTo(allFieldsDying));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static void LocalStoreExpansionNormalizesOnlyUnaliasedGlobalMorphStores(bool globalMorph, bool exposed)
    {
        WithCompiler(compiler => {
            compiler.fgGlobalMorph = globalMorph;
            compiler.lvaTable[0].Type = TYP_BYTE;
            compiler.SetLocalAddressExposed(0, exposed, AddressExposedReason.ESCAPE_ADDRESS);
            var value = compiler.gtNewIconNode(TYP_INT, 300);
            var store = compiler.gtNewStoreLclVarNode(0, value);
            var expanded = compiler.fgMorphExpandLocal(store);

            if (globalMorph && !exposed)
            {
                Assert.That(expanded, Is.SameAs(store));
                Assert.That(store.Type, Is.EqualTo(TYP_INT));
                Assert.That(store.Data.Oper, Is.EqualTo(GT_CAST));
                Assert.That(store.Data.AsCast().CastType, Is.EqualTo(TYP_BYTE));
                Assert.That(store.Data.AsCast().Op1, Is.SameAs(value));
                var cast = store.Data;
                Assert.That(compiler.fgMorphExpandLocal(store), Is.Null);
                Assert.That(store.Data, Is.SameAs(cast));
            }
            else
            {
                Assert.That(expanded, Is.Null);
                Assert.That(store.Data, Is.SameAs(value));
            }
        });
    }

    [Test]
    public static void MinOptsEnregistrationSetupPreservesExistingReasonsAndIgnoresUnusedCapacity()
    {
        WithCompiler(compiler => {
            compiler.lvaCount = 2;
            compiler.lvaTable[0].Type = TYP_INT;
            compiler.lvaTable[1].Type = TYP_INT;
            compiler.SetLocalAddressExposed(0, true, AddressExposedReason.ESCAPE_ADDRESS);
            compiler.lvaSetVarDoNotEnregister(0, DoNotEnregisterReason.AddrExposed);

            compiler.lvSetMinOptsDoNotEnreg();

            Assert.That(compiler.lvaTable[0].lvDoNotEnregister, Is.True);
            Assert.That(compiler.lvaTable[1].lvDoNotEnregister, Is.True);
            Assert.That(compiler.lvaTable[2].lvDoNotEnregister, Is.False);
            if (TestConfiguration.IsDebug)
            {
                Assert.That(compiler.GetLocalDoNotEnregisterReason(0), Is.EqualTo(DoNotEnregisterReason.AddrExposed));
                Assert.That(compiler.GetLocalDoNotEnregisterReason(1), Is.EqualTo(DoNotEnregisterReason.NoRegVars));
            }
        }, minOpts: true);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static void NoReturnRepairExtractsOnlyEarlierSiblingEffects(bool reverse, bool firstHasEffects)
    {
        WithCompiler(compiler => {
            GenTree first = firstHasEffects
                ? compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null)
                : compiler.gtNewIconNode(TYP_INT, 1);
            var second = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            var argument = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            var noReturn = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            noReturn.IsNoReturn = true;
            var callArgument = noReturn.Args.PushBack(NewCallArg.CreateForPrimitive(argument));
            var later = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            var nested = compiler.gtNewBinaryNode(GT_ADD, TYP_INT,
                reverse ? noReturn : second, reverse ? second : noReturn);
            nested.IsReverseOp = reverse;
            var parent = compiler.gtNewBinaryNode(GT_ADD, TYP_INT,
                reverse ? nested : first, reverse ? first : nested);
            parent.IsReverseOp = reverse;
            var root = compiler.gtNewCommaNode(TYP_INT, parent, later);
            var statement = compiler.gtNewStmt(root);
            var following = compiler.gtNewStmt(compiler.gtNewNothingNode());
            var block = new BasicBlock(null, null);
            compiler.fgInsertStmtAtEnd(block, statement);
            compiler.fgInsertStmtAtEnd(block, following);

            Assert.That(compiler.gtRemoveTreesAfterNoReturnCall(block, statement), Is.True);
            Statement[] statements = [.. block.Statements];
            Assert.That(statements.Length, Is.EqualTo(firstHasEffects ? 4 : 3));
            if (firstHasEffects)
            {
                Assert.That(statements[0].RootNode, Is.SameAs(first));
            }

            Assert.That(statements[^3].RootNode, Is.SameAs(second));
            Assert.That(statements[^2], Is.SameAs(statement));
            Assert.That(statement.RootNode, Is.SameAs(noReturn));
            Assert.That(callArgument.EarlyNode, Is.SameAs(argument));
            Assert.That(statements[^1], Is.SameAs(following));
            Assert.That(statements[0].PrevStmt, Is.SameAs(following));
            Assert.That(following.PrevStmt, Is.SameAs(statement));
            Assert.That(following.NextStmt, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void NoReturnRepairSelectsTheFirstNonReturningArgument(bool outerIsNoReturn)
    {
        WithCompiler(compiler => {
            var first = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            var noReturn = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            noReturn.IsNoReturn = true;
            var later = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, null);
            later.IsNoReturn = true;
            var outer = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
            outer.IsNoReturn = outerIsNoReturn;
            _ = outer.Args.PushBack(NewCallArg.CreateForPrimitive(first));
            _ = outer.Args.PushBack(NewCallArg.CreateForPrimitive(noReturn));
            _ = outer.Args.PushBack(NewCallArg.CreateForPrimitive(later));
            var statement = compiler.gtNewStmt(outer);
            var block = new BasicBlock(null, null);
            compiler.fgInsertStmtAtEnd(block, statement);

            Assert.That(compiler.gtRemoveTreesAfterNoReturnCall(block, statement), Is.True);
            Statement[] statements = [.. block.Statements];
            Assert.That(statements.Length, Is.EqualTo(2));
            Assert.That(statements[0].RootNode, Is.SameAs(first));
            Assert.That(statements[1], Is.SameAs(statement));
            Assert.That(statement.RootNode, Is.SameAs(noReturn));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void NoReturnRepairPreservesAnAlreadyTopLevelCall(bool isNoReturn)
    {
        WithCompiler(compiler => {
            var call = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
            call.IsNoReturn = isNoReturn;
            var statement = compiler.gtNewStmt(call);
            var block = new BasicBlock(null, null);
            compiler.fgInsertStmtAtEnd(block, statement);

            Assert.That(compiler.gtRemoveTreesAfterNoReturnCall(block, statement), Is.EqualTo(isNoReturn));
            Assert.That(statement.RootNode, Is.SameAs(call));
            Assert.That(block.FirstStmt, Is.SameAs(statement));
            Assert.That(statement.PrevStmt, Is.SameAs(statement));
            Assert.That(statement.NextStmt, Is.Null);
        });
    }

    [Test]
    public static void LogicalOccurrenceSequencingKeepsCallDefinitionsAfterArgumentReads()
    {
        FlowGraphCleanupTests.WithCompiler(NodeThreading.AllLocals, compiler => {
            compiler.lvaTable[0].Type = TYP_STRUCT;
            compiler.lvaTable[0].Layout = new ClassLayout(8);
            compiler.lvaTable[1].Type = TYP_LONG;
        if (TestConfiguration.IsDebug)
        {
            compiler.SetLocalDebugFlag(0, LocalDebugFlags.DefinedViaAddress, true);
        }
            GenTree address = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 4);
            address.Flags |= GTF_VAR_DEF;
            var read = compiler.gtNewLclvNode(TYP_LONG, 1);
            var call = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
            call._callMoreFlags |= GenTreeCallFlags.GTF_CALL_M_RETBUFFARG_LCLOPT;
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(address).WithWellKnownArg(WellKnownArg.RetBuffer));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(read));
            var statement = compiler.gtNewStmt(call);
            var sequencer = new LocalSequencer(compiler);

            sequencer.Sequence(statement);

            GenTree[] expected = [read, address];
            Assert.That(statement.LocalsTreeList, Is.EqualTo(expected));
            Assert.That(statement.TreeListBegin, Is.SameAs(read));
            Assert.That(statement.TreeListEnd, Is.SameAs(address));
            Assert.That(read.Prev, Is.Null);
            Assert.That(read.Next, Is.SameAs(address));
            Assert.That(address.Prev, Is.SameAs(read));
            Assert.That(address.Next, Is.Null);
            Assert.That(new LocalOccurrence(address.AsLclVarCommon()).Flags & GTF_VAR_DEF, Is.Not.Zero);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void UnreadAddressStoresKeepTheirOwningDataSlotsAcrossResequencing(bool fieldStore)
    {
        FlowGraphCleanupTests.WithCompiler(NodeThreading.AllLocals, compiler => {
            compiler.lvaTable[0].Type = TYP_BYREF;
            compiler.lvaTable[1].Type = TYP_BYREF;
            var firstAddress = compiler.gtNewLclAddrNode(TYP_BYREF, 2, 0);
            var secondAddress = compiler.gtNewLclAddrNode(TYP_BYREF, 2, 0);
            GenTree first = fieldStore
                ? compiler.gtNewStoreLclFldNode(TYP_BYREF, 0, 0, firstAddress)
                : compiler.gtNewStoreLclVarNode(0, firstAddress);
            var second = compiler.gtNewStoreLclVarNode(1, secondAddress);
            var root = compiler.gtNewCommaNode(TYP_VOID, first, second);
            var block = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            compiler.fgFirstBB = compiler.fgLastBB = block;
            var statement = AppendLogicalOccurrenceStatement(compiler, block, root);
            var assertions = CreateLogicalOccurrenceAssertions(compiler);
            assertions.Record(0, 2, 0);
            assertions.Record(1, 2, 0);
            assertions.OnExposed(2);

            Assert.That(ExposeUnpropagatedLocals(compiler, true, assertions), Is.True);

            Assert.That(statement.RootNode, Is.SameAs(root));
            Assert.That(root.AsOp().Op1, Is.SameAs(first));
            Assert.That(root.AsOp().Op2, Is.SameAs(second));
            Assert.That(first.Data.IsIntegralConst(0), Is.True);
            Assert.That(second.Data.IsIntegralConst(0), Is.True);
            Assert.That((first.Data.Type, second.Data.Type), Is.EqualTo((TYP_BYREF, TYP_BYREF)));
            GenTree[] expected = [first, second];
            Assert.That(statement.LocalsTreeList, Is.EqualTo(expected));
            Assert.That(statement.TreeListBegin, Is.SameAs(first));
            Assert.That(statement.TreeListEnd, Is.SameAs(second));
            Assert.That(first.Prev, Is.Null);
            Assert.That(first.Next, Is.SameAs(second));
            Assert.That(second.Prev, Is.SameAs(first));
            Assert.That(second.Next, Is.Null);
            Assert.That(compiler.lvaTable[2].IsAddressExposed, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void LocalAddressOccurrencesKeepDestinationsReadEvenWhenFlaggedAsDefinitions(bool definition)
    {
        FlowGraphCleanupTests.WithCompiler(NodeThreading.AllLocals, compiler => {
            compiler.lvaTable[0].Type = TYP_BYREF;
            var sourceAddress = compiler.gtNewLclAddrNode(TYP_BYREF, 2, 0);
            var store = compiler.gtNewStoreLclVarNode(0, sourceAddress);
            var address = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 0);
            var call = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
            var argument = NewCallArg.CreateForPrimitive(address);
            if (definition)
            {
            if (TestConfiguration.IsDebug)
            {
                compiler.SetLocalDebugFlag(0, LocalDebugFlags.DefinedViaAddress, true);
            }
                address.Flags |= GTF_VAR_DEF;
                call._callMoreFlags |= GenTreeCallFlags.GTF_CALL_M_RETBUFFARG_LCLOPT;
                argument = argument.WithWellKnownArg(WellKnownArg.RetBuffer);
            }
            _ = call.Args.PushBack(argument);
            var block = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            compiler.fgFirstBB = compiler.fgLastBB = block;
            var storeStatement = AppendLogicalOccurrenceStatement(compiler, block, store);
            _ = AppendLogicalOccurrenceStatement(compiler, block, call);
            var assertions = CreateLogicalOccurrenceAssertions(compiler);
            assertions.Record(0, 2, 0);
            assertions.OnExposed(2);

            Assert.That(ExposeUnpropagatedLocals(compiler, true, assertions), Is.False);

            Assert.That(store.Data, Is.SameAs(sourceAddress));
            GenTree[] expected = [sourceAddress, store];
            Assert.That(storeStatement.LocalsTreeList, Is.EqualTo(expected));
            Assert.That(compiler.lvaTable[2].IsAddressExposed, Is.True);
        });
    }

    [Test]
    public static void ExposureRescanMapsRemainingFieldAddressesToTheirPromotedParent()
    {
        FlowGraphCleanupTests.WithCompiler(NodeThreading.AllLocals, compiler => {
            compiler.lvaTable[0].Type = TYP_BYREF;
            compiler.lvaTable[1].lvIsStructField = true;
            compiler.lvaTable[1].lvParentLcl = 2;
            compiler.lvaTable[2].Type = TYP_STRUCT;
            compiler.lvaTable[2].Layout = new ClassLayout(8);
            compiler.lvaTable[2].lvPromoted = true;
            compiler.lvaTable[2].lvFieldLclStart = 1;
            compiler.lvaTable[2].lvFieldCnt = 1;
            var store = compiler.gtNewStoreLclVarNode(0, compiler.gtNewLclAddrNode(TYP_BYREF, 1, 0));
            var remainingAddress = compiler.gtNewLclAddrNode(TYP_BYREF, 1, 0);
            var block = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            compiler.fgFirstBB = compiler.fgLastBB = block;
            _ = AppendLogicalOccurrenceStatement(compiler, block, store);
            var remaining = AppendLogicalOccurrenceStatement(compiler, block,
                compiler.gtNewUnaryNode(GT_KEEPALIVE, TYP_VOID, remainingAddress));
            var assertions = CreateLogicalOccurrenceAssertions(compiler);
            assertions.Record(0, 1, 0);
            assertions.OnExposed(2);

            Assert.That(ExposeUnpropagatedLocals(compiler, true, assertions), Is.True);

            Assert.That(store.Data.IsIntegralConst(0), Is.True);
            Assert.That(remaining.TreeListBegin, Is.SameAs(remainingAddress));
            Assert.That(compiler.lvaTable[2].IsAddressExposed, Is.True);
            Assert.That(compiler.lvaTable[1].IsAddressExposed, Is.True);
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static void UnknownParentDefinitionsKeepPromotedFieldsPinned(bool unknownDefinition, bool addressDefinition)
    {
        FlowGraphCleanupTests.WithCompiler(NodeThreading.AllLocals, compiler => {
            compiler.lvaTable[0].Type = TYP_STRUCT;
            compiler.lvaTable[0].Layout = new ClassLayout(TARGET_POINTER_SIZE);
            compiler.lvaTable[0].lvPromoted = true;
            compiler.lvaTable[0].lvFieldLclStart = 1;
            compiler.lvaTable[0].lvFieldCnt = 1;
            compiler.lvaTable[1].Type = TYP_BYREF;
            compiler.lvaTable[1].lvPinned = true;
            compiler.lvaTable[1].lvIsStructField = true;
            compiler.lvaTable[1].lvParentLcl = 0;
            var block = BasicBlock.New(compiler, BBKinds.BBJ_RETURN);
            compiler.fgFirstBB = compiler.fgLastBB = block;
            _ = AppendLogicalOccurrenceStatement(compiler, block,
                compiler.gtNewStoreLclVarNode(1, compiler.gtNewIconNode(TYP_BYREF, 0)));
            if (unknownDefinition)
            {
                GenTree definition;
                if (addressDefinition)
                {
                if (TestConfiguration.IsDebug)
                {
                    compiler.SetLocalDebugFlag(0, LocalDebugFlags.DefinedViaAddress, true);
                }
                    var address = compiler.gtNewLclAddrNode(TYP_BYREF, 0, 0);
                    address.Flags |= GTF_VAR_DEF;
                    var call = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_USER_FUNC, null);
                    call._callMoreFlags |= GenTreeCallFlags.GTF_CALL_M_RETBUFFARG_LCLOPT;
                    _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(address)
                        .WithWellKnownArg(WellKnownArg.RetBuffer));
                    definition = call;
                }
                else
                {
                    definition = compiler.gtNewStoreLclFldNode(TYP_BYREF, 0, 0,
                        compiler.gtNewIconNode(TYP_BYREF, 0));
                }
                _ = AppendLogicalOccurrenceStatement(compiler, block, definition);
            }

            Assert.That(UnpinNonMovableLocals(compiler), Is.EqualTo(PhaseStatus.MODIFIED_NOTHING));

            Assert.That(compiler.lvaTable[1].lvPinned, Is.EqualTo(unknownDefinition));
        });
    }

    private static Statement AppendLogicalOccurrenceStatement(Compiler compiler, BasicBlock block, GenTree root)
    {
        var statement = compiler.gtNewStmt(root);
        compiler.fgInsertStmtAtEnd(block, statement);
        compiler.fgSequenceLocals(statement);

        return statement;
    }

    private static LocalEqualsLocalAddrAssertions CreateLogicalOccurrenceAssertions(Compiler compiler)
    {
        var dfs = compiler._dfsTree = compiler.fgComputeDfs();
        var loops = FlowGraphNaturalLoops.Find(dfs);

        return new LocalEqualsLocalAddrAssertions(compiler, new LoopDefinitions(loops));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "fgExposeUnpropagatedLocals")]
    private static extern bool ExposeUnpropagatedLocals(
        Compiler compiler, bool propagatedAny, LocalEqualsLocalAddrAssertions assertions);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "fgUnpinNonMovableLocals")]
    private static extern PhaseStatus UnpinNonMovableLocals(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fgBigOffsetMorphingTemps")]
    private static extern ref InlineArrayTypCount<int> BigOffsetMorphingTemps(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_classLayoutTable")]
    private static extern ref ClassLayoutTable? LayoutTable(Compiler compiler);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsInstanceField(ICorJitInfo* jitInfo, CORINFO_FIELD_STRUCT_* field) => 0;

    private static void WithInstanceFieldCompiler(Action<Compiler> action)
    {
        WithCompiler(compiler => {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.isFieldStatic = &IsInstanceField;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;
            action(compiler);
        });
    }

    private static void WithCompiler(Action<Compiler> action, bool minOpts = false)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(minOpts);
        compiler.lvaTable = new LclVarDsc[3];
        compiler.lvaCount = 3;
        compiler.lvaRefCountState = RCS_EARLY;
        compiler.info.compRetBuffArg = BAD_VAR_NUM;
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
