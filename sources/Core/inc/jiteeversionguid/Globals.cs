// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;

namespace RyuJitSharp;

public partial class Globals
{
    // C31FBC28-2E59-4770-B836-61C690978DC2
    public static readonly Guid JITEEVersionIdentifier = new Guid(
        0xC31FBC28,
        0x2E59,
        0x4770,
        0xB8, 0x36, 0x61, 0xC6, 0x90, 0x97, 0x8D, 0xC2
    );
}
