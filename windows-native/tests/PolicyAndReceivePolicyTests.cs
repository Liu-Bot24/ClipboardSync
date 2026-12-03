using System;
using System.Collections.Generic;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public static class PolicyAndReceivePolicyTests
{
    private static readonly Device[] SampleDevices =
    {
        new("macbook", Ip: "192.0.2.10"),
        new("main-pc", Ip: "192.0.2.20"),
        new("mac-mini", Ip: "192.0.2.30")
    };

    public static void Register(TestRegistry r)
    {
        // =====================================================================
        // Ported from tests/receive-policy.test.js (5 / 5)
        // =====================================================================
        r.AddPorted("receive-policy.test.js", "registered receiver filters use a snapshot and match normalized array rules", () =>
        {
            foreach (int size in new[] { 0, 1, 31, 511, 512, 513 })
            {
                var ids = new List<string>(size);
                for (int i = 0; i < size; i++) ids.Add("peer-" + i);

                var reversed = new List<string>(ids);
                reversed.Reverse();
                var blocked = new List<string>(ids) { "denied" };
                var blockedIps = new List<string> { "127.0.0.2", "127.0.0.2" };

                var model = new ReceiverPolicy(reversed, blocked, blockedIps);
                var accepts = ReceiverPolicy.CreateFilter(new ReceiverPolicy(reversed, blocked, blockedIps));

                reversed.Clear();
                blockedIps.Add("127.0.0.1");

                var checkIds = new List<string>(ids) { "self", "denied", "new" };
                foreach (var sourceDeviceId in checkIds)
                {
                    foreach (var sourceIp in new[] { "127.0.0.1", "127.0.0.2" })
                    {
                        bool inAllowed = Contains(model.AllowedSourceDeviceIds, sourceDeviceId);
                        bool inBlockedId = Contains(model.BlockedSourceDeviceIds, sourceDeviceId);
                        bool inBlockedIp = Contains(model.BlockedSourceIps, sourceIp);
                        bool expected = sourceDeviceId == "self" || inAllowed || !(inBlockedId || inBlockedIp);
                        bool actual = accepts(new ClipboardEvent(SourceDeviceId: sourceDeviceId, SourceIp: sourceIp), "self");
                        AssertEx.Equal(expected, actual);
                    }
                }
            }
        });

        r.AddPorted("receive-policy.test.js", "receiverPolicyFromSettings exports only receive-disabled sources", () =>
        {
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["main-pc"] = new(Send: true, Receive: false),
                    ["mac-mini"] = new(Send: false, Receive: true),
                    ["192.0.2.30"] = new(Send: true, Receive: false)
                },
                DeviceRulesByIp = new Dictionary<string, DeviceRule>
                {
                    ["192.0.2.40"] = new(Send: true, Receive: false)
                }
            };

            var policy = ReceiverPolicy.FromSettings(settings);
            AssertEx.SequenceEqual(new[] { "mac-mini" }, policy.AllowedSourceDeviceIds);
            AssertEx.SequenceEqual(new[] { "main-pc" }, policy.BlockedSourceDeviceIds);
            AssertEx.SequenceEqual(new[] { "192.0.2.30", "192.0.2.40" }, policy.BlockedSourceIps);
        });

        r.AddPorted("receive-policy.test.js", "receiverAllowsEvent blocks by source device id or source IP but keeps own sent history", () =>
        {
            var policy = new ReceiverPolicy(
                blockedSourceDeviceIds: new[] { "main-pc" },
                blockedSourceIps: new[] { "192.0.2.30" });

            AssertEx.Equal(false, ReceiverPolicy.ReceiverAllowsEvent(policy, new ClipboardEvent(SourceDeviceId: "main-pc", SourceIp: "192.0.2.20"), "macbook"));
            AssertEx.Equal(false, ReceiverPolicy.ReceiverAllowsEvent(policy, new ClipboardEvent(SourceDeviceId: "mac-mini", SourceIp: "192.0.2.30"), "macbook"));
            AssertEx.Equal(true, ReceiverPolicy.ReceiverAllowsEvent(policy, new ClipboardEvent(SourceDeviceId: "macbook", SourceIp: "192.0.2.30"), "macbook"));
            AssertEx.Equal(true, ReceiverPolicy.ReceiverAllowsEvent(policy, new ClipboardEvent(SourceDeviceId: "mac-mini", SourceIp: "192.0.2.40"), "macbook"));
        });

        r.AddPorted("receive-policy.test.js", "receiverAllowsEvent lets a device-specific allow override a blocked source IP", () =>
        {
            var policy = ReceiverPolicy.FromSettings(new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["main-pc-portable"] = new(Send: true, Receive: true)
                },
                DeviceRulesByIp = new Dictionary<string, DeviceRule>
                {
                    ["192.0.2.20"] = new(Send: true, Receive: false)
                }
            });

            AssertEx.SequenceEqual(new[] { "main-pc-portable" }, policy.AllowedSourceDeviceIds);
            AssertEx.SequenceEqual(Array.Empty<string>(), policy.BlockedSourceDeviceIds);
            AssertEx.SequenceEqual(new[] { "192.0.2.20" }, policy.BlockedSourceIps);
            AssertEx.Equal(true, ReceiverPolicy.ReceiverAllowsEvent(policy, new ClipboardEvent(SourceDeviceId: "main-pc-portable", SourceIp: "192.0.2.20"), "macbook"));
            AssertEx.Equal(false, ReceiverPolicy.ReceiverAllowsEvent(policy, new ClipboardEvent(SourceDeviceId: "main-pc-installed", SourceIp: "192.0.2.20"), "macbook"));
        });

        r.AddPorted("receive-policy.test.js", "normalizeReceiverPolicy drops invalid policy values", () =>
        {
            var policy = ReceiverPolicy.Normalize(
                allowedSourceDeviceIds: new[] { "allowed-device", "bad/allowed" },
                blockedSourceDeviceIds: new[] { "valid-device", "bad/device" },
                blockedSourceIps: new[] { "192.0.2.20", "bad-ip" });

            AssertEx.SequenceEqual(new[] { "allowed-device" }, policy.AllowedSourceDeviceIds);
            AssertEx.SequenceEqual(new[] { "valid-device" }, policy.BlockedSourceDeviceIds);
            AssertEx.SequenceEqual(new[] { "192.0.2.20" }, policy.BlockedSourceIps);
        });

        // =====================================================================
        // Ported from tests/client-policy.test.js (19 / 19)
        // =====================================================================
        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds broadcasts to the group when every visible device is send-enabled", () =>
        {
            AssertEx.Null(ClipboardPolicy.BuildTargetDeviceIds(SampleDevices, new ClientSettings(), "macbook"));
        });

        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds limits sends when a peer IP row is unchecked", () =>
        {
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["main-pc"] = new(Send: true, Receive: true),
                    ["mac-mini"] = new(Send: false, Receive: true)
                }
            };
            AssertEx.SequenceEqual(new[] { "main-pc" }, ClipboardPolicy.BuildTargetDeviceIds(SampleDevices, settings, "macbook"));
        });

        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds does not broadcast while send restrictions exist but devices are unknown", () =>
        {
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["mac-mini"] = new(Send: false, Receive: true)
                }
            };
            AssertEx.SequenceEqual(Array.Empty<string>(), ClipboardPolicy.BuildTargetDeviceIds(Array.Empty<Device>(), settings, "macbook"));
        });

        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds includes allowed devices remembered from rules even when they are offline", () =>
        {
            var online = new[] { new Device("macbook", Ip: "192.0.2.10") };
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["main-pc"] = new(Send: true, Receive: true),
                    ["mac-mini"] = new(Send: false, Receive: true)
                }
            };
            AssertEx.SequenceEqual(new[] { "main-pc" }, ClipboardPolicy.BuildTargetDeviceIds(online, settings, "macbook"));
        });

        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds never targets the local device through remembered rules", () =>
        {
            var online = new[]
            {
                new Device("macbook", Ip: "192.0.2.10"),
                new Device("mac-mini", Ip: "192.0.2.30")
            };
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["macbook"] = new(Send: true, Receive: true),
                    ["mac-mini"] = new(Send: false, Receive: true)
                }
            };
            AssertEx.SequenceEqual(Array.Empty<string>(), ClipboardPolicy.BuildTargetDeviceIds(online, settings, "macbook"));
        });

        r.AddPorted("client-policy.test.js", "isReceiveAllowed defaults to receiving and blocks unchecked source rows", () =>
        {
            AssertEx.Equal(true, ClipboardPolicy.IsReceiveAllowed(
                new ClipboardEvent(SourceDeviceId: "main-pc", SourceIp: "192.0.2.20"),
                new ClientSettings()));

            AssertEx.Equal(false, ClipboardPolicy.IsReceiveAllowed(
                new ClipboardEvent(SourceDeviceId: "main-pc", SourceIp: "192.0.2.20"),
                new ClientSettings
                {
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["main-pc"] = new(Send: true, Receive: false)
                    }
                }));
        });

        r.AddPorted("client-policy.test.js", "isReceiveAllowed rejects events targeted to a different device", () =>
        {
            var evt = new ClipboardEvent(
                SourceDeviceId: "main-pc",
                SourceIp: "192.0.2.20",
                TargetDeviceIds: new[] { "macbook" });

            AssertEx.Equal(false, ClipboardPolicy.IsReceiveAllowed(evt, new ClientSettings { DeviceId = "mac-mini" }));
            AssertEx.Equal(true, ClipboardPolicy.IsReceiveAllowed(evt, new ClientSettings { DeviceId = "macbook" }));
        });

        r.AddPorted("client-policy.test.js", "filterVisibleHistory returns newest receive-allowed events up to the menu limit", () =>
        {
            var events = new List<ClipboardEvent>(20);
            for (int index = 0; index < 20; index++)
            {
                events.Add(new ClipboardEvent(
                    Id: $"event-{index}",
                    SourceDeviceId: index % 2 == 0 ? "main-pc" : "mac-mini",
                    SourceIp: index % 2 == 0 ? "192.0.2.20" : "192.0.2.30",
                    Content: index.ToString()));
            }

            var visible = ClipboardPolicy.FilterVisibleHistory(
                events,
                new ClientSettings
                {
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["mac-mini"] = new(Send: true, Receive: false)
                    }
                },
                5);

            var ids = new List<string>();
            foreach (var e in visible) ids.Add(e.Id!);
            AssertEx.SequenceEqual(new[] { "event-18", "event-16", "event-14", "event-12", "event-10" }, ids);
        });

        r.AddPorted("client-policy.test.js", "filterVisibleHistory hides targeted events for other devices but keeps own sent events", () =>
        {
            var events = new[]
            {
                new ClipboardEvent(Id: "broadcast", SourceDeviceId: "main-pc", SourceIp: "192.0.2.20", Content: "all"),
                new ClipboardEvent(Id: "for-macbook", SourceDeviceId: "main-pc", SourceIp: "192.0.2.20", TargetDeviceIds: new[] { "macbook" }, Content: "macbook only"),
                new ClipboardEvent(Id: "own-sent", SourceDeviceId: "mac-mini", SourceIp: "192.0.2.30", TargetDeviceIds: new[] { "macbook" }, Content: "sent by mac mini")
            };

            var visible = ClipboardPolicy.FilterVisibleHistory(events, new ClientSettings { DeviceId = "mac-mini" }, 10);
            var ids = new List<string>();
            foreach (var e in visible) ids.Add(e.Id!);
            AssertEx.SequenceEqual(new[] { "own-sent", "broadcast" }, ids);
        });

        r.AddPorted("client-policy.test.js", "mergeDeviceRules carries IP rules to a reinstalled device id", () =>
        {
            var merged = ClipboardPolicy.MergeDeviceRules(
                new Dictionary<string, DeviceRule>(),
                new Dictionary<string, DeviceRule>
                {
                    ["192.0.2.20"] = new(Send: false, Receive: true)
                },
                new[] { new Device("main-pc-new-id", Ip: "192.0.2.20") });

            AssertEx.Equal(1, merged.Count);
            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), merged["main-pc-new-id"]);
        });

        r.AddPorted("client-policy.test.js", "updateDeviceRule persists by device id and IP without turning IPs into target ids", () =>
        {
            var patch = ClipboardPolicy.UpdateDeviceRule(
                new ClientSettings(),
                new[] { new Device("main-pc", Ip: "192.0.2.20") },
                "main-pc",
                RuleColumn.Send,
                false);

            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), patch.DeviceRules["main-pc"]);
            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), patch.DeviceRulesByIp["192.0.2.20"]);
            AssertEx.SequenceEqual(
                Array.Empty<string>(),
                ClipboardPolicy.BuildTargetDeviceIds(
                    new[] { new Device("macbook", Ip: "192.0.2.10") },
                    new ClientSettings { DeviceRulesByIp = patch.DeviceRulesByIp },
                    "macbook"));
        });

        r.AddPorted("client-policy.test.js", "updateDeviceRule applies IP row rules to every current device on that IP", () =>
        {
            var patch = ClipboardPolicy.UpdateDeviceRule(
                new ClientSettings(),
                new[]
                {
                    new Device("main-pc-installed", Ip: "192.0.2.20"),
                    new Device("main-pc-portable", Ip: "192.0.2.20"),
                    new Device("mac-mini", Ip: "192.0.2.30")
                },
                "192.0.2.20",
                RuleColumn.Receive,
                false);

            AssertEx.Equal(2, patch.DeviceRules.Count);
            AssertEx.Equal(new DeviceRule(Send: true, Receive: false), patch.DeviceRules["main-pc-installed"]);
            AssertEx.Equal(new DeviceRule(Send: true, Receive: false), patch.DeviceRules["main-pc-portable"]);
            AssertEx.Equal(new DeviceRule(Send: true, Receive: false), patch.DeviceRulesByIp["192.0.2.20"]);
        });

        r.AddPorted("client-policy.test.js", "updateDeviceRule preserves each device other checkbox state when editing an IP row", () =>
        {
            var patch = ClipboardPolicy.UpdateDeviceRule(
                new ClientSettings
                {
                    DeviceRules = new Dictionary<string, DeviceRule>
                    {
                        ["main-pc-installed"] = new(Send: false, Receive: true),
                        ["main-pc-portable"] = new(Send: true, Receive: true)
                    }
                },
                new[]
                {
                    new Device("main-pc-installed", Ip: "192.0.2.20"),
                    new Device("main-pc-portable", Ip: "192.0.2.20")
                },
                "192.0.2.20",
                RuleColumn.Receive,
                false);

            AssertEx.Equal(new DeviceRule(Send: false, Receive: false), patch.DeviceRules["main-pc-installed"]);
            AssertEx.Equal(new DeviceRule(Send: true, Receive: false), patch.DeviceRules["main-pc-portable"]);
            AssertEx.Equal(new DeviceRule(Send: null, Receive: false), patch.DeviceRulesByIp["192.0.2.20"]);
        });

        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds never treats legacy IP rules as target device IDs", () =>
        {
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["192.0.2.20"] = new(Send: true, Receive: true),
                    ["mac-mini"] = new(Send: false, Receive: true)
                }
            };
            AssertEx.SequenceEqual(
                Array.Empty<string>(),
                ClipboardPolicy.BuildTargetDeviceIds(new[] { new Device("macbook", Ip: "192.0.2.10") }, settings, "macbook"));
        });

        r.AddPorted("client-policy.test.js", "buildTargetDeviceIds never treats IPv6 rules as target device IDs", () =>
        {
            var settings = new ClientSettings
            {
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["fe80::1"] = new(Send: true, Receive: true),
                    ["mac-mini"] = new(Send: false, Receive: true)
                }
            };
            AssertEx.SequenceEqual(
                Array.Empty<string>(),
                ClipboardPolicy.BuildTargetDeviceIds(new[] { new Device("macbook", Ip: "192.0.2.10") }, settings, "macbook"));
        });

        r.AddPorted("client-policy.test.js", "updateDeviceRule applies IPv6 row rules to matching current devices", () =>
        {
            var patch = ClipboardPolicy.UpdateDeviceRule(
                new ClientSettings(),
                new[] { new Device("ipv6-device", Ip: "fe80::1") },
                "fe80::1",
                RuleColumn.Send,
                false);

            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), patch.DeviceRules["ipv6-device"]);
            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), patch.DeviceRulesByIp["fe80::1"]);
        });

        r.AddPorted("client-policy.test.js", "mergeDeviceRulesByIp preserves remembered IP preferences", () =>
        {
            var merged = ClipboardPolicy.MergeDeviceRulesByIp(
                new Dictionary<string, DeviceRule>
                {
                    ["192.0.2.20"] = new(Send: false, Receive: true)
                },
                new[] { new Device("main-pc-new-id", Ip: "192.0.2.20") },
                new Dictionary<string, DeviceRule>());

            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), merged["192.0.2.20"]);
        });

        r.AddPorted("client-policy.test.js", "mergeDeviceRulesByIp does not invent a single IP send rule from mixed device rules", () =>
        {
            var merged = ClipboardPolicy.MergeDeviceRulesByIp(
                new Dictionary<string, DeviceRule>(),
                new[]
                {
                    new Device("main-pc-installed", Ip: "192.0.2.20"),
                    new Device("main-pc-portable", Ip: "192.0.2.20")
                },
                new Dictionary<string, DeviceRule>
                {
                    ["main-pc-installed"] = new(Send: false, Receive: true),
                    ["main-pc-portable"] = new(Send: true, Receive: true)
                });

            AssertEx.Equal(new DeviceRule(Send: null, Receive: true), merged["192.0.2.20"]);
        });

        r.AddPorted("client-policy.test.js", "four-device IP matrix sends only to allowed device ids and filters receive by source IP", () =>
        {
            var groupDevices = new[]
            {
                new Device("macbook", Ip: "192.0.2.10"),
                new Device("main-pc-installed", Ip: "192.0.2.20"),
                new Device("main-pc-portable", Ip: "192.0.2.20"),
                new Device("mac-mini", Ip: "192.0.2.21"),
                new Device("mini-pc", Ip: "192.0.2.22")
            };
            var settings = new ClientSettings
            {
                DeviceId = "macbook",
                DeviceRules = new Dictionary<string, DeviceRule>
                {
                    ["mac-mini"] = new(Send: true, Receive: true)
                },
                DeviceRulesByIp = new Dictionary<string, DeviceRule>
                {
                    ["192.0.2.20"] = new(Send: false, Receive: true),
                    ["192.0.2.22"] = new(Send: true, Receive: false)
                }
            };

            AssertEx.SequenceEqual(new[] { "mac-mini", "mini-pc" }, ClipboardPolicy.BuildTargetDeviceIds(groupDevices, settings, "macbook"));
            AssertEx.Equal(true, ClipboardPolicy.IsReceiveAllowed(new ClipboardEvent(SourceDeviceId: "main-pc-installed", SourceIp: "192.0.2.20"), settings));
            AssertEx.Equal(false, ClipboardPolicy.IsReceiveAllowed(new ClipboardEvent(SourceDeviceId: "mini-pc", SourceIp: "192.0.2.22"), settings));
        });

        // Native check: numeric device IDs must not be mistaken for IPv4 addresses
        r.AddNative("IpAddressUtil", "Numeric device IDs are not misclassified as IPv4 addresses", () =>
        {
            AssertEx.False(IpAddressUtil.IsIpAddress("12345"));
            AssertEx.False(IpAddressUtil.IsIpAddress("192.168.1"));
            AssertEx.False(IpAddressUtil.IsIpAddress("192.168.01.1"));
            AssertEx.True(IpAddressUtil.IsIpAddress("192.168.1.1"));
            AssertEx.True(IpAddressUtil.IsIpAddress("fe80::1"));
        });
    }

    private static bool Contains(IReadOnlyList<string> list, string item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == item) return true;
        }
        return false;
    }
}
