// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.Globals;
using static RyuJitSharp.LsraGlobals;
using static RyuJitSharp.genTreeOps;
using static RyuJitSharp.NamedIntrinsic;
using static RyuJitSharp.regMask;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

internal static unsafe class LinearScanLocalStoreAndReturnTests
{
    [TestCaseSource(nameof(X86CandidateCases))]
    public static void ByteLocalStoreConstrainsSourceAndCandidateDefinition(bool candidate)
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_BYTE, _varIndex = 0,
                    lvTracked = candidate, lvLRACandidate = candidate });
            var source = compiler.gtNewIconNode(TYP_INT, 42);
            ReferenceBuildLocation(allocator) = 2;
            var sourceDef = BuildDef(allocator, source, SRBM_NONE, 0);
            var store = new GenTreeLclVar(TYP_BYTE, 0, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            var byteRegisters = AvailableIntRegs(allocator) & ~RBM_NON_BYTE_REGS.IntRegSet;
            Assert.That(sourceDef.nextRefPosition?.registerAssignment, Is.EqualTo(byteRegisters));
            if (candidate)
            {
                Assert.That(allocator.localVarIntervals![0]?.lastRefPosition?.registerAssignment,
                    Is.EqualTo(byteRegisters));
            }
            else
            {
                Assert.That(allocator.refPositions.FindAll(reference => reference.treeNode == store), Is.Empty);
            }
        });
    }

    [Test]
    public static void StoreLclVarsInterleavesSourceUsesAndDestinationDefinitions()
    {
        Assume.That(Configuration.TARGET_XARCH);

        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_INT, _varIndex = 1, lvTracked = true, lvLRACandidate = true });
            var low = compiler.gtNewIconNode(TYP_INT, 1);
            var high = compiler.gtNewIconNode(TYP_INT, 2);
            var divisor = compiler.gtNewIconNode(TYP_INT, 3);
            var source = new GenTreeHWIntrinsic(TYP_STRUCT, NI_X86Base_DivRem, TYP_INT, 0,
                low, high, divisor);
            ReferenceBuildLocation(allocator) = 2;
            var firstDefinition = BuildDef(allocator, source, SRBM_NONE, 0);
            var secondDefinition = BuildDef(allocator, source, SRBM_NONE, 1);
            var store = compiler.gtNewStoreLclVarsNode(source, 2);
            store.GetDestination(0).LclNum = 0;
            store.GetDestination(1).LclNum = 1;
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLclVars(allocator, store), Is.EqualTo(2));

            var firstUse = firstDefinition.nextRefPosition;
            var secondUse = secondDefinition.nextRefPosition;
            Assert.That(firstUse?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(secondUse?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(firstUse?.nodeLocation, Is.EqualTo(4));
            Assert.That(secondUse?.nodeLocation, Is.EqualTo(6));
            Assert.That(firstUse?.getInterval(), Is.SameAs(firstDefinition.getInterval()));
            Assert.That(secondUse?.getInterval(), Is.SameAs(secondDefinition.getInterval()));
            Assert.That(allocator.localVarIntervals![0]?.lastRefPosition?.nodeLocation, Is.EqualTo(5));
            Assert.That(allocator.localVarIntervals[1]?.lastRefPosition?.nodeLocation, Is.EqualTo(7));
            Assert.That(LiveVariables(allocator)[0] & 3, Is.EqualTo((nint)3));
        });
    }

    [Test]
    public static void ContainedLongLocalStoreConsumesBothHalves()
    {
        Assume.That(Configuration.TARGET_X86);

        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator, new LclVarDsc { Type = TYP_LONG });
            var low = compiler.gtNewIconNode(TYP_INT, 17);
            var high = compiler.gtNewIconNode(TYP_INT, 23);
            ReferenceBuildLocation(allocator) = 2;
            var lowDef = BuildDef(allocator, low, SRBM_NONE, 0);
            var highDef = BuildDef(allocator, high, SRBM_NONE, 0);
            var source = new GenTreeOp(GT_LONG, TYP_LONG, low, high) { IsContained = true };
            var store = new GenTreeLclVar(TYP_LONG, 0, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(2));
            Assert.That(lowDef.nextRefPosition?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(highDef.nextRefPosition?.refType, Is.EqualTo(RefType.RefTypeUse));
        });
    }

    [Test]
    public static void MultiRegisterLocalStoreRestrictsItsByteField()
    {
        Assume.That(Configuration.TARGET_X86);

        WithAllocator((compiler, allocator) => {
            compiler.lvaEnregMultiRegVars = true;
            var layout = new ClassLayout(8);
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_STRUCT, Layout = layout, lvPromoted = true,
                    lvFieldLclStart = 1, lvFieldCnt = 2 },
                new LclVarDsc { Type = TYP_BYTE, _varIndex = 0, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_INT, _varIndex = 1, lvTracked = true, lvLRACandidate = true });
            var source = CreateIntDivRem(compiler);
            ReferenceBuildLocation(allocator) = 2;
            var firstSourceDefinition = BuildDef(allocator, source, SRBM_NONE, 0);
            var secondSourceDefinition = BuildDef(allocator, source, SRBM_NONE, 1);
            var store = new GenTreeLclVar(TYP_STRUCT, 0, source);
            store.SetMultiRegStore();
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(2));
            var byteRegisters = AvailableIntRegs(allocator) & ~RBM_NON_BYTE_REGS.IntRegSet;
            Assert.That(firstSourceDefinition.nextRefPosition?.registerAssignment, Is.EqualTo(byteRegisters));
            Assert.That(allocator.localVarIntervals![0]?.lastRefPosition?.registerAssignment,
                Is.EqualTo(byteRegisters));
            Assert.That(secondSourceDefinition.nextRefPosition?.registerAssignment,
                Is.EqualTo(AvailableIntRegs(allocator)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void CandidateLocalStoreTracksLivenessAndSourcePreference(bool lastUse)
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true });
            var source = compiler.gtNewIconNode(TYP_INT, 42);
            ReferenceBuildLocation(allocator) = 2;
            var sourceDefinition = BuildDef(allocator, source, SRBM_NONE, 0);
            var store = new GenTreeLclVar(TYP_INT, 0, source);
            if (lastUse)
            {
                store.Flags |= GTF_VAR_DEATH;
            }

            ReferenceBuildLocation(allocator) = 4;
            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            var sourceUse = sourceDefinition.nextRefPosition;
            var destinationInterval = allocator.localVarIntervals![0]
                ?? throw new AssertionException("The destination local has no interval.");
            Assert.That(sourceUse?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(sourceDefinition.getInterval().relatedInterval, Is.SameAs(destinationInterval));
            Assert.That(destinationInterval.lastRefPosition?.refType, Is.EqualTo(RefType.RefTypeDef));
            Assert.That(destinationInterval.lastRefPosition?.nodeLocation, Is.EqualTo(5));
            Assert.That(destinationInterval.lastRefPosition?.registerAssignment, Is.EqualTo(AvailableIntRegs(allocator)));
            Assert.That(LiveVariables(allocator)[0] & 1, Is.EqualTo(lastUse ? (nint)0 : (nint)1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void LocalCopyPrefersItsDestinationOnlyAfterTheSourcesLastUse(bool lastUse)
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_INT, _varIndex = 1, lvTracked = true, lvLRACandidate = true });
            LiveVariables(allocator) = [2];
            var source = compiler.gtNewLclvNode(TYP_INT, 1);
            if (lastUse)
            {
                source.Flags |= GTF_VAR_DEATH;
            }

            var store = new GenTreeLclVar(TYP_INT, 0, source);
            ReferenceBuildLocation(allocator) = 4;
            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));

            var destination = allocator.localVarIntervals![0]
                ?? throw new AssertionException("The destination local has no interval.");
            var sourceInterval = allocator.localVarIntervals[1]
                ?? throw new AssertionException("The source local has no interval.");
            Assert.That(sourceInterval.relatedInterval, Is.EqualTo(lastUse ? destination : null));
            Assert.That(sourceInterval.lastRefPosition?.treeNode, Is.SameAs(source));
            Assert.That(LiveVariables(allocator)[0] & 2, Is.EqualTo(lastUse ? (nint)0 : (nint)2));
        });
    }

    [TestCaseSource(nameof(PartialSimdCalleeSaveCases))]
    public static void WriteThroughVectorStoreDefinesAnOptionalRegisterAndClearsPartialSpill()
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_SIMD32, _varIndex = 0, lvTracked = true, lvLRACandidate = true });
            var destination = allocator.localVarIntervals![0]
                ?? throw new AssertionException("The vector local has no interval.");
            destination.isWriteThru = true;
            destination.isPartiallySpilled = true;
            var source = new GenTreeVecCon(TYP_SIMD32);
            source.SimdVal.u32[0] = 1;
            ReferenceBuildLocation(allocator) = 2;
            _ = BuildDef(allocator, source, SRBM_NONE, 0);
            var store = new GenTreeLclVar(TYP_SIMD32, 0, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            Assert.That(destination.lastRefPosition?.regOptional, Is.True);
            Assert.That(destination.isPartiallySpilled, Is.False);
        });
    }

    [Test]
    public static void NonCandidateContainedConstantDoesNotDefineARegister()
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator, new LclVarDsc { Type = TYP_INT });
            var source = compiler.gtNewIconNode(TYP_INT, 7);
            source.IsContained = true;
            var store = new GenTreeLclVar(TYP_INT, 0, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.Zero);
            Assert.That(allocator.refPositions, Is.Empty);
        });
    }

    [Test]
    public static void NonCandidateLocalFieldStoreUsesItsSourceWithoutDefiningTheParent()
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_STRUCT, Layout = new ClassLayout(8) });
            var source = compiler.gtNewIconNode(TYP_INT, 17);
            ReferenceBuildLocation(allocator) = 2;
            var definition = BuildDef(allocator, source, SRBM_NONE, 0);
            var store = new GenTreeLclFld(TYP_INT, 0, 4, source, null);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            Assert.That(definition.nextRefPosition?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(allocator.refPositions.FindAll(reference => reference.treeNode == store), Is.Empty);
        });
    }

    [Test]
    public static void ContainedBitcastUsesItsSourceAndPreferencesCandidateDestination()
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_FLOAT, _varIndex = 0, lvTracked = true, lvLRACandidate = true });
            var source = compiler.gtNewIconNode(TYP_INT, 17);
            ReferenceBuildLocation(allocator) = 2;
            var sourceDef = BuildDef(allocator, source, SRBM_NONE, 0);
            var bitcast = new GenTreeUnOp(GT_BITCAST, TYP_FLOAT, source) { IsContained = true };
            var store = new GenTreeLclVar(TYP_FLOAT, 0, bitcast);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            var sourceCandidates = Configuration.TARGET_XARCH
                ? AvailableIntRegs(allocator) & SRBM_LOWINT
                : AvailableIntRegs(allocator);
            Assert.That(sourceDef.nextRefPosition?.registerAssignment, Is.EqualTo(sourceCandidates));
            Assert.That(sourceDef.getInterval().relatedInterval, Is.SameAs(allocator.localVarIntervals![0]));
        });
    }

    [Test]
    public static void ContainedFloatingBitcastRestrictsIntegerDestinationToLowGprs()
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true });
            var source = compiler.gtNewDconNode(TYP_DOUBLE, 2.5);
            ReferenceBuildLocation(allocator) = 2;
            var sourceDef = BuildDef(allocator, source, SRBM_NONE, 0);
            var bitcast = new GenTreeUnOp(GT_BITCAST, TYP_INT, source) { IsContained = true };
            var store = new GenTreeLclVar(TYP_INT, 0, bitcast);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            Assert.That(sourceDef.nextRefPosition?.registerAssignment, Is.EqualTo(AvailableFloatRegs(allocator)));
            var destination = allocator.localVarIntervals![0]?.lastRefPosition;
            var destinationCandidates = Configuration.TARGET_XARCH
                ? AvailableIntRegs(allocator) & SRBM_LOWINT
                : AvailableIntRegs(allocator);
            Assert.That(destination?.registerAssignment, Is.EqualTo(destinationCandidates));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void Simd12StoreUsesAFloatTemporaryUnlessItsSourceIsVectorZero(bool zero)
    {
        WithAllocator((compiler, allocator) => {
            SetLocals(compiler, allocator, new LclVarDsc { Type = TYP_SIMD12 });
            var source = new GenTreeVecCon(TYP_SIMD16);
            if (!zero)
            {
                source.SimdVal.u32[0] = 1;
            }

            ReferenceBuildLocation(allocator) = 2;
            _ = BuildDef(allocator, source, SRBM_NONE, 0);
            var store = new GenTreeLclVar(TYP_SIMD12, 0, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            var temporary = allocator.refPositions.FindAll(reference =>
                reference.treeNode == store && (reference.refType is RefType.RefTypeDef) &&
                reference.getInterval().isInternal);
            Assert.That(temporary, Has.Count.EqualTo(zero ? 0 : 1));
            if (!zero)
            {
                Assert.That(temporary[0].registerAssignment, Is.EqualTo(AvailableFloatRegs(allocator)));
                Assert.That(temporary[0].nextRefPosition?.refType, Is.EqualTo(RefType.RefTypeUse));
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void MultiRegisterStoreInterleavesSourceAndDestinationReferences(bool containedSource)
    {
        WithAllocator((compiler, allocator) => {
            compiler.lvaEnregMultiRegVars = true;
            var layout = new ClassLayout(16);
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_STRUCT, Layout = layout, lvPromoted = true,
                    lvFieldLclStart = 1, lvFieldCnt = 2 },
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_INT, _varIndex = 1, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_STRUCT, Layout = layout });

            var source = containedSource
                ? (GenTree)new GenTreeLclVar(TYP_STRUCT, 3) { IsContained = true }
                : CreateIntDivRem(compiler);
            RefPosition? firstSourceDefinition = null;
            RefPosition? secondSourceDefinition = null;
            if (!containedSource)
            {
                ReferenceBuildLocation(allocator) = 2;
                firstSourceDefinition = BuildDef(allocator, source, SRBM_NONE, 0);
                secondSourceDefinition = BuildDef(allocator, source, SRBM_NONE, 1);
            }

            var store = new GenTreeLclVar(TYP_STRUCT, 0, source);
            store.SetMultiRegStore();
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(containedSource ? 0 : 2));
            var firstDef = allocator.localVarIntervals![0]!.lastRefPosition
                ?? throw new AssertionException("The first field has no definition.");
            var secondDef = allocator.localVarIntervals[1]!.lastRefPosition
                ?? throw new AssertionException("The second field has no definition.");
            Assert.That(firstDef.nodeLocation, Is.EqualTo(5));
            Assert.That(secondDef.nodeLocation, Is.EqualTo(containedSource ? 5 : 7));
            Assert.That(LiveVariables(allocator)[0] & 3, Is.EqualTo((nint)3));
            if (!containedSource)
            {
                var firstUse = firstSourceDefinition?.nextRefPosition;
                var secondUse = secondSourceDefinition?.nextRefPosition;
                Assert.That(firstUse?.nodeLocation, Is.EqualTo(4));
                Assert.That(secondUse?.nodeLocation, Is.EqualTo(6));
                Assert.That(firstUse?.registerAssignment, Is.EqualTo(AvailableIntRegs(allocator)));
                Assert.That(secondUse?.registerAssignment, Is.EqualTo(AvailableIntRegs(allocator)));
                Assert.That(firstUse?.getInterval().relatedInterval, Is.SameAs(allocator.localVarIntervals[0]));
                Assert.That(secondUse?.getInterval().relatedInterval, Is.SameAs(allocator.localVarIntervals[1]));
            }
        });
    }

    [Test]
    public static void EnregisterableSourceOfMultiRegisterStoreIsDelayFreedOnlyOnce()
    {
        WithAllocator((compiler, allocator) => {
            compiler.lvaEnregMultiRegVars = true;
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_STRUCT, Layout = new ClassLayout(16),
                    lvPromoted = true, lvFieldLclStart = 1, lvFieldCnt = 2 },
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_LONG, _varIndex = 1, lvTracked = true, lvLRACandidate = true });
            var source = new GenTreeVecCon(TYP_SIMD16);
            source.SimdVal.u32[0] = 1;
            ReferenceBuildLocation(allocator) = 2;
            var sourceDefinition = BuildDef(allocator, source, SRBM_NONE, 0);
            var store = new GenTreeLclVar(TYP_STRUCT, 0, source);
            store.SetMultiRegStore();
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(1));
            Assert.That(sourceDefinition.nextRefPosition?.delayRegFree, Is.True);
            Assert.That(allocator.localVarIntervals![0]!.lastRefPosition?.nodeLocation, Is.EqualTo(5));
            Assert.That(allocator.localVarIntervals[1]!.lastRefPosition?.nodeLocation, Is.EqualTo(5));
        });
    }

    private static IEnumerable<TestCaseData> PrimitiveReturnCases()
    {
        yield return new TestCaseData(TYP_INT, TargetRuntimeMetadata.IntegerReturnMask);
        if (!Configuration.TARGET_WASM)
        {
            yield return new TestCaseData(TYP_LONG, TargetRuntimeMetadata.LongReturnMask);
            yield return new TestCaseData(TYP_FLOAT, TargetRuntimeMetadata.FloatingReturnMask);
            yield return new TestCaseData(TYP_DOUBLE, TargetRuntimeMetadata.DoubleReturnMask);
        }
    }

    [TestCaseSource(nameof(PrimitiveReturnCases))]
    public static void PrimitiveReturnsUseTheirAbiRegisters(var_types type, regMask register)
    {
        WithAllocator((compiler, allocator) => {
            InitializeReturnDescriptor(compiler, type);
            GenTree source = varTypeIsFloating(type)
                ? compiler.gtNewDconNode(type, 3.5)
                : compiler.gtNewIconNode(type, 17);
            ReferenceBuildLocation(allocator) = 2;
            var definition = BuildDef(allocator, source, SRBM_NONE, 0);
            var ret = new GenTreeUnOp(GT_RETURN, type, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildReturn(allocator, ret), Is.EqualTo(1));
            Assert.That(definition.nextRefPosition?.registerAssignment, Is.EqualTo(register));
            Assert.That(allocator.refPositions.FindAll(reference => reference.refType is RefType.RefTypeKill), Is.Empty);
        });
    }

    [Test]
    public static void ContainedLongReturnConsumesBothAbiRegisters()
    {
        Assume.That(Configuration.TARGET_X86);

        WithAllocator((compiler, allocator) => {
            InitializeReturnDescriptor(compiler, TYP_LONG);
            var low = compiler.gtNewIconNode(TYP_INT, 17);
            var high = compiler.gtNewIconNode(TYP_INT, 23);
            ReferenceBuildLocation(allocator) = 2;
            var lowDef = BuildDef(allocator, low, SRBM_NONE, 0);
            var highDef = BuildDef(allocator, high, SRBM_NONE, 0);
            var pair = new GenTreeOp(GT_LONG, TYP_LONG, low, high) { IsContained = true };
            var ret = new GenTreeUnOp(GT_RETURN, TYP_LONG, pair);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildReturn(allocator, ret), Is.EqualTo(2));
            Assert.That(lowDef.nextRefPosition?.registerAssignment, Is.EqualTo(SRBM_EAX));
            Assert.That(highDef.nextRefPosition?.registerAssignment, Is.EqualTo(SRBM_EDX));
        });
    }

    [Test]
    public static void SwiftErrorReturnUsesItsSecondOperandAsTheReturnValue()
    {
        WithAllocator((compiler, allocator) => {
            InitializeReturnDescriptor(compiler, TYP_INT);
            compiler.info.compCallConv = CorInfoCallConvExtension.Swift;
            var error = compiler.gtNewIconNode(TYP_INT, 7);
            var value = compiler.gtNewIconNode(TYP_INT, 17);
            ReferenceBuildLocation(allocator) = 2;
            var definition = BuildDef(allocator, value, SRBM_NONE, 0);
            var ret = new GenTreeOp(GT_SWIFT_ERROR_RET, TYP_INT, error, value);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildReturn(allocator, ret), Is.EqualTo(1));
            Assert.That(definition.nextRefPosition?.registerAssignment, Is.EqualTo(SRBM_INTRET));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void ContainedAndVoidReturnsReserveOnlyTheirAbiKillRegisters(bool isVoid)
    {
        WithAllocator((compiler, allocator) => {
            InitializeReturnDescriptor(compiler, isVoid ? TYP_VOID : TYP_INT);
            var source = compiler.gtNewIconNode(TYP_INT, 17);
            source.IsContained = true;
            var ret = new GenTreeUnOp(GT_RETURN, isVoid ? TYP_VOID : TYP_INT, isVoid ? null : source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildReturn(allocator, ret), Is.Zero);
            var kills = allocator.refPositions.FindAll(reference => reference.refType is RefType.RefTypeKill);
            Assert.That(kills, Has.Count.EqualTo(isVoid ? 0 : 1));
            if (!isVoid)
            {
                Assert.That(kills[0].getKilledRegisters(), Is.EqualTo(new regMaskTP(SRBM_INTRET)));
                Assert.That(kills[0].nodeLocation, Is.EqualTo(5));
            }
        });
    }

    [Test]
    public static void SingleRegisterStructLocalReturnUsesTheIntegerAbiRegister()
    {
        WithAllocator((compiler, allocator) => {
            InitializeReturnDescriptor(compiler, TYP_LONG);
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_STRUCT, Layout = new ClassLayout(8) });
            var source = new GenTreeLclVar(TYP_STRUCT, 0);
            ReferenceBuildLocation(allocator) = 2;
            var definition = BuildDef(allocator, source, SRBM_NONE, 0);
            // Single-register struct returns are normalized to the register type before LSRA.
            var ret = new GenTreeUnOp(GT_RETURN, TYP_LONG, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildReturn(allocator, ret), Is.EqualTo(1));
            Assert.That(definition.nextRefPosition?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(definition.nextRefPosition?.registerAssignment, Is.EqualTo(SRBM_INTRET));
        });
    }

    [Test]
    public static void NonCandidateStoreOfMultiRegisterValueUsesAllSourceRegisters()
    {
        WithAllocator((compiler, allocator) => {
            compiler.lvaEnregMultiRegVars = true;
            SetLocals(compiler, allocator,
                new LclVarDsc { Type = TYP_STRUCT, Layout = new ClassLayout(16),
                    lvPromoted = true, lvFieldLclStart = 1, lvFieldCnt = 2 },
                new LclVarDsc { Type = TYP_INT, _varIndex = 0, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_LONG, _varIndex = 1, lvTracked = true, lvLRACandidate = true },
                new LclVarDsc { Type = TYP_STRUCT, Layout = new ClassLayout(16) });
            var source = CreateIntDivRem(compiler);
            ReferenceBuildLocation(allocator) = 2;
            var firstSourceDefinition = BuildDef(allocator, source, SRBM_NONE, 0);
            var secondSourceDefinition = BuildDef(allocator, source, SRBM_NONE, 1);
            var store = new GenTreeLclVar(TYP_STRUCT, 3, source);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildStoreLoc(allocator, store), Is.EqualTo(2));
            var firstUse = firstSourceDefinition.nextRefPosition;
            var secondUse = secondSourceDefinition.nextRefPosition;
            Assert.That(firstUse?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(secondUse?.refType, Is.EqualTo(RefType.RefTypeUse));
            Assert.That(firstUse?.nodeLocation, Is.EqualTo(4));
            Assert.That(secondUse?.nodeLocation, Is.EqualTo(4));
        });
    }

    [Test]
    public static void ContainedFieldListReturnUsesItsAbiRegister()
    {
        WithAllocator((compiler, allocator) => {
            InitializeReturnDescriptor(compiler, TYP_LONG);
            var first = compiler.gtNewIconNode(TYP_INT, 17);
            ReferenceBuildLocation(allocator) = 2;
            var firstDefinition = BuildDef(allocator, first, SRBM_NONE, 0);
            var fields = new GenTreeFieldList();
            fields.AddFieldLIR(compiler, first, 0, TYP_INT);
            fields.IsContained = true;
            var ret = new GenTreeUnOp(GT_RETURN, TYP_STRUCT, fields);
            ReferenceBuildLocation(allocator) = 4;

            Assert.That(BuildReturn(allocator, ret), Is.EqualTo(1));
            Assert.That(firstDefinition.nextRefPosition?.registerAssignment, Is.EqualTo(SRBM_INTRET));
            Assert.That(allocator.refPositions.FindAll(reference => reference.refType is RefType.RefTypeKill), Is.Empty);
        });
    }

    private static GenTreeHWIntrinsic CreateIntDivRem(Compiler compiler)
    {
        var low = compiler.gtNewIconNode(TYP_INT, 1);
        var high = compiler.gtNewIconNode(TYP_INT, 2);
        var divisor = compiler.gtNewIconNode(TYP_INT, 3);
        return new GenTreeHWIntrinsic(TYP_STRUCT, NI_X86Base_DivRem, TYP_INT, 0,
            low, high, divisor);
    }

    private static void SetLocals(Compiler compiler, LinearScan allocator, params LclVarDsc[] locals)
    {
        compiler.lvaTable = locals;
        compiler.lvaCount = locals.Length;
        var trackedCount = 0;
        foreach (var local in locals)
        {
            if (local.lvTracked)
            {
                trackedCount++;
            }
        }

        compiler.lvaTrackedCount = trackedCount;
        compiler.lvaTrackedCountInSizeTUnits = 1;
        allocator.localVarIntervals = new Interval?[trackedCount];
        LiveVariables(allocator) = [0];
        for (var index = 0; index < locals.Length; index++)
        {
            if (!locals[index].lvTracked)
            {
                continue;
            }

            var registerType = locals[index].GetRegisterType();
            if (varTypeUsesFloatReg(registerType))
            {
                compiler.compFloatingPointUsed = true;
            }

            var candidates = varTypeUsesFloatReg(registerType)
                ? CompilerAllFloatRegs(compiler)
                : CompilerAllIntRegs(compiler);
            var interval = new Interval(registerType, candidates);
            interval.setLocalNumber(compiler, checked((uint)index), allocator);
        }
    }

    private static void InitializeReturnDescriptor(Compiler compiler, var_types type)
    {
        var descriptor = new ReturnTypeDesc();
        descriptor.InitializeReturnType(compiler, type, null, CorInfoCallConvExtension.Managed);
        compiler.compRetTypeDesc = descriptor;
        compiler.info.compCallConv = CorInfoCallConvExtension.Managed;
    }

    private static IEnumerable<TestCaseData> X86CandidateCases()
    {
        if (Configuration.TARGET_X86)
        {
            yield return new TestCaseData(false);
            yield return new TestCaseData(true);
        }
    }

    private static IEnumerable<TestCaseData> PartialSimdCalleeSaveCases()
    {
        if (Configuration.FEATURE_PARTIAL_SIMD_CALLEE_SAVE)
        {
            yield return new TestCaseData();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "buildStoreLoc")]
    private static extern int BuildStoreLoc(LinearScan allocator, GenTreeLclVarCommon store);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "buildStoreLclVars")]
    private static extern int BuildStoreLclVars(LinearScan allocator, GenTreeStoreLclVars store);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "buildReturn")]
    private static extern int BuildReturn(LinearScan allocator, GenTree tree);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "buildDef")]
    private static extern RefPosition BuildDef(LinearScan allocator, GenTree tree, regMask candidates, int multiRegIndex);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "buildPhysRegRecords")]
    private static extern void BuildPhysRegRecords(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_referenceBuildLocation")]
    private static extern ref uint ReferenceBuildLocation(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_currentLiveVariables")]
    private static extern ref nint[] LiveVariables(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_availableIntRegs")]
    private static extern ref regMask AvailableIntRegs(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_availableFloatRegs")]
    private static extern ref regMask AvailableFloatRegs(LinearScan allocator);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "srbmAllInt")]
    private static extern ref regMask CompilerAllIntRegs(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "srbmAllFloat")]
    private static extern ref regMask CompilerAllFloatRegs(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "srbmAllMask")]
    private static extern ref regMask CompilerAllMaskRegs(Compiler compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "srbmFltCalleeTrash")]
    private static extern ref regMask CompilerFloatCalleeTrash(Compiler compiler);

    private static void WithAllocator(Action<Compiler, LinearScan> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(true);
        CompilerAllIntRegs(compiler) = SRBM_ALLINT_INIT;
        CompilerAllFloatRegs(compiler) = SRBM_ALLFLOAT_INIT;
        CompilerAllMaskRegs(compiler) = SRBM_ALLMASK_INIT;
        CompilerFloatCalleeTrash(compiler) = SRBM_FLT_CALLEE_TRASH_INIT;
        JitTls.Compiler = compiler;

        var codeGen = new CodeGen(compiler);
        compiler.codeGen = codeGen;
        codeGen.CopyRegisterInfo();
        codeGen.IsFramePointerRequired = false;
        codeGen.IsFramePointerUsed = false;
        codeGen.IsFrameRequired = false;
        codeGen.RegSet.rsClearRegsModified();
        try
        {
            var allocator = new LinearScan(compiler);
            BuildPhysRegRecords(allocator);
            action(compiler, allocator);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }
}
