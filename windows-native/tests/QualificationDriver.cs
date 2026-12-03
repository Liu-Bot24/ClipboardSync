using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.Tests;

internal static class QualificationDriver
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static async Task<int> RunAsync()
    {
        Console.InputEncoding = Utf8;
        IsolatedWindowStationSession? session = null;
        NamedPipeClientStream? pipe = null;
        StreamWriter? sendClipboard = null;
        StreamReader? receiveClipboard = null;
        string exe = Process.GetCurrentProcess().MainModule!.FileName!;

        try
        {
            string? line;
            while ((line = await Console.In.ReadLineAsync()) != null)
            {
                var reply = new JsonObject();
                try
                {
                    var request = JsonLite.ParseObject(line.TrimStart('\ufeff'));
                    JsonValue result;
                    switch (request.GetStringOrNull("command"))
                    {
                        case "observe":
                            result = JsonValue.FromObject(ObserveInteractiveStation());
                            break;
                        case "start":
                            if (session != null) throw new InvalidOperationException("Station already started.");
                            session = await IsolatedWindowStationSession.StartAsync(exe);
                            string name = "ClipboardSyncQualification-" + Guid.NewGuid().ToString("N");
                            await session.SpawnBackgroundProcessAsync(exe, "--qualification-clipboard " + name);
                            pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                            await pipe.ConnectAsync(5_000);
                            sendClipboard = new StreamWriter(pipe, Utf8, 4096, leaveOpen: true) { AutoFlush = true };
                            receiveClipboard = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
                            result = JsonValue.FromString(session.StationName + "\\" + session.DesktopName);
                            break;
                        case "spawn":
                            var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                            foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>())
                                if (key.StartsWith("CLIPBOARD_", StringComparison.OrdinalIgnoreCase) ||
                                    key.StartsWith("ELECTRON_", StringComparison.OrdinalIgnoreCase) ||
                                    key.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
                                    key.Equals("NODE_USE_ENV_PROXY", StringComparison.OrdinalIgnoreCase))
                                    environment[key] = null;
                            foreach (var entry in (request.GetObjectOrNull("env") ?? new JsonObject()).Entries)
                                environment[entry.Key] = entry.Value.AsString();
                            result = JsonValue.FromNumber(await RequireSession(session).SpawnBackgroundProcessAsync(
                                Required(request, "exe"), request.GetStringOrNull("args"), environment,
                                Required(request, "workDir")));
                            break;
                        case "stop":
                            await RequireSession(session).KillProcessAsync(request.GetIntOrNull("pid") ?? 0);
                            result = JsonValue.True;
                            break;
                        case "sample":
                            result = JsonValue.FromObject(await RequireSession(session).SampleJobAsync(request.GetIntOrNull("pid") ?? 0));
                            break;
                        case "clipboard":
                            if (sendClipboard == null || receiveClipboard == null) throw new InvalidOperationException("No clipboard worker.");
                            await sendClipboard.WriteLineAsync(JsonLite.SerializeObject(request));
                            var workerReply = await receiveClipboard.ReadLineAsync();
                            if (workerReply == null) throw new IOException("Clipboard worker exited.");
                            var response = JsonLite.ParseObject(workerReply);
                            if (response.GetBoolOrNull("ok") != true)
                                throw new IOException(response.GetStringOrNull("error"));
                            result = response["value"];
                            break;
                        case "history":
                            result = await VerifyHistoryRecoveryAsync(request);
                            break;
                        case "shutdown":
                            sendClipboard?.Dispose();
                            sendClipboard = null;
                            receiveClipboard?.Dispose();
                            receiveClipboard = null;
                            pipe?.Dispose();
                            pipe = null;
                            session?.Dispose();
                            session = null;
                            result = JsonValue.True;
                            break;
                        default: throw new InvalidOperationException("Unknown qualification command.");
                    }
                    reply.Set("ok", JsonValue.True);
                    reply.Set("value", result);
                }
                catch (Exception ex) { SetFailure(reply, ex); }
                Console.WriteLine(JsonLite.SerializeObject(reply));
                Console.Out.Flush();
            }
            return 0;
        }
        finally
        {
            sendClipboard?.Dispose();
            receiveClipboard?.Dispose();
            pipe?.Dispose();
            session?.Dispose();
        }
    }

    private static IsolatedWindowStationSession RequireSession(IsolatedWindowStationSession? session) =>
        session ?? throw new InvalidOperationException("No isolated station.");

    private static JsonObject ObserveInteractiveStation()
    {
        string station = IsolatedWindowStationLauncher.GetCurrentProcessStationName();
        if (!station.Equals("WinSta0", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Sequence observer is not on WinSta0.");
        var output = new JsonObject();
        uint sequence = Win32ClipboardInterop.GetClipboardSequenceNumber();
        output.Set("sequence", JsonValue.FromNumber(sequence));
        output.Set("sessionId", JsonValue.FromNumber(Process.GetCurrentProcess().SessionId));
        var processes = new List<JsonValue>();
        foreach (var name in new[] { "ClipboardSync", "Clipboard Sync", "ClipboardSync.Native", "electron" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != Process.GetCurrentProcess().SessionId) continue;
                        var info = new JsonObject();
                        info.Set("pid", JsonValue.FromNumber(process.Id));
                        info.Set("name", JsonValue.FromString(name));
                        try { info.Set("started", JsonValue.FromString(process.StartTime.ToUniversalTime().ToString("O"))); }
                        catch (Win32Exception) { info.Set("started", JsonValue.Null); }
                        processes.Add(JsonValue.FromObject(info));
                    }
                    catch (InvalidOperationException)
                    {
                        // An exited process can still be returned by the system's snapshot.
                        // The outer fence independently requires each original PID to remain present.
                    }
                }
            }
        }
        output.Set("processes", JsonValue.FromArray(processes));
        return output;
    }

    private static async Task<JsonValue> VerifyHistoryRecoveryAsync(JsonObject request)
    {
        var uri = new Uri(Required(request, "hub"));
        if (uri.Scheme != "http" || uri.Host != "127.0.0.1") throw new InvalidOperationException("Loopback Hub required.");
        string id = Required(request, "id");
        var settings = new ClientSettings { HubUrl = uri.ToString(), DeviceId = Required(request, "deviceId") };
        using var rest = new HttpHubRestClient();
        var hub = new HubClient(() => settings, new HubClientOptions { RestClient = rest });
        var stored = await hub.FetchHistoryEventByIdAsync(id, 150) ?? throw new InvalidOperationException("History ID not found.");
        var history = new ClientHistoryManager(evictThresholdChars: 1, evictDelayMs: 0);
        history.ReplaceAll(new[] { stored });
        if (history.EvictEligibleLargeImages() != 1) throw new InvalidOperationException("Fixture did not evict.");
        var restored = await history.ResolveForApplyAsync(id, settings, 150, async limit =>
        {
            var found = await hub.FetchHistoryEventByIdAsync(id, limit);
            return found == null ? Array.Empty<ClipboardEvent>() : new[] { found };
        });
        if (restored.Status != HistoryResolveStatus.Found || restored.Event == null)
            throw new InvalidOperationException("History payload was not recovered.");
        return JsonValue.FromString(Hashing.HashEventPayload(restored.Event));
    }

    public static int RunClipboardWorker(string pipeName)
    {
        if (!IsExpectedDesktop()) return 2;
        int result = 1;
        var sta = new Thread(() =>
        {
            if (!IsExpectedDesktop()) return;
            using var sync = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(sync);
            using var context = new ApplicationContext();
            sync.Post(async _ =>
            {
                try
                {
                    await ServeClipboardAsync(pipeName);
                    result = 0;
                }
                finally { context.ExitThread(); }
            }, null);
            Application.Run(context);
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        return result;
    }

    private static async Task ServeClipboardAsync(string pipeName)
    {
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await pipe.WaitForConnectionAsync();
        using var reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, Utf8, 4096, leaveOpen: true) { AutoFlush = true };
        var clipboard = new WindowsClipboardAdapter();
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            var reply = new JsonObject();
            try
            {
                var request = JsonLite.ParseObject(line);
                reply.Set("value", HandleClipboard(clipboard, request));
                reply.Set("ok", JsonValue.True);
            }
            catch (Exception ex) { SetFailure(reply, ex); }
            await writer.WriteLineAsync(JsonLite.SerializeObject(reply));
        }
    }

    private static bool IsExpectedDesktop() => LoopbackAndClipboardIntegrationTests.IsExpectedDesktop(
        IsolatedWindowStationLauncher.GetCurrentProcessStationName(), IsolatedWindowStationLauncher.GetCurrentThreadDesktopName());

    private static JsonValue HandleClipboard(WindowsClipboardAdapter clipboard, JsonObject request)
    {
        switch (request.GetStringOrNull("action"))
        {
            case "clear":
                Win32ClipboardInterop.OpenClipboardForWrite();
                try
                {
                    if (!Win32ClipboardInterop.EmptyClipboard())
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "EmptyClipboard failed.");
                }
                finally { Win32ClipboardInterop.CloseClipboard(); }
                clipboard.ResetCachedSnapshot();
                return JsonValue.True;
            case "setText":
                Win32ClipboardInterop.WriteUnicodeText(Required(request, "text"));
                return JsonValue.True;
            case "setImage":
            {
                var bytes = File.ReadAllBytes(Required(request, "file"));
                var type = Required(request, "type");
                if (type == "image/png")
                    Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.FormatPng, bytes);
                else
                {
                    var image = WicDecoder.Default.DecodeToBgra(bytes, type);
                    Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.CF_DIBV5,
                        DibCodec.BuildDibV5(image.Width, image.Height, image.BgraPixels));
                }
                return JsonValue.True;
            }
            case "read":
            {
                var read = clipboard.ReadSnapshot();
                return JsonValue.FromString(read?.ContentType == "text/plain" ? read.Content : read?.PixelHash);
            }
            case "filePixels":
            {
                var image = WicDecoder.Default.DecodeToBgra(File.ReadAllBytes(Required(request, "file")), Required(request, "type"));
                return JsonValue.FromString(PixelFingerprint.Compute(image.Width, image.Height, image.BgraPixels));
            }
            default: throw new InvalidOperationException("Unknown clipboard action.");
        }
    }

    private static string Required(JsonObject data, string key) =>
        data.GetStringOrNull(key) ?? throw new ArgumentException(key);

    private static void SetFailure(JsonObject reply, Exception error)
    {
        reply.Set("ok", JsonValue.False);
        reply.Set("error", JsonValue.FromString(error.GetType().Name + ": " + error.Message));
    }
}

internal static class QualificationJob
{
    public static IReadOnlyList<int> ActivePids(IntPtr job)
    {
        const int capacity = 256;
        int size = 8 + IntPtr.Size * capacity;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryList(job, 3, buffer, size, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Get job process list failed.");
            int count = Marshal.ReadInt32(buffer, 4);
            var pids = new int[count];
            for (int i = 0; i < count; i++)
                pids[i] = Marshal.ReadIntPtr(buffer, 8 + IntPtr.Size * i).ToInt32();
            return pids;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static JsonObject Sample(IntPtr job, int rootPid)
    {
        var result = new JsonObject();
        var processes = new List<JsonValue>();
        long workingSet = 0, privateBytes = 0;
        var pids = ActivePids(job);
        foreach (var pid in pids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                long ws = process.WorkingSet64, pm = process.PrivateMemorySize64;
                var entry = new JsonObject();
                entry.Set("pid", JsonValue.FromNumber(pid));
                entry.Set("name", JsonValue.FromString(process.ProcessName));
                entry.Set("workingSetBytes", JsonValue.FromNumber(ws));
                entry.Set("privateBytes", JsonValue.FromNumber(pm));
                processes.Add(JsonValue.FromObject(entry));
                workingSet += ws;
                privateBytes += pm;
            }
            catch (ArgumentException) when (pid != rootPid) { }
            catch (InvalidOperationException) when (pid != rootPid) { }
        }

        if (!QueryAccounting(job, 1, out Accounting accounting, Marshal.SizeOf<Accounting>(), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Get job CPU accounting failed.");
        result.Set("ok", JsonValue.True);
        result.Set("processes", JsonValue.FromArray(processes));
        result.Set("stableProcessList", JsonValue.FromBool(pids.Count == processes.Count &&
            new HashSet<int>(pids).SetEquals(ActivePids(job))));
        result.Set("workingSetBytes", JsonValue.FromNumber(workingSet));
        result.Set("privateBytes", JsonValue.FromNumber(privateBytes));
        result.Set("cpuMs", JsonValue.FromNumber((accounting.UserTime + accounting.KernelTime) / 10_000.0));
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long UserTime, KernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    private static extern bool QueryList(IntPtr job, int type, IntPtr info, int length, out int returned);

    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    private static extern bool QueryAccounting(IntPtr job, int type, out Accounting info, int length, out int returned);
}
