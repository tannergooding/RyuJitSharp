// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Globals
{
    // A36D3228-2DD6-4D15-8351-CEC9103271B9
    public static readonly Guid JITEEVersionIdentifier = new Guid(
        0xA36D3228,
        0x2DD6,
        0x4D15,
        0x83, 0x51, 0xCE, 0xC9, 0x10, 0x32, 0x71, 0xB9
    );
}
