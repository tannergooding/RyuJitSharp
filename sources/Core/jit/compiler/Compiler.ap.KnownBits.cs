using System.Collections.Generic;

namespace RyuJitSharp;

public partial class Compiler
{
    internal Dictionary<ValueNum, KnownBits>? optKnownBitsPhiCache;
}
