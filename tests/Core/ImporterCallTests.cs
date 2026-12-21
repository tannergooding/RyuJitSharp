// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class ImporterCallTests
{
    [Test]
    public static void FastClassQueriesUseDedicatedCallbacks()
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.isByRefLike = &IsByRefLike;
        vtable.Base.Base.isSharedInst = &IsSharedInst;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.info.compCompHnd = &jitInfo;

        Assert.Multiple(() => {
            Assert.That(compiler.eeIsByRefLike((CORINFO_CLASS_STRUCT_*)0x10), Is.True);
            Assert.That(compiler.eeIsByRefLike((CORINFO_CLASS_STRUCT_*)0x20), Is.False);
            Assert.That(compiler.eeIsSharedInst((CORINFO_CLASS_STRUCT_*)0x20), Is.True);
            Assert.That(compiler.eeIsSharedInst((CORINFO_CLASS_STRUCT_*)0x10), Is.False);
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsByRefLike(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* cls)
        => (byte)(cls == (CORINFO_CLASS_STRUCT_*)0x10 ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsSharedInst(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* cls)
        => (byte)(cls == (CORINFO_CLASS_STRUCT_*)0x20 ? 1 : 0);

    [Test]
    public static void VirtualMethodPointerEmbedsMethodBeforeParentAndKeepsHelperArgumentOrder()
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.embedGenericHandle =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, bool, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, byte, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&EmbedVirtualMethodHandle;
        var state = new VirtualMethodLookup { Interface = new ICorJitInfo { lpVtbl = &vtable } };
        using var tls = TestConfiguration.CreateJitTls(&state.Interface);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.info.compCompHnd = &state.Interface;
        compiler.info.compMethodHnd = (CORINFO_METHOD_STRUCT_*)0x6000;
        JitTls.Compiler = compiler;
        try
        {
            var token = new CORINFO_RESOLVED_TOKEN { token = 0x06000001 };
            var instance = compiler.gtNewZeroConNode(var_types.TYP_REF);
            instance.Flags |= GenTreeFlags.GTF_ORDER_SIDEEFF;
            var result = compiler.getVirtMethodPointerTree(instance, token).AsCall();
            Assert.That(state.Order, Is.EqualTo(12));
            Assert.That(state.ContextMatched, Is.EqualTo(2));
            Assert.That(result.IsHelperCall(CorInfoHelpFunc.CORINFO_HELP_VIRTUAL_FUNC_PTR), Is.True);
            Assert.That(result.Type, Is.EqualTo(Globals.TYP_I_IMPL));
            Assert.That(result.Flags & GenTreeFlags.GTF_ORDER_SIDEEFF, Is.EqualTo(GenTreeFlags.GTF_ORDER_SIDEEFF));
            Assert.That(result.Args.CountArgs(), Is.EqualTo(3));
            var thisArg = result.Args.GetArgByIndex(0) ?? throw new InvalidOperationException();
            var typeArg = result.Args.GetArgByIndex(1) ?? throw new InvalidOperationException();
            var methodArg = result.Args.GetArgByIndex(2) ?? throw new InvalidOperationException();
            Assert.That(thisArg.Node, Is.SameAs(instance));
            Assert.That(typeArg.Node.AsIntCon().IconValue, Is.EqualTo((nint)0x5000));
            Assert.That(methodArg.Node.AsIntCon().IconValue, Is.EqualTo((nint)0x4000));
            Assert.That(methodArg.WellKnownArg, Is.EqualTo(WellKnownArg.RuntimeMethodHandle));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    private struct VirtualMethodLookup
    {
        public ICorJitInfo Interface;
        public int Order;
        public int ContextMatched;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void EmbedVirtualMethodHandle(ICorJitInfo* info, CORINFO_RESOLVED_TOKEN* token, byte parent, CORINFO_METHOD_STRUCT_* context, CORINFO_GENERICHANDLE_RESULT* result)
    {
        var state = (VirtualMethodLookup*)info;
        state->Order = (state->Order * 10) + parent + 1;
        state->ContextMatched += (context == (CORINFO_METHOD_STRUCT_*)0x6000) && (token->token == 0x06000001) ? 1 : 0;
        *result = default;
        result->lookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
        result->lookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)(parent == 0 ? 0x4000 : 0x5000);
        result->compileTimeHandle = result->lookup.constLookup.handle;
    }

    [TestCase(CorInfoType.CORINFO_TYPE_INT)]
    [TestCase(CorInfoType.CORINFO_TYPE_LONG)]
    public static void NegativeLog2LeavesItsArgumentForTheManagedFallback(CorInfoType type)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getArgType = &GetPrimitiveArgumentType;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo, compMaxStack = 1 };
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.stackState.esStack = new StackEntry[1];
        JitTls.Compiler = compiler;

        try
        {
            GenTree value = type == CorInfoType.CORINFO_TYPE_LONG
                ? compiler.gtNewLconNode(-1)
                : compiler.gtNewIconNode(var_types.TYP_INT, -1);
            compiler.impPushOnStack(value, new typeInfo(value.Type));
            var signature = new CORINFO_SIG_INFO { numArgs = 1, retType = type };
            var result = compiler.impPrimitiveNamedIntrinsic(NamedIntrinsic.NI_PRIMITIVE_Log2, null, null, signature, default);
            Assert.Multiple(() => {
                Assert.That(result, Is.Null);
                Assert.That(compiler.impStackHeight, Is.EqualTo(1));
                Assert.That(compiler.impStackTop().val, Is.SameAs(value));
            });
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(CorInfoType.CORINFO_TYPE_BYTE, var_types.TYP_BYTE)]
    [TestCase(CorInfoType.CORINFO_TYPE_UBYTE, var_types.TYP_UBYTE)]
    public static void SmallUnmanagedLoongArchArgumentsAreExtendedToInt32(
        CorInfoType signatureType, var_types expectedCastType)
    {
        Assume.That(Configuration.TARGET_LOONGARCH64, "This test requires the LoongArch64 target.");

        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getArgType = &GetPrimitiveArgumentType;
        vtable.Base.Base.getArgNext = &GetNextArgument;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo, compMaxStack = 1 };
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.stackState.esStack = new StackEntry[1];
        JitTls.Compiler = compiler;

        try
        {
            var argument = compiler.gtNewIconNode(var_types.TYP_INT, 1);
            compiler.impPushOnStack(argument, new typeInfo(var_types.TYP_INT));
            var signature = new CORINFO_SIG_INFO { numArgs = 1, retType = signatureType };
            var call = compiler.gtNewCallNode(var_types.TYP_VOID, gtCallTypes.CT_INDIRECT, null);
            call.Flags |= GenTreeFlags.GTF_CALL_UNMANAGED;

            PopCallArguments(compiler, signature, call);

            var widenedArgument = call.Args.GetArgByIndex(0)?.Node
                ?? throw new InvalidOperationException("The unmanaged call argument was not imported.");
            Assert.That(widenedArgument.Oper, Is.EqualTo(genTreeOps.GT_CAST));
            Assert.That(widenedArgument.Type, Is.EqualTo(var_types.TYP_INT));
            Assert.That(widenedArgument.AsCast().CastType, Is.EqualTo(expectedCastType));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCaseSource(nameof(SignedLog2FallbackTypes))]
    public static void SignedLog2FallbackTracksUnknownExceptions(CorInfoType type)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getArgType = &GetPrimitiveArgumentType;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        var inputType = type is CorInfoType.CORINFO_TYPE_LONG ? var_types.TYP_LONG : var_types.TYP_INT;
        compiler.lvaTable = new LclVarDsc[4];
        compiler.lvaCount = 1;
        compiler.lvaTable[0].Type = inputType;
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo, compMaxStack = 1 };
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.stackState.esStack = new StackEntry[1];
        JitTls.Compiler = compiler;

        try
        {
            compiler.impBeginTreeList();
            var value = compiler.gtNewLclvNode(inputType, 0);
            compiler.impPushOnStack(value, new typeInfo(inputType));
            var signature = new CORINFO_SIG_INFO { numArgs = 1, retType = type };
            var result = compiler.impPrimitiveNamedIntrinsic(NamedIntrinsic.NI_PRIMITIVE_Log2, null, null, signature, default);

            if (Configuration.TARGET_WASM || !Configuration.FEATURE_HW_INTRINSICS)
            {
                Assert.That(result, Is.Null);
                return;
            }

            Assert.That(result, Is.Not.Null);

            var statement = ImporterStatements(compiler);
            while ((statement is not null) &&
                (!statement.RootNode.Oper.IsLocalStore ||
                    (statement.RootNode.AsLclVarCommon().Data.Oper is not genTreeOps.GT_QMARK)))
            {
                statement = statement.NextStmt;
            }

            var qmarkStore = statement ?? throw new InvalidOperationException("Missing signed Log2 qmark store.");
            var fallback = qmarkStore.RootNode.AsLclVarCommon().Data.AsQmark().ThenNode.AsIntrinsic();
            Assert.That(fallback.IntrinsicName, Is.EqualTo(NamedIntrinsic.NI_PRIMITIVE_Log2));
            Assert.That(fallback.Flags & GenTreeFlags.GTF_EXCEPT, Is.EqualTo(GenTreeFlags.GTF_EXCEPT));
            Assert.That(fallback.Exceptions(compiler), Is.EqualTo(ExceptionSetFlags.UnknownException));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    private static IEnumerable<TestCaseData> SignedLog2FallbackTypes()
    {
        yield return new TestCaseData(CorInfoType.CORINFO_TYPE_INT);

        if (Configuration.TARGET_64BIT)
        {
            yield return new TestCaseData(CorInfoType.CORINFO_TYPE_LONG);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "impStmtList")]
    private static extern ref Statement? ImporterStatements(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "impPopCallArgs")]
    private static extern void PopCallArguments(Compiler compiler, in CORINFO_SIG_INFO sigInfo, GenTreeCall call);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoTypeWithMod GetPrimitiveArgumentType(ICorJitInfo* self, CORINFO_SIG_INFO* signature,
        CORINFO_ARG_LIST_STRUCT_* argument, CORINFO_CLASS_STRUCT_** type)
    {
        *type = null;
        return (CorInfoTypeWithMod)signature->retType;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_ARG_LIST_STRUCT_* GetNextArgument(ICorJitInfo* self, CORINFO_ARG_LIST_STRUCT_* argument)
        => null;

    [TestCase(var_types.TYP_INT, genTreeOps.GT_ROL)]
    [TestCase(var_types.TYP_INT, genTreeOps.GT_ROR)]
    [TestCase(var_types.TYP_LONG, genTreeOps.GT_ROL)]
    [TestCase(var_types.TYP_LONG, genTreeOps.GT_ROR)]
    public static void VariableRotatesMaskTheirAmount(var_types type, genTreeOps operation)
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.info.compMaxStack = 2;
        compiler.stackState.esStack = new StackEntry[2];
        JitTls.Compiler = compiler;

        try
        {
            GenTree value = type == var_types.TYP_LONG
                ? compiler.gtNewLconNode(42)
                : compiler.gtNewIconNode(type, 42);
            var amount = compiler.gtNewLclvNode(var_types.TYP_INT, 0);
            compiler.impPushOnStack(value, new typeInfo(type));
            compiler.impPushOnStack(amount, new typeInfo(var_types.TYP_INT));

            var result = compiler.impRotateHelper(type, operation);
            if (Configuration.LOWER_DECOMPOSE_LONGS && type == var_types.TYP_LONG)
            {
                Assert.That(result, Is.Null);
                Assert.That(compiler.impStackHeight, Is.EqualTo(2));
                return;
            }

            var imported = result ?? throw new InvalidOperationException("Variable rotate was not imported.");
            var maskedAmount = imported.AsOp().Op2.AsOp();
            Assert.Multiple(() => {
                Assert.That(compiler.impStackHeight, Is.Zero);
                Assert.That(imported.Oper, Is.EqualTo(operation));
                Assert.That(imported.AsOp().Op1, Is.SameAs(value));
                Assert.That(maskedAmount.Oper, Is.EqualTo(genTreeOps.GT_AND));
                Assert.That(maskedAmount.Op1, Is.SameAs(amount));
                Assert.That(maskedAmount.Op2.AsIntCon().IconValue,
                    Is.EqualTo((nint)(type == var_types.TYP_LONG ? 63 : 31)));
            });
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    public static void HiddenInstantiationArgumentsPreserveHandleKindAndEmbedding(bool classContext, bool indirect, bool readonlyArray)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.embedClassHandle = &EmbedInstantiationClass;
        vtable.Base.embedMethodHandle = &EmbedInstantiationMethod;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo };
        JitTls.Compiler = compiler;

        try
        {
            var stateValue = new InstantiationHandle { Value = 0x40, Indirect = indirect };
            var state = &stateValue;
            var context = classContext
                ? Globals.MAKE_CLASSCONTEXT((CORINFO_CLASS_STRUCT_*)state)
                : Globals.MAKE_METHODCONTEXT((CORINFO_METHOD_STRUCT_*)state);
            var result = compiler.impGetInstParamArg(default, default, context, false,
                readonlyArray ? CorInfoFlag.CORINFO_FLG_ARRAY : 0, readonlyArray)
                ?? throw new InvalidOperationException("Missing instantiation argument.");

            if (readonlyArray)
            {
                Assert.Multiple(() => {
                    Assert.That(result.Type, Is.EqualTo(var_types.TYP_REF));
                    Assert.That(result.AsIntCon().IconValue, Is.EqualTo((nint)0));
                    Assert.That(state->Embedded, Is.Zero);
                });
            }
            else
            {
                Assert.That(result.Oper, Is.EqualTo(indirect ? genTreeOps.GT_IND : genTreeOps.GT_CNS_INT));
                var icon = indirect ? result.AsIndir().Addr.AsIntCon() : result.AsIntCon();
                Assert.Multiple(() => {
                    Assert.That(icon.Flags & GenTreeFlags.GTF_ICON_HDL_MASK,
                        Is.EqualTo(classContext ? Globals.GTF_ICON_CLASS_HDL : Globals.GTF_ICON_METHOD_HDL));
                    var expected = indirect ? (nint)(&state->Value) : state->Value;
                    if (Configuration.TARGET_32BIT)
                    {
                        expected = unchecked((int)expected);
                    }
                    Assert.That(icon.IconValue, Is.EqualTo(expected));
                    Assert.That(state->Embedded, Is.EqualTo(1));
                });
            }
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(CorInfoCallConvExtension.Managed, CorInfoCallConvExtension.Managed, true, true)]
    [TestCase(CorInfoCallConvExtension.Managed, CorInfoCallConvExtension.Managed, false, false)]
    [TestCase(CorInfoCallConvExtension.Managed, CorInfoCallConvExtension.C, true, false)]
    [TestCase(CorInfoCallConvExtension.C, CorInfoCallConvExtension.Managed, true, false)]
    [TestCase(CorInfoCallConvExtension.C, CorInfoCallConvExtension.C, true, false)]
    public static void TailReturnWideningRequiresTwoManagedConventions(
        CorInfoCallConvExtension caller, CorInfoCallConvExtension callee, bool allowWidening, bool expected)
    {
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var result = compiler.impTailCallRetTypeCompatible(allowWidening,
            var_types.TYP_INT, null, caller, var_types.TYP_SHORT, null, callee);
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static void StructReturnsMaterializeCandidateReturnBuffers(bool placeholder, bool returnBuffer)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getClassAttribs = &GetStructFlags;
        vtable.Base.Base.getClassSize = &GetStructSize;
        vtable.Base.Base.getClassGClayout = &GetStructGcLayout;
        vtable.Base.Base.getClassAlignmentRequirement =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, bool, int>)
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, byte, int>)&GetStructAlignment;
        vtable.Base.Base.isValueClass =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, byte>)&IsValueClass;
        vtable.Base.Base.isIntrinsicType =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, byte>)&IsIntrinsicType;
        vtable.Base.Base.getArrayRank = &GetBoxRank;
        vtable.Base.Base.getTypeInstantiationArgument = &GetBoxTypeArgument;
        vtable.Base.Base.printClassName = &PrintBoxClassName;
        vtable.Base.Base.runWithSPMIErrorTrap =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, delegate* unmanaged[Cdecl]<void*, void>, void*, byte>)&RunWithErrorTrap;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.opts.compMinOptsIsSet = true;
        compiler.compRetTypeDesc = new ReturnTypeDesc();
        compiler.compRetTypeDesc.InitializeReturnType(compiler, var_types.TYP_VOID, default, default);
        compiler.info = new Compiler.Info {
            compCompHnd = &jitInfo,
            compRetType = var_types.TYP_STRUCT,
            compRetBuffArg = Globals.BAD_VAR_NUM,
        };
        compiler.lvaTable = [];
        compiler.stackState.esStack = [];
        compiler.compCurBB = new BasicBlock(null, null);
        JitTls.Compiler = compiler;

        try
        {
            var call = new GenTreeCall(var_types.TYP_STRUCT) {
                _callType = gtCallTypes.CT_USER_FUNC,
                _callMethHnd = (CORINFO_METHOD_STRUCT_*)1,
                _returnTypeDesc = new ReturnTypeDesc(),
                RetClsHnd = (CORINFO_CLASS_STRUCT_*)2,
            };
            call._returnTypeDesc.InitializeReturnType(compiler,
                returnBuffer ? var_types.TYP_VOID : var_types.TYP_INT, default, CorInfoCallConvExtension.Managed);

            if (returnBuffer)
            {
                call._callMoreFlags |= GenTreeCallFlags.GTF_CALL_M_RETBUFFARG;
            }

            GenTree value = call;

            if (placeholder)
            {
                call.SingleInlineCandidateInfo = new InlineCandidateInfo();
                compiler.impAppendStmt(compiler.gtNewStmt(call));
                value = new GenTreeRetExpr(var_types.TYP_STRUCT, call);
            }

            var result = compiler.impFixupStructReturnType(value);

            Assert.Multiple(() => {
                Assert.That(result.Oper, Is.EqualTo(returnBuffer ? genTreeOps.GT_LCL_VAR : value.Oper));
                Assert.That(call.Args.HasRetBuffer, Is.EqualTo(returnBuffer));
                Assert.That(call.Type, Is.EqualTo(returnBuffer ? var_types.TYP_VOID : var_types.TYP_STRUCT));
                Assert.That(compiler.lvaCount, Is.EqualTo(returnBuffer ? 1 : 0));
            });

            if (returnBuffer)
            {
                var argument = call.Args.RetBufferArg ?? throw new InvalidOperationException("Missing return buffer argument.");
                Assert.That(argument.Node.AsLclVarCommon().LclNum, Is.EqualTo(result.AsLclVar().LclNum));
                Assert.That(compiler.lvaTable[result.AsLclVar().LclNum].lvExactSize, Is.EqualTo(sizeof(int)));
            }
            else
            {
                Assert.That(result, Is.SameAs(value));
            }
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(TypeCompareState.Must)]
    [TestCase(TypeCompareState.MustNot)]
    [TestCase(TypeCompareState.May)]
    public static void KnownEnumBoxesUseSingleDefinitionTemps(TypeCompareState enumState)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.embedGenericHandle =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, bool, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, byte, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&EmbedClassHandle;
        vtable.Base.Base.getBoxHelper = &GetBoxHelper;
        vtable.Base.Base.getNewHelper = &GetNewHelper;
        vtable.Base.Base.getTypeForBox = &GetBoxedType;
        vtable.Base.Base.asCorInfoType = &GetBoxType;
        vtable.Base.Base.isEnum = &IsEnum;
        vtable.Base.Base.getArrayRank = &GetBoxRank;
        vtable.Base.Base.getTypeInstantiationArgument = &GetBoxTypeArgument;
        vtable.Base.Base.printClassName = &PrintBoxClassName;
        vtable.Base.Base.runWithSPMIErrorTrap =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, delegate* unmanaged[Cdecl]<void*, void>, void*, byte>)&RunWithErrorTrap;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var previousConfig = Globals.JitConfig;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.opts.compMinOpts = true;
        compiler.opts.compMinOptsIsSet = true;
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo, compMaxStack = 1 };
        compiler.lvaTable = [];
        compiler.impBoxTemp = Globals.BAD_VAR_NUM;
        compiler.compCurBB = new BasicBlock(null, null);
        JitTls.Compiler = compiler;

        try
        {
            object config = previousConfig;
            var limitField = TestConfiguration.GetJitConfigField("_jitMaxLocalsToTrack", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing local tracking limit.");
            limitField.SetValue(config, 0x400);
            Globals.JitConfig = (JitConfigValues)config;

            compiler.stackState.esStack = [new() { val = compiler.gtNewIconNode(var_types.TYP_INT, 1) }];
            compiler.stackState.esStackDepth = 1;
            var boxClass = new BoxClass { EnumState = enumState };
            var token = new CORINFO_RESOLVED_TOKEN { hClass = (CORINFO_CLASS_STRUCT_*)&boxClass, token = 0x02000001 };

            compiler.impImportAndPushBox(token);
            var enumQueries = boxClass.EnumQueries;

            Assert.Multiple(() => {
                Assert.That(compiler.lvaTable[compiler.impBoxTemp].lvSingleDef, Is.EqualTo(enumState == TypeCompareState.Must));
                Assert.That(compiler.stackState.esStackDepth, Is.EqualTo(1));
                Assert.That(compiler.stackState.esStack[0].val.Oper, Is.EqualTo(genTreeOps.GT_BOX));
                Assert.That(enumQueries, Is.EqualTo(1));
            });
        }
        finally
        {
            Globals.JitConfig = previousConfig;
            JitTls.Compiler = previous;
        }
    }

    [Test]
    public static void NullableBoxingUsesReadyToRunAllocationForTheUnderlyingType()
    {
        if (!Configuration.FEATURE_READYTORUN)
        {
            Assert.Ignore("ReadyToRun support is disabled.");
        }

        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.embedGenericHandle =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, bool, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, byte, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&EmbedNullableBoxClass;
        vtable.Base.Base.getBoxHelper = &GetNullableBoxHelper;
        vtable.Base.Base.getClassAttribs = &GetNullableBoxClassAttributes;
        vtable.Base.Base.isSharedInst = &IsSharedInst;
        vtable.Base.Base.getFieldInClass = &GetNullableBoxValueField;
        vtable.Base.Base.getFieldOffset = &GetNullableBoxValueOffset;
        vtable.Base.Base.getFieldType = &GetNullableBoxValueType;
        vtable.Base.Base.getNewHelper = &GetNullableBoxNewHelper;
        vtable.Base.Base.getReadyToRunHelper = &GetNullableBoxReadyToRunHelper;
        vtable.Base.Base.getTypeForBox = &GetNullableBoxType;
        vtable.Base.Base.getArrayRank = &GetBoxRank;
        vtable.Base.Base.getTypeInstantiationArgument = &GetBoxTypeArgument;
        vtable.Base.Base.printClassName = &PrintBoxClassName;
        vtable.Base.Base.runWithSPMIErrorTrap =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, delegate* unmanaged[Cdecl]<void*, void>, void*, byte>)&RunWithErrorTrap;
        var ee = new NullableBoxEE(new ICorJitInfo { lpVtbl = &vtable }, 0x1000, 0x2000);
#if DEBUG
        using var jitTls = new JitTls(&ee.Interface);
#endif
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);
        compiler.SetMinOpts(false);
        compiler.info = new Compiler.Info {
            compCompHnd = &ee.Interface,
            compMethodHnd = (CORINFO_METHOD_STRUCT_*)0x3000,
            compMaxStack = 1,
            compRetBuffArg = Globals.BAD_VAR_NUM,
        };
        compiler.eeInfoInitialized = true;
        compiler.eeInfo.targetAbi = CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI;
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.compCurBB.setBBProfileWeight(100);
        compiler.lvaTable = new LclVarDsc[8];
        compiler.lvaCount = 1;
        JitTls.Compiler = compiler;
        compiler.lvaTable[0].Type = var_types.TYP_STRUCT;
        compiler.lvaTable[0].Layout = new ClassLayout(
            (CORINFO_CLASS_STRUCT_*)ee.NullableClass, true, 8, var_types.TYP_STRUCT, "Nullable", "Nullable");
        compiler.stackState.esStack = [new StackEntry { val = compiler.gtNewLclvNode(var_types.TYP_STRUCT, 0) }];
        compiler.stackState.esStackDepth = 1;

        try
        {
            compiler.impBeginTreeList();
            var token = new CORINFO_RESOLVED_TOKEN {
                tokenScope = (CORINFO_MODULE_STRUCT_*)0x4000,
                token = 0x02000001,
                hClass = (CORINFO_CLASS_STRUCT_*)ee.NullableClass,
            };

            Assert.That(compiler.impImportAndPushBoxForNullable(token), Is.True);

            var readyToRunRequests = ee.ReadyToRunRequests;
            var readyToRunHelper = ee.ReadyToRunHelper;
            var readyToRunToken = ee.ReadyToRunToken;
            var embeddedClass = (nint)ee.EmbeddedClass;
            var newHelperClass = (nint)ee.NewHelperClass;
            var boxedClass = ee.BoxedClass;
            var nullableClass = ee.NullableClass;
            var originalTokenScope = (nint)token.tokenScope;
            var originalToken = token.token;
            var originalClass = (nint)token.hClass;
            var stackDepth = compiler.stackState.esStackDepth;
            Assert.Multiple(() => {
                Assert.That(readyToRunRequests, Is.EqualTo(1));
                Assert.That(readyToRunHelper, Is.EqualTo(CorInfoHelpFunc.CORINFO_HELP_READYTORUN_NEW));
                Assert.That((nint)readyToRunToken.hClass, Is.EqualTo(boxedClass));
                Assert.That((nint)readyToRunToken.tokenScope, Is.EqualTo(originalTokenScope));
                Assert.That(readyToRunToken.token, Is.EqualTo(originalToken));
                Assert.That(embeddedClass, Is.EqualTo(boxedClass));
                Assert.That(newHelperClass, Is.EqualTo(boxedClass));
                Assert.That(originalClass, Is.EqualTo(nullableClass));
                Assert.That(stackDepth, Is.EqualTo(1));
            });
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(1, 3)]
    [TestCase(3, 1)]
    [TestCase(3, 3)]
    public static void ArrayDimensionTempsKeepEarlierLayouts(int firstRank, int secondRank)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.embedGenericHandle =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, bool, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, byte, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&EmbedClassHandle;
        vtable.Base.Base.getArrayRank = &GetArrayRank;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo, compMaxStack = Math.Max(firstRank, secondRank) };
        compiler.lvaTable = [];
        compiler.lvaNewObjArrayArgs = Globals.BAD_VAR_NUM;
        compiler.compCurBB = new BasicBlock(null, null);
        JitTls.Compiler = compiler;

        try
        {
            var ranks = stackalloc int[] { firstRank, secondRank };
            var firstTemp = Globals.BAD_VAR_NUM;

            for (var invocation = 0; invocation < 2; invocation++)
            {
                var rank = ranks[invocation];
                compiler.stackState.esStack = new StackEntry[rank];
                compiler.stackState.esStackDepth = rank;

                for (var i = 0; i < rank; i++)
                {
                    compiler.stackState.esStack[i].val = compiler.gtNewIconNode(var_types.TYP_INT, i + 1);
                }

                var token = new CORINFO_RESOLVED_TOKEN { hClass = (CORINFO_CLASS_STRUCT_*)(ranks + invocation) };
                CORINFO_CALL_INFO callInfo = default;
                callInfo.sig.numArgs = (ushort)rank;
                compiler.impImportNewObjArray(token, callInfo);

                if (invocation == 0)
                {
                    firstTemp = compiler.lvaNewObjArrayArgs;
                }
            }

            Assert.Multiple(() => {
                Assert.That(compiler.lvaTable[firstTemp].lvExactSize, Is.EqualTo(firstRank * sizeof(int)));
                Assert.That(compiler.lvaNewObjArrayArgs == firstTemp, Is.EqualTo(secondRank <= firstRank));
                Assert.That(compiler.lvaTable[compiler.lvaNewObjArrayArgs].lvExactSize,
                    Is.EqualTo(Math.Max(firstRank, secondRank) * sizeof(int)));
                Assert.That(compiler.stackState.esStackDepth, Is.EqualTo(1));
            });
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [Test]
    public static void ArrayInitializationConsumesEveryDimensionOnce(
        [Values(1, 2, 3)] int rank,
        [Values(null, 0, -7)] int? lowerBound,
        [Values(false, true)] bool indirectField)
    {
        var lengths = new long[rank];
        uint expectedSize = sizeof(short);
        for (var dimension = 0; dimension < rank; dimension++)
        {
            lengths[dimension] = dimension + 2;
            expectedSize *= (uint)lengths[dimension];
        }

        VerifyArrayInitialization(lengths, lowerBound, false, CorInfoType.CORINFO_TYPE_SHORT, indirectField, expectedSize);
    }

    [TestCase(true, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 0 }, -1L)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { -1 }, -1L)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 0x7FFFFFFF }, 0x7FFFFFFFL)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 0x80000000 }, 0x80000000L)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 0xFFFFFFFF }, 0xFFFFFFFFL)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 0x100000001 }, -1L)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_SHORT, new long[] { 0x40000000 }, 0x80000000L)]
    [TestCase(true, CorInfoType.CORINFO_TYPE_SHORT, new long[] { 0x80000000 }, -1L)]
    [TestCase(false, CorInfoType.CORINFO_TYPE_SHORT, new long[] { 32768, 32768 }, 0x80000000L)]
    [TestCase(false, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 65536, 65535 }, 0xFFFF0000L)]
    [TestCase(false, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 65536, 65536 }, -1L)]
    [TestCase(false, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { 65536, 65536, 0 }, -1L)]
    [TestCase(false, CorInfoType.CORINFO_TYPE_UBYTE, new long[] { -1, 0 }, -1L)]
    public static void ArrayInitializationPreservesUnsignedSizes(
        bool isSzArray, CorInfoType elementType, long[] lengths, long expectedSize)
    {
        if (Configuration.TARGET_32BIT && isSzArray)
        {
            var length = unchecked((int)lengths[0]);
            var elementSize = elementType is CorInfoType.CORINFO_TYPE_SHORT ? sizeof(short) : sizeof(byte);
            expectedSize = length <= 0 ? -1 : (long)length * elementSize;
        }

        VerifyArrayInitialization(lengths, null, isSzArray, elementType, false,
            expectedSize < 0 ? null : checked((uint)expectedSize));
    }

    [Test]
    public static void StaticReadonlyStructZeroCheckUsesReportedFieldSize()
    {
        var buffer = new byte[64];
        buffer[16] = 1;

        Assert.That(Compiler.HasNonZeroStaticFieldContent(buffer, 16), Is.False);
        Assert.That(Compiler.HasNonZeroStaticFieldContent(buffer, 17), Is.True);
    }

    private static void VerifyArrayInitialization(
        long[] lengths, int? lowerBound, bool isSzArray, CorInfoType elementType, bool indirectField, uint? expectedSize)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.embedGenericHandle =
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, bool, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)
            (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_RESOLVED_TOKEN*, byte, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&EmbedClassHandle;
        vtable.Base.Base.getArrayRank = &GetArrayRank;
        vtable.Base.Base.getChildType = &GetInitializedArrayElementType;
        vtable.Base.Base.getArrayInitializationData = &GetArrayInitializationData;
        vtable.Base.Base.isSDArray = &IsInitializedSDArray;
        var state = new ArrayInitialization { Interface = new ICorJitInfo { lpVtbl = &vtable }, ElementType = elementType };
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        var rank = lengths.Length;
        var argumentCount = rank * (lowerBound.HasValue ? 2 : 1);
        compiler.info = new Compiler.Info { compCompHnd = &state.Interface, compMaxStack = Math.Max(argumentCount, 2) };
        compiler.lvaTable = [];
        compiler.lvaNewObjArrayArgs = Globals.BAD_VAR_NUM;
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.stackState.esStack = new StackEntry[compiler.info.compMaxStack];
        JitTls.Compiler = compiler;

        try
        {
            GenTree allocation;
            if (isSzArray)
            {
                var call = compiler.gtNewHelperCallNode(var_types.TYP_REF, CorInfoHelpFunc.CORINFO_HELP_NEWARR_1_DIRECT,
                    compiler.gtNewIconNode(Globals.TYP_I_IMPL, (nint)(&rank)),
                    compiler.gtNewIconNode(Globals.TYP_I_IMPL, checked((nint)lengths[0])));
                call._compileTimeHelperArgumentHandle = (CORINFO_GENERIC_STRUCT_*)&rank;
                allocation = call;
            }
            else
            {
                for (var dimension = 0; dimension < rank; dimension++)
                {
                    if (lowerBound is int bound)
                    {
                        compiler.impPushOnStack(compiler.gtNewIconNode(var_types.TYP_INT, bound), new typeInfo(var_types.TYP_INT));
                    }

                    var length = checked((int)lengths[dimension]);
                    compiler.impPushOnStack(compiler.gtNewIconNode(var_types.TYP_INT, length), new typeInfo(var_types.TYP_INT));
                }

                var token = new CORINFO_RESOLVED_TOKEN { hClass = (CORINFO_CLASS_STRUCT_*)&rank };
                CORINFO_CALL_INFO callInfo = default;
                callInfo.sig.numArgs = (ushort)argumentCount;
                compiler.impImportNewObjArray(token, callInfo);
                allocation = compiler.impPopStack().val;
            }

            var arrayLocal = compiler.lvaGrabTemp(true, "array initialization");
            compiler.lvaTable[arrayLocal].Type = var_types.TYP_REF;
            LastImportedStatement(compiler) = compiler.gtNewStmt(compiler.gtNewStoreLclVarNode(arrayLocal, allocation));

            compiler.impPushOnStack(compiler.gtNewLclvNode(var_types.TYP_REF, arrayLocal), new typeInfo(var_types.TYP_REF));
            var field = compiler.gtNewIconHandleNode(0x2000, Globals.GTF_ICON_FIELD_HDL);
            field.CompileTimeHandle = 0x2000;
            GenTree fieldArgument = indirectField ? compiler.gtNewIndir(Globals.TYP_I_IMPL, field) : field;
            var fieldHandle = compiler.gtNewHelperCallNode(Globals.TYP_I_IMPL,
                CorInfoHelpFunc.CORINFO_HELP_FIELDDESC_TO_STUBRUNTIMEFIELD, fieldArgument);
            compiler.impPushOnStack(fieldHandle, new typeInfo());

            var signature = new CORINFO_SIG_INFO { numArgs = 2 };
            var result = compiler.impInitializeArrayIntrinsic(signature);
            Assert.That(state.ChildTypeQueries, Is.EqualTo(1));

            if (expectedSize is uint size)
            {
                var store = result?.AsBlk() ?? throw new AssertionException("Constant array initialization was not expanded.");
                var offset = store.Addr.AsOp().Op2.AsIntCon().IconValue;
                var expectedOffset = isSzArray || (rank == 1 && (!lowerBound.HasValue || lowerBound == 0))
                    ? Compiler.eeGetArrayDataOffset()
                    : Compiler.eeGetMDArrayDataOffset(rank);

                Assert.That(store.Oper, Is.EqualTo(genTreeOps.GT_STORE_BLK));
                Assert.That(store.Size, Is.EqualTo(size));
                Assert.That(unchecked((uint)state.Size), Is.EqualTo(size));
                Assert.That(state.Field, Is.EqualTo((nint)0x2000));
                Assert.That(state.InitializationQueries, Is.EqualTo(1));
                Assert.That(offset, Is.EqualTo((nint)expectedOffset));
                Assert.That(compiler.stackState.esStackDepth, Is.Zero);
            }
            else
            {
                Assert.That(result, Is.Null);
                Assert.That(state.InitializationQueries, Is.Zero);
                Assert.That(compiler.stackState.esStackDepth, Is.EqualTo(2));
                Assert.That(compiler.impStackTop().val, Is.SameAs(fieldHandle));
            }
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void SpanInitializationRecognizesFieldHandlesBeforeRejectingTheElementType(bool indirectField)
    {
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getFieldType = &GetInitializedFieldType;
        vtable.Base.Base.getTypeForPrimitiveValueClass = &RejectSpanElementType;
        var state = new ArrayInitialization { Interface = new ICorJitInfo { lpVtbl = &vtable } };
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.info = new Compiler.Info { compCompHnd = &state.Interface, compMaxStack = 1 };
        compiler.compCurBB = new BasicBlock(null, null);
        compiler.stackState.esStack = new StackEntry[1];
        JitTls.Compiler = compiler;
        try
        {
            var field = compiler.gtNewIconHandleNode(0x2000, Globals.GTF_ICON_FIELD_HDL);
            field.CompileTimeHandle = 0x2000;
            GenTree argument = indirectField ? compiler.gtNewIndir(Globals.TYP_I_IMPL, field) : field;
            var handle = compiler.gtNewHelperCallNode(Globals.TYP_I_IMPL,
                CorInfoHelpFunc.CORINFO_HELP_FIELDDESC_TO_STUBRUNTIMEFIELD, argument);
            compiler.impPushOnStack(handle, new typeInfo());
            var elementType = (CORINFO_CLASS_STRUCT_*)0x3000;
            var signature = new CORINFO_SIG_INFO { numArgs = 1 };
            signature.sigInst.methInstCount = 1;
            signature.sigInst.methInst = &elementType;

            Assert.That(compiler.impCreateSpanIntrinsic(signature), Is.Null);
            Assert.That(state.Field, Is.EqualTo((nint)0x2000));
            Assert.That(compiler.stackState.esStackDepth, Is.EqualTo(1));
            Assert.That(compiler.impStackTop().val, Is.SameAs(handle));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType GetInitializedFieldType(
        ICorJitInfo* self, CORINFO_FIELD_STRUCT_* field, CORINFO_CLASS_STRUCT_** fieldClass, CORINFO_CLASS_STRUCT_* parent)
    {
        ((ArrayInitialization*)self)->Field = (nint)field;
        *fieldClass = null;
        return CorInfoType.CORINFO_TYPE_SHORT;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType RejectSpanElementType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type)
        => CorInfoType.CORINFO_TYPE_UNDEF;

    private struct ArrayInitialization
    {
        public ICorJitInfo Interface;
        public int Size;
        public nint Field;
        public CorInfoType ElementType;
        public int ChildTypeQueries;
        public int InitializationQueries;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "impLastStmt")]
    private static extern ref Statement? LastImportedStatement(Compiler compiler);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType GetInitializedArrayElementType(
        ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, CORINFO_CLASS_STRUCT_** child)
    {
        *child = null;
        var state = (ArrayInitialization*)self;
        state->ChildTypeQueries++;
        return state->ElementType;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsInitializedSDArray(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void* GetArrayInitializationData(ICorJitInfo* self, CORINFO_FIELD_STRUCT_* field, int size)
    {
        var state = (ArrayInitialization*)self;
        state->Size = size;
        state->Field = (nint)field;
        state->InitializationQueries++;
        return (void*)0x4000;
    }

    [TestCase(InfoAccessType.IAT_VALUE, false, true)]
    [TestCase(InfoAccessType.IAT_VALUE, true, true)]
    [TestCase(InfoAccessType.IAT_PVALUE, false, true)]
    [TestCase(InfoAccessType.IAT_PVALUE, true, true)]
    [TestCase(InfoAccessType.IAT_VALUE, true, false)]
    [TestCase(InfoAccessType.IAT_PVALUE, true, false)]
    public static void NativeAotVirtualLookupUsesDispatchCell(InfoAccessType accessType, bool isInterface, bool isGeneric)
    {
        Assume.That(isGeneric || Configuration.TARGET_WASM || Configuration.TARGET_X86);

        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getEEInfo = &GetEEInfo;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        using var jitTls = TestConfiguration.CreateJitTls(&jitInfo);
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        flags.Set(JitFlags.JIT_FLAG_AOT);
        compiler.opts.jitFlags = &flags;
        compiler.info = new Compiler.Info { compCompHnd = &jitInfo };
        JitTls.Compiler = compiler;

        try
        {
            CORINFO_CALL_INFO callInfo = default;
            callInfo.sig.sigInst.methInstCount = isGeneric ? 1 : 0;
            callInfo.hMethod = (CORINFO_METHOD_STRUCT_*)0x5678;
            callInfo.classFlags = isInterface ? CorInfoFlag.CORINFO_FLG_INTERFACE : 0;
            callInfo.codePointerLookup.constLookup.accessType = accessType;
            callInfo.codePointerLookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)0x1234;
            var result = compiler.impImportLdvirtftn(compiler.gtNewIconNode(var_types.TYP_REF, 0), default, callInfo);
            var call = result?.AsCall() ?? throw new InvalidOperationException("Missing virtual lookup helper.");
            var argument = call.Args.GetArgByIndex(1) ?? throw new InvalidOperationException("Missing dispatch cell argument.");
            var handle = accessType == InfoAccessType.IAT_VALUE ? argument.Node : argument.Node.AsIndir().Addr;
            var useInterfaceHelper = (Configuration.TARGET_WASM || Configuration.TARGET_X86) && isInterface && !isGeneric;

            Assert.Multiple(() => {
                Assert.That(call.IsHelperCall(useInterfaceHelper
                    ? CorInfoHelpFunc.CORINFO_HELP_INTERFACELOOKUP_FOR_SLOT
                    : CorInfoHelpFunc.CORINFO_HELP_GVMLOOKUP_FOR_SLOT), Is.True);
                Assert.That(handle.AsIntCon().IconVal, Is.EqualTo((nint)0x1234));
                Assert.That(handle.Flags & GenTreeFlags.GTF_ICON_HDL_MASK, Is.EqualTo(
                    useInterfaceHelper ? Globals.GTF_ICON_GLOBAL_PTR : Globals.GTF_ICON_FTN_ADDR));
                Assert.That(argument.WellKnownArg, Is.EqualTo(WellKnownArg.RuntimeMethodHandle));
                Assert.That((call._callMoreFlags & GenTreeCallFlags.GTF_CALL_M_LDVIRTFTN_INTERFACE) != 0, Is.EqualTo(isInterface));
                Assert.That((call.Flags & GenTreeFlags.GTF_CALL_NULLCHECK) != 0, Is.EqualTo(useInterfaceHelper));
            });
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetEEInfo(ICorJitInfo* self, CORINFO_EE_INFO* info)
    {
        *info = new CORINFO_EE_INFO { targetAbi = CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void EmbedClassHandle(ICorJitInfo* self, CORINFO_RESOLVED_TOKEN* token, byte importParent,
        CORINFO_METHOD_STRUCT_* caller, CORINFO_GENERICHANDLE_RESULT* result)
    {
        *result = default;
        result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_CLASS;
        result->compileTimeHandle = (CORINFO_GENERIC_STRUCT_*)token->hClass;
        result->lookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
        result->lookup.constLookup.handle = result->compileTimeHandle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetArrayRank(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => *(int*)type;

    private struct InstantiationHandle
    {
        public nint Value;
        public int Embedded;
        public bool Indirect;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_CLASS_STRUCT_* EmbedInstantiationClass(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* handle, void** indirection)
        => (CORINFO_CLASS_STRUCT_*)EmbedInstantiation((InstantiationHandle*)handle, indirection);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_METHOD_STRUCT_* EmbedInstantiationMethod(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* handle, void** indirection)
        => (CORINFO_METHOD_STRUCT_*)EmbedInstantiation((InstantiationHandle*)handle, indirection);

    private static void* EmbedInstantiation(InstantiationHandle* handle, void** indirection)
    {
        handle->Embedded++;
        *indirection = handle->Indirect ? &handle->Value : null;
        return handle->Indirect ? null : (void*)handle->Value;
    }

    private struct BoxClass
    {
        public TypeCompareState EnumState;
        public int EnumQueries;
    }

    private struct NullableBoxEE
    {
        public ICorJitInfo Interface;
        public nint NullableClass;
        public nint BoxedClass;
        public CORINFO_RESOLVED_TOKEN ReadyToRunToken;
        public CORINFO_CLASS_STRUCT_* EmbeddedClass;
        public CORINFO_CLASS_STRUCT_* NewHelperClass;
        public CorInfoHelpFunc ReadyToRunHelper;
        public int ReadyToRunRequests;

        public NullableBoxEE(ICorJitInfo @interface, nint nullableClass, nint boxedClass)
        {
            this = default;
            Interface = @interface;
            NullableClass = nullableClass;
            BoxedClass = boxedClass;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void EmbedNullableBoxClass(ICorJitInfo* self, CORINFO_RESOLVED_TOKEN* token,
        byte importParent, CORINFO_METHOD_STRUCT_* caller, CORINFO_GENERICHANDLE_RESULT* result)
    {
        var ee = (NullableBoxEE*)self;
        ee->EmbeddedClass = token->hClass;
        *result = default;
        result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_CLASS;
        result->compileTimeHandle = (CORINFO_GENERIC_STRUCT_*)token->hClass;
        result->lookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
        result->lookup.constLookup.handle = result->compileTimeHandle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoHelpFunc GetNullableBoxHelper(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type)
        => CorInfoHelpFunc.CORINFO_HELP_BOX_NULLABLE;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoFlag GetNullableBoxClassAttributes(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_FIELD_STRUCT_* GetNullableBoxValueField(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, int index)
        => (CORINFO_FIELD_STRUCT_*)0x5000;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetNullableBoxValueOffset(ICorJitInfo* self, CORINFO_FIELD_STRUCT_* field) => 4;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType GetNullableBoxValueType(ICorJitInfo* self, CORINFO_FIELD_STRUCT_* field,
        CORINFO_CLASS_STRUCT_** structType, CORINFO_CLASS_STRUCT_* memberParent)
    {
        if (structType is not null)
        {
            *structType = null;
        }

        return CorInfoType.CORINFO_TYPE_INT;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoHelpFunc GetNullableBoxNewHelper(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, bool* sideEffects)
    {
        ((NullableBoxEE*)self)->NewHelperClass = type;
        *sideEffects = false;
        return CorInfoHelpFunc.CORINFO_HELP_NEWSFAST;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte GetNullableBoxReadyToRunHelper(ICorJitInfo* self, CORINFO_RESOLVED_TOKEN* token,
        CorInfoHelpFunc helper, CORINFO_METHOD_STRUCT_* method, CORINFO_CONST_LOOKUP* lookup)
    {
        var ee = (NullableBoxEE*)self;
        ee->ReadyToRunToken = *token;
        ee->ReadyToRunHelper = helper;
        ee->ReadyToRunRequests++;
        *lookup = default;
        lookup->accessType = InfoAccessType.IAT_VALUE;
        lookup->addr = (void*)0x6000;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_CLASS_STRUCT_* GetNullableBoxType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type)
        => (CORINFO_CLASS_STRUCT_*)((NullableBoxEE*)self)->BoxedClass;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoHelpFunc GetBoxHelper(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => CorInfoHelpFunc.CORINFO_HELP_BOX;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoHelpFunc GetNewHelper(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, bool* sideEffects)
    {
        *sideEffects = false;
        return CorInfoHelpFunc.CORINFO_HELP_NEWSFAST;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_CLASS_STRUCT_* GetBoxedType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => type;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType GetBoxType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => CorInfoType.CORINFO_TYPE_INT;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static TypeCompareState IsEnum(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, CORINFO_CLASS_STRUCT_** underlyingType)
    {
        ((BoxClass*)type)->EnumQueries++;

        if (underlyingType is not null)
        {
            *underlyingType = null;
        }

        return ((BoxClass*)type)->EnumState;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetBoxRank(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_CLASS_STRUCT_* GetBoxTypeArgument(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, int index) => null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static nint PrintBoxClassName(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, byte* buffer, nint length, nint* required)
    {
        var name = "Box"u8;
        *required = name.Length + 1;
        var written = (int)Math.Min(Math.Max(length - 1, 0), name.Length);
        name[..written].CopyTo(new Span<byte>(buffer, written));

        if (length > 0)
        {
            buffer[written] = 0;
        }

        return written;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte RunWithErrorTrap(ICorJitInfo* self, delegate* unmanaged[Cdecl]<void*, void> callback, void* state)
    {
        callback(state);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoFlag GetStructFlags(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => CorInfoFlag.CORINFO_FLG_VALUECLASS;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetStructSize(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => sizeof(int);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetStructGcLayout(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, CorInfoGCType* layout)
    {
        *layout = CorInfoGCType.TYPE_GC_NONE;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetStructAlignment(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, byte doubleAlign) => sizeof(int);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsValueClass(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsIntrinsicType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => 0;
}
