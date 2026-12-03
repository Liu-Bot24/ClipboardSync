using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace ClipboardSync.Core;

public static class IpAddressUtil
{
    /// <summary>
    /// Strict equivalent of Node's net.isIP(value) !== 0.
    /// Rejects single-integer IPv4 shorthands (e.g. "12345") and zone indices.
    /// </summary>
    public static bool IsIpAddress(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        string s = value!;
        if (s.IndexOf(':') >= 0)
        {
            if (s.IndexOf('%') >= 0)
            {
                return false;
            }
            return IPAddress.TryParse(s, out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6;
        }
        if (s.IndexOf('.') < 0)
        {
            return false;
        }
        var parts = s.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }
        for (int i = 0; i < 4; i++)
        {
            string part = parts[i];
            if (part.Length == 0 || part.Length > 3)
            {
                return false;
            }
            if (part.Length > 1 && part[0] == '0')
            {
                return false;
            }
            int num = 0;
            for (int j = 0; j < part.Length; j++)
            {
                char c = part[j];
                if (c < '0' || c > '9')
                {
                    return false;
                }
                num = num * 10 + (c - '0');
            }
            if (num > 255)
            {
                return false;
            }
        }
        return true;
    }
}

public sealed class ReceiverPolicy : IEquatable<ReceiverPolicy>
{
    public const int MaxBlockedSources = 512;

    private readonly HashSet<string> _allowedIds;
    private readonly HashSet<string> _blockedIds;
    private readonly HashSet<string> _blockedIps;

    public ReceiverPolicy(
        IReadOnlyList<string>? allowedSourceDeviceIds = null,
        IReadOnlyList<string>? blockedSourceDeviceIds = null,
        IReadOnlyList<string>? blockedSourceIps = null)
    {
        AllowedSourceDeviceIds = NormalizeSources(allowedSourceDeviceIds, DeviceIdentity.IsValidId);
        BlockedSourceDeviceIds = NormalizeSources(blockedSourceDeviceIds, DeviceIdentity.IsValidId);
        BlockedSourceIps = NormalizeSources(blockedSourceIps, IpAddressUtil.IsIpAddress);

        _allowedIds = new HashSet<string>(AllowedSourceDeviceIds, StringComparer.Ordinal);
        _blockedIds = new HashSet<string>(BlockedSourceDeviceIds, StringComparer.Ordinal);
        _blockedIps = new HashSet<string>(BlockedSourceIps, StringComparer.Ordinal);
    }

    public IReadOnlyList<string> AllowedSourceDeviceIds { get; }
    public IReadOnlyList<string> BlockedSourceDeviceIds { get; }
    public IReadOnlyList<string> BlockedSourceIps { get; }

    public static ReceiverPolicy Normalize(
        IEnumerable<string?>? allowedSourceDeviceIds = null,
        IEnumerable<string?>? blockedSourceDeviceIds = null,
        IEnumerable<string?>? blockedSourceIps = null) =>
        new(
            allowedSourceDeviceIds?.OfType<string>().ToList(),
            blockedSourceDeviceIds?.OfType<string>().ToList(),
            blockedSourceIps?.OfType<string>().ToList());

    public static Func<ClipboardEvent, string?, bool> CreateFilter(ReceiverPolicy? policy)
    {
        var snapshot = policy == null
            ? new ReceiverPolicy()
            : new ReceiverPolicy(policy.AllowedSourceDeviceIds, policy.BlockedSourceDeviceIds, policy.BlockedSourceIps);
        return (evt, receiverDeviceId) => snapshot.Allows(evt, receiverDeviceId);
    }

    public static bool ReceiverAllowsEvent(ReceiverPolicy? policy, ClipboardEvent evt, string? receiverDeviceId) =>
        (evt.SourceDeviceId != null && evt.SourceDeviceId == receiverDeviceId) || CreateFilter(policy)(evt, receiverDeviceId);

    public static ReceiverPolicy FromRules(
        IReadOnlyDictionary<string, DeviceRule>? deviceRules,
        IReadOnlyDictionary<string, DeviceRule>? deviceRulesByIp)
    {
        var allowedIds = new List<string>();
        var blockedIds = new List<string>();
        var blockedIps = new List<string>();

        if (deviceRules != null)
        {
            foreach (var kv in deviceRules)
            {
                string key = kv.Key;
                DeviceRule? rule = kv.Value;
                if (rule == null) continue;

                if (rule.Receive == true)
                {
                    if (DeviceIdentity.IsValidId(key) && !IpAddressUtil.IsIpAddress(key))
                    {
                        allowedIds.Add(key);
                    }
                    continue;
                }
                if (rule.Receive != false)
                {
                    continue;
                }
                if (IpAddressUtil.IsIpAddress(key))
                {
                    blockedIps.Add(key);
                    continue;
                }
                if (DeviceIdentity.IsValidId(key))
                {
                    blockedIds.Add(key);
                }
            }
        }

        if (deviceRulesByIp != null)
        {
            foreach (var kv in deviceRulesByIp)
            {
                if (kv.Value?.Receive == false && IpAddressUtil.IsIpAddress(kv.Key))
                {
                    blockedIps.Add(kv.Key);
                }
            }
        }

        return new ReceiverPolicy(allowedIds, blockedIds, blockedIps);
    }

    public static ReceiverPolicy FromSettings(ClientSettings? settings) =>
        FromRules(settings?.DeviceRules, settings?.DeviceRulesByIp);

    public bool Allows(ClipboardEvent evt, string? receiverDeviceId)
    {
        if (evt.SourceDeviceId != null && evt.SourceDeviceId == receiverDeviceId)
        {
            return true;
        }
        if (evt.SourceDeviceId != null && _allowedIds.Contains(evt.SourceDeviceId))
        {
            return true;
        }
        if (evt.SourceDeviceId != null && _blockedIds.Contains(evt.SourceDeviceId))
        {
            return false;
        }
        if (evt.SourceIp != null && _blockedIps.Contains(evt.SourceIp))
        {
            return false;
        }
        return true;
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        obj.Set("allowedSourceDeviceIds", ToJsonArray(AllowedSourceDeviceIds));
        obj.Set("blockedSourceDeviceIds", ToJsonArray(BlockedSourceDeviceIds));
        obj.Set("blockedSourceIps", ToJsonArray(BlockedSourceIps));
        return obj;
    }

    public string Signature => JsonLite.SerializeObject(ToJson(), indented: false);

    public bool Equals(ReceiverPolicy? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return AllowedSourceDeviceIds.SequenceEqual(other.AllowedSourceDeviceIds, StringComparer.Ordinal)
            && BlockedSourceDeviceIds.SequenceEqual(other.BlockedSourceDeviceIds, StringComparer.Ordinal)
            && BlockedSourceIps.SequenceEqual(other.BlockedSourceIps, StringComparer.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as ReceiverPolicy);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Signature);

    private static IReadOnlyList<string> NormalizeSources(IReadOnlyList<string>? values, Func<string, bool> valid)
    {
        if (values == null || values.Count == 0) return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(Math.Min(values.Count, MaxBlockedSources));
        for (int i = 0; i < values.Count && result.Count < MaxBlockedSources; i++)
        {
            string value = values[i];
            if (valid(value) && seen.Add(value)) result.Add(value);
        }
        return result;
    }

    private static JsonValue ToJsonArray(IReadOnlyList<string> list) =>
        JsonValue.FromArray(list.Select(JsonValue.FromString).ToList());
}

public sealed record RulePatch(
    Dictionary<string, DeviceRule> DeviceRules,
    Dictionary<string, DeviceRule> DeviceRulesByIp);

public static class ClipboardPolicy
{
    private static readonly DeviceRule EmptyRule = new();

    public static DeviceRule DeviceRuleFor(ClientSettings? settings, Device device) =>
        DeviceRuleFor(settings?.DeviceRules, settings?.DeviceRulesByIp, device);

    public static DeviceRule DeviceRuleFor(
        IReadOnlyDictionary<string, DeviceRule>? rules,
        IReadOnlyDictionary<string, DeviceRule>? rulesByIp,
        Device device)
    {
        if (rules != null && rules.TryGetValue(device.DeviceId, out var byId) && byId != null)
        {
            return byId;
        }
        if (!string.IsNullOrEmpty(device.Ip))
        {
            if (rulesByIp != null && rulesByIp.TryGetValue(device.Ip!, out var byIp) && byIp != null)
            {
                return byIp;
            }
            if (rules != null && rules.TryGetValue(device.Ip!, out var legacyByIp) && legacyByIp != null)
            {
                return legacyByIp;
            }
        }
        return EmptyRule;
    }

    public static bool IsAddressedToThisDevice(ClipboardEvent evt, ClientSettings? settings)
    {
        if (evt.TargetDeviceIds == null)
        {
            return true;
        }
        var selfId = settings?.DeviceId;
        if (evt.SourceDeviceId != null && evt.SourceDeviceId == selfId)
        {
            return true;
        }
        for (int i = 0; i < evt.TargetDeviceIds.Count; i++)
        {
            if (evt.TargetDeviceIds[i] == selfId)
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasSendRestriction(ClientSettings? settings, string? selfDeviceId)
    {
        if (settings?.DeviceRules != null)
        {
            foreach (var kv in settings.DeviceRules)
            {
                if (kv.Key != selfDeviceId && kv.Value?.Send == false)
                {
                    return true;
                }
            }
        }
        if (settings?.DeviceRulesByIp != null)
        {
            foreach (var kv in settings.DeviceRulesByIp)
            {
                if (kv.Value?.Send == false)
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static List<string> RememberedAllowedTargetIds(
        ClientSettings? settings,
        HashSet<string> visiblePeerIds,
        string? selfDeviceId)
    {
        var result = new List<string>();
        if (settings?.DeviceRules == null)
        {
            return result;
        }
        foreach (var kv in settings.DeviceRules)
        {
            string deviceId = kv.Key;
            if (deviceId != selfDeviceId
                && !IpAddressUtil.IsIpAddress(deviceId)
                && !visiblePeerIds.Contains(deviceId)
                && kv.Value?.Send == true)
            {
                result.Add(deviceId);
            }
        }
        return result;
    }

    public static bool ShouldDeferRestrictedSend(
        IReadOnlyList<Device>? devices,
        ClientSettings? settings,
        string? selfDeviceId)
    {
        var peers = FilterPeers(devices, selfDeviceId, out var visibleIds);
        return peers.Count == 0
            && HasSendRestriction(settings, selfDeviceId)
            && RememberedAllowedTargetIds(settings, visibleIds, selfDeviceId).Count == 0;
    }

    /// <summary>
    /// Returns null for broadcast (omit targetDeviceIds), or an explicit list of target device IDs.
    /// </summary>
    public static IReadOnlyList<string>? BuildTargetDeviceIds(
        IReadOnlyList<Device>? devices,
        ClientSettings? settings,
        string? selfDeviceId)
    {
        var peers = FilterPeers(devices, selfDeviceId, out var visibleIds);
        bool hasBlockedPeer = false;
        for (int i = 0; i < peers.Count; i++)
        {
            if (DeviceRuleFor(settings, peers[i]).Send == false)
            {
                hasBlockedPeer = true;
                break;
            }
        }
        if (!hasBlockedPeer && !HasSendRestriction(settings, selfDeviceId))
        {
            return null;
        }

        var targets = new List<string>();
        for (int i = 0; i < peers.Count; i++)
        {
            if (DeviceRuleFor(settings, peers[i]).Send != false)
            {
                targets.Add(peers[i].DeviceId);
            }
        }
        foreach (var remembered in RememberedAllowedTargetIds(settings, visibleIds, selfDeviceId))
        {
            targets.Add(remembered);
        }
        return targets;
    }

    public static bool IsReceiveAllowed(ClipboardEvent evt, ClientSettings? settings) =>
        IsAddressedToThisDevice(evt, settings)
        && ReceiverPolicy.FromSettings(settings).Allows(evt, settings?.DeviceId);

    public static List<ClipboardEvent> FilterVisibleHistory(
        IReadOnlyList<ClipboardEvent>? events,
        ClientSettings? settings,
        int limit = 15)
    {
        if (events == null || events.Count == 0 || limit <= 0)
        {
            return new List<ClipboardEvent>();
        }
        var receiverPolicy = ReceiverPolicy.FromSettings(settings);
        var selfId = settings?.DeviceId;
        var matching = new List<ClipboardEvent>(events.Count);
        for (int i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            if (IsAddressedToThisDevice(evt, settings) && receiverPolicy.Allows(evt, selfId))
            {
                matching.Add(evt);
            }
        }
        int start = Math.Max(0, matching.Count - limit);
        var visible = new List<ClipboardEvent>(matching.Count - start);
        for (int i = matching.Count - 1; i >= start; i--)
        {
            visible.Add(matching[i]);
        }
        return visible;
    }

    public static Dictionary<string, DeviceRule> MergeDeviceRulesByIp(
        IReadOnlyDictionary<string, DeviceRule>? existingRulesByIp,
        IReadOnlyList<Device>? devices,
        IReadOnlyDictionary<string, DeviceRule>? existingRules)
    {
        var nextByIp = CloneRules(existingRulesByIp);
        if (devices == null || devices.Count == 0)
        {
            return nextByIp;
        }

        var groups = devices.Where(device => !string.IsNullOrEmpty(device.Ip))
            .GroupBy(device => device.Ip!, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            string ip = group.Key;
            var ipDevices = group.ToList();
            var nextRule = existingRulesByIp != null && existingRulesByIp.TryGetValue(ip, out var existing) && existing != null
                ? existing
                : EmptyRule;

            foreach (var col in new[] { RuleColumn.Send, RuleColumn.Receive })
            {
                if (!nextRule.Get(col).HasValue)
                {
                    var uniform = UniformColumnRule(existingRules, existingRulesByIp, ipDevices, col);
                    if (uniform.HasValue)
                    {
                        nextRule = nextRule.With(col, uniform.Value);
                    }
                }
            }
            nextByIp[ip] = nextRule;
        }

        return nextByIp;
    }

    public static Dictionary<string, DeviceRule> MergeDeviceRules(
        IReadOnlyDictionary<string, DeviceRule>? existingRules,
        IReadOnlyDictionary<string, DeviceRule>? existingRulesByIp,
        IReadOnlyList<Device>? devices)
    {
        var next = CloneRules(existingRules);
        if (devices == null)
        {
            return next;
        }
        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            bool send = ResolveMergedColumn(existingRules, existingRulesByIp, d, RuleColumn.Send);
            bool receive = ResolveMergedColumn(existingRules, existingRulesByIp, d, RuleColumn.Receive);
            next[d.DeviceId] = new DeviceRule(Send: send, Receive: receive);
        }
        return next;
    }

    public static RulePatch UpdateDeviceRule(
        ClientSettings settings,
        IReadOnlyList<Device>? devices,
        string deviceIdOrIp,
        RuleColumn column,
        bool checkedValue)
    {
        var deviceList = devices ?? Array.Empty<Device>();
        if (IpAddressUtil.IsIpAddress(deviceIdOrIp))
        {
            var matching = new List<Device>();
            for (int i = 0; i < deviceList.Count; i++)
            {
                if (deviceList[i].Ip == deviceIdOrIp)
                {
                    matching.Add(deviceList[i]);
                }
            }

            DeviceRule ipRule = EmptyRule;
            if (settings.DeviceRulesByIp != null && settings.DeviceRulesByIp.TryGetValue(deviceIdOrIp, out var byIp) && byIp != null)
            {
                ipRule = byIp;
            }
            else if (settings.DeviceRules != null && settings.DeviceRules.TryGetValue(deviceIdOrIp, out var legacyIp) && legacyIp != null)
            {
                ipRule = legacyIp;
            }

            var otherColumn = column == RuleColumn.Send ? RuleColumn.Receive : RuleColumn.Send;
            var uniformOther = UniformColumnRule(settings.DeviceRules, settings.DeviceRulesByIp, matching, otherColumn);
            var nextIpRule = EmptyRule.With(column, checkedValue);
            if (ipRule.Get(otherColumn).HasValue)
            {
                nextIpRule = nextIpRule.With(otherColumn, ipRule.Get(otherColumn));
            }
            else if (uniformOther.HasValue)
            {
                nextIpRule = nextIpRule.With(otherColumn, uniformOther.Value);
            }

            var updatedRules = CloneRules(settings.DeviceRules);
            for (int i = 0; i < matching.Count; i++)
            {
                var d = matching[i];
                var current = DeviceRuleFor(settings, d);
                var updated = new DeviceRule(
                    Send: current.Send ?? true,
                    Receive: current.Receive ?? true).With(column, checkedValue);
                updatedRules[d.DeviceId] = updated;
            }

            var updatedByIp = CloneRules(settings.DeviceRulesByIp);
            updatedByIp[deviceIdOrIp] = nextIpRule;
            return new RulePatch(updatedRules, updatedByIp);
        }

        Device? targetDevice = null;
        for (int i = 0; i < deviceList.Count; i++)
        {
            if (deviceList[i].DeviceId == deviceIdOrIp)
            {
                targetDevice = deviceList[i];
                break;
            }
        }

        DeviceRule baseRule = targetDevice != null
            ? DeviceRuleFor(settings, targetDevice)
            : (settings.DeviceRules != null && settings.DeviceRules.TryGetValue(deviceIdOrIp, out var existing) && existing != null
                ? existing
                : EmptyRule);

        var nextDeviceRule = new DeviceRule(
            Send: baseRule.Send ?? true,
            Receive: baseRule.Receive ?? true).With(column, checkedValue);

        var nextRules = CloneRules(settings.DeviceRules);
        nextRules[deviceIdOrIp] = nextDeviceRule;

        var nextRulesByIp = CloneRules(settings.DeviceRulesByIp);
        if (!string.IsNullOrEmpty(targetDevice?.Ip))
        {
            nextRulesByIp[targetDevice!.Ip!] = nextDeviceRule;
        }
        return new RulePatch(nextRules, nextRulesByIp);
    }

    private static bool ResolveMergedColumn(
        IReadOnlyDictionary<string, DeviceRule>? existingRules,
        IReadOnlyDictionary<string, DeviceRule>? existingRulesByIp,
        Device device,
        RuleColumn col)
    {
        if (existingRules != null && existingRules.TryGetValue(device.DeviceId, out var r1) && r1?.Get(col) is bool b1)
        {
            return b1;
        }
        if (!string.IsNullOrEmpty(device.Ip))
        {
            if (existingRulesByIp != null && existingRulesByIp.TryGetValue(device.Ip!, out var r2) && r2?.Get(col) is bool b2)
            {
                return b2;
            }
            if (existingRules != null && existingRules.TryGetValue(device.Ip!, out var r3) && r3?.Get(col) is bool b3)
            {
                return b3;
            }
        }
        return true;
    }

    private static bool? UniformColumnRule(
        IReadOnlyDictionary<string, DeviceRule>? rules,
        IReadOnlyDictionary<string, DeviceRule>? rulesByIp,
        IReadOnlyList<Device> devices,
        RuleColumn column)
    {
        if (devices.Count == 0)
        {
            return true;
        }
        bool first = DeviceRuleFor(rules, rulesByIp, devices[0]).Get(column) != false;
        for (int i = 1; i < devices.Count; i++)
        {
            bool val = DeviceRuleFor(rules, rulesByIp, devices[i]).Get(column) != false;
            if (val != first)
            {
                return null;
            }
        }
        return first;
    }

    private static List<Device> FilterPeers(
        IReadOnlyList<Device>? devices,
        string? selfDeviceId,
        out HashSet<string> visiblePeerIds)
    {
        visiblePeerIds = new HashSet<string>(StringComparer.Ordinal);
        var peers = new List<Device>();
        if (devices == null)
        {
            return peers;
        }
        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            if (d.DeviceId != selfDeviceId)
            {
                peers.Add(d);
                visiblePeerIds.Add(d.DeviceId);
            }
        }
        return peers;
    }

    internal static Dictionary<string, DeviceRule> CloneRules(IReadOnlyDictionary<string, DeviceRule>? source)
    {
        var copy = new Dictionary<string, DeviceRule>(StringComparer.Ordinal);
        if (source != null)
        {
            foreach (var kv in source)
            {
                if (kv.Value != null)
                {
                    copy[kv.Key] = kv.Value;
                }
            }
        }
        return copy;
    }
}

public enum GroupCheckState
{
    Off,
    On,
    Mixed
}

public sealed record DeviceGroup(string Key, string? Ip, IReadOnlyList<Device> Devices)
{
    public static List<DeviceGroup> PeerGroups(IReadOnlyList<Device>? devices, string? selfDeviceId)
    {
        var groups = new List<DeviceGroup>();
        if (devices == null)
        {
            return groups;
        }
        var byKey = new Dictionary<string, List<Device>>(StringComparer.Ordinal);
        var order = new List<(string Key, string? Ip)>();

        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            if (d.DeviceId == selfDeviceId) continue;
            string? ip = string.IsNullOrEmpty(d.Ip) ? null : d.Ip;
            string key = ip ?? d.DeviceId;
            if (!byKey.TryGetValue(key, out var list))
            {
                list = new List<Device>();
                byKey[key] = list;
                order.Add((key, ip));
            }
            list.Add(d);
        }

        for (int i = 0; i < order.Count; i++)
        {
            var item = order[i];
            groups.Add(new DeviceGroup(item.Key, item.Ip, byKey[item.Key]));
        }
        return groups;
    }

    public GroupCheckState GetState(RuleColumn column, ClientSettings settings)
    {
        bool anyTrue = false;
        bool allTrue = true;
        for (int i = 0; i < Devices.Count; i++)
        {
            var d = Devices[i];
            DeviceRule rule = (settings.DeviceRules != null && settings.DeviceRules.TryGetValue(d.DeviceId, out var r1) && r1 != null)
                ? r1
                : (!string.IsNullOrEmpty(d.Ip) && settings.DeviceRulesByIp != null && settings.DeviceRulesByIp.TryGetValue(d.Ip!, out var r2) && r2 != null
                    ? r2
                    : new DeviceRule(true, true));
            bool enabled = rule.Get(column) != false;
            if (enabled) anyTrue = true;
            else allTrue = false;
        }
        if (allTrue) return GroupCheckState.On;
        return anyTrue ? GroupCheckState.Mixed : GroupCheckState.Off;
    }
}
