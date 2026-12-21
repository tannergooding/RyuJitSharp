// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RyuJitSharp;

public partial class Globals
{
    static Globals()
    {
        Configuration.EnsureSupportedHostArchitecture();
        ValidateTargetConfiguration();

        if (Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.SIMDUnimplementedYetLOONGARCH);
            return;
        }
    }

    private static void ValidateTargetConfiguration()
    {
        var targetCount =
            (Configuration.TARGET_X86 ? 1 : 0) +
            (Configuration.TARGET_AMD64 ? 1 : 0) +
            (Configuration.TARGET_ARM ? 1 : 0) +
            (Configuration.TARGET_ARM64 ? 1 : 0) +
            (Configuration.TARGET_LOONGARCH64 ? 1 : 0) +
            (Configuration.TARGET_RISCV64 ? 1 : 0) +
            (Configuration.TARGET_WASM ? 1 : 0);

        if (targetCount != 1)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.ExactlyOneTargetArchitectureMustBeSelected);
            return;
        }

        var targetIs64Bit =
            Configuration.TARGET_AMD64 ||
            Configuration.TARGET_ARM64 ||
            Configuration.TARGET_LOONGARCH64 ||
            Configuration.TARGET_RISCV64 ||
            Configuration.TARGET_WASM64;

        if (Configuration.TARGET_64BIT != targetIs64Bit)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.TargetBitnessDoesNotMatchTheSelectedArchitecture);
            return;
        }

        if (Configuration.UNIX_AMD64_ABI && !Configuration.TARGET_AMD64)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.WhenUNIXAMD64ABIIsEnabledTARGETAMD64MustBeEnabled);
            return;
        }
    }

    internal static void EnsureClrApiTimingSupported()
    {
        EnsureClrApiTimingSupported(Configuration.DEBUG, Configuration.HOST_X86, Configuration.HOST_AMD64);
    }

    internal static void EnsureClrApiTimingSupported(bool debug, bool hostX86, bool hostAmd64)
    {
        if (debug)
        {
            FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.NoPointInMeasuringDEBUGCode);
            return;
        }

        if (!hostX86 && !hostAmd64)
        {
            FatalJitException.ThrowFatalJitException(CORJIT_INTERNALERROR, FatalJitErrorCode.CycleCountersOnlyHookedUpOnX86X64);
            return;
        }
    }

    public const int REGEN_SHORTCUTS = 0;

    public const int REGEN_CALLPAT = 0;

    public static unsafe CORINFO_OBJECT_HANDLE NO_OBJECT_HANDLE => null;

    public static unsafe CORINFO_CLASS_HANDLE NO_CLASS_HANDLE => null;

    public static unsafe CORINFO_FIELD_HANDLE NO_FIELD_HANDLE => null;

    public static unsafe CORINFO_METHOD_HANDLE NO_METHOD_HANDLE => null;

    public const IL_OFFSET BAD_IL_OFFSET = -1;

    public const int BAD_VAR_NUM = -1;

    // For the following specially handled FIELD_HANDLES we need
    //   values that are negative and have the low two bits zero
    // See eeFindJitDataOffs and eeGetJitDataOffs in Compiler.hpp
    public static unsafe CORINFO_FIELD_HANDLE FLD_GLOBAL_DS => unchecked((CORINFO_FIELD_HANDLE)(-4));

    public static unsafe CORINFO_FIELD_HANDLE FLD_GLOBAL_FS => unchecked((CORINFO_FIELD_HANDLE)(-8));

    public static unsafe CORINFO_FIELD_HANDLE FLD_GLOBAL_GS => unchecked((CORINFO_FIELD_HANDLE)(-12));

    // offset of vtable pointer from obj ptr
    public const int VPTR_OFFS = 0;

    public const int CLFLG_REGVAR = 0x00008;

    public const int CLFLG_TREETRANS = 0x00100;

    public const int CLFLG_INLINING = 0x00200;

    public const int CLFLG_STRUCTPROMOTE = 0x00400;

    public const int CLFLG_MAXOPT = CLFLG_REGVAR | CLFLG_TREETRANS | CLFLG_INLINING | CLFLG_STRUCTPROMOTE;

    public const int CLFLG_MINOPT = CLFLG_TREETRANS;

    public static bool VERBOSE
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (!Configuration.DEBUG)
            {
                return false;
            }

            var compiler = JitTls.Compiler;
            return (compiler is not null) && compiler.verbose;
        }
    }

    [Conditional("DEBUG")]
    public static void DISPNODE(GenTree? tree)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                compiler.gtDispTree(tree, msg: "", topOnly: true);
            }
        }
    }

    [Conditional("DEBUG")]
    public static void DISPTREE(GenTree tree)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                compiler.gtDispTree(tree);
            }
        }
    }

    [Conditional("DEBUG")]
    public static void DISPSTMT(Statement stmt)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                compiler.gtDispStmt(stmt);
            }
        }
    }

    [Conditional("DEBUG")]
    public static void DISPRANGE(LIR.ReadOnlyRange range)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                compiler.gtDispRange(range);
            }
        }
    }

    [Conditional("DEBUG")]
    public static void DISPTREERANGE(LIR.Range range, GenTree tree)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                compiler.gtDispTreeRange(range, tree);
            }
        }
    }

    public static string dspBool(bool b) => b ? "true" : "false";

    public static nint dspOffset(nint offs)
    {
        if (Configuration.DEBUG && (offs != 0))
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);
            return compiler.dspOffset(offs);
        }
        return offs;
    }

    public static unsafe nint dspPtr(void* ptr)
    {
        if (Configuration.DEBUG && (ptr != null))
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);
            return compiler.dspPtr(ptr);
        }
        return unchecked((nint)ptr);
    }

    /// <summary>Helper for <see cref="dumpSingleInstr" /> to dump hex bytes of an IL stream, aligning up to a minimum alignment width.</summary>
    /// <param name="codeAddr">Pointer to IL byte stream to display.</param>
    /// <param name="codeSize">Number of bytes of IL byte stream to display.</param>
    /// <param name="alignSize">Pad out to this many characters, if fewer than this were written.</param>
    [Conditional("DEBUG")]
    public static unsafe void dumpILBytes(byte* codeAddr, int codeSize, int alignSize)
    {
        for (var offs = 0; offs < codeSize; offs++)
        {
            jitprintf($" {codeAddr[offs]:x2}");
        }

        var charsWritten = 3 * codeSize;

        for (var i = charsWritten; i < alignSize; i++)
        {
            jitprintf(" ");
        }
    }

    /// <summary>Display a range of IL instructions from an IL instruction stream.</summary>
    /// <param name="codeAddr">Pointer to IL byte stream to display.</param>
    /// <param name="codeSize">Number of bytes of IL byte stream to display.</param>
    [Conditional("DEBUG")]
    public static unsafe void dumpILRange(byte* codeAddr, int codeSize)
    {
        var offs = 0;

        while (offs < codeSize)
        {
            var codeBytesDumped = dumpSingleInstr(codeAddr, codeSize, offs, $"IL_{offs:x4} ");
            offs += codeBytesDumped;
        }
    }

    /// <summary>Display a single IL instruction.</summary>
    /// <param name="codeAddr">Base pointer to a stream of IL instructions.</param>
    /// <param name="codeSize">Size of the IL instruction stream, in bytes.</param>
    /// <param name="offs">Offset from codeAddr of the IL instruction to display.</param>
    /// <param name="prefix">Optional string to prefix the IL instruction with</param>
    /// <returns>Size of the displayed IL instruction in the instruction stream, in bytes. (Add this to 'offs' to get to the next instruction.)</returns>
    public static unsafe int dumpSingleInstr(byte* codeAddr, int codeSize, IL_OFFSET offs, string prefix = "")
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ILInstructionDumpingIsOnlyAvailableInDebugBuilds);
        }
        assert((offs >= 0) && (offs <= codeSize));

        // assume 3 characters * (1 byte opcode + 4 bytes data + 1 prefix byte) for most things
        const int ALIGN_WIDTH = 3 * 6;

        var opcodePtr = codeAddr + offs;
        var startOpcodePtr = opcodePtr;
        var codeEnd = codeAddr + codeSize;

        if (prefix.Length != 0)
        {
            jitprintf(prefix);
        }

        if (!HasBytes(opcodePtr, codeEnd, 1, sizeof(byte)))
        {
            jitprintf("(truncated)\n");
            return codeSize - offs;
        }

        OPCODE opcode = (OPCODE)(opcodePtr[0]);
        opcodePtr += sizeof(byte);

        if (opcode == CEE_PREFIX1)
        {
            if (!HasBytes(opcodePtr, codeEnd, 1, sizeof(byte)))
            {
                jitprintf("(truncated)\n");
                return codeSize - offs;
            }

            opcode = (OPCODE)(opcodePtr[0] + 0x0100);
            opcodePtr += sizeof(byte);
        }

        if (opcode >= CEE_COUNT)
        {
            jitprintf($"\nIllegal opcode: {(ushort)(opcode):X2}\n");
            return (IL_OFFSET)(opcodePtr - startOpcodePtr);
        }

        // Get the size of additional parameters

        var sz = opcode.Size;
        var argKind = opcode.ArgKind;
        var name = opcode.Name;
        var baseOffs = (IL_OFFSET)(opcodePtr - codeAddr) + sz;
        var operand = "";

        if (!HasBytes(opcodePtr, codeEnd, sz, sizeof(byte)))
        {
            jitprintf("(truncated)\n");
            return codeSize - offs;
        }

        switch (argKind)
        {
            case InlineNone:
            {
                break;
            }

            case ShortInlineVar:
            {
                var iOp = opcodePtr[0];
                operand = $" 0x{iOp:X}";
                break;
            }

            case ShortInlineI:
            {
                long iOp = unchecked((sbyte)(opcodePtr[0]));
                operand = $" 0x{iOp:X}";
                break;
            }

            case InlineVar:
            {
                var iOp = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(opcodePtr, 2));
                operand = $" 0x{iOp:X}";
                break;
            }

            case InlineTok:
            case InlineMethod:
            case InlineField:
            case InlineType:
            case InlineString:
            case InlineSig:
            case InlineI:
            {
                long iOp = BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(opcodePtr, 4));
                operand = $" 0x{iOp:X}";
                break;
            }

            case InlineI8:
            {
                var iOp = BinaryPrimitives.ReadInt64LittleEndian(new ReadOnlySpan<byte>(opcodePtr, 8));
                operand = $" 0x{iOp:X}";
                break;
            }

            case ShortInlineR:
            {
                double dOp = BinaryPrimitives.ReadSingleLittleEndian(new ReadOnlySpan<byte>(opcodePtr, 4));
                operand = $" {formatFloat(dOp, "F6")}";
                break;
            }

            case InlineR:
            {
                var dOp = BinaryPrimitives.ReadDoubleLittleEndian(new ReadOnlySpan<byte>(opcodePtr, 8));
                operand = $" {formatFloat(dOp, "F6")}";
                break;
            }

            case ShortInlineBrTarget:
            {
                var jOp = unchecked((sbyte)(opcodePtr[0]));
                operand = FormattableString.Invariant($" {jOp} (IL_{baseOffs + jOp:x4})");
                break;
            }

            case InlineBrTarget:
            {
                var jOp = BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(opcodePtr, 4));
                operand = FormattableString.Invariant($" {jOp} (IL_{baseOffs + jOp:x4})");
                break;
            }

            case InlineSwitch:
            {
                if (!HasBytes(opcodePtr, codeEnd, 1, sizeof(uint)))
                {
                    jitprintf("(truncated)\n");
                    return codeSize - offs;
                }

                // Jump over the table
                var cOp = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(opcodePtr, 4));
                opcodePtr += sizeof(uint);
                if (!HasBytes(opcodePtr, codeEnd, cOp, sizeof(uint)))
                {
                    jitprintf("(truncated)\n");
                    return codeSize - offs;
                }
                opcodePtr += checked((int)cOp * sizeof(uint));
                break;
            }

            case InlinePhi:
            {
                if (!HasBytes(opcodePtr, codeEnd, 1, sizeof(byte)))
                {
                    jitprintf("(truncated)\n");
                    return codeSize - offs;
                }

                // Jump over the table
                var cOp = opcodePtr[0];
                opcodePtr += sizeof(byte);
                if (!HasBytes(opcodePtr, codeEnd, cOp, sizeof(ushort)))
                {
                    jitprintf("(truncated)\n");
                    return codeSize - offs;
                }
                opcodePtr += cOp * sizeof(ushort);
                break;
            }

            default:
            {
                NO_WAY("Bad argKind");
                break;
            }
        }

        var totalSize = (IL_OFFSET)(opcodePtr - startOpcodePtr) + sz;
        dumpILBytes(startOpcodePtr, totalSize, ALIGN_WIDTH);
        jitprintf($" {name,-12}{operand}");

        opcodePtr += sz;

        jitprintf("\n");
        return (IL_OFFSET)(opcodePtr - startOpcodePtr);
    }

    private static unsafe bool HasBytes(byte* opcodePtr, byte* codeEnd, long count, long size)
        => (count >= 0) && (count <= (codeEnd - opcodePtr) / size);

    internal static string formatFloat(double value, string format)
    {
        // Preserve CRT spellings independently of the finite-number precision.
        if (double.IsFinite(value))
        {
            return value.ToString(format, CultureInfo.InvariantCulture);
        }

        var sign = double.IsNegative(value) ? "-" : "";

        if (double.IsInfinity(value))
        {
            return sign + "inf";
        }

        if (Configuration.HOST_WINDOWS)
        {
            var bits = BitConverter.DoubleToUInt64Bits(value);

            if (bits == 0xFFF8000000000000)
            {
                return "-nan(ind)";
            }

            if ((bits & 0x0008000000000000) == 0)
            {
                return sign + "nan(snan)";
            }
        }

        return sign + "nan";
    }

    internal static string formatFloatWithTrailingZeros(double value, int precision)
    {
        var text = formatFloat(value, "g" + precision.ToString(CultureInfo.InvariantCulture));

        if (!double.IsFinite(value))
        {
            return text;
        }

        // C's %#.*g retains the decimal point and all significant trailing zeroes.
        var exponent = text.IndexOf('e', StringComparison.Ordinal);
        var end = exponent < 0 ? text.Length : exponent;
        var digits = 0;
        var hasPoint = false;

        for (var i = 0; i < end; i++)
        {
            var c = text[i];
            hasPoint |= c == '.';

            if (char.IsAsciiDigit(c) && ((c != '0') || (digits != 0)))
            {
                digits++;
            }
        }

        digits = Math.Max(digits, 1);
        var padding = (hasPoint ? "" : ".") + new string('0', precision - digits);

        return text.Insert(end, padding);
    }

    [Conditional("DEBUG")]
    public static void LABELEDDISPTREERANGE(string label, LIR.Range range, GenTree tree)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                logf($"{label}:\n");
                compiler.gtDispTreeRange(range, tree);
                logf("\n");
            }
        }
    }

    [Conditional("DEBUG")]
    public static void DISPBLOCK(BasicBlock block)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                compiler.fgTableDispBasicBlock(block);
            }
        }
    }

    [Conditional("DEBUG")]
    public static void JITDUMP(string message)
    {
        if (Configuration.DEBUG)
        {
            var compiler = JitTls.Compiler;
            assert(compiler is not null);

            if (compiler.verbose)
            {
                logf(message);
            }
        }
    }

    /// <summary>find class profile data for an IL offset, and return the most likely classes</summary>
    /// <param name="likelyClasses">array of likely classes sorted by likelihood (descending). It must be at least of 'maxLikelyClasses' (next argument) length. The array consists of pairs "clsHandle - likelihood" ordered by likelihood (descending) where likelihood can be any value in [0..100] range. clsHandle is never null for [0..&lt;return value of this function&gt;) range, Items in [&lt;return value of this function&gt;..maxLikelyClasses) are zeroed if the number of classes seen is less than maxLikelyClasses provided.</param>
    /// <param name="schema">profile schema</param>
    /// <param name="pInstrumentationData">associated data</param>
    /// <param name="ilOffset">il offset of the callvirt</param>
    /// <returns>Number of likely class records written to <paramref name="likelyClasses" />.</returns>
    /// <remarks>
    ///   <para>A "monomorphic" call site will return likelihood 100 and number of entries = 1.</para>
    ///   <para>Returned likelihoods reflect the observed proportions and are not guaranteed to sum to 100.</para>
    ///   <para>This is used by the devirtualization logic below, and by crossgen2 when producing the R2R image (to reduce the sizecost of carrying the type histogram)</para>
    ///   <para>This code can runs without a jit instance present, so JITDUMP and related cannot be used.</para>
    /// </remarks>
    public static unsafe int getLikelyClasses(Span<LikelyClassMethodRecord> likelyClasses, ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema> schema, byte* pInstrumentationData, IL_OFFSET ilOffset)
    {
        return getLikelyClassesOrMethods(likelyClasses, schema, pInstrumentationData, ilOffset, types: true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)], EntryPoint = nameof(getLikelyClasses))]
    public static unsafe int getLikelyClasses(LikelyClassMethodRecord* pLikelyClasses, int maxLikelyClasses, ICorJitInfo.PgoInstrumentationSchema* schema, int countSchemaItems, byte* pInstrumentationData, int ilOffset)
    {
        return getLikelyClasses(new Span<LikelyClassMethodRecord>(pLikelyClasses, maxLikelyClasses), new ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema>(schema, countSchemaItems), pInstrumentationData, ilOffset);
    }

    private readonly struct LikelyClassMethodHistogramEntryLess : INativeLess<LikelyClassMethodHistogramEntry>
    {
        public bool Less(LikelyClassMethodHistogramEntry first, LikelyClassMethodHistogramEntry second)
        {
            return first._count > second._count;
        }
    }

    /// <summary>Find class/method profile data for an IL offset, and return the most likely classes/methods.</summary>
    /// <param name="likelyEntries"></param>
    /// <param name="schemas"></param>
    /// <param name="pInstrumentationData"></param>
    /// <param name="ilOffset"></param>
    /// <param name="types"></param>
    /// <returns></returns>
    /// <remarks>
    ///   <para>This is a common entrypoint for getLikelyClasses and getLikelyMethods.</para>
    ///   <para>See documentation for those for more information.</para>
    /// </remarks>
    public static unsafe int getLikelyClassesOrMethods(Span<LikelyClassMethodRecord> likelyEntries, ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema> schemas, byte* pInstrumentationData, IL_OFFSET ilOffset, bool types)
    {
        if (likelyEntries.Length is 0)
        {
            return 0;
        }

        var histogramKind = types ? ICorJitInfo.PgoInstrumentationKind.HandleHistogramTypes : ICorJitInfo.PgoInstrumentationKind.HandleHistogramMethods;
        var compressedKind = types ? ICorJitInfo.PgoInstrumentationKind.GetLikelyClass : ICorJitInfo.PgoInstrumentationKind.GetLikelyMethod;

        likelyEntries.Clear();

        if (schemas.Length is 0)
        {
            return 0;
        }

        for (var i = 0; i < schemas.Length; i++)
        {
            ref readonly var schema = ref schemas[i];

            if (schema.ILOffset != ilOffset)
            {
                continue;
            }

            if ((schema.InstrumentationKind == compressedKind) && (schema.Count is 1))
            {
                var result = ((nint*)(pInstrumentationData + schema.Offset))[0];

                if (ICorJitInfo.IsUnknownHandle(result))
                {
                    return 0;
                }

                // we don't expect zero in GetLikelyClass/GetLikelyMethod
                assert(result is not 0);

                ref var likelyEntry = ref likelyEntries[0];

                likelyEntry.likelihood = (schema.Other & 0xFF);
                likelyEntry.handle = result;

                return 1;
            }

            var isHistogramCount = (schema.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.HandleHistogramIntCount or ICorJitInfo.PgoInstrumentationKind.HandleHistogramLongCount);

            if (isHistogramCount && (schema.Count is 1) && ((i + 1) < schemas.Length))
            {
                ref readonly var nextSchema = ref schemas[i + 1];

                if (nextSchema.InstrumentationKind == histogramKind)
                {
                    // Form a histogram
                    var histogramEntries = new Span<nint>(((nint*)(pInstrumentationData + nextSchema.Offset)), nextSchema.Count);
                    var h = new LikelyClassMethodHistogram(histogramEntries);

                    // Use histogram count as number of classes estimate
                    // Report back what we've learned
                    // (perhaps, use count to augment likelihood?)

                    switch (h.countHistogramElements)
                    {
                        case 0:
                        {
                            return 0;
                        }

                        case 1:
                        {
                            var hist0 = h.HistogramEntryAt(0);

                            if (ICorJitInfo.IsUnknownHandle(hist0._handle))
                            {
                                // Fast path for monomorphic cases
                                return 0;
                            }

                            ref var likelyEntry = ref likelyEntries[0];

                            likelyEntry.likelihood = 100;
                            likelyEntry.handle = hist0._handle;

                            return 1;
                        }

                        case 2:
                        {
                            // Fast path for two classes
                            var hist0 = h.HistogramEntryAt(0);
                            var hist1 = h.HistogramEntryAt(1);

                            if ((hist0._count >= hist1._count) && !ICorJitInfo.IsUnknownHandle(hist0._handle))
                            {
                                ref var likelyEntry = ref likelyEntries[0];

                                likelyEntry.likelihood = (100 * hist0._count) / h._totalCount;
                                likelyEntry.handle = hist0._handle;

                                if ((likelyEntries.Length > 1) && !ICorJitInfo.IsUnknownHandle(hist1._handle))
                                {
                                    likelyEntry = ref likelyEntries[1];

                                    likelyEntry.likelihood = (100 * hist1._count) / h._totalCount;
                                    likelyEntry.handle = hist1._handle;

                                    return 2;
                                }
                                return 1;
                            }

                            if (!ICorJitInfo.IsUnknownHandle(hist1._handle))
                            {
                                ref var likelyEntry = ref likelyEntries[0];

                                likelyEntry.likelihood = (100 * hist1._count) / h._totalCount;
                                likelyEntry.handle = hist1._handle;

                                if ((likelyEntries.Length > 1) && !ICorJitInfo.IsUnknownHandle(hist0._handle))
                                {
                                    likelyEntry = ref likelyEntries[1];

                                    likelyEntry.likelihood = (100 * hist0._count) / h._totalCount;
                                    likelyEntry.handle = hist0._handle;

                                    return 2;
                                }
                                return 1;
                            }
                            return 0;
                        }

                        default:
                        {
                            Unsafe.SkipInit(out InlineArrayHistogramMaxSizeCount<LikelyClassMethodHistogramEntry> inlineSortedEntries);
                            var sortedEntries = (Span<LikelyClassMethodHistogramEntry>)(inlineSortedEntries);

                            // Since this method can be invoked without a jit instance we can't use any existing allocators
                            var knownHandles = 0;
                            var containsUnknownHandles = false;

                            for (var m = 0; m < h.countHistogramElements; m++)
                            {
                                var hist = h.HistogramEntryAt(m);

                                if (!ICorJitInfo.IsUnknownHandle(hist._handle))
                                {
                                    sortedEntries[knownHandles++] = hist;
                                }
                                else
                                {
                                    containsUnknownHandles = true;
                                }
                            }

                            if (knownHandles == 0)
                            {
                                // We don't have known handles
                                return 0;
                            }

                            // sort by m_count (descending)
                            SortNative(sortedEntries[0..knownHandles], new LikelyClassMethodHistogramEntryLess());

                            var numberOfClasses = int.Min(knownHandles, likelyEntries.Length);
                            var totalLikelihood = 0;

                            for (var hIdx = 0; hIdx < numberOfClasses; hIdx++)
                            {
                                var hc = sortedEntries[hIdx];
                                ref var likelyEntry = ref likelyEntries[hIdx];

                                likelyEntry.handle = hc._handle;
                                likelyEntry.likelihood = (hc._count * 100) / h._totalCount;

                                totalLikelihood += likelyEntry.likelihood;
                            }

                            assert(totalLikelihood <= 100);

                            // Distribute the rounding error only if the returned entries represent the entire histogram.
                            if ((numberOfClasses == knownHandles) && !containsUnknownHandles)
                            {
                                assert(numberOfClasses > 0);
                                assert(totalLikelihood > 0);

                                ref var likelyEntry = ref likelyEntries[0];
                                likelyEntry.likelihood += 100 - totalLikelihood;

                                assert(likelyEntry.likelihood <= 100);
                            }

                            return numberOfClasses;
                        }
                    }
                }
            }
        }

        // Failed to find histogram data for this method
        return 0;
    }

    /// <summary>find method profile data for an IL offset, and return the most likely methods</summary>
    /// <param name="likelyMethods"></param>
    /// <param name="schemas"></param>
    /// <param name="pInstrumentationData"></param>
    /// <param name="ilOffset"></param>
    /// <returns></returns>
    /// <remarks>See documentation on getLikelyClasses above.</remarks>
    public static unsafe int getLikelyMethods(Span<LikelyClassMethodRecord> likelyMethods, ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema> schemas, byte* pInstrumentationData, IL_OFFSET ilOffset)
    {
        return getLikelyClassesOrMethods(likelyMethods, schemas, pInstrumentationData, ilOffset, types: false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)], EntryPoint = nameof(getLikelyMethods))]
    public static unsafe int getLikelyMethods(LikelyClassMethodRecord* pLikelyMethods, int maxLikelyMethods, ICorJitInfo.PgoInstrumentationSchema* schema, int countSchemaItems, byte* pInstrumentationData, int ilOffset)
    {
        return getLikelyMethods(new Span<LikelyClassMethodRecord>(pLikelyMethods, maxLikelyMethods), new ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema>(schema, countSchemaItems), pInstrumentationData, ilOffset);
    }

    /// <summary>find a value profile data for an IL offset</summary>
    /// <param name="likelyValues">array of likely values sorted by likelihood (descending). It must be at least of 'maxLikelyValues' (next argument) length. The array consists of pairs "value - likelihood" ordered by likelihood (descending) where likelihood can be any value in [0..100] range.</param>
    /// <param name="schemas">profile schema</param>
    /// <param name="pInstrumentationData">associated data</param>
    /// <param name="ilOffset">il offset of the node of interest</param>
    /// <returns>Number of likely value records written to <paramref name="likelyValues" />.</returns>
    /// <remarks>Returned likelihoods reflect the observed proportions and are not guaranteed to sum to 100.</remarks>
    public static unsafe int getLikelyValues(Span<LikelyValueRecord> likelyValues, ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema> schemas, byte* pInstrumentationData, int ilOffset)
    {
        if (likelyValues.Length == 0)
        {
            return 0;
        }

        likelyValues.Clear();

        if (schemas.IsEmpty)
        {
            return 0;
        }

        for (var i = 0; i < schemas.Length; i++)
        {
            ref readonly var schema = ref schemas[i];

            if (schema.ILOffset != ilOffset)
            {
                continue;
            }

            // We currently re-use existing infrastructure for type handles for simplicity.
            //
            var isHistogramCount =
                (schema.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.ValueHistogramIntCount) ||
                (schema.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.ValueHistogramLongCount);

            if (isHistogramCount && (schema.Count == 1) && ((i + 1) < schemas.Length))
            {
                ref readonly var nextSchema = ref schemas[i + 1];

                if (nextSchema.InstrumentationKind is ICorJitInfo.PgoInstrumentationKind.ValueHistogram)
                {
                    var h = new LikelyClassMethodHistogram(
                        new Span<int>((int*)(pInstrumentationData + nextSchema.Offset), nextSchema.Count));

                    Unsafe.SkipInit(out InlineArrayHistogramMaxSizeCount<LikelyClassMethodHistogramEntry> inlineSortedEntries);
                    var sortedEntries = (Span<LikelyClassMethodHistogramEntry>)(inlineSortedEntries);

                    if (h.countHistogramElements is 0)
                    {
                        return 0;
                    }

                    for (var hi = 0; hi < h.countHistogramElements; hi++)
                    {
                        var hist = h.HistogramEntryAt(hi);
                        sortedEntries[hi] = hist;
                    }

                    // sort by m_count (descending)
                    SortNative(sortedEntries[..h.countHistogramElements], new LikelyClassMethodHistogramEntryLess());

                    var numberOfLikelyConst = int.Min(h.countHistogramElements, likelyValues.Length);
                    var totalLikelihood = 0;

                    for (var hIdx = 0; hIdx < numberOfLikelyConst; hIdx++)
                    {
                        var hc = sortedEntries[hIdx];

                        ref var likelyValue = ref likelyValues[hIdx];

                        likelyValue.value = hc._handle;
                        likelyValue.likelihood = (hc._count * 100) / h._totalCount;

                        totalLikelihood += likelyValue.likelihood;
                    }

                    assert(totalLikelihood <= 100);

                    // Distribute the rounding error only if the returned entries represent the entire histogram.
                    if (numberOfLikelyConst == h.countHistogramElements)
                    {
                        assert(numberOfLikelyConst > 0);
                        assert(totalLikelihood > 0);

                        likelyValues[0].likelihood += 100 - totalLikelihood;
                        assert(likelyValues[0].likelihood <= 100);
                    }

                    return numberOfLikelyConst;
                }
            }
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)], EntryPoint = nameof(getLikelyValues))]
    public static unsafe int getLikelyValues(LikelyValueRecord* pLikelyValues, int maxLikelyValues, ICorJitInfo.PgoInstrumentationSchema* schema, int countSchemaItems, byte* pInstrumentationData, int ilOffset)
    {
        if (schema is null)
        {
            return 0;
        }

        return getLikelyValues(new Span<LikelyValueRecord>(pLikelyValues, maxLikelyValues), new ReadOnlySpan<ICorJitInfo.PgoInstrumentationSchema>(schema, countSchemaItems), pInstrumentationData, ilOffset);
    }

    public static int roundUp(int size, int mult)
    {
        assert(int.IsPow2(mult));
        return (size + (mult - 1)) & ~(mult - 1);
    }

    public static uint roundUp(uint size, uint mult)
    {
        assert(uint.IsPow2(mult));
        return unchecked(size + (mult - 1)) & ~(mult - 1);
    }
}
