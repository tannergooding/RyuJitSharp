// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, promotiondecomposition.cpp.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT license.

using System;
using System.Collections.Generic;

namespace RyuJitSharp;

public partial class Compiler
{
    internal sealed unsafe partial class PhysicalPromotionReplaceVisitor
    {
        private readonly List<int> _remainderScratch = [];

        private bool OverlappingReplacements(GenTreeLclVarCommon local, out int first, out int end)
        {
            first = end = 0;
            var aggregate = _aggregates.Lookup(local.LclNum);
            if (aggregate is null)
            {
                return false;
            }

            if (local.GetLayout(_compiler) is not ClassLayout layout)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                return false;
            }

            var size = checked((int)layout.Size);
            return aggregate.OverlappingReplacements(local.LclOffs, size, out first, out end);
        }

        private void EliminateCommasInBlockOp(GenTree store, PhysicalPromotionDecompositionStatementList result)
        {
            var changed = false;
            var source = store.Data;
            if (!store.IsReverseOp && store.Oper.IsIndir && (source.Oper is GT_COMMA))
            {
                var address = store.AsIndir().Addr;
                if (((address.Flags & GTF_ALL_EFFECT) != 0) ||
                    (((source.Flags & GTF_ASG) != 0) && !address.IsInvariant) ||
                    _compiler.PhysicalPromotionHasAddressExposedLocals(address))
                {
                    var temp = _compiler.lvaGrabTemp(true, "Block morph store addr");
                    result.AddStatement(_compiler.gtNewTempStore(temp, address));
                    store.AsIndir().Addr = _compiler.gtNewLclvNode(address.Type, temp);
                    _compiler.gtUpdateNodeSideEffects(store);
                    changed = true;
                }
            }

            while (source.Oper is GT_COMMA)
            {
                result.AddStatement(source.AsOp().Op1);
                source = source.AsOp().Op2;
                changed = true;
            }

            if (changed)
            {
                store.DataRef = source;
                _compiler.gtUpdateNodeSideEffects(store);
                _madeChanges = true;
            }
        }

        private void InitFields(GenTreeLclVarCommon destination, PhysicalPromotionAggregateInfo aggregate,
            int first, int end, PhysicalPromotionDecompositionPlan plan)
        {
            for (var index = first; index < end; index++)
            {
                var replacement = aggregate.Replacements[index];
                if (!plan.CanInitPrimitive(replacement.AccessType))
                {
                    JITDUMP($"  Unsupported init of {replacement.AccessType.Name} " +
                        $"{replacement.Description}. Will init as struct and read back.\n");
                    ClearNeedsWriteBack(replacement);
                    SetNeedsReadBack(replacement);
                    plan.MarkNonRemainderUseOfStructLocal();
                    continue;
                }

                if (Configuration.DEBUG && _compiler.verbose)
                {
                    JITDUMP($"  Init V{replacement.LclNum:D2} ({replacement.Description})" +
                        $"{LastUseString(destination, replacement)}\n");
                }

                plan.InitReplacement(replacement, replacement.Offset - destination.LclOffs);
            }
        }

        private string LastUseString(GenTreeLclVarCommon? local, PhysicalPromotionReplacement replacement)
        {
            if (local is null)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ReplacementMustBelongToAStructLocal);
            }

            var deaths = _liveness.GetDeathsForStructLocal(local);
            var aggregate = _aggregates.Lookup(local.LclNum);
            if (aggregate is null)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ReplacementMustBelongToAPromotedAggregate);
            }
            var index = aggregate.Replacements.IndexOf(replacement);
            assert(index >= 0);
            return deaths.IsReplacementDying(index) ? " (last use)" : "";
        }

        private void CopyBetweenFields(GenTree store, PhysicalPromotionAggregateInfo? dstAggregate,
            int dstIndex, int dstEnd, GenTree source, PhysicalPromotionAggregateInfo? srcAggregate,
            int srcIndex, int srcEnd, PhysicalPromotionDecompositionStatementList statements,
            PhysicalPromotionDecompositionPlan plan)
        {
            var dstLocal = store.Oper.IsLocalStore ? store.AsLclVarCommon() : null;
            var srcLocal = source.Oper is GT_LCL_VAR or GT_LCL_FLD ? source.AsLclVarCommon() : null;
            var dstOffset = dstLocal?.LclOffs ?? 0;
            var srcOffset = srcLocal?.LclOffs ?? 0;

            while ((dstIndex < dstEnd) || (srcIndex < srcEnd))
            {
                var dst = dstIndex < dstEnd ? dstAggregate!.Replacements[dstIndex] : null;
                var src = srcIndex < srcEnd ? srcAggregate!.Replacements[srcIndex] : null;
                if ((src is not null) && NeedsReadBack(src))
                {
                    JITDUMP($"  Source replacement V{src.LclNum:D2} ({src.Description}) " +
                        "is stale. Will read it back before copy.\n");
                    statements.AddStatement(_compiler.PhysicalPromotionCreateReadBack(srcLocal!.LclNum, src));
                    ClearNeedsReadBack(src);
                    assert(!NeedsWriteBack(src));
                }

                if ((dst is not null) && (src is not null))
                {
                    if (src.Offset - srcOffset + src.AccessType.Size <= dst.Offset - dstOffset)
                    {
                        var offset = src.Offset - srcOffset;
                        plan.CopyFromReplacement(src, offset);
                        if (Configuration.DEBUG && _compiler.verbose)
                        {
                            JITDUMP($"  dst+{offset:D3} <- V{src.LclNum:D2} ({src.Description})" +
                                $"{LastUseString(srcLocal, src)}\n");
                        }
                        srcIndex++;
                        continue;
                    }

                    if (dst.Offset - dstOffset + dst.AccessType.Size <= src.Offset - srcOffset)
                    {
                        var offset = dst.Offset - dstOffset;
                        plan.CopyToReplacement(dst, offset);
                        if (Configuration.DEBUG && _compiler.verbose)
                        {
                            JITDUMP($"  V{dst.LclNum:D2} ({dst.Description})" +
                                $"{LastUseString(dstLocal, dst)} <- src+{offset:D3}\n");
                        }
                        dstIndex++;
                        continue;
                    }

                    if (((dst.Offset - dstOffset) == (src.Offset - srcOffset)) &&
                        (dst.AccessType == src.AccessType))
                    {
                        plan.CopyBetweenReplacements(dst, src, dst.Offset - dstOffset);
                        if (Configuration.DEBUG && _compiler.verbose)
                        {
                            JITDUMP($"  V{dst.LclNum:D2} ({dst.Description})" +
                                $"{LastUseString(dstLocal, dst)} <- V{src.LclNum:D2} ({src.Description})" +
                                $"{LastUseString(srcLocal, src)}\n");
                        }
                        dstIndex++;
                        srcIndex++;
                        continue;
                    }

                    statements.AddStatement(_compiler.PhysicalPromotionCreateWriteBack(srcLocal!.LclNum, src));
                    if (Configuration.DEBUG && _compiler.verbose)
                    {
                        JITDUMP($"  Partial overlap of V{dst.LclNum:D2} ({dst.Description})" +
                            $"{LastUseString(dstLocal, dst)} <- V{src.LclNum:D2} ({src.Description})" +
                            $"{LastUseString(srcLocal, src)}. Will read source back before copy\n");
                    }
                    srcIndex++;
                    continue;
                }

                if (dst is not null)
                {
                    var offset = dst.Offset - dstOffset;
                    plan.CopyToReplacement(dst, offset);
                    if (Configuration.DEBUG && _compiler.verbose)
                    {
                        JITDUMP($"  V{dst.LclNum:D2} ({dst.Description})" +
                            $"{LastUseString(dstLocal, dst)} <- src+{offset:D3}\n");
                    }
                    dstIndex++;
                }
                else
                {
                    var offset = src!.Offset - srcOffset;
                    plan.CopyFromReplacement(src, offset);
                    if (Configuration.DEBUG && _compiler.verbose)
                    {
                        JITDUMP($"  dst+{offset:D3} <- V{src.LclNum:D2} ({src.Description})" +
                            $"{LastUseString(srcLocal, src)}\n");
                    }
                    srcIndex++;
                }
            }

            if ((dstLocal is not null) && (srcLocal is not null) &&
                (dstLocal.LclNum == srcLocal.LclNum) && (dstOffset > srcOffset))
            {
                if (srcLocal.GetLayout(_compiler) is not ClassLayout sourceLayout)
                {
                    JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                    return;
                }

                if ((dstOffset - srcOffset) < sourceLayout.Size)
                {
                    JITDUMP("  Reversing copy order for overlapping slices of the same local\n");
                    plan.Reverse();
                }
            }
        }

        private void HandleStructStore(ref GenTree use)
        {
            var store = use;
            assert(store.Type is TYP_STRUCT);

            var source = store.Data.EffectiveVal;
            var dstLocal = store.Oper.IsLocalStore ? store.AsLclVarCommon() : null;
            var srcLocal = source.Oper is GT_LCL_VAR or GT_LCL_FLD ? source.AsLclVarCommon() : null;
            var dstFirst = 0;
            var dstEnd = 0;
            var srcFirst = 0;
            var srcEnd = 0;
            var dstInvolves = (dstLocal is not null) &&
                OverlappingReplacements(dstLocal, out dstFirst, out dstEnd);
            var srcInvolves = (srcLocal is not null) &&
                OverlappingReplacements(srcLocal, out srcFirst, out srcEnd);
            if (!dstInvolves && !srcInvolves)
            {
                return;
            }

            JITDUMP($"Processing block operation [{store.TreeId:D6}] that involves replacements\n");
            if ((source.Oper is GT_LCL_VAR or GT_LCL_FLD or GT_BLK) || source.IsCnsInitVal)
            {
                var result = new PhysicalPromotionDecompositionStatementList();
                EliminateCommasInBlockOp(store, result);
                source = store.Data;
                var plan = new PhysicalPromotionDecompositionPlan(_compiler, this, _aggregates,
                    _liveness, store, source, dstInvolves, srcInvolves);
                var dstAggregate = dstInvolves ? _aggregates.Lookup(dstLocal!.LclNum)! : null;
                var srcAggregate = srcInvolves ? _aggregates.Lookup(srcLocal!.LclNum)! : null;
                if (dstInvolves)
                {
                    var start = dstLocal!.LclOffs;
                    var layout = dstLocal.GetLayout(_compiler);
                    if (layout is null)
                    {
                        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                    }
                    var size = (int)layout.Size;
                    var checkedSize = checked(size);
                    var end = start + checkedSize;
                    if (dstAggregate!.Replacements[dstFirst].Offset < start)
                    {
                        var replacement = dstAggregate.Replacements[dstFirst++];
                        JITDUMP("*** Block operation partially overlaps with start replacement " +
                            $"of destination V{replacement.LclNum:D2} ({replacement.Description})\n");
                        if (NeedsWriteBack(replacement))
                        {
                            result.AddStatement(_compiler.PhysicalPromotionCreateWriteBack(dstLocal.LclNum, replacement));
                            ClearNeedsWriteBack(replacement);
                        }

                        SetNeedsReadBack(replacement);
                        plan.MarkNonRemainderUseOfStructLocal();
                    }

                    if ((dstFirst < dstEnd) &&
                        (dstAggregate.Replacements[dstEnd - 1].Offset +
                         dstAggregate.Replacements[dstEnd - 1].AccessType.Size > end))
                    {
                        var replacement = dstAggregate.Replacements[--dstEnd];
                        JITDUMP("*** Block operation partially overlaps with end replacement " +
                            $"of destination V{replacement.LclNum:D2} ({replacement.Description})\n");
                        if (NeedsWriteBack(replacement))
                        {
                            result.AddStatement(_compiler.PhysicalPromotionCreateWriteBack(dstLocal.LclNum, replacement));
                            ClearNeedsWriteBack(replacement);
                        }

                        SetNeedsReadBack(replacement);
                        plan.MarkNonRemainderUseOfStructLocal();
                    }
                }

                if (srcInvolves)
                {
                    var start = srcLocal!.LclOffs;
                    var layout = srcLocal.GetLayout(_compiler);
                    if (layout is null)
                    {
                        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                    }
                    var size = (int)layout.Size;
                    var checkedSize = checked(size);
                    var end = start + checkedSize;
                    if (srcAggregate!.Replacements[srcFirst].Offset < start)
                    {
                        var replacement = srcAggregate.Replacements[srcFirst++];
                        JITDUMP("*** Block operation partially overlaps with start replacement " +
                            $"of source V{replacement.LclNum:D2} ({replacement.Description})\n");
                        if (NeedsWriteBack(replacement))
                        {
                            result.AddStatement(_compiler.PhysicalPromotionCreateWriteBack(srcLocal.LclNum, replacement));
                            ClearNeedsWriteBack(replacement);
                        }
                    }

                    if ((srcFirst < srcEnd) &&
                        (srcAggregate.Replacements[srcEnd - 1].Offset +
                         srcAggregate.Replacements[srcEnd - 1].AccessType.Size > end))
                    {
                        var replacement = srcAggregate.Replacements[--srcEnd];
                        JITDUMP("*** Block operation partially overlaps with end replacement " +
                            $"of source V{replacement.LclNum:D2} ({replacement.Description})\n");
                        if (NeedsWriteBack(replacement))
                        {
                            result.AddStatement(_compiler.PhysicalPromotionCreateWriteBack(srcLocal.LclNum, replacement));
                            ClearNeedsWriteBack(replacement);
                        }
                    }
                }

                if (source.IsInitVal)
                {
                    InitFields(dstLocal!, dstAggregate!, dstFirst, dstEnd, plan);
                }
                else
                {
                    CopyBetweenFields(store, dstAggregate, dstFirst, dstEnd, source,
                        srcAggregate, srcFirst, srcEnd, result, plan);
                }

                plan.Finalize(result);
                use = result.ToCommaTree(_compiler);
                _madeChanges = true;
            }
            else
            {
                if ((dstLocal is not null) &&
                    TryCreateStoreLclVars(ref use, store, dstLocal, dstFirst, dstEnd))
                {
                    return;
                }

                if (store.Data.Oper is GT_LCL_VAR or GT_LCL_FLD)
                {
                    var local = store.Data.AsLclVarCommon();
                    ref var data = ref store.DataRef;
                    var layout = local.GetLayout(_compiler);
                    if (layout is null)
                    {
                        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                    }
                    var size = (int)layout.Size;
                    var checkedSize = checked(size);
                    WriteBackBeforeUse(ref data, local.LclNum, local.LclOffs, checkedSize);
                }

                if (dstLocal is not null)
                {
                    var layout = dstLocal.GetLayout(_compiler);
                    if (layout is null)
                    {
                        JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                    }
                    var size = (int)layout.Size;
                    var checkedSize = checked(size);
                    MarkForReadBack(dstLocal, checkedSize, "cannot decompose store");
                }
            }
        }

        private int GetRemainderScratch(var_types type, List<int> usedScratch)
        {
            foreach (var localNumber in _remainderScratch)
            {
                if ((_compiler.lvaGetDesc(localNumber).Type != type) || usedScratch.Contains(localNumber))
                {
                    continue;
                }

                usedScratch.Add(localNumber);
                return localNumber;
            }

            var local = _compiler.lvaGrabTemp(true, "promoted remainder");
            _compiler.lvaGetDesc(local).Type = type;
            _remainderScratch.Add(local);
            usedScratch.Add(local);
            return local;
        }

        private bool TryCreateStoreLclVars(ref GenTree use, GenTree store, GenTreeLclVarCommon destination,
            int firstReplacement, int endReplacement)
        {
            var source = store.Data.EffectiveVal;
            if (source.IsInitVal)
            {
                return false;
            }

            var layout = destination.GetLayout(_compiler);
            if (layout is null)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
                return false;
            }

            var start = checked((uint)destination.LclOffs);
            var end = checked(start + layout.Size);
            var result = new PhysicalPromotionDecompositionStatementList();
            EliminateCommasInBlockOp(store, result);
            source = store.Data.EffectiveVal;

            var aggregate = _aggregates.Lookup(destination.LclNum);
            if (aggregate is null)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(
                    FatalJitErrorCode.ReplacementMustBelongToAPromotedAggregate);
                return false;
            }

            var remaining = aggregate.Unpromoted.Slice(new SegmentList.Segment(start, end));

            var remainder = new List<(int Local, uint Offset, var_types Type)>();
            var usedScratch = new List<int>();
            var destinations = new List<GenTreeStoreLclVars.Destination>();

            void HandlePartialOverlap(PhysicalPromotionReplacement replacement)
            {
                JITDUMP($"*** Block operation partially overlaps with replacement V{replacement.LclNum:D2} " +
                    $"({replacement.Description}) of destination\n");
                if (NeedsWriteBack(replacement))
                {
                    result.AddStatement(_compiler.PhysicalPromotionCreateWriteBack(destination.LclNum, replacement));
                    ClearNeedsWriteBack(replacement);
                }

                SetNeedsReadBack(replacement);
                var replacementStart = checked((uint)replacement.Offset);
                var replacementEnd = checked(replacementStart + genTypeSize(replacement.AccessType));
                var overlapStart = uint.Max(start, replacementStart);
                var overlapEnd = uint.Min(end, replacementEnd);
                if (overlapStart < overlapEnd)
                {
                    remaining.Add(new SegmentList.Segment(overlapStart, overlapEnd));
                }
            }

            if ((firstReplacement < endReplacement) &&
                (checked((uint)aggregate.Replacements[firstReplacement].Offset) < start))
            {
                HandlePartialOverlap(aggregate.Replacements[firstReplacement]);
                firstReplacement++;
            }

            if ((endReplacement > firstReplacement) &&
                (checked((uint)aggregate.Replacements[endReplacement - 1].Offset) +
                 genTypeSize(aggregate.Replacements[endReplacement - 1].AccessType) > end))
            {
                HandlePartialOverlap(aggregate.Replacements[endReplacement - 1]);
                endReplacement--;
            }

            void AddRemainder(uint offset, var_types type)
            {
                var localNumber = GetRemainderScratch(type, usedScratch);
                remainder.Add((localNumber, offset, type));
                destinations.Add(new GenTreeStoreLclVars.Destination
                {
                    LclNum = localNumber,
                    Offset = offset - start,
                });
            }

            void AddRemainders(uint gapStart, uint gapEnd)
            {
                var offset = gapStart;
                // Covering padding is safe; keep chunks aligned and preserve GC slot types.
                while (remaining.NextOffset(offset, out offset) && (offset < gapEnd))
                {
                    var slot = checked((int)(offset / Configuration.TARGET_POINTER_SIZE));
                    var type = TYP_UBYTE;
                    if (((offset % Configuration.TARGET_POINTER_SIZE) == 0) && layout.IsGCPtr(slot))
                    {
                        type = layout.GetGCPtrType(slot);
                    }
                    else if (!layout.IsGCPtr(slot))
                    {
                        for (var width = Configuration.TARGET_POINTER_SIZE; width > 1; width /= 2)
                        {
                            if (((offset % width) == 0) && (offset + width <= gapEnd))
                            {
                                type = width == 8 ? TYP_LONG : width == 4 ? TYP_INT : TYP_USHORT;
                                break;
                            }
                        }
                    }

                    AddRemainder(offset, type);
                    offset = checked(offset + genTypeSize(type));
                }
            }

            var offset = start;
            for (var index = firstReplacement; index < endReplacement; index++)
            {
                var replacement = aggregate.Replacements[index];
                var replacementOffset = checked((uint)replacement.Offset);
                AddRemainders(offset, replacementOffset);
                destinations.Add(new GenTreeStoreLclVars.Destination
                {
                    LclNum = replacement.LclNum,
                    Offset = replacementOffset - start,
                });
                ClearNeedsReadBack(replacement);
                SetNeedsWriteBack(replacement);
                offset = checked(replacementOffset + genTypeSize(replacement.AccessType));
            }

            AddRemainders(offset, end);
            if (destinations.Count == 0)
            {
                return false;
            }

            var definitions = _compiler.gtNewStoreLclVarsNode(source, [..destinations]);

            GenTree CreateRemainderStore((int Local, uint Offset, var_types Type) item)
            {
                var value = _compiler.gtNewLclVarNode(item.Type.ActualType, item.Local);
                _compiler.lvaSetVarDoNotEnregister(destination.LclNum, DoNotEnregisterReason.LocalField);
                return _compiler.gtNewStoreLclFldNode(item.Type, destination.LclNum,
                    checked((ushort)item.Offset), value);
            }

            if ((source.Oper is GT_CALL) && source.AsCall().CanTailCall)
            {
                assert(store == CurrentStatement.RootNode);
                result.InsertBefore(_compiler, CurrentBlock, CurrentStatement);
                use = definitions;
                var insertAfter = CurrentStatement;
                foreach (var item in remainder)
                {
                    var statement = _compiler.fgNewStmtFromTree(CreateRemainderStore(item));
                    _compiler.fgInsertStmtAfter(CurrentBlock, insertAfter, statement);
                    insertAfter = statement;
                }
            }
            else
            {
                result.AddStatement(definitions);
                foreach (var item in remainder)
                {
                    result.AddStatement(CreateRemainderStore(item));
                }

                use = result.ToCommaTree(_compiler);
            }

            _madeChanges = true;
            return true;
        }
    }
}
