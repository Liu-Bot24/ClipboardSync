using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public static class AuditAndCombinationTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly byte[] ValidOneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP8z8AARQAFAAHeAitJAAAAAElFTkSuQmCC");

    private static string BoolJs(bool value) => value ? "true" : "false";

    private static ClipboardEvent RemoteText(string content, string sourceDeviceId = "remote", string? id = null, int? sequence = null) =>
        ClipboardSnapshot.FromText(content).ToEvent(sourceDeviceId: sourceDeviceId, id: id) with { Sequence = sequence };

    private static ClipboardEvent PeerRemote(string content) =>
        RemoteText(content, sourceDeviceId: "peer", id: $"stored-{content}");

    private static ClipboardEvent OwnFromSent(SentClipboardRecord sent, string id, string sourceDeviceId = "local", int? sequence = null) =>
        new(
            Type: "clipboard.update",
            Id: id,
            Sequence: sequence,
            SourceDeviceId: sourceDeviceId,
            ClientEventId: sent.ClientEventId,
            ContentType: sent.Snapshot.ContentType,
            Encoding: sent.Snapshot.Encoding,
            Content: sent.Snapshot.Content,
            ByteLength: sent.Snapshot.ByteLength,
            Sha256: sent.Snapshot.Hash,
            TargetDeviceIds: sent.TargetDeviceIds,
            PixelHash: sent.Snapshot.PixelHash);

    private sealed class AuditHarness
    {
        public ClipboardSnapshot? Snapshot { get; set; } = ClipboardSnapshot.FromText("baseline");
        public ClientSettings Settings { get; set; } = new() { DeviceId = "local" };
        public ManualTimerScheduler Scheduler { get; } = new() { RecordQueuedCallbacksOnly = true };
        public List<string?> Writes { get; } = new();
        public bool Fail { get; set; } = true;
        public FakeHubClient Hub { get; } = new();
        public FakeClipboardAdapter Adapter { get; }
        public ClipboardSyncService Service { get; }

        public List<Action> Timers => Scheduler.QueuedCallbacks;

        public AuditHarness()
        {
            Adapter = new FakeClipboardAdapter
            {
                OnReadSnapshot = () => Snapshot,
                OnWriteEvent = evt =>
                {
                    Writes.Add(evt.Content);
                    if (Fail) throw new InvalidOperationException("clipboard busy");
                    Snapshot = ClipboardSnapshot.FromText(evt.Content);
                }
            };
            Service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = Adapter,
                Hub = Hub,
                SettingsProvider = () => Settings,
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(),
                Scheduler = Scheduler
            });
            Service.EstablishLocalBaseline();
        }
    }

    private sealed class ComboHarness : IDisposable
    {
        public ClipboardSnapshot? Value { get; set; } = ClipboardSnapshot.FromText("baseline");
        public long NowMs { get; set; } = 1_000;
        public ManualTimerScheduler Scheduler { get; } = new() { RecordQueuedCallbacksOnly = true };
        public List<string?> Writes { get; } = new();
        public ConfigStore Store { get; }
        public FakeHubClient FakeHub { get; } = new();
        public IHubClient ActiveHub { get; set; }
        public FakeClipboardAdapter Adapter { get; }
        public ClipboardSyncService Service { get; }
        public HistoryRefreshController HistoryRefresh { get; } = new();
        public ClientStatus Status { get; set; } = new("starting");
        public Func<Task<ClientSettings?>> SyncHubConnectionSettingsHook { get; set; }
        public ClientSettingsCoordinator Coordinator { get; }

        public bool Online
        {
            get => FakeHub.Online;
            set => FakeHub.Online = value;
        }

        public bool HubRunning => FakeHub.Running;
        public List<SentClipboardRecord> Sent => FakeHub.Sent;
        public List<Action> Timers => Scheduler.QueuedCallbacks;

        public ComboHarness(string? configPath = null, bool memoryOnlySave = true)
        {
            Store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath ?? Path.Combine(Path.GetTempPath(), "unused-memory-config-" + Guid.NewGuid().ToString("N") + ".json"),
                Env = new Dictionary<string, string?>
                {
                    ["CLIPBOARD_CLIENT_HUB_URL"] = "http://old.example",
                    ["CLIPBOARD_CLIENT_DEVICE_ID"] = "local"
                }
            });
            if (memoryOnlySave)
            {
                Store.SaveOverride = _ => Task.CompletedTask;
            }

            ActiveHub = FakeHub;
            Adapter = new FakeClipboardAdapter
            {
                OnReadSnapshot = () => Value,
                OnWriteEvent = evt =>
                {
                    Writes.Add(evt.Content);
                    Value = ClipboardSnapshot.FromText(evt.Content);
                }
            };

            Service = new ClipboardSyncService(new ClipboardSyncServiceOptions
            {
                Clipboard = Adapter,
                Hub = ActiveHub,
                SettingsProvider = () => Store.Get(),
                DevicesProvider = Array.Empty<Device>,
                LoopGuard = new ClipboardLoopGuard(),
                Now = () => NowMs,
                PendingAckMs = 100,
                Scheduler = Scheduler
            });
            Service.EstablishLocalBaseline();

            SyncHubConnectionSettingsHook = () => Task.FromResult<ClientSettings?>(Store.Get());
            Coordinator = new ClientSettingsCoordinator(
                configStore: Store,
                hubProvider: () => ActiveHub,
                syncProvider: () => Service,
                devicesProvider: Array.Empty<Device>,
                historyRefresh: HistoryRefresh,
                setStatus: s => Status = s,
                getStatus: () => Status,
                syncHubConnectionSettings: () => SyncHubConnectionSettingsHook());
        }

        public void FailReadbackAfterWrite()
        {
            bool failRead = false;
            Adapter.OnWriteEvent = evt =>
            {
                Value = ClipboardSnapshot.FromText(evt.Content);
                Writes.Add(evt.Content);
                failRead = true;
            };
            Adapter.OnReadSnapshot = () =>
            {
                if (failRead)
                {
                    failRead = false;
                    throw new InvalidOperationException("readback locked");
                }
                return Value;
            };
        }

        public Task<SettingsUpdateResult> UpdateAsync(SettingsPatch patch) =>
            Coordinator.UpdateSettingsAsync(patch);

        public void Dispose() => Service.Stop();
    }

    private sealed class InterceptingHubWrapper : IHubClient
    {
        private readonly HubClient _inner;
        public Func<ClipboardEvent, bool>? ShouldForwardClipboard { get; set; }
        public Func<ClipboardAck, bool>? ShouldForwardAck { get; set; }

        public event Action<ClipboardEvent>? OnClipboard;
        public event Action<ClipboardAck>? OnAck;

        public InterceptingHubWrapper(HubClient inner)
        {
            _inner = inner;
            _inner.OnClipboard += evt =>
            {
                if (ShouldForwardClipboard == null || ShouldForwardClipboard(evt))
                {
                    OnClipboard?.Invoke(evt);
                }
            };
            _inner.OnAck += ack =>
            {
                if (ShouldForwardAck == null || ShouldForwardAck(ack))
                {
                    OnAck?.Invoke(ack);
                }
            };
        }

        public HubClient Inner => _inner;
        public bool ReceiverPolicyReady => _inner.ReceiverPolicyReady;
        public void Start() => _inner.Start();
        public void Stop() => _inner.Stop();
        public void ReconnectNow() => _inner.ReconnectNow();
        public bool SendClipboard(ClipboardSnapshot snapshot, string? clientEventId = null, IReadOnlyList<string>? targetDeviceIds = null) =>
            _inner.SendClipboard(snapshot, clientEventId, targetDeviceIds);
        public bool SendReceiverPolicy(ClientSettings? settings = null) =>
            _inner.SendReceiverPolicy(settings);

        public void EmitHeldClipboard(ClipboardEvent evt) => OnClipboard?.Invoke(evt);
    }

    public static void Register(TestRegistry r)
    {
        RegisterAuditRegressions(r);
        RegisterStateAndTransportConvergence(r);
        RegisterClientCombinations(r);
    }

    private static void RegisterAuditRegressions(TestRegistry r)
    {
        const string suite = "audit-regressions.test.js";

        r.AddPorted(suite, "retry identity is stable when the same target devices appear in a different order", () =>
        {
            var h = new AuditHarness();
            long now = 1000;
            h.Service.Now = () => now;
            h.Service.PendingAckMs = 100;
            h.Settings = h.Settings with
            {
                DeviceRules = new Dictionary<string, DeviceRule> { ["blocked"] = new(Send: false) }
            };
            Device[] devices = { new("one"), new("two"), new("blocked") };
            h.Service.DevicesProvider = () => devices;
            h.Snapshot = ClipboardSnapshot.FromText("pending");
            h.Service.PollLocalClipboard();
            var first = h.Hub.Sent[0];

            Array.Reverse(devices);
            now += 101;
            h.Service.PollLocalClipboard();
            AssertEx.Equal(2, h.Hub.Sent.Count);
            AssertEx.Equal(first.ClientEventId, h.Hub.Sent[1].ClientEventId);
        });

        r.AddPorted(suite, "a genuinely different target set uses a new operation identity", () =>
        {
            var h = new AuditHarness();
            long now = 1000;
            h.Service.Now = () => now;
            h.Service.PendingAckMs = 100;
            var rules = new Dictionary<string, DeviceRule> { ["blocked"] = new(Send: false) };
            h.Settings = h.Settings with { DeviceRules = rules };
            h.Service.DevicesProvider = () => new[] { new Device("one"), new Device("two"), new Device("blocked") };
            h.Snapshot = ClipboardSnapshot.FromText("pending");
            h.Service.PollLocalClipboard();
            var first = h.Hub.Sent[0];

            rules["one"] = new DeviceRule(Send: false);
            now += 101;
            h.Service.PollLocalClipboard();
            AssertEx.NotEqual(first.ClientEventId, h.Hub.Sent[1].ClientEventId);
        });

        foreach (var order in new[] { new[] { "A", "B" }, new[] { "B", "A" } })
        {
            var capturedOrder = order;
            r.AddPorted(suite, $"concurrent copies converge in Hub commit order {string.Join(",", capturedOrder)}", () =>
            {
                var peers = new Dictionary<string, AuditHarness>
                {
                    ["A"] = new(),
                    ["B"] = new()
                };
                var events = new Dictionary<string, ClipboardEvent>();

                foreach (var kv in peers)
                {
                    string id = kv.Key;
                    var h = kv.Value;
                    h.Fail = false;
                    h.Settings = h.Settings with { DeviceId = id };
                    h.Snapshot = ClipboardSnapshot.FromText(id);
                    h.Service.PollLocalClipboard();
                    int seq = Array.IndexOf(capturedOrder, id) + 1;
                    events[id] = OwnFromSent(h.Hub.Sent[0], id: id, sourceDeviceId: id, sequence: seq);
                }

                foreach (string id in capturedOrder)
                {
                    foreach (var h in peers.Values)
                    {
                        h.Service.ApplyRemoteEvent(events[id]);
                    }
                }

                string expectedFinal = capturedOrder[capturedOrder.Length - 1];
                foreach (var h in peers.Values)
                {
                    AssertEx.Equal(expectedFinal, h.Snapshot!.Content);
                    h.Service.PollLocalClipboard();
                    AssertEx.Equal(1, h.Hub.Sent.Count, "committed echoes must not be sent as new copies");
                }
            });
        }

        foreach (string newer in new[] { "observed", "unobserved", "history", "paused" })
        {
            string capturedNewer = newer;
            r.AddPorted(suite, $"own committed echo preserves {capturedNewer} local intent", () =>
            {
                var h = new AuditHarness { Fail = false };
                h.Snapshot = ClipboardSnapshot.FromText("B");
                h.Service.PollLocalClipboard();
                var b = OwnFromSent(h.Hub.Sent[0], id: "stored-B", sourceDeviceId: "local", sequence: 2);

                h.Service.ApplyRemoteEvent(RemoteText("A", id: "stored-A", sequence: 1));
                if (capturedNewer == "history")
                {
                    h.Service.ApplyHistoryEvent(RemoteText("C"));
                }
                else if (capturedNewer == "paused")
                {
                    h.Settings = h.Settings with { PauseReceive = true };
                }
                else
                {
                    h.Snapshot = ClipboardSnapshot.FromText("C");
                    if (capturedNewer == "observed") h.Service.PollLocalClipboard();
                }

                h.Service.ApplyRemoteEvent(b);
                AssertEx.Equal(capturedNewer == "paused" ? "A" : "C", h.Snapshot!.Content);
            });
        }

        foreach (bool pollBeforeRetry in new[] { false, true })
        {
            foreach (bool staleEchoRead in new[] { false, true })
            {
                foreach (bool failOwnWrite in new[] { false, true })
                {
                    bool pFirst = pollBeforeRetry;
                    bool sEcho = staleEchoRead;
                    bool fOwn = failOwnWrite;
                    r.AddPorted(
                        suite,
                        $"own echo supersedes pending readback, poll first={BoolJs(pFirst)}, stale={BoolJs(sEcho)}, write fails={BoolJs(fOwn)}",
                        () =>
                        {
                            var h = new AuditHarness { Fail = false };
                            h.Snapshot = ClipboardSnapshot.FromText("B");
                            h.Service.PollLocalClipboard();
                            var b = OwnFromSent(h.Hub.Sent[0], id: "stored-B", sourceDeviceId: "local", sequence: 2);

                            int staleReads = 0;
                            var baseRead = h.Adapter.OnReadSnapshot;
                            var baseWrite = h.Adapter.OnWriteEvent;
                            bool failNextOwnWrite = fOwn;

                            h.Adapter.OnReadSnapshot = () => staleReads-- > 0 ? ClipboardSnapshot.FromText("B") : baseRead();
                            h.Adapter.OnWriteEvent = evt =>
                            {
                                if (evt.Content == "B" && failNextOwnWrite)
                                {
                                    failNextOwnWrite = false;
                                    throw new InvalidOperationException("write busy");
                                }
                                baseWrite(evt);
                                if (evt.Content == "A") staleReads = sEcho ? 2 : 1;
                            };

                            h.Service.ApplyRemoteEvent(RemoteText("A", id: "stored-A", sequence: 1));
                            AssertEx.Equal(ClipboardWriteStatus.Pending, h.Service.CurrentWrite!.Status);
                            h.Service.ApplyRemoteEvent(b);
                            if (pFirst) h.Service.PollLocalClipboard();
                            foreach (var timer in h.Timers.ToArray()) timer();
                            h.Service.PollLocalClipboard();

                            AssertEx.Equal("B", h.Snapshot!.Content);
                            AssertEx.Equal(1, h.Hub.Sent.Count, "a delayed remote readback is not a new local copy");
                        });
                }
            }
        }

        foreach (bool newerCopy in new[] { false, true })
        {
            bool capturedNewer = newerCopy;
            r.AddPorted(suite, $"own echo retries a transient read error without overwriting a newer copy={BoolJs(capturedNewer)}", () =>
            {
                var h = new AuditHarness { Fail = false };
                h.Snapshot = ClipboardSnapshot.FromText("B");
                h.Service.PollLocalClipboard();
                var b = OwnFromSent(h.Hub.Sent[0], id: "stored-B", sourceDeviceId: "local", sequence: 2);
                h.Service.ApplyRemoteEvent(RemoteText("A", id: "stored-A", sequence: 1));

                var baseRead = h.Adapter.OnReadSnapshot;
                bool failRead = true;
                h.Adapter.OnReadSnapshot = () =>
                {
                    if (failRead) throw new InvalidOperationException("clipboard locked");
                    return baseRead();
                };

                h.Service.ApplyRemoteEvent(b);
                if (capturedNewer) h.Snapshot = ClipboardSnapshot.FromText("C");
                failRead = false;
                foreach (var timer in h.Timers.ToArray()) timer();
                AssertEx.Equal(capturedNewer ? "C" : "B", h.Snapshot!.Content);
            });
        }

        foreach (string action in new[] { "new remote", "local copy", "history", "pause", "stop" })
        {
            string capturedAction = action;
            r.AddPorted(suite, $"own recovery retry is superseded by {capturedAction}", () =>
            {
                var h = new AuditHarness { Fail = false };
                h.Snapshot = ClipboardSnapshot.FromText("B");
                h.Service.PollLocalClipboard();
                var b = OwnFromSent(h.Hub.Sent[0], id: "stored-B", sourceDeviceId: "local", sequence: 2);
                h.Service.ApplyRemoteEvent(RemoteText("A", id: "stored-A", sequence: 1));
                h.Fail = true;
                h.Service.ApplyRemoteEvent(b);
                AssertEx.Equal(ClipboardWriteStatus.Pending, h.Service.CurrentWrite!.Status);

                h.Fail = false;
                if (capturedAction == "new remote") h.Service.ApplyRemoteEvent(RemoteText("C", id: "stored-C", sequence: 3));
                if (capturedAction == "local copy") h.Snapshot = ClipboardSnapshot.FromText("C");
                if (capturedAction == "history") h.Service.ApplyHistoryEvent(RemoteText("C"));
                if (capturedAction == "pause") h.Settings = h.Settings with { PauseReceive = true };
                if (capturedAction == "stop") h.Service.Stop();

                h.Service.PollLocalClipboard();
                foreach (var timer in h.Timers.ToArray()) timer();
                AssertEx.Equal(
                    (capturedAction == "pause" || capturedAction == "stop") ? "A" : "C",
                    h.Snapshot!.Content);
            });
        }

        r.AddPorted(suite, "standalone acknowledgements never reapply an overwritten local copy", () =>
        {
            var h = new AuditHarness { Fail = false };
            h.Snapshot = ClipboardSnapshot.FromText("B");
            h.Service.PollLocalClipboard();
            var b = h.Hub.Sent[0];
            h.Service.ApplyRemoteEvent(RemoteText("A"));
            int writes = h.Writes.Count;
            h.Service.AcknowledgeLocalEvent(new ClipboardAck(ClientEventId: b.ClientEventId));
            AssertEx.Equal("A", h.Snapshot!.Content);
            AssertEx.Equal(writes, h.Writes.Count);
        });

        r.AddPorted(suite, "exhausted own recovery does not broadcast a known peer readback as a new copy", () =>
        {
            var h = new AuditHarness { Fail = false };
            h.Service.RemoteWriteMaxAttempts = 2;
            h.Snapshot = ClipboardSnapshot.FromText("B");
            h.Service.PollLocalClipboard();
            var b = OwnFromSent(h.Hub.Sent[0], id: "stored-B", sourceDeviceId: "local", sequence: 2);

            var baseRead = h.Adapter.OnReadSnapshot;
            var baseWrite = h.Adapter.OnWriteEvent;
            bool staleRead = false;
            h.Adapter.OnReadSnapshot = () =>
            {
                if (staleRead)
                {
                    staleRead = false;
                    return ClipboardSnapshot.FromText("B");
                }
                return baseRead();
            };
            h.Adapter.OnWriteEvent = evt =>
            {
                baseWrite(evt);
                staleRead = evt.Content == "A";
            };

            h.Service.ApplyRemoteEvent(RemoteText("A", id: "stored-A", sequence: 1));
            h.Fail = true;
            h.Service.ApplyRemoteEvent(b);
            foreach (var timer in h.Timers.ToArray())
            {
                h.Service.PollLocalClipboard();
                timer();
            }
            h.Service.PollLocalClipboard();

            AssertEx.Equal(1, h.Hub.Sent.Count, "known remote content must not be invented as a local operation");
            AssertEx.Equal(ClipboardWriteStatus.Failed, h.Service.CurrentWrite!.Status);
            AssertEx.Equal("A", h.Snapshot!.Content, "failed writes must not be reported as convergence");
        });

        r.AddPorted(suite, "audit: obsolete remote retry cannot overwrite a newer successful write", () =>
        {
            var h = new AuditHarness();
            h.Service.ApplyRemoteEvent(RemoteText("A"));
            h.Fail = false;
            h.Service.ApplyRemoteEvent(RemoteText("B"));
            h.Timers[0]();
            AssertEx.Equal("B", h.Snapshot!.Content);
        });

        r.AddPorted(suite, "audit: paused receive cancels an already queued remote write", () =>
        {
            var h = new AuditHarness();
            h.Service.ApplyRemoteEvent(RemoteText("A"));
            h.Fail = false;
            h.Settings = h.Settings with { PauseReceive = true };
            h.Timers[0]();
            AssertEx.Equal("baseline", h.Snapshot!.Content);
        });

        r.AddPorted(suite, "audit: local copy between retries wins even without a poll", () =>
        {
            var h = new AuditHarness();
            h.Service.ApplyRemoteEvent(RemoteText("A"));
            h.Fail = false;
            h.Snapshot = ClipboardSnapshot.FromText("local copy");
            h.Timers[0]();
            AssertEx.Equal("local copy", h.Snapshot!.Content);
        });

        foreach (string action in new[] { "pause", "stop" })
        {
            string capturedAction = action;
            r.AddPortedAsync(suite, $"audit: {capturedAction} invalidates in-flight source lookup", async () =>
            {
                var h = new AuditHarness();
                var finish = new TaskCompletionSource<ClipboardSourceInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
                h.Service.SourceProvider = _ => finish.Task;
                h.Settings = h.Settings with { IgnoredSourcePatterns = new[] { "blocked" } };
                h.Snapshot = ClipboardSnapshot.FromText("new");
                var pending = h.Service.PollLocalClipboard();

                if (capturedAction == "pause")
                {
                    h.Settings = h.Settings with { PauseSend = true };
                }
                else
                {
                    h.Service.Stop();
                }

                finish.TrySetResult(new ClipboardSourceInfo(ProcessName: "allowed"));
                await pending;
                AssertEx.Equal(0, h.Hub.Sent.Count);
            });
        }

        r.AddPorted(suite, "audit: unrelated image cannot confirm the requested image", () =>
        {
            var h = new AuditHarness();
            var wanted = ClipboardSnapshot.FromPng(Hashing.EncodeUtf8("wanted"));
            var old = ClipboardSnapshot.FromPng(Hashing.EncodeUtf8("old"));
            AssertEx.Equal(false, h.Service.ClipboardContainsEvent(wanted.ToEvent(), wanted.Hash, old));
            AssertEx.Equal(true, h.Service.ClipboardContainsEvent(wanted.ToEvent(), wanted.Hash, wanted));
        });

        r.AddPorted(suite, "audit: A-B-A local copies are distinct even while B acknowledgement is delayed", () =>
        {
            var h = new AuditHarness { Fail = false };
            h.Service.ApplyRemoteEvent(RemoteText("A"));
            h.Snapshot = ClipboardSnapshot.FromText("B");
            h.Service.PollLocalClipboard();
            h.Snapshot = ClipboardSnapshot.FromText("A");
            h.Service.PollLocalClipboard();

            AssertEx.SequenceEqual(new[] { "B", "A" }, ContentsOf(h.Hub.Sent));
            AssertEx.NotEqual(h.Hub.Sent[0].ClientEventId, h.Hub.Sent[1].ClientEventId);
        });

        foreach (string origin in new[] { "startup", "remote" })
        {
            foreach (string ackTiming in new[] { "before-A", "after-A" })
            {
                string capturedOrigin = origin;
                string capturedTiming = ackTiming;
                r.AddPorted(
                    suite,
                    $"S1: {capturedOrigin} A, B acknowledged {capturedTiming}, and a new A all preserve the last copy",
                    () =>
                    {
                        var h = new AuditHarness { Fail = false };
                        if (capturedOrigin == "remote")
                        {
                            h.Service.ApplyRemoteEvent(RemoteText("A"));
                        }
                        else
                        {
                            h.Snapshot = ClipboardSnapshot.FromText("A");
                            h.Service.EstablishLocalBaseline();
                        }

                        h.Snapshot = ClipboardSnapshot.FromText("B");
                        h.Service.PollLocalClipboard();
                        var b = h.Hub.Sent[0];
                        if (capturedTiming == "before-A")
                        {
                            h.Service.AcknowledgeLocalEvent(new ClipboardAck(ClientEventId: b.ClientEventId));
                        }
                        h.Snapshot = ClipboardSnapshot.FromText("A");
                        h.Service.PollLocalClipboard();
                        if (capturedTiming == "after-A")
                        {
                            h.Service.AcknowledgeLocalEvent(new ClipboardAck(ClientEventId: b.ClientEventId));
                        }
                        h.Service.PollLocalClipboard();

                        AssertEx.SequenceEqual(new[] { "B", "A" }, ContentsOf(h.Hub.Sent));
                        AssertEx.NotEqual(h.Hub.Sent[0].ClientEventId, h.Hub.Sent[1].ClientEventId);
                    });
            }
        }

        r.AddPorted(suite, "audit: retry keeps its operation ID and a stale ACK does not acknowledge a new copy", () =>
        {
            var h = new AuditHarness();
            long now = 1000;
            h.Service.Now = () => now;
            h.Service.PendingAckMs = 100;
            h.Snapshot = ClipboardSnapshot.FromText("A");
            h.Service.PollLocalClipboard();
            var a = h.Hub.Sent[0];

            now += 101;
            h.Service.PollLocalClipboard();
            AssertEx.Equal(a.ClientEventId, h.Hub.Sent[1].ClientEventId);

            h.Snapshot = ClipboardSnapshot.FromText("B");
            h.Service.PollLocalClipboard();
            h.Service.AcknowledgeLocalEvent(new ClipboardAck(ClientEventId: a.ClientEventId));
            now += 101;
            h.Service.PollLocalClipboard();

            AssertEx.Equal("B", h.Hub.Sent[h.Hub.Sent.Count - 1].Snapshot.Content);
            AssertEx.Equal(h.Hub.Sent[2].ClientEventId, h.Hub.Sent[h.Hub.Sent.Count - 1].ClientEventId);
        });

        r.AddPorted(suite, "audit: policy invalidation preserves an already sent operation identity until its retry", () =>
        {
            var h = new AuditHarness();
            long now = 1000;
            h.Service.Now = () => now;
            h.Service.PendingAckMs = 100;
            h.Snapshot = ClipboardSnapshot.FromText("A");
            h.Service.PollLocalClipboard();
            var first = h.Hub.Sent[0];
            h.Service.InvalidatePendingWork();
            h.Service.PollLocalClipboard();
            AssertEx.Equal(1, h.Hub.Sent.Count);

            now += 101;
            h.Service.PollLocalClipboard();
            AssertEx.Equal(first.ClientEventId, h.Hub.Sent[1].ClientEventId);
        });

        r.AddPorted(suite, "audit: a delayed readback confirms a pending write without rewriting or echoing it", () =>
        {
            var h = new AuditHarness { Fail = false };
            bool unreadable = false;
            h.Adapter.OnReadSnapshot = () =>
            {
                if (unreadable) throw new InvalidOperationException("read temporarily busy");
                return h.Snapshot;
            };
            h.Adapter.OnWriteEvent = evt =>
            {
                h.Writes.Add(evt.Content);
                h.Snapshot = ClipboardSnapshot.FromText(evt.Content);
                unreadable = true;
            };

            h.Service.ApplyRemoteEvent(RemoteText("A"));
            unreadable = false;
            h.Service.PollLocalClipboard();
            h.Timers[0]();

            AssertEx.SequenceEqual(new string?[] { "A" }, h.Writes);
            AssertEx.Equal(0, h.Hub.Sent.Count);
            AssertEx.Equal(ClipboardWriteStatus.Succeeded, h.Service.CurrentWrite!.Status);
        });
    }

    private static void RegisterStateAndTransportConvergence(TestRegistry r)
    {
        r.AddPortedAsync(
            "audit-state-and-transport.test.js",
            "concurrent copies converge over real Hub connections without rebroadcasting",
            async () =>
            {
                var server = new InMemoryHubServer();
                var peers = new List<(HubClient Hub, ClipboardSyncService Service, List<ClipboardEvent> Received, Func<ClipboardSnapshot?> GetSnapshot, Action<ClipboardSnapshot> SetSnapshot)>();

                try
                {
                    foreach (string deviceId in new[] { "A", "B" })
                    {
                        var settings = new ClientSettings
                        {
                            DeviceId = deviceId,
                            DeviceName = deviceId,
                            HubUrl = "http://127.0.0.1:8787"
                        };
                        var hub = new HubClient(
                            () => settings,
                            new HubClientOptions { TransportFactory = server, RestClient = server });

                        ClipboardSnapshot snapshot = ClipboardSnapshot.FromText("baseline");
                        var received = new List<ClipboardEvent>();
                        var service = new ClipboardSyncService(new ClipboardSyncServiceOptions
                        {
                            Hub = hub,
                            SettingsProvider = () => settings,
                            DevicesProvider = Array.Empty<Device>,
                            LoopGuard = new ClipboardLoopGuard(),
                            PollMs = 60_000,
                            Scheduler = new ManualTimerScheduler(),
                            Clipboard = new FakeClipboardAdapter
                            {
                                OnReadSnapshot = () => snapshot,
                                OnWriteEvent = evt => { snapshot = ClipboardSnapshot.FromText(evt.Content); }
                            }
                        });

                        peers.Add((hub, service, received, () => snapshot, s => snapshot = s));
                        service.Start();
                        hub.OnClipboard += evt => received.Add(evt);

                        var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        hub.OnStatus += st =>
                        {
                            if (st.State == "connected") connectedTcs.TrySetResult(true);
                        };
                        hub.Start();
                        await connectedTcs.Task;
                    }

                    var ackTasks = new Task[peers.Count];
                    for (int i = 0; i < peers.Count; i++)
                    {
                        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        peers[i].Hub.OnAck += _ => tcs.TrySetResult(true);
                        ackTasks[i] = tcs.Task;
                    }

                    for (int i = 0; i < peers.Count; i++)
                    {
                        peers[i].SetSnapshot(ClipboardSnapshot.FromText(i > 0 ? "B" : "A"));
                        await peers[i].Service.PollLocalClipboard();
                    }

                    await Task.WhenAll(ackTasks);
                    for (int spin = 0; spin < 100 && (peers[0].Received.Count < 2 || peers[1].Received.Count < 2); spin++)
                    {
                        await Task.Delay(5);
                    }

                    foreach (var peer in peers)
                    {
                        AssertEx.Equal(2, peer.Received.Count);
                        AssertEx.Equal(peer.Received[peer.Received.Count - 1].Content, peer.GetSnapshot()!.Content);
                        await peer.Service.PollLocalClipboard();
                        AssertEx.Equal(0, peer.Service.PendingLocalHashesCount);
                    }
                    AssertEx.Equal(peers[0].GetSnapshot()!.Content, peers[1].GetSnapshot()!.Content);
                }
                finally
                {
                    foreach (var peer in peers)
                    {
                        peer.Service.Stop();
                        peer.Hub.Stop();
                    }
                }
            });
    }

    private static void RegisterClientCombinations(TestRegistry r)
    {
        const string suite = "client-combination-regressions.test.js";

        r.AddPorted(suite, "received bytes control readback and echo suppression across Unicode inputs", () =>
        {
            using var h = new ComboHarness();
            h.Service.DevicesProvider = () => new[] { new Device("peer") };
            h.Adapter.OnPrepareWrite = (evt, computedHash) =>
            {
                AssertEx.Equal(ClipboardSnapshot.FromText(evt.Content).Hash, computedHash);
                return new DelegatePreparedWrite(
                    () => h.Adapter.WriteEvent(evt),
                    val => val?.Hash == computedHash);
            };

            string[] samples = { "a", "剪贴板", "📋", "\u0000", "\ud800", "\r\n" };
            for (int i = 0; i < 36; i++)
            {
                string unit = samples[i % samples.Length];
                var sb = new StringBuilder(unit.Length * (i + 1));
                for (int rIdx = 0; rIdx < i + 1; rIdx++) sb.Append(unit);
                string content = sb.ToString();

                h.Service.ApplyRemoteEvent(PeerRemote(content) with { Sha256 = "ignored-" + i });
                AssertEx.Equal(content, h.Value!.Content);
                h.Service.PollLocalClipboard();
                AssertEx.Equal(0, h.Sent.Count);
            }

            h.Value = ClipboardSnapshot.FromText("a subsequent local copy");
            h.Service.PollLocalClipboard();
            AssertEx.Equal(1, h.Sent.Count);
        });

        foreach (bool newerCopy in new[] { false, true })
        {
            foreach (bool history in new[] { false, true })
            {
                bool capNewer = newerCopy;
                bool capHist = history;
                r.AddPorted(
                    suite,
                    $"first read failure protects a later copy: history={BoolJs(capHist)}, newer={BoolJs(capNewer)}",
                    () =>
                    {
                        using var h = new ComboHarness();
                        bool failRead = true;
                        h.Adapter.OnReadSnapshot = () =>
                        {
                            if (failRead)
                            {
                                failRead = false;
                                throw new InvalidOperationException("read locked");
                            }
                            return h.Value;
                        };

                        if (capHist) h.Service.BeginHistoryWrite(PeerRemote("A"));
                        else h.Service.ApplyRemoteEvent(PeerRemote("A"));

                        if (capNewer) h.Value = ClipboardSnapshot.FromText("new local C");
                        PopFirst(h.Timers)();

                        AssertEx.Equal(capNewer ? "new local C" : "A", h.Value!.Content);
                        AssertEx.Equal(capNewer ? 0 : 1, h.Writes.Count);
                    });
            }
        }

        foreach (var (label, patch) in new (string, SettingsPatch)[]
        {
            ("{\"pauseReceive\":true}", new SettingsPatch { PauseReceive = true }),
            ("{\"deviceRules\":{\"peer\":{\"receive\":false}}}", new SettingsPatch
            {
                DeviceRules = new Dictionary<string, DeviceRule> { ["peer"] = new(Receive: false) }
            })
        })
        {
            string capLabel = label;
            var capPatch = patch;
            r.AddPortedAsync(suite, $"cancelled physical write is not a local copy: {capLabel}", async () =>
            {
                using var h = new ComboHarness();
                h.FailReadbackAfterWrite();
                var operation = h.Service.BeginWrite(PeerRemote("A"), remote: true);
                await h.UpdateAsync(capPatch);
                _ = h.Service.PollLocalClipboard();

                AssertEx.Equal(0, h.Sent.Count);
                AssertEx.Equal(ClipboardWriteStatus.Cancelled, operation.Status);
                AssertEx.Equal("A", h.Value!.Content);
            });
        }

        r.AddPortedAsync(suite, "cancelled write attribution survives one stale baseline read", async () =>
        {
            using var h = new ComboHarness();
            h.FailReadbackAfterWrite();
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            h.Value = ClipboardSnapshot.FromText("baseline");
            _ = h.Service.PollLocalClipboard();
            h.Value = ClipboardSnapshot.FromText("A");
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);
        });

        r.AddPortedAsync(suite, "cancelled write evidence does not suppress an independent C then A copy", async () =>
        {
            using var h = new ComboHarness();
            h.FailReadbackAfterWrite();
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            h.Value = ClipboardSnapshot.FromText("C");
            _ = h.Service.PollLocalClipboard();
            h.Value = ClipboardSnapshot.FromText("A");
            _ = h.Service.PollLocalClipboard();

            AssertEx.SequenceEqual(new[] { "C", "A" }, ContentsOf(h.Sent));
            AssertEx.NotEqual(h.Sent[0].ClientEventId, h.Sent[1].ClientEventId);
        });

        foreach (bool image in new[] { false, true })
        {
            foreach (bool newerCopy in new[] { false, true })
            {
                bool capImg = image;
                bool capNewer = newerCopy;
                r.AddPortedAsync(
                    suite,
                    $"own echo read retires evidence only for a new value: image={BoolJs(capImg)}, new={BoolJs(capNewer)}",
                    async () =>
                    {
                        using var h = new ComboHarness();
                        ClipboardSnapshot MakeVal(string name) => capImg
                            ? new ClipboardSnapshot("image/png", "base64", name, 1, $"encoded-{name}", PixelHash: name)
                            : ClipboardSnapshot.FromText(name);

                        h.Value = MakeVal("B");
                        _ = h.Service.PollLocalClipboard();
                        var first = h.Sent[0];
                        bool failRead = false;
                        var reads = new List<string>();

                        h.Adapter.OnPrepareWrite = (evt, _) =>
                        {
                            string name = evt.Content ?? string.Empty;
                            return new DelegatePreparedWrite(
                                () => { h.Value = MakeVal(name); failRead = true; },
                                snap => capImg ? snap?.PixelHash == name : snap?.Hash == ClipboardSnapshot.FromText(name).Hash);
                        };
                        h.Adapter.OnReadSnapshot = () =>
                        {
                            if (failRead)
                            {
                                failRead = false;
                                throw new InvalidOperationException("readback locked");
                            }
                            reads.Add(h.Value!.Content);
                            return h.Value;
                        };

                        h.Service.ApplyRemoteEvent(MakeVal("A").ToEvent(sourceDeviceId: "peer", id: "stored-A"));
                        await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
                        h.Value = MakeVal(capNewer ? "C" : "B");
                        h.Service.ApplyRemoteEvent(OwnFromSent(first, id: "own-B", sourceDeviceId: "local"));

                        AssertEx.Equal(capNewer ? "C" : "B", reads[reads.Count - 1]);
                        h.Value = MakeVal("A");
                        _ = h.Service.PollLocalClipboard();
                        AssertEx.Equal(capNewer ? 2 : 1, h.Sent.Count);
                        if (capNewer) AssertEx.NotEqual(first.ClientEventId, h.Sent[1].ClientEventId);
                    });
            }
        }

        r.AddPorted(suite, "a new local value observed by write confirmation retires that operation before a later same-content copy", () =>
        {
            using var h = new ComboHarness();
            bool afterWrite = false;
            h.Adapter.OnWriteEvent = evt =>
            {
                h.Value = ClipboardSnapshot.FromText(evt.Content);
                afterWrite = true;
            };
            h.Adapter.OnReadSnapshot = () =>
            {
                if (afterWrite)
                {
                    afterWrite = false;
                    h.Value = ClipboardSnapshot.FromText("new local C");
                }
                return h.Value;
            };

            var operation = h.Service.BeginWrite(PeerRemote("A"), remote: true);
            h.Value = ClipboardSnapshot.FromText("A");
            h.Service.PollLocalClipboard();
            AssertEx.Equal(ClipboardWriteStatus.Cancelled, operation.Status);
            AssertEx.SequenceEqual(new[] { "A" }, ContentsOf(h.Sent));
        });

        foreach (string nextCopy in new[] { "A", "B" })
        {
            string capNext = nextCopy;
            r.AddPorted(suite, $"an unpaused own-echo observation preserves a subsequent real {capNext} copy", () =>
            {
                using var h = new ComboHarness();
                h.Value = ClipboardSnapshot.FromText("B");
                h.Service.PollLocalClipboard();
                var first = h.Sent[0];
                h.FailReadbackAfterWrite();
                h.Service.ApplyRemoteEvent(PeerRemote("A"));
                h.Value = ClipboardSnapshot.FromText("C");
                h.Service.ApplyRemoteEvent(OwnFromSent(first, id: "own-B", sourceDeviceId: "local"));
                h.Value = ClipboardSnapshot.FromText(capNext);
                h.Service.PollLocalClipboard();

                AssertEx.SequenceEqual(new[] { "B", capNext }, ContentsOf(h.Sent));
                AssertEx.NotEqual(first.ClientEventId, h.Sent[1].ClientEventId);
            });
        }

        r.AddPorted(suite, "a retry that observes new C preserves a later real copy of the original baseline", () =>
        {
            using var h = new ComboHarness();
            bool first = true;
            h.Adapter.OnReadSnapshot = () =>
            {
                if (first)
                {
                    first = false;
                    throw new InvalidOperationException("initial read locked");
                }
                return h.Value;
            };
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            h.Value = ClipboardSnapshot.FromText("C");
            PopFirst(h.Timers)();
            h.Value = ClipboardSnapshot.FromText("baseline");
            h.Service.PollLocalClipboard();
            AssertEx.SequenceEqual(new[] { "baseline" }, ContentsOf(h.Sent));
        });

        foreach (bool readFails in new[] { false, true })
        {
            bool capFail = readFails;
            r.AddPorted(suite, $"final paste confirmation records a real new observation, readFails={BoolJs(capFail)}", () =>
            {
                using var h = new ComboHarness();
                var operation = h.Service.BeginHistoryWrite(PeerRemote("A"));
                AssertEx.Equal(ClipboardWriteStatus.Succeeded, operation.Status);
                if (capFail)
                {
                    h.Adapter.OnReadSnapshot = () => throw new InvalidOperationException("confirm read locked");
                }
                else
                {
                    h.Value = ClipboardSnapshot.FromText("C");
                }

                AssertEx.Equal(false, h.Service.IsWriteCurrent(operation, confirm: true));
                h.Adapter.OnReadSnapshot = () => h.Value;
                h.Value = ClipboardSnapshot.FromText("A");
                h.Service.PollLocalClipboard();
                AssertEx.Equal(capFail ? 0 : 1, h.Sent.Count);
            });
        }

        r.AddPortedAsync(suite, "source recheck preserves an observed intervening value instead of rereading over it", async () =>
        {
            using var h = new ComboHarness();
            h.Service.OnSourceObserved = _ => { };
            h.Service.SourceProvider = async _ => { await Task.Yield(); return null; };
            h.Value = ClipboardSnapshot.FromText("B");
            await h.Service.PollLocalClipboard();
            var first = h.Sent[0];
            h.NowMs += 101;

            var reads = new Queue<ClipboardSnapshot>(new[]
            {
                ClipboardSnapshot.FromText("B"),
                ClipboardSnapshot.FromText("C"),
                ClipboardSnapshot.FromText("B")
            });
            h.Adapter.OnReadSnapshot = () => reads.Count > 0 ? reads.Dequeue() : h.Value;
            await h.Service.PollLocalClipboard();

            AssertEx.SequenceEqual(new[] { "B", "B" }, ContentsOf(h.Sent));
            AssertEx.NotEqual(first.ClientEventId, h.Sent[1].ClientEventId);
        });

        r.AddPortedAsync(suite, "source recheck still confirms a known pending physical write without echoing it", async () =>
        {
            using var h = new ComboHarness();
            h.Service.OnSourceObserved = _ => { };
            h.Service.SourceProvider = async _ => { await Task.Yield(); return null; };
            h.Value = ClipboardSnapshot.FromText("B");
            await h.Service.PollLocalClipboard();
            h.FailReadbackAfterWrite();
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            h.NowMs += 101;

            var reads = new Queue<ClipboardSnapshot>(new[]
            {
                ClipboardSnapshot.FromText("B"),
                ClipboardSnapshot.FromText("A")
            });
            h.Adapter.OnReadSnapshot = () => reads.Count > 0 ? reads.Dequeue() : h.Value;
            await h.Service.PollLocalClipboard();

            AssertEx.Equal(ClipboardWriteStatus.Succeeded, h.Service.CurrentWrite!.Status);
            AssertEx.Equal(1, h.Sent.Count);
        });

        foreach (string transition in new[] { "none", "new-observation", "confirmation", "known-readback" })
        {
            string capTrans = transition;
            r.AddPortedAsync(suite, $"a source query cannot outlive its observation epoch: {capTrans}", async () =>
            {
                using var h = new ComboHarness();
                h.Service.OnSourceObserved = _ => { };
                h.Service.SourceProvider = async _ => { await Task.Yield(); return null; };
                h.Value = ClipboardSnapshot.FromText("B");
                await h.Service.PollLocalClipboard();
                var first = h.Sent[0];

                if (capTrans == "confirmation" || capTrans == "known-readback")
                {
                    h.FailReadbackAfterWrite();
                    h.Service.ApplyRemoteEvent(PeerRemote("A"));
                    var reads = new Queue<ClipboardSnapshot>(capTrans == "known-readback"
                        ? new[] { ClipboardSnapshot.FromText("B"), ClipboardSnapshot.FromText("B") }
                        : new[] { ClipboardSnapshot.FromText("B") });
                    h.Adapter.OnReadSnapshot = () => reads.Count > 0 ? reads.Dequeue() : h.Value;
                    if (capTrans == "known-readback")
                    {
                        h.Adapter.OnWriteEvent = _ => throw new InvalidOperationException("D write busy");
                        h.Service.ApplyRemoteEvent(PeerRemote("D"));
                    }
                }

                h.NowMs += 101;
                TaskCompletionSource<ClipboardSourceInfo?>? resolveSource = null;
                h.Service.SourceProvider = _ =>
                {
                    resolveSource = new TaskCompletionSource<ClipboardSourceInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return resolveSource.Task;
                };
                var query = h.Service.PollLocalClipboard();
                AssertEx.NotNull(resolveSource);

                if (capTrans == "new-observation")
                {
                    h.Value = ClipboardSnapshot.FromText("C");
                    h.Service.ApplyRemoteEvent(OwnFromSent(first, id: "own-B", sourceDeviceId: "local"));
                }
                if (capTrans == "confirmation" || capTrans == "known-readback")
                {
                    foreach (var timer in h.Timers.ToArray()) timer();
                    AssertEx.Equal(ClipboardSnapshot.FromText("A").Hash, h.Service.LastObservedHash);
                }

                h.Value = ClipboardSnapshot.FromText("B");
                h.Service.SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(null);
                resolveSource!.TrySetResult(null);
                await query;

                AssertEx.Equal(capTrans == "none" ? 2 : 1, h.Sent.Count);
                await h.Service.PollLocalClipboard();
                AssertEx.Equal(2, h.Sent.Count);
                if (capTrans == "none") AssertEx.Equal(first.ClientEventId, h.Sent[1].ClientEventId);
                else AssertEx.NotEqual(first.ClientEventId, h.Sent[1].ClientEventId);
            });
        }

        foreach (bool newCopy in new[] { false, true })
        {
            bool capNew = newCopy;
            r.AddPortedAsync(suite, $"an unwritten recovery target is a fresh copy only when it reappears: new={BoolJs(capNew)}", async () =>
            {
                using var h = new ComboHarness();
                h.Value = ClipboardSnapshot.FromText("B");
                _ = h.Service.PollLocalClipboard();
                var first = h.Sent[0];
                h.Service.ApplyRemoteEvent(PeerRemote("A"));
                h.Service.RemoteWriteMaxAttempts = 2;
                h.Adapter.OnWriteEvent = _ => throw new InvalidOperationException("restoring B failed");
                h.Service.ApplyRemoteEvent(OwnFromSent(first, id: "own-B", sourceDeviceId: "local"));

                var operation = h.Service.CurrentWrite!;
                AssertEx.Equal(ClipboardWriteStatus.Pending, operation.Status);
                if (capNew) h.Value = ClipboardSnapshot.FromText("B");
                _ = h.Service.PollLocalClipboard();
                foreach (var timer in h.Timers.ToArray()) timer();
                _ = h.Service.PollLocalClipboard();

                AssertEx.Equal(false, await operation.Completion);
                AssertEx.Equal(capNew ? ClipboardWriteStatus.Cancelled : ClipboardWriteStatus.Failed, operation.Status);
                AssertEx.Equal(capNew ? 2 : 1, h.Sent.Count);
                if (capNew) AssertEx.NotEqual(first.ClientEventId, h.Sent[1].ClientEventId);
            });
        }

        foreach (bool failed in new[] { false, true })
        {
            foreach (bool image in new[] { false, true })
            {
                bool capFail = failed;
                bool capImg = image;
                r.AddPorted(suite, $"finished operation baselines are not permanent evidence: failed={BoolJs(capFail)}, image={BoolJs(capImg)}", () =>
                {
                    using var h = new ComboHarness();
                    ClipboardSnapshot MakeVal(string name) => capImg
                        ? new ClipboardSnapshot("image/png", "base64", Convert.ToBase64String(Hashing.EncodeUtf8(name)), 1, $"encoded-{name}", PixelHash: name)
                        : ClipboardSnapshot.FromText(name);

                    h.Value = MakeVal("B");
                    h.Service.PollLocalClipboard();
                    var first = h.Sent[0];
                    bool failRead = false;
                    h.Service.RemoteWriteMaxAttempts = 1;

                    h.Adapter.OnPrepareWrite = (evt, _) =>
                    {
                        string name = capImg
                            ? Encoding.UTF8.GetString(Convert.FromBase64String(evt.Content ?? ""))
                            : (evt.Content ?? "");
                        return new DelegatePreparedWrite(
                            () => { h.Value = MakeVal(name); failRead = capFail; },
                            snap => capImg ? snap?.PixelHash == name : snap?.Hash == ClipboardSnapshot.FromText(name).Hash);
                    };
                    h.Adapter.OnReadSnapshot = () =>
                    {
                        if (failRead)
                        {
                            failRead = false;
                            throw new InvalidOperationException("readback locked");
                        }
                        return h.Value;
                    };

                    h.Service.ApplyRemoteEvent(MakeVal("A").ToEvent(sourceDeviceId: "peer", id: "stored-A"));
                    AssertEx.Equal(capFail ? ClipboardWriteStatus.Failed : ClipboardWriteStatus.Succeeded, h.Service.CurrentWrite!.Status);
                    h.Service.PollLocalClipboard();
                    AssertEx.Equal(1, h.Sent.Count);

                    h.Value = MakeVal("B");
                    h.Service.ApplyRemoteEvent(OwnFromSent(first, id: "own-B", sourceDeviceId: "local"));
                    h.Value = MakeVal("A");
                    h.Service.PollLocalClipboard();

                    AssertEx.Equal(2, h.Sent.Count);
                    AssertEx.Equal(MakeVal("A").Hash, h.Sent[1].Snapshot.Hash);
                    AssertEx.NotEqual(first.ClientEventId, h.Sent[1].ClientEventId);
                });
            }
        }

        r.AddPorted(suite, "a previous submitted write does not cancel the next remote retry", () =>
        {
            using var h = new ComboHarness();
            h.FailReadbackAfterWrite();
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            h.Adapter.OnWriteEvent = _ => throw new InvalidOperationException("second write busy");
            h.Service.ApplyRemoteEvent(PeerRemote("B"));
            h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);

            h.Adapter.OnWriteEvent = evt => { h.Value = ClipboardSnapshot.FromText(evt.Content); };
            foreach (var timer in h.Timers.ToArray()) timer();
            AssertEx.Equal("B", h.Value!.Content);
        });

        foreach (bool image in new[] { false, true })
        {
            foreach (bool history in new[] { false, true })
            {
                foreach (bool staleBefore in new[] { false, true })
                {
                    bool capImg = image;
                    bool capHist = history;
                    bool capStale = staleBefore;
                    r.AddPorted(
                        suite,
                        $"a new physical write preserves the prior readback: image={BoolJs(capImg)}, history={BoolJs(capHist)}, staleBefore={BoolJs(capStale)}",
                        () =>
                        {
                            using var h = new ComboHarness();
                            ClipboardSnapshot MakeVal(string name) => capImg
                                ? new ClipboardSnapshot("image/png", "base64", Convert.ToBase64String(Hashing.EncodeUtf8(name)), 1, $"encoded-{name}", PixelHash: name)
                                : ClipboardSnapshot.FromText(name);

                            var reads = new Queue<ClipboardSnapshot>();
                            bool failedRead = false;
                            h.Adapter.OnReadSnapshot = () =>
                            {
                                if (failedRead)
                                {
                                    failedRead = false;
                                    throw new InvalidOperationException("A readback locked");
                                }
                                return reads.Count > 0 ? reads.Dequeue() : h.Value;
                            };
                            h.Adapter.OnPrepareWrite = (evt, _) =>
                            {
                                string name = capImg
                                    ? Encoding.UTF8.GetString(Convert.FromBase64String(evt.Content ?? ""))
                                    : (evt.Content ?? "");
                                return new DelegatePreparedWrite(
                                    () =>
                                    {
                                        h.Value = MakeVal(name);
                                        if (name == "A") failedRead = true;
                                        if (name == "B") reads.Enqueue(MakeVal("A"));
                                    },
                                    snap => capImg ? snap?.PixelHash == name : snap?.Hash == ClipboardSnapshot.FromText(name).Hash);
                            };

                            h.Service.ApplyRemoteEvent(MakeVal("A").ToEvent(sourceDeviceId: "peer", id: "stored-A"));
                            if (capStale) reads.Enqueue(ClipboardSnapshot.FromText("baseline"));
                            var b = MakeVal("B").ToEvent(sourceDeviceId: "peer", id: "stored-B");
                            var operation = capHist ? h.Service.BeginHistoryWrite(b) : h.Service.BeginWrite(b, remote: true);
                            h.Service.PollLocalClipboard();

                            AssertEx.Equal(ClipboardWriteStatus.Succeeded, operation.Status);
                            AssertEx.Equal(0, h.Sent.Count);
                            AssertEx.Equal(MakeVal("B").Hash, h.Value!.Hash);

                            h.Value = MakeVal("C");
                            h.Service.PollLocalClipboard();
                            h.Value = MakeVal("A");
                            h.Service.PollLocalClipboard();
                            AssertEx.Equal(2, h.Sent.Count);
                        });
                }
            }
        }

        foreach (bool newCopy in new[] { false, true })
        {
            bool capNew = newCopy;
            r.AddPorted(suite, $"unconfirmed-write capacity waits for readback and protects a new copy={BoolJs(capNew)}", () =>
            {
                using var h = new ComboHarness();
                bool stale = true;
                h.Adapter.OnReadSnapshot = () => stale ? ClipboardSnapshot.FromText("baseline") : h.Value;
                h.Service.ApplyRemoteEvent(PeerRemote("A"));
                h.Service.ApplyRemoteEvent(PeerRemote("B"));
                h.Service.ApplyRemoteEvent(PeerRemote("C"));
                AssertEx.SequenceEqual(new string?[] { "A", "B" }, h.Writes);

                stale = false;
                if (capNew) h.Value = ClipboardSnapshot.FromText("local D");
                h.Service.PollLocalClipboard();
                foreach (var timer in h.Timers.ToArray()) timer();

                AssertEx.Equal(capNew ? "local D" : "C", h.Value!.Content);
                AssertEx.Equal(capNew ? 1 : 0, h.Sent.Count);
            });
        }

        foreach (bool writeBusy in new[] { false, true })
        {
            bool capBusy = writeBusy;
            r.AddPorted(suite, $"own latest commit accepts the older of two physical readbacks: busy={BoolJs(capBusy)}", () =>
            {
                using var h = new ComboHarness();
                h.Value = ClipboardSnapshot.FromText("C");
                h.Service.PollLocalClipboard();
                var own = OwnFromSent(h.Sent[0], id: "own-C", sourceDeviceId: "local");

                var reads = new Queue<ClipboardSnapshot>();
                bool failRead = false;
                bool busy = capBusy;
                h.Adapter.OnReadSnapshot = () =>
                {
                    if (failRead)
                    {
                        failRead = false;
                        throw new InvalidOperationException("A readback locked");
                    }
                    return reads.Count > 0 ? reads.Dequeue() : h.Value;
                };
                h.Adapter.OnWriteEvent = evt =>
                {
                    if (evt.Content == "C" && busy)
                    {
                        busy = false;
                        throw new InvalidOperationException("C write busy");
                    }
                    h.Value = ClipboardSnapshot.FromText(evt.Content);
                    if (evt.Content == "A") failRead = true;
                    if (evt.Content == "B") reads.Enqueue(ClipboardSnapshot.FromText("C"));
                };

                h.Service.ApplyRemoteEvent(PeerRemote("A"));
                reads.Enqueue(ClipboardSnapshot.FromText("C"));
                h.Service.ApplyRemoteEvent(PeerRemote("B"));
                reads.Enqueue(ClipboardSnapshot.FromText("A"));
                reads.Enqueue(ClipboardSnapshot.FromText("A"));
                h.Service.ApplyRemoteEvent(own);
                if (capBusy) reads.Enqueue(ClipboardSnapshot.FromText("A"));

                foreach (var timer in h.Timers.ToArray()) timer();
                h.Service.PollLocalClipboard();
                AssertEx.Equal("C", h.Value!.Content);
                AssertEx.Equal(1, h.Sent.Count);
            });
        }

        foreach (bool image in new[] { false, true })
        {
            foreach (string phase in new[] { "precheck", "first-read", "capacity-retry" })
            {
                bool capImg = image;
                string capPhase = phase;
                r.AddPorted(suite, $"own recovery shares prior evidence at {capPhase}, image={BoolJs(capImg)}", () =>
                {
                    using var h = new ComboHarness();
                    ClipboardSnapshot MakeVal(string name) => capImg
                        ? new ClipboardSnapshot("image/png", "base64", Convert.ToBase64String(Hashing.EncodeUtf8(name)), 1, $"encoded-{name}", PixelHash: name)
                        : ClipboardSnapshot.FromText(name);

                    h.Value = MakeVal("C");
                    h.Service.PollLocalClipboard();
                    var own = OwnFromSent(h.Sent[0], id: "own-C", sourceDeviceId: "local");
                    var reads = new Queue<ClipboardSnapshot>();
                    bool failRead = false;

                    h.Adapter.OnReadSnapshot = () =>
                    {
                        if (failRead)
                        {
                            failRead = false;
                            throw new InvalidOperationException("readback locked");
                        }
                        return reads.Count > 0 ? reads.Dequeue() : h.Value;
                    };
                    h.Adapter.OnPrepareWrite = (evt, _) =>
                    {
                        string name = capImg
                            ? Encoding.UTF8.GetString(Convert.FromBase64String(evt.Content ?? ""))
                            : (evt.Content ?? "");
                        return new DelegatePreparedWrite(
                            () => { h.Writes.Add(name); h.Value = MakeVal(name); failRead = name != "C"; },
                            snap => capImg ? snap?.PixelHash == name : snap?.Hash == ClipboardSnapshot.FromText(name).Hash);
                    };

                    h.Service.ApplyRemoteEvent(MakeVal("A").ToEvent(sourceDeviceId: "peer", id: "stored-A"));
                    reads.Enqueue(MakeVal("C"));
                    h.Service.ApplyRemoteEvent(MakeVal("B").ToEvent(sourceDeviceId: "peer", id: "stored-B"));

                    if (capPhase == "precheck")
                    {
                        reads.Enqueue(MakeVal("A"));
                    }
                    else if (capPhase == "first-read")
                    {
                        reads.Enqueue(MakeVal("C"));
                        reads.Enqueue(MakeVal("A"));
                    }
                    else
                    {
                        reads.Enqueue(MakeVal("C"));
                        reads.Enqueue(MakeVal("C"));
                    }

                    h.Service.ApplyRemoteEvent(own);
                    if (capPhase == "capacity-retry")
                    {
                        AssertEx.SequenceEqual(new string?[] { "A", "B" }, h.Writes);
                        reads.Enqueue(MakeVal("A"));
                        h.Service.PollLocalClipboard();
                        reads.Enqueue(MakeVal("A"));
                    }

                    foreach (var timer in h.Timers.ToArray()) timer();
                    h.Service.PollLocalClipboard();
                    AssertEx.Equal(MakeVal("C").Hash, h.Value!.Hash);
                    AssertEx.Equal(1, h.Sent.Count);
                    AssertEx.Equal(ClipboardWriteStatus.Succeeded, h.Service.CurrentWrite!.Status);
                });
            }
        }

        foreach (bool newerCopy in new[] { false, true })
        {
            bool capNewer = newerCopy;
            r.AddPorted(
                suite,
                $"own recovery does not overlook an older physical write when the latest write failed: new={BoolJs(capNewer)}",
                () =>
                {
                    using var h = new ComboHarness();
                    h.Value = ClipboardSnapshot.FromText("C");
                    h.Service.PollLocalClipboard();
                    var own = OwnFromSent(h.Sent[0], id: "own-C", sourceDeviceId: "local");
                    var reads = new Queue<ClipboardSnapshot>();
                    bool failRead = false;

                    h.Adapter.OnReadSnapshot = () =>
                    {
                        if (failRead)
                        {
                            failRead = false;
                            throw new InvalidOperationException("A readback locked");
                        }
                        return reads.Count > 0 ? reads.Dequeue() : h.Value;
                    };
                    h.Adapter.OnWriteEvent = evt =>
                    {
                        if (evt.Content == "B") throw new InvalidOperationException("B write failed");
                        h.Value = ClipboardSnapshot.FromText(evt.Content);
                        if (evt.Content == "A") failRead = true;
                    };

                    h.Service.ApplyRemoteEvent(PeerRemote("A"));
                    reads.Enqueue(ClipboardSnapshot.FromText("C"));
                    h.Service.ApplyRemoteEvent(PeerRemote("B"));
                    if (capNewer) h.Value = ClipboardSnapshot.FromText("D");
                    else reads.Enqueue(ClipboardSnapshot.FromText("C"));

                    h.Service.ApplyRemoteEvent(own);
                    foreach (var timer in h.Timers.ToArray()) timer();
                    AssertEx.Equal(capNewer ? "D" : "C", h.Value!.Content);
                });
        }

        foreach (bool newerCopy in new[] { false, true })
        {
            bool capNewer = newerCopy;
            r.AddPorted(suite, $"own recovery retires consumed predecessor values: new={BoolJs(capNewer)}", () =>
            {
                using var h = new ComboHarness();
                h.Value = ClipboardSnapshot.FromText("C");
                h.Service.PollLocalClipboard();
                var own = OwnFromSent(h.Sent[0], id: "own-C", sourceDeviceId: "local");
                var reads = new Queue<ClipboardSnapshot>();
                bool failRead = false;
                bool busy = true;

                h.Adapter.OnReadSnapshot = () =>
                {
                    if (failRead)
                    {
                        failRead = false;
                        throw new InvalidOperationException("readback locked");
                    }
                    return reads.Count > 0 ? reads.Dequeue() : h.Value;
                };
                h.Adapter.OnWriteEvent = evt =>
                {
                    if (evt.Content == "C" && busy) throw new InvalidOperationException("C busy");
                    h.Value = ClipboardSnapshot.FromText(evt.Content);
                    if (evt.Content == "A") failRead = true;
                    if (evt.Content == "B") reads.Enqueue(ClipboardSnapshot.FromText("C"));
                };

                h.Service.ApplyRemoteEvent(PeerRemote("A"));
                reads.Enqueue(ClipboardSnapshot.FromText("C"));
                h.Service.ApplyRemoteEvent(PeerRemote("B"));
                reads.Enqueue(ClipboardSnapshot.FromText("A"));
                reads.Enqueue(ClipboardSnapshot.FromText("A"));
                h.Service.ApplyRemoteEvent(own);
                h.Service.PollLocalClipboard();
                AssertEx.Equal(ClipboardSnapshot.FromText("B").Hash, h.Service.LastObservedHash);

                busy = false;
                if (capNewer) h.Value = ClipboardSnapshot.FromText("A");
                foreach (var timer in h.Timers.ToArray()) timer();
                h.Service.PollLocalClipboard();

                AssertEx.Equal(capNewer ? "A" : "C", h.Value!.Content);
                AssertEx.SequenceEqual(capNewer ? new[] { "C", "A" } : new[] { "C" }, ContentsOf(h.Sent));
            });
        }

        r.AddPortedAsync(suite, "cancelling with two unresolved writes recognizes both in order without broadcasting", async () =>
        {
            using var h = new ComboHarness();
            bool stale = true;
            h.Adapter.OnReadSnapshot = () => stale ? ClipboardSnapshot.FromText("baseline") : h.Value;
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            h.Service.ApplyRemoteEvent(PeerRemote("B"));
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            stale = false;

            h.Value = ClipboardSnapshot.FromText("A");
            _ = h.Service.PollLocalClipboard();
            h.Value = ClipboardSnapshot.FromText("B");
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);

            h.Value = ClipboardSnapshot.FromText("C");
            _ = h.Service.PollLocalClipboard();
            h.Value = ClipboardSnapshot.FromText("A");
            _ = h.Service.PollLocalClipboard();
            AssertEx.SequenceEqual(new[] { "C", "A" }, ContentsOf(h.Sent));
        });

        r.AddPorted(suite, "unresolved-write backpressure exhausts honestly and does not echo the earlier physical result", () =>
        {
            using var h = new ComboHarness();
            bool stale = true;
            h.Adapter.OnReadSnapshot = () => stale ? ClipboardSnapshot.FromText("baseline") : h.Value;
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            h.Service.ApplyRemoteEvent(PeerRemote("B"));
            h.Service.RemoteWriteMaxAttempts = 2;
            var operation = h.Service.BeginWrite(PeerRemote("C"), remote: true);
            foreach (var timer in h.Timers.ToArray()) timer();

            AssertEx.Equal(ClipboardWriteStatus.Failed, operation.Status);
            AssertEx.SequenceEqual(new string?[] { "A", "B" }, h.Writes);
            stale = false;
            h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);
            AssertEx.Equal(ClipboardWriteStatus.Failed, operation.Status);

            h.Value = ClipboardSnapshot.FromText("C");
            h.Service.PollLocalClipboard();
            AssertEx.SequenceEqual(new[] { "C" }, ContentsOf(h.Sent));
        });

        foreach (bool newBaseline in new[] { false, true })
        {
            bool capNewBase = newBaseline;
            r.AddPortedAsync(
                suite,
                $"Hub switch preserves delayed write provenance but retires it for a new baseline={BoolJs(capNewBase)}",
                async () =>
                {
                    using var h = new ComboHarness();
                    bool stale = true;
                    h.Adapter.OnReadSnapshot = () => stale ? ClipboardSnapshot.FromText("baseline") : h.Value;
                    h.Service.ApplyRemoteEvent(PeerRemote("A"));
                    h.Service.ApplyRemoteEvent(PeerRemote("B"));
                    if (capNewBase)
                    {
                        stale = false;
                        h.Value = ClipboardSnapshot.FromText("new baseline C");
                    }
                    await h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" });
                    stale = false;
                    h.Value = ClipboardSnapshot.FromText("B");
                    _ = h.Service.PollLocalClipboard();
                    AssertEx.Equal(capNewBase ? 1 : 0, h.Sent.Count);
                });
        }

        foreach (bool image in new[] { false, true })
        {
            foreach (bool history in new[] { false, true })
            {
                foreach (bool pollFirst in new[] { false, true })
                {
                    foreach (bool newerCopy in new[] { false, true })
                    {
                        bool capImg = image;
                        bool capHist = history;
                        bool capPoll = pollFirst;
                        bool capNewer = newerCopy;
                        r.AddPorted(
                            suite,
                            $"prior write advances unread baseline: image={BoolJs(capImg)}, history={BoolJs(capHist)}, pollFirst={BoolJs(capPoll)}, new={BoolJs(capNewer)}",
                            () =>
                            {
                                using var h = new ComboHarness();
                                ClipboardSnapshot MakeVal(string name) => capImg
                                    ? new ClipboardSnapshot("image/png", "base64", Convert.ToBase64String(Hashing.EncodeUtf8(name)), 1, $"encoded-{name}", PixelHash: name)
                                    : ClipboardSnapshot.FromText(name);

                                bool failRead = false;
                                h.Adapter.OnPrepareWrite = (evt, _) =>
                                {
                                    string name = capImg
                                        ? Encoding.UTF8.GetString(Convert.FromBase64String(evt.Content ?? ""))
                                        : (evt.Content ?? "");
                                    return new DelegatePreparedWrite(
                                        () => { h.Value = MakeVal(name); if (name == "A") failRead = true; },
                                        snap => capImg ? snap?.PixelHash == name : snap?.Hash == ClipboardSnapshot.FromText(name).Hash);
                                };
                                h.Adapter.OnReadSnapshot = () =>
                                {
                                    if (failRead)
                                    {
                                        failRead = false;
                                        throw new InvalidOperationException("read locked");
                                    }
                                    return h.Value;
                                };

                                h.Service.ApplyRemoteEvent(MakeVal("A").ToEvent(sourceDeviceId: "peer", id: "stored-A"));
                                failRead = true;
                                var b = MakeVal("B").ToEvent(sourceDeviceId: "peer", id: "stored-B");
                                if (capHist) h.Service.BeginHistoryWrite(b);
                                else h.Service.ApplyRemoteEvent(b);
                                if (capPoll) h.Service.PollLocalClipboard();

                                AssertEx.Equal(0, h.Sent.Count);
                                if (capNewer) h.Value = MakeVal("C");
                                foreach (var timer in h.Timers.ToArray()) timer();
                                h.Service.PollLocalClipboard();

                                AssertEx.Equal(MakeVal(capNewer ? "C" : "B").Hash, h.Value!.Hash);
                                AssertEx.Equal(capNewer ? 1 : 0, h.Sent.Count);
                            });
                    }
                }
            }
        }

        foreach (bool newerCopy in new[] { false, true })
        {
            bool capNewer = newerCopy;
            r.AddPorted(
                suite,
                $"a stale first observation followed by a failed write accepts a known prior readback: new={BoolJs(capNewer)}",
                () =>
                {
                    using var h = new ComboHarness();
                    h.FailReadbackAfterWrite();
                    h.Service.ApplyRemoteEvent(PeerRemote("A"));

                    bool stale = true;
                    bool writeFails = true;
                    h.Adapter.OnReadSnapshot = () =>
                    {
                        if (stale)
                        {
                            stale = false;
                            return ClipboardSnapshot.FromText("baseline");
                        }
                        return h.Value;
                    };
                    h.Adapter.OnWriteEvent = evt =>
                    {
                        if (writeFails)
                        {
                            writeFails = false;
                            throw new InvalidOperationException("busy");
                        }
                        h.Value = ClipboardSnapshot.FromText(evt.Content);
                    };

                    h.Service.ApplyRemoteEvent(PeerRemote("B"));
                    h.Service.PollLocalClipboard();
                    AssertEx.Equal(0, h.Sent.Count);
                    if (capNewer) h.Value = ClipboardSnapshot.FromText("C");
                    foreach (var timer in h.Timers.ToArray()) timer();
                    AssertEx.Equal(capNewer ? "C" : "B", h.Value!.Content);
                });
        }

        r.AddPortedAsync(suite, "cancelling own recovery after stale baseline reads still recognizes the prior physical write", async () =>
        {
            using var h = new ComboHarness();
            h.Value = ClipboardSnapshot.FromText("B");
            _ = h.Service.PollLocalClipboard();
            var own = OwnFromSent(h.Sent[0], id: "own-B", sourceDeviceId: "local");
            int staleReads = 0;

            h.Adapter.OnReadSnapshot = () => staleReads-- > 0 ? ClipboardSnapshot.FromText("B") : h.Value;
            h.Adapter.OnWriteEvent = evt =>
            {
                if (evt.Content == "B") throw new InvalidOperationException("restoring B is busy");
                h.Value = ClipboardSnapshot.FromText(evt.Content);
                staleReads = 4;
            };

            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            h.Service.ApplyRemoteEvent(own);
            _ = h.Service.PollLocalClipboard();
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            _ = h.Service.PollLocalClipboard();

            AssertEx.Equal("A", h.Value!.Content);
            AssertEx.Equal(1, h.Sent.Count);
        });

        r.AddPortedAsync(suite, "failed connection save keeps the old configuration and running service", async () =>
        {
            using var h = new ComboHarness();
            var previous = h.Store.Get();
            h.Store.SaveOverride = _ => Task.FromException(new IOException("disk full"));
            await h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" });

            AssertEx.Equal("config-error", h.Status.State);
            AssertEx.Equal(previous, h.Store.Get());
            AssertEx.Equal(true, h.HubRunning);
            AssertEx.Equal(false, h.Service.IsStopped);
            AssertEx.Equal(true, h.HistoryRefresh.Enabled);
        });

        foreach (bool sentBeforeRename in new[] { false, true })
        {
            bool capSent = sentBeforeRename;
            r.AddPortedAsync(suite, $"renaming preserves an offline copy and its retry ID: submitted={BoolJs(capSent)}", async () =>
            {
                using var h = new ComboHarness();
                h.Online = capSent;
                h.Value = ClipboardSnapshot.FromText("offline B");
                _ = h.Service.PollLocalClipboard();
                string id = h.Service.LocalEvent!.Id;

                h.Online = false;
                await h.UpdateAsync(new SettingsPatch { DeviceName = "Renamed" });
                h.Online = true;
                h.NowMs += 101;
                _ = h.Service.PollLocalClipboard();

                AssertEx.Equal("offline B", h.Sent[h.Sent.Count - 1].Snapshot.Content);
                AssertEx.Equal(id, h.Sent[h.Sent.Count - 1].ClientEventId);
                AssertEx.Equal(capSent ? 2 : 1, h.Sent.Count);
            });
        }

        r.AddPortedAsync(suite, "switching to a different Hub does not send the old pending copy there", async () =>
        {
            using var h = new ComboHarness();
            h.Online = false;
            h.Value = ClipboardSnapshot.FromText("old Hub pending copy");
            _ = h.Service.PollLocalClipboard();
            await h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" });
            h.Online = true;
            _ = h.Service.PollLocalClipboard();

            AssertEx.Equal(0, h.Sent.Count);
            AssertEx.Equal(true, h.HubRunning);
            AssertEx.Equal(false, h.Service.IsStopped);
        });

        r.AddPortedAsync(suite, "ConfigStore does not publish a failed filesystem write or leak it into the next patch", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string path = sandbox.Combine("config.json");
            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = path,
                Env = new Dictionary<string, string?> { ["CLIPBOARD_CLIENT_HUB_URL"] = "http://old.example" }
            });
            await store.SaveAsync();
            Directory.CreateDirectory(path + ".tmp");

            await AssertEx.ThrowsAsync<Exception>(() => store.UpdateAsync(new SettingsPatch { HubUrl = "http://failed.example" }));
            AssertEx.Equal("http://old.example", store.Get().HubUrl);

            Directory.Delete(path + ".tmp", recursive: true);
            await store.UpdateAsync(new SettingsPatch { Language = "en" });
            AssertEx.Equal("http://old.example", JsonLite.ParseObject(File.ReadAllText(path, Utf8NoBom)).GetStringOrNull("hubUrl"));
            AssertEx.Equal("en", store.Get().Language);
        });

        r.AddPortedAsync(suite, "a failed queued setting does not leak into a later successful setting", async () =>
        {
            using var h = new ComboHarness();
            var completeFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            h.Store.SaveOverride = _ => ++calls == 1 ? completeFirst.Task : Task.CompletedTask;

            var first = h.Store.UpdateAsync(new SettingsPatch { HubUrl = "http://failed.example" });
            var second = h.Store.UpdateAsync(new SettingsPatch { Language = "en" });
            await Task.Yield();
            completeFirst.TrySetException(new IOException("first save failed"));

            await AssertEx.ThrowsAsync<IOException>(() => first);
            await second;
            AssertEx.Equal("http://old.example", h.Store.Get().HubUrl);
            AssertEx.Equal("en", h.Store.Get().Language);
        });

        r.AddPortedAsync(suite, "a queued rule merge observes the last committed user restriction", async () =>
        {
            using var h = new ComboHarness();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Store.SaveOverride = _ => release.Task;

            var userUpdate = h.Store.UpdateAsync(new SettingsPatch
            {
                DeviceRules = new Dictionary<string, DeviceRule> { ["peer"] = new(Receive: false) }
            });
            await Task.Yield();
            h.Store.SaveOverride = _ => Task.CompletedTask;

            var merge = h.Coordinator.HandleDevicesAsync(new[]
            {
                new Device("peer", Ip: "192.0.2.1"),
                new Device("other", Ip: "192.0.2.2")
            });
            release.TrySetResult(true);
            await userUpdate;
            await merge;

            AssertEx.Equal(false, h.Store.Get().DeviceRules["peer"].Receive);
            AssertEx.Equal(true, h.Store.Get().DeviceRules["other"].Receive);
        });

        r.AddPortedAsync(suite, "a newly observed unrelated value retires old write evidence before another write fails", async () =>
        {
            using var h = new ComboHarness();
            h.FailReadbackAfterWrite();
            h.Service.ApplyRemoteEvent(PeerRemote("A"));
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            h.Value = ClipboardSnapshot.FromText("C");
            h.Adapter.OnWriteEvent = _ => throw new InvalidOperationException("history write busy");
            h.Service.BeginHistoryWrite(PeerRemote("B"));
            h.Value = ClipboardSnapshot.FromText("A");
            foreach (var timer in h.Timers.ToArray()) timer();
            _ = h.Service.PollLocalClipboard();

            AssertEx.SequenceEqual(new[] { "A" }, ContentsOf(h.Sent));
        });

        r.AddPortedAsync(suite, "a new Hub never inherits an old pending copy when startup read fails", async () =>
        {
            using var h = new ComboHarness();
            h.Online = false;
            h.Value = ClipboardSnapshot.FromText("old pending B");
            _ = h.Service.PollLocalClipboard();

            bool first = true;
            h.Adapter.OnReadSnapshot = () =>
            {
                if (first)
                {
                    first = false;
                    throw new InvalidOperationException("startup read locked");
                }
                return h.Value;
            };
            await h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" });
            h.Online = true;
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);
        });

        r.AddPortedAsync(suite, "saving an unchanged connection address preserves the pending operation", async () =>
        {
            using var h = new ComboHarness();
            h.Value = ClipboardSnapshot.FromText("pending B");
            _ = h.Service.PollLocalClipboard();
            string? id = h.Sent[0].ClientEventId;
            await h.UpdateAsync(new SettingsPatch { HubUrl = h.Store.Get().HubUrl });
            h.NowMs += 101;
            _ = h.Service.PollLocalClipboard();

            AssertEx.Equal(2, h.Sent.Count);
            AssertEx.Equal(id, h.Sent[1].ClientEventId);
        });

        r.AddPortedAsync(suite, "failed policy persistence leaves the permitted incoming retry alive", async () =>
        {
            using var h = new ComboHarness();
            h.Adapter.OnWriteEvent = _ => throw new InvalidOperationException("busy");
            var operation = h.Service.BeginWrite(PeerRemote("A"), remote: true);
            h.Store.SaveOverride = _ => Task.FromException(new IOException("save failed"));
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            h.Adapter.OnWriteEvent = evt => { h.Value = ClipboardSnapshot.FromText(evt.Content); };
            PopFirst(h.Timers)();

            AssertEx.Equal(true, await operation.Completion);
            AssertEx.Equal("A", h.Value!.Content);
        });

        r.AddPortedAsync(suite, "cancelled image write uses canonical pixels and still permits a different image", async () =>
        {
            using var h = new ComboHarness();
            bool failRead = false;
            static ClipboardSnapshot Picture(string pixelHash) =>
                new("image/png", "base64", "encoded", 7, $"encoded-{pixelHash}", PixelHash: pixelHash);

            h.Adapter.OnPrepareWrite = (_, _) => new DelegatePreparedWrite(
                () => { h.Value = Picture("A"); failRead = true; },
                snap => snap?.PixelHash == "A");
            h.Adapter.OnReadSnapshot = () =>
            {
                if (failRead)
                {
                    failRead = false;
                    throw new InvalidOperationException("readback locked");
                }
                return h.Value;
            };

            h.Service.ApplyRemoteEvent(Picture("original-A-encoding").ToEvent(sourceDeviceId: "peer"));
            await h.UpdateAsync(new SettingsPatch { PauseReceive = true });
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);

            h.Value = Picture("C");
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(1, h.Sent.Count);
            AssertEx.Equal("C", h.Sent[0].Snapshot.PixelHash);
        });

        r.AddPortedAsync(suite, "rapid rule clicks merge against the preceding accepted setting", async () =>
        {
            using var h = new ComboHarness();
            await Task.WhenAll(
                h.Coordinator.UpdateRuleAsync("one", RuleColumn.Receive, false),
                h.Coordinator.UpdateRuleAsync("two", RuleColumn.Receive, false));

            AssertEx.Equal(false, h.Store.Get().DeviceRules["one"].Receive);
            AssertEx.Equal(false, h.Store.Get().DeviceRules["two"].Receive);
        });

        r.AddPortedAsync(suite, "a failed Hub change followed by rename preserves the original pending copy", async () =>
        {
            using var h = new ComboHarness();
            h.Online = false;
            h.Value = ClipboardSnapshot.FromText("B");
            _ = h.Service.PollLocalClipboard();
            string id = h.Service.LocalEvent!.Id;

            int saves = 0;
            h.Store.SaveOverride = _ => ++saves == 1
                ? Task.FromException(new IOException("first save failed"))
                : Task.CompletedTask;

            await Task.WhenAll(
                h.UpdateAsync(new SettingsPatch { HubUrl = "http://failed.example" }),
                h.UpdateAsync(new SettingsPatch { DeviceName = "Renamed" }));

            AssertEx.Equal("http://old.example", h.Store.Get().HubUrl);
            h.Online = true;
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(1, h.Sent.Count);
            AssertEx.Equal(id, h.Sent[0].ClientEventId);
        });

        r.AddPortedAsync(suite, "a Hub change followed by rename restarts the latest connection without reviving old work", async () =>
        {
            using var h = new ComboHarness();
            h.Online = false;
            h.Value = ClipboardSnapshot.FromText("old B");
            _ = h.Service.PollLocalClipboard();

            TaskCompletionSource<ClientSettings?>? finishProxy = null;
            int syncCalls = 0;
            h.SyncHubConnectionSettingsHook = () =>
            {
                if (++syncCalls == 1)
                {
                    finishProxy = new TaskCompletionSource<ClientSettings?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return finishProxy.Task;
                }
                return Task.FromResult<ClientSettings?>(h.Store.Get());
            };

            var change = h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" });
            var rename = h.UpdateAsync(new SettingsPatch { DeviceName = "Renamed" });
            for (int i = 0; i < 20 && finishProxy == null; i++) await Task.Delay(1);
            finishProxy!.TrySetResult(h.Store.Get());
            await Task.WhenAll(change, rename);

            AssertEx.Equal("Renamed", h.Store.Get().DeviceName);
            AssertEx.Equal("http://new.example", h.Store.Get().HubUrl);
            AssertEx.Equal(true, h.HubRunning);
            AssertEx.Equal(false, h.Service.IsStopped);
            h.Online = true;
            _ = h.Service.PollLocalClipboard();
            AssertEx.Equal(0, h.Sent.Count);
        });

        r.AddPortedAsync(suite, "real Hub rename preserves lost-ACK identity and an offline copy", async () =>
        {
            using var sandbox = new TempSandboxDir();
            var server = new InMemoryHubServer();
            using var h = new ComboHarness(configPath: sandbox.Combine("config.json"), memoryOnlySave: false);
            await h.Store.UpdateAsync(new SettingsPatch { HubUrl = "http://127.0.0.1:8787" });

            var realHub = new HubClient(
                () => h.Store.Get(),
                new HubClientOptions { TransportFactory = server, RestClient = server });
            var wrapper = new InterceptingHubWrapper(realHub);
            h.ActiveHub = wrapper;
            h.Service.Hub = wrapper;
            h.Service.PollMs = 60_000;

            var receiver = new HubClient(
                () => h.Store.Get() with { DeviceId = "receiver", DeviceName = "Receiver" },
                new HubClientOptions { TransportFactory = server, RestClient = server });
            var deliveries = new List<ClipboardEvent>();
            receiver.OnClipboard += evt => deliveries.Add(evt);

            static Task WaitConnectedAsync(HubClient client)
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<ClientStatus>? listener = null;
                listener = st =>
                {
                    if (st.State == "connected")
                    {
                        client.OnStatus -= listener;
                        tcs.TrySetResult(true);
                    }
                };
                client.OnStatus += listener;
                return tcs.Task;
            }

            try
            {
                var ready = Task.WhenAll(WaitConnectedAsync(realHub), WaitConnectedAsync(receiver));
                h.Service.Start();
                wrapper.Start();
                receiver.Start();
                await ready;

                bool dropConfirmation = true;
                wrapper.ShouldForwardAck = _ => !dropConfirmation;
                wrapper.ShouldForwardClipboard = evt => !(dropConfirmation && evt.SourceDeviceId == "local");

                h.Value = ClipboardSnapshot.FromText("B");
                var delivered1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                receiver.OnClipboard += _ => delivered1.TrySetResult(true);
                await h.Service.PollLocalClipboard();
                await delivered1.Task;

                string id = h.Service.LocalEvent!.Id;
                var reconnected = WaitConnectedAsync(realHub);
                await h.UpdateAsync(new SettingsPatch { DeviceName = "Renamed" });
                await reconnected;

                dropConfirmation = false;
                h.NowMs += 101;
                var acked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                wrapper.OnAck += _ => acked.TrySetResult(true);
                await h.Service.PollLocalClipboard();
                await acked.Task;

                var history = await realHub.FetchHistoryAsync();
                AssertEx.Equal(1, history.Count);
                AssertEx.Equal(id, history[0].ClientEventId);
                AssertEx.Equal(1, deliveries.Count);

                wrapper.Stop();
                h.Value = ClipboardSnapshot.FromText("offline C");
                await h.Service.PollLocalClipboard();

                var onlineAgain = WaitConnectedAsync(realHub);
                await h.UpdateAsync(new SettingsPatch { DeviceName = "Renamed again" });
                await onlineAgain;

                var nextDelivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                receiver.OnClipboard += evt => { if (evt.Content == "offline C") nextDelivered.TrySetResult(true); };
                await h.Service.PollLocalClipboard();
                await nextDelivered.Task;

                AssertEx.SequenceEqual(new[] { "B", "offline C" }, EventContents(deliveries));
                AssertEx.Equal(2, (await realHub.FetchHistoryAsync()).Count);
            }
            finally
            {
                h.Service.Stop();
                wrapper.Stop();
                receiver.Stop();
            }
        });

        foreach (bool image in new[] { false, true })
        {
            bool capImg = image;
            r.AddPortedAsync(suite, $"real Hub stores two distinct B copies across a stale source query: image={BoolJs(capImg)}", async () =>
            {
                var server = new InMemoryHubServer();
                using var h = new ComboHarness();
                await h.Store.UpdateAsync(new SettingsPatch { HubUrl = "http://127.0.0.1:8787" });

                var realHub = new HubClient(
                    () => h.Store.Get(),
                    new HubClientOptions { TransportFactory = server, RestClient = server });
                var wrapper = new InterceptingHubWrapper(realHub);
                h.ActiveHub = wrapper;
                h.Service.Hub = wrapper;
                h.Service.PollMs = 60_000;
                h.Service.OnSourceObserved = _ => { };
                h.Service.SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(null);

                var receiver = new HubClient(
                    () => h.Store.Get() with { DeviceId = "receiver", DeviceName = "Receiver" },
                    new HubClientOptions { TransportFactory = server, RestClient = server });
                var deliveries = new List<ClipboardEvent>();
                receiver.OnClipboard += evt => deliveries.Add(evt);

                static Task WaitConnectedAsync(HubClient client)
                {
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Action<ClientStatus>? listener = null;
                    listener = st =>
                    {
                        if (st.State == "connected")
                        {
                            client.OnStatus -= listener;
                            tcs.TrySetResult(true);
                        }
                    };
                    client.OnStatus += listener;
                    return tcs.Task;
                }

                try
                {
                    var ready = Task.WhenAll(WaitConnectedAsync(realHub), WaitConnectedAsync(receiver));
                    h.Service.Start();
                    wrapper.Start();
                    receiver.Start();
                    await ready;

                    bool hold = true;
                    ClipboardEvent? ownEvent = null;
                    var ownCaptured = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    wrapper.ShouldForwardAck = _ => !hold;
                    wrapper.ShouldForwardClipboard = evt =>
                    {
                        if (hold && evt.SourceDeviceId == "local")
                        {
                            ownEvent = evt;
                            ownCaptured.TrySetResult(true);
                            return false;
                        }
                        return true;
                    };

                    var b = capImg ? ClipboardSnapshot.FromPng(ValidOneByOnePng) : ClipboardSnapshot.FromText("B");
                    h.Value = b;
                    var firstDelivery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    receiver.OnClipboard += _ => firstDelivery.TrySetResult(true);
                    await h.Service.PollLocalClipboard();
                    await Task.WhenAll(firstDelivery.Task, ownCaptured.Task);

                    TaskCompletionSource<ClipboardSourceInfo?>? resolveSource = null;
                    h.NowMs += 101;
                    h.Service.SourceProvider = _ =>
                    {
                        resolveSource = new TaskCompletionSource<ClipboardSourceInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
                        return resolveSource.Task;
                    };
                    var query = h.Service.PollLocalClipboard();
                    AssertEx.NotNull(resolveSource);

                    h.Value = ClipboardSnapshot.FromText("C");
                    wrapper.EmitHeldClipboard(ownEvent!);
                    h.Value = b;
                    hold = false;
                    h.Service.SourceProvider = _ => Task.FromResult<ClipboardSourceInfo?>(null);
                    resolveSource!.TrySetResult(null);
                    await query;

                    var secondDelivery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var acked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    receiver.OnClipboard += _ => { if (deliveries.Count >= 2) secondDelivery.TrySetResult(true); };
                    wrapper.OnAck += _ => acked.TrySetResult(true);
                    await h.Service.PollLocalClipboard();
                    await Task.WhenAll(secondDelivery.Task, acked.Task);

                    var history = await realHub.FetchHistoryAsync();
                    AssertEx.Equal(2, history.Count);
                    AssertEx.Equal(2, deliveries.Count);
                    AssertEx.Equal(b.Hash, history[0].Sha256);
                    AssertEx.Equal(b.Hash, history[1].Sha256);
                    AssertEx.NotEqual(history[0].ClientEventId, history[1].ClientEventId);
                }
                finally
                {
                    h.Service.Stop();
                    wrapper.Stop();
                    receiver.Stop();
                }
            });
        }

        r.AddPortedAsync(suite, "settings result explicitly distinguishes failed validation, persistence failure and accepted save", async () =>
        {
            using var h = new ComboHarness();
            AssertEx.Equal(false, (await h.UpdateAsync(new SettingsPatch { HubUrl = "http://[" })).SettingsSaved);

            h.Store.SaveOverride = _ => Task.FromException(new IOException("disk full"));
            AssertEx.Equal(false, (await h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" })).SettingsSaved);
            AssertEx.Equal("http://old.example", h.Store.Get().HubUrl);

            h.Store.SaveOverride = _ => Task.CompletedTask;
            AssertEx.Equal(true, (await h.UpdateAsync(new SettingsPatch { HubUrl = "http://new.example" })).SettingsSaved);
            AssertEx.Equal("http://new.example", h.Store.Get().HubUrl);
        });
    }

    private static Action PopFirst(List<Action> list)
    {
        var first = list[0];
        list.RemoveAt(0);
        return first;
    }

    private static List<string> ContentsOf(IReadOnlyList<SentClipboardRecord> list)
    {
        var res = new List<string>(list.Count);
        for (int i = 0; i < list.Count; i++) res.Add(list[i].Snapshot.Content);
        return res;
    }

    private static List<string> EventContents(IReadOnlyList<ClipboardEvent> list)
    {
        var res = new List<string>(list.Count);
        for (int i = 0; i < list.Count; i++) res.Add(list[i].Content ?? string.Empty);
        return res;
    }
}
