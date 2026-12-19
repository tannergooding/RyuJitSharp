// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System.Runtime.CompilerServices;
using NUnit.Framework;
using static RyuJitSharp.var_types;

namespace RyuJitSharp.UnitTests;

internal static class PhysicalPromotionTargetTests
{
    [Test]
    public static void EightByteRemainderHonorsLongDecompositionTarget()
    {
        TargetCompilerTestSupport.WithCompiler(compiler => {
            var layout = new ClassLayout(8);
            compiler.lvaTable[0].Type = TYP_STRUCT;
            compiler.lvaTable[0].Layout = layout;
            compiler.lvaTable[1].Type = TYP_STRUCT;
            compiler.lvaTable[1].Layout = layout;

            var aggregateMap = new Compiler.PhysicalPromotionAggregateInfoMap(compiler.lvaCount);
            var aggregate = new Compiler.PhysicalPromotionAggregateInfo(0);
            aggregateMap.Add(aggregate);
            var liveness = new Compiler.PhysicalPromotionLiveness(compiler, aggregateMap);
            var dfs = new FlowGraphDfsTree(compiler, [], 0, false, false);
            var replacer = new Compiler.PhysicalPromotionReplaceVisitor(compiler, aggregateMap, liveness, dfs);
            replacer.PrepareReadBacks();

            var source = compiler.gtNewLclvNode(TYP_STRUCT, 1);
            var store = compiler.gtNewStoreLclVarNode(0, source);
            var plan = new Compiler.PhysicalPromotionDecompositionPlan(
                compiler, replacer, aggregateMap, liveness, store, source, false, false);

            var strategy = plan.DetermineRemainderStrategy(default);
            if (Configuration.LOWER_DECOMPOSE_LONGS)
            {
                Assert.That(strategy.Kind,
                    Is.EqualTo(Compiler.PhysicalPromotionDecompositionPlan.RemainderKind.FullBlock));
            }
            else
            {
                Assert.That(strategy.Kind,
                    Is.EqualTo(Compiler.PhysicalPromotionDecompositionPlan.RemainderKind.Primitive));
                Assert.That(strategy.Type, Is.EqualTo(TYP_LONG));
            }
        });
    }
}
