// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, optcse.cpp.

using System;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.var_types;

namespace RyuJitSharp;

public partial class Compiler
{
    internal static int CseMinCost => MIN_CSE_COST;

    internal static bool optConstantCSEEnabled()
    {
        var config = JitConfig.JitConstCSE;

        if (config is CONST_CSE_ENABLE_ALL or CONST_CSE_ENABLE_ALL_NO_SHARING)
        {
            return true;
        }

        var supportsArmRiscVMode =
            Configuration.TARGET_ARM64 || Configuration.TARGET_ARM || Configuration.TARGET_RISCV64;

        return supportsArmRiscVMode &&
               (config is CONST_CSE_ENABLE_ARM_RISCV64 or CONST_CSE_ENABLE_ARM_RISCV64_NO_SHARING);
    }

    private static bool optSharedConstantCSEEnabled()
    {
        var config = JitConfig.JitConstCSE;

        return (config is CONST_CSE_ENABLE_ALL) ||
               ((Configuration.TARGET_ARM64 || Configuration.TARGET_ARM || Configuration.TARGET_RISCV64) &&
                (config is CONST_CSE_ENABLE_ARM_RISCV64));
    }

    private static nuint CseSharedSignBit => (nuint)1 << (IntPtr.Size * 8 - 1);

    private static bool Is_Shared_Const_CSE(nuint key) => (key & CseSharedSignBit) != 0;

    private static nuint Encode_Shared_Const_CSE_Value(nuint key)
        => CseSharedSignBit | (key >> Globals.CSE_CONST_SHARED_LOW_BITS);

    private static nuint Decode_Shared_Const_CSE_Value(nuint key)
    {
        assert(Is_Shared_Const_CSE(key));
        return (key & ~CseSharedSignBit) << Globals.CSE_CONST_SHARED_LOW_BITS;
    }

    private static int getCSEAvailBit(int cseNum) => genCseNum2Bit(cseNum) * 2;

    private static int getCSEAvailCrossCallBit(int cseNum) => getCSEAvailBit(cseNum) + 1;

    private void optValnumCSE_Init()
    {
        if (Configuration.DEBUG)
        {
            optCSEtab = [];
        }
        cseLivenessTraits = null;
        cseMaskTraits = null;
        optCSEhash = new CSEdsc[(int)s_optCSEhashSizeInitial];
        optCSEhashSize = s_optCSEhashSizeInitial;
        optCSEhashMaxCountBeforeResize = optCSEhashSize * s_optCSEhashBucketSize;
        optCSEhashCount = 0;
        optCSECandidateCount = 0;
        optDoCSE = false;
    }

    private static int optCSEKeyToHashIndex(nuint key, nint hashSize)
    {
        var hash = unchecked((uint)key);
        if (Configuration.TARGET_64BIT)
        {
            hash ^= (uint)(key >> 32);
        }

        hash = unchecked(hash * (uint)(hashSize + 1));
        hash >>= 7;
        return (int)(hash % (uint)hashSize);
    }

    private void optCSEstop()
    {
        if (optCSECandidateCount == 0)
        {
            return;
        }

        optCSEtab = new CSEdsc[optCSECandidateCount];
        for (var i = 0; i < optCSEhashSize; i++)
        {
            for (var descriptor = optCSEhash[i]; descriptor is not null; descriptor = descriptor.csdNextInBucket)
            {
                if ((descriptor.csdIndex != 0) && (optCSEtab[descriptor.csdIndex - 1] is null))
                {
                    optCSEtab[descriptor.csdIndex - 1] = descriptor;
                }
            }
        }

        for (var i = 0; i < optCSECandidateCount; i++)
        {
            noway_assert(optCSEtab[i] is not null);
        }
    }

    private CSEdsc optCSEfindDsc(int index)
    {
        noway_assert((index > 0) && (index <= optCSECandidateCount));
        var descriptor = optCSEtab[index - 1];
        noway_assert(descriptor is not null);
        return descriptor;
    }

    private int optValnumCSE_Index(GenTree tree, Statement stmt)
    {
        assert(vnStore is not null);
        assert(compCurBB is not null);
        var enableSharedConstCSE = optSharedConstantCSEEnabled();
        var isSharedConst = false;
        var vnLib = tree._vnPair.Liberal;
        var vnLibNorm = vnStore.VNNormalValue(vnLib);
        nuint key;

        if ((tree.Oper is GT_COMMA) && !varTypeIsStruct(tree.Type))
        {
            var vnOp2Lib = tree.AsOp().Op2._vnPair.Liberal;
            key = (nuint)(vnOp2Lib != vnLib ? vnLib : vnLibNorm);
            assert(vnLibNorm == vnStore.VNNormalValue(vnOp2Lib));
        }
        else if (enableSharedConstCSE && tree.Oper.IsIntegralConst)
        {
            assert(vnStore.IsVNConstant(vnLibNorm));
            if (!tree.AsIntConCommon().ImmedValNeedsReloc(this) &&
                (tree.IsIntegralConst(0) || !varTypeIsGC(tree.Type)))
            {
                key = Encode_Shared_Const_CSE_Value(vnStore.CoercedConstantValue<nuint>(vnLibNorm));
                isSharedConst = true;
            }
            else
            {
                key = (nuint)vnLibNorm;
            }
        }
        else
        {
            key = (nuint)vnLibNorm;
        }

        assert(isSharedConst == Is_Shared_Const_CSE(key));
        var hashIndex = optCSEKeyToHashIndex(key, optCSEhashSize);
        var newCSE = false;
        CSEdsc? descriptor;

        for (descriptor = optCSEhash[hashIndex]; descriptor is not null; descriptor = descriptor.csdNextInBucket)
        {
            if (descriptor.csdHashKey != key)
            {
                continue;
            }

            var first = descriptor.csdTreeList;
            if ((tree.Oper is GT_CNS_INT) && (tree.Type != first.tslTree.Type))
            {
                continue;
            }

            if ((first.tslNext is null) && (compCurBB == first.tslBlock))
            {
                var previous = first.tslTree;
                var previousVN = previous._vnPair.Liberal;
                if (previousVN != vnLib)
                {
                    var previousExceptions = vnStore.VNExceptionSet(previousVN);
                    var currentExceptions = vnStore.VNExceptionSet(vnLib);
                    if ((previousExceptions != currentExceptions) &&
                        vnStore.VNExcIsSubset(currentExceptions, previousExceptions) &&
                        !vnStore.VNExcIsSubset(
                            vnStore.VNExcSetUnion(previousExceptions, optValnumCSE_ImpliedExcSet(previous)),
                            currentExceptions))
                    {
                        JITDUMP($"Skipping CSE candidate for tree [{previous.TreeId:D6}]; " +
                            $"tree [{tree.TreeId:D6}] is a better candidate with more exceptions\n");
                        previous._cseNum = NO_CSE;
                        first.tslStmt = stmt;
                        first.tslTree = tree;
                        tree._cseNum = checked((sbyte)descriptor.csdIndex);
                        return descriptor.csdIndex;
                    }
                }
            }

            if (first.tslNext is null)
            {
                descriptor.csdIsSharedConst = isSharedConst;
            }

            if (!descriptor.csdMixedExcSets &&
                (vnStore.VNExceptionSet(vnLib) != vnStore.VNExceptionSet(first.tslTree._vnPair.Liberal)))
            {
                descriptor.csdMixedExcSets = true;
            }

            var occurrence = new treeStmtLst(tree, stmt, compCurBB);
            descriptor.csdTreeLast.tslNext = occurrence;
            descriptor.csdTreeLast = occurrence;
            optDoCSE = true;
            if (descriptor.csdIndex == 0)
            {
                newCSE = true;
                break;
            }

            tree._cseNum = checked((sbyte)descriptor.csdIndex);
            return descriptor.csdIndex;
        }

        if (!newCSE)
        {
            if (optCSECandidateCount < MAX_CSE_CNT)
            {
                if (optCSEhashCount == optCSEhashMaxCountBeforeResize)
                {
                    var newSize = optCSEhashSize * s_optCSEhashGrowthFactor;
                    var newHash = new CSEdsc[(int)newSize];
                    for (var i = 0; i < optCSEhashSize; i++)
                    {
                        var current = optCSEhash[i];
                        while (current is not null)
                        {
                            var next = current.csdNextInBucket;
                            var newIndex = optCSEKeyToHashIndex(current.csdHashKey, newSize);
                            current.csdNextInBucket = newHash[newIndex];
                            newHash[newIndex] = current;
                            current = next;
                        }
                    }
                    hashIndex = optCSEKeyToHashIndex(key, newSize);
                    optCSEhash = newHash;
                    optCSEhashSize = newSize;
                    optCSEhashMaxCountBeforeResize *= s_optCSEhashGrowthFactor;
                }

                optCSEhashCount++;
                descriptor = new CSEdsc(tree, stmt, compCurBB)
                {
                    csdHashKey = key,
                    csdConstDefVN = ValueNumStore.VNForNull(),
                    defExcSetPromise = ValueNumStore.VNForEmptyExcSet(),
                    defExcSetCurrent = ValueNumStore.VNForNull(),
                    csdNextInBucket = optCSEhash[hashIndex]
                };
                optCSEhash[hashIndex] = descriptor;
            }
            else
            {
                if (Configuration.DEBUG && verbose)
                {
                    JITDUMP(
                        $"CSE budget exhausted: untracked occurrence [{tree.TreeId:D6}] in {FMT_BB(compCurBB.bbNum)}, " +
                        $"key {key:x}, cost {tree.CostEx}, weight {compCurBB.bbWeight:F6}\n");
                }
            }
            return 0;
        }

        if (optCSECandidateCount == MAX_CSE_CNT)
        {
            Metrics.CseDeniedCount++;
            if (Configuration.DEBUG && verbose)
            {
                jitprintf(
                    $"CSE budget exhausted: repeated occurrence [{tree.TreeId:D6}] in {FMT_BB(compCurBB.bbNum)}, " +
                    $"key {key:x}, cost {tree.CostEx}, weight {compCurBB.bbWeight:F6}; no candidate slot:\n");
                gtDispTree(tree);
            }
            return 0;
        }

        var cseIndex = ++optCSECandidateCount;
        assert(descriptor is not null);
        descriptor.csdIndex = cseIndex;
        descriptor.csdTreeList.tslTree._cseNum = checked((sbyte)cseIndex);
        tree._cseNum = checked((sbyte)cseIndex);
        descriptor.ComputeNumLocals(this);

        if (Configuration.DEBUG && verbose)
        {
            jitprintf($"\nCandidate {FMT_CSE(cseIndex)}, key=");

            if (!Is_Shared_Const_CSE(key))
            {
                vnPrint((int)key, 0);
            }
            else
            {
                var value = Decode_Shared_Const_CSE_Value(key);
                var displayValue = unchecked((nuint)dspOffset((nint)value));
                jitprintf($"K_{displayValue:x}");
            }

            jitprintf($" in {FMT_BB(compCurBB.bbNum)}, [cost={tree.CostEx,2}, size={tree.CostSz,2}]: \n");
            gtDispTree(tree);
        }
        return cseIndex;
    }

    private bool optValnumCSE_Locate(CSE_HeuristicCommon heuristic)
    {
        foreach (var block in Blocks)
        {
            compCurBB = block;
            foreach (var stmt in block.Statements)
            {
                if (stmt.IsPhiDefnStmt)
                {
                    continue;
                }

                var isReturn = stmt.RootNode.Oper is GT_RETURN;
                foreach (var tree in stmt.TreeList)
                {
                    if (!heuristic.ConsiderTree(tree, isReturn))
                    {
                        continue;
                    }

                    var cseIndex = optValnumCSE_Index(tree, stmt);
                    if (cseIndex != 0)
                    {
                        noway_assert(tree._cseNum == cseIndex);
                    }
                }
            }
        }

        if (!optDoCSE)
        {
            return false;
        }

        optCSEstop();
        if (Configuration.TARGET_XARCH)
        {
            optValnumCSE_ScreenMemoryUpdates();
        }

        return true;
    }

    private struct CSEMemoryUpdate
    {
        public GenTree Load;
        public GenTree Op;
        public int CseIndex;

        public CSEMemoryUpdate(GenTree load, GenTree op, int cseIndex)
        {
            Load = load;
            Op = op;
            CseIndex = cseIndex;
        }
    }

    private unsafe GenTree? optValnumCSE_GetMemoryUpdateOp(treeStmtLst occurrence)
    {
        var load = occurrence.tslTree;
        if ((load.Oper is not GT_IND) || !varTypeIsIntegral(load.Type))
        {
            return null;
        }

        var op = gtFindLink(occurrence.tslStmt, load).parent;
        var store = (op is not null) ? gtFindLink(occurrence.tslStmt, op).parent : null;
        if ((store is null) || (store.Oper is not GT_STOREIND) || (store.AsIndir().Data != op))
        {
            return null;
        }

        if (op!.HasOverflowCheckEx)
        {
            return null;
        }

        if ((op.Oper is not (GT_NOT or GT_NEG)) &&
            (!op.Oper.IsBinary || !op.Oper.IsRmwMemOp ||
             ((op.AsOp().Op1 != load) && !op.Oper.IsCommutative)))
        {
            return null;
        }

        return GenTree.Compare(store.AsIndir().Addr, load.AsIndir().Addr) ? op : null;
    }

    private void optValnumCSE_ScreenMemoryUpdates()
    {
        assert(optCSEtab is not null);
        var cseTable = optCSEtab!;
        var updates = new ArrayStack<CSEMemoryUpdate>();

        for (var index = 0; index < optCSECandidateCount; index++)
        {
            var descriptor = cseTable[index];
            noway_assert(descriptor is not null);
            for (var occurrence = descriptor.csdTreeList; occurrence is not null;
                 occurrence = occurrence.tslNext)
            {
                var op = optValnumCSE_GetMemoryUpdateOp(occurrence);
                if (op is not null)
                {
                    updates.Push(new CSEMemoryUpdate(occurrence.tslTree, op, occurrence.tslTree._cseNum));
                    occurrence.tslTree._cseNum = NO_CSE;
                }
            }
        }

        var changed = !updates.Empty();
        while (changed)
        {
            changed = false;
            foreach (var update in updates.BottomUpOrder())
            {
                if (IS_CSE_INDEX(update.Load._cseNum) || !IS_CSE_INDEX(update.Op._cseNum))
                {
                    continue;
                }

                var descriptor = optCSEfindDsc(GET_CSE_INDEX(update.Op._cseNum));
                for (var occurrence = descriptor.csdTreeList; occurrence is not null;
                     occurrence = occurrence.tslNext)
                {
                    if ((occurrence.tslTree != update.Op) && IS_CSE_INDEX(occurrence.tslTree._cseNum))
                    {
                        update.Load._cseNum = checked((sbyte)update.CseIndex);
                        changed = true;
                        break;
                    }
                }
            }
        }

        if (Configuration.DEBUG)
        {
            foreach (var update in updates.BottomUpOrder())
            {
                if (!IS_CSE_INDEX(update.Load._cseNum))
                {
                    JITDUMP($"Removed {FMT_CSE(update.CseIndex)} occurrence [{update.Load.TreeId:D6}]: " +
                        "source of an in-place memory update\n");
                }
            }
        }
    }
}
