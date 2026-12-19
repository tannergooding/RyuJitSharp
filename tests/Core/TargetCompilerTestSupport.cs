// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Runtime.CompilerServices;

namespace RyuJitSharp.UnitTests;

internal static unsafe class TargetCompilerTestSupport
{
    public static void WithCompiler(Action<Compiler> action)
    {
        using var tls = TestConfiguration.CreateJitTls();
        var previous = JitTls.Compiler;
        var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
        JitFlags flags = default;
        compiler.opts.jitFlags = &flags;
        compiler.SetMinOpts(false);
        compiler.lvaTable = [
            new LclVarDsc { Type = var_types.TYP_INT },
            new LclVarDsc { Type = var_types.TYP_INT },
            new LclVarDsc { Type = var_types.TYP_INT },
        ];
        compiler.lvaCount = 3;
        compiler.compHndBBtab = [];
        compiler.fgNodeThreading = NodeThreading.None;
        compiler.fgPredsComputed = true;
        compiler.fgPgoConsistent = true;
        JitTls.Compiler = compiler;
        compiler.codeGen = new CodeGen(compiler);

        try
        {
            action(compiler);
        }
        finally
        {
            JitTls.Compiler = previous;
        }
    }
}
