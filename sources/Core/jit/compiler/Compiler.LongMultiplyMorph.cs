// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public partial class Compiler
{
    private GenTreeMultiRegOp? fgRecognizeAndMorphLongMul(GenTreeOp mul)
    {
        assert(mul.Oper is GT_MUL);
        assert(mul.Type is TYP_LONG);

        var op1 = mul.Op1;
        var op2 = mul.Op2;

        if (op1.Oper.IsIntegralConst)
        {
            (op1, op2) = (op2, op1);
            mul.Op1 = op1;
            mul.Op2 = op2;
            mul.Flags &= ~GTF_REVERSE_OPS;
        }

        if (!mul.IsValidLongMul())
        {
            return null;
        }

        var isUnsigned = op1.AsCast().IsUnsigned;
        var reverseOps = mul.IsReverseOp;

        var intOp1 = fgMorphTree(op1.AsCast().CastOp);
        var intOp2 = op2.Oper is GT_CAST
            ? fgMorphTree(op2.AsCast().CastOp)
            : gtNewIconNode(TYP_INT, unchecked((int)op2.AsIntConCommon().IntegralValue));

        var longMul = new GenTreeMultiRegOp(GT_MUL_LONG, TYP_LONG, intOp1, intOp2);
        if (isUnsigned)
        {
            longMul.IsUnsigned = true;
        }
        if (reverseOps)
        {
            longMul.Flags |= GTF_REVERSE_OPS;
        }

        return longMul;
    }
}
