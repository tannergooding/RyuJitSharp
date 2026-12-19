// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NUnit.Framework;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.GenTreeCallFlags;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class CallFoldingTests
{
    private static int s_gdvClassQueries;
    private static int s_gdvMethodQueries;
    private static (nint First, nint Second) s_comparedTypes;
    private static nint s_exactClass;
    private static nint s_sharedClassHandle;
    private static nint s_arrayClassHandle;
    private static nint s_arrayElementClassHandle;
    private static CorInfoType s_arrayElementType = CorInfoType.CORINFO_TYPE_CLASS;
    private static nint s_exactTypeHandle;

    [Test]
    public static void TypeComparisonsUseTheUserHandleArgument(
        [Values("Null", "Handle", "GetType")] string otherKind,
        [Values(GT_EQ, GT_NE)] genTreeOps oper,
        [Values(false, true)] bool reversed,
        [Values(false, true)] bool specialArgument)
    {
        WithCompiler("Object", "GetType", (compiler, getType) =>
        {
            compiler.lvaTable[1].Type = TYP_I_IMPL;
            var obj = compiler.gtNewLclvNode(TYP_REF, 0);
            getType.Type = TYP_REF;
            _ = getType.Args.PushBack(NewCallArg.CreateForPrimitive(obj).WithWellKnownArg(WellKnownArg.ThisPointer));
            var fromHandle = NewRuntimeType(compiler, 0x1000, specialArgument);
            GenTree other = otherKind switch {
                "Null" => compiler.gtNewNull(),
                "Handle" => NewRuntimeType(compiler, 0x2000, specialArgument),
                "GetType" => getType,
                _ => throw new ArgumentOutOfRangeException(nameof(otherKind)),
            };
            var tree = compiler.gtNewBinaryNode(oper, TYP_INT,
                reversed ? other : fromHandle, reversed ? fromHandle : other);
            tree.Flags |= GTF_RELOP_JMP_USED | GTF_DONT_CSE | GTF_UNSIGNED;
            s_comparedTypes = default;
            s_exactClass = 0;

            var result = compiler.gtFoldTypeCompare(tree.AsOp());

            if (otherKind == "Handle")
            {
                Assert.That(result.Oper, Is.EqualTo(oper));
                Assert.That(result.AsOp().Op1,
                    Is.SameAs((reversed ? other.AsCall() : fromHandle).Args.GetUserArgByIndex(0)?.Node));
                Assert.That(result.AsOp().Op2,
                    Is.SameAs((reversed ? fromHandle : other.AsCall()).Args.GetUserArgByIndex(0)?.Node));
                Assert.That(s_comparedTypes, Is.EqualTo(reversed
                    ? ((nint)0x2000, (nint)0x1000) : ((nint)0x1000, (nint)0x2000)));
                Assert.That(result.Flags & (GTF_RELOP_JMP_USED | GTF_DONT_CSE | GTF_UNSIGNED | GTF_CALL),
                    Is.EqualTo(GTF_RELOP_JMP_USED | GTF_DONT_CSE));
            }
            else
            {
                if (otherKind == "GetType")
                {
                    Assert.That(s_exactClass, Is.EqualTo((nint)0x1000));
                    Assert.That(result.Oper, Is.EqualTo(GT_COMMA));
                    Assert.That(result.AsOp().Op1.Oper, Is.EqualTo(GT_NULLCHECK));
                    Assert.That(result.AsOp().Op1.AsUnOp().Op1, Is.SameAs(obj));
                    result = result.AsOp().Op2;
                }

                Assert.That(result.IsIntegralConst(oper == GT_EQ ? 0 : 1), Is.True);
                Assert.That(s_comparedTypes, Is.EqualTo(((nint)0, (nint)0)));
            }
        });
    }

    private static GenTreeCall NewRuntimeType(Compiler compiler, nint handle, bool specialArgument)
    {
        var type = compiler.gtNewIconHandleNode(handle, GTF_ICON_CLASS_HDL);
        type.CompileTimeHandle = handle;
        var call = compiler.gtNewHelperCallNode(TYP_REF, CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPE);
        if (specialArgument)
        {
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewLclvNode(TYP_I_IMPL, 1))
                .WithWellKnownArg(WellKnownArg.InstParam));
        }

        _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(type));

        return call;
    }

    [Test]
    public static void MethodOnlyProfileDoesNotQueryAnUninitializedClassGuess()
    {
        WithCompiler("Type", "Other", (compiler, call) =>
        {
            var previousMaxTypeChecks = GdvMaxTypeChecks(ref JitConfig);
            GdvMaxTypeChecks(ref JitConfig) = 1;
            compiler.fgPgoMethodProfiles = 1;
            var method = (nint)call._callMethHnd;
            ICorJitInfo.PgoInstrumentationSchema schema = new() {
                ILOffset = 12,
                Count = 1,
                Other = 100,
                InstrumentationKind = ICorJitInfo.PgoInstrumentationKind.GetLikelyMethod,
            };
            call._callMoreFlags |= GTF_CALL_M_DELEGATE_INV;
            call._inlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
            call._inlineContext.PgoInfo = new PgoInfo {
                PgoData = (byte*)&method,
                PgoSchema = &schema,
                PgoSchemaCount = 1,
            };
            s_gdvClassQueries = 0;
            s_gdvMethodQueries = 0;
            CORINFO_CONTEXT_STRUCT_* context = null;

            try
            {
                compiler.considerGuardedDevirtualization(call, 12, false, call._callMethHnd, null, ref context);
            }
            finally
            {
                GdvMaxTypeChecks(ref JitConfig) = previousMaxTypeChecks;
            }

            Assert.That(s_gdvClassQueries, Is.Zero);
            Assert.That(s_gdvMethodQueries, Is.EqualTo(1));
            Assert.That(call.InlineCandidatesCount, Is.Zero);
        });
    }

    [Test]
    public static void InstrumentedDelegateProbeSuppressesGuardedDevirtualization()
    {
        var previous = JitConfig;
        JitConfig = default;
        DelegateProfiling(ref JitConfig) = 1;

        try
        {
            WithCompiler("Type", "Other", (compiler, call) =>
            {
                var previousMaxTypeChecks = GdvMaxTypeChecks(ref JitConfig);
                GdvMaxTypeChecks(ref JitConfig) = 1;

                try
                {
                    compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_PGO_INSTR);
                    compiler.fgPgoMethodProfiles = 1;

                    var method = (nint)call._callMethHnd;
                    ICorJitInfo.PgoInstrumentationSchema schema = new() {
                        ILOffset = 12,
                        Count = 1,
                        Other = 100,
                        InstrumentationKind = ICorJitInfo.PgoInstrumentationKind.GetLikelyMethod,
                    };
                    call._callMoreFlags |= GTF_CALL_M_DELEGATE_INV;
                    call._inlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
                    call._inlineContext.PgoInfo = new PgoInfo {
                        PgoData = (byte*)&method,
                        PgoSchema = &schema,
                        PgoSchemaCount = 1,
                    };
                    s_gdvClassQueries = 0;
                    s_gdvMethodQueries = 0;

                    CORINFO_CONTEXT_STRUCT_* context = null;
                    compiler.considerGuardedDevirtualization(call, 12, false, call._callMethHnd, null, ref context);

                    Assert.That(s_gdvClassQueries, Is.Zero);
                    Assert.That(s_gdvMethodQueries, Is.Zero);
                    Assert.That(call.InlineCandidatesCount, Is.Zero);
                }
                finally
                {
                    GdvMaxTypeChecks(ref JitConfig) = previousMaxTypeChecks;
                }
            });
        }
        finally
        {
            JitConfig = previous;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_jitGuardedDevirtualizationMaxTypeChecks")]
    private static extern ref int GdvMaxTypeChecks(ref JitConfigValues config);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_jitDelegateProfiling")]
    private static extern ref int DelegateProfiling(ref JitConfigValues config);

    [TestCase(CorInfoHelpFunc.CORINFO_HELP_VIRTUAL_FUNC_PTR)]
    [TestCase(CorInfoHelpFunc.CORINFO_HELP_GVMLOOKUP_FOR_SLOT)]
    [TestCase(CorInfoHelpFunc.CORINFO_HELP_INTERFACELOOKUP_FOR_SLOT)]
    [TestCase(CorInfoHelpFunc.CORINFO_HELP_READYTORUN_VIRTUAL_FUNC_PTR)]
    public static void GenericVirtualCallsAreRejectedBeforeGuardedDevirtualization(CorInfoHelpFunc helper)
    {
        WithCompiler("Type", "Other", (compiler, call) =>
        {
            TestConfiguration.EnableVerbose(compiler);
            call._callType = gtCallTypes.CT_INDIRECT;
            call._controlExpr = compiler.gtNewHelperCallNode(TYP_I_IMPL, helper);
            var output = CodeGenLifeTransitionTests.Capture(() =>
            {
                CORINFO_CONTEXT_STRUCT_* context = null;
                compiler.considerGuardedDevirtualization(call, 12, false, null, null, ref context);
            });

            if (TestConfiguration.IsDebug)
            {
                Assert.That(output, Does.Not.Contain("Generic virtual methods are not supported by guarded devirtualization, sorry."));
                Assert.That(output, Does.Contain("Not guessing; no PGO and no exact classes"));
            }
            Assert.That(call.InlineCandidatesCount, Is.Zero);
        });
    }

    [Test]
    public static void InterfaceLookupHelperMatchesNativeProperties()
    {
        var helper = CORINFO_HELP_INTERFACELOOKUP_FOR_SLOT;

        Assert.That(helper.IsPure, Is.True);
        Assert.That(helper.MutatesHeap, Is.False);
        Assert.That(helper.ThrownExceptions, Is.EqualTo(ExceptionSetFlags.NullReferenceException));
    }

    [Test]
    public static void ProfiledLengthSpecializesTheOwnedArgumentAndPreservesFallback(
        [Values("Memmove", "SequenceEqual")] string method,
        [Values(false, true)] bool inlineCandidate,
        [Values(false, true)] bool constantLength,
        [Values(
            ICorJitInfo.PgoInstrumentationKind.ValueHistogramIntCount,
            ICorJitInfo.PgoInstrumentationKind.ValueHistogramLongCount)]
        ICorJitInfo.PgoInstrumentationKind histogramCountKind)
    {
        WithCompiler("SpanHelpers", method, (compiler, call) =>
        {
            compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_PGO_OPT);
            compiler.lvaTable[0].Type = TYP_I_IMPL;
            var data = stackalloc int[4] { 8, 8, 8, 8 };
            var schema = stackalloc ICorJitInfo.PgoInstrumentationSchema[2] {
                new() { ILOffset = 12, Count = 1, InstrumentationKind = histogramCountKind },
                new() { ILOffset = 12, Count = 4, InstrumentationKind = ICorJitInfo.PgoInstrumentationKind.ValueHistogram },
            };
            compiler.fgPgoData = (byte*)data;
            compiler.fgPgoSchema = schema;
            compiler.fgPgoSchemaCount = 2;
            call.Type = method == "Memmove" ? TYP_VOID : TYP_INT;
            GenTree length = constantLength ? compiler.gtNewIconNode(TYP_I_IMPL, 8)
                : compiler.gtNewLclvNode(TYP_I_IMPL, 0);
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewIconNode(TYP_I_IMPL, 123))
                .WithWellKnownArg(WellKnownArg.InstParam));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewIconNode(TYP_BYREF, 16)));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewIconNode(TYP_BYREF, 32)));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(length));
            InlineCandidateInfo? inlineInfo = null;
            if (inlineCandidate)
            {
                inlineInfo = new InlineCandidateInfo();
                call.SingleInlineCandidateInfo = inlineInfo;
            }

            var result = compiler.impDuplicateWithProfiledArg(call, 12);

            if (constantLength)
            {
                Assert.That(result, Is.SameAs(call));
                Assert.That(call.Args.GetUserArgByIndex(2)?.Node, Is.SameAs(length));
                Assert.That(call.IsInlineCandidate, Is.EqualTo(inlineCandidate));
                return;
            }

            Assert.That(result.Oper, Is.EqualTo(GT_QMARK));
            var condition = result.AsQmark().Cond.AsOp();
            var branches = result.AsQmark().Op2.AsColon();
            Assert.That(condition.Oper, Is.EqualTo(GT_EQ));
            Assert.That(condition.Op1, Is.SameAs(length));
            Assert.That(condition.Op2?.IsIntegralConst(8), Is.True);
            Assert.That(branches.ThenNode, Is.SameAs(call));
            Assert.That(call.IsInlineCandidate, Is.False);
            Assert.That(call.Args.GetUserArgByIndex(2)?.Node.IsIntegralConst(8), Is.True);
            Assert.That(call.Args.GetUserArgByIndex(2)?.Node, Is.Not.SameAs(condition.Op2));
            Assert.That(result.AsQmark().IsEarlyExpandableQmark, Is.EqualTo(inlineCandidate));
            Assert.That((compiler.optMethodFlags & OMF_HAS_EARLY_QMARKS) != 0, Is.EqualTo(inlineCandidate));

            var fallbackTree = branches.ElseNode;
            if (inlineCandidate && (call.Type is not TYP_VOID))
            {
                Assert.That(fallbackTree.Oper, Is.EqualTo(GT_COMMA));
                var comma = fallbackTree.AsOp();
                var retExpr = comma.Op2.AsRetExpr();
                Assert.That(retExpr, Is.SameAs(inlineInfo?.retExpr));
                Assert.That(retExpr.InlineCandidate, Is.SameAs(comma.Op1));
                Assert.That(retExpr.Type, Is.EqualTo(call.Type));
                fallbackTree = comma.Op1;
            }
            else
            {
                Assert.That(inlineInfo?.retExpr, Is.Null);
            }

            var fallback = fallbackTree.AsCall();
            Assert.That(fallback.IsInlineCandidate, Is.EqualTo(inlineCandidate));
            Assert.That(fallback.SingleInlineCandidateInfo, Is.SameAs(inlineInfo));
            Assert.That(fallback.Args.GetUserArgByIndex(2)?.Node.Oper, Is.EqualTo(GT_LCL_VAR));
            Assert.That(fallback.Args.GetUserArgByIndex(2)?.Node.AsLclVar().LclNum, Is.Zero);
            Assert.That(fallback.Args.GetUserArgByIndex(2)?.Node, Is.Not.SameAs(length));
            Assert.That(call.Args.GetArgByIndex(0)?.Node.IsIntegralConst(123), Is.True);
            Assert.That(fallback.Args.GetArgByIndex(0)?.Node.IsIntegralConst(123), Is.True);
        });
    }

    [Test]
    public static void BoxRecognitionUsesOperatorInsteadOfAValueMarker(
        [Values(false, true)] bool cloned, [Values(false, true)] bool bashed)
    {
        WithCompiler("Enum", "HasFlag", (compiler, _) =>
        {
            var statement = compiler.gtNewStmt(compiler.gtNewNothingNode());
            var box = new GenTreeBox(TYP_REF, compiler.gtNewLclvNode(TYP_REF, 0), statement, statement)
            {
                WasCloned = cloned,
            };
            if (bashed)
            {
                box.BashToNOP();
            }

            Assert.That(box.IsBoxedValue, Is.EqualTo(!bashed));
        });
    }

    [Test]
    public static void BoxRemovalPreservesStatementIdentityAcrossMorphModes(
        [Values(false, true)] bool morphed, [Values(false, true)] bool sourceEffects)
    {
        WithCompiler("Enum", "HasFlag", (compiler, _) =>
        {
            compiler.fgGlobalMorph = morphed;
            var address = compiler.gtNewIconNode(TYP_BYREF, 16);
            GenTree value = sourceEffects
                ? compiler.gtNewIndir(TYP_INT, address) : compiler.gtNewIconNode(TYP_INT, 42);
            var allocation = compiler.gtNewStoreLclVarNode(0, compiler.gtNewNull());
            var copy = compiler.gtNewStoreIndNode(TYP_INT, address, value);
            var allocationStatement = compiler.gtNewStmt(allocation);
            var copyStatement = compiler.gtNewStmt(copy);
            var box = new GenTreeBox(TYP_REF, compiler.gtNewLclvNode(TYP_REF, 0),
                allocationStatement, copyStatement);
            allocation._vnPair.SetBoth(42);
            copy._vnPair.SetBoth(43);
            var result = compiler.gtTryRemoveBoxUpstreamEffects(box);

            Assert.That(result, Is.SameAs(value));
            Assert.That(allocationStatement.RootNode, Is.SameAs(allocation));
            Assert.That(allocation.Oper, Is.EqualTo(GT_NOP));
            Assert.That(allocation.Flags & GTF_ALL_EFFECT, Is.EqualTo(GTF_EMPTY));
            Assert.That(allocation._vnPair.BothDefined, Is.False);
            Assert.That(copyStatement.RootNode, Is.SameAs(sourceEffects ? value : copy));
            if (!sourceEffects)
            {
                Assert.That(copy.Oper, Is.EqualTo(GT_NOP));
                Assert.That(copy.Flags & GTF_ALL_EFFECT, Is.EqualTo(GTF_EMPTY));
                Assert.That(copy._vnPair.BothDefined, Is.False);
            }
        });
    }

    [TestCase(Compiler.BoxRemovalOptions.BR_DONT_REMOVE)]
    [TestCase(Compiler.BoxRemovalOptions.BR_REMOVE_AND_NARROW)]
    public static void BoxRemovalPreservesSmallStoreNormalization(Compiler.BoxRemovalOptions options)
    {
        WithCompiler("Enum", "HasFlag", (compiler, _) =>
        {
            var address = compiler.gtNewIconNode(TYP_BYREF, 16);
            var source = compiler.gtNewIconNode(TYP_INT, 42);
            var allocation = compiler.gtNewStoreLclVarNode(0, compiler.gtNewNull());
            var copy = compiler.gtNewStoreIndNode(TYP_BYTE, address, source);
            var allocationStatement = compiler.gtNewStmt(allocation);
            var copyStatement = compiler.gtNewStmt(copy);
            var box = new GenTreeBox(TYP_REF, compiler.gtNewLclvNode(TYP_REF, 0),
                allocationStatement, copyStatement);

            var result = compiler.gtTryRemoveBoxUpstreamEffects(box, options)
                ?? throw new AssertionException("Box removal failed.");

            Assert.That(result.Oper, Is.EqualTo(GT_CAST));
            Assert.That(result.AsCast().CastOp, Is.SameAs(source));
            Assert.That(result.AsCast().CastType, Is.EqualTo(TYP_BYTE));
        });
    }

    [Test]
    public static void BoxTypeHandleRetrievalUsesAllocObjOperand()
    {
        WithCompiler("Enum", "HasFlag", (compiler, _) =>
        {
            var typeHandle = compiler.gtNewIconNode(TYP_I_IMPL, 123);
            var allocation = new GenTreeAllocObj(TYP_REF, typeHandle, CORINFO_HELP_NEWSFAST, true,
                (CORINFO_CLASS_STRUCT_*)123);
            var allocationStore = compiler.gtNewStoreLclVarNode(0, allocation);
            var copy = compiler.gtNewStoreIndNode(TYP_INT, compiler.gtNewIconNode(TYP_BYREF, 16),
                compiler.gtNewIconNode(TYP_INT, 42));
            var box = new GenTreeBox(TYP_REF, compiler.gtNewLclvNode(TYP_REF, 0),
                compiler.gtNewStmt(allocationStore), compiler.gtNewStmt(copy));

            var result = compiler.gtTryRemoveBoxUpstreamEffects(box,
                Compiler.BoxRemovalOptions.BR_DONT_REMOVE_WANT_TYPE_HANDLE);

            Assert.That(result, Is.SameAs(typeHandle));
            Assert.That(allocationStore.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
            Assert.That(copy.Oper, Is.EqualTo(GT_STOREIND));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void BoxRemovalKeepsTheLiveOwnerOfAStructSource(bool narrow)
    {
        WithCompiler("Enum", "HasFlag", (compiler, _) =>
        {
            compiler.fgGlobalMorph = true;
            var layout = new ClassLayout(16);
            var address = compiler.gtNewIconNode(TYP_BYREF, 16);
            var source = compiler.gtNewBlkIndir(address, layout);
            source.Flags |= GTF_IND_VOLATILE | GTF_IND_UNALIGNED;
            source._vnPair.SetBoth(42);
            var allocationStatement = compiler.gtNewStmt(compiler.gtNewStoreLclVarNode(0, compiler.gtNewNull()));
            var copyStatement = compiler.gtNewStmt(compiler.gtNewStoreBlkNode(address, source, layout));
            var box = new GenTreeBox(TYP_REF, compiler.gtNewLclvNode(TYP_REF, 0),
                allocationStatement, copyStatement);
            var options = narrow ? Compiler.BoxRemovalOptions.BR_REMOVE_AND_NARROW
                : Compiler.BoxRemovalOptions.BR_REMOVE_BUT_NOT_NARROW;

            var result = compiler.gtTryRemoveBoxUpstreamEffects(box, options)
                ?? throw new AssertionException("Box removal failed.");

            Assert.That(copyStatement.RootNode, Is.SameAs(result));
            Assert.That(result.Oper, Is.EqualTo(narrow ? GT_IND : GT_BLK));
            Assert.That(result.Type, Is.EqualTo(narrow ? TYP_BYTE : TYP_STRUCT));
            Assert.That(result.AsIndir().Addr, Is.SameAs(address));
            Assert.That(result.Flags, Is.EqualTo(source.Flags));
            Assert.That(result._vnPair.BothDefined, Is.EqualTo(!narrow));
            if (TestConfiguration.IsDebug)
            {
                Assert.That(result.TreeId, Is.EqualTo(source.TreeId));
            }
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public static void IneligibleCallsDoNotQueryMetadata(bool special, bool minOpts)
    {
        WithCompiler("Type", "Other", (compiler, call) => {
            if (!special)
            {
                call._callMoreFlags &= ~GTF_CALL_M_SPECIAL_INTRINSIC;
            }

            Assert.That(compiler.gtFoldExprCall(call), Is.SameAs(call));
            Assert.That(((MethodMetadata*)call._callMethHnd)->Lookups, Is.Zero);
        }, minOpts);
    }

    [TestCase("op_Equality", GT_EQ)]
    [TestCase("op_Inequality", GT_NE)]
    public static void TypeEqualityUsesUserArgumentsAndReturnsANewComparison(string method, genTreeOps oper)
    {
        WithCompiler("Type", method, (compiler, call) => {
            var left = compiler.gtNewZeroConNode(TYP_REF);
            var right = compiler.gtNewLclvNode(TYP_REF, 0);
            right.Flags |= GTF_ORDER_SIDEEFF;
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewIconNode(TYP_INT, 123))
                .WithWellKnownArg(WellKnownArg.InstParam));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(left));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(right));

            var result = compiler.gtFoldExprCall(call);
            Assert.That(result, Is.Not.SameAs(call));
            Assert.That(result.Oper, Is.EqualTo(oper));
            Assert.That(result.Type, Is.EqualTo(TYP_INT));
            Assert.That(result.AsOp().Op1, Is.SameAs(left));
            Assert.That(result.AsOp().Op2, Is.SameAs(right));
            Assert.That(result.Flags & GTF_ORDER_SIDEEFF, Is.EqualTo(GTF_ORDER_SIDEEFF));
            Assert.That(call.Oper, Is.EqualTo(GT_CALL));
        });
    }

    [TestCase("Type", "op_Equality")]
    [TestCase("Type", "op_Inequality")]
    [TestCase("Enum", "HasFlag")]
    [TestCase("Type", "Other")]
    public static void UnsupportedOperandsOrIntrinsicsKeepTheCall(string className, string method)
    {
        WithCompiler(className, method, (compiler, call) => {
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewLclvNode(TYP_REF, 0)));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewLclvNode(TYP_REF, 1)));
            Assert.That(compiler.gtFoldExprCall(call), Is.SameAs(call));
            Assert.That(((MethodMetadata*)call._callMethHnd)->Lookups, Is.EqualTo(1));
        });
    }

    [TestCase(CorInfoType.CORINFO_TYPE_BYTE, TYP_BYTE)]
    [TestCase(CorInfoType.CORINFO_TYPE_UBYTE, TYP_UBYTE)]
    [TestCase(CorInfoType.CORINFO_TYPE_INT, TYP_INT)]
    [TestCase(CorInfoType.CORINFO_TYPE_LONG, TYP_LONG)]
    public static void EnumEqualityUnboxesExactIntegralOperands(CorInfoType underlying, var_types expectedType)
    {
        WithCompiler("Enum", "Equals", (compiler, call) => {
            var enumType = underlying;
            compiler.lvaTable[0].lvClassHnd = (CORINFO_CLASS_STRUCT_*)&enumType;
            compiler.lvaTable[0].lvClassIsExact = true;
            compiler.lvaTable[1] = compiler.lvaTable[0];
            var left = compiler.gtNewLclvNode(TYP_REF, 0);
            var right = NewBoxedLocal(compiler, 1);
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(left).WithWellKnownArg(WellKnownArg.ThisPointer));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(right));

            var result = compiler.gtFoldExprCall(call);
            Assert.That(result, Is.Not.SameAs(call));
            Assert.That(result.Oper, Is.EqualTo(GT_EQ));
            Assert.That(result.Type, Is.EqualTo(TYP_INT));
            var firstLoad = result.AsOp().Op1.AsIndir();
            var secondLoad = result.AsOp().Op2.AsIndir();
            Assert.That(firstLoad.Type, Is.EqualTo(expectedType));
            Assert.That(secondLoad.Type, Is.EqualTo(expectedType));
            Assert.That(firstLoad.Addr.AsOp().Op1, Is.SameAs(left));
            Assert.That(secondLoad.Addr.AsOp().Op1, Is.SameAs(right));
            Assert.That(firstLoad.Addr.Type, Is.EqualTo(TYP_BYREF));
            Assert.That(secondLoad.Addr.Type, Is.EqualTo(TYP_BYREF));
            Assert.That(firstLoad.Addr.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)TARGET_POINTER_SIZE));
            Assert.That(secondLoad.Addr.AsOp().Op2.AsIntCon().IconValue, Is.EqualTo((nint)TARGET_POINTER_SIZE));
            Assert.That(firstLoad.Addr.AsOp().Op2, Is.Not.SameAs(secondLoad.Addr.AsOp().Op2));
            Assert.That(result.Flags & GTF_EXCEPT, Is.EqualTo(GTF_EXCEPT));
            Assert.That(call.Oper, Is.EqualTo(GT_CALL));
        });
    }

    [Test]
    public static void EnumEqualityDoesNotFoldSharedInstantiations()
    {
        WithCompiler("Enum", "Equals", (compiler, call) => {
            var enumType = CorInfoType.CORINFO_TYPE_INT;
            var enumClassHandle = (CORINFO_CLASS_STRUCT_*)&enumType;
            s_sharedClassHandle = (nint)enumClassHandle;

            try
            {
                compiler.lvaTable[0].lvClassHnd = enumClassHandle;
                compiler.lvaTable[0].lvClassIsExact = true;
                compiler.lvaTable[1] = compiler.lvaTable[0];
                _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewLclvNode(TYP_REF, 0)));
                _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(NewBoxedLocal(compiler, 1)));

                Assert.That(compiler.gtFoldExprCall(call), Is.SameAs(call));
                Assert.That(((MethodMetadata*)call._callMethHnd)->Lookups, Is.EqualTo(1));
            }
            finally
            {
                s_sharedClassHandle = 0;
            }
        });
    }

    [TestCase(CorInfoType.CORINFO_TYPE_UNDEF, true, true)]
    [TestCase(CorInfoType.CORINFO_TYPE_FLOAT, true, true)]
    [TestCase(CorInfoType.CORINFO_TYPE_DOUBLE, true, true)]
    [TestCase(CorInfoType.CORINFO_TYPE_INT, false, true)]
    [TestCase(CorInfoType.CORINFO_TYPE_INT, true, false)]
    public static void EnumEqualityRejectsUnsupportedOrUnprovenTypes(CorInfoType underlying, bool sameClass, bool exact)
    {
        WithCompiler("Enum", "Equals", (compiler, call) => {
            var firstType = underlying;
            var secondType = underlying;
            compiler.lvaTable[0].lvClassHnd = (CORINFO_CLASS_STRUCT_*)&firstType;
            compiler.lvaTable[0].lvClassIsExact = exact;
            compiler.lvaTable[1].lvClassHnd = (CORINFO_CLASS_STRUCT_*)(sameClass ? &firstType : &secondType);
            compiler.lvaTable[1].lvClassIsExact = exact;
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewLclvNode(TYP_REF, 0)));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(NewBoxedLocal(compiler, 1)));
            Assert.That(compiler.gtFoldExprCall(call), Is.SameAs(call));
            Assert.That(((MethodMetadata*)call._callMethHnd)->Lookups, Is.EqualTo(1));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public static void EnumEqualityPreservesNullableOrObservableArguments(bool nullConstant, bool observableArgument)
    {
        WithCompiler("Enum", "Equals", (compiler, call) =>
        {
            var enumType = CorInfoType.CORINFO_TYPE_INT;
            compiler.lvaTable[0].lvClassHnd = (CORINFO_CLASS_STRUCT_*)&enumType;
            compiler.lvaTable[0].lvClassIsExact = true;
            compiler.lvaTable[1] = compiler.lvaTable[0];
            var receiver = compiler.gtNewLclvNode(TYP_REF, 0);
            GenTree argument = nullConstant ? compiler.gtNewNull() : compiler.gtNewLclvNode(TYP_REF, 1);
            if (observableArgument)
            {
                argument.Flags |= GTF_ORDER_SIDEEFF;
            }
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(receiver).WithWellKnownArg(WellKnownArg.ThisPointer));
            _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(argument));

            Assert.That(compiler.gtFoldExprCall(call), Is.SameAs(call));
            Assert.That(call.Args.GetUserArgByIndex(1)?.Node, Is.SameAs(argument));
        });
    }

    [TestCase(CorInfoType.CORINFO_TYPE_INT, true)]
    [TestCase(CorInfoType.CORINFO_TYPE_CLASS, false)]
    public static void CovariantStoreCheckRejectsNonReferenceOrUnknownElementTypes(
        CorInfoType elementType, bool hasElementHandle)
    {
        WithCompiler("Type", "Other", (compiler, _) =>
        {
            var arrayClassHandle = (CORINFO_CLASS_STRUCT_*)0x1000;
            var elementClassHandle = (CORINFO_CLASS_STRUCT_*)0x2000;
            s_arrayClassHandle = (nint)arrayClassHandle;
            s_arrayElementClassHandle = hasElementHandle ? (nint)elementClassHandle : 0;
            s_arrayElementType = elementType;
            s_exactTypeHandle = (nint)elementClassHandle;

            try
            {
                compiler.lvaTable[0].lvClassHnd = arrayClassHandle;
                compiler.lvaTable[0].lvClassIsExact = false;
                var array = compiler.gtNewLclvNode(TYP_REF, 0);
                var value = compiler.gtNewLclvNode(TYP_REF, 1);

                Assert.That(compiler.gtCanSkipCovariantStoreCheck(value, array), Is.False);
            }
            finally
            {
                s_arrayClassHandle = 0;
                s_arrayElementClassHandle = 0;
                s_arrayElementType = CorInfoType.CORINFO_TYPE_CLASS;
                s_exactTypeHandle = 0;
            }
        });
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public static void CovariantStoreCheckSkipsOnlyForNonSharedSealedElementTypes(bool shared, bool expected)
    {
        WithCompiler("Type", "Other", (compiler, _) => {
            var arrayClassHandle = (CORINFO_CLASS_STRUCT_*)0x1000;
            var elementClassHandle = (CORINFO_CLASS_STRUCT_*)0x2000;
            s_arrayClassHandle = (nint)arrayClassHandle;
            s_arrayElementClassHandle = (nint)elementClassHandle;
            s_sharedClassHandle = shared ? (nint)elementClassHandle : 0;
            s_exactTypeHandle = (nint)elementClassHandle;

            try
            {
                compiler.lvaTable[0].lvClassHnd = arrayClassHandle;
                compiler.lvaTable[0].lvClassIsExact = false;
                compiler.lvaTable[1].lvClassHnd = elementClassHandle;
                compiler.lvaTable[1].lvClassIsExact = true;
                var array = compiler.gtNewLclvNode(TYP_REF, 0);
                var value = compiler.gtNewLclvNode(TYP_REF, 1);

                Assert.That(compiler.gtCanSkipCovariantStoreCheck(value, array), Is.EqualTo(expected));
            }
            finally
            {
                s_sharedClassHandle = 0;
                s_arrayClassHandle = 0;
                s_arrayElementClassHandle = 0;
                s_exactTypeHandle = 0;
            }
        });
    }

    [Test]
    public static void CovariantArrayStoreEvaluatesObservableValueAfterArrayAndIndex()
    {
        WithCompiler("Type", "Other", (compiler, unusedCall) => {
            var arrayClassHandle = (CORINFO_CLASS_STRUCT_*)0x1000;
            var elementClassHandle = (CORINFO_CLASS_STRUCT_*)0x2000;
            s_arrayClassHandle = (nint)arrayClassHandle;
            s_arrayElementClassHandle = (nint)elementClassHandle;
            s_exactTypeHandle = (nint)elementClassHandle;

            try
            {
                compiler.lvaTable = [
                    new LclVarDsc { Type = TYP_REF, lvClassHnd = arrayClassHandle, lvClassIsExact = true },
                    new LclVarDsc { Type = TYP_REF, lvClassHnd = elementClassHandle, lvClassIsExact = true },
                    new LclVarDsc { Type = TYP_INT },
                ];
                compiler.lvaCount = 3;
                compiler.compCurBB = new BasicBlock(null, null);

                var array = compiler.gtNewLclvNode(TYP_REF, 0);
                var index = compiler.gtNewLclvNode(TYP_INT, 2);
                var valueLocal = compiler.gtNewLclvNode(TYP_REF, 1);
                valueLocal.Flags |= GTF_ORDER_SIDEEFF;
                var value = valueLocal;
                Assert.That(value.Flags & GTF_OBS_EFFECT, Is.Not.EqualTo(GTF_EMPTY));
                Assert.That(compiler.opts.OptimizationEnabled, Is.True);

                var helper = Compiler.eeFindHelper(CORINFO_HELP_ARRADDR_ST);
                var call = compiler.gtNewCallNode(TYP_VOID, gtCallTypes.CT_HELPER, helper);
                _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(array));
                _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(index));
                _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(value));

                var result = MorphCall(compiler, call);

                Assert.That(result.Oper, Is.EqualTo(GT_COMMA));
                var argumentSetup = result.AsOp().Op1;
                Assert.That(argumentSetup.Oper, Is.EqualTo(GT_COMMA));
                var arrayAndIndexSetup = argumentSetup.AsOp().Op1;
                Assert.That(arrayAndIndexSetup.Oper, Is.EqualTo(GT_COMMA));
                Assert.That(arrayAndIndexSetup.AsOp().Op1.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
                Assert.That(arrayAndIndexSetup.AsOp().Op2.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
                Assert.That(argumentSetup.AsOp().Op2.Oper, Is.EqualTo(GT_STORE_LCL_VAR));
                var valueSetup = argumentSetup.AsOp().Op2.AsLclVar().Data;
                Assert.That(valueSetup.Flags & GTF_ORDER_SIDEEFF, Is.Not.EqualTo(GTF_EMPTY));
                Assert.That(result.AsOp().Op2.Oper, Is.EqualTo(GT_STOREIND));
            }
            finally
            {
                s_arrayClassHandle = 0;
                s_arrayElementClassHandle = 0;
                s_exactTypeHandle = 0;
            }
        });
    }

    private static GenTreeBox NewBoxedLocal(Compiler compiler, int local)
    {
        return new GenTreeBox(TYP_REF, compiler.gtNewLclvNode(TYP_REF, local),
            compiler.gtNewStmt(compiler.gtNewNothingNode()), compiler.gtNewStmt(compiler.gtNewNothingNode()));
    }

    private static void WithCompiler(string className, string methodName, Action<Compiler, GenTreeCall> action, bool minOpts = false)
    {
        fixed (byte* classPointer = Encoding.UTF8.GetBytes(className + '\0'))
        fixed (byte* methodPointer = Encoding.UTF8.GetBytes(methodName + '\0'))
        fixed (byte* namespacePointer = "System\0"u8)
        {
            MethodMetadata metadata = new() { Class = classPointer, Method = methodPointer, Namespace = namespacePointer };
            ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
            vtable.Base.Base.getMethodNameFromMetadata = &GetMethodName;
            vtable.Base.Base.getTypeForPrimitiveValueClass = &GetUnderlyingType;
            vtable.Base.Base.getBuiltinClass = &GetBuiltinClass;
            vtable.Base.Base.isEnum = &IsEnum;
            vtable.Base.Base.getExactClasses = &GetExactClasses;
            vtable.Base.Base.compareTypesForEquality = &CompareTypesForEquality;
            vtable.Base.Base.getClassAttribs = &GetGdvClassAttributes;
            vtable.Base.Base.isSharedInst = &IsSharedInst;
            vtable.Base.Base.getChildType = &GetChildType;
            vtable.Base.Base.getMethodAttribs = &GetGdvMethodAttributes;
            vtable.Base.Base.isExactType =
                (delegate* unmanaged[MemberFunction]<ICorJitInfo*, CORINFO_CLASS_STRUCT_*, byte>)&IsExactType;
            ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
            vtable.Base.Base.runWithSPMIErrorTrap = &InstructionRecordingTestSupport.UnavailableMethodMetadata;
            using var tls = TestConfiguration.CreateJitTls();
            var previous = JitTls.Compiler;
            var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
            compiler.info = new Compiler.Info { compCompHnd = &jitInfo, compRetBuffArg = BAD_VAR_NUM };
            compiler.lvaTable = new LclVarDsc[2];
            compiler.lvaCount = 2;
            compiler.lvaTable[0].Type = TYP_REF;
            compiler.lvaTable[1].Type = TYP_REF;
            JitFlags flags = default;
            compiler.opts.jitFlags = &flags;
            compiler.SetMinOpts(minOpts);
            JitTls.Compiler = compiler;

            try
            {
                var call = compiler.gtNewCallNode(TYP_INT, gtCallTypes.CT_USER_FUNC, (CORINFO_METHOD_STRUCT_*)&metadata);
                call._callMoreFlags |= GTF_CALL_M_SPECIAL_INTRINSIC;
                action(compiler, call);
            }
            finally
            {
                JitTls.Compiler = previous;
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "fgMorphCall")]
    private static extern GenTree MorphCall(Compiler compiler, GenTreeCall call);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte* GetMethodName(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* method, byte** className,
        byte** namespaceName, byte** enclosingClasses, nint maxEnclosingClasses)
    {
        var metadata = (MethodMetadata*)method;
        metadata->Lookups++;
        *className = metadata->Class;
        *namespaceName = metadata->Namespace;

        return metadata->Method;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType GetUnderlyingType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type) => *(CorInfoType*)type;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CORINFO_CLASS_STRUCT_* GetBuiltinClass(ICorJitInfo* self, CorInfoClassId classId)
        => (CORINFO_CLASS_STRUCT_*)0x4000;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static TypeCompareState IsEnum(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, CORINFO_CLASS_STRUCT_** underlying)
        => TypeCompareState.Must;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetExactClasses(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, int count, CORINFO_CLASS_STRUCT_** classes)
    {
        s_exactClass = (nint)type;

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static TypeCompareState CompareTypesForEquality(ICorJitInfo* self,
        CORINFO_CLASS_STRUCT_* first, CORINFO_CLASS_STRUCT_* second)
    {
        s_comparedTypes = ((nint)first, (nint)second);

        return TypeCompareState.May;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsExactType(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type)
        => (byte)((s_exactTypeHandle != 0) && ((nint)type == s_exactTypeHandle) ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoFlag GetGdvClassAttributes(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type)
    {
        s_gdvClassQueries++;
        var attributes = CorInfoFlag.CORINFO_FLG_ABSTRACT;
        if ((s_arrayClassHandle != 0) && ((nint)type == s_arrayClassHandle))
        {
            attributes |= CorInfoFlag.CORINFO_FLG_ARRAY;
        }

        if ((s_sharedClassHandle != 0) && ((nint)type == s_sharedClassHandle))
        {
            attributes |= CorInfoFlag.CORINFO_FLG_SHAREDINST;
        }

        return attributes;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte IsSharedInst(ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type)
        => (byte)((s_sharedClassHandle != 0) && ((nint)type == s_sharedClassHandle) ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoType GetChildType(
        ICorJitInfo* self, CORINFO_CLASS_STRUCT_* type, CORINFO_CLASS_STRUCT_** child)
    {
        if ((s_arrayClassHandle != 0) && ((nint)type == s_arrayClassHandle))
        {
            *child = (CORINFO_CLASS_STRUCT_*)s_arrayElementClassHandle;
            return s_arrayElementType;
        }

        *child = null;
        return CorInfoType.CORINFO_TYPE_UNDEF;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static CorInfoFlag GetGdvMethodAttributes(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* method)
    {
        s_gdvMethodQueries++;
        return CorInfoFlag.CORINFO_FLG_STATIC;
    }

    private struct MethodMetadata
    {
        public byte* Class;
        public byte* Method;
        public byte* Namespace;
        public int Lookups;
    }
}
