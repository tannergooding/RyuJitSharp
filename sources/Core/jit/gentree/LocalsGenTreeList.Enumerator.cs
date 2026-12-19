// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace RyuJitSharp;

public partial struct LocalsGenTreeList
{
    public struct Enumerator : IEnumerator<GenTree>
    {
        private readonly GenTree? _first;
        private GenTree? _current;

        public Enumerator(GenTree? first)
        {
            _first = first;
        }

#nullable disable
        public readonly GenTree Current => _current;
#nullable restore

        public bool MoveNext()
        {
            var current = _current;

            if (current is not null)
            {
                var next = current.Next;
                assert((next is null) || next.Oper.IsAnyLocal || (next.Oper is GT_STORE_LCL_VARS));
                current = next;
            }
            else
            {
                current = _first;
            }

            var succeeded = false;

            if (current is not null)
            {
                _current = current;
                succeeded = true;
            }
            return succeeded;
        }

        public void Reset()
        {
            _current = null;
        }

        readonly object IEnumerator.Current => Current;

        readonly void IDisposable.Dispose() { }
    }
}
