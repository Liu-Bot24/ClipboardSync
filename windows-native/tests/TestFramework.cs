using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public sealed class AssertionFailedException : Exception
{
    public AssertionFailedException(string message) : base(message)
    {
    }
}

public static class AssertEx
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
        {
            throw new AssertionFailedException(message ?? "Expected True, got False.");
        }
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
        {
            throw new AssertionFailedException(message ?? "Expected False, got True.");
        }
    }

    public static void Null(object? value, string? message = null)
    {
        if (value != null)
        {
            throw new AssertionFailedException(message ?? $"Expected null, got <{value}>.");
        }
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value == null)
        {
            throw new AssertionFailedException(message ?? "Expected non-null value, got null.");
        }
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new AssertionFailedException(
                (message != null ? message + " — " : string.Empty) +
                $"Expected: <{FormatValue(expected)}>, Actual: <{FormatValue(actual)}>");
        }
    }

    public static void NotEqual<T>(T notExpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
        {
            throw new AssertionFailedException(
                (message != null ? message + " — " : string.Empty) +
                $"Expected value different from <{FormatValue(notExpected)}>.");
        }
    }

    public static void SequenceEqual<T>(IReadOnlyList<T>? expected, IReadOnlyList<T>? actual, string? message = null)
    {
        if (ReferenceEquals(expected, actual)) return;
        if (expected == null || actual == null)
        {
            throw new AssertionFailedException(
                (message != null ? message + " — " : string.Empty) +
                $"Expected list: <{FormatList(expected)}>, Actual list: <{FormatList(actual)}>");
        }
        if (expected.Count != actual.Count)
        {
            throw new AssertionFailedException(
                (message != null ? message + " — " : string.Empty) +
                $"Sequence count mismatch ({expected.Count} != {actual.Count}). Expected: [{FormatList(expected)}], Actual: [{FormatList(actual)}]");
        }
        for (int i = 0; i < expected.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(expected[i], actual[i]))
            {
                throw new AssertionFailedException(
                    (message != null ? message + " — " : string.Empty) +
                    $"Mismatch at index {i}: Expected <{FormatValue(expected[i])}>, Actual <{FormatValue(actual[i])}>. Full actual: [{FormatList(actual)}]");
            }
        }
    }

    public static void Contains(string expectedSubstring, string? actual, string? message = null)
    {
        if (actual == null || actual.IndexOf(expectedSubstring, StringComparison.Ordinal) < 0)
        {
            throw new AssertionFailedException(
                (message != null ? message + " — " : string.Empty) +
                $"Expected <{actual}> to contain substring <{expectedSubstring}>.");
        }
    }

    public static void DoesNotContain(string forbiddenSubstring, string? actual, string? message = null)
    {
        if (actual != null && actual.IndexOf(forbiddenSubstring, StringComparison.Ordinal) >= 0)
        {
            throw new AssertionFailedException(
                (message != null ? message + " — " : string.Empty) +
                $"Expected <{actual}> NOT to contain substring <{forbiddenSubstring}>.");
        }
    }

    public static TException Throws<TException>(Action action, string? messageContain = null)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            if (messageContain != null && ex.Message.IndexOf(messageContain, StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new AssertionFailedException($"Exception message <{ex.Message}> did not contain <{messageContain}>.");
            }
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionFailedException($"Expected exception {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertionFailedException($"Expected exception {typeof(TException).Name}, but no exception was thrown.");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string? messageContain = null)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            if (messageContain != null && ex.Message.IndexOf(messageContain, StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new AssertionFailedException($"Exception message <{ex.Message}> did not contain <{messageContain}>.");
            }
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionFailedException($"Expected exception {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertionFailedException($"Expected exception {typeof(TException).Name}, but no exception was thrown.");
    }

    private static string FormatValue<T>(T val) => val == null ? "null" : val.ToString() ?? string.Empty;

    private static string FormatList<T>(IReadOnlyList<T>? list)
    {
        if (list == null) return "null";
        var parts = new string[list.Count];
        for (int i = 0; i < list.Count; i++) parts[i] = FormatValue(list[i]);
        return string.Join(", ", parts);
    }
}

public sealed class ManualTimerScheduler : ITimerScheduler
{
    private sealed class Entry : ITimerHandle
    {
        public long Id { get; init; }
        public long DueAtMs { get; set; }
        public int? PeriodMs { get; init; }
        public required Action Callback { get; init; }
        public bool Cancelled { get; private set; }

        public void Cancel() => Cancelled = true;
        public void Dispose() => Cancel();
    }

    private readonly List<Entry> _entries = new();
    private long _nextId = 1;

    public long NowMs { get; set; } = 1_000;
    public List<Action> QueuedCallbacks { get; } = new();
    public bool RecordQueuedCallbacksOnly { get; set; }

    public int ActiveCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!_entries[i].Cancelled) count++;
            }
            return count;
        }
    }

    public ITimerHandle ScheduleOnce(int delayMs, Action callback)
    {
        var entry = new Entry
        {
            Id = _nextId++,
            DueAtMs = NowMs + Math.Max(0, delayMs),
            PeriodMs = null,
            Callback = callback
        };
        _entries.Add(entry);
        if (RecordQueuedCallbacksOnly)
        {
            QueuedCallbacks.Add(() =>
            {
                if (!entry.Cancelled)
                {
                    entry.Cancel();
                    callback();
                }
            });
        }
        return entry;
    }

    public ITimerHandle SchedulePeriodic(int intervalMs, Action callback)
    {
        int period = Math.Max(1, intervalMs);
        var entry = new Entry
        {
            Id = _nextId++,
            DueAtMs = NowMs + period,
            PeriodMs = period,
            Callback = callback
        };
        _entries.Add(entry);
        return entry;
    }

    public void AdvanceBy(long deltaMs)
    {
        long target = NowMs + Math.Max(0, deltaMs);
        while (true)
        {
            Entry? next = null;
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e.Cancelled || e.DueAtMs > target) continue;
                if (next == null || e.DueAtMs < next.DueAtMs || (e.DueAtMs == next.DueAtMs && e.Id < next.Id))
                {
                    next = e;
                }
            }

            if (next == null)
            {
                break;
            }

            NowMs = next.DueAtMs;
            if (next.PeriodMs.HasValue)
            {
                next.DueAtMs = NowMs + next.PeriodMs.Value;
            }
            else
            {
                next.Cancel();
            }

            next.Callback();
        }

        NowMs = target;
        _entries.RemoveAll(e => e.Cancelled);
    }

    public void RunAllDueOneShotTimers()
    {
        var snapshot = QueuedCallbacks.ToArray();
        QueuedCallbacks.Clear();
        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i]();
        }
    }
}

public sealed class TempSandboxDir : IDisposable
{
    public TempSandboxDir(string prefix = "clipboardsync-native-test-")
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(string relative) => System.IO.Path.Combine(Path, relative);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup in temp dir.
        }
    }
}

public sealed record TestCaseEntry(string Suite, string Name, bool IsPortedJs, bool IsIntegration, Func<Task> Body);

public sealed class TestRegistry
{
    private readonly List<TestCaseEntry> _cases = new();

    public IReadOnlyList<TestCaseEntry> Cases => _cases;

    public void AddPorted(string suite, string jsTitle, Action body)
    {
        _cases.Add(new TestCaseEntry(suite, jsTitle, IsPortedJs: true, IsIntegration: false, () =>
        {
            body();
            return Task.CompletedTask;
        }));
    }

    public void AddPortedAsync(string suite, string jsTitle, Func<Task> body)
    {
        _cases.Add(new TestCaseEntry(suite, jsTitle, IsPortedJs: true, IsIntegration: false, body));
    }

    public void AddNative(string suite, string title, Action body)
    {
        _cases.Add(new TestCaseEntry(suite, title, IsPortedJs: false, IsIntegration: false, () =>
        {
            body();
            return Task.CompletedTask;
        }));
    }

    public void AddNativeAsync(string suite, string title, Func<Task> body)
    {
        _cases.Add(new TestCaseEntry(suite, title, IsPortedJs: false, IsIntegration: false, body));
    }

    public void AddIntegrationAsync(string suite, string title, Func<Task> body)
    {
        _cases.Add(new TestCaseEntry(suite, title, IsPortedJs: false, IsIntegration: true, body));
    }
}

internal static class TestRunnerProgram
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);

        if (args.Length == 1 && args[0] == "--qualification-driver")
            return QualificationDriver.RunAsync().GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--qualification-clipboard")
            return QualificationDriver.RunClipboardWorker(args[1]);
        if (args.Length == 2 && args[0] == "--panel-worker")
            return PanelVisibilityTests.RunWorker(args[1]);

        if (args.Length > 0 && args[0] == "--isolated-station-host")
        {
            return IsolatedWindowStationLauncher.RunHostMain();
        }

        if (args.Length > 0 && args[0] == "--isolated-clipboard-worker")
        {
            return LoopbackAndClipboardIntegrationTests.RunIsolatedWindowStationWorkerMain();
        }

        if (args.Length > 0 && args[0] == "--isolated-station-probe")
        {
            string station = IsolatedWindowStationLauncher.GetCurrentProcessStationName();
            if (!LoopbackAndClipboardIntegrationTests.IsExpectedDesktop(station, IsolatedWindowStationLauncher.GetCurrentThreadDesktopName()))
                return 2;
            Console.WriteLine(station);
            Console.Out.Flush();
            if (args.Length > 1 && args[1] == "wait") System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
            return 0;
        }

        bool includeIntegration = false;
        string? filter = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--integration")
            {
                includeIntegration = true;
            }
            else if (filter == null)
            {
                filter = args[i];
            }
        }

        var registry = new TestRegistry();

        ProtocolAndJsonTests.Register(registry);
        PolicyAndReceivePolicyTests.Register(registry);
        LoopGuardAndSourceTests.Register(registry);
        HubClientTests.Register(registry);
        ConfigAndStateTests.Register(registry);
        SyncServicePortedTests.Register(registry);
        AuditAndCombinationTests.Register(registry);
        PlatformUnitTests.Register(registry);
        UiUnitTests.Register(registry);
        PanelVisibilityTests.Register(registry);
        LoopbackAndClipboardIntegrationTests.Register(registry);

        int total = 0;
        int passed = 0;
        int portedCount = 0;
        int nativeCount = 0;
        int integrationCount = 0;
        var failures = new List<(TestCaseEntry Test, Exception Error)>();
        var sw = Stopwatch.StartNew();

        foreach (var tc in registry.Cases)
        {
            if (tc.IsIntegration && !includeIntegration)
            {
                continue;
            }
            if (filter != null
                && tc.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                && tc.Suite.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            total++;
            if (tc.IsIntegration) integrationCount++;
            else if (tc.IsPortedJs) portedCount++;
            else nativeCount++;

            try
            {
                tc.Body().GetAwaiter().GetResult();
                passed++;
            }
            catch (Exception ex)
            {
                failures.Add((tc, ex));
                Console.WriteLine($"[FAIL] [{tc.Suite}] {tc.Name}");
                Console.WriteLine($"       {ex.GetType().Name}: {ex.Message}");
            }
        }

        sw.Stop();
        Console.WriteLine("------------------------------------------------------------");
        Console.WriteLine($"Tests run: {total} (Ported JS: {portedCount}, Native Unit: {nativeCount}, Integration: {integrationCount})");
        Console.WriteLine($"Passed:    {passed}");
        Console.WriteLine($"Failed:    {failures.Count}");
        Console.WriteLine($"Elapsed:   {sw.ElapsedMilliseconds} ms");
        Console.WriteLine("------------------------------------------------------------");

        if (failures.Count > 0)
        {
            for (int i = 0; i < failures.Count; i++)
            {
                var (tc, err) = failures[i];
                Console.WriteLine($"{i + 1}) [{tc.Suite}] {tc.Name}");
                Console.WriteLine(err.ToString());
            }
            return 1;
        }
        return 0;
    }
}
