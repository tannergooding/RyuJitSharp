// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

// This takes:
// - a length value
// - an index value, and
// - the label to jump to if the index is out of range.
// - the "kind" of the throw block to branch to on failure
// It generates no result.
public sealed class GenTreeBoundsChk : GenTreeOp
{
    private readonly SpecialCodeKind _throwKind;

    public GenTreeBoundsChk(GenTree index, GenTree length, SpecialCodeKind kind)
        : base(GT_BOUNDS_CHECK, TYP_VOID, index, length)
    {
        _throwKind = kind;
        Flags |= GTF_EXCEPT;
    }

    /// <summary>If this check is against GT_ARR_LENGTH or GT_MDARR_LENGTH, returns array reference, else null.</summary>
    public GenTree? Array
    {
        get
        {
            var arrayLength = ArrayLength;

            if (arrayLength.Oper.IsArrLength)
            {
                return arrayLength.AsArrCommon().ArrRef;
            }
            else
            {
                return null;
            }
        }
    }

    /// <summary>An expression for the length.</summary>
    public GenTree ArrayLength => Op2;

    /// <summary>The index expression.</summary>
    public GenTree Index => Op1;

    /// <summary>Kind of throw block to branch to on failure</summary>
    public SpecialCodeKind ThrowKind => _throwKind;
}
