// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using static RyuJitSharp.ICorJitInfo;

namespace RyuJitSharp;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The timing proxy lifetime is scoped to CILJit.compileMethod and disposed in its finally block.")]
public partial class Compiler
{
    private unsafe PatchpointInfo* _ownedPatchpointInfo;

    private Dictionary<CorInfoHelpFunc, CORINFO_CONST_LOOKUP>? _helperFunctionLookupCache;

    /// <summary>Always present</summary>
    public InlineContext? compInlineContext;

    public List<ICorDebugInfo.AsyncSuspensionPoint>? compSuspensionPoints;

    public List<ICorDebugInfo.AsyncContinuationVarInfo>? compAsyncVars;

    // Things that MAY belong either in CodeGen or CodeGenContext

    public FuncInfoDsc[] compFuncInfos = [];

    public ushort compCurrFuncIdx;

    public ushort compFuncInfoCount;

    public ushort[]? compVMClauseOrderToEHTabOrder;

    public ushort[]? compEHTabOrderToVMClauseOrder;

    /// <summary>current live variables</summary>
    public VARSET_TP compCurLife = [];

    /// <summary>node after which compCurLife has been computed</summary>
    public GenTree? compCurLifeTree;

    /// <summary>The result of importing the inlinee method.</summary>
    public InlineResult? compInlineResult;

    // <summary>If true, mark every method as CORINFO_FLG_FORCEINLINE</summary>
    public bool compDoAggressiveInlining;

    // <summary>Does the method do a JMP</summary>
    public bool compJmpOpUsed;

    // <summary>Does the method use TYP_LONG</summary>
    public bool compLongUsed;

    // <summary>Does the method use TYP_FLOAT or TYP_DOUBLE</summary>
    public bool compFloatingPointUsed;

    // <summary>Does the method do a tailcall</summary>
    public bool compTailCallUsed;

    // <summary>Does the method IL have tail. prefix</summary>
    public bool compTailPrefixSeen;

    // <summary>Does the method IL have localloc opcode</summary>
    public bool compLocallocSeen;

    // <summary>Does the method use localloc.</summary>
    public bool compLocallocUsed;

    // <summary>Does the method have an optimized localloc</summary>
    public bool compLocallocOptimized;

    // <summary>Does the method use GT_QMARK/GT_COLON</summary>
    public bool compQmarkUsed;

    // <summary>Is it allowed to use a GT_QMARK/GT_COLON node.</summary>
    public bool compQmarkRationalized;

    // <summary>Does the method (or some inlinee) have a lexically backwards jump?</summary>
    public bool compHasBackwardJump;

    // <summary>Does the method have a lexically backwards jump in a handler?</summary>
    public bool compHasBackwardJumpInHandler;

    // <summary>Codegen initially was Tier0 but jit switched to FullOpts</summary>
    public bool compSwitchedToOptimized;

    // <summary>Codegen initially was Tier1/FullOpts but jit switched to MinOpts</summary>
    public bool compSwitchedToMinOpts;

    // <summary>There are vars with lvSuppressedZeroInit set</summary>
    public bool compSuppressedZeroInit;

    // <summary>Does the method have Convert Mask To Vector nodes.</summary>
    public bool compMaskConvertUsed;

    // <summary>There is a call to a THROW_HELPER for the compiled method.</summary>
    public bool compUsesThrowHelper;

    // NOTE: These values are only reliable after the importing is completely finished.

    public bool compPostImportationCleanupDone;

    public bool compRegAllocDone;

    public bool compRationalIRForm;

    public bool compGeneratingUnwindProlog;

    public bool compGeneratingUnwindEpilog;

    /// <summary>There is an unsafe buffer (or localloc) on the stack.</summary>
    public bool compNeedsGSSecurityCookie;

    /// <summary>There is an unsafe buffer on the stack, reorder locals and make local copies of susceptible parameters to avoid buffer overrun attacks through locals/params</summary>
    public bool compGSReorderStackLayout;

    public string? compGSSecurityCheckBlocker
    {
        get
        {
            return Configuration.DEBUG ? GetDebugData().GSSecurityCheckBlocker : null;
        }

        private set
        {
            if (!Configuration.DEBUG)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.GSSecurityBlockerDiagnosticsAreOnlyAvailableInDebugBuilds);
                return;
            }

            GetDebugData().GSSecurityCheckBlocker = value;
        }
    }

    public ref InlineArrayCompilerStressCount<byte> compActiveStressModes => ref GetDebugData().CompActiveStressModes;

    /// <summary>ABI return type descriptor for the method</summary>
    public ReturnTypeDesc compRetTypeDesc;

    /// <summary>to produce unique label names</summary>
    internal int compGenTreeID
    {
        get
        {
            return JitTls.GetCompGenTreeID(this);
        }

        set
        {
            JitTls.SetCompGenTreeID(this, value);
        }
    }

    public int compStatementID;

    public int compBasicBlockID;

    public int compMethodID;

    /// <summary>the current basic block in process</summary>
    public BasicBlock? compCurBB;

    /// <summary>the current statement in process</summary>
    public Statement? compCurStmt;

    /// <summary>the current tree in process</summary>
    public GenTree? compCurTree;

    // The following is used to create the 'method JIT info' block.

    public nint compInfoBlkSize;

    public unsafe byte* compInfoBlkAddr;

    /// <summary>array of EH data</summary>
    public EHblkDsc[] compHndBBtab = [];

    /// <summary>element count of used elements in EH data array</summary>
    public ushort compHndBBtabCount;

    /// <summary>unique ID for EH data array entries</summary>
    public ushort compEHID;

    /// <summary>secObject+lclBlk+locals+temps</summary>
    /// <remarks>keeps track of how many bytes of local frame space we've grabbed so far in the current function, and how many argument bytes we need to pop when we return.</remarks>
    public int compLclFrameSize;

    /// <summary>Count of callee-saved regs we pushed in the prolog.</summary>
    /// <remarks>
    ///   <para>Does not include EBP for IsFramePointerUsed and double-aligned frames.</para>
    ///   <para>In case of Amd64 this doesn't include float regs saved on stack.</para>
    /// </remarks>
    public int compCalleeRegsPushed = Configuration.HAS_FIXED_REGISTER_SET ? -1 : 0;

    /// <summary>Mask of callee saved float regs on stack.</summary>
    public regMask compCalleeFPRegsSavedMask;

    public FrameInfo compFrameInfo;

    // Map to keep variables' scope indexed by varNum containing it's scope dscs at the index.
    public VarNumToScopeDscMap? compVarScopeMap;

    /// <summary>List has the offsets where variables enter scope, sorted by instr offset</summary>
    private int[] compEnterScopeIndices = [];

    public ref VarScopeDsc compEnterScopeList(int index) => ref info.compVarScopes[compEnterScopeIndices[index]];

    public bool compMethodRequiresPInvokeFrame => info.compUnmanagedCallCountWithGCTransition > 0;

    public bool compShouldPoisonFrame()
    {
        if (Configuration.FEATURE_ON_STACK_REPLACEMENT && opts.IsOSR)
        {
            return false;
        }
        return !info.compInitMem && opts.compDbgCode;
    }

    // Match the VM's exclusion of IL stubs, including when hooks are stressed.
    public unsafe bool compIsProfilerHookNeeded
        => Configuration.PROFILING_SUPPORTED &&
            (compProfilerHookNeeded || (opts.compJitELTHookEnabled && !opts.jitFlags->IsSet(JitFlags.JIT_FLAG_IL_STUB)));

    public int compNextEnterScopeIndex;

    /// <summary>List has the offsets where variables go out of scope, sorted by instr offset</summary>
    private int[] compExitScopeIndices = [];

    public ref VarScopeDsc compExitScopeList(int index) => ref info.compVarScopes[compExitScopeIndices[index]];

    public int compNextExitScopeIndex;

    protected internal int compMaxUncheckedOffsetForNullObject;

    // Data required for generating profiler Enter/Leave/TailCall hooks

    /// <summary>Whether profiler Enter/Leave/TailCall hook needs to be generated for the method</summary>
    protected internal bool compProfilerHookNeeded;

    /// <summary>Profiler handle of the method being compiled. Passed as param to ELT callbacks</summary>
    protected internal unsafe void* compProfilerMethHnd;

    /// <summary>Whether compProfilerHandle is pointer to the handle or is an actual handle</summary>
    protected internal bool compProfilerMethHndIndirected;

    /// <summary>Timer data structure (by phases) for current compilation.</summary>
    private unsafe JitTimer? compJitTimer;

    /// <summary>Summary of the Timer information for the whole run.</summary>
    /// <summary>If a log file for JIT time is desired, filename to write it to.</summary>
    private static nint compJitTimeLogFilename;

    private WrapICorJitInfo? _wrapICorJitInfo;

    /// <summary>If a log file for per-function information is required, this is the filename to write it to.</summary>
    public static nint compJitFuncInfoFilename;

    /// <summary>If a log file for per-function information is required, this is the stream to write to.</summary>
    public static StreamWriter? compJitFuncInfoFile;

    // Switching between size & speed has measurable throughput impact
    // (3.5% on AOT CoreLib when measured). It used to be enabled for
    // DEBUG, but should generate identical code between CHK & RET builds,
    // so that's not acceptable.
    // TODO-Throughput: Figure out what to do about size vs. speed & throughput.
    //                  Investigate the cause of the throughput regression.
    public codeOptimize compCodeOpt => BLENDED_CODE;

    [MemberNotNullWhen(true, nameof(impInlineInfo), nameof(compInlineResult))]
    public bool compDonotInline
    {
        get
        {
            if (compIsForInlining)
            {
                assert(compInlineResult is not null);
                return compInlineResult.IsFailure;
            }
            else
            {
                return false;
            }
        }
    }

    public bool compEnregLocals => (opts.compFlags & CLFLG_REGVAR) != 0;

    public bool compEnregStructLocals => JitConfig.JitEnregStructLocals != 0;

    public unsafe bool compIsAsync => opts.jitFlags->IsSet(JitFlags.JIT_FLAG_ASYNC);

    public unsafe bool compIsAsyncVersion => (info.compMethodInfo->options & CORINFO_ASYNC_VERSION) != 0;

    /// <summary>Returns true if the compiler instance is created for inlining.</summary>
    [MemberNotNullWhen(true, nameof(impInlineInfo), nameof(compInlineResult))]
    [MemberNotNullWhen(false, nameof(codeGen), nameof(_inlineStrategy))]
    public bool compIsForInlining => impInlineInfo is not null;

    /// <summary>Does this method return a multi-reg value?</summary>
    public bool compMethodReturnsMultiRegRetType => compRetTypeDesc.IsMultiRegRetType;

    /// <summary>Whether the method returns a value, including a return-buffer address when required by the ABI.</summary>
    public bool compMethodHasRetVal
        => info.compRetBuffArg != BAD_VAR_NUM ? compMethodReturnsRetBufAddr : info.compRetType != TYP_VOID;

    /// <summary>Returns true if the method being compiled returns RetBuf addr as its return value</summary>
    /// <remarks>
    ///   <para>There are cases where implicit RetBuf argument should be explicitly returned in a register.</para>
    ///   <para>In such cases the return type is changed to TYP_BYREF and appropriate IR is generated.</para>
    /// </remarks>
    public bool compMethodReturnsRetBufAddr
    {
        get
        {
            // 1. on x64 Windows and Unix the address of RetBuf needs to be returned by
            //    methods with hidden RetBufArg in RAX. In such case GT_RETURN is of TYP_BYREF,
            //    returning the address of RetBuf.
            if (Configuration.TARGET_AMD64)
            {
                return info.compRetBuffArg != BAD_VAR_NUM;
            }

            // 2. Profiler Leave callback expects the address of retbuf as return value for
            //    methods with hidden RetBuf argument.  impReturnInstruction() when profiler
            //    callbacks are needed creates GT_RETURN(TYP_BYREF, op1 = Addr of RetBuf) for
            //    methods with hidden RetBufArg.
            if (compIsProfilerHookNeeded)
            {
                return info.compRetBuffArg is not BAD_VAR_NUM;
            }
            if (Configuration.TARGET_ARM64 && TargetOS.IsWindows)
            {
                // 3. Windows ARM64 native instance calling convention requires the address of RetBuff to be returned in x0.

                if (callConvIsInstanceMethodCallConv(info.compCallConv))
                {
                    return info.compRetBuffArg is not BAD_VAR_NUM;
                }
            }
            else if (Configuration.TARGET_X86 && (info.compCallConv is not CorInfoCallConvExtension.Managed))
            {
                // 4. x86 unmanaged calling conventions require the address of RetBuff to be returned in eax.
                return info.compRetBuffArg is not BAD_VAR_NUM;
            }

            return false;
        }
    }

    // Object stack allocation takes the address of locals around suspension points. Disable entirely under async for now.
    public bool compObjectStackAllocation => !compIsAsync && (JitConfig.JitObjectStackAllocation != 0);

    /// <summary>get a string describing PGO source</summary>
    public string compPgoSourceName => fgPgoSource switch {
        PgoSource.Unknown => "Unknown PGO",
        PgoSource.Static => "Static PGO",
        PgoSource.Dynamic => "Dynamic PGO",
        PgoSource.Blend => "Blended PGO",
        PgoSource.Text => "Textual PGO",
        PgoSource.IBC => "Classic IBC",
        PgoSource.Sampling => "Sample-based PGO",
        PgoSource.Synthesis => "Synthesized PGO",
        _ => "Unknown PGO",
    };

    /// <summary>Should we actually fire the noway assert body and the exception handler?</summary>
    /// <returns></returns>
    /// <remarks>In min opts, we don't want the noway assert to go through the exception path. Instead we want it to just silently go through codegen for compat reasons.</remarks>
    public bool compShouldThrowOnNoway => !MinOpts;

    /// <summary>get a string describing jitstress capability for this method</summary>
    /// <remarks>Returns an empty string if stress is not enabled, else a string describing if this method is subject to stress or is excluded by name or hash.</remarks>
    public unsafe string compStressMessage
    {
        get
        {
            var stressMessage = "";

            if (Configuration.DEBUG && ((JitConfig.JitStressModeNames is not null) || (JitStressLevel > 0)))
            {
                // Is the method being jitted excluded from stress via range?
                if (compAllowStress)
                {
                    // Not excluded -- stress can happen
                    stressMessage = " JitStress";
                }
                else
                {
                    stressMessage = " NoJitStress";
                }
            }

            return stressMessage;
        }
    }

    public unsafe bool compTailCallStress
    {
        get
        {
            return Configuration.DEBUG &&
                   !opts.jitFlags->IsSet(JitFlags.JIT_FLAG_IL_STUB) &&
                   !compIsAsync &&
                   ((JitConfig.TailcallStress is not 0) || compStressCompile(STRESS_TAILCALL, 5));
        }
    }

    /// <summary>Classify the type of GDV probe to use for a call site.</summary>
    /// <param name="call">The call</param>
    /// <returns>The type of probe to use.</returns>
    public unsafe GDVProbeType compClassifyGDVProbeType(GenTreeCall call)
    {
        if (!opts.jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_INSTR))
        {
            return GDVProbeType.None;
        }

        var createTypeHistogram = false;

        if (JitConfig.JitClassProfiling > 0)
        {
            createTypeHistogram = call.IsVirtualStub || call.IsVirtualVtable ||
                call.IsR2RInterfaceLdvirtftn || call.IsGenericVirtual(this);

            // Cast helpers may conditionally (depending on whether the class is
            // exact or not) have probes. For those helpers we do not use this
            // function to classify the probe type until after we have decided on
            // whether we probe them or not.
            createTypeHistogram = createTypeHistogram || (impIsCastHelperEligibleForClassProbe(call) && (call._handleHistogramProfileCandidateInfo is not null));
        }

        var createDelegateHistogram = (JitConfig.JitDelegateProfiling > 0) && call.IsDelegateInvoke;
        if (IsAot)
        {
            if (!compR2RPgoInstrumentation())
            {
                return GDVProbeType.None;
            }

            return createDelegateHistogram ? GDVProbeType.MethodProfile
                : createTypeHistogram ? GDVProbeType.ClassProfile : GDVProbeType.None;
        }

        var createMethodHistogram = createDelegateHistogram ||
                                    ((JitConfig.JitVTableProfiling > 0) && call.IsVirtualVtable) ||
                                    ((JitConfig.JitGenericVirtualProfiling > 0) && createTypeHistogram &&
                                     call.IsGenericVirtual(this));

        if (createTypeHistogram)
        {
            return createMethodHistogram ? GDVProbeType.MethodAndClassProfile : GDVProbeType.ClassProfile;
        }

        if (createMethodHistogram)
        {
            return GDVProbeType.MethodProfile;
        }

        return GDVProbeType.None;
    }

    public static void compDisplayStaticSizes()
    {
        if (Configuration.MEASURE_NODE_SIZE)
        {
            GenTree.DumpNodeSizes();
        }

        if (Configuration.EMITTER_STATS)
        {
            emitterStaticStats();
        }
    }

    [System.Diagnostics.Conditional("DEBUG")]
    public unsafe void compDispLocalVars()
    {
        jitprintf($"info.compVarScopesCount = {info.compVarScopesCount}\n");

        if (info.compVarScopesCount > 0)
        {
            jitprintf("    \tVarNum \tLVNum \t      Name \tBeg \tEnd\n");
        }

        var varScopes = info.compVarScopes.AsSpan(0, info.compVarScopesCount);

        for (var i = 0; i < varScopes.Length; i++)
        {
            ref var varScope = ref varScopes[i];
            var name = GetVarScopeName(i) ?? "UNKNOWN";
            jitprintf($"{i,2}: \t{varScope.vsdVarNum:X2}h \t{varScope.vsdLVnum:X2}h \t{name,10} \t{varScope.vsdLifeBeg:X3}h   \t{varScope.vsdLifeEnd:X3}h\n");
        }
    }

    /// <summary>Components used by the compiler may write unit test suites, and have them run within this method.</summary>
    /// <remarks>
    ///   <para>They will be run only once per process, and only in debug (Perhaps should be under the control of a DOTNET_ flag.)</para>
    ///   <para>These should fail by asserting.</para>
    /// </remarks>
    [System.Diagnostics.Conditional("DEBUG")]
    public void compDoComponentUnitTestsOnce()
    {
        if (JitConfig.RunComponentUnitTests == 0)
        {
            return;
        }

        if (!DebugData.s_didComponentUnitTests)
        {
            DebugData.s_didComponentUnitTests = true;
            ValueNumStore.RunTests(this);
            BitSetSupport.TestSuite(this);
        }
    }

    /// <summary>One-time initialization.</summary>
    public static void compStartup()
    {
        if (Configuration.DISPLAY_SIZES)
        {
            Globals.CodeSizeStatisticsData.grossVMsize =
                Globals.CodeSizeStatisticsData.grossNCsize =
                Globals.CodeSizeStatisticsData.totalNCsize = 0;
        }

        // Initialize the table of tree node sizes
        GenTree.InitNodeSize();

        if (Configuration.JIT32_GCENCODER)
        {
            // Initialize the GC encoder lookup table
            GCInfo.gcInitEncoderLookupTable();
        }

        // Initialize the emitter
        Emitter.emitInit();

        // Static vars of ValueNumStore
        ValueNumStore.ValidateValueNumStoreStatics();

        compDisplayStaticSizes();
    }

    internal void DisposeClrApiTimingProxy()
    {
        _wrapICorJitInfo?.Dispose();
        _wrapICorJitInfo = null;
    }

    internal unsafe void InitializeClrApiTimingProxy()
    {
        if (JitConfig.JitEECallTimingInfo is 0)
        {
            return;
        }

        _wrapICorJitInfo = new WrapICorJitInfo(this, info.compCompHnd);
        _wrapICorJitInfo.Install();
    }

    private static bool s_checkedForJitTimeLog;

    private unsafe void InitializeJitTimer()
    {
        if ((compJitTimeLogFilename is not 0) || (JitConfig.JitTimeLogCsv is not null) || (JitConfig.JitEECallTimingInfo is not 0))
        {
            compJitTimer = new JitTimer(info.compMethodInfo->ILCodeSize);
        }
    }

    public unsafe CorJitResult compCompileAfterInit(CORINFO_MODULE_HANDLE moduleHandle, out void* methodCodePtr, out int methodCodeSize, JitFlags* jitFlags)
    {
        // compInit should have set these already.
        noway_assert(info.compMethodInfo is not null);
        noway_assert(info.compCompHnd is not null);
        noway_assert(info.compMethodHnd is not null);

        if (Configuration.FEATURE_JIT_METHOD_PERF)
        {
            if (!s_checkedForJitTimeLog)
            {
                _ = Interlocked.CompareExchange(ref compJitTimeLogFilename, (nint)(JitConfig.JitTimeLogFile), comparand: 0);

                // At a process or module boundary clear the file and start afresh.
                JitTimer.PrintCsvHeader();

                s_checkedForJitTimeLog = true;
            }

            InitializeJitTimer();
        }

        if (Configuration.FUNC_INFO_LOGGING)
        {
            var pTmpJitFuncInfoFilenameUtf8 = JitConfig.JitFuncInfoFile;

            if (pTmpJitFuncInfoFilenameUtf8 is not null)
            {
                var pOldFuncInfoFileNameUtf8 = (byte*)(Interlocked.CompareExchange(ref compJitFuncInfoFilename, (nint)(pTmpJitFuncInfoFilenameUtf8), 0));

                if (pOldFuncInfoFileNameUtf8 is null)
                {
                    var tmpJitFuncInfoFilenameUtf8 = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(pTmpJitFuncInfoFilenameUtf8);
                    var tmpJitFuncInfoFilename = Encoding.UTF8.GetString(tmpJitFuncInfoFilenameUtf8);

                    assert(compJitFuncInfoFile is null);
                    compJitFuncInfoFile = new JitTextWriter(tmpJitFuncInfoFilename, append: true);
                }
            }
        }

        // if (s_compMethodsCount==0) setvbuf(jitstdout(), null, _IONBF, 0);

        if (compIsForInlining)
        {
            jitFlags->Clear(JitFlags.JIT_FLAG_OSR);
            info.compILEntry = 0;
            info.compPatchpointInfo = null;
        }
        else if (jitFlags->IsSet(JitFlags.JIT_FLAG_OSR))
        {
            // Fetch OSR info from the runtime
            fixed (int* pILEntry = &info.compILEntry)
            {
                info.compPatchpointInfo = info.compCompHnd->getOSRInfo(pILEntry);
            }
            assert(info.compPatchpointInfo is not null);
        }

        // If we are not compiling for a matched VM, then we are getting JIT flags that don't match our target
        // architecture. The two main examples here are an ARM targeting altjit hosted on x86 and an ARM64
        // targeting altjit hosted on x64. (Though with cross-bitness work, the host doesn't necessarily need
        // to be of the same bitness.) In these cases, we need to fix up the JIT flags to be appropriate for
        // the target, as the VM's expected target may overlap bit flags with different meaning to our target.
        // Note that it might be better to do this immediately when setting the JIT flags in CILJit.compileMethod()
        // (when JitFlags.SetFromFlags() is called), but this is close enough. (To move this logic to
        // CILJit.compileMethod() would require moving the info.compMatchedVM computation there as well.)
        //
        // We additionally want to do this for AltJit so that we can validate ISAs that the underlying CPU may
        // not support directly. Doing this check later, after opts.altJit has been initialized might be better
        // but it requires moving the whole set of logic down into compCompileHelper after compInitOptions has
        // run and we're going to end up exiting early if JIT_FLAG_ALT_JIT and opts.altJit don't match anyways

        var enableAvailableIsas = !info.compMatchedVM;

        if (Configuration.DEBUG && jitFlags->IsSet(JitFlags.JIT_FLAG_ALT_JIT) && (JitConfig.RunAltJitCode == 0))
        {
            enableAvailableIsas = true;
        }

        if (enableAvailableIsas)
        {
            var currentInstructionSetFlags = jitFlags->GetInstructionSetFlags();
            Unsafe.SkipInit(out CORINFO_InstructionSetFlags instructionSetFlags);

            // We need to assume, by default, that all flags coming from the VM are invalid.
            instructionSetFlags.Reset();

            // We then add each available instruction set for the target architecture provided
            // that the corresponding JitConfig switch hasn't explicitly asked for it to be
            // disabled. This allows us to default to "everything" supported for altjit scenarios
            // while also still allowing instruction set opt-out providing users with the ability
            // to, for example, see and debug ARM64 codegen for any desired CPU configuration without
            // needing to have the hardware in question.

            if (Configuration.TARGET_ARM64)
            {
                if (info.compMatchedVM)
                {
                    // Keep the existing VectorT* ISAs.
                    if (currentInstructionSetFlags.HasInstructionSet(InstructionSet_VectorT128))
                    {
                        instructionSetFlags.AddInstructionSet(InstructionSet_VectorT128);
                    }

                    if (Configuration.DEBUG && (JitConfig.JitUseScalableVectorT != 0) &&
                        currentInstructionSetFlags.HasInstructionSet(InstructionSet_VectorT))
                    {
                        // Vector<T> will use SVE instead of NEON.
                        instructionSetFlags.RemoveInstructionSet(InstructionSet_VectorT128);
                        instructionSetFlags.AddInstructionSet(InstructionSet_VectorT);
                    }
                }

                instructionSetFlags.AddInstructionSet(InstructionSet_ArmBase);
                instructionSetFlags.AddInstructionSet(InstructionSet_AdvSimd);

                if (JitConfig.EnableArm64Aes != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Aes);
                }

                if (JitConfig.EnableArm64Crc32 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Crc32);
                }

                if (JitConfig.EnableArm64Cssc != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Cssc);
                }

                if (JitConfig.EnableArm64Dp != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Dp);
                }

                if (JitConfig.EnableArm64Rdm != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Rdm);
                }

                if (JitConfig.EnableArm64Fp16 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Fp16);
                }

                if (JitConfig.EnableArm64Sha1 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Sha1);
                }

                if (JitConfig.EnableArm64Sha256 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Sha256);
                }

                if (JitConfig.EnableArm64Atomics != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Atomics);
                }

                if (JitConfig.EnableArm64Dczva != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Dczva);
                }

                if (JitConfig.EnableArm64Sve != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Sve);
                }

                if (JitConfig.EnableArm64Sve2 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Sve2);
                }

                if (JitConfig.EnableArm64Sha3 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Sha3);
                }

                if (JitConfig.EnableArm64Sm4 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Sm4);
                }

                if (JitConfig.EnableArm64SveAes != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_SveAes);
                }

                if (JitConfig.EnableArm64SvePmull128 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_SvePmull128);
                }

                if (JitConfig.EnableArm64SveSha3 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_SveSha3);
                }

                if (JitConfig.EnableArm64SveSm4 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_SveSm4);
                }
            }
            else if (Configuration.TARGET_XARCH)
            {
                if (info.compMatchedVM)
                {
                    // Keep the existing VectorT* ISAs.
                    if (currentInstructionSetFlags.HasInstructionSet(InstructionSet_VectorT128))
                    {
                        instructionSetFlags.AddInstructionSet(InstructionSet_VectorT128);
                    }
                    if (currentInstructionSetFlags.HasInstructionSet(InstructionSet_VectorT256))
                    {
                        instructionSetFlags.AddInstructionSet(InstructionSet_VectorT256);
                    }
                    if (currentInstructionSetFlags.HasInstructionSet(InstructionSet_VectorT512))
                    {
                        instructionSetFlags.AddInstructionSet(InstructionSet_VectorT512);
                    }
                }

                instructionSetFlags.AddInstructionSet(InstructionSet_X86Base);

                if (JitConfig.EnableAVX != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX);
                }

                if (JitConfig.EnableAVX2 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX2);
                }

                if (JitConfig.EnableAVX512 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX512);
                }

                if (JitConfig.EnableAVX512v2 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX512v2);
                }

                if (JitConfig.EnableAVX512v3 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX512v3);
                }

                if (JitConfig.EnableAVX10v1 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX10v1);
                }

                if (JitConfig.EnableAVX10v2 != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX10v2);
                }

                if (JitConfig.EnableAPX != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_APX);
                }

                if (JitConfig.EnableAES != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AES);

                    if (JitConfig.EnableVAES != 0)
                    {
                        instructionSetFlags.AddInstructionSet(InstructionSet_AES_V256);
                        instructionSetFlags.AddInstructionSet(InstructionSet_AES_V512);
                    }
                }

                if (JitConfig.EnableAVX512VP2INTERSECT != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVX512VP2INTERSECT);
                }

                if (JitConfig.EnableAVXIFMA != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVXIFMA);
                }

                if (JitConfig.EnableAVXVNNI != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_AVXVNNI);
                }

                if (JitConfig.EnableGFNI != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_GFNI);
                    instructionSetFlags.AddInstructionSet(InstructionSet_GFNI_V256);
                    instructionSetFlags.AddInstructionSet(InstructionSet_GFNI_V512);
                }

                if (JitConfig.EnableSHA != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_SHA);
                }

                if (JitConfig.EnableWAITPKG != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_WAITPKG);
                }

                if (JitConfig.EnableX86Serialize != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_X86Serialize);
                }
            }
            else if (Configuration.TARGET_RISCV64)
            {
                instructionSetFlags.AddInstructionSet(InstructionSet_RiscV64Base);

                if (JitConfig.EnableRiscV64Zba != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Zba);
                }

                if (JitConfig.EnableRiscV64Zbb != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Zbb);
                }

                if (JitConfig.EnableRiscV64Zicond != 0)
                {
                    instructionSetFlags.AddInstructionSet(InstructionSet_Zicond);
                }
            }

            // These calls are important and explicitly ordered to ensure that the flags are correct in
            // the face of missing or removed instruction sets. Without them, we might end up with incorrect
            // downstream checks.

            instructionSetFlags.Set64BitInstructionSetVariants();
            instructionSetFlags = EnsureInstructionSetFlagsAreValid(instructionSetFlags);

            jitFlags->SetInstructionSetFlags(instructionSetFlags);
        }

        // Set the context for token lookup.
        if (compIsForInlining)
        {
            impTokenLookupContextHandle = impInlineInfo.tokenLookupContextHandle;

            var inlineCandidateInfo = impInlineInfo.inlineCandidateInfo;
            assert(inlineCandidateInfo.clsHandle == info.compClassHnd);
            assert(inlineCandidateInfo.clsAttr == info.compCompHnd->getClassAttribs(info.compClassHnd));

            // jitprintf($"{inlineCandidateInfo.clsAttr:x} != {info.compCompHnd->getClassAttribs(info.compClassHnd):x}\n");
            info.compClassAttr = inlineCandidateInfo.clsAttr;
        }
        else
        {
            impTokenLookupContextHandle = METHOD_BEING_COMPILED_CONTEXT();
            info.compClassAttr = eeGetClassAttribs(info.compClassHnd);
        }

        if (Configuration.DEBUG && (JitConfig.EnableExtraSuperPmiQueries != 0))
        {
            eeRunExtraSuperPmiQueries(() => {
                // Get the assembly name, to aid finding any particular SuperPMI method context function
                _ = eeGetClassAssemblyName(info.compClassHnd);

                // Fetch class names for the method's generic parameters.
                CORINFO_SIG_INFO sig;
                info.compCompHnd->getMethodSig(info.compMethodHnd, &sig, null);

                var classInst = sig.sigInst.classInstCount;

                if (classInst > 0)
                {
                    for (var i = 0; i < classInst; i++)
                    {
                        _ = eeGetClassName(sig.sigInst.classInst[i]);
                    }
                }

                var methodInst = sig.sigInst.methInstCount;

                if (methodInst > 0)
                {
                    for (var i = 0; i < methodInst; i++)
                    {
                        _ = eeGetClassName(sig.sigInst.methInst[i]);
                    }
                }
            });
        }

        if (Configuration.DEBUG && !compIsForInlining)
        {
            JitTls.LogEnv.Compiler = this;
        }

        // Have we been told to be more selective in our Jitting?
        if (Configuration.DEBUG && SkipMethod())
        {
            methodCodePtr = null;
            methodCodeSize = 0;

            if (compIsForInlining)
            {
                compInlineResult.NoteFatal(InlineObservation.CALLEE_MARKED_AS_SKIPPED);
            }
            return CORJIT_SKIPPED;
        }

        var result = CORJIT_INTERNALERROR;

        try
        {
            result = compCompileHelper(moduleHandle, info.compCompHnd, info.compMethodInfo, out methodCodePtr, out methodCodeSize, jitFlags);
        }
        finally
        {
            if (!compIsForInlining)
            {
                // Tell the emitter that we're done with this function
                codeGen.Emitter.emitEndCG();
            }
            compDone();
        }

        return result;
    }

    /// <summary>Returns true if the jit supports having patchpoints in this method.</summary>
    public bool compCanHavePatchpoints() => compCanHavePatchpoints(out _);

    /// <summary>Returns true if the jit supports having patchpoints in this method.</summary>
    public bool compCanHavePatchpoints(out string reason)
    {
        var whyNot = "";

        if (!Configuration.FEATURE_ON_STACK_REPLACEMENT)
        {
            whyNot = "OSR feature not defined in build";
        }
        else if (compLocallocSeen)
        {
            whyNot = "OSR can't handle localloc";
        }
        else if (compHasBackwardJumpInHandler)
        {
            whyNot = "OSR can't handle loop in handler";
        }
        else if (opts.IsReversePInvoke)
        {
            whyNot = "OSR can't handle reverse pinvoke";
        }
        else if (!info.compIsStatic && !lvaIsOriginalThisReadOnly)
        {
            whyNot = "OSR can't handle modifiable this";
        }

        reason = whyNot;
        return whyNot.Length == 0;
    }

    public unsafe CorJitResult compCompileHelper(CORINFO_MODULE_HANDLE classPtr, COMP_HANDLE compHnd, CORINFO_METHOD_INFO* methodInfo, out void* methodCodePtr, out int methodCodeSize, JitFlags* jitFlags)
    {
        if (info.compILCodeSize == 0)
        {
            BADCODE("code size is zero");
        }

        if (compIsForInlining)
        {
            var inlineCandidateInfo = impInlineInfo.inlineCandidateInfo;

            if (Configuration.DEBUG)
            {
                var methAttr_Old = inlineCandidateInfo.methAttr;
                var methAttr_New = info.compCompHnd->getMethodAttribs(info.compMethodHnd);
                var flagsToIgnore = CORINFO_FLG_DONT_INLINE | CORINFO_FLG_FORCEINLINE;
                assert((methAttr_Old & (~flagsToIgnore)) == (methAttr_New & (~flagsToIgnore)));
            }

            info.compFlags = inlineCandidateInfo.methAttr;
            compInlineContext = impInlineInfo.inlineContext;
        }
        else
        {
            info.compFlags = info.compCompHnd->getMethodAttribs(info.compMethodHnd);
            compInlineContext = _inlineStrategy.RootContext;
        }

        // compInitOptions will set the correct verbose flag.

        compInitOptions(jitFlags);

        if (!compIsForInlining && !opts.altJit && opts.jitFlags->IsSet(JitFlags.JIT_FLAG_ALT_JIT))
        {
            // We're an altjit, but the DOTNET_AltJit configuration did not say to compile this method, so skip it.
            methodCodePtr = null;
            methodCodeSize = 0;
            return CORJIT_SKIPPED;
        }

        if (Configuration.DEBUG && verbose)
        {
            jitprintf("IL to import:\n");
            dumpILRange(info.compCode, info.compILCodeSize);
        }

        // Check for DOTNET_AggressiveInlining
        if (JitConfig.JitAggressiveInlining != 0)
        {
            compDoAggressiveInlining = true;
        }

        if (compDoAggressiveInlining)
        {
            info.compFlags |= CORINFO_FLG_FORCEINLINE;
        }

        // Check for ForceInline stress.
        if (Configuration.DEBUG && compStressCompile(STRESS_FORCE_INLINE, 0))
        {
            info.compFlags |= CORINFO_FLG_FORCEINLINE;
        }

        if (Configuration.DEBUG && compIsForInlining)
        {
            JITLOG(LL_INFO100000, $"\nINLINER impTokenLookupContextHandle for {eeGetMethodFullName(info.compMethodHnd)} is 0x{FMT_DSP_PTR(impTokenLookupContextHandle)}.\n");
        }

        impCanReimport = compStressCompile(STRESS_CHK_REIMPORT, 15);

        // Initialize set a bunch of global values

        info.compScopeHnd = classPtr;
        info.compXcptnsCount = (ushort)(methodInfo->EHcount);
        info.compMaxStack = methodInfo->maxStack;

        if (!compIsForInlining)
        {
            // Initialize emitter
            codeGen.Emitter.emitBegCG(this, compHnd);
        }

        info.compIsStatic = (info.compFlags & CORINFO_FLG_STATIC) != 0;

        if (opts.IsReversePInvoke)
        {
            bool unused;
            info.compCallConv = info.compCompHnd->getUnmanagedCallConv(methodInfo->ftn, null, &unused);
            info.compArgOrder = Target.TgtUnmanagedArgOrder;
        }
        else
        {
            info.compCallConv = CorInfoCallConvExtension.Managed;
            info.compArgOrder = Target.TgtArgOrder;
        }

        switch (methodInfo->args.getCallConv())
        {
            case CORINFO_CALLCONV_NATIVEVARARG:
            case CORINFO_CALLCONV_VARARG:
            {
                info.compIsVarArgs = true;
                break;
            }

            default:
            {
                break;
            }
        }

        info.compRetType = methodInfo->args.retType.VarType;

        if (info.compRetType is TYP_STRUCT)
        {
            info.compRetType = impNormStructType(methodInfo->args.retTypeClass);
        }

        info.compInitMem = (methodInfo->options & CORINFO_OPT_INIT_LOCALS) != 0;

        // Allocate the local variable table
        lvaInitTypeRef();

        compInitDebuggingInfo();

        // If are an altjit and have patchpoint info, we might need to tweak the frame size so it's plausible for the altjit architecture.
        if (!info.compMatchedVM && jitFlags->IsSet(JitFlags.JIT_FLAG_OSR))
        {
            assert(info.compLocalsCount == info.compPatchpointInfo->NumberOfLocals);
            var totalFrameSize = info.compPatchpointInfo->TotalFrameSize;

            var frameSizeUpdate = 0;

            if (Configuration.TARGET_AMD64 && ((totalFrameSize % 16) != 8))
            {
                frameSizeUpdate = 8;
            }
            else if ((Configuration.TARGET_ARM64 || Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64) &&
                ((totalFrameSize % 16) != 0))
            {
                frameSizeUpdate = 8;
            }

            if (frameSizeUpdate != 0)
            {
                JITDUMP($"Mismatched altjit + OSR -- updating tier0 frame size from {totalFrameSize} to {totalFrameSize + frameSizeUpdate}\n");

                // Allocate a local copy with altered frame size.
                var patchpointInfoSize = PatchpointInfo.ComputeSize(info.compLocalsCount);
                var newInfo = (PatchpointInfo*)(NativeMemory.Alloc((uint)(patchpointInfoSize)));
                _ownedPatchpointInfo = newInfo;

                newInfo->Initialize(info.compLocalsCount, totalFrameSize + frameSizeUpdate);
                newInfo->Copy(info.compPatchpointInfo);

                // Swap it in place.
                info.compPatchpointInfo = newInfo;
            }
        }

        if (compIsForInlining)
        {
            var inlinerCompiler = impInlineInfo.InlinerCompiler;
            compBasicBlockID = inlinerCompiler.compBasicBlockID;
        }

        var forceInline = (info.compFlags & CORINFO_FLG_FORCEINLINE) != 0;

        if (!compIsForInlining && IsAot)
        {
            // We're AOT compiling the root method.
            // We also will analyze it as a potential inline candidate.
            using var prejitResult = new InlineResult(this, info.compMethodHnd, "prejit");

            // Profile data allows us to avoid early "too many IL bytes" outs.
            prejitResult.NoteBool(InlineObservation.CALLSITE_HAS_PROFILE_WEIGHTS, fgHaveSufficientProfileWeights);

            // Do the initial inline screen.
            impCanInlineIL(info.compMethodHnd, methodInfo, forceInline, prejitResult);

            // Temporarily install the prejitResult as the
            // compInlineResult so it's available to fgFindJumpTargets
            // and can accumulate more observations as the IL is
            // scanned.
            //
            // We don't pass prejitResult in as a parameter to avoid
            // potential aliasing confusion -- the other call to
            // fgFindBasicBlocks may have set up compInlineResult and
            // the code in fgFindJumpTargets references that data
            // member extensively.
            assert(compInlineResult is null);
            assert(impInlineInfo is null);
            compInlineResult = prejitResult;

            // Find the basic blocks.
            // We must do this regardless of inlineability, since we are prejitting this method.
            // This will also update the status of this method as an inline candidate.
            fgFindBasicBlocks();

            // Undo the temporary setup.
            assert(compInlineResult == prejitResult);
            compInlineResult = null;

            // If still a viable, discretionary inline, assess profitability.
            if (prejitResult.IsDiscretionaryCandidate)
            {
                prejitResult.DetermineProfitability(in *methodInfo);
            }

            _inlineStrategy.NotePrejitDecision(prejitResult);

            // Handle the results of the inline analysis.
            if (prejitResult.IsFailure)
            {
                // This method is a bad inlinee according to our analysis.
                // We will let the InlineResult destructor mark it as noinline in the prejit image to save the jit some work.
                // This decision better not be context-dependent.
                assert(prejitResult.IsNever);
            }
            else
            {
                // This looks like a viable inline candidate.
                // Since we're not actually inlining, don't report anything.
                prejitResult.Result = INLINE_PREJIT_SUCCESS;
            }
        }
        else
        {
            // We are jitting the root method, or inlining.
            fgFindBasicBlocks();
        }

        // If we're inlining and the candidate is bad, bail out.
        if (compDonotInline)
        {
            methodCodePtr = null;
            methodCodeSize = 0;
            return GetResult(this, compInlineResult);
        }

        // We may decide to optimize this method, to avoid spending a long time stuck in Tier0 code.
        if (fgCanSwitchToOptimized)
        {
            // We only expect to be able to do this at Tier0.
            assert(opts.jitFlags->IsSet(JitFlags.JIT_FLAG_TIER0));

            // Normal tiering should bail us out of Tier0 tail call induced loops.
            // So keep these methods in Tier0 if we're gathering PGO data.
            // If we're not gathering PGO, then switch these to optimized to
            // minimize the number of tail call helper stubs we might need.
            // Reconsider this if/when we're able to share those stubs.
            //
            // Honor the config setting that tells the jit to
            // always optimize methods with loops.
            //
            // If neither of those apply, and OSR is enabled, the jit may still
            // decide to optimize, if there's something in the method that
            // OSR currently cannot handle, or we're optionally suppressing
            // OSR by method hash.
            //
            var reason = "";

            if (compTailPrefixSeen && !opts.jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_INSTR))
            {
                reason = "tail.call and not PGO_INSTR";
            }
            else if (compHasBackwardJump && ((info.compFlags & CORINFO_FLG_DISABLE_TIER0_FOR_LOOPS) != 0))
            {
                reason = "loop";
            }

            if (compHasBackwardJump && (reason.Length == 0) && (JitConfig.TC_OnStackReplacement > 0))
            {
                var canEscapeViaOSR = compCanHavePatchpoints(out reason);

                if (Configuration.DEBUG && canEscapeViaOSR)
                {
                    // Optionally disable OSR by method hash.
                    // This will force any method that might otherwise get trapped in Tier0 to be optimized.
                    DebugData.MethodRangeData.s_jitEnableOsrRange.EnsureInit(JitConfig.JitEnableOsrRange);

                    if (!DebugData.MethodRangeData.s_jitEnableOsrRange.Contains(impInlineRoot.info.compMethodHash()))
                    {
                        canEscapeViaOSR = false;
                        reason = "OSR disabled by JitEnableOsrRange";
                    }
                }

                if (canEscapeViaOSR)
                {
                    JITDUMP("\nOSR enabled for this method\n");
                    if (compHasBackwardJump && !compTailPrefixSeen && opts.jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_INSTR_IF_LOOPS) && opts.IsTier0)
                    {
                        assert((info.compFlags & CORINFO_FLG_DISABLE_TIER0_FOR_LOOPS) == 0);
                        opts.jitFlags->Set(JitFlags.JIT_FLAG_PGO_INSTR);
                        JITDUMP("\nEnabling instrumentation for this method so OSR'd version will have a profile.\n");
                    }
                }
                else
                {
                    JITDUMP($"\nOSR disabled for this method: {reason}\n");
                    assert(reason.Length != 0);
                }
            }

            if (reason.Length != 0)
            {
                fgSwitchToOptimized(reason);
            }
        }

        compSetOptimizationLevel();

        if (Configuration.DEBUG && (JitConfig.JitInstrumentIfOptimizing != 0) && opts.OptimizationEnabled && !IsReadyToRun)
        {
            // Optionally disable by range
            DebugData.MethodRangeData.s_jitInstrumentIfOptimizingRange.EnsureInit(
                JitConfig.JitInstrumentIfOptimizingRange);

            if (DebugData.MethodRangeData.s_jitInstrumentIfOptimizingRange.Contains(impInlineRoot.info.compMethodHash()))
            {
                JITDUMP("\nEnabling instrumentation\n");
                opts.jitFlags->Set(JitFlags.JIT_FLAG_PGO_INSTR);
            }
        }

        if ((JitConfig.JitDisasmOnlyOptimized != 0) && (!opts.OptimizationEnabled))
        {
            // Disable JitDisasm for non-optimized code.
            opts.disAsm = false;
        }

        if (Configuration.COUNT_BASIC_BLOCKS)
        {
            bbCntTable!.record(unchecked((uint)fgBBcount));

            if (fgBBcount == 1)
            {
                bbOneBBSizeTable!.record(unchecked((uint)methodInfo->ILCodeSize));
            }
        }

        if (Configuration.DEBUG && verbose)
        {
            jitprintf($"Basic block list for '{info.compFullName}'\n");
        }

        if (Configuration.DEBUG && verbose)
        {
            fgDispBasicBlocks();
        }

        if (Configuration.DEBUG)
        {
            /* Give the function a unique number */

            if (opts.disAsm || verbose)
            {
                compMethodID = ~info.compMethodHash() & 0xffff;
            }
            else
            {
                compMethodID = Interlocked.Increment(ref DebugData.DebuggerDisplaySequences.s_compMethodsCount);
            }
        }

        if (compIsForInlining)
        {
            compInlineResult.NoteInt(InlineObservation.CALLEE_NUMBER_OF_BASIC_BLOCKS, fgBBcount);

            if (compInlineResult.IsFailure)
            {
                methodCodePtr = null;
                methodCodeSize = 0;
                return GetResult(this, compInlineResult);
            }

            if (Configuration.DEBUG)
            {
                compGenTreeID = impInlineInfo.InlinerCompiler.compGenTreeID;
                compStatementID = impInlineInfo.InlinerCompiler.compStatementID;
            }
        }

        compCompile(out methodCodePtr, out methodCodeSize, jitFlags);

        if (compIsForInlining)
        {
            var inlinerCompiler = impInlineInfo.InlinerCompiler;

            if (Configuration.DEBUG)
            {
                inlinerCompiler.compGenTreeID = compGenTreeID;
                inlinerCompiler.compStatementID = compStatementID;
            }

            inlinerCompiler.compBasicBlockID = compBasicBlockID;
        }

        return GetResult(this, compInlineResult);

        static CorJitResult GetResult(Compiler compiler, InlineResult? compInlineResult)
        {
            if (compiler.compDonotInline)
            {
                // Verify we have only one inline result in play.
                assert(compiler.impInlineInfo.inlineResult == compInlineResult);
            }

            if (!compiler.compIsForInlining)
            {
                compiler.compCompileFinish();

                // Did we just compile for a target architecture that the VM isn't expecting? If so, the VM
                // can't used the generated code (and we better be an AltJit!).

                if (!compiler.info.compMatchedVM)
                {
                    return CORJIT_SKIPPED;
                }

                if (Configuration.DEBUG && compiler.opts.jitFlags->IsSet(JitFlags.JIT_FLAG_ALT_JIT) && (JitConfig.RunAltJitCode == 0))
                {
                    return CORJIT_SKIPPED;
                }
            }

            return CORJIT_OK;
        }
    }

    public unsafe void compDone()
    {
        if (Configuration.LATE_DISASM)
        {
            codeGen?.Disassembler.disDone();
        }

        // getOSRInfo returns EE-owned storage. Only the mismatched-target copy is ours.
        if (_ownedPatchpointInfo is not null)
        {
            NativeMemory.Free(_ownedPatchpointInfo);
            _ownedPatchpointInfo = null;
        }

        info.compPatchpointInfo = null;
    }

    public unsafe void compFunctionTraceEnd(void* methodCodePtr, int methodCodeSize, bool isNyi)
    {
        if (Configuration.DEBUG)
        {
            assert(!compIsForInlining);
        }
        if (Configuration.DEBUG && (JitConfig.JitFunctionTrace != 0) && !opts.disDiffable)
        {
            var newJitNestingLevel = Interlocked.Decrement(ref DebugData.FunctionTraceData.jitNestingLevel);

            if (newJitNestingLevel < 0)
            {
                jitprintf($"{{ Illegal nesting level {newJitNestingLevel} }}\n");
            }

            for (var i = 0; i < newJitNestingLevel; i++)
            {
                jitprintf("  ");
            }

            // Note: that is incorrect if we are compiling several methods at the same time.
            var methodNumber = jitTotalMethodCompiled - 1;

            jitprintf($"}} Jitted Method {methodNumber,4} at {FMT_DBG_ADDR(methodCodePtr)} method {info.compFullName} size {methodCodeSize:x8}{(isNyi ? "NYI" : "")}{(opts.altJit ? " altjit" : "")}\n");
        }
    }

    public unsafe void compFunctionTraceStart()
    {
        if (!Configuration.DEBUG || compIsForInlining)
        {
            return;
        }

        if ((JitConfig.JitFunctionTrace != 0) && !opts.disDiffable)
        {
            var newJitNestingLevel = Interlocked.Increment(ref DebugData.FunctionTraceData.jitNestingLevel);

            if (newJitNestingLevel <= 0)
            {
                jitprintf($"{{ Illegal nesting level {newJitNestingLevel} }}\n");
            }

            for (var i = 0; i < newJitNestingLevel - 1; i++)
            {
                jitprintf("  ");
            }

            jitprintf($"{{ Start Jitting Method {jitTotalMethodCompiled,4} {info.compFullName} (MethodHash={info.compMethodHash():x8}) {compGetTieringName()}\n");
        }
    }

    public unsafe CORINFO_CONST_LOOKUP compGetHelperFtn(CorInfoHelpFunc ftnNum)
    {
        Unsafe.SkipInit<CORINFO_CONST_LOOKUP>(out var lookup);

        if (info.compMatchedVM)
        {
            var cache = _helperFunctionLookupCache;
            if ((cache is not null) && cache.TryGetValue(ftnNum, out var cachedLookup))
            {
                return cachedLookup;
            }

            info.compCompHnd->getHelperFtn(ftnNum, &lookup);

            // The JIT only expects these two possible access types
            assert(lookup.accessType is IAT_VALUE or IAT_PVALUE);

            if (lookup.accessType is IAT_VALUE or IAT_PVALUE)
            {
                cache ??= [];
                cache.Add(ftnNum, lookup);
                _helperFunctionLookupCache = cache;
            }
        }
        else
        {
            // If we don't have a matched VM, we won't get valid results when asking for a helper function.
            lookup.addr = unchecked((void*)(0xCA11CA11)); // "callcall"
            lookup.accessType = IAT_VALUE;
        }
        return lookup;
    }

    internal unsafe void compInitCollect64BitCounts()
    {
        if (Configuration.TARGET_64BIT || Configuration.TARGET_WASM)
        {
            opts.compCollect64BitCounts = JitConfig.JitCollect64BitCounts != 0;

            if (Configuration.TARGET_64BIT && Configuration.DEBUG && (JitConfig.JitRandomlyCollect64BitCounts != 0))
            {
                opts.compCollect64BitCounts = new CLRRandom(info.compMethodHash() ^
                    JitConfig.JitRandomlyCollect64BitCounts ^ 0x3485E20E).Next(2) == 0;
            }
        }
        else
        {
            opts.compCollect64BitCounts = false;
        }

        opts.compCollect64BitCounts |= compR2RPgoInstrumentation();
    }

    public unsafe void compInitOptions(JitFlags* jitFlags)
    {
        opts = new Options {
            compUseSoftFP = Configuration.ARM_SOFTFP && Configuration.TARGET_ARM,
        };

        if (compIsForInlining)
        {
            // The following flags are lost when inlining. (They are removed in
            // Compiler.fgInvokeInlineeCompiler().)
            assert(!jitFlags->IsSet(JitFlags.JIT_FLAG_PROF_ENTERLEAVE));
            assert(!jitFlags->IsSet(JitFlags.JIT_FLAG_DEBUG_EnC));
            assert(!jitFlags->IsSet(JitFlags.JIT_FLAG_REVERSE_PINVOKE));
            assert(!jitFlags->IsSet(JitFlags.JIT_FLAG_TRACK_TRANSITIONS));
        }

        opts.jitFlags = jitFlags;
        opts.compFlags = CLFLG_MAXOPT; // Default value is for full optimization

        if (jitFlags->IsSet(JitFlags.JIT_FLAG_DEBUG_CODE) || jitFlags->IsSet(JitFlags.JIT_FLAG_MIN_OPT) || jitFlags->IsSet(JitFlags.JIT_FLAG_TIER0))
        {
            opts.compFlags = CLFLG_MINOPT;
        }

        // Default value is to generate a blend of size and speed optimizations
        opts.compCodeOpt = BLENDED_CODE;

        if (jitFlags->IsSet(JitFlags.JIT_FLAG_SIZE_OPT) || ((info.compFlags & FLG_CCTOR) == FLG_CCTOR))
        {
            // If the EE sets SIZE_OPT or if we are compiling a Class constructor we will optimize for code size at the expense of speed
            opts.compCodeOpt = SMALL_CODE;
        }
        else if (jitFlags->IsSet(JitFlags.JIT_FLAG_SPEED_OPT) || (jitFlags->IsSet(JitFlags.JIT_FLAG_TIER1) && !jitFlags->IsSet(JitFlags.JIT_FLAG_MIN_OPT)))
        {
            // If the EE sets SPEED_OPT we will optimize for speed at the expense of code size
            opts.compCodeOpt = FAST_CODE;
            assert(!jitFlags->IsSet(JitFlags.JIT_FLAG_SIZE_OPT));
        }

        opts.compDbgCode = jitFlags->IsSet(JitFlags.JIT_FLAG_DEBUG_CODE);
        opts.compDbgInfo = jitFlags->IsSet(JitFlags.JIT_FLAG_DEBUG_INFO);
        opts.compDbgEnC = jitFlags->IsSet(JitFlags.JIT_FLAG_DEBUG_EnC);

        if (Configuration.DEBUG)
        {
            opts.compJitAlignLoopAdaptive = JitConfig.JitAlignLoopAdaptive == 1;
            opts.compJitAlignLoopBoundary = (ushort)(JitConfig.JitAlignLoopBoundary);
            opts.compJitAlignLoopMinBlockWeight = (ushort)(JitConfig.JitAlignLoopMinBlockWeight);
            compJitAlignLoopForJcc = JitConfig.JitAlignLoopForJcc == 1;
            opts.compJitAlignLoopMaxCodeSize = (ushort)(JitConfig.JitAlignLoopMaxCodeSize);
            opts.compJitHideAlignBehindJmp = JitConfig.JitHideAlignBehindJmp == 1;
            opts.compJitOptimizeStructHiddenBuffer = JitConfig.JitOptimizeStructHiddenBuffer == 1;
            opts.compJitUnrollLoopMaxIterationCount = (ushort)(JitConfig.JitUnrollLoopMaxIterationCount);
        }
        else
        {
            opts.compJitAlignLoopAdaptive = true;
            opts.compJitAlignLoopBoundary = DEFAULT_ALIGN_LOOP_BOUNDARY;
            opts.compJitAlignLoopMinBlockWeight = DEFAULT_ALIGN_LOOP_MIN_BLOCK_WEIGHT;
            opts.compJitAlignLoopMaxCodeSize = DEFAULT_MAX_LOOPSIZE_FOR_ALIGN;
            opts.compJitHideAlignBehindJmp = true;
            opts.compJitOptimizeStructHiddenBuffer = true;
            opts.compJitUnrollLoopMaxIterationCount = DEFAULT_UNROLL_LOOP_MAX_ITERATION_COUNT;
        }

        if (Configuration.TARGET_XARCH)
        {
            if (opts.compJitAlignLoopAdaptive)
            {
                // For adaptive alignment, padding limit is equal to the max instruction encoding size which == 15 bytes.
                // Hence (32 >>> 1) - 1 = 15 bytes.
                opts.compJitAlignPaddingLimit = (ushort)((opts.compJitAlignLoopBoundary >>> 1) - 1);
            }
            else
            {
                // For non-adaptive alignment, padding limit == 1 less than the alignment boundary specified.
                opts.compJitAlignPaddingLimit = (ushort)(opts.compJitAlignLoopBoundary - 1);
            }
        }
        else if (Configuration.TARGET_ARM64)
        {
            if (opts.compJitAlignLoopAdaptive)
            {
                // For adaptive alignment, padding limit is same as specified by the alignment boundary because all instructions are 4 bytes long.
                // Hence (32 >>> 1) = 16 bytes.
                opts.compJitAlignPaddingLimit = (ushort)(opts.compJitAlignLoopBoundary >>> 1);
            }
            else
            {
                // For non-adaptive, padding limit is same as specified by the alignment.
                opts.compJitAlignPaddingLimit = opts.compJitAlignLoopBoundary;
            }
        }

        assert(ushort.IsPow2(opts.compJitAlignLoopBoundary));

        // The minimum encoding size for Arm64 == 4 bytes.
        assert(!Configuration.TARGET_ARM64 || (opts.compJitAlignLoopBoundary >= 4));

        if ((REGEN_SHORTCUTS != 0) || (REGEN_CALLPAT != 0))
        {
            // We never want to have debugging enabled when regenerating GC encoding patterns
            opts.compDbgCode = false;
            opts.compDbgInfo = false;
            opts.compDbgEnC = false;
        }

        compSetProcessor();

        if (Configuration.DEBUG)
        {
            dspOrder = false;

            // Optionally suppress inliner compiler instance dumping.
            if (compIsForInlining)
            {
                if (JitConfig.JitDumpInlinePhases > 0)
                {
                    verbose = impInlineInfo.InlinerCompiler.verbose;
                }
                else
                {
                    verbose = false;
                }
            }
            else
            {
                verbose = false;
                codeGen.Verbose = false;
            }

            verboseTrees = verbose && ShouldUseVerboseTrees;
            verboseSsa = verbose && ShouldUseVerboseSsa;
            asciiTrees = ShouldDumpAsciiTrees;
            opts.dspDiffable = compIsForInlining && impInlineInfo.InlinerCompiler.opts.dspDiffable;
        }

        opts.altJit = false;

        if (!Configuration.DEBUG && Configuration.LATE_DISASM)
        {
            // Non-debug builds cannot select late disassembly by method name.
            opts.doLateDisasm = true;
        }

        var altJitConfig = false;
        JitConfigValues.MethodSet? pfAltJit = null;

        if (Configuration.DEBUG)
        {
            pfAltJit = jitFlags->IsSet(JitFlags.JIT_FLAG_AOT) ? JitConfig.AltJitNgen : JitConfig.AltJit;

            if (jitFlags->IsSet(JitFlags.JIT_FLAG_ALT_JIT))
            {
                if (pfAltJit.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                {
                    opts.altJit = true;
                }

                var altJitLimit = ReinterpretHexAsDecimal(JitConfig.AltJitLimit);

                if ((altJitLimit > 0) && (jitTotalMethodCompiled >= altJitLimit))
                {
                    opts.altJit = false;
                }
            }
        }
        else
        {
            var altJitVal = (jitFlags->IsSet(JitFlags.JIT_FLAG_AOT) ? JitConfig.AltJitNgen : JitConfig.AltJit).list();

            if (jitFlags->IsSet(JitFlags.JIT_FLAG_ALT_JIT))
            {
                // In release mode, you either get all methods or no methods.
                //   * You must use "*" as the parameter, or we ignore it.
                //   * You don't get to give a regular expression of methods to match.
                // (Partially, this is because we haven't computed and stored the method and class name except in debug, and it might be expensive to do so.)
                if ((altJitVal is not null) && ((altJitVal[0] == '*') || altJitVal[1] == '\0'))
                {
                    opts.altJit = true;
                }
            }
        }

        // Take care of DOTNET_AltJitExcludeAssemblies.
        if (opts.altJit)
        {
            // First, initialize the AltJitExcludeAssemblies list, but only do it once.
            if (!AltJitData.s_pAltJitExcludeAssembliesListInitialized)
            {
                var wszAltJitExcludeAssemblyList = JitConfig.AltJitExcludeAssemblies;

                if (wszAltJitExcludeAssemblyList is not null)
                {
                    // NOTE: The Assembly name list is allocated in the process heap, not in the no-release heap, which is reclaimed for every compilation.
                    // This is ok because we only allocate once, due to the static.
                    AltJitData.s_pAltJitExcludeAssembliesList = new AssemblyNamesList2(wszAltJitExcludeAssemblyList);
                }
                AltJitData.s_pAltJitExcludeAssembliesListInitialized = true;
            }

            if (AltJitData.s_pAltJitExcludeAssembliesList is not null)
            {
                // We have an exclusion list, so see if this method is in an assembly that is on the list.
                // Note that we check this for every method, since we might inline across modules, and if the inlinee module is on the list, we don't want to use the altjit for it.
                var methodAssemblyName = eeGetClassAssemblyName(info.compClassHnd);

                if (AltJitData.s_pAltJitExcludeAssembliesList.IsInList(methodAssemblyName))
                {
                    opts.altJit = false;
                }
            }
        }

        if (Configuration.DEBUG)
        {
            altJitConfig = !pfAltJit!.isEmpty();
        }

        var assemblyInIncludeList = true;
        var verboseDump = false;

        if (Configuration.DEBUG)
        {
            // Setup assembly name list for disassembly and dump, if not already set up.
            if (!DebugData.s_pJitDisasmIncludeAssembliesListInitialized)
            {
                var assemblyNameList = JitConfig.JitDisasmAssemblies;

                if (assemblyNameList is not null)
                {
                    DebugData.s_pJitDisasmIncludeAssembliesList = new AssemblyNamesList2(assemblyNameList);
                }
                DebugData.s_pJitDisasmIncludeAssembliesListInitialized = true;
            }

            // Check for a specific set of assemblies to dump.
            // If we have an assembly name list for disassembly, also check this method's assembly.

            assemblyInIncludeList = true; // assume we'll dump, if there's not an include list (or it's empty).

            if ((DebugData.s_pJitDisasmIncludeAssembliesList is not null) &&
                !DebugData.s_pJitDisasmIncludeAssembliesList.IsEmpty)
            {
                var assemblyName = eeGetClassAssemblyName(info.compClassHnd);

                if (!DebugData.s_pJitDisasmIncludeAssembliesList.IsInList(assemblyName))
                {
                    // We have a list, and the current assembly is not in it, so we won't dump.
                    assemblyInIncludeList = false;
                }
            }

            if (!altJitConfig || opts.altJit)
            {
                // We should only enable 'verboseDump' when we are actually compiling a matching method
                // and not enable it when we are just considering inlining a matching method.
                //
                if (!compIsForInlining)
                {
                    var jitDump = JitConfig.JitDump;

                    if (jitDump.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                    {
                        verboseDump = true;
                    }

                    var jitHashDumpVal = JitConfig.JitHashDump;

                    if ((jitHashDumpVal is not -1) && (jitHashDumpVal == info.compMethodHash()))
                    {
                        verboseDump = true;
                    }
                }
            }

            // Optionally suppress dumping if not in specified list of included assemblies.
            if (verboseDump && !assemblyInIncludeList)
            {
                verboseDump = false;
            }

            // Optionally suppress dumping Tier0 jit requests.
            if (verboseDump && jitFlags->IsSet(JitFlags.JIT_FLAG_TIER0))
            {
                verboseDump = JitConfig.JitDumpTier0 > 0;
            }

            // Optionally suppress dumping OSR jit requests.
            if (verboseDump && jitFlags->IsSet(JitFlags.JIT_FLAG_OSR))
            {
                verboseDump = (JitConfig.JitDumpOSR > 0);
            }

            // Optionally suppress dumping except for a specific OSR jit request.
            var dumpAtOsrOffset = JitConfig.JitDumpAtOSROffset;

            if (verboseDump && (dumpAtOsrOffset is not -1))
            {
                if (jitFlags->IsSet(JitFlags.JIT_FLAG_OSR))
                {
                    verboseDump = (dumpAtOsrOffset == info.compILEntry);
                }
                else
                {
                    verboseDump = false;
                }
            }

            if (verboseDump)
            {
                verbose = true;
            }
        }

        assert(_usesSimdTypes == false);

        lvaEnregEHVars = compEnregLocals && (JitConfig.EnableEHWriteThru != 0);
        lvaEnregMultiRegVars = compEnregLocals && (JitConfig.EnableMultiRegLocals != 0);

        // By default opportunistic tail call optimization is enabled.
        // Recognition is done in the importer so this must be set for inlinees as well.
        opts.compTailCallOpt = Configuration.FEATURE_TAILCALL_OPT;

        // By default fast tail calls are enabled.
        opts.compFastTailCalls = Configuration.FEATURE_FASTTAILCALL || Configuration.TARGET_WASM;

        // Profile data
        fgPgoQueryResult = E_FAIL;

        assert(fgPgoSchema is null);
        assert(fgPgoData is null);
        assert(fgPgoSchemaCount == 0);
        assert(fgPgoFailReason is null);
        assert(fgPgoSource is PgoSource.Unknown);
        assert(fgPgoHaveWeights is false);
        assert(fgPgoSynthesized is false);
        assert(fgPgoConsistent is false);
        assert(fgPgoDynamic is false);

        if (jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_OPT))
        {
            fixed (PgoInstrumentationSchema** pSchema = &fgPgoSchema)
            fixed (int* pCountSchemaItems = &fgPgoSchemaCount)
            fixed (byte** pInstrumentationData = &fgPgoData)
            fixed (PgoSource* pPgoSource = &fgPgoSource)
            fixed (bool* pDynamicPgo = &fgPgoDynamic)
            {
                fgPgoQueryResult = info.compCompHnd->getPgoInstrumentationResults(info.compMethodHnd, pSchema, pCountSchemaItems, pInstrumentationData, pPgoSource, pDynamicPgo);
            }

            if (FAILED(fgPgoQueryResult))
            {
                // a failed result that also has a non-null fgPgoSchema indicates that the ILSize for the method no longer matches the ILSize for the method when profile data was collected.
                // We will discard the IBC data in this case

                fgPgoFailReason = (fgPgoSchema is not null) ? "No matching PGO data" : "No PGO data";
                fgPgoData = null;
                fgPgoSchema = null;
            }
            else if (JitConfig.JitDisablePGO > 0)
            {
                // Optionally, disable use of profile data.
                fgPgoFailReason = "PGO data available, but JitDisablePGO > 0";
                fgPgoQueryResult = E_FAIL;
                fgPgoData = null;
                fgPgoSchema = null;
                fgPgoDisabled = true;
                fgPgoDynamic = false;
            }
            else if (Configuration.DEBUG)
            {
                // Optionally, enable use of profile data for only some methods.
                DebugData.MethodRangeData.s_jitEnablePgoRange.EnsureInit(JitConfig.JitEnablePGORange);

                // Base this decision on the root method hash, so a method either sees all available profile data (including that for inlinees), or none of it.
                if (!DebugData.MethodRangeData.s_jitEnablePgoRange.Contains(impInlineRoot.info.compMethodHash()))
                {
                    fgPgoFailReason = "PGO data available, but method hash NOT within JitEnablePGORange";
                    fgPgoQueryResult = E_FAIL;
                    fgPgoData = null;
                    fgPgoSchema = null;
                    fgPgoDisabled = true;
                }
            }

            // A successful result implies a non-null fgPgoSchema
            if (SUCCEEDED(fgPgoQueryResult))
            {
                assert(fgPgoSchema is not null);

                for (var i = 0; i < fgPgoSchemaCount; i++)
                {
                    var kind = fgPgoSchema[i].InstrumentationKind;

                    if (kind is PgoInstrumentationKind.BasicBlockIntCount
                             or PgoInstrumentationKind.BasicBlockLongCount
                             or PgoInstrumentationKind.EdgeIntCount
                             or PgoInstrumentationKind.EdgeLongCount)
                    {
                        fgPgoHaveWeights = true;
                        break;
                    }
                }

                // Stash pointers to PGO info on the context so we can access it contextually later.
                assert(compInlineContext is not null);
                compInlineContext.PgoInfo = new PgoInfo(this);
            }

            // A failed result implies a null fgPgoSchema
            //   see implementation of Compiler.fgHaveProfileData()
            if (FAILED(fgPgoQueryResult))
            {
                assert(fgPgoSchema is null);
            }
        }

        var enableInliningMethodsWithEH = JitConfig.JitInlineMethodsWithEH > 0;

        if (Configuration.DEBUG)
        {
            DebugData.MethodRangeData.s_jitInlineMethodsWithEHRange.EnsureInit(JitConfig.JitInlineMethodsWithEHRange);

            var inRange = DebugData.MethodRangeData.s_jitInlineMethodsWithEHRange.Contains(impInlineRoot.info.compMethodHash());
            enableInliningMethodsWithEH &= inRange;
        }

        opts.compInlineMethodsWithEH = enableInliningMethodsWithEH;

        if (compIsForInlining)
        {
            opts.compCollect64BitCounts = impInlineRoot.opts.compCollect64BitCounts;
            return;
        }

        compInitCollect64BitCounts();

        // The rest of the opts fields that we initialize here should only be used when we generate code for the method
        // They should not be used when importing or inlining

        opts.compTailCallLoopOpt = Configuration.FEATURE_TAILCALL_OPT;

        opts.genFPorder = true;
        opts.genFPopt = true;

        assert(opts.instrCount == 0);
        assert(opts.callInstrCount == 0);
        assert(opts.lvRefCount == 0);

        assert(!Configuration.PROFILING_SUPPORTED || (opts.compJitELTHookEnabled is false));

        // 0 is default: use the appropriate frame type based on the function.
        assert(!Configuration.TARGET_ARM64 || (opts.compJitSaveFpLrWithCalleeSavedRegisters == 0));

        assert(opts.disAsm is false);
        assert(opts.disDiffable is false);
        assert(opts.dspDiffable is false);
        assert(opts.disAlignment is false);
        assert(opts.disCodeBytes is false);

        opts.optRepeatCount = 1;
        assert(opts.optRepeat is false);
        assert(opts.optRepeatIteration == 0);
        assert(opts.optRepeatActive is false);

        if (Configuration.DEBUG)
        {
            assert(dspInstrs is false);
            assert(dspLines is false);
            assert(varNames is false);
            assert(disAsmSpilled is false);
            assert(disAddr is false);
            assert(dspCode is false);
            assert(dspEHTable is false);
            assert(dspDebugInfo is false);
            assert(dspGCtbls is false);
            assert(dspMetrics is false);
            assert(disAsm2 is false);
            assert(dspUnwind is false);
            assert(compLongAddress is false);

            assert(opts.doLateDisasm is false);

            assert(compDebugBreak is false);

            //  If we have a non-empty AltJit config then we change all of these other config values to refer only to the AltJit.
            if (!altJitConfig || opts.altJit)
            {
                var disEnabled = true;

                // Optionally suppress dumping if not in specified list of included assemblies.
                if (!assemblyInIncludeList)
                {
                    disEnabled = false;
                }

                if (disEnabled)
                {
                    if ((JitConfig.JitOrder & 1) == 1)
                    {
                        dspOrder = true;
                    }

                    if (JitConfig.JitGCDump.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                    {
                        dspGCtbls = true;
                    }

                    if (JitConfig.JitDisasm.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                    {
                        opts.disAsm = true;
                    }

                    if (JitConfig.JitDisasmSpilled != 0)
                    {
                        disAsmSpilled = true;
                    }

                    if (JitConfig.JitUnwindDump.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                    {
                        dspUnwind = true;
                    }

                    if (JitConfig.JitEHDump.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                    {
                        dspEHTable = true;
                    }

                    if (JitConfig.JitDebugDump.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                    {
                        dspDebugInfo = true;
                    }
                }

                if (opts.disAsm && (JitConfig.JitDisasmWithGC != 0))
                {
                    disasmWithGC = true;
                }

                if (Configuration.LATE_DISASM &&
                    JitConfig.JitLateDisasm.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                {
                    opts.doLateDisasm = true;
                }

                if (JitConfig.JitDisasmWithAddress != 0)
                {
                    disAddr = true;
                }

                if (JitConfig.JitLongAddress != 0)
                {
                    compLongAddress = true;
                }

                if ((JitConfig.JitEnableOptRepeat != 0) &&
                    (JitConfig.JitOptRepeat.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args)))
                {
                    opts.optRepeat = true;
                    opts.optRepeatCount = JitConfig.JitOptRepeatCount;
                }

                dspMetrics = Configuration.DEBUG && (JitConfig.JitMetrics != 0);
            }

            if (verboseDump)
            {
                dspCode = true;
                dspEHTable = true;
                dspGCtbls = true;
                disAsm2 = true;
                dspUnwind = true;
                verbose = true;
                verboseTrees = ShouldUseVerboseTrees;
                verboseSsa = ShouldUseVerboseSsa;
                codeGen.Verbose = true;
            }

            treesBeforeAfterMorph = (JitConfig.JitDumpBeforeAfterMorph == 1);
            morphNum = 0; // Initialize the morphed-trees counting.

            expensiveDebugCheckLevel = JitConfig.JitExpensiveDebugCheckLevel;

            if (expensiveDebugCheckLevel == 0)
            {
                // If we're in a stress mode that modifies the flowgraph, make 1 the default.
                if ((fgStressBBProf() != 0) || compStressCompile(STRESS_DO_WHILE_LOOPS, 30))
                {
                    expensiveDebugCheckLevel = 1;
                }
            }

            if (verbose)
            {
                jitprintf($"****** START compiling {info.compFullName} (MethodHash={info.compMethodHash():x8})\n");
                jitprintf($"Generating code for {Target.TgtPlatformName} {Target.TgtCpuName}\n");
                jitstdout().Flush();
            }

            if (JitConfig.JitBreak.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
            {
                NO_WAY("JitBreak reached");
            }

            var jitHashBreakVal = JitConfig.JitHashBreak;

            if ((jitHashBreakVal is not -1) && (jitHashBreakVal == info.compMethodHash()))
            {
                NO_WAY("JitHashBreak reached");
            }

            if (verbose ||
                JitConfig.JitDebugBreak.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args) ||
                JitConfig.JitBreak.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
            {
                compDebugBreak = true;
            }

            assert(!((ReadOnlySpan<byte>)GetDebugData().CompActiveStressModes).ContainsAnyExcept((byte)(0)));

            // Read function list, if not already read, and there exists such a list.
            if (!DebugData.s_pJitFunctionFileInitialized)
            {
                var functionFileName = JitConfig.JitFunctionFile;

                if (functionFileName is not null)
                {
                    DebugData.s_pJitMethodSet = new MethodSet2(functionFileName);
                }
                DebugData.s_pJitFunctionFileInitialized = true;
            }
        }
        else
        {
            if (JitConfig.JitDisasm.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
            {
                opts.disAsm = true;
            }

            if ((JitConfig.JitEnableOptRepeat != 0) &&
                (JitConfig.JitOptRepeat.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args)))
            {
                opts.optRepeat = true;
                opts.optRepeatCount = JitConfig.JitOptRepeatCount;
            }
        }

        if (Configuration.DEBUG || opts.disAsm)
        {
            if (JitConfig.JitDisasmTesting != 0)
            {
                opts.disTesting = true;
            }

            if (JitConfig.JitDisasmWithAlignmentBoundaries != 0)
            {
                opts.disAlignment = true;
            }

            if (JitConfig.JitDisasmWithCodeBytes != 0)
            {
                opts.disCodeBytes = true;
            }

            if (JitConfig.JitDisasmDiffable != 0)
            {
                opts.disDiffable = true;
                opts.dspDiffable = true;
            }
        }

        if (opts.optRepeat)
        {
            // Defer printing this until now, after the "START" line printed above.
            JITDUMP($"\n*************** JitOptRepeat enabled; repetition count: {opts.optRepeatCount}\n\n");
        }
        else if (JitConfig.JitEnableOptRepeat != 0)
        {
            if (Configuration.DEBUG)
            {
                // Opt-in to JitOptRepeat based on method hash ranges.
                // The default is no JitOptRepeat.
                DebugData.MethodRangeData.s_jitOptRepeatRange.EnsureInit(JitConfig.JitOptRepeatRange);
                assert(!DebugData.MethodRangeData.s_jitOptRepeatRange.Error);

                if (!DebugData.MethodRangeData.s_jitOptRepeatRange.IsEmpty &&
                    DebugData.MethodRangeData.s_jitOptRepeatRange.Contains(info.compMethodHash()))
                {
                    opts.optRepeat = true;
                    opts.optRepeatCount = JitConfig.JitOptRepeatCount;

                    JITDUMP($"\n*************** JitOptRepeat enabled by JitOptRepeatRange; repetition count: {opts.optRepeatCount}\n\n");
                }

                if (!opts.optRepeat && compStressCompile(STRESS_OPT_REPEAT, 10))
                {
                    // Turn on optRepeat as part of JitStress.
                    // In this case, decide how many iterations to do, from 2 to 5, based on a random number seeded by the method hash.

                    opts.optRepeat = true;
                    opts.optRepeatCount = new Random(info.compMethodHash()).Next(4) + 2; // generates [2..5]

                    JITDUMP($"\n*************** JitOptRepeat for stress; repetition count: {opts.optRepeatCount}\n\n");
                }
            }
        }

        if (Configuration.DEBUG)
        {
            assert(!codeGen.IsGcTypeFixed);
            compGcChecks = (JitConfig.JitGCChecks != 0) || compStressCompile(STRESS_GENERIC_VARN, 5);
        }

        if (Configuration.DEBUG && Configuration.TARGET_XARCH)
        {
            const int STACK_CHECK_ON_RETURN = 0x1;
            const int STACK_CHECK_ON_CALL = 0x2;
            const int STACK_CHECK_ALL = 0x3;

            var dwJitStackChecks = JitConfig.JitStackChecks;

            if (compStressCompile(STRESS_GENERIC_VARN, 5))
            {
                dwJitStackChecks = STACK_CHECK_ALL;
            }
            compStackCheckOnRet = (dwJitStackChecks & STACK_CHECK_ON_RETURN) != 0;

            if (Configuration.TARGET_X86)
            {
                compStackCheckOnCall = (dwJitStackChecks & STACK_CHECK_ON_CALL) != 0;
            }
        }

        if (Configuration.MEASURE_MEM_ALLOC)
        {
            MeasurementData.ManagedAllocation.s_dspMemStats = JitConfig.DisplayMemStats != 0;
        }

        if (Configuration.PROFILING_SUPPORTED)
        {
            opts.compNoPInvokeInlineCB = jitFlags->IsSet(JitFlags.JIT_FLAG_PROF_NO_PINVOKE_INLINE);

            // Cache the profiler handle
            if (jitFlags->IsSet(JitFlags.JIT_FLAG_PROF_ENTERLEAVE))
            {
                bool hookNeeded;
                bool indirected;

                fixed (void** pProfilerHandle = &compProfilerMethHnd)
                {
                    info.compCompHnd->GetProfilingHandle(&hookNeeded, pProfilerHandle, &indirected);
                }

                compProfilerHookNeeded = hookNeeded;
                compProfilerMethHndIndirected = indirected;
            }
            else
            {
                assert(compProfilerHookNeeded is false);
                assert(compProfilerMethHnd is null);
                assert(compProfilerMethHndIndirected is false);
            }

            // Honour DOTNET_JitELTHookEnabled or STRESS_PROFILER_CALLBACKS stress mode
            // only if VM has not asked us to generate profiler hooks in the first place.
            // That is, override VM only if it hasn't asked for a profiler callback for this method.
            // Don't run this stress mode under AOT, as we would need to emit a relocation
            // for the call to the fake ELT hook, which wouldn't make sense, as we can't store that
            // in the AOT image.
            if (!compProfilerHookNeeded)
            {
                if ((JitConfig.JitELTHookEnabled != 0) ||
                    (!jitFlags->IsSet(JitFlags.JIT_FLAG_AOT) && compStressCompile(STRESS_PROFILER_CALLBACKS, 5)))
                {
                    opts.compJitELTHookEnabled = true;
                }
            }

            // TBD: Exclude PInvoke stubs
            if (opts.compJitELTHookEnabled)
            {
                // We currently only know if we're running under SuperPMI in DEBUG
                // We don't want to get spurious SuperPMI asm diffs because profile stress kicks in and we use the address of `DummyProfilerELTStub` in the JIT binary, without relocation.
                // So just use a fixed address in this case; It's SuperPMI replay, so the generated code won't be run.
                if (Configuration.DEBUG && RunningSuperPmiReplay)
                {
                    compProfilerMethHnd = sizeof(void*) == 8
                        ? (void*)(0x0BADF00DBEADCAFE)
                        : (void*)(0x0BADF00D);
                }
                else
                {
                    if (Configuration.TARGET_AMD64)
                    {
                        compProfilerMethHnd = (delegate*<nint, nint, void>)(&DummyProfilerELTStub);
                    }
                    else
                    {
                        compProfilerMethHnd = (delegate*<nint, void>)(&DummyProfilerELTStub);
                    }
                }
                compProfilerMethHndIndirected = false;
            }
        }

        if (Configuration.FEATURE_TAILCALL_OPT)
        {
            var pStrTailCallOpt = JitConfig.TailCallOpt;

            if (pStrTailCallOpt is not null)
            {
                var strTailCallOpt = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(pStrTailCallOpt);
                opts.compTailCallOpt = int.TryParse(strTailCallOpt, out var numTailCallOpt) && (numTailCallOpt != 0);
            }

            if (JitConfig.TailCallLoopOpt == 0)
            {
                opts.compTailCallLoopOpt = false;
            }
        }

        if ((Configuration.FEATURE_FASTTAILCALL || Configuration.TARGET_WASM) && (JitConfig.FastTailCalls == 0))
        {
            opts.compFastTailCalls = false;
        }

        if (Configuration.CONFIGURABLE_ARM_ABI)
        {
            opts.compUseSoftFP = jitFlags->IsSet(JitFlags.JIT_FLAG_SOFTFP_ABI);

            var softFPConfig = opts.compUseSoftFP ? 2 : 1;
            var oldSoftFPConfig = Interlocked.CompareExchange(ref GlobalJitOptions.compUseSoftFPConfigured, softFPConfig, 0);

            if ((oldSoftFPConfig != softFPConfig) && (oldSoftFPConfig != 0))
            {
                // There are no current scenarios where the abi can change during the lifetime of a process
                // that uses the JIT. If such a change occurs, either compFeatureHfa will need to change to a TLS static
                // or we will need to have some means to reset the flag safely.
                NO_WAY("SoftFP ABI setting changed during lifetime of process");
            }

            GlobalJitOptions.compFeatureHfa = !opts.compUseSoftFP;
        }
        else if (Configuration.TARGET_ARM)
        {
            // The target ABI is fixed. Verify that the VM side agrees with the JIT configuration.
            assert(jitFlags->IsSet(JitFlags.JIT_FLAG_SOFTFP_ABI) == opts.compUseSoftFP);
        }

        opts.compScopeInfo = opts.compDbgInfo;

        if (Configuration.LATE_DISASM)
        {
            codeGen.Disassembler.disOpenForLateDisAsm(
                info.compMethodName, info.compClassName, info.compMethodInfo->args.pSig);
        }

        opts.compReloc = jitFlags->IsSet(JitFlags.JIT_FLAG_RELOC);

        var enableFakeSplitting = false;

        if (Configuration.DEBUG)
        {
            enableFakeSplitting = JitConfig.JitFakeProcedureSplitting != 0;

            if (Configuration.TARGET_XARCH || Configuration.TARGET_RISCV64)
            {
                // Whether encoding of absolute addr as PC-rel offset is enabled
                compEnablePCRelAddr = JitConfig.EnablePCRelAddr != 0;
            }
        }

        opts.compProcedureSplitting = jitFlags->IsSet(JitFlags.JIT_FLAG_PROCSPLIT) || enableFakeSplitting;

        // Hot/cold splitting is not being tested on NativeAOT.
        if (generateCFIUnwindCodes())
        {
            opts.compProcedureSplitting = false;
        }

        if (Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64)
        {
            opts.compProcedureSplitting = false;
        }

        if (Configuration.DEBUG)
        {
            compProcedureSplittingEH = opts.compProcedureSplitting;
        }

        if (opts.compProcedureSplitting)
        {
            // Note that opts.compDbgCode is true under AOT for checked assemblies!
            opts.compProcedureSplitting = !opts.compDbgCode || enableFakeSplitting;

            if (Configuration.DEBUG)
            {
                // JitForceProcedureSplitting is used to force procedure splitting on checked assemblies.
                // This is useful for debugging on a checked build.
                // Note that we still only do procedure splitting in the zapper.
                if (JitConfig.JitForceProcedureSplitting.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                {
                    opts.compProcedureSplitting = true;
                }

                // JitNoProcedureSplitting will always disable procedure splitting.
                if (JitConfig.JitNoProcedureSplitting.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                {
                    opts.compProcedureSplitting = false;
                }

                // JitNoProcedureSplittingEH will disable procedure splitting in functions with EH.
                if (JitConfig.JitNoProcedureSplittingEH.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                {
                    compProcedureSplittingEH = false;
                }
            }
        }

        if (Configuration.DEBUG)
        {
            // Now, set compMaxUncheckedOffsetForNullObject for STRESS_NULL_OBJECT_CHECK
            if (compStressCompile(STRESS_NULL_OBJECT_CHECK, 30))
            {
                compMaxUncheckedOffsetForNullObject = JitConfig.JitMaxUncheckedOffset;

                if (verbose)
                {
                    jitprintf($"STRESS_NULL_OBJECT_CHECK: compMaxUncheckedOffsetForNullObject=0x{compMaxUncheckedOffsetForNullObject:X}\n");
                }
            }

            if (verbose)
            {
                // If we are compiling for a specific tier, make that very obvious in the output.
                // Note that we don't expect multiple TIER flags to be set at one time, but there
                // is nothing preventing that.
                if (jitFlags->IsSet(JitFlags.JIT_FLAG_TIER0))
                {
                    jitprintf("OPTIONS: Tier-0 compilation (set DOTNET_TieredCompilation=0 to disable)\n");
                }

                if (jitFlags->IsSet(JitFlags.JIT_FLAG_TIER1))
                {
                    jitprintf("OPTIONS: Tier-1 compilation\n");
                }

                if (compSwitchedToOptimized)
                {
                    jitprintf("OPTIONS: Tier-0 compilation, switched to FullOpts\n");
                }

                if (compSwitchedToMinOpts)
                {
                    jitprintf("OPTIONS: Tier-1/FullOpts compilation, switched to MinOpts\n");
                }

                if (jitFlags->IsSet(JitFlags.JIT_FLAG_OSR))
                {
                    jitprintf($"OPTIONS: OSR variant with entry point 0x{info.compILEntry:x}\n");
                }

                jitprintf($"OPTIONS: compCodeOpt = {(opts.compCodeOpt is BLENDED_CODE ? "BLENDED_CODE"
                                                     : opts.compCodeOpt is SMALL_CODE ? "SMALL_CODE"
                                                      : opts.compCodeOpt is FAST_CODE ? "FAST_CODE"
                                                                                      : "UNKNOWN_CODE")}\n");

                jitprintf($"OPTIONS: compDbgCode = {dspBool(opts.compDbgCode)}\n");
                jitprintf($"OPTIONS: compDbgInfo = {dspBool(opts.compDbgInfo)}\n");
                jitprintf($"OPTIONS: compDbgEnC  = {dspBool(opts.compDbgEnC)}\n");
                jitprintf($"OPTIONS: compProcedureSplitting   = {dspBool(opts.compProcedureSplitting)}\n");
                jitprintf($"OPTIONS: compProcedureSplittingEH = {dspBool(compProcedureSplittingEH)}\n");

                // This is rare; don't clutter up the dump with it normally.

                if (Configuration.PROFILING_SUPPORTED && compProfilerHookNeeded)
                {
                    jitprintf($"OPTIONS: compProfilerHookNeeded   = {dspBool(compProfilerHookNeeded)}\n");
                }

                if (jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_OPT))
                {
                    jitprintf("OPTIONS: optimizer should use profile data\n");
                }

                if (jitFlags->IsSet(JitFlags.JIT_FLAG_AOT))
                {
                    jitprintf("OPTIONS: Jit invoked for AOT\n");
                }

                if (compIsAsync)
                {
                    jitprintf("OPTIONS: compilation is an async state machine\n");
                }

                if (compIsAsyncVersion)
                {
                    jitprintf("OPTIONS: compilation is for an async version of a synchronous method; IL belongs to synchronous method\n");
                }
            }
        }

        if (Configuration.PROFILING_SUPPORTED && Configuration.UNIX_AMD64_ABI && compIsProfilerHookNeeded)
        {
            opts.compNeedToAlignFrame = true;
        }

        if (Configuration.DEBUG && Configuration.TARGET_ARM64 &&
            ((DebugData.s_pJitMethodSet is null) ||
                DebugData.s_pJitMethodSet.IsActiveMethod(info.compFullName, info.compMethodHash())))
        {
            opts.compJitSaveFpLrWithCalleeSavedRegisters = JitConfig.JitSaveFpLrWithCalleeSavedRegisters;
        }

        if (Configuration.TARGET_AMD64)
        {
            srbmAllFloat = SRBM_ALLFLOAT_INIT;
            srbmFltCalleeTrash = SRBM_FLT_CALLEE_TRASH_INIT;
            cntCalleeTrashFloat = CNT_CALLEE_TRASH_FLOAT_INIT;

            srbmAllInt = SRBM_ALLINT_INIT;
            srbmIntCalleeTrash = SRBM_INT_CALLEE_TRASH_INIT;
            cntCalleeTrashInt = CNT_CALLEE_TRASH_INT_INIT;
            regIntLast = REG_X64_R15;

            if (canUseEvexEncoding())
            {
                srbmAllFloat |= SRBM_HIGHFLOAT;
                srbmFltCalleeTrash |= SRBM_HIGHFLOAT;
                cntCalleeTrashFloat += CNT_CALLEE_TRASH_HIGHFLOAT;
            }

            if (canUseApxEncoding())
            {
                srbmAllInt |= SRBM_HIGHINT;
                srbmIntCalleeTrash |= SRBM_HIGHINT;
                cntCalleeTrashInt += CNT_CALLEE_TRASH_HIGHINT;
                regIntLast = REG_X64_R31;
            }
        }

        if (Configuration.TARGET_XARCH)
        {
            if (Configuration.TARGET_X86 == Configuration.TARGET_AMD64)
            {
                FatalJitException.ThrowFatalJitException(FatalJitErrorCode.XarchRegisterMetadataIsNotDefinedForTheConfiguredTarget);
                return;
            }

            srbmAllMask = Configuration.TARGET_X86
                ? SRBM_ALLMASK_INIT_X86
                : SRBM_ALLMASK_INIT_AMD64;
            srbmMskCalleeTrash = Configuration.TARGET_X86
                ? SRBM_MSK_CALLEE_TRASH_INIT_X86
                : SRBM_MSK_CALLEE_TRASH_INIT_AMD64;
            cntCalleeTrashMask = Configuration.TARGET_X86
                ? CNT_CALLEE_TRASH_MASK_INIT_X86
                : CNT_CALLEE_TRASH_MASK_INIT_AMD64;

            if (canUseEvexEncoding())
            {
                srbmAllMask |= Configuration.TARGET_X86
                    ? SRBM_ALLMASK_EVEX_X86
                    : SRBM_ALLMASK_EVEX_AMD64;
                srbmMskCalleeTrash |= Configuration.TARGET_X86
                    ? SRBM_MSK_CALLEE_TRASH_EVEX_X86
                    : SRBM_MSK_CALLEE_TRASH_EVEX_AMD64;
                cntCalleeTrashMask += Configuration.TARGET_X86
                    ? CNT_CALLEE_TRASH_MASK_EVEX_X86
                    : CNT_CALLEE_TRASH_MASK_EVEX_AMD64;
            }

            // Make sure we copy the register info and initialize the trash regs after the underlying fields are initialized
            compInitVarTypeCalleeTrashRegMasks();

            codeGen.CopyRegisterInfo();
        }
    }

    public void compInitScopeLists()
    {
        var varScopesCount = info.compVarScopesCount;

        if (varScopesCount is 0)
        {
            return;
        }

        // Populate the 'compEnterScopeList' and 'compExitScopeList' lists
        compEnterScopeIndices = new int[varScopesCount];
        compExitScopeIndices = new int[varScopesCount];

        for (var i = 0; i < varScopesCount; i++)
        {
            compExitScopeIndices[i] = i;
            compEnterScopeIndices[i] = i;
        }

        compEnterScopeIndices.AsSpan().Sort((left, right) =>
            info.compVarScopes[left].vsdLifeBeg.CompareTo(info.compVarScopes[right].vsdLifeBeg));
        compExitScopeIndices.AsSpan().Sort((left, right) =>
            info.compVarScopes[left].vsdLifeEnd.CompareTo(info.compVarScopes[right].vsdLifeEnd));
    }

    /// <summary>Create a scope map so it can be looked up by varNum</summary>
    public void compInitVarScopeMap()
    {
        // Description:
        //    Map.K => Map.V . varNum => List(ScopeDsc)
        //
        //    Create a scope map that can be indexed by varNum and can be iterated
        //    on it's values to look for matching scope when given an offs or
        //    lifeBeg and lifeEnd.
        //
        // Notes:
        //    1. Build the map only when we think linear search is slow, i.e.,
        //    MAX_LINEAR_FIND_LCL_SCOPELIST is large.
        //    2. Linked list preserves original array order.

        var varScopesCount = info.compVarScopesCount;

        if (varScopesCount < MAX_LINEAR_FIND_LCL_SCOPELIST)
        {
            return;
        }

        assert(compVarScopeMap is null);
        compVarScopeMap = [];

        // 599 prime to limit huge allocations; for ex: duplicated scopes on single var.
        _ = compVarScopeMap.EnsureCapacity(int.Min(varScopesCount, 599));

        var varScopes = info.compVarScopes.AsSpan(0, varScopesCount);

        for (var i = 0; i < varScopes.Length; i++)
        {
            ref var varScope = ref varScopes[i];
            var varNum = varScope.vsdVarNum;

            var node = new VarScopeListNode(i);

            // Index by varNum and if the list exists append "node" to the "list".
            ref var info = ref CollectionsMarshal.GetValueRefOrAddDefault(compVarScopeMap, varNum, out var exists);

            if (exists)
            {
                info.Tail.Next = node;
                info.Tail = node;
            }
            else
            {
                info = new VarScopeMapInfo(node);
            }
        }
    }

    public void compJitStats()
    {
        if (Configuration.CALL_ARG_STATS)
        {
            compCallArgStats();
        }
    }

    public ref VarScopeDsc compGetNextEnterScope(int offs, bool scan = false)
    {
        assert(info.compVarScopesCount is not 0);

        if (compNextEnterScopeIndex < info.compVarScopesCount)
        {
            ref var nextEnterScope = ref compEnterScopeList(compNextEnterScopeIndex);
            assert(!Unsafe.IsNullRef(in nextEnterScope));

            var nextEnterOff = nextEnterScope.vsdLifeBeg;
            assert(scan || (offs <= nextEnterOff));

            if (!scan)
            {
                if (offs == nextEnterOff)
                {
                    compNextEnterScopeIndex++;
                    return ref nextEnterScope;
                }
            }
            else
            {
                if (nextEnterOff <= offs)
                {
                    compNextEnterScopeIndex++;
                    return ref nextEnterScope;
                }
            }
        }
        return ref Unsafe.NullRef<VarScopeDsc>();
    }

    public ref VarScopeDsc compGetNextExitScope(int offs, bool scan = false)
    {
        assert(info.compVarScopesCount is not 0);

        if (compNextExitScopeIndex < info.compVarScopesCount)
        {
            ref var nextExitScope = ref compExitScopeList(compNextExitScopeIndex);
            assert(!Unsafe.IsNullRef(in nextExitScope));

            var nextExitOffs = nextExitScope.vsdLifeEnd;
            assert(scan || (offs <= nextExitOffs));

            if (!scan)
            {
                if (offs == nextExitOffs)
                {
                    compNextExitScopeIndex++;
                    return ref nextExitScope;
                }
            }
            else
            {
                if (nextExitOffs <= offs)
                {
                    compNextExitScopeIndex++;
                    return ref nextExitScope;
                }
            }
        }
        return ref Unsafe.NullRef<VarScopeDsc>();
    }

    /// <summary>get a string describing tiered compilation settings for this method</summary>
    /// <param name="wantShortName">true if a short name is ok (say for using in file names)</param>
    /// <returns>String describing tiering decisions for this method, including cases where the jit codegen will differ from what the runtime requested.</returns>
    public unsafe string compGetTieringName(bool wantShortName = false)
    {
        var tier0 = opts.jitFlags->IsSet(JitFlags.JIT_FLAG_TIER0);
        var tier1 = opts.jitFlags->IsSet(JitFlags.JIT_FLAG_TIER1);
        var instrumenting = opts.jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_INSTR);

        if (!opts.compMinOptsIsSet)
        {
            // If 'compMinOptsIsSet' is not set, just return here. Otherwise, if this method is called
            // by the assertAbort(), we would recursively call assert while trying to get MinOpts()
            // and eventually stackoverflow.
            return "Optimization-Level-Not-Yet-Set";
        }

        assert(!tier0 || !tier1); // We don't expect multiple TIER flags to be set at one time.

        if (tier0)
        {
            return instrumenting ? "Instrumented Tier0" : "Tier0";
        }
        else if (tier1)
        {
            if (opts.IsOSR)
            {
                return instrumenting ? "Instrumented Tier1-OSR" : "Tier1-OSR";
            }
            else
            {
                return instrumenting ? "Instrumented Tier1" : "Tier1";
            }
        }
        else if (opts.OptimizationEnabled)
        {
            if (compSwitchedToOptimized)
            {
                return wantShortName ? "Tier0-FullOpts" : "Tier-0 switched to FullOpts";
            }
            else
            {
                return "FullOpts";
            }
        }
        else if (MinOpts)
        {
            if (compSwitchedToMinOpts)
            {
                if (compSwitchedToOptimized)
                {
                    return wantShortName ? "Tier0-FullOpts-MinOpts" : "Tier-0 switched to FullOpts, then to MinOpts";
                }
                else
                {
                    return wantShortName ? "Tier0-MinOpts" : "Tier-0 switched MinOpts";
                }
            }
            else
            {
                return "MinOpts";
            }
        }
        else if (opts.compDbgCode)
        {
            return "Debug";
        }
        else
        {
            return wantShortName ? "Unknown" : "Unknown optimization level";
        }
    }

    public string compRegVarName(regNumber reg, bool displayVar = false, bool isFloatReg = false)
    {
        if (Configuration.DEBUG && Configuration.TARGET_ARM)
        {
            isFloatReg = genIsValidFloatReg(reg);
        }

        if (Configuration.DEBUG && displayVar && (reg != REG_NA))
        {
            var varName = compVarName(reg, isFloatReg);

            if (varName is not null)
            {
                return $"{reg.Name}'{varName}'";
            }
        }

        // no debug info required or no variable in that register -> return standard name
        return reg.Name;
    }

    public unsafe void compResetScopeLists()
    {
        if (info.compVarScopesCount is 0)
        {
            return;
        }

        compNextExitScopeIndex = 0;
        compNextEnterScopeIndex = 0;
    }

    public bool compInlineStress()
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.JITStressIsOnlyAvailableInDebugBuilds);
            return false;
        }

        return compStressCompile(STRESS_LEGACY_INLINE, 50);
    }

    public bool compAsyncInliningStress()
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.AsyncInliningStressIsOnlyAvailableInDebugBuilds);
            return false;
        }

        if (JitConfig.JitStressAsyncInlining != 0)
        {
            return true;
        }

        return impInlineRoot.compIsAsync && compStressCompile(STRESS_ASYNC_INLINE, 50);
    }

    public int compAsyncInliningStressSeed()
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.AsyncInliningStressIsOnlyAvailableInDebugBuilds);
        }

        var seed = JitConfig.JitStressAsyncInlining;

        if (seed == 0)
        {
            seed = JitStressLevel;

            if (seed == 0)
            {
                seed = 2;
            }
        }

        return seed;
    }

    /// <summary>determine if a stress mode should be enabled</summary>
    /// <param name="stressArea">stress mode to possibly enable</param>
    /// <param name="weightPercentage">percent of time this mode should be turned on (range 0 to 100); weight 0 effectively disables</param>
    /// <returns>true if this stress mode is enabled</returns>
    /// <remarks>
    ///   <para>Methods may be excluded from stress via name or hash.</para>
    ///   <para>Particular stress modes may be disabled or forcibly enabled.</para>
    ///   <para>With JitStress=2, some stress modes are enabled regardless of weight; these modes are the ones after COUNT_VARN in the enumeration.</para>
    ///   <para>For other modes or for nonzero JitStress values, stress will be enabled selectively for roughly weight% of methods.</para>
    /// </remarks>
    public bool compStressCompile(compStressArea stressArea, int weightPercentage)
    {
        if (!Configuration.DEBUG)
        {
            return false;
        }

        // This can be called early, before info is fully set up.
        if (string.IsNullOrEmpty(info.compMethodName) || string.IsNullOrEmpty(info.compFullName))
        {
            return false;
        }

        // Inlinees defer to the root method for stress, so that we can
        // more easily isolate methods that cause stress failures.
        if (compIsForInlining)
        {
            return impInlineRoot.compStressCompile(stressArea, weightPercentage);
        }

        var doStress = compStressCompileHelper(stressArea, weightPercentage);

        if (doStress)
        {
            ref var activeStressModes = ref GetDebugData().CompActiveStressModes;
            var stressAreaIndex = (int)(stressArea);

            if (activeStressModes[stressAreaIndex] == 0)
            {
                if (verbose)
                {
                    var stressModeName = Encoding.ASCII.GetString(DebugData.CompStressData.ModeNamesUtf8[stressAreaIndex]);
                    jitprintf($"\n\n*** JitStress: {stressModeName} ***\n\n");
                }
            }

            activeStressModes[stressAreaIndex] = 1;
        }

        return doStress;
    }

    public static uint compStressAreaHash(compStressArea area)
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.JITStressIsOnlyAvailableInDebugBuilds);
            return default;
        }

        ref var hashCode = ref DebugData.CompStressData.AreaHashes[(int)area];
        var result = unchecked((uint)Volatile.Read(ref hashCode));

        if (result == 0)
        {
            result = HashStressModeName(DebugData.CompStressData.ModeNamesUtf8[(int)area]);

            if (result == 0)
            {
                result = 1;
            }

            _ = Interlocked.Exchange(ref hashCode, unchecked((int)result));
        }

        return result;
    }

    private static uint HashStressModeName(ReadOnlySpan<byte> stressModeName)
    {
        var hash = 5381;

        foreach (var value in stressModeName)
        {
            hash = unchecked(((hash << 5) + hash) ^ value);
        }

        return unchecked((uint)hash);
    }

    private static unsafe bool StressModeNamesContain(byte* names, ReadOnlySpan<byte> stressModeName)
    {
        return (names is not null) && (MemoryMarshal.CreateReadOnlySpanFromNullTerminated(names).IndexOf(stressModeName) >= 0);
    }

    public unsafe bool compStressCompileHelper(compStressArea stressArea, int weightPercentage)
    {
        if (!Configuration.DEBUG)
        {
            return false;
        }

        if (!compAllowStress)
        {
            return false;
        }

        var stressModeName = DebugData.CompStressData.ModeNamesUtf8[(int)stressArea].AsSpan();

        if (StressModeNamesContain(JitConfig.JitStressModeNamesNot, stressModeName))
        {
            return false;
        }

        var namesAllow = JitConfig.JitStressModeNamesAllow;

        if ((namesAllow is not null) && !StressModeNamesContain(namesAllow, stressModeName))
        {
            return false;
        }

        var names = JitConfig.JitStressModeNames;

        if (names is not null)
        {
            if (StressModeNamesContain(names, stressModeName))
            {
                return true;
            }

            if (JitConfig.JitStressModeNamesOnly != 0)
            {
                return false;
            }
        }

        var stressLevel = JitStressLevel;
        assert((uint)weightPercentage <= MAX_STRESS_WEIGHT);

        if ((stressLevel == 0) || (weightPercentage == 0))
        {
            return false;
        }

        if ((stressArea > STRESS_COUNT_VARN) && (stressLevel == 2))
        {
            return true;
        }

        if (weightPercentage == MAX_STRESS_WEIGHT)
        {
            return true;
        }

        assert(stressArea != STRESS_NONE);
        var hash = (unchecked((uint)info.compMethodHash()) ^ compStressAreaHash(stressArea) ^ unchecked((uint)stressLevel)) % MAX_STRESS_WEIGHT;
        assert((hash < MAX_STRESS_WEIGHT) && ((uint)weightPercentage <= MAX_STRESS_WEIGHT));

        return hash < (uint)weightPercentage;
    }

    private static ConfigMethodRange s_onlyOptimizeRange;

    protected void compInitDebuggingInfo()
    {
        if (Configuration.DEBUG && verbose)
        {
            jitprintf($"*************** In compInitDebuggingInfo() for {info.compFullName}\n");
        }

        //
        // Get hold of the local variable records, if there are any
        //

        info.compVarScopesCount = 0;

        if (opts.compScopeInfo)
        {
            eeGetVars();
        }

        compInitVarScopeMap();

        if (opts.compScopeInfo || opts.compDbgCode)
        {
            compInitScopeLists();
        }

        //
        // Read the stmt-offsets table and the line-number table
        //

        info.compStmtOffsetsImplicit = ICorDebugInfo.NO_BOUNDARIES;

        // We can only report debug info for EnC at places where the stack is empty.
        // Actually, at places where there are not live temps. Else, we won't be able
        // to map between the old and the new versions correctly as we won't have
        // any info for the live temps.

        assert(!opts.compDbgEnC || !opts.compDbgInfo || ((info.compStmtOffsetsImplicit & ~ICorDebugInfo.STACK_EMPTY_BOUNDARIES) == 0));

        info.compStmtOffsetsCount = 0;

        if (opts.compDbgInfo)
        {
            // Get hold of the line# records, if there are any
            eeGetStmtOffsets();

            if (Configuration.DEBUG && verbose)
            {
                jitprintf($"info.compStmtOffsetsCount    = {info.compStmtOffsetsCount}\n");
                jitprintf($"info.compStmtOffsetsImplicit = {(int)(info.compStmtOffsetsImplicit):X4}h");

                if (info.compStmtOffsetsImplicit != ICorDebugInfo.NO_BOUNDARIES)
                {
                    jitprintf(" ( ");

                    if ((info.compStmtOffsetsImplicit & ICorDebugInfo.STACK_EMPTY_BOUNDARIES) != 0)
                    {
                        jitprintf("STACK_EMPTY ");
                    }

                    if ((info.compStmtOffsetsImplicit & ICorDebugInfo.NOP_BOUNDARIES) != 0)
                    {
                        jitprintf("NOP ");
                    }

                    if ((info.compStmtOffsetsImplicit & ICorDebugInfo.CALL_SITE_BOUNDARIES) != 0)
                    {
                        jitprintf("CALL_SITE ");
                    }

                    jitprintf(")");
                }
                jitprintf("\n");

                var stmtOffsets = info.compStmtOffsets.AsSpan(0, info.compStmtOffsetsCount);

                for (var i = 0; i < stmtOffsets.Length; i++)
                {
                    jitprintf($"{i:D2}) IL_{stmtOffsets[i]:X4}h\n");
                }
            }
        }
    }

    private readonly struct PreImportPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            if (compiler.compIsForInlining)
            {
                // Notify root instance that an inline attempt is about to import IL
                assert(compiler.impInlineRoot._inlineStrategy is not null);
                compiler.impInlineRoot._inlineStrategy.NoteImport();
            }

            VarSetOps.AssignAllowUninitRhs(compiler, ref compiler.compCurLife, VarSetOps.UninitVal());
            return PhaseStatus.MODIFIED_EVERYTHING;
        }
    }

    private readonly struct PrepareToInstrumentPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgPrepareToInstrumentMethod();
        }
    }

    private readonly struct IncorporateProfilePhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgIncorporateProfileData();
        }
    }

    private readonly struct ImportPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgImport();
        }
    }

    private readonly struct InstrumentMethodPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgInstrumentMethod();
        }
    }

    private readonly struct TransformPatchpointsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgTransformPatchpoints();
        }
    }

    private readonly struct TransformIndirectCallsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgTransformIndirectCalls();
        }
    }

    private readonly struct PostImportationCleanupPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgPostImportationCleanup();
        }
    }

    private readonly struct SaveAsyncContextsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.SaveAsyncContexts();
        }
    }

    private readonly struct CanonicalizeFirstBBPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgCanonicalizeFirstBB();
        }
    }

    private readonly struct EarlyQmarkExpansionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            // The Action phase reports changes regardless of the expansion result.
            _ = compiler.fgExpandQmarkNodes(early: true);
            return PhaseStatus.MODIFIED_EVERYTHING;
        }
    }

    private readonly struct HeadTailMergePhaseAction : ICompilerPhaseAction
    {
        private readonly bool _isFirstPass;

        public HeadTailMergePhaseAction(bool isFirstPass)
        {
            _isFirstPass = isFirstPass;
        }

        public PhaseStatus Invoke(Compiler compiler)
        {
            _ = compiler.fgHeadTailMerge(_isFirstPass);
            return PhaseStatus.MODIFIED_EVERYTHING;
        }
    }

    private readonly struct PostMorphPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            // Fix any LclVar annotations on discarded struct promotion temps for implicit by-ref args
            compiler.fgMarkDemotedImplicitByRefArgs();
            compiler.lvaRefCountState = RCS_INVALID;
            compiler.fgLocalVarLivenessDone = false;
            _ = compiler.fgExpandQmarkNodes(early: false);

            if (Configuration.DEBUG)
            {
                compiler.compCurBB = null;
            }

            // Enable IR checks
            compiler.activePhaseChecks |= PhaseChecks.CHECK_IR;
            return PhaseStatus.MODIFIED_EVERYTHING;
        }
    }

    private readonly struct AdjustThrowLikelihoodsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            // Native ActionPhase discards a functor's returned status.
            _ = ProfileSynthesis.AdjustThrowEdgeLikelihoods(compiler);
            return PhaseStatus.MODIFIED_EVERYTHING;
        }
    }

    private readonly struct DfsBlocksPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgDfsBlocksAndRemove();
        }
    }

    private readonly struct RemoveEmptyFinallyPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgRemoveEmptyFinally();
        }
    }

    private readonly struct RemoveEmptyTryPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgRemoveEmptyTry();
        }
    }

    private readonly struct RemoveEmptyTryCatchFaultPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgRemoveEmptyTryCatchOrTryFault();
        }
    }

    private readonly struct RepairProfilePhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgRepairProfile();
        }
    }

    private readonly struct UpdateFlowGraphPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgUpdateFlowGraphPhase();
        }
    }

    private readonly struct MorphInitPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgMorphInit();
        }
    }

    private readonly struct InlinePhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgInline();
        }
    }

    private readonly struct PostInlineNoReturnCleanupPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgPostInlineNoReturnCleanup();
        }
    }

    private readonly struct ResolveGDVsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgResolveGDVs();
        }
    }

    private readonly struct AddInternalPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgAddInternal();
        }
    }

    private readonly struct SwiftErrorReturnsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgAddSwiftErrorReturns();
        }
    }

    private readonly struct PromoteStructsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgPromoteStructs();
        }
    }

    private readonly struct LocalMorphPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgLocalMorph();
        }
    }

    private readonly struct OptimizeMaskConversionsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgOptimizeMaskConversions();
        }
    }

    private readonly struct EarlyLivenessPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgEarlyLiveness();
        }
    }

    private readonly struct ForwardSubstitutionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgForwardSub();
        }
    }

    private readonly struct PhysicalPromotionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.PhysicalPromotion();
        }
    }

    private readonly struct UnpinNonMovableLocalsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgUnpinNonMovableLocals();
        }
    }

    private readonly struct ImplicitByRefCopyOmissionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgMarkImplicitByRefCopyOmissionCandidates();
        }
    }

    private readonly struct RetypeImplicitByRefArgsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgRetypeImplicitByRefArgs();
        }
    }

    private readonly struct MorphBlocksPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgMorphBlocks();
        }
    }

    private readonly struct SsaBuildPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgSsaBuild();
        }
    }

    private readonly struct EarlyPropPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optEarlyProp();
        }
    }

    private readonly struct ValueNumberPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgValueNumber();
        }
    }

    private readonly struct HoistLoopCodePhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optHoistLoopCode();
        }
    }

    private readonly struct VnCopyPropPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optVnCopyProp();
        }
    }

    private readonly struct RedundantBranchesPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optRedundantBranches();
        }
    }

    private readonly struct OptimizeCSEsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            compiler.optOptimizeCSEs();
            return PhaseStatus.MODIFIED_EVERYTHING;
        }
    }

    private readonly struct BoundsCheckCoalescePhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optBoundsCheckCoalesce();
        }
    }

    private readonly struct AssertionPropMainPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optAssertionPropMain();
        }
    }

    private readonly struct RangeCheckPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.rangeCheckPhase();
        }
    }

    private readonly struct InductionVariablesPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optInductionVariables();
        }
    }

    private readonly struct VNBasedDeadStoreRemovalPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optVNBasedDeadStoreRemoval();
        }
    }

    private readonly struct RangeCheckCloningPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optRangeCheckCloning();
        }
    }

    private readonly struct VNBasedIntrinsicExpansionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgVNBasedIntrinsicExpansion();
        }
    }

    private readonly struct MergeFinallyChainsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgMergeFinallyChains();
        }
    }

    private readonly struct CloneFinallyPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgCloneFinally();
        }
    }

    private readonly struct ComputeBlockWeightsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgComputeBlockWeights();
        }
    }

    private readonly struct OptimizeFlowPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optOptimizeFlow();
        }
    }

    private readonly struct FindLoopsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optFindLoopsPhase();
        }
    }

    private readonly struct InvertLoopsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optInvertLoops();
        }
    }

    private readonly struct SetBlockWeightsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optSetBlockWeights();
        }
    }

    private readonly struct CloneLoopsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optCloneLoops();
        }
    }

    private readonly struct UnrollLoopsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optUnrollLoops();
        }
    }

    private readonly struct ComputeDominatorsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgComputeDominators();
        }
    }

    private readonly struct StressSplitTreePhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.StressSplitTree();
        }
    }

    private readonly struct RemoveUnreachableTryPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgRemoveUnreachableTry();
        }
    }

    private readonly struct CreateFuncletsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgCreateFunclets();
        }
    }

    private readonly struct LateCastExpansionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgLateCastExpansion();
        }
    }

    private readonly struct ExpandRuntimeLookupsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgExpandRuntimeLookups();
        }
    }

    private readonly struct ExpandStaticInitPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgExpandStaticInit();
        }
    }

    private readonly struct ExpandThreadLocalAccessPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgExpandThreadLocalAccess();
        }
    }

    private readonly struct ExpandStackArrayAllocationsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgExpandStackArrayAllocations();
        }
    }

    private readonly struct InsertGCPollsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgInsertGCPolls();
        }
    }

    private readonly struct MorphArrayPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgMorphArrayOps();
        }
    }

    private readonly struct MarkLocalVarsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.lvaMarkLocalVars();
        }
    }

    private readonly struct FindOperOrderPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgFindOperOrder();
        }
    }

    private readonly struct SetBlockOrderPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgSetBlockOrder();
        }
    }

    private readonly struct SwitchRecognitionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optRecognizeAndOptimizeSwitchJumps();
        }
    }

    private readonly struct OptimizeBoolsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optOptimizeBools();
        }
    }

    private readonly struct IfConversionPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optIfConversion();
        }
    }

    private readonly struct OptimizePreLayoutPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optOptimizePreLayout();
        }
    }

    private readonly struct TransformAsyncPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.TransformAsync();
        }
    }

    private readonly struct GSPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.gsPhase();
        }
    }

    private readonly struct WasmEHFlowPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmEhFlow();
        }
    }

    private readonly struct WasmRepairTryEntriesPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmRepairTryEntries();
        }
    }

    private readonly struct WasmTransformSccsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmTransformSccs();
        }
    }

    private readonly struct WasmProfInstrumentPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmProfInstrument();
        }
    }

    private readonly struct LateLivenessPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgLateLiveness();
        }
    }

    private readonly struct WasmForwardLocalCopiesPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmForwardLocalCopies();
        }
    }

    private readonly struct WasmVirtualIPPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmVirtualIP();
        }
    }

    private readonly struct WasmGCRefCandidatesPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmFindGCRefCandidates();
        }
    }

    private readonly struct WasmSpillRefsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmSpillRefs();
        }
    }

    private readonly struct RegisterAllocationPhaseAction : ICompilerPhaseAction
    {
        private readonly IRegAlloc _regAlloc;

        public RegisterAllocationPhaseAction(IRegAlloc regAlloc)
        {
            _regAlloc = regAlloc;
        }

        public PhaseStatus Invoke(Compiler compiler)
        {
            return _regAlloc.DoRegisterAllocation();
        }
    }

    private readonly struct WasmControlFlowPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgWasmControlFlow();
        }
    }

    private readonly struct SearchImprovedLayoutPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgSearchImprovedLayout();
        }
    }

    private readonly struct OptimizePostLayoutPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.optOptimizePostLayout();
        }
    }

    private readonly struct DetermineFirstColdBlockPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.fgDetermineFirstColdBlock();
        }
    }

    private readonly struct PlaceLoopAlignInstructionsPhaseAction : ICompilerPhaseAction
    {
        public PhaseStatus Invoke(Compiler compiler)
        {
            return compiler.placeLoopAlignInstructions();
        }
    }

    /// <summary>run phases needed for compilation</summary>
    /// <param name="methodCodePtr">address of generated code</param>
    /// <param name="methodCodeSize">size of the generated code (hot + cold sections)</param>
    /// <param name="jitFlags">flags controlling jit behavior</param>
    /// <remarks>
    ///   <para>This is the most interesting 'top level' function in the JIT and goes through the operations of importing, morphing, optimizations and code generation. </para>
    ///   <para>This is called from the EE through the CILJit.compileMethod function.</para>
    ///   <para>For an overview of the structure of the JIT, see: https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/jit/ryujit-overview.md</para>
    ///   <para>Also called for inlinees, though they will only be run through the first few phases.</para>
    /// </remarks>
    protected unsafe void compCompile(out void* methodCodePtr, out int methodCodeSize, JitFlags* jitFlags)
    {
        compFunctionTraceStart();

        // Enable flow graph checks
        activePhaseChecks |= PhaseChecks.CHECK_FG;

        // Prepare for importation
        DoPhase(this, PHASE_PRE_IMPORT, default(PreImportPhaseAction));

        // If we're going to instrument code, we may need to prepare before we import.
        // Also do this before we read in any profile data.
        if (jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_INSTR))
        {
            DoPhase(this, PHASE_IBCPREP, default(PrepareToInstrumentPhaseAction));
        }

        // Incorporate profile data.
        //   Note: the importer is sensitive to block weights, so this has to happen before importation.
        activePhaseChecks |= PhaseChecks.CHECK_PROFILE | PhaseChecks.CHECK_PROFILE_FLAGS;
        DoPhase(this, PHASE_INCPROFILE, default(IncorporateProfilePhaseAction));

        activePhaseChecks |= PhaseChecks.CHECK_FG_INIT_BLOCK;
        DoPhase(this, PHASE_CANONICALIZE_ENTRY, default(CanonicalizeFirstBBPhaseAction));

        // If we are doing OSR, update flow to initially reach the appropriate IL offset.
        if (opts.IsOSR)
        {
            fgFixEntryFlowForOSR();
        }

        // Enable the post-phase checks that use internal logic to decide when checking makes sense.
        activePhaseChecks |= PhaseChecks.CHECK_EH | PhaseChecks.CHECK_LOOPS | PhaseChecks.CHECK_UNIQUE | PhaseChecks.CHECK_LINKED_LOCALS;

        // Import: convert the instrs in each basic block to a tree based intermediate representation
        activePhaseChecks |= PhaseChecks.CHECK_IR | PhaseChecks.CHECK_IR_RELAXED;
        DoPhase(this, PHASE_IMPORTATION, default(ImportPhaseAction));

        // If this is a failed inline attempt, we're done.
        if (compIsForInlining && compInlineResult.IsFailure)
        {
            if (Configuration.FEATURE_JIT_METHOD_PERF && (compJitTimer is not null))
            {
                if (JitConfig.JitEECallTimingInfo is not 0)
                {
                    EndPhase(PHASE_CLR_API);
                }

                compJitTimer.Terminate(this, ref CompTimeSummaryInfo.s_compTimeSummary, includePhases: false);
            }

            methodCodePtr = null;
            methodCodeSize = 0;
            return;
        }

        DoPhase(this, PHASE_EARLY_QMARK_EXPANSION, default(EarlyQmarkExpansionPhaseAction));

        // If instrumenting, add block and class probes.
        if (jitFlags->IsSet(JitFlags.JIT_FLAG_PGO_INSTR))
        {
            DoPhase(this, PHASE_IBCINSTR, default(InstrumentMethodPhaseAction));
        }

        // Expand any patchpoints
        DoPhase(this, PHASE_PATCHPOINTS, default(TransformPatchpointsPhaseAction));

        // Transform indirect calls that require control flow expansion.
        DoPhase(this, PHASE_INDXCALL, default(TransformIndirectCallsPhaseAction));

        // Cleanup un-imported BBs, cleanup un-imported or partially imported try regions, add OSR step blocks.
        DoPhase(this, PHASE_POST_IMPORT, default(PostImportationCleanupPhaseAction));

        // Capture and restore contexts around the body, if needed.
        DoPhase(this, PHASE_ASYNC_SAVE_CONTEXTS, default(SaveAsyncContextsPhaseAction));

        // If we're importing for inlining, we're done.
        if (compIsForInlining)
        {
            if (Configuration.FEATURE_JIT_METHOD_PERF && (compJitTimer is not null))
            {
                if (JitConfig.JitEECallTimingInfo is not 0)
                {
                    EndPhase(PHASE_CLR_API);
                }

                compJitTimer.Terminate(this, ref CompTimeSummaryInfo.s_compTimeSummary, false);
            }

            methodCodePtr = null;
            methodCodeSize = 0;
            return;
        }

        // At this point in the phase list, all the inlinee phases have
        // been run, and inlinee compiles have exited, so we should only
        // get this far if we are jitting the root method.
        noway_assert(!compIsForInlining);

        // Prepare for the morph phases
        DoPhase(this, PHASE_MORPH_INIT, default(MorphInitPhaseAction));

        // Inline callee methods into this root method
        DoPhase(this, PHASE_MORPH_INLINE, default(InlinePhaseAction));

        // Record "start" values for post-inlining cycles and elapsed time.
        RecordStateAtEndOfInlining();

        if (opts.OptimizationEnabled)
        {
            // Trim dead code that follows no-return calls introduced by inlining, so subsequent phases see a cleaner flow graph.
            DoPhase(this, PHASE_POST_INLINE_NORETURN, default(PostInlineNoReturnCleanupPhaseAction));

            // Try and resolve GDV checks if improved types were found during inlining
            DoPhase(this, PHASE_RESOLVE_GDVS, default(ResolveGDVsPhaseAction));

            // Build post-order and remove dead blocks
            DoPhase(this, PHASE_DFS_BLOCKS1, default(DfsBlocksPhaseAction));
        }

        // Transform each GT_ALLOCOBJ node into either an allocation helper call or local variable allocation on the stack.
        var objectAllocator = new ObjectAllocator(this);

        if (compObjectStackAllocation && opts.OptimizationEnabled)
        {
            objectAllocator.EnableObjectStackAllocation();
        }

        objectAllocator.Run(); // PHASE_ALLOCATE_OBJECTS

        // Add any internal blocks/trees we may need
        DoPhase(this, PHASE_MORPH_ADD_INTERNAL, default(AddInternalPhaseAction));

        if (Configuration.SWIFT_SUPPORT)
        {
            // Transform GT_RETURN nodes into GT_SWIFT_ERROR_RET nodes if this method has Swift error handling
            DoPhase(this, PHASE_SWIFT_ERROR_RET, default(SwiftErrorReturnsPhaseAction));
        }

        // Remove empty try regions (try/finally)
        DoPhase(this, PHASE_EMPTY_TRY, default(RemoveEmptyTryPhaseAction));

        // Remove empty try regions (try/catch/fault)
        DoPhase(this, PHASE_EMPTY_TRY_CATCH_FAULT, default(RemoveEmptyTryCatchFaultPhaseAction));

        // Remove empty finally regions
        DoPhase(this, PHASE_EMPTY_FINALLY, default(RemoveEmptyFinallyPhaseAction));

        // Streamline chains of finally invocations
        DoPhase(this, PHASE_MERGE_FINALLY_CHAINS, default(MergeFinallyChainsPhaseAction));

        // Clone code in finallys to reduce overhead for non-exceptional paths
        DoPhase(this, PHASE_CLONE_FINALLY, default(CloneFinallyPhaseAction));

        // Do some flow-related optimizations
        if (opts.OptimizationEnabled)
        {
            // Tail merge
            DoPhase(this, PHASE_HEAD_TAIL_MERGE, new HeadTailMergePhaseAction(isFirstPass: true));

            // Run an early flow graph simplification pass
            DoPhase(this, PHASE_EARLY_UPDATE_FLOW_GRAPH, default(UpdateFlowGraphPhaseAction));
        }

        // Promote struct locals
        DoPhase(this, PHASE_PROMOTE_STRUCTS, default(PromoteStructsPhaseAction));

        // Enable early ref counting of locals
        lvaRefCountState = RCS_EARLY;

        if (opts.OptimizationEnabled)
        {
            // Build post-order and remove dead blocks
            DoPhase(this, PHASE_DFS_BLOCKS2, default(DfsBlocksPhaseAction));

            fgNodeThreading = NodeThreading.AllLocals;
        }

        // Simplify local accesses and analyze address exposure.
        DoPhase(this, PHASE_LOCAL_MORPH, default(LocalMorphPhaseAction));

        // Optimize away conversions to/from masks in local variables.
        DoPhase(this, PHASE_OPTIMIZE_MASK_CONVERSIONS, default(OptimizeMaskConversionsPhaseAction));

        // Do an early pass of liveness for forward sub and morph.
        // This data is valid until after morph.
        DoPhase(this, PHASE_EARLY_LIVENESS, default(EarlyLivenessPhaseAction));

        // Run a simple forward substitution pass.
        DoPhase(this, PHASE_FWD_SUB, default(ForwardSubstitutionPhaseAction));

        // Promote struct locals based on primitive access patterns
        DoPhase(this, PHASE_PHYSICAL_PROMOTION, default(PhysicalPromotionPhaseAction));

        // Unpin pinned locals whose value is provably non-movable.
        DoPhase(this, PHASE_UNPIN_LOCALS, default(UnpinNonMovableLocalsPhaseAction));

        // Expose candidates for implicit byref last-use copy elision.
        DoPhase(this, PHASE_IMPBYREF_COPY_OMISSION, default(ImplicitByRefCopyOmissionPhaseAction));

        // Locals tree list is no longer kept valid.
        fgEndLocalTreeLists();

        // Apply the type update to implicit byref parameters; also choose (based on address-exposed
        // analysis) which implicit byref promotions to keep (requires copy to initialize) or discard.
        if (Configuration.DEBUG)
        {
            fgImplicitByRefLclFldsStale = true;
        }
        DoPhase(this, PHASE_MORPH_IMPBYREF, default(RetypeImplicitByRefArgsPhaseAction));

        if (Configuration.DEBUG)
        {
            // Now that locals have address-taken and implicit byref marked, we can safely apply stress.
            lvaStressLclFld();
            fgStress64RsltMul();
        }

        // Morph the trees in all the blocks of the method
        if (Configuration.DEBUG)
        {
            fgImplicitByRefLclFldsStale = false;
        }
        var preMorphBBCount = fgBBcount;
        DoPhase(this, PHASE_MORPH_GLOBAL, default(MorphBlocksPhaseAction));

        // Global morph restores the strict IR flag invariants.
        activePhaseChecks &= ~PhaseChecks.CHECK_IR_RELAXED;

        DoPhase(this, PHASE_POST_MORPH, default(PostMorphPhaseAction));

        if (opts.OptimizationEnabled)
        {
            // Compute the block weights
            DoPhase(this, PHASE_COMPUTE_BLOCK_WEIGHTS, default(ComputeBlockWeightsPhaseAction));

            // Try again to remove empty try finally/fault clauses
            DoPhase(this, PHASE_EMPTY_FINALLY_2, default(RemoveEmptyFinallyPhaseAction));

            // Remove empty try regions (try/finally)
            DoPhase(this, PHASE_EMPTY_TRY_2, default(RemoveEmptyTryPhaseAction));

            // Remove empty try regions (try/catch/fault)
            DoPhase(this, PHASE_EMPTY_TRY_CATCH_FAULT_2, default(RemoveEmptyTryCatchFaultPhaseAction));

            // Run some flow graph optimizations (but don't reorder)
            DoPhase(this, PHASE_OPTIMIZE_FLOW, default(OptimizeFlowPhaseAction));

            // Second pass of tail merge
            DoPhase(this, PHASE_HEAD_TAIL_MERGE2, new HeadTailMergePhaseAction(isFirstPass: false));

            // Compute DFS tree and remove all unreachable blocks.
            DoPhase(this, PHASE_DFS_BLOCKS3, default(DfsBlocksPhaseAction));

            // Adjust heuristic-derived edge likelihoods into paths that are known to throw.
            DoPhase(this, PHASE_ADJUST_THROW_LIKELIHOODS, default(AdjustThrowLikelihoodsPhaseAction));

            // Discover and classify natural loops (e.g. mark iterative loops as such).
            DoPhase(this, PHASE_FIND_LOOPS, default(FindLoopsPhaseAction));

            // Re-establish profile consistency, now that inlining and morph have run.
            DoPhase(this, PHASE_REPAIR_PROFILE_POST_MORPH, default(RepairProfilePhaseAction));

            // Invert loops
            DoPhase(this, PHASE_INVERT_LOOPS, default(InvertLoopsPhaseAction));

            // Scale block weights and mark run rarely blocks.
            DoPhase(this, PHASE_SET_BLOCK_WEIGHTS, default(SetBlockWeightsPhaseAction));

            // Clone loops with optimization opportunities, and choose one based on dynamic condition evaluation.
            DoPhase(this, PHASE_CLONE_LOOPS, default(CloneLoopsPhaseAction));

            // Unroll loops
            DoPhase(this, PHASE_UNROLL_LOOPS, default(UnrollLoopsPhaseAction));

            // Compute dominators and exceptional entry blocks
            DoPhase(this, PHASE_COMPUTE_DOMINATORS, default(ComputeDominatorsPhaseAction));
        }

        // Decide the kind of code we want to generate. Done here, after the second
        // round of empty-EH removal above, so that EH eliminated post-morph doesn't
        // force fully-interruptible codegen / a frame pointer.
        fgSetOptions();

        // Morph multi-dimensional array operations.
        // (Consider deferring all array operation morphing, including single-dimensional array ops, from global morph to here, so cloning doesn't have to deal with morphed forms.)
        DoPhase(this, PHASE_MORPH_MDARR, default(MorphArrayPhaseAction));

        // Create the variable table (and compute variable ref counts)
        DoPhase(this, PHASE_MARK_LOCAL_VARS, default(MarkLocalVarsPhaseAction));

        // IMPORTANT, after this point, locals are ref counted.
        // However, ref counts are not kept incrementally up to date.
        assert(lvaLocalVarRefCounted);

        // Figure out the order in which operators are to be evaluated
        DoPhase(this, PHASE_FIND_OPER_ORDER, default(FindOperOrderPhaseAction));

        // Weave the tree lists.
        // Anyone who modifies the tree shapes after this point is responsible for calling fgSetStmtSeq() to keep the nodes properly linked.
        DoPhase(this, PHASE_SET_BLOCK_ORDER, default(SetBlockOrderPhaseAction));

        fgNodeThreading = NodeThreading.AllTrees;

        // At this point we know if we are fully interruptible or not
        if (opts.OptimizationEnabled)
        {
            var doSsa = true;
            var doEarlyProp = true;
            var doValueNum = true;
            var doLoopHoisting = true;
            var doCopyProp = true;
            var doOptimizeIVs = true;
            var doBranchOpt = true;
            var doCse = true;
            var doAssertionProp = true;
            var doVNBasedIntrinExpansion = true;
            var doRangeAnalysis = true;
            var doRangeCheckCloning = true;
            var doVNBasedDeadStoreRemoval = true;

            if (Configuration.DEBUG)
            {
                doSsa = (JitConfig.JitDoSsa != 0);
                doEarlyProp = doSsa && (JitConfig.JitDoEarlyProp != 0);
                doValueNum = doSsa && (JitConfig.JitDoValueNumber != 0);
                doLoopHoisting = doValueNum && (JitConfig.JitDoLoopHoisting != 0);
                doCopyProp = doValueNum && (JitConfig.JitDoCopyProp != 0);
                doBranchOpt = doValueNum && (JitConfig.JitDoRedundantBranchOpts != 0);
                doCse = doValueNum;
                doAssertionProp = doValueNum && (JitConfig.JitDoAssertionProp != 0);
                doRangeAnalysis = doAssertionProp && (JitConfig.JitDoRangeAnalysis != 0);
                doRangeCheckCloning = doValueNum && doRangeAnalysis;
                doOptimizeIVs = doAssertionProp && (JitConfig.JitDoOptimizeIVs != 0);
                doVNBasedDeadStoreRemoval = doValueNum && (JitConfig.JitDoVNBasedDeadStoreRemoval != 0);
                doVNBasedIntrinExpansion = doValueNum;
            }

            if (opts.optRepeat)
            {
                opts.optRepeatActive = true;
            }

            opts.optRepeatIteration++;

            while (opts.optRepeatIteration <= opts.optRepeatCount)
            {
                if (Configuration.DEBUG && verbose && opts.optRepeat)
                {
                    jitprintf($"\n*************** JitOptRepeat: iteration {opts.optRepeatIteration} of {opts.optRepeatCount}\n\n");
                }

                fgModified = false;

                if (doSsa)
                {
                    // Build up SSA form for the IR
                    DoPhase(this, PHASE_BUILD_SSA, default(SsaBuildPhaseAction));
                }
                else
                {
                    // At least do local var liveness; lowering depends on this.
                    fgSsaLiveness();
                }

                if (doEarlyProp)
                {
                    // Propagate array length and rewrite getType() method call
                    DoPhase(this, PHASE_EARLY_PROP, default(EarlyPropPhaseAction));
                }

                if (doValueNum)
                {
                    // Value number the trees
                    DoPhase(this, PHASE_VALUE_NUMBER, default(ValueNumberPhaseAction));
                }

                if (doLoopHoisting)
                {
                    // Hoist invariant code out of loops
                    DoPhase(this, PHASE_HOIST_LOOP_CODE, default(HoistLoopCodePhaseAction));
                }

                if (doCopyProp)
                {
                    // Perform VN based copy propagation
                    DoPhase(this, PHASE_VN_COPY_PROP, default(VnCopyPropPhaseAction));
                }

                if (doBranchOpt)
                {
                    // Optimize redundant branches
                    DoPhase(this, PHASE_OPTIMIZE_BRANCHES, default(RedundantBranchesPhaseAction));

                    // Jump threading invalidates SSA and value numbers, so rebuild them.
                    if (optRboNeedsSsaRebuild)
                    {
                        DoPhase(this, PHASE_BUILD_SSA, default(SsaBuildPhaseAction));
                        DoPhase(this, PHASE_VALUE_NUMBER, default(ValueNumberPhaseAction));
                    }
                }
                else
                {
                    // DFS tree is always invalid after this point.
                    fgInvalidateDfsTree();
                }

                // Later phases do not maintain SSA.
                fgSsaValid = false;

                if (doCse)
                {
                    // Remove common sub-expressions
                    DoPhase(this, PHASE_OPTIMIZE_VALNUM_CSES, default(OptimizeCSEsPhaseAction));
                }

                if (doAssertionProp)
                {
                    // Coalesce groups of constant-indexed bounds checks.
                    DoPhase(this, PHASE_BOUNDS_CHECK_COALESCE, default(BoundsCheckCoalescePhaseAction));

                    // Assertion propagation
                    DoPhase(this, PHASE_ASSERTION_PROP_MAIN, default(AssertionPropMainPhaseAction));
                }

                if (doRangeAnalysis)
                {
                    // Bounds check elimination via range analysis
                    DoPhase(this, PHASE_OPTIMIZE_INDEX_CHECKS, default(RangeCheckPhaseAction));
                }

                if (doOptimizeIVs)
                {
                    // Simplify and optimize induction variables used in natural loops
                    DoPhase(this, PHASE_OPTIMIZE_INDUCTION_VARIABLES, default(InductionVariablesPhaseAction));
                }

                fgInvalidateDfsTree();

                if (doVNBasedDeadStoreRemoval)
                {
                    // Note: this invalidates SSA and value numbers on tree nodes.
                    DoPhase(this, PHASE_VN_BASED_DEAD_STORE_REMOVAL, default(VNBasedDeadStoreRemovalPhaseAction));
                }

                if (doRangeCheckCloning)
                {
                    // Clone blocks with subsequent bounds checks
                    DoPhase(this, PHASE_RANGE_CHECK_CLONING, default(RangeCheckCloningPhaseAction));
                }

                if (doVNBasedIntrinExpansion)
                {
                    // Expand some intrinsics based on VN data
                    DoPhase(this, PHASE_VN_BASED_INTRINSIC_EXPAND, default(VNBasedIntrinsicExpansionPhaseAction));
                }

                // Conservatively mark all VNs as stale
                vnStore = null;

                if (fgModified)
                {
                    // update the flowgraph if we modified it during the optimization phase
                    DoPhase(this, PHASE_OPT_UPDATE_FLOW_GRAPH, default(UpdateFlowGraphPhaseAction));

                    // Clean up unreachable blocks.
                    // In opt-repeat builds, RecomputeFlowGraphAnnotations() will call
                    // fgDfsBlocksAndRemove() when resetting annotations between iterations.
                    // To avoid doing this expensive work twice per iteration, only run this
                    // phase on non-optRepeat builds or on the final optRepeat iteration.

                    if (!opts.optRepeat || (opts.optRepeatIteration == opts.optRepeatCount))
                    {
                        DoPhase(this, PHASE_OPT_DFS_BLOCKS, default(DfsBlocksPhaseAction));
                        fgInvalidateDfsTree();
                    }
                }

                // Iterate if requested, resetting annotations first.
                if (opts.optRepeatIteration == opts.optRepeatCount)
                {
                    // If we're done optimizing, just remove the PHIs
                    fgResetForSsa(deepClean: false);
                    break;
                }

                assert(opts.optRepeat);

                ResetOptAnnotations();
                RecomputeFlowGraphAnnotations();

                if (Configuration.DEBUG && verbose)
                {
                    jitprintf("Trees before next JitOptRepeat iteration:\n");
                    fgDispBasicBlocks(true);
                }
                opts.optRepeatIteration++;
            }

            if (opts.optRepeat)
            {
                opts.optRepeatActive = false;
            }
        }

        optLoopsCanonical = false;

        if (Configuration.DEBUG)
        {
            DoPhase(this, PHASE_STRESS_SPLIT_TREE, default(StressSplitTreePhaseAction));
        }

        // Try again to remove empty try finally/fault clauses
        DoPhase(this, PHASE_EMPTY_FINALLY_3, default(RemoveEmptyFinallyPhaseAction));

        // Remove empty try regions (try/finally)
        DoPhase(this, PHASE_EMPTY_TRY_3, default(RemoveEmptyTryPhaseAction));

        // Remove empty try regions (try/catch/fault)
        DoPhase(this, PHASE_EMPTY_TRY_CATCH_FAULT_3, default(RemoveEmptyTryCatchFaultPhaseAction));

        // Remove unreachable try regions.
        DoPhase(this, PHASE_REMOVE_UNREACHABLE_TRY, default(RemoveUnreachableTryPhaseAction));

        // Create funclets from the EH handlers.
        DoPhase(this, PHASE_CREATE_FUNCLETS, default(CreateFuncletsPhaseAction));

        // Expand casts
        DoPhase(this, PHASE_EXPAND_CASTS, default(LateCastExpansionPhaseAction));

        // Expand runtime lookups (an optimization but we'd better run it in tier0 too)
        DoPhase(this, PHASE_EXPAND_RTLOOKUPS, default(ExpandRuntimeLookupsPhaseAction));

        // Partially inline static initializations
        DoPhase(this, PHASE_EXPAND_STATIC_INIT, default(ExpandStaticInitPhaseAction));

        // Expand thread local access
        DoPhase(this, PHASE_EXPAND_TLS, default(ExpandThreadLocalAccessPhaseAction));

        // Expand stack allocated arrays
        DoPhase(this, PHASE_EXPAND_STACK_ARR, default(ExpandStackArrayAllocationsPhaseAction));

        // Insert GC Polls
        DoPhase(this, PHASE_INSERT_GC_POLLS, default(InsertGCPollsPhaseAction));

        if (opts.OptimizationEnabled)
        {
            // Conditional to switch conversion, and switch peeling
            DoPhase(this, PHASE_SWITCH_RECOGNITION, default(SwitchRecognitionPhaseAction));

            // Optimize boolean conditions
            DoPhase(this, PHASE_OPTIMIZE_BOOLS, default(OptimizeBoolsPhaseAction));

            // If conversion
            DoPhase(this, PHASE_IF_CONVERSION, default(IfConversionPhaseAction));

            // Run flow optimizations before reordering blocks
            DoPhase(this, PHASE_OPTIMIZE_PRE_LAYOUT, default(OptimizePreLayoutPhaseAction));

            // Ensure profile is consistent before starting backend phases
            DoPhase(this, PHASE_REPAIR_PROFILE_PRE_LAYOUT, default(RepairProfilePhaseAction));
        }

        // Stash the current estimate of the function's size if necessary.
        if (Configuration.DEBUG && verbose && opts.OptimizationEnabled)
        {
            var debugData = GetDebugData();
            debugData.SizeEstimate = 0;
            debugData.CycleEstimate = 0;

            foreach (var block in Blocks)
            {
                foreach (var stmt in block.Statements)
                {
                    debugData.SizeEstimate += stmt.CostSz;
                    debugData.CycleEstimate += stmt.CostEx;
                }
            }
        }

        activePhaseChecks |= PhaseChecks.CHECK_LIR_UNUSED_VALUES;

        // rationalize trees
        var rat = new Rationalizer(this);
        rat.Run(); // PHASE_RATIONALIZE

        fgNodeThreading = NodeThreading.LIR;

        // Enable this to gather statistical data such as
        // call and register argument info, flowgraph and loop info, etc.
        compJitStats();

        if (compIsAsync)
        {
            DoPhase(this, PHASE_ASYNC, default(TransformAsyncPhaseAction));
        }

        // GS security checks for unsafe buffers
        DoPhase(this, PHASE_GS_COOKIE, default(GSPhaseAction));

        if (Configuration.TARGET_WASM)
        {
            // Make EH continuation flow explicit
            DoPhase(this, PHASE_WASM_EH_FLOW, default(WasmEHFlowPhaseAction));

            // Clean up unreachable blocks.
            DoPhase(this, PHASE_DFS_BLOCKS_WASM, default(DfsBlocksPhaseAction));

            // Repair any multiple-entry try regions back to single entry.
            DoPhase(this, PHASE_WASM_REPAIR_TRY_ENTRIES, default(WasmRepairTryEntriesPhaseAction));

            // Transform any strongly connected components into reducible flow.
            DoPhase(this, PHASE_WASM_TRANSFORM_SCCS, default(WasmTransformSccsPhaseAction));

            // Insert EventPipe CPU-sampling samplepoints before lowering.
            DoPhase(this, PHASE_WASM_PROF_INSTRUMENT, default(WasmProfInstrumentPhaseAction));
        }

        // Assign registers to variables, etc.

        // Create the RA before Lowering, so that Lowering can call RA methods for
        // determining whether locals are register candidates and (for xarch) whether
        // a node is a containable memory op.
        _regAlloc = GetRegisterAllocator(this);

        // Lower
        _pLowering = new Lowering(this, _regAlloc);
        _pLowering.Run(); // PHASE_LOWERING

        // Set stack levels and analyze throw helper usage.
        // This may create throw helper calls that get lowered.
        var stackLevelSetter = new StackLevelSetter(this);
        stackLevelSetter.Run();
        _pLowering.FinalizeOutgoingArgSpace();

        // Run the final liveness pass after adding throw helper calls.
        DoPhase(this, PHASE_LCLVARLIVENESS, default(LateLivenessPhaseAction));

        if (Configuration.TARGET_WASM)
        {
            DoPhase(this, PHASE_WASM_FORWARD_LOCAL_COPIES, default(WasmForwardLocalCopiesPhaseAction));

            // Determine if a Virtual IP is needed and add code as needed to keep the Virtual IP updated.
            DoPhase(this, PHASE_WASM_VIRTUAL_IP, default(WasmVirtualIPPhaseAction));

            DoPhase(this, PHASE_WASM_IDENTIFY_GCSAFE_LOCALS, default(WasmGCRefCandidatesPhaseAction));

            // Spill live refs and byrefs at calls into pinned stack slots.
            DoPhase(this, PHASE_WASM_SPILL_REFS, default(WasmSpillRefsPhaseAction));
        }

        FinalizeEH();

        if (Configuration.TARGET_WASM)
        {
            // Reorder blocks for wasm and figure out wasm control flow nesting.
            DoPhase(this, PHASE_WASM_CONTROL_FLOW, default(WasmControlFlowPhaseAction));
        }

        // We can not add any new tracked variables after this point.
        lvaTrackedFixed = true;

        // Now that lowering is completed we can proceed to perform register allocation
        activePhaseChecks &= ~PhaseChecks.CHECK_LIR_UNUSED_VALUES;

        DoPhase(this, PHASE_LINEAR_SCAN, new RegisterAllocationPhaseAction(_regAlloc));

        // Copied from rpPredictRegUse()
        IsFullPtrRegMapRequired = codeGen.Interruptible || !codeGen.IsFramePointerUsed;

        if (!Configuration.TARGET_WASM && opts.OptimizationEnabled)
        {
            // We won't introduce new blocks from here on out, so run the new block layout.
            DoPhase(this, PHASE_OPTIMIZE_LAYOUT, default(SearchImprovedLayoutPhaseAction));

            // Now that the flowgraph is finalized, run post-layout optimizations.
            DoPhase(this, PHASE_OPTIMIZE_POST_LAYOUT, default(OptimizePostLayoutPhaseAction));

            // Determine start of cold region if we are hot/cold splitting
            DoPhase(this, PHASE_DETERMINE_FIRST_COLD_BLOCK, default(DetermineFirstColdBlockPhaseAction));
        }

        if (Configuration.FEATURE_LOOP_ALIGN)
        {
            // Place loop alignment instructions
            DoPhase(this, PHASE_ALIGN_LOOPS, default(PlaceLoopAlignInstructionsPhaseAction));
        }

        // The common phase checks and dumps are no longer relevant past this point.
        activePhaseChecks = PhaseChecks.CHECK_NONE;
        activePhaseDumps = PhaseDumps.DUMP_NONE;

        // Generate code
        codeGen.genGenerateCode(out methodCodePtr, out methodCodeSize);

        if (Configuration.TRACK_LSRA_STATS && (JitConfig.DisplayLsraStats == 2))
        {
            _regAlloc.dumpLsraStatsCsv(jitstdout());
        }

        // We're done -- set the active phase to the last phase (which isn't really a phase)
        mostRecentlyActivePhase = PHASE_POST_EMIT;

        if (Configuration.FEATURE_JIT_METHOD_PERF && (compJitTimer is not null))
        {
            var lastPhase = JitConfig.JitEECallTimingInfo is not 0
                ? PHASE_CLR_API
                : PHASE_POST_EMIT;
            EndPhase(lastPhase);

            compJitTimer.Terminate(this, ref CompTimeSummaryInfo.s_compTimeSummary, true);
        }

        // Generate PatchpointInfo
        generatePatchpointInfo();

        RecordStateAtEndOfCompilation();

        var methodsCompiled = Interlocked.Increment(ref jitTotalMethodCompiled);

        if ((JitConfig.JitDisasmSummary != 0) && !compIsForInlining)
        {
            // Tiering name already includes "OSR", we just want the IL offset
            var osrName = opts.IsOSR ? $"@0x{info.compILEntry}" : "";

            var fullName = Configuration.DEBUG
                ? info.compFullName
                : eeGetMethodFullName(info.compMethodHnd, includeReturnType: false, includeThisSpecifier: false);
            var debugPart = Configuration.DEBUG
                ? $", hash=0x{info.compMethodHash():x8}{compStressMessage}"
                : "";

            var metricPart = "";
            if (Configuration.DEBUG && (JitConfig.JitMetrics > 0))
            {
                metricPart = $", perfScore={Metrics.PerfScore:F2}, numCse={optCSEcount}";
            }

            var hasProf = fgHaveProfileData;
            jitprintf($"{methodsCompiled,4}: JIT compiled {fullName} [{compGetTieringName()}{osrName}{(hasProf ? " with " : "")}{(hasProf ? compPgoSourceName : "")}, IL size={info.compILCodeSize}, code size={methodCodeSize}{debugPart}{metricPart}]\n");
            jitprintf(""); // flush
        }

        compFunctionTraceEnd(methodCodePtr, methodCodeSize, isNyi: false);
        JITDUMP($"Method code size: {methodCodeSize}\n");

        if (Configuration.FUNC_INFO_LOGGING && (compJitFuncInfoFile is not null))
        {
            assert(!compIsForInlining);
            if (Configuration.DEBUG)
            {
                // We only have access to info.compFullName in DEBUG builds.
                flogf(compJitFuncInfoFile, $"{info.compFullName}\n");
                flogf(compJitFuncInfoFile, ""); // flush
            }
            else if (Configuration.FEATURE_SIMD)
            {
                compJitFuncInfoFile.WriteLine($" {eeGetMethodFullName(info.compMethodHnd)}");
                compJitFuncInfoFile.Flush();
            }
        }
    }

    public bool compRandomInlineStress()
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.InlineStressIsOnlyAvailableInDebugBuilds);
        }

        return compStressCompile(STRESS_RANDOM_INLINE, 50);
    }

    protected unsafe void compSetOptimizationLevel()
    {
        var theMinOptsValue = false;

        if (compIsForInlining)
        {
            theMinOptsValue = impInlineInfo.InlinerCompiler.MinOpts;
            SetMinOpts(this, theMinOptsValue);
            return;
        }

        if (opts.compFlags == CLFLG_MINOPT)
        {
            JITLOG(LL_INFO100, $"CLFLG_MINOPT set for method {info.compFullName}\n");

            theMinOptsValue = true;
        }

        if (Configuration.DEBUG)
        {
            var jitMinOpts = JitConfig.JitMinOpts;

            if (!theMinOptsValue && (jitMinOpts > 0))
            {
                // jitTotalMethodCompiled does not include the method that is being compiled now, so make +1.
                var methodCount = jitTotalMethodCompiled + 1;
                var methodCountMask = methodCount & 0xFFF;
                var kind = (jitMinOpts & 0xF000000) >>> 24;

                switch (kind)
                {
                    default:
                    {
                        if (jitMinOpts <= methodCount)
                        {
                            if (verbose)
                            {
                                jitprintf(" Optimizations disabled by JitMinOpts and methodCount\n");
                            }
                            theMinOptsValue = true;
                        }
                        break;
                    }

                    case 0xD:
                    {
                        var firstMinopts = (jitMinOpts >>> 12) & 0xFFF;
                        var secondMinopts = (jitMinOpts >>> 0) & 0xFFF;

                        if ((firstMinopts == methodCountMask) || (secondMinopts == methodCountMask))
                        {
                            if (verbose)
                            {
                                jitprintf("0xD: Optimizations disabled by JitMinOpts and methodCountMask\n");
                            }
                            theMinOptsValue = true;
                        }
                        break;
                    }

                    case 0xE:
                    {
                        var startMinopts = (jitMinOpts >>> 12) & 0xFFF;
                        var endMinopts = (jitMinOpts >>> 0) & 0xFFF;

                        if ((startMinopts <= methodCountMask) && (endMinopts >= methodCountMask))
                        {
                            if (verbose)
                            {
                                jitprintf("0xE: Optimizations disabled by JitMinOpts and methodCountMask\n");
                            }
                            theMinOptsValue = true;
                        }
                        break;
                    }

                    case 0xF:
                    {
                        var bitsZero = (jitMinOpts >>> 12) & 0xFFF;
                        var bitsOne = (jitMinOpts >>> 0) & 0xFFF;

                        if (((methodCountMask & bitsOne) == bitsOne) && ((~methodCountMask & bitsZero) == bitsZero))
                        {
                            if (verbose)
                            {
                                jitprintf("0xF: Optimizations disabled by JitMinOpts and methodCountMask\n");
                            }
                            theMinOptsValue = true;
                        }
                        break;
                    }
                }
            }

            if (!theMinOptsValue)
            {
                if (JitConfig.JitMinOptsName.contains(info.compMethodHnd, info.compClassHnd, &info.compMethodInfo->args))
                {
                    theMinOptsValue = true;
                }
            }

            if (Configuration.DEBUG)
            {
                s_onlyOptimizeRange.EnsureInit(JitConfig.JitOnlyOptimizeRange);

                if (!theMinOptsValue && !s_onlyOptimizeRange.IsEmpty)
                {
                    var methHash = info.compMethodHash();
                    theMinOptsValue = !s_onlyOptimizeRange.Contains(methHash);
                }
            }

            if (compStressCompile(STRESS_MIN_OPTS, 5))
            {
                theMinOptsValue = true;
            }
            else if (!IsAot)
            {
                // For AOT we never drop down to MinOpts unless unless CLFLG_MINOPT is set
                if (JitConfig.JitMinOptsCodeSize < info.compILCodeSize)
                {
                    JITLOG(LL_INFO10, $"IL Code Size exceeded, using MinOpts for method {info.compFullName}\n");
                    theMinOptsValue = true;
                }
                else if (JitConfig.JitMinOptsInstrCount < opts.instrCount)
                {
                    JITLOG(LL_INFO10, $"IL instruction count exceeded, using MinOpts for method {info.compFullName}\n");
                    theMinOptsValue = true;
                }
                else if (JitConfig.JitMinOptsBbCount < fgBBcount)
                {
                    JITLOG(LL_INFO10, $"Basic Block count exceeded, using MinOpts for method {info.compFullName}\n");
                    theMinOptsValue = true;
                }
                else if (JitConfig.JitMinOptsLvNumCount < lvaCount)
                {
                    JITLOG(LL_INFO10, $"Local Variable Num count exceeded, using MinOpts for method {info.compFullName}\n");
                    theMinOptsValue = true;
                }
                else if (JitConfig.JitMinOptsLvRefCount < opts.lvRefCount)
                {
                    JITLOG(LL_INFO10, $"Local Variable Ref count exceeded, using MinOpts for method {info.compFullName}\n");
                    theMinOptsValue = true;
                }

                if (theMinOptsValue)
                {
                    JITLOG(LL_INFO10000, $"IL Code Size,Instr {info.compILCodeSize,4},{opts.instrCount,4}, Basic Block count {fgBBcount,3}, Local Variable Num,Ref count {lvaCount,3},{opts.lvRefCount,3} for method {info.compFullName}\n");

                    if (JitConfig.JitBreakOnMinOpts != 0)
                    {
                        NO_WAY("MinOpts enabled");
                    }
                }
            }
        }
        else
        {
            // Retail check if we should force Minopts due to the complexity of the method.
            // For AOT we never drop down to MinOpts unless unless CLFLG_MINOPT is set.
            if (!theMinOptsValue && !IsAot)
            {
                if ((DEFAULT_MIN_OPTS_CODE_SIZE < info.compILCodeSize) ||
                    (DEFAULT_MIN_OPTS_INSTR_COUNT < opts.instrCount) ||
                    (DEFAULT_MIN_OPTS_BB_COUNT < fgBBcount) ||
                    (DEFAULT_MIN_OPTS_LV_NUM_COUNT < lvaCount) ||
                    (DEFAULT_MIN_OPTS_LV_REF_COUNT < opts.lvRefCount))
                {
                    theMinOptsValue = true;
                }
            }
        }

        JITLOG(LL_INFO10000, $"IL Code Size,Instr {info.compILCodeSize,4},{opts.instrCount,4}, Basic Block count {fgBBcount,3}, Local Variable Num,Ref count {lvaCount,3},{opts.lvRefCount,3} for method {info.compFullName}\n");
        SetMinOpts(this, theMinOptsValue);

        static void SetMinOpts(Compiler compiler, bool theMinOptsValue)
        {
            // Set the MinOpts value
            compiler.SetMinOpts(theMinOptsValue);

            // Notify the VM if MinOpts is being used when not requested
            if (theMinOptsValue && !compiler.compIsForInlining && !compiler.opts.compDbgCode)
            {
                if (!compiler.opts.jitFlags->IsSet(JitFlags.JIT_FLAG_TIER0) && !compiler.opts.jitFlags->IsSet(JitFlags.JIT_FLAG_MIN_OPT))
                {
                    compiler.info.compCompHnd->setMethodAttribs(compiler.info.compMethodHnd, CORINFO_FLG_SWITCHED_TO_MIN_OPT);
                    compiler.opts.jitFlags->Clear(JitFlags.JIT_FLAG_TIER1);
                    compiler.opts.jitFlags->Clear(JitFlags.JIT_FLAG_PGO_OPT);
                    compiler.compSwitchedToMinOpts = true;
                }
            }

            if (Configuration.DEBUG && compiler.verbose && !compiler.compIsForInlining)
            {
                jitprintf($"OPTIONS: opts.MinOpts() == {dspBool(compiler.MinOpts)}\n");
            }

            // Control the optimizations

            if (compiler.opts.OptimizationDisabled)
            {
                compiler.opts.compFlags &= ~CLFLG_MAXOPT;
                compiler.opts.compFlags |= CLFLG_MINOPT;

                var compEnregLocals = compiler.compEnregLocals;
                compiler.lvaEnregEHVars &= compEnregLocals;
                compiler.lvaEnregMultiRegVars &= compEnregLocals;

                // Scrub any profile data we might have fetched
                compiler.fgRemoveProfileData("compiling with minopt");
            }

            if (!compiler.compIsForInlining)
            {
                var codeGen = compiler.codeGen;

                codeGen.IsFramePointerRequired = false;
                codeGen.IsFrameRequired = compiler.opts.OptimizationDisabled;

                // The VM sets JitFlags.JIT_FLAG_FRAMED for two reasons:
                //   1. the DOTNET_JitFramed variable is set, or
                //   2. the function is marked "noinline".
                //
                // The reason for #2 is that people mark functions noinline to ensure the show up on in a stack walk.
                // But for AMD64, we don't need a frame pointer for the frame to show up in stack walk.
                if (!Configuration.TARGET_AMD64 && compiler.opts.jitFlags->IsSet(JitFlags.JIT_FLAG_FRAMED))
                {
                    codeGen.IsFrameRequired = true;
                }

                if (compiler.opts.OptimizationDisabled || compiler.IsReadyToRun)
                {
                    // The JIT doesn't currently support loop alignment for AOT images outside NativeAOT.
                    // (The JIT doesn't know the final address of the code, hence it can't align code based on unknown addresses.)

                    // loop alignment not supported for AOT code
                    codeGen.ShouldAlignLoops = false;
                }
                else
                {
                    codeGen.ShouldAlignLoops = Configuration.FEATURE_LOOP_ALIGN && (JitConfig.JitAlignLoops == 1);
                }

                if (Configuration.DEBUG)
                {
                    var tieringName = compiler.compGetTieringName(true);
                    JitMetadata.report(compiler, JitMetadata.TieringName, tieringName);
                }
            }
        }
    }

    protected unsafe void compSetProcessor()
    {
        //
        // NOTE: This function needs to be kept in sync with EEJitManager.SetCpuInfo() in vm\codeman.cpp
        //

        ref var jitFlags = ref *opts.jitFlags;

        // Processor specific optimizations

        var instructionSetFlags = jitFlags.GetInstructionSetFlags();
        opts.compSupportsISA.Reset();
        opts.compSupportsISAReported.Reset();
        opts.compSupportsISAExactly.Reset();

        // The VM will set the ISA flags depending on actual hardware support and any
        // config values specified by the user. Config may cause the VM to omit baseline
        // ISAs from the supported set. We force their inclusion here so that JIT code
        // can use them unconditionally, but we will honor the config when resolving
        // managed HWIntrinsic methods.
        //
        // We also take care of adding the virtual vector ISAs (i.e. Vector64/128/256/512)
        // here, based on the combination of hardware ISA support and config values.

        if (Configuration.TARGET_XARCH)
        {
            // If the VM passed in a virtual vector ISA, it was done to communicate PreferredVectorBitWidth.
            // No check is done for the validity of the value, since it will be clamped to max supported by
            // hardware and config when queried.  We will, therefore, remove the marker ISA and allow it to
            // be re-added if appropriate based on the hardware ISA evaluations below.

            var preferredVectorBitWidth = 0;

            if (instructionSetFlags.HasInstructionSet(InstructionSet_Vector128))
            {
                instructionSetFlags.RemoveInstructionSet(InstructionSet_Vector128);
                preferredVectorBitWidth = 128;
            }
            else if (instructionSetFlags.HasInstructionSet(InstructionSet_Vector256))
            {
                instructionSetFlags.RemoveInstructionSet(InstructionSet_Vector256);
                preferredVectorBitWidth = 256;
            }
            else if (instructionSetFlags.HasInstructionSet(InstructionSet_Vector512))
            {
                instructionSetFlags.RemoveInstructionSet(InstructionSet_Vector512);
                preferredVectorBitWidth = 512;
            }

            opts.preferredVectorByteLength = preferredVectorBitWidth / BITS_PER_BYTE;

            // Only one marker ISA should have been passed in, and it should now be cleared.
            assert(!instructionSetFlags.HasInstructionSet(InstructionSet_Vector128) &&
                   !instructionSetFlags.HasInstructionSet(InstructionSet_Vector256) &&
                   !instructionSetFlags.HasInstructionSet(InstructionSet_Vector512));

            // Ensure required baseline ISAs are supported in JIT code, even if not passed in by the VM.
            instructionSetFlags.AddInstructionSet(InstructionSet_X86Base);

            if (Configuration.TARGET_AMD64)
            {
                instructionSetFlags.AddInstructionSet(InstructionSet_X86Base_X64);
            }

            // We can now add the virtual vector ISAs as appropriate. Vector128 is part of the required baseline.
            instructionSetFlags.AddInstructionSet(InstructionSet_Vector128);

            if (instructionSetFlags.HasInstructionSet(InstructionSet_AVX))
            {
                instructionSetFlags.AddInstructionSet(InstructionSet_Vector256);
            }

            if (instructionSetFlags.HasInstructionSet(InstructionSet_AVX512))
            {
                instructionSetFlags.AddInstructionSet(InstructionSet_Vector512);
            }
        }
        else if (Configuration.TARGET_ARM64)
        {
            // Ensure required baseline ISAs are supported in JIT code, even if not passed in by the VM.
            instructionSetFlags.AddInstructionSet(InstructionSet_ArmBase);
            instructionSetFlags.AddInstructionSet(InstructionSet_ArmBase_Arm64);
            instructionSetFlags.AddInstructionSet(InstructionSet_AdvSimd);
            instructionSetFlags.AddInstructionSet(InstructionSet_AdvSimd_Arm64);

            // Add virtual vector ISAs. These are both supported as part of the required baseline.
            instructionSetFlags.AddInstructionSet(InstructionSet_Vector64);
            instructionSetFlags.AddInstructionSet(InstructionSet_Vector128);
        }
        else if (Configuration.TARGET_WASM)
        {
            instructionSetFlags.AddInstructionSet(InstructionSet_WasmBase);
            instructionSetFlags.AddInstructionSet(InstructionSet_PackedSimd);
            instructionSetFlags.AddInstructionSet(InstructionSet_Vector128);
        }

        assert(instructionSetFlags.Equals(EnsureInstructionSetFlagsAreValid(instructionSetFlags)));
        opts.setSupportedISAs(instructionSetFlags);

        if (Configuration.TARGET_XARCH && !compIsForInlining)
        {
            var emitter = codeGen.Emitter;

            if (canUseVexEncoding())
            {
                emitter.UseVexEncodings = true;

                // Assume each JITted method does not contain AVX instruction at first
                emitter.ContainsAvxInstruction = false;
                emitter.Contains256BitOrMoreAvxInstruction = false;
                emitter.ContainsCallNeedingVzeroupper = false;

                if (canUseEvexEncoding())
                {
                    emitter.UseEvexEncodings = true;
                }
            }

            if (canUseApxEncoding())
            {
                emitter.UseRex2Encodings = true;

                if (emitter.UseEvexEncodings)
                {
                    emitter.UsePromotedEvexEncodings = true;
                }
            }
        }
    }

    /// <summary>Answer the question: Is a particular ISA allowed to be used implicitly by optimizations?</summary>
    /// <param name="isa"></param>
    /// <param name="preserveNegativeDependency">Whether an absent ISA must be preserved as a prerequisite.</param>
    /// <returns></returns>
    /// <remarks>The result exactly matches the target machine, except for CoreLib unless preserving negative dependencies.</remarks>
    private bool compExactlyDependsOn(ManagedInstructionSet isa, bool preserveNegativeDependency = false)
    {
        if (!(Configuration.TARGET_XARCH || Configuration.TARGET_ARM64 || Configuration.TARGET_RISCV64))
        {
            return false;
        }

        // Non-deterministic intrinsics must notify the EE even if an earlier query cached this ISA.
        if (preserveNegativeDependency || !opts.compSupportsISAReported.HasInstructionSet(isa))
        {
            if (notifyInstructionSetUsage(isa, opts.compSupportsISA.HasInstructionSet(isa), preserveNegativeDependency))
            {
                opts.compSupportsISAExactly.AddInstructionSet(isa);
            }
            opts.compSupportsISAReported.AddInstructionSet(isa);
        }
        return (opts.compSupportsISAExactly.HasInstructionSet(isa));
    }

    /// <summary>Search for variable's scope containing offset.</summary>
    /// <param name="varNum">The variable number to search for in the array of scopes.</param>
    /// <param name="offs">The offset value which should occur within the life of the variable.</param>
    /// <returns>VarScopeDsc* of a matching variable that contains the offset within its life begin and life end or NULL if one couldn't be found.</returns>
    /// <remarks>Linear search for matching variables with their life begin and end containing the offset only when the scope count is &lt; MAX_LINEAR_FIND_LCL_SCOPELIST, else use the hashtable lookup.</remarks>
    public ref VarScopeDsc compFindLocalVar(int varNum, int offs)
    {
        if (info.compVarScopesCount < MAX_LINEAR_FIND_LCL_SCOPELIST)
        {
            return ref compFindLocalVarLinear(varNum, offs);
        }
        else
        {
            ref var ret = ref compFindLocalVar(varNum, offs, offs);
            assert(Unsafe.AreSame(ref ret, ref compFindLocalVarLinear(varNum, offs)));
            return ref ret;
        }
    }

    /// <summary>Search for variable's scope containing offset.</summary>
    /// <param name="varNum">The variable number to search for in the array of scopes.</param>
    /// <param name="lifeBeg">The life begin of the variable's scope</param>
    /// <param name="lifeEnd">The life end of the variable's scope</param>
    /// <returns>VarScopeDsc reference of a matching variable that contains the offset within its life begin and life end, or NULL if one couldn't be found.</returns>
    public ref VarScopeDsc compFindLocalVar(int varNum, int lifeBeg, int lifeEnd)
    {
        // Following are the steps used:
        //   1. Index into the hashtable using varNum.
        //   2. Iterate through the linked list at index varNum to find a matching var scope.

        assert(compVarScopeMap is not null);

        if (compVarScopeMap.TryGetValue(varNum, out var varScopeMapInfo))
        {
            var entry = varScopeMapInfo.Head;

            while (entry is not null)
            {
                ref var data = ref info.compVarScopes[entry.DataIndex];

                if ((data.vsdLifeBeg <= lifeBeg) && (data.vsdLifeEnd > lifeEnd))
                {
                    return ref data;
                }
                entry = entry.Next;
            }
        }
        return ref Unsafe.NullRef<VarScopeDsc>();
    }

    /// <summary>Linear search for variable's scope containing offset.</summary>
    /// <param name="varNum">The variable number to search for in the array of scopes.</param>
    /// <param name="offs">The offset value which should occur within the life of the variable.</param>
    /// <returns>A VarScopeDsc reference of a matching variable that contains the offset within its life begin and life end or null when there is no match found.</returns>
    /// <remarks>
    ///   <para>Linear search for matching variables with their life begin and end containing the offset or NULL if one couldn't be found.</para>
    ///   <para>Usually called for scope count = 4. Could be called for values upto 8.</para>
    /// </remarks>
    public ref VarScopeDsc compFindLocalVarLinear(int varNum, int offs)
    {
        for (var i = 0; i < info.compVarScopesCount; i++)
        {
            ref var dsc = ref info.compVarScopes[i];

            if ((dsc.vsdVarNum == varNum) && (dsc.vsdLifeBeg <= offs) && (dsc.vsdLifeEnd > offs))
            {
                return ref dsc;
            }
        }
        return ref Unsafe.NullRef<VarScopeDsc>();

    }

    /// <summary>Answer the question: Is a particular ISA supported?</summary>
    /// <param name="isa"></param>
    /// <returns></returns>
    /// <remarks>Use this api when asking the question so that future ISA questions can be asked correctly or when asserting support/nonsupport for an instruction set</remarks>
    internal bool compIsaSupportedDebugOnly(ManagedInstructionSet isa)
    {
        if (Configuration.DEBUG && (Configuration.TARGET_XARCH || Configuration.TARGET_ARM64))
        {
            return opts.compSupportsISA.HasInstructionSet(isa);
        }
        unreached();
        return false;
    }

    public int compMapILargNum(int ILargNum)
    {
        assert((ILargNum >= 0) && (ILargNum < info.compILargsCount));

        if (Configuration.TARGET_WASM && (lvaWasmSpArg >= 0) && (lvaWasmSpArg <= ILargNum) &&
            lvaGetDesc(lvaWasmSpArg).lvIsParam)
        {
            ILargNum++;
            assert(ILargNum < info.compLocalsCount); // compLocals count already adjusted.
        }

        // Note that this works because if compRetBuffArg/compTypeCtxtArg/lvVarargsHandleArg are not present
        // they will be BAD_VAR_NUM (MAX_UINT), which is larger than any variable number.
        if ((info.compRetBuffArg >= 0) && (info.compRetBuffArg <= ILargNum))
        {
            ILargNum++;
            assert(ILargNum < info.compLocalsCount); // compLocals count already adjusted.
        }

        if ((info.compTypeCtxtArg >= 0) && (info.compTypeCtxtArg <= ILargNum))
        {
            ILargNum++;
            assert(ILargNum < info.compLocalsCount); // compLocals count already adjusted.
        }

        if ((lvaAsyncContinuationArg >= 0) && (lvaAsyncContinuationArg <= ILargNum))
        {
            ILargNum++;
            assert(ILargNum < info.compLocalsCount); // compLocals count already adjusted.
        }

        if ((lvaVarargsHandleArg >= 0) && (lvaVarargsHandleArg <= ILargNum))
        {
            ILargNum++;
            assert(ILargNum < info.compLocalsCount); // compLocals count already adjusted.
        }

        assert((ILargNum >= 0) && (ILargNum < info.compArgsCount));
        return ILargNum;
    }

    public int compMapILvarNum(int ILvarNum)
    {
        noway_assert((ILvarNum > ICorDebugInfo.UNKNOWN_ILNUM) && (ILvarNum < info.compILlocalsCount));
        var varNum = BAD_VAR_NUM;

        if (ILvarNum == ICorDebugInfo.VARARGS_HND_ILNUM)
        {
            // The varargs cookie is the last argument in lvaTable[]
            noway_assert(info.compIsVarArgs);

            varNum = lvaVarargsHandleArg;
            noway_assert(lvaTable[varNum].lvIsParam);
        }
        else if (ILvarNum == ICorDebugInfo.RETBUF_ILNUM)
        {
            noway_assert(info.compRetBuffArg != BAD_VAR_NUM);
            varNum = info.compRetBuffArg;
        }
        else if (ILvarNum == ICorDebugInfo.TYPECTXT_ILNUM)
        {
            noway_assert(info.compTypeCtxtArg >= 0);
            varNum = info.compTypeCtxtArg;
        }
        else if (ILvarNum == ICorDebugInfo.ASYNC_CONTINUATION_ILNUM)
        {
            noway_assert(lvaAsyncContinuationArg != BAD_VAR_NUM);
            varNum = lvaAsyncContinuationArg;
        }
        else if (ILvarNum < info.compILargsCount)
        {
            // Parameter
            assert(ILvarNum >= 0);

            varNum = compMapILargNum(ILvarNum);
            noway_assert(lvaTable[varNum].lvIsParam);
        }
        else if (ILvarNum < info.compILlocalsCount)
        {
            // Local variable
            assert(ILvarNum >= info.compILargsCount);

            var lclNum = ILvarNum - info.compILargsCount;
            varNum = info.compArgsCount + lclNum;
            noway_assert(!lvaTable[varNum].lvIsParam);
        }
        else
        {
            unreached();
        }

        noway_assert(varNum < info.compLocalsCount);
        return varNum;
    }

    /// <summary>Returns the IL variable number given our internal varNum or UNKNOWN_ILNUM if it cannot be mapped.</summary>
    /// <param name="varNum"></param>
    /// <returns></returns>
    /// <remarks>Special return values are VARG_ILNUM, RETBUF_ILNUM, TYPECTXT_ILNUM, ASYNC_CONTINUATION_ILNUM.</remarks>
    public unsafe int compMap2ILvarNum(int varNum)
    {
        if (compIsForInlining)
        {
            return impInlineInfo.InlinerCompiler.compMap2ILvarNum(varNum);
        }

        noway_assert((varNum >= 0) && (varNum < lvaCount));

        if (varNum == info.compRetBuffArg)
        {
            return ICorDebugInfo.RETBUF_ILNUM;
        }

        // Is this a varargs function?
        if (info.compIsVarArgs && (varNum == lvaVarargsHandleArg))
        {
            return ICorDebugInfo.VARARGS_HND_ILNUM;
        }

        // We create an extra argument for the type context parameter
        // needed for shared generic code.
        if (((info.compMethodInfo->args.callConv & CORINFO_CALLCONV_PARAMTYPE) is not 0) && (varNum == info.compTypeCtxtArg))
        {
            return ICorDebugInfo.TYPECTXT_ILNUM;
        }

        if (Configuration.FEATURE_FIXED_OUT_ARGS && (varNum == lvaOutgoingArgSpaceVar))
        {
            return ICorDebugInfo.UNKNOWN_ILNUM; // Cannot be mapped
        }

        if (varNum == lvaAsyncContinuationArg)
        {
            return ICorDebugInfo.ASYNC_CONTINUATION_ILNUM;
        }

        if (Configuration.TARGET_WASM &&
            ((varNum == lvaWasmSpArg) || (varNum == lvaWasmPortableEntryPointArg)))
        {
            return ICorDebugInfo.UNKNOWN_ILNUM;
        }

        var originalVarNum = varNum;

        // Now mutate varNum to remove extra parameters from the count.
        if (((info.compMethodInfo->args.callConv & CORINFO_CALLCONV_PARAMTYPE) is not 0) && (info.compTypeCtxtArg >= 0) && (info.compTypeCtxtArg < originalVarNum))
        {
            varNum--;
        }

        if (info.compIsVarArgs && (lvaVarargsHandleArg >= 0) && (lvaVarargsHandleArg < originalVarNum))
        {
            varNum--;
        }

        if ((lvaAsyncContinuationArg != BAD_VAR_NUM) && (lvaAsyncContinuationArg >= 0) && (lvaAsyncContinuationArg < originalVarNum))
        {
            varNum--;
        }

        // Is there a hidden argument for the return buffer. Note that this code
        // works because if the RetBuffArg is not present, compRetBuffArg will be
        // BAD_VAR_NUM
        if ((info.compRetBuffArg != BAD_VAR_NUM) && (info.compRetBuffArg >= 0) && (info.compRetBuffArg < originalVarNum))
        {
            varNum--;
        }

        if (Configuration.TARGET_WASM && (lvaWasmSpArg >= 0) && (lvaWasmSpArg < originalVarNum) &&
            lvaGetDesc(lvaWasmSpArg).lvIsParam)
        {
            varNum--;
        }

        if (Configuration.TARGET_WASM && (lvaWasmPortableEntryPointArg != BAD_VAR_NUM) &&
            (originalVarNum > lvaWasmPortableEntryPointArg))
        {
            varNum--;
        }

        if ((varNum < 0) || (varNum >= info.compLocalsCount))
        {
            // Cannot be mapped
            return ICorDebugInfo.UNKNOWN_ILNUM;
        }
        return varNum;
    }

    /// <summary>Answer the question: Is a particular ISA allowed to be used implicitly by optimizations?</summary>
    /// <param name="isa"></param>
    /// <param name="preserveNegativeDependency">Whether an absent ISA must be preserved as a prerequisite.</param>
    /// <returns></returns>
    /// <remarks>
    ///   <para>The result of this api call will match the target machine if the result is true.</para>
    ///   <para>If the result is false, then the target machine may have support for the instruction.</para>
    /// </remarks>
    internal bool compOpportunisticallyDependsOn(ManagedInstructionSet isa, bool preserveNegativeDependency = false)
        => (preserveNegativeDependency || opts.compSupportsISA.HasInstructionSet(isa)) && compExactlyDependsOn(isa, preserveNegativeDependency);

    public string? compLocalVarName(int varNum, int offs)
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.LocalVariableNamesAreOnlyAvailableInDebugBuilds);
            return null;
        }

        for (var index = 0; index < info.compVarScopesCount; index++)
        {
            ref var scope = ref info.compVarScopes[index];
            if (scope.vsdVarNum != varNum)
            {
                continue;
            }

            if ((unchecked((uint)offs) >= unchecked((uint)scope.vsdLifeBeg))
                && (unchecked((uint)offs) < unchecked((uint)scope.vsdLifeEnd)))
            {
                return GetVarScopeName(index);
            }
        }

        return null;
    }

    public VarName? compVarName(regNumber reg, bool isFloatReg = false)
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.RegisterVariableNamesAreOnlyAvailableInDebugBuilds);
            return null;
        }

        if (isFloatReg)
        {
            assert(genIsValidFloatReg(reg));
        }
        else
        {
            assert(genIsValidReg(reg));
        }

        if ((info.compVarScopesCount > 0) && (compCurBB is not null) && varNames)
        {
            // Look for the matching register
            for (var lclNum = 0; lclNum < lvaCount; lclNum++)
            {
                ref var varDsc = ref lvaGetDesc(lclNum);

                // If the variable is not in a register, or not in the register we're looking for, quit.
                // Also, if it is a compiler generated variable (i.e. slot# > info.compVarScopesCount), don't bother.

                if (varDsc.lvRegister && (varDsc.RegNum == reg) && (varDsc.lvSlotNum < info.compVarScopesCount))
                {
                    // check if variable in that register is live
                    if (VarSetOps.IsMember(this, compCurLife, varDsc._varIndex))
                    {
                        // variable is live - find the corresponding slot
                        ref var varScope = ref compFindLocalVar(varDsc.lvSlotNum, compCurBB.bbCodeOffs, compCurBB.bbCodeOffsEnd);

                        if (!Unsafe.IsNullRef(in varScope))
                        {
                            return GetVarScopeName(in varScope);
                        }
                    }
                }
            }
        }
        return null;
    }
}
