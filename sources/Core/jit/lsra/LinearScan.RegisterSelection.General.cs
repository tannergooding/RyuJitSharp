// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class LinearScan
{
    internal sealed partial class RegisterSelection
    {
        internal SingleTypeRegSet select(
            Interval currentInterval, RefPosition refPosition, out RegisterScore selectionScore) =>
            select(currentInterval, refPosition, out selectionScore, false);

        internal SingleTypeRegSet select(
            Interval currentInterval, RefPosition refPosition, out RegisterScore selectionScore,
            bool needsConsecutiveRegisters)
        {
            selectionScore = RegisterScore.NONE;
            if (Configuration.TARGET_ARM64)
            {
                assert(!needsConsecutiveRegisters || refPosition.needsConsecutive);
            }
            reset(currentInterval, refPosition);

            if (RefTypeIsDef(refPosition.refType))
            {
                var nextReference = refPosition.nextRefPosition;
                if (currentInterval.hasConflictingDefUse)
                {
                    _linearScan.resolveConflictingDefAndUse(currentInterval, refPosition);
                    _candidates = refPosition.registerAssignment;
                }
                else if (refPosition.isFixedRegRef && nextReference is not null &&
                         RefTypeIsUse(nextReference.refType) && !nextReference.isFixedRegRef &&
                         genMaxOneBit(refPosition.registerAssignment))
                {
                    var register = refPosition.assignedReg();
                    var nextFixedLocation = _linearScan.getNextFixedRef(register, currentInterval.registerType);
                    if (nextFixedLocation <= nextReference.getRefEndLocation())
                    {
                        _candidates |= nextReference.registerAssignment;
                        if (_preferences == refPosition.registerAssignment)
                        {
                            _preferences = _candidates;
                        }
                    }
                }
            }

            _preferences &= _candidates;
            if (_preferences == SRBM_NONE)
            {
                _preferences = _candidates;
            }
            _candidates = _linearScan.getAvailableGPRsForType(_candidates, _regType);
            if (Configuration.DEBUG)
            {
                _candidates = _linearScan.stressLimitRegs(refPosition, _regType, _candidates);
            }
            assert(_candidates != SRBM_NONE);

            var nextRelatedInterval = _relatedInterval;
            var rangeEndInterval = _relatedInterval;
            const SingleTypeRegSet byteRegisters = SRBM_X86_EAX | SRBM_X86_ECX | SRBM_X86_EDX | SRBM_X86_EBX;
            var avoidByteRegisters = Configuration.TARGET_X86 &&
                (_relatedPreferences & ~byteRegisters) != SRBM_NONE;
            while (nextRelatedInterval is not null)
            {
                var nextRelatedReference = nextRelatedInterval.getNextRefPosition();
                if (nextRelatedReference is not null && RefTypeIsDef(nextRelatedReference.refType))
                {
                    var finalRelatedInterval = nextRelatedInterval;
                    nextRelatedInterval = null;
                    var intervalPreferences = finalRelatedInterval.getCurrentPreferences();
                    var relatedPreferences = intervalPreferences & _relatedPreferences;
                    if (Configuration.TARGET_X86 && avoidByteRegisters && intervalPreferences == byteRegisters)
                    {
                        relatedPreferences = SRBM_NONE;
                    }
                    if (relatedPreferences != SRBM_NONE)
                    {
                        // Keep native isFree rather than the stronger availability check: the
                        // historical treatment of delayed frees affects allocation preferences.
                        if (!isSingleRegister(relatedPreferences) ||
                            _linearScan.isFree(_linearScan.getRegisterRecord(
                                genRegNumFromMask(relatedPreferences, _regType))))
                        {
                            _relatedPreferences = relatedPreferences;
                            // Only downstream definitions extend the chain; preferences can be circular.
                            if (nextRelatedReference.nodeLocation > _rangeEndLocation)
                            {
                                _preferCalleeSave |= finalRelatedInterval.preferCalleeSave;
                                _rangeEndLocation = nextRelatedReference.getRangeEndLocation();
                                rangeEndInterval = finalRelatedInterval;
                                nextRelatedInterval = finalRelatedInterval.relatedInterval;
                            }
                        }
                    }
                }
                else
                {
                    if (nextRelatedInterval == _relatedInterval)
                    {
                        _relatedInterval = null;
                        _relatedPreferences = SRBM_NONE;
                    }
                    nextRelatedInterval = null;
                }
            }

            if (varTypeUsesFloatReg(currentInterval.registerType))
            {
                _rangeEndRefPosition = refPosition;
                _preferCalleeSave = currentInterval.preferCalleeSave;
            }
            else if (currentInterval.isWriteThru && refPosition.spillAfter)
            {
                _rangeEndRefPosition = refPosition;
            }
            else
            {
                _rangeEndRefPosition = refPosition.getRangeEndRef();
                if (rangeEndInterval is not null && rangeEndInterval.assignedReg is null &&
                    !rangeEndInterval.isWriteThru &&
                    rangeEndInterval.getNextRefLocation() >= _rangeEndRefPosition.nodeLocation)
                {
                    _lastRefPosition = rangeEndInterval.lastRefPosition;
                }
            }
            if (_relatedInterval is not null && !_relatedInterval.isWriteThru)
            {
                assert(_relatedInterval.lastRefPosition is not null);
                _relatedLastLocation = _relatedInterval.lastRefPosition.nodeLocation;
            }

            if (_preferCalleeSave)
            {
                var calleeSaveCandidates = calleeSaveRegs(currentInterval.registerType);
                if (currentInterval.isWriteThru)
                {
                    assert(_linearScan._compiler.codeGen is not null);
                    var unusedCalleeSaves = calleeSaveCandidates &
                        ~_linearScan._compiler.codeGen.RegSet.rsGetModifiedRegsMask().GetRegSetForType(_regType);
                    _callerCalleePrefs = calleeSaveCandidates & ~unusedCalleeSaves;
                    _preferences &= ~unusedCalleeSaves;
                }
                else
                {
                    _callerCalleePrefs = calleeSaveCandidates;
                }
            }
            else
            {
                _callerCalleePrefs = _linearScan.callerSaveRegs(currentInterval.registerType);
            }

            assert(_lastRefPosition is not null);
            _rangeEndLocation = _rangeEndRefPosition.getRefEndLocation();
            _lastLocation = _lastRefPosition.getRefEndLocation();
            _found = false;

            var fixedRegMask = SRBM_NONE;
            if (refPosition.isFixedRegRef)
            {
                assert(genMaxOneBit(refPosition.registerAssignment));
                fixedRegMask = refPosition.registerAssignment;
                if (_candidates == refPosition.registerAssignment)
                {
                    _found = true;
                    if (_linearScan.getNextIntervalRef(genRegNumFromMask(_candidates, _regType), _regType) >
                        _lastLocation)
                    {
                        _unassignedSet = _candidates;
                    }
                }
            }

            var inUseOrBusyRegsMask = SRBM_NONE;
            if (!_found)
            {
                var busy = (_linearScan._regsBusyUntilKill | _linearScan._regsInUseThisLocation)
                    .GetRegSetForType(_regType);
                _candidates &= ~busy;
                if (Configuration.TARGET_ARM && currentInterval.registerType is TYP_DOUBLE)
                {
                    _candidates = excludeBusyDoubleHalves(_candidates, busy);
                }
                if (Configuration.DEBUG && Configuration.TARGET_ARM64)
                {
                    inUseOrBusyRegsMask |= busy;
                }
                var conflicts = _candidates;
                var fixedRegisterMask = Configuration.HAS_MORE_THAN_64_REGISTERS && varTypeIsMask(_regType)
                    ? _linearScan._fixedRegsHigh
                    : _linearScan._fixedRegsLow;
                conflicts &= fixedRegisterMask;
                while (conflicts != SRBM_NONE)
                {
                    var register = firstRegNumFromMask(conflicts, _regType);
                    var bit = genSingleTypeRegMask(register);
                    conflicts ^= bit;
                    var location = _linearScan.getNextFixedRef(register, _regType);
                    if (location == refPosition.nodeLocation ||
                        (refPosition.delayRegFree && location == unchecked(refPosition.nodeLocation + 1)))
                    {
                        _candidates &= ~bit;
                        if (Configuration.DEBUG && Configuration.TARGET_ARM64)
                        {
                            inUseOrBusyRegsMask |= bit;
                        }
                    }
                }
                _candidates |= fixedRegMask;
                _found = isSingleRegister(_candidates);
            }

            if (!_found && currentInterval.assignedReg is RegRecord previousRegister)
            {
                _prevRegBit = genSingleTypeRegMask(previousRegister.regNum);
                if (previousRegister.assignedInterval == currentInterval && (_candidates & _prevRegBit) != SRBM_NONE)
                {
                    if (!Configuration.TARGET_ARM64 || !needsConsecutiveRegisters)
                    {
                        _candidates = _prevRegBit;
                        _found = true;
                        if (Configuration.DEBUG)
                        {
                            selectionScore = RegisterScore.THIS_ASSIGNED;
                        }
                    }
                }
            }
            else
            {
                _prevRegBit = SRBM_NONE;
            }

            if (!_found && !needsConsecutiveRegisters && _candidates == SRBM_NONE)
            {
                assert(refPosition.RegOptional());
                currentInterval.assignedReg = null;
                return SRBM_NONE;
            }

            if (Configuration.TARGET_ARM64 && needsConsecutiveRegisters)
            {
                if (refPosition.isFirstRefPositionOfConsecutiveRegisters())
                {
                    _freeCandidates = _linearScan.getConsecutiveCandidates(
                        _candidates, refPosition, out var busyCandidates);
                    if (_freeCandidates == SRBM_NONE)
                    {
                        _candidates = busyCandidates;
                    }
                    else
                    {
                        assert(busyCandidates == SRBM_NONE);
                    }
                }
                else
                {
                    assert(refPosition.refType is RefType.RefTypeUpperVectorRestore ||
                        genMaxOneBit(_candidates));
                    _freeCandidates = _candidates & _linearScan._availableRegs[(int)regType(_regType)];
                }

                if (_freeCandidates == SRBM_NONE && _candidates == SRBM_NONE)
                {
                    if (Configuration.DEBUG && ((_linearScan._lsraStressMask & 0x3) != 0) &&
                        refPosition.isFirstRefPositionOfConsecutiveRegisters())
                    {
                        var available = (refPosition.registerAssignment & ~inUseOrBusyRegsMask) &
                            _linearScan._availableFloatRegs;
                        var starts = _linearScan.filterConsecutiveCandidates(
                            available, refPosition.regCount, out _);
                        assert(starts != SRBM_NONE);
                        if (starts != SRBM_NONE)
                        {
                            var firstRegister = System.Numerics.BitOperations.TrailingZeroCount(
                                unchecked((ulong)starts));
                            _candidates |= unchecked((SingleTypeRegSet)(
                                ((1UL << refPosition.regCount) - 1) << firstRegister));
                        }
                    }
                    if (Configuration.DEBUG)
                    {
                        if (_candidates == SRBM_NONE)
                        {
                            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.InsufficientConsecutiveRegisterCandidates);
                            selectionScore = default!;
                            return default!;
                        }
                    }
                    else
                    {
                        FatalJitException.ThrowFatalJitException(FatalJitErrorCode.InsufficientConsecutiveRegisterCandidates);
                        selectionScore = default!;
                        return default!;
                    }
                }
            }
            else
            {
                _freeCandidates = _linearScan.getFreeCandidates(_candidates, _regType);
            }

            _ = inUseOrBusyRegsMask;

            if (_freeCandidates == SRBM_NONE)
            {
                if (!refPosition.IsActualRef())
                {
                    currentInterval.assignedReg = null;
                    return SRBM_NONE;
                }
            }
            else if (currentInterval.isConstant && RefTypeIsDef(refPosition.refType))
            {
                _matchingConstants = _linearScan.getMatchingConstants(_candidates, currentInterval, refPosition);
            }

            if (Configuration.DEBUG)
            {
                var debugData = getDebugData();
                var regSelectionOrder = debugData.RegSelectionOrder;
                var mappingTable = debugData.MappingTable;

                for (var index = 0; index < HeuristicCount && !_found; index++)
                {
                    var score = regSelectionOrder[index];
                    if (!mappingTable.TryGetValue(score, out var heuristic))
                    {
                        FatalJitException.ThrowFatalJitException(FatalJitErrorCode.UnexpectedLSRARegisterSelectionHeuristic);
                        selectionScore = default!;
                        return default!;
                    }
                    heuristic();
                    if (_found)
                    {
                        selectionScore = score;
                        if (Configuration.TRACK_LSRA_STATS)
                        {
                            _linearScan.updateLsraStat(getLsraStatFromScore(score), refPosition.bbNum);
                        }
                    }
                }
            }
            else
            {
                if (_freeCandidates != SRBM_NONE)
                {
                    try_FREE_OR_CHEAPER_SPILL();
                    if (!_found)
                    {
                        try_CONST_AVAILABLE();
                    }
                    if (!_found)
                    {
                        try_THIS_ASSIGNED();
                    }
                    if (!_found)
                    {
                        try_COVERS();
                    }
                    if (!_found)
                    {
                        try_OWN_PREFERENCE();
                    }
                    if (!_found)
                    {
                        try_COVERS_RELATED();
                    }
                    if (!_found)
                    {
                        try_RELATED_PREFERENCE();
                    }
                    if (!_found)
                    {
                        try_CALLER_CALLEE();
                    }
                    if (!_found)
                    {
                        try_UNASSIGNED();
                    }
                    if (!_found)
                    {
                        try_COVERS_FULL();
                    }
                    if (!_found)
                    {
                        try_BEST_FIT();
                    }
                    if (!_found)
                    {
                        try_IS_PREV_REG();
                    }
                    if (!_found)
                    {
                        try_REG_ORDER();
                    }
                }
                if (_freeCandidates == SRBM_NONE || !_found)
                {
                    try_SPILL_COST();
                }
                if (!_found)
                {
                    try_FAR_NEXT_REF();
                }
                if (!_found)
                {
                    try_PREV_REG_OPT();
                }
                if (!_found)
                {
                    try_REG_NUM();
                }
            }
            if (_skipAllocation)
            {
                _foundRegBit = SRBM_NONE;
                return SRBM_NONE;
            }

            calculateUnassignedSets();
            assert(_found && isSingleRegister(_candidates));
            _foundRegBit = _candidates;
            return _candidates;
        }
    }

    private static LsraStat getLsraStatFromScore(RegisterScore score) => score switch {
        RegisterScore.FREE_OR_CHEAPER_SPILL => LsraStat.STAT_FREE_OR_CHEAPER_SPILL,
        RegisterScore.CONST_AVAILABLE => LsraStat.STAT_CONST_AVAILABLE,
        RegisterScore.THIS_ASSIGNED => LsraStat.STAT_THIS_ASSIGNED,
        RegisterScore.COVERS => LsraStat.STAT_COVERS,
        RegisterScore.OWN_PREFERENCE => LsraStat.STAT_OWN_PREFERENCE,
        RegisterScore.COVERS_RELATED => LsraStat.STAT_COVERS_RELATED,
        RegisterScore.RELATED_PREFERENCE => LsraStat.STAT_RELATED_PREFERENCE,
        RegisterScore.CALLER_CALLEE => LsraStat.STAT_CALLER_CALLEE,
        RegisterScore.UNASSIGNED => LsraStat.STAT_UNASSIGNED,
        RegisterScore.COVERS_FULL => LsraStat.STAT_COVERS_FULL,
        RegisterScore.BEST_FIT => LsraStat.STAT_BEST_FIT,
        RegisterScore.IS_PREV_REG => LsraStat.STAT_IS_PREV_REG,
        RegisterScore.REG_ORDER => LsraStat.STAT_REG_ORDER,
        RegisterScore.SPILL_COST => LsraStat.STAT_SPILL_COST,
        RegisterScore.FAR_NEXT_REF => LsraStat.STAT_FAR_NEXT_REF,
        RegisterScore.PREV_REG_OPT => LsraStat.STAT_PREV_REG_OPT,
        RegisterScore.REG_NUM => LsraStat.STAT_REG_NUM,
        _ => LsraStat.STAT_FREE_OR_CHEAPER_SPILL,
    };
}
