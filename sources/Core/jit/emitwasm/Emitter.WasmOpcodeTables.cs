// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using static RyuJitSharp.Emitter.insFormat;
using static RyuJitSharp.Globals;
using static RyuJitSharp.emitAttr;

namespace RyuJitSharp;

public partial class Emitter
{
    private static void RequireWasmTarget()
    {
        if (!Configuration.TARGET_WASM)
        {
            FatalJitException.ThrowFatalJitException(
        CORJIT_SKIPPED,
        FatalJitErrorCode.WebAssemblyEmitterOperationsRequireWebAssembly
    );
            return;
        }
    }

    public void emitInsWasm(instruction ins)
    {
        RequireWasmTarget();

        var isI32AddSub = ins is INS_i32_add or INS_i32_sub;
        var isI64AddSub = ins is INS_i64_add or INS_i64_sub;
        if ((isI32AddSub || isI64AddSub) && (_compiler is not null) &&
            _compiler.opts.OptimizationEnabled && emitCanPeepholeLastIns())
        {
            var lastIns = emitLastIns;
            var expectedConst = isI32AddSub ? INS_i32_const : INS_i64_const;
            if ((lastIns is not null) && (lastIns.idIns() == expectedConst) && !lastIns.idIsCnsReloc())
            {
                var immediate = emitGetInsSC(lastIns);
                if ((immediate > 0) &&
                    (SizeOfSLEB128(unchecked(-(long)immediate)) < SizeOfSLEB128(unchecked((long)immediate))))
                {
                    var oldSize = lastIns.idCodeSize();
                    JITDUMP(
                        $"\n -- rewriting '{(ins is INS_i32_add or INS_i64_add ? "add" : "sub")} {immediate}' as " +
                        $"'{(ins is INS_i32_add or INS_i64_add ? "sub" : "add")} {-immediate}'.\n");

                    if (lastIns.idIsLargeCns())
                    {
                        ((instrDescCns)lastIns).idcCnsVal = -immediate;
                    }
                    else
                    {
                        lastIns.idSmallCns(-immediate);
                    }

                    var newSize = lastIns.idCodeSize();
                    assert(oldSize >= newSize);
                    var savedSize = oldSize - newSize;
                    var lastInsGroup = emitLastInsIG;
                    assert(lastInsGroup is not null);
                    if (lastInsGroup == emitCurIG)
                    {
                        emitCurIGsize = unchecked(emitCurIGsize - (int)savedSize);
                    }
                    else
                    {
                        lastInsGroup.igSize = unchecked((ushort)(lastInsGroup.igSize - savedSize));
                    }

                    lastInsGroup.igFlags |= InsGroupFlags.UpdatedInstructionSize;

                    ins = ins switch
                    {
                        INS_i32_add => INS_i32_sub,
                        INS_i32_sub => INS_i32_add,
                        INS_i64_add => INS_i64_sub,
                        _ => INS_i64_add,
                    };
                }
            }
        }

        var id = emitNewInstrSmall(EA_8BYTE);
        id.idIns(ins);
        id.idInsFmt(emitInsFormatWasm(ins));

        dispIns(id);
        appendToCurIG(id);
    }

    internal static insFormat emitInsFormatWasm(instruction ins)
    {
        RequireWasmTarget();

        assert((uint)InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins) < (uint)s_wasmInstructionFormats.Length);
        assert(s_wasmInstructionFormats[InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins)] != IF_NONE);
        return s_wasmInstructionFormats[InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins)];
    }

    internal static uint GetInsOpcode(instruction ins)
    {
        RequireWasmTarget();
        assert((uint)InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins) < (uint)s_wasmOpcodes.Length);
        return s_wasmOpcodes[InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins)];
    }

    internal static byte GetOpcodePrefix(instruction ins)
    {
        RequireWasmTarget();
        assert((uint)InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins) < (uint)s_wasmOpcodePrefixes.Length);
        return s_wasmOpcodePrefixes[InstructionOrdinalMaps.GetNativeInstructionOrdinal(ins)];
    }

    private static bool HasOpcodePrefix(instruction ins)
    {
        return GetOpcodePrefix(ins) != 0;
    }
}
