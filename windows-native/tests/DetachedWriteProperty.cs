using System;
using System.Runtime.CompilerServices;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.Tests;

internal static class DetachedWriteProperty
{
    // Called exclusively from the isolated STA clipboard worker.
    public static void Run()
    {
        if (!LoopbackAndClipboardIntegrationTests.IsExpectedDesktop(
            IsolatedWindowStationLauncher.GetCurrentProcessStationName(), IsolatedWindowStationLauncher.GetCurrentThreadDesktopName()))
            throw new InvalidOperationException("The detached-write property requires the isolated desktop.");
        var rng = new Random(0x51AC);
        for (int i = 0; i < 24; i++)
        {
            int width = rng.Next(1, 64), height = rng.Next(1, 48);
            var pixels = new byte[width * height * 4];
            rng.NextBytes(pixels);
            ClipboardSnapshot snapshot;
            if (i % 2 == 0) snapshot = ClipboardSnapshot.FromText(Convert.ToBase64String(pixels));
            else
            {
                using var bitmap = WicDecoder.CreateBitmapFromBgra(width, height, pixels);
                snapshot = ClipboardSnapshot.FromPng(WicDecoder.EncodePng(bitmap), PixelFingerprint.Compute(width, height, pixels));
            }
            ClipboardSnapshot? readback = null;
            bool busy = false;
            var adapter = new WindowsClipboardAdapter();
            var fake = new FakeClipboardAdapter {
                OnPrepareWrite = adapter.PrepareWrite,
                OnReadSnapshot = () => busy ? throw new InvalidOperationException("synthetic busy") : readback,
                OnResetCache = () => busy = true
            };
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions {
                Clipboard = fake, Hub = hub, LoopGuard = new ClipboardLoopGuard(), Scheduler = new ManualTimerScheduler(),
                SettingsProvider = () => new ClientSettings { DeviceId = "synthetic-local" }, DevicesProvider = Array.Empty<Device>
            });
            service.EstablishLocalBaseline();
            var prepared = WriteThenCancel(service, snapshot.ToEvent("synthetic-peer"));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            AssertEx.False(prepared.IsAlive, "Cancelled write evidence retained the prepared payload, case " + i);
            busy = false;
            readback = snapshot;
            service.PollLocalClipboard();
            AssertEx.Equal(0, hub.Sent.Count);
            readback = ClipboardSnapshot.FromText("fresh " + i);
            service.PollLocalClipboard();
            AssertEx.Equal(1, hub.Sent.Count);
            GC.KeepAlive(service);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WriteThenCancel(ClipboardSyncService service, ClipboardEvent evt)
    {
        var op = service.BeginWrite(evt, remote: true);
        AssertEx.True(op.HasWritten && op.Status == ClipboardWriteStatus.Pending);
        var reference = new WeakReference(op.Prepared!);
        service.CancelWrite();
        return reference;
    }
}
