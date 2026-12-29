using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;
using Microsoft.Win32.SafeHandles;

namespace ClipboardSync.Tests;

public sealed record IsolatedProcessRunResult(
    int ExitCode,
    bool TimedOut,
    string StdOut,
    string StdErr);

/// <summary>
/// Reusable isolated WindowStation + Desktop process launcher modeled on native-win-prototype/EvaluationBridge.cs (lines 185-215).
///
/// Why two-process launch is required on Windows 10/11:
/// - A thread started with ApartmentState.STA initializes OLE STA (OleMainThreadWndClass) before user code runs,
///   causing SetThreadDesktop to fail with ERROR_BUSY (170).
/// - Conversely, an un-marked thread is initialized by the CLR as MTA, causing subsequent OleInitialize / WinForms
///   clipboard calls to fail with RPC_E_CHANGED_MODE.
///
/// Solution:
/// 1) A dedicated non-STA host process (`--isolated-station-host`) creates a brand-new per-logon non-interactive
///    WindowStation (`!= WinSta0`) and Desktop, plus a `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` Job Object.
/// 2) Target worker / app processes (both `--isolated-clipboard-worker` in Round 3/4 and full `ClipboardSync.exe` in Round 5)
///    are launched via `CreateProcessW` with `STARTUPINFO.lpDesktop = "<station>\\<desktop>"` (`CREATE_SUSPENDED`),
///    assigned to the Job Object, and resumed so their STA threads start natively inside the isolated station/desktop
///    from instruction zero without ever calling `SetThreadDesktop`.
/// </summary>
public sealed class IsolatedWindowStationSession : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Process _hostProcess;
    private readonly IntPtr _outerJobHandle;
    private readonly SemaphoreSlim _rpcLock = new(1, 1);
    private bool _disposed;

    private IsolatedWindowStationSession(
        Process hostProcess,
        IntPtr outerJobHandle,
        string stationName,
        string desktopName,
        int hostPid)
    {
        _hostProcess = hostProcess;
        _outerJobHandle = outerJobHandle;
        StationName = stationName;
        DesktopName = desktopName;
        HostPid = hostPid;
    }

    public string StationName { get; }
    public string DesktopName { get; }
    public int HostPid { get; }

    public static async Task<IsolatedWindowStationSession> StartAsync(
        string? hostExecutablePath = null,
        int startupTimeoutMs = 10_000)
    {
        string exe = hostExecutablePath ?? Process.GetCurrentProcess().MainModule!.FileName!;
        IntPtr outerJob = IsolatedWindowStationLauncher.CreateKillOnCloseJob();
        Process? proc = null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--isolated-station-host",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom
            };
            psi.EnvironmentVariables["CLIPBOARD_SYNC_DISABLE_AUTO_LAUNCH"] = "1";

            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start isolated station host process.");
            IsolatedWindowStationLauncher.AssignToJob(outerJob, proc.Handle);

            var readReadyTask = proc.StandardOutput.ReadLineAsync();
            var completed = await Task.WhenAny(readReadyTask, Task.Delay(startupTimeoutMs)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, readReadyTask))
            {
                throw new TimeoutException("Isolated WindowStation host timed out during startup.");
            }

            string? readyLine = await readReadyTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(readyLine))
            {
                string err = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Isolated WindowStation host exited before ready. STDERR: {err.Trim()}");
            }

            var obj = JsonLite.ParseObject(readyLine!);
            if (obj.GetBoolOrNull("ok") != true)
            {
                string errMsg = obj.GetStringOrNull("error") ?? readyLine!;
                throw new InvalidOperationException($"Isolated WindowStation host failed to initialize: {errMsg}");
            }

            string station = obj.GetStringOrNull("station") ?? string.Empty;
            string desktop = obj.GetStringOrNull("desktop") ?? string.Empty;
            int hostPid = obj.GetIntOrNull("hostPid") ?? proc.Id;

            if (string.IsNullOrEmpty(station) || station.Equals("WinSta0", StringComparison.OrdinalIgnoreCase) ||
                !desktop.StartsWith("ClipboardSyncIso-", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Host reported unsafe WindowStation '{station}'.");
            }

            return new IsolatedWindowStationSession(proc, outerJob, station, desktop, hostPid);
        }
        catch
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
                proc.Dispose();
            }
            if (outerJob != IntPtr.Zero)
            {
                IsolatedWindowStationLauncher.CloseHandleNative(outerJob);
            }
            throw;
        }
    }

    public async Task<IsolatedProcessRunResult> RunProcessToCompletionAsync(
        string executablePath,
        string? arguments = null,
        int timeoutMs = 20_000,
        IReadOnlyDictionary<string, string?>? envOverrides = null,
        string? workingDirectory = null,
        bool startHidden = false)
    {
        var req = new JsonObject();
        req.Set("command", JsonValue.FromString("run"));
        req.Set("exe", JsonValue.FromString(executablePath));
        req.Set("args", JsonValue.FromString(arguments ?? string.Empty));
        req.Set("timeoutMs", JsonValue.FromNumber(timeoutMs));
        if (startHidden) req.Set("startHidden", JsonValue.FromBool(true));
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            req.Set("workDir", JsonValue.FromString(workingDirectory!));
        }
        if (envOverrides != null && envOverrides.Count > 0)
        {
            var envObj = new JsonObject();
            foreach (var kv in envOverrides)
            {
                envObj.Set(kv.Key, JsonValue.FromString(kv.Value));
            }
            req.Set("env", JsonValue.FromObject(envObj));
        }

        var resp = await SendCommandAsync(req, Math.Max(500, timeoutMs) + 5_000).ConfigureAwait(false);
        return new IsolatedProcessRunResult(
            ExitCode: resp.GetIntOrNull("exitCode") ?? -1,
            TimedOut: resp.GetBoolOrNull("timedOut") == true,
            StdOut: resp.GetStringOrNull("stdout") ?? string.Empty,
            StdErr: resp.GetStringOrNull("stderr") ?? string.Empty);
    }

    public async Task<int> SpawnBackgroundProcessAsync(
        string executablePath,
        string? arguments = null,
        IReadOnlyDictionary<string, string?>? envOverrides = null,
        string? workingDirectory = null)
    {
        var req = new JsonObject();
        req.Set("command", JsonValue.FromString("spawn"));
        req.Set("exe", JsonValue.FromString(executablePath));
        req.Set("args", JsonValue.FromString(arguments ?? string.Empty));
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            req.Set("workDir", JsonValue.FromString(workingDirectory!));
        }
        if (envOverrides != null && envOverrides.Count > 0)
        {
            var envObj = new JsonObject();
            foreach (var kv in envOverrides)
            {
                envObj.Set(kv.Key, JsonValue.FromString(kv.Value));
            }
            req.Set("env", JsonValue.FromObject(envObj));
        }

        var resp = await SendCommandAsync(req, 10_000).ConfigureAwait(false);
        return resp.GetIntOrNull("pid") ?? throw new InvalidOperationException("Host did not return spawned PID.");
    }

    public async Task KillProcessAsync(int pid)
    {
        var req = new JsonObject();
        req.Set("command", JsonValue.FromString("kill"));
        req.Set("pid", JsonValue.FromNumber(pid));
        await SendCommandAsync(req, 5_000).ConfigureAwait(false);
    }

    public Task<JsonObject> SampleJobAsync(int pid)
    {
        var request = new JsonObject();
        request.Set("command", JsonValue.FromString("sample"));
        request.Set("pid", JsonValue.FromNumber(pid));
        return SendCommandAsync(request, 5_000);
    }

    private async Task<JsonObject> SendCommandAsync(JsonObject request, int rpcTimeoutMs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(IsolatedWindowStationSession));

        await _rpcLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string payload = JsonLite.SerializeObject(request, indented: false);
            await _hostProcess.StandardInput.WriteLineAsync(payload).ConfigureAwait(false);
            await _hostProcess.StandardInput.FlushAsync().ConfigureAwait(false);

            var readTask = _hostProcess.StandardOutput.ReadLineAsync();
            var completed = await Task.WhenAny(readTask, Task.Delay(rpcTimeoutMs)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, readTask))
            {
                // The reply cannot be recovered without losing request/response alignment.
                CloseSession(graceful: false);
                throw new TimeoutException($"Isolated host RPC '{request.GetStringOrNull("command")}' timed out.");
            }

            string? line = await readTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                string stderr = await _hostProcess.StandardError.ReadToEndAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"Isolated host closed stream unexpectedly. STDERR: {stderr.Trim()}");
            }

            var resp = JsonLite.ParseObject(line!);
            if (resp.GetBoolOrNull("ok") != true)
            {
                throw new InvalidOperationException(resp.GetStringOrNull("error") ?? "Isolated host command failed.");
            }
            return resp;
        }
        finally
        {
            _rpcLock.Release();
        }
    }

    public void Dispose() => CloseSession(graceful: true);

    private void CloseSession(bool graceful)
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (graceful && !_hostProcess.HasExited)
            {
                var shutdown = new JsonObject();
                shutdown.Set("command", JsonValue.FromString("shutdown"));
                _hostProcess.StandardInput.WriteLine(JsonLite.SerializeObject(shutdown));
                _hostProcess.StandardInput.Flush();
                _hostProcess.StandardInput.Close();
                _hostProcess.WaitForExit(1_500);
            }
        }
        catch
        {
            // Closing outerJobHandle below guarantees immediate kernel termination of the entire process tree.
        }

        if (_outerJobHandle != IntPtr.Zero)
        {
            IsolatedWindowStationLauncher.CloseHandleNative(_outerJobHandle);
        }

        try
        {
            if (!_hostProcess.HasExited)
            {
                _hostProcess.Kill();
            }
        }
        catch { }

        _hostProcess.Dispose();
    }
}

public static class IsolatedWindowStationLauncher
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const uint MAXIMUM_ALLOWED = 0x02000000u;
    private const uint CREATE_SUSPENDED = 0x00000004u;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400u;
    private const uint CREATE_NO_WINDOW = 0x08000000u;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001u;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000u;
    private const uint WAIT_OBJECT_0 = 0x00000000u;

    /// <summary>
    /// Entrypoint for `--isolated-station-host`. Must run on a non-STA process Main!
    /// </summary>
    public static int RunHostMain()
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        IntPtr hStation = IntPtr.Zero;
        IntPtr hDesktop = IntPtr.Zero;
        var backgroundJobs = new Dictionary<int, IntPtr>();

        using var stationLease = new Mutex(false, @"Local\ClipboardSync.Native.IsolatedTestStation");
        bool leased = false;
        try
        {
            // An unnamed station is allocated by Windows for this logon. Its
            // clipboard is station-wide, so serialize independent harnesses.
            try { leased = stationLease.WaitOne(5_000); }
            catch (AbandonedMutexException) { leased = true; }
            if (!leased) throw new TimeoutException("Another isolated station harness holds the clipboard.");
            hStation = CreateWindowStation(null, 0, MAXIMUM_ALLOWED, IntPtr.Zero);
            if (hStation == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateWindowStation failed with Win32 error {err}.");
            }
            if (!SetProcessWindowStation(hStation))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"SetProcessWindowStation failed with Win32 error {err}.");
            }

            string stationName = GetCurrentProcessStationName();
            if (string.IsNullOrEmpty(stationName) || stationName.Equals("WinSta0", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing to host isolated session on interactive station '{stationName}'.");
            }

            string desktopName = "ClipboardSyncIso-" + Guid.NewGuid().ToString("N");
            hDesktop = CreateDesktop(desktopName, IntPtr.Zero, IntPtr.Zero, 0, MAXIMUM_ALLOWED, IntPtr.Zero);
            if (hDesktop == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateDesktop failed with Win32 error {err}.");
            }
            string desktopFullSpec = stationName + "\\" + desktopName;

            var ready = new JsonObject();
            ready.Set("ok", JsonValue.FromBool(true));
            ready.Set("station", JsonValue.FromString(stationName));
            ready.Set("desktop", JsonValue.FromString(desktopName));
            ready.Set("hostPid", JsonValue.FromNumber(Process.GetCurrentProcess().Id));
            Console.WriteLine(JsonLite.SerializeObject(ready));
            Console.Out.Flush();

            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject resp;
                try
                {
                    var req = JsonLite.ParseObject(line.TrimStart((char)0xfeff));
                    string cmd = req.GetStringOrNull("command") ?? string.Empty;
                    if (cmd == "shutdown")
                    {
                        var bye = new JsonObject();
                        bye.Set("ok", JsonValue.FromBool(true));
                        Console.WriteLine(JsonLite.SerializeObject(bye));
                        Console.Out.Flush();
                        break;
                    }
                    resp = ExecuteHostCommand(req, desktopFullSpec, backgroundJobs);
                }
                catch (Exception ex)
                {
                    resp = new JsonObject();
                    resp.Set("ok", JsonValue.FromBool(false));
                    resp.Set("error", JsonValue.FromString($"{ex.GetType().Name}: {ex.Message}"));
                }

                Console.WriteLine(JsonLite.SerializeObject(resp));
                Console.Out.Flush();
            }

            return 0;
        }
        catch (Exception ex)
        {
            var errObj = new JsonObject();
            errObj.Set("ok", JsonValue.FromBool(false));
            errObj.Set("error", JsonValue.FromString($"{ex.GetType().Name}: {ex.Message}"));
            Console.WriteLine(JsonLite.SerializeObject(errObj));
            Console.Out.Flush();
            return 1;
        }
        finally
        {
            foreach (var job in backgroundJobs.Values) CloseHandleNative(job);
            if (hDesktop != IntPtr.Zero) CloseDesktop(hDesktop);
            if (hStation != IntPtr.Zero) CloseWindowStation(hStation);
            if (leased) stationLease.ReleaseMutex();
        }
    }

    private static JsonObject ExecuteHostCommand(JsonObject req, string desktopFullSpec, Dictionary<int, IntPtr> backgroundJobs)
    {
        string cmd = req.GetStringOrNull("command") ?? string.Empty;
        if (cmd == "kill" || cmd == "sample")
        {
            int pid = req.GetIntOrNull("pid") ?? 0;
            if (!backgroundJobs.TryGetValue(pid, out var ownedJob))
                throw new InvalidOperationException("PID was not spawned by this session.");
            if (cmd == "sample") return QualificationJob.Sample(ownedJob, pid);
            if (!TerminateJobObject(ownedJob, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "TerminateJobObject failed.");
            var timer = Stopwatch.StartNew();
            while (QualificationJob.ActivePids(ownedJob).Count != 0 && timer.ElapsedMilliseconds < 2_000)
                Thread.Sleep(20);
            if (QualificationJob.ActivePids(ownedJob).Count != 0)
                throw new TimeoutException("Test job still has running processes.");
            backgroundJobs.Remove(pid);
            CloseHandleNative(ownedJob);
            var stopped = new JsonObject();
            stopped.Set("ok", JsonValue.FromBool(true));
            return stopped;
        }
        if (cmd != "run" && cmd != "spawn")
            throw new ArgumentException($"Unknown host command '{cmd}'.");

        IntPtr job = CreateKillOnCloseJob();
        try
        {
            if (cmd == "run") return RunChildToCompletion(req, desktopFullSpec, job);
            var spawned = SpawnBackgroundChild(req, desktopFullSpec, job);
            int childPid = spawned.GetIntOrNull("pid")!.Value;
            if (backgroundJobs.TryGetValue(childPid, out var retiredJob)) CloseHandleNative(retiredJob);
            backgroundJobs[childPid] = job;
            job = IntPtr.Zero;
            return spawned;
        }
        finally { CloseHandleNative(job); }
    }

    private static JsonObject RunChildToCompletion(JsonObject req, string desktopFullSpec, IntPtr hJob)
    {
        string exe = req.GetStringOrNull("exe") ?? throw new ArgumentException("Missing exe.");
        string args = req.GetStringOrNull("args") ?? string.Empty;
        string? workDir = req.GetStringOrNull("workDir");
        int timeoutMs = Math.Max(500, req.GetIntOrNull("timeoutMs") ?? 20_000);
        JsonObject? envOverrides = req.GetObjectOrNull("env");

        IntPtr stdInRead = IntPtr.Zero, stdInWrite = IntPtr.Zero;
        IntPtr stdOutRead = IntPtr.Zero, stdOutWrite = IntPtr.Zero;
        IntPtr stdErrRead = IntPtr.Zero, stdErrWrite = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            CreateInheritablePipePair(out stdInRead, out stdInWrite, childInheritsRead: true);
            CreateInheritablePipePair(out stdOutRead, out stdOutWrite, childInheritsRead: false);
            CreateInheritablePipePair(out stdErrRead, out stdErrWrite, childInheritsRead: false);

            // Close stdin write immediately so child sees EOF if it reads stdin.
            CloseHandleNative(stdInWrite);
            stdInWrite = IntPtr.Zero;

            envBlock = BuildUnicodeEnvironmentBlock(envOverrides, desktopFullSpec);
            var cmdLine = BuildCommandLine(exe, args);
            string resolvedWorkDir = !string.IsNullOrEmpty(workDir) ? workDir! : (Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory);

            var startup = new STARTUPINFO
            {
                cb = Marshal.SizeOf(typeof(STARTUPINFO)),
                lpDesktop = desktopFullSpec,
                dwFlags = STARTF_USESTDHANDLES | (req.GetBoolOrNull("startHidden") == true ? STARTF_USESHOWWINDOW : 0),
                wShowWindow = 0, // SW_HIDE, only honored with STARTF_USESHOWWINDOW.
                hStdInput = stdInRead,
                hStdOutput = stdOutWrite,
                hStdError = stdErrWrite
            };

            if (!CreateProcessW(
                exe,
                cmdLine,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: true,
                dwCreationFlags: CREATE_SUSPENDED | CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                lpEnvironment: envBlock,
                lpCurrentDirectory: resolvedWorkDir,
                ref startup,
                out PROCESS_INFORMATION child))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateProcessW failed with Win32 error {err}.");
            }

            // Parent must close child-side pipe ends before reading to observe EOF when child exits.
            CloseHandleNative(stdInRead); stdInRead = IntPtr.Zero;
            CloseHandleNative(stdOutWrite); stdOutWrite = IntPtr.Zero;
            CloseHandleNative(stdErrWrite); stdErrWrite = IntPtr.Zero;

            try
            {
                if (!AssignProcessToJobObject(hJob, child.hProcess))
                {
                    int err = Marshal.GetLastWin32Error();
                    TerminateProcess(child.hProcess, 1);
                    throw new Win32Exception(err, $"AssignProcessToJobObject failed with Win32 error {err}.");
                }

                if (ResumeThread(child.hThread) == uint.MaxValue)
                {
                    int err = Marshal.GetLastWin32Error();
                    TerminateProcess(child.hProcess, 1);
                    throw new Win32Exception(err, $"ResumeThread failed with Win32 error {err}.");
                }

                Task<string> outTask = DrainPipeHandleAsync(stdOutRead);
                stdOutRead = IntPtr.Zero; // Owned by SafeFileHandle inside DrainPipeHandleAsync
                Task<string> errTask = DrainPipeHandleAsync(stdErrRead);
                stdErrRead = IntPtr.Zero;

                uint waitRes = WaitForSingleObject(child.hProcess, (uint)timeoutMs);
                bool timedOut = waitRes != WAIT_OBJECT_0;
                if (timedOut)
                {
                    if (!TerminateJobObject(hJob, 137) || WaitForSingleObject(child.hProcess, 2_000) != WAIT_OBJECT_0)
                        throw new Win32Exception("Could not terminate isolated child job after timeout.");
                }

                GetExitCodeProcess(child.hProcess, out uint exitCode);
                Task.WaitAll(new Task[] { outTask, errTask }, 2_000);

                var res = new JsonObject();
                res.Set("ok", JsonValue.FromBool(true));
                res.Set("exitCode", JsonValue.FromNumber(unchecked((int)exitCode)));
                res.Set("timedOut", JsonValue.FromBool(timedOut));
                res.Set("stdout", JsonValue.FromString(outTask.Status == TaskStatus.RanToCompletion ? outTask.Result : string.Empty));
                res.Set("stderr", JsonValue.FromString(errTask.Status == TaskStatus.RanToCompletion ? errTask.Result : string.Empty));
                return res;
            }
            finally
            {
                CloseHandleNative(child.hThread);
                CloseHandleNative(child.hProcess);
            }
        }
        finally
        {
            if (stdInRead != IntPtr.Zero) CloseHandleNative(stdInRead);
            if (stdInWrite != IntPtr.Zero) CloseHandleNative(stdInWrite);
            if (stdOutRead != IntPtr.Zero) CloseHandleNative(stdOutRead);
            if (stdOutWrite != IntPtr.Zero) CloseHandleNative(stdOutWrite);
            if (stdErrRead != IntPtr.Zero) CloseHandleNative(stdErrRead);
            if (stdErrWrite != IntPtr.Zero) CloseHandleNative(stdErrWrite);
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
        }
    }

    private static JsonObject SpawnBackgroundChild(JsonObject req, string desktopFullSpec, IntPtr hJob)
    {
        string exe = req.GetStringOrNull("exe") ?? throw new ArgumentException("Missing exe.");
        string args = req.GetStringOrNull("args") ?? string.Empty;
        string? workDir = req.GetStringOrNull("workDir");
        JsonObject? envOverrides = req.GetObjectOrNull("env");

        IntPtr envBlock = BuildUnicodeEnvironmentBlock(envOverrides, desktopFullSpec);
        try
        {
            var cmdLine = BuildCommandLine(exe, args);
            string resolvedWorkDir = !string.IsNullOrEmpty(workDir) ? workDir! : (Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory);
            var startup = new STARTUPINFO
            {
                cb = Marshal.SizeOf(typeof(STARTUPINFO)),
                lpDesktop = desktopFullSpec
            };

            if (!CreateProcessW(
                exe,
                cmdLine,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                dwCreationFlags: CREATE_SUSPENDED | CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                lpEnvironment: envBlock,
                lpCurrentDirectory: resolvedWorkDir,
                ref startup,
                out PROCESS_INFORMATION child))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateProcessW failed with Win32 error {err}.");
            }

            try
            {
                if (!AssignProcessToJobObject(hJob, child.hProcess))
                {
                    int err = Marshal.GetLastWin32Error();
                    TerminateProcess(child.hProcess, 1);
                    throw new Win32Exception(err, $"AssignProcessToJobObject failed with Win32 error {err}.");
                }
                if (ResumeThread(child.hThread) == uint.MaxValue)
                {
                    int err = Marshal.GetLastWin32Error();
                    TerminateProcess(child.hProcess, 1);
                    throw new Win32Exception(err, $"ResumeThread failed with Win32 error {err}.");
                }

                var res = new JsonObject();
                res.Set("ok", JsonValue.FromBool(true));
                res.Set("pid", JsonValue.FromNumber(child.dwProcessId));
                return res;
            }
            finally
            {
                CloseHandleNative(child.hThread);
                CloseHandleNative(child.hProcess);
            }
        }
        finally
        {
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
        }
    }

    public static string GetCurrentProcessStationName() =>
        ReadUserObjectName(GetProcessWindowStation());

    public static string GetCurrentThreadDesktopName() =>
        ReadUserObjectName(GetThreadDesktop(GetCurrentThreadId()));

    private static string ReadUserObjectName(IntPtr hObj)
    {
        if (hObj == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(256);
        if (!GetUserObjectInformationW(hObj, 2, sb, sb.Capacity * 2, out _))
        {
            return string.Empty;
        }
        return sb.ToString();
    }

    internal static IntPtr CreateKillOnCloseJob()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW failed.");

        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };
        if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
        {
            int error = Marshal.GetLastWin32Error();
            CloseHandleNative(job);
            throw new Win32Exception(error, "SetInformationJobObject failed.");
        }
        return job;
    }

    internal static void AssignToJob(IntPtr hJob, IntPtr hProcess)
    {
        if (!AssignProcessToJobObject(hJob, hProcess))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed for station host.");
    }

    internal static void CloseHandleNative(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    private static void CreateInheritablePipePair(out IntPtr readPipe, out IntPtr writePipe, bool childInheritsRead)
    {
        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = 1
        };
        if (!CreatePipe(out readPipe, out writePipe, ref sa, 0))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"CreatePipe failed with Win32 error {err}.");
        }
        IntPtr nonInheritedEnd = childInheritsRead ? writePipe : readPipe;
        if (!SetHandleInformation(nonInheritedEnd, HANDLE_FLAG_INHERIT, 0))
        {
            int err = Marshal.GetLastWin32Error();
            CloseHandleNative(readPipe);
            CloseHandleNative(writePipe);
            readPipe = IntPtr.Zero;
            writePipe = IntPtr.Zero;
            throw new Win32Exception(err, $"SetHandleInformation failed with Win32 error {err}.");
        }
    }

    private static Task<string> DrainPipeHandleAsync(IntPtr pipeReadHandle)
    {
        var safeHandle = new SafeFileHandle(pipeReadHandle, ownsHandle: true);
        return Task.Run(async () =>
        {
            using var fs = new FileStream(safeHandle, FileAccess.Read, 4096, isAsync: false);
            using var sr = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: false);
            return await sr.ReadToEndAsync().ConfigureAwait(false);
        });
    }

    private static StringBuilder BuildCommandLine(string executablePath, string arguments)
    {
        string cleanExe = executablePath.Trim('\"');
        var sb = new StringBuilder(cleanExe.Length + arguments.Length + 8);
        sb.Append('\"').Append(cleanExe).Append('\"');
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            sb.Append(' ').Append(arguments);
        }
        return sb;
    }

    private static IntPtr BuildUnicodeEnvironmentBlock(JsonObject? overrides, string desktopFullSpec)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var current = Environment.GetEnvironmentVariables();
        foreach (System.Collections.DictionaryEntry entry in current)
        {
            string? k = entry.Key?.ToString();
            string? v = entry.Value?.ToString();
            if (!string.IsNullOrEmpty(k) && v != null)
            {
                merged[k!] = v;
            }
        }


        if (overrides != null)
        {
            foreach (var kv in overrides.Entries)
            {
                if (kv.Value.Kind == JsonKind.Null)
                {
                    merged.Remove(kv.Key);
                }
                else if (kv.Value.Kind == JsonKind.String)
                {
                    merged[kv.Key] = kv.Value.AsString();
                }
            }
        }

        merged["CLIPBOARD_SYNC_DISABLE_AUTO_LAUNCH"] = "1";
        merged["CLIPBOARD_SYNC_EXPECTED_DESKTOP"] = desktopFullSpec;
        var sb = new StringBuilder(4096);
        foreach (var kv in merged)
        {
            if (kv.Key.IndexOf('=') >= 0) continue;
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');

        byte[] bytes = Encoding.Unicode.GetBytes(sb.ToString());
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowStation(string? lpwinsta, int dwFlags, uint dwDesiredAccess, IntPtr lpsa);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string lpszDesktop, IntPtr lpszDevice, IntPtr pDevmode, int dwFlags, uint dwDesiredAccess, IntPtr lpsa);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
