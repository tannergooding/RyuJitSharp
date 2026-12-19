// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT license.

namespace RyuJitSharp;

public partial class Compiler
{
    public unsafe bool fgCanFastTailCall(GenTreeCall callee, out string? failReason)
    {
        if (!Configuration.FEATURE_FASTTAILCALL)
        {
            failReason = "Fast tailcalls are not supported on this platform";
            return false;
        }

        if (Configuration.DEBUG)
        {
            if (callee.IsTailPrefixedCall)
            {
                assert(impTailCallRetTypeCompatible(false, info.compRetType, info.compMethodInfo->args.retTypeClass,
                    info.compCallConv, callee._returnType, callee._retClsHnd, callee.UnmanagedCallConv));
            }
        }
        assert(!callee.Args.AreArgsComplete);
        callee.Args.AddFinalArgsAndDetermineAbiInfo(this, callee);

        var calleeArgStackSize = callee.Args.OutgoingArgsStackSize;
        var callerArgStackSize = roundUp(lvaParameterStackSize, Configuration.TARGET_POINTER_SIZE);

        static void ReportFastTailCallDecision(Compiler compiler, GenTreeCall callee,
            int callerArgStackSize, int calleeArgStackSize, string? reason, out string? result)
        {
            result = reason;
            if (Configuration.DEBUG)
            {
                if (JitConfig.JitReportFastTailCallDecisions == 1)
                {
                    var methodName = callee._callType is CT_INDIRECT
                        ? "IndirectCall"
                        : compiler.eeGetMethodFullName(callee._callMethHnd);
                    jitprintf($"[Fast tailcall decision]: Caller: {compiler.info.compFullName}\n" +
                        $"[Fast tailcall decision]: Callee: {methodName} -- Decision: ");
                    if (reason is null)
                    {
                        jitprintf("Will fast tailcall");
                    }
                    else
                    {
                        jitprintf($"Will not fast tailcall ({reason})");
                    }
                    jitprintf($" (CallerArgStackSize: {callerArgStackSize}, CalleeArgStackSize: {calleeArgStackSize})\n\n");
                }
                else if (reason is null)
                {
                    JITDUMP("[Fast tailcall decision]: Will fast tailcall\n");
                }
                else
                {
                    JITDUMP($"[Fast tailcall decision]: Will not fast tailcall ({reason})\n");
                }
            }
        }

        if (Configuration.TARGET_ARM || Configuration.TARGET_RISCV64 || Configuration.TARGET_LOONGARCH64)
        {
            foreach (var argument in callee.Args.Args)
            {
                if (argument.AbiInfo.IsSplitAcrossRegistersAndStack)
                {
                    ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                        "Argument splitting in callee is not supported on " + TARGET_READABLE_NAME, out failReason);
                    return false;
                }
            }

            for (var localNumber = 0; localNumber < info.compArgsCount; localNumber++)
            {
                var abiInfo = lvaGetParameterAbiInfo(localNumber);
                if (abiInfo.IsSplitAcrossRegistersAndStack)
                {
                    ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                        "Argument splitting in caller is not supported on " + TARGET_READABLE_NAME, out failReason);
                    return false;
                }
            }
        }

        if (Configuration.TARGET_ARM)
        {
            if (compIsProfilerHookNeeded)
            {
                ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                    "Profiler is not supported on ARM32", out failReason);
                return false;
            }

            // ARM32's only non-parameter volatile register is needed for the cookie check.
            if (NeedsGSSecurityCookie)
            {
                ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                    "Not enough registers available due to the GS security cookie check", out failReason);
                return false;
            }
        }

        if (!opts.compFastTailCalls)
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Configuration doesn't allow fast tail calls", out failReason);
            return false;
        }

        if (callee.IsStressTailCall)
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Fast tail calls are not performed under tail call stress", out failReason);
            return false;
        }

        if (Configuration.TARGET_ARM && (callee.IsR2RRelativeIndir || callee.HasNonStandardAddedArgs(this)))
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Method with non-standard args passed in callee saved register cannot be tail called", out failReason);
            return false;
        }
        // A vararg caller guarantees space for its fixed arguments, but Windows ARM
        // varargs still require argument shuffling that fast tail calls do not support.
        if (TargetOS.IsWindows && TargetArchitecture.IsArmArch && (info.compIsVarArgs || callee.Args.IsVarArgs))
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Fast tail calls with varargs not supported on Windows ARM/ARM64", out failReason);
            return false;
        }

        if (compLocallocUsed)
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Localloc used", out failReason);
            return false;
        }

        if (info.compHasNextCallRetAddr)
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Uses NextCallReturnAddress intrinsic", out failReason);
            return false;
        }

        if (callee.Args.HasRetBuffer && (info.compRetBuffArg == BAD_VAR_NUM))
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Callee has RetBuf but caller does not.", out failReason);
            return false;
        }

        // Fast tail calls reuse the incoming argument area. Its GC shape need not
        // match because argument setup is non-interruptible. Wasm uses fresh locals.
        if (!Configuration.TARGET_WASM && (calleeArgStackSize > callerArgStackSize))
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Not enough incoming arg space", out failReason);
            return false;
        }
        if (fgCallHasMustCopyByrefParameter(callee))
        {
            ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize,
                "Callee has a byref parameter", out failReason);
            return false;
        }

        ReportFastTailCallDecision(this, callee, callerArgStackSize, calleeArgStackSize, null, out failReason);
        return true;
    }

    public bool fgCallHasMustCopyByrefParameter(GenTreeCall call)
    {
        if (!Configuration.FEATURE_FASTTAILCALL)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.FastTailCallArgumentChecksAreNotSupportedOnThisPlatform
    );
            return default!;
        }

        if (SupportsImplicitByRefs)
        {
            foreach (var argument in call.Args.Args)
            {
                if (fgCallArgWillPointIntoLocalFrame(call, argument))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool fgCallArgWillPointIntoLocalFrame(GenTreeCall call, CallArg argument)
    {
        if (!Configuration.FEATURE_FASTTAILCALL)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.FastTailCallArgumentChecksAreNotSupportedOnThisPlatform
    );
            return default!;
        }

        if (!argument.AbiInfo.IsPassedByReference)
        {
            return false;
        }

        if (opts.OptimizationDisabled)
        {
            return true;
        }

        var local = argument.Node.IsImplicitByrefParameterValuePreMorph(this);
        if (local is null)
        {
            return true;
        }

        var localNumber = local.LclNum;
        ref var variable = ref lvaGetDesc(localNumber);
        if (variable.lvPromoted)
        {
            JITDUMP($"Arg [{argument.Node.TreeId:D6}] is promoted implicit byref V{localNumber:D2}, so no tail call\n");
            return true;
        }

        assert(!variable.lvIsStructField);
        JITDUMP($"Arg [{argument.Node.TreeId:D6}] is unpromoted implicit byref V{localNumber:D2}, seeing if we can still tail call\n");
        // Undone promotion keeps last-use bits for the original fields.
        var deathFlags = variable.lvFieldLclStart != 0
            ? lvaGetDesc(variable.lvFieldLclStart).AllFieldDeathFlags
            : GTF_VAR_DEATH;

        if ((local.Flags & deathFlags) == deathFlags)
        {
            JITDUMP("... yes, arg is a last use\n");
            return false;
        }

        JITDUMP("... no, arg is not a last use\n");
        return true;
    }

    public static int fgGetArgParameterLclNum(GenTreeCall call, CallArg argument)
    {
        var number = 0;
        foreach (var other in call.Args.Args)
        {
            if (other == argument)
            {
                break;
            }

            if (!other.IsArgAddedLate)
            {
                number++;
            }
        }

        return number;
    }

    public void fgMorphRecursiveFastTailCallIntoLoop(BasicBlock block, GenTreeCall recursiveTailCall)
    {
        assert(recursiveTailCall.IsTailCallConvertibleToLoop);
        var lastStatement = block.LastStmt;
        assert(lastStatement is not null);
        assert(recursiveTailCall == lastStatement.RootNode);
        var callDebugInfo = lastStatement.DebugInfo;
        var tempInsertionPoint = lastStatement;
        var parameterInsertionPoint = lastStatement;

        if (recursiveTailCall.NeedsNullCheck)
        {
            assert(!info.compIsStatic && recursiveTailCall.Args.HasThisPointer);
            var thisType = lvaGetDesc(info.compThisArg).Type;
            var nullCheckTarget = gtNewLclVarNode(thisType, info.compThisArg);
            var nullCheckStatement = gtNewStmt(gtNewNullCheck(nullCheckTarget), callDebugInfo);
            fgInsertStmtBefore(block, lastStatement, nullCheckStatement);
        }

        // Evaluate arguments that can read parameters before overwriting any
        // parameter. For example, recurse(b, a) must first save both old values.
        foreach (var argument in recursiveTailCall.Args.EarlyArgs)
        {
            var earlyNode = argument.EarlyNode;
            assert(earlyNode is not null);
            if (argument.LateNode is not null)
            {
                // Hoist setup nodes before any parameter assignments.
                fgInsertStmtBefore(block, tempInsertionPoint, gtNewStmt(earlyNode, callDebugInfo));
            }
            else if (!argument.IsArgAddedLate)
            {
                var assignment = fgAssignRecursiveCallArgToCallerParam(earlyNode, argument,
                    fgGetArgParameterLclNum(recursiveTailCall, argument), block, callDebugInfo,
                    tempInsertionPoint, parameterInsertionPoint);
                if ((tempInsertionPoint == lastStatement) && (assignment is not null))
                {
                    tempInsertionPoint = assignment;
                }
            }
        }

        foreach (var argument in recursiveTailCall.Args.LateArgs)
        {
            var lateNode = argument.LateNode;
            assert(lateNode is not null);
            if (!argument.IsArgAddedLate)
            {
                var assignment = fgAssignRecursiveCallArgToCallerParam(lateNode, argument,
                    fgGetArgParameterLclNum(recursiveTailCall, argument), block, callDebugInfo,
                    tempInsertionPoint, parameterInsertionPoint);
                if ((tempInsertionPoint == lastStatement) && (assignment is not null))
                {
                    tempInsertionPoint = assignment;
                }
            }
        }

        // The scratch-block initialization of writable 'this' is outside the loop.
        if (!info.compIsStatic && (lvaArg0Var != info.compThisArg))
        {
            var thisArgument = gtNewLclVarNode(TYP_UNDEF, info.compThisArg);
            var store = gtNewStoreLclVarNode(lvaArg0Var, thisArgument);
            fgInsertStmtBefore(block, parameterInsertionPoint, gtNewStmt(store, callDebugInfo));
        }

        // Re-entering IL skips the prolog. Liveness will remove any unnecessary
        // initialization of user locals and GC-containing struct temporaries.
        if (info.compInitMem || compSuppressedZeroInit)
        {
            for (var localNumber = 0; localNumber < lvaCount; localNumber++)
            {
                if (Configuration.FEATURE_FIXED_OUT_ARGS && (localNumber == lvaOutgoingArgSpaceVar))
                {
                    continue;
                }
                ref var variable = ref lvaGetDesc(localNumber);
                if (variable.lvIsParam)
                {
                    continue;
                }

                if (SupportsImplicitByRefs && variable.lvPromoted)
                {
                    ref var firstField = ref lvaGetDesc(variable.lvFieldLclStart);
                    if (firstField.lvParentLcl != localNumber)
                    {
                        // Undone implicit-byref promotion no longer uses this copy.
                        if (Configuration.DEBUG)
                        {
                            ref var parameter = ref lvaGetDesc(firstField.lvParentLcl);
                            assert(parameter.IsImplicitByRef && !parameter.lvPromoted);
                            assert(parameter.lvFieldLclStart == localNumber);
                        }
                        continue;
                    }
                }
                var localType = variable.Type;
                var isUserLocal = localNumber < info.compLocalsCount;
                var structWithGcFields = false;
                if (localType is TYP_STRUCT)
                {
                    assert(variable.Layout is not null);
                    structWithGcFields = variable.Layout.HasGCPtr;
                }

                if ((info.compInitMem && (isUserLocal || structWithGcFields)) || variable.lvSuppressedZeroInit)
                {
                    var zero = localType is TYP_STRUCT ? gtNewIconNode(TYP_INT, 0) : gtNewZeroConNode(localType);
                    GenTree initialization = gtNewStoreLclVarNode(localNumber, zero);
                    initialization.Type = localType; // Preserve the native TODO-ASG zero-diff quirk.
                    if (localType is TYP_STRUCT)
                    {
                        initialization = fgMorphInitBlock(initialization);
                    }

                    fgInsertStmtBefore(block, lastStatement, gtNewStmt(initialization, callDebugInfo));
                }
            }
        }

        fgRemoveStmt(block, lastStatement);
        assert(!opts.IsOSR);
        var entry = fgGetFirstILBlock();
        assert(MethodHasRecursiveTailCall);
        var edge = fgAddRefPred(entry, block);
        block.SetKindAndTargetEdge(BBJ_ALWAYS, edge);

        if (block.hasProfileWeight && entry.hasProfileWeight)
        {
            entry.increaseBBProfileWeight(block.bbWeight);
            JITDUMP($"Flow into entry BB {FMT_BB(entry.bbNum)} increased. Data {(fgPgoConsistent ? "is now" : "was already")} inconsistent.\n");
            fgPgoConsistent = false;
        }

        block.RemoveFlags(BBF_HAS_JMP);
    }

    public Statement? fgAssignRecursiveCallArgToCallerParam(GenTree argument, CallArg callArgument,
        int parameterNumber, BasicBlock block, in DebugInfo debugInfo,
        Statement tempInsertionPoint, Statement parameterInsertionPoint)
    {
        GenTree? argumentInTemp = null;
        var needAssignment = true;
        noway_assert(!varTypeIsStruct(argument.Type));

        if (argument.Oper.IsCnsIntOrI || argument.Oper.IsCnsFltOrDbl)
        {
            argumentInTemp = argument;
        }
        else if (argument.Oper is GT_LCL_VAR)
        {
            var localNumber = argument.AsLclVar().LclNum;
            ref var variable = ref lvaGetDesc(localNumber);
            if (!variable.lvIsParam)
            {
                argumentInTemp = argument;
            }
            else if (localNumber == parameterNumber)
            {
                needAssignment = false;
            }
        }

        Statement? assignment = null;
        if (needAssignment)
        {
            if (argumentInTemp is null)
            {
                var temp = lvaGrabTemp(true, "arg temp");
                lvaTable[temp].Type = argument.Type;
                var store = gtNewStoreLclVarNode(temp, argument);
                fgInsertStmtBefore(block, tempInsertionPoint, gtNewStmt(store, debugInfo));
                argumentInTemp = gtNewLclvNode(argument.Type, temp);
            }

            assert(lvaGetDesc(parameterNumber).lvIsParam);
            var parameterStore = gtNewStoreLclVarNode(parameterNumber, argumentInTemp);
            assignment = gtNewStmt(parameterStore, debugInfo);
            fgInsertStmtBefore(block, parameterInsertionPoint, assignment);
        }

        return assignment;
    }
}
