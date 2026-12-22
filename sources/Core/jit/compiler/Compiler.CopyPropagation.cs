// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, copyprop.cpp.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace RyuJitSharp;

public partial class Compiler
{
    private static ConditionalWeakTable<LclNumToLiveDefsMap, CopyPropKeyOrder>? s_copyPropKeyOrders;

    private static CopyPropKeyOrder GetCopyPropKeyOrder(LclNumToLiveDefsMap names)
    {
        // Keep construction concrete; LazyStatic.GetOrCreate<T> retains unnecessary CWT metadata in NativeAOT.
        var keyOrders = System.Threading.Volatile.Read(ref s_copyPropKeyOrders);
        if (keyOrders is null)
        {
            keyOrders = [];
            keyOrders = System.Threading.Interlocked.CompareExchange(ref s_copyPropKeyOrders, keyOrders, null) ?? keyOrders;
        }
        return keyOrders.GetValue(names, static _ => new CopyPropKeyOrder());
    }

    private sealed class CopyPropKeyOrder
    {
        // JitHashTable hashes unsigned locals by their number and visits buckets in order,
        // following head-inserted chains (jithashtable.h).
        private static ReadOnlySpan<int> PrimeSizes =>
        [
            9, 23, 59, 131, 239, 433, 761, 1399, 2473, 4327, 7499,
            12973, 22433, 46559, 96581, 200341, 415517, 861719,
            1787021, 3705617, 7684087, 15933877, 33040633, 68513161,
            142069021, 294594427, 733045421,
        ];

        private List<int>?[] _buckets = [];
        private uint _count;
        private uint _max;

        public void Add(int local)
        {
            if (_count == _max)
            {
                Grow();
            }

            var bucket = _buckets[unchecked((uint)local) % (uint)_buckets.Length] ??= [];
            assert(!bucket.Contains(local));
            bucket.Insert(0, local);
            _count++;
        }

        public void Remove(int local)
        {
            var bucket = _buckets[unchecked((uint)local) % (uint)_buckets.Length];
            assert(bucket is not null);
            if (!bucket.Remove(local))
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.CopyPropagationLostALiveDefinition);
            }
            _count--;
        }

        public IEnumerable<int> Keys(LclNumToLiveDefsMap names)
        {
            if (_count != names.Count)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.CopyPropagationRequiresDefinitionsPushedThroughItsStackHelper);
            }

            foreach (var bucket in _buckets)
            {
                if (bucket is not null)
                {
                    foreach (var local in bucket)
                    {
                        yield return local;
                    }
                }
            }
        }

        private void Grow()
        {
            var targetSize = unchecked(((_count * 3) / 2 * 4) / 3);
            targetSize = Math.Max(targetSize, 7u);
            if (targetSize < _count)
            {
                Globals.NOMEM();
            }

            var size = 0;
            foreach (var prime in PrimeSizes)
            {
                if ((uint)prime >= targetSize)
                {
                    size = prime;
                    break;
                }
            }
            if (size == 0)
            {
                Globals.NOMEM();
            }

            var buckets = new List<int>?[size];
            foreach (var bucket in _buckets)
            {
                if (bucket is not null)
                {
                    foreach (var local in bucket)
                    {
                        var next = buckets[unchecked((uint)local) % (uint)size] ??= [];
                        next.Insert(0, local);
                    }
                }
            }
            _buckets = buckets;
            _max = (uint)size * 3 / 4;
        }
    }

    private static ValueNum optCopyPropDefVN(CopyPropSsaDef def)
        => def.GetSsaDef()._vnPair.Conservative;

    private static void optCopyPropIncrementVNCount(Dictionary<ValueNum, int> liveDefVNCounts, ValueNum vn)
    {
        if (vn != ValueNumStore.NoVN)
        {
            _ = liveDefVNCounts.TryGetValue(vn, out var count);
            liveDefVNCounts[vn] = count + 1;
        }
    }

    private static void optCopyPropDecrementVNCount(Dictionary<ValueNum, int> liveDefVNCounts, ValueNum vn)
    {
        if (vn == ValueNumStore.NoVN)
        {
            return;
        }

        if (!liveDefVNCounts.TryGetValue(vn, out var count) || (count <= 0))
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.CopyPropagationLostALiveDefinition);
        }

        liveDefVNCounts[vn] = count - 1;
    }

    public void optBlockCopyPropPopStacks(BasicBlock block, LclNumToLiveDefsMap curSsaName,
        Dictionary<ValueNum, int> liveDefVNCounts)
    {
        var order = GetCopyPropKeyOrder(curSsaName);
        foreach (var statement in block.Statements)
        {
            foreach (var tree in statement.TreeList)
            {
                if (!tree.Oper.IsSsaDef)
                {
                    continue;
                }

                var visitor = new CopyPropPopDefVisitor(curSsaName, this, order, liveDefVNCounts);
                _ = tree.VisitLogicalLocalDefs(this, ref visitor);
            }
        }
    }

    private struct CopyPropPopDefVisitor(LclNumToLiveDefsMap names, Compiler compiler, CopyPropKeyOrder order,
        Dictionary<ValueNum, int> liveDefVNCounts)
        : ILocalDefVisitor
    {
        public readonly GenTree.VisitResult Visit<TDef>(TDef def) where TDef : struct, ILocalDef
        {
            if ((def.GetSsaNum(compiler) != SsaConfig.RESERVED_SSA_NUM) &&
                names.TryGetValue(def.LclNum, out var stack))
            {
                optCopyPropDecrementVNCount(liveDefVNCounts, optCopyPropDefVN(stack.Pop()));
                if (stack.Count == 0)
                {
                    _ = names.Remove(def.LclNum);
                    order.Remove(def.LclNum);
                }
                else
                {
                    optCopyPropIncrementVNCount(liveDefVNCounts, optCopyPropDefVN(stack.Peek()));
                }
            }
            return GenTree.VisitResult.Continue;
        }
    }

    public void optDumpCopyPropStack(LclNumToLiveDefsMap curSsaName)
    {
        if (!Configuration.DEBUG)
        {
            return;
        }

        JITDUMP("{ ");
        foreach (var local in GetCopyPropKeyOrder(curSsaName).Keys(curSsaName))
        {
            var definition = curSsaName[local].Peek();
            var number = definition.SsaNum == SsaConfig.RESERVED_SSA_NUM ? "NA" : $"{definition.SsaNum}";
            JITDUMP($"[{definition.GetDefNode().TreeId:D6}]:V{local:D2}/{number} ");
        }
        JITDUMP("}\n\n");
    }

    public bool optCopyProp(BasicBlock block, Statement statement, GenTreeLclVarCommon tree,
        int lclNum, LclNumToLiveDefsMap curSsaName, Dictionary<ValueNum, int> liveDefVNCounts)
    {
        assert((tree.Flags & GTF_VAR_DEF) == 0);
        assert(tree.LclNum == lclNum);

        ref var varDsc = ref lvaGetDesc(lclNum);
        ref var varSsaDsc = ref varDsc.GetPerSsaData(tree.SsaNum);
        var lclDefVN = varSsaDsc._vnPair.Conservative;
        assert(lclDefVN != ValueNumStore.NoVN);

        if (!liveDefVNCounts.TryGetValue(lclDefVN, out var numLiveDefsWithVN) || (numLiveDefsWithVN == 0))
        {
            return false;
        }

        if (numLiveDefsWithVN == 1 &&
            curSsaName.TryGetValue(lclNum, out var currentDefs) &&
            (optCopyPropDefVN(currentDefs.Peek()) == lclDefVN))
        {
            return false;
        }

        foreach (var newLclNum in GetCopyPropKeyOrder(curSsaName).Keys(curSsaName))
        {
            if (lclNum == newLclNum)
            {
                continue;
            }

            var newLclDef = curSsaName[newLclNum].Peek();
            ref var newLclSsaDef = ref newLclDef.GetSsaDef();
            var newLclDefVN = newLclSsaDef._vnPair.Conservative;
            assert(newLclDefVN != ValueNumStore.NoVN);
            if (newLclDefVN != lclDefVN)
            {
                continue;
            }

            ref var newLclVarDsc = ref lvaGetDesc(newLclNum);
            var enregOld = !varDsc.lvDoNotEnregister &&
                (!varDsc.IsLiveInOutOfHandler || IsEHVarARegCandidate(in varDsc));
            var enregNew = !newLclVarDsc.lvDoNotEnregister &&
                (!newLclVarDsc.IsLiveInOutOfHandler || IsEHVarARegCandidate(in newLclVarDsc));
            if (enregOld != enregNew)
            {
                continue;
            }

            // Do not force an otherwise enregisterable local onto the stack.
            if ((tree.Oper is GT_LCL_FLD) && !newLclVarDsc.lvDoNotEnregister)
            {
                continue;
            }

            if (varDsc.lvOnlyUsedOnSynchronousPath || newLclVarDsc.lvOnlyUsedOnSynchronousPath)
            {
                continue;
            }

            if (optCopyProp_LclVarScore(in varDsc, in newLclVarDsc, true) <= 0)
            {
                continue;
            }

            assert(newLclVarDsc.lvTracked);
            if (!VarSetOps.IsMember(this, compCurLife, newLclVarDsc._varIndex))
            {
                continue;
            }

            var newLclType = newLclVarDsc.Type;
            if (!newLclVarDsc.lvNormalizeOnLoad)
            {
                newLclType = newLclType.ActualType;
            }
            var oldLclType = tree.Oper is GT_LCL_VAR ? tree.Type : varDsc.Type;
            if (newLclType != oldLclType)
            {
                continue;
            }

            if (Configuration.DEBUG && verbose)
            {
                JITDUMP($"VN based copy assertion for [{tree.TreeId:D6}] V{lclNum:D2} ${lclDefVN:x} by " +
                    $"[{newLclDef.GetDefNode().TreeId:D6}] V{newLclNum:D2} ${newLclDefVN:x}.\n");
                DISPNODE(tree);
            }
            var newSsaNum = newLclDef.SsaNum;
            assert(newSsaNum != SsaConfig.RESERVED_SSA_NUM);
            tree.LclNum = newLclNum;
            tree.SsaNum = newSsaNum;
            if (newLclVarDsc.RequiresGlobRefFlag)
            {
                tree.Flags |= GTF_GLOB_REF;
            }

            assert(vnStore is not null);
            if ((tree.Oper is GT_LCL_VAR) && (tree._vnPair != newLclSsaDef._vnPair) &&
                vnStore.IsPhiDef(tree._vnPair.Liberal))
            {
                vnStore.CopyCheckedBoundFlags(tree._vnPair.Conservative, newLclSsaDef._vnPair.Conservative);
                tree._vnPair = newLclSsaDef._vnPair;
                var parent = gtFindLink(statement, tree).parent;
                while ((parent is not null) && (parent.Oper is GT_COMMA))
                {
                    JITDUMP($" Updating COMMA parent VN [{parent.TreeId:D6}]\n");
                    var op1Exceptions = vnStore.VNPExceptionSet(parent.AsOp().Op1._vnPair);
                    parent._vnPair = vnStore.VNPWithExc(parent.AsOp().Op2._vnPair, op1Exceptions);
                    parent = gtFindLink(statement, parent).parent;
                }
            }

            gtUpdateSideEffects(statement, tree);
            newLclSsaDef.AddUse(block);

            if (Configuration.DEBUG && verbose)
            {
                JITDUMP("copy propagated to:\n");
                DISPNODE(tree);
            }
            return true;
        }
        return false;
    }

    public void optCopyPropPushDef(GenTree lclNode, int lclNum,
        int ssaNum, LclNumToLiveDefsMap curSsaName, Dictionary<ValueNum, int> liveDefVNCounts)
    {
        if ((gsShadowVarInfo is not null) && lvaGetDesc(lclNum).lvIsParam &&
            (gsShadowVarInfo[lclNum].ShadowCopy != BAD_VAR_NUM))
        {
            assert(!curSsaName.ContainsKey(lclNum));
            return;
        }

        if (ssaNum == SsaConfig.RESERVED_SSA_NUM)
        {
            return;
        }

        if (!curSsaName.TryGetValue(lclNum, out var stack))
        {
            stack = new CopyPropSsaDefStack();
            curSsaName.Add(lclNum, stack);
            GetCopyPropKeyOrder(curSsaName).Add(lclNum);
        }
        else
        {
            optCopyPropDecrementVNCount(liveDefVNCounts, optCopyPropDefVN(stack.Peek()));
        }

        stack.Push(new CopyPropSsaDef(this, lclNum, ssaNum, lclNode));
        optCopyPropIncrementVNCount(liveDefVNCounts, optCopyPropDefVN(stack.Peek()));
    }

    private struct CopyPropPushDefVisitor(Compiler compiler, LclNumToLiveDefsMap names,
        Dictionary<ValueNum, int> liveDefVNCounts) : ILocalDefVisitor
    {
        public readonly GenTree.VisitResult Visit<TDef>(TDef def) where TDef : struct, ILocalDef
        {
            compiler.optCopyPropPushDef(def.DefNode, def.LclNum, def.GetSsaNum(compiler), names, liveDefVNCounts);
            return GenTree.VisitResult.Continue;
        }
    }

    public bool optBlockCopyProp(BasicBlock block, LclNumToLiveDefsMap curSsaName,
        Dictionary<ValueNum, int> liveDefVNCounts)
    {
        JITDUMP($"Copy Assertion for {FMT_BB(block.bbNum)}\n");
        if (Configuration.DEBUG && verbose)
        {
            JITDUMP("  curSsaName stack: ");
            optDumpCopyPropStack(curSsaName);
        }
        var lifeUpdater = new TreeLifeUpdater(this, forCodeGen: false);
        var madeChanges = false;

        compCurLifeTree = null;
        VarSetOps.Assign(this, ref compCurLife, block.bbLiveIn);
        foreach (var statement in block.Statements)
        {
            foreach (var tree in statement.TreeList)
            {
                lifeUpdater.UpdateLife(tree);
                if (tree.Oper.IsSsaDef)
                {
                    var visitor = new CopyPropPushDefVisitor(this, curSsaName, liveDefVNCounts);
                    _ = tree.VisitLogicalLocalDefs(this, ref visitor);
                }
                else if ((tree.Oper is GT_LCL_VAR or GT_LCL_FLD) && tree.AsLclVarCommon().HasSsaName)
                {
                    var local = tree.AsLclVarCommon();
                    var localNum = local.LclNum;
                    if (lvaGetDesc(localNum).lvIsParam &&
                        !curSsaName.ContainsKey(localNum))
                    {
                        optCopyPropPushDef(local, localNum, local.SsaNum, curSsaName, liveDefVNCounts);
                    }

                    if (block.CatchType is BBCT_FINALLY or BBCT_FAULT)
                    {
                        continue;
                    }
                    madeChanges |= optCopyProp(block, statement, local, localNum, curSsaName, liveDefVNCounts);
                }
            }
        }
        return madeChanges;
    }

    private struct CopyPropDomTreeVisitor(Compiler compiler) : IDomTreeVisitor<CopyPropDomTreeVisitor>
    {
        private readonly Compiler _compiler = compiler;
        private readonly LclNumToLiveDefsMap _curSsaName = [];
        private readonly Dictionary<ValueNum, int> _liveDefVNCounts = [];
        public bool MadeChanges { get; private set; }

        public readonly void Begin()
        {
        }

        public void PreOrderVisit(BasicBlock block)
            => MadeChanges |= _compiler.optBlockCopyProp(block, _curSsaName, _liveDefVNCounts);

        public readonly void PostOrderVisit(BasicBlock block)
            => _compiler.optBlockCopyPropPopStacks(block, _curSsaName, _liveDefVNCounts);

        public readonly void End()
        {
            if (Configuration.DEBUG)
            {
                foreach (var local in GetCopyPropKeyOrder(_curSsaName).Keys(_curSsaName))
                {
                    assert(_compiler.lvaGetDesc(local).lvIsParam);
                    assert(_curSsaName[local].Count == 1);
                }
            }
        }

        public void WalkTree(FlowGraphDominatorTree tree)
            => IDomTreeVisitor<CopyPropDomTreeVisitor>.WalkTree(ref this, _compiler, tree);
    }

    public PhaseStatus optVnCopyProp()
    {
        if (fgSsaPassesCompleted == 0)
        {
            return PhaseStatus.MODIFIED_NOTHING;
        }

        assert(fgFirstBB is not null);
        var foundCopyCandidate = false;
        var vnToDefInfo = new Dictionary<ValueNum, (int LclNum, bool HasMultipleLcls, bool HasCandidate)>();
        for (var local = 0; (local < lvaCount) && !foundCopyCandidate; local++)
        {
            ref var varDsc = ref lvaGetDesc(local);
            if (!varDsc.lvInSsa)
            {
                continue;
            }

            var isParamOrThis = varDsc.lvIsParam || (local == info.compThisArg);
            var hasEntryDef = isParamOrThis || info.compInitMem || varDsc.lvMustInit ||
                (varTypeIsGC(varDsc.Type) && !varDsc.lvHasExplicitInit) ||
                VarSetOps.IsMember(this, fgFirstBB!.bbLiveIn, varDsc._varIndex);

            ref var ssaDefs = ref varDsc.lvPerSsaData;
            for (var index = 0; (index < ssaDefs.Count) && !foundCopyCandidate; index++)
            {
                ref var ssaDef = ref ssaDefs.GetSsaDefByIndex(index);
                var vn = ssaDef._vnPair.Conservative;
                if (vn == ValueNumStore.NoVN)
                {
                    continue;
                }

                var isEntryDef = (index == 0) && hasEntryDef;
                var isCandidate = !isEntryDef || isParamOrThis;
                if (!vnToDefInfo.TryGetValue(vn, out var defInfo))
                {
                    vnToDefInfo.Add(vn, (local, false, isCandidate));
                    continue;
                }

                var hasMultipleLcls = defInfo.HasMultipleLcls || (defInfo.LclNum != local);
                var hasCandidate = defInfo.HasCandidate || isCandidate;
                vnToDefInfo[vn] = (defInfo.LclNum, hasMultipleLcls, hasCandidate);
                foundCopyCandidate = hasMultipleLcls && hasCandidate;
            }
        }

        if (!foundCopyCandidate)
        {
            JITDUMP("No VN is shared by a candidate def and a def of another local, nothing to copy prop\n");
            if (!Configuration.DEBUG)
            {
                return PhaseStatus.MODIFIED_NOTHING;
            }
        }

        VarSetOps.AssignNoCopy(this, ref compCurLife, VarSetOps.MakeEmpty(this));
        var visitor = new CopyPropDomTreeVisitor(this);
        var dominatorTree = _domTree;
        if (dominatorTree is null)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.CopyPropagationRequiresDominators);
        }

        visitor.WalkTree(dominatorTree);

        // Tracked variable count increases after copy propagation; do not retain a shorter array.
        VarSetOps.AssignNoCopy(this, ref compCurLife, VarSetOps.UninitVal());

        assert(foundCopyCandidate || !visitor.MadeChanges);
        return visitor.MadeChanges ? PhaseStatus.MODIFIED_EVERYTHING : PhaseStatus.MODIFIED_NOTHING;
    }
}
