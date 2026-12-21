// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using static RyuJitSharp.BasicBlockFlags;
using static RyuJitSharp.BBKinds;
using static RyuJitSharp.CorInfoHelpFunc;
using static RyuJitSharp.GenTreeCallFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.gtCallTypes;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class ReadyToRunProfileInstrumentationTargetTests
{
    [Test]
    public static void InterfaceHistogramUsesLongCountsAndNormalCandidateDiscovery()
    {
        Assume.That(Configuration.TARGET_WASM && Configuration.FEATURE_R2R_PGO);

        var previousConfig = JitConfig;
        JitConfig = default;
        ClassProfiling(ref JitConfig) = 1;
        Collect64BitCounts(ref JitConfig) = 1;
        try
        {
            WithCompiler(compiler => {
                compiler.compInitCollect64BitCounts();
                Assert.That(compiler.opts.compCollect64BitCounts, Is.True);

                compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_AOT);
                compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_PGO_INSTR);
                compiler.opts.jitFlags->Set(JitFlags.JIT_FLAG_PGO_OPT);
                compiler.eeInfo.targetAbi = CORINFO_RUNTIME_ABI.CORINFO_CORECLR_ABI;
                compiler.eeInfoInitialized = true;
                compiler.compInitCollect64BitCounts();
                Assert.That(compiler.opts.compCollect64BitCounts, Is.True);

                var block = BasicBlock.New(compiler, BBJ_RETURN);
                block.SetFlags(BBF_IMPORTED);
                compiler.fgFirstBB = block;
                compiler.fgLastBB = block;
                compiler.compCurBB = block;

                var lookup = compiler.gtNewHelperCallNode(TYP_I_IMPL, CORINFO_HELP_VIRTUAL_FUNC_PTR);
                lookup._callMoreFlags |= GTF_CALL_M_LDVIRTFTN_INTERFACE;
                var call = compiler.gtNewCallNode(TYP_REF, CT_INDIRECT, null);
                call.ControlExpr = lookup;
                _ = call.Args.PushBack(NewCallArg.CreateForPrimitive(compiler.gtNewLclvNode(TYP_REF, 0))
                    .WithWellKnownArg(WellKnownArg.ThisPointer));

                CORINFO_CALL_INFO callInfo = default;
                callInfo.classFlags = CorInfoFlag.CORINFO_FLG_INTERFACE;
                compiler.impMarkR2RInterfaceLdvirtftn(call, callInfo);
                Assert.That(call.IsR2RInterfaceLdvirtftn, Is.True);
                Assert.That(call.IsDevirtualizationCandidate(compiler), Is.True);

                compiler.impConsiderCallProbe(call, 37);
                Assert.That(call._handleHistogramProfileCandidateInfo!.ilOffset, Is.EqualTo(37));
                Assert.That(compiler.compClassifyGDVProbeType(call),
                    Is.EqualTo(Compiler.GDVProbeType.ClassProfile));
                Assert.That(block.HasFlag(BBF_MAY_HAVE_HISTOGRAM_PROFILE), Is.True);
                compiler.fgInsertStmtAtEnd(block, compiler.gtNewStmt(call));

                var instrumentor = new HandleHistogramProbeInstrumentor(compiler);
                var schema = new List<ICorJitInfo.PgoInstrumentationSchema>();
                instrumentor.BuildSchemaElements(block, schema);

                Assert.That(schema, Has.Count.EqualTo(2));
                Assert.That(schema[0].InstrumentationKind,
                    Is.EqualTo(ICorJitInfo.PgoInstrumentationKind.HandleHistogramLongCount));
                Assert.That(schema[1].InstrumentationKind,
                    Is.EqualTo(ICorJitInfo.PgoInstrumentationKind.HandleHistogramTypes));
                Assert.That(schema[0].Other,
                    Is.EqualTo(ICorJitInfo.HandleHistogram32.CLASS_FLAG |
                        ICorJitInfo.HandleHistogram32.INTERFACE_FLAG));

                var tableOffset = (int)Marshal.OffsetOf<ICorJitInfo.HandleHistogram64>(
                    nameof(ICorJitInfo.HandleHistogram64.HandleTable));
                var buffer = stackalloc byte[512];
                var profileMemory = (byte*)Unsafe.AsPointer(ref buffer[0]);
                var profileCell = stackalloc nint[1];
                profileCell[0] = (nint)profileMemory;
                var count = schema[0];
                count.Offset = 16;
                schema[0] = count;
                var table = schema[1];
                table.Offset = count.Offset + tableOffset;
                schema[1] = table;

                instrumentor.Instrument(block, schema, (byte*)profileCell);
                Assert.That(instrumentor.InstrCount, Is.EqualTo(1));

                var instrumentedThis = call.Args.ThisArg!.EarlyNode!;
                Assert.That(instrumentedThis.Oper, Is.EqualTo(GT_COMMA));
                var profileCall = instrumentedThis.AsOp().Op2.AsOp().Op1.AsCall();
                Assert.That(profileCall.HelperNum, Is.EqualTo(CORINFO_HELP_CLASSPROFILE64));
                var profileAddress = profileCall.Args.GetArgByIndex(1)!.Node.AsOp();
                Assert.That(profileAddress.Oper, Is.EqualTo(GT_ADD));
                Assert.That(profileAddress.Op1.AsIndir().Addr.AsIntCon().IconValue,
                    Is.EqualTo(Configuration.TARGET_64BIT ? (nint)profileCell : unchecked((nint)(int)(nint)profileCell)));
                Assert.That(profileAddress.Op2.AsIntCon().IconValue, Is.EqualTo((nint)16));

                compiler.eeInfo.targetAbi = CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI;
                Assert.That(compiler.compClassifyGDVProbeType(call), Is.EqualTo(Compiler.GDVProbeType.None));
            });
        }
        finally
        {
            JitConfig = previousConfig;
        }
    }

    [Test]
    public static void RandomizedWideCountsFollowTargetBitnessOnWasm()
    {
        Assume.That(Configuration.TARGET_WASM && Configuration.DEBUG);

        var previousConfig = JitConfig;
        JitConfig = default;
        Collect64BitCounts(ref JitConfig) = 0;
        RandomlyCollect64BitCounts(ref JitConfig) = 1;
        try
        {
            WithCompiler(compiler => {
                compiler.info.compFullName = "WasmProfileTest";
                compiler.compInitCollect64BitCounts();
                var expected = Configuration.TARGET_64BIT &&
                    new CLRRandom(compiler.info.compMethodHash() ^ 1 ^ 0x3485E20E).Next(2) == 0;
                Assert.That(compiler.opts.compCollect64BitCounts, Is.EqualTo(expected));
            });
        }
        finally
        {
            JitConfig = previousConfig;
        }
    }

    private static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(false);
        compiler.lvaTable = [
            new LclVarDsc { Type = TYP_INT }, new LclVarDsc { Type = TYP_INT }, new LclVarDsc { Type = TYP_INT }
        ];
        compiler.lvaCount = 3;
        compiler.compHndBBtab = [];
        compiler.fgNodeThreading = NodeThreading.None;
        compiler.fgPredsComputed = true;
        compiler.fgPgoConsistent = true;
        TestConfiguration.EnableSafeBasicBlockCreation(compiler);
        TestConfiguration.EnableSafeFlowEdgeCreation(compiler);
        JitTls.Compiler = compiler;
        compiler.codeGen = new CodeGen(compiler);

        try
        {
            action(compiler);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_jitClassProfiling")]
    private static extern ref int ClassProfiling(ref JitConfigValues config);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_jitCollect64BitCounts")]
    private static extern ref int Collect64BitCounts(ref JitConfigValues config);

    private static ref int RandomlyCollect64BitCounts(ref JitConfigValues config)
        => ref TestConfiguration.GetJitConfigDebugDataForWrite(ref config)._jitRandomlyCollect64BitCounts;
}
