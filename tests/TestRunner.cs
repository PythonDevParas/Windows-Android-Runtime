using WAR.Tests.ApkValidation;
using WAR.Tests.Compatibility;
using WAR.Tests.Installation;
using WAR.Tests.Ipc;
using WAR.Tests.Runtime;
using WAR.Tests.Updater;
using WAR.Tests.Wnr;

namespace WAR.Tests;

internal static class TestRunner
{
    private static async Task<int> Main()
    {
        Console.WriteLine("================================================");
        Console.WriteLine("  Win-Android Runtime (WAR) Verification Suite  ");
        Console.WriteLine("================================================");

        var suites = new (string Name, Func<Task> Run)[]
        {
            ("APK Validation & AXML", () => { ApkValidationTests.RunAll(); return Task.CompletedTask; }),
            ("Native Helpers & Runtime Adapter (ADB Wire)", RuntimeAdapterTests.RunAllAsync),
            ("WAR 1.1 Compatibility, Performance & Diagnostics", CompatibilityEngineTests.RunAllAsync),
            ("WAR-ACL (Android OS Compatibility Layer)", AclTests.RunAllAsync),
            ("WAR Native Runtime (WNR Experimental)", WnrTests.RunAllAsync),
            ("WAR Updater (index.html & update.bat)", UpdateManagerTests.RunAllAsync),
            ("AI Keymapping (F1 Screenshot & DPAPI)", AiKeymapTests.RunAllAsync),
            ("FPS Booster & Bottleneck Diagnostics", FpsBoosterTests.RunAllAsync),
            ("Installation Workflow & Cancellation", InstallManagerTests.RunAllAsync),
            ("Named Pipe IPC (C# <-> Python)", IpcTests.RunAllAsync),
        };

        int failed = 0;
        foreach (var (name, run) in suites)
        {
            Console.WriteLine($"\n--- Suite: {name} ---");
            try
            {
                await run();
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
        }

        Console.WriteLine($"\nSummary: {suites.Length - failed}/{suites.Length} suites passed.");
        return failed == 0 ? 0 : 1;
    }

    internal static void AssertTrue(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    internal static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed ({message}): expected '{expected}', got '{actual}'.");
    }
}
