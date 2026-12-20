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

    internal static bool gtCanExtractRegisterField(var_types registerType, var_types fieldType, uint offset)
    {
        if (!varTypeUsesFloatReg(registerType))
        {
            return true;
        }

        if (!varTypeIsArithmetic(fieldType) && !varTypeIsSimd(fieldType))
        {
            return false;
        }

        if (Configuration.LOWER_DECOMPOSE_LONGS)
        {
            return varTypeUsesFloatReg(fieldType) && (offset == 0);
        }

        if (Configuration.FEATURE_SIMD && varTypeIsSimd(registerType))
        {
            return varTypeIsSimd(fieldType) ? (offset == 0) : ((offset % genTypeSize(fieldType)) == 0);
        }

        return true;
    }

    internal GenTree gtNewRegisterFieldExtraction(int registerLocal, var_types fieldType, uint offset)
    {
        GenTree value = gtNewLclVarNode(TYP_UNDEF, registerLocal);

        if (Configuration.FEATURE_SIMD)
        {
            var useSimdGetElement = varTypeIsSimd(value.Type) && !varTypeIsSimd(fieldType);
            if (!Configuration.TARGET_WASM && !useSimdGetElement && varTypeIsFloating(value.Type) &&
                varTypeIsFloating(fieldType) && (offset != 0) && ((offset % genTypeSize(fieldType)) == 0))
            {
                assert(value.Type is TYP_DOUBLE);
                assert(fieldType is TYP_FLOAT);
                value.Type = TYP_SIMD8;
                useSimdGetElement = true;
            }

            if (useSimdGetElement)
            {
                var scalarSize = genTypeSize(fieldType);
                assert((offset % scalarSize) == 0);
                var laneIndex = offset / scalarSize;
                return gtNewSimdGetElementNode(fieldType, value,
                    gtNewIconNode(TYP_INT, checked((int)laneIndex)), fieldType, checked((byte)value.Type.Size));
            }
        }

        if (varTypeUsesFloatReg(value.Type) && varTypeUsesFloatReg(fieldType) && (offset == 0))
        {
            value.Type = fieldType;
            if (Configuration.FEATURE_SIMD && (value.Type is TYP_SIMD12))
            {
                value.Type = TYP_SIMD16;
            }

            return value;
        }

        if (varTypeUsesFloatReg(value.Type))
        {
            value = gtNewBitCastNode(value.Type.Size == 8 ? TYP_LONG : TYP_INT, value);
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
