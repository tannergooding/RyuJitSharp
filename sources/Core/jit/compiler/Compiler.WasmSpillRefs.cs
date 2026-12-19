// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;

namespace RyuJitSharp;

public partial class Compiler
{
    private sealed class WasmSpillSlot
    {
        public int LocalNumber { get; }

        public bool IsByRef { get; }

        public bool InUse { get; set; }

        public WasmSpillSlot(int localNumber, bool isByRef)
        {
            LocalNumber = localNumber;
            IsByRef = isByRef;
        }
    }

    private List<WasmSpillSlot>? _wasmSpillSlots;

    public VARSET_TP? m_wasmGCRefCandidates;

    public VARSET_TP? m_wasmGCRefMultiDefs;

    public PhaseStatus fgWasmSpillRefs()
    {
        assert(Configuration.TARGET_WASM);
        var anyChanges = false;
        var defs = new List<GenTree>();
        var spillSlotsToZeroAtEndOfBlock = new List<int>();

        void RemoveUse(GenTree operand)
        {
            if (!operand.IsValue)
            {
                return;
            }

            if (operand.IsContained)
            {
                _ = operand.VisitOperands(innerOperand =>
                {
                    RemoveUse(innerOperand);
                    return GenTree.VisitResult.Continue;
                });
                return;
            }

            if (operand.Type is not (TYP_REF or TYP_BYREF))
            {
                return;
            }

            for (var i = defs.Count; i > 0; i--)
            {
                if (ReferenceEquals(operand, defs[i - 1]))
                {
                    defs[i - 1] = defs[^1];
                    defs.RemoveAt(defs.Count - 1);
                    break;
                }
            }
        }

        foreach (var block in Blocks)
        {
            // LIR values cannot span blocks, so only references defined in this block can reach a call.
            assert(defs.Count == 0);
            defs.Clear();

            if (_wasmSpillSlots is not null)
            {
                foreach (var slot in _wasmSpillSlots)
                {
                    slot.InUse = false;
                }
            }

            foreach (var tree in block)
            {
                if (tree.Oper.IsCall)
                {
                    _ = tree.VisitOperands(operand =>
                    {
                        RemoveUse(operand);
                        return GenTree.VisitResult.Continue;
                    });

                    if ((defs.Count != 0) && IsPotentialGCSafePoint(tree))
                    {
                        // Keep references not consumed by this call in pinned stack slots so the GC cannot move them.
                        _wasmSpillSlots ??= [];

                        JITDUMP($"Spilling {defs.Count} live ref(s) for call\n");
                        DISPNODE(tree);

                        foreach (var def in defs)
                        {
                            JITDUMP("    ");
                            DISPNODE(def);

                            if (def.OperIs(GT_LCL_VAR))
                            {
                                ref var varDsc = ref lvaGetDesc(def.AsLclVarCommon().LclNum);
                                if (varDsc.lvTracked && !varDsc.IsAddressExposed)
                                {
                                    var multiDefs = m_wasmGCRefMultiDefs;
                                    if (multiDefs is null)
                                    {
                                        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.WasmGCRefCandidatesWereNotComputed);
                                    }

                                    if (!VarSetOps.IsMember(this, multiDefs, varDsc._varIndex))
                                    {
                                        JITDUMP($"    V{def.AsLclVarCommon().LclNum:D2} gets a pinned home instead\n");
                                        var candidates = m_wasmGCRefCandidates;
                                        if (candidates is null)
                                        {
                                            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.WasmGCRefCandidatesWereNotComputed);
                                        }

                                        VarSetOps.RemoveElemD(this, candidates, varDsc._varIndex);
                                        continue;
                                    }
                                }
                            }

                            var spillSlot = -1;
                            foreach (var slot in _wasmSpillSlots)
                            {
                                if (slot.InUse || (slot.IsByRef != (def.Type is TYP_BYREF)))
                                {
                                    continue;
                                }

                                spillSlot = slot.LocalNumber;
                                slot.InUse = true;
                                break;
                            }

                            if (spillSlot == -1)
                            {
                                spillSlot = lvaGrabTemp(false, "WasmSpillRefs spill slot");
                                ref var varDsc = ref lvaGetDesc(spillSlot);
                                varDsc.Type = def.Type;
                                varDsc.lvPinned = true;
                                varDsc.lvMustInit = true;
                                lvaSetVarDoNotEnregister(spillSlot, DoNotEnregisterReason.WasmGCVisibility);

                                var slot = new WasmSpillSlot(spillSlot, def.Type is TYP_BYREF)
                                {
                                    InUse = true,
                                };
                                _wasmSpillSlots.Add(slot);
                            }

                            var spill = gtNewStoreLclVarNode(spillSlot, def);
                            var reload = gtNewLclVarNode(def.Type, spillSlot);
                            noway_assert(block.TryGetUse(def, out var use));
                            block.InsertAfter(def, spill);
                            block.InsertAfter(spill, reload);
                            use.ReplaceWith(reload);

                            if ((def._lirFlags & LIR.Flags.MultiplyUsed) != LIR.Flags.None)
                            {
                                JITDUMP($"Transferring multiply-used flag from [{def.TreeId:D6}] to [{reload.TreeId:D6}] for spill\n");
                                def._lirFlags &= ~LIR.Flags.MultiplyUsed;
                                reload._lirFlags |= LIR.Flags.MultiplyUsed;
                            }

                            spillSlotsToZeroAtEndOfBlock.Add(spillSlot);
                            anyChanges = true;
                        }

                        defs.Clear();
                    }
                }

                if (tree.IsContained)
                {
                    continue;
                }

                if (!tree.Oper.IsCall)
                {
                    _ = tree.VisitOperands(operand =>
                    {
                        RemoveUse(operand);
                        return GenTree.VisitResult.Continue;
                    });
                }

                if (!tree.IsValue || tree.IsUnusedValue || tree.IsInvariant || (tree.Type is not (TYP_REF or TYP_BYREF)))
                {
                    continue;
                }

                if (tree.OperIs(GT_LCL_VAR))
                {
                    var local = tree.AsLclVarCommon();
                    ref var varDsc = ref lvaGetDesc(local.LclNum);
                    var isRefLocalCandidate = false;
                    if (varDsc.lvTracked)
                    {
                        var candidates = m_wasmGCRefCandidates;
                        if (candidates is null)
                        {
                            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.WasmGCRefCandidatesWereNotComputed);
                        }

                        isRefLocalCandidate = VarSetOps.IsMember(this, candidates, varDsc._varIndex);
                    }

                    // Locals outside the GC-safe candidate set have pinned stack homes, including write-through
                    // candidates. Their reads need no additional spill; safe candidates may still need one.
                    if (!varDsc.IsAddressExposed && !isRefLocalCandidate)
                    {
                        continue;
                    }
                }

                defs.Add(tree);
            }

            if (spillSlotsToZeroAtEndOfBlock.Count != 0)
            {
                // Keep dead spill slots from extending object lifetimes beyond this block.
                if (block.Kind is not BBJ_RETURN)
                {
                    foreach (var localNumber in spillSlotsToZeroAtEndOfBlock)
                    {
                        var zero = gtNewZeroConNode(TYP_I_IMPL);
                        var store = gtNewStoreLclVarNode(localNumber, zero);
                        LIR.InsertBeforeTerminator(block, LIR.SeqTree(this, store));
                    }
                }

                spillSlotsToZeroAtEndOfBlock.Clear();
            }
        }

        if (_wasmSpillSlots is not null)
        {
            JITDUMP($"Total allocated spill slot count was {_wasmSpillSlots.Count}\n");
        }

        return anyChanges ? PhaseStatus.MODIFIED_EVERYTHING : PhaseStatus.MODIFIED_NOTHING;
    }
}
