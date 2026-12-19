// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RyuJitSharp;

internal static class Program
{
    private static readonly Dictionary<string, Dictionary<string, string>> s_instructionFormatIdentifiers = [];
    private static bool s_mulLongArm64NotHir;

    private static readonly HashSet<string> s_universalRegisterMaskAliasesToOmit = [
        "EDX", "ESP", "RSI", "RDI", "RBX", "RCX",
        "A0", "A1", "A2", "A3", "A4", "A5", "A6", "A7",
        "FA0", "FA1", "FA2", "FA3", "FA4", "FA5", "FA6", "FA7",
        "F0", "F1", "F2", "F3", "F4", "F5", "F6", "F7",
        "F8", "F9", "F10", "F11", "F12", "F13", "F14", "F15",
        "F18", "F19", "F20", "F21", "F22", "F23", "F24", "F25",
        "F26", "F27", "F28", "F29", "F30", "F31",
        "FS0", "FS1", "FS2", "FS3", "FS4", "FS5", "FS6", "FS7",
        "FS8", "FS9", "FS10", "FS11",
        "FT0", "FT1", "FT2", "FT3", "FT4", "FT5", "FT6", "FT7",
        "FT8", "FT9", "FT10", "FT11",
        "P0", "P1", "P2", "P3", "P4", "P5", "P6", "P7",
        "P8", "P9", "P10", "P11", "P12", "P13", "P14", "P15",
        "K0", "K1", "K2", "K3", "K4", "K5", "K6", "K7",
        "V0", "V1", "V2", "V3", "V4", "V5", "V6", "V7",
        "V8", "V9", "V10", "V11", "V12", "V13", "V14", "V15",
        "V16", "V17", "V18", "V19", "V20", "V21", "V22", "V23",
        "V24", "V25", "V26", "V27", "V28", "V29", "V30", "V31",
        "PR", "ZR", "FFR",
        "R16", "R17", "R18", "R19", "R20", "R21", "R22", "R23",
        "R24", "R25", "R26", "R27", "R28", "R29", "R30", "R31",
        "S0", "S1", "S2", "S3", "S4", "S5", "S6", "S7",
        "S8", "S9", "S10", "S11",
        "T2", "T3", "T4", "T5", "T6", "T7", "T8",
        "X0", "TP", "GP", "ZERO", "STK", "SP",
    ];

    private static readonly (string Target, string Identity, string InputFile)[] s_registerTargetHeaders = [
        ("X86", "X86", @"Inputs\registerx86.h"),
        ("AMD64", "X64", @"Inputs\registeramd64.h"),
        ("ARM", "ARM32", @"Inputs\registerarm.h"),
        ("ARM64", "ARM64", @"Inputs\registerarm64.h"),
        ("LOONGARCH64", "LOONGARCH64", @"Inputs\registerloongarch64.h"),
        ("RISCV64", "RISCV64", @"Inputs\registerriscv64.h"),
        ("WASM", "WASM", @"Inputs\registerwasm.h"),
    ];

    public static void Main()
    {
        var executableDirectory = AppContext.BaseDirectory;
        if (!Directory.Exists(Path.Combine(executableDirectory, "Inputs")))
        {
            ThrowInvalidOperationException(
                "GenerateTables requires its Inputs directory beside the executable.");
        }

        // The generator deletes Outputs before writing it, so anchor relative I/O beside the executable.
        Directory.SetCurrentDirectory(executableDirectory);
        ValidateUniversalVarTypeEntries();

        var outputDirectory = Path.Combine(executableDirectory, "Outputs");
        if (Directory.Exists(outputDirectory))
        {
            Directory.Delete(outputDirectory, recursive: true);
        }

        GenerateApiICorJitInfoNames();
        GenerateApiICorJitInfoNamesExtensions();
        GenerateWrapICorJitInfo();

        GenerateCodeSeqSM();
        GenerateCompiler();
        GenerateEmitJumpKind();

        GenerateGenTree();
        GenerateGenTreeGlobals();
        GenerateGenTreeOps();
        GenerateGenTreeOpsExtensions();

        GenerateHandleKindIndex();
        ProcessInstructionSetDesc();
        GenerateHWIntrinsicInfo();
        GenerateTernaryLogicInfo();

        GenerateInlineObservation();
        GenerateInlineObservationExtensions();
        GenerateInstruction();
        GenerateInstructionFormats();
        GenerateInstructionOpcodes();
        GenerateLoongArchInstructionOpcodes();
        GenerateWasmInstructionOpcodes();

        GenerateJitConfigValues();
        GenerateJitMetadata();
        GenerateJitMetrics();

        GenerateLogGlobals();

        GenerateNamedIntrinsic();

        GenerateOpcode();
        GenerateOpcodeExtensions();

        GeneratePhases();
        GeneratePhasesExtensions();

        GenerateRegMask();
        GenerateRegNumber();
        GenerateRegNumberExtensions();

        GenerateSmOpcode();
        GenerateSmOpcodeExtensions();

        GenerateTargetGlobals();

        GenerateVarTypes();
        GenerateVarTypesExtensions();

        GenerateVNFunc();
        GenerateVNFuncExtensions();
    }

    private static void ValidateUniversalVarTypeEntries()
    {
        var requiredTypes = new HashSet<string>(StringComparer.Ordinal) {
            "SIMD8",
            "SIMD12",
            "SIMD16",
            "SIMD32",
            "SIMD64",
            "SIMD_ARM64",
            "MASK",
        };
        var conditionalDepth = 0;

        foreach (var sourceLine in File.ReadLines(@"Inputs\typelist.h"))
        {
            var line = sourceLine.AsSpan().Trim();
            if (line.StartsWith("DEF_TP(", StringComparison.Ordinal))
            {
                var nameEnd = line.IndexOf(',');
                if (nameEnd is -1)
                {
                    ThrowInvalidDataException($"Invalid variable type entry: '{sourceLine}'");
                }

                var name = line["DEF_TP(".Length..nameEnd].Trim().ToString();
                if (requiredTypes.Contains(name))
                {
                    if (conditionalDepth != 0)
                    {
                        ThrowInvalidDataException(
                            $"Universal SIMD type '{name}' must not be guarded by a target or feature condition.");
                    }

                    _ = requiredTypes.Remove(name);
                }
            }
            else if (line.StartsWith("#if", StringComparison.Ordinal))
            {
                conditionalDepth++;
            }
            else if (line.StartsWith("#endif", StringComparison.Ordinal))
            {
                conditionalDepth--;
            }
        }

        if (requiredTypes.Count != 0)
        {
            ThrowInvalidDataException(
                $"The universal variable type list is missing: {string.Join(", ", requiredTypes)}.");
        }
    }

    private static void GenerateApiICorJitInfoNames()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\ICorJitInfo_names_generated.h", "DEF_CLR_API(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 1)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    API_{name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\compiler");

        File.WriteAllText(@"Outputs\jit\compiler\API_ICorJitInfo_Names.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.API_ICorJitInfo_Names;

namespace RyuJitSharp;

public enum API_ICorJitInfo_Names
{
{{builder}}    API_COUNT,
}
""");
    }

    private static void GenerateApiICorJitInfoNamesExtensions()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\ICorJitInfo_names_generated.h", "DEF_CLR_API(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 1)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        \"{name}\",");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\compiler");

        File.WriteAllText(@"Outputs\jit\compiler\API_ICorJitInfo_NamesExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class API_ICorJitInfo_NamesExtensions
{
    private static readonly string[] s_name = [
{{builder}}    ];
}
""");
    }

    private static void GenerateWrapICorJitInfo()
    {
        // Use the managed ABI declarations for signatures and the native API list
        // for slot order. The generated proxy uses the existing EE vtable layout.
        var signatures = new Dictionary<string, string>(StringComparer.Ordinal);
        var vtablePaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var thunks = new StringBuilder();
        var vtableAssignments = new StringBuilder();
        var apiCount = 0;

        AddVtablePaths(@"Core\inc\corjit\ICorJitInfo.cs", "vtable->");
        AddVtablePaths(@"Core\inc\corinfo\ICorDynamicInfo.cs", "vtable->Base.");
        AddVtablePaths(@"Core\inc\corinfo\ICorStaticInfo.cs", "vtable->Base.Base.");

        void AddVtablePaths(string path, string prefix)
        {
            var inVtable = false;

            foreach (var line in File.ReadLines(path))
            {
                if (line.Contains("public struct Vtbl<TSelf>", StringComparison.Ordinal))
                {
                    inVtable = true;
                    continue;
                }

                if (inVtable && line.Trim() is "}")
                {
                    inVtable = false;
                    continue;
                }

                if (!inVtable)
                {
                    continue;
                }

                var match = Regex.Match(line, @"^\s*public delegate\* unmanaged\[MemberFunction\]<.*>\s+(?<name>\w+);");
                if (match.Success)
                {
                    var name = match.Groups["name"].Value;
                    vtablePaths.Add(name, $"{prefix}{name}");
                }
            }
        }

        foreach (var line in File.ReadLines(@"Core\inc\corjit\ICorJitInfo.cs"))
        {
            var match = Regex.Match(line, @"^    public (?!static)(?<signature>.+? (?<name>\w+)\(.*\)) => ");

            if (match.Success)
            {
                signatures.Add(match.Groups["name"].Value, match.Groups["signature"].Value);
            }
        }

        var builder = ProcessMacroBasedFile(@"Inputs\ICorJitInfo_names_generated.h", "DEF_CLR_API(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 1)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].Trim();

            if (!signatures.Remove(name, out var signature))
            {
                ThrowInvalidDataException($"Missing or duplicate ICorJitInfo signature or vtable slot: '{name}'");
            }

            if (!vtablePaths.TryGetValue(name, out var vtablePath))
            {
                ThrowInvalidDataException($"Missing or duplicate ICorJitInfo signature or vtable slot: '{name}'");
            }

            var openParen = signature.IndexOf('(', StringComparison.Ordinal);
            var parameters = signature.AsSpan(openParen + 1, signature.Length - openParen - 2);
            var arguments = new List<string>();
            var parameterDeclarations = new List<string>();
            var parameterTypes = new List<string>();

            foreach (var parameter in parameters.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var declaration = parameter.Split('=')[0].Trim();
                var nameIndex = declaration.LastIndexOf(' ', StringComparison.Ordinal);
                var parameterType = declaration[..nameIndex].Trim();
                var parameterName = declaration[(nameIndex + 1)..];
                arguments.Add(parameterName);
                parameterDeclarations.Add($"{parameterType} {parameterName}");
                parameterTypes.Add(parameterType);
            }

            var returnType = signature[..(openParen - name.Length - 1)];
            var unmanagedReturnType = returnType == "bool" ? "byte" : returnType;
            var call = $"wrapHnd->{name}({string.Join(", ", arguments)})";
            var thunkParameterDeclarations = parameterDeclarations.ToArray();
            var thunkArguments = arguments.ToArray();
            var thunkParameterTypes = parameterTypes.ToArray();
            var hasBooleanParameter = false;

            // UnmanagedCallersOnly requires blittable parameters; native bool is one byte.
            for (var i = 0; i < parameterTypes.Count; i++)
            {
                if (parameterTypes[i] is not "bool")
                {
                    continue;
                }

                thunkParameterDeclarations[i] = $"byte {arguments[i]}";
                thunkArguments[i] = $"{arguments[i]} != 0";
                thunkParameterTypes[i] = "byte";
                hasBooleanParameter = true;
            }

            if (name.Equals("notifyInstructionSetUsage", StringComparison.Ordinal))
            {
                thunkParameterDeclarations[0] = "CORINFO_InstructionSet nativeInstructionSet";
                thunkArguments[0] = "instructionSet";
                thunkParameterTypes[0] = "CORINFO_InstructionSet";
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public {signature}");
            _ = builder.AppendLine("    {");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        wrapComp.CLR_API_Enter(API_{name});");

            if (returnType == "void")
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {call};");
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        wrapComp.CLR_API_Leave(API_{name});");
            }
            else
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {returnType} temp = {call};");
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        wrapComp.CLR_API_Leave(API_{name});");
                _ = builder.AppendLine();
                _ = builder.AppendLine("        return temp;");
            }

            _ = builder.AppendLine("    }");
            _ = builder.AppendLine();

            _ = thunks.AppendLine("    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]");
            _ = thunks.AppendLine(CultureInfo.InvariantCulture,
                $"    private static {unmanagedReturnType} Thunk_{name}(ICorJitInfo* self{(thunkParameterDeclarations.Length is 0 ? "" : $", {string.Join(", ", thunkParameterDeclarations)}")})");
            _ = thunks.AppendLine("    {");
            _ = thunks.AppendLine("        try");
            _ = thunks.AppendLine("        {");

            if (name.Equals("notifyInstructionSetUsage", StringComparison.Ordinal))
            {
                _ = thunks.AppendLine("            if (!Globals.TryGetManagedInstructionSet((int)nativeInstructionSet, out var instructionSet))");
                _ = thunks.AppendLine("            {");
                _ = thunks.AppendLine("                JitExceptionHelpers.ThrowPlatformNotSupportedException(FatalJitErrorCode.NativeInstructionSetUnavailable, Configuration.DETAILED_FATAL_ERROR_MESSAGES ? (int)nativeInstructionSet : default);");
                _ = thunks.AppendLine("                return default;");
                _ = thunks.AppendLine("            }");
                _ = thunks.AppendLine();
            }

            if (returnType == "void")
            {
                _ = thunks.AppendLine(CultureInfo.InvariantCulture,
                    $"            GetWrapper(self).{name}({string.Join(", ", thunkArguments)});");
            }
            else if (returnType == "bool")
            {
                _ = thunks.AppendLine(CultureInfo.InvariantCulture,
                    $"            return GetWrapper(self).{name}({string.Join(", ", thunkArguments)}) ? (byte)1 : (byte)0;");
            }
            else
            {
                _ = thunks.AppendLine(CultureInfo.InvariantCulture,
                    $"            return GetWrapper(self).{name}({string.Join(", ", thunkArguments)});");
            }

            _ = thunks.AppendLine("        }");
            _ = thunks.AppendLine("        catch (Exception exception)");
            _ = thunks.AppendLine("        {");
            _ = thunks.AppendLine("            FailFastCallback(exception);");
            _ = thunks.AppendLine(returnType == "void"
                ? "            return;"
                : "            return default;");
            _ = thunks.AppendLine("        }");
            _ = thunks.AppendLine("    }");
            _ = thunks.AppendLine();

            if (hasBooleanParameter)
            {
                var thunkPointerName = $"thunk_{name}";

                _ = vtableAssignments.AppendLine("        delegate* unmanaged[MemberFunction]<");
                _ = vtableAssignments.AppendLine("            ICorJitInfo*,");

                foreach (var parameterType in thunkParameterTypes)
                {
                    _ = vtableAssignments.AppendLine(CultureInfo.InvariantCulture, $"            {parameterType},");
                }

                _ = vtableAssignments.AppendLine(CultureInfo.InvariantCulture,
                    $"            {unmanagedReturnType}> {thunkPointerName} = &Thunk_{name};");
                _ = vtableAssignments.AppendLine(CultureInfo.InvariantCulture,
                    $"        *(nint*)(void*)(&{vtablePath}) = (nint){thunkPointerName};");
            }
            else
            {
                _ = vtableAssignments.AppendLine(CultureInfo.InvariantCulture,
                    $"        {vtablePath} = &Thunk_{name};");
            }
            apiCount++;
        });

        if (signatures.Count != 0)
        {
            ThrowInvalidDataException($"ICorJitInfo APIs missing timing indices: {string.Join(", ", signatures.Keys)}");
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\compiler");
        File.WriteAllText(@"Outputs\jit\compiler\WrapICorJitInfo.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Runtime.CompilerServices;
using static RyuJitSharp.ICorJitInfo;

namespace RyuJitSharp;

public sealed unsafe partial class WrapICorJitInfo
{
{{builder}}}
""");

        File.WriteAllText(@"Outputs\jit\compiler\WrapICorJitInfo.Vtbl.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static RyuJitSharp.ICorJitInfo;

namespace RyuJitSharp;

public sealed unsafe partial class WrapICorJitInfo
{
    private static readonly ICorJitInfo.Vtbl<ICorJitInfo>* s_vtbl = CreateVtbl();

    private static ICorJitInfo.Vtbl<ICorJitInfo>* CreateVtbl()
    {
        var vtable = (ICorJitInfo.Vtbl<ICorJitInfo>*)RuntimeHelpers.AllocateTypeAssociatedMemory(
            typeof(WrapICorJitInfo), sizeof(ICorJitInfo.Vtbl<ICorJitInfo>));

        if (sizeof(ICorJitInfo.Vtbl<ICorJitInfo>) != {{apiCount}} * sizeof(nint))
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ICorJitInfoVTableLayoutMismatch);
            return default;
        }

        // Byte thunk parameters preserve the native one-byte bool ABI for unmanaged entry points.
{{vtableAssignments}}        return vtable;
    }

    private static WrapICorJitInfo GetWrapper(ICorJitInfo* self)
    {
        var proxy = (ProxyContext*)self;
        var handle = GCHandle.FromIntPtr(proxy->WrapperHandle);

        if (handle.Target is WrapICorJitInfo wrapper)
        {
            return wrapper;
        }

        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ICorJitInfoProxyContextUnavailable);
        return default!;
    }

    [DoesNotReturn]
    private static void FailFastCallback(Exception exception)
    {
        // The native JIT cannot continue safely with a fabricated EE result.
        Environment.FailFast("An exception escaped an ICorJitInfo timing proxy callback.", exception);
        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.FailFastReturned);
    }

{{thunks}}}
""");
    }

    private static void GenerateCodeSeqSM()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\smopcodemap.def", "OPCODEMAP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var opcode = parts[0].AsSpan().Trim();
            var name = parts[2].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {name}, // {opcode}");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\sm");

        File.WriteAllText(@"Outputs\jit\sm\CodeSeqSM.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class CodeSeqSM
{
    private static ReadOnlySpan<SM_OPCODE> s_opcodeMap => [
{{builder}}    ];
}
""");
    }

    private static void GenerateCompiler()
    {
        var gtDispIconHandleFlagBuilder = ProcessMacroBasedFile(@"Inputs\handlekinds.h", "HANDLE_KIND(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var description = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $$"""

            case {{name}}:
            {
                jitprintf($" {{{description}}}");
                break;
            }
""");
        });

        var compInitVarTypeCalleeTrashRegMasksBuilder = ProcessMacroBasedFile(@"Inputs\typelist.h", "DEF_TP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 13)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var calleeTrashRegs = parts[11].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        varTypeCalleeTrashRegMasks[(int)(TYP_{name})] = S{calleeTrashRegs};");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\compiler");

        File.WriteAllText(@"Outputs\jit\compiler\Compiler.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial class Compiler
{
    private void compInitVarTypeCalleeTrashRegMasks()
    {
{{compInitVarTypeCalleeTrashRegMasksBuilder}}    }

    private void gtDispIconHandleFlag(GenTreeIntCon intCon)
    {
        switch (intCon.IconHandleFlag)
        {
            case GTF_EMPTY:
            {
                break;
            }
{{gtDispIconHandleFlagBuilder}}
            default:
            {
                jitprintf(" ILLEGAL");
                break;
            }
        }
    }
}
""");
    }

    private static void GenerateGenTree()
    {
        var handleKindFlagsBuilder = ProcessMacroBasedFile(@"Inputs\handlekinds.h", "HANDLE_KIND(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var flags = parts[2].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {flags}, // {name}");
        });

        ReadOnlySpan<string> prefixes = [
            "GTSTRUCT_0(",
            "GTSTRUCT_1(",
            "GTSTRUCT_2(",
            "GTSTRUCT_3(",
            "GTSTRUCT_4(",
            "GTSTRUCT_N(",
            "GTSTRUCT_2_SPECIAL(",
            "GTSTRUCT_3_SPECIAL(",
        ];

        var asNodeBuilder = ProcessMacroBasedFileUnion(@"Inputs\gtstructs.h", prefixes, (builder, inputFile, line, prefix, parts) => {
            if (parts.Length is < 2)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var operCheck = new StringBuilder("_oper");

            if (name.Equals("UnOp", StringComparison.Ordinal))
            {
                Debug.Assert(parts.Length is 2);
                Debug.Assert(parts[1].AsSpan().Trim().Equals("GT_OP", StringComparison.Ordinal));
                _ = operCheck.Append(".IsSimple");
            }
            else if (name.Equals("Op", StringComparison.Ordinal))
            {
                Debug.Assert(parts.Length is 2);
                Debug.Assert(parts[1].AsSpan().Trim().Equals("GT_OP", StringComparison.Ordinal));
                _ = operCheck.Append(".IsBinary");
            }
            else
            {
                var firstOper = parts[1].AsSpan().Trim();
                _ = operCheck.Append(CultureInfo.InvariantCulture, $" is {firstOper}");

                var remainingOpers = parts[2..];

                foreach (var remainingOper in remainingOpers)
                {
                    var trimmedOper = remainingOper.AsSpan().Trim();

                    _ = operCheck.Append(CultureInfo.InvariantCulture, $" or {trimmedOper}");
                }
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $$"""
    public GenTree{{name}} As{{name}}()
    {
        assert({{operCheck}});
        assert(this is GenTree{{name}});
        return Unsafe.As<GenTree{{name}}>(this);
    }
""");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\gentree");

        File.WriteAllText(@"Outputs\jit\gentree\GenTree.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Runtime.CompilerServices;

namespace RyuJitSharp;

public partial class GenTree
{
    private static ReadOnlySpan<HandleKindFlag> s_handleKindFlags => [
{{handleKindFlagsBuilder}}    ];

{{asNodeBuilder}}}
""");
    }

    private static void GenerateGenTreeGlobals()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\handlekinds.h", "HANDLE_KIND(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public const GenTreeFlags {name} = (GenTreeFlags)((int)(HandleKindIndex.{name} + 1) << HANDLE_KIND_INDEX_SHIFT);");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\gentree");

        File.WriteAllText(@"Outputs\jit\gentree\Globals.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public static partial class Globals
{
{{builder}}}
""");
    }

    private static void GenerateGenTreeOps()
    {
        var builder = ProcessGenTreeOpDefinitions((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    GT_{name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\gentreeopsdef");

        File.WriteAllText(@"Outputs\jit\gentreeopsdef\genTreeOps.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.genTreeOps;

namespace RyuJitSharp;

public enum genTreeOps : byte
{
{{builder}}    GT_COUNT,
}
""");
    }

    private static StringBuilder ProcessGenTreeOpDefinitions(Action<StringBuilder, string, string, string, string[]> callback)
    {
        var definitions = new Dictionary<string, string[]>(StringComparer.Ordinal);
        return ProcessMacroBasedFileUnion(@"Inputs\gtlist.h", "GTNODE(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].Trim();
            if (definitions.TryGetValue(name, out var previous))
            {
                for (var index = 0; index < parts.Length; index++)
                {
                    var currentPart = parts[index].Trim();
                    var previousPart = previous[index].Trim();
                    if (currentPart.Equals(previousPart, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var isMulLongStructVariant = (name is "MUL_LONG") && (index is 1) &&
                        ((currentPart is "GenTreeMultiRegOp" && previousPart is "GenTreeOp") ||
                         (currentPart is "GenTreeOp" && previousPart is "GenTreeMultiRegOp"));
                    var isMulLongDebugKindVariant = (name is "MUL_LONG") && (index is 4) &&
                        ((currentPart is "GTK_BINOP" && previousPart is "GTK_BINOP|DBK_NOTHIR") ||
                         (currentPart is "GTK_BINOP|DBK_NOTHIR" && previousPart is "GTK_BINOP"));
                    if (isMulLongDebugKindVariant)
                    {
                        // Native MUL_LONG is not HIR on ARM64, but is HIR on 32-bit targets.
                        s_mulLongArm64NotHir = true;
                    }

                    if (!isMulLongStructVariant && !isMulLongDebugKindVariant)
                    {
                        ThrowInvalidDataException($"Conflicting GTNODE definitions for '{name}'.");
                    }
                }
                return;
            }

            definitions.Add(name, parts);
            callback(builder, inputFile, line, prefix, parts);
        });
    }

    private static void GenerateGenTreeOpsExtensions()
    {
        var kindsBuilder = ProcessGenTreeOpDefinitions((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var commutative = parts[2].AsSpan().Trim();

            var flags = parts[4].AsSpan().Trim();

            if ((flags[0] == '(') && (flags[^1] == ')'))
            {
                flags = flags[1..^1].Trim();
            }

            Debug.Assert(commutative.Equals("0", StringComparison.Ordinal) || commutative.Equals("1", StringComparison.Ordinal));

            var separator = "        ";
            var count = 0;

            foreach (var flagRange in flags.Split('|'))
            {
                var flag = flags[flagRange].Trim();

                if (flag.StartsWith("GTK_", StringComparison.Ordinal))
                {
                    _ = builder.Append(CultureInfo.InvariantCulture, $"{separator}{flag}");
                    separator = " | ";
                    count++;
                }
                else
                {
                    Debug.Assert(flag.StartsWith("DBK_"));
                }
            }
            Debug.Assert(count != 0);

            if (commutative.Equals("1", StringComparison.Ordinal))
            {
                _ = builder.Append(" | GTK_COMMUTE");
            }
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $", // GT_{name}");
        });

        var debugKindsBuilder = ProcessGenTreeOpDefinitions((Action<StringBuilder, string, string, string, string[]>)((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].Trim();
            var flags = parts[4].AsSpan().Trim();

            if ((flags[0] == '(') && (flags[^1] == ')'))
            {
                flags = flags[1..^1].Trim();
            }

            var separator = "            ";
            var count = 0;

            foreach (var flagRange in flags.Split('|'))
            {
                var flag = flags[flagRange].Trim();

                if (MemoryExtensions.StartsWith(flag, "DBK_", StringComparison.Ordinal))
                {
                    _ = builder.Append(CultureInfo.InvariantCulture, $"{separator}{flag}");
                    separator = " | ";
                    count++;
                }
                else
                {
                    Debug.Assert(MemoryExtensions.StartsWith<char>(flag, (ReadOnlySpan<char>)"GTK_"));
                }
            }

            if (count is 0)
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{separator}DBK_NONE, // GT_{name}");
            }
            else
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $", // GT_{name}");
            }
        }));
        if (!s_mulLongArm64NotHir)
        {
            ThrowInvalidDataException("Expected target-specific MUL_LONG debug flags for ARM64.");
        }

        var namesBuilder = ProcessGenTreeOpDefinitions((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"            \"{name}\", // GT_{name}");
        });

        var structTypesBuilder = ProcessGenTreeOpDefinitions((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].Trim();
            var structType = parts[1].Trim();
            var flags = parts[4].AsSpan().Trim();

            // Native gtlist.h names the allocation base for these nodes, but the
            // managed constructor/type contract requires gtNewAtomicNode's concrete type.
            if ((name is "LOCKADD" or "XAND" or "XORR" or "XADD" or "XCHG") &&
                !structType.Equals("GenTreeIndir", StringComparison.Ordinal))
            {
                ThrowInvalidDataException($"GT_{name} must use the concrete GenTreeIndir type.");
            }

            if ((flags[0] == '(') && (flags[^1] == ')'))
            {
                flags = flags[1..^1].Trim();
            }

            var kind = 0;

            foreach (var flagRange in flags.Split('|'))
            {
                var flag = flags[flagRange].Trim();

                if (flag.StartsWith("GTK_", StringComparison.Ordinal))
                {
                    flag = flag[4..].Trim();

                    if (flag.Equals("SPECIAL", StringComparison.Ordinal))
                    {
                        Debug.Assert(kind == 0);
                        kind |= 0;
                    }
                    else if (flag.Equals("LEAF", StringComparison.Ordinal))
                    {
                        Debug.Assert(kind == 0);
                        kind |= 1;
                    }
                    else if (flag.Equals("UNOP", StringComparison.Ordinal))
                    {
                        Debug.Assert(kind == 0);
                        kind |= 2;
                    }
                    else if (flag.Equals("BINOP", StringComparison.Ordinal))
                    {
                        Debug.Assert(kind == 0);
                        kind |= 3;
                    }
                    else if (!flag.Equals("EXOP", StringComparison.Ordinal) &&
                             !flag.Equals("NOVALUE", StringComparison.Ordinal) &&
                             !flag.Equals("STORE", StringComparison.Ordinal))
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }
                }
                else
                {
                    Debug.Assert(flag.StartsWith("DBK_"));
                }
            }

            if (kind is 2)
            {
                if (structType.Equals("GenTree", StringComparison.Ordinal) ||
                    structType.Equals("GenTreeOp", StringComparison.Ordinal))
                {
                    structType = "GenTreeUnOp";
                }
            }
            var structTypeExpression = name.Equals("MUL_LONG", StringComparison.Ordinal)
                ? "Configuration.TARGET_ARM64 ? typeof(GenTreeOp) : typeof(GenTreeMultiRegOp)"
                : $"typeof({structType})";
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"            {structTypeExpression}, // GT_{name}");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\gentreeopsdef");

        File.WriteAllText(@"Outputs\jit\gentreeopsdef\genTreeOpsExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class genTreeOpsExtensions
{
    private static ReadOnlySpan<GenTreeOperKind> s_kinds => [
{{kindsBuilder}}    ];

    private static ReadOnlySpan<GenTreeDebugOperKind> s_debugKinds
    {
        get
        {
            if (!Configuration.DEBUG)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.TreeOperationDiagnosticsAreOnlyAvailableInDebugBuilds);
                return default;
            }

            return [
{{debugKindsBuilder}}            ];
        }
    }

    private static class NameTable
    {
        internal static readonly string[] s_names = [
{{namesBuilder}}        ];
    }

    private static class StructTypeTable
    {
        internal static readonly Type[] s_structTypes = [
{{structTypesBuilder}}        ];
    }
}
""");
    }

    private static void GenerateHandleKindIndex()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\handlekinds.h", "HANDLE_KIND(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\gentree");

        File.WriteAllText(@"Outputs\jit\gentree\HandleKindIndex.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public enum HandleKindIndex
{
{{builder}}    COUNT,
}
""");
    }

    private sealed record HWIntrinsicTableData(
        StringBuilder Categories,
        StringBuilder Flags,
        StringBuilder FloatCosts,
        StringBuilder Instructions,
        StringBuilder InstructionSets,
        StringBuilder IntegerCosts,
        StringBuilder NameData,
        StringBuilder NameRanges,
        StringBuilder ArgumentCounts,
        StringBuilder SimdSizes);

    private static void GenerateHWIntrinsicInfo()
    {
        var isaBuilder = ProcessHWIntrinsicList((builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var name = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        InstructionSet_{isa}, // NI_{isa}_{name}");
        });
        var isaRangeBoundsBuilder = GenerateIsaRangeBounds(isaBuilder.ToString());
        var instructionOrdinals = GenerateTargetInstructionOrdinals();
        var xarchData = GenerateHWIntrinsicTableData("XARCH", instructionOrdinals["X64"]);
        var arm64Data = GenerateHWIntrinsicTableData("ARM64", instructionOrdinals["ARM64"]);
        var wasmData = GenerateHWIntrinsicTableData("WASM", instructionOrdinals["WASM"]);
        var x86Instructions = GenerateTargetHWIntrinsicInstructionOrdinals("XARCH", instructionOrdinals["X86"]);

        var arraysBuilder = new StringBuilder();
        AppendHWIntrinsicArray(arraysBuilder, "HWIntrinsicCategory", "s_XarchCategories", xarchData.Categories);
        AppendHWIntrinsicArray(arraysBuilder, "HWIntrinsicFlag", "s_XarchFlags", xarchData.Flags);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_XarchFltCosts", xarchData.FloatCosts);
        AppendHWIntrinsicArray(arraysBuilder, "ushort", "s_X64Instructions", xarchData.Instructions);
        AppendHWIntrinsicArray(arraysBuilder, "ManagedInstructionSet", "s_XarchInstructionSets", xarchData.InstructionSets);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_XarchIntCosts", xarchData.IntegerCosts);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_XarchNameData", xarchData.NameData);
        AppendHWIntrinsicArray(arraysBuilder, "int", "s_XarchNameRanges", xarchData.NameRanges);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_XarchNumArgs", xarchData.ArgumentCounts);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_XarchSimdSizes", xarchData.SimdSizes);

        AppendHWIntrinsicArray(arraysBuilder, "HWIntrinsicCategory", "s_Arm64Categories", arm64Data.Categories);
        AppendHWIntrinsicArray(arraysBuilder, "HWIntrinsicFlag", "s_Arm64Flags", arm64Data.Flags);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_Arm64FltCosts", arm64Data.FloatCosts);
        AppendHWIntrinsicArray(arraysBuilder, "ushort", "s_Arm64Instructions", arm64Data.Instructions);
        AppendHWIntrinsicArray(arraysBuilder, "ManagedInstructionSet", "s_Arm64InstructionSets", arm64Data.InstructionSets);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_Arm64IntCosts", arm64Data.IntegerCosts);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_Arm64NameData", arm64Data.NameData);
        AppendHWIntrinsicArray(arraysBuilder, "int", "s_Arm64NameRanges", arm64Data.NameRanges);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_Arm64NumArgs", arm64Data.ArgumentCounts);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_Arm64SimdSizes", arm64Data.SimdSizes);

        AppendHWIntrinsicArray(arraysBuilder, "HWIntrinsicCategory", "s_WasmCategories", wasmData.Categories);
        AppendHWIntrinsicArray(arraysBuilder, "HWIntrinsicFlag", "s_WasmFlags", wasmData.Flags);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_WasmFltCosts", wasmData.FloatCosts);
        AppendHWIntrinsicArray(arraysBuilder, "ushort", "s_WasmInstructions", wasmData.Instructions);
        AppendHWIntrinsicArray(arraysBuilder, "ManagedInstructionSet", "s_WasmInstructionSets", wasmData.InstructionSets);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_WasmIntCosts", wasmData.IntegerCosts);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_WasmNameData", wasmData.NameData);
        AppendHWIntrinsicArray(arraysBuilder, "int", "s_WasmNameRanges", wasmData.NameRanges);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_WasmNumArgs", wasmData.ArgumentCounts);
        AppendHWIntrinsicArray(arraysBuilder, "byte", "s_WasmSimdSizes", wasmData.SimdSizes);
        AppendHWIntrinsicArray(arraysBuilder, "ushort", "s_X86Instructions", x86Instructions);

        var propertiesBuilder = new StringBuilder();
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "HWIntrinsicCategory", "s_categories",
            "s_XarchCategories", "s_Arm64Categories", "s_WasmCategories");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "HWIntrinsicFlag", "s_flags",
            "s_XarchFlags", "s_Arm64Flags", "s_WasmFlags");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "byte", "s_fltCosts",
            "s_XarchFltCosts", "s_Arm64FltCosts", "s_WasmFltCosts");
        AppendTargetHWIntrinsicInstructionProperty(propertiesBuilder);
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "ManagedInstructionSet", "s_instructionSets",
            "s_XarchInstructionSets", "s_Arm64InstructionSets", "s_WasmInstructionSets");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "byte", "s_intCosts",
            "s_XarchIntCosts", "s_Arm64IntCosts", "s_WasmIntCosts");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "byte", "s_nameData",
            "s_XarchNameData", "s_Arm64NameData", "s_WasmNameData");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "int", "s_nameRanges",
            "s_XarchNameRanges", "s_Arm64NameRanges", "s_WasmNameRanges");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "byte", "s_numArgs",
            "s_XarchNumArgs", "s_Arm64NumArgs", "s_WasmNumArgs");
        AppendTargetHWIntrinsicProperty(propertiesBuilder, "byte", "s_simdSizes",
            "s_XarchSimdSizes", "s_Arm64SimdSizes", "s_WasmSimdSizes");

        _ = Directory.CreateDirectory(@"Outputs\jit\hwintrinsic");

        File.WriteAllText(@"Outputs\jit\hwintrinsic\HWIntrinsicInfo.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial struct HWIntrinsicInfo
{
{{arraysBuilder}}
{{isaRangeBoundsBuilder}}
{{propertiesBuilder}}
}
""");

        GenerateHWIntrinsicIndexMaps();
    }

    private static HWIntrinsicTableData GenerateHWIntrinsicTableData(
        string target, Dictionary<string, ushort> instructionOrdinals)
    {
        var categories = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var category = parts[(parts.Length is 18) ? 16 : 14].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {category}, // NI_{isa}_{intrinsicName}");
        });

        var flags = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var rowFlags = parts[(parts.Length is 18) ? 17 : 15].AsSpan().Trim();

            if ((rowFlags[0] == '(') && (rowFlags[^1] == ')'))
            {
                rowFlags = rowFlags[1..^1].Trim();
            }

            var separator = "        ";
            var count = 0;

            foreach (var flagRange in rowFlags.Split('|'))
            {
                var flag = rowFlags[flagRange].Trim();

                if ((target is not "XARCH") &&
                    (flag.Equals("HW_Flag_AvxOnlyCompatible", StringComparison.Ordinal) ||
                     flag.Equals("HW_Flag_NoContainment", StringComparison.Ordinal)))
                {
                    continue;
                }

                _ = builder.Append(CultureInfo.InvariantCulture, $"{separator}{flag}");
                separator = " | ";
                count++;
            }

            if (count is 0)
            {
                _ = builder.Append("        HW_Flag_NoFlag");
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $", // NI_{isa}_{intrinsicName}");
        });

        var floatCosts = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var cost = (parts.Length is 18) ? parts[15].AsSpan().Trim() : "-1";

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        {FormatHardwareIntrinsicByte(cost)}, // NI_{isa}_{intrinsicName}");
        });

        var instructions = GenerateTargetHWIntrinsicInstructionOrdinals(target, instructionOrdinals);

        var instructionSets = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        InstructionSet_{isa}, // NI_{isa}_{intrinsicName}");
        });

        var integerCosts = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var cost = (parts.Length is 18) ? parts[14].AsSpan().Trim() : "-1";

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        {FormatHardwareIntrinsicByte(cost)}, // NI_{isa}_{intrinsicName}");
        });

        var nameData = new StringBuilder();
        var nameOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
        var nameDataLength = 0;
        var nameRanges = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var nameValue = intrinsicName.ToString();
            var nameByteLength = Encoding.UTF8.GetByteCount(nameValue);

            if (!nameOffsets.TryGetValue(nameValue, out var byteIndex))
            {
                byteIndex = nameDataLength;
                nameOffsets.Add(nameValue, byteIndex);
                var nameBytes = Encoding.UTF8.GetBytes(nameValue);

                foreach (var value in nameBytes)
                {
                    _ = nameData.Append(CultureInfo.InvariantCulture, $"{value}, ");
                }

                _ = nameData.Append("0,");
                _ = nameData.AppendLine(CultureInfo.InvariantCulture, $" // NI_{isa}_{intrinsicName}");
                nameDataLength += nameByteLength + 1;
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        {byteIndex}, {nameByteLength}, // NI_{isa}_{intrinsicName}");
        });

        var argumentCounts = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var count = parts[3].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        {FormatHardwareIntrinsicByte(count)}, // NI_{isa}_{intrinsicName}");
        });

        var simdSizes = ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var size = parts[2].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        {FormatHardwareIntrinsicByte(size)}, // NI_{isa}_{intrinsicName}");
        });

        return new HWIntrinsicTableData(
            categories,
            flags,
            floatCosts,
            instructions,
            instructionSets,
            integerCosts,
            nameData,
            nameRanges,
            argumentCounts,
            simdSizes);
    }

    private static StringBuilder ProcessUniqueTargetHardwareIntrinsicList(
        string target, Action<StringBuilder, string, string, string, string[]> callback)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        return ProcessTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            if (parts.Length is not 16 and not 18)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var identity = GetHardwareIntrinsicIdentity(parts);
            if (!seen.Add(identity))
            {
                ThrowInvalidDataException($"Duplicate hardware intrinsic table row '{identity}' for {target}.");
            }

            callback(builder, inputFile, line, prefix, parts);
        });
    }

    private static StringBuilder GenerateTargetHWIntrinsicInstructionOrdinals(
        string target, Dictionary<string, ushort> instructionOrdinals)
    {
        return ProcessUniqueTargetHardwareIntrinsicList(target, (builder, inputFile, line, prefix, parts) => {
            var isa = parts[0].AsSpan().Trim();
            var intrinsicName = parts[1].AsSpan().Trim();
            var instructionNames = new string[10];
            var ordinals = new ushort[10];

            for (var instructionIndex = 0; instructionIndex < instructionNames.Length; instructionIndex++)
            {
                instructionNames[instructionIndex] = parts[instructionIndex + 4].Trim();
            }

            var hasOpeningBrace = instructionNames[0][0] is '{';
            var hasClosingBrace = instructionNames[^1][^1] is '}';

            if (hasOpeningBrace != hasClosingBrace)
            {
                ThrowInvalidDataException($"Invalid instruction mapping format: '{line}'");
            }

            if (hasOpeningBrace)
            {
                instructionNames[0] = instructionNames[0][1..];
                instructionNames[^1] = instructionNames[^1][..^1];
            }

            for (var instructionIndex = 0; instructionIndex < instructionNames.Length; instructionIndex++)
            {
                if (!instructionOrdinals.TryGetValue(instructionNames[instructionIndex], out ordinals[instructionIndex]))
                {
                    ThrowInvalidDataException(
                        $"Instruction '{instructionNames[instructionIndex]}' for NI_{isa}_{intrinsicName} is not present in the {target} instruction enum.");
                }
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        {string.Join(", ", ordinals)}, // NI_{isa}_{intrinsicName}");
        });
    }

    private static Dictionary<string, Dictionary<string, ushort>> GenerateTargetInstructionOrdinals()
    {
        var instructionBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            var instructionName = parts[0].AsSpan().Trim();

            if (inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    INS_sve_{instructionName},");
            }
            else
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    INS_{instructionName},");
            }
        }).ToString();

        var profiles = new (string Name, string[] DefinedSymbols)[]
        {
            ("X86", ["TARGET_XARCH", "TARGET_X86", "TARGET_32BIT", "FEATURE_SIMD"]),
            ("X64", ["TARGET_XARCH", "TARGET_AMD64", "TARGET_64BIT", "FEATURE_SIMD"]),
            ("ARM", ["TARGET_ARM", "TARGET_ARMARCH", "TARGET_32BIT"]),
            ("ARM64", ["TARGET_ARM64", "TARGET_ARMARCH", "TARGET_64BIT", "FEATURE_SIMD"]),
            ("LOONGARCH64", ["TARGET_LOONGARCH64", "TARGET_64BIT"]),
            ("RISCV64", ["TARGET_RISCV64", "TARGET_64BIT"]),
            ("WASM", ["TARGET_WASM", "TARGET_WASMARCH", "TARGET_WASM32", "TARGET_32BIT", "FEATURE_SIMD"]),
        };
        var result = new Dictionary<string, Dictionary<string, ushort>>(StringComparer.Ordinal);

        foreach (var (name, definedSymbols) in profiles)
        {
            var activeSource = GetActivePreprocessorLines(instructionBuilder, new HashSet<string>(definedSymbols, StringComparer.Ordinal));
            var ordinals = new Dictionary<string, ushort>(StringComparer.Ordinal);
            var ordinal = 0;

            foreach (var line in activeSource.Split('\n'))
            {
                var match = Regex.Match(line, @"^\s*(INS_[A-Za-z0-9_]+)\s*,", RegexOptions.CultureInvariant);
                if (!match.Success)
                {
                    continue;
                }

                AddOrdinal(match.Groups[1].Value);
            }

            if (name is "ARM" or "ARM64" or "LOONGARCH64" or "RISCV64")
            {
                AddOrdinal("INS_lea");
            }

            AddOrdinal("INS_none");
            result.Add(name, ordinals);

            void AddOrdinal(string instructionName)
            {
                if (!ordinals.TryAdd(instructionName, checked((ushort)ordinal)))
                {
                    ThrowInvalidDataException($"Duplicate instruction '{instructionName}' for {name}.");
                }

                ordinal++;
            }
        }

        return result;
    }

    private static void GenerateInstructionOrdinalMaps(
        List<string> instructionNames, Dictionary<string, Dictionary<string, ushort>> targetOrdinals)
    {
        var targetNames = new (string ProfileName, string FieldName)[]
        {
            ("X86", "x86"),
            ("X64", "x64"),
            ("ARM", "arm"),
            ("ARM64", "arm64"),
            ("LOONGARCH64", "loongarch64"),
            ("RISCV64", "riscv64"),
            ("WASM", "wasm"),
        };
        var builder = new StringBuilder();

        _ = builder.AppendLine("""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

internal static class InstructionOrdinalMaps
{
    // Ordinal tables use 65535 for instruction identities unavailable on a target.
""");

        foreach (var (profileName, fieldName) in targetNames)
        {
            var ordinals = targetOrdinals[profileName];
            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<ushort> s_{fieldName}Ordinals => [");

            for (var instructionIndex = 0; instructionIndex < instructionNames.Count; instructionIndex++)
            {
                if ((instructionIndex % 12) is 0)
                {
                    _ = builder.Append("        ");
                }

                var instructionName = instructionNames[instructionIndex];
                var value = ordinals.TryGetValue(instructionName, out var ordinal)
                    ? ordinal.ToString(CultureInfo.InvariantCulture)
                    : "65535";
                _ = builder.Append(value);

                var isLastInstruction = instructionIndex == instructionNames.Count - 1;

                if (!isLastInstruction)
                {
                    _ = builder.Append(',');
                }

                if ((instructionIndex % 12) is 11 || instructionIndex == instructionNames.Count - 1)
                {
                    _ = builder.AppendLine();
                }
                else
                {
                    _ = builder.Append(' ');
                }
            }

            _ = builder.AppendLine("    ];");
            _ = builder.AppendLine();

            var nativeInstructionNames = new string[ordinals["INS_none"] + 1];
            foreach (var (instructionName, ordinal) in ordinals)
            {
                nativeInstructionNames[ordinal] = instructionName;
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<instruction> s_{fieldName}InstructionsByNativeOrdinal => [");

            foreach (var instructionName in nativeInstructionNames)
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {instructionName},");
            }

            _ = builder.AppendLine("    ];");
            _ = builder.AppendLine();
        }

        _ = builder.AppendLine("""
    private static ReadOnlySpan<ushort> GetCurrentTargetOrdinals()
    {
        if (Configuration.TARGET_XARCH)
        {
            return Configuration.TARGET_64BIT ? s_x64Ordinals : s_x86Ordinals;
        }

        if (Configuration.TARGET_ARM64)
        {
            return s_arm64Ordinals;
        }

        if (Configuration.TARGET_ARM)
        {
            return s_armOrdinals;
        }

        if (Configuration.TARGET_LOONGARCH64)
        {
            return s_loongarch64Ordinals;
        }

        if (Configuration.TARGET_RISCV64)
        {
            return s_riscv64Ordinals;
        }

        if (Configuration.TARGET_WASM)
        {
            return s_wasmOrdinals;
        }

        JitExceptionHelpers.ThrowPlatformNotSupportedException(
            FatalJitErrorCode.NativeInstructionOrdinalsAreUnsupportedOnThisTarget);
        return default;
    }

    private static ReadOnlySpan<instruction> GetCurrentTargetInstructionsByNativeOrdinal()
    {
        if (Configuration.TARGET_XARCH)
        {
            return Configuration.TARGET_64BIT ? s_x64InstructionsByNativeOrdinal : s_x86InstructionsByNativeOrdinal;
        }

        if (Configuration.TARGET_ARM64)
        {
            return s_arm64InstructionsByNativeOrdinal;
        }

        if (Configuration.TARGET_ARM)
        {
            return s_armInstructionsByNativeOrdinal;
        }

        if (Configuration.TARGET_LOONGARCH64)
        {
            return s_loongarch64InstructionsByNativeOrdinal;
        }

        if (Configuration.TARGET_RISCV64)
        {
            return s_riscv64InstructionsByNativeOrdinal;
        }

        if (Configuration.TARGET_WASM)
        {
            return s_wasmInstructionsByNativeOrdinal;
        }

        JitExceptionHelpers.ThrowPlatformNotSupportedException(
            FatalJitErrorCode.NativeInstructionOrdinalsAreUnsupportedOnThisTarget);
        return default;
    }

    internal static bool TryGetNativeInstructionOrdinal(instruction ins, out int ordinal)
    {
        var ordinals = GetCurrentTargetOrdinals();
        var instructionIndex = (int)ins;

        // LoongArch LSX/LASX instructions are a contiguous suffix after INS_fst_d.
        if (Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD)
        {
            if (ins == INS_none)
            {
                ordinal = Globals.GetRvaSpanEntry(s_loongarch64Ordinals, (int)INS_none) +
                    (int)INS_xvsetallnez_d - (int)INS_vfmadd_s + 1;
                return true;
            }

            if (instructionIndex >= (int)INS_vfmadd_s && instructionIndex <= (int)INS_xvsetallnez_d)
            {
                var firstSimdOrdinal = Globals.GetRvaSpanEntry(s_loongarch64Ordinals, (int)INS_fst_d) + 1;
                ordinal = firstSimdOrdinal + instructionIndex - (int)INS_vfmadd_s;
                return true;
            }
        }

        if (instructionIndex < 0 || instructionIndex >= ordinals.Length)
        {
            ordinal = 0;
            return false;
        }

        var nativeOrdinal = Globals.GetRvaSpanEntry(ordinals, instructionIndex);
        if (nativeOrdinal is ushort.MaxValue)
        {
            ordinal = 0;
            return false;
        }

        ordinal = nativeOrdinal;
        return true;
    }

    internal static int GetNativeInstructionOrdinal(instruction ins)
    {
        if (!TryGetNativeInstructionOrdinal(ins, out var ordinal))
        {
            if (Configuration.DETAILED_FATAL_ERROR_MESSAGES)
            {
                JitExceptionHelpers.ThrowPlatformNotSupportedException(
                    FatalJitErrorCode.NativeInstructionOrdinalIsUnavailableForInstruction,
                    ins);
            }
            else
            {
                JitExceptionHelpers.ThrowPlatformNotSupportedException(
                    FatalJitErrorCode.NativeInstructionOrdinalIsUnavailableForInstruction);
            }

            return default;
        }

        return ordinal;
    }

    internal static bool IsNativeInstructionOrdinalInRange(instruction ins, instruction first, instruction last)
    {
        var instructionOrdinal = GetNativeInstructionOrdinal(ins);
        return instructionOrdinal >= GetNativeInstructionOrdinal(first) &&
               instructionOrdinal <= GetNativeInstructionOrdinal(last);
    }

    internal static bool IsNativeInstructionOrdinalLessThan(instruction ins, instruction upperBound)
    {
        return GetNativeInstructionOrdinal(ins) < GetNativeInstructionOrdinal(upperBound);
    }

    internal static bool IsNativeInstructionOrdinalLessThanOrEqualTo(instruction ins, instruction upperBound)
    {
        return GetNativeInstructionOrdinal(ins) <= GetNativeInstructionOrdinal(upperBound);
    }

    internal static int GetNativeInstructionCount()
    {
        return GetNativeInstructionOrdinal(INS_none);
    }

    internal static instruction GetInstructionFromNativeOrdinal(int ordinal)
    {
        if (Configuration.TARGET_LOONGARCH64 && Configuration.FEATURE_SIMD)
        {
            var firstSimdOrdinal = Globals.GetRvaSpanEntry(s_loongarch64Ordinals, (int)INS_fst_d) + 1;
            var simdInstructionCount = (int)INS_xvsetallnez_d - (int)INS_vfmadd_s + 1;

            if (ordinal >= firstSimdOrdinal && ordinal < firstSimdOrdinal + simdInstructionCount)
            {
                return (instruction)((int)INS_vfmadd_s + ordinal - firstSimdOrdinal);
            }
        }

        var instructions = GetCurrentTargetInstructionsByNativeOrdinal();

        if (ordinal < 0 || ordinal >= instructions.Length)
        {
            JitExceptionHelpers.ThrowArgumentOutOfRangeException(
                FatalJitErrorCode.NativeInstructionOrdinalIsOutOfRange,
                FatalJitArgument.Ordinal);
            return default;
        }

        return Globals.GetRvaSpanEntry(instructions, ordinal);
    }
}
""");

        File.WriteAllText(@"Outputs\jit\instr\instruction.Ordinals.generated.cs", builder.ToString());
    }

    private static string FormatHardwareIntrinsicByte(ReadOnlySpan<char> value) =>
        value.Equals("-1", StringComparison.Ordinal) ? "unchecked((byte)(-1))" : value.ToString();

    private static void AppendHWIntrinsicArray(
        StringBuilder builder, string elementType, string name, StringBuilder values)
    {
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<{elementType}> {name} => [");
        _ = builder.Append(values);
        _ = builder.AppendLine("    ];");
        _ = builder.AppendLine();
    }

    private static void AppendTargetHWIntrinsicProperty(
        StringBuilder builder, string elementType, string propertyName,
        string xarchTable, string arm64Table, string wasmTable)
    {
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<{elementType}> {propertyName}");
        _ = builder.AppendLine("    {");
        _ = builder.AppendLine("        get");
        _ = builder.AppendLine("        {");
        _ = builder.AppendLine("            if (!Configuration.FEATURE_HW_INTRINSICS)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine("                JitExceptionHelpers.ThrowPlatformNotSupportedException(FatalJitErrorCode.HardwareIntrinsicMetadataIsUnsupportedOnThisTarget);");
        _ = builder.AppendLine("                return default;");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            if (Configuration.TARGET_XARCH)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return {xarchTable};");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            if (Configuration.TARGET_ARM64)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return {arm64Table};");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            if (Configuration.TARGET_WASM)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return {wasmTable};");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            JitExceptionHelpers.ThrowPlatformNotSupportedException(FatalJitErrorCode.HardwareIntrinsicTablesAreUnavailableForThisTarget);");
        _ = builder.AppendLine("            return default;");
        _ = builder.AppendLine("        }");
        _ = builder.AppendLine("    }");
        _ = builder.AppendLine();
    }

    private static void AppendTargetHWIntrinsicInstructionProperty(StringBuilder builder)
    {
        _ = builder.AppendLine("    private static ReadOnlySpan<ushort> s_instructions");
        _ = builder.AppendLine("    {");
        _ = builder.AppendLine("        get");
        _ = builder.AppendLine("        {");
        _ = builder.AppendLine("            if (!Configuration.FEATURE_HW_INTRINSICS)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine("                JitExceptionHelpers.ThrowPlatformNotSupportedException(FatalJitErrorCode.HardwareIntrinsicMetadataIsUnsupportedOnThisTarget);");
        _ = builder.AppendLine("                return default;");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            if (Configuration.TARGET_XARCH)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine("                return Configuration.TARGET_64BIT ? s_X64Instructions : s_X86Instructions;");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            if (Configuration.TARGET_ARM64)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine("                return s_Arm64Instructions;");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            if (Configuration.TARGET_WASM)");
        _ = builder.AppendLine("            {");
        _ = builder.AppendLine("                return s_WasmInstructions;");
        _ = builder.AppendLine("            }");
        _ = builder.AppendLine();
        _ = builder.AppendLine("            JitExceptionHelpers.ThrowPlatformNotSupportedException(FatalJitErrorCode.HardwareIntrinsicTablesAreUnavailableForThisTarget);");
        _ = builder.AppendLine("            return default;");
        _ = builder.AppendLine("        }");
        _ = builder.AppendLine("    }");
        _ = builder.AppendLine();
    }

    private static void GenerateHWIntrinsicIndexMaps()
    {
        var unionNames = GetHardwareIntrinsicNames();
        var xarchNames = GetHardwareIntrinsicNamesForTarget("XARCH");
        var arm64Names = GetHardwareIntrinsicNamesForTarget("ARM64");
        var wasmNames = GetHardwareIntrinsicNamesForTarget("WASM");
        var builder = new StringBuilder();

        AppendHWIntrinsicIndexMaps(builder, "Xarch", unionNames, xarchNames);
        AppendHWIntrinsicIndexMaps(builder, "Arm64", unionNames, arm64Names);
        AppendHWIntrinsicIndexMaps(builder, "Wasm", unionNames, wasmNames);

        File.WriteAllText(@"Outputs\jit\hwintrinsic\HWIntrinsicInfo.IndexMaps.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial struct HWIntrinsicInfo
{
{{builder}}}
""");
    }

    private static void AppendHWIntrinsicIndexMaps(
        StringBuilder builder, string target, List<string> unionNames, List<string> targetNames)
    {
        var targetIndexes = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var tableIndex = 0; tableIndex < targetNames.Count; tableIndex++)
        {
            if (!targetIndexes.TryAdd(targetNames[tableIndex], tableIndex))
            {
                ThrowInvalidDataException($"Duplicate hardware intrinsic table row '{targetNames[tableIndex]}' for {target}.");
            }
        }

        var unionIndexes = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var unionIndex = 0; unionIndex < unionNames.Count; unionIndex++)
        {
            if (!unionIndexes.TryAdd(unionNames[unionIndex], unionIndex))
            {
                ThrowInvalidDataException($"Duplicate hardware intrinsic identity '{unionNames[unionIndex]}'.");
            }
        }

        if (targetNames.Count >= ushort.MaxValue || unionNames.Count >= ushort.MaxValue)
        {
            ThrowInvalidDataException("Hardware intrinsic index maps exceed their ushort encoding.");
        }

        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<ushort> s_{target}TableIndexByUnionIndex => [");

        foreach (var intrinsicName in unionNames)
        {
            var tableIndex = targetIndexes.TryGetValue(intrinsicName, out var index)
                ? index.ToString(CultureInfo.InvariantCulture)
                : "ushort.MaxValue";
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {tableIndex}, // NI_{intrinsicName}");
        }

        _ = builder.AppendLine("    ];");
        _ = builder.AppendLine();
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<ushort> s_{target}UnionIndexByTableIndex => [");

        foreach (var intrinsicName in targetNames)
        {
            var unionIndex = unionIndexes[intrinsicName];
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {unionIndex}, // NI_{intrinsicName}");
        }

        _ = builder.AppendLine("    ];");
        _ = builder.AppendLine();
    }

    private static List<string> GetHardwareIntrinsicNames()
    {
        var names = new List<string>();

        _ = ProcessHWIntrinsicListUnion((builder, inputFile, line, prefix, parts) =>
            names.Add(GetHardwareIntrinsicIdentity(parts)));

        return names;
    }

    private static List<string> GetHardwareIntrinsicNamesForTarget(string target)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddIntrinsic(StringBuilder builder, string inputFile, string line, string prefix, string[] parts)
        {
            if (parts.Length is not 16 and not 18)
            {
                return;
            }

            var identity = GetHardwareIntrinsicIdentity(parts);
            if (seen.Add(identity))
            {
                names.Add(identity);
            }
        }

        _ = ProcessTargetHardwareIntrinsicList(target, AddIntrinsic);

        return names;
    }

    private static StringBuilder ProcessTargetHardwareIntrinsicList(
        string target, Action<StringBuilder, string, string, string, string[]> callback)
    {
        var builder = new StringBuilder();
        _ = builder.Append(ProcessTargetIntrinsicRows(
            @"Inputs\hwintrinsiclist.h", target, "HARDWARE_INTRINSIC(", callback));

        var targetInput = target switch
        {
            "XARCH" => @"Inputs\hwintrinsiclistxarch.h",
            "ARM64" => @"Inputs\hwintrinsiclistarm64.h",
            "WASM" => @"Inputs\hwintrinsiclistwasm.h",
            _ => null,
        };

        if (targetInput is null)
        {
            ThrowInvalidDataException($"Unsupported target hardware intrinsic table: {target}.");
            return default!;
        }

        _ = builder.Append(ProcessTargetIntrinsicRows(targetInput, target, "HARDWARE_INTRINSIC(", callback));

        if (target is "ARM64")
        {
            _ = builder.Append(ProcessTargetIntrinsicRows(
                @"Inputs\hwintrinsiclistarm64sve.h", target, "HARDWARE_INTRINSIC(", callback));
        }

        return builder;
    }

    private static string GetHardwareIntrinsicIdentity(string[] parts)
    {
        if (parts.Length is not 16 and not 18)
        {
            ThrowInvalidDataException("Invalid hardware intrinsic row.");
        }

        return $"{parts[0].Trim()}_{parts[1].Trim()}";
    }

    private static StringBuilder ProcessTargetIntrinsicRows(
        string inputFile, string target, string prefix, Action<StringBuilder, string, string, string, string[]> callback)
    {
        var lines = File.ReadAllLines(inputFile);
        var definedSymbols = new HashSet<string>(StringComparer.Ordinal)
        {
            "FEATURE_HW_INTRINSICS",
            "HARDWARE_INTRINSIC",
        };

        if (target is not "XARCH" and not "ARM64" and not "WASM")
        {
            ThrowInvalidDataException($"Unsupported target hardware intrinsic table: {target}.");
            return default!;
        }

        switch (target)
        {
            case "XARCH":
            {
                _ = definedSymbols.Add("TARGET_XARCH");
                _ = definedSymbols.Add("TARGET_64BIT");
                break;
            }

            case "ARM64":
            {
                _ = definedSymbols.Add("TARGET_ARM64");
                _ = definedSymbols.Add("TARGET_64BIT");
                break;
            }

            case "WASM":
            {
                _ = definedSymbols.Add("TARGET_WASM");
                _ = definedSymbols.Add("TARGET_WASMARCH");
                break;
            }
        }

        var builder = new StringBuilder();
        var branches = new List<(bool ParentActive, bool BranchTaken, bool Active)>();
        var isActive = true;

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var trimmedLine = line.AsSpan().Trim();

            if (trimmedLine.StartsWith('#'))
            {
                var directiveLine = trimmedLine[1..].Trim();

                if (directiveLine.StartsWith("if ", StringComparison.Ordinal) ||
                    directiveLine.StartsWith("ifdef ", StringComparison.Ordinal) ||
                    directiveLine.StartsWith("ifndef ", StringComparison.Ordinal))
                {
                    var conditionStart = directiveLine.IndexOf(' ');
                    var directive = directiveLine[..conditionStart];
                    var condition = directiveLine[(conditionStart + 1)..].Trim().ToString();
                    var isConditionMet = directive.SequenceEqual("if")
                        ? EvaluateTargetIntrinsicCondition(condition, definedSymbols)
                        : directive.SequenceEqual("ifdef")
                            ? definedSymbols.Contains(condition)
                            : !definedSymbols.Contains(condition);
                    var parentActive = isActive;
                    isActive = parentActive && isConditionMet;
                    branches.Add((parentActive, isConditionMet, isActive));
                }
                else if (directiveLine.StartsWith("elif ", StringComparison.Ordinal))
                {
                    var condition = directiveLine[5..].Trim().ToString();
                    var branch = branches[^1];
                    var isConditionMet = !branch.BranchTaken && EvaluateTargetIntrinsicCondition(condition, definedSymbols);
                    branch.Active = branch.ParentActive && isConditionMet;
                    branch.BranchTaken |= isConditionMet;
                    branches[^1] = branch;
                    isActive = branch.Active;
                }
                else if (directiveLine.StartsWith("else", StringComparison.Ordinal))
                {
                    var branch = branches[^1];
                    branch.Active = branch.ParentActive && !branch.BranchTaken;
                    branch.BranchTaken = true;
                    branches[^1] = branch;
                    isActive = branch.Active;
                }
                else if (directiveLine.StartsWith("endif", StringComparison.Ordinal))
                {
                    branches.RemoveAt(branches.Count - 1);
                    isActive = branches.Count == 0 || branches[^1].Active;
                }

                continue;
            }

            if (isActive && TryExtractMacroContents(lines, ref lineIndex, line, prefix, out var parts))
            {
                callback(builder, inputFile, line, prefix, parts);
            }
        }

        if (branches.Count is not 0)
        {
            ThrowInvalidDataException($"Unbalanced preprocessor conditionals in '{inputFile}'.");
        }

        return builder;
    }

    private static bool EvaluateTargetIntrinsicCondition(string condition, HashSet<string> definedSymbols)
    {
        var normalized = Regex.Replace(condition, @"defined\s*\(\s*(\w+)\s*\)", match =>
            definedSymbols.Contains(match.Groups[1].Value) ? "1" : "0");
        var tokens = new List<string>();

        foreach (Match match in Regex.Matches(normalized, @"&&|\|\||!|\(|\)|1|0"))
        {
            tokens.Add(match.Value);
        }

        var tokenIndex = 0;
        var result = ParseOr();

        if (tokenIndex != tokens.Count)
        {
            ThrowInvalidDataException($"Unsupported intrinsic-list condition: '{condition}'.");
        }

        return result;

        bool ParseOr()
        {
            var value = ParseAnd();

            while (tokenIndex < tokens.Count && tokens[tokenIndex] is "||")
            {
                tokenIndex++;
                var right = ParseAnd();
                value |= right;
            }

            return value;
        }

        bool ParseAnd()
        {
            var value = ParseUnary();

            while (tokenIndex < tokens.Count && tokens[tokenIndex] is "&&")
            {
                tokenIndex++;
                var right = ParseUnary();
                value &= right;
            }

            return value;
        }

        bool ParseUnary()
        {
            if (tokenIndex >= tokens.Count)
            {
                ThrowInvalidDataException($"Incomplete intrinsic-list condition: '{condition}'.");
                return false;
            }

            var token = tokens[tokenIndex++];

            if (token is "!")
            {
                return !ParseUnary();
            }

            if (token is "(")
            {
                var value = ParseOr();

                if (tokenIndex >= tokens.Count || tokens[tokenIndex++] is not ")")
                {
                    ThrowInvalidDataException($"Unbalanced intrinsic-list condition: '{condition}'.");
                    return false;
                }

                return value;
            }

            if (token is "1" or "0")
            {
                return token is "1";
            }

            ThrowInvalidDataException($"Unsupported intrinsic-list condition token '{token}'.");
            return false;
        }
    }

    private static StringBuilder GenerateIsaRangeBounds(string instructionSetBuilder)
    {
        var instructionSetSource = File.ReadAllText(@"Outputs\inc\corinfoinstructionset\CORINFO_InstructionSet.generated.cs");
        var builder = new StringBuilder();

        AppendTargetIsaRangeBounds(builder, instructionSetSource, instructionSetBuilder, "xarch", "xarch", ["FEATURE_HW_INTRINSICS", "TARGET_XARCH"]);
        AppendTargetIsaRangeBounds(builder, instructionSetSource, instructionSetBuilder, "arm64", "arm64", ["FEATURE_HW_INTRINSICS", "TARGET_ARM64"]);
        AppendTargetIsaRangeBounds(builder, instructionSetSource, instructionSetBuilder, "wasm", "wasm", ["FEATURE_HW_INTRINSICS", "TARGET_WASM", "TARGET_WASMARCH", "TARGET_WASM32"]);

        return builder;
    }

    private static void AppendTargetIsaRangeBounds(
        StringBuilder builder,
        string instructionSetSource,
        string instructionSetBuilder,
        string name,
        string target,
        HashSet<string> definedSymbols)
    {
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<ushort> s_{name}IsaRangeBounds => [");
        AppendIsaRangeBounds(builder, instructionSetSource, instructionSetBuilder, target, definedSymbols);
        _ = builder.AppendLine("    ];");
        _ = builder.AppendLine();
    }

    private static void AppendIsaRangeBounds(StringBuilder builder, string instructionSetSource, string instructionSetBuilder, string target, HashSet<string> definedSymbols)
    {
        var instructionSetValues = ParseInstructionSetValues(instructionSetSource, definedSymbols);
        var instructionSets = ParseInstructionSetRows(instructionSetBuilder, definedSymbols);

        var vectorInstructionSetValue = instructionSetValues["InstructionSet_Vector"];
        var noneInstructionSetValue = instructionSetValues["InstructionSet_NONE"];
        var maximumInstructionSetValue = 0;

        foreach (var (name, value) in instructionSetValues)
        {
            if (name is not "InstructionSet_Vector" and not "InstructionSet_NONE")
            {
                maximumInstructionSetValue = Math.Max(maximumInstructionSetValue, value);
            }
        }

        var isaRangeBounds = new ushort[(maximumInstructionSetValue + 1) * 2];
        Array.Fill(isaRangeBounds, ushort.MaxValue);
        ushort[] vectorRangeBounds = [ushort.MaxValue, ushort.MaxValue];

        for (var index = 0; index < instructionSets.Count; index++)
        {
            // Keep ushort.MaxValue available as the sentinel for an ISA without a lookup range.
            if ((uint)index >= ushort.MaxValue)
            {
                ThrowInvalidDataException($"The intrinsic table index exceeds the ISA range encoding: {index}.");
            }

            if (!instructionSetValues.TryGetValue(instructionSets[index], out var instructionSetValue) ||
                (instructionSetValue == noneInstructionSetValue))
            {
                ThrowInvalidDataException($"Intrinsic ISA '{instructionSets[index]}' is not present in the target instruction-set enum.");
            }

            var isVectorInstructionSet = instructionSetValue == vectorInstructionSetValue;
            var targetRangeBounds = isVectorInstructionSet ? vectorRangeBounds : isaRangeBounds;
            var boundsIndex = isVectorInstructionSet ? 0 : instructionSetValue * 2;

            if (targetRangeBounds[boundsIndex] is ushort.MaxValue)
            {
                targetRangeBounds[boundsIndex] = checked((ushort)index);
            }
            else if (targetRangeBounds[boundsIndex + 1] != index - 1)
            {
                // Internal codegen-only intrinsics follow the ISA's sorted lookup rows.
                continue;
            }

            targetRangeBounds[boundsIndex + 1] = checked((ushort)index);
        }

        // All portable vector widths share the Vector intrinsic IDs and names.
        CopyIsaRange(isaRangeBounds, instructionSetValues, "InstructionSet_Vector128", vectorRangeBounds[0], vectorRangeBounds[1]);

        if (target.Equals("xarch", StringComparison.Ordinal))
        {
            CopyIsaRange(isaRangeBounds, instructionSetValues, "InstructionSet_Vector256", vectorRangeBounds[0], vectorRangeBounds[1]);
            CopyIsaRange(isaRangeBounds, instructionSetValues, "InstructionSet_Vector512", vectorRangeBounds[0], vectorRangeBounds[1]);
        }
        else if (target.Equals("arm64", StringComparison.Ordinal))
        {
            CopyIsaRange(isaRangeBounds, instructionSetValues, "InstructionSet_Vector64", vectorRangeBounds[0], vectorRangeBounds[1]);
        }

        var instructionSetNames = new string[isaRangeBounds.Length / 2];
        foreach (var (name, value) in instructionSetValues)
        {
            if (name is not "InstructionSet_Vector" and not "InstructionSet_NONE")
            {
                instructionSetNames[value] = name;
            }
        }

        for (var index = 0; index < isaRangeBounds.Length; index += 2)
        {
            var instructionSetName = instructionSetNames[index / 2];
            var comment = instructionSetName is null ? "" : $" // {instructionSetName}";
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {isaRangeBounds[index]}, {isaRangeBounds[index + 1]},{comment}");
        }
    }

    private static Dictionary<string, int> ParseInstructionSetValues(string instructionSetSource, HashSet<string> definedSymbols)
    {
        var instructionSetValues = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextValue = 0;
        const string declaration = "public enum ManagedInstructionSet";
        var declarationIndex = instructionSetSource.IndexOf(declaration, StringComparison.Ordinal);

        if (declarationIndex < 0)
        {
            ThrowInvalidDataException("The generated instruction-set source does not define ManagedInstructionSet.");
        }

        var bodyStart = instructionSetSource.IndexOf('{', declarationIndex, StringComparison.Ordinal);

        if (bodyStart < 0)
        {
            ThrowInvalidDataException("The generated ManagedInstructionSet enum is malformed.");
        }

        var bodyEnd = instructionSetSource.IndexOf('}', bodyStart, StringComparison.Ordinal);

        if (bodyEnd < 0)
        {
            ThrowInvalidDataException("The generated ManagedInstructionSet enum is malformed.");
        }

        var managedInstructionSetSource = instructionSetSource[bodyStart..(bodyEnd + 1)];
        var activeSource = GetActivePreprocessorLines(managedInstructionSetSource, definedSymbols);

        foreach (var line in activeSource.Split('\n'))
        {
            var match = Regex.Match(line, @"^\s*(InstructionSet_[A-Za-z0-9_]+)(?:\s*=\s*(\d+))?\s*,?\s*$", RegexOptions.CultureInvariant);

            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups[1].Value;
            var value = match.Groups[2].Success
                ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)
                : nextValue;

            if (!instructionSetValues.TryAdd(name, value))
            {
                ThrowInvalidDataException($"Instruction set is defined more than once for the target: '{name}'.");
            }

            nextValue = checked(value + 1);
        }

        if (!instructionSetValues.ContainsKey("InstructionSet_NONE"))
        {
            ThrowInvalidDataException("The generated instruction-set enum does not define InstructionSet_NONE.");
        }

        return instructionSetValues;
    }

    private static List<string> ParseInstructionSetRows(string instructionSetBuilder, HashSet<string> definedSymbols)
    {
        var instructionSets = new List<string>();
        var activeSource = GetActivePreprocessorLines(instructionSetBuilder, definedSymbols);

        foreach (var line in activeSource.Split('\n'))
        {
            var match = Regex.Match(line, @"^\s*(InstructionSet_[A-Za-z0-9_]+)\s*,", RegexOptions.CultureInvariant);

            if (match.Success)
            {
                instructionSets.Add(match.Groups[1].Value);
            }
        }

        return instructionSets;
    }

    private static string GetActivePreprocessorLines(string source, HashSet<string> definedSymbols)
    {
        var builder = new StringBuilder();
        var conditionalStack = new Stack<(bool ParentIncluded, bool BranchTaken)>();
        var isIncluded = true;

        using var reader = new StringReader(source);

        while (reader.ReadLine() is string line)
        {
            var trimmedLine = line.Trim();

            if (trimmedLine.StartsWith("#if ", StringComparison.Ordinal))
            {
                var condition = EvaluatePreprocessorCondition(trimmedLine[4..], definedSymbols);
                conditionalStack.Push((isIncluded, condition));
                isIncluded &= condition;
            }
            else if (trimmedLine.StartsWith("#elif ", StringComparison.Ordinal))
            {
                if (conditionalStack.Count is 0)
                {
                    ThrowInvalidDataException($"Unexpected preprocessor #elif: '{line}'.");
                }

                var (parentIncluded, branchTaken) = conditionalStack.Pop();
                var condition = EvaluatePreprocessorCondition(trimmedLine[6..], definedSymbols);
                var branchIncluded = !branchTaken && condition;
                conditionalStack.Push((parentIncluded, branchTaken || condition));
                isIncluded = parentIncluded && branchIncluded;
            }
            else if (trimmedLine.Equals("#else", StringComparison.Ordinal))
            {
                if (conditionalStack.Count is 0)
                {
                    ThrowInvalidDataException($"Unexpected preprocessor #else: '{line}'.");
                }

                var (parentIncluded, branchTaken) = conditionalStack.Pop();
                isIncluded = parentIncluded && !branchTaken;
                conditionalStack.Push((parentIncluded, true));
            }
            else if (trimmedLine.Equals("#endif", StringComparison.Ordinal))
            {
                if (conditionalStack.Count is 0)
                {
                    ThrowInvalidDataException($"Unexpected preprocessor #endif: '{line}'.");
                }

                isIncluded = conditionalStack.Pop().ParentIncluded;
            }
            else if (trimmedLine.StartsWith("#error ", StringComparison.Ordinal))
            {
                if (isIncluded)
                {
                    ThrowInvalidDataException($"Active #error in intrinsic lookup table: '{line}'.");
                }
            }
            else if (trimmedLine.Length > 0 && trimmedLine[0] is '#')
            {
                ThrowInvalidDataException($"Unsupported preprocessor directive in intrinsic lookup table: '{line}'.");
            }
            else if (isIncluded)
            {
                _ = builder.AppendLine(line);
            }
        }

        if (conditionalStack.Count is not 0)
        {
            ThrowInvalidDataException("Unterminated conditional region in intrinsic lookup table.");
        }

        return builder.ToString();
    }

    private static bool EvaluatePreprocessorCondition(string condition, HashSet<string> definedSymbols)
    {
        foreach (var disjunction in condition.Split("||", StringSplitOptions.TrimEntries))
        {
            var isConjunctionTrue = true;

            foreach (var term in disjunction.Split("&&", StringSplitOptions.TrimEntries))
            {
                var symbol = term.Trim('(', ')', ' ');
                var isNegated = symbol.Length > 0 && symbol[0] is '!';

                if (isNegated)
                {
                    symbol = symbol[1..].Trim('(', ')', ' ');
                }

                if (symbol.Length is 0 || !Regex.IsMatch(symbol, @"^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant))
                {
                    ThrowInvalidDataException($"Unsupported preprocessor condition in intrinsic lookup table: '{condition}'.");
                }

                var isDefined = definedSymbols.Contains(symbol);

                if (!isDefined && symbol is not "FEATURE_HW_INTRINSICS" and not "FEATURE_SIMD" and
                    not "FEATURE_ITINSTRUCTION" and not "FEATURE_PLI_INSTRUCTION" and
                    not "TARGET_32BIT" and not "TARGET_64BIT" and not "TARGET_AMD64" and not "TARGET_ARM" and
                    not "TARGET_ARM64" and not "TARGET_ARMARCH" and not "TARGET_LOONGARCH64" and
                    not "TARGET_RISCV64" and not "TARGET_WASM" and not "TARGET_WASMARCH" and not "TARGET_WASM32" and
                    not "TARGET_X86" and not "TARGET_XARCH")
                {
                    ThrowInvalidDataException($"Unknown preprocessor symbol in intrinsic lookup table: '{symbol}'.");
                }

                isConjunctionTrue &= isNegated ? !isDefined : isDefined;
            }

            if (isConjunctionTrue)
            {
                return true;
            }
        }

        return false;
    }

    private static void CopyIsaRange(ushort[] isaRangeBounds, Dictionary<string, int> instructionSetValues, string instructionSet, ushort lowerBound, ushort upperBound)
    {
        if (!instructionSetValues.TryGetValue(instructionSet, out var instructionSetValue))
        {
            ThrowInvalidDataException($"The generated instruction-set enum does not define '{instructionSet}'.");
        }

        var boundsIndex = instructionSetValue * 2;
        isaRangeBounds[boundsIndex] = lowerBound;
        isaRangeBounds[boundsIndex + 1] = upperBound;
    }

    private static void GenerateTernaryLogicInfo()
    {
        string[] kinds = [
            "None", "Select", "True", "False", "Not", "And", "Nand", "Or",
            "Nor", "Xor", "Xnor", "Cond", "Major", "Minor",
        ];
        string[] uses = ["None", "A", "B", "AB", "C", "AC", "BC", "ABC"];
        var entries = new StringBuilder();
        var count = 0;

        foreach (var line in File.ReadLines(@"Inputs\ternarylogic.inc"))
        {
            var tokens = Regex.Matches(line, @"TernaryLogic(?:OperKind|UseFlags)::([A-Za-z]+)");
            if (tokens.Count == 0)
            {
                continue;
            }
            if (tokens.Count != 6)
            {
                ThrowInvalidDataException($"Malformed ternary-logic entry: {line}");
            }

            uint packed = 0;
            for (var index = 0; index < 3; index++)
            {
                var kind = Array.IndexOf(kinds, tokens[2 * index].Groups[1].Value);
                var use = Array.IndexOf(uses, tokens[(2 * index) + 1].Groups[1].Value);
                if ((kind < 0) || (use < 0))
                {
                    ThrowInvalidDataException($"Unknown ternary-logic operation: {line}");
                }

                var entry = (uint)kind | ((uint)use << 4);
                packed |= entry << (7 * index);
            }

            _ = entries.AppendLine(CultureInfo.InvariantCulture, $"        0x{packed:X6}u, // 0x{count:X2}");
            count++;
        }

        if (count != 256)
        {
            ThrowInvalidDataException($"Expected 256 native ternary-logic entries; found {count}.");
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\hwintrinsic");
        File.WriteAllText(@"Outputs\jit\hwintrinsic\TernaryLogicInfo.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public readonly partial struct TernaryLogicInfo
{
    private static System.ReadOnlySpan<uint> PackedEntries => [
{{entries}}    ];
}
""");
    }

    private static void GenerateInlineObservation()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\inline.def", "INLINE_OBSERVATION(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var scope = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {scope}_{name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\inline");

        File.WriteAllText(@"Outputs\jit\inline\InlineObservation.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public enum InlineObservation
{
{{builder}}}
""");
    }

    private static void GenerateInlineObservationExtensions()
    {
        var descriptionsBuilder = ProcessMacroBasedFile(@"Inputs\inline.def", "INLINE_OBSERVATION(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var description = parts[2].AsSpan().Trim();
            var scope = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"            case InlineObservation.{scope}_{name}:");
            _ = builder.AppendLine("            {");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return {description};");
            _ = builder.AppendLine("            }");
        });

        var targetsBuilder = ProcessMacroBasedFile(@"Inputs\inline.def", "INLINE_OBSERVATION(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var scope = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        InlineTarget.{scope}, // {scope}_{name}");
        });

        var impactsBuilder = ProcessMacroBasedFile(@"Inputs\inline.def", "INLINE_OBSERVATION(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var impact = parts[3].AsSpan().Trim();
            var scope = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        InlineImpact.{impact}, // {scope}_{name}");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\inline");

        File.WriteAllText(@"Outputs\jit\inline\InlineObservationExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class InlineObservationExtensions
{
    private static string GetDescription(InlineObservation observation)
    {
        switch (observation)
        {
{{descriptionsBuilder}}            default:
            {
                FatalJitException.ThrowFatalJitException(
                    CORJIT_INTERNALERROR,
                    FatalJitErrorCode.InvalidInlineObservation
                );
                return default!;
            }
        }
    }

    private static ReadOnlySpan<InlineImpact> s_impacts => [
{{impactsBuilder}}    ];

    private static ReadOnlySpan<InlineTarget> s_targets => [
{{targetsBuilder}}    ];
}
""");
    }

    private static void GenerateEmitJumpKind()
    {
        var targetNames = new[] { "XARCH", "ARMARCH", "LOONGARCH64", "RISCV64", "WASM" };
        var jumpRows = ReadEmitJumpKindRows();

        var jumpKindBuilder = new StringBuilder();
        _ = jumpKindBuilder.AppendLine("    EJ_NONE = 0,");
        _ = jumpKindBuilder.AppendLine("    EJ_jmp = 1,");
        foreach (var targetName in targetNames)
        {
            var rows = jumpRows[targetName];
            if (rows.Count == 0 || rows[0].JumpKind != "jmp")
            {
                ThrowInvalidDataException($"The {targetName} jump-kind table must begin with jmp.");
            }

            for (var index = 1; index < rows.Count; index++)
            {
                _ = jumpKindBuilder.AppendLine(CultureInfo.InvariantCulture,
                    $"    EJ_{targetName}_{rows[index].JumpKind} = {index + 1},");
            }

            _ = jumpKindBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"    EJ_{targetName}_COUNT = {rows.Count + 1},");
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\instr");
        File.WriteAllText(@"Outputs\jit\instr\emitJumpKind.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.emitJumpKind;

namespace RyuJitSharp;

public enum emitJumpKind
{
{{jumpKindBuilder}}
}
""");

        var instructionTablesBuilder = new StringBuilder();
        var reverseTablesBuilder = new StringBuilder();
        foreach (var targetName in targetNames)
        {
            var rowsByKind = jumpRows[targetName].ToDictionary(static row => row.JumpKind, StringComparer.Ordinal);
            _ = instructionTablesBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<instruction> s_emitJumpKindInstructions{targetName} => [");
            _ = instructionTablesBuilder.AppendLine("        INS_nop, // EJ_NONE");
            foreach (var (jumpKind, _, instruction) in jumpRows[targetName])
            {
                _ = instructionTablesBuilder.AppendLine(CultureInfo.InvariantCulture,
                    $"        INS_{instruction}, // {GetEmitJumpKindName(targetName, jumpKind)}");
            }
            if (targetName == "XARCH")
            {
                _ = instructionTablesBuilder.AppendLine("        INS_call, // EJ_XARCH_COUNT");
            }
            _ = instructionTablesBuilder.AppendLine("    ];");

            _ = reverseTablesBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<emitJumpKind> s_emitReverseJumpKinds{targetName} => [");
            _ = reverseTablesBuilder.AppendLine("        EJ_NONE, // EJ_NONE");
            foreach (var (jumpKind, reverseJumpKind, _) in jumpRows[targetName])
            {
                if (rowsByKind.ContainsKey(reverseJumpKind))
                {
                    _ = reverseTablesBuilder.AppendLine(CultureInfo.InvariantCulture,
                        $"        {GetEmitJumpKindName(targetName, reverseJumpKind)}, // {GetEmitJumpKindName(targetName, jumpKind)}");
                }
                else
                {
                    _ = reverseTablesBuilder.AppendLine(CultureInfo.InvariantCulture,
                        $"        EJ_NONE, // {GetEmitJumpKindName(targetName, jumpKind)}");
                }
            }
            _ = reverseTablesBuilder.AppendLine("    ];");
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\emit");
        File.WriteAllText(@"Outputs\jit\emit\Emitter.JumpInstructions.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
{{instructionTablesBuilder}}

{{reverseTablesBuilder}}

    private static ReadOnlySpan<instruction> emitJumpKindInstructions
    {
        get
        {
            if (Configuration.TARGET_XARCH)
            {
                return s_emitJumpKindInstructionsXARCH;
            }

            if (Configuration.TARGET_ARMARCH)
            {
                return s_emitJumpKindInstructionsARMARCH;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                return s_emitJumpKindInstructionsLOONGARCH64;
            }

            if (Configuration.TARGET_RISCV64)
            {
                return s_emitJumpKindInstructionsRISCV64;
            }

            if (Configuration.TARGET_WASM)
            {
                return s_emitJumpKindInstructionsWASM;
            }

            FatalJitException.ThrowFatalJitException(
                CORJIT_SKIPPED,
                FatalJitErrorCode.JumpKindInstructionMappingIsNotSupportedForThisTarget);
            return default;
        }
    }

    private static ReadOnlySpan<emitJumpKind> emitReverseJumpKinds
    {
        get
        {
            if (Configuration.TARGET_XARCH)
            {
                return s_emitReverseJumpKindsXARCH;
            }

            if (Configuration.TARGET_ARMARCH)
            {
                return s_emitReverseJumpKindsARMARCH;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                return s_emitReverseJumpKindsLOONGARCH64;
            }

            if (Configuration.TARGET_RISCV64)
            {
                return s_emitReverseJumpKindsRISCV64;
            }

            if (Configuration.TARGET_WASM)
            {
                return s_emitReverseJumpKindsWASM;
            }

            FatalJitException.ThrowFatalJitException(
                CORJIT_SKIPPED,
                FatalJitErrorCode.ReverseJumpKindMappingIsNotSupportedForThisTarget);
            return default;
        }
    }
}
""");
    }

    private static string GetEmitJumpKindName(string targetName, string jumpKind) =>
        jumpKind == "jmp" ? "EJ_jmp" : $"EJ_{targetName}_{jumpKind}";

    private static Dictionary<string, List<(string JumpKind, string ReverseJumpKind, string Instruction)>> ReadEmitJumpKindRows()
    {
        var targetNames = new[] { "XARCH", "ARMARCH", "LOONGARCH64", "RISCV64", "WASM" };
        var result = targetNames.ToDictionary(
            static targetName => targetName,
            static _ => new List<(string JumpKind, string ReverseJumpKind, string Instruction)>(),
            StringComparer.Ordinal);
        string? activeTarget = null;

        foreach (var line in File.ReadAllLines(@"Inputs\emitjmps.h"))
        {
            var trimmedLine = line.AsSpan().Trim();
            if (trimmedLine.StartsWith("#if defined(TARGET_", StringComparison.Ordinal) ||
                trimmedLine.StartsWith("#elif defined(TARGET_", StringComparison.Ordinal))
            {
                var targetStart = trimmedLine.IndexOf("TARGET_", StringComparison.Ordinal) + "TARGET_".Length;
                var targetConditionEnd = trimmedLine[targetStart..].IndexOf(')');
                if (targetConditionEnd is -1)
                {
                    ThrowInvalidDataException($"Invalid emitjmps.h target condition: '{line}'");
                }

                var targetEnd = targetStart + targetConditionEnd;
                activeTarget = trimmedLine[targetStart..targetEnd].ToString();
                if (!result.ContainsKey(activeTarget))
                {
                    ThrowInvalidDataException($"Unsupported emitjmps.h target '{activeTarget}'.");
                }
                continue;
            }

            if (trimmedLine.StartsWith("#else", StringComparison.Ordinal) ||
                trimmedLine.StartsWith("#endif", StringComparison.Ordinal))
            {
                activeTarget = null;
                continue;
            }

            if (activeTarget is null)
            {
                continue;
            }

            var commentStart = trimmedLine.IndexOf("//", StringComparison.Ordinal);
            if (commentStart is not -1)
            {
                trimmedLine = trimmedLine[..commentStart].TrimEnd();
            }

            const string macroPrefix = "JMP_SMALL(";
            if (!trimmedLine.StartsWith(macroPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var closingParen = trimmedLine.LastIndexOf(')');
            if (closingParen < macroPrefix.Length)
            {
                ThrowInvalidDataException($"Invalid jump mapping format: '{line}'");
            }

            var parts = trimmedLine[macroPrefix.Length..closingParen].ToString().Split(',');
            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid jump mapping format: '{line}'");
            }

            result[activeTarget].Add((
                parts[0].Trim(),
                parts[1].Trim(),
                parts[2].Trim()));
        }

        return result;
    }

    private static void AppendCharacterLiteral(StringBuilder builder, char value)
    {
        _ = builder.Append('\'');
        _ = builder.Append(value switch
        {
            '\0' => "\\0",
            '\t' => "\\t",
            '\n' => "\\n",
            '\r' => "\\r",
            '\\' => "\\\\",
            '\'' => "\\'",
            _ => value.ToString(),
        });
        _ = builder.Append('\'');
    }

    private static void GenerateInstruction()
    {
        var instructionNames = new List<string>();
        var instructionNameSet = new HashSet<string>(StringComparer.Ordinal);
        _ = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (parts.Length is 0)
            {
                return;
            }

            var id = parts[0].AsSpan().Trim();
            var instructionName = inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal)
                ? $"INS_sve_{id}"
                : $"INS_{id}";
            if (instructionNameSet.Add(instructionName))
            {
                instructionNames.Add(instructionName);
            }
        });

        if (instructionNameSet.Add("INS_lea"))
        {
            instructionNames.Add("INS_lea");
        }

        instructionNames.Add("INS_none");

        var builder = new StringBuilder();
        foreach (var instructionName in instructionNames)
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {instructionName},");
        }

        var instructionOrdinals = GenerateTargetInstructionOrdinals();
        _ = Directory.CreateDirectory(@"Outputs\jit\instr");

        File.WriteAllText(@"Outputs\jit\instr\instruction.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.instruction;

namespace RyuJitSharp;

public enum instruction
{
{{builder}}

    INS_count = INS_none,
}
""");

        GenerateInstructionOrdinalMaps(instructionNames, instructionOrdinals);

        var xarchNameDataBuilder = new StringBuilder();
        var otherNameDataBuilder = new StringBuilder();
        var xarchNameOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
        var otherNameOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
        var xarchNameDataLength = 0;
        var otherNameDataLength = 0;
        var x86DefinedSymbols = new HashSet<string>(
            ["TARGET_XARCH", "TARGET_X86", "TARGET_32BIT", "FEATURE_SIMD"], StringComparer.Ordinal);
        var amd64DefinedSymbols = new HashSet<string>(
            ["TARGET_XARCH", "TARGET_AMD64", "TARGET_64BIT", "FEATURE_SIMD"], StringComparer.Ordinal);
        var armDefinedSymbols = new HashSet<string>(
            ["TARGET_ARM", "TARGET_ARMARCH", "TARGET_32BIT"], StringComparer.Ordinal);
        var armPliDefinedSymbols = new HashSet<string>(armDefinedSymbols, StringComparer.Ordinal);
        _ = armPliDefinedSymbols.Add("FEATURE_PLI_INSTRUCTION");
        var armItDefinedSymbols = new HashSet<string>(armDefinedSymbols, StringComparer.Ordinal);
        _ = armItDefinedSymbols.Add("FEATURE_ITINSTRUCTION");
        var armPliItDefinedSymbols = new HashSet<string>(armDefinedSymbols, StringComparer.Ordinal);
        _ = armPliItDefinedSymbols.Add("FEATURE_PLI_INSTRUCTION");
        _ = armPliItDefinedSymbols.Add("FEATURE_ITINSTRUCTION");
        var arm64DefinedSymbols = new HashSet<string>(
            ["TARGET_ARM64", "TARGET_ARMARCH", "TARGET_64BIT", "FEATURE_SIMD"], StringComparer.Ordinal);
        var loongArch64DefinedSymbols = new HashSet<string>(
            ["TARGET_LOONGARCH64", "TARGET_64BIT", "FEATURE_SIMD"], StringComparer.Ordinal);
        var loongArch64NoSimdDefinedSymbols = new HashSet<string>(
            ["TARGET_LOONGARCH64", "TARGET_64BIT"], StringComparer.Ordinal);
        var riscv64DefinedSymbols = new HashSet<string>(
            ["TARGET_RISCV64", "TARGET_64BIT"], StringComparer.Ordinal);
        var wasmDefinedSymbols = new HashSet<string>(
            ["TARGET_WASM", "TARGET_WASMARCH", "TARGET_WASM32", "TARGET_32BIT", "FEATURE_SIMD"], StringComparer.Ordinal);

        var nameRangesBuilder = ProcessInstrs((rangeBuilder, inputFile, line, prefix, parts) => {
            if (parts.Length is 0)
            {
                return;
            }

            var name = parts[1].Trim();
            if (!name.StartsWith('"', StringComparison.Ordinal)
                || !name.EndsWith('"', StringComparison.Ordinal))
            {
                ThrowInvalidDataException($"Unexpected instruction name: '{line}'");
            }

            var id = parts[0].Trim();
            var nameDataBuilder = xarchNameDataBuilder;
            var nameOffsets = xarchNameOffsets;
            var nameDataLength = xarchNameDataLength;

            if (!inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                nameDataBuilder = otherNameDataBuilder;
                nameOffsets = otherNameOffsets;
                nameDataLength = otherNameDataLength;
            }

            if (inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal))
            {
                id = $"sve_{id}";
            }

            var characters = name.AsSpan(1, name.Length - 2);
            var nameValue = characters.ToString();

            if (!nameOffsets.TryGetValue(nameValue, out var characterIndex))
            {
                characterIndex = nameDataLength;
                nameOffsets.Add(nameValue, characterIndex);

                for (var index = 0; index < characters.Length; index++)
                {
                    AppendCharacterLiteral(nameDataBuilder, characters[index]);
                    _ = nameDataBuilder.Append(", ");
                }

                _ = nameDataBuilder.Append("'\\0',");
                _ = nameDataBuilder.AppendLine(CultureInfo.InvariantCulture, $" // {name}");
                nameDataLength += characters.Length + 1;

                if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
                {
                    xarchNameDataLength = nameDataLength;
                }
                else
                {
                    otherNameDataLength = nameDataLength;
                }
            }

            _ = rangeBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"        {characterIndex}, {characters.Length}, // INS_{id}");
        });
        var x86NameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), x86DefinedSymbols);
        var amd64NameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), amd64DefinedSymbols);
        var armNameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), armDefinedSymbols);
        var armPliNameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), armPliDefinedSymbols);
        var armItNameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), armItDefinedSymbols);
        var armPliItNameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), armPliItDefinedSymbols);
        var arm64NameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), arm64DefinedSymbols);
        var loongArch64NameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), loongArch64DefinedSymbols);
        var loongArch64NoSimdNameRangesBuilder = GetActivePreprocessorLines(
            nameRangesBuilder.ToString(), loongArch64NoSimdDefinedSymbols);
        var riscv64NameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), riscv64DefinedSymbols);
        var wasmNameRangesBuilder = GetActivePreprocessorLines(nameRangesBuilder.ToString(), wasmDefinedSymbols);

        _ = Directory.CreateDirectory(@"Outputs\jit\instr");
        File.WriteAllText(@"Outputs\jit\instr\CodeGen.InstructionNames.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    private static ReadOnlySpan<char> s_instructionNameData =>
        Configuration.TARGET_XARCH ? s_instructionNameDataXarch : s_instructionNameDataOther;

    private static ReadOnlySpan<char> s_instructionNameDataXarch => [
{{xarchNameDataBuilder}}    ];

    private static ReadOnlySpan<char> s_instructionNameDataOther => [
{{otherNameDataBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRanges
    {
        get
        {
            if (Configuration.TARGET_X86)
            {
                return s_instructionNameRangesX86;
            }

            if (Configuration.TARGET_AMD64)
            {
                return s_instructionNameRangesAmd64;
            }

            if (Configuration.TARGET_ARM)
            {
                if (Configuration.FEATURE_PLI_INSTRUCTION)
                {
                    return Configuration.FEATURE_ITINSTRUCTION
                        ? s_instructionNameRangesArmPliIt
                        : s_instructionNameRangesArmPli;
                }

                return Configuration.FEATURE_ITINSTRUCTION
                    ? s_instructionNameRangesArmIt
                    : s_instructionNameRangesArm;
            }

            if (Configuration.TARGET_ARM64)
            {
                return s_instructionNameRangesArm64;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                return Configuration.FEATURE_SIMD
                    ? s_instructionNameRangesLoongArch64
                    : s_instructionNameRangesLoongArch64NoSimd;
            }

            if (Configuration.TARGET_RISCV64)
            {
                return s_instructionNameRangesRiscv64;
            }

            if (Configuration.TARGET_WASM)
            {
                return s_instructionNameRangesWasm;
            }

            FatalJitException.ThrowFatalJitException(
                FatalJitErrorCode.NoInstructionNameTableIsDefinedForTheConfiguredTarget);
            return default;
        }
    }

    private static ReadOnlySpan<int> s_instructionNameRangesX86 => [
{{x86NameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesAmd64 => [
{{amd64NameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesArm => [
{{armNameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesArmPli => [
{{armPliNameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesArmIt => [
{{armItNameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesArmPliIt => [
{{armPliItNameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesArm64 => [
{{arm64NameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesLoongArch64 => [
{{loongArch64NameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesLoongArch64NoSimd => [
{{loongArch64NoSimdNameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesRiscv64 => [
{{riscv64NameRangesBuilder}}    ];

    private static ReadOnlySpan<int> s_instructionNameRangesWasm => [
{{wasmNameRangesBuilder}}    ];
}
""");

        var maskBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (!inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                return;
            }

            var maskSize = 0;
            foreach (var flag in parts[^1].Split('|', StringSplitOptions.TrimEntries))
            {
                if (flag.StartsWith("KMask_Base", StringComparison.Ordinal))
                {
                    maskSize = int.Parse(flag.AsSpan("KMask_Base".Length), CultureInfo.InvariantCulture);
                    if (maskSize is not 1 and not 2 and not 4 and not 8 and not 16)
                    {
                        ThrowInvalidDataException($"Unexpected mask size: '{line}'");
                    }
                }
            }
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {maskSize}, // INS_{parts[0].Trim()}");
        });
        var x86MaskBuilder = new StringBuilder(GetActivePreprocessorLines(maskBuilder.ToString(), x86DefinedSymbols));
        var amd64MaskBuilder = new StringBuilder(GetActivePreprocessorLines(maskBuilder.ToString(), amd64DefinedSymbols));

        var tupleBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {parts[^2].Trim()}, // INS_{parts[0].Trim()}");
            }
        });
        var x86TupleBuilder = new StringBuilder(
            GetActivePreprocessorLines(tupleBuilder.ToString(), x86DefinedSymbols));
        var amd64TupleBuilder = new StringBuilder(
            GetActivePreprocessorLines(tupleBuilder.ToString(), amd64DefinedSymbols));

        var flagsBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                var flags = string.Join(" | ", parts[^1].Split('|', StringSplitOptions.TrimEntries));
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"        (insInfoFlags)({flags}), // INS_{parts[0].Trim()}");
            }
        });
        var x86FlagsBuilder = new StringBuilder(GetActivePreprocessorLines(flagsBuilder.ToString(), x86DefinedSymbols));
        var amd64FlagsBuilder = new StringBuilder(GetActivePreprocessorLines(flagsBuilder.ToString(), amd64DefinedSymbols));

        var arm64FlagsBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (inputFile.Equals(@"Inputs\instrsarm64.h", StringComparison.Ordinal)
                || inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal))
            {
                var flags = string.Join(" | ", parts[2].Split('|', StringSplitOptions.TrimEntries));
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"        (insInfoFlags)({flags}), // {parts[0].Trim()}");
            }
        });
        var arm64TargetFlagsBuilder = new StringBuilder(
            GetActivePreprocessorLines(arm64FlagsBuilder.ToString(), arm64DefinedSymbols));

        var otherFlagsBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal)
                || inputFile.Equals(@"Inputs\instrsarm64.h", StringComparison.Ordinal)
                || inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal))
            {
                return;
            }

            var flags = parts[2].Trim();

            if (inputFile.Equals(@"Inputs\instrsarm.h", StringComparison.Ordinal))
            {
                string armFlags;
                switch (parts[3].Trim())
                {
                    case "LD":
                    {
                        armFlags = "ARM_LD";
                        break;
                    }

                    case "ST":
                    {
                        armFlags = "ARM_ST";
                        break;
                    }

                    case "0":
                    {
                        armFlags = "0";
                        break;
                    }

                    case "CMP":
                    {
                        armFlags = "ARM_CMP";
                        break;
                    }

                    default:
                    {
                        ThrowInvalidDataException($"Unexpected ARM instruction flags: '{line}'.");
                        return;
                    }
                }

                flags = $"({armFlags}) | (INST_FP * ({flags}))";
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        (insInfoFlags)({flags}), // INS_{parts[0].Trim()}");
        });
        var armFlagsBuilder = new StringBuilder(GetActivePreprocessorLines(otherFlagsBuilder.ToString(), armDefinedSymbols));
        var loongArch64FlagsBuilder = new StringBuilder(
            GetActivePreprocessorLines(otherFlagsBuilder.ToString(), loongArch64DefinedSymbols));
        var riscv64FlagsBuilder = new StringBuilder(
            GetActivePreprocessorLines(otherFlagsBuilder.ToString(), riscv64DefinedSymbols));
        var wasmFlagsBuilder = new StringBuilder(GetActivePreprocessorLines(otherFlagsBuilder.ToString(), wasmDefinedSymbols));

        var latencyBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        PERFSCORE_LATENCY_{parts[^4].Trim()}, // INS_{parts[0].Trim()}");
            }
        });
        var x86LatencyBuilder = new StringBuilder(
            GetActivePreprocessorLines(latencyBuilder.ToString(), x86DefinedSymbols));
        var amd64LatencyBuilder = new StringBuilder(
            GetActivePreprocessorLines(latencyBuilder.ToString(), amd64DefinedSymbols));

        var throughputBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) => {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        PERFSCORE_THROUGHPUT_{parts[^3].Trim()}, // INS_{parts[0].Trim()}");
            }
        });
        var x86ThroughputBuilder = new StringBuilder(
            GetActivePreprocessorLines(throughputBuilder.ToString(), x86DefinedSymbols));
        var amd64ThroughputBuilder = new StringBuilder(
            GetActivePreprocessorLines(throughputBuilder.ToString(), amd64DefinedSymbols));

        _ = Directory.CreateDirectory(@"Outputs\jit\emitxarch");
        File.WriteAllText(@"Outputs\jit\emitxarch\Emitter.ExecutionInfo.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
    private static ReadOnlySpan<float> insLatencyInfosX86 => [
{{x86LatencyBuilder}}    ];

    private static ReadOnlySpan<float> insLatencyInfosAMD64 => [
{{amd64LatencyBuilder}}    ];

    private static ReadOnlySpan<float> insLatencyInfos
    {
        get
        {
            if (Configuration.TARGET_X86)
            {
                return insLatencyInfosX86;
            }

            if (Configuration.TARGET_AMD64)
            {
                return insLatencyInfosAMD64;
            }

            FatalJitException.ThrowFatalJitException(
                FatalJitErrorCode.XarchInstructionLatencyDataIsNotAvailableForThisTarget);
            return default;
        }
    }

    private static ReadOnlySpan<float> insThroughputInfosX86 => [
{{x86ThroughputBuilder}}    ];

    private static ReadOnlySpan<float> insThroughputInfosAMD64 => [
{{amd64ThroughputBuilder}}    ];

    private static ReadOnlySpan<float> insThroughputInfos
    {
        get
        {
            if (Configuration.TARGET_X86)
            {
                return insThroughputInfosX86;
            }

            if (Configuration.TARGET_AMD64)
            {
                return insThroughputInfosAMD64;
            }

            FatalJitException.ThrowFatalJitException(
                FatalJitErrorCode.XarchInstructionThroughputDataIsNotAvailableForThisTarget);
            return default;
        }
    }
}
""");

        File.WriteAllText(@"Outputs\jit\emitxarch\Emitter.InstructionInfo.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
    private static ReadOnlySpan<insTupleType> s_tupleTypesX86 => [
{{x86TupleBuilder}}    ];

    private static ReadOnlySpan<insTupleType> s_tupleTypesAMD64 => [
{{amd64TupleBuilder}}    ];

    private static ReadOnlySpan<insTupleType> s_tupleTypes
    {
        get
        {
            if (Configuration.TARGET_X86)
            {
                return s_tupleTypesX86;
            }

            if (Configuration.TARGET_AMD64)
            {
                return s_tupleTypesAMD64;
            }

            FatalJitException.ThrowFatalJitException(
                FatalJitErrorCode.XarchInstructionTupleDataIsNotAvailableForThisTarget);
            return default;
        }
    }
}
""");

        _ = Directory.CreateDirectory(@"Outputs\jit\codegen");
        File.WriteAllText(@"Outputs\jit\codegen\CodeGen.InstructionInfo.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    private static ReadOnlySpan<byte> s_kMaskBaseSizesX86 => [
{{x86MaskBuilder}}    ];

    private static ReadOnlySpan<byte> s_kMaskBaseSizesAMD64 => [
{{amd64MaskBuilder}}    ];

    internal static ReadOnlySpan<byte> s_kMaskBaseSizes =>
        Configuration.TARGET_X86 ? s_kMaskBaseSizesX86 :
        Configuration.TARGET_AMD64 ? s_kMaskBaseSizesAMD64 :
        ReadOnlySpan<byte>.Empty;
}
""");

        File.WriteAllText(@"Outputs\jit\codegen\CodeGen.InstructionFlags.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public sealed partial class CodeGen
{
    private const byte INST_FP = 1;
    internal const byte LD = 1;
    internal const byte ST = 2;
    private const byte CMP = 4;
    private const byte RSH = 8;
    private const byte WID = 16;
    private const byte LNG = 32;
    private const byte NRW = 64;
    private const byte WR2 = 128;
    private const byte ARM_LD = 2;
    private const byte ARM_ST = 4;
    private const byte ARM_CMP = 8;

    private static ReadOnlySpan<insInfoFlags> s_instInfoX86 => [
{{x86FlagsBuilder}}    ];

    private static ReadOnlySpan<insInfoFlags> s_instInfoAMD64 => [
{{amd64FlagsBuilder}}    ];

    private static ReadOnlySpan<insInfoFlags> s_instInfoARM => [
{{armFlagsBuilder}}        (insInfoFlags)0, // INS_lea is zero-initialized in native instInfo[INS_count].
    ];

    private static ReadOnlySpan<insInfoFlags> s_instInfoARM64 => [
{{arm64TargetFlagsBuilder}}        (insInfoFlags)0, // INS_lea is zero-initialized in native instInfo[INS_count].
    ];

    private static ReadOnlySpan<insInfoFlags> s_instInfoLOONGARCH64 => [
{{loongArch64FlagsBuilder}}        (insInfoFlags)0, // INS_lea is zero-initialized in native instInfo[INS_count].
    ];

    private static ReadOnlySpan<insInfoFlags> s_instInfoRISCV64 => [
{{riscv64FlagsBuilder}}        (insInfoFlags)0, // INS_lea is zero-initialized in native instInfo[INS_count].
    ];

    private static ReadOnlySpan<insInfoFlags> s_instInfoWASM => [
{{wasmFlagsBuilder}}    ];

    internal static ReadOnlySpan<insInfoFlags> instInfo
    {
        get
        {
            if (Configuration.TARGET_X86)
            {
                return s_instInfoX86;
            }

            if (Configuration.TARGET_AMD64)
            {
                return s_instInfoAMD64;
            }

            if (Configuration.TARGET_ARM)
            {
                return s_instInfoARM;
            }

            if (Configuration.TARGET_ARM64)
            {
                return s_instInfoARM64;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                return s_instInfoLOONGARCH64;
            }

            if (Configuration.TARGET_RISCV64)
            {
                return s_instInfoRISCV64;
            }

            if (Configuration.TARGET_WASM)
            {
                return s_instInfoWASM;
            }

            FatalJitException.ThrowFatalJitException(
                CORJIT_SKIPPED,
                FatalJitErrorCode.InstructionMetadataIsNotAvailableForTheConfiguredTarget);
            return default;
        }
    }
}
""");
    }

    private static string[] ReadInstructionFormatLines(string formatInput)
    {
        var lines = File.ReadAllLines(formatInput);
        var firstFormat = Array.FindIndex(lines, line => line.TrimStart().StartsWith("IF_DEF(", StringComparison.Ordinal));
        var lastFormat = Array.FindLastIndex(lines, line => line.TrimStart().StartsWith("IF_DEF(", StringComparison.Ordinal));
        if (firstFormat < 0)
        {
            ThrowInvalidDataException($"No instruction formats in '{formatInput}'.");
        }

        // The native header also contains DEFINE_ID_OPS/DEFINE_IS_OPS include modes.
        // Process the format-list region, retaining any conditional paths within it.
        return lines[firstFormat..(lastFormat + 1)];
    }

    private static void GenerateInstructionFormats()
    {
        const string formatInput = @"Inputs\emitfmtsxarch.h";
        var formatLines = ReadInstructionFormatLines(formatInput);
        const string armFormatInput = @"Inputs\emitfmtsarm.h";
        var armFormatLines = ReadInstructionFormatLines(armFormatInput);
        string[] arm64Inputs = [@"Inputs\emitfmtsarm64.h", @"Inputs\emitfmtsarm64sve.h"];
        const string wasmFormatInput = @"Inputs\emitfmtswasm.h";
        var wasmFormatLines = ReadInstructionFormatLines(wasmFormatInput);
        const string loongArchFormatInput = @"Inputs\emitfmtsloongarch64.h";
        var loongArchFormatLines = ReadInstructionFormatLines(loongArchFormatInput);
        const string riscvFormatInput = @"Inputs\emitfmtsriscv64.h";
        var riscvFormatLines = ReadInstructionFormatLines(riscvFormatInput);

        var formatInputsByTarget = new Dictionary<string, (string Input, string[] Lines)[]>(StringComparer.Ordinal)
        {
            ["XARCH"] = [(formatInput, formatLines)],
            ["ARM32"] = [(armFormatInput, armFormatLines)],
            ["ARM64"] = [
                (arm64Inputs[0], ReadInstructionFormatLines(arm64Inputs[0])),
                (arm64Inputs[1], ReadInstructionFormatLines(arm64Inputs[1])),
            ],
            ["WASM"] = [(wasmFormatInput, wasmFormatLines)],
            ["LOONGARCH64"] = [(loongArchFormatInput, loongArchFormatLines)],
            ["RISCV64"] = [(riscvFormatInput, riscvFormatLines)],
        };
        var formatDefinitionsByTarget = new Dictionary<string, List<(string Name, string OperandKind)>>(StringComparer.Ordinal);
        foreach (var (target, inputs) in formatInputsByTarget)
        {
            var definitions = new List<(string Name, string OperandKind)>();
            var definitionsByName = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (input, lines) in inputs)
            {
                _ = ProcessMacroBasedFile(input, lines, ["IF_DEF("], (builder, inputFile, line, prefix, parts) =>
                {
                    if (parts.Length != 3)
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }

                    var name = parts[0].Trim();
                    var operandKind = parts[2].Trim();
                    if (definitionsByName.TryGetValue(name, out var existingOperandKind))
                    {
                        if (!existingOperandKind.Equals(operandKind, StringComparison.Ordinal))
                        {
                            ThrowInvalidDataException(
                                $"Instruction format '{name}' has different operand kinds in '{inputFile}'.");
                        }

                        return;
                    }

                    definitionsByName.Add(name, operandKind);
                    definitions.Add((name, operandKind));
                });
            }

            if (target.Equals("ARM32", StringComparison.Ordinal))
            {
                definitions.Add(("ARM_INVALID", "NONE"));
            }

            formatDefinitionsByTarget.Add(target, definitions);
        }

        var formatsByName = new Dictionary<string, List<(string Target, uint Ordinal, string OperandKind)>>(StringComparer.Ordinal);
        foreach (var (target, definitions) in formatDefinitionsByTarget)
        {
            for (var ordinal = 0; ordinal < definitions.Count; ordinal++)
            {
                var (name, operandKind) = definitions[ordinal];
                if (!formatsByName.TryGetValue(name, out var occurrences))
                {
                    occurrences = [];
                    formatsByName.Add(name, occurrences);
                }

                occurrences.Add((target, (uint)ordinal, operandKind));
            }
        }

        var commonFormatNames = new HashSet<string>(
            formatsByName
                .Where(pair => pair.Value.Count == formatInputsByTarget.Count
                    && pair.Value.Select(occurrence => occurrence.Ordinal).Distinct().Count() == 1
                    && pair.Value.Select(occurrence => occurrence.OperandKind).Distinct(StringComparer.Ordinal).Count() == 1)
                .Select(pair => pair.Key),
            StringComparer.Ordinal);
        var unionFormatBuilder = new StringBuilder();
        var emittedFormatIdentifiers = new HashSet<string>(StringComparer.Ordinal);
        var emitFmtToOpsBuilders = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var emitFmtNamesBuilders = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        s_instructionFormatIdentifiers.Clear();
        foreach (var (target, definitions) in formatDefinitionsByTarget)
        {
            var identifiers = new Dictionary<string, string>(StringComparer.Ordinal);
            var operandBuilder = new StringBuilder();
            var namesBuilder = new StringBuilder();
            for (var ordinal = 0; ordinal < definitions.Count; ordinal++)
            {
                var (name, operandKind) = definitions[ordinal];
                var identifier = commonFormatNames.Contains(name) ? $"IF_{name}" : $"IF_{target}_{name}";
                identifiers.Add(name, identifier);

                if (emittedFormatIdentifiers.Add(identifier))
                {
                    _ = unionFormatBuilder.AppendLine(CultureInfo.InvariantCulture, $"        {identifier} = {ordinal},");
                }

                _ = operandBuilder.AppendLine(CultureInfo.InvariantCulture,
                    $"        (byte)ID_OP_{operandKind}, // IF_{name}");
                _ = namesBuilder.AppendLine(CultureInfo.InvariantCulture, $"            \"IF_{name}\",");
            }

            _ = unionFormatBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"        IF_{target}_COUNT = {definitions.Count},");
            emitFmtToOpsBuilders.Add(target, operandBuilder);
            emitFmtNamesBuilders.Add(target, namesBuilder);
            s_instructionFormatIdentifiers.Add(target, identifiers);
        }

        var schedulingBuilder = ProcessMacroBasedFile(formatInput, formatLines, ["IF_DEF("],
            (builder, inputFile, line, prefix, parts) =>
            {
                var flags = string.Join(" | ", parts[1].Split('|', StringSplitOptions.TrimEntries));
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {flags}, // IF_{parts[0].Trim()}");
            });
        var updateModeBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"        (byte){parts[2].Trim()}, // INS_{parts[0].Trim()}");
            }
        });
        var updateModeX86Builder = new StringBuilder(GetActivePreprocessorLines(
            updateModeBuilder.ToString(),
            new HashSet<string>(["TARGET_XARCH", "TARGET_X86"], StringComparer.Ordinal)));
        var updateModeAmd64Builder = new StringBuilder(GetActivePreprocessorLines(
            updateModeBuilder.ToString(),
            new HashSet<string>(["TARGET_XARCH", "TARGET_AMD64", "TARGET_64BIT"], StringComparer.Ordinal)));
        var instructionNddFlagsBuilder = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
            {
                var hasNdd = parts[^1].Split('|', StringSplitOptions.TrimEntries)
                    .Contains("INS_FLAGS_HasNDD", StringComparer.Ordinal);
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"        {(hasNdd ? 1 : 0)}, // INS_{parts[0].Trim()}");
            }
        });
        var x86InstructionNddFlagsBuilder = new StringBuilder(GetActivePreprocessorLines(
            instructionNddFlagsBuilder.ToString(),
            new HashSet<string>(["TARGET_XARCH", "TARGET_X86"], StringComparer.Ordinal)));
        var amd64InstructionNddFlagsBuilder = new StringBuilder(GetActivePreprocessorLines(
            instructionNddFlagsBuilder.ToString(),
            new HashSet<string>(["TARGET_XARCH", "TARGET_AMD64", "TARGET_64BIT"], StringComparer.Ordinal)));

        var arm64InstructionFormats = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrsarm64.h", StringComparison.Ordinal)
                || inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal))
            {
                var format = GetInstructionFormatIdentifier("ARM64", parts[3].Trim());
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        insFormat.{format}, // {parts[0].Trim()}");
            }
        });
        arm64InstructionFormats = new StringBuilder(GetActivePreprocessorLines(
            arm64InstructionFormats.ToString(),
            new HashSet<string>(["TARGET_ARM64", "TARGET_ARMARCH", "TARGET_64BIT"], StringComparer.Ordinal)));
        var arm64InstructionLoadStoreFlags = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrsarm64.h", StringComparison.Ordinal)
                || inputFile.Equals(@"Inputs\instrsarm64sve.h", StringComparison.Ordinal))
            {
                var flags = parts[2].Split('|', StringSplitOptions.TrimEntries);
                var isLoadOrStore = flags.Any(flag => flag is "LD" or "ST");
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"        {(isLoadOrStore ? 1 : 0)}, // {parts[0].Trim()}");
            }
        });
        arm64InstructionLoadStoreFlags = new StringBuilder(GetActivePreprocessorLines(
            arm64InstructionLoadStoreFlags.ToString(),
            new HashSet<string>(["TARGET_ARM64", "TARGET_ARMARCH", "TARGET_64BIT"], StringComparer.Ordinal)));
        var armInstructionFormats = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrsarm.h", StringComparison.Ordinal))
            {
                var format = GetInstructionFormatIdentifier("ARM32", parts[4].Trim());
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        insFormat.{format}, // {parts[0].Trim()}");
            }
        });
        var armInstructionLoadStoreFlags = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrsarm.h", StringComparison.Ordinal))
            {
                int flags;
                switch (parts[3].Trim())
                {
                    case "LD":
                    {
                        flags = 2;
                        break;
                    }

                    case "ST":
                    {
                        flags = 4;
                        break;
                    }

                    case "0":
                    case "CMP":
                    {
                        flags = 0;
                        break;
                    }

                    default:
                    {
                        ThrowInvalidDataException($"Unexpected ARM load/store flags: '{line}'.");
                        return;
                    }
                }

                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {flags}, // {parts[0].Trim()}");
            }
        });
        armInstructionFormats = new StringBuilder(GetActivePreprocessorLines(armInstructionFormats.ToString(),
            new HashSet<string>(["TARGET_ARM", "TARGET_ARMARCH", "TARGET_32BIT"], StringComparer.Ordinal)));
        armInstructionLoadStoreFlags = new StringBuilder(GetActivePreprocessorLines(
            armInstructionLoadStoreFlags.ToString(),
            new HashSet<string>(["TARGET_ARM", "TARGET_ARMARCH", "TARGET_32BIT"], StringComparer.Ordinal)));
        _ = Directory.CreateDirectory(@"Outputs\jit\emit");
        GenerateArm64FrameFormatAliases(arm64Inputs);
        File.WriteAllText(@"Outputs\jit\emit\Emitter.InstructionFormats.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using static RyuJitSharp.Emitter.insFormat;

namespace RyuJitSharp;

public partial class Emitter
{
    public enum insFormat : uint
    {
{{unionFormatBuilder}}    }

    internal static ReadOnlySpan<byte> emitFmtToOps
    {
        get
        {
            if (Configuration.TARGET_XARCH)
            {
                return s_emitFmtToOpsXarch;
            }

            if (Configuration.TARGET_ARM)
            {
                return s_emitFmtToOpsArm32;
            }

            if (Configuration.TARGET_ARM64)
            {
                return s_emitFmtToOpsArm64;
            }

            if (Configuration.TARGET_WASM)
            {
                return s_emitFmtToOpsWasm;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                return s_emitFmtToOpsLoongArch64;
            }

            if (Configuration.TARGET_RISCV64)
            {
                return s_emitFmtToOpsRiscV64;
            }

            FatalJitException.ThrowFatalJitException(
                CORJIT_SKIPPED,
                FatalJitErrorCode.UnsupportedInstructionFormatTarget);
            return default;
        }
    }

    internal static ReadOnlySpan<string> emitFmtNames
    {
        get
        {
            if (Configuration.TARGET_XARCH)
            {
                return EmitFmtNamesXarch.Values;
            }

            if (Configuration.TARGET_ARM)
            {
                return EmitFmtNamesArm32.Values;
            }

            if (Configuration.TARGET_ARM64)
            {
                return EmitFmtNamesArm64.Values;
            }

            if (Configuration.TARGET_WASM)
            {
                return EmitFmtNamesWasm.Values;
            }

            if (Configuration.TARGET_LOONGARCH64)
            {
                return EmitFmtNamesLoongArch64.Values;
            }

            if (Configuration.TARGET_RISCV64)
            {
                return EmitFmtNamesRiscV64.Values;
            }

            FatalJitException.ThrowFatalJitException(
                CORJIT_SKIPPED,
                FatalJitErrorCode.UnsupportedInstructionFormatTarget);
            return default;
        }
    }

    private static ReadOnlySpan<byte> s_emitFmtToOpsXarch => [
{{emitFmtToOpsBuilders["XARCH"]}}    ];

    private static ReadOnlySpan<byte> s_emitFmtToOpsArm32 => [
{{emitFmtToOpsBuilders["ARM32"]}}    ];

    private static ReadOnlySpan<byte> s_emitFmtToOpsArm64 => [
{{emitFmtToOpsBuilders["ARM64"]}}    ];

    private static ReadOnlySpan<byte> s_emitFmtToOpsWasm => [
{{emitFmtToOpsBuilders["WASM"]}}    ];

    private static ReadOnlySpan<byte> s_emitFmtToOpsLoongArch64 => [
{{emitFmtToOpsBuilders["LOONGARCH64"]}}    ];

    private static ReadOnlySpan<byte> s_emitFmtToOpsRiscV64 => [
{{emitFmtToOpsBuilders["RISCV64"]}}    ];

    private static class EmitFmtNamesXarch
    {
        internal static readonly string[] Values = [
{{emitFmtNamesBuilders["XARCH"]}}        ];
    }

    private static class EmitFmtNamesArm32
    {
        internal static readonly string[] Values = [
{{emitFmtNamesBuilders["ARM32"]}}        ];
    }

    private static class EmitFmtNamesArm64
    {
        internal static readonly string[] Values = [
{{emitFmtNamesBuilders["ARM64"]}}        ];
    }

    private static class EmitFmtNamesWasm
    {
        internal static readonly string[] Values = [
{{emitFmtNamesBuilders["WASM"]}}        ];
    }

    private static class EmitFmtNamesLoongArch64
    {
        internal static readonly string[] Values = [
{{emitFmtNamesBuilders["LOONGARCH64"]}}        ];
    }

    private static class EmitFmtNamesRiscV64
    {
        internal static readonly string[] Values = [
{{emitFmtNamesBuilders["RISCV64"]}}        ];
    }

    private static ReadOnlySpan<IS_INFO> emitFmtToSchedInfo => [
{{schedulingBuilder}}    ];

    private static ReadOnlySpan<byte> s_arm64InstructionLoadStoreFlags => [
{{arm64InstructionLoadStoreFlags}}        0, // INS_lea is zero-initialized in native instInfo[INS_count].
    ];

    private static ReadOnlySpan<insFormat> s_armInstructionFormats => [
{{armInstructionFormats}}    ];

    private static ReadOnlySpan<byte> s_armInstructionLoadStoreFlags => [
{{armInstructionLoadStoreFlags}}    ];

    private static ReadOnlySpan<byte> s_x86InstructionNddFlags => [
{{x86InstructionNddFlagsBuilder}}    ];

    private static ReadOnlySpan<byte> s_amd64InstructionNddFlags => [
{{amd64InstructionNddFlagsBuilder}}    ];
}
""");

        File.WriteAllText(@"Outputs\jit\emit\Emitter.InstructionUpdateModes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
    internal static ReadOnlySpan<byte> emitInsModeFmtTab =>
        Configuration.TARGET_64BIT ? emitInsModeFmtTabAmd64 : emitInsModeFmtTabX86;

    internal static ReadOnlySpan<byte> emitInsModeFmtTabX86 => [
{{updateModeX86Builder}}    ];

    internal static ReadOnlySpan<byte> emitInsModeFmtTabAmd64 => [
{{updateModeAmd64Builder}}    ];
}
""");

        var unionOperandKindsBuilder = new StringBuilder();
        var unionOperandKindNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in new[]
        {
            formatInput,
            armFormatInput,
            arm64Inputs[0],
            wasmFormatInput,
            loongArchFormatInput,
            riscvFormatInput,
        })
        {
            foreach (var line in ReadNativeEnumBody(input, "ID_OPS").ToString().Split('\n'))
            {
                var match = Regex.Match(line, @"^\s*(ID_OP_[A-Z0-9_]+)\b", RegexOptions.CultureInvariant);
                if (match.Success && unionOperandKindNames.Add(match.Groups[1].Value))
                {
                    _ = unionOperandKindsBuilder.AppendLine(CultureInfo.InvariantCulture,
                        $"    {match.Groups[1].Value},");
                }
            }
        }

        File.WriteAllText(@"Outputs\jit\emit\ID_OPS.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.ID_OPS;

namespace RyuJitSharp;

public enum ID_OPS
{
{{unionOperandKindsBuilder}}}
""");

        GenerateNativeEnum(formatInput, "IS_INFO", @"Outputs\jit\emit\IS_INFO.generated.cs", isFlags: true);
        GenerateNativeEnum(@"Inputs\instr.h", "insUpdateModes",
            @"Outputs\jit\instr\insUpdateModes.generated.cs", isFlags: false);

        _ = Directory.CreateDirectory(@"Outputs\jit\emitarm64");
        File.WriteAllText(@"Outputs\jit\emitarm64\Emitter.InstructionFormats.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using static RyuJitSharp.Emitter.insFormat;

namespace RyuJitSharp;

public partial class Emitter
{
    private static ReadOnlySpan<insFormat> s_instructionFormats_ARM64 => [
{{arm64InstructionFormats}}
    ];
}
""");

    }

    private static string GetInstructionFormatIdentifier(string target, string name)
    {
        var formatName = name.StartsWith("IF_", StringComparison.Ordinal) ? name[3..] : name;
        if (!s_instructionFormatIdentifiers.TryGetValue(target, out var identifiers)
            || !identifiers.TryGetValue(formatName, out var identifier))
        {
            ThrowInvalidDataException($"Instruction format '{name}' is not defined for target '{target}'.");
            return default!;
        }

        return identifier;
    }

    private static void GenerateArm64FrameFormatAliases(string[] inputs)
    {
        string[] names = [
            "NONE", "LARGEJMP", "LARGEADR", "LARGELDC", "DI_1B", "DI_1D", "DR_2C", "DR_2E",
            "DR_2G", "DR_4A", "SN_0A", "SVE_BB_2A", "SVE_BC_1A", "SVE_EB_1A", "SVE_JH_2A",
        ];
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        var aliases = new StringBuilder();
        foreach (var input in inputs)
        {
            var lines = ReadInstructionFormatLines(input);
            if (lines.Any(line => line.TrimStart().StartsWith('#', StringComparison.Ordinal)))
            {
                ThrowInvalidDataException($"Conditional ARM64 format ordinals in '{input}' require explicit alias handling.");
            }

            _ = ProcessMacroBasedFile(input, lines, ["IF_DEF("], (builder, inputFile, line, prefix, parts) =>
            {
                var name = parts[0].Trim();
                if (remaining.Remove(name))
                {
                    _ = aliases.AppendLine(CultureInfo.InvariantCulture,
                        $"        internal const insFormat IF_{name} = insFormat.{GetInstructionFormatIdentifier("ARM64", name)};");
                }
            });
        }

        if (remaining.Count != 0)
        {
            ThrowInvalidDataException($"Missing ARM64 frame formats: {string.Join(", ", remaining)}.");
        }

        File.WriteAllText(@"Outputs\jit\emit\Emitter.Arm64FrameFormats.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial class Emitter
{
    internal static class Arm64FrameFormats
    {
{{aliases}}        internal const uint Count = (uint)insFormat.IF_ARM64_COUNT;
    }
}
""");
    }

    private static void GenerateInstructionOpcodes()
    {
        var macros = new Dictionary<string, (string[] Parameters, string Body)>(StringComparer.Ordinal);
        var x86DefinedSymbols = new HashSet<string>(
            ["TARGET_XARCH", "TARGET_X86", "TARGET_32BIT", "FEATURE_SIMD"], StringComparer.Ordinal);
        var x64DefinedSymbols = new HashSet<string>(
            ["TARGET_XARCH", "TARGET_AMD64", "TARGET_64BIT", "FEATURE_SIMD"], StringComparer.Ordinal);

        foreach (var line in File.ReadLines(@"Inputs\instrsxarch.h"))
        {
            var match = Regex.Match(line, @"^#define\s+(\w+)\(([^)]*)\)\s+(.+)$");
            if (match.Success)
            {
                macros.Add(match.Groups[1].Value,
                    (match.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries), match.Groups[3].Value));
            }
        }

        var tables = new StringBuilder();
        (string Name, int MinimumArity, int Column)[] layouts = [
            ("insCodes", 0, 3),
            ("insCodesACC", 4, 6),
            ("insCodesRR", 5, 7),
            ("insCodesRM", 3, 5),
            ("insCodesMI", 2, 4),
            ("insCodesMR", 1, 3),
        ];

        foreach (var (name, minimumArity, column) in layouts)
        {
            var entries = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
            {
                if (!inputFile.Equals(@"Inputs\instrsxarch.h", StringComparison.Ordinal))
                {
                    return;
                }

                var arity = prefix.Equals("INSTMUL(", StringComparison.Ordinal) ? 3 : prefix[4] - '0';
                var arguments = SplitOpcodeArguments(line);
                if ((arity < 0) || (arity > 5) || (arguments.Length != Math.Max(1, arity) + 7))
                {
                    ThrowInvalidDataException($"Invalid opcode table entry: '{line}'");
                }

                // Native tables are prefixes of instruction order, not padded arrays:
                // e.g. insCodesRR includes INST5 only, while insCodes includes INST0 too.
                if (arity >= minimumArity)
                {
                    var opcode = ExpandOpcode(arguments[column], macros);
                    var expression = $"unchecked((ulong)({opcode}))";
                    _ = builder.AppendLine(CultureInfo.InvariantCulture,
                        $"        {expression}, // INS_{arguments[0]}");
                }
            });

            var x86Entries = GetActivePreprocessorLines(entries.ToString(), x86DefinedSymbols);
            var x64Entries = GetActivePreprocessorLines(entries.ToString(), x64DefinedSymbols);

            _ = tables.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<ulong> {name}X86 => [");
            _ = tables.Append(x86Entries);
            _ = tables.AppendLine("    ];");
            _ = tables.AppendLine();

            _ = tables.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<ulong> {name}X64 => [");
            _ = tables.Append(x64Entries);
            _ = tables.AppendLine("    ];");
            _ = tables.AppendLine();

            _ = tables.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<ulong> {name}");
            _ = tables.AppendLine("    {");
            _ = tables.AppendLine("        get");
            _ = tables.AppendLine("        {");
            _ = tables.AppendLine("            if (Configuration.TARGET_X86)");
            _ = tables.AppendLine("            {");
            _ = tables.AppendLine(CultureInfo.InvariantCulture, $"                return {name}X86;");
            _ = tables.AppendLine("            }");
            _ = tables.AppendLine();
            _ = tables.AppendLine("            if (Configuration.TARGET_AMD64)");
            _ = tables.AppendLine("            {");
            _ = tables.AppendLine(CultureInfo.InvariantCulture, $"                return {name}X64;");
            _ = tables.AppendLine("            }");
            _ = tables.AppendLine();
            _ = tables.AppendLine("            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.XarchOpcodeTableIsNotAvailableForThisTarget);");
            _ = tables.AppendLine("            return default;");
            _ = tables.AppendLine("        }");
            _ = tables.AppendLine("    }");
            _ = tables.AppendLine();
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\emitxarch");
        File.WriteAllText(@"Outputs\jit\emitxarch\Globals.InstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class Globals
{
{{tables}}
}
""");

        GenerateSveInstructionOpcodes();
        GenerateArm64InstructionOpcodes();
        GenerateArmInstructionOpcodes();
        GenerateRiscVInstructionOpcodes();
    }

    private static void GenerateRiscVInstructionOpcodes()
    {
        // Treat the native target symbol as defined so its include guard is not emitted into the universal table.
        ReadOnlySpan<string> prefixes = ["INST(", "TARGET_RISCV64("];
        var opcodes = ProcessMacroBasedFile(@"Inputs\instrsriscv64.h", prefixes, (builder, inputFile, line, prefix, parts) =>
        {
            var arguments = SplitOpcodeArguments(line);
            if (arguments.Length != 4)
            {
                ThrowInvalidDataException($"Invalid RISC-V opcode table entry: '{line}'");
            }

            var opcode = arguments[3].Trim();
            if (opcode == "BAD_CODE")
            {
                opcode = "Globals.BAD_CODE";
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        unchecked((uint)({opcode})), // INS_{arguments[0].Trim()}");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\emitriscv64");
        File.WriteAllText(@"Outputs\jit\emitriscv64\Emitter.InstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
    private static ReadOnlySpan<uint> insCodesRiscV64 => [
{{opcodes}}    ];
}
""");
    }

    private static void GenerateLoongArchInstructionOpcodes()
    {
        var codes = ProcessMacroBasedFile(@"Inputs\instrsloongarch64.h", "INST(", (builder, inputFile, line, prefix, parts) =>
        {
            var arguments = SplitOpcodeArguments(line);
            if (arguments.Length != 6)
            {
                ThrowInvalidDataException($"Invalid LoongArch64 instruction table entry: '{line}'");
            }

            var code = arguments[3].Trim();
            if (code == "BAD_CODE")
            {
                code = "Globals.BAD_CODE";
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        unchecked((uint)({code})), // INS_{arguments[0].Trim()}");
        }, includeAllConditionalBranches: true);
        var masks = ProcessMacroBasedFile(@"Inputs\instrsloongarch64.h", "INST(", (builder, inputFile, line, prefix, parts) =>
        {
            var arguments = SplitOpcodeArguments(line);
            if (arguments.Length != 6)
            {
                ThrowInvalidDataException($"Invalid LoongArch64 instruction table entry: '{line}'");
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        unchecked((uint)({arguments[4].Trim()})), // INS_{arguments[0].Trim()}");
        }, includeAllConditionalBranches: true);
        var formats = ProcessMacroBasedFile(@"Inputs\instrsloongarch64.h", "INST(", (builder, inputFile, line, prefix, parts) =>
        {
            var arguments = SplitOpcodeArguments(line);
            if (arguments.Length != 6)
            {
                ThrowInvalidDataException($"Invalid LoongArch64 instruction table entry: '{line}'");
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        insDisasmFmt.{arguments[5].Trim()}, // INS_{arguments[0].Trim()}");
        }, includeAllConditionalBranches: true);

        _ = Directory.CreateDirectory(@"Outputs\jit\emitloongarch64");
        File.WriteAllText(@"Outputs\jit\emitloongarch64\Emitter.InstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
    private static ReadOnlySpan<uint> insCodesLoongArch64 => [
{{codes}}    ];

    private static ReadOnlySpan<uint> insMasksLoongArch64 => [
{{masks}}    ];

    private static ReadOnlySpan<insDisasmFmt> insDisasmFormatsLoongArch64 => [
{{formats}}    ];
}
""");
    }

        private static void GenerateWasmInstructionOpcodes()
    {
        var instructionRows = new List<(string Opcode, string Prefix, string Format, string Name)>();
        _ = ProcessInstrs((builder, inputFile, line, prefix, parts) =>
        {
            if (inputFile.Equals(@"Inputs\instrswasm.h", StringComparison.Ordinal))
            {
                var isPrefixed = prefix.Equals("INST2(", StringComparison.Ordinal);
                var expectedArity = isPrefixed ? 6 : 5;
                if (parts.Length != expectedArity)
                {
                    ThrowInvalidDataException($"Invalid Wasm opcode table entry: '{line}'");
                }

                var name = $"INS_{parts[0].Trim()}";
                instructionRows.Add((
                    parts[isPrefixed ? 5 : 4].Trim(),
                    isPrefixed ? parts[4].Trim() : "0",
                    parts[3].Trim(),
                    name));
            }
        });

        var opcodes = new StringBuilder();
        var prefixes = new StringBuilder();
        var formats = new StringBuilder();
        foreach (var (opcode, prefix, format, name) in instructionRows)
        {
            _ = opcodes.AppendLine(CultureInfo.InvariantCulture,
                $"        unchecked((uint)({(opcode == "BAD_CODE" ? "Globals.BAD_CODE" : opcode)})), // {name}");
            _ = prefixes.AppendLine(CultureInfo.InvariantCulture,
                $"        unchecked((byte)({prefix})), // {name}");
            _ = formats.AppendLine(CultureInfo.InvariantCulture,
                $"        insFormat.{GetInstructionFormatIdentifier("WASM", format)}, // {name}");
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\emitwasm");
        File.WriteAllText(@"Outputs\jit\emitwasm\Emitter.InstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
    private static ReadOnlySpan<uint> s_wasmOpcodes => [
{{opcodes}}    ];

    private static ReadOnlySpan<byte> s_wasmOpcodePrefixes => [
{{prefixes}}    ];

    private static ReadOnlySpan<insFormat> s_wasmInstructionFormats => [
{{formats}}    ];

}

""");
    }

    private static void GenerateArm64InstructionOpcodes()
    {
        const string inputFile = @"Inputs\instrsarm64.h";
        ReadOnlySpan<string> prefixes = [
            "INST1(", "INST2(", "INST3(", "INST4(", "INST5(", "INST6(", "INST9(",
        ];
        var definedSymbols = new HashSet<string>(["TARGET_ARM64", "TARGET_ARMARCH", "TARGET_64BIT"], StringComparer.Ordinal);
        var tables = new StringBuilder();

        for (var encoding = 1; encoding <= 9; encoding++)
        {
            var previousArity = 9;
            var entries = ProcessMacroBasedFile(inputFile, prefixes, (builder, file, line, prefix, parts) =>
            {
                var arity = int.Parse(prefix.AsSpan(4, prefix.Length - 5), NumberStyles.None,
                    CultureInfo.InvariantCulture);
                var arguments = SplitOpcodeArguments(line);
                if (arguments.Length != arity + 4)
                {
                    ThrowInvalidDataException($"Invalid ARM64 opcode table entry: '{line}'");
                }

                // Filtering must leave an instruction-order prefix, since the native
                // selector indexes every encoding array directly by instruction.
                if (arity > previousArity)
                {
                    ThrowInvalidDataException($"ARM64 opcode arity is not descending: '{line}'");
                }
                previousArity = arity;

                if (arity >= encoding)
                {
                    var opcode = arguments[3 + encoding];
                    _ = builder.AppendLine(CultureInfo.InvariantCulture,
                        $"        unchecked((uint)({opcode})), // INS_{arguments[0]}");
                }
            });
            var activeEntries = GetActivePreprocessorLines(entries.ToString(), definedSymbols);

            _ = tables.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<uint> ordinaryInsCodes{encoding}_ARM64 => [");
            _ = tables.Append(activeEntries);
            _ = tables.AppendLine("    ];");
            _ = tables.AppendLine();
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\emitarm64");
        File.WriteAllText(@"Outputs\jit\emitarm64\Emitter.InstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
{{tables}}
}
""");
    }

    private static void GenerateArmInstructionOpcodes()
    {
        const string inputFile = @"Inputs\instrsarm.h";
        ReadOnlySpan<string> prefixes = [
            "INST1(", "INST2(", "INST3(", "INST4(", "INST5(", "INST6(", "INST8(", "INST9(",
        ];
        var definedSymbols = new HashSet<string>(["TARGET_ARM", "TARGET_ARMARCH", "TARGET_32BIT"], StringComparer.Ordinal);
        var tables = new StringBuilder();

        for (var encoding = 1; encoding <= 9; encoding++)
        {
            var previousArity = 9;
            var entries = ProcessMacroBasedFile(inputFile, prefixes, (builder, file, line, prefix, parts) =>
            {
                var arity = int.Parse(prefix.AsSpan(4, prefix.Length - 5), NumberStyles.None,
                    CultureInfo.InvariantCulture);
                var arguments = SplitOpcodeArguments(line);
                if (arguments.Length != arity + 5)
                {
                    ThrowInvalidDataException($"Invalid ARM opcode table entry: '{line}'");
                }

                // Filtering must leave an instruction-order prefix, since the native
                // selector indexes every encoding array directly by instruction.
                if (arity > previousArity)
                {
                    ThrowInvalidDataException($"ARM opcode arity is not descending: '{line}'");
                }
                previousArity = arity;

                if (arity >= encoding)
                {
                    var opcode = arguments[4 + encoding];
                    _ = builder.AppendLine(CultureInfo.InvariantCulture,
                        $"        unchecked((uint)({opcode})), // INS_{arguments[0]}");
                }
            });
            var activeEntries = GetActivePreprocessorLines(entries.ToString(), definedSymbols);

            _ = tables.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<uint> ordinaryInsCodes{encoding}_ARM => [");
            _ = tables.Append(activeEntries);
            _ = tables.AppendLine("    ];");
            _ = tables.AppendLine();
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\emitarm");
        File.WriteAllText(@"Outputs\jit\emitarm\Emitter.InstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
{{tables}}
}
""");
    }

        private static void GenerateSveInstructionOpcodes()
    {
        const string inputFile = @"Inputs\instrsarm64sve.h";
        ReadOnlySpan<string> prefixes = [
            "INST1(", "INST2(", "INST3(", "INST4(", "INST5(", "INST6(",
            "INST7(", "INST8(", "INST9(", "INST11(", "INST13(",
        ];
        var definedSymbols = new HashSet<string>(["TARGET_ARM64", "TARGET_ARMARCH", "TARGET_64BIT"], StringComparer.Ordinal);
        var tables = new StringBuilder();

        for (var encoding = 1; encoding <= 13; encoding++)
        {
            var previousArity = 13;
            var entries = ProcessMacroBasedFile(inputFile, prefixes, (builder, file, line, prefix, parts) =>
            {
                var arity = int.Parse(prefix.AsSpan(4, prefix.Length - 5), NumberStyles.None,
                    CultureInfo.InvariantCulture);
                var arguments = SplitOpcodeArguments(line);
                if (arguments.Length != arity + 4)
                {
                    ThrowInvalidDataException($"Invalid SVE opcode table entry: '{line}'");
                }

                // Each native encoding array is an instruction-order prefix. Increasing
                // arity would break indexing by ins - INS_sve_invalid after filtering.
                if (arity > previousArity)
                {
                    ThrowInvalidDataException($"SVE opcode arity is not descending: '{line}'");
                }
                previousArity = arity;

                if (arity >= encoding)
                {
                    var opcode = arguments[3 + encoding];
                    _ = builder.AppendLine(CultureInfo.InvariantCulture,
                        $"        unchecked((uint)({opcode})), // INS_sve_{arguments[0]}");
                }
            });
            var activeEntries = GetActivePreprocessorLines(entries.ToString(), definedSymbols);

            _ = tables.AppendLine(CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<uint> insCodes{encoding}_ARM64 => [");
            _ = tables.Append(activeEntries);
            _ = tables.AppendLine("    ];");
            _ = tables.AppendLine();
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\emitarm64");
        File.WriteAllText(@"Outputs\jit\emitarm64\Emitter.SveInstructionOpcodes.generated.cs", $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Emitter
{
{{tables}}
}
""");
    }

    private static string[] SplitOpcodeArguments(string invocation)
    {
        var arguments = new List<string>();
        var start = invocation.IndexOf('(', StringComparison.Ordinal) + 1;
        var depth = 0;
        var quoted = false;

        for (var index = start; index < invocation.Length; index++)
        {
            var c = invocation[index];
            if ((c == '"') && ((index == 0) || (invocation[index - 1] != '\\')))
            {
                quoted = !quoted;
            }
            if (quoted)
            {
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if ((c == ')') && (depth-- == 0))
            {
                arguments.Add(invocation[start..index].Trim());
                return [.. arguments];
            }
            else if ((c == ',') && (depth == 0))
            {
                arguments.Add(invocation[start..index].Trim());
                start = index + 1;
            }
        }

        ThrowInvalidDataException($"Unterminated opcode macro: '{invocation}'");
        return [];
    }

    private static string ExpandOpcode(string expression,
        Dictionary<string, (string[] Parameters, string Body)> macros)
    {
        expression = expression.Trim();
        if (Regex.IsMatch(expression, @"^(0[xX][0-9a-fA-F]+|[0-9]+)$"))
        {
            return expression;
        }
        if ((expression == "BAD_CODE") || expression.StartsWith('(', StringComparison.Ordinal))
        {
            return expression;
        }

        var opening = expression.IndexOf('(', StringComparison.Ordinal);
        if (opening < 0)
        {
            ThrowInvalidDataException($"Unknown opcode expression: '{expression}'");
            return default!;
        }

        if (!macros.TryGetValue(expression[..opening], out var macro))
        {
            ThrowInvalidDataException($"Unknown opcode expression: '{expression}'");
            return default!;
        }

        var arguments = SplitOpcodeArguments(expression);
        if (arguments.Length != macro.Parameters.Length)
        {
            ThrowInvalidDataException($"Invalid opcode macro arguments: '{expression}'");
        }

        var body = macro.Body;
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = ExpandOpcode(arguments[index], macros);
            body = Regex.Replace(body, $@"\b{Regex.Escape(macro.Parameters[index])}\b", _ => $"({argument})");
        }

        return ExpandOpcode(body, macros);
    }

    private static StringBuilder ReadNativeEnumBody(string inputFile, string enumName)
    {
        var input = File.ReadAllText(inputFile);
        var match = Regex.Match(input, $@"enum\s+{Regex.Escape(enumName)}\s*\{{(?<body>.*?)\}};", RegexOptions.Singleline);
        if (!match.Success)
        {
            ThrowInvalidDataException($"Could not find enum '{enumName}' in '{inputFile}'.");
        }

        var builder = new StringBuilder();
        foreach (var line in match.Groups["body"].Value.Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {line.Trim()}");
            }
        }

        return builder;
    }

    private static void GenerateNativeEnum(string inputFile, string enumName, string outputFile, bool isFlags)
    {
        var builder = ReadNativeEnumBody(inputFile, enumName);
        File.WriteAllText(outputFile, $$"""
// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.{{enumName}};
{{(isFlags ? "\nusing System;\n" : "")}}
namespace RyuJitSharp;

{{(isFlags ? "[Flags]\n" : "")}}public enum {{enumName}}
{
{{builder}}}
""");
    }

    private static void GenerateJitConfigValues()
    {
        const int FLAG_NONE = 0;

        const int FLAG_INTEGER = 1;
        const int FLAG_STRING = 2;
        const int FLAG_METHODSET = 3;
        const int FLAG_KIND_MASK = 0b11;

        const int FLAG_DEBUG = 4;
        const int FLAG_OPT = 8;
        const int FLAG_RELEASE = 12;
        const int FLAG_DEFINE_MASK = 0b1100;

        string[] prefixes = [
            "CONFIG_INTEGER(", "CONFIG_STRING(", "CONFIG_METHODSET(",
            "OPT_CONFIG_INTEGER(", "OPT_CONFIG_STRING(", "OPT_CONFIG_METHODSET(",
            "RELEASE_CONFIG_INTEGER(", "RELEASE_CONFIG_STRING(", "RELEASE_CONFIG_METHODSET("
        ];

        var lastFlags = FLAG_NONE;
        var inputLines = File.ReadAllLines(@"Inputs\jitconfigvalues.h");
        var debugFieldBuilder = new StringBuilder();
        var lastDebugFieldFlags = FLAG_NONE;

        var fieldBuilder = ProcessConfigValues((builder, inputFile, line, prefix, parts) => {
            var expectedPartCount = prefix.EndsWith("CONFIG_INTEGER(", StringComparison.Ordinal) ? 3 : 2;

            if (parts.Length != expectedPartCount)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var flags = GetFlagsForPrefix(prefix);
            var isDebugConfig = (flags & FLAG_DEFINE_MASK) is FLAG_DEBUG or FLAG_OPT;
            if (isDebugConfig)
            {
                flags &= ~FLAG_DEFINE_MASK;
            }
            var type = GetTypeForFlags(flags);

            var fieldName = GetFieldName(name);
            if (isDebugConfig)
            {
                EmitIfdefWhereRequired(debugFieldBuilder, flags, lastDebugFieldFlags);
                var debugFieldType = type == "MethodSet" ? "JitConfigValues.MethodSet" : type;
                _ = debugFieldBuilder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"            internal {debugFieldType} _{fieldName};");
                lastDebugFieldFlags = flags;
            }
            else
            {
                EmitIfdefWhereRequired(builder, flags, lastFlags);
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private {type} _{fieldName};");
                lastFlags = flags;
            }
        });

        EmitIfdefWhereRequired(fieldBuilder, FLAG_NONE, lastFlags);
        lastFlags = FLAG_NONE;
        EmitIfdefWhereRequired(debugFieldBuilder, FLAG_NONE, lastDebugFieldFlags);
        lastDebugFieldFlags = FLAG_NONE;

        var sidecarFieldGroups = GetJitConfigSidecarFieldGroups(fieldBuilder);
        var sidecarGroups = sidecarFieldGroups.Values
            .SelectMany(static groups => groups)
            .Distinct()
            .OrderBy(static group => group.ConfigurationProperty, StringComparer.Ordinal)
            .ToArray();
        var sidecarFieldBuilders = sidecarGroups.ToDictionary(
            static group => group,
            static _ => new StringBuilder());
        fieldBuilder = MoveJitConfigSidecarFields(fieldBuilder, sidecarFieldGroups, sidecarFieldBuilders);

        var propertyBuilder = ProcessConfigValues((builder, inputFile, line, prefix, parts) => {
            var expectedPartCount = prefix.EndsWith("CONFIG_INTEGER(", StringComparison.Ordinal) ? 3 : 2;

            if (parts.Length != expectedPartCount)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var flags = GetFlagsForPrefix(prefix);
            var isDebugConfig = (flags & FLAG_DEFINE_MASK) is FLAG_DEBUG or FLAG_OPT;
            if (isDebugConfig)
            {
                flags &= ~FLAG_DEFINE_MASK;
            }
            var type = GetTypeForFlags(flags);

            EmitIfdefWhereRequired(builder, flags, lastFlags);

            var fieldName = GetFieldName(name);
            if (isDebugConfig)
            {
                var propertyName = name.ToString();
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public {type} {propertyName}");
                _ = builder.AppendLine("    {");
                _ = builder.AppendLine("        get");
                _ = builder.AppendLine("        {");
                _ = builder.AppendLine("            if (Configuration.DEBUG)");
                _ = builder.AppendLine("            {");
                _ = builder.AppendLine("                var debugData = _configurationData?._debugData;");
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"                return debugData is null ? default! : debugData._{fieldName};");
                _ = builder.AppendLine("            }");
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.JitConfigValueIsOnlyAvailableInDebugBuilds, Configuration.DETAILED_FATAL_ERROR_MESSAGES ? \"{propertyName}\" : default);");
                _ = builder.AppendLine("            return default!;");
                _ = builder.AppendLine("        }");
                _ = builder.AppendLine("    }");
            }
            else
            {
                var field = GetJitConfigFieldAccess(fieldName, sidecarFieldGroups);
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public {type} {name} => {field};");
            }

            lastFlags = flags;
        });

        EmitIfdefWhereRequired(propertyBuilder, FLAG_NONE, lastFlags);
        lastFlags = FLAG_NONE;

        var destroyBuilder = ProcessConfigValues((builder, inputFile, line, prefix, parts) => {
            var expectedPartCount = prefix.EndsWith("CONFIG_INTEGER(", StringComparison.Ordinal) ? 3 : 2;

            if (parts.Length != expectedPartCount)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var flags = GetFlagsForPrefix(prefix);
            var kind = flags & FLAG_KIND_MASK;
            var configName = parts[0].AsSpan().Trim();
            var isDebugConfig = (flags & FLAG_DEFINE_MASK) is FLAG_DEBUG or FLAG_OPT;
            if (isDebugConfig)
            {
                flags &= ~FLAG_DEFINE_MASK;
            }

            EmitIfdefWhereRequired(builder, flags, lastFlags);

            var name = GetFieldName(configName);
            var needsDebugCleanup = isDebugConfig && (kind != FLAG_INTEGER);
            var field = GetJitConfigFieldStorageAccess(name, isDebugConfig, sidecarFieldGroups);
            if (needsDebugCleanup)
            {
                _ = builder.AppendLine("        if (Configuration.DEBUG)");
                _ = builder.AppendLine("        {");
            }

            if (kind == FLAG_INTEGER)
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        // {field} = unchecked((int)(0xCDCDCDCD));");
            }
            else if (kind == FLAG_STRING)
            {
                var indent = needsDebugCleanup ? "            " : "        ";
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}jitHost->freeStringConfigValue({field});");
            }
            else
            {
                Debug.Assert(kind == FLAG_METHODSET);
                var indent = needsDebugCleanup ? "            " : "        ";
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{field}.destroy(jitHost);");
            }

            if (needsDebugCleanup)
            {
                _ = builder.AppendLine("        }");
            }

            lastFlags = flags;
        });

        EmitIfdefWhereRequired(destroyBuilder, FLAG_NONE, lastFlags);
        lastFlags = FLAG_NONE;

        var initializeBuilder = ProcessConfigValues((builder, inputFile, line, prefix, parts) => {
            var expectedPartCount = prefix.EndsWith("CONFIG_INTEGER(", StringComparison.Ordinal) ? 3 : 2;

            if (parts.Length != expectedPartCount)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var configName = parts[0].AsSpan().Trim();
            var flags = GetFlagsForPrefix(prefix);
            var isDebugConfig = (flags & FLAG_DEFINE_MASK) is FLAG_DEBUG or FLAG_OPT;
            if (isDebugConfig)
            {
                flags &= ~FLAG_DEFINE_MASK;
            }
            var kind = flags & FLAG_KIND_MASK;

            EmitIfdefWhereRequired(builder, flags, lastFlags);

            var name = GetFieldName(configName);
            var field = GetJitConfigFieldStorageAccess(name, isDebugConfig, sidecarFieldGroups);
            var key = parts[1].AsSpan().Trim();
            var indent = isDebugConfig ? "            " : "        ";
            var nestedIndent = indent + "    ";

            if (isDebugConfig)
            {
                _ = builder.AppendLine("        if (Configuration.DEBUG)");
                _ = builder.AppendLine("        {");
            }

            if (kind == FLAG_INTEGER)
            {
                var value = parts[2].AsSpan().Trim();

                if (name.Equals("jitAlignLoops", StringComparison.Ordinal))
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}if (Configuration.FEATURE_LOOP_ALIGN)");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{{");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture,
                        $"{nestedIndent}{field} = jitHost->getIntConfigValue((byte*)(Unsafe.AsPointer(in MemoryMarshal.GetReference({key}u8))), {value});");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}}}");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}else");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{{");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{nestedIndent}{field} = 0;");
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}}}");
                }
                else if (value.Equals("0xffffffff", StringComparison.OrdinalIgnoreCase))
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{field} = jitHost->getIntConfigValue((byte*)(Unsafe.AsPointer(in MemoryMarshal.GetReference({key}u8))), unchecked((int)({value})));");
                }
                else
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{field} = jitHost->getIntConfigValue((byte*)(Unsafe.AsPointer(in MemoryMarshal.GetReference({key}u8))), {value});");
                }
            }
            else if (kind == FLAG_STRING)
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{field} = jitHost->getStringConfigValue((byte*)(Unsafe.AsPointer(in MemoryMarshal.GetReference({key}u8))));");
            }
            else
            {
                Debug.Assert(kind == FLAG_METHODSET);
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}var {name}Value = jitHost->getStringConfigValue((byte*)(Unsafe.AsPointer(in MemoryMarshal.GetReference({key}u8))));");
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{indent}{field} = new MethodSet({name}Value, jitHost);");
            }

            if (isDebugConfig)
            {
                _ = builder.AppendLine("        }");
            }

            lastFlags = flags;
        });

        EmitIfdefWhereRequired(initializeBuilder, FLAG_NONE, lastFlags);
        lastFlags = FLAG_NONE;

        fieldBuilder = RewriteJitConfigConditionalCompilation(fieldBuilder, includeAllTargetBranches: true,
            declarationKind: JitConfigDeclarationKind.Field);
        debugFieldBuilder = RewriteJitConfigConditionalCompilation(debugFieldBuilder, includeAllTargetBranches: true,
            declarationKind: JitConfigDeclarationKind.Field);
        propertyBuilder = RewriteJitConfigConditionalCompilation(propertyBuilder, includeAllTargetBranches: true,
            declarationKind: JitConfigDeclarationKind.Property);
        destroyBuilder = RewriteJitConfigConditionalCompilation(destroyBuilder, includeAllTargetBranches: false);
        initializeBuilder = RewriteJitConfigConditionalCompilation(initializeBuilder, includeAllTargetBranches: false);
        destroyBuilder = MergeAdjacentDebugGuardBlocks(destroyBuilder);
        initializeBuilder = MergeAdjacentDebugGuardBlocks(initializeBuilder);

        var sidecarTypeBuilder = new StringBuilder();
        var configurationDataFieldBuilder = new StringBuilder();
        _ = configurationDataFieldBuilder.AppendLine(
            "        internal Compiler.DebugData.JitConfigValuesData? _debugData;");
        foreach (var group in sidecarGroups)
        {
            _ = sidecarTypeBuilder.AppendLine(CultureInfo.InvariantCulture, $"    internal sealed class {group.TypeName}");
            _ = sidecarTypeBuilder.AppendLine("    {");
            _ = sidecarTypeBuilder.Append(sidecarFieldBuilders[group]);
            _ = sidecarTypeBuilder.AppendLine("    }");
            _ = sidecarTypeBuilder.AppendLine();
            _ = configurationDataFieldBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"        internal {group.TypeName}? {group.DataFieldName};");
        }

        var configurationDataInitializationBuilder = new StringBuilder();
        var configurationDataConditions = sidecarGroups
            .Select(static group => group.ConfigurationProperty)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static condition => condition, StringComparer.Ordinal)
            .ToArray();
        if (configurationDataConditions.Length != 0)
        {
            _ = configurationDataInitializationBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"        if (Configuration.DEBUG || {string.Join(" || ", configurationDataConditions)})");
            _ = configurationDataInitializationBuilder.AppendLine("        {");
            _ = configurationDataInitializationBuilder.AppendLine("            _configurationData = new ConfigurationData();");
            _ = configurationDataInitializationBuilder.AppendLine("            if (Configuration.DEBUG)");
            _ = configurationDataInitializationBuilder.AppendLine("            {");
            _ = configurationDataInitializationBuilder.AppendLine(
                "                _configurationData._debugData = new Compiler.DebugData.JitConfigValuesData();");
            _ = configurationDataInitializationBuilder.AppendLine("            }");
            foreach (var group in sidecarGroups)
            {
                _ = configurationDataInitializationBuilder.AppendLine(CultureInfo.InvariantCulture,
                    $"            if ({group.ConfigurationProperty})");
                _ = configurationDataInitializationBuilder.AppendLine("            {");
                _ = configurationDataInitializationBuilder.AppendLine(CultureInfo.InvariantCulture,
                    $"                _configurationData.{group.DataFieldName} = new {group.TypeName}();");
                _ = configurationDataInitializationBuilder.AppendLine("            }");
            }
            _ = configurationDataInitializationBuilder.AppendLine("        }");
        }
        else
        {
            _ = configurationDataInitializationBuilder.AppendLine("        if (Configuration.DEBUG)");
            _ = configurationDataInitializationBuilder.AppendLine("        {");
            _ = configurationDataInitializationBuilder.AppendLine("            _configurationData = new ConfigurationData();");
            _ = configurationDataInitializationBuilder.AppendLine(
                "            _configurationData._debugData = new Compiler.DebugData.JitConfigValuesData();");
            _ = configurationDataInitializationBuilder.AppendLine("        }");
        }

        _ = Directory.CreateDirectory(@"Outputs\jit\jitconfig");

        File.WriteAllText(@"Outputs\jit\jitconfig\JitConfigValues.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

#nullable enable annotations

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RyuJitSharp;

public partial class Compiler
{
    internal sealed partial class DebugData
    {
        internal sealed class JitConfigValuesData
        {
{{debugFieldBuilder}}            internal JitConfigValuesData Clone() => (JitConfigValuesData)MemberwiseClone();
        }
    }
}

public partial struct JitConfigValues
{
    private ConfigurationData? _configurationData;

{{fieldBuilder}}
{{sidecarTypeBuilder}}
    private sealed class ConfigurationData
    {
{{configurationDataFieldBuilder}}        internal ConfigurationData Clone() => (ConfigurationData)MemberwiseClone();
    }

{{propertyBuilder}}
    internal Compiler.DebugData.JitConfigValuesData getDebugDataForWrite()
    {
        var configurationData = _configurationData?.Clone() ?? new ConfigurationData();
        var debugData = configurationData._debugData;
        if (debugData is null)
        {
            debugData = new Compiler.DebugData.JitConfigValuesData();
        }
        else
        {
            debugData = debugData.Clone();
        }
        configurationData._debugData = debugData;
        _configurationData = configurationData;
        return debugData;
    }

    public unsafe void destroy(ICorJitHost* jitHost)
    {
        if (!_isInitialized)
        {
            return;
        }

{{destroyBuilder}}        _isInitialized = false;
    }

    public unsafe void initialize(ICorJitHost* jitHost)
    {
        assert(!_isInitialized);

{{configurationDataInitializationBuilder}}
{{initializeBuilder}}        _isInitialized = true;
    }
}
""");

        StringBuilder ProcessConfigValues(Action<StringBuilder, string, string, string, string[]> callback)
        {
            return ProcessMacroBasedFile(
                @"Inputs\jitconfigvalues.h", inputLines, prefixes, callback,
                ResetConditionalConfigScope, ResetConditionalConfigScope);
        }

        void ResetConditionalConfigScope(StringBuilder builder)
        {
            // Config guards must not span preprocessor regions emitted by the input parser.
            EmitIfdefWhereRequired(builder, FLAG_NONE, lastFlags);
            lastFlags = FLAG_NONE;
        }

        static void EmitIfdefWhereRequired(StringBuilder builder, int flags, int lastFlags)
        {
            var define = flags & FLAG_DEFINE_MASK;
            var lastDefine = lastFlags & FLAG_DEFINE_MASK;

            if (define != lastDefine)
            {
                if (lastDefine is not FLAG_NONE and not FLAG_RELEASE)
                {
                    _ = builder.AppendLine("#endif");
                }

                if (define == FLAG_DEBUG)
                {
                    _ = builder.AppendLine("#if DEBUG");
                }
                else if (define == FLAG_OPT)
                {
                    _ = builder.AppendLine("#if OPT_CONFIG");
                }
                else
                {
                    Debug.Assert(define is FLAG_NONE or FLAG_RELEASE);
                }
            }
        }

        static string GetFieldName(ReadOnlySpan<char> name)
        {
            return $"{char.ToLower(name[0], CultureInfo.InvariantCulture)}{name[1..]}";
        }

        static int GetFlagsForPrefix(string prefix)
        {
            var kind = FLAG_NONE;

            if (prefix.EndsWith("CONFIG_INTEGER(", StringComparison.Ordinal))
            {
                kind |= FLAG_INTEGER;
            }
            else if (prefix.EndsWith("CONFIG_STRING(", StringComparison.Ordinal))
            {
                kind |= FLAG_STRING;
            }
            else if (prefix.EndsWith("CONFIG_METHODSET(", StringComparison.Ordinal))
            {
                kind |= FLAG_METHODSET;
            }
            else
            {
                ThrowInvalidOperationException($"Unexpected prefix: '{prefix}'");
            }

            if (prefix.StartsWith("CONFIG_", StringComparison.Ordinal))
            {
                kind |= FLAG_DEBUG;
            }
            else if (prefix.StartsWith("OPT_CONFIG_", StringComparison.Ordinal))
            {
                kind |= FLAG_OPT;
            }
            else if (prefix.StartsWith("RELEASE_CONFIG_", StringComparison.Ordinal))
            {
                kind |= FLAG_RELEASE;
            }
            else
            {
                ThrowInvalidOperationException($"Unexpected prefix: '{prefix}'");
            }

            return kind;
        }

        static string GetTypeForFlags(int flags)
        {
            var kind = flags & FLAG_KIND_MASK;

            if (kind == FLAG_INTEGER)
            {
                return "int";
            }

            if (kind == FLAG_STRING)
            {
                return "unsafe byte*";
            }

            if (kind == FLAG_METHODSET)
            {
                return "MethodSet";
            }

            ThrowInvalidOperationException($"Unexpected kind: '{kind}'");
            return default!;
        }
    }

    private static StringBuilder MergeAdjacentDebugGuardBlocks(StringBuilder input)
    {
        var lines = input.ToString().Split(Environment.NewLine, StringSplitOptions.None);
        var mergedLines = MergeAdjacentDebugGuardBlocks(lines);

        return new StringBuilder(string.Join(Environment.NewLine, mergedLines));
    }

    private static List<string> MergeAdjacentDebugGuardBlocks(IReadOnlyList<string> lines)
    {
        var outputLines = new List<string>(lines.Count);

        for (var lineIndex = 0; lineIndex < lines.Count;)
        {
            if (!TryGetDebugGuardBlock(lineIndex, out var indentation, out var openBraceLine, out var closeBraceLine))
            {
                outputLines.Add(lines[lineIndex]);
                lineIndex++;
                continue;
            }

            var bodyLines = new List<string>();
            AddBodyLines(bodyLines, openBraceLine, closeBraceLine);

            var groupCloseBraceLine = closeBraceLine;
            while (true)
            {
                var nextGuardLine = groupCloseBraceLine + 1;
                while ((nextGuardLine < lines.Count) && string.IsNullOrWhiteSpace(lines[nextGuardLine]))
                {
                    nextGuardLine++;
                }

                if (!TryGetDebugGuardBlock(nextGuardLine, out var nextIndentation, out var nextOpenBraceLine, out var nextCloseBraceLine) ||
                    !string.Equals(indentation, nextIndentation, StringComparison.Ordinal))
                {
                    break;
                }

                for (var gapLine = groupCloseBraceLine + 1; gapLine < nextGuardLine; gapLine++)
                {
                    bodyLines.Add(lines[gapLine]);
                }

                AddBodyLines(bodyLines, nextOpenBraceLine, nextCloseBraceLine);
                groupCloseBraceLine = nextCloseBraceLine;
            }

            outputLines.Add(lines[lineIndex]);
            outputLines.Add(lines[openBraceLine]);
            outputLines.AddRange(MergeAdjacentDebugGuardBlocks(bodyLines));
            outputLines.Add(lines[groupCloseBraceLine]);

            lineIndex = groupCloseBraceLine + 1;
        }

        return outputLines;

        void AddBodyLines(List<string> body, int openLine, int closeLine)
        {
            for (var bodyLine = openLine + 1; bodyLine < closeLine; bodyLine++)
            {
                body.Add(lines[bodyLine]);
            }
        }

        bool TryGetDebugGuardBlock(
            int startLine,
            out string indentation,
            out int openLine,
            out int closeLine)
        {
            indentation = "";
            openLine = -1;
            closeLine = -1;

            if ((startLine >= lines.Count) ||
                !string.Equals(lines[startLine].Trim(), "if (Configuration.DEBUG)", StringComparison.Ordinal))
            {
                return false;
            }

            indentation = lines[startLine][..(lines[startLine].Length - lines[startLine].TrimStart().Length)];
            openLine = startLine + 1;
            if ((openLine >= lines.Count) ||
                !string.Equals(lines[openLine].Trim(), "{", StringComparison.Ordinal))
            {
                ThrowInvalidDataException("A generated JitConfigValues Debug guard must have a block body.");
                return false;
            }

            var depth = 0;
            for (var currentLine = openLine; currentLine < lines.Count; currentLine++)
            {
                foreach (var character in lines[currentLine])
                {
                    if (character == '{')
                    {
                        depth++;
                    }
                    else if (character == '}')
                    {
                        depth--;
                    }
                }

                if (depth == 0)
                {
                    closeLine = currentLine;
                    return true;
                }
            }

            ThrowInvalidDataException("Unclosed generated JitConfigValues Debug guard.");
            return false;
        }
    }

    private enum JitConfigDeclarationKind
    {
        None,
        Field,
        Property,
    }

    private enum JitConfigConditionalKind
    {
        Other,
        Target,
        BuildConfiguration,
    }

    private readonly record struct JitConfigConditionalScope(
        JitConfigConditionalKind Kind,
        int GroupId,
        int BranchIndex);

    private readonly record struct JitConfigSidecarGroup(
        string ConfigurationProperty,
        string TypeName,
        string DataFieldName);

    private static Dictionary<string, JitConfigSidecarGroup[]> GetJitConfigSidecarFieldGroups(
        StringBuilder input)
    {
        var fieldsByGroup = new Dictionary<string, HashSet<JitConfigSidecarGroup>>(StringComparer.Ordinal);
        var commonFields = new HashSet<string>(StringComparer.Ordinal);
        var conditions = new Stack<string?>();

        using var reader = new StringReader(input.ToString());
        while (reader.ReadLine() is { } line)
        {
            var trimmedLine = line.AsSpan().Trim();
            if (!trimmedLine.StartsWith('#'))
            {
                if (!TryGetJitConfigDeclarationName(line, JitConfigDeclarationKind.Field, out var name))
                {
                    continue;
                }

                var fieldName = name[1..];
                var groups = conditions
                    .Where(static condition => condition is not null)
                    .SelectMany(static condition => GetJitConfigSidecarGroups(condition!))
                    .Distinct()
                    .ToArray();
                if (groups.Length == 0)
                {
                    _ = commonFields.Add(fieldName);
                    continue;
                }

                if (!fieldsByGroup.TryGetValue(fieldName, out var fieldGroups))
                {
                    fieldGroups = [];
                    fieldsByGroup.Add(fieldName, fieldGroups);
                }

                fieldGroups.UnionWith(groups);
                continue;
            }

            var directive = trimmedLine[1..].TrimStart();
            if (directive.StartsWith("if ", StringComparison.Ordinal))
            {
                conditions.Push(directive[3..].Trim().ToString());
            }
            else if (directive.StartsWith("ifdef ", StringComparison.Ordinal))
            {
                conditions.Push(directive[6..].Trim().ToString());
            }
            else if (directive.StartsWith("ifndef ", StringComparison.Ordinal))
            {
                conditions.Push($"!{directive[7..].Trim()}");
            }
            else if (directive.StartsWith("elif ", StringComparison.Ordinal))
            {
                if (conditions.Count == 0)
                {
                    ThrowInvalidDataException($"Unmatched JitConfigValues #elif directive: '{line}'");
                }

                _ = conditions.Pop();
                conditions.Push(directive[5..].Trim().ToString());
            }
            else if (directive.StartsWith("else", StringComparison.Ordinal))
            {
                if (conditions.Count == 0)
                {
                    ThrowInvalidDataException($"Unmatched JitConfigValues #else directive: '{line}'");
                }

                _ = conditions.Pop();
                conditions.Push(null);
            }
            else if (directive.StartsWith("endif", StringComparison.Ordinal))
            {
                if (conditions.Count == 0)
                {
                    ThrowInvalidDataException($"Unmatched JitConfigValues #endif directive: '{line}'");
                }

                _ = conditions.Pop();
            }
        }

        if (conditions.Count != 0)
        {
            ThrowInvalidDataException("Unclosed JitConfigValues conditional directive.");
        }

        foreach (var commonField in commonFields)
        {
            _ = fieldsByGroup.Remove(commonField);
        }

        return fieldsByGroup.ToDictionary(
            static pair => pair.Key,
            static pair => pair.Value.ToArray(),
            StringComparer.Ordinal);
    }

    private static IEnumerable<JitConfigSidecarGroup> GetJitConfigSidecarGroups(string condition)
    {
        foreach (Match match in Regex.Matches(condition, @"\b(?:TARGET|FEATURE)_[A-Za-z0-9_]+\b"))
        {
            var flag = match.Value;
            if (Regex.IsMatch(condition, $@"!\s*(?:defined\s*\(\s*)?{Regex.Escape(flag)}\b"))
            {
                continue;
            }

            var group = flag switch
            {
                "TARGET_AMD64" or "TARGET_X86" => new JitConfigSidecarGroup(
                    "Configuration.TARGET_XARCH",
                    "TargetXarchData",
                    "_targetXarchData"),
                _ when flag.StartsWith("TARGET_", StringComparison.Ordinal) => CreateJitConfigSidecarGroup(
                    flag,
                    "Target",
                    "_target"),
                _ => CreateJitConfigSidecarGroup(
                    flag,
                    "Feature",
                    "_feature"),
            };

            yield return group;
        }
    }

    private static JitConfigSidecarGroup CreateJitConfigSidecarGroup(
        string flag,
        string typePrefix,
        string dataFieldPrefix)
    {
        var flagName = flag[(flag.IndexOf('_', StringComparison.Ordinal) + 1)..];
        var suffix = flagName switch
        {
            "ARM64" => "Arm64",
            "ARMARCH" => "ArmArch",
            "RISCV64" => "RiscV64",
            "LOONGARCH64" => "LoongArch64",
            "WASM" => "Wasm",
            "SIMD" => "Simd",
            _ => string.Concat(flagName.Split('_', StringSplitOptions.RemoveEmptyEntries)
                .Select(static part => char.ToUpperInvariant(part[0]) + part[1..])),
        };

        var propertyName = flag.Equals("TARGET_AMD64", StringComparison.Ordinal) ||
                           flag.Equals("TARGET_X86", StringComparison.Ordinal)
            ? "Configuration.TARGET_XARCH"
            : $"Configuration.{flag}";
        var typeName = $"{typePrefix}{suffix}Data";
        var dataFieldName = $"{dataFieldPrefix}{suffix}Data";

        return new JitConfigSidecarGroup(propertyName, typeName, dataFieldName);
    }

    private static StringBuilder MoveJitConfigSidecarFields(
        StringBuilder input,
        IReadOnlyDictionary<string, JitConfigSidecarGroup[]> sidecarFieldGroups,
        Dictionary<JitConfigSidecarGroup, StringBuilder> sidecarFieldBuilders)
    {
        var output = new StringBuilder();
        var movedFields = new HashSet<string>(StringComparer.Ordinal);
        var movedFieldsByGroup = new Dictionary<JitConfigSidecarGroup, HashSet<string>>();

        using var reader = new StringReader(input.ToString());
        while (reader.ReadLine() is { } line)
        {
            if (!TryGetJitConfigDeclarationName(line, JitConfigDeclarationKind.Field, out var name))
            {
                _ = output.AppendLine(line);
                continue;
            }

            var fieldName = name[1..];
            if (!sidecarFieldGroups.TryGetValue(fieldName, out var groups))
            {
                _ = output.AppendLine(line);
                continue;
            }

            var declaration = Regex.Match(
                line,
                @"^\s*private\s+(?<type>.+?)\s+(?<name>_[A-Za-z0-9_]+);$",
                RegexOptions.CultureInvariant);
            if (!declaration.Success)
            {
                ThrowInvalidDataException($"Invalid JitConfigValues field declaration: '{line}'");
            }

            foreach (var group in groups)
            {
                if (!movedFieldsByGroup.TryGetValue(group, out var groupFields))
                {
                    groupFields = [];
                    movedFieldsByGroup.Add(group, groupFields);
                }

                if (!groupFields.Add(fieldName))
                {
                    continue;
                }

                var fieldBuilder = sidecarFieldBuilders[group];
                _ = fieldBuilder.AppendLine(CultureInfo.InvariantCulture,
                    $"        internal {declaration.Groups["type"].Value} {name};");
            }

            _ = movedFields.Add(fieldName);
        }

        var missingFields = sidecarFieldGroups.Keys.Except(movedFields, StringComparer.Ordinal).ToArray();
        if (missingFields.Length != 0)
        {
            ThrowInvalidDataException(
                $"JitConfigValues sidecar fields were not generated: {string.Join(", ", missingFields)}");
        }

        return output;
    }

    private static string GetJitConfigFieldAccess(
        string fieldName,
        IReadOnlyDictionary<string, JitConfigSidecarGroup[]> sidecarFieldGroups)
    {
        if (!sidecarFieldGroups.TryGetValue(fieldName, out var groups))
        {
            return $"_{fieldName}";
        }

        static string GetAccess(string name, JitConfigSidecarGroup group, int index)
        {
            return $"{group.ConfigurationProperty} && configurationData.{group.DataFieldName} is {{ }} sidecarData{index} ? sidecarData{index}._{name} : ";
        }

        var access = "default";
        for (var index = groups.Length - 1; index >= 0; index--)
        {
            access = $"{GetAccess(fieldName, groups[index], index)}{access}";
        }

        return $"_configurationData is {{ }} configurationData ? {access} : default";
    }

    private static string GetJitConfigFieldStorageAccess(
        string fieldName,
        bool isDebugConfig,
        IReadOnlyDictionary<string, JitConfigSidecarGroup[]> sidecarFieldGroups)
    {
        if (isDebugConfig)
        {
            return $"_configurationData!._debugData!._{fieldName}";
        }

        if (!sidecarFieldGroups.TryGetValue(fieldName, out var groups))
        {
            return $"_{fieldName}";
        }

        if (groups.Length != 1)
        {
            ThrowInvalidDataException(
                $"JitConfigValues field '{fieldName}' belongs to multiple sidecar groups and cannot be initialized unambiguously.");
        }

        return $"_configurationData!.{groups[0].DataFieldName}!._{fieldName}";
    }

    private static StringBuilder RewriteJitConfigConditionalCompilation(
        StringBuilder input,
        bool includeAllTargetBranches,
        JitConfigDeclarationKind declarationKind = JitConfigDeclarationKind.None)
    {
        var output = new StringBuilder();
        var conditionalScopes = new Stack<JitConfigConditionalScope>();
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        var runtimeDepth = 0;
        var runtimeConditionalDepth = 0;
        var nextConditionalGroupId = 0;

        using var reader = new StringReader(input.ToString());
        while (reader.ReadLine() is { } line)
        {
            var trimmedLine = line.AsSpan().Trim();
            if (!trimmedLine.StartsWith('#'))
            {
                AppendLine(line);
                continue;
            }

            var directive = trimmedLine[1..].TrimStart();
            if (directive.StartsWith("if ", StringComparison.Ordinal))
            {
                var condition = directive[3..].Trim().ToString();
                var kind = GetJitConfigConditionalKind(condition);
                conditionalScopes.Push(new JitConfigConditionalScope(
                    kind,
                    nextConditionalGroupId++,
                    BranchIndex: 0));
                if (kind is not JitConfigConditionalKind.Other)
                {
                    runtimeConditionalDepth++;
                }

                if ((kind is JitConfigConditionalKind.BuildConfiguration) &&
                    (declarationKind is not JitConfigDeclarationKind.None))
                {
                    continue;
                }

                if ((kind is JitConfigConditionalKind.Target) && includeAllTargetBranches)
                {
                    continue;
                }
                else if (kind is not JitConfigConditionalKind.Other)
                {
                    AppendRuntimeBranch("if", condition);
                    runtimeDepth++;
                }
                else
                {
                    AppendLine(line);
                }
                continue;
            }

            if (directive.StartsWith("elif ", StringComparison.Ordinal))
            {
                if (conditionalScopes.Count == 0)
                {
                    ThrowInvalidDataException($"Unmatched JitConfigValues #elif directive: '{line}'");
                }

                var scope = conditionalScopes.Peek();
                if ((scope.Kind is JitConfigConditionalKind.BuildConfiguration) &&
                    (declarationKind is not JitConfigDeclarationKind.None))
                {
                    continue;
                }

                if (((scope.Kind is JitConfigConditionalKind.Target) && !includeAllTargetBranches) ||
                    ((scope.Kind is JitConfigConditionalKind.BuildConfiguration) &&
                     (declarationKind is JitConfigDeclarationKind.None)))
                {
                    var condition = directive[5..].Trim().ToString();
                    runtimeDepth--;
                    AppendRuntimeBranch("else if", condition);
                    runtimeDepth++;
                }
                else if (scope.Kind is JitConfigConditionalKind.Other)
                {
                    AppendLine(line);
                    AdvanceConditionalArm();
                }
                continue;
            }

            if (directive.StartsWith("else", StringComparison.Ordinal))
            {
                if (conditionalScopes.Count == 0)
                {
                    ThrowInvalidDataException($"Unmatched JitConfigValues #else directive: '{line}'");
                }

                var scope = conditionalScopes.Peek();
                if ((scope.Kind is JitConfigConditionalKind.BuildConfiguration) &&
                    (declarationKind is not JitConfigDeclarationKind.None))
                {
                    continue;
                }

                if (((scope.Kind is JitConfigConditionalKind.Target) && !includeAllTargetBranches) ||
                    ((scope.Kind is JitConfigConditionalKind.BuildConfiguration) &&
                     (declarationKind is JitConfigDeclarationKind.None)))
                {
                    runtimeDepth--;
                    AppendRuntimeBranch("else", condition: null);
                    runtimeDepth++;
                }
                else if (scope.Kind is JitConfigConditionalKind.Other)
                {
                    AppendLine(line);
                    AdvanceConditionalArm();
                }
                continue;
            }

            if (directive.StartsWith("endif", StringComparison.Ordinal))
            {
                if (conditionalScopes.Count == 0)
                {
                    ThrowInvalidDataException($"Unmatched JitConfigValues #endif directive: '{line}'");
                }

                var scope = conditionalScopes.Pop();
                if (scope.Kind is not JitConfigConditionalKind.Other)
                {
                    runtimeConditionalDepth--;
                }

                if (((scope.Kind is JitConfigConditionalKind.Target) && !includeAllTargetBranches) ||
                    ((scope.Kind is JitConfigConditionalKind.BuildConfiguration) &&
                     (declarationKind is JitConfigDeclarationKind.None)))
                {
                    runtimeDepth--;
                    _ = output.AppendLine(CultureInfo.InvariantCulture,
                        $"{new string(' ', 8 + (4 * runtimeDepth))}}}");
                }
                else if (!((scope.Kind is JitConfigConditionalKind.BuildConfiguration) &&
                           (declarationKind is not JitConfigDeclarationKind.None)) &&
                         !((scope.Kind is JitConfigConditionalKind.Target) && includeAllTargetBranches))
                {
                    AppendLine(line);
                }
                continue;
            }

            AppendLine(line);
        }

        if (conditionalScopes.Count != 0)
        {
            ThrowInvalidDataException("Unclosed JitConfigValues conditional directive.");
        }

        return output;

        void AppendLine(string line)
        {
            if (declarationKind is not JitConfigDeclarationKind.None &&
                (runtimeConditionalDepth > 0) &&
                TryGetJitConfigDeclarationName(line, declarationKind, out var name))
            {
                var declaration = line.Trim();
                var compileTimeBranchPath = string.Join(
                    ",",
                    conditionalScopes
                        .Where(static scope => scope.Kind is JitConfigConditionalKind.Other)
                        .Reverse()
                        .Select(static scope => $"{scope.GroupId}:{scope.BranchIndex}"));
                var targetConditionalPath = string.Join(
                    ",",
                    conditionalScopes
                        .Where(static scope => scope.Kind is not JitConfigConditionalKind.Other)
                        .Reverse()
                        .Select(static scope => scope.GroupId));
                var declarationKey = $"{name}\0{targetConditionalPath}\0{compileTimeBranchPath}";
                if (declarations.TryGetValue(declarationKey, out var existingDeclaration))
                {
                    if (!existingDeclaration.Equals(declaration, StringComparison.Ordinal))
                    {
                        ThrowInvalidDataException(
                            $"Conflicting JitConfigValues {declarationKind} declarations for '{name}'.");
                    }
                    return;
                }

                declarations.Add(declarationKey, declaration);
            }

            if ((runtimeDepth > 0) && !string.IsNullOrWhiteSpace(line) &&
                !line.AsSpan().TrimStart().StartsWith('#'))
            {
                _ = output.Append(' ', 4 * runtimeDepth);
            }
            _ = output.AppendLine(line);
        }

        void AppendRuntimeBranch(string branch, string? condition)
        {
            var indent = new string(' ', 8 + (4 * runtimeDepth));
            if (branch is "if")
            {
                if (condition is null)
                {
                    ThrowInvalidDataException("A JitConfigValues runtime if requires a condition.");
                    return;
                }

                _ = output.Append(indent);
                _ = output.Append("if (");
                _ = output.Append(TranslateJitConfigCondition(condition));
                _ = output.AppendLine(")");
            }
            else if (branch is "else if")
            {
                if (condition is null)
                {
                    ThrowInvalidDataException("A JitConfigValues runtime else-if requires a condition.");
                    return;
                }

                _ = output.Append(indent);
                _ = output.AppendLine("}");
                _ = output.Append(indent);
                _ = output.Append("else if (");
                _ = output.Append(TranslateJitConfigCondition(condition));
                _ = output.AppendLine(")");
            }
            else
            {
                _ = output.Append(indent);
                _ = output.AppendLine("}");
                _ = output.Append(indent);
                _ = output.AppendLine("else");
            }

            _ = output.Append(indent);
            _ = output.AppendLine("{");
        }

        void AdvanceConditionalArm()
        {
            var scope = conditionalScopes.Pop();
            conditionalScopes.Push(scope with { BranchIndex = scope.BranchIndex + 1 });
        }
    }

    private static bool IsJitConfigTargetCondition(string condition)
    {
        return condition.Contains("TARGET_", StringComparison.Ordinal) ||
               condition.Contains("FEATURE_", StringComparison.Ordinal);
    }

    // OPT_CONFIG is Debug-only in RyuJitSharp.csproj, and native _DEBUG tracks DEBUG here.
    private static JitConfigConditionalKind GetJitConfigConditionalKind(string condition)
    {
        if (IsJitConfigTargetCondition(condition))
        {
            return JitConfigConditionalKind.Target;
        }

        return Regex.IsMatch(condition, @"\b(?:DEBUG|_DEBUG|OPT_CONFIG)\b")
            ? JitConfigConditionalKind.BuildConfiguration
            : JitConfigConditionalKind.Other;
    }

    private static string TranslateJitConfigCondition(string condition)
    {
        if (condition.Equals("!DEBUG && !_DEBUG", StringComparison.Ordinal))
        {
            return "!Configuration.DEBUG";
        }

        if (!IsJitConfigTargetCondition(condition) &&
            !Regex.IsMatch(condition, @"\b(?:DEBUG|_DEBUG|OPT_CONFIG)\b"))
        {
            ThrowInvalidDataException(
                $"JitConfigValues runtime branch lacks a target, feature, or build configuration condition: '{condition}'");
        }

        var translated = Regex.Replace(condition, @"\b(TARGET|FEATURE)_[A-Za-z0-9_]+\b",
            static match => $"Configuration.{match.Value}");
        return Regex.Replace(translated, @"\b(?:DEBUG|_DEBUG|OPT_CONFIG)\b", "Configuration.DEBUG");
    }

    private static bool TryGetJitConfigDeclarationName(
        string line,
        JitConfigDeclarationKind declarationKind,
        out string name)
    {
        name = string.Empty;
        string declarationPattern;
        switch (declarationKind)
        {
            case JitConfigDeclarationKind.Field:
            {
                declarationPattern = @"^\s*(?:private|internal)\s+.+\s(?<name>_[A-Za-z0-9_]+);$";
                break;
            }

            case JitConfigDeclarationKind.Property:
            {
                declarationPattern = @"^\s*public\s+.+\s(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=>";
                break;
            }

            default:
            {
                ThrowArgumentOutOfRangeException(nameof(declarationKind));
                return false;
            }
        }

        var match = Regex.Match(line, declarationPattern, RegexOptions.CultureInvariant);
        name = match.Success ? match.Groups["name"].Value : "";
        return match.Success;
    }

    private static void GenerateJitMetadata()
    {
        ReadOnlySpan<string> prefixes = [
            "JITMETADATAINFO(",
            "JITMETADATAMETRIC(",
        ];

        var builder = ProcessMacroBasedFile(@"Inputs\jitmetadatalist.h", prefixes, (builder, inputFile, line, prefix, parts) => {
            if (!prefix.Equals("JITMETADATAINFO(", StringComparison.Ordinal))
            {
                return;
            }

            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public const string {name} = nameof({name});");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\jitmetadata");

        File.WriteAllText(@"Outputs\jit\jitmetadata\JitMetrics.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public static partial class JitMetadata
{
{{builder}}
}
""");
    }

    private static void GenerateJitMetrics()
    {
        ReadOnlySpan<string> prefixes = [
            "JITMETADATAINFO(",
            "JITMETADATAMETRIC(",
        ];

        var fieldBuilder = ProcessMacroBasedFile(@"Inputs\jitmetadatalist.h", prefixes, (builder, inputFile, line, prefix, parts) => {
            if (!prefix.Equals("JITMETADATAMETRIC(", StringComparison.Ordinal))
            {
                return;
            }

            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var type = parts[1].AsSpan().Trim();

            if (type.Equals("int64_t", StringComparison.Ordinal))
            {
                type = "long";
            }
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public {type} {name};");
        });

        var reportBuilder = ProcessMacroBasedFile(@"Inputs\jitmetadatalist.h", prefixes, (builder, inputFile, line, prefix, parts) => {
            if (!prefix.Equals("JITMETADATAMETRIC(", StringComparison.Ordinal))
            {
                return;
            }

            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        JitMetadata.report(compiler, nameof({name}), {name});");
        });

        var nameMaxWidth = 0;

        var dumpBuilder = ProcessMacroBasedFile(@"Inputs\jitmetadatalist.h", prefixes, (builder, inputFile, line, prefix, parts) => {
            if (!prefix.Equals("JITMETADATAMETRIC(", StringComparison.Ordinal))
            {
                return;
            }

            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var type = parts[1].AsSpan().Trim();
            var value = type.Equals("double", StringComparison.Ordinal)
                ? $"formatFloat({name}, \"F6\")"
                : name.ToString();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        jitprintf($\"{{nameof({name})}}{{new string(' ', NameMaxWidth + 5 - {name.Length})}}: {{{value}}}\\n\");");
            nameMaxWidth = int.Max(nameMaxWidth, name.Length);
        });

        var mergeToRootBuilder = ProcessMacroBasedFile(@"Inputs\jitmetadatalist.h", prefixes, (builder, inputFile, line, prefix, parts) => {
            if (!prefix.Equals("JITMETADATAMETRIC(", StringComparison.Ordinal))
            {
                return;
            }

            if (parts.Length != 3)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        root.Metrics.{name} += inlineeCompiler.Metrics.{name};");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\jitmetadata");

        File.WriteAllText(@"Outputs\jit\jitmetadata\JitMetrics.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Diagnostics;

namespace RyuJitSharp;

public partial struct JitMetrics
{
{{fieldBuilder}}
    /// <summary>Report all metrics and their values back to the EE.</summary>
    /// <param name="compiler">Compiler instance</param>
    public readonly void report(Compiler compiler)
    {
{{reportBuilder}}    }

    [Conditional("DEBUG")]
    public readonly void dump()
    {
        const int NameMaxWidth = {{nameMaxWidth}};

{{dumpBuilder}}    }

    /// <summary>Merge inlinee compiler metrics to root compiler instance</summary>
    /// <param name="inlineeCompiler">inlinee compiler instance</param>
    [Conditional("DEBUG")]
    public readonly void mergeToRoot(Compiler inlineeCompiler)
    {
        var root = inlineeCompiler.impInlineRoot;

{{mergeToRootBuilder}}    }
}
""");
    }

    private static void GenerateLogGlobals()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\loglf.h", "DEFINE_LOG_FACILITY(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 2)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var value = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public const int {name} = {value};");
        });

        _ = Directory.CreateDirectory(@"Outputs\inc\log");

        File.WriteAllText(@"Outputs\inc\log\Globals.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Runtime.CompilerServices;

namespace RyuJitSharp;

public partial class Globals
{
{{builder}}}
""");
    }

    private static void GenerateNamedIntrinsic()
    {
        var builder = ProcessHWIntrinsicListUnion((builder, inputFile, line, prefix, parts) => {
            if (parts.Length is not 16 and not 18)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var isa = parts[0].AsSpan().Trim();
            var name = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    NI_{isa}_{name},");
        });

        var input = File.ReadAllText(@"Inputs\namedintrinsiclist.h").ReplaceLineEndings("\n");
        var declarations = Regex.Matches(input, @"enum NamedIntrinsic : unsigned short\s*\{(?<body>.*?)\};", RegexOptions.Singleline);

        if (declarations.Count != 1)
        {
            ThrowInvalidDataException("Expected one NamedIntrinsic enum in namedintrinsiclist.h.");
        }

        var body = declarations[0].Groups["body"].Value;
        var hardwareDeclaration = new Regex(
            @"^#define HARDWARE_INTRINSIC\([^\n]+\) \\\n\s*NI_##isa##_##name,\n#include ""hwintrinsiclist\.h""",
            RegexOptions.Multiline);

        if (hardwareDeclaration.Count(body) != 1)
        {
            ThrowInvalidDataException("Expected one hardware intrinsic expansion in namedintrinsiclist.h.");
        }

        body = hardwareDeclaration.Replace(body, _ => builder.ToString().TrimEnd());
        body = Regex.Replace(body, @"^#if defined\((FEATURE_HW_INTRINSICS|FEATURE_SIMD)\)", "#if $1", RegexOptions.Multiline);
        body = body.Trim('\n').ReplaceLineEndings();

        _ = Directory.CreateDirectory(@"Outputs\jit\namedintrinsiclist");

        File.WriteAllText(@"Outputs\jit\namedintrinsiclist\NamedIntrinsic.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.NamedIntrinsic;

namespace RyuJitSharp;

// When adding a new intrinsic that will use the GT_INTRINSIC node and can throw, make sure
// to update the "OperMayThrow" and "fgValueNumberAddExceptionSet" methods to account for that.

public enum NamedIntrinsic : ushort
{
{{body}}
}
""");
    }

    private static void GenerateOpcode()
    {
        var builder = ProcessMacroBasedFileUnion(@"Inputs\opcode.def", "OPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 10)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\inc\openum");

        File.WriteAllText(@"Outputs\inc\openum\OPCODE.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.OPCODE;

namespace RyuJitSharp;

public enum OPCODE
{
{{builder}}    CEE_COUNT,
}
""");
    }

    private static void GenerateOpcodeExtensions()
    {
        var flowKindsBuilder = ProcessMacroBasedFileUnion(@"Inputs\opcode.def", "OPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 10)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var ctrl = parts[9].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        FLOW_{ctrl}, // {name}");
        });

        var sizesBuilder = ProcessMacroBasedFileUnion(@"Inputs\opcode.def", "OPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 10)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var type = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {type}_size, // {name}");
        });

        var namesBuilder = ProcessMacroBasedFileUnion(@"Inputs\opcode.def", "OPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 10)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var nameString = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                {nameString}, // {name}");
        });

        var argKindsBuilder = ProcessMacroBasedFileUnion(@"Inputs\opcode.def", "OPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 10)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var type = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {type}, // {name}");
        });

        _ = Directory.CreateDirectory(@"Outputs\inc\openum");

        File.WriteAllText(@"Outputs\inc\openum\OPCODEExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class OPCODEExtensions
{
    private const byte InlineNone_size = 0;
    private const byte ShortInlineVar_size = 1;
    private const byte InlineVar_size = 2;
    private const byte ShortInlineI_size = 1;
    private const byte InlineI_size = 4;
    private const byte InlineI8_size = 8;
    private const byte ShortInlineR_size = 4;
    private const byte InlineR_size = 8;
    private const byte ShortInlineBrTarget_size = 1;
    private const byte InlineBrTarget_size = 4;
    private const byte InlineMethod_size = 4;
    private const byte InlineField_size = 4;
    private const byte InlineType_size = 4;
    private const byte InlineString_size = 4;
    private const byte InlineSig_size = 4;
    private const byte InlineRVA_size = 4;
    private const byte InlineTok_size = 4;
    private const byte InlineSwitch_size = 0;
    private const byte InlinePhi_size = 0;
    private const byte InlineVarTok_size = 0;

    private static ReadOnlySpan<OPCODE_FORMAT> s_argKinds => [
{{argKindsBuilder}}    ];

    private static ReadOnlySpan<OpFlow> s_flowKinds => [
{{flowKindsBuilder}}    ];

    private static class OpcodeNameData
    {
        internal static readonly string[] Values;

        static OpcodeNameData()
        {
            Values = [
{{namesBuilder}}            ];
        }
    }

    private static ReadOnlySpan<byte> s_sizes => [
{{sizesBuilder}}    ];
}
""");
    }

    private static void GeneratePhases()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\compphases.h", "CompPhaseNameMacro(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var enumName = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {enumName},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\compiler");

        File.WriteAllText(@"Outputs\jit\compiler\Phases.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.Phases;

namespace RyuJitSharp;

public enum Phases
{
{{builder}}    PHASE_NUMBER_OF,
}
""");
    }

    private static void GeneratePhasesExtensions()
    {
        var namesBuilder = ProcessMacroBasedFile(@"Inputs\compphases.h", "CompPhaseNameMacro(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var enumName = parts[0].AsSpan().Trim();
            var stringName = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"            case Phases.{enumName}:");
            _ = builder.AppendLine("            {");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return {stringName};");
            _ = builder.AppendLine("            }");
        });

        var hasChildrenBuilder = ProcessMacroBasedFile(@"Inputs\compphases.h", "CompPhaseNameMacro(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var enumName = parts[0].AsSpan().Trim();
            var hasChildren = parts[2].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {hasChildren}, // {enumName}");
        });

        var parentsBuilder = ProcessMacroBasedFile(@"Inputs\compphases.h", "CompPhaseNameMacro(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var enumName = parts[0].AsSpan().Trim();
            var parent = parts[3].AsSpan().Trim();

            if (parent.Equals("-1", StringComparison.Ordinal))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        (Phases)(-1), // {enumName}");
            }
            else
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {parent}, // {enumName}");
            }
        });

        var reportsIRSizeBuilder = ProcessMacroBasedFile(@"Inputs\compphases.h", "CompPhaseNameMacro(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var enumName = parts[0].AsSpan().Trim();
            var measureIR = parts[4].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {measureIR}, // {enumName}");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\compiler");

        File.WriteAllText(@"Outputs\jit\compiler\PhasesExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class PhasesExtensions
{
    private static string GetName(Phases phase)
    {
        switch (phase)
        {
{{namesBuilder}}            default:
            {
                FatalJitException.ThrowFatalJitException(
                    CORJIT_INTERNALERROR,
                    FatalJitErrorCode.InvalidCompilerPhase
                );
                return default!;
            }
        }
    }

    private static ReadOnlySpan<bool> s_hasChildren => [
{{hasChildrenBuilder}}    ];

    private static ReadOnlySpan<Phases> s_parents => [
{{parentsBuilder}}    ];

    private static ReadOnlySpan<bool> s_reportsIRSize => [
{{reportsIRSizeBuilder}}    ];
}
""");
    }

    private static void GenerateRegMask()
    {
        var targetQualifiedBuilder = ProcessTargetQualifiedRegisterMasks();
        var aliasesBuilder = ProcessTargetRegisterAliases("regMask", "SRBM_", skipStackRegister: true);

        _ = Directory.CreateDirectory(@"Outputs\jit\target");

        File.WriteAllText(@"Outputs\jit\target\regMask.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.regMask;

namespace RyuJitSharp;

public enum regMask : long
{
    SRBM_NONE = 0,
    // REG_STK has no register mask on any supported target.
    SRBM_STK = 0,
{{targetQualifiedBuilder}}
}
""");

        File.WriteAllText(@"Outputs\jit\target\Globals.RegMaskAliases.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public static partial class Globals
{
{{aliasesBuilder}}}
""");
    }

    private static StringBuilder ProcessTargetQualifiedRegisterMasks()
    {
        var builder = new StringBuilder();
        var prefixes = new[] { "REGDEF(", "REGALIAS(" };

        foreach (var (target, identity, inputFile) in s_registerTargetHeaders)
        {
            var registerBases = ReadRegisterBaseValues(inputFile);

            var targetBuilder = ProcessMacroBasedFileUnion(inputFile, prefixes, (output, sourceFile, line, prefix, parts) => {
                if (prefix is "REGALIAS(")
                {
                    if (parts.Length != 2)
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }

                    var name = parts[0].AsSpan().Trim();
                    var realName = parts[1].AsSpan().Trim();
                    if (name.SequenceEqual("STK"))
                    {
                        return;
                    }

                    _ = output.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    SRBM_{identity}_{name} = SRBM_{identity}_{realName},");
                }
                else
                {
                    if (parts.Length is not 4 and not 5)
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }

                    var name = parts[0].AsSpan().Trim();
                    if (name.SequenceEqual("STK"))
                    {
                        return;
                    }

                    var mask = ParseRegisterMask(parts[2].AsSpan().Trim(), registerBases, target, inputFile);
                    var maskValue = mask is long.MinValue
                        ? "long.MinValue"
                        : mask.ToString(CultureInfo.InvariantCulture);
                    _ = output.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    SRBM_{identity}_{name} = {maskValue},");
                }
            });

            _ = builder.Append(targetBuilder);
        }

        return builder;
    }

    private static StringBuilder ProcessTargetRegisterAliases(string valueType, string prefix, bool skipStackRegister)
    {
        var aliases = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var prefixes = new[] { "REGDEF(", "REGALIAS(" };

        foreach (var (target, identity, inputFile) in s_registerTargetHeaders)
        {
            _ = ProcessMacroBasedFileUnion(inputFile, prefixes, (_, _, line, _, parts) => {
                if (parts.Length is not 2 and not 4 and not 5)
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var name = parts[0].AsSpan().Trim().ToString();
                if (skipStackRegister && name.Equals("STK", StringComparison.Ordinal))
                {
                    return;
                }

                if (!aliases.TryGetValue(name, out var targetValues))
                {
                    targetValues = [];
                    aliases.Add(name, targetValues);
                }

                targetValues.Add(target, $"{valueType}.{prefix}{identity}_{name}");
            });
        }

        var builder = new StringBuilder();
        foreach (var (name, targetValues) in aliases.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            AppendTargetRegisterAlias(builder, valueType, $"{prefix}{name}", targetValues);
        }

        return builder;
    }

    private static void AppendTargetRegisterAlias(
        StringBuilder builder, string valueType, string memberName, Dictionary<string, string> targetValues)
    {
        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public static {valueType} {memberName} =>");

        foreach (var (target, _, _) in s_registerTargetHeaders)
        {
            if (targetValues.TryGetValue(target, out var targetValue))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture,
                    $"        Configuration.TARGET_{target} ? {targetValue} :");
            }
        }

        _ = builder.AppendLine(CultureInfo.InvariantCulture,
            $"        UnsupportedTargetValue<{valueType}>(nameof({memberName}));");
        _ = builder.AppendLine();
    }

    private static long ParseRegisterMask(
        ReadOnlySpan<char> expression, Dictionary<string, int> registerBases, string target, string inputFile)
    {
        var mask = expression.ToString();
        if (mask.StartsWith("0x", StringComparison.Ordinal))
        {
            if (!ulong.TryParse(mask.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            {
                ThrowInvalidDataException($"Invalid register mask '{mask}' in '{inputFile}'.");
            }

            return unchecked((long)value);
        }

        if (long.TryParse(mask, NumberStyles.Integer, CultureInfo.InvariantCulture, out var literal))
        {
            return literal;
        }

        var openParenthesis = mask.IndexOf('(', StringComparison.Ordinal);
        var closeParenthesis = mask.LastIndexOf(')', StringComparison.Ordinal);
        if (openParenthesis < 0 || closeParenthesis <= openParenthesis ||
            !int.TryParse(mask.AsSpan(openParenthesis + 1, closeParenthesis - openParenthesis - 1).Trim(),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
        {
            ThrowInvalidDataException($"Invalid register mask '{mask}' in '{inputFile}'.");
            return 0;
        }

        string? baseName;
        switch (mask[..openParenthesis])
        {
            case "GPRMASK":
            case "RMASK":
            case "PMASK":
            case "KMASK" when target is not "X86":
            {
                baseName = null;
                break;
            }

            case "XMMMASK":
            {
                baseName = "XMMBASE";
                break;
            }

            case "KMASK":
            {
                baseName = "KBASE";
                break;
            }

            case "VFPMASK":
            {
                baseName = "FPBASE";
                break;
            }

            case "VMASK":
            {
                baseName = "VBASE";
                break;
            }

            case "FMASK":
            {
                baseName = "FBASE";
                break;
            }

            default:
            {
                ThrowInvalidDataException($"Unsupported register mask '{mask}' in '{inputFile}'.");
                return 0;
            }
        }

        var bit = offset;
        if (baseName is not null)
        {
            if (!registerBases.TryGetValue(baseName, out var registerBase))
            {
                ThrowInvalidDataException($"Missing register mask base '{baseName}' in '{inputFile}'.");
            }

            bit = checked(bit + registerBase);
        }

        if ((uint)bit >= 64)
        {
            ThrowInvalidDataException($"Register mask bit '{bit}' is outside the 64-bit mask in '{inputFile}'.");
        }

        return 1L << bit;
    }

    private static void GenerateRegNumber()
    {
        var targetQualifiedBuilder = ProcessTargetQualifiedRegisterNumbers();
        var aliasesBuilder = ProcessTargetRegisterAliases("regNumber", "REG_", skipStackRegister: false);

        var countValues = s_registerTargetHeaders.ToDictionary(
            header => header.Target,
            header => $"regNumber.REG_{header.Identity}_COUNT",
            StringComparer.Ordinal);
        AppendTargetRegisterAlias(aliasesBuilder, "regNumber", "REG_COUNT", countValues);

        var notAvailableValues = s_registerTargetHeaders.ToDictionary(
            header => header.Target,
            header => $"regNumber.REG_{header.Identity}_NA",
            StringComparer.Ordinal);
        AppendTargetRegisterAlias(aliasesBuilder, "regNumber", "REG_NA", notAvailableValues);

        var actualCountValues = s_registerTargetHeaders.ToDictionary(
            header => header.Target,
            header => $"regNumber.ACTUAL_REG_{header.Identity}_COUNT",
            StringComparer.Ordinal);
        AppendTargetRegisterAlias(aliasesBuilder, "regNumber", "ACTUAL_REG_COUNT", actualCountValues);

        _ = Directory.CreateDirectory(@"Outputs\jit\target");

        File.WriteAllText(@"Outputs\jit\target\regNumber.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.regNumber;

namespace RyuJitSharp;

public enum regNumber : uint
{
    // Target-qualified identities preserve each target's native register ordinals.
{{targetQualifiedBuilder}}
}
""");

        File.WriteAllText(@"Outputs\jit\target\Globals.RegNumberAliases.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public static partial class Globals
{
{{aliasesBuilder}}}
""");
    }

    private static StringBuilder ProcessTargetQualifiedRegisterNumbers()
    {
        var builder = new StringBuilder();
        var prefixes = new[] { "REGDEF(", "REGALIAS(" };

        foreach (var (target, identity, inputFile) in s_registerTargetHeaders)
        {
            var registerBases = ReadRegisterBaseValues(inputFile);
            var stackRegister = -1;

            var targetBuilder = ProcessMacroBasedFileUnion(inputFile, prefixes, (output, _, line, _, parts) => {
                if (parts.Length is not 2 and not 4 and not 5)
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var name = parts[0].AsSpan().Trim().ToString();

                if (parts.Length is 2)
                {
                    var realName = parts[1].AsSpan().Trim().ToString();
                    _ = output.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    REG_{identity}_{name} = REG_{identity}_{realName},");
                }
                else
                {
                    var registerNumber = ParseRegisterOrdinal(parts[1].AsSpan().Trim(), registerBases, inputFile);
                    _ = output.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    REG_{identity}_{name} = {registerNumber},");

                    if (name.Equals("STK", StringComparison.Ordinal))
                    {
                        stackRegister = registerNumber;
                    }
                }
            });

            if (stackRegister < 0)
            {
                ThrowInvalidDataException($"Register header '{inputFile}' does not define REG_STK.");
            }

            _ = builder.Append(targetBuilder);

            var registerCount = checked(stackRegister + 1);
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    REG_{identity}_COUNT = {registerCount},");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    REG_{identity}_NA = REG_{identity}_COUNT,");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    ACTUAL_REG_{identity}_COUNT = REG_{identity}_COUNT - 1,");
        }

        return builder;
    }

    private static Dictionary<string, int> ReadRegisterBaseValues(string inputFile)
    {
        var baseValues = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var line in File.ReadLines(inputFile))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if ((parts.Length is 3) &&
                parts[0].Equals("#define", StringComparison.Ordinal) &&
                parts[1].EndsWith("BASE", StringComparison.Ordinal) &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                baseValues.Add(parts[1], value);
            }
        }

        return baseValues;
    }

    private static int ParseRegisterOrdinal(
        ReadOnlySpan<char> expression, Dictionary<string, int> baseValues, string inputFile)
    {
        var ordinal = expression.ToString();
        var terms = ordinal.Split('+', StringSplitOptions.TrimEntries);

        if ((terms.Length is 1) &&
            int.TryParse(terms[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        if ((terms.Length is 2) &&
            int.TryParse(terms[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) &&
            baseValues.TryGetValue(terms[1], out var baseValue))
        {
            return checked(offset + baseValue);
        }

        ThrowInvalidDataException($"Invalid register ordinal '{ordinal}' in '{inputFile}'.");
        return 0;
    }

    private static void GenerateRegNumberExtensions()
    {
        var namesBuilder = new StringBuilder();

        foreach (var (target, identity, inputFile) in s_registerTargetHeaders)
        {
            if (target is "WASM")
            {
                continue;
            }

            var targetBuilder = ProcessMacroBasedFileUnion(inputFile, "REGDEF(", (output, _, line, _, parts) => {
                if (parts.Length is not 4 and not 5)
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var name = parts[0].AsSpan().Trim();
                var sname = parts[3].AsSpan().Trim();

                _ = output.AppendLine(CultureInfo.InvariantCulture, $"            case REG_{identity}_{name}:");
                _ = output.AppendLine("            {");
                _ = output.AppendLine(CultureInfo.InvariantCulture, $"                return {sname};");
                _ = output.AppendLine("            }");
            });

            _ = namesBuilder.AppendLine(CultureInfo.InvariantCulture, $"    private static string GetName{identity}(regNumber regNum)");
            _ = namesBuilder.AppendLine("    {");
            _ = namesBuilder.AppendLine("        switch (regNum)");
            _ = namesBuilder.AppendLine("        {");
            _ = namesBuilder.Append(targetBuilder);
            _ = namesBuilder.AppendLine("            default:");
            _ = namesBuilder.AppendLine("            {");
            _ = namesBuilder.AppendLine("                FatalJitException.ThrowFatalJitException(");
            _ = namesBuilder.AppendLine("                    CORJIT_INTERNALERROR,");
            _ = namesBuilder.AppendLine("                    FatalJitErrorCode.InvalidRegisterNumber");
            _ = namesBuilder.AppendLine("                );");
            _ = namesBuilder.AppendLine("                return default!;");
            _ = namesBuilder.AppendLine("            }");
            _ = namesBuilder.AppendLine("        }");
            _ = namesBuilder.AppendLine("    }");
            _ = namesBuilder.AppendLine();
        }

        var masksBuilder = ProcessTargetQualifiedRegisterMaskTables();

        _ = Directory.CreateDirectory(@"Outputs\jit\target");

        File.WriteAllText(@"Outputs\jit\target\regNumberExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class regNumberExtensions
{
{{namesBuilder}}

{{masksBuilder}}
}
""");
    }

    private static StringBuilder ProcessTargetQualifiedRegisterMaskTables()
    {
        var builder = new StringBuilder();

        foreach (var (target, identity, inputFile) in s_registerTargetHeaders)
        {
            var registerBases = ReadRegisterBaseValues(inputFile);
            var registerMasks = new SortedDictionary<int, string>();
            var stackRegister = -1;

            _ = ProcessMacroBasedFileUnion(inputFile, "REGDEF(", (_, _, line, _, parts) => {
                if (parts.Length is not 4 and not 5)
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var name = parts[0].AsSpan().Trim().ToString();
                var registerNumber = ParseRegisterOrdinal(parts[1].AsSpan().Trim(), registerBases, inputFile);
                if (!registerMasks.TryAdd(registerNumber, name))
                {
                    ThrowInvalidDataException(
                        $"Duplicate register ordinal '{registerNumber}' in '{inputFile}'.");
                }

                if (name.Equals("STK", StringComparison.Ordinal))
                {
                    stackRegister = registerNumber;
                }
            });

            if ((stackRegister < 0) || (registerMasks.Keys.Max() != stackRegister))
            {
                ThrowInvalidDataException($"Register header '{inputFile}' does not end with REG_STK.");
            }

            _ = builder.AppendLine(
                CultureInfo.InvariantCulture,
                $"    private static ReadOnlySpan<regMask> s_masks_{identity} => [");

            for (var registerNumber = 0; registerNumber <= stackRegister; registerNumber++)
            {
                if (registerMasks.TryGetValue(registerNumber, out var name))
                {
                    var mask = name.Equals("STK", StringComparison.Ordinal)
                        ? "SRBM_STK"
                        : $"SRBM_{identity}_{name}";
                    _ = builder.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"        {mask}, // REG_{identity}_{name}");
                }
                else
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        SRBM_NONE, // unused register ordinal {registerNumber}");
                }
            }

            _ = builder.AppendLine("    ];");
            _ = builder.AppendLine();
        }

        _ = builder.AppendLine("    private static ReadOnlySpan<regMask> s_masks");
        _ = builder.AppendLine("    {");
        _ = builder.AppendLine("        get");
        _ = builder.AppendLine("        {");

        foreach (var (target, identity, _) in s_registerTargetHeaders)
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"            if (Configuration.TARGET_{target})");
            _ = builder.AppendLine("            {");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return s_masks_{identity};");
            _ = builder.AppendLine("            }");
        }

        _ = builder.AppendLine("            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.InvalidTargetArchitecture);");
        _ = builder.AppendLine("            return default;");
        _ = builder.AppendLine("        }");
        _ = builder.AppendLine("    }");

        return builder;
    }

    private static void GenerateSmOpcode()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\smopcode.def", "SMOPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 2)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    {name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\smopenum");

        File.WriteAllText(@"Outputs\jit\smopenum\SM_OPCODE.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.SM_OPCODE;

namespace RyuJitSharp;

public enum SM_OPCODE
{
{{builder}}    SM_COUNT,
}
""");
    }

    private static void GenerateSmOpcodeExtensions()
    {
        var namesBuilder = ProcessMacroBasedFile(@"Inputs\smopcode.def", "SMOPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 2)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var nameString = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                {nameString}, // {name}");
        });

        var codeSeqsBuilder = ProcessMacroBasedFile(@"Inputs\smopcode.def", "SMOPDEF(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 2)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {name}, CODE_SEQUENCE_END,");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\smopenum");

        File.WriteAllText(@"Outputs\jit\smopenum\SM_OPCODEExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class SM_OPCODEExtensions
{
    private static ReadOnlySpan<SM_OPCODE> s_codeSeqs => [
        // ==== Single opcode states ====
{{codeSeqsBuilder}}
        // ==== Legel prefixed opcode sequences ====
        SM_CONSTRAINED, SM_CALLVIRT, CODE_SEQUENCE_END,
        
        // ==== Interesting patterns ====
        
        // Fetching of object field
        SM_LDARG_0, SM_LDFLD, CODE_SEQUENCE_END,
        SM_LDARG_1, SM_LDFLD, CODE_SEQUENCE_END,
        SM_LDARG_2, SM_LDFLD, CODE_SEQUENCE_END,
        SM_LDARG_3, SM_LDFLD, CODE_SEQUENCE_END,
        
        // Fetching of struct field
        SM_LDARGA_S, SM_LDFLD, CODE_SEQUENCE_END,
        SM_LDLOCA_S, SM_LDFLD, CODE_SEQUENCE_END,
        
        // Fetching of struct field from a normed struct
        SM_LDARGA_S_NORMED, SM_LDFLD, CODE_SEQUENCE_END,
        SM_LDLOCA_S_NORMED, SM_LDFLD, CODE_SEQUENCE_END,
        
        // stloc/ldloc --> dup
        SM_STLOC_0, SM_LDLOC_0, CODE_SEQUENCE_END,
        SM_STLOC_1, SM_LDLOC_1, CODE_SEQUENCE_END,
        SM_STLOC_2, SM_LDLOC_2, CODE_SEQUENCE_END,
        SM_STLOC_3, SM_LDLOC_3, CODE_SEQUENCE_END,
        
        // FPU operations
        SM_LDC_R4, SM_ADD, CODE_SEQUENCE_END,
        SM_LDC_R4, SM_SUB, CODE_SEQUENCE_END,
        SM_LDC_R4, SM_MUL, CODE_SEQUENCE_END,
        SM_LDC_R4, SM_DIV, CODE_SEQUENCE_END,
        
        SM_LDC_R8, SM_ADD, CODE_SEQUENCE_END,
        SM_LDC_R8, SM_SUB, CODE_SEQUENCE_END,
        SM_LDC_R8, SM_MUL, CODE_SEQUENCE_END,
        SM_LDC_R8, SM_DIV, CODE_SEQUENCE_END,
        
        SM_CONV_R4, SM_ADD, CODE_SEQUENCE_END,
        SM_CONV_R4, SM_SUB, CODE_SEQUENCE_END,
        SM_CONV_R4, SM_MUL, CODE_SEQUENCE_END,
        SM_CONV_R4, SM_DIV, CODE_SEQUENCE_END,
        
        // {SM_CONV_R8,       SM_ADD,        CODE_SEQUENCE_END},  // Removed since it collides with ldelem.r8 in
        // Math.InternalRound
        // {SM_CONV_R8,       SM_SUB,        CODE_SEQUENCE_END},  // Just remove the SM_SUB as well.
        SM_CONV_R8, SM_MUL, CODE_SEQUENCE_END,
        SM_CONV_R8, SM_DIV, CODE_SEQUENCE_END,
        
        // Constant init constructor:
        //  L_0006: ldarg.0
        //  L_0007: ldc.r8 0
        //  L_0010: stfld float64 raytracer.Vec::x

        SM_LDARG_0, SM_LDC_I4_0, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_LDC_R4, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_LDC_R8, SM_STFLD, CODE_SEQUENCE_END,
        
        // Copy constructor:
        //  L_0006: ldarg.0
        //  L_0007: ldarg.1
        //  L_0008: ldfld float64 raytracer.Vec::x
        //  L_000d: stfld float64 raytracer.Vec::x

        SM_LDARG_0, SM_LDARG_1, SM_LDFLD, SM_STFLD, CODE_SEQUENCE_END,
        
        // Field setter:
        //  [DebuggerNonUserCode]
        //  private void CtorClosed(object target, IntPtr methodPtr)
        //  {
        //      if (target == null)
        //      {
        //          this.ThrowNullThisInDelegateToInstance();
        //      }
        //      base._target = target;
        //      base._methodPtr = methodPtr;
        //  }
        //
        //
        //  .method private hidebysig instance void CtorClosed(object target, native int methodPtr) cil managed
        //  {
        //      .custom instance void System.Diagnostics.DebuggerNonUserCodeAttribute::.ctor()
        //      .maxstack 8
        //      L_0000: ldarg.1
        //      L_0001: brtrue.s L_0009
        //      L_0003: ldarg.0
        //      L_0004: call instance void System.MulticastDelegate::ThrowNullThisInDelegateToInstance()
        //
        //      L_0009: ldarg.0
        //      L_000a: ldarg.1
        //      L_000b: stfld object System.Delegate::_target
        //
        //      L_0010: ldarg.0
        //      L_0011: ldarg.2
        //      L_0012: stfld native int System.Delegate::_methodPtr
        //
        //      L_0017: ret
        //  }
        
        SM_LDARG_0, SM_LDARG_1, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_LDARG_2, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_LDARG_3, SM_STFLD, CODE_SEQUENCE_END,
        
        // Scale operator:
        //  L_0000: ldarg.0
        //  L_0001: dup
        //  L_0002: ldfld float64 raytracer.Vec::x
        //  L_0007: ldarg.1
        //  L_0008: mul
        //  L_0009: stfld float64 raytracer.Vec::x
        
        SM_LDARG_0, SM_DUP, SM_LDFLD, SM_LDARG_1, SM_ADD, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_DUP, SM_LDFLD, SM_LDARG_1, SM_SUB, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_DUP, SM_LDFLD, SM_LDARG_1, SM_MUL, SM_STFLD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_DUP, SM_LDFLD, SM_LDARG_1, SM_DIV, SM_STFLD, CODE_SEQUENCE_END,
        
        // Add operator
        //  L_0000: ldarg.0
        //  L_0001: ldfld float64 raytracer.Vec::x
        //  L_0006: ldarg.1
        //  L_0007: ldfld float64 raytracer.Vec::x
        //  L_000c: add
        
        SM_LDARG_0, SM_LDFLD, SM_LDARG_1, SM_LDFLD, SM_ADD, CODE_SEQUENCE_END,
        SM_LDARG_0, SM_LDFLD, SM_LDARG_1, SM_LDFLD, SM_SUB, CODE_SEQUENCE_END,
        // No need for mul and div since there is no mathemetical meaning of it.
        
        SM_LDARGA_S, SM_LDFLD, SM_LDARGA_S, SM_LDFLD, SM_ADD, CODE_SEQUENCE_END,
        SM_LDARGA_S, SM_LDFLD, SM_LDARGA_S, SM_LDFLD, SM_SUB, CODE_SEQUENCE_END,
        // No need for mul and div since there is no mathemetical meaning of it.

        // The end:
        CODE_SEQUENCE_END,
    ];

}

public partial class Compiler
{
    internal sealed partial class DebugData
    {
        internal static class SMOpcodeNamesData
        {
            internal static readonly string[] Names = [
{{namesBuilder}}            ];
        }
    }
}
""");
    }

    private static void GenerateTargetGlobals()
    {
        var builder = ProcessTargetQualifiedRegisterMaskFactories();

        _ = Directory.CreateDirectory(@"Outputs\jit\target");

        File.WriteAllText(@"Outputs\jit\target\Globals.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public static partial class Globals
{
    public static regMaskTP RBM_NONE => default;
{{builder}}
}
""");
    }

    private static StringBuilder ProcessTargetQualifiedRegisterMaskFactories()
    {
        var builder = new StringBuilder();
        var targetRegisterNames = new Dictionary<string, List<(string Target, string Identity)>>(StringComparer.Ordinal);
        var registerNameOrder = new List<string>();
        var prefixes = new[] { "REGDEF(", "REGALIAS(" };

        foreach (var (target, identity, inputFile) in s_registerTargetHeaders)
        {
            var targetRegisterNameSet = new HashSet<string>(StringComparer.Ordinal);
            var targetBuilder = ProcessMacroBasedFileUnion(inputFile, prefixes, (output, sourceFile, line, prefix, parts) => {
                if (prefix is "REGALIAS(")
                {
                    if (parts.Length != 2)
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }
                }
                else if (parts.Length is not 4 and not 5)
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var name = parts[0].AsSpan().Trim().ToString();
                if (!targetRegisterNameSet.Add(name))
                {
                    ThrowInvalidDataException($"Duplicate register mask '{name}' in '{inputFile}'.");
                }

                if (!targetRegisterNames.TryGetValue(name, out var targets))
                {
                    targets = [];
                    targetRegisterNames.Add(name, targets);
                    registerNameOrder.Add(name);
                }

                targets.Add((target, identity));

                if (prefix is "REGALIAS(")
                {
                    var realName = parts[1].AsSpan().Trim();
                    _ = output.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    public static regMaskTP RBM_{identity}_{name} => RBM_{identity}_{realName};");
                }
                else
                {
                    var maskName = name.Equals("STK", StringComparison.Ordinal)
                        ? "SRBM_STK"
                        : $"SRBM_{identity}_{name}";
                    _ = output.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    public static regMaskTP RBM_{identity}_{name} => regMaskTP.CreateFromRegNum(REG_{identity}_{name}, {maskName});");
                }
            });

            _ = builder.Append(targetBuilder);
        }

        foreach (var name in registerNameOrder)
        {
            if (s_universalRegisterMaskAliasesToOmit.Contains(name)
                || name.StartsWith("XMM", StringComparison.Ordinal))
            {
                // Keep target-qualified aliases; these universal masks have no compiler callers.
                continue;
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    public static regMaskTP RBM_{name}");
            _ = builder.AppendLine("    {");
            _ = builder.AppendLine("        get");
            _ = builder.AppendLine("        {");

            foreach (var (target, identity) in targetRegisterNames[name])
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"            if (Configuration.TARGET_{target})");
                _ = builder.AppendLine("            {");
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                return RBM_{identity}_{name};");
                _ = builder.AppendLine("            }");
            }

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.RegisterMask{name}IsNotAvailableForTheConfiguredTarget);");
            _ = builder.AppendLine("            return default;");
            _ = builder.AppendLine("        }");
            _ = builder.AppendLine("    }");
        }

        return builder;
    }

    private static void GenerateVarTypes()
    {
        var builder = ProcessMacroBasedFile(@"Inputs\typelist.h", "DEF_TP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 13)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    TYP_{name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\vartypesdef");

        File.WriteAllText(@"Outputs\jit\vartypesdef\var_types.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.var_types;

namespace RyuJitSharp;

public enum var_types : byte
{
{{builder}}    TYP_COUNT,
}
""");
    }

    private static void GenerateVarTypesExtensions()
    {
        var varTypeNameCasesBuilder = ProcessMacroBasedFile(@"Inputs\typelist.h", "DEF_TP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 13)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var nameString = parts[1].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                        case var_types.TYP_{name}:");
            _ = builder.AppendLine("                        {");
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"                            return {nameString}; // TYP_{name}");
            _ = builder.AppendLine("                        }");
        });

        var genActualTypesBuilder = ProcessMacroBasedFile(@"Inputs\typelist.h", "DEF_TP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 13)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var actualType = parts[2].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {actualType}, // TYP_{name}");
        });

        var genTypeSizesBuilder32 = GenerateVarTypeTableField(3, target64Bit: false);
        var genTypeSizesBuilder64 = GenerateVarTypeTableField(3, target64Bit: true);
        var emitTypeSizesBuilder32 = GenerateVarTypeTableField(4, target64Bit: false, emitAttr: true);
        var emitTypeSizesBuilder64 = GenerateVarTypeTableField(4, target64Bit: true, emitAttr: true);
        var emitTypeActSzBuilder32 = GenerateVarTypeTableField(5, target64Bit: false, emitAttr: true);
        var emitTypeActSzBuilder64 = GenerateVarTypeTableField(5, target64Bit: true, emitAttr: true);
        var genTypeStSzsBuilder32 = GenerateVarTypeTableField(6, target64Bit: false);
        var genTypeStSzsBuilder64 = GenerateVarTypeTableField(6, target64Bit: true);
        var genTypeAlignmentsBuilder32 = GenerateVarTypeTableField(7, target64Bit: false);
        var genTypeAlignmentsBuilder64 = GenerateVarTypeTableField(7, target64Bit: true);

        var varTypeRegisterBuilder = ProcessMacroBasedFile(@"Inputs\typelist.h", "DEF_TP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 13)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var register = parts[8].AsSpan().Trim();

            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {register}, // TYP_{name}");
        });

        var varTypeClassificationBuilder32 = GenerateVarTypeTableField(12, target64Bit: false);
        var varTypeClassificationBuilder64 = GenerateVarTypeTableField(12, target64Bit: true);

        _ = Directory.CreateDirectory(@"Outputs\jit\vartypesdef");

        File.WriteAllText(@"Outputs\jit\vartypesdef\var_typesExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class var_typesExtensions
{
    private static ReadOnlySpan<var_types> s_actualTypes => [
{{genActualTypesBuilder}}    ];

    // Keep each target's table literal constant so the spans can use RVA-backed data.
    private static ReadOnlySpan<byte> s_alignments =>
        Configuration.TARGET_64BIT ? s_alignments64 : s_alignments32;

    private static ReadOnlySpan<byte> s_alignments32 => [
{{genTypeAlignmentsBuilder32}}    ];

    private static ReadOnlySpan<byte> s_alignments64 => [
{{genTypeAlignmentsBuilder64}}    ];

    private static ReadOnlySpan<var_types_classification> s_classifications =>
        Configuration.TARGET_64BIT ? s_classifications64 : s_classifications32;

    private static ReadOnlySpan<var_types_classification> s_classifications32 => [
{{varTypeClassificationBuilder32}}    ];

    private static ReadOnlySpan<var_types_classification> s_classifications64 => [
{{varTypeClassificationBuilder64}}    ];

    private static ReadOnlySpan<emitAttr> s_emitActualSizes =>
        Configuration.TARGET_64BIT ? s_emitActualSizes64 : s_emitActualSizes32;

    private static ReadOnlySpan<emitAttr> s_emitActualSizes32 => [
{{emitTypeActSzBuilder32}}    ];

    private static ReadOnlySpan<emitAttr> s_emitActualSizes64 => [
{{emitTypeActSzBuilder64}}    ];

    private static ReadOnlySpan<emitAttr> s_emitSizes =>
        Configuration.TARGET_64BIT ? s_emitSizes64 : s_emitSizes32;

    private static ReadOnlySpan<emitAttr> s_emitSizes32 => [
{{emitTypeSizesBuilder32}}    ];

    private static ReadOnlySpan<emitAttr> s_emitSizes64 => [
{{emitTypeSizesBuilder64}}    ];

    private static ReadOnlySpan<var_types_register> s_registers => [
{{varTypeRegisterBuilder}}    ];

    private static ReadOnlySpan<byte> s_sizes =>
        Configuration.TARGET_64BIT ? s_sizes64 : s_sizes32;

    private static ReadOnlySpan<byte> s_sizes32 => [
{{genTypeSizesBuilder32}}    ];

    private static ReadOnlySpan<byte> s_sizes64 => [
{{genTypeSizesBuilder64}}    ];

    private static ReadOnlySpan<byte> s_stSzs =>
        Configuration.TARGET_64BIT ? s_stSzs64 : s_stSzs32;

    private static ReadOnlySpan<byte> s_stSzs32 => [
{{genTypeStSzsBuilder32}}    ];

    private static ReadOnlySpan<byte> s_stSzs64 => [
{{genTypeStSzsBuilder64}}    ];

    extension(var_types varType)
    {
        public string Name
        {
            get
            {
                if (Configuration.DEBUG)
                {
                    switch (varType)
                    {
{{varTypeNameCasesBuilder}}                        default:
                        {
    JitExceptionHelpers.ThrowIndexOutOfRangeException(
        FatalJitErrorCode.NativeVariableTypeOrdinalArgumentIsInvalid,
        Configuration.DETAILED_FATAL_ERROR_MESSAGES ? varType : default);
    return default!;
}
                    }
                }

                return varType.ToString();
            }
        }
    }
}
""");
    }

    private static StringBuilder GenerateVarTypeTableField(int fieldIndex, bool target64Bit, bool emitAttr = false)
    {
        // Resolve target-width macros before emitting the span literals.
        return ProcessMacroBasedFile(@"Inputs\typelist.h", "DEF_TP(", (builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 13)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var value = GetVarTypeTableValue(parts[fieldIndex].AsSpan().Trim().ToString(), target64Bit);

            if (emitAttr && int.TryParse(value, out _))
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        (emitAttr)({value}), // TYP_{name}");
            }
            else
            {
                _ = builder.AppendLine(CultureInfo.InvariantCulture, $"        {value}, // TYP_{name}");
            }
        });
    }

    private static string GetVarTypeTableValue(string value, bool target64Bit)
    {
        return value switch {
            "PS" => target64Bit ? "8" : "4",
            "PST" => target64Bit ? "2" : "1",
            "EPS" => target64Bit ? "EA_8BYTE" : "EA_4BYTE",
            "GCS" => target64Bit ? "EA_GCREF_FLG | EA_8BYTE" : "EA_GCREF_FLG | EA_4BYTE",
            "BRS" => target64Bit ? "EA_BYREF_FLG | EA_8BYTE" : "EA_BYREF_FLG | EA_4BYTE",
            _ => value
                .Replace("VTF_I32", target64Bit ? "VTF_ANY" : "VTF_I", StringComparison.Ordinal)
                .Replace("VTF_I64", target64Bit ? "VTF_I" : "VTF_ANY", StringComparison.Ordinal),
        };
    }

    private static void GenerateVNFunc()
    {
        var builder1 = ProcessGenTreeOpDefinitions((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    VNF_{name},");
        });

        var builder2 = ProcessMacroBasedFile(@"Inputs\valuenumfuncs.h", "ValueNumFuncDef(", (builder, inputFile, line, prefix, parts) => {
            if (line.Equals("#include \"hwintrinsiclist.h\"", StringComparison.Ordinal))
            {
                var hwiBuilder = ProcessHWIntrinsicListUnion((builder, inputFile, line, prefix, parts) => {
                    if (parts.Length is not 16 and not 18)
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }

                    var isa = parts[0].AsSpan().Trim();
                    var name = parts[1].AsSpan().Trim();

                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    VNF_HWI_{isa}_{name},");
                }, ValidateDuplicateHardwareIntrinsicVNAttributes);

                _ = builder.Append(hwiBuilder);
                return;
            }

            if (parts.Length != 4)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    VNF_{name},");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\valuenum");

        File.WriteAllText(@"Outputs\jit\valuenum\VNFunc.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.VNFunc;

namespace RyuJitSharp;

public enum VNFunc
{
{{builder1}}    VNF_Boundary = GT_COUNT,

{{builder2}}    VNF_COUNT,
}
""");
    }

    private static void GenerateVNFuncExtensions()
    {
        var builder1 = ProcessGenTreeOpDefinitions((builder, inputFile, line, prefix, parts) => {
            if (parts.Length != 5)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var commute = parts[2].AsSpan().Trim();
            var illegalAsVNFunc = parts[3].AsSpan().Trim();
            var flags = parts[4].AsSpan().Trim();

            Debug.Assert(commute.Equals("0", StringComparison.Ordinal) || commute.Equals("1", StringComparison.Ordinal));
            Debug.Assert(illegalAsVNFunc.Equals("0", StringComparison.Ordinal) || illegalAsVNFunc.Equals("1", StringComparison.Ordinal));

            var arity = name.Equals("SELECT", StringComparison.Ordinal) ? 3
                : (flags.Contains("GTK_UNOP", StringComparison.Ordinal) ? 1 : 0)
                    | (flags.Contains("GTK_BINOP", StringComparison.Ordinal) ? 2 : 0);
            var attributes = EncodeValueNumAttributes(arity, commute.Equals("1", StringComparison.Ordinal), knownNonNull: false);
            attributes |= illegalAsVNFunc.Equals("1", StringComparison.Ordinal) ? (byte)1 : (byte)0;

            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        (ValueNumStore.VNFOpAttrib)0x{attributes:X2}, // VNF_{name}");
        });

        var builder2 = ProcessMacroBasedFile(@"Inputs\valuenumfuncs.h", "ValueNumFuncDef(", (builder, inputFile, line, prefix, parts) => {
            if (line.Equals("#include \"hwintrinsiclist.h\"", StringComparison.Ordinal))
            {
                var hwiBuilder = ProcessHWIntrinsicListUnion((builder, inputFile, line, prefix, parts) => {
                    if (parts.Length is not 16 and not 18)
                    {
                        ThrowInvalidDataException($"Invalid line format: '{line}'");
                    }

                    var isa = parts[0].AsSpan().Trim();
                    var name = parts[1].AsSpan().Trim();
                    var numArgs = parts[3].AsSpan().Trim();
                    var flags = parts[(parts.Length is 18) ? 17 : 15].AsSpan().Trim();

                    var argumentCount = int.Parse(numArgs, CultureInfo.InvariantCulture);
                    var arity = argumentCount == -1 ? -1 : argumentCount + 1;
                    var commute = flags.Contains("HW_Flag_Commutative", StringComparison.Ordinal);
                    var attributes = EncodeValueNumAttributes(arity, commute, knownNonNull: false);

                    _ = builder.AppendLine(CultureInfo.InvariantCulture,
                        $"        (ValueNumStore.VNFOpAttrib)0x{attributes:X2}, // VNF_HWI_{isa}_{name}");
                }, ValidateDuplicateHardwareIntrinsicVNAttributes);

                _ = builder.Append(hwiBuilder);
                return;
            }

            if (parts.Length != 4)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var arity = parts[1].AsSpan().Trim();
            var commute = parts[2].AsSpan().Trim();
            var knownNonNull = parts[3].AsSpan().Trim();

            var attributes = EncodeValueNumAttributes(int.Parse(arity, CultureInfo.InvariantCulture),
                bool.Parse(commute), bool.Parse(knownNonNull));
            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        (ValueNumStore.VNFOpAttrib)0x{attributes:X2}, // VNF_{name}");
        });

        _ = Directory.CreateDirectory(@"Outputs\jit\valuenum");

        var validationBuilder = ProcessMacroBasedFile(@"Inputs\valuenumfuncs.h", "ValueNumFuncDef(", (builder, inputFile, line, prefix, parts) => {
            if (line.Equals("#include \"hwintrinsiclist.h\"", StringComparison.Ordinal))
            {
                _ = builder.AppendLine("""
        if (Configuration.FEATURE_HW_INTRINSICS)
        {
            for (var tableIndex = 0; tableIndex < HWIntrinsicInfo.GetNativeTableEntryCount(); tableIndex++)
            {
                var id = HWIntrinsicInfo.GetIntrinsicIdForNativeTableIndex(tableIndex);
                var func = VNF_HWI_FIRST + (id - NI_HW_INTRINSIC_START - 1);
                var numArgs = HWIntrinsicInfo.lookupNumArgs(id);
                ValueNumStore.SetValidationAttributes(attributes, func, numArgs == -1 ? -1 : numArgs + 1,
                    HWIntrinsicInfo.IsCommutative(id), knownNonNull: false);
            }
        }
""");
                return;
            }

            if (parts.Length != 4)
            {
                ThrowInvalidDataException($"Invalid line format: '{line}'");
            }

            var name = parts[0].AsSpan().Trim();
            var arity = parts[1].AsSpan().Trim();
            var commute = parts[2].AsSpan().Trim();
            var knownNonNull = parts[3].AsSpan().Trim();
            _ = builder.AppendLine(CultureInfo.InvariantCulture,
                $"        ValueNumStore.SetValidationAttributes(attributes, VNF_{name}, {arity}, {commute}, {knownNonNull});");
        });

        File.WriteAllText(@"Outputs\jit\valuenum\VNFuncExtensions.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public static partial class VNFuncExtensions
{
    private static ReadOnlySpan<ValueNumStore.VNFOpAttrib> s_attribs => [
{{builder1}}        0, // VNF_Boundary
{{builder2}}    ];

    [System.Diagnostics.Conditional("DEBUG")]
    internal static void InitializeValidationAttributes(Span<ValueNumStore.VNFOpAttrib> attributes)
    {
{{validationBuilder}}    }
}
""");
    }

    private static byte EncodeValueNumAttributes(int arity, bool commute, bool knownNonNull)
    {
        // Match ValueNumStore's VNFOA encoding: commute bit 1, arity bits 2-4, non-null bit 5.
        var attributes = (Math.Max(arity, 0) << 2) & 0x1C;
        attributes |= commute ? 0x02 : 0;
        attributes |= knownNonNull ? 0x20 : 0;
        return (byte)attributes;
    }

    private static void ProcessInstructionSetDesc()
    {
        var lines = File.ReadAllLines(@"Inputs\InstructionSetDesc.txt");

        var insSetBuilder = new StringBuilder();
        var insSetFlagsBuilder = new StringBuilder();
        var ensureValidBuilder = new StringBuilder();
        var insSetToStringBuilder = new StringBuilder();
        var nativeInstructionSetEnumBuilder = new StringBuilder();
        var fromR2RInsSetBuilders = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var r2rInsSetBuilder = new StringBuilder();

        var previousTargetArchInsSetFlags = "";
        var previousTargetArchEnsureValid = "";
        var previousTargetArchR2RInsSet = "";

        var addedInsSet = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var managedInstructionSetOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var nativeInstructionSetOrdinals = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var definedArchitectures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var instructionSetsByArchitecture = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var vectorInstructionSets = new List<(string Architecture, string Name)>();

        foreach (var line in lines)
        {
            var trimmedLine = line.Trim();

            if (string.IsNullOrEmpty(trimmedLine) || trimmedLine.StartsWith(';', StringComparison.Ordinal))
            {
                continue;
            }

            var parts = trimmedLine.Split(',');
            var kind = parts[0].Trim();

            if (kind.Equals("definearch", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 6 || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2]))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                if (!definedArchitectures.Add(parts[1].Trim()))
                {
                    ThrowInvalidDataException($"Architecture defined more than once: '{line}'");
                }

                continue;
            }

            if (kind.Equals("copyinstructionsets", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 3 || !definedArchitectures.Contains(parts[1].Trim()) || !definedArchitectures.Contains(parts[2].Trim()))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                continue;
            }

            if (kind.Equals("instructionsetgroup", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 4 || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[3]))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var architectures = parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                if (architectures.Length is 0)
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                foreach (var architecture in architectures)
                {
                    if (!definedArchitectures.Contains(architecture))
                    {
                        ThrowInvalidDataException($"Undefined architecture in instruction-set group: '{line}'");
                    }
                }

                continue;
            }

            if (kind.Equals("vectorinstructionset", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 3 || !definedArchitectures.Contains(parts[1].Trim()) || string.IsNullOrWhiteSpace(parts[2]))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                vectorInstructionSets.Add((NormalizeTargetArch(parts[1].Trim()), parts[2].Trim()));
                continue;
            }

            if (kind.Equals("instructionset", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 7 || !definedArchitectures.Contains(parts[1].Trim()) || string.IsNullOrWhiteSpace(parts[5]))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var targetArch = NormalizeTargetArch(parts[1].Trim());
                var name = parts[5].Trim();

                if (!instructionSetsByArchitecture.TryGetValue(targetArch, out var instructionSets))
                {
                    instructionSets = [with(StringComparer.OrdinalIgnoreCase)];
                    instructionSetsByArchitecture[targetArch] = instructionSets;
                }

                _ = instructionSets.Add(name);

                if (!addedInsSet.TryGetValue(targetArch, out var addedInsSetForTargetArch))
                {
                    addedInsSetForTargetArch = [with(StringComparer.OrdinalIgnoreCase)];
                    addedInsSet[targetArch] = addedInsSetForTargetArch;
                }

                if (addedInsSetForTargetArch.Add(name))
                {
                    AddManagedInstructionSet(name);
                }

                _ = AddNativeInstructionSet(targetArch, name);

                // Prefer the canonical ReadyToRun name when the descriptor also provides an xarch alias.
                var r2rName = parts[3].Trim();

                if (string.IsNullOrEmpty(r2rName))
                {
                    r2rName = parts[2].Trim();
                }

                var r2rValue = parts[4].Trim();

                if (!string.IsNullOrEmpty(r2rName))
                {
                    if (!fromR2RInsSetBuilders.TryGetValue(targetArch, out var targetFromR2RInsSetBuilder))
                    {
                        targetFromR2RInsSetBuilder = new StringBuilder();
                        fromR2RInsSetBuilders.Add(targetArch, targetFromR2RInsSetBuilder);
                    }

                    _ = targetFromR2RInsSetBuilder.AppendLine(CultureInfo.InvariantCulture, $"            READYTORUN_INSTRUCTION_{r2rName} => InstructionSet_{name},");

                    _ = AppendIfDefWhenRequired(r2rInsSetBuilder, ref previousTargetArchR2RInsSet, targetArch, allowElif: true);
                    _ = r2rInsSetBuilder.AppendLine(CultureInfo.InvariantCulture, $"            READYTORUN_INSTRUCTION_{r2rName} = {r2rValue},");
                }
                continue;
            }

            if (kind.Equals("instructionset64bit", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 3 || !definedArchitectures.Contains(parts[1].Trim()) || string.IsNullOrWhiteSpace(parts[2]))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var targetArchSuffix = parts[1].Trim();
                var targetArch = targetArchSuffix.ToUpper(CultureInfo.InvariantCulture);

                if (targetArch.Equals("X86", StringComparison.OrdinalIgnoreCase))
                {
                    targetArch = "AMD64";
                    targetArchSuffix = "X64";
                }
                else if (targetArch.Equals("ARM64", StringComparison.OrdinalIgnoreCase))
                {
                    targetArchSuffix = "Arm64";
                }

                var name = parts[2].Trim();
                var managedName = $"{name}_{targetArchSuffix}";
                AddManagedInstructionSet(managedName);
                _ = AddNativeInstructionSet(targetArchSuffix is "X64" ? "XARCH" : "ARM64", managedName);

                if (!AppendConfigurationWhenRequired(insSetFlagsBuilder, ref previousTargetArchInsSetFlags, targetArch, "        "))
                {
                    _ = insSetFlagsBuilder.AppendLine();
                }

                AppendIndentedLines(insSetFlagsBuilder, $$"""
        if (HasInstructionSet(InstructionSet_{{name}}))
        {
            AddInstructionSet(InstructionSet_{{name}}_{{targetArchSuffix}});
        }
""", "    ");

                if (!AppendConfigurationWhenRequired(ensureValidBuilder, ref previousTargetArchEnsureValid, targetArch, "            "))
                {
                    _ = ensureValidBuilder.AppendLine();
                }
                AppendIndentedLines(ensureValidBuilder, $$"""
            if (resultFlags.HasInstructionSet(InstructionSet_{{name}}) && !resultFlags.HasInstructionSet(InstructionSet_{{name}}_{{targetArchSuffix}}))
            {
                resultFlags.RemoveInstructionSet(InstructionSet_{{name}});
            }

            if (resultFlags.HasInstructionSet(InstructionSet_{{name}}_{{targetArchSuffix}}) && !resultFlags.HasInstructionSet(InstructionSet_{{name}}))
            {
                resultFlags.RemoveInstructionSet(InstructionSet_{{name}}_{{targetArchSuffix}});
            }
""", "    ");

                continue;
            }

            if (kind.Equals("implication", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length != 4 || !definedArchitectures.Contains(parts[1].Trim()) ||
                    string.IsNullOrWhiteSpace(parts[2]) || string.IsNullOrWhiteSpace(parts[3]))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }

                var targetArch = NormalizeTargetArch(parts[1].Trim());
                var name = parts[2].Trim();
                var dependency = parts[3].Trim();

                if (!AppendConfigurationWhenRequired(ensureValidBuilder, ref previousTargetArchEnsureValid, targetArch, "            "))
                {
                    _ = ensureValidBuilder.AppendLine();
                }

                AppendIndentedLines(ensureValidBuilder, $$"""
            if (resultFlags.HasInstructionSet(InstructionSet_{{name}}) && !resultFlags.HasInstructionSet(InstructionSet_{{dependency}}))
            {
                resultFlags.RemoveInstructionSet(InstructionSet_{{name}});
            }
""", "    ");

                continue;
            }

            ThrowInvalidDataException($"Unsupported instruction-set descriptor '{kind}': '{line}'");
        }

        foreach (var (architecture, name) in vectorInstructionSets)
        {
            if (!instructionSetsByArchitecture.TryGetValue(architecture, out var instructionSets) || !instructionSets.Contains(name))
            {
                ThrowInvalidDataException($"Vector instruction set '{name}' is not defined for '{architecture}'");
            }
        }

        _ = AppendConfigurationWhenRequired(insSetFlagsBuilder, ref previousTargetArchInsSetFlags, "", "        ");
        _ = AppendConfigurationWhenRequired(ensureValidBuilder, ref previousTargetArchEnsureValid, "", "            ");

        var fromR2RInsSetBuilder = new StringBuilder();

        string[] targetArchitectures = ["XARCH", "ARM64", "RISCV64", "WASM32"];

        foreach (var targetArch in targetArchitectures)
        {
            if (!fromR2RInsSetBuilders.TryGetValue(targetArch, out var targetBuilder))
            {
                continue;
            }

            _ = fromR2RInsSetBuilder.AppendLine(CultureInfo.InvariantCulture, $"        if ({GetConfigurationTarget(targetArch)})");
            _ = fromR2RInsSetBuilder.AppendLine("        {");
            _ = fromR2RInsSetBuilder.AppendLine("            return r2rSet switch {");
            _ = fromR2RInsSetBuilder.Append(targetBuilder);
            _ = fromR2RInsSetBuilder.AppendLine("                _ => InstructionSet_ILLEGAL,");
            _ = fromR2RInsSetBuilder.AppendLine("            };");
            _ = fromR2RInsSetBuilder.AppendLine("        }");
            _ = fromR2RInsSetBuilder.AppendLine();
        }

        _ = fromR2RInsSetBuilder.AppendLine("        return InstructionSet_ILLEGAL;");

        var nativeInstructionSetMapBuilder = new StringBuilder();
        AppendNativeInstructionSetMap(nativeInstructionSetMapBuilder, "xarch32", managedInstructionSetOrdinals, nativeInstructionSetOrdinals, "XARCH", excludeX64: true);
        AppendNativeInstructionSetMap(nativeInstructionSetMapBuilder, "xarch64", managedInstructionSetOrdinals, nativeInstructionSetOrdinals, "XARCH", excludeX64: false);
        AppendNativeInstructionSetMap(nativeInstructionSetMapBuilder, "arm64", managedInstructionSetOrdinals, nativeInstructionSetOrdinals, "ARM64", excludeX64: false);
        AppendNativeInstructionSetMap(nativeInstructionSetMapBuilder, "riscv64", managedInstructionSetOrdinals, nativeInstructionSetOrdinals, "RISCV64", excludeX64: false);
        AppendNativeInstructionSetMap(nativeInstructionSetMapBuilder, "wasm", managedInstructionSetOrdinals, nativeInstructionSetOrdinals, "WASM32", excludeX64: false);

        _ = Directory.CreateDirectory(@"Outputs\inc\corinfoinstructionset");

        File.WriteAllText(@"Outputs\inc\corinfoinstructionset\CORINFO_InstructionSet.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

global using static RyuJitSharp.ManagedInstructionSet;

namespace RyuJitSharp;

public enum ManagedInstructionSet
{
    InstructionSet_ILLEGAL = 0,

{{insSetBuilder}}

    InstructionSet_Vector = 126,
    InstructionSet_NONE = 127,
}

// Target-prefixed aliases retain the native ordinals sent across the EE ABI.
public enum CORINFO_InstructionSet : int
{
    Illegal = 0,
{{nativeInstructionSetEnumBuilder}}
    Vector = 126,
    None = 127,
}
""");
            
        File.WriteAllText(@"Outputs\inc\corinfoinstructionset\CORINFO_InstructionSetFlags.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial struct CORINFO_InstructionSetFlags
{
    public void Set64BitInstructionSetVariants()
    {
{{insSetFlagsBuilder}}
    }
}
""");

        File.WriteAllText(@"Outputs\inc\corinfoinstructionset\Globals.generated.cs", $$"""
// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Runtime.CompilerServices;

namespace RyuJitSharp;

public partial class Globals
{
    // byte.MaxValue marks a managed identity that has no ordinal for that target.
{{nativeInstructionSetMapBuilder}}

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> GetNativeInstructionSetOrdinals()
    {
        if (Configuration.TARGET_XARCH)
        {
            return Configuration.TARGET_64BIT ? s_xarch64NativeInstructionSetOrdinals : s_xarch32NativeInstructionSetOrdinals;
        }

        if (Configuration.TARGET_ARM64)
        {
            return s_arm64NativeInstructionSetOrdinals;
        }

        if (Configuration.TARGET_RISCV64)
        {
            return s_riscv64NativeInstructionSetOrdinals;
        }

        if (Configuration.TARGET_WASM)
        {
            return s_wasmNativeInstructionSetOrdinals;
        }

        return ReadOnlySpan<byte>.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> GetManagedInstructionSetOrdinals()
    {
        if (Configuration.TARGET_XARCH)
        {
            return Configuration.TARGET_64BIT ? s_xarch64ManagedInstructionSetOrdinals : s_xarch32ManagedInstructionSetOrdinals;
        }

        if (Configuration.TARGET_ARM64)
        {
            return s_arm64ManagedInstructionSetOrdinals;
        }

        if (Configuration.TARGET_RISCV64)
        {
            return s_riscv64ManagedInstructionSetOrdinals;
        }

        if (Configuration.TARGET_WASM)
        {
            return s_wasmManagedInstructionSetOrdinals;
        }

        return ReadOnlySpan<byte>.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetNativeInstructionSetOrdinal(ManagedInstructionSet instructionSet, out int nativeOrdinal)
    {
        if (instructionSet is InstructionSet_ILLEGAL or InstructionSet_Vector or InstructionSet_NONE)
        {
            nativeOrdinal = (int)instructionSet;
            return true;
        }

        var managedOrdinal = (int)instructionSet;
        var nativeOrdinals = GetNativeInstructionSetOrdinals();

        if (managedOrdinal >= 0 && managedOrdinal < nativeOrdinals.Length)
        {
            var value = GetRvaSpanEntry(nativeOrdinals, managedOrdinal);

            if (value != byte.MaxValue)
            {
                nativeOrdinal = value;
                return true;
            }
        }

        nativeOrdinal = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetNativeInstructionSetOrdinal(ManagedInstructionSet instructionSet)
    {
        if (TryGetNativeInstructionSetOrdinal(instructionSet, out var nativeOrdinal))
        {
            return nativeOrdinal;
        }

        if (Configuration.DETAILED_FATAL_ERROR_MESSAGES)
        {
            JitExceptionHelpers.ThrowPlatformNotSupportedException(
                FatalJitErrorCode.InstructionSetIsUnavailableForThisTarget,
                InstructionSetToString(instructionSet));
        }

        JitExceptionHelpers.ThrowPlatformNotSupportedException(
            FatalJitErrorCode.InstructionSetIsUnavailableForThisTarget);
        return default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetManagedInstructionSet(int nativeOrdinal, out ManagedInstructionSet instructionSet)
    {
        if (nativeOrdinal is 0 or 126 or 127)
        {
            instructionSet = (ManagedInstructionSet)nativeOrdinal;
            return true;
        }

        var managedOrdinals = GetManagedInstructionSetOrdinals();

        if (nativeOrdinal >= 0 && nativeOrdinal < managedOrdinals.Length)
        {
            var value = GetRvaSpanEntry(managedOrdinals, nativeOrdinal);

            if (value != byte.MaxValue)
            {
                instructionSet = (ManagedInstructionSet)value;
                return true;
            }
        }

        instructionSet = InstructionSet_ILLEGAL;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static CORINFO_InstructionSet GetNativeInstructionSet(ManagedInstructionSet instructionSet)
        => (CORINFO_InstructionSet)GetNativeInstructionSetOrdinal(instructionSet);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static CORINFO_InstructionSetFlags EnsureInstructionSetFlagsAreValid(CORINFO_InstructionSetFlags input)
    {
        CORINFO_InstructionSetFlags oldFlags;
        var resultFlags = input;

        do
        {
            oldFlags = resultFlags;

{{ensureValidBuilder}}
        }
        while (!oldFlags.Equals(resultFlags));

        return resultFlags;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string InstructionSetToString(ManagedInstructionSet instructionSet)
    {
        return instructionSet switch {
{{insSetToStringBuilder}}

            _ => "UnknownInstructionSet",
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ManagedInstructionSet InstructionSetFromR2RInstructionSet(ReadyToRunInstructionSet r2rSet)
    {
{{fromR2RInsSetBuilder}}
    }
}
""");

        void AddManagedInstructionSet(string name)
        {
            if (managedInstructionSetOrdinals.ContainsKey(name))
            {
                return;
            }

            if (managedInstructionSetOrdinals.Count >= 125)
            {
                ThrowInvalidDataException("The managed instruction-set union exceeds the available CORINFO_InstructionSet values.");
            }

            var ordinal = managedInstructionSetOrdinals.Count + 1;
            managedInstructionSetOrdinals.Add(name, ordinal);
            _ = insSetBuilder.AppendLine(CultureInfo.InvariantCulture, $"    InstructionSet_{name} = {ordinal},");
            _ = insSetToStringBuilder.AppendLine(CultureInfo.InvariantCulture, $"            InstructionSet_{name} => \"{name}\",");
        }

        int AddNativeInstructionSet(string targetArch, string name)
        {
            if (!nativeInstructionSetOrdinals.TryGetValue(targetArch, out var nativeOrdinals))
            {
                nativeOrdinals = CreateNativeInstructionSetOrdinals();
                nativeInstructionSetOrdinals.Add(targetArch, nativeOrdinals);
            }

            if (nativeOrdinals.TryGetValue(name, out var existingOrdinal))
            {
                return existingOrdinal;
            }

            if (nativeOrdinals.Count >= 125)
            {
                ThrowInvalidDataException($"Native instruction-set ordinals exceed the available CORINFO_InstructionSet values for '{targetArch}'.");
            }

            var ordinal = nativeOrdinals.Count + 1;
            nativeOrdinals.Add(name, ordinal);
            _ = nativeInstructionSetEnumBuilder.AppendLine(CultureInfo.InvariantCulture,
                $"    InstructionSet_{targetArch}_{name} = {ordinal},");
            return ordinal;
        }

        static Dictionary<string, int> CreateNativeInstructionSetOrdinals()
        {
            return new Dictionary<string, int>(capacity: 0, comparer: StringComparer.OrdinalIgnoreCase);
        }

        void AppendNativeInstructionSetMap(
            StringBuilder builder,
            string targetName,
            Dictionary<string, int> managedOrdinals,
            Dictionary<string, Dictionary<string, int>> nativeOrdinals,
            string targetArch,
            bool excludeX64)
        {
            var managedToNative = Enumerable.Repeat(byte.MaxValue, managedOrdinals.Count + 1).ToArray();
            managedToNative[0] = 0;

            var nativeToManaged = Enumerable.Repeat(byte.MaxValue, 128).ToArray();
            nativeToManaged[0] = 0;
            nativeToManaged[126] = 126;
            nativeToManaged[127] = 127;

            if (nativeOrdinals.TryGetValue(targetArch, out var targetOrdinals))
            {
                foreach (var (name, nativeOrdinal) in targetOrdinals)
                {
                    if (excludeX64 && name.EndsWith("_X64", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var managedOrdinal = managedOrdinals[name];
                    managedToNative[managedOrdinal] = (byte)nativeOrdinal;
                    nativeToManaged[nativeOrdinal] = (byte)managedOrdinal;
                }
            }

            AppendByteMap(builder, $"s_{targetName}NativeInstructionSetOrdinals", managedToNative);
            AppendByteMap(builder, $"s_{targetName}ManagedInstructionSetOrdinals", nativeToManaged);
        }

        void AppendByteMap(StringBuilder builder, string name, byte[] values)
        {
            _ = builder.AppendLine(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<byte> {name} => [");

            for (var i = 0; i < values.Length; i += 16)
            {
                var count = Math.Min(16, values.Length - i);
                _ = builder.Append("        ");

                for (var j = 0; j < count; j++)
                {
                    if (j > 0)
                    {
                        _ = builder.Append(", ");
                    }

                    var value = values[i + j];
                    _ = builder.Append(value == byte.MaxValue ? "byte.MaxValue" : value.ToString(CultureInfo.InvariantCulture));
                }

                _ = builder.AppendLine(",");
            }

            _ = builder.AppendLine("    ];");
            _ = builder.AppendLine();
        }

        static bool AppendIfDefWhenRequired(StringBuilder builder, ref string previousTargetArch, string targetArch, bool allowElif = false)
        {
            var appended = false;

            if (!targetArch.Equals(previousTargetArch, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(previousTargetArch))
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"#if TARGET_{targetArch}");
                }
                else if (string.IsNullOrEmpty(targetArch))
                {
                    _ = builder.Append("#endif");
                }
                else if (allowElif)
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"#elif TARGET_{targetArch}");
                }
                else
                {
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $$"""
#endif

#if TARGET_{{targetArch}}
""");
                }

                previousTargetArch = targetArch;
                appended = true;
            }

            return appended;
        }

        static bool AppendConfigurationWhenRequired(StringBuilder builder, ref string previousTargetArch, string targetArch, string indent)
        {
            var appended = false;

            if (!targetArch.Equals(previousTargetArch, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(previousTargetArch))
                {
                    _ = builder.Append(indent);
                    _ = builder.AppendLine("}");
                    _ = builder.AppendLine();
                }

                if (!string.IsNullOrEmpty(targetArch))
                {
                    _ = builder.Append(indent);
                    _ = builder.AppendLine(CultureInfo.InvariantCulture, $"if ({GetConfigurationTarget(targetArch)})");
                    _ = builder.Append(indent);
                    _ = builder.AppendLine("{");
                }

                previousTargetArch = targetArch;
                appended = true;
            }

            return appended;
        }

        static string GetConfigurationTarget(string targetArch)
        {
            switch (targetArch)
            {
                case "AMD64":
                {
                    return "Configuration.TARGET_XARCH && Configuration.TARGET_64BIT";
                }

                case "XARCH":
                {
                    return "Configuration.TARGET_XARCH";
                }

                case "ARM64":
                {
                    return "Configuration.TARGET_ARM64";
                }

                case "RISCV64":
                {
                    return "Configuration.TARGET_RISCV64";
                }

                case "WASM32":
                {
                    return "Configuration.TARGET_WASM";
                }

                default:
                {
                    ThrowInvalidDataException($"Unsupported instruction-set target '{targetArch}'.");
                    return default!;
                }
            }
        }

        static void AppendIndentedLines(StringBuilder builder, string lines, string indent)
        {
            var normalizedLines = lines.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n');

            foreach (var line in normalizedLines.Split('\n'))
            {
                if (line.Length > 0)
                {
                    _ = builder.Append(indent);
                }

                _ = builder.AppendLine(line.TrimEnd('\r'));
            }
        }

        static string NormalizeTargetArch(string targetArch)
        {
            var normalizedTargetArch = targetArch.ToUpperInvariant();

            if (normalizedTargetArch is "X86" or "X64")
            {
                return "XARCH";
            }

            return normalizedTargetArch;
        }
    }

    private static StringBuilder ProcessHWIntrinsicList(Action<StringBuilder, string, string, string, string[]> callback)
        => ProcessMacroBasedFile(@"Inputs\hwintrinsiclist.h", "HARDWARE_INTRINSIC(", (builder, inputFile, line, prefix, parts) => {
            if (line.Equals("#include \"hwintrinsiclistxarch.h\"", StringComparison.Ordinal))
            {
                var xarchBuilder = ProcessHWIntrinsicListXarch(callback);
                _ = builder.Append(xarchBuilder);
            }
            else if (line.Equals("#include \"hwintrinsiclistarm64.h\"", StringComparison.Ordinal))
            {
                var arm64Builder = ProcessHWIntrinsicListArm64(callback);
                _ = builder.Append(arm64Builder);
            }
            else if (line.Equals("#include \"hwintrinsiclistwasm.h\"", StringComparison.Ordinal))
            {
                var wasmBuilder = ProcessMacroBasedFile(@"Inputs\hwintrinsiclistwasm.h", "HARDWARE_INTRINSIC(", callback);
                _ = builder.Append(wasmBuilder);
            }
            else
            {
                callback(builder, inputFile, line, prefix, parts);
            }
        });

    private static StringBuilder ProcessInstrs(Action<StringBuilder, string, string, string, string[]> callback) => ProcessMacroBasedFile(@"Inputs\instrs.h", "HARDWARE_INTRINSIC(", (builder, inputFile, line, prefix, parts) => {
        if (line.Equals("#include \"instrsxarch.h\"", StringComparison.Ordinal))
        {
            ReadOnlySpan<string> prefixes = [
                "INST0(",
                "INST1(",
                "INST2(",
                "INST3(", "INSTMUL(",
                "INST4(",
                "INST5(",
            ];

            var xarchBuilder = ProcessMacroBasedFile(@"Inputs\instrsxarch.h", prefixes, callback);
            _ = builder.Append(xarchBuilder);
        }
        else if (line.Equals("#include \"instrsarm.h\"", StringComparison.Ordinal))
        {
            ReadOnlySpan<string> prefixes = [
                "INST1(",
                "INST2(",
                "INST3(",
                "INST4(",
                "INST5(",
                "INST6(",
                "INST8(",
                "INST9(",
            ];

            var armBuilder = ProcessMacroBasedFile(@"Inputs\instrsarm.h", prefixes, callback);
            _ = builder.Append(armBuilder);
        }
        else if (line.Equals("#include \"instrsarm64.h\"", StringComparison.Ordinal))
        {
            ReadOnlySpan<string> prefixes = [
                "INST1(",
                "INST2(",
                "INST3(",
                "INST4(",
                "INST5(",
                "INST6(",
                "INST9(",
            ];

            var arm64Builder = ProcessMacroBasedFile(@"Inputs\instrsarm64.h", prefixes, callback);
            _ = builder.Append(arm64Builder);

            prefixes = [
                "INST1(",
                "INST2(",
                "INST3(",
                "INST4(",
                "INST5(",
                "INST6(",
                "INST7(",
                "INST8(",
                "INST9(",
                "INST11(",
                "INST13(",
            ];

            var arm64SveBuilder = ProcessMacroBasedFile(@"Inputs\instrsarm64sve.h", prefixes, callback);
            _ = builder.Append(arm64SveBuilder);
        }
        else if (line.Equals("#include \"instrsloongarch64.h\"", StringComparison.Ordinal))
        {
            ReadOnlySpan<string> prefixes = [
                "INST(",
            ];

            var loongarch64Builder = ProcessMacroBasedFile(@"Inputs\instrsloongarch64.h", prefixes, callback);
            _ = builder.Append(loongarch64Builder);
        }
        else if (line.Equals("#include \"instrsriscv64.h\"", StringComparison.Ordinal))
        {
            ReadOnlySpan<string> prefixes = [
                "INST(",
            ];

            var riscv64Builder = ProcessMacroBasedFile(@"Inputs\instrsriscv64.h", prefixes, callback);
            _ = builder.Append(riscv64Builder);
        }
        else if (line.Equals("#include \"instrswasm.h\"", StringComparison.Ordinal))
        {
            ReadOnlySpan<string> prefixes = [
                "INST(",
                "INST2(",
            ];

            var wasmBuilder = ProcessMacroBasedFile(@"Inputs\instrswasm.h", prefixes, callback);
            _ = builder.Append(wasmBuilder);
        }
        else
        {
            callback(builder, inputFile, line, prefix, parts);
        }
    });

    private static StringBuilder ProcessHWIntrinsicListXarch(Action<StringBuilder, string, string, string, string[]> callback)
        => ProcessMacroBasedFile(@"Inputs\hwintrinsiclistxarch.h", "HARDWARE_INTRINSIC(", callback);

    private static StringBuilder ProcessHWIntrinsicListArm64(Action<StringBuilder, string, string, string, string[]> callback) => ProcessMacroBasedFile(@"Inputs\hwintrinsiclistarm64.h", "HARDWARE_INTRINSIC(", (builder, inputFile, line, prefix, parts) => {
        if (line.Equals("#include \"hwintrinsiclistarm64sve.h\"", StringComparison.Ordinal))
        {
            var sveBuilder = ProcessMacroBasedFile(@"Inputs\hwintrinsiclistarm64sve.h", "HARDWARE_INTRINSIC(", callback);
            _ = builder.Append(sveBuilder);
        }
        else
        {
            callback(builder, inputFile, line, prefix, parts);
        }
    });

    private static StringBuilder ProcessHWIntrinsicListUnion(
        Action<StringBuilder, string, string, string, string[]> callback,
        Action<string[], string[]>? onDuplicate = null)
    {
        var seen = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var builder = new StringBuilder();

        foreach (var target in new[] { "XARCH", "ARM64", "WASM" })
        {
            _ = builder.Append(ProcessTargetHardwareIntrinsicList(target,
                (targetBuilder, inputFile, line, prefix, parts) =>
            {
                var identity = GetHardwareIntrinsicIdentity(parts);

                if (seen.TryGetValue(identity, out var previous))
                {
                    onDuplicate?.Invoke(previous, parts);
                    return;
                }

                seen.Add(identity, parts);
                callback(targetBuilder, inputFile, line, prefix, parts);
            }));
        }

        return builder;
    }

    private static void ValidateDuplicateHardwareIntrinsicVNAttributes(string[] previous, string[] duplicate)
    {
        var previousNumArgs = previous[3].Trim();
        var duplicateNumArgs = duplicate[3].Trim();
        var previousFlags = previous[(previous.Length is 18) ? 17 : 15].Trim();
        var duplicateFlags = duplicate[(duplicate.Length is 18) ? 17 : 15].Trim();
        var previousCommutative = previousFlags.Contains("HW_Flag_Commutative", StringComparison.Ordinal);
        var duplicateCommutative = duplicateFlags.Contains("HW_Flag_Commutative", StringComparison.Ordinal);

        if (!previousNumArgs.Equals(duplicateNumArgs, StringComparison.Ordinal) ||
            previousCommutative != duplicateCommutative)
        {
            var identity = GetHardwareIntrinsicIdentity(previous);
            ThrowInvalidDataException($"Hardware intrinsic VN attributes differ between target rows for '{identity}'.");
        }
    }

    private static StringBuilder ProcessMacroBasedFileUnion(
        string inputFile, string prefix, Action<StringBuilder, string, string, string, string[]> callback)
    {
        var lines = File.ReadAllLines(inputFile);
        return ProcessMacroBasedFile(inputFile, lines, [prefix], callback, includeAllConditionalBranches: true);
    }

    private static StringBuilder ProcessMacroBasedFileUnion(
        string inputFile, ReadOnlySpan<string> prefixes, Action<StringBuilder, string, string, string, string[]> callback)
    {
        var lines = File.ReadAllLines(inputFile);
        return ProcessMacroBasedFile(inputFile, lines, prefixes, callback, includeAllConditionalBranches: true);
    }

    private static StringBuilder ProcessMacroBasedFile(string inputFile, string prefix, Action<StringBuilder, string, string, string, string[]> callback)
        => ProcessMacroBasedFile(inputFile, [prefix], callback);

    private static StringBuilder ProcessMacroBasedFile(
        string inputFile,
        string prefix,
        Action<StringBuilder, string, string, string, string[]> callback,
        bool includeAllConditionalBranches)
    {
        var lines = File.ReadAllLines(inputFile);
        return ProcessMacroBasedFile(inputFile, lines, [prefix], callback,
            includeAllConditionalBranches: includeAllConditionalBranches);
    }

    private static StringBuilder ProcessMacroBasedFile(string inputFile, ReadOnlySpan<string> prefixes, Action<StringBuilder, string, string, string, string[]> callback)
    {
        var lines = File.ReadAllLines(inputFile);
        return ProcessMacroBasedFile(inputFile, lines, prefixes, callback);
    }

    private static StringBuilder ProcessMacroBasedFile(
        string inputFile, ReadOnlySpan<string> lines, ReadOnlySpan<string> prefixes,
        Action<StringBuilder, string, string, string, string[]> callback,
        Action<StringBuilder>? onConditionalRegionStart = null,
        Action<StringBuilder>? onConditionalRegionEnd = null,
        bool includeAllConditionalBranches = false)
    {
        var builder = new StringBuilder();

        var skipUntilEndif = 0;
        var skipLineContinuation = false;

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var trimmedLine = line.AsSpan().Trim();

            if (trimmedLine.Length == 0)
            {
                continue;
            }

            if (trimmedLine.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmedLine.StartsWith("/*", StringComparison.Ordinal))
            {
                if (trimmedLine.Contains("*/", StringComparison.Ordinal))
                {
                    continue;
                }

                var nextLineIndex = lineIndex + 1;

                while (nextLineIndex < lines.Length)
                {
                    var nextLine = lines[nextLineIndex];

                    if (nextLine.Contains("*/", StringComparison.Ordinal))
                    {
                        lineIndex = nextLineIndex;
                        break;
                    }
                    nextLineIndex++;
                }

                Debug.Assert(lineIndex == nextLineIndex);
                continue;
            }

            if (skipLineContinuation)
            {
                skipLineContinuation = trimmedLine[^1] is '\\';
                continue;
            }

            if (trimmedLine.StartsWith('#'))
            {
                trimmedLine = trimmedLine[1..].Trim();

                var directive = ExtractDirective(trimmedLine, out var bytesConsumed);

                if (string.IsNullOrEmpty(directive))
                {
                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                }
                trimmedLine = trimmedLine[bytesConsumed..].Trim();

                if (includeAllConditionalBranches)
                {
                    if (directive.Equals("#include ", StringComparison.Ordinal))
                    {
                        callback(builder, inputFile, line, "", []);
                    }
                    continue;
                }

                if (skipUntilEndif != 0)
                {
                    if (directive.StartsWith("#if ", StringComparison.OrdinalIgnoreCase))
                    {
                        skipUntilEndif++;
                    }
                    else if (directive.Equals("#endif", StringComparison.Ordinal))
                    {
                        skipUntilEndif--;
                    }
                    continue;
                }

                if (directive.Equals("#define ", StringComparison.Ordinal))
                {
                    if (trimmedLine[^1] == '\\')
                    {
                        skipLineContinuation = true;
                    }
                    continue;
                }
                else if (directive.Equals("#include ", StringComparison.Ordinal))
                {
                    callback(builder, inputFile, line, "", []);
                    continue;
                }
                else if (directive.Equals("#undef ", StringComparison.Ordinal))
                {
                    continue;
                }

                Debug.Assert((trimmedLine.Length == 0) || (trimmedLine[^1] != '\\'));
                Debug.Assert(skipUntilEndif == 0);

                var commentStart = trimmedLine.IndexOf("//", StringComparison.Ordinal);

                if (commentStart is not -1)
                {
                    trimmedLine = trimmedLine[..commentStart];
                }

                if (trimmedLine.Length is not 0)
                {
                    if (trimmedLine.Contains("defined(", StringComparison.Ordinal))
                    {
                        trimmedLine = trimmedLine.ToString().Replace("defined(", "(", StringComparison.Ordinal);
                    }

                    if (trimmedLine.Contains("defined (", StringComparison.Ordinal))
                    {
                        trimmedLine = trimmedLine.ToString().Replace("defined (", "(", StringComparison.Ordinal);
                    }
                }
                trimmedLine = trimmedLine.Trim();

                if (trimmedLine.Length is not 0)
                {
                    if (directive.Equals("#error ", StringComparison.Ordinal))
                    {
                        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{directive}{trimmedLine}");
                        continue;
                    }

                    var regionStart = lineIndex;
                    var regionEnd = -1;

                    if (directive.StartsWith("#if ", StringComparison.Ordinal) ||
                        directive.Equals("#elif ", StringComparison.Ordinal) ||
                        directive.Equals("#else", StringComparison.Ordinal))
                    {
                        var nextLineIndex = lineIndex + 1;
                        var depth = 1;
                        var regionContainsOnlyDefines = true;

                        while (nextLineIndex < lines.Length)
                        {
                            var nextLine = lines[nextLineIndex].AsSpan().Trim();

                            if (nextLine.StartsWith('#'))
                            {
                                nextLine = nextLine[1..].Trim();

                                var nextDirective = ExtractDirective(nextLine, out _);

                                if (nextDirective.StartsWith("#if ", StringComparison.Ordinal))
                                {
                                    depth++;
                                }
                                else
                                {
                                    var isEndif = nextDirective.Equals("#endif", StringComparison.Ordinal);

                                    if (isEndif ||
                                        nextDirective.Equals("#elif ", StringComparison.Ordinal) ||
                                        nextDirective.Equals("#else", StringComparison.Ordinal))
                                    {
                                        if (depth == 1)
                                        {
                                            regionEnd = nextLineIndex;

                                            if (!regionContainsOnlyDefines || isEndif)
                                            {
                                                break;
                                            }
                                        }
                                        else if (isEndif)
                                        {
                                            depth--;
                                        }
                                    }
                                    else if (!nextDirective.Equals("#define ", StringComparison.Ordinal) &&
                                             !nextDirective.Equals("#undef ", StringComparison.Ordinal))
                                    {
                                        regionContainsOnlyDefines = false;

                                        if (regionEnd != -1)
                                        {
                                            ThrowInvalidDataException($"Invalid line format: '{line}'");
                                        }
                                    }
                                }
                            }
                            else if (nextLine.Length is not 0)
                            {
                                regionContainsOnlyDefines = false;

                                if (regionEnd != -1)
                                {
                                    ThrowInvalidDataException($"Invalid line format: '{line}'");
                                }
                            }
                            nextLineIndex++;
                        }
                        Debug.Assert(regionEnd != -1);

                        if (regionContainsOnlyDefines)
                        {
                            lineIndex = regionEnd;
                            continue;
                        }
                    }

                    var separator = "";
                    var conditionBuilder = new StringBuilder();

                    foreach (var conditionRange in trimmedLine.Split(' '))
                    {
                        var condition = trimmedLine[conditionRange].Trim();

                        if ((condition[0] == '(') && (condition[^1] == ')'))
                        {
                            condition = condition[1..^1];
                        }
                        else if ((condition[0] == '!') && (condition[1] == '(') && (condition[^1] == ')'))
                        {
                            condition = condition[2..^1];

                            if (string.IsNullOrEmpty(separator))
                            {
                                directive += '!';
                            }
                            else
                            {
                                condition = $"!{condition}";
                            }
                        }

                        if (directive.Equals("#if !", StringComparison.Ordinal))
                        {
                            foreach (var prefix in prefixes)
                            {
                                if (condition.Equals(prefix.AsSpan(0, prefix.Length - 1), StringComparison.OrdinalIgnoreCase))
                                {
                                    skipUntilEndif = 1;
                                    break;
                                }
                            }

                            if (skipUntilEndif != 0)
                            {
                                break;
                            }
                        }

                        _ = conditionBuilder.Append(CultureInfo.InvariantCulture, $"{separator}{condition}");
                        separator = " ";
                    }

                    if (skipUntilEndif != 0)
                    {
                        continue;
                    }
                    

                    if (regionEnd != -1)
                    {
                        var regionBuilder = new StringBuilder();
                        onConditionalRegionStart?.Invoke(regionBuilder);
                        _ = regionBuilder.Append(ProcessMacroBasedFile(
                            inputFile, lines[(regionStart + 1)..regionEnd], prefixes, callback,
                            onConditionalRegionStart, onConditionalRegionEnd));
                        onConditionalRegionEnd?.Invoke(regionBuilder);

                        if (regionBuilder.Length >= 6 &&
                            regionBuilder[0] == '#' &&
                            regionBuilder[1] == 'e' &&
                            regionBuilder[2] == 'n' &&
                            regionBuilder[3] == 'd' &&
                            regionBuilder[4] == 'i' &&
                            regionBuilder[5] == 'f')
                        {
                            var length = 6;

                            if (regionBuilder[length] == '\r')
                            {
                                length++;
                            }
                            if (regionBuilder[length] == '\n')
                            {
                                length++;
                            }

                            _ = regionBuilder.Remove(0, length);
                            _ = builder.AppendLine("#endif");
                        }

                        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{directive}{conditionBuilder}");
                        _ = builder.Append(regionBuilder);

                        lineIndex = regionEnd - 1;
                        continue;
                    }
                    else
                    {
                        _ = builder.AppendLine(CultureInfo.InvariantCulture, $"{directive}{conditionBuilder}");
                    }
                }
                else
                {
                    _ = builder.AppendLine(directive);
                }
                continue;
            }

            if (skipUntilEndif != 0)
            {
                continue;
            }

            foreach (var prefix in prefixes)
            {
                if (!TryExtractMacroContents(lines, ref lineIndex, line, prefix, out var parts))
                {
                    continue;
                }
                callback(builder, inputFile, line, prefix, parts);
            }
        }
        return builder;

        static string ExtractDirective(ReadOnlySpan<char> trimmedLine, out int bytesConsumed)
        {
            var directive = "";

            if (trimmedLine.StartsWith("if ", StringComparison.Ordinal))
            {
                directive = "#if ";
                bytesConsumed = 3;
            }
            else if (trimmedLine.StartsWith("ifdef ", StringComparison.Ordinal))
            {
                directive = "#if ";
                bytesConsumed = 6;
            }
            else if (trimmedLine.StartsWith("ifndef ", StringComparison.Ordinal))
            {
                directive = "#if !";
                bytesConsumed = 7;
            }
            else if (trimmedLine.StartsWith("elif ", StringComparison.Ordinal))
            {
                directive = "#elif ";
                bytesConsumed = 5;
            }
            else if (trimmedLine.StartsWith("else", StringComparison.Ordinal))
            {
                directive = "#else";
                bytesConsumed = trimmedLine.Length;
            }
            else if (trimmedLine.StartsWith("endif", StringComparison.Ordinal))
            {
                directive = "#endif";
                bytesConsumed = trimmedLine.Length;
            }
            else if (trimmedLine.StartsWith("error ", StringComparison.Ordinal))
            {
                directive = "#error ";
                bytesConsumed = 6;
            }
            else if (trimmedLine.StartsWith("define ", StringComparison.Ordinal))
            {
                directive = "#define ";
                bytesConsumed = 7;
            }
            else if (trimmedLine.StartsWith("include ", StringComparison.Ordinal))
            {
                directive = "#include ";
                bytesConsumed = 8;
            }
            else if (trimmedLine.StartsWith("undef ", StringComparison.Ordinal))
            {
                directive = "#undef ";
                bytesConsumed = 6;
            }
            else
            {
                bytesConsumed = 0;
            }
            return directive;
        }
    }

    private static StringBuilder ProcessRegister(Action<StringBuilder, string, string, string, string[]> callback, bool includeRegAlias) => ProcessMacroBasedFile(@"Inputs\register.h", "REGDEF(", (builder, inputFile, line, prefix, parts) => {
        ReadOnlySpan<string> prefixes = [
            "REGDEF(",
            "REGALIAS(",
        ];

        if (!includeRegAlias)
        {
            prefixes = prefixes[..1];
        }

        if (line.Equals("#include \"registerx86.h\"", StringComparison.Ordinal))
        {
            var x86Builder = ProcessMacroBasedFile(@"Inputs\registerx86.h", prefixes, callback);
            _ = builder.Append(x86Builder);
        }
        else if (line.Equals("#include \"registeramd64.h\"", StringComparison.Ordinal))
        {
            var amd64Builder = ProcessMacroBasedFile(@"Inputs\registeramd64.h", prefixes, callback);
            _ = builder.Append(amd64Builder);
        }
        else if (line.Equals("#include \"registerarm.h\"", StringComparison.Ordinal))
        {
            var armBuilder = ProcessMacroBasedFile(@"Inputs\registerarm.h", prefixes, callback);
            _ = builder.Append(armBuilder);
        }
        else if (line.Equals("#include \"registerarm64.h\"", StringComparison.Ordinal))
        {
            var arm64Builder = ProcessMacroBasedFile(@"Inputs\registerarm64.h", prefixes, callback);
            _ = builder.Append(arm64Builder);
        }
        else if (line.Equals("#include \"registerloongarch64.h\"", StringComparison.Ordinal))
        {
            var loongarch64Builder = ProcessMacroBasedFile(@"Inputs\registerloongarch64.h", prefixes, callback);
            _ = builder.Append(loongarch64Builder);
        }
        else if (line.Equals("#include \"registerriscv64.h\"", StringComparison.Ordinal))
        {
            var riscv64Builder = ProcessMacroBasedFile(@"Inputs\registerriscv64.h", prefixes, callback);
            _ = builder.Append(riscv64Builder);
        }
        else if (line.Equals("#include \"registerwasm.h\"", StringComparison.Ordinal))
        {
            var wasmBuilder = ProcessMacroBasedFile(@"Inputs\registerwasm.h", prefixes, callback);
            _ = builder.Append(wasmBuilder);
        }
        else
        {
            callback(builder, inputFile, line, prefix, parts);
        }
    });

    private static bool TryExtractMacroContents(ReadOnlySpan<string> lines, ref int lineIndex, string line, ReadOnlySpan<char> prefix, out string[] parts)
    {
        var macro = line.AsSpan().Trim();

        if (!macro.StartsWith(prefix, StringComparison.Ordinal))
        {
            parts = [];
            return false;
        }

        macro = macro[prefix.Length..];
        var commentStart = macro.IndexOf("//", StringComparison.Ordinal);

        if (commentStart != -1)
        {
            macro = macro[..commentStart];
        }

        var macroEnd = macro.LastIndexOf(')');
        var additionalLinesConsumed = 0;

        while (macroEnd == -1)
        {
            additionalLinesConsumed++;
            var nextLineIndex = lineIndex + additionalLinesConsumed;

            if (nextLineIndex >= lines.Length)
            {
                break;
            }

            var nextLine = lines[nextLineIndex].AsSpan().Trim();
            var nextCommentStart = nextLine.IndexOf("//", StringComparison.Ordinal);

            if (nextCommentStart != -1)
            {
                nextLine = nextLine[..nextCommentStart];
            }

            macro = string.Concat(macro, nextLine);
            macroEnd = macro.LastIndexOf(')');
        }

        if (macroEnd == -1)
        {
            ThrowInvalidDataException($"Invalid line format: '{line}'");
        }

        if (additionalLinesConsumed is not 0)
        {
            lineIndex += additionalLinesConsumed;
        }

        macro = macro[..macroEnd];

        var partsBuilder = ImmutableArray.CreateBuilder<string>(initialCapacity: 32);
        var builder = null as StringBuilder;

        foreach (var partRange in macro.Split(','))
        {
            var part = macro[partRange];
            var trimmedPart = part.Trim();

            if (builder is null)
            {
                if (trimmedPart.StartsWith('"') && !trimmedPart.EndsWith('"'))
                {
                    builder = new StringBuilder();
                    _ = builder.Append(part.TrimStart());
                }
                else
                {
                    partsBuilder.Add(trimmedPart.ToString());
                }
            }
            else if (trimmedPart.EndsWith('"'))
            {
                _ = builder.Append(CultureInfo.InvariantCulture, $",{part.TrimEnd()}");
                partsBuilder.Add(builder.ToString());
                builder = null;
            }
            else
            {
                _ = builder.Append(CultureInfo.InvariantCulture, $",{part}");
            }
        }

        parts = partsBuilder.ToArray();
        return true;
    }

    // Generator failures are build-time diagnostics; retain their input detail outside the trimmed JIT image.
    [DoesNotReturn]
    [StackTraceHidden]
    private static void ThrowInvalidDataException(string message)
        => throw new InvalidDataException(message);

    [DoesNotReturn]
    [StackTraceHidden]
    private static void ThrowInvalidOperationException(string message)
        => throw new InvalidOperationException(message);

    [DoesNotReturn]
    [StackTraceHidden]
    private static void ThrowArgumentOutOfRangeException(string parameterName)
        => throw new ArgumentOutOfRangeException(parameterName);
}
