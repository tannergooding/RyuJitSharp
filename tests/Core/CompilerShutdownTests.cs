// Copyright (c) Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NUnit.Framework;
using static RyuJitSharp.Compiler.MeasurementData.MethodCounts;
using static RyuJitSharp.Globals.CodeSizeStatisticsData;
using static RyuJitSharp.Globals;

namespace RyuJitSharp.UnitTests;

[NonParallelizable]
internal static unsafe class CompilerShutdownTests
{
    private static readonly string[] s_csvConfigurations = ["", "first.csv", "second.csv"];

    [Test]
    public static void AssemblyNameMembershipPreservesOrdinalIgnoreCaseSemantics()
    {
        fixed (byte* names = "First;Second;FIRST\0"u8)
        {
            var assemblyNames = new AssemblyNamesList2(names);

            Assert.That(assemblyNames.IsEmpty, Is.False);
            Assert.That(assemblyNames.IsInList("first"), Is.True);
            Assert.That(assemblyNames.IsInList("SECOND"), Is.True);
            Assert.That(assemblyNames.IsInList("FirstSuffix"), Is.False);
        }

        fixed (byte* emptyNames = ";;\0"u8)
        {
            Assert.That(new AssemblyNamesList2(emptyNames).IsEmpty, Is.True);
        }
    }

    [TestCase(100UL, 200UL, 280UL, 200U, 280U, 80U, 40U)]
    [TestCase(0x100000064UL, 0x1000000C8UL, 0x100000118UL, 100U, 100U, 0U, 0U)]
    [TestCase(1UL, 0x8000000000000000UL, 0x8000000000000000UL, 0U, 0U, 0U, 0U)]
    public static void CodeSizeReportPreservesNativeWidthsAndPercentageArithmetic(
        ulong ilSize, ulong codeSize, ulong totalSize, uint codePercent, uint totalPercent, uint gcIlPercent, uint gcCodePercent)
    {
        if (!Configuration.DISPLAY_SIZES)
        {
            Assert.Ignore("Display-size statistics are disabled in this build.");
        }

        WithState(() => {
            grossVMsize = (nuint)ilSize;
            grossNCsize = (nuint)codeSize;
            totalNCsize = (nuint)totalSize;
            var output = CaptureSizeReport();
            var expected =
                "\n--------------------------------------\n" +
                "Function and GC info size stats\n" +
                "--------------------------------------\n" +
                $"[{unchecked((uint)ilSize),7} VM, {unchecked((uint)codeSize),8} {Target.TgtCpuName,6} {codePercent,4}%] Total (excluding GC info)\n" +
                $"[{unchecked((uint)ilSize),7} VM, {unchecked((uint)totalSize),8} {Target.TgtCpuName,6} {totalPercent,4}%] Total (including GC info)\n" +
                $"\nGC tables   take up {unchecked((uint)(totalSize - codeSize))} bytes " +
                $"({gcIlPercent}% of instr, {gcCodePercent}% of {Target.TgtCpuName,6} code).\n";

            Assert.That(output, Does.Contain(expected));
            Assert.That(output, Does.Contain("\nA total of      1 methods compiled.\n"));
        });
    }

    [TestCase(0U, 100U)]
    [TestCase(100U, 0U)]
    public static void CodeSizeReportRequiresBothInputAndOutput(uint ilSize, uint codeSize)
    {
        if (!Configuration.DISPLAY_SIZES)
        {
            Assert.Ignore("Display-size statistics are disabled in this build.");
        }

        WithState(() => {
            grossVMsize = ilSize;
            grossNCsize = codeSize;
            var output = CaptureSizeReport();

            Assert.That(output, Does.Not.Contain("Function and GC info size stats"));
            Assert.That(output, Does.Contain("\nA total of      1 methods compiled.\n"));
        });
    }

    [Test]
    public static void CodeSizeReportPreservesHeaderMapBreakdownAndMethodCounts()
    {
        if (!Configuration.DISPLAY_SIZES)
        {
            Assert.Ignore("Display-size statistics are disabled in this build.");
        }

        WithState(() => {
            grossVMsize = 100;
            grossNCsize = 200;
            totalNCsize = 280;
            gcHeaderISize = 40;
            gcHeaderNSize = 20;
            gcPtrMapISize = 12;
            gcPtrMapNSize = 8;
            genMethodCnt = 4;
            genMethodICnt = 3;
            genMethodNCnt = 1;
            var output = CaptureSizeReport();

            Assert.That(output, Does.Contain(
                $"\nGC tables   : [     52I,     28N]      80 byt  (80% of IL, 40% of {Target.TgtCpuName}).\n" +
                "GC headers  : [     40I,     20N]      60 byt, [13.3I,20.0N] 15.0 byt/meth\n" +
                "GC ptr maps : [     12I,      8N]      20 byt, [ 4.0I, 8.0N]  5.0 byt/meth\n"));
            Assert.That(output, Does.Contain("\nA total of      4 methods compiled (3 interruptible, 1 non-interruptible).\n"));
        });
    }

    [Test]
    public static void CodeSizeStartupResetsOnlyNativeCodeTotals()
    {
        if (!Configuration.DISPLAY_SIZES)
        {
            Assert.Ignore("Display-size statistics are disabled in this build.");
        }

        WithState(() => {
            grossVMsize = grossNCsize = totalNCsize = 17;
            gcHeaderISize = gcHeaderNSize = gcPtrMapISize = gcPtrMapNSize = 19;
            genMethodICnt = genMethodNCnt = 23;

            Compiler.compStartup();

            Assert.That((grossVMsize, grossNCsize, totalNCsize), Is.EqualTo(((nuint)0, (nuint)0, (nuint)0)));
            Assert.That((gcHeaderISize, gcHeaderNSize, gcPtrMapISize, gcPtrMapNSize),
                Is.EqualTo(((nuint)19, (nuint)19, (nuint)19, (nuint)19)));
            Assert.That((genMethodICnt, genMethodNCnt), Is.EqualTo((23U, 23U)));
        });
    }

    private static string CaptureSizeReport()
    {
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        var previous = s_jitstdout;
        try
        {
            s_jitstdout = writer;
            Compiler.compShutdown();
            writer.Flush();
        }
        finally
        {
            s_jitstdout = previous;
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    [Test]
    public static void FatalCountersPreserveResultsAndReportNativeLabels()
    {
        if (!Configuration.MEASURE_FATAL)
        {
            Assert.Ignore("Fatal counters are disabled for this build.");
        }

        WithState(() => {
            var saved = (Globals.FatalStatisticsData.s_fatalBadCodeCount,
                Globals.FatalStatisticsData.s_fatalNoWayCount,
                Globals.FatalStatisticsData.s_fatalImplLimitationCount,
                Globals.FatalStatisticsData.s_fatalNoMemCount,
                Globals.FatalStatisticsData.s_fatalNoWayAssertBodyCount,
                Globals.FatalStatisticsData.s_fatalNyiCount);
            var savedArgs = TestConfiguration.IsDebug
                ? TestConfiguration.GetFatalNoWayAssertBodyArgsCount()
                : 0;
            using var tls = TestConfiguration.CreateJitTls();
            var previousCompiler = JitTls.Compiler;
            var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
            JitFlags flags = default;
            compiler.opts.jitFlags = &flags;
            JitTls.Compiler = compiler;
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            s_jitstdout = writer;

            try
            {
                Globals.FatalStatisticsData.s_fatalBadCodeCount =
                    Globals.FatalStatisticsData.s_fatalNoWayCount =
                    Globals.FatalStatisticsData.s_fatalImplLimitationCount = 0;
                Globals.FatalStatisticsData.s_fatalNoMemCount =
                    Globals.FatalStatisticsData.s_fatalNoWayAssertBodyCount =
                    Globals.FatalStatisticsData.s_fatalNyiCount = 0;
                if (TestConfiguration.IsDebug)
                {
                    TestConfiguration.SetFatalNoWayAssertBodyArgsCount(0);
                }
                Assert.That(Assert.Throws<FatalJitException>(badCode)?.Result, Is.EqualTo(CorJitResult.CORJIT_BADCODE));
                Assert.That(Assert.Throws<FatalJitException>(noWay)?.Result, Is.EqualTo(CorJitResult.CORJIT_INTERNALERROR));
                Assert.That(Assert.Throws<FatalJitException>(implLimitation)?.Result, Is.EqualTo(CorJitResult.CORJIT_IMPLLIMITATION));
                Assert.That(Assert.Throws<FatalJitException>(NOMEM)?.Result, Is.EqualTo(CorJitResult.CORJIT_OUTOFMEM));
                Assert.That(Assert.Throws<FatalJitException>(noWayAssertBody)?.Result, Is.EqualTo(CorJitResult.CORJIT_RECOVERABLEERROR));
                Assert.That(Assert.Throws<FatalJitException>(() => noWayAssertBody("condition", "a", 1))?.Result,
                    Is.EqualTo(CorJitResult.CORJIT_RECOVERABLEERROR));
                Assert.That(Assert.Throws<FatalJitException>(() => NYIRAW("counted", "a", 1))?.Result,
                    Is.EqualTo(CorJitResult.CORJIT_SKIPPED));
                Compiler.compShutdown();
                writer.Flush();

                var expected =
                    "\n---------------------------------------------------\n" +
                    "Fatal errors stats\n" +
                    "---------------------------------------------------\n" +
                    "   badCode:             1\n" +
                    "   noWay:               1\n" +
                    "   implLimitation:      1\n" +
                    "   NOMEM:               1\n" +
                    "   noWayAssertBody:     2\n";
                if (TestConfiguration.IsDebug)
                {
                    expected += "   noWayAssertBodyArgs: 1\n";
                }
                expected += "   NYI:                 1\n";

                Assert.That(Encoding.UTF8.GetString(output.ToArray()), Does.EndWith(expected));
            }
            finally
            {
                JitTls.Compiler = previousCompiler;
                (Globals.FatalStatisticsData.s_fatalBadCodeCount,
                    Globals.FatalStatisticsData.s_fatalNoWayCount,
                    Globals.FatalStatisticsData.s_fatalImplLimitationCount,
                    Globals.FatalStatisticsData.s_fatalNoMemCount,
                    Globals.FatalStatisticsData.s_fatalNoWayAssertBodyCount,
                    Globals.FatalStatisticsData.s_fatalNyiCount) = saved;
                if (TestConfiguration.IsDebug)
                {
                    TestConfiguration.SetFatalNoWayAssertBodyArgsCount(savedArgs);
                }
            }
        });
    }

    [TestCase(0x7FFFFFFFU, 0x80000000U)]
    [TestCase(uint.MaxValue, 0U)]
    public static void FatalCountersUseUnsignedWrappingAndOutput(uint initial, uint expected)
    {
        if (!Configuration.MEASURE_FATAL)
        {
            Assert.Ignore("Fatal counters are disabled for this build.");
        }

        WithState(() => {
            var saved = Globals.FatalStatisticsData.s_fatalBadCodeCount;
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            s_jitstdout = writer;

            try
            {
                Globals.FatalStatisticsData.s_fatalBadCodeCount = initial;
                _ = Assert.Throws<FatalJitException>(badCode);
                Compiler.compShutdown();
                writer.Flush();

                Assert.That(Globals.FatalStatisticsData.s_fatalBadCodeCount, Is.EqualTo(expected));
                Assert.That(Encoding.UTF8.GetString(output.ToArray()), Does.Contain($"   badCode:             {expected}\n"));
            }
            finally
            {
                Globals.FatalStatisticsData.s_fatalBadCodeCount = saved;
            }
        });
    }
    [Test]
    public static void FatalCountersRemainDisabledWithoutMeasurement()
    {
        if (Configuration.MEASURE_FATAL)
        {
            Assert.Ignore("Fatal counters are enabled for this build.");
        }

        var previous = Globals.FatalStatisticsData.s_fatalBadCodeCount;
        try
        {
            var exception = Assert.Throws<FatalJitException>(badCode);
            Assert.That(exception?.Result, Is.EqualTo(CorJitResult.CORJIT_BADCODE));
            Assert.That(Globals.FatalStatisticsData.s_fatalBadCodeCount, Is.EqualTo(previous));
        }
        finally
        {
            Globals.FatalStatisticsData.s_fatalBadCodeCount = previous;
        }
    }

    [Test]
    public static void ShutdownPrintsBlockStatisticsBeforeRegisteredDumps()
    {
        Assume.That(Configuration.COUNT_BASIC_BLOCKS);

        WithState(() => {
            var entries = ShutdownEntries(null);
            var saved = ((string?, Dumpable?)[])entries.Clone();
            Array.Clear(entries);
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            s_jitstdout = writer;

            try
            {
                _ = new DumpOnShutdown("Registered histogram", new Histogram([1, 0]));
                _ = new DumpOnShutdown("Name only", null);
                _ = new DumpOnShutdown(null, new Histogram([1, 0]));
                Compiler.compShutdown();
                writer.Flush();
                var text = Encoding.UTF8.GetString(output.ToArray());
                var countIndex = text.IndexOf("Basic block count frequency table:", StringComparison.Ordinal);
                var sizeIndex = text.IndexOf("IL method size frequency table", StringComparison.Ordinal);
                var iterationsIndex = text.IndexOf("fgComputeReachabilitySets `while (change)` iterations:", StringComparison.Ordinal);
                var registeredIndex = text.IndexOf("Registered histogram", StringComparison.Ordinal);

                Assert.That(countIndex, Is.GreaterThanOrEqualTo(0));
                Assert.That(sizeIndex, Is.GreaterThan(countIndex));
                Assert.That(iterationsIndex, Is.GreaterThan(sizeIndex));
                Assert.That(registeredIndex, Is.GreaterThan(iterationsIndex));
                Assert.That(text, Does.EndWith(
                    "Registered histogram\n  (no data recorded)\n\nName only\n  (no data recorded)\n\n"));
            }
            finally
            {
                saved.CopyTo(entries, 0);
            }
        });
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_entries")]
    private static extern ref (string? Name, Dumpable? Dumpable)[] ShutdownEntries(DumpOnShutdown? type);

    [Test]
    public static void TimerTerminationUpdatesTheCallersAggregate()
    {
        WithState(() => {
            var compiler = (Compiler)RuntimeHelpers.GetUninitializedObject(typeof(Compiler));
            var timer = new JitTimer(21);
            var summary = new CompTimeSummaryInfo();

            timer.Terminate(compiler, ref summary, includePhases: true);

            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            summary.Print(writer);
            writer.Flush();
            Assert.That(Encoding.UTF8.GetString(output.ToArray()), Does.Contain("Compiled 1 methods."));
        });
    }

    [Test]
    public static void CsvConfigurationPreservesNullEmptyAndReloadedValues()
    {
        WithState(() => {
            Assert.That(Compiler.JitTimeLogCsv, Is.Null);
            foreach (var expected in s_csvConfigurations)
            {
                fixed (byte* value = Encoding.UTF8.GetBytes(expected + "\0"))
                {
                    CsvConfig(ref JitConfig) = value;
                    Assert.That(Compiler.JitTimeLogCsv, Is.EqualTo(expected));
                }
            }
            CsvConfig(ref JitConfig) = null;
            Assert.That(Compiler.JitTimeLogCsv, Is.Null);
        });
    }

    [Test]
    public static void ShutdownDropsAssemblyListsWithoutResettingInitialization()
    {
        WithState(() => {
            fixed (byte* name = "Example\0"u8)
            {
                Compiler.AltJitData.s_pAltJitExcludeAssembliesList = new AssemblyNamesList2(name);
                Compiler.AltJitData.s_pAltJitExcludeAssembliesListInitialized = true;
                if (TestConfiguration.IsDebug)
                {
                    Compiler.DebugData.s_pJitDisasmIncludeAssembliesList =
                        new AssemblyNamesList2(name);
                    Compiler.DebugData.s_pJitDisasmIncludeAssembliesListInitialized = true;
                }
            }

            Compiler.compShutdown();

            Assert.That(Compiler.AltJitData.s_pAltJitExcludeAssembliesList, Is.Null);
            Assert.That(Compiler.AltJitData.s_pAltJitExcludeAssembliesListInitialized, Is.True);
            if (TestConfiguration.IsDebug)
            {
                Assert.That(Compiler.DebugData.s_pJitDisasmIncludeAssembliesList, Is.Null);
                Assert.That(Compiler.DebugData.s_pJitDisasmIncludeAssembliesListInitialized, Is.True);
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void ShutdownClosesCsvEvenWhenSummaryCannotBeOpened(bool canOpenSummary)
    {
        WithState(() => {
            var path = canOpenSummary ? Path.GetTempFileName() : Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "summary.txt");
            using var csvStream = new MemoryStream();
            using var csv = new StreamWriter(csvStream);
            CsvFile(null) = csv;
            var info = new CompTimeInfo(21) { _totalCycles = (ulong)Stopwatch.Frequency };
            CompTimeSummaryInfo.s_compTimeSummary.AddInfo(in info, includePhases: true);
            try
            {
                if (canOpenSummary)
                {
                    File.WriteAllText(path, "existing\n");
                }

                fixed (byte* name = Encoding.UTF8.GetBytes(path + "\0"))
                {
                    TimeLogFile(null) = (nint)name;
                    Compiler.compShutdown();
                }

                Assert.That(csvStream.CanWrite, Is.False);
                if (canOpenSummary)
                {
                    Assert.That(File.ReadAllText(path), Does.StartWith("existing\nJIT Compilation time report:"));
                    Assert.That(File.ReadAllText(path), Does.Contain("Compiled 1 methods."));
                }
                else
                {
                    Assert.That(File.Exists(path), Is.False);
                }
            }
            finally
            {
                if (canOpenSummary)
                {
                    File.Delete(path);
                }
            }
        });
    }

    [Test]
    public static void PublicShutdownFinishesBeforeDisposingOutputAndIsIdempotent()
    {
        WithState(() => {
            var initialized = typeof(CILJit).GetField("s_isJitInitialized", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing JIT initialization state.");
            var previous = initialized.GetValue(null);
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: false);
            s_jitstdout = writer;
            initialized.SetValue(null, true);
            if (TestConfiguration.IsDebug)
            {
                LoopStats(ref JitConfig) = 1;
            }
            try
            {
                var jit = new CILJit();
                jit.ProcessShutdownWork(null);
                Assert.That(initialized.GetValue(null), Is.False);
                if (TestConfiguration.IsDebug)
                {
                    Assert.That(Encoding.UTF8.GetString(output.ToArray()), Does.Contain("Loop hoisting stats\n"));
                }
                var length = output.ToArray().Length;
                jit.ProcessShutdownWork(null);
                Assert.That(output.ToArray().Length, Is.EqualTo(length));
                _ = Assert.Throws<ObjectDisposedException>(() => writer.Write("closed"));
            }
            finally
            {
                initialized.SetValue(null, previous);
            }
        });
    }

    [Test]
    public static void JitStartupInitializesManagedCompilerState()
    {
        WithState(() => {
            var initialized = typeof(CILJit).GetField("s_isJitInitialized", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing JIT initialization state.");
            Assert.That(initialized.GetValue(null), Is.False);

            var previousHost = CILJit.s_jitHost;
            var previousStdout = s_jitstdout;
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            s_jitstdout = writer;

            ICorJitHost.Vtbl vtable = new()
            {
                getIntConfigValue = &GetIntConfigValue,
                getStringConfigValue = &GetStringConfigValue,
                freeStringConfigValue = &FreeStringConfigValue,
            };
            ICorJitHost host = new() { lpVtbl = &vtable };

            var startupMethod = typeof(CILJit).GetMethod("jitStartup", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing JIT startup entry point.");
            var startup = (delegate* unmanaged[Cdecl]<ICorJitHost*, void>)startupMethod.MethodHandle.GetFunctionPointer();

            try
            {
                startup(&host);
                Assert.That(initialized.GetValue(null), Is.True);
            }
            finally
            {
                if ((bool)initialized.GetValue(null)!)
                {
                    new CILJit().ProcessShutdownWork(null);
                }

                JitConfig.destroy(&host);
                CILJit.s_jitHost = previousHost;
                s_jitstdout = previousStdout;
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public static void XmlFooterPrecedesZeroMethodGuardAndFallsBackToStdout(bool canOpenXml)
    {
        Assume.That(TestConfiguration.IsDebug);

        WithState(() => {
            var path = canOpenXml ? Path.GetTempFileName() : Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "inlines.xml");
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            using var csvStream = new MemoryStream();
            using var csv = new StreamWriter(csvStream);
            s_jitstdout = writer;
            CsvFile(null) = csv;
            genMethodCnt = 0;
            XmlHeader = true;
            LoopStats(ref JitConfig) = 1;
            try
            {
                fixed (byte* name = Encoding.UTF8.GetBytes(path + "\0"))
                {
                    XmlFile(ref JitConfig) = name;
                    Compiler.compShutdown();
                }
                writer.Flush();

                Assert.That(XmlHeader, Is.False);
                Assert.That(csvStream.CanWrite, Is.True);
                var text = Encoding.UTF8.GetString(output.ToArray());
                if (canOpenXml)
                {
                    Assert.That(text, Is.Empty);
                    Assert.That(File.ReadAllText(path),
                        Is.EqualTo($"</Methods>{Environment.NewLine}</InlineForest>{Environment.NewLine}"));
                }
                else
                {
                    Assert.That(text, Is.EqualTo("</Methods>\n</InlineForest>\n"));
                }
            }
            finally
            {
                if (canOpenXml)
                {
                    File.Delete(path);
                }
            }
        });
    }

    [TestCase(0, 0)]
    [TestCase(1, 0)]
    [TestCase(0, 1)]
    [TestCase(1, 1)]
    public static void ShutdownSelectsAggregateReportsInNativeOrder(int loops, int locals)
    {
        Assume.That(TestConfiguration.IsDebug);

        WithState(() => {
            LoopStats(ref JitConfig) = loops;
            EnregStats(ref JitConfig) = locals;
            XmlHeader = true;
            using var output = new MemoryStream();
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            s_jitstdout = writer;

            Compiler.compShutdown();
            writer.Flush();

            var text = Encoding.UTF8.GetString(output.ToArray());
            Assert.That(text.Contains("Loop hoisting stats", StringComparison.Ordinal), Is.EqualTo(loops != 0));
            Assert.That(text.Contains("Locals enregistration statistics", StringComparison.Ordinal), Is.EqualTo(locals != 0));
            Assert.That(XmlHeader, Is.True);
            Assert.That(text, Does.Not.Contain("</InlineForest>"));
            if ((loops != 0) && (locals != 0))
            {
                Assert.That(text.IndexOf("Loop hoisting", StringComparison.Ordinal),
                    Is.LessThan(text.IndexOf("Locals enregistration", StringComparison.Ordinal)));
            }
        });
    }

    private static void WithState(Action action)
    {
        var config = JitConfig;
        var stdout = s_jitstdout;
        var csv = CsvFile(null);
        var timeFile = TimeLogFile(null);
        var summary = CompTimeSummaryInfo.s_compTimeSummary;
        var alt = Compiler.AltJitData.s_pAltJitExcludeAssembliesList;
        var altInitialized = Compiler.AltJitData.s_pAltJitExcludeAssembliesListInitialized;
        var methodCount = genMethodCnt;
        genMethodCnt = 1;
        (nuint GrossVMsize, nuint GrossNCsize, nuint TotalNCsize, nuint GCHeaderISize, nuint GCHeaderNSize,
            nuint GCPtrMapISize, nuint GCPtrMapNSize, uint Interruptible, uint NonInterruptible) sizeStatistics = default;
        if (Configuration.DISPLAY_SIZES)
        {
            sizeStatistics = (grossVMsize, grossNCsize, totalNCsize, gcHeaderISize, gcHeaderNSize,
                gcPtrMapISize, gcPtrMapNSize, genMethodICnt, genMethodNCnt);
            grossVMsize = grossNCsize = totalNCsize = gcHeaderISize = gcHeaderNSize = gcPtrMapISize = gcPtrMapNSize = 0;
            genMethodICnt = genMethodNCnt = 0;
        }
        var dump = TestConfiguration.IsDebug
            ? Compiler.DebugData.s_pJitDisasmIncludeAssembliesList
            : null;
        var dumpInitialized = TestConfiguration.IsDebug &&
            Compiler.DebugData.s_pJitDisasmIncludeAssembliesListInitialized;
        var xmlHeader = TestConfiguration.IsDebug && XmlHeader;
        if (TestConfiguration.IsDebug)
        {
            XmlHeader = false;
        }
        JitConfig = new JitConfigValues();
        CsvFile(null) = null;
        TimeLogFile(null) = 0;
        CompTimeSummaryInfo.s_compTimeSummary = default;
        try
        {
            action();
        }
        finally
        {
            JitConfig = config;
            s_jitstdout = stdout;
            CsvFile(null) = csv;
            TimeLogFile(null) = timeFile;
            CompTimeSummaryInfo.s_compTimeSummary = summary;
            Compiler.AltJitData.s_pAltJitExcludeAssembliesList = alt;
            Compiler.AltJitData.s_pAltJitExcludeAssembliesListInitialized = altInitialized;
            genMethodCnt = methodCount;
            if (Configuration.DISPLAY_SIZES)
            {
                (grossVMsize, grossNCsize, totalNCsize, gcHeaderISize, gcHeaderNSize,
                    gcPtrMapISize, gcPtrMapNSize, genMethodICnt, genMethodNCnt) = sizeStatistics;
            }
            if (TestConfiguration.IsDebug)
            {
                Compiler.DebugData.s_pJitDisasmIncludeAssembliesList = dump;
                Compiler.DebugData.s_pJitDisasmIncludeAssembliesListInitialized = dumpInitialized;
                XmlHeader = xmlHeader;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetIntConfigValue(ICorJitHost* host, byte* name, int defaultValue) => defaultValue;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static byte* GetStringConfigValue(ICorJitHost* host, byte* name) => null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void FreeStringConfigValue(ICorJitHost* host, byte* value)
    {
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_csvFile")]
    private static extern ref StreamWriter? CsvFile(JitTimer? timer);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "compJitTimeLogFilename")]
    private static extern ref nint TimeLogFile(Compiler? compiler);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_jitTimeLogCsv")]
    private static extern ref byte* CsvConfig(ref JitConfigValues config);

    private static FieldInfo XmlHeaderField =>
        typeof(Compiler.DebugData.InlineXmlDumpData)
            .GetField("HasDumpedXmlHeader", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing XML dump header state.");

    private static bool XmlHeader
    {
        get
        {
            return (bool)XmlHeaderField.GetValue(null)!;
        }
        set
        {
            XmlHeaderField.SetValue(null, value);
        }
    }

    private static ref byte* XmlFile(ref JitConfigValues config)
        => ref TestConfiguration.GetJitConfigDebugDataForWrite(ref config)._jitInlineDumpXmlFile;

    private static ref int LoopStats(ref JitConfigValues config)
        => ref TestConfiguration.GetJitConfigDebugDataForWrite(ref config)._displayLoopHoistStats;

    private static ref int EnregStats(ref JitConfigValues config)
        => ref TestConfiguration.GetJitConfigDebugDataForWrite(ref config)._jitEnregStats;

}
