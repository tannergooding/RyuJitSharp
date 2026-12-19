// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial class Compiler
{
    internal GenTreeStoreLclVars gtNewStoreLclVarsNode(GenTree source, int count)
        => new(source, count);

    internal GenTreeStoreLclVars gtNewStoreLclVarsNode(GenTree source,
        GenTreeStoreLclVars.Destination[] destinations)
        => new(source, destinations);

    internal static bool gtCanExtractRegisterField(bool fromFloatReg, var_types fieldType, uint offset)
        => !fromFloatReg || (varTypeUsesFloatReg(fieldType) && (offset == 0));

    internal GenTree gtNewRegisterFieldExtraction(int registerLocal, var_types fieldType, uint offset)
    {
        GenTree value = gtNewLclVarNode(TYP_UNDEF, registerLocal);

        if (Configuration.TARGET_WASM && varTypeIsSimd(value.Type) && !varTypeIsSimd(fieldType))
        {
            var scalarSize = genTypeSize(fieldType);
            assert((offset % scalarSize) == 0);
            var laneIndex = offset / scalarSize;
            return gtNewSimdGetElementNode(fieldType, value,
                gtNewIconNode(TYP_INT, checked((int)laneIndex)), fieldType, checked((byte)value.Type.Size));
        }

        if (varTypeUsesFloatReg(value.Type))
        {
            assert(offset == 0);
            value.Type = fieldType;
            if (Configuration.FEATURE_SIMD && (value.Type is TYP_SIMD12))
            {
                value.Type = TYP_SIMD16;
            }

            return value;
        }

        var registerType = value.Type;
        if (offset > 0)
        {
            assert(value.Type is TYP_INT or TYP_LONG);
            var shiftAmount = gtNewIconNode(TYP_INT, checked((int)(offset * 8)));
            var shift = varTypeIsSmall(fieldType) && varTypeIsSigned(fieldType) ? GT_RSH : GT_RSZ;
            value = gtNewBinaryNode(shift, value.Type, value, shiftAmount);
        }

        if (varTypeIsSmall(fieldType) && (offset + genTypeSize(fieldType) != genTypeSize(registerType)))
        {
            value = gtNewCastNode(TYP_INT, value, fromUnsigned: false, fieldType);
        }

        if (genTypeSize(value.Type) != genTypeSize(genActualType(fieldType)))
        {
            assert((genTypeSize(value.Type) == 8) && (genTypeSize(genActualType(fieldType)) == 4));
            if (value.Oper.IsScalarLocal)
            {
                value.Type = TYP_INT;
            }
            else
            {
                value = gtNewCastNode(TYP_INT, value, fromUnsigned: false, TYP_INT);
            }
        }

        if (value.Type != genActualType(fieldType))
        {
            value = gtNewBitCastNode(genActualType(fieldType), value);
        }

        return value;
    }
}
