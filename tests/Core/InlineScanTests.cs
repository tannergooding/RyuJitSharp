// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.NamedIntrinsic;
using static RyuJitSharp.InlineObservation;
using static RyuJitSharp.CORINFO_EH_CLAUSE_FLAGS;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static class InlineScanTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public static unsafe void RejectsInvalidHandlerOrFilterOffsets(bool filter, bool filterAtEnd)
    {
#if DEBUG
        using var jitTls = new JitTls(null);
#endif
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.info = new Compiler.Info();
        compiler.compHndBBtab = [];
        compiler.info.compXcptnsCount = 1;
        compiler.info.compILCodeSize = filter ? 3 : 2;
        compiler.compInlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
        compiler.compInlineContext._ilSize = compiler.info.compILCodeSize;
        compiler.info.compIsStatic = true;
        CORINFO_METHOD_INFO methodInfo = default;
        compiler.info.compMethodInfo = &methodInfo;
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        s_filterEntryClause = filter;
        s_filterOffsetAtEnd = filterAtEnd;
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getEHinfo = &GetEntryClause;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        compiler.info.compCompHnd = &jitInfo;
        JitTls.Compiler = compiler;
#if DEBUG
        JitTls.LogEnv.Compiler = compiler;
#endif
        byte[] il = filter ? [0x00, 0x00, 0x2A] : [0x00, 0x2A];

        try
        {
            var error = Assert.Throws<FatalJitException>(() =>
            {
                fixed (byte* code = il)
                {
                    compiler.info.compCode = code;
                    compiler.fgFindBasicBlocks();
                }
            });

            Assert.That(error!.Result, Is.EqualTo(CorJitResult.CORJIT_BADCODE));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [Test]
    public static unsafe void FilterBlocksUseSortedExceptionHandlerIndices()
    {
#if DEBUG
        using var jitTls = new JitTls(null);
#endif
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.compHndBBtab = [];
        compiler.info.compXcptnsCount = 2;
        compiler.info.compILCodeSize = 13;
        compiler.info.compIsStatic = true;
        compiler.compInlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
        compiler.compInlineContext._ilSize = compiler.info.compILCodeSize;
        CORINFO_METHOD_INFO methodInfo = default;
        compiler.info.compMethodInfo = &methodInfo;
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        s_nestedFilterClauses = [
            new CORINFO_EH_CLAUSE {
                Flags = CORINFO_EH_CLAUSE_FILTER,
                TryOffset = 0,
                TryLength = 2,
                HandlerOffset = 5,
                HandlerLength = 7,
                FilterOffset = 2,
            },
            new CORINFO_EH_CLAUSE {
                TryOffset = 6,
                TryLength = 2,
                HandlerOffset = 8,
                HandlerLength = 2,
                ClassToken = 1,
            },
        ];
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getEHinfo = &GetNestedFilterClause;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        compiler.info.compCompHnd = &jitInfo;
        JitTls.Compiler = compiler;
#if DEBUG
        JitTls.LogEnv.Compiler = compiler;
#endif
        byte[] il = [0xDE, 0x0A, 0x14, 0xFE, 0x11, 0x00, 0xDE, 0x02, 0x14, 0x7A, 0x14, 0x7A, 0x2A];

        try
        {
            fixed (byte* code = il)
            {
                compiler.info.compCode = code;
                compiler.fgFindBasicBlocks();
            }

            var filterClauseIndex = Array.FindIndex(compiler.compHndBBtab, clause => clause.HasFilter);
            Assert.That(filterClauseIndex, Is.EqualTo(1));
            var filterClause = compiler.compHndBBtab[filterClauseIndex];

            Assert.That(filterClause.ebdFilter, Is.Not.Null);
            Assert.That(filterClause.ebdFilter!.HndIndex, Is.EqualTo(filterClauseIndex));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCaseSource(nameof(InvalidNonInlineVariableAccessCases))]
    public static unsafe void InvalidNonInlineVariableAccessesAreBadCode(byte[] il, int argCount)
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        CORINFO_METHOD_INFO methodInfo = default;
        methodInfo.locals.numArgs = 0;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        compiler.compInlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
        compiler.compInlineContext._ilSize = il.Length;
        compiler.info = new Compiler.Info {
            compILCodeSize = il.Length,
            compILargsCount = argCount,
            compMethodInfo = &methodInfo,
        };
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        JitTls.Compiler = compiler;
        TestConfiguration.SetJitTlsLogCompiler(compiler);

        try
        {
            var error = Assert.Throws<FatalJitException>(() =>
            {
                fixed (byte* code = il)
                {
                    compiler.fgFindJumpTargets(code, il.Length, new BitArray(il.Length), makeInlineObservations: false);
                }
            });

            Assert.That(error!.Result, Is.EqualTo(CorJitResult.CORJIT_BADCODE));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCaseSource(nameof(InvalidInlineVariableAccessCases))]
    public static unsafe void InvalidInlineVariableAccessesAreRejected(
        byte[] il, int argCount, InlineObservation expected)
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var policy = new RecordingPolicy(compiler);
        var result = (InlineResult)RuntimeHelpers.GetUninitializedObject(typeof(InlineResult));
        var policyField = typeof(InlineResult).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("InlineResult policy field was not found.");
        policyField.SetValue(result, policy);
        compiler.compInlineResult = result;
        compiler.compInlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
        compiler.compInlineContext._ilSize = il.Length;
        compiler.impInlineInfo = new InlineInfo {
            argCnt = argCount,
            iciBlock = new BasicBlock(null, null),
        };
        compiler.info.compILCodeSize = il.Length;
        compiler.info.compILargsCount = argCount;
        CORINFO_METHOD_INFO methodInfo = default;
        methodInfo.locals.numArgs = 0;
        compiler.info.compMethodInfo = &methodInfo;
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        JitTls.Compiler = compiler;

        try
        {
            fixed (byte* code = il)
            {
                compiler.fgFindJumpTargets(code, il.Length, new BitArray(il.Length), makeInlineObservations: true);
            }

            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Observation, Is.EqualTo(expected));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void PreciseComparisonRejectsOutOfRangeArgumentSlots(bool invalidFirstOperand)
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var policy = new RecordingPolicy(compiler);
        var result = (InlineResult)RuntimeHelpers.GetUninitializedObject(typeof(InlineResult));
        var policyField = typeof(InlineResult).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("InlineResult policy field was not found.");
        policyField.SetValue(result, policy);
        compiler.compInlineResult = result;
        compiler.impInlineInfo = new InlineInfo {
            argCnt = 0,
            iciBlock = new BasicBlock(null, null),
        };
        var stack = new FgStack();

        if (invalidFirstOperand)
        {
            stack.PushArgument(0);
            stack.PushConstant();
        }
        else
        {
            stack.PushConstant();
            stack.PushArgument(0);
        }

        var observe = typeof(Compiler).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name.Contains("g__ObserveComparisonPrecise|", StringComparison.Ordinal));
        object[] arguments = [compiler, stack];
        JitTls.Compiler = compiler;

        try
        {
            _ = observe.Invoke(null, arguments);

            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Observation, Is.EqualTo(CALLEE_BAD_ARGUMENT_NUMBER));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [Test]
    public static void PreciseUnaryBranchRejectsOutOfRangeArgumentSlot()
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var policy = new RecordingPolicy(compiler);
        var result = (InlineResult)RuntimeHelpers.GetUninitializedObject(typeof(InlineResult));
        var policyField = typeof(InlineResult).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("InlineResult policy field was not found.");
        policyField.SetValue(result, policy);
        compiler.compInlineResult = result;
        compiler.impInlineInfo = new InlineInfo {
            argCnt = 0,
            iciBlock = new BasicBlock(null, null),
        };
        var stack = new FgStack();
        stack.PushArgument(0);

        var observe = typeof(Compiler).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name.Contains("g__ObserveBranchPrecise|", StringComparison.Ordinal));
        object[] arguments = [compiler, stack];
        JitTls.Compiler = compiler;

        try
        {
            _ = observe.Invoke(null, arguments);

            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Observation, Is.EqualTo(CALLEE_BAD_ARGUMENT_NUMBER));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(0)]
    [TestCase(Globals.MAX_XCPTN_INDEX - 1)]
    public static unsafe void AvailableEhCapacityPreservesTheCatchRejection(int existingClauses)
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var result = (InlineResult)RuntimeHelpers.GetUninitializedObject(typeof(InlineResult));
        var policyField = typeof(InlineResult).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("InlineResult policy field was not found.");
        policyField.SetValue(result, new RecordingPolicy(compiler));
        compiler.compInlineResult = result;
        compiler.impInlineInfo = new InlineInfo { InlineRoot = compiler, iciBlock = new BasicBlock(null, null) };
        compiler.compHndBBtab = [];
        compiler.compHndBBtabCount = (ushort)existingClauses;
        compiler.opts.compInlineMethodsWithEH = true;
        compiler.compInlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));

        byte[] il = [0x00, 0xDE, 0x03, 0x26, 0xDE, 0x00, 0x2A];
        compiler.compInlineContext._ilSize = il.Length;
        CORINFO_METHOD_INFO methodInfo = default;
        compiler.info.compMethodInfo = &methodInfo;
        compiler.info.compXcptnsCount = 1;
        compiler.info.compILCodeSize = il.Length;
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        ICorJitInfo.Vtbl<ICorJitInfo> vtable = default;
        vtable.Base.Base.getEHinfo = &GetCatchClause;
        ICorJitInfo jitInfo = new() { lpVtbl = &vtable };
        compiler.info.compCompHnd = &jitInfo;
        JitTls.Compiler = compiler;

        try
        {
            fixed (byte* code = il)
            {
                compiler.info.compCode = code;
                compiler.fgFindBasicBlocks();
            }

            Assert.That(result.Observation, Is.EqualTo(CALLEE_HAS_EH));
            Assert.That(result.IsFailure, Is.True);
            Assert.That(compiler.compHndBBtabCount, Is.EqualTo(existingClauses));
            Assert.That(compiler.compHndBBtab, Is.Empty);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static unsafe void GetCatchClause(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* method,
        int index, CORINFO_EH_CLAUSE* clause)
    {
        *clause = new CORINFO_EH_CLAUSE { TryLength = 3, HandlerOffset = 3, HandlerLength = 3 };
    }

    private static IEnumerable<TestCaseData> ConstantScanCases()
    {
        yield return ScanCase("literal-branch", [0x17, 0x2D, 0, 0x2A], 0, CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("argument-branch", [0x02, 0x2D, 0, 0x2A], 0, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("constant-argument-branch", [0x02, 0x2D, 0, 0x2A], 1, CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("argument-and-literal", [0x02, 0x17, 0x5F, 0x2D, 0, 0x2A], 0,
            CALLEE_BINARY_EXRP_WITH_CNS, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("literal-and-argument", [0x17, 0x02, 0x5F, 0x2D, 0, 0x2A], 0,
            CALLEE_BINARY_EXRP_WITH_CNS, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("literal-add-literal", [0x17, 0x18, 0x58, 0x2D, 0, 0x2A], 0,
            CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("constant-argument-add-literal", [0x02, 0x17, 0x58, 0x2D, 0, 0x2A], 1,
            CALLSITE_FOLDABLE_EXPR, CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("literal-add-constant-argument", [0x17, 0x02, 0x58, 0x2D, 0, 0x2A], 1,
            CALLSITE_FOLDABLE_EXPR, CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("short-constant-argument-ceq", [0x0E, 0x04, 0x16, 0xFE, 0x01, 0x2A], 5, 1 << 4,
            CALLSITE_FOLDABLE_EXPR);
        yield return ScanCase("long-constant-argument-ceq", [0xFE, 0x09, 0x04, 0x00, 0x16, 0xFE, 0x01, 0x2A],
            5, 1 << 4, CALLSITE_FOLDABLE_EXPR);
        yield return ScanCase("argument-div-literal", [0x02, 0x17, 0x5B, 0x2D, 0, 0x2A], 0,
            CALLEE_BINARY_EXRP_WITH_CNS, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("argument-div-constant-argument", [0x02, 0x03, 0x5B, 0x2D, 0, 0x2A], 2,
            CALLEE_BINARY_EXRP_WITH_CNS, CALLSITE_DIV_BY_CNS, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("constant-arguments-div", [0x02, 0x03, 0x5B, 0x2D, 0, 0x2A], 3,
            CALLSITE_FOLDABLE_EXPR, CALLSITE_DIV_BY_CNS, CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("argument-ceq-literal", [0x02, 0x17, 0xFE, 0x01, 0x2D, 0, 0x2A], 0,
            CALLEE_BINARY_EXRP_WITH_CNS, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("literal-ceq-literal", [0x17, 0x18, 0xFE, 0x01, 0x2D, 0, 0x2A], 0,
            CALLSITE_FOLDABLE_BRANCH);
        yield return ScanCase("argument-beq-literal", [0x02, 0x17, 0x2E, 0, 0x2A], 0,
            CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("literal-beq-argument", [0x17, 0x02, 0x2E, 0, 0x2A], 0,
            CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("constant-arguments-beq", [0x02, 0x03, 0x2E, 0, 0x2A], 3,
            CALLSITE_FOLDABLE_BRANCH, CALLSITE_CONSTANT_ARG_FEEDS_TEST, CALLEE_ARG_FEEDS_CONSTANT_TEST);
        yield return ScanCase("arguments-beq", [0x02, 0x03, 0x2E, 0, 0x2A], 0, CALLEE_ARG_FEEDS_TEST);
        yield return ScanCase("length-beq-argument", [0x03, 0x8E, 0x02, 0x2E, 0, 0x2A], 0,
            CALLEE_ARG_FEEDS_RANGE_CHECK);
        yield return ScanCase("argument-beq-length", [0x02, 0x03, 0x8E, 0x2E, 0, 0x2A], 0,
            CALLEE_ARG_FEEDS_RANGE_CHECK);
        yield return ScanCase("array-load-does-not-preserve-argument", [0x02, 0x03, 0x90, 0x7D, 0, 0, 0, 0, 0x2A], 0,
            CALLEE_ARG_FEEDS_RANGE_CHECK);
        yield return ScanCase("array-store-does-not-preserve-argument",
            [0x02, 0x03, 0x04, 0x9C, 0x7D, 0, 0, 0, 0, 0x2A], 3, 0, CALLEE_ARG_FEEDS_RANGE_CHECK);
    }

    private static IEnumerable<TestCaseData> InvalidInlineVariableAccessCases()
    {
        yield return new TestCaseData(new byte[] { 0x02, 0x2A }, 0, CALLEE_BAD_ARGUMENT_NUMBER)
            .SetName("InvalidInlineScan_ldarg_0");
        yield return new TestCaseData(new byte[] { 0x0E, 0x01, 0x2A }, 1, CALLEE_BAD_ARGUMENT_NUMBER)
            .SetName("InvalidInlineScan_ldarg_s");
        yield return new TestCaseData(new byte[] { 0x10, 0x00, 0x2A }, 0, CALLEE_BAD_ARGUMENT_NUMBER)
            .SetName("InvalidInlineScan_starg_s");
        yield return new TestCaseData(new byte[] { 0x0F, 0x00, 0x2A }, 0, CALLEE_BAD_ARGUMENT_NUMBER)
            .SetName("InvalidInlineScan_ldarga_s");
        yield return new TestCaseData(new byte[] { 0x12, 0x00, 0x2A }, 0, CALLEE_BAD_LOCAL_NUMBER)
            .SetName("InvalidInlineScan_ldloca_s");
        yield return new TestCaseData(new byte[] { 0x13, 0x00, 0x2A }, 0, CALLEE_BAD_LOCAL_NUMBER)
            .SetName("InvalidInlineScan_stloc_s");
    }

    private static IEnumerable<TestCaseData> InvalidNonInlineVariableAccessCases()
    {
        yield return new TestCaseData(new byte[] { 0x10, 0x00, 0x2A }, 0)
            .SetName("InvalidNonInlineScan_starg_s");
        yield return new TestCaseData(new byte[] { 0x13, 0x00, 0x2A }, 0)
            .SetName("InvalidNonInlineScan_stloc_s");
    }

    private static bool s_filterEntryClause;
    private static bool s_filterOffsetAtEnd;
    private static CORINFO_EH_CLAUSE[] s_nestedFilterClauses = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static unsafe void GetEntryClause(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* method,
        int index, CORINFO_EH_CLAUSE* clause)
    {
        *clause = s_filterEntryClause
            ? new CORINFO_EH_CLAUSE {
                Flags = CORINFO_EH_CLAUSE_FILTER,
                TryOffset = 2,
                TryLength = 1,
                HandlerOffset = 1,
                HandlerLength = 1,
                FilterOffset = s_filterOffsetAtEnd ? 3 : 0,
            }
            : new CORINFO_EH_CLAUSE {
                TryOffset = 1,
                TryLength = 1,
                HandlerOffset = 0,
                HandlerLength = 1,
            };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static unsafe void GetNestedFilterClause(ICorJitInfo* self, CORINFO_METHOD_STRUCT_* method,
        int index, CORINFO_EH_CLAUSE* clause)
    {
        *clause = s_nestedFilterClauses[index];
    }

    private static TestCaseData ScanCase(string name, byte[] il, int invariantArgs, params InlineObservation[] expected)
    {
        return ScanCase(name, il, 2, invariantArgs, expected);
    }

    private static TestCaseData ScanCase(
        string name, byte[] il, int argCount, int invariantArgs, params InlineObservation[] expected)
    {
        return new TestCaseData(il, argCount, invariantArgs, expected).SetName($"PreciseConstantScan_{name}");
    }

    [TestCaseSource(nameof(ConstantScanCases))]
    public static unsafe void PreciseConstantScanPreservesNativeObservations(
        byte[] il, int argCount, int invariantArgs, InlineObservation[] expected)
    {
        using var jitTls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var policy = new RecordingPolicy(compiler);
        var result = (InlineResult)RuntimeHelpers.GetUninitializedObject(typeof(InlineResult));
        var policyField = typeof(InlineResult).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("InlineResult policy field was not found.");
        policyField.SetValue(result, policy);
        compiler.compInlineResult = result;
        compiler.compInlineContext = (InlineContext)RuntimeHelpers.GetUninitializedObject(typeof(InlineContext));
        compiler.compInlineContext._ilSize = il.Length;
        compiler.impInlineInfo = new InlineInfo {
            argCnt = argCount,
            iciBlock = new BasicBlock(null, null),
        };

        for (var argNum = 0; argNum < argCount; argNum++)
        {
            compiler.impInlineInfo.inlArgInfo[argNum].argIsInvariant = (invariantArgs & (1 << argNum)) != 0;
        }

        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        JitTls.Compiler = compiler;

        try
        {
            fixed (byte* code = il)
            {
                compiler.fgFindJumpTargets(code, il.Length, new BitArray(il.Length), makeInlineObservations: true);
            }

            var actual = policy.Observations.Where(observation => observation is
                CALLSITE_FOLDABLE_BRANCH or CALLSITE_CONSTANT_ARG_FEEDS_TEST or
                CALLSITE_FOLDABLE_EXPR or CALLSITE_DIV_BY_CNS or CALLEE_BINARY_EXRP_WITH_CNS or
                CALLEE_ARG_FEEDS_CONSTANT_TEST or CALLEE_ARG_FEEDS_RANGE_CHECK or CALLEE_ARG_FEEDS_TEST or
                CALLEE_ARG_STRUCT_FIELD_ACCESS);
            Assert.That(actual, Is.EqualTo(expected));
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [TestCase(NI_IsSupported_True, true, InlineObservation.CALLSITE_FOLDABLE_INTRINSIC)]
    [TestCase(NI_System_Runtime_CompilerServices_RuntimeHelpers_IsRuntimeAsync, true, InlineObservation.CALLSITE_FOLDABLE_INTRINSIC)]
    [TestCase(NI_SRCS_UNSAFE_SizeOf, true, InlineObservation.CALLSITE_FOLDABLE_INTRINSIC)]
    [TestCase(NI_SRCS_UNSAFE_Add, true, InlineObservation.CALLSITE_FOLDABLE_INTRINSIC)]
    [TestCase(NI_SRCS_UNSAFE_IsNullRef, true, InlineObservation.CALLSITE_FOLDABLE_INTRINSIC)]
    [TestCase(NI_Throw_PlatformNotSupportedException, false, InlineObservation.CALLEE_THROW_BLOCK)]
    public static void IntrinsicObservationsPreserveNativeStackAndClassification(
        NamedIntrinsic intrinsic, bool returnsConstant, InlineObservation expectedObservation)
    {
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        var policy = new RecordingPolicy(compiler);
        var result = (InlineResult)RuntimeHelpers.GetUninitializedObject(typeof(InlineResult));
        var policyField = typeof(InlineResult).GetField("_policy", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("InlineResult policy field was not found.");
        policyField.SetValue(result, policy);
        compiler.compInlineResult = result;

        var stack = new FgStack();
        stack.PushConstant();
        stack.PushConstant();

        var observe = typeof(Compiler).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name.Contains("g__ObserveNamedIntrinsicPrecise|", StringComparison.Ordinal));
        object[] arguments = [compiler, intrinsic, stack];
        _ = observe.Invoke(null, arguments);
        stack = (FgStack)arguments[2];

        InlineObservation[] expected = [expectedObservation];
        Assert.Multiple(() => {
            Assert.That(FgStack.IsConstant(stack.Top()), Is.EqualTo(returnsConstant));
            Assert.That(policy.Observations, Is.EqualTo(expected));
        });
    }

    private sealed class RecordingPolicy : DefaultPolicy
    {
        public RecordingPolicy(Compiler compiler) : base(compiler, isPrejitRoot: false)
        {
            _decision = InlineDecision.CANDIDATE;
            _observation = CALLEE_BELOW_ALWAYS_INLINE_SIZE;
        }

        public override bool RequiresPreciseScan => true;

        public List<InlineObservation> Observations { get; } = [];

        public override void NoteBool(InlineObservation observation, bool value)
        {
            if (value)
            {
                Observations.Add(observation);
            }
        }

        public override void NoteInt(InlineObservation observation, int value) { }

        public override void NoteDouble(InlineObservation observation, double value) { }
    }
}
