using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.Tests;

public static class PlatformUnitTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    // 3x2 RGBA PNG (odd width=3 exercises DIB stride alignment; includes semi-transparent A=128, A=64, fully transparent A=0, and opaque A=255)
    private const string Sample3x2RgbaPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAYAAACddGYaAAAAI0lEQVR4nGM4kWLUwMDAwBDA/+E/A8+JZIf/////Z2Ri/gcAePwKpOXqvzQAAAAASUVORK5CYII=";

    // Valid 1x1 lossless WebP (VP8L)
    private const string Sample1x1WebpBase64 =
        "UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==";

    public static void Register(TestRegistry r)
    {
        r.AddNative("WicAndPixelFingerprint", "Pure-memory WIC + DibCodec produces identical PixelFingerprint across PNG, re-encoded PNG, CF_DIBV5, and CF_DIB for semi-transparent and fully transparent pixels, and distinct hashes for distinct pixels", () =>
        {
            byte[] pngBytes = Convert.FromBase64String(Sample3x2RgbaPngBase64);
            var wicDecoded = WicDecoder.Default.DecodeToBgra(pngBytes, "image/png");
            AssertEx.Equal(3, wicDecoded.Width);
            AssertEx.Equal(2, wicDecoded.Height);

            string fpOriginalPng = PixelFingerprint.Compute(wicDecoded.Width, wicDecoded.Height, wicDecoded.BgraPixels);

            // Re-encode through GDI+ Bitmap -> PNG -> WIC decode
            using var argbBmp = WicDecoder.CreateBitmapFromBgra(wicDecoded.Width, wicDecoded.Height, wicDecoded.BgraPixels);
            AssertEx.Equal(fpOriginalPng, PixelFingerprint.Compute(argbBmp));
            byte[] reencodedPng = WicDecoder.EncodePng(argbBmp);
            var redecoded = WicDecoder.Default.DecodeToBgra(reencodedPng, "image/png");
            AssertEx.Equal(fpOriginalPng, PixelFingerprint.Compute(redecoded.Width, redecoded.Height, redecoded.BgraPixels));

            // Round-trip through CF_DIBV5 (124-byte BITMAPV5HEADER + bottom-up 32bpp BGRA)
            byte[] dibV5 = DibCodec.BuildDibV5(wicDecoded.Width, wicDecoded.Height, wicDecoded.BgraPixels);
            AssertEx.True(DibCodec.TryParseDib(dibV5, out var fromDibV5) && fromDibV5 != null);
            AssertEx.Equal(fpOriginalPng, PixelFingerprint.Compute(fromDibV5!.Width, fromDibV5.Height, fromDibV5.BgraPixels));

            // Round-trip through CF_DIB (40-byte BITMAPINFOHEADER + bottom-up 32bpp BGRA)
            byte[] dib = DibCodec.BuildDib(wicDecoded.Width, wicDecoded.Height, wicDecoded.BgraPixels);
            AssertEx.True(DibCodec.TryParseDib(dib, out var fromDib) && fromDib != null);
            AssertEx.Equal(fpOriginalPng, PixelFingerprint.Compute(fromDib!.Width, fromDib.Height, fromDib.BgraPixels));

            // Transparent pixel with non-zero hidden RGB [B=77, G=88, R=99, A=0] canonicalizes identically to [0,0,0,0]
            byte[] nonZeroHiddenRgb = (byte[])wicDecoded.BgraPixels.Clone();
            // Pixel (1, 0) at offset 4 has A == 0 in Sample3x2RgbaPngBase64
            AssertEx.Equal((byte)0, nonZeroHiddenRgb[7]);
            nonZeroHiddenRgb[4] = 77;
            nonZeroHiddenRgb[5] = 88;
            nonZeroHiddenRgb[6] = 99;
            nonZeroHiddenRgb[7] = 0;
            AssertEx.Equal(fpOriginalPng, PixelFingerprint.Compute(wicDecoded.Width, wicDecoded.Height, nonZeroHiddenRgb));

            // Changing a visible semi-transparent pixel's alpha (128 -> 129) or color (200 -> 201) yields a distinct fingerprint
            byte[] mutatedAlpha = (byte[])wicDecoded.BgraPixels.Clone();
            mutatedAlpha[3] ^= 1;
            AssertEx.NotEqual(fpOriginalPng, PixelFingerprint.Compute(wicDecoded.Width, wicDecoded.Height, mutatedAlpha));

            byte[] mutatedColor = (byte[])wicDecoded.BgraPixels.Clone();
            mutatedColor[2] ^= 1;
            AssertEx.NotEqual(fpOriginalPng, PixelFingerprint.Compute(wicDecoded.Width, wicDecoded.Height, mutatedColor));

            // Opaque image encoded as PNG vs JPEG (solid uniform color avoids DCT rounding) yields identical fingerprint
            using var solidBmp = new Bitmap(8, 8, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(solidBmp))
            {
                g.Clear(Color.FromArgb(255, 0, 0, 0));
            }
            byte[] solidPng = WicDecoder.EncodePng(solidBmp);
            byte[] solidJpeg;
            using (var ms = new MemoryStream())
            {
                solidBmp.Save(ms, ImageFormat.Jpeg);
                solidJpeg = ms.ToArray();
            }
            var decPng = WicDecoder.Default.DecodeToBgra(solidPng, "image/png");
            var decJpeg = WicDecoder.Default.DecodeToBgra(solidJpeg, "image/jpeg");
            AssertEx.Equal(
                PixelFingerprint.Compute(decPng.Width, decPng.Height, decPng.BgraPixels),
                PixelFingerprint.Compute(decJpeg.Width, decJpeg.Height, decJpeg.BgraPixels));

            // Lossless WebP VP8L decodes via WIC on Windows 10/11 (or throws CodecUnavailableException if stripped SKU)
            byte[] webpBytes = Convert.FromBase64String(Sample1x1WebpBase64);
            try
            {
                var webpDec = WicDecoder.Default.DecodeToBgra(webpBytes, "image/webp");
                AssertEx.Equal(1, webpDec.Width);
                AssertEx.Equal(1, webpDec.Height);
            }
            catch (CodecUnavailableException ex)
            {
                AssertEx.Equal("image/webp", ex.ContentType);
            }
        });

        r.AddNative("WicAndPixelFingerprint", "Missing WebP WIC codec throws CodecUnavailableException before clipboard write and returns null placeholder in ThumbnailCache", () =>
        {
            var missingWebpDecoder = new WicDecoder { SimulateMissingWebpCodec = true };
            var adapter = new WindowsClipboardAdapter(missingWebpDecoder);
            var webpEvent = new ClipboardEvent(
                Id: "webp-1",
                ContentType: "image/webp",
                Encoding: "base64",
                Content: Sample1x1WebpBase64);

            var ex = AssertEx.Throws<CodecUnavailableException>(() =>
                adapter.PrepareWrite(webpEvent, Hashing.HashEventPayload(webpEvent)));
            AssertEx.Equal("image/webp", ex.ContentType);

            using var thumbCache = new ThumbnailCache(initialCapacity: 8, decoder: missingWebpDecoder);
            AssertEx.Null(thumbCache.GetOrCreate(webpEvent));
        });

        r.AddNativeAsync("ConfigStoreAcl", "ConfigStore ACL service records Applied, DegradedUnsupportedFileSystem, DegradedAccessDenied, and DegradedUnverified while preserving zero-TOCTOU creation and atomic saves", async () =>
        {
            using var sandbox = new TempSandboxDir();

            // 1. Applied: verifies CreateRestrictedWriteStream is used before writing token bytes, no fallback callback fired
            int fallbackCount = 0;
            var appliedAcl = new StubFileAclService(AclApplyStatus.Applied);
            var storeApplied = new ConfigStore(new ConfigStoreOptions
            {
                Path = sandbox.Combine("applied\\config.json"),
                AclService = appliedAcl,
                OnAclFallback = _ => fallbackCount++,
                Env = new Dictionary<string, string?> { ["CLIPBOARD_CLIENT_TOKEN"] = "tok-applied" }
            });
            await storeApplied.LoadAsync();
            AssertEx.Equal(AclApplyStatus.Applied, storeApplied.LastAclResult!.Status);
            AssertEx.Equal(1, appliedAcl.CreateStreamCalls);
            AssertEx.Equal(0, fallbackCount);

            // Re-loading an existing file without rewriting still tightens file ACL via RestrictFileToCurrentUser
            int beforeRestrictCalls = appliedAcl.RestrictFileCalls;
            var reloadStore = new ConfigStore(new ConfigStoreOptions
            {
                Path = storeApplied.FilePath,
                AclService = appliedAcl,
                Env = new Dictionary<string, string?>()
            });
            await reloadStore.LoadAsync();
            AssertEx.True(appliedAcl.RestrictFileCalls > beforeRestrictCalls);
            AssertEx.Equal(AclApplyStatus.Applied, reloadStore.LastAclResult!.Status);

            // 2. DegradedUnsupportedFileSystem (e.g. FAT32/exFAT portable drive), DegradedAccessDenied, DegradedUnverified
            foreach (var status in new[]
            {
                AclApplyStatus.DegradedUnsupportedFileSystem,
                AclApplyStatus.DegradedAccessDenied,
                AclApplyStatus.DegradedUnverified
            })
            {
                var reported = new List<FileAclResult>();
                var stubAcl = new StubFileAclService(status);
                string cfgPath = sandbox.Combine($"{status}\\config.json");
                var degradedStore = new ConfigStore(new ConfigStoreOptions
                {
                    Path = cfgPath,
                    AclService = stubAcl,
                    OnAclFallback = r => reported.Add(r),
                    Env = new Dictionary<string, string?>()
                });

                await degradedStore.LoadAsync();
                await degradedStore.UpdateAsync(new SettingsPatch { DeviceName = $"SavedOn-{status}" });

                AssertEx.Equal(status, degradedStore.LastAclResult!.Status);
                AssertEx.Equal(1, reported.Count, "ACL fallback notice should fire once per ConfigStore instance.");
                AssertEx.Equal(status, reported[0].Status);
                AssertEx.Equal($"SavedOn-{status}", JsonLite.ParseObject(File.ReadAllText(cfgPath, Utf8NoBom)).GetStringOrNull("deviceName"));
            }
        });

        r.AddNative("ThumbnailCache", "ThumbnailCache downscales oversized images via WIC, enforces LRU bound, and disposes evicted Bitmaps", () =>
        {
            using var bigBmp = new Bitmap(400, 200, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bigBmp))
            {
                g.Clear(Color.FromArgb(200, 30, 140, 220));
            }
            string base64 = Convert.ToBase64String(WicDecoder.EncodePng(bigBmp));

            using var cache = new ThumbnailCache(initialCapacity: 2);
            var e1 = new ClipboardEvent(Id: "img-1", ContentType: "image/png", Encoding: "base64", Content: base64);
            var e2 = new ClipboardEvent(Id: "img-2", ContentType: "image/png", Encoding: "base64", Content: base64);
            var e3 = new ClipboardEvent(Id: "img-3", ContentType: "image/png", Encoding: "base64", Content: base64);

            var t1 = cache.GetOrCreate(e1, maxEdge: 160);
            AssertEx.NotNull(t1);
            AssertEx.Equal(160, t1!.Width);
            AssertEx.Equal(80, t1.Height);
            AssertEx.True(ReferenceEquals(t1, cache.GetOrCreate(e1, maxEdge: 160)));

            var t2 = cache.GetOrCreate(e2, maxEdge: 160);
            AssertEx.NotNull(t2);
            // Touch e1 so e2 becomes least-recently-used
            _ = cache.GetOrCreate(e1, maxEdge: 160);

            var t3 = cache.GetOrCreate(e3, maxEdge: 160);
            AssertEx.NotNull(t3);
            AssertEx.Equal(2, cache.Count);

            // e2 was evicted and its GDI+ Bitmap must be disposed (accessing Width throws ArgumentException)
            AssertEx.Throws<ArgumentException>(() => _ = t2!.Width);
            AssertEx.Equal(160, t1.Width);

            cache.Clear();
            AssertEx.Equal(0, cache.Count);
            AssertEx.Throws<ArgumentException>(() => _ = t1.Width);
            AssertEx.Throws<ArgumentException>(() => _ = t3!.Width);
        });

        r.AddNative("MemoryTrimmer", "MemoryTrimmer ignores small payloads, debounces >256 KB payloads, and compacts LOH on idle", () =>
        {
            var scheduler = new ManualTimerScheduler();
            int collections = 0;
            using var trimmer = new MemoryTrimmer(
                thresholdBytes: 256 * 1024,
                idleDelayMs: 3_000,
                scheduler: scheduler,
                collectActionOverride: () => collections++);

            trimmer.NotifyPayloadProcessed(100 * 1024);
            scheduler.AdvanceBy(5_000);
            AssertEx.Equal(0, collections);

            trimmer.NotifyPayloadProcessed(512 * 1024);
            scheduler.AdvanceBy(2_000);
            trimmer.NotifyPayloadProcessed(1024 * 1024); // resets 3s debounce
            scheduler.AdvanceBy(2_000);
            AssertEx.Equal(0, collections);

            scheduler.AdvanceBy(1_000);
            AssertEx.Equal(1, collections);
            AssertEx.Equal(1, trimmer.TrimCount);

            // Exercise real LOH compaction helper once to ensure zero runtime exceptions on .NET Framework 4.8
            MemoryTrimmer.CompactLargeObjectHeapNow();
        });

        r.AddNativeAsync("ForegroundSampler", "ForegroundSampler reads clipboard source without UIA, falls back to Win32 target on 1.5s UIA timeout, and abandons/replaces 15s hung UIA workers up to cap", async () =>
        {
            long nowMs = 1_000;
            var scheduler = new ManualTimerScheduler();
            var winBackend = new StubWin32WindowBackend
            {
                Foreground = new Win32WindowSnapshot(1001, 4242, "Notepad", "notepad", "Untitled - Notepad"),
                ClipboardOwner = new Win32WindowSnapshot(2002, 5353, "Chrome_WidgetWin_1", "chrome", "Docs")
            };

            bool hangUia = false;
            var unblockHungWorkers = new ManualResetEventSlim(false);

            using var sampler = new ForegroundSampler(new ForegroundSamplerOptions
            {
                SampleIntervalMs = 50,
                RequestTimeoutMs = 1_500,
                StallMs = 15_000,
                MaxAbandonedWorkers = 2,
                WindowBackend = winBackend,
                Scheduler = scheduler,
                Now = () => Interlocked.Read(ref nowMs),
                UiaProbeFactory = () => new DelegateUiaProbe(() =>
                {
                    if (Volatile.Read(ref hangUia))
                    {
                        unblockHungWorkers.Wait(5_000);
                    }
                    return new UiaFocusSnapshot(CanPaste: true, FocusedPid: 4242, ControlTypeId: 50004);
                })
            });

            try
            {
                sampler.Start();
                var fastTarget = await sampler.RequestForegroundTargetAsync();
                AssertEx.NotNull(fastTarget);
                AssertEx.Equal(1001L, fastTarget!.Hwnd);
                AssertEx.Equal(true, fastTarget.CanPaste);

                // Hang UIA: ReadClipboardSource remains instant, RequestForegroundTargetAsync falls back to Win32 (CanPaste = null)
                Volatile.Write(ref hangUia, true);
                var reqWhileHung = sampler.RequestForegroundTargetAsync();

                var ownerSource = sampler.ReadClipboardSource();
                AssertEx.Equal(5353, ownerSource.OwnerPid);
                AssertEx.Equal("chrome", ownerSource.ProcessName);

                // Wait briefly so worker enters ProbeFocusedElement, then trigger 1.5s request timeout
                await Task.Delay(30);
                scheduler.AdvanceBy(1_500);
                var fallbackTarget = await reqWhileHung;
                AssertEx.NotNull(fallbackTarget);
                AssertEx.Equal(1001L, fallbackTarget!.Hwnd);
                AssertEx.Null(fallbackTarget.CanPaste);

                // Advance clock past 15s stall threshold -> worker 1 abandoned, worker 2 spawned
                Interlocked.Add(ref nowMs, 16_000);
                sampler.CheckWorkerStall();
                AssertEx.Equal(1, sampler.AbandonedWorkerCount);
                AssertEx.Equal(2, sampler.WorkerSpawnCount);
            }
            finally
            {
                Volatile.Write(ref hangUia, false);
                unblockHungWorkers.Set();
                sampler.Stop();
                unblockHungWorkers.Dispose();
            }
        });

        r.AddNativeAsync("DirectPaster", "DirectPaster verifies SetForegroundWindow, final HWND/PID match, clipboard confirmation, and UIPI SendInput result", async () =>
        {
            var backend = new StubDirectPasteBackend();
            var paster = new DirectPaster(backend, ownPid: 100, settleDelayMs: 10);
            var validTarget = new ForegroundTargetInfo(Hwnd: 500, Pid: 200, ClassName: "Edit", CanPaste: true);

            // 1. Rejects own PID target
            AssertEx.Equal(
                DirectPasteOutcome.InvalidTarget,
                await paster.TryPasteAsync(new ForegroundTargetInfo(Hwnd: 500, Pid: 100)));

            // 2. SetForegroundWindow blocked by OS focus lock
            backend.SetForegroundResult = false;
            AssertEx.Equal(DirectPasteOutcome.ForegroundBlocked, await paster.TryPasteAsync(validTarget));
            AssertEx.Equal(0, backend.CtrlVCount);

            // 3. Another window stole focus during 140ms settle delay -> never send Ctrl+V!
            backend.SetForegroundResult = true;
            backend.CurrentForeground = (999, 300);
            AssertEx.Equal(DirectPasteOutcome.ForegroundMismatch, await paster.TryPasteAsync(validTarget));
            AssertEx.Equal(0, backend.CtrlVCount);

            // 4. Clipboard changed before final confirmation -> never send Ctrl+V!
            backend.CurrentForeground = (500, 200);
            AssertEx.Equal(
                DirectPasteOutcome.ClipboardChanged,
                await paster.TryPasteAsync(validTarget, confirmClipboardStillValid: () => false));
            AssertEx.Equal(0, backend.CtrlVCount);

            // 5. UIPI blocks SendInput into elevated target -> reports SendInputBlocked
            backend.SendCtrlVResult = false;
            AssertEx.Equal(
                DirectPasteOutcome.SendInputBlocked,
                await paster.TryPasteAsync(validTarget, confirmClipboardStillValid: () => true));

            // 6. All checks pass -> sends Ctrl+V and succeeds
            backend.SendCtrlVResult = true;
            AssertEx.Equal(
                DirectPasteOutcome.Succeeded,
                await paster.TryPasteAsync(validTarget, confirmClipboardStillValid: () => true));
            AssertEx.Equal(1, backend.CtrlVCount);
        });

        r.AddNativeAsync("SystemIntegration", "SingleInstanceGuard acquires primary lock and wakes primary instance via named event when second instance starts", async () =>
        {
            string id = Guid.NewGuid().ToString("N");
            string mutexName = $@"Local\ClipboardSync.UnitTest.Mutex.{id}";
            string eventName = $@"Local\ClipboardSync.UnitTest.Event.{id}";

            var wokenTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var primary = new SingleInstanceGuard(mutexName, eventName);
            AssertEx.True(primary.TryAcquire(() => wokenTcs.TrySetResult(true)));
            AssertEx.True(primary.IsPrimaryInstance);

            // Run secondary attempt on a separate thread because Windows Mutex is re-entrant on the same thread!
            bool secondaryAcquired = await Task.Run(() =>
            {
                using var secondary = new SingleInstanceGuard(mutexName, eventName);
                return secondary.TryAcquire(null);
            });

            AssertEx.False(secondaryAcquired);
            var completed = await Task.WhenAny(wokenTcs.Task, Task.Delay(2_000));
            AssertEx.True(ReferenceEquals(completed, wokenTcs.Task), "Primary instance should receive activation signal.");
        });

        r.AddNative("SystemIntegration", "AutoLaunchManager replaces Electron Run entries with the native entry and removes only its own entry when disabled", () =>
        {
            using var sandbox = new TempSandboxDir();
            string fakeElectronDir = sandbox.Combine("LegacyElectron");
            Directory.CreateDirectory(fakeElectronDir);
            File.WriteAllText(Path.Combine(fakeElectronDir, "chrome_100_percent.pak"), "pak", Utf8NoBom);
            string legacyExe = Path.Combine(fakeElectronDir, "ClipboardSync.exe");
            File.WriteAllText(legacyExe, "stub", Utf8NoBom);

            string nativeExe = sandbox.Combine("Native\\ClipboardSync.exe");
            var reg = new InMemoryAutoLaunchRegistry();
            reg.SetValue("electron.app.Clipboard Sync", $"\"{legacyExe}\"");
            reg.SetValue("LegacyCustomKey", $"\"{legacyExe}\" --hidden");
            reg.SetValue("OtherApp", "\"C:\\Program Files\\Other\\Other.exe\"");

            var mgr = new AutoLaunchManager(registry: reg, isDisabledByEnv: () => false);

            mgr.Apply(enabled: true, nativeExe);
            AssertEx.False(reg.Values.ContainsKey("electron.app.Clipboard Sync"));
            AssertEx.False(reg.Values.ContainsKey("LegacyCustomKey"));
            AssertEx.True(reg.Values.ContainsKey("OtherApp"));
            AssertEx.Equal($"\"{nativeExe}\"", reg.Values["ClipboardSync"]);

            // Disabling AutoLaunch removes native entry
            mgr.Apply(enabled: false, nativeExe);
            AssertEx.False(reg.Values.ContainsKey("ClipboardSync"));
        });

        r.AddNative("SystemIntegration", "PowerAndNetworkMonitor triggers immediate reconnect on resume and debounces rapid network changes", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var reasons = new List<string>();
            using var monitor = new PowerAndNetworkMonitor(
                reason => reasons.Add(reason),
                scheduler: scheduler,
                networkDebounceMs: 500,
                hookSystemEvents: false);

            monitor.Start();
            monitor.SimulateNetworkChanged();
            scheduler.AdvanceBy(200);
            monitor.SimulateNetworkChanged();
            scheduler.AdvanceBy(200);
            AssertEx.Equal(0, reasons.Count);

            scheduler.AdvanceBy(300);
            AssertEx.SequenceEqual(new[] { "network-changed" }, reasons);

            monitor.SimulatePowerResume();
            AssertEx.SequenceEqual(new[] { "network-changed", "power-resume" }, reasons);
        });
    }

    private sealed class StubFileAclService : IFileAclService
    {
        private readonly AclApplyStatus _status;
        public int CreateStreamCalls { get; private set; }
        public int RestrictFileCalls { get; private set; }

        public StubFileAclService(AclApplyStatus status) => _status = status;

        public FileAclResult RestrictDirectoryToCurrentUser(string directoryPath)
        {
            Directory.CreateDirectory(directoryPath);
            return new FileAclResult(_status, _status == AclApplyStatus.Applied ? null : "simulated");
        }

        public FileStream CreateRestrictedWriteStream(string filePath, out FileAclResult creationAclResult)
        {
            CreateStreamCalls++;
            creationAclResult = new FileAclResult(_status, _status == AclApplyStatus.Applied ? null : "simulated");
            return new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        }

        public FileAclResult RestrictFileToCurrentUser(string filePath)
        {
            RestrictFileCalls++;
            return new FileAclResult(_status, _status == AclApplyStatus.Applied ? null : "simulated");
        }
    }

    private sealed class StubWin32WindowBackend : IWin32WindowBackend
    {
        public Win32WindowSnapshot Foreground { get; set; } = new(0, 0, "", null, "");
        public Win32WindowSnapshot ClipboardOwner { get; set; } = new(0, 0, "", null, "");

        public Win32WindowSnapshot ReadForegroundWindow() => Foreground;
        public Win32WindowSnapshot ReadClipboardOwnerWindow() => ClipboardOwner;
    }

    private sealed class DelegateUiaProbe : IUiaFocusProbe
    {
        private readonly Func<UiaFocusSnapshot> _fn;
        public DelegateUiaProbe(Func<UiaFocusSnapshot> fn) => _fn = fn;
        public UiaFocusSnapshot ProbeFocusedElement() => _fn();
        public void Dispose() { }
    }

    private sealed class StubDirectPasteBackend : IDirectPasteBackend
    {
        public bool SetForegroundResult { get; set; } = true;
        public (long Hwnd, int Pid) CurrentForeground { get; set; } = (500, 200);
        public bool SendCtrlVResult { get; set; } = true;
        public int CtrlVCount { get; private set; }

        public bool SetForegroundWindow(long hwnd) => SetForegroundResult;
        public (long Hwnd, int Pid) GetForegroundWindowAndPid() => CurrentForeground;
        public Task DelayAsync(int milliseconds, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool SendCtrlV()
        {
            if (!SendCtrlVResult) return false;
            CtrlVCount++;
            return true;
        }
    }

    private sealed class InMemoryAutoLaunchRegistry : IAutoLaunchRegistryBackend
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, string> ReadAllValues() => new Dictionary<string, string>(Values, StringComparer.OrdinalIgnoreCase);
        public void SetValue(string valueName, string valueData) => Values[valueName] = valueData;
        public void DeleteValue(string valueName) => Values.Remove(valueName);
    }
}
