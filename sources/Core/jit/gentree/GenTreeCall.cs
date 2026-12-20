// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace RyuJitSharp;

public sealed class GenTreeCall : GenTree
{
    internal CallArgs _args;

    // Avoid embedding the large EE signature in every call node; debug and Wasm callers retain it in a box.
    internal StrongBox<CORINFO_SIG_INFO>? _callSig;

    internal StrongBox<CORINFO_SIG_INFO> CallSigInfo =>
        _callSig ??= new StrongBox<CORINFO_SIG_INFO>();

    internal _Anonymous1_e__Union _anonymous1;

    /// <summary>Used for explicit tail prefixed calls</summary>
    internal ref TailCallSiteInfo _tailCallInfo => ref _anonymous1.TailCallInfo;

    /// <summary>Used for async calls</summary>
    internal ref AsyncCallInfo _asyncInfo => ref _anonymous1.AsyncInfo;

    public ref AsyncCallInfo GetAsyncInfo()
    {
        assert(IsAsync);
        return ref _asyncInfo;
    }

    /// <summary>Only used for unmanaged calls, which cannot be tail-called</summary>
    internal ref CorInfoCallConvExtension _unmgdCallConv => ref _anonymous1.UnmgdCallConv;

    // TODO-AllArch: enable for all call nodes to unify single-reg and multi-reg returns.
    internal ReturnTypeDesc _returnTypeDesc = new();

    // RegNum would always be the first return reg.
    // The following array holds the other reg numbers of multi-reg return.
    private InlineArrayMaxMultiregCountMinusOne<regNumber> _otherRegs;

    private MultiRegSpillFlags _spillFlags;

    // in addition to gtFlags
    internal GenTreeCallFlags _callMoreFlags;

    internal byte _bitfield;

    // value from the gtCallTypes enumeration
    internal gtCallTypes _callType
    {
        get
        {
            return (gtCallTypes)(_bitfield & 0x07);
        }

        set
        {
            _bitfield = (byte)((_bitfield & ~0x07) | ((byte)(value) & 0x07));
        }
    }

    // exact return type
    internal var_types _returnType
    {
        get
        {
            return (var_types)((_bitfield >>> 3) & 0x1F);
        }

        set
        {
            _bitfield = (byte)((_bitfield & ~(0x1F << 3)) | ((byte)(value) & 0x1F) << 3);
        }
    }

    /// <summary>number of inline candidates for the given call</summary>
    internal byte _inlineInfoCount;

    internal unsafe CORINFO_CLASS_HANDLE _retClsHnd;

    internal unsafe void* _anonymous2;

    /// <summary>GTF_CALL_VIRT_STUB - these are never inlined</summary>
    internal unsafe void* StubCallStubAddr
    {
        get
        {
            return _anonymous2;
        }

        set
        {
            _anonymous2 = value;
        }
    }

    /// <summary>Used by static init helpers, represents a class they init</summary>
    internal unsafe CORINFO_CLASS_HANDLE _initClsHnd
    {
        get
        {
            return (CORINFO_CLASS_HANDLE)(_anonymous2);
        }

        set
        {
            _anonymous2 = value;
        }
    }

    /// <summary>Used by cast helpers to save corresponding IL offset</summary>\
    internal unsafe IL_OFFSET _castHelperILOffset
    {
        get
        {
            return unchecked((IL_OFFSET)(_anonymous2));
        }

        set
        {
            _anonymous2 = unchecked((void*)(value));
        }
    }

    internal object? _anonymous3;

    // Only used when inlining methods
    private InlineCandidateInfo? _inlineCandidateInfo
    {
        get
        {
            return _anonymous3 as InlineCandidateInfo;
        }

        set
        {
            _anonymous3 = value;
        }
    }

    // Used when we have more than one GDV candidate
    private List<InlineCandidateInfo>? _inlineCandidateInfoList
    {
        get
        {
            return _anonymous3 as List<InlineCandidateInfo>;
        }

        set
        {
            _anonymous3 = value;
        }
    }

    internal HandleHistogramProfileCandidateInfo? _handleHistogramProfileCandidateInfo
    {
        get
        {
            return _anonymous3 as HandleHistogramProfileCandidateInfo;
        }

        set
        {
            _anonymous3 = value;
        }
    }

    internal unsafe void* _anonymous4;

    /// <summary>Used to track type handle argument of dynamic helpers</summary>
    internal unsafe CORINFO_GENERIC_HANDLE _compileTimeHelperArgumentHandle
    {
        get
        {
            return (CORINFO_GENERIC_HANDLE)(_anonymous4);
        }

        set
        {
            _anonymous4 = value;
        }
    }

    /// <summary>Used to pass direct call address between lower and codegen</summary>
    internal unsafe void* _directCallAddress
    {
        get
        {
            return _anonymous4;
        }

        set
        {
            _anonymous4 = value;
        }
    }

    /// <summary>The serialized CALLI unmanaged call (CT_INDIRECT) cookie; reified into argument IR in morph</summary>
    internal CORINFO_CONST_LOOKUP _callCookie;

    // Always available for user virtual calls
    internal LateDevirtualizationInfo? _lateDevirtualizationInfo;

    /// <summary>expression evaluated after args are placed which determines the control target</summary>
    /// <remarks>Applicable to any call type</remarks>
    internal GenTree? _controlExpr;

    // CT_USER_FUNC or CT_HELPER
    internal unsafe CORINFO_METHOD_HANDLE _callMethHnd;

    /// <summary>Call target lookup info for method call from a Ready To Run module</summary>
    internal CORINFO_CONST_LOOKUP _entryPoint;

    internal GenTreeCallDebugFlags _callDebugFlags
    {
        get
        {
            return GetCallDebugData("Call debug flags are only available in Debug builds.")?.CallDebugFlags ?? default;
        }

        set
        {
            if (GetCallDebugData("Call debug flags are only available in Debug builds.") is { } debugData)
            {
                debugData.CallDebugFlags = value;
            }
        }
    }

    /// <summary>For non-inline candidates, track the first observation that blocks candidacy.</summary>
    internal InlineObservation _inlineObservation
    {
        get
        {
            return GetCallDebugData("Inline observation state is only available in Debug builds.")?.InlineObservation ?? default;
        }

        set
        {
            if (GetCallDebugData("Inline observation state is only available in Debug builds.") is { } debugData)
            {
                debugData.InlineObservation = value;
            }
        }
    }

    // IL offset of the call wrt its parent method.
    internal IL_OFFSET _rawILOffset
    {
        get
        {
            return GetCallDebugData("Raw IL call offsets are only available in Debug builds.")?.RawILOffset ?? default;
        }

        set
        {
            if (GetCallDebugData("Raw IL call offsets are only available in Debug builds.") is { } debugData)
            {
                debugData.RawILOffset = value;
            }
        }
    }

    private Compiler.DebugData.GenTreeDebugData? GetCallDebugData(string message)
    {
        ThrowIfNotDebug(message);
        return Configuration.DEBUG ? Compiler.DebugData.Get(this) : null;
    }

    private static void ThrowIfNotDebug(string message)
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.Argument, (Configuration.DETAILED_FATAL_ERROR_MESSAGES ? message : default));
        }
    }

    internal InlineContext? _inlineContext;

    public GenTreeCall(var_types type)
        : base(GT_CALL, type)
    {
    }

    internal GenTreeCall(GenTree source)
        : base(GT_CALL, source.Type, source)
    {
        Flags = source.Flags & GTF_COMMON_MASK;
    }

    public ref CallArgs Args => ref _args;

    public VisitResult VisitCallLocalDefNodes(Compiler compiler, GenTreeVisitorFunc visitor)
    {
        var asyncResumedLclAddr = compiler.gtCallGetDefinedAsyncResumedLclAddr(this);
        if ((asyncResumedLclAddr is not null) && (visitor(asyncResumedLclAddr) is VisitResult.Abort))
        {
            return VisitResult.Abort;
        }

        var retBufLclAddr = compiler.gtCallGetDefinedRetBufLclAddr(this);
        return (retBufLclAddr is not null) ? visitor(retBufLclAddr) : VisitResult.Continue;
    }

    public static unsafe bool Equals(GenTreeCall c1, GenTreeCall c2)
    {
        assert(c1.Oper == c2.Oper);

        const GenTreeFlags callNodeFlags =
            GTF_CALL_UNMANAGED | GTF_CALL_VIRT_KIND_MASK | GTF_CALL_NULLCHECK | GTF_CALL_POP_ARGS | GTF_TLS_GET_ADDR;

        if (((c1.Flags & callNodeFlags) != (c2.Flags & callNodeFlags)) ||
            (c1._callMoreFlags != c2._callMoreFlags) ||
            (c1.Type != c2.Type) || (c1._callType != c2._callType) || (c1._returnType != c2._returnType))
        {
            return false;
        }

        if (varTypeIsStruct(c1._returnType) && (c1._retClsHnd != c2._retClsHnd))
        {
            return false;
        }

        if ((c1.Args.IsVarArgs != c2.Args.IsVarArgs) || (c1.UnmanagedCallConv != c2.UnmanagedCallConv))
        {
            return false;
        }

        if (c1.IsAsync)
        {
            ref var i1 = ref c1.GetAsyncInfo();
            ref var i2 = ref c2.GetAsyncInfo();

            if ((i1.ContinuationContextHandling != i2.ContinuationContextHandling) ||
                (i1.IsValueTaskAsTask != i2.IsValueTaskAsTask) || (i1.IsTailAwait != i2.IsTailAwait) ||
                (i1.DefinesResumedIndicator != i2.DefinesResumedIndicator))
            {
                return false;
            }
        }

        if (c1._callType is not CT_INDIRECT)
        {
            if (c1._callMethHnd != c2._callMethHnd)
            {
                return false;
            }

            if (c1.IsVirtualStub && (c1.StubCallStubAddr != c2.StubCallStubAddr))
            {
                return false;
            }

            if (Configuration.FEATURE_READYTORUN &&
                ((c1._entryPoint.accessType != c2._entryPoint.accessType) ||
                 (c1._entryPoint.addr != c2._entryPoint.addr)))
            {
                return false;
            }
            if (c1.IsHelperCall())
            {
                var helper = c1.HelperNum;

                if (Compiler.IsStaticHelperEligibleForExpansion(c1) && (c1._initClsHnd != c2._initClsHnd))
                {
                    return false;
                }

                if (helper.IsAllocator &&
                    (c1._compileTimeHelperArgumentHandle != c2._compileTimeHelperArgumentHandle))
                {
                    return false;
                }
            }
        }

        var args1 = c1.Args.Args.GetEnumerator();
        var args2 = c2.Args.Args.GetEnumerator();

        while (args1.MoveNext())
        {
            if (!args2.MoveNext())
            {
                return false;
            }

            var arg1 = args1.Current;
            var arg2 = args2.Current;

            if ((arg1.SignatureType != arg2.SignatureType) ||
                (arg1.SignatureClassHandle != arg2.SignatureClassHandle) ||
                (arg1.WellKnownArg != arg2.WellKnownArg) ||
                !Compare(arg1.EarlyNode, arg2.EarlyNode) || !Compare(arg1.LateNode, arg2.LateNode))
            {
                return false;
            }
        }

        if (args2.MoveNext())
        {
            return false;
        }

        return Compare(c1._controlExpr, c2._controlExpr);
    }

    public bool CallerPop => (Flags & GTF_CALL_POP_ARGS) != 0;

    /// <summary>true implies that importer has performed tail call checks and providing a hint that this can be converted to a tail call.</summary>
    public bool CanTailCall => IsTailPrefixedCall || IsImplicitTailCall;

    public bool HasNonStandardAddedArgs(Compiler compiler) => GetNonStandardAddedArgCount(compiler) != 0;

    /// <summary>Count non-standard arguments added by morph, excluding those already present during import.</summary>
    public int GetNonStandardAddedArgCount(Compiler compiler)
    {
        if (Configuration.TARGET_WASM)
        {
            // Managed calls have shadow-stack and portable-entry-point arguments.
            return IsUnmanaged ? 0 : 2;
        }

        if (IsUnmanaged && !compiler.opts.ShouldUsePInvokeHelpers)
        {
            return 1;
        }
        else if (IsVirtualStub)
        {
            return 1;
        }
        return 0;
        return 0;
    }

    public GenTree? ControlExpr
    {
        get
        {
            return _controlExpr;
        }

        set
        {
            _controlExpr = value;
        }
    }

#nullable disable
    public ref GenTree ControlExprRef => ref _controlExpr;
#nullable restore

    /// <summary>whether the call node returns its value in multiple return registers.</summary>
    public bool HasMultiRegRetVal
    {
        get
        {
            if (!Configuration.FEATURE_MULTIREG_RET)
            {
                return false;
            }

            if (Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64)
            {
                return (_type is TYP_STRUCT) && (_returnTypeDesc.ReturnRegCount > 1);
            }

            var result = false;
            var type = _type;

            if (varTypeIsStruct(type) && !ShouldHaveRetBufArg)
            {
                // Now it is a struct that is returned in registers.
                result = _returnTypeDesc.IsMultiRegRetType;
            }
            else if (Configuration.TARGET_32BIT)
            {
                result = varTypeIsLong(type);
            }

            return result;
        }
    }

    /// <summary>Get the helper identifier for this call or <see cref="CORINFO_HELP_UNDEF" /> if this is not a helper call.</summary>
    public unsafe CorInfoHelpFunc HelperNum
        => IsHelperCall() ? Compiler.eeGetHelperNum(_callMethHnd) : CORINFO_HELP_UNDEF;

    public ExceptionSetFlags CallExceptions()
    {
        var helper = HelperNum;

        if (helper == CORINFO_HELP_UNDEF)
        {
            return ExceptionSetFlags.UnknownException;
        }

        return helper.ThrownExceptions;
    }

    public byte InlineCandidatesCount => _inlineInfoCount;

    /// <summary>Whether or not this call is to an async function.</summary>
    /// <remarks>
    ///   <para>async involves passing an async continuation as a separate argument and returning an async continuation in TargetRuntimeMetadata.AsyncContinuationReturnRegister.</para>
    ///   <para>The async continuation is usually JIT added (WellKnownArg.AsyncContinuation). This is the case for an async method calling another async method by normal means. However, the VM also creates stubs that call async methods through calli where the async continuations are passed explicitly. See CEEJitInfo.getAsyncResumptionStub and MethodDesc.EmitTaskReturningThunk for examples. In those cases the JIT does not know (and does not need to know) which arg is the async continuation.</para>
    ///   <para>The VM also uses the AsyncHelpers.AsyncCallContinuation() intrinsic in the stubs discussed above. The JIT must take care in those cases to still mark the preceding call as an async call; this is required for correct LSRA behavior and GC reporting around the returned async continuation. This is currently done in lowering; see LowerAsyncContinuation().</para>
    /// </remarks>
    public bool IsAsync => (_callMoreFlags & GTF_CALL_M_ASYNC) != 0;

    public bool IsDelegateInvoke => (_callMoreFlags & GTF_CALL_M_DELEGATE_INV) != 0;

    public bool IsDevirtualized
    {
        get
        {
            var debugData = GetCallDebugData("Devirtualization diagnostic state is only available in Debug builds.");
            return (debugData is not null) &&
                ((debugData.CallDebugFlags & GTF_CALL_MD_DEVIRTUALIZED) != 0);
        }
    }

    public bool IsExpandedEarly
    {
        get
        {
            return (_callMoreFlags & GTF_CALL_M_EXPANDED_EARLY) != 0;
        }

        set
        {
            _callMoreFlags = (_callMoreFlags & ~GTF_CALL_M_EXPANDED_EARLY) | (value ? GTF_CALL_M_EXPANDED_EARLY : 0);
        }
    }

    public bool IsFastTailCall
    {
        get
        {
            if (!Configuration.FEATURE_FASTTAILCALL && !Configuration.TARGET_WASM)
            {
                return false;
            }

            if (!IsTailCall)
            {
                return false;
            }

            return !Configuration.TARGET_X86 ||
                ((_callMoreFlags & GTF_CALL_M_TAILCALL_VIA_JIT_HELPER) == 0);
        }
    }

    public bool IsFatPointerCandidate
    {
        get
        {
            return (_callMoreFlags & GTF_CALL_M_FAT_POINTER_CHECK) != 0;
        }

        set
        {
            _callMoreFlags = (_callMoreFlags & ~GTF_CALL_M_FAT_POINTER_CHECK) | (value ? GTF_CALL_M_FAT_POINTER_CHECK : 0);
        }
    }

    public bool IsGuarded
    {
        get
        {
            var debugData = GetCallDebugData("Guarded-call diagnostic state is only available in Debug builds.");
            return (debugData is not null) &&
                ((debugData.CallDebugFlags & GTF_CALL_MD_GUARDED) != 0);
        }

        set
        {
            var debugData = GetCallDebugData("Guarded-call diagnostic state is only available in Debug builds.");
            if (debugData is null)
            {
                return;
            }

            debugData.CallDebugFlags = (debugData.CallDebugFlags & ~GTF_CALL_MD_GUARDED)
                | (value ? GTF_CALL_MD_GUARDED : 0);
        }
    }

    public bool IsGuardedDevirtualizationCandidate
    {
        get
        {
            return (_callMoreFlags & GTF_CALL_M_GUARDED_DEVIRT) != 0;
        }

        set
        {
            if (value)
            {
                _callMoreFlags |= GTF_CALL_M_GUARDED_DEVIRT;
            }
            else
            {
                _callMoreFlags &= ~(GTF_CALL_M_GUARDED_DEVIRT | GTF_CALL_M_GUARDED_DEVIRT_EXACT);
            }
        }
    }

    /// <summary>true if this is marked for opportunistic tail calling.</summary>
    public bool IsImplicitTailCall =>
        Configuration.FEATURE_TAILCALL_OPT && ((_callMoreFlags & GTF_CALL_M_IMPLICIT_TAILCALL) != 0);

    [MemberNotNullWhen(true, nameof(_inlineCandidateInfo), nameof(_inlineCandidateInfoList))]
    public bool IsInlineCandidate => (Flags & GTF_CALL_INLINE_CANDIDATE) != 0;

    public bool IsNoReturn
    {
        get
        {
            return (_callMoreFlags & GTF_CALL_M_DOES_NOT_RETURN) != 0;
        }

        set
        {
            _callMoreFlags = (_callMoreFlags & ~GTF_CALL_M_DOES_NOT_RETURN) | (value ? GTF_CALL_M_DOES_NOT_RETURN : 0);
        }
    }

    public bool IsOptimizingRetBufAsLocal => (_callMoreFlags & GTF_CALL_M_RETBUFFARG_LCLOPT) != 0;

    /// <summary>true if VM has flagged this method as CORINFO_FLG_PINVOKE.</summary>
    public bool IsPInvoke => (_callMoreFlags & GTF_CALL_M_PINVOKE) != 0;

    public bool IsR2RRelativeIndir => Configuration.FEATURE_READYTORUN && (_entryPoint.accessType is IAT_PVALUE);

    public WellKnownArg IndirectionCellArgKind
    {
        get
        {
            if (IsVirtualStub)
            {
                return WellKnownArg.VirtualStubCell;
            }

            if ((Configuration.TARGET_ARMARCH || Configuration.TARGET_RISCV64 || Configuration.TARGET_LOONGARCH64) &&
                IsR2RRelativeIndir && !IsDelegateInvoke)
            {
                return WellKnownArg.R2RIndirectionCell;
            }
            else if (Configuration.TARGET_XARCH && IsR2RRelativeIndir && IsFastTailCall)
            {
                return WellKnownArg.R2RIndirectionCell;
            }
            return WellKnownArg.None;
        }
    }

    public bool IsSameThis => (_callMoreFlags & GTF_CALL_M_NONVIRT_SAME_THIS) != 0;

    /// <summary>true if this call didn't have an explicit tail. prefix in the IL but was marked as an explicit tail call because of tail call stress mode.</summary>
    public bool IsStressTailCall =>
        Configuration.DEBUG && ((_callDebugFlags & GTF_CALL_MD_STRESS_TAILCALL) != 0);

    public bool IsSuppressGCTransition => (_callMoreFlags & GTF_CALL_M_SUPPRESS_GC_TRANSITION) != 0;

    /// <summary>true implies that tail call flowgraph morhphing has performed final checks and committed to making a tail call.</summary>
    public bool IsTailCall => (_callMoreFlags & GTF_CALL_M_TAILCALL) != 0;

    public bool IsTailCallConvertibleToLoop =>
        Configuration.FEATURE_TAILCALL_OPT && ((_callMoreFlags & GTF_CALL_M_TAILCALL_TO_LOOP) != 0);

    /// <summary>Check whether this is a tailcall dispatched via JIT helper.</summary>
    /// <remarks>We only use this mechanism on x86 as it is faster than our other more general tailcall mechanism.</remarks>
    public bool IsTailCallViaJitHelper =>
        Configuration.TARGET_X86 && IsTailCall && ((_callMoreFlags & GTF_CALL_M_TAILCALL_VIA_JIT_HELPER) != 0);

    /// <summary></summary>
    /// <remarks>Note that the distinction of whether tail prefixed or an implicit tail call is maintained on a call node till fgMorphCall() after which it will be either a tail call (i.e. IsTailCall() is true) or a non-tail call.</remarks>
    public bool IsTailPrefixedCall => (_callMoreFlags & GTF_CALL_M_EXPLICIT_TAILCALL) != 0;

    public bool IsUnboxed
    {
        get
        {
            var debugData = GetCallDebugData("Unboxed-call diagnostic state is only available in Debug builds.");
            return (debugData is not null) &&
                ((debugData.CallDebugFlags & GTF_CALL_MD_UNBOXED) != 0);
        }
    }

    public bool IsUnmanaged => (Flags & GTF_CALL_UNMANAGED) != 0;

    public bool IsVirtual => (Flags & GTF_CALL_VIRT_KIND_MASK) is not GTF_CALL_NONVIRT;

    public bool IsVirtualStub => (Flags & GTF_CALL_VIRT_KIND_MASK) is GTF_CALL_VIRT_STUB;

    public bool IsVirtualStubRelativeIndir => (_callMoreFlags & GTF_CALL_M_VIRTSTUB_REL_INDIRECT) != 0;

    public bool IsVirtualVtable => (Flags & GTF_CALL_VIRT_KIND_MASK) is GTF_CALL_VIRT_VTABLE;

    public bool NeedsNullCheck => (Flags & GTF_CALL_NULLCHECK) != 0;

    public unsafe bool NeedsVzeroupper(Compiler compiler)
    {
        if (!Configuration.TARGET_XARCH || !compiler.canUseVexEncoding())
        {
            return false;
        }

        var needsVzeroupper = false;
        var checkSignature = false;
        switch (_callType)
        {
            case CT_USER_FUNC:
            case CT_INDIRECT:
            {
                if (IsPInvoke)
                {
                    needsVzeroupper = true;
                }
                else if (IsSpecialIntrinsic())
                {
                    checkSignature = true;
                }
                break;
            }

            case CT_HELPER:
            {
                var helper = HelperNum;
                if (helper is CORINFO_HELP_INTERFACEDISPATCH_FOR_SLOT)
                {
                    return false;
                }

                needsVzeroupper = helper is CORINFO_HELP_BULK_WRITEBARRIER or CORINFO_HELP_BULK_WRITEBARRIER_SMALL;
                // These checked conversions are managed and do not need an AVX/SSE transition.
                checkSignature = !needsVzeroupper &&
                    helper is not CORINFO_HELP_DBL2INT_OVF and not CORINFO_HELP_DBL2LNG_OVF and
                        not CORINFO_HELP_DBL2UINT_OVF and not CORINFO_HELP_DBL2ULNG_OVF;
                break;
            }

            default:
            {
                FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.UnsupportedCallKindInVzeroupperClassification
    );
                return default!;
            }
        }

        if (checkSignature)
        {
            needsVzeroupper = varTypeUsesFloatReg(Type);
            if (!needsVzeroupper)
            {
                foreach (var arg in Args.Args)
                {
                    if (varTypeUsesFloatReg(arg.SignatureType))
                    {
                        needsVzeroupper = true;
                        break;
                    }
                }
            }
        }

        return needsVzeroupper;
    }

    public bool NormalizesSmallTypesOnReturn => UnmanagedCallConv is CorInfoCallConvExtension.Managed;

    public bool HasSwiftErrorHandling => Configuration.SWIFT_SUPPORT &&
        (UnmanagedCallConv is CorInfoCallConvExtension.Swift) &&
        (Args.FindWellKnownArg(WellKnownArg.SwiftError) is not null);

    /// <summary>The return type handle of the call if it is a struct; always available</summary>
    public unsafe CORINFO_CLASS_HANDLE RetClsHnd
    {
        get
        {
            return _retClsHnd;
        }

        set
        {
            _retClsHnd = value;
        }
    }

    public unsafe void InitializeStructReturnType(Compiler comp, CORINFO_CLASS_HANDLE retClsHnd, CorInfoCallConvExtension callConv)
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            _returnTypeDesc.InitializeStructReturnType(comp, retClsHnd, callConv);
        }
    }

    public void InitializeLongReturnType()
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            _returnTypeDesc.InitializeLongReturnType();
        }
    }

    public void ResetReturnType()
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            _returnTypeDesc.Reset();
        }
    }

    /// <summary>get the type descriptor of return value of the call</summary>
    public ref readonly ReturnTypeDesc ReturnTypeDesc
    {
        get
        {
            if (Configuration.FEATURE_MULTIREG_RET)
            {
                return ref _returnTypeDesc;
            }

            return ref Unsafe.NullRef<ReturnTypeDesc>();
        }
    }

    /// <summary>Returns true if the ABI dictates that this call should get a ret buf arg.</summary>
    /// <remarks>This may be out of sync with gtArgs.HasRetBuffer during import until we actually create the ret buffer.</remarks>
    public bool ShouldHaveRetBufArg => (_callMoreFlags & GTF_CALL_M_RETBUFFARG) != 0;

    public InlineCandidateInfo? SingleInlineCandidateInfo
    {
        get
        {
            if (_inlineInfoCount > 1)
            {
                NO_WAY("Call has multiple inline candidates");
            }
            return _inlineCandidateInfo;
        }

        set
        {
            if (value is not null)
            {
                _inlineInfoCount = 1;
                Flags |= GTF_CALL_INLINE_CANDIDATE;
            }
            else
            {
                _inlineInfoCount = 0;
                Flags &= ~GTF_CALL_INLINE_CANDIDATE;
            }

            _inlineCandidateInfo = value;
            IsGuardedDevirtualizationCandidate = false;
        }
    }

    public CorInfoCallConvExtension UnmanagedCallConv => IsUnmanaged ? _unmgdCallConv : CorInfoCallConvExtension.Managed;

    public bool WasInlineCandidate
    {
        get
        {
            var debugData = GetCallDebugData("Inline-candidate history is only available in Debug builds.");
            return (debugData is not null) &&
                ((debugData.CallDebugFlags & GTF_CALL_MD_WAS_CANDIDATE) != 0);
        }

        set
        {
            var debugData = GetCallDebugData("Inline-candidate history is only available in Debug builds.");
            if (debugData is null)
            {
                return;
            }

            debugData.CallDebugFlags = (debugData.CallDebugFlags & ~GTF_CALL_MD_WAS_CANDIDATE)
                | (value ? GTF_CALL_MD_WAS_CANDIDATE : 0);
        }
    }

    /// <summary>Record a guarded devirtualization (GDV) candidate info for this call.</summary>
    /// <param name="comp">Compiler instance</param>
    /// <param name="candidateInfo">GDV candidate info</param>
    /// <remarks>A call can't have more than MAX_GDV_TYPE_CHECKS number of candidates</remarks>
    public void AddGdvCandidateInfo(Compiler comp, InlineCandidateInfo candidateInfo)
    {
        assert((_callMoreFlags & GTF_CALL_M_GUARDED_DEVIRT_EXACT) is 0);
        assert(_inlineInfoCount < MAX_GDV_TYPE_CHECKS);
        assert(candidateInfo is not null);

        if (_inlineInfoCount is 0)
        {
            // Most calls are monomorphic, so we don't need to allocate a vector
            _inlineCandidateInfo = candidateInfo;
        }
        else if (_inlineInfoCount is 1)
        {
            // Upgrade _inlineCandidateInfo to _inlineCandidateInfoList (vector)
            assert(_inlineCandidateInfo is not null);
            _inlineCandidateInfoList = [_inlineCandidateInfo, candidateInfo];
        }
        else
        {
            assert(_inlineCandidateInfoList is not null);
            _inlineCandidateInfoList.Add(candidateInfo);
        }

        _callMoreFlags |= GTF_CALL_M_GUARDED_DEVIRT;
        _inlineInfoCount++;
    }

    public void ClearInlineInfo()
    {
        SingleInlineCandidateInfo = null!;
    }

    public void ClearOtherRegs()
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            Span<regNumber> otherRegs = _otherRegs;
            otherRegs.Fill(REG_NA);
            _spillFlags = 0;
        }
    }

    public void CopyOtherRegs(GenTreeCall tree)
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            Span<regNumber> otherRegs = tree._otherRegs;
            otherRegs.CopyTo(_otherRegs);
        }
    }

    public void CopyOtherRegFlags(GenTreeCall fromCall)
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            _spillFlags = fromCall._spillFlags;
        }
    }

    public GenTreeFlags GetRegSpillFlagByIdx(byte index)
    {
        if (!Configuration.FEATURE_MULTIREG_RET)
        {
            unreached();
        }

        return GetMultiRegSpillFlagsByIdx(_spillFlags, index);
    }

    public void SetRegSpillFlagByIdx(GenTreeFlags flags, byte index)
    {
        if (!Configuration.FEATURE_MULTIREG_RET)
        {
            unreached();
        }

        _spillFlags = SetMultiRegSpillFlagsByIdx(_spillFlags, flags, index);
    }

    public InlineCandidateInfo GetGdvCandidateInfo(byte index)
    {
        assert(index < _inlineInfoCount);

        if (_inlineInfoCount > 1)
        {
            // In this case we should access it through gtInlineCandidateInfoList
            assert(_inlineCandidateInfoList is not null);
            return _inlineCandidateInfoList[index];
        }

        assert(_inlineCandidateInfo is not null);
        return _inlineCandidateInfo;
    }

    /// <summary>get i'th return register allocated to this call node.</summary>
    /// <param name="idx">index of the return register</param>
    /// <returns>Return regNumber of i'th return register of call node.</returns>
    /// <remarks>Returns REG_NA if there is no valid return register for the given index.</remarks>
    public regNumber GetRegNumByIdx(byte idx)
    {
        assert(idx < Configuration.MAX_RET_REG_COUNT);

        var result = REG_NA;

        if (idx == 0)
        {
            result = RegNum;
        }
        else if (Configuration.FEATURE_MULTIREG_RET)
        {
            result = _otherRegs[idx - 1];
        }

        return result;
    }

    public void SetRegNumByIdx(regNumber reg, byte idx)
    {
        assert(idx < Configuration.MAX_RET_REG_COUNT);

        if (idx == 0)
        {
            RegNum = reg;
        }
        else if (Configuration.FEATURE_MULTIREG_RET)
        {
            _otherRegs[idx - 1] = reg;
            assert(_otherRegs[idx - 1] == reg);
        }
        else
        {
            unreached();
        }
    }

    public regMaskTP GetOtherRegMask()
    {
        var mask = RBM_NONE;

        if (Configuration.FEATURE_MULTIREG_RET)
        {
            for (var i = 0; i < Configuration.MAX_RET_REG_COUNT - 1; i++)
            {
                var reg = _otherRegs[i];
                if (reg != REG_NA)
                {
                    mask |= regMaskTP.CreateFromRegNum(reg, reg.SingleTypeMask);
                    continue;
                }

                break;
            }
        }

        return mask;
    }

    /// <summary>Returns true if this call has any side effects.</summary>
    /// <param name="compiler">the compiler instance</param>
    /// <param name="ignoreExceptions">when `true`, ignores exception side effects</param>
    /// <param name="ignoreCctors">when `true`, ignores class constructor side effects</param>
    /// <returns>true if this call has any side-effects; false otherwise.</returns>
    /// <remarks>
    ///   <para>All non-helpers are considered to have side-effects.</para>
    ///   <para>Only helpers that do not mutate the heap, do not run constructors, may not throw, and are either a) pure or b) non-finalizing allocation functions are considered side-effect-free.</para>
    /// </remarks>
    public bool HasSideEffects(Compiler compiler, bool ignoreExceptions = false, bool ignoreCctors = false)
    {
        // Generally all GT_CALL nodes are considered to have side-effects, but we may have extra information about helper
        // calls that can prove them side-effect-free.
        if (!IsHelperCall())
        {
            // If needed, we can annotate other special intrinsic methods as side effect free as well.
            return !IsSpecialIntrinsic(compiler, NI_System_Type_GetTypeFromHandle);
        }

        var helper = HelperNum;

        // We definitely care about the side effects if MutatesHeap is true
        if (helper.MutatesHeap)
        {
            return true;
        }

        // Unless we have been instructed to ignore cctors (CSE, for example, ignores cctors), consider them side effects.
        if (!ignoreCctors && helper.MayRunCctor)
        {
            return true;
        }

        // Consider array allocators side-effect free for constant length (if it's not negative and fits into i32)
        if (helper.IsAllocator)
        {
            var arrLen = compiler.getArrayLengthFromAllocation(this);

            // if arrLen is null it means it wasn't an array allocator
            if ((arrLen is not null) && arrLen.IsIntCnsFitsInI32)
            {
                var cns = arrLen.AsIntConCommon().IconValue;

                if ((cns >= 0) && (cns <= CORINFO_Array_MaxLength))
                {
                    return false;
                }
            }
        }

        // If we also care about exceptions then check if the helper can throw
        if (!ignoreExceptions && !helper.NoThrow)
        {
            return true;
        }

        // If this is not a Pure helper call or an allocator (that will not need to run a finalizer) then this call has side effects.
        return !helper.IsPure && (!helper.IsAllocator || ((_callMoreFlags & GTF_CALL_M_ALLOC_SIDE_EFFECTS) is not 0));
    }

    /// <summary> Determine if this GT_CALL node is a devirtualization candidate.</summary>
    /// <param name="compiler">the compiler instance so that we can call eeFindHelper</param>
    /// <returns>Returns true if this GT_CALL node is a devirtualization candidate.</returns>
    /// <remarks>A call will be unmarked from devirtualization candidate if it is devirtualized.</remarks>
    public bool IsDevirtualizationCandidate(Compiler compiler)
    {
        return IsVirtual || IsR2RInterfaceLdvirtftn ||
            (IsGenericVirtual(compiler) && (JitConfig.JitEnableGenericVirtualDevirtualization is not 0));
    }

    public bool IsR2RInterfaceLdvirtftn
        => (_callMoreFlags & GenTreeCallFlags.GTF_CALL_M_R2R_INTERFACE_LDVIRTFTN) is not 0;

    public bool IsGenericVirtual(Compiler compiler)
    {
        var result = false;

        if (_callType is CT_INDIRECT)
        {
            assert(_controlExpr is not null);

            if (_controlExpr.Oper.IsCall)
            {
                var call = _controlExpr.AsCall();

                if (call.IsHelperCall(CORINFO_HELP_VIRTUAL_FUNC_PTR) ||
                    call.IsHelperCall(CORINFO_HELP_GVMLOOKUP_FOR_SLOT) ||
                    call.IsHelperCall(CORINFO_HELP_INTERFACELOOKUP_FOR_SLOT))
                {
                    result = true;
                }
                else if (Configuration.FEATURE_READYTORUN &&
                         call.IsHelperCall(CORINFO_HELP_READYTORUN_VIRTUAL_FUNC_PTR))
                {
                    result = true;
                }
            }
        }

        return result;
    }

    public bool IsHelperCall() => _callType == CT_HELPER;

    public unsafe bool IsHelperCall(CORINFO_METHOD_HANDLE callMethodHandle) => IsHelperCall() && (_callMethHnd == callMethodHandle);

    public unsafe bool IsHelperCall(CorInfoHelpFunc helperFunc) => IsHelperCall(Compiler.eeFindHelper(helperFunc));

    public unsafe bool IsHelperCallOrUserEquivalent(Compiler compiler, CorInfoHelpFunc helper)
    {
        var helperCallHnd = Compiler.eeFindHelper(helper);
        if (IsHelperCall())
        {
            return helperCallHnd == _callMethHnd;
        }

        if (_callType is CT_USER_FUNC)
        {
            var userCallHnd = NO_METHOD_HANDLE;
            return compiler.impInlineRoot.HelperToManagedMapLookup(helperCallHnd, ref userCallHnd)
                && (userCallHnd == _callMethHnd);
        }

        return false;
    }

    /// <summary>Returns true if this call is pure.</summary>
    /// <param name="compiler">the compiler context.</param>
    /// <returns>True if the call is pure; false otherwise.</returns>
    /// <remarks>
    ///   <para>For now, this uses the same definition of "pure" that is that used by HelperCallProperties: a pure call does not read or write any aliased (e.g. heap) memory or have other global side effects (e.g. class constructors, finalizers), but is allowed to throw an exception.</para>
    ///   <para>Recognizes known pure helpers and the special GetTypeFromHandle intrinsic.</para>
    /// </remarks>
    public bool IsPure(Compiler compiler)
    {
        if (IsHelperCall())
        {
            return HelperNum.IsPure;
        }

        // If needed, we can annotate other special intrinsic methods as pure as well.
        return IsSpecialIntrinsic(compiler, NI_System_Type_GetTypeFromHandle);
    }

    public bool IsSpecialIntrinsic() => (_callMoreFlags & GTF_CALL_M_SPECIAL_INTRINSIC) != 0;

    /// <summary>Determine if this GT_CALL node is a specific intrinsic.</summary>
    /// <param name="compiler">the compiler instance so that we can call lookupNamedIntrinsic</param>
    /// <param name="ni">the intrinsic id</param>
    /// <returns>Returns true if this GT_CALL node is a special intrinsic call.</returns>
    public unsafe bool IsSpecialIntrinsic(Compiler compiler, NamedIntrinsic ni)
    {
        return IsSpecialIntrinsic() && (compiler.lookupNamedIntrinsic(_callMethHnd) == ni);
    }

    public void SetIsAsync(in AsyncCallInfo info)
    {
        _callMoreFlags |= GTF_CALL_M_ASYNC;
        _asyncInfo = info;
    }

    /// <summary>Remove a guarded devirtualization (GDV) candidate info by its index.</summary>
    /// <param name="comp">Compiler instance</param>
    /// <param name="index">GDV candidate to remove</param>
    /// <remarks>Index must not be greater than gtInlineInfoCount the call will be marked as "has no inline candidates" if the last candidate is removed</remarks>
    public void RemoveGdvCandidateInfo(Compiler comp, byte index)
    {
        // We change the number of candidates so it's no longer "doesn't need a fallback"
        _callMoreFlags &= ~GTF_CALL_M_GUARDED_DEVIRT_EXACT;

        assert(index < _inlineInfoCount);

        if (_inlineInfoCount is 1)
        {
            // No longer have any inline candidates
            ClearInlineInfo();
            assert(_inlineInfoCount is 0);
            return;
        }

        assert(_inlineCandidateInfoList is not null);
        _inlineCandidateInfoList.RemoveAt(index);
        _inlineInfoCount--;

        // Downgrade _inlineCandidateInfoList to _inlineCandidateInfo
        if (_inlineInfoCount is 1)
        {
            _inlineCandidateInfo = _inlineCandidateInfoList[0];
        }
    }

    // Async debug info contains managed references, so the native union's variants
    // cannot overlap. Call flags select the active variant; cloning copies all fields.
    internal struct _Anonymous1_e__Union
    {
        public TailCallSiteInfo TailCallInfo;

        public AsyncCallInfo AsyncInfo;

        public CorInfoCallConvExtension UnmgdCallConv;
    }
}
