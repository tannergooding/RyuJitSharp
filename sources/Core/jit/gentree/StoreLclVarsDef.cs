// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public readonly struct StoreLclVarsDef(GenTreeStoreLclVars store, int index) : ILocalDef
{
    public GenTree DefNode => store;

    public int LclNum => store.GetDestination(index).LclNum;

    public int MultiDefIndex => index;

    public GenTreeFlags Flags
    {
        get
        {
            return store.GetDestination(index).Flags;
        }
        set
        {
            store.GetDestination(index).Flags = value;
        }
    }

    public bool IsEntire(Compiler compiler) => true;

    public nint GetOffset(Compiler compiler) => 0;

    public ValueSize GetSize(Compiler compiler) => compiler.lvaGetDesc(LclNum).lvValueSize;

    public nint GetValueOffset(Compiler compiler) => unchecked((nint)store.GetDestination(index).Offset);

    public ValueSize GetStoreSize(Compiler compiler)
    {
        var layout = store.Data.GetLayout(compiler);
        if (layout is null)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
        }

        return new ValueSize(checked((int)layout.Size));
    }
}
