// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System.Globalization;
using System.IO;

namespace RyuJitSharp;

public sealed partial class LinearScan
{
    public void dumpLsraStatsSummary(StreamWriter streamWriter)
    {
        var sumStats = new uint[(int)LsraStat.STAT_FREE_OR_CHEAPER_SPILL];
        var weightedStats = new double[(int)LsraStat.STAT_FREE_OR_CHEAPER_SPILL];
        var blockInfo = _blockInfo;
        if (blockInfo is null)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.LSRAStatisticsRequireInitializedBlockInformation);
            return;
        }
        var blockStats = _blockStats;
        if (blockStats is null)
        {
            FatalJitException.ThrowFatalJitException(FatalJitErrorCode.LSRAStatisticsAreNotEnabled);
            return;
        }

        for (var index = 0; index < sumStats.Length; index++)
        {
            var nullableStat = blockStats[0]?[index];
            if (nullableStat is null)
            {
                FatalJitException.ThrowFatalJitException(FatalJitErrorCode.EntryBlockHasNoLSRAStatistics);
                return;
            }
            var stat = nullableStat.Value;
            sumStats[index] = unchecked(sumStats[index] + stat);
            weightedStats[index] += stat * blockInfo[0].weight;
        }

        foreach (var block in _compiler.Blocks)
        {
            if ((uint)block.bbNum > _bbNumMaxBeforeResolution)
            {
                continue;
            }

            var stats = blockStats[block.bbNum];
            if (stats is null)
            {
                FatalJitException.ThrowFatalJitException(FatalJitErrorCode.PreResolutionBlockHasNoLSRAStatistics);
                return;
            }
            for (var index = 0; index < sumStats.Length; index++)
            {
                var stat = stats[index];
                sumStats[index] = unchecked(sumStats[index] + stat);
                weightedStats[index] += stat * block.bbWeight;
            }
        }

        for (var index = 0; index < sumStats.Length; index++)
        {
            var name = getStatName((uint)index);
            streamWriter.Write(", ");
            streamWriter.Write(name);
            streamWriter.Write(' ');
            streamWriter.Write(sumStats[index].ToString(CultureInfo.InvariantCulture));
            streamWriter.Write(' ');
            streamWriter.Write(name);
            streamWriter.Write("Wt ");
            streamWriter.Write(weightedStats[index].ToString("F6", CultureInfo.InvariantCulture));
        }
    }
}
