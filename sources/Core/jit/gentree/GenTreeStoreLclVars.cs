// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public sealed class GenTreeStoreLclVars : GenTreeUnOp
{
    public struct Destination
    {
        public int LclNum;
        public uint Offset;
        public int SsaNum;
        public GenTreeFlags Flags;
        public regNumber RegNum;

        public Destination()
        {
            LclNum = BAD_VAR_NUM;
            Offset = 0;
            SsaNum = SsaConfig.RESERVED_SSA_NUM;
            Flags = GTF_VAR_DEF;
            RegNum = REG_NA;
        }
    }

    private Destination[] _destinations;

    internal GenTreeStoreLclVars(GenTree source, int count)
        : base(GT_STORE_LCL_VARS, TYP_VOID, source)
    {
        assert(count > 0);
        _destinations = new Destination[count];
        for (var index = 0; index < count; index++)
        {
            _destinations[index] = new Destination();
        }
        Flags |= GTF_ASG | GTF_VAR_DEF;
    }

    internal GenTreeStoreLclVars(GenTree source, Destination[] destinations)
        : base(GT_STORE_LCL_VARS, TYP_VOID, source)
    {
        assert(destinations.Length > 0);
        _destinations = destinations;
        Flags |= GTF_ASG | GTF_VAR_DEF;
    }

    internal GenTreeStoreLclVars(GenTree source, Destination[] destinations, GenTree previous,
        NodeThreading threading)
        : base(GT_STORE_LCL_VARS, TYP_VOID, source, previous, threading)
    {
        assert(destinations.Length > 0);
        _destinations = destinations;
        Flags |= GTF_ASG | GTF_VAR_DEF;
    }

    public new GenTree Data
    {
        get
        {
            return Op1;
        }
        set
        {
            Op1 = value;
        }
    }

    public new ref GenTree DataRef => ref Op1Ref;

    public int Count => _destinations.Length;

    internal void ReplaceDestinations(Destination[] destinations)
    {
        assert(destinations.Length > 0);
        _destinations = destinations;
    }

    public ref Destination GetDestination(int index)
    {
        assert((uint)index < (uint)_destinations.Length);
        return ref _destinations[index];
    }

    public static bool AreDestinationsEqual(GenTreeStoreLclVars first, GenTreeStoreLclVars second)
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        for (var index = 0; index < first.Count; index++)
        {
            ref var firstDestination = ref first.GetDestination(index);
            ref var secondDestination = ref second.GetDestination(index);
            if ((firstDestination.LclNum != secondDestination.LclNum) ||
                (firstDestination.Offset != secondDestination.Offset))
            {
                return false;
            }
        }

        return true;
    }

    public bool HasAnyDestinationLastUse
    {
        get
        {
            foreach (var destination in _destinations)
            {
                if ((destination.Flags & GTF_VAR_DEATH) != 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
