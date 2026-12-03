using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public static class SyncServicePortedTests
{
    private static ClipboardSnapshot Snap(string content, string hash, string contentType = "text/plain", string encoding = "utf8", int? byteLength = null) =>
        new(contentType, encoding, content, byteLength ?? Hashing.DecodedBytesFor(contentType, content).Length, hash);

    public static void Register(TestRegistry r)
    {
        // =====================================================================
        // Ported from tests/client-sync-service.test.js (25 / 25)
        // =====================================================================
        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService sends local clipboard changes to allowed target devices", () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["main-pc"] = new(Send: true, Receive: true),
                        ["mac-mini"] = new(Send: false, Receive: true)
                    }
                },
                DevicesProvider = () => new[]
                {
                    new Device("macbook", Ip: "192.0.2.10"),
                    new Device("main-pc", Ip: "192.0.2.20"),
                    new Device("mac-mini", Ip: "192.0.2.30")
                },
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = Snap("hi", "hash-1");
            service.PollLocalClipboard();

            AssertEx.Equal(1, hub.Sent.Count);
            AssertEx.SequenceEqual(new[] { "main-pc" }, hub.Sent[0].TargetDeviceIds);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService does not broadcast the clipboard that existed before startup", () =>
        {
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => Snap("already there", "hash-0") },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();

            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService establishes startup baseline before the first timer poll", () =>
        {
            ClipboardSnapshot? snapshot = Snap("already there", "hash-0");
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                PollMs = 60_000,
                Scheduler = new ManualTimerScheduler()
            });

            service.Start();
            service.PollLocalClipboard();
            snapshot = Snap("copied after startup", "hash-1");
            service.PollLocalClipboard();
            service.Stop();

            AssertEx.Equal(1, hub.Sent.Count);
            AssertEx.Equal("copied after startup", hub.Sent[0].Snapshot.Content);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService writes allowed remote events without rebroadcasting them", () =>
        {
            var written = new List<ClipboardEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => Snap("remote", "remote-hash"),
                    OnWriteEvent = evt => written.Add(evt)
                },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            var evt = new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "text/plain",
                Encoding: "utf8",
                Content: "remote",
                Sha256: "remote-hash");

            service.ApplyRemoteEvent(evt);
            service.PollLocalClipboard();

            AssertEx.SequenceEqual(new[] { evt }, written);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService sends the same content again after the clipboard was cleared", () =>
        {
            ClipboardSnapshot? snapshot = Snap("repeat", "repeat-hash");
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = null;
            service.PollLocalClipboard();
            snapshot = Snap("repeat", "repeat-hash");
            service.PollLocalClipboard();

            AssertEx.Equal(1, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService retries an unsent local change after the Hub reconnects", () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var results = new Queue<bool>(new[] { false, true });
            var hub = new FakeHubClient();
            hub.OnSendClipboard = (s, cid, targets) =>
            {
                bool ok = results.Dequeue();
                if (ok) hub.Sent.Add(new SentClipboardRecord(s, cid, targets));
                return ok;
            };

            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = Snap("copied while offline", "hash-1");
            service.PollLocalClipboard();
            service.PollLocalClipboard();

            AssertEx.Equal(1, hub.Sent.Count);
            AssertEx.Equal("copied while offline", hub.Sent[0].Snapshot.Content);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService waits for the Hub echo before treating a local send as synced", () =>
        {
            long now = 1_000;
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => now),
                Now = () => now,
                PendingAckMs = 100,
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = Snap("copied", "hash-1");
            service.PollLocalClipboard();
            service.PollLocalClipboard();

            AssertEx.Equal(1, hub.Sent.Count);

            service.ApplyRemoteEvent(new ClipboardEvent(
                SourceDeviceId: "macbook",
                SourceIp: "192.0.2.10",
                ContentType: "text/plain",
                Encoding: "utf8",
                Content: "copied",
                Sha256: "hash-1"));
            service.PollLocalClipboard();

            AssertEx.Equal(1, hub.Sent.Count);

            snapshot = Snap("retry me", "hash-2");
            service.PollLocalClipboard();
            now = 1_101;
            service.PollLocalClipboard();

            AssertEx.Equal(3, hub.Sent.Count);
            AssertEx.Equal("retry me", hub.Sent[2].Snapshot.Content);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService retries a restricted send after the device list loads", () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            IReadOnlyList<Device> devices = Array.Empty<Device>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["main-pc"] = new(Send: true, Receive: true),
                        ["mac-mini"] = new(Send: false, Receive: true)
                    }
                },
                DevicesProvider = () => devices,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = Snap("copied before devices loaded", "hash-1");
            service.PollLocalClipboard();
            devices = new[]
            {
                new Device("macbook", Ip: "192.0.2.10"),
                new Device("main-pc", Ip: "192.0.2.20"),
                new Device("mac-mini", Ip: "192.0.2.30")
            };
            service.PollLocalClipboard();

            AssertEx.Equal(1, hub.Sent.Count);
            AssertEx.Equal("copied before devices loaded", hub.Sent[0].Snapshot.Content);
            AssertEx.SequenceEqual(new[] { "main-pc" }, hub.Sent[0].TargetDeviceIds);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService does not retry a changed clipboard while sending is paused", () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var hub = new FakeHubClient();
            var settings = new ClientSettings { DeviceId = "macbook", PauseSend = true };
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => settings,
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = Snap("paused copy", "hash-1");
            service.PollLocalClipboard();
            settings = settings with { PauseSend = false };
            service.PollLocalClipboard();

            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService skips oversized local clipboard payloads", () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0", byteLength: 7);
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    MaxSendBytes = 10
                },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            snapshot = new ClipboardSnapshot(
                ContentType: "image/png",
                Encoding: "base64",
                Content: Convert.ToBase64String(new byte[11]),
                ByteLength: 11,
                Hash: "hash-oversized");
            service.PollLocalClipboard();
            service.PollLocalClipboard();

            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPortedAsync("client-sync-service.test.js", "ClipboardSyncService skips local clipboard changes from ignored source applications", async () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var traces = new List<SyncTraceEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    IgnoredSourcePatterns = new[] { "voice input" }
                },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(new ClipboardSourceInfo(ProcessName: "Voice Input Helper", Title: "dictating into editor")),
                OnTrace = evt => traces.Add(evt),
                Scheduler = new ManualTimerScheduler()
            });

            await service.PollLocalClipboard();
            snapshot = Snap("dictated text", "hash-1");
            await service.PollLocalClipboard();
            await service.PollLocalClipboard();

            AssertEx.Equal(0, hub.Sent.Count);
            AssertEx.Equal("local-event-ignored", traces[traces.Count - 1].Stage);
            AssertEx.Equal("Voice Input Helper", traces[traces.Count - 1].Source!.ProcessName);
        });

        r.AddPortedAsync("client-sync-service.test.js", "ClipboardSyncService skips local clipboard changes when unknown copy sources are ignored", async () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var traces = new List<SyncTraceEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    IgnoreUnknownSource = true,
                    IgnoredSourcePatterns = Array.Empty<string>()
                },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(null),
                OnTrace = evt => traces.Add(evt),
                Scheduler = new ManualTimerScheduler()
            });

            await service.PollLocalClipboard();
            snapshot = Snap("dictated text", "hash-1");
            await service.PollLocalClipboard();

            AssertEx.Equal(0, hub.Sent.Count);
            AssertEx.Equal("local-event-ignored", traces[traces.Count - 1].Stage);
            AssertEx.Null(traces[traces.Count - 1].Source);
        });

        r.AddPortedAsync("client-sync-service.test.js", "ClipboardSyncService treats empty clipboard owner objects as unknown copy sources", async () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var traces = new List<SyncTraceEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    IgnoreUnknownSource = true,
                    IgnoredSourcePatterns = Array.Empty<string>()
                },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(new ClipboardSourceInfo(
                    Platform: "win32",
                    OwnerHwnd: 0,
                    OwnerPid: 0,
                    ProcessName: "",
                    Title: "")),
                OnTrace = evt => traces.Add(evt),
                Scheduler = new ManualTimerScheduler()
            });

            await service.PollLocalClipboard();
            snapshot = Snap("dictated text", "hash-1");
            await service.PollLocalClipboard();

            AssertEx.Equal(0, hub.Sent.Count);
            AssertEx.Equal("local-event-ignored", traces[traces.Count - 1].Stage);
            AssertEx.Equal(0, traces[traces.Count - 1].Source!.OwnerPid);
        });

        r.AddPortedAsync("client-sync-service.test.js", "ClipboardSyncService records local clipboard sources even before ignore rules exist", async () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            var observed = new List<ObservedClipboardSourceEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    IgnoredSourcePatterns = Array.Empty<string>()
                },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(new ClipboardSourceInfo(ProcessName: "Voice Input Helper", Title: "dictating into editor")),
                OnSourceObserved = evt => observed.Add(evt),
                Scheduler = new ManualTimerScheduler()
            });

            await service.PollLocalClipboard();
            snapshot = Snap("dictated text", "hash-1");
            await service.PollLocalClipboard();

            AssertEx.Equal(1, observed.Count);
            AssertEx.Equal("Voice Input Helper", observed[0].Source.ProcessName);
            AssertEx.Equal("text/plain", observed[0].ContentType);
            AssertEx.Equal(1, hub.Sent.Count);
        });

        r.AddPortedAsync("client-sync-service.test.js", "ClipboardSyncService rechecks the clipboard after asynchronous source reads", async () =>
        {
            ClipboardSnapshot? snapshot = Snap("startup", "hash-0");
            int sourceReads = 0;
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => snapshot },
                Hub = hub,
                SettingsProvider = () => new ClientSettings
                {
                    DeviceId = "macbook",
                    PauseSend = false,
                    IgnoredSourcePatterns = new[] { "blocked source" }
                },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                SourceProvider = async _ =>
                {
                    await Task.Yield();
                    sourceReads += 1;
                    if (sourceReads == 1)
                    {
                        snapshot = Snap("newer copy", "hash-2");
                    }
                    return new ClipboardSourceInfo(ProcessName: "Allowed Source", Title: "copy source");
                },
                Scheduler = new ManualTimerScheduler()
            });

            await service.PollLocalClipboard();
            snapshot = Snap("older copy", "hash-1");
            await service.PollLocalClipboard();

            AssertEx.Equal(2, sourceReads);
            AssertEx.Equal(1, hub.Sent.Count);
            AssertEx.Equal("newer copy", hub.Sent[0].Snapshot.Content);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService reports clipboard read errors without crashing or sending", () =>
        {
            var errors = new List<string>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => throw new InvalidOperationException("clipboard read failed")
                },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                OnError = err => errors.Add(err.Message),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            AssertEx.Equal(0, hub.Sent.Count);
            AssertEx.SequenceEqual(new[] { "clipboard read failed" }, errors);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService suppresses remote images after platform re-encodes them", () =>
        {
            ClipboardSnapshot? snapshot = Snap("baseline", "baseline-hash");
            var written = new List<ClipboardEvent>();
            var hub = new FakeHubClient();
            var adapter = new FakeClipboardAdapter
            {
                OnReadSnapshot = () => snapshot,
                OnWriteEvent = evt =>
                {
                    written.Add(evt);
                    snapshot = Snap("reencoded", "actual-image-hash", contentType: "image/png", encoding: "base64");
                }
            };
            adapter.OnPrepareWrite = (evt, _) => new DelegatePreparedWrite(
                () => adapter.WriteEvent(evt),
                actual => actual?.Hash == "actual-image-hash");

            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = adapter,
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            service.ApplyRemoteEvent(new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "image/png",
                Encoding: "base64",
                Content: "original",
                Sha256: "remote-image-hash"));
            service.PollLocalClipboard();

            AssertEx.Equal(1, written.Count);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService retries remote image writes when the observable image stayed unchanged", () =>
        {
            var scheduler = new ManualTimerScheduler { RecordQueuedCallbacksOnly = true };
            var oldImage = Snap("old-image", "old-image-hash", contentType: "image/png", encoding: "base64");
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter { OnReadSnapshot = () => oldImage },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                RemoteWriteRetryMs = 1,
                RemoteWriteMaxAttempts = 2,
                Scheduler = scheduler
            });

            service.PollLocalClipboard();
            service.ApplyRemoteEvent(new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "image/png",
                Encoding: "base64",
                Content: "new-image"));

            AssertEx.Equal(1, scheduler.QueuedCallbacks.Count);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService accepts a remote image when the same payload is already observable", () =>
        {
            string base64 = Convert.ToBase64String(Hashing.EncodeUtf8("same-image"));
            var evt = new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "image/png",
                Encoding: "base64",
                Content: base64);
            string hash = Hashing.HashEventPayload(evt);
            var written = new List<ClipboardEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => Snap(base64, hash, contentType: "image/png", encoding: "base64"),
                    OnWriteEvent = received => written.Add(received)
                },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                RemoteWriteMaxAttempts = 1,
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            service.ApplyRemoteEvent(evt);
            service.PollLocalClipboard();

            AssertEx.Equal(1, written.Count);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService reports clipboard write errors without crashing", () =>
        {
            var errors = new List<string>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => Snap("baseline", "baseline-hash"),
                    OnWriteEvent = _ => throw new InvalidOperationException("clipboard write failed")
                },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                OnError = err => errors.Add(err.Message),
                RemoteWriteMaxAttempts = 1,
                Scheduler = new ManualTimerScheduler()
            });

            service.ApplyRemoteEvent(new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "text/plain",
                Encoding: "utf8",
                Content: "remote",
                Sha256: "remote-hash"));

            AssertEx.SequenceEqual(new[] { "clipboard write failed" }, errors);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService retries transient remote clipboard write failures", () =>
        {
            var errors = new List<string>();
            var scheduler = new ManualTimerScheduler { RecordQueuedCallbacksOnly = true };
            int attempts = 0;
            ClipboardSnapshot? snapshot = Snap("baseline", "baseline-hash");
            var hub = new FakeHubClient();
            var adapter = new FakeClipboardAdapter
            {
                OnReadSnapshot = () => snapshot,
                OnWriteEvent = _ =>
                {
                    attempts += 1;
                    if (attempts == 1)
                    {
                        throw new InvalidOperationException("clipboard busy");
                    }
                    snapshot = Snap("rewritten", "actual-image-hash", contentType: "image/png", encoding: "base64");
                }
            };
            adapter.OnPrepareWrite = (evt, _) => new DelegatePreparedWrite(
                () => adapter.WriteEvent(evt),
                actual => actual?.Hash == "actual-image-hash");

            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = adapter,
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                OnError = err => errors.Add(err.Message),
                RemoteWriteRetryMs = 1,
                RemoteWriteMaxAttempts = 2,
                Scheduler = scheduler
            });

            service.PollLocalClipboard();
            service.ApplyRemoteEvent(new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "image/png",
                Encoding: "base64",
                Content: "original",
                Sha256: "remote-image-hash"));

            AssertEx.Equal(1, attempts);
            AssertEx.SequenceEqual(new[] { "clipboard busy" }, errors);
            AssertEx.Equal(1, scheduler.QueuedCallbacks.Count);

            var cb = scheduler.QueuedCallbacks[0];
            scheduler.QueuedCallbacks.RemoveAt(0);
            cb();
            service.PollLocalClipboard();

            AssertEx.Equal(2, attempts);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService retries remote image writes until they are observable", () =>
        {
            var scheduler = new ManualTimerScheduler { RecordQueuedCallbacksOnly = true };
            int attempts = 0;
            ClipboardSnapshot? snapshot = Snap("baseline", "baseline-hash");
            var hub = new FakeHubClient();
            var adapter = new FakeClipboardAdapter
            {
                OnReadSnapshot = () => snapshot,
                OnWriteEvent = _ =>
                {
                    attempts += 1;
                    if (attempts == 2)
                    {
                        snapshot = Snap("written", "actual-image-hash", contentType: "image/png", encoding: "base64");
                    }
                }
            };
            adapter.OnPrepareWrite = (evt, _) => new DelegatePreparedWrite(
                () => adapter.WriteEvent(evt),
                actual => actual?.Hash == "actual-image-hash");

            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = adapter,
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                RemoteWriteRetryMs = 1,
                RemoteWriteMaxAttempts = 2,
                Scheduler = scheduler
            });

            service.PollLocalClipboard();
            service.ApplyRemoteEvent(new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "image/png",
                Encoding: "base64",
                Content: "original",
                Sha256: "remote-image-hash"));

            AssertEx.Equal(1, attempts);
            AssertEx.Equal(1, scheduler.QueuedCallbacks.Count);

            var cb = scheduler.QueuedCallbacks[0];
            scheduler.QueuedCallbacks.RemoveAt(0);
            cb();
            service.PollLocalClipboard();

            AssertEx.Equal(2, attempts);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService writes history selections locally without broadcasting them", () =>
        {
            ClipboardSnapshot? snapshot = Snap("baseline", "baseline-hash");
            var written = new List<ClipboardEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => snapshot,
                    OnWriteEvent = evt =>
                    {
                        written.Add(evt);
                        snapshot = Snap(evt.Content ?? string.Empty, Hashing.HashEventPayload(evt));
                    }
                },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.PollLocalClipboard();
            bool applied = service.ApplyHistoryEvent(new ClipboardEvent(
                Id: "history-1",
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "text/plain",
                Encoding: "utf8",
                Content: "picked from history",
                Sha256: "history-hash"));
            service.PollLocalClipboard();

            AssertEx.Equal(true, applied);
            AssertEx.Equal(1, written.Count);
            AssertEx.Equal("picked from history", written[0].Content);
            AssertEx.Equal(0, hub.Sent.Count);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService reports unconfirmed history clipboard writes before retrying", () =>
        {
            var scheduler = new ManualTimerScheduler { RecordQueuedCallbacksOnly = true };
            var written = new List<ClipboardEvent>();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => Snap("still old", "old-hash"),
                    OnWriteEvent = evt => written.Add(evt)
                },
                Hub = new FakeHubClient(),
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false, PauseSend = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = scheduler
            });

            bool applied = service.ApplyHistoryEvent(new ClipboardEvent(
                Id: "history-1",
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "text/plain",
                Encoding: "utf8",
                Content: "picked from history",
                Sha256: "history-hash"));

            AssertEx.Equal(false, applied);
            AssertEx.Equal(1, scheduler.QueuedCallbacks.Count);
            AssertEx.Equal(1, written.Count);
            AssertEx.Equal("picked from history", written[0].Content);
        });

        r.AddPorted("client-sync-service.test.js", "ClipboardSyncService removes its hub listener on stop", () =>
        {
            var written = new List<ClipboardEvent>();
            var hub = new FakeHubClient();
            var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = new FakeClipboardAdapter
                {
                    OnReadSnapshot = () => null,
                    OnWriteEvent = evt => written.Add(evt)
                },
                Hub = hub,
                SettingsProvider = () => new ClientSettings { DeviceId = "macbook", PauseReceive = false },
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(now: () => 1_000),
                Scheduler = new ManualTimerScheduler()
            });

            service.Start();
            service.Stop();
            service.Start();
            hub.EmitClipboard(new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                ContentType: "text/plain",
                Encoding: "utf8",
                Content: "hello",
                Sha256: "hash"));
            service.Stop();

            AssertEx.Equal(1, written.Count);
        });
    }
}
