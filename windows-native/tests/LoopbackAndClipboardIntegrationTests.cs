using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.Tests;

/// <summary>
/// Opt-in integration tests (run via `build.ps1 -Integration`):
/// 1) Real ClientWebSocket + HttpHubRestClient + TcpListener loopback Hub + MITM TCP Blackhole Forwarder (Fact #1);
/// 2) Real >300 KB fragmented WebSocket frames, Bearer HTTP REST, and 4000 duplicate close code;
/// 3) Isolated non-interactive WindowStation (`Service-0x0-...$`, refusing `WinSta0`) real Win32 clipboard round-trip
///    across PNG, CF_DIBV5, and CF_DIB for semi-transparent &amp; fully transparent pixels + E2E Hub sync (Fact #2).
/// </summary>
public static class LoopbackAndClipboardIntegrationTests
{
    public static void Register(TestRegistry r)
    {
        r.AddIntegrationAsync(
            "Integration.HeartbeatBlackhole",
            "Blackhole TCP forwarder proves ClientWebSocket + HubClient detects silent dead link within bounded time and reconnects",
            async () =>
            {
                using var hubServer = new MinimalLoopbackHubServer();
                using var forwarder = new BlackholeTcpForwarder(hubServer.Port);

                var transportFactory = new ClientWebSocketTransportFactory(new ClientWebSocketTransportOptions
                {
                    KeepAliveInterval = TimeSpan.FromMilliseconds(200),
                    TcpKeepAliveTimeMs = 1_000,
                    TcpKeepAliveIntervalMs = 250
                });
                using var restClient = new HttpHubRestClient();
                AssertEx.False(restClient.HandlerUsesProxy);

                var settings = new ClientSettings
                {
                    HubUrl = $"http://127.0.0.1:{forwarder.ListenPort}",
                    Token = "test-loopback-token",
                    DeviceId = "win-native-1",
                    DeviceName = "Windows Native Test"
                };
                hubServer.ExpectedToken = "test-loopback-token";

                var connected1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var disconnectedAfterBlackhole = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var reconnectedAfterHeal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int phase = 0;

                var hubClient = new HubClient(
                    () => settings,
                    new HubClientOptions
                    {
                        TransportFactory = transportFactory,
                        RestClient = restClient,
                        HeartbeatMs = 200,
                        ReconnectMs = 150,
                        PolicyAckMs = 500
                    });

                hubClient.OnStatus += st =>
                {
                    if (st.State == "connected")
                    {
                        if (Volatile.Read(ref phase) == 0) connected1.TrySetResult(true);
                        else if (Volatile.Read(ref phase) >= 2) reconnectedAfterHeal.TrySetResult(true);
                    }
                    else if (st.State == "disconnected" && Volatile.Read(ref phase) == 1)
                    {
                        disconnectedAfterBlackhole.TrySetResult(true);
                    }
                };

                try
                {
                    hubClient.Start();
                    await WaitWithTimeoutAsync(connected1.Task, 5_000, "Initial Hub connection timed out.");
                    AssertEx.True(hubClient.ReceiverPolicyReady);
                    var wsSocket = (ClientWebSocketSocket)hubClient.CurrentSocket!;
                    AssertEx.Null(wsSocket.ConfiguredProxy);

                    // Enter silent TCP blackhole: stop forwarding bytes in BOTH directions WITHOUT closing either TCP socket!
                    Volatile.Write(ref phase, 1);
                    forwarder.BlackholeActive = true;

                    var sw = Stopwatch.StartNew();
                    await WaitWithTimeoutAsync(
                        disconnectedAfterBlackhole.Task,
                        3_000,
                        "HubClient did not detect silent TCP blackhole within bounded time.");
                    sw.Stop();
                    AssertEx.True(sw.ElapsedMilliseconds < 2_500, $"Blackhole detection took too long: {sw.ElapsedMilliseconds} ms");

                    // Lift blackhole for subsequent connections and verify HubClient automatically reconnects and recovers readiness
                    Volatile.Write(ref phase, 2);
                    forwarder.BlackholeActive = false;
                    await WaitWithTimeoutAsync(
                        reconnectedAfterHeal.Task,
                        4_000,
                        "HubClient did not reconnect after TCP blackhole cleared.");
                    AssertEx.True(hubClient.ReceiverPolicyReady);
                }
                finally
                {
                    hubClient.Stop();
                }
            });

        r.AddIntegrationAsync(
            "Integration.LoopbackProtocol",
            "Real ClientWebSocket and HttpClient handle >300 KB fragmented messages, Bearer REST endpoints, and 4000 duplicate close code",
            async () =>
            {
                using var hubServer = new MinimalLoopbackHubServer { ExpectedToken = "test-token-2" };
                var transportFactory = new ClientWebSocketTransportFactory(new ClientWebSocketTransportOptions
                {
                    SendChunkBytes = 16 * 1024,
                    ReceiveBufferBytes = 16 * 1024
                });
                using var restClient = new HttpHubRestClient();

                string hubUrl = $"http://127.0.0.1:{hubServer.Port}";
                var senderSettings = new ClientSettings
                {
                    HubUrl = hubUrl,
                    Token = "test-token-2",
                    DeviceId = "sender-pc",
                    DeviceName = "Sender PC"
                };
                var receiverSettings = new ClientSettings
                {
                    HubUrl = hubUrl,
                    Token = "test-token-2",
                    DeviceId = "receiver-pc",
                    DeviceName = "Receiver PC"
                };

                var sender = new HubClient(() => senderSettings, new HubClientOptions { TransportFactory = transportFactory, RestClient = restClient });
                var receiver = new HubClient(() => receiverSettings, new HubClientOptions { TransportFactory = transportFactory, RestClient = restClient });
                HubClient? duplicatePeer = null;

                try
                {
                    var senderReady = WaitStatusAsync(sender, "connected");
                    var receiverReady = WaitStatusAsync(receiver, "connected");
                    sender.Start();
                    receiver.Start();
                    await WaitWithTimeoutAsync(Task.WhenAll(senderReady, receiverReady), 5_000, "Peers failed to connect.");

                    // Send a >320 KB multi-fragment text payload
                    var sb = new StringBuilder(340_000);
                    for (int i = 0; i < 10_000; i++) sb.Append($"Line-{i:D5}-原生大消息分片收发验证📋;");
                    string largeText = sb.ToString();
                    var largeSnap = ClipboardSnapshot.FromText(largeText);

                    var receivedTcs = new TaskCompletionSource<ClipboardEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var ackTcs = new TaskCompletionSource<ClipboardAck>(TaskCreationOptions.RunContinuationsAsynchronously);
                    receiver.OnClipboard += evt => receivedTcs.TrySetResult(evt);
                    sender.OnAck += ack => ackTcs.TrySetResult(ack);

                    AssertEx.True(sender.SendClipboard(largeSnap, clientEventId: "large-evt-1"));
                    var receivedEvt = await WaitWithTimeoutAsync(receivedTcs.Task, 5_000, "Large WebSocket message did not arrive.");
                    var ack = await WaitWithTimeoutAsync(ackTcs.Task, 5_000, "Clipboard ACK did not arrive.");

                    AssertEx.Equal(largeText, receivedEvt.Content);
                    AssertEx.Equal(largeSnap.Hash, receivedEvt.Sha256);
                    AssertEx.Equal("large-evt-1", ack.ClientEventId);

                    // Verify REST endpoints: devices, config, history, single-event fetch by ID, clear history
                    var devices = await sender.RefreshDevicesAsync();
                    AssertEx.Equal(2, devices.Count);

                    var cfg = await sender.RefreshConfigAsync();
                    AssertEx.Equal(true, cfg.ReceiverPolicyRevision);

                    var byId = await receiver.FetchHistoryEventByIdAsync(receivedEvt.Id!);
                    AssertEx.NotNull(byId);
                    AssertEx.Equal(largeSnap.Hash, byId!.Sha256);

                    var clearedNotify = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    receiver.OnHistoryCleared += () => clearedNotify.TrySetResult(true);
                    // Clearing the receiver's list must not delete shared history or notify other devices.
                    using var local = new TempSandboxDir();
                    new LocalHistory(local.Path, receiverSettings).ClearThrough(receivedEvt);
                    var reopened = new LocalHistory(local.Path, receiverSettings);
                    AssertEx.Equal(0, reopened.Visible(await receiver.FetchHistoryAsync()).Count);
                    AssertEx.Equal(1, (await sender.FetchHistoryAsync()).Count);
                    AssertEx.False(clearedNotify.Task.IsCompleted);
                    int clearedCount = await sender.ClearHistoryAsync();
                    AssertEx.Equal(1, clearedCount);
                    await WaitWithTimeoutAsync(clearedNotify.Task, 3_000, "hub.history-cleared broadcast missing.");
                    AssertEx.Equal(0, (await receiver.FetchHistoryAsync()).Count);

                    // Connect duplicate deviceId -> original sender receives real WebSocket close code 4000 ("device replaced")
                    var duplicateStatusTcs = WaitStatusAsync(sender, "duplicate-device");
                    duplicatePeer = new HubClient(
                        () => senderSettings,
                        new HubClientOptions { TransportFactory = transportFactory, RestClient = restClient });
                    var dupConnected = WaitStatusAsync(duplicatePeer, "connected");
                    duplicatePeer.Start();
                    await WaitWithTimeoutAsync(Task.WhenAll(dupConnected, duplicateStatusTcs), 5_000, "4000 duplicate-device status missing.");
                }
                finally
                {
                    duplicatePeer?.Stop();
                    sender.Stop();
                    receiver.Stop();
                }
            });

        r.AddIntegrationAsync(
            "Integration.IsolatedWindowStationClipboard",
            "Isolated non-interactive WindowStation proves WindowsClipboardAdapter round-trips semi-transparent/transparent images across PNG, CF_DIBV5, and CF_DIB, enforces format priority, and syncs end-to-end over loopback Hub",
            async () =>
            {
                string testExe = Process.GetCurrentProcess().MainModule!.FileName!;
                using var session = await IsolatedWindowStationSession.StartAsync(testExe).ConfigureAwait(false);
                AssertEx.NotEqual("WinSta0", session.StationName);
                AssertEx.True(session.DesktopName.StartsWith("ClipboardSyncIso-", StringComparison.Ordinal));

                var run = await session.RunProcessToCompletionAsync(
                    testExe,
                    "--isolated-clipboard-worker",
                    timeoutMs: 20_000).ConfigureAwait(false);

                if (run.TimedOut)
                {
                    throw new TimeoutException($"Isolated WindowStation clipboard worker timed out.\nSTDOUT: {run.StdOut}\nSTDERR: {run.StdErr}");
                }
                if (run.ExitCode != 0)
                {
                    throw new AssertionFailedException(
                        $"Isolated clipboard worker exited with code {run.ExitCode}.\nSTDOUT: {run.StdOut.Trim()}\nSTDERR: {run.StdErr.Trim()}");
                }

                AssertEx.Contains("ISOLATED_CLIPBOARD_OK", run.StdOut);
                AssertEx.Contains(session.StationName, run.StdOut);
            });

        r.AddIntegrationAsync("Integration.IsolatedProcessCleanup",
            "Isolated launcher kills timed-out and background children and stays reusable", async () =>
            {
                string testExe = Process.GetCurrentProcess().MainModule!.FileName!;
                using var session = await IsolatedWindowStationSession.StartAsync(testExe);
                var run = await session.RunProcessToCompletionAsync(testExe, "--isolated-station-probe wait", timeoutMs: 1_000);
                AssertEx.True(run.TimedOut);
                AssertEx.Equal(137, run.ExitCode);
                AssertEx.Contains(session.StationName, run.StdOut);
                var probe = await session.RunProcessToCompletionAsync(testExe, "--isolated-station-probe");
                AssertEx.Equal(0, probe.ExitCode);
                AssertEx.Contains(session.StationName, probe.StdOut);

                int pid = await session.SpawnBackgroundProcessAsync(testExe, "--isolated-station-probe wait");
                using var child = Process.GetProcessById(pid);
                _ = child.Handle;
                await AssertEx.ThrowsAsync<InvalidOperationException>(() => session.KillProcessAsync(session.HostPid));
                await session.KillProcessAsync(pid);
                AssertEx.True(child.WaitForExit(2_000));
            });
    }

    public static int RunIsolatedWindowStationWorkerMain()
    {
        // Mandatory self-check before starting STA or touching any clipboard API:
        // this worker must ONLY run when spawned via CreateProcessW(lpDesktop = "<non-WinSta0>\\<desktop>").
        string initialStation = IsolatedWindowStationLauncher.GetCurrentProcessStationName();
        if (!IsExpectedDesktop(initialStation, IsolatedWindowStationLauncher.GetCurrentThreadDesktopName()))
        {
            Console.Error.WriteLine($"Refusing to run clipboard worker on interactive WindowStation '{initialStation}'.");
            return 2;
        }

        int exitCode = 1;
        Exception? workerError = null;

        var staThread = new Thread(() =>
        {
            try
            {
                string stationName = IsolatedWindowStationLauncher.GetCurrentProcessStationName();
                string desktopName = IsolatedWindowStationLauncher.GetCurrentThreadDesktopName();
                if (!IsExpectedDesktop(stationName, desktopName))
                {
                    throw new InvalidOperationException($"STA thread unexpectedly attached to WindowStation '{stationName}'.");
                }

                using var syncCtx = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(syncCtx);
                using var appCtx = new ApplicationContext();

                syncCtx.Post(async _ =>
                {
                    try
                    {
                        await ExecuteIsolatedClipboardAssertionsAsync(stationName, desktopName, syncCtx);
                        DetachedWriteProperty.Run();
                        exitCode = 0;
                    }
                    catch (Exception ex)
                    {
                        workerError = ex;
                    }
                    finally
                    {
                        appCtx.ExitThread();
                    }
                }, null);

                Application.Run(appCtx);
            }
            catch (Exception ex)
            {
                workerError = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (workerError != null)
        {
            Console.Error.WriteLine(workerError.ToString());
            return 1;
        }
        return exitCode;
    }

    internal static bool IsExpectedDesktop(string station, string desktop) =>
        !string.IsNullOrEmpty(station) && !station.Equals("WinSta0", StringComparison.OrdinalIgnoreCase) &&
        desktop.StartsWith("ClipboardSyncIso-", StringComparison.Ordinal) &&
        (station + "\\" + desktop).Equals(Environment.GetEnvironmentVariable("CLIPBOARD_SYNC_EXPECTED_DESKTOP"),
            StringComparison.Ordinal);

    private static async Task ExecuteIsolatedClipboardAssertionsAsync(string stationName, string desktopName, SynchronizationContext staSyncCtx)
    {
        // Build a 5x3 (odd width) RGBA test image with semi-transparent (A=128, A=64), fully transparent (A=0), and opaque (A=255) pixels
        const int w = 5;
        const int h = 3;
        byte[] rawBgra = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            switch (i % 5)
            {
                case 0: // Semi-transparent asymmetric
                    rawBgra[o] = (byte)(40 + i / w); rawBgra[o + 1] = 95; rawBgra[o + 2] = 210; rawBgra[o + 3] = 128;
                    break;
                case 1: // Quarter-alpha asymmetric
                    rawBgra[o] = 180; rawBgra[o + 1] = 220; rawBgra[o + 2] = 15; rawBgra[o + 3] = 64;
                    break;
                case 2: // Fully transparent (zero RGB)
                    rawBgra[o] = 0; rawBgra[o + 1] = 0; rawBgra[o + 2] = 0; rawBgra[o + 3] = 0;
                    break;
                case 3: // Fully transparent with non-zero RGB (canonicalized to 0,0,0,0)
                    rawBgra[o] = 67; rawBgra[o + 1] = 45; rawBgra[o + 2] = 123; rawBgra[o + 3] = 0;
                    break;
                default: // Opaque asymmetric
                    rawBgra[o] = 199; rawBgra[o + 1] = 66; rawBgra[o + 2] = 33; rawBgra[o + 3] = 255;
                    break;
            }
        }

        byte[] pngBytes;
        using (var bmp = WicDecoder.CreateBitmapFromBgra(w, h, rawBgra))
        {
            pngBytes = WicDecoder.EncodePng(bmp);
        }

        string expectedPixelHash = PixelFingerprint.Compute(w, h, rawBgra);
        var imageEvt = ClipboardSnapshot.FromPng(pngBytes, expectedPixelHash).ToEvent(sourceDeviceId: "peer-1", id: "iso-img-1");

        var adapter = new WindowsClipboardAdapter();

        // 1. Full multi-format write -> readback
        var prepared = adapter.PrepareWrite(imageEvt, Hashing.HashEventPayload(imageEvt))!;
        prepared.Write();
        adapter.ResetCachedSnapshot();
        var fullFormats = Win32ClipboardInterop.ReadOrderedFormatIds();
        AssertEx.True(fullFormats.Contains(Win32ClipboardInterop.FormatPng), "PNG format missing on clipboard.");
        AssertEx.True(fullFormats.Contains(Win32ClipboardInterop.FormatMimePng), "image/png format missing on clipboard.");
        AssertEx.True(fullFormats.Contains(Win32ClipboardInterop.CF_DIBV5), "CF_DIBV5 format missing on clipboard.");
        AssertEx.True(fullFormats.Contains(Win32ClipboardInterop.CF_DIB), "CF_DIB format missing on clipboard.");

        var snapFull = adapter.ReadSnapshot();
        AssertEx.NotNull(snapFull);
        AssertEx.Equal("image/png", snapFull!.ContentType);
        AssertEx.Equal(expectedPixelHash, snapFull.PixelHash);
        AssertEx.True(prepared.Matches(snapFull));

        // 2. Readback when ONLY "PNG" is placed on the clipboard
        Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.FormatPng, pngBytes);
        adapter.ResetCachedSnapshot();
        var snapPngOnly = adapter.ReadSnapshot();
        AssertEx.NotNull(snapPngOnly);
        AssertEx.Equal(expectedPixelHash, snapPngOnly!.PixelHash);
        AssertEx.True(prepared.Matches(snapPngOnly));

        // 3. Readback when ONLY CF_DIBV5 is placed on the clipboard
        byte[] dibV5Bytes = DibCodec.BuildDibV5(w, h, rawBgra);
        Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.CF_DIBV5, dibV5Bytes);
        adapter.ResetCachedSnapshot();
        var snapDibV5Only = adapter.ReadSnapshot();
        AssertEx.NotNull(snapDibV5Only);
        AssertEx.Equal(expectedPixelHash, snapDibV5Only!.PixelHash);
        AssertEx.True(prepared.Matches(snapDibV5Only));

        // 4. Readback when ONLY CF_DIB is placed on the clipboard (Windows User32 synthesizes secondary formats on CloseClipboard)
        byte[] dibBytes = DibCodec.BuildDib(w, h, rawBgra);
        Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.CF_DIB, dibBytes);
        adapter.ResetCachedSnapshot();
        var snapDibOnly = adapter.ReadSnapshot();
        AssertEx.NotNull(snapDibOnly);
        AssertEx.Equal(expectedPixelHash, snapDibOnly!.PixelHash);
        AssertEx.True(prepared.Matches(snapDibOnly));

        // 5. Distinct image produces distinct PixelHash on the OS clipboard
        byte[] diffBgra = (byte[])rawBgra.Clone();
        diffBgra[3] = 129; // change semi-transparent alpha 128 -> 129
        Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.CF_DIBV5, DibCodec.BuildDibV5(w, h, diffBgra));
        adapter.ResetCachedSnapshot();
        var snapDiff = adapter.ReadSnapshot();
        AssertEx.NotNull(snapDiff);
        AssertEx.NotEqual(expectedPixelHash, snapDiff!.PixelHash);
        AssertEx.False(prepared.Matches(snapDiff));

        // 6. Image vs Text priority (both present -> image wins, matching Electron Windows) & CF_HDROP ignore
        WriteCombinedPngAndText(pngBytes, "Fallback caption text");
        adapter.ResetCachedSnapshot();
        var snapMixed = adapter.ReadSnapshot();
        AssertEx.NotNull(snapMixed);
        AssertEx.Equal("image/png", snapMixed!.ContentType);
        AssertEx.Equal(expectedPixelHash, snapMixed.PixelHash);

        Win32ClipboardInterop.WriteUnicodeText("原生剪贴板 Unicode 文本测试 🚀");
        adapter.ResetCachedSnapshot();
        var snapText = adapter.ReadSnapshot();
        AssertEx.NotNull(snapText);
        AssertEx.Equal("text/plain", snapText!.ContentType);
        AssertEx.Equal("原生剪贴板 Unicode 文本测试 🚀", snapText.Content);

        WriteFileDropStub();
        adapter.ResetCachedSnapshot();
        AssertEx.Null(adapter.ReadSnapshot());

        // 7. End-to-end sync over real loopback Hub (remote -> OS clipboard without echo, local OS clipboard -> remote)
        Win32ClipboardInterop.WriteUnicodeText("startup-baseline");
        adapter.ResetCachedSnapshot();

        using var hubServer = new MinimalLoopbackHubServer();
        var localWsFactory = new ClientWebSocketTransportFactory(new ClientWebSocketTransportOptions
        {
            CallbackContext = staSyncCtx
        });
        var peerWsFactory = new ClientWebSocketTransportFactory();
        using var rest = new HttpHubRestClient();
        string hubUrl = $"http://127.0.0.1:{hubServer.Port}";

        var localSettings = new ClientSettings { HubUrl = hubUrl, DeviceId = "local-win", DeviceName = "Local Win" };
        var peerSettings = new ClientSettings { HubUrl = hubUrl, DeviceId = "peer-mac", DeviceName = "Peer Mac" };

        var staScheduler = new ThreadPoolTimerScheduler(staSyncCtx);
        var localHub = new HubClient(() => localSettings, new HubClientOptions
        {
            TransportFactory = localWsFactory,
            RestClient = rest,
            Scheduler = staScheduler
        });
        var peerHub = new HubClient(() => peerSettings, new HubClientOptions
        {
            TransportFactory = peerWsFactory,
            RestClient = rest
        });
        var syncService = new ClipboardSyncService(new ClipboardSyncServiceOptions
        {
            Clipboard = adapter,
            Hub = localHub,
            SettingsProvider = () => localSettings,
            DevicesProvider = Array.Empty<Device>,
            LoopGuard = new ClipboardLoopGuard(),
            PollMs = 60_000,
            Scheduler = staScheduler
        });

        try
        {
            var c1 = WaitStatusAsync(localHub, "connected");
            var c2 = WaitStatusAsync(peerHub, "connected");
            syncService.Start();
            localHub.Start();
            peerHub.Start();
            await WaitWithTimeoutAsync(Task.WhenAll(c1, c2), 5_000, "E2E Hub connect failed.");

            // Peer sends semi-transparent PNG -> Local writes to OS clipboard and does NOT echo it back
            var localSawRemote = new TaskCompletionSource<ClipboardEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            localHub.OnClipboard += e => { if (e.SourceDeviceId == "peer-mac") localSawRemote.TrySetResult(e); };
            AssertEx.True(peerHub.SendClipboard(ClipboardSnapshot.FromPng(pngBytes), clientEventId: "peer-img-1"));
            await WaitWithTimeoutAsync(localSawRemote.Task, 5_000, "Local did not receive peer PNG.");
            var remoteWrite = syncService.CurrentWrite;
            AssertEx.NotNull(remoteWrite);
            AssertEx.True(await WaitWithTimeoutAsync(remoteWrite!.Completion, 5_000, "Remote PNG was not confirmed on the clipboard."));
            AssertEx.Equal(expectedPixelHash, adapter.ReadSnapshot()?.PixelHash);

            await syncService.PollLocalClipboard();
            await syncService.PollLocalClipboard();
            var historyAfterReceive = await localHub.FetchHistoryAsync();
            AssertEx.Equal(1, historyAfterReceive.Count);
            AssertEx.Equal("peer-mac", historyAfterReceive[0].SourceDeviceId);
            AssertEx.Equal(1, hubServer.ReceivedClipboardUpdates);

            // Local user copies new DIBV5-only image on OS clipboard -> Local encodes PNG and syncs to Peer with identical pixels
            byte[] localNewBgra = (byte[])rawBgra.Clone();
            localNewBgra[0] = 99;
            string expectedLocalPixelHash = PixelFingerprint.Compute(w, h, localNewBgra);
            var peerSawLocal = new TaskCompletionSource<ClipboardEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            peerHub.OnClipboard += e => { if (e.SourceDeviceId == "local-win") peerSawLocal.TrySetResult(e); };

            Win32ClipboardInterop.WriteSingleFormatBytes(Win32ClipboardInterop.CF_DIBV5, DibCodec.BuildDibV5(w, h, localNewBgra));
            await syncService.PollLocalClipboard();

            var deliveredToPeer = await WaitWithTimeoutAsync(peerSawLocal.Task, 5_000, "Peer did not receive local DIBV5->PNG copy.");
            var peerDecoded = WicDecoder.Default.DecodeToBgra(Convert.FromBase64String(deliveredToPeer.Content!), "image/png");
            AssertEx.Equal(expectedLocalPixelHash, PixelFingerprint.Compute(peerDecoded.Width, peerDecoded.Height, peerDecoded.BgraPixels));
            var finalHistory = await localHub.FetchHistoryAsync();
            AssertEx.Equal(2, finalHistory.Count);
            AssertEx.Equal(1, finalHistory.Count(evt => evt.SourceDeviceId == "local-win"));
            AssertEx.Equal(1, finalHistory.Count(evt => evt.SourceDeviceId == "peer-mac"));
            AssertEx.Equal(2, hubServer.ReceivedClipboardUpdates);
        }
        finally
        {
            syncService.Stop();
            localHub.Stop();
            peerHub.Stop();
        }

        // Clean isolated clipboard before exit
        try
        {
            Win32ClipboardInterop.OpenClipboardForWrite();
            try { Win32ClipboardInterop.EmptyClipboard(); }
            finally { Win32ClipboardInterop.CloseClipboard(); }
        }
        catch
        {
            // Ignore cleanup errors on teardown.
        }

        Console.WriteLine($"ISOLATED_CLIPBOARD_OK station={stationName} desktop={desktopName}");
    }

    private static void WriteCombinedPngAndText(byte[] pngBytes, string text)
    {
        byte[] utf16 = new byte[(text.Length + 1) * 2];
        Encoding.Unicode.GetBytes(text, 0, text.Length, utf16, 0);
        Win32ClipboardInterop.OpenClipboardForWrite();
        try
        {
            Win32ClipboardInterop.EmptyClipboard();
            Win32ClipboardInterop.SetGlobalBytesInOpenClipboard(Win32ClipboardInterop.CF_UNICODETEXT, utf16);
            Win32ClipboardInterop.SetGlobalBytesInOpenClipboard(Win32ClipboardInterop.FormatPng, pngBytes);
        }
        finally
        {
            Win32ClipboardInterop.CloseClipboard();
        }
    }

    private static void WriteFileDropStub()
    {
        // Minimal DROPFILES header (20 bytes: pFiles=20, fWide=1) + "C:\fake.txt\0\0"
        string path = @"C:\fake.txt" + "\0\0";
        byte[] pathBytes = Encoding.Unicode.GetBytes(path);
        byte[] dropFiles = new byte[20 + pathBytes.Length];
        dropFiles[0] = 20; // pFiles = sizeof(DROPFILES)
        dropFiles[16] = 1; // fWide = TRUE
        Buffer.BlockCopy(pathBytes, 0, dropFiles, 20, pathBytes.Length);

        Win32ClipboardInterop.OpenClipboardForWrite();
        try
        {
            Win32ClipboardInterop.EmptyClipboard();
            Win32ClipboardInterop.SetGlobalBytesInOpenClipboard(Win32ClipboardInterop.CF_HDROP, dropFiles);
        }
        finally
        {
            Win32ClipboardInterop.CloseClipboard();
        }
    }

    private static Task<ClientStatus> WaitStatusAsync(HubClient hub, string state)
    {
        var completion = new TaskCompletionSource<ClientStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(ClientStatus status)
        {
            if (status.State != state) return;
            hub.OnStatus -= OnStatus;
            completion.TrySetResult(status);
        }
        hub.OnStatus += OnStatus;
        return completion.Task;
    }

    private static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, int timeoutMs, string timeoutMessage)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (!ReferenceEquals(completed, task))
        {
            throw new TimeoutException(timeoutMessage);
        }
        return await task.ConfigureAwait(false);
    }

    /// <summary>
    /// MITM TCP forwarder that can freeze byte forwarding in both directions without closing either socket.
    /// </summary>
    private sealed class BlackholeTcpForwarder : IDisposable
    {
        private readonly int _targetPort;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _openSockets = new();

        public volatile bool BlackholeActive;

        public BlackholeTcpForwarder(int targetPort)
        {
            _targetPort = targetPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public int ListenPort { get; }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var inbound = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    inbound.NoDelay = true;
                    var outbound = new TcpClient { NoDelay = true };
                    await outbound.ConnectAsync(IPAddress.Loopback, _targetPort).ConfigureAwait(false);

                    lock (_openSockets)
                    {
                        _openSockets.Add(inbound);
                        _openSockets.Add(outbound);
                    }

                    _ = PumpHalfAsync(inbound, outbound);
                    _ = PumpHalfAsync(outbound, inbound);
                }
            }
            catch
            {
                // Listener stopped.
            }
        }

        private async Task PumpHalfAsync(TcpClient from, TcpClient to)
        {
            byte[] buf = new byte[8192];
            try
            {
                var src = from.GetStream();
                var dst = to.GetStream();
                while (!_cts.IsCancellationRequested)
                {
                    if (BlackholeActive)
                    {
                        // Hold both TCP sockets open without reading or forwarding!
                        await Task.Delay(50, _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    int n = await src.ReadAsync(buf, 0, buf.Length, _cts.Token).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        try { to.Close(); } catch { }
                        return;
                    }

                    if (BlackholeActive)
                    {
                        // Swallow in-flight bytes without closing either connection!
                        continue;
                    }

                    await dst.WriteAsync(buf, 0, n, _cts.Token).ConfigureAwait(false);
                    await dst.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                if (!BlackholeActive)
                {
                    try { to.Close(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            lock (_openSockets)
            {
                for (int i = 0; i < _openSockets.Count; i++)
                {
                    try { _openSockets[i].Close(); } catch { }
                }
                _openSockets.Clear();
            }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Zero-urlacl, zero-admin loopback HTTP + RFC 6455 WebSocket Hub server over TcpListener(127.0.0.1, 0).
    /// </summary>
    private sealed class MinimalLoopbackHubServer : IDisposable
    {
        private static readonly UTF8Encoding Utf8 = new(false);

        private sealed class WsPeer
        {
            public required NetworkStream Stream { get; init; }
            public required TcpClient Client { get; init; }
            public required string DeviceId { get; init; }
            public required string DeviceName { get; init; }
            public SemaphoreSlim WriteLock { get; } = new(1, 1);
            public Func<ClipboardEvent, string?, bool> Filter { get; set; } = ReceiverPolicy.CreateFilter(null);
            public volatile bool Closed;
        }

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _stateLock = new();
        private readonly List<WsPeer> _peers = new();
        private readonly Dictionary<string, WsPeer> _peersByDeviceId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Func<ClipboardEvent, string?, bool>> _filtersByDeviceId = new(StringComparer.Ordinal);
        private readonly List<ClipboardEvent> _history = new();
        private readonly Dictionary<string, string> _receipts = new(StringComparer.Ordinal);
        private int _nextSeq = 1;
        private int _receivedClipboardUpdates;

        public int ReceivedClipboardUpdates => Volatile.Read(ref _receivedClipboardUpdates);
        public string ExpectedToken { get; set; } = string.Empty;
        public int Port { get; }

        public MinimalLoopbackHubServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var tcp = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    tcp.NoDelay = true;
                    _ = Task.Run(() => HandleConnectionAsync(tcp));
                }
            }
            catch
            {
                // Stopped.
            }
        }

        private async Task HandleConnectionAsync(TcpClient tcp)
        {
            NetworkStream stream = tcp.GetStream();
            var (method, target, headers) = await ReadHttpHeaderAsync(stream).ConfigureAwait(false);
            if (string.IsNullOrEmpty(method))
            {
                tcp.Close();
                return;
            }

            if (!IsAuthorized(headers))
            {
                await WriteHttpJsonAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}").ConfigureAwait(false);
                tcp.Close();
                return;
            }

            var uri = new Uri("http://127.0.0.1" + target);
            if (headers.TryGetValue("Upgrade", out string? upg)
                && upg.Equals("websocket", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath == "/v1/ws")
            {
                await HandleWebSocketUpgradeAsync(tcp, stream, uri, headers).ConfigureAwait(false);
                return;
            }

            await HandleRestRequestAsync(stream, method, uri).ConfigureAwait(false);
            tcp.Close();
        }

        private bool IsAuthorized(Dictionary<string, string> headers)
        {
            if (string.IsNullOrEmpty(ExpectedToken)) return true;
            return headers.TryGetValue("Authorization", out string? auth)
                && auth == "Bearer " + ExpectedToken;
        }

        private async Task HandleRestRequestAsync(NetworkStream stream, string method, Uri uri)
        {
            string path = uri.AbsolutePath;
            if (method == "GET" && path == "/v1/config")
            {
                await WriteHttpJsonAsync(stream, 200, "OK", "{\"type\":\"hub.config\",\"receiverPolicyRevision\":true,\"historyDisplayLimit\":30,\"maxHistoryEntries\":150}").ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/v1/devices")
            {
                string json;
                lock (_stateLock)
                {
                    var obj = new JsonObject();
                    obj.Set("devices", BuildDevicesArrayLocked());
                    json = JsonLite.SerializeObject(obj);
                }
                await WriteHttpJsonAsync(stream, 200, "OK", json).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/v1/history")
            {
                var q = ParseQuery(uri.Query);
                q.TryGetValue("deviceId", out string? deviceId);
                int limit = q.TryGetValue("limit", out string? lStr) && int.TryParse(lStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) ? l : 30;

                string json;
                lock (_stateLock)
                {
                    var filter = _filtersByDeviceId.TryGetValue(deviceId ?? "", out var f) ? f : ReceiverPolicy.CreateFilter(null);
                    var matching = new List<ClipboardEvent>();
                    for (int i = 0; i < _history.Count; i++)
                    {
                        var e = _history[i];
                        if (e.SourceDeviceId == deviceId || filter(e, deviceId))
                        {
                            matching.Add(e);
                        }
                    }
                    int start = Math.Max(0, matching.Count - limit);
                    var arr = new List<JsonValue>();
                    for (int i = start; i < matching.Count; i++)
                    {
                        arr.Add(JsonValue.FromObject(matching[i].ToJson()));
                    }
                    var obj = new JsonObject();
                    obj.Set("events", JsonValue.FromArray(arr));
                    json = JsonLite.SerializeObject(obj);
                }
                await WriteHttpJsonAsync(stream, 200, "OK", json).ConfigureAwait(false);
                return;
            }

            if (method == "DELETE" && path == "/v1/history")
            {
                int count;
                WsPeer[] peersSnapshot;
                lock (_stateLock)
                {
                    count = _history.Count;
                    _history.Clear();
                    peersSnapshot = _peers.ToArray();
                }
                for (int i = 0; i < peersSnapshot.Length; i++)
                {
                    await SendWsTextAsync(peersSnapshot[i], "{\"type\":\"hub.history-cleared\"}").ConfigureAwait(false);
                }
                await WriteHttpJsonAsync(stream, 200, "OK", $"{{\"cleared\":{count}}}").ConfigureAwait(false);
                return;
            }

            await WriteHttpJsonAsync(stream, 404, "Not Found", "{\"error\":\"not found\"}").ConfigureAwait(false);
        }

        private async Task HandleWebSocketUpgradeAsync(TcpClient tcp, NetworkStream stream, Uri uri, Dictionary<string, string> headers)
        {
            if (!headers.TryGetValue("Sec-WebSocket-Key", out string? wsKey) || string.IsNullOrEmpty(wsKey))
            {
                tcp.Close();
                return;
            }

            var q = ParseQuery(uri.Query);
            q.TryGetValue("deviceId", out string? deviceId);
            if (string.IsNullOrEmpty(deviceId)) deviceId = "unknown";
            q.TryGetValue("deviceName", out string? deviceName);
            if (string.IsNullOrEmpty(deviceName)) deviceName = deviceId;

            string acceptKey;
            using (var sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                acceptKey = Convert.ToBase64String(hash);
            }

            string handshake =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
            byte[] hsBytes = Encoding.ASCII.GetBytes(handshake);
            await stream.WriteAsync(hsBytes, 0, hsBytes.Length, _cts.Token).ConfigureAwait(false);

            var peer = new WsPeer
            {
                Client = tcp,
                Stream = stream,
                DeviceId = deviceId!,
                DeviceName = deviceName!
            };

            WsPeer? evicted = null;
            lock (_stateLock)
            {
                if (_peersByDeviceId.TryGetValue(peer.DeviceId, out var oldPeer))
                {
                    _peers.Remove(oldPeer);
                    oldPeer.Closed = true;
                    evicted = oldPeer;
                }
                _peers.Add(peer);
                _peersByDeviceId[peer.DeviceId] = peer;
            }

            if (evicted != null)
            {
                await SendWsCloseAsync(evicted, 4000, "device replaced").ConfigureAwait(false);
                try { evicted.Client.Close(); } catch { }
            }

            await SendWsTextAsync(peer, "{\"type\":\"hub.config\",\"receiverPolicyRevision\":true,\"historyDisplayLimit\":30,\"maxHistoryEntries\":150}").ConfigureAwait(false);
            await BroadcastDevicesAsync().ConfigureAwait(false);

            try
            {
                await ReadWsLoopAsync(peer).ConfigureAwait(false);
            }
            finally
            {
                bool removed = false;
                lock (_stateLock)
                {
                    if (!peer.Closed)
                    {
                        peer.Closed = true;
                        removed = _peers.Remove(peer);
                        if (_peersByDeviceId.TryGetValue(peer.DeviceId, out var cur) && ReferenceEquals(cur, peer))
                        {
                            _peersByDeviceId.Remove(peer.DeviceId);
                        }
                    }
                }
                try { tcp.Close(); } catch { }
                if (removed)
                {
                    await BroadcastDevicesAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task ReadWsLoopAsync(WsPeer peer)
        {
            using var messageBuf = new MemoryStream();
            int activeOpcode = -1;

            while (!_cts.IsCancellationRequested && !peer.Closed)
            {
                byte[] hdr2 = new byte[2];
                if (!await ReadExactAsync(peer.Stream, hdr2, 2).ConfigureAwait(false))
                {
                    return;
                }

                bool fin = (hdr2[0] & 0x80) != 0;
                int opcode = hdr2[0] & 0x0F;
                bool masked = (hdr2[1] & 0x80) != 0;
                long payloadLen = hdr2[1] & 0x7F;

                if (payloadLen == 126)
                {
                    byte[] ext = new byte[2];
                    if (!await ReadExactAsync(peer.Stream, ext, 2).ConfigureAwait(false)) return;
                    payloadLen = (ext[0] << 8) | ext[1];
                }
                else if (payloadLen == 127)
                {
                    byte[] ext = new byte[8];
                    if (!await ReadExactAsync(peer.Stream, ext, 8).ConfigureAwait(false)) return;
                    payloadLen = 0;
                    for (int i = 0; i < 8; i++) payloadLen = (payloadLen << 8) | ext[i];
                }

                byte[] maskKey = new byte[4];
                if (masked && !await ReadExactAsync(peer.Stream, maskKey, 4).ConfigureAwait(false))
                {
                    return;
                }

                byte[] payload = new byte[(int)payloadLen];
                if (payloadLen > 0 && !await ReadExactAsync(peer.Stream, payload, (int)payloadLen).ConfigureAwait(false))
                {
                    return;
                }

                if (masked)
                {
                    for (int i = 0; i < payload.Length; i++)
                    {
                        payload[i] ^= maskKey[i & 3];
                    }
                }

                if (opcode == 0x8) // Close
                {
                    await SendWsCloseAsync(peer, 1000, "").ConfigureAwait(false);
                    return;
                }
                if (opcode == 0x9) // Ping -> reply Pong
                {
                    await SendWsFrameAsync(peer, 0xA, payload).ConfigureAwait(false);
                    continue;
                }
                if (opcode == 0xA) // Pong (e.g. ClientWebSocket KeepAliveInterval unsolicited Pong)
                {
                    continue;
                }

                if (opcode != 0)
                {
                    activeOpcode = opcode;
                    messageBuf.SetLength(0);
                }

                if (payload.Length > 0)
                {
                    messageBuf.Write(payload, 0, payload.Length);
                }

                if (fin && activeOpcode == 0x1)
                {
                    string text = Utf8.GetString(messageBuf.GetBuffer(), 0, (int)messageBuf.Length);
                    messageBuf.SetLength(0);
                    activeOpcode = -1;
                    await HandleWsMessageAsync(peer, text).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleWsMessageAsync(WsPeer sender, string rawJson)
        {
            var input = JsonLite.ParseObject(rawJson);
            string? type = input.GetStringOrNull("type");

            if (type == "client.receiver-policy")
            {
                int? rev = input.GetIntOrNull("policyRevision");
                var polObj = input.GetObjectOrNull("policy");
                var policy = new ReceiverPolicy(
                    ReadStrList(polObj?.GetArrayOrNull("allowedSourceDeviceIds")),
                    ReadStrList(polObj?.GetArrayOrNull("blockedSourceDeviceIds")),
                    ReadStrList(polObj?.GetArrayOrNull("blockedSourceIps")));
                var filter = ReceiverPolicy.CreateFilter(policy);

                lock (_stateLock)
                {
                    sender.Filter = filter;
                    _filtersByDeviceId[sender.DeviceId] = filter;
                }

                var reply = new JsonObject();
                reply.Set("type", JsonValue.FromString("hub.receiver-policy-updated"));
                if (rev.HasValue) reply.Set("policyRevision", JsonValue.FromNumber(rev.Value));
                await SendWsTextAsync(sender, JsonLite.SerializeObject(reply)).ConfigureAwait(false);
                return;
            }

            if (type == "clipboard.update")
            {
                Interlocked.Increment(ref _receivedClipboardUpdates);
                var incoming = ClipboardEvent.FromJson(input);
                if (incoming == null) return;
                byte[] decoded = Hashing.DecodedBytesFor(incoming.ContentType, incoming.Content);
                string sha = Hashing.Sha256Hex(decoded);

                ClipboardEvent? stored = null;
                bool duplicate = false;
                WsPeer[] peersSnapshot;

                lock (_stateLock)
                {
                    string? receiptKey = !string.IsNullOrEmpty(incoming.ClientEventId)
                        ? $"{sender.DeviceId}:{incoming.ClientEventId}"
                        : null;

                    if (receiptKey != null && _receipts.ContainsKey(receiptKey))
                    {
                        duplicate = true;
                    }
                    else
                    {
                        if (receiptKey != null) _receipts[receiptKey] = sha;
                        stored = incoming with
                        {
                            Id = Guid.NewGuid().ToString("D"),
                            Sequence = _nextSeq++,
                            CreatedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                            SourceDeviceId = sender.DeviceId,
                            SourceIp = "127.0.0.1",
                            ByteLength = decoded.Length,
                            Sha256 = sha
                        };
                        _history.Add(stored);
                    }
                    peersSnapshot = _peers.ToArray();
                }

                if (duplicate)
                {
                    var dup = new JsonObject();
                    dup.Set("type", JsonValue.FromString("clipboard.ack"));
                    dup.Set("clientEventId", JsonValue.FromString(incoming.ClientEventId));
                    dup.Set("status", JsonValue.FromString("duplicate"));
                    await SendWsTextAsync(sender, JsonLite.SerializeObject(dup)).ConfigureAwait(false);
                    return;
                }

                string serialized = JsonLite.SerializeObject(stored!.ToJson());
                for (int i = 0; i < peersSnapshot.Length; i++)
                {
                    var p = peersSnapshot[i];
                    if (ReferenceEquals(p, sender) || p.Filter(stored, p.DeviceId))
                    {
                        await SendWsTextAsync(p, serialized).ConfigureAwait(false);
                    }
                }

                if (!string.IsNullOrEmpty(incoming.ClientEventId))
                {
                    var ack = new JsonObject();
                    ack.Set("type", JsonValue.FromString("clipboard.ack"));
                    ack.Set("clientEventId", JsonValue.FromString(incoming.ClientEventId));
                    ack.Set("id", JsonValue.FromString(stored.Id));
                    ack.Set("status", JsonValue.FromString("stored"));
                    await SendWsTextAsync(sender, JsonLite.SerializeObject(ack)).ConfigureAwait(false);
                }
            }
        }

        private async Task BroadcastDevicesAsync()
        {
            string serialized;
            WsPeer[] snapshot;
            lock (_stateLock)
            {
                var msg = new JsonObject();
                msg.Set("type", JsonValue.FromString("hub.devices"));
                msg.Set("devices", BuildDevicesArrayLocked());
                serialized = JsonLite.SerializeObject(msg);
                snapshot = _peers.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                await SendWsTextAsync(snapshot[i], serialized).ConfigureAwait(false);
            }
        }

        private JsonValue BuildDevicesArrayLocked()
        {
            var arr = new List<JsonValue>(_peers.Count);
            for (int i = 0; i < _peers.Count; i++)
            {
                var p = _peers[i];
                if (!p.Closed)
                {
                    arr.Add(JsonValue.FromObject(new Device(p.DeviceId, p.DeviceName, "127.0.0.1", "2026-12-03T00:00:00.000Z").ToJson()));
                }
            }
            return JsonValue.FromArray(arr);
        }

        private async Task SendWsTextAsync(WsPeer peer, string text)
        {
            byte[] utf8 = Utf8.GetBytes(text);
            // Exercise multi-frame continuation from server to client when payload > 32 KB!
            const int maxFrame = 32 * 1024;
            if (utf8.Length <= maxFrame)
            {
                await SendWsFrameAsync(peer, 0x1, utf8, fin: true).ConfigureAwait(false);
                return;
            }

            await peer.WriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                int offset = 0;
                bool first = true;
                while (offset < utf8.Length)
                {
                    int len = Math.Min(maxFrame, utf8.Length - offset);
                    bool fin = offset + len >= utf8.Length;
                    byte[] slice = new byte[len];
                    Buffer.BlockCopy(utf8, offset, slice, 0, len);
                    await WriteRawWsFrameUnlockedAsync(peer.Stream, first ? 0x1 : 0x0, slice, fin).ConfigureAwait(false);
                    offset += len;
                    first = false;
                }
            }
            catch { }
            finally
            {
                peer.WriteLock.Release();
            }
        }

        private static async Task SendWsCloseAsync(WsPeer peer, ushort code, string reason)
        {
            byte[] reasonBytes = Utf8.GetBytes(reason);
            byte[] payload = new byte[2 + reasonBytes.Length];
            payload[0] = (byte)(code >> 8);
            payload[1] = (byte)(code & 0xFF);
            Buffer.BlockCopy(reasonBytes, 0, payload, 2, reasonBytes.Length);
            await SendWsFrameAsync(peer, 0x8, payload, fin: true).ConfigureAwait(false);
        }

        private static async Task SendWsFrameAsync(WsPeer peer, int opcode, byte[] payload, bool fin = true)
        {
            await peer.WriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await WriteRawWsFrameUnlockedAsync(peer.Stream, opcode, payload, fin).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                peer.WriteLock.Release();
            }
        }

        private static async Task WriteRawWsFrameUnlockedAsync(NetworkStream stream, int opcode, byte[] payload, bool fin)
        {
            using var ms = new MemoryStream(10 + payload.Length);
            ms.WriteByte((byte)((fin ? 0x80 : 0x00) | (opcode & 0x0F)));
            if (payload.Length < 126)
            {
                ms.WriteByte((byte)payload.Length);
            }
            else if (payload.Length <= ushort.MaxValue)
            {
                ms.WriteByte(126);
                ms.WriteByte((byte)(payload.Length >> 8));
                ms.WriteByte((byte)(payload.Length & 0xFF));
            }
            else
            {
                ms.WriteByte(127);
                long len = payload.Length;
                for (int shift = 56; shift >= 0; shift -= 8)
                {
                    ms.WriteByte((byte)((len >> shift) & 0xFF));
                }
            }
            if (payload.Length > 0)
            {
                ms.Write(payload, 0, payload.Length);
            }
            byte[] frame = ms.ToArray();
            await stream.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static async Task<(string Method, string Target, Dictionary<string, string> Headers)> ReadHttpHeaderAsync(NetworkStream stream)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var buf = new MemoryStream();
            byte[] one = new byte[1];
            int matchState = 0;

            while (buf.Length < 16384)
            {
                int n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                if (n <= 0) return ("", "", headers);
                byte b = one[0];
                buf.WriteByte(b);

                if ((matchState == 0 || matchState == 2) && b == '\r') matchState++;
                else if ((matchState == 1 || matchState == 3) && b == '\n') matchState++;
                else matchState = b == '\r' ? 1 : 0;

                if (matchState == 4) break;
            }

            string raw = Encoding.ASCII.GetString(buf.GetBuffer(), 0, (int)buf.Length);
            string[] lines = raw.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return ("", "", headers);

            string[] reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2) return ("", "", headers);

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                }
            }
            return (reqParts[0], reqParts[1], headers);
        }

        private static async Task WriteHttpJsonAsync(NetworkStream stream, int statusCode, string reason, string jsonBody)
        {
            byte[] bodyBytes = Utf8.GetBytes(jsonBody);
            string header =
                $"HTTP/1.1 {statusCode} {reason}\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n\r\n";
            byte[] hdrBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length).ConfigureAwait(false);
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = await stream.ReadAsync(buffer, offset, count - offset).ConfigureAwait(false);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        private static List<string> ReadStrList(IReadOnlyList<JsonValue>? arr)
        {
            var res = new List<string>();
            if (arr == null) return res;
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i].Kind == JsonKind.String) res.Add(arr[i].AsString());
            }
            return res;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(query)) return dict;
            string q = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
            foreach (string part in q.Split('&'))
            {
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                if (eq < 0) dict[Uri.UnescapeDataString(part)] = "";
                else dict[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return dict;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            lock (_stateLock)
            {
                for (int i = 0; i < _peers.Count; i++)
                {
                    try { _peers[i].Client.Close(); } catch { }
                }
                _peers.Clear();
            }
            _cts.Dispose();
        }
    }
}
