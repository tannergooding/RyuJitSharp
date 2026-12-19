// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
//
// The KnownBits and APInt algorithms are derived from the LLVM Project under
// the Apache License v2.0 with LLVM Exceptions.
// SPDX-License-Identifier: Apache-2.0 WITH LLVM-exception
//
// This is the single-word subset used by the RyuJIT known-bits analysis.

using System;
using System.Numerics;
using static RyuJitSharp.Globals;

namespace RyuJitSharp;

internal struct APInt : IEquatable<APInt>
{
    private ulong _value;
    private int _bitWidth;

    public APInt()
    {
        _value = 0;
        _bitWidth = 1;
    }

    public APInt(int bitWidth, ulong value)
    {
        assert((bitWidth > 0) && (bitWidth <= 64));
        _value = value & MaskTrailingOnes(bitWidth);
        _bitWidth = bitWidth;
    }

    private static ulong MaskTrailingOnes(int count)
    {
        assert((count >= 0) && (count <= 64));
        return count == 0 ? 0 : (ulong.MaxValue >> (64 - count));
    }

    private static long SignExtend64(ulong value, int bitWidth)
    {
        assert((bitWidth > 0) && (bitWidth <= 64));
        return bitWidth == 64
            ? unchecked((long)value)
            : unchecked((long)(value << (64 - bitWidth))) >> (64 - bitWidth);
    }

    public static APInt GetAllOnes(int bitWidth) => new(bitWidth, ulong.MaxValue);

    public static APInt GetMaxValue(int bitWidth) => GetAllOnes(bitWidth);

    public static APInt GetSignedMaxValue(int bitWidth)
    {
        var value = GetAllOnes(bitWidth);
        value.ClearBit(bitWidth - 1);
        return value;
    }

    public static APInt GetSignedMinValue(int bitWidth)
    {
        var value = new APInt(bitWidth, 0);
        value.SetBit(bitWidth - 1);
        return value;
    }

    public static APInt GetHighBitsSet(int bitWidth, int highBitsSet)
    {
        var result = new APInt(bitWidth, 0);
        result.SetHighBits(highBitsSet);
        return result;
    }

    public static APInt GetLowBitsSet(int bitWidth, int lowBitsSet)
    {
        var result = new APInt(bitWidth, 0);
        result.SetLowBits(lowBitsSet);
        return result;
    }

    public readonly int GetBitWidth() => _bitWidth;

    public readonly ulong GetZExtValue() => _value;

    public readonly long GetSExtValue() => SignExtend64(_value, _bitWidth);

    public readonly ulong GetLimitedValue(ulong limit = ulong.MaxValue) => _value > limit ? limit : _value;

    public readonly bool IsNegative() => this[_bitWidth - 1];

    public readonly bool IsNonNegative() => !IsNegative();

    public readonly bool IsSignBitSet() => this[_bitWidth - 1];

    public readonly bool IsSignBitClear() => !IsSignBitSet();

    public readonly bool IsAllOnes() => _value == MaskTrailingOnes(_bitWidth);

    public readonly bool IsZero() => _value == 0;

    public readonly bool IsMinSignedValue() => _value == (1UL << (_bitWidth - 1));

    public readonly bool IsMaxSignedValue() => _value == ((1UL << (_bitWidth - 1)) - 1);

    public readonly bool IsPowerOf2() => (_value != 0) && ((_value & (_value - 1)) == 0);

    public readonly bool this[int bitPosition]
    {
        get
        {
            assert((bitPosition >= 0) && (bitPosition < _bitWidth));
            return ((_value >> bitPosition) & 1) != 0;
        }
    }

    public readonly bool Intersects(APInt other)
    {
        assert(_bitWidth == other._bitWidth);
        return (_value & other._value) != 0;
    }

    public readonly bool IsSubsetOf(APInt other)
    {
        assert(_bitWidth == other._bitWidth);
        return (_value & ~other._value) == 0;
    }

    public readonly bool IsInverseOf(APInt other)
    {
        assert(_bitWidth == other._bitWidth);
        return (_value ^ other._value) == MaskTrailingOnes(_bitWidth);
    }

    public void SetAllBits() => _value = MaskTrailingOnes(_bitWidth);

    public void SetBit(int bitPosition)
    {
        assert((bitPosition >= 0) && (bitPosition < _bitWidth));
        _value |= 1UL << bitPosition;
    }

    public void SetSignBit() => SetBit(_bitWidth - 1);

    public void SetBits(int lowBit, int highBit)
    {
        assert((highBit <= _bitWidth) && (lowBit <= highBit));
        if (lowBit != highBit)
        {
            _value |= MaskTrailingOnes(highBit - lowBit) << lowBit;
        }
    }

    public void SetBitsFrom(int lowBit) => SetBits(lowBit, _bitWidth);

    public void SetLowBits(int lowBits) => SetBits(0, lowBits);

    public void SetHighBits(int highBits) => SetBits(_bitWidth - highBits, _bitWidth);

    public void ClearAllBits() => _value = 0;

    public void ClearBit(int bitPosition)
    {
        assert((bitPosition >= 0) && (bitPosition < _bitWidth));
        _value &= ~(1UL << bitPosition);
    }

    public void ClearLowBits(int lowBits)
    {
        assert(lowBits <= _bitWidth);
        this &= GetHighBitsSet(_bitWidth, _bitWidth - lowBits);
    }

    public void ClearSignBit() => ClearBit(_bitWidth - 1);

    public readonly int CountLeadingZeros()
    {
        if (_value == 0)
        {
            return _bitWidth;
        }

        return BitOperations.LeadingZeroCount(_value) - (64 - _bitWidth);
    }

    public readonly int CountLeadingOnes() => (~this).CountLeadingZeros();

    public readonly int CountTrailingZeros() => _value == 0 ? _bitWidth : BitOperations.TrailingZeroCount(_value);

    public readonly int CountTrailingOnes() => (~this).CountTrailingZeros();

    public readonly APInt Not() => new(_bitWidth, ~_value);

    public readonly APInt Negate() => new(_bitWidth, unchecked(0UL - _value));

    public static APInt operator ~(APInt value) => value.Not();

    public static APInt operator -(APInt value) => value.Negate();

    public static APInt operator &(APInt left, APInt right)
    {
        assert(left._bitWidth == right._bitWidth);
        return new APInt(left._bitWidth, left._value & right._value);
    }

    public static APInt operator |(APInt left, APInt right)
    {
        assert(left._bitWidth == right._bitWidth);
        return new APInt(left._bitWidth, left._value | right._value);
    }

    public static APInt operator ^(APInt left, APInt right)
    {
        assert(left._bitWidth == right._bitWidth);
        return new APInt(left._bitWidth, left._value ^ right._value);
    }

    public static APInt operator +(APInt left, APInt right)
    {
        assert(left._bitWidth == right._bitWidth);
        return new APInt(left._bitWidth, unchecked(left._value + right._value));
    }

    public static APInt operator +(APInt left, ulong right) =>
        new(left._bitWidth, unchecked(left._value + right));

    public static APInt operator -(APInt left, APInt right)
    {
        assert(left._bitWidth == right._bitWidth);
        return new APInt(left._bitWidth, unchecked(left._value - right._value));
    }

    public static APInt operator -(APInt left, ulong right) =>
        new(left._bitWidth, unchecked(left._value - right));

    public static APInt operator *(APInt left, APInt right)
    {
        assert(left._bitWidth == right._bitWidth);
        return new APInt(left._bitWidth, unchecked(left._value * right._value));
    }

    public static APInt operator <<(APInt value, int shiftAmount)
    {
        assert((shiftAmount >= 0) && (shiftAmount <= value._bitWidth));
        return new APInt(value._bitWidth, shiftAmount >= 64 ? 0 : value._value << shiftAmount);
    }

    public void ShiftLeft(int shiftAmount)
    {
        assert((shiftAmount >= 0) && (shiftAmount <= _bitWidth));
        _value = shiftAmount >= 64 ? 0 : (_value << shiftAmount) & MaskTrailingOnes(_bitWidth);
    }

    public readonly APInt LogicalShiftRight(int shiftAmount)
    {
        assert((shiftAmount >= 0) && (shiftAmount <= _bitWidth));
        return new APInt(_bitWidth, shiftAmount >= 64 ? 0 : _value >> shiftAmount);
    }

    public void LogicalShiftRightInPlace(int shiftAmount)
    {
        assert((shiftAmount >= 0) && (shiftAmount <= _bitWidth));
        _value = shiftAmount >= 64 ? 0 : _value >> shiftAmount;
    }

    public void ArithmeticShiftRightInPlace(int shiftAmount)
    {
        assert((shiftAmount >= 0) && (shiftAmount <= _bitWidth));
        var signExtended = SignExtend64(_value, _bitWidth);
        _value = shiftAmount == _bitWidth
            ? unchecked((ulong)(signExtended >> 63))
            : unchecked((ulong)(signExtended >> shiftAmount));
        _value &= MaskTrailingOnes(_bitWidth);
    }

    public readonly APInt Truncate(int bitWidth)
    {
        assert((bitWidth > 0) && (bitWidth <= _bitWidth));
        return new APInt(bitWidth, _value);
    }

    public readonly APInt ZeroExtend(int bitWidth)
    {
        assert(bitWidth >= _bitWidth);
        return new APInt(bitWidth, _value);
    }

    public readonly APInt SignExtend(int bitWidth)
    {
        assert(bitWidth >= _bitWidth);
        return new APInt(bitWidth, unchecked((ulong)SignExtend64(_value, _bitWidth)));
    }

    public readonly APInt ZeroExtendOrTruncate(int bitWidth) => new(bitWidth, _value);

    public readonly APInt GetLowBits(int bitCount)
    {
        var result = GetLowBitsSet(_bitWidth, bitCount);
        result &= this;
        return result;
    }

    public readonly ulong ExtractBitsAsZeroExtendedValue(int bitCount, int bitPosition)
    {
        assert((bitPosition < _bitWidth) && ((bitCount + bitPosition) <= _bitWidth));
        return (_value >> bitPosition) & MaskTrailingOnes(bitCount);
    }

    public readonly bool UnsignedLessThan(APInt other)
    {
        assert(_bitWidth == other._bitWidth);
        return _value < other._value;
    }

    public readonly bool UnsignedLessThanOrEqual(APInt other) => !other.UnsignedLessThan(this);

    public readonly bool UnsignedGreaterThan(APInt other) => other.UnsignedLessThan(this);

    public readonly bool UnsignedGreaterThanOrEqual(APInt other) => !UnsignedLessThan(other);

    public readonly bool SignedLessThan(APInt other)
    {
        assert(_bitWidth == other._bitWidth);
        return GetSExtValue() < other.GetSExtValue();
    }

    public readonly bool SignedLessThanOrEqual(APInt other) => !other.SignedLessThan(this);

    public readonly bool SignedGreaterThan(APInt other) => other.SignedLessThan(this);

    public readonly bool SignedGreaterThanOrEqual(APInt other) => !SignedLessThan(other);

    public readonly APInt UnsignedDivide(APInt other)
    {
        assert((_bitWidth == other._bitWidth) && (other._value != 0));
        return new APInt(_bitWidth, _value / other._value);
    }

    public readonly APInt SignedDivide(APInt other)
    {
        if (IsNegative())
        {
            return other.IsNegative()
                ? Negate().UnsignedDivide(other.Negate())
                : -Negate().UnsignedDivide(other);
        }

        return other.IsNegative() ? -UnsignedDivide(other.Negate()) : UnsignedDivide(other);
    }

    public readonly APInt SignedAddOverflow(APInt other, out bool overflow)
    {
        var result = this + other;
        overflow = (IsNonNegative() == other.IsNonNegative()) && (result.IsNonNegative() != IsNonNegative());
        return result;
    }

    public readonly APInt UnsignedAddOverflow(APInt other, out bool overflow)
    {
        var result = this + other;
        overflow = result.UnsignedLessThan(other);
        return result;
    }

    public readonly APInt SignedSubtractOverflow(APInt other, out bool overflow)
    {
        var result = this - other;
        overflow = (IsNonNegative() != other.IsNonNegative()) && (result.IsNonNegative() != IsNonNegative());
        return result;
    }

    public readonly APInt UnsignedSubtractOverflow(APInt other, out bool overflow)
    {
        var result = this - other;
        overflow = result.UnsignedGreaterThan(this);
        return result;
    }

    public readonly APInt UnsignedMultiplyOverflow(APInt other, out bool overflow)
    {
        if ((CountLeadingZeros() + other.CountLeadingZeros() + 2) <= _bitWidth)
        {
            overflow = true;
            return this * other;
        }

        var result = LogicalShiftRight(1) * other;
        overflow = result.IsNegative();
        result.ShiftLeft(1);
        if (this[0])
        {
            result += other;
            if (result.UnsignedLessThan(other))
            {
                overflow = true;
            }
        }

        return result;
    }

    public readonly APInt UnsignedShiftLeftOverflow(int shiftAmount, out bool overflow)
    {
        overflow = shiftAmount >= _bitWidth;
        if (overflow)
        {
            return new APInt(_bitWidth, 0);
        }

        overflow = shiftAmount > CountLeadingZeros();
        return this << shiftAmount;
    }

    public readonly APInt SignedAddSaturating(APInt other)
    {
        var result = SignedAddOverflow(other, out var overflow);
        return !overflow ? result : IsNegative() ? GetSignedMinValue(_bitWidth) : GetSignedMaxValue(_bitWidth);
    }

    public readonly APInt UnsignedAddSaturating(APInt other)
    {
        var result = UnsignedAddOverflow(other, out var overflow);
        return !overflow ? result : GetMaxValue(_bitWidth);
    }

    public readonly APInt SignedSubtractSaturating(APInt other)
    {
        var result = SignedSubtractOverflow(other, out var overflow);
        return !overflow ? result : IsNegative() ? GetSignedMinValue(_bitWidth) : GetSignedMaxValue(_bitWidth);
    }

    public readonly APInt UnsignedSubtractSaturating(APInt other)
    {
        var result = UnsignedSubtractOverflow(other, out var overflow);
        return !overflow ? result : new APInt(_bitWidth, 0);
    }

    public static APInt UnsignedMin(APInt left, APInt right) =>
        left.UnsignedLessThan(right) ? left : right;

    public static APInt UnsignedMax(APInt left, APInt right) =>
        left.UnsignedGreaterThan(right) ? left : right;

    public static APInt SignedMin(APInt left, APInt right) =>
        left.SignedLessThan(right) ? left : right;

    public static APInt SignedMax(APInt left, APInt right) =>
        left.SignedGreaterThan(right) ? left : right;

    public static bool GetMostSignificantDifferentBit(APInt left, APInt right, out int differentBit)
    {
        assert(left._bitWidth == right._bitWidth);
        if (left == right)
        {
            differentBit = 0;
            return false;
        }

        differentBit = left._bitWidth - ((left ^ right).CountLeadingZeros() + 1);
        return true;
    }

    public static APInt operator &(APInt left, ulong right) => new(left._bitWidth, left._value & right);

    public static APInt operator |(APInt left, ulong right) => new(left._bitWidth, left._value | right);

    public static bool operator ==(APInt left, APInt right) =>
        (left._bitWidth == right._bitWidth) && (left._value == right._value);

    public static bool operator !=(APInt left, APInt right) => !(left == right);

    public readonly bool Equals(APInt other) => this == other;

    public override readonly bool Equals(object? obj) => obj is APInt other && this == other;

    public override readonly int GetHashCode() => HashCode.Combine(_value, _bitWidth);

    public static APInt operator +(APInt left, int right) => left + unchecked((ulong)right);

    public static APInt operator -(APInt left, int right) => left - unchecked((ulong)right);
}

internal struct KnownBits : IEquatable<KnownBits>
{
    public APInt Zero;
    public APInt One;

    public KnownBits()
    {
        Zero = new APInt();
        One = new APInt();
    }

    public KnownBits(APInt zero, APInt one)
    {
        Zero = zero;
        One = one;
    }

    public KnownBits(int bitWidth)
    {
        Zero = new APInt(bitWidth, 0);
        One = new APInt(bitWidth, 0);
    }

    private static KnownBits ComputeForAddCarry(
        KnownBits left, KnownBits right, bool carryZero, bool carryOne)
    {
        var possibleSumZero = left.GetMaxValue() + right.GetMaxValue() + (carryZero ? 0UL : 1UL);
        var possibleSumOne = left.GetMinValue() + right.GetMinValue() + (carryOne ? 1UL : 0UL);

        var carryKnownZero = ~(possibleSumZero ^ left.Zero ^ right.Zero);
        var carryKnownOne = possibleSumOne ^ left.One ^ right.One;
        var leftKnownUnion = left.Zero | left.One;
        var rightKnownUnion = right.Zero | right.One;
        var carryKnownUnion = carryKnownZero | carryKnownOne;
        var known = leftKnownUnion & rightKnownUnion & carryKnownUnion;

        return new KnownBits
        {
            Zero = ~possibleSumZero & known,
            One = possibleSumOne & known,
        };
    }

    private static int GetMaxShiftAmount(APInt maxValue, int bitWidth)
    {
        if ((bitWidth & (bitWidth - 1)) == 0)
        {
            var log2 = BitOperations.Log2((uint)bitWidth);
            return (int)maxValue.ExtractBitsAsZeroExtendedValue(Math.Min(log2, maxValue.GetBitWidth()), 0);
        }

        return (int)maxValue.GetLimitedValue((uint)(bitWidth - 1));
    }

    private static KnownBits RemGetLowBits(KnownBits left, KnownBits right)
    {
        var bitWidth = left.GetBitWidth();
        if (!right.IsZero() && right.Zero[0])
        {
            var rightZeros = right.CountMinTrailingZeros();
            var mask = APInt.GetLowBitsSet(bitWidth, rightZeros);
            var onesMask = left.One & mask;
            var zerosMask = left.Zero & mask;
            return new KnownBits(zerosMask, onesMask);
        }

        return new KnownBits(bitWidth);
    }

    public readonly int GetBitWidth()
    {
        assert(Zero.GetBitWidth() == One.GetBitWidth());
        return Zero.GetBitWidth();
    }

    public readonly bool HasConflict() => Zero.Intersects(One);

    public readonly bool IsConstant() => Zero.IsInverseOf(One);

    public readonly APInt GetConstant()
    {
        assert(IsConstant());
        return One;
    }

    public readonly bool IsUnknown() => Zero.IsZero() && One.IsZero();

    public void ResetAll()
    {
        Zero.ClearAllBits();
        One.ClearAllBits();
    }

    public readonly bool IsZero() => Zero.IsAllOnes();

    public readonly bool IsAllOnes() => One.IsAllOnes();

    public void SetAllZero()
    {
        Zero.SetAllBits();
        One.ClearAllBits();
    }

    public void SetAllConflict()
    {
        Zero.SetAllBits();
        One.SetAllBits();
    }

    public readonly bool IsNegative() => One.IsSignBitSet();

    public readonly bool IsNonNegative() => Zero.IsSignBitSet();

    public readonly bool IsNonZero() => !One.IsZero();

    public readonly bool IsStrictlyPositive() => Zero.IsSignBitSet() && !One.IsZero();

    public void MakeNegative() => One.SetSignBit();

    public void MakeNonNegative() => Zero.SetSignBit();

    public readonly APInt GetMinValue() => One;

    public readonly APInt GetSignedMinValue()
    {
        var min = One;
        if (Zero.IsSignBitClear())
        {
            min.SetSignBit();
        }

        return min;
    }

    public readonly APInt GetMaxValue() => ~Zero;

    public readonly APInt GetSignedMaxValue()
    {
        var max = ~Zero;
        if (One.IsSignBitClear())
        {
            max.ClearSignBit();
        }

        return max;
    }

    public readonly KnownBits Truncate(int bitWidth) => new(Zero.Truncate(bitWidth), One.Truncate(bitWidth));

    public readonly KnownBits ZeroExtend(int bitWidth)
    {
        var oldBitWidth = GetBitWidth();
        var newZero = Zero.ZeroExtend(bitWidth);
        newZero.SetBitsFrom(oldBitWidth);
        return new KnownBits(newZero, One.ZeroExtend(bitWidth));
    }

    public readonly KnownBits SignExtend(int bitWidth) => new(Zero.SignExtend(bitWidth), One.SignExtend(bitWidth));

    public readonly int CountMinTrailingZeros() => Zero.CountTrailingOnes();

    public readonly int CountMinLeadingZeros() => Zero.CountLeadingOnes();

    public readonly int CountMinLeadingOnes() => One.CountLeadingOnes();

    public readonly int CountMinSignBits()
    {
        if (IsNonNegative())
        {
            return CountMinLeadingZeros();
        }

        if (IsNegative())
        {
            return CountMinLeadingOnes();
        }

        return 1;
    }

    public static KnownBits MakeConstant(APInt constant) => new(~constant, constant);

    public readonly KnownBits IntersectWith(KnownBits other) => new(Zero & other.Zero, One & other.One);

    public readonly KnownBits UnionWith(KnownBits other) => new(Zero | other.Zero, One | other.One);

    public static KnownBits ComputeForAddSub(bool add, bool nsw, bool nuw, KnownBits left, KnownBits right)
    {
        var bitWidth = left.GetBitWidth();
        var knownOut = new KnownBits(bitWidth);
        if (left.IsUnknown() && right.IsUnknown())
        {
            return knownOut;
        }

        if (!left.IsUnknown() && !right.IsUnknown())
        {
            if (add)
            {
                knownOut = ComputeForAddCarry(left, right, carryZero: true, carryOne: false);
            }
            else
            {
                var notRight = right;
                (notRight.Zero, notRight.One) = (notRight.One, notRight.Zero);
                knownOut = ComputeForAddCarry(left, notRight, carryZero: false, carryOne: true);
            }
        }

        if (nuw)
        {
            if (add)
            {
                var minValue = left.GetMinValue().UnsignedAddSaturating(right.GetMinValue());
                if (nsw)
                {
                    var numBits = minValue.Truncate(bitWidth - 1).CountLeadingOnes();
                    knownOut.One.SetBits(bitWidth - 1 - numBits, bitWidth - 1);
                }

                knownOut.One.SetHighBits(minValue.CountLeadingOnes());
            }
            else
            {
                var maxValue = left.GetMaxValue().UnsignedSubtractSaturating(right.GetMinValue());
                if (nsw)
                {
                    var numBits = maxValue.Truncate(bitWidth - 1).CountLeadingZeros();
                    knownOut.Zero.SetBits(bitWidth - 1 - numBits, bitWidth - 1);
                }

                knownOut.Zero.SetHighBits(maxValue.CountLeadingZeros());
            }
        }

        if (nsw)
        {
            APInt minValue;
            APInt maxValue;
            if (add)
            {
                minValue = left.GetSignedMinValue().SignedAddSaturating(right.GetSignedMinValue());
                maxValue = left.GetSignedMaxValue().SignedAddSaturating(right.GetSignedMaxValue());
            }
            else
            {
                minValue = left.GetSignedMinValue().SignedSubtractSaturating(right.GetSignedMaxValue());
                maxValue = left.GetSignedMaxValue().SignedSubtractSaturating(right.GetSignedMinValue());
            }

            if (minValue.IsNonNegative())
            {
                var numBits = minValue.Truncate(bitWidth - 1).CountLeadingOnes();
                knownOut.One.SetBits(bitWidth - 1 - numBits, bitWidth - 1);
                knownOut.Zero.SetSignBit();
            }

            if (maxValue.IsNegative())
            {
                var numBits = maxValue.Truncate(bitWidth - 1).CountLeadingZeros();
                knownOut.Zero.SetBits(bitWidth - 1 - numBits, bitWidth - 1);
                knownOut.One.SetSignBit();
            }
        }

        if (knownOut.HasConflict())
        {
            knownOut.SetAllZero();
        }

        return knownOut;
    }

    public static KnownBits Sub(KnownBits left, KnownBits right, bool nsw = false, bool nuw = false) =>
        ComputeForAddSub(add: false, nsw, nuw, left, right);

    public static KnownBits Multiply(KnownBits left, KnownBits right, bool noUndefSelfMultiply = false)
    {
        var bitWidth = left.GetBitWidth();
        assert(bitWidth == right.GetBitWidth());
        assert(!noUndefSelfMultiply || (left == right));

        var maxLeft = left.GetMaxValue();
        var maxRight = right.GetMaxValue();
        var maxResult = maxLeft.UnsignedMultiplyOverflow(maxRight, out var hasOverflow);
        var leadingZeros = hasOverflow ? 0 : maxResult.CountLeadingZeros();

        var knownBitsLeft = (left.Zero | left.One).CountTrailingOnes();
        var knownBitsRight = (right.Zero | right.One).CountTrailingOnes();
        var trailingZeroLeft = left.CountMinTrailingZeros();
        var trailingZeroRight = right.CountMinTrailingZeros();
        var trailingZeroResult = trailingZeroLeft + trailingZeroRight;
        var smallestOperand = Math.Min(knownBitsLeft - trailingZeroLeft, knownBitsRight - trailingZeroRight);
        var resultBitsKnown = Math.Min(smallestOperand + trailingZeroResult, bitWidth);
        var bottomKnown = left.One * right.One;

        var result = new KnownBits(bitWidth);
        result.Zero.SetHighBits(leadingZeros);
        result.Zero |= (~bottomKnown).GetLowBits(resultBitsKnown);
        result.One = bottomKnown.GetLowBits(resultBitsKnown);

        if (noUndefSelfMultiply)
        {
            var twoTrailingZerosPlusOne = (2 * trailingZeroLeft) + 1;
            if (twoTrailingZerosPlusOne < bitWidth)
            {
                result.Zero.SetBit(twoTrailingZerosPlusOne);
            }

            if ((trailingZeroLeft < bitWidth) && left.One[trailingZeroLeft])
            {
                var twoTrailingZerosPlusTwo = twoTrailingZerosPlusOne + 1;
                if (twoTrailingZerosPlusTwo < bitWidth)
                {
                    result.Zero.SetBit(twoTrailingZerosPlusTwo);
                }
            }
        }

        return result;
    }

    public static KnownBits SignedDivide(KnownBits left, KnownBits right)
    {
        if (left.IsNonNegative() && right.IsNonNegative())
        {
            return UnsignedDivide(left, right);
        }

        var bitWidth = left.GetBitWidth();
        var known = new KnownBits(bitWidth);
        if (left.IsZero() || right.IsZero())
        {
            known.SetAllZero();
            return known;
        }

        var hasResult = false;
        var result = new APInt();
        if (left.IsNegative() && right.IsNegative())
        {
            var denominator = right.GetSignedMaxValue();
            var numerator = left.GetSignedMinValue();
            result = (numerator.IsMinSignedValue() && denominator.IsAllOnes())
                ? APInt.GetSignedMaxValue(bitWidth)
                : numerator.SignedDivide(denominator);
            hasResult = true;
        }
        else if (left.IsNegative() && right.IsNonNegative())
        {
            if ((-left.GetSignedMaxValue()).UnsignedGreaterThanOrEqual(right.GetSignedMaxValue()))
            {
                var denominator = right.GetSignedMinValue();
                var numerator = left.GetSignedMinValue();
                if (denominator.IsZero())
                {
                    denominator.SetBit(right.CountMinTrailingZeros());
                }

                result = numerator.SignedDivide(denominator);
                hasResult = true;
            }
        }
        else if (left.IsStrictlyPositive() && right.IsNegative())
        {
            if (left.GetSignedMinValue().UnsignedGreaterThanOrEqual(-right.GetSignedMinValue()))
            {
                var denominator = right.GetSignedMaxValue();
                var numerator = left.GetSignedMaxValue();
                result = numerator.SignedDivide(denominator);
                hasResult = true;
            }
        }

        if (hasResult)
        {
            if (result.IsNonNegative())
            {
                known.Zero.SetHighBits(result.CountLeadingZeros());
            }
            else
            {
                known.One.SetHighBits(result.CountLeadingOnes());
            }
        }

        return known;
    }

    public static KnownBits UnsignedDivide(KnownBits left, KnownBits right)
    {
        var bitWidth = left.GetBitWidth();
        var known = new KnownBits(bitWidth);
        if (left.IsZero() || right.IsZero())
        {
            known.SetAllZero();
            return known;
        }

        var minDenominator = right.GetMinValue();
        if (minDenominator.IsZero())
        {
            minDenominator.SetBit(right.CountMinTrailingZeros());
        }

        var maxDenominator = right.GetMaxValue();
        var maxResult = left.GetMaxValue().UnsignedDivide(minDenominator);
        var minResult = left.GetMinValue().UnsignedDivide(maxDenominator);
        known = MakeConstant(minResult);
        if (APInt.GetMostSignificantDifferentBit(minResult, maxResult, out var differentBit))
        {
            known.Zero.ClearLowBits(differentBit + 1);
            known.One.ClearLowBits(differentBit + 1);
        }

        return known;
    }

    public static KnownBits UnsignedRemainder(KnownBits left, KnownBits right)
    {
        if (left.GetMaxValue().UnsignedLessThan(right.GetMinValue()))
        {
            return left;
        }

        var known = RemGetLowBits(left, right);
        var maxResult = APInt.UnsignedMin(left.GetMaxValue(), right.GetMaxValue() - 1UL);
        known.Zero.SetHighBits(maxResult.CountLeadingZeros());
        return known;
    }

    public static KnownBits SignedRemainder(KnownBits left, KnownBits right)
    {
        var known = RemGetLowBits(left, right);
        if (right.IsConstant() && right.GetConstant().IsPowerOf2())
        {
            var lowBits = right.GetConstant() - 1UL;
            if (left.IsNonNegative() || lowBits.IsSubsetOf(left.Zero))
            {
                known.Zero |= ~lowBits;
            }

            if (left.IsNegative() && lowBits.Intersects(left.One))
            {
                known.One |= ~lowBits;
            }

            return known;
        }

        if (left.IsNegative() && known.IsNonZero())
        {
            known.One.SetHighBits(Math.Max(left.CountMinLeadingOnes(), right.CountMinSignBits()));
        }
        else if (left.IsNonNegative())
        {
            known.Zero.SetHighBits(Math.Max(left.CountMinLeadingZeros(), right.CountMinSignBits()));
        }

        return known;
    }

    public static KnownBits ShiftLeft(KnownBits left, KnownBits right, bool shiftAmountNonZero = false)
    {
        var bitWidth = left.GetBitWidth();
        static KnownBits ShiftByConstant(KnownBits value, int shiftAmount)
        {
            var known = new KnownBits
            {
                Zero = value.Zero.UnsignedShiftLeftOverflow(shiftAmount, out _),
                One = value.One.UnsignedShiftLeftOverflow(shiftAmount, out _),
            };
            known.Zero.SetLowBits(shiftAmount);
            return known;
        }

        var result = new KnownBits(bitWidth);
        var minShiftAmount = (int)right.GetMinValue().GetLimitedValue((uint)bitWidth);
        if ((minShiftAmount == 0) && shiftAmountNonZero)
        {
            minShiftAmount = 1;
        }

        if (left.IsUnknown())
        {
            result.Zero.SetLowBits(minShiftAmount);
            return result;
        }

        var maxValue = right.GetMaxValue();
        var maxShiftAmount = GetMaxShiftAmount(maxValue, bitWidth);
        if ((minShiftAmount == 0) && (maxShiftAmount == (bitWidth - 1)) &&
            ((bitWidth & (bitWidth - 1)) == 0))
        {
            result.Zero.SetLowBits(left.CountMinTrailingZeros());
            if (left.IsAllOnes())
            {
                result.One.SetSignBit();
            }

            return result;
        }

        var shiftAmountZeroMask = (uint)right.Zero.ZeroExtendOrTruncate(32).GetZExtValue();
        var shiftAmountOneMask = (uint)right.One.ZeroExtendOrTruncate(32).GetZExtValue();
        result.SetAllConflict();
        for (var shiftAmount = minShiftAmount; shiftAmount <= maxShiftAmount; shiftAmount++)
        {
            var shiftAmountBits = (uint)shiftAmount;
            if (((shiftAmountZeroMask & shiftAmountBits) != 0) ||
                ((shiftAmountOneMask | shiftAmountBits) != shiftAmountBits))
            {
                continue;
            }

            result = result.IntersectWith(ShiftByConstant(left, shiftAmount));
            if (result.IsUnknown())
            {
                break;
            }
        }

        if (result.HasConflict())
        {
            result.SetAllZero();
        }

        return result;
    }

    public static KnownBits LogicalShiftRight(KnownBits left, KnownBits right, bool shiftAmountNonZero = false)
    {
        var bitWidth = left.GetBitWidth();
        static KnownBits ShiftByConstant(KnownBits value, int shiftAmount)
        {
            var known = value;
            known >>= shiftAmount;
            known.Zero.SetHighBits(shiftAmount);
            return known;
        }

        var result = new KnownBits(bitWidth);
        var minShiftAmount = (int)right.GetMinValue().GetLimitedValue((uint)bitWidth);
        if ((minShiftAmount == 0) && shiftAmountNonZero)
        {
            minShiftAmount = 1;
        }

        if (left.IsUnknown())
        {
            result.Zero.SetHighBits(minShiftAmount);
            return result;
        }

        var maxValue = right.GetMaxValue();
        var maxShiftAmount = GetMaxShiftAmount(maxValue, bitWidth);
        var shiftAmountZeroMask = (uint)right.Zero.ZeroExtendOrTruncate(32).GetZExtValue();
        var shiftAmountOneMask = (uint)right.One.ZeroExtendOrTruncate(32).GetZExtValue();
        result.SetAllConflict();
        for (var shiftAmount = minShiftAmount; shiftAmount <= maxShiftAmount; shiftAmount++)
        {
            var shiftAmountBits = (uint)shiftAmount;
            if (((shiftAmountZeroMask & shiftAmountBits) != 0) ||
                ((shiftAmountOneMask | shiftAmountBits) != shiftAmountBits))
            {
                continue;
            }

            result = result.IntersectWith(ShiftByConstant(left, shiftAmount));
            if (result.IsUnknown())
            {
                break;
            }
        }

        if (result.HasConflict())
        {
            result.SetAllZero();
        }

        return result;
    }

    public static KnownBits ArithmeticShiftRight(KnownBits left, KnownBits right, bool shiftAmountNonZero = false)
    {
        var bitWidth = left.GetBitWidth();
        static KnownBits ShiftByConstant(KnownBits value, int shiftAmount)
        {
            var known = value;
            known.Zero.ArithmeticShiftRightInPlace(shiftAmount);
            known.One.ArithmeticShiftRightInPlace(shiftAmount);
            return known;
        }

        var result = new KnownBits(bitWidth);
        var minShiftAmount = (int)right.GetMinValue().GetLimitedValue((uint)bitWidth);
        if ((minShiftAmount == 0) && shiftAmountNonZero)
        {
            minShiftAmount = 1;
        }

        if (left.IsUnknown())
        {
            if (minShiftAmount == bitWidth)
            {
                result.SetAllZero();
                return result;
            }

            return result;
        }

        var maxValue = right.GetMaxValue();
        var maxShiftAmount = GetMaxShiftAmount(maxValue, bitWidth);
        var shiftAmountZeroMask = (uint)right.Zero.ZeroExtendOrTruncate(32).GetZExtValue();
        var shiftAmountOneMask = (uint)right.One.ZeroExtendOrTruncate(32).GetZExtValue();
        result.SetAllConflict();
        for (var shiftAmount = minShiftAmount; shiftAmount <= maxShiftAmount; shiftAmount++)
        {
            var shiftAmountBits = (uint)shiftAmount;
            if (((shiftAmountZeroMask & shiftAmountBits) != 0) ||
                ((shiftAmountOneMask | shiftAmountBits) != shiftAmountBits))
            {
                continue;
            }

            result = result.IntersectWith(ShiftByConstant(left, shiftAmount));
            if (result.IsUnknown())
            {
                break;
            }
        }

        if (result.HasConflict())
        {
            result.SetAllZero();
        }

        return result;
    }

    public static RelopEvaluationResult Equal(KnownBits left, KnownBits right)
    {
        if (left.IsConstant() && right.IsConstant())
        {
            return left.GetConstant() == right.GetConstant()
                ? RelopEvaluationResult.True
                : RelopEvaluationResult.False;
        }

        if (left.One.Intersects(right.Zero) || right.One.Intersects(left.Zero))
        {
            return RelopEvaluationResult.False;
        }

        return RelopEvaluationResult.Unknown;
    }

    public static RelopEvaluationResult SignedGreaterThan(KnownBits left, KnownBits right)
    {
        if (left.GetSignedMaxValue().SignedLessThanOrEqual(right.GetSignedMinValue()))
        {
            return RelopEvaluationResult.False;
        }

        if (left.GetSignedMinValue().SignedGreaterThan(right.GetSignedMaxValue()))
        {
            return RelopEvaluationResult.True;
        }

        return RelopEvaluationResult.Unknown;
    }

    public void AndWith(KnownBits right)
    {
        Zero |= right.Zero;
        One &= right.One;
    }

    public void OrWith(KnownBits right)
    {
        Zero &= right.Zero;
        One |= right.One;
    }

    public void XorWith(KnownBits right)
    {
        var zero = (Zero & right.Zero) | (One & right.One);
        One = (Zero & right.One) | (One & right.Zero);
        Zero = zero;
    }

    public void LogicalShiftRightInPlace(int shiftAmount)
    {
        Zero.LogicalShiftRightInPlace(shiftAmount);
        One.LogicalShiftRightInPlace(shiftAmount);
    }

    public static KnownBits operator &(KnownBits left, KnownBits right)
    {
        left.AndWith(right);
        return left;
    }

    public static KnownBits operator |(KnownBits left, KnownBits right)
    {
        left.OrWith(right);
        return left;
    }

    public static KnownBits operator ^(KnownBits left, KnownBits right)
    {
        left.XorWith(right);
        return left;
    }

    public static bool operator ==(KnownBits left, KnownBits right) =>
        (left.Zero == right.Zero) && (left.One == right.One);

    public static bool operator !=(KnownBits left, KnownBits right) => !(left == right);

    public readonly bool Equals(KnownBits other) => this == other;

    public static KnownBits operator >>(KnownBits value, int shiftAmount)
    {
        value.LogicalShiftRightInPlace(shiftAmount);
        return value;
    }

    public override readonly bool Equals(object? obj) => obj is KnownBits other && this == other;

    public override readonly int GetHashCode() => HashCode.Combine(Zero, One);
}

internal static class KnownBitsRange
{
    public static KnownBits ToKnownBits(APInt min, APInt max)
    {
        assert(min.UnsignedLessThanOrEqual(max));
        var known = KnownBits.MakeConstant(min);
        if (APInt.GetMostSignificantDifferentBit(min, max, out var differentBit))
        {
            known.Zero.ClearLowBits(differentBit + 1);
            known.One.ClearLowBits(differentBit + 1);
        }

        return known;
    }
}

internal static class KnownBitsTracking
{
    public static KnownBits ComputeKnownBitsMultiply(
        KnownBits known2, KnownBits known, bool nsw, bool nuw, bool selfMultiply)
    {
        var isKnownNegative = false;
        var isKnownNonNegative = false;
        if (nsw)
        {
            if (selfMultiply)
            {
                isKnownNonNegative = true;
            }
            else
            {
                var isKnownNonNegativeOp1 = known.IsNonNegative();
                var isKnownNonNegativeOp0 = known2.IsNonNegative();
                var isKnownNegativeOp1 = known.IsNegative();
                var isKnownNegativeOp0 = known2.IsNegative();
                isKnownNonNegative =
                    (isKnownNegativeOp1 && isKnownNegativeOp0) ||
                    (isKnownNonNegativeOp1 && isKnownNonNegativeOp0);

                if (!isKnownNonNegative && nuw)
                {
                    var one = KnownBits.MakeConstant(new APInt(known.GetBitWidth(), 1));
                    var sgt1 = KnownBits.SignedGreaterThan(known, one);
                    var sgt2 = KnownBits.SignedGreaterThan(known2, one);
                    isKnownNonNegative =
                        (sgt1 == RelopEvaluationResult.True) || (sgt2 == RelopEvaluationResult.True);
                }

                if (!isKnownNonNegative)
                {
                    isKnownNegative =
                        (isKnownNegativeOp1 && isKnownNonNegativeOp0 && known2.IsNonZero()) ||
                        (isKnownNegativeOp0 && isKnownNonNegativeOp1 && known.IsNonZero());
                }
            }
        }

        var result = KnownBits.Multiply(known, known2, selfMultiply);
        if (isKnownNonNegative && !result.IsNegative())
        {
            result.MakeNonNegative();
        }
        else if (isKnownNegative && !result.IsNonNegative())
        {
            result.MakeNegative();
        }

        return result;
    }
}
