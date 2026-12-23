// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License.
// See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using static RyuJitSharp.regNumber;

namespace RyuJitSharp;

public sealed partial class WasmRegAlloc
{
    private uint AllocateCoalescedRegisters(in FuncInfoDsc func, PerFuncletData data,
        PhysicalRegBank[] banks, TemporaryRegBank[] temporaries)
    {
        Array.Clear(banks);
        var colors = new List<regNumber>[(int)WasmValueType.Count];
        for (var type = (int)WasmValueType.First; type < colors.Length; type++)
        {
            colors[type] = [];
        }

        uint indexBase = 0;
        var inFunclet = func.funKind != FuncKind.FUNC_ROOT;
        if (!inFunclet)
        {
            for (var index = 0; index < _compiler.info.compArgsCount; index++)
            {
                foreach (var segment in _compiler.lvaGetParameterAbiInfo(index).Segments)
                {
                    if (segment.IsPassedInRegister)
                    {
                        indexBase = uint.Max(indexBase, unchecked(regNumberExtensions.WasmRegToIndex(segment.Register) + 1));
                    }
                }
            }
        }
        else
        {
            indexBase = func.GetEHDesc(_compiler).HasCatchHandler ? 3u : 2u;
        }

        regNumber AllocateRelative(WasmValueType type)
        {
            ref var bank = ref banks[(int)type];
            var index = bank.Index++;
            bank.DeclaredCount++;
            return regNumberExtensions.MakeWasmReg(index, type, relative: true);
        }

        void AssignLocal(int localNumber, regNumber register)
        {
            ref var local = ref _compiler.lvaGetDesc(localNumber);
            if (local.lvIsRegCandidate)
            {
                data.PhysicalRegAssignments[local._varIndex] = register;
            }
        }

        regNumber AssignAbi(regNumber virtualRegister, int? localNumber)
        {
            var physical = REG_NA;
            var reusedAbi = false;
            if (inFunclet)
            {
                if (virtualRegister == data.StackPointerReg)
                {
                    physical = regNumberExtensions.MakeWasmReg(0, WasmValueTypes.NativeInt);
                }
                else if (virtualRegister == data.FramePointerReg)
                {
                    physical = regNumberExtensions.MakeWasmReg(1, WasmValueTypes.NativeInt);
                }
            }
            else if (localNumber is int number)
            {
                ref var local = ref _compiler.lvaGetDesc(number);
                var abiRegister = REG_NA;
                if (local.lvIsRegArg && !local.lvIsStructField)
                {
                    var abi = _compiler.lvaGetParameterAbiInfo(number);
                    assert(abi.HasExactlyOneRegisterSegment);
                    abiRegister = abi.Segments[0].Register;
                }
                else if (local.lvIsParamRegTarget)
                {
                    var mapping = FindParameterRegisterLocalMapping(number, 0);
                    assert(mapping is not null);
                    abiRegister = mapping.Value.RegisterSegment.Register;
                }

                if ((abiRegister != REG_NA) && canReuseAbiReg(virtualRegister, abiRegister))
                {
                    physical = abiRegister;
                    reusedAbi = true;
                }
            }

            if (physical == REG_NA)
            {
                physical = AllocateRelative(regNumberExtensions.WasmRegToType(virtualRegister));
            }

            if (localNumber is int assigned)
            {
                ref var local = ref _compiler.lvaGetDesc(assigned);
                AssignLocal(assigned, physical);
                if (reusedAbi && local.lvIsRegCandidate)
                {
                    colors[(int)regNumberExtensions.WasmRegToType(virtualRegister)].Add(physical);
                }
            }

            return physical;
        }

        var stackVirtual = data.StackPointerReg;
        var frameVirtual = data.FramePointerReg;
        if (stackVirtual != REG_NA)
        {
            data.StackPointerReg = AssignAbi(stackVirtual, _compiler.lvaWasmSpArg);
        }

        if (frameVirtual != REG_NA)
        {
            data.FramePointerReg = frameVirtual == stackVirtual
                ? data.StackPointerReg
                : AssignAbi(frameVirtual, null);
        }

        if (!inFunclet)
        {
            for (var number = 0; number < _compiler.info.compArgsCount; number++)
            {
                ref var local = ref _compiler.lvaGetDesc(number);
                if ((number != _compiler.lvaWasmSpArg) && local.lvIsRegCandidate && local.lvIsRegArg)
                {
                    _ = AssignAbi(local.RegNum, number);
                }
            }

            if (_compiler._paramRegLocalMappings is { } mappings)
            {
                foreach (var mapping in mappings)
                {
                    ref var local = ref _compiler.lvaGetDesc(mapping.LclNum);
                    if (local.lvIsRegCandidate)
                    {
                        assert(mapping.Offset == 0);
                        _ = AssignAbi(local.RegNum, mapping.LclNum);
                    }
                }
            }
        }

        var assignedColors = new Dictionary<int, int>();
        var candidates = data.NeedingReg
            .Where(index => data.PhysicalRegAssignments[index] == REG_STK)
            .OrderByDescending(index => _compiler.lvaGetDesc(_compiler.lvaTrackedIndexToLclNum(index)).lvRefCnt())
            .ThenByDescending(index => index);
        foreach (var index in candidates)
        {
            var localNumber = _compiler.lvaTrackedIndexToLclNum(index);
            JITDUMP($"Processing candidate V{localNumber:D2}\n");
            var type = regNumberExtensions.WasmRegToType(_compiler.lvaGetDesc(localNumber).RegNum);
            var bankColors = colors[(int)type];
            var forbidden = new HashSet<int>();
            if (data.Interference.TryGetValue(index, out var neighbors))
            {
                foreach (var neighbor in neighbors)
                {
                    if (assignedColors.TryGetValue(neighbor, out var color))
                    {
                        var neighborLocal = _compiler.lvaTrackedIndexToLclNum(neighbor);
                        if (regNumberExtensions.WasmRegToType(_compiler.lvaGetDesc(neighborLocal).RegNum) == type)
                        {
                            _ = forbidden.Add(color);
                        }
                    }
                    else if (data.PhysicalRegAssignments[neighbor] != REG_STK)
                    {
                        var register = data.PhysicalRegAssignments[neighbor];
                        if (regNumberExtensions.WasmRegToType(register) == type)
                        {
                            var abiColor = bankColors.IndexOf(register);
                            if (abiColor >= 0)
                            {
                                _ = forbidden.Add(abiColor);
                            }
                        }
                    }
                }
            }

            var selected = 0;
            while ((selected < bankColors.Count) && forbidden.Contains(selected))
            {
                selected++;
            }

            if (selected == bankColors.Count)
            {
                bankColors.Add(AllocateRelative(type));
            }

            assignedColors[index] = selected;
            data.PhysicalRegAssignments[index] = bankColors[selected];
            JITDUMP($"Assigning color {selected}:{type} -> V{localNumber:D2}\n");
        }

        for (var type = WasmValueType.First; type < WasmValueType.Count; type = (WasmValueType)((uint)type + 1))
        {
            ref var temporary = ref temporaries[(int)type];
            if (temporary.Registers is { } registers)
            {
                for (var index = 0; index < temporary.Count; index++)
                {
                    registers[index] = AllocateRelative(type);
                }
            }
        }

        for (var type = WasmValueType.First; type < WasmValueType.Count; type = (WasmValueType)((uint)type + 1))
        {
            ref var bank = ref banks[(int)type];
            bank.IndexBase = indexBase;
            indexBase = unchecked(indexBase + bank.DeclaredCount);
        }

        regNumber Resolve(regNumber register)
        {
            if (!genIsValidReg(register) || !regNumberExtensions.IsRelativeWasmReg(register))
            {
                return register;
            }

            var type = regNumberExtensions.WasmRegToType(register);
            return regNumberExtensions.ResolveWasmRegOffset(register, banks[(int)type].IndexBase);
        }

        for (var index = 0; index < data.PhysicalRegAssignments.Length; index++)
        {
            data.PhysicalRegAssignments[index] = Resolve(data.PhysicalRegAssignments[index]);
        }

        data.StackPointerReg = Resolve(data.StackPointerReg);
        data.FramePointerReg = Resolve(data.FramePointerReg);
        for (var type = (int)WasmValueType.First; type < temporaries.Length; type++)
        {
            if (temporaries[type].Registers is { } registers)
            {
                for (var index = 0; index < temporaries[type].Count; index++)
                {
                    registers[index] = Resolve(registers[index]);
                }
            }
        }

        return indexBase;
    }
}
