// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT).
// See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License.

using System.Collections.Generic;

namespace RyuJitSharp;

public sealed partial class WasmRegAlloc
{
    private unsafe bool UseNewRegisterAllocation()
    {
        var useNew = JitConfig.JitWasmEnableNewRegAlloc != 0;
        if (Configuration.DEBUG)
        {
            ConfigMethodRange newRange = default;
            ConfigMethodRange disabledRange = default;
            newRange.EnsureInit(JitConfig.JitWasmNewRegAllocRange);
            disabledRange.EnsureInit(JitConfig.JitWasmDisableNewRegAllocRange);
            assert(!newRange.Error && !disabledRange.Error);

            var hash = _compiler.info.compMethodHash();
            if (!newRange.IsEmpty)
            {
                useNew = newRange.Contains(hash);
            }
            else if (!disabledRange.IsEmpty && disabledRange.Contains(hash))
            {
                useNew = false;
            }
        }

        return useNew;
    }

    private bool IsReuseCandidate(int localNumber)
    {
        return (localNumber != _compiler.lvaWasmSpArg) && _compiler.lvaGetDesc(localNumber).lvIsRegCandidate;
    }

    private void BuildInterference()
    {
        if (!WillEnregisterLocalVars())
        {
            return;
        }

        var candidates = new HashSet<int>();
        for (var index = 0; index < _compiler.lvaTrackedCount; index++)
        {
            if (IsReuseCandidate(_compiler.lvaTrackedIndexToLclNum(index)))
            {
                _ = candidates.Add(index);
            }
        }

        for (var funcIndex = 0; funcIndex < _perFuncletData.Length; funcIndex++)
        {
            ref var func = ref _compiler.compFuncInfos[funcIndex];
            var data = GetFuncletData(funcIndex);
            if (funcIndex == ROOT_FUNC_IDX)
            {
                var parameters = new HashSet<int>();
                foreach (var index in candidates)
                {
                    ref var local = ref _compiler.lvaGetDesc(_compiler.lvaTrackedIndexToLclNum(index));
                    if (local.lvIsParam || local.lvIsParamRegTarget)
                    {
                        _ = parameters.Add(index);
                    }
                }

                var entry = func.GetStartBlock(_compiler);
                foreach (var index in candidates)
                {
                    if (!parameters.Contains(index) && VarSetOps.IsMember(_compiler, entry.bbLiveIn, index))
                    {
                        foreach (var parameter in parameters)
                        {
                            AddInterference(data, index, parameter);
                        }
                    }
                }
            }

            foreach (var block in func.Blocks(_compiler))
            {
                var live = new HashSet<int>();
                foreach (var index in candidates)
                {
                    if (VarSetOps.IsMember(_compiler, block.bbLiveOut, index))
                    {
                        _ = live.Add(index);
                    }
                }

                var end = block.FirstNode?.Prev;
                for (var node = block.LastNode; node != end; node = node!.Prev)
                {
                    assert(node is not null);
                    if (node.Oper is GT_LCL_VAR or GT_STORE_LCL_VAR)
                    {
                        var localNumber = node.AsLclVarCommon().LclNum;
                        if (IsReuseCandidate(localNumber))
                        {
                            var index = _compiler.lvaGetDesc(localNumber)._varIndex;
                            _ = data.NeedingReg.Add(index);
                            if (node.Oper is GT_LCL_VAR)
                            {
                                _ = live.Add(index);
                            }
                            else
                            {
                                _ = live.Remove(index);
                                foreach (var other in live)
                                {
                                    AddInterference(data, index, other);
                                }
                            }
                        }
                    }

                    if ((node._lirFlags & LIR.Flags.HasMultiplyUsedLclVar) != LIR.Flags.None)
                    {
                        foreach (var operand in node.Operands)
                        {
                            AddMultiplyUsedLocals(operand, data.NeedingReg, live);
                        }
                    }
                }
            }
        }

        if (Configuration.DEBUG && _compiler.verbose)
        {
            DumpInterferenceGraph();
        }
    }

    private void DumpInterferenceGraph()
    {
        jitprintf("Interference graph:\n");
        jitprintf("-------------------\n");
        for (var funcIndex = 0; funcIndex < _perFuncletData.Length; funcIndex++)
        {
            jitprintf($"Funclet {funcIndex}:\n");
            if (!WillEnregisterLocalVars())
            {
                jitprintf("  <empty>\n");
                continue;
            }

            var graph = GetFuncletData(funcIndex).Interference;
            var degreeSum = 0;
            foreach (var index in System.Linq.Enumerable.OrderBy(graph.Keys, static index => index))
            {
                var row = graph[index];
                degreeSum += row.Count;
                jitprintf($"  V{_compiler.lvaTrackedIndexToLclNum(index):D2} (deg {row.Count}):");
                foreach (var neighbor in System.Linq.Enumerable.OrderBy(row, static index => index))
                {
                    jitprintf($" V{_compiler.lvaTrackedIndexToLclNum(neighbor):D2}");
                }
                jitprintf("\n");
            }
            jitprintf($"  {degreeSum / 2} edges\n");
        }
    }

    private void AddMultiplyUsedLocals(GenTree operand, HashSet<int> needingReg, HashSet<int> live)
    {
        if (operand.IsContained)
        {
            foreach (var child in operand.Operands)
            {
                AddMultiplyUsedLocals(child, needingReg, live);
            }
        }
        else if ((operand.Oper is GT_LCL_VAR) && ((operand._lirFlags & LIR.Flags.MultiplyUsed) != 0))
        {
            var localNumber = operand.AsLclVarCommon().LclNum;
            if (IsReuseCandidate(localNumber))
            {
                var index = _compiler.lvaGetDesc(localNumber)._varIndex;
                _ = needingReg.Add(index);
                _ = live.Add(index);
            }
        }
    }

    private static void AddInterference(PerFuncletData data, int first, int second)
    {
        if (first == second)
        {
            return;
        }

        if (!data.Interference.TryGetValue(first, out var firstRow))
        {
            data.Interference[first] = firstRow = [];
        }

        if (!data.Interference.TryGetValue(second, out var secondRow))
        {
            data.Interference[second] = secondRow = [];
        }

        _ = firstRow.Add(second);
        _ = secondRow.Add(first);
    }
}
