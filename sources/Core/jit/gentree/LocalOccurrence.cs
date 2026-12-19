// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime, gentree.h and gentree.cpp.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT license.

namespace RyuJitSharp;

public readonly struct LocalOccurrence
{
    private readonly GenTree _node;
    private readonly int _destinationIndex;

    public LocalOccurrence(GenTreeLclVarCommon node)
    {
        _node = node;
        _destinationIndex = BAD_VAR_NUM;
    }

    public LocalOccurrence(GenTreeStoreLclVars node, int destinationIndex)
    {
        _node = node;
        _destinationIndex = destinationIndex;
    }

    public GenTree Node => _node;

    public int LclNum => _destinationIndex == BAD_VAR_NUM
        ? _node.AsLclVarCommon().LclNum
        : _node.AsStoreLclVars().GetDestination(_destinationIndex).LclNum;

    public GenTreeFlags Flags
    {
        get
        {
            return _destinationIndex == BAD_VAR_NUM
                ? _node.Flags
                : _node.AsStoreLclVars().GetDestination(_destinationIndex).Flags;
        }
        set
        {
            if (_destinationIndex == BAD_VAR_NUM)
            {
                _node.Flags = value;
            }
            else
            {
                _node.AsStoreLclVars().GetDestination(_destinationIndex).Flags = value;
            }
        }
    }

    public int LclOffs => _destinationIndex == BAD_VAR_NUM ? _node.AsLclVarCommon().LclOffs : 0;

    public var_types GetAccessType(Compiler compiler)
    {
        if (_destinationIndex != BAD_VAR_NUM)
        {
            return compiler.lvaGetDesc(LclNum).Type;
        }

        assert(_node.Oper is not GT_LCL_ADDR);
        return _node.Type;
    }

    public int GetAccessSize(Compiler compiler)
    {
        if (_destinationIndex != BAD_VAR_NUM)
        {
            return checked((int)compiler.lvaLclValueSize(LclNum).ExactSize);
        }

        assert(_node.Oper is not GT_LCL_ADDR);
        return _node.Type is TYP_STRUCT ? checked((int)_node.GetLayout(compiler)!.Size) : _node.Type.Size;
    }
}
