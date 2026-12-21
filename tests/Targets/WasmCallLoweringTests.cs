// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using RyuJitSharp.UnitTests;
using static RyuJitSharp.Globals;
using static RyuJitSharp.InfoAccessType;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.gtCallTypes;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.Target.UnitTests;

[NonParallelizable]
internal static unsafe class WasmCallLoweringTests
{
    [Test]
    public static void Wasm64SwitchSaturatesNativeIndexBeforeBranchTable()
    {
        Assume.That(Configuration.TARGET_WASM64);

        WithLowering((compiler, lowering, block) => {
            var first = new FlowEdge(block, new BasicBlock(null, null), null);
            var second = new FlowEdge(block, new BasicBlock(null, null), null);
            var descriptor = new BBswtDesc([first, second], [0, 1], hasDefault: true);
            descriptor.Cases[0] = first;
            descriptor.Cases[1] = second;
            block.SwitchTargets = descriptor;

            var index = compiler.gtNewLclvNode(TYP_LONG, 0);
            var node = new GenTreeUnOp(GT_SWITCH, TYP_VOID, index);
            block.InsertAtEnd(index);
            block.InsertAtEnd(node);

            _ = LowerSwitch(lowering, node);

            var narrow = node.Op1.AsCast();
            Assert.That(narrow.Type, Is.EqualTo(TYP_INT));
            Assert.That(narrow.CastType, Is.EqualTo(TYP_UINT));
            var widen = narrow.Op1.AsCast();
            Assert.That(widen.Type, Is.EqualTo(TYP_DOUBLE));
            Assert.That(widen.IsUnsigned, Is.True);
            Assert.That(widen.Op1, Is.SameAs(index));
        });
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerSwitch")]
    private static extern GenTree? LowerSwitch(Lowering lowering, GenTree node);

    [Test]
    public static void Wasm64UnsignedDivisionExtendsTheComparisonResult()
    {
        Assume.That(Configuration.TARGET_WASM64);

        WithLowering((compiler, lowering, block) => {
            var dividend = compiler.gtNewLclvNode(TYP_LONG, 0);
            var divisor = compiler.gtNewIconNode(TYP_LONG, -3);
            var division = new GenTreeOp(GT_UDIV, TYP_LONG, dividend, divisor);
            var use = new GenTreeUnOp(GT_NEG, TYP_LONG, division);
            block.InsertAtEnd(dividend);
            block.InsertAtEnd(divisor);
            block.InsertAtEnd(division);
            block.InsertAtEnd(use);

            _ = LowerUnsignedDivOrMod(lowering, division);

            Assert.That(division.Oper, Is.EqualTo(GT_GE));
            Assert.That(division.Type, Is.EqualTo(TYP_INT));
            Assert.That(division.IsUnsigned, Is.True);
            var cast = use.Op1.AsCast();
            Assert.That(cast.Type, Is.EqualTo(TYP_LONG));
            Assert.That(cast.IsUnsigned, Is.True);
            Assert.That(cast.Op1, Is.SameAs(division));
        });
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerUnsignedDivOrMod")]
    private static extern GenTree? LowerUnsignedDivOrMod(Lowering lowering, GenTreeOp node);

    private static nint s_observedMethodHandle;

    [Test]
    public static void ReadyToRunVirtualFunctionPointerLookupIsReportedAfterLowering()
    {
        WithLowering((compiler, lowering, block) => {
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);

            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.recordWasmVirtualFunctionPointerLookup = &RecordVirtualFunctionPointerLookup;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;

            var methodHandle = compiler.gtNewIconEmbHndNode(
                (void*)0x1234, null, GTF_ICON_METHOD_HDL, (void*)0x1234);
            var call = compiler.gtNewCallNode(TYP_I_IMPL, CT_HELPER,
                Compiler.eeFindHelper(CorInfoHelpFunc.CORINFO_HELP_VIRTUAL_FUNC_PTR));
            var methodArg = call.Args.PushBack(NewCallArg.CreateForPrimitive(methodHandle)
                .WithWellKnownArg(WellKnownArg.RuntimeMethodHandle));
            methodArg.AbiInfo = AbiPassingInformation.FromSegmentByValue(compiler,
                AbiPassingSegment.InRegister(regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt),
                    0, TARGET_POINTER_SIZE));
            block.InsertAtEnd(methodHandle);
            block.InsertAtEnd(call);
            s_observedMethodHandle = 0;

            Assert.That(compiler.IsReadyToRun, Is.True);
            Assert.That(LowerCall(lowering, call), Is.Null);
            Assert.That(s_observedMethodHandle, Is.EqualTo((nint)0x1234));
        });
    }

    [Test]
    public static void SelectMovesInvariantConditionAfterValueOperands()
    {
        WithLowering((compiler, lowering, block) => {
            var condition = compiler.gtNewIconNode(TYP_INT, 1);
            var trueValue = compiler.gtNewLclvNode(TYP_INT, 0);
            var falseValue = compiler.gtNewLclvNode(TYP_INT, 0);
            var select = new GenTreeConditional(GT_SELECT, TYP_INT, condition, trueValue, falseValue);
            block.InsertAtEnd(condition);
            block.InsertAtEnd(trueValue);
            block.InsertAtEnd(falseValue);
            block.InsertAtEnd(select);

            _ = LowerSelect(lowering, select);

            Assert.That(select.Oper, Is.EqualTo(GT_WASM_SELECT));
            Assert.That(new List<GenTree>(block),
                Is.EqualTo(new GenTree[] { trueValue, falseValue, condition, select }));
        });
    }

    [TestCase(IAT_VALUE, true)]
    [TestCase(IAT_VALUE, false)]
    [TestCase(IAT_PVALUE, true)]
    [TestCase(IAT_PVALUE, false)]
    public static void PortableEntryPointArgumentDistinguishesDirectSymbolsFromCells(
        InfoAccessType accessType, bool readyToRun)
    {
        WithLowering((compiler, lowering, block) => {
            if (readyToRun)
            {
                compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);
            }

            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_PORTABLE_ENTRY_POINTS);
            var value = compiler.gtNewIconNode(TYP_INT, 42);
            var call = new GenTreeCall(TYP_VOID)
            {
                _callType = CT_USER_FUNC,
                _callMethHnd = (CORINFO_METHOD_STRUCT_*)0x5678,
                _entryPoint = new CORINFO_CONST_LOOKUP { accessType = accessType, addr = (void*)0x1234 },
            };
            var userArg = call.Args.PushBack(NewCallArg.CreateForPrimitive(value));
            userArg.AbiInfo = AbiPassingInformation.FromSegmentByValue(compiler,
                AbiPassingSegment.InRegister(regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt), 0, TARGET_POINTER_SIZE));
            block.InsertAtEnd(value);
            block.InsertAtEnd(call);

            Assert.That(LowerCall(lowering, call), Is.Null);

            var direct = readyToRun && (accessType is IAT_VALUE);
            Assert.That((nint)call._directCallAddress, Is.EqualTo(direct ? (nint)0x1234 : 0));
            Assert.That(call.Args.CountArgs(), Is.EqualTo(2));
            Assert.That(call.Args.GetArgByIndex(0), Is.SameAs(userArg));
            var pepArg = call.Args.GetArgByIndex(1) ??
                throw new AssertionException("The final portable entrypoint argument is missing.");
            Assert.That(pepArg.WellKnownArg, Is.EqualTo(WellKnownArg.WasmPortableEntryPoint));
            Assert.That(pepArg.EarlyNode, Is.Null);
            Assert.That(call.Args.LateArgs.Last(), Is.SameAs(pepArg));
            Assert.That(pepArg.AbiInfo.NumSegments, Is.EqualTo(1));
            var register = regNumberExtensions.MakeWasmReg(1, WasmValueTypes.NativeInt);
            Assert.That(pepArg.AbiInfo.Segments[0].Register, Is.EqualTo(register));
            Assert.That(pepArg.AbiInfo.Segments[0].Size, Is.EqualTo(TARGET_POINTER_SIZE));
            var pepValue = pepArg.Node;

            if (direct)
            {
                Assert.That(call._controlExpr, Is.Null);
                Assert.That(pepValue.IsIconHandle(GTF_ICON_WASM_FRAME_IDENTITY), Is.True);
                Assert.That(pepValue.AsIntConCommon().IntegralValue, Is.EqualTo((long)0x5678));
                Assert.That(pepValue.Type, Is.EqualTo(TYP_I_IMPL));
                Assert.That(compiler.lvaCount, Is.EqualTo(1));
            }
            else
            {
                var control = call._controlExpr ??
                    throw new AssertionException("An indirect PEP call requires a control expression.");
                Assert.That(control.Oper, Is.EqualTo(GT_IND));
                Assert.That(pepValue.Oper, Is.EqualTo(GT_LCL_VAR));
                Assert.That(control.AsIndir().Addr.AsLclVar().LclNum, Is.EqualTo(pepValue.AsLclVar().LclNum));
                Assert.That(control.Flags & GenTreeFlags.GTF_IND_NONFAULTING, Is.Not.EqualTo(GenTreeFlags.GTF_EMPTY));
            }

            Assert.That(block.LastNode, Is.SameAs(call));
        });
    }

    [Test]
    public static void NullCheckThisArgumentIsMarkedMultiplyUsedAfterLowering()
    {
        WithLowering((compiler, lowering, block) => {
            var value = compiler.gtNewNull();
            var call = new GenTreeCall(TYP_VOID);
            call.Flags |= GenTreeFlags.GTF_CALL_NULLCHECK;
            var thisArg = call.Args.PushBack(
                NewCallArg.CreateForPrimitive(value).WithWellKnownArg(WellKnownArg.ThisPointer));
            var register = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt);
            thisArg.AbiInfo = AbiPassingInformation.FromSegmentByValue(
                compiler, AbiPassingSegment.InRegister(register, 0, TARGET_POINTER_SIZE));
            block.InsertAtEnd(value);
            block.InsertAtEnd(call);

            LowerArgsForCall(lowering, call);

            Assert.That(thisArg.Node._lirFlags & LIR.Flags.MultiplyUsed, Is.EqualTo(LIR.Flags.MultiplyUsed));
        });
    }

    [Test]
    public static void VirtualVtableCallCanMaterializeAnUnwrappedThisArgument()
    {
        WithLowering((compiler, lowering, block) => {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getMethodVTableOffset = &GetMethodVTableOffset;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &jitInfo;

            var receiverBase = compiler.gtNewLclvNode(TYP_I_IMPL, 0);
            var receiverOffset = compiler.gtNewIconNode(TYP_I_IMPL, 8);
            var receiver = compiler.gtNewBinaryNode(GT_ADD, TYP_I_IMPL, receiverBase, receiverOffset);
            var call = new GenTreeCall(TYP_VOID)
            {
                _callType = CT_USER_FUNC,
                _callMethHnd = (CORINFO_METHOD_STRUCT_*)0x1234,
            };
            var thisArg = call.Args.PushBack(
                NewCallArg.CreateForPrimitive(receiver).WithWellKnownArg(WellKnownArg.ThisPointer));
            block.InsertAtEnd(receiverBase);
            block.InsertAtEnd(receiverOffset);
            block.InsertAtEnd(receiver);
            block.InsertAtEnd(call);

            var target = LowerVirtualVtableCall(lowering, call);

            Assert.That(target.Oper, Is.EqualTo(GT_IND));
            Assert.That(thisArg.Node.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That(thisArg.Node.AsLclVar().LclNum, Is.Not.Zero);
        });
    }

    [TestCase(GT_EQ, false, true)]
    [TestCase(GT_EQ, true, true)]
    [TestCase(GT_NE, false, true)]
    [TestCase(GT_NE, true, true)]
    [TestCase(GT_LT, false, false)]
    public static void CompareContainmentContainsOnlyEqualityZeroOperands(
        genTreeOps oper, bool zeroOnFirst, bool expectedContained)
    {
        WithLowering((compiler, lowering, block) =>
        {
            var value = compiler.gtNewIconNode(TYP_INT, 5);
            var zero = compiler.gtNewIconNode(TYP_INT, 0);
            var compare = compiler.gtNewBinaryNode(oper, TYP_INT,
                zeroOnFirst ? zero : value, zeroOnFirst ? value : zero).AsOp();
            block.InsertAtEnd(compare.Op1);
            block.InsertAtEnd(compare.Op2);
            block.InsertAtEnd(compare);

            ContainCheckCompare(lowering, compare);

            Assert.That(zero.IsContained, Is.EqualTo(expectedContained));
            Assert.That(value.IsContained, Is.False);
            Assert.That(block.LastNode, Is.SameAs(compare));
        });
    }

    [TestCase(3, TYP_INT)]
    [TestCase(5, TYP_LONG)]
    [TestCase(6, TYP_LONG)]
    [TestCase(7, TYP_LONG)]
    public static void StructCallSpillsAtOffsetZeroWithoutAMultiRegisterReturnDescriptor(int size, var_types type)
    {
        WithLowering((compiler, lowering, block) => {
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.isIntrinsicType = &IsIntrinsicType;
            vtable.Base.Base.getClassAlignmentRequirement =
                (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, bool, int>)
                (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, byte, int>)&GetAlignment;
            ICorJitInfo ee = new() { lpVtbl = &vtable };
            compiler.info.compCompHnd = &ee;
            var layout = new ClassLayout((CORINFO_CLASS_STRUCT_*)0x1234, true, checked((uint)size),
                TYP_STRUCT, "Return", "Return");
            var layouts = new ClassLayoutTable();
            _ = layouts.AddObjLayout(compiler, layout);
            LayoutTable(compiler) = layouts;
            var call = new GenTreeCall(type)
            {
                _callType = CT_USER_FUNC,
                _returnType = TYP_STRUCT,
                RetClsHnd = layout.ClassHandle,
            };
            block.InsertAtEnd(call);

            var result = SpillStructCallResult(lowering, call);

            var spill = call.Next?.AsLclFld() ??
                throw new AssertionException("The struct result was not spilled after the call.");
            Assert.That(spill.Oper, Is.EqualTo(GT_STORE_LCL_FLD));
            Assert.That(spill.Type, Is.EqualTo(type));
            Assert.That(spill.LclOffs, Is.Zero);
            Assert.That(spill.Data, Is.SameAs(call));
            Assert.That(spill.Next, Is.SameAs(result));
            Assert.That(result.Type, Is.EqualTo(TYP_STRUCT));
            Assert.That(result.LclNum, Is.EqualTo(spill.LclNum));
            Assert.That(compiler.lvaGetDesc(result.LclNum).Layout, Is.SameAs(layout));
            Assert.That(compiler.lvaGetDesc(result.LclNum).lvDoNotEnregister, Is.True);
            Assert.That(block.LastNode, Is.SameAs(result));
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsIntrinsicType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* handle) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void RecordVirtualFunctionPointerLookup(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* method)
    {
        s_observedMethodHandle = (nint)method;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetAlignment(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* handle, byte doubleAlign) => 4;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetMethodVTableOffset(
        ICorJitInfo* self,
        CORINFO_METHOD_STRUCT_* method,
        int* offsetOfIndirection,
        int* offsetAfterIndirection,
        bool* isRelative)
    {
        *offsetOfIndirection = CORINFO_VIRTUALCALL_NO_CHUNK;
        *offsetAfterIndirection = 8;
        *isRelative = false;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SpillStructCallResult")]
    private static extern GenTreeLclVar SpillStructCallResult(Lowering lowering, GenTreeCall call);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_classLayoutTable")]
    private static extern ref ClassLayoutTable? LayoutTable(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerCall")]
    private static extern GenTree? LowerCall(Lowering lowering, GenTree node);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerSelect")]
    private static extern GenTree? LowerSelect(Lowering lowering, GenTreeConditional select);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerArgsForCall")]
    private static extern void LowerArgsForCall(Lowering lowering, GenTreeCall call);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LowerVirtualVtableCall")]
    private static extern GenTree LowerVirtualVtableCall(Lowering lowering, GenTreeCall call);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ContainCheckCompare")]
    private static extern void ContainCheckCompare(Lowering lowering, GenTreeOp comparison);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_block")]
    private static extern ref BasicBlock? LoweringBlock(Lowering lowering);

    private static void WithLowering(Action<Compiler, Lowering, BasicBlock> action)
    {
        Assume.That(Configuration.TARGET_WASM);

        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        compiler.eeInfoInitialized = true;
        compiler.eeInfo.targetAbi = CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI;
        compiler.info.compRetBuffArg = BAD_VAR_NUM;
        compiler.lvaTable = [new LclVarDsc { Type = TYP_I_IMPL }];
        compiler.lvaCount = 1;
        compiler.fgNodeThreading = NodeThreading.LIR;
        JitTls.Compiler = compiler;

        try
        {
            compiler.codeGen = new CodeGen(compiler);
            var block = new BasicBlock(null, null);
            block.MakeLir(null, null);
            var lowering = new Lowering(compiler, new LinearScan(compiler));
            LoweringBlock(lowering) = block;
            action(compiler, lowering, block);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }
}
