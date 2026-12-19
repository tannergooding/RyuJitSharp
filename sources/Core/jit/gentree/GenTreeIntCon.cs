// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed class GenTreeIntCon : GenTreeIntConCommon
{
    // The InitializeArray intrinsic needs to go back to the newarray statement
    // to find the class handle of the array so that we can get its size.  However,
    // in AOT mode, the handle in that statement does not correspond to the compile
    // time handle (rather it lets you get a handle at run-time).  In that case, we also
    // need to store a compile time handle, which goes in this gtCompileTimeHandle field.
    private nint _compileTimeHandle;

    // TODO-Cleanup: It's not clear what characterizes the cases where the field
    // above is used.  It may be that its uses and those of the "gtFieldSeq" field below
    // are mutually exclusive, and they could be put in a union.  Or else we should separate
    // this type into three subtypes.

    // If this constant represents the offset of one or more fields, "gtFieldSeq" represents that sequence of fields.
    private FieldSeq? _fieldSeq;

    // If the value represents target address (for a field or call), holds the handle of the field (or call).

    internal GenTreeIntCon(var_types type, nint value, FieldSeq? fields = null)
        : base(GT_CNS_INT, type)
    {
        SetIconValue(value);
        _fieldSeq = fields;
    }

    internal GenTreeIntCon(var_types type, nint value, FieldSeq? fields, GenTree source)
        : base(GT_CNS_INT, type, source)
    {
        SetIconValue(value);
        _fieldSeq = fields;
    }

    internal GenTreeIntCon(var_types type, nint value, FieldSeq? fields, GenTree source, NodeThreading threading)
        : base(GT_CNS_INT, type, source, threading)
    {
        SetIconValue(value);
        _fieldSeq = fields;
    }

    internal static GenTreeIntCon CreateLongConstant(var_types type, long value, FieldSeq? fields = null)
    {
        var constant = new GenTreeIntCon(type, unchecked((nint)value), fields);
        constant._value.Lcon = value;
        return constant;
    }

    internal static GenTreeIntCon CreateLongConstant(
        var_types type, long value, FieldSeq? fields, GenTree source, NodeThreading threading)
    {
        var constant = new GenTreeIntCon(type, unchecked((nint)value), fields, source, threading);
        constant._value.Lcon = value;
        return constant;
    }

    public nint CompileTimeHandle
    {
        get
        {
            return _compileTimeHandle;
        }

        set
        {
            _compileTimeHandle = value;
        }
    }

    public FieldSeq? FieldSeq
    {
        get
        {
            return _fieldSeq;
        }

        set
        {
            _fieldSeq = value;
        }
    }

    public new bool FitsInI32 => base.FitsInI32;

    public GenTreeFlags IconHandleFlag => (Flags & GTF_ICON_HDL_MASK);

    public nint IconVal
    {
        get
        {
            return unchecked((nint)Target.CastToSignedSize(_value.Icon));
        }

        set
        {
            SetIconValue(value);
        }
    }

    public void FixupInitBlkValue(var_types type)
    {
        assert(varTypeIsIntegralOrI(type));

        var size = type.Size;
        if (size > 1)
        {
            var value = unchecked((nuint)IconValue);
            value &= (nuint)0xFF;
            value |= value << 8;
            if (size >= 4)
            {
                value |= value << 16;
                if (Configuration.TARGET_64BIT && (size is 8))
                {
                    value |= value << 32;
                }
                // Match the store type for evaluation types.
                Type = type;

                // GC stores must be initialized with null.
                assert(!varTypeIsGC(type) || (value is 0));
            }

            IconValue = unchecked((nint)value);
        }
    }

    public nint TargetHandle
    {
        get
        {
            return GetDebugTargetHandle();
        }

        set
        {
            SetDebugTargetHandle(value);
        }
    }

    [System.Diagnostics.Conditional("DEBUG")]
    internal void ResetTargetHandle()
    {
        TargetHandle = 0;
    }

    public new bool IsIconHandle()
        => (Flags & GTF_ICON_HDL_MASK) != 0;

    public new bool IsIconHandle(GenTreeFlags handleType)
    {
        // check that handleType is one of the valid GTF_ICON_* values

        assert((handleType & GTF_ICON_HDL_MASK) != 0);
        assert((handleType & ~GTF_ICON_HDL_MASK) == 0);

        return ((Flags & GTF_ICON_HDL_MASK) == handleType);
    }

    public bool IsIconHandle(GenTreeFlags handleType1, GenTreeFlags handleType2, GenTreeFlags handleType3)
    {
        // check that handleType is one of the valid GTF_ICON_* values

        assert((handleType1 & GTF_ICON_HDL_MASK) != 0);
        assert((handleType1 & ~GTF_ICON_HDL_MASK) == 0);

        assert((handleType2 & GTF_ICON_HDL_MASK) != 0);
        assert((handleType2 & ~GTF_ICON_HDL_MASK) == 0);

        assert((handleType3 & GTF_ICON_HDL_MASK) != 0);
        assert((handleType3 & ~GTF_ICON_HDL_MASK) == 0);

        var handleType = (Flags & GTF_ICON_HDL_MASK);
        return (handleType == handleType1)
            || (handleType == handleType2)
            || (handleType == handleType3);
    }
}
