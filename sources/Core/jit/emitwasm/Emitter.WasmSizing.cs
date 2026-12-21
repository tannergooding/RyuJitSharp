// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Numerics;

namespace RyuJitSharp;

public partial class Emitter
{
    private const uint PADDED_RELOC_SIZE = 5;

    public static int SizeOfULEB128(ulong value)
    {
        var adjustedBitCount = 6 + 64 - BitOperations.LeadingZeroCount(value | 1UL);

        // Adding six rounds up for division by seven. Multiplication by ceil(256 / 7)
        // followed by an eight-bit shift is exact for this value, which is at most 70.
        return (adjustedBitCount * 37) >> 8;
    }

    public static int SizeOfSLEB128(long value)
    {
        return TargetCostEstimation.SizeOfWasmSleb128(value);
    }

    public static byte GetWasmValueTypeCode(WasmValueType type)
    {
        RequireWasmTarget();

        ReadOnlySpan<byte> typeCodeMapping =
        [
            0x00, // Invalid
            0x7F, // I32
            0x7E, // I64
            0x7D, // F32
            0x7C, // F64
            0x7B, // V128
            0x69, // ExnRef
        ];

        assert((uint)typeCodeMapping.Length == (uint)WasmValueType.Count);

        return typeCodeMapping[unchecked((int)type)];
    }

    public void emitIns_I_Ty(instruction ins, uint immediate, WasmValueType valueType, int localIndex)
    {
        RequireWasmTarget();

        var id = emitNewInstrLclVarDecl(EA_8BYTE, immediate, valueType, localIndex);
        id.idIns(ins);
        id.idInsFmt(emitInsFormatWasm(ins));

        dispIns(id);
        appendToCurIG(id);
    }

    private void emitIns_SWasm(instruction ins, emitAttr attr, int localNum, int offset)
    {
        RequireWasmTarget();

        assert(_compiler is not null);
        var localOffset = _compiler.lvaFrameAddress(localNum, out _);
        var addressOffset = unchecked(localOffset + offset);
        noway_assert(addressOffset >= 0);

        var id = emitNewInstrSC(attr, addressOffset);
        id.idIns(ins);
        id.idInsFmt(emitInsFormatWasm(ins));

        if (_debugInfoSize > 0)
        {
            var debugInfo = id.idDebugOnlyInfo();
            assert(debugInfo is not null);
            debugInfo.idLclNum = localNum;
            debugInfo.idLclOffset = unchecked((uint)offset);
        }

        dispIns(id);
        appendToCurIG(id);
    }

    public void emitFuncletAddressConstant(nint funcletId)
    {
        RequireWasmTarget();

        assert(_compiler is not null);

        // NativeAOT uses absolute table indices; R2R adds the module's table base.
        if (!_compiler.IsNativeAot)
        {
            nint tableBase;
            unsafe
            {
                tableBase = unchecked((nint)_compiler.eeGetWasmWellKnownGlobals().tableBase);
            }
            emitIns_I(INS_global_get, EA_HANDLE_CNS_RELOC, tableBase);
        }

        emitIns_I(Configuration.TARGET_64BIT ? INS_i64_const_funcletptr : INS_i32_const_funcletptr, EA_PTRSIZE, funcletId);

        if (!_compiler.IsNativeAot)
        {
            emitIns(Configuration.TARGET_64BIT ? INS_i64_add : INS_i32_add);
        }
    }

    public void emitAddressConstant(nint address)
    {
        RequireWasmTarget();

        assert(_compiler is not null);

        if (!_compiler.IsNativeAot)
        {
            emitImageBase();
        }

        emitIns_I(Configuration.TARGET_64BIT ? INS_i64_const_address : INS_i32_const_address,
            EA_SET_FLG(EA_PTRSIZE, EA_CNS_RELOC_FLG), address);

        if (!_compiler.IsNativeAot)
        {
            emitIns(Configuration.TARGET_64BIT ? INS_i64_add : INS_i32_add);
        }
    }

    public void emitIns_BlockTy(instruction ins)
    {
        emitIns_BlockTy(ins, WasmValueType.Invalid);
    }

    public void emitIns_I(instruction ins, emitAttr attr, nint immediate, bool isLastUse, int lclNum = BAD_VAR_NUM)
    {
        RequireWasmTarget();
        emitIns_IWasm(ins, attr, immediate, isLastUse, lclNum);
    }

    private void emitIns_IWasm(
        instruction ins, emitAttr attr, nint immediate, bool isLastUse = false, int lclNum = BAD_VAR_NUM)
    {
        RequireWasmTarget();
        assert(!isLastUse || (ins == INS_local_get));
        assert((lclNum == BAD_VAR_NUM) || (ins is INS_local_get or INS_local_set or INS_local_tee));

        if ((ins is INS_local_get or INS_local_set) && (_compiler is not null) &&
            _compiler.opts.OptimizationEnabled && emitCanPeepholeLastIns())
        {
            var lastIns = emitLastIns;
            if (lastIns is not null)
            {
                var previousInstruction = lastIns.idIns();
                var selfCopy = (previousInstruction == INS_local_get) && (ins == INS_local_set);
                var setGet = (previousInstruction == INS_local_set) && (ins == INS_local_get);

                if ((selfCopy || setGet) && (emitGetInsSC(lastIns) == immediate))
                {
                    if ((selfCopy || isLastUse) && (emitLastInsIG == emitCurIG))
                    {
                        var previousInstructionName = codeGen.genInsName(previousInstruction).ToString();
                        var instructionName = codeGen.genInsName(ins).ToString();
                        JITDUMP(
                            $"\n -- eliding '{previousInstructionName} {immediate}; {instructionName} {immediate}'.\n");
                        emitElideWasmInstruction(emitLastInsIG!, lastIns);
                        return;
                    }

                    if (setGet)
                    {
                        JITDUMP(
                            $"\n -- rewriting 'local.set {immediate}' as 'local.tee {immediate}' since it is followed by a get of the same local.\n");
                        lastIns.idIns(INS_local_tee);
                        return;
                    }
                }
            }
        }

        var id = emitNewInstrSC(attr, immediate);
        id.idIns(ins);
        id.idInsFmt(emitInsFormatWasm(ins));

        if (_debugInfoSize > 0)
        {
            var debugInfo = id.idDebugOnlyInfo();
            assert(debugInfo is not null);
            debugInfo!.idLclNum = lclNum;
        }

        dispIns(id);
        appendToCurIG(id);
    }

    public void emitIns_BlockTy(instruction ins, WasmValueType blockType)
    {
        emitIns_I(ins, EA_4BYTE, unchecked((nint)blockType));
    }

    public void emitIns_Ty_I(instruction ins, WasmValueType type, uint immediate)
    {
        RequireWasmTarget();

        var id = emitNewInstrValTypeImm(EA_8BYTE, type, immediate);
        id.idIns(ins);
        id.idInsFmt(emitInsFormatWasm(ins));

        dispIns(id);
        appendToCurIG(id);
    }

    public void emitIns_J(instruction ins, emitAttr attr, uint depth, BasicBlock? target)
    {
        RequireWasmTarget();

        if ((ins == INS_br_if) && (_compiler is not null) && _compiler.opts.OptimizationEnabled
            && emitCanPeepholeLastIns())
        {
            var lastInsGroup = emitLastInsIG;
            var lastIns = emitLastIns;
            if ((lastInsGroup is not null) && (lastIns is not null) && (lastIns.idIns() == INS_i32_eqz))
            {
                var previousGroup = lastInsGroup;
                var previousIns = lastIns;
                if (emitPrevID(ref previousGroup, ref previousIns) &&
                    isInsIGSafeForPeepholeOptimization(previousGroup!, lastInsGroup) &&
                    (previousIns!.idIns() == INS_i32_eqz))
                {
                    JITDUMP("\n -- eliding 'i32.eqz; i32.eqz' before 'br_if'.\n");
                    emitElideWasmInstruction(previousGroup!, previousIns!);
                    emitElideWasmInstruction(lastInsGroup, lastIns);
                }
            }
        }

        var id = emitNewInstrSC(attr, unchecked((nint)depth));
        id.idIns(ins);
        id.idInsFmt(emitInsFormatWasm(ins));

        if ((_debugInfoSize > 0) && (target is not null))
        {
            var debugInfo = id.idDebugOnlyInfo();
            assert(debugInfo is not null);
            debugInfo.idTargetBlock = target;
        }

        dispIns(id);
        appendToCurIG(id);
    }

    private void emitElideWasmInstruction(insGroup ig, instrDesc id)
    {
        var size = id.idCodeSize();
        assert(size <= ushort.MaxValue);

        if (ig == emitCurIG)
        {
            assert((uint)emitCurIGsize >= size);
            emitCurIGsize = unchecked(emitCurIGsize - (int)size);
        }
        else
        {
            assert(ig.igSize >= size);
            ig.igSize = unchecked((ushort)(ig.igSize - size));
        }

        ig.igFlags |= InsGroupFlags.UpdatedInstructionSize;
        // Keep the descriptor so any already-captured instruction position remains valid.
        id.idIns(instruction.INS_nop);
        id.idInsFmt(insFormat.IF_NONE);
    }

    public void emitIns_V128Imm(instruction ins, ReadOnlySpan<byte> immediate)
    {
        RequireWasmTarget();

        var id = emitAllocAnyInstr<instrDescV128Imm>(
            unchecked((nuint)DescriptorSizes.WasmV128Imm), EA_16BYTE);
        var format = emitInsFormatWasm(ins);
        assert(format == insFormat.IF_WASM_V128);

        id.idInsFmt(format);
        id.idIns(ins);
        id.idV128Const(immediate);

        dispIns(id);
        appendToCurIG(id);
    }

    public void emitIns_Lane(instruction ins, byte laneIndex)
    {
        RequireWasmTarget();

        var elementSize = CodeGen.instSimdElemSize(ins);
        assert(isValidVectorIndex(elementSize, laneIndex));

        var id = emitNewInstrSC((emitAttr)elementSize, laneIndex);
        var format = emitInsFormatWasm(ins);
        assert(format == insFormat.IF_WASM_LANE);
        id.idInsFmt(format);
        id.idIns(ins);

        dispIns(id);
        appendToCurIG(id);
    }

    public void emitDataOffsetConstant(nuint dataOffset)
    {
        RequireWasmTarget();

        assert(_compiler is not null);

        if (!_compiler.IsNativeAot)
        {
            emitImageBase();
        }

        var id = emitNewInstrSC(EA_SET_FLG(EA_PTRSIZE, EA_CNS_RELOC_FLG), unchecked((nint)dataOffset));
        id.idIns(Configuration.TARGET_64BIT ? INS_i64_const_dataoffs : INS_i32_const_dataoffs);
        id.idInsFmt(insFormat.IF_WASM_DATAOFFS);
        dispIns(id);
        appendToCurIG(id);

        if (!_compiler.IsNativeAot)
        {
            emitIns(Configuration.TARGET_64BIT ? INS_i64_add : INS_i32_add);
        }
    }

    public void emitImageBase()
    {
        assert(_compiler is not null);
        assert(!_compiler.IsNativeAot);
        nint imageBase;
        unsafe
        {
            imageBase = unchecked((nint)_compiler.eeGetWasmWellKnownGlobals().imageBase);
        }
        emitIns_I(INS_global_get, EA_HANDLE_CNS_RELOC, imageBase);
    }

    public void emitIns_MemargAddress(instruction ins, emitAttr attr, nint address)
    {
        RequireWasmTarget();

        assert(emitInsFormatWasm(ins) == insFormat.IF_WASM_MEMARG);
        assert(_compiler is not null);
        assert(_compiler.opts.compReloc);
        emitIns_I(ins, EA_SET_FLG(attr, EA_CNS_RELOC_FLG), address);
    }

    public static uint emitGetAlignHintLog2(instrDesc id)
    {
        _ = id;
        // The native implementation is still a FIXME and returns zero for every memarg.
        return 0;
    }

    private static uint GetWasmCodeSize(instrDesc id)
    {
        RequireWasmTarget();

        if (id.idInsFmt() == insFormat.IF_NONE)
        {
            return 0;
        }

        var instruction = id.idIns();
        var opcode = GetInsOpcode(instruction);
        var size = HasOpcodePrefix(instruction) ? 1u + (uint)SizeOfULEB128(opcode) : 1u;

        switch (id.idInsFmt())
        {
            case insFormat.IF_WASM_DEFERRED_CALL:
            {
                size += 1 + (2 * PADDED_RELOC_SIZE);
                break;
            }

            case insFormat.IF_WASM_OPCODE:
            {
                break;
            }

            case insFormat.IF_WASM_BLOCK:
            {
                size++;
                break;
            }

            case insFormat.IF_WASM_RAW_ULEB128:
            {
                assert(!id.idIsCnsReloc());
                size = (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                break;
            }

            case insFormat.IF_WASM_CODE_SIZE:
            {
                assert(!id.idIsCnsReloc());
                size = PADDED_RELOC_SIZE;
                break;
            }

            case insFormat.IF_WASM_LOCAL_DECL:
            {
                assert(id.idIsLclVarDecl());
                size = (uint)SizeOfULEB128(emitGetLclVarDeclCount(id)) + 1;
                break;
            }

            case insFormat.IF_WASM_FUNCIDX:
            case insFormat.IF_WASM_ULEB128:
            case insFormat.IF_WASM_GLOBALIDX:
            {
                size += id.idIsCnsReloc()
                    ? PADDED_RELOC_SIZE
                    : (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                break;
            }

            case insFormat.IF_WASM_MEMADDR:
            case insFormat.IF_WASM_FUNCPTR:
            case insFormat.IF_WASM_SLEB128:
            {
                size += id.idIsCnsReloc()
                    ? PADDED_RELOC_SIZE
                    : (uint)SizeOfSLEB128(emitGetInsSC(id));
                break;
            }

            case insFormat.IF_WASM_FUNCLETPTR:
            case insFormat.IF_WASM_FUNCLETIDX:
            case insFormat.IF_WASM_FRAMEIDENTITY:
            case insFormat.IF_WASM_DATAOFFS:
            {
                size += PADDED_RELOC_SIZE;
                break;
            }

            case insFormat.IF_WASM_CALL_INDIRECT:
            {
                size += id.idIsCnsReloc()
                    ? PADDED_RELOC_SIZE
                    : (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                size += (uint)SizeOfULEB128(0);
                break;
            }

            case insFormat.IF_WASM_F32:
            {
                size += sizeof(float);
                break;
            }

            case insFormat.IF_WASM_F64:
            {
                size += sizeof(double);
                break;
            }

            case insFormat.IF_WASM_MEMARG:
            {
                var align = emitGetAlignHintLog2(id);
                assert(align < 64);
                size += (uint)SizeOfULEB128(align);
                size += id.idIsCnsReloc()
                    ? PADDED_RELOC_SIZE
                    : (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                break;
            }

            case insFormat.IF_WASM_MEMIDX_MEMIDX:
            {
                var offsetSize = id.idIsCnsReloc()
                    ? PADDED_RELOC_SIZE
                    : (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                size += 2 * offsetSize;
                break;
            }

            case insFormat.IF_WASM_TRY_TABLE:
            {
                size += 1 + (uint)SizeOfULEB128(emitGetValTypeImmImm(id));
                break;
            }

            case insFormat.IF_WASM_CATCH_DECL:
            {
                size = 1 + PADDED_RELOC_SIZE + (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                break;
            }

            case insFormat.IF_WASM_V128:
            {
                size += 16;
                break;
            }

            case insFormat.IF_WASM_LANE:
            {
                size++;
                break;
            }

            case insFormat.IF_WASM_MEMARG_LANE:
            {
                var align = emitGetAlignHintLog2(id);
                assert(align < 64);
                size += (uint)SizeOfULEB128(align);
                size += id.idIsCnsReloc()
                    ? PADDED_RELOC_SIZE
                    : (uint)SizeOfULEB128(unchecked((ulong)emitGetInsSC(id)));
                size++;
                break;
            }

            default:
            {
                FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.UnexpectedWasmInstructionDescriptorFormatArgument,
        (Configuration.DETAILED_FATAL_ERROR_MESSAGES ? id.idInsFmt() : default)
    );
                return default!;
            }
        }

        return size;
    }
}
