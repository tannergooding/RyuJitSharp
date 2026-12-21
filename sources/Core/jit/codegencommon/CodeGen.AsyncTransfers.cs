// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    public void genReturnSuspend(GenTreeUnOp tree)
    {
        if (Configuration.TARGET_WASM)
        {
            assert(tree.Oper is GT_RETURN_SUSPEND);

            var continuation = tree.Op1;
            assert(continuation.Type is TYP_REF);
            _ = genConsumeReg(continuation);
            genStoreAsyncContinuationGlobal();

            var retNativeType = _compiler.info.compRetNativeType;
            if ((retNativeType is not TYP_VOID) && (_compiler.info.compRetBuffArg == BAD_VAR_NUM))
            {
                // Keep the Wasm return stack well-typed after transferring the continuation to its global.
                var emit = GetEmitter();
                switch (genActualType(retNativeType))
                {
                    case TYP_INT:
                    {
                        emit.emitIns_I(INS_i32_const, EA_4BYTE, 0);
                        break;
                    }
                    case TYP_REF:
                    case TYP_BYREF:
                    {
                        emit.emitIns_I(Configuration.TARGET_64BIT ? INS_i64_const : INS_i32_const, EA_PTRSIZE, 0);
                        break;
                    }

                    case TYP_LONG:
                    {
                        emit.emitIns_I(INS_i64_const, EA_8BYTE, unchecked((nint)0));
                        break;
                    }

                    case TYP_FLOAT:
                    {
                        emit.emitIns_I(INS_f32_const, EA_4BYTE, unchecked((nint)0));
                        break;
                    }

                    case TYP_DOUBLE:
                    {
                        emit.emitIns_I(INS_f64_const, EA_8BYTE, unchecked((nint)0));
                        break;
                    }

                    case TYP_SIMD16:
                    {
                        if (!Configuration.FEATURE_SIMD)
                        {
                            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.SIMDReturnValuesAreNotSupportedOnThisWasmTarget
    );
                            return;
                        }

                        var zero = new byte[16];
                        emit.emitIns_V128Imm(INS_v128_const, zero);
                        break;
                    }

                    default:
                    {
                        unreached();
                        break;
                    }
                }
            }

            return;
        }

        Emitter.RequireSupportedInstructionRecording();
        var op = tree.Op1;
        assert(op.Type == TYP_REF);
        var reg = genConsumeReg(op);
        inst_Mov(TYP_REF, TargetRuntimeMetadata.AsyncContinuationReturnRegister, reg, canSkip: true);
        _gcInfo.gcMarkRegPtrVal(TargetRuntimeMetadata.AsyncContinuationReturnRegister, TYP_REF);

        var descriptor = _compiler.compRetTypeDesc;
        var count = descriptor.ReturnRegCount;
        for (byte i = 0; i < count; i++)
        {
            if (varTypeIsGC(descriptor.GetReturnRegType(i)))
            {
                var returnReg = descriptor.GetAbiReturnReg(i, _compiler.info.compCallConv);
                instGen_Set_Reg_To_Zero(EA_PTRSIZE, returnReg);
            }
        }
        genMarkReturnGCInfo();
    }

    public unsafe void genCodeForAsyncContinuation(GenTree tree)
    {
        if (Configuration.TARGET_WASM)
        {
            assert(tree.Oper is GT_ASYNC_CONTINUATION);
            assert(tree.Type is TYP_REF);

            var asyncContinuation = unchecked((nint)_compiler.eeGetWasmWellKnownGlobals().asyncContinuation);
            GetEmitter().emitIns_I(INS_global_get, EA_SET_FLG(EA_GCREF, EA_CNS_RELOC_FLG), asyncContinuation);
            WasmProduceReg(tree);
            return;
        }

        Emitter.RequireSupportedInstructionRecording();
        assert(tree.Oper == GT_ASYNC_CONTINUATION);
        inst_Mov(tree.Type, tree.RegNum, TargetRuntimeMetadata.AsyncContinuationReturnRegister, canSkip: true);
        genTransferRegGCState(tree.RegNum, TargetRuntimeMetadata.AsyncContinuationReturnRegister);
        genProduceReg(tree);
    }

    public void genNonLocalJmp(GenTreeUnOp tree)
    {
        if (Configuration.TARGET_ARM)
        {
            NYI_ARM("GT_NONLOCAL_JMP is not supported on arm32");
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED    );
            return;
        }

        if (Configuration.TARGET_LOONGARCH64)
        {
            // Non-local jumps cannot handle the case where this function has been
            // hijacked, since the VM may not restore the original LR at the right
            // location in the new frame.
            HasTailCalls = true;
            genConsumeOperands(tree);
            // jirl with rd=r0 is an indirect jump (no link).
            Emitter.emitIns_R_R_I(INS_jirl, EA_PTRSIZE, TargetRuntimeMetadata.Register0, tree.Op1.RegNum, 0);
            return;
        }

        if (Configuration.TARGET_RISCV64)
        {
            // Non-local jumps cannot handle the case where this function has been
            // hijacked, since the VM may not restore the original LR at the right
            // location in the new frame.
            HasTailCalls = true;
            genConsumeOperands(tree);
            // jalr with rd=x0 is an indirect jump (no link).
            Emitter.emitIns_R_R_I(INS_jalr, EA_PTRSIZE, TargetRuntimeMetadata.Register0, tree.Op1.RegNum, 0);
            return;
        }

        if (Configuration.TARGET_ARM64)
        {
            // Non-local jumps cannot handle the case where this function has been
            // hijacked, since the VM may not restore the original LR at the right
            // location in the new frame.
            HasTailCalls = true;
            genConsumeOperands(tree);
            Emitter.emitIns_R(INS_br, EA_PTRSIZE, tree.Op1.RegNum);
            return;
        }

        if (!Configuration.TARGET_XARCH)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.NonlocalJumpGenerationIsUnsupportedForThisTarget
    );
            return;
        }

        Emitter.RequireSupportedInstructionRecording();
        genConsumeOperands(tree);
        inst_TT(INS_i_jmp, EA_PTRSIZE, tree.Op1);
    }

    public void genFtnEntry(GenTree tree)
    {
        if (Configuration.TARGET_ARM)
        {
            NYI_ARM("GT_FTN_ENTRY is not supported on arm32");
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED    );
            return;
        }

        if (Configuration.TARGET_LOONGARCH64 || Configuration.TARGET_RISCV64)
        {
            Emitter.emitIns_R_L(INS_lea, EA_PTRSIZE, Emitter.emitGetFirstPrologIG(), tree.RegNum);
            genProduceReg(tree);
            return;
        }

        if (Configuration.TARGET_ARM64)
        {
            Emitter.emitIns_R_L(INS_adr, EA_PTRSIZE, Emitter.emitGetFirstPrologIG(), tree.RegNum);
            genProduceReg(tree);
            return;
        }

        if (!Configuration.TARGET_XARCH)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.FunctionEntryAddressGenerationIsUnsupportedForThisTarget
    );
            return;
        }

        Emitter.RequireSupportedInstructionRecording();
        Emitter.emitIns_R_L(INS_lea, EA_PTRSIZE | EA_DSP_RELOC_FLG, Emitter.emitGetFirstPrologIG(), tree.RegNum);
        genProduceReg(tree);
    }

    public void genPatchpoint(GenTreeUnOp tree)
    {
        if (Configuration.TARGET_WASM)
        {
            FatalJitException.ThrowFatalJitException(CORJIT_SKIPPED, FatalJitErrorCode.PatchpointGenerationIsUnsupportedOnWasm);
            return;
        }

        Emitter.RequireSupportedInstructionRecording();
        assert(tree.Oper is GT_PATCHPOINT or GT_PATCHPOINT_FORCED);
        genConsumeOperands(tree);
        genCopyRegIfNeeded(tree.Op1, TargetRuntimeMetadata.FirstIntegerArgumentRegister);
        if (tree.Oper == GT_PATCHPOINT)
        {
            genCopyRegIfNeeded(tree.AsOp().Op2, TargetRuntimeMetadata.SecondIntegerArgumentRegister);
        }
        var helper = tree.Oper == GT_PATCHPOINT ? CORINFO_HELP_PATCHPOINT : CORINFO_HELP_PATCHPOINT_FORCED;
        genEmitHelperCall(helper, 0, EA_UNKNOWN);

        if (!Configuration.TARGET_XARCH)
        {
            // After the transfer, the return-address slot may have moved. GC metadata
            // must disable hijacking so unhijacking cannot write to the old slot.
            HasTailCalls = true;
        }

        if (Configuration.TARGET_XARCH)
        {
            // A tail-jump prefix would falsely tell the Windows unwinder that the
            // epilog has restored RSP and callee-saved registers.
            Emitter.emitIns_R(INS_i_jmp, EA_PTRSIZE, TargetRuntimeMetadata.IntegerReturnRegister);
            return;
        }

        if (Configuration.TARGET_ARM64)
        {
            Emitter.emitIns_R(INS_br, EA_PTRSIZE, TargetRuntimeMetadata.IntegerReturnRegister);
            return;
        }

        if (Configuration.TARGET_ARM)
        {
            Emitter.emitIns_R(INS_bx, EA_PTRSIZE, TargetRuntimeMetadata.IntegerReturnRegister);
            return;
        }

        if (Configuration.TARGET_LOONGARCH64)
        {
            Emitter.emitIns_R_R_I(INS_jirl, EA_PTRSIZE, TargetRuntimeMetadata.Register0, TargetRuntimeMetadata.IntegerReturnRegister, 0);
            return;
        }

        if (Configuration.TARGET_RISCV64)
        {
            Emitter.emitIns_R_R_I(INS_jalr, EA_PTRSIZE, TargetRuntimeMetadata.Register0, TargetRuntimeMetadata.IntegerReturnRegister, 0);
            return;
        }

        FatalJitException.ThrowFatalJitException(CORJIT_SKIPPED, FatalJitErrorCode.PatchpointTransferIsUnsupportedForThisTarget);
        return;
    }
}
