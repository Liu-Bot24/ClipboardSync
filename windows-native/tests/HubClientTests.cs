using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public static class HubClientTests
{
    public static void Register(TestRegistry r)
    {
        // =====================================================================
        // Ported from tests/client-hub-client.test.js (8 / 8)
        // =====================================================================
        r.AddPorted("client-hub-client.test.js", "HubClient sendClipboard returns false instead of throwing when websocket send fails", () =>
        {
            var hub = new HubClient(() => new ClientSettings
            {
                HubUrl = "http://127.0.0.1:8787",
                Token = "token",
                DeviceId = "macbook",
                DeviceName = "MacBook"
            });

            var statuses = new List<ClientStatus>();
            var socket = new FakeHubSocket
            {
                Callbacks = new HubTransportCallbacks(),
                OnSendHook = _ => throw new InvalidOperationException("socket is gone")
            };
            hub.AttachSocketForTest(socket);
            hub.OnStatus += s => statuses.Add(s);

            bool result = hub.SendClipboard(ClipboardSnapshot.FromText("hello"));

            AssertEx.Equal(false, result);
            AssertEx.SequenceEqual(
                new[] { new ClientStatus("connection-error", "socket is gone") },
                statuses);
        });

        r.AddPorted("client-hub-client.test.js", "HubClient reports a duplicate device id and retries only after the slow duplicate delay", () =>
        {
            var transport = new FakeTransportFactory();
            var scheduler = new ManualTimerScheduler();
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "token",
                    DeviceId = "macbook",
                    DeviceName = "MacBook"
                },
                new HubClientOptions
                {
                    TransportFactory = transport,
                    Scheduler = scheduler,
                    ReconnectMs = 1,
                    DuplicateRetryMs = 100,
                    Random = () => 0.5 // jitter factor = 0.8 + 0.5 * 0.4 = 1.0
                });

            var statuses = new List<ClientStatus>();
            hub.OnStatus += s => statuses.Add(s);

            hub.Start();
            transport.Instances[0].ServerClose(4000, "device replaced");
            scheduler.AdvanceBy(10);

            AssertEx.SequenceEqual(
                new[] { new ClientStatus("duplicate-device", "device replaced") },
                statuses);
            AssertEx.Equal(1, transport.Instances.Count);

            scheduler.AdvanceBy(150);
            AssertEx.Equal(2, transport.Instances.Count);
            hub.Stop();
        });

        r.AddPorted("client-hub-client.test.js", "HubClient connects in LAN mode without a token", () =>
        {
            var transport = new FakeTransportFactory();
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "",
                    DeviceId = "macbook",
                    DeviceName = "MacBook"
                },
                new HubClientOptions { TransportFactory = transport });

            var statuses = new List<ClientStatus>();
            hub.OnStatus += s => statuses.Add(s);

            hub.Start();

            AssertEx.Equal(0, statuses.Count);
            AssertEx.Equal(1, transport.Instances.Count);
            AssertEx.Null(transport.Instances[0].BearerToken);
            AssertEx.Equal(10_000, transport.Instances[0].HandshakeTimeoutMs);
            hub.Stop();
        });

        r.AddPorted("client-hub-client.test.js", "HubClient sends receiver policy to the Hub", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "",
                    DeviceId = "macbook",
                    DeviceName = "MacBook",
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["main-pc"] = new(Send: true, Receive: false)
                    },
                    DeviceRulesByIp = new Dictionary<string, DeviceRule>
                    {
                        ["192.0.2.30"] = new(Send: true, Receive: false)
                    }
                },
                new HubClientOptions { Scheduler = scheduler });

            var socket = new FakeHubSocket { Callbacks = new HubTransportCallbacks() };
            hub.AttachSocketForTest(socket);

            AssertEx.Equal(true, hub.SendReceiverPolicy());
            AssertEx.Equal(1, socket.SentMessages.Count);
            var msg = socket.SentMessages[0];
            AssertEx.Equal("client.receiver-policy", msg.GetStringOrNull("type"));
            AssertEx.Equal(1, msg.GetIntOrNull("policyRevision"));

            var pol = msg.GetObjectOrNull("policy")!;
            AssertEx.Equal(0, pol.GetArrayOrNull("allowedSourceDeviceIds")!.Count);
            AssertEx.Equal("main-pc", pol.GetArrayOrNull("blockedSourceDeviceIds")![0].AsString());
            AssertEx.Equal("192.0.2.30", pol.GetArrayOrNull("blockedSourceIps")![0].AsString());
            hub.Stop();
        });

        r.AddPortedAsync("client-hub-client.test.js", "HubClient waits for receiver policy acknowledgement before reporting connected", async () =>
        {
            var transport = new FakeTransportFactory();
            var rest = new FakeRestClient
            {
                Handler = (url, _, _, _) =>
                {
                    var obj = new JsonObject();
                    if (url.AbsolutePath.Contains("/v1/devices"))
                    {
                        obj.Set("devices", JsonValue.FromArray(new List<JsonValue>()));
                    }
                    else
                    {
                        obj.Set("historyDisplayLimit", JsonValue.FromNumber(30));
                        obj.Set("maxHistoryEntries", JsonValue.FromNumber(100));
                    }
                    return Task.FromResult(obj);
                }
            };
            var scheduler = new ManualTimerScheduler();
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "",
                    DeviceId = "macbook",
                    DeviceName = "MacBook",
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["main-pc"] = new(Send: true, Receive: false)
                    }
                },
                new HubClientOptions
                {
                    TransportFactory = transport,
                    RestClient = rest,
                    Scheduler = scheduler
                });

            var statuses = new List<ClientStatus>();
            var policyEvents = new List<string>();
            hub.OnStatus += s => statuses.Add(s);
            hub.OnReceiverPolicyUpdated += () => policyEvents.Add("updated");

            hub.Start();
            transport.Instances[0].ServerOpen();
            await Task.Yield();

            AssertEx.Equal(1, transport.Instances[0].SentMessages.Count);
            AssertEx.Equal("client.receiver-policy", transport.Instances[0].SentMessages[0].GetStringOrNull("type"));
            AssertEx.Equal(1, transport.Instances[0].SentMessages[0].GetIntOrNull("policyRevision"));
            AssertEx.Equal(0, statuses.Count);
            AssertEx.Equal(0, rest.Calls.Count);

            var ackMsg = new JsonObject();
            ackMsg.Set("type", JsonValue.FromString("hub.receiver-policy-updated"));
            transport.Instances[0].ServerMessage(ackMsg);
            await Task.Delay(10);

            AssertEx.SequenceEqual(new[] { "updated" }, policyEvents);
            AssertEx.SequenceEqual(new[] { new ClientStatus("connected") }, statuses);
            AssertEx.Equal(2, rest.Calls.Count);
            AssertEx.Equal("http://127.0.0.1:8787/v1/devices", rest.Calls[0].Url.ToString());
            AssertEx.Equal("http://127.0.0.1:8787/v1/config", rest.Calls[1].Url.ToString());
            hub.Stop();
        });

        r.AddPortedAsync("client-hub-client.test.js", "HubClient fetches Hub config with auth and emits it", async () =>
        {
            var emitted = new List<HubConfig>();
            var rest = new FakeRestClient
            {
                Handler = (_, _, _, _) =>
                {
                    var obj = new JsonObject();
                    obj.Set("type", JsonValue.FromString("hub.config"));
                    obj.Set("historyDisplayLimit", JsonValue.FromNumber(30));
                    obj.Set("maxHistoryEntries", JsonValue.FromNumber(100));
                    return Task.FromResult(obj);
                }
            };
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "secret-token",
                    DeviceId = "macbook",
                    DeviceName = "MacBook"
                },
                new HubClientOptions { RestClient = rest, Scheduler = new ManualTimerScheduler() });

            hub.OnConfig += cfg => emitted.Add(cfg);

            var config = await hub.RefreshConfigAsync();

            AssertEx.Equal(30, config.HistoryDisplayLimit);
            AssertEx.Equal(100, config.MaxHistoryEntries);
            AssertEx.SequenceEqual(new[] { config }, emitted);
            AssertEx.Equal(1, rest.Calls.Count);
            AssertEx.Equal("http://127.0.0.1:8787/v1/config", rest.Calls[0].Url.ToString());
            AssertEx.Equal("GET", rest.Calls[0].Method);
            AssertEx.Equal("secret-token", rest.Calls[0].BearerToken);
        });

        r.AddPorted("client-hub-client.test.js", "HubClient emits history-cleared notifications from the Hub", () =>
        {
            var transport = new FakeTransportFactory();
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "",
                    DeviceId = "macbook",
                    DeviceName = "MacBook"
                },
                new HubClientOptions { TransportFactory = transport, Scheduler = new ManualTimerScheduler() });

            var events = new List<string>();
            hub.OnHistoryCleared += () => events.Add("cleared");

            hub.Start();
            transport.Instances[0].ServerMessage("{\"type\":\"hub.history-cleared\"}");

            AssertEx.SequenceEqual(new[] { "cleared" }, events);
            hub.Stop();
        });

        r.AddPortedAsync("client-hub-client.test.js", "HubClient clears Hub history with the current auth settings", async () =>
        {
            var rest = new FakeRestClient
            {
                Handler = (_, _, _, _) =>
                {
                    var obj = new JsonObject();
                    obj.Set("cleared", JsonValue.FromNumber(12));
                    return Task.FromResult(obj);
                }
            };
            var hub = new HubClient(
                () => new ClientSettings
                {
                    HubUrl = "http://127.0.0.1:8787",
                    Token = "secret-token",
                    DeviceId = "macbook",
                    DeviceName = "MacBook"
                },
                new HubClientOptions { RestClient = rest, Scheduler = new ManualTimerScheduler() });

            int cleared = await hub.ClearHistoryAsync();

            AssertEx.Equal(12, cleared);
            AssertEx.Equal(1, rest.Calls.Count);
            AssertEx.Equal("http://127.0.0.1:8787/v1/history", rest.Calls[0].Url.ToString());
            AssertEx.Equal("DELETE", rest.Calls[0].Method);
            AssertEx.Equal("secret-token", rest.Calls[0].BearerToken);
        });

        // =====================================================================
        // Ported from tests/audit-round2.test.js (HubClient & S7/T2 suites)
        // =====================================================================
        foreach (bool initiallyAllowed in new[] { false, true })
        {
            bool capturedInitial = initiallyAllowed;
            r.AddPortedAsync(
                "audit-round2.test.js",
                $"T2: real control limit recovers latest policy, initially allowed={(capturedInitial ? "true" : "false")}",
                async () =>
                {
                    long clockMs = 1_000;
                    var server = new InMemoryHubServer { Now = () => System.Threading.Interlocked.Read(ref clockMs) };
                    var settings = new ClientSettings
                    {
                        HubUrl = "http://127.0.0.1:8787",
                        DeviceId = "receiver",
                        DeviceRules = new Dictionary<string, DeviceRule>
                        {
                            ["sender"] = new(Send: true, Receive: capturedInitial)
                        }
                    };
                    var hub = new HubClient(
                        () => settings,
                        new HubClientOptions
                        {
                            TransportFactory = server,
                            RestClient = server,
                            PolicyAckMs = 25
                        });

                    var senderOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var senderCommitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var senderSocket = server.Connect(
                        new Uri("ws://127.0.0.1:8787/v1/ws?deviceId=sender"),
                        bearerToken: null,
                        handshakeTimeoutMs: 5_000,
                        new HubTransportCallbacks
                        {
                            OnOpen = () => senderOpen.TrySetResult(true),
                            OnMessage = raw =>
                            {
                                var msg = JsonLite.ParseObject(raw);
                                if (msg.GetStringOrNull("type") == "clipboard.update")
                                {
                                    senderCommitted.TrySetResult(true);
                                }
                            }
                        });

                    var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    TaskCompletionSource<bool>? rateLimitedTcs = null;
                    hub.OnStatus += st =>
                    {
                        if (st.State == "connected") connectedTcs.TrySetResult(true);
                        if (st.State == "hub-error" && st.Message != null && st.Message.Contains("rate limit"))
                        {
                            rateLimitedTcs?.TrySetResult(true);
                        }
                    };

                    try
                    {
                        await senderOpen.Task;
                        hub.Start();
                        await connectedTcs.Task;
                        var socket = hub.CurrentSocket!;

                        // Exhaust the 8-per-second control plane rate limit on this peer.
                        rateLimitedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        for (int i = 0; i < 8; i++)
                        {
                            string rawPolicy = HubProtocol.SerializeReceiverPolicy(ReceiverPolicy.FromSettings(settings), 5000 + i);
                            socket.Send(rawPolicy);
                        }
                        await rateLimitedTcs.Task;

                        settings = settings with
                        {
                            DeviceRules = new Dictionary<string, DeviceRule>
                            {
                                ["sender"] = new(Send: true, Receive: !capturedInitial)
                            }
                        };

                        rateLimitedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var confirmedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        hub.OnReceiverPolicyUpdated += () => confirmedTcs.TrySetResult(true);

                        // First attempt is rejected due to active rate-limit window; advance server clock so retry succeeds.
                        hub.SendReceiverPolicy();
                        await rateLimitedTcs.Task;
                        System.Threading.Interlocked.Add(ref clockMs, 1_050);
                        await confirmedTcs.Task;

                        AssertEx.True(ReferenceEquals(socket, hub.CurrentSocket), "recovery should not require reconnecting");

                        var live = new List<ClipboardEvent>();
                        hub.OnClipboard += evt => live.Add(evt);

                        senderSocket.Send(HubProtocol.SerializeClipboardUpdate(ClipboardSnapshot.FromText("after policy recovery")));
                        await senderCommitted.Task;

                        var history = await hub.FetchHistoryAsync();
                        AssertEx.Equal(capturedInitial ? 0 : 1, history.Count);
                        AssertEx.Equal(capturedInitial ? 0 : 1, live.Count);
                    }
                    finally
                    {
                        senderSocket.Terminate();
                        hub.Stop();
                    }
                });
        }

        r.AddPorted("audit-round2.test.js", "S7: a rejected initial policy retries on the same connection and completes readiness", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory
            {
                OnSocketCreated = sock =>
                {
                    sock.OnSendHook = raw =>
                    {
                        var parsed = JsonLite.ParseObject(raw);
                        sock.SentMessages.Add(parsed);
                        if (sock.SentMessages.Count == 1)
                        {
                            sock.ServerMessage("{\"type\":\"error\",\"message\":\"queue full\"}");
                        }
                        else
                        {
                            int rev = parsed.GetIntOrNull("policyRevision")!.Value;
                            sock.ServerMessage($"{{\"type\":\"hub.receiver-policy-updated\",\"policyRevision\":{rev}}}");
                        }
                    };
                }
            };
            var rest = new FakeRestClient();
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local", DeviceName = "Local" },
                new HubClientOptions
                {
                    TransportFactory = transport,
                    RestClient = rest,
                    Scheduler = scheduler,
                    PolicyAckMs = 5
                });

            try
            {
                hub.Start();
                var socket = transport.Instances[0];
                socket.ServerMessage("{\"type\":\"hub.config\",\"receiverPolicyRevision\":true}");
                socket.ServerOpen();
                scheduler.AdvanceBy(40);

                AssertEx.Equal(true, hub.ReceiverPolicyReady);
                AssertEx.True(ReferenceEquals(socket, hub.CurrentSocket));
                AssertEx.Equal(2, socket.SentMessages.Count);
            }
            finally
            {
                hub.Stop();
            }
        });

        r.AddPortedAsync("audit-round2.test.js", "S7: exhausted business capacity does not block control-plane initialization", async () =>
        {
            var server = new InMemoryHubServer { MaxQueuedEntries = 0 };
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "joining", DeviceName = "Joining" },
                new HubClientOptions
                {
                    TransportFactory = server,
                    RestClient = server,
                    PolicyAckMs = 10
                });

            try
            {
                hub.Start();
                for (int i = 0; i < 40 && !hub.ReceiverPolicyReady; i++)
                {
                    await Task.Delay(5);
                }
                AssertEx.Equal(true, hub.ReceiverPolicyReady);
            }
            finally
            {
                hub.Stop();
            }
        });

        r.AddPortedAsync("audit-round2.test.js", "S7: a real blocked store queue leaves receive-policy initialization and filtering available", async () =>
        {
            var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new InMemoryHubServer
            {
                MaxQueuedEntries = 1,
                BeforeAppendHook = async _ =>
                {
                    entered.TrySetResult(true);
                    await blocked.Task;
                }
            };

            var senderOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var storedTcs = new TaskCompletionSource<ClipboardEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = server.Connect(
                new Uri("ws://127.0.0.1:8787/v1/ws?deviceId=sender"),
                bearerToken: null,
                handshakeTimeoutMs: 5_000,
                new HubTransportCallbacks
                {
                    OnOpen = () => senderOpen.TrySetResult(true),
                    OnMessage = raw =>
                    {
                        var obj = JsonLite.ParseObject(raw);
                        if (obj.GetStringOrNull("type") == "clipboard.update")
                        {
                            var parsed = ClipboardEvent.FromJson(obj);
                            if (parsed != null) storedTcs.TrySetResult(parsed);
                        }
                    }
                });

            HubClient? hub = null;
            try
            {
                await senderOpen.Task;
                sender.Send(HubProtocol.SerializeClipboardUpdate(ClipboardSnapshot.FromText("blocked disk write")));
                await entered.Task;

                hub = new HubClient(
                    () => new ClientSettings
                    {
                        HubUrl = "http://127.0.0.1:8787",
                        DeviceId = "joining",
                        DeviceName = "Joining",
                        DeviceRules = new Dictionary<string, DeviceRule>
                        {
                            ["sender"] = new(Send: true, Receive: false)
                        }
                    },
                    new HubClientOptions
                    {
                        TransportFactory = server,
                        RestClient = server,
                        PolicyAckMs = 15
                    });

                hub.Start();
                for (int i = 0; i < 50 && !hub.ReceiverPolicyReady; i++)
                {
                    await Task.Delay(5);
                }
                AssertEx.Equal(true, hub.ReceiverPolicyReady);

                blocked.TrySetResult(true);
                var stored = await storedTcs.Task;
                AssertEx.Equal("blocked disk write", stored.Content);

                var visible = await hub.FetchHistoryAsync();
                AssertEx.Equal(0, visible.Count);
            }
            finally
            {
                blocked.TrySetResult(true);
                sender.Terminate();
                hub?.Stop();
            }
        });

        r.AddPorted("audit-round2.test.js", "S7: missing policy acknowledgements have a bounded attempt count", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory();
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local" },
                new HubClientOptions
                {
                    TransportFactory = transport,
                    Scheduler = scheduler,
                    PolicyAckMs = 5,
                    PolicyMaxAttempts = 3
                });

            hub.Start();
            var socket = transport.Instances[0];
            socket.ServerOpen();
            socket.ServerMessage("{\"type\":\"hub.config\",\"receiverPolicyRevision\":true}");

            scheduler.AdvanceBy(5);
            scheduler.AdvanceBy(10);
            AssertEx.Equal(3, socket.SendCount);
            AssertEx.Equal(0, socket.TerminatedCount);

            scheduler.AdvanceBy(20);
            AssertEx.Equal(3, socket.SendCount);
            AssertEx.Equal(1, socket.TerminatedCount);
            hub.Stop();
        });

        r.AddPorted("audit-round2.test.js", "S7 follow-up: a rejected policy update after readiness retries and receives acknowledgement", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory
            {
                OnSocketCreated = sock =>
                {
                    sock.OnSendHook = raw =>
                    {
                        var msg = JsonLite.ParseObject(raw);
                        sock.SentMessages.Add(msg);
                        if (sock.SentMessages.Count == 2)
                        {
                            sock.ServerMessage("{\"type\":\"error\",\"code\":\"control-rate-limited\",\"message\":\"retry later\"}");
                        }
                        else
                        {
                            int rev = msg.GetIntOrNull("policyRevision")!.Value;
                            sock.ServerMessage($"{{\"type\":\"hub.receiver-policy-updated\",\"policyRevision\":{rev}}}");
                        }
                    };
                }
            };

            var settings = new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local" };
            var hub = new HubClient(
                () => settings,
                new HubClientOptions
                {
                    TransportFactory = transport,
                    RestClient = new FakeRestClient(),
                    Scheduler = scheduler,
                    PolicyAckMs = 5
                });

            int acknowledged = 0;
            hub.OnReceiverPolicyUpdated += () => acknowledged++;

            try
            {
                hub.Start();
                var socket = transport.Instances[0];
                socket.ServerOpen();
                AssertEx.Equal(true, hub.ReceiverPolicyReady);

                settings = settings with
                {
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["peer"] = new(Send: true, Receive: false)
                    }
                };
                hub.SendReceiverPolicy();
                scheduler.AdvanceBy(5);

                AssertEx.Equal(3, socket.SentMessages.Count);
                AssertEx.Equal(2, acknowledged);
                var pol = socket.SentMessages[2].GetObjectOrNull("policy")!;
                AssertEx.Equal("peer", pol.GetArrayOrNull("blockedSourceDeviceIds")![0].AsString());
            }
            finally
            {
                hub.Stop();
            }
        });

        r.AddPorted("audit-round2.test.js", "S7 follow-up: policy updates coalesce and stale revision acknowledgements cannot finish the latest update", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory();
            var settings = new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local" };
            var hub = new HubClient(
                () => settings,
                new HubClientOptions
                {
                    TransportFactory = transport,
                    RestClient = new FakeRestClient(),
                    Scheduler = scheduler
                });

            int acknowledged = 0;
            hub.OnReceiverPolicyUpdated += () => acknowledged++;

            static void Ack(FakeHubSocket sock, int revision) =>
                sock.ServerMessage($"{{\"type\":\"hub.receiver-policy-updated\",\"policyRevision\":{revision}}}");

            try
            {
                hub.Start();
                var socket = transport.Instances[0];
                socket.ServerOpen();
                Ack(socket, socket.SentMessages[0].GetIntOrNull("policyRevision")!.Value);

                settings = settings with { DeviceRules = new Dictionary<string, DeviceRule> { ["A"] = new(Receive: false) } };
                hub.SendReceiverPolicy();
                settings = settings with { DeviceRules = new Dictionary<string, DeviceRule> { ["B"] = new(Receive: false) } };
                hub.SendReceiverPolicy();
                AssertEx.Equal(2, socket.SentMessages.Count);

                int oldRevision = socket.SentMessages[1].GetIntOrNull("policyRevision")!.Value;
                Ack(socket, oldRevision);
                AssertEx.Equal(3, socket.SentMessages.Count);
                AssertEx.Equal(1, acknowledged);

                Ack(socket, oldRevision);
                AssertEx.Equal(1, acknowledged);

                Ack(socket, socket.SentMessages[2].GetIntOrNull("policyRevision")!.Value);
                AssertEx.Equal(2, acknowledged);
                var blocked = socket.SentMessages[2].GetObjectOrNull("policy")!.GetArrayOrNull("blockedSourceDeviceIds")!;
                AssertEx.Equal(1, blocked.Count);
                AssertEx.Equal("B", blocked[0].AsString());

                hub.SendReceiverPolicy();
                AssertEx.Equal(3, socket.SentMessages.Count);
            }
            finally
            {
                hub.Stop();
            }
        });

        r.AddPorted("audit-round2.test.js", "S7 compatibility: an old Hub accepts unversioned ACKs but a timeout retires the ambiguous stream", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory
            {
                OnSocketCreated = sock =>
                {
                    sock.OnTerminateHook = () => sock.ServerClose(1006, "");
                }
            };
            var settings = new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local" };
            var hub = new HubClient(
                () => settings,
                new HubClientOptions
                {
                    TransportFactory = transport,
                    RestClient = new FakeRestClient(),
                    Scheduler = scheduler,
                    PolicyAckMs = 5
                });

            try
            {
                hub.Start();
                var socket = transport.Instances[0];
                socket.ServerMessage("{\"type\":\"hub.config\"}");
                socket.ServerOpen();
                socket.ServerMessage("{\"type\":\"hub.receiver-policy-updated\"}");
                AssertEx.Equal(true, hub.ReceiverPolicyReady);

                settings = settings with { DeviceRules = new Dictionary<string, DeviceRule> { ["peer"] = new(Receive: false) } };
                hub.SendReceiverPolicy();
                scheduler.AdvanceBy(5);

                AssertEx.Equal(2, socket.SentMessages.Count);
                AssertEx.Equal(1, socket.TerminatedCount);
                AssertEx.Null(hub.CurrentSocket);
            }
            finally
            {
                hub.Stop();
            }
        });

        // =====================================================================
        // Ported from tests/audit-state-and-transport.test.js (HubClient cases)
        // =====================================================================
        r.AddPorted("audit-state-and-transport.test.js", "audit: reconnect preserves an error boundary and ignores old socket business events", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory
            {
                OnSocketCreated = sock =>
                {
                    sock.OnCloseHook = () => sock.ServerError("closed while connecting");
                }
            };
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local", DeviceName = "Local" },
                new HubClientOptions { TransportFactory = transport, Scheduler = scheduler });

            var clipboard = new List<ClipboardEvent>();
            var states = new List<ClientStatus>();
            hub.OnClipboard += e => clipboard.Add(e);
            hub.OnStatus += s => states.Add(s);

            hub.Start();
            var old = transport.Instances[0];
            hub.ReconnectNow();
            var current = hub.CurrentSocket;

            old.ServerMessage("{\"type\":\"clipboard.update\",\"id\":\"obsolete\"}");
            old.ServerClose(1006, "");

            AssertEx.True(ReferenceEquals(current, hub.CurrentSocket));
            AssertEx.Equal(0, clipboard.Count);
            AssertEx.Equal(0, states.Count);
            hub.Stop();
        });

        r.AddPorted("audit-state-and-transport.test.js", "audit: ACK and old unpersisted echoes cannot enter clipboard history", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory();
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local", DeviceName = "Local" },
                new HubClientOptions { TransportFactory = transport, Scheduler = scheduler });

            var history = new List<ClipboardEvent>();
            var acks = new List<ClipboardAck>();
            hub.OnClipboard += e => history.Add(e);
            hub.OnAck += a => acks.Add(a);
            hub.Start();

            var sock = transport.Instances[0];
            sock.ServerMessage("{\"type\":\"clipboard.ack\",\"clientEventId\":\"one\"}");
            sock.ServerMessage("{\"type\":\"clipboard.update\",\"sourceDeviceId\":\"local\"}");
            sock.ServerMessage("{\"type\":\"clipboard.update\",\"sourceDeviceId\":\"foreign-unpersisted\"}");
            sock.ServerMessage("{\"type\":\"clipboard.update\",\"id\":\"stored\"}");

            AssertEx.Equal(2, acks.Count);
            AssertEx.Equal(1, history.Count);
            AssertEx.Equal("stored", history[0].Id);
            hub.Stop();
        });

        r.AddPortedAsync("audit-state-and-transport.test.js", "audit: a REST response from a retired Hub cannot publish configuration", async () =>
        {
            var slow = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            var configurations = new List<HubConfig>();
            var rest = new FakeRestClient
            {
                Handler = (_, _, _, _) => slow.Task
            };
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "local", DeviceName = "Local" },
                new HubClientOptions { RestClient = rest, Scheduler = new ManualTimerScheduler() });

            hub.OnConfig += cfg => configurations.Add(cfg);
            var request = hub.RefreshConfigAsync();
            hub.Stop();

            var reply = new JsonObject();
            reply.Set("historyDisplayLimit", JsonValue.FromNumber(999));
            slow.TrySetResult(reply);

            await AssertEx.ThrowsAsync<OperationCanceledException>(() => request);
            AssertEx.Equal(0, configurations.Count);
        });

        // =====================================================================
        // Native C# HubClient tests (heartbeat & 64 MiB outbound backpressure)
        // =====================================================================
        r.AddNative("HubClient", "HubClient heartbeat terminates socket when Pong is not received before next tick", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var transport = new FakeTransportFactory();
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "pc-1" },
                new HubClientOptions
                {
                    TransportFactory = transport,
                    Scheduler = scheduler,
                    HeartbeatMs = 30_000,
                    PolicyAckMs = 60_000
                });

            hub.Start();
            var sock = transport.Instances[0];
            sock.ServerOpen();
            sock.ServerMessage("{\"type\":\"hub.receiver-policy-updated\"}");

            // Tick 1: sends Ping; ServerPong keeps connection alive on Tick 2.
            scheduler.AdvanceBy(30_000);
            AssertEx.Equal(1, sock.PingCount);
            AssertEx.Equal(0, sock.TerminatedCount);
            sock.ServerPong();

            scheduler.AdvanceBy(30_000);
            AssertEx.Equal(2, sock.PingCount);
            AssertEx.Equal(0, sock.TerminatedCount);

            // No Pong before Tick 3 -> terminates hung connection.
            scheduler.AdvanceBy(30_000);
            AssertEx.Equal(1, sock.TerminatedCount);
            hub.Stop();
        });

        r.AddNative("HubClient", "HubClient enforces 64 MiB MaxBufferedBytes outbound backpressure without throwing", () =>
        {
            var hub = new HubClient(
                () => new ClientSettings { HubUrl = "http://127.0.0.1:8787", DeviceId = "pc-1" },
                new HubClientOptions { MaxBufferedBytes = 100 });

            var sock = new FakeHubSocket
            {
                Callbacks = new HubTransportCallbacks(),
                BufferedBytes = 100
            };
            hub.AttachSocketForTest(sock);

            AssertEx.False(hub.SendClipboard(ClipboardSnapshot.FromText("blocked")));
            AssertEx.Equal(0, sock.SendCount);

            sock.BufferedBytes = 0;
            AssertEx.True(hub.SendClipboard(ClipboardSnapshot.FromText("ok")));
            AssertEx.Equal(1, sock.SendCount);
        });
    }
}
