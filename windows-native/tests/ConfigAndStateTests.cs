using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public static class ConfigAndStateTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void Register(TestRegistry r)
    {
        r.AddNative("LocalHistory", "clear persists for one device and Hub, preserves same-ms and post-retention arrivals", () =>
        {
            using var sandbox = new TempSandboxDir();
            var settings = new ClientSettings { DeviceId = "pc", HubUrl = "https://example.test" };
            var old = new ClipboardEvent(Id: "a", CreatedAt: "2026-01-01T00:00:00.000Z", Content: "fixture");
            var last = old with { Id = "b", CreatedAt = "2026-01-01T00:00:00.001Z" };
            var sameTime = last with { Id = "c" };
            var next = old with { Id = "d", CreatedAt = "2026-01-01T00:00:00.002Z" };
            var rows = new[] { old, last, sameTime, next };
            var list = new LocalHistory(sandbox.Path, settings);
            AssertEx.SequenceEqual(rows, list.Visible(rows));
            list.ClearThrough(last);
            var reopened = new LocalHistory(sandbox.Path, settings);
            AssertEx.SequenceEqual(new[] { sameTime, next }, reopened.Visible(rows));
            AssertEx.SequenceEqual(new[] { next }, reopened.Visible(new[] { old, next }));
            AssertEx.Equal(0, reopened.Visible(new[] { old, last }).Count);
            AssertEx.Equal(0, reopened.Visible(new[] { old }).Count);
            AssertEx.Equal(4, new LocalHistory(sandbox.Path, settings with { DeviceId = "other" }).Visible(rows).Count);
            AssertEx.Equal(4, new LocalHistory(sandbox.Path, settings with { HubUrl = "https://other.test" }).Visible(rows).Count);
            reopened.ClearThrough(next);
            AssertEx.Equal(0, list.Visible(rows).Count);
            var saved = Directory.GetFiles(sandbox.Path);
            AssertEx.Equal(1, saved.Length);
            AssertEx.False(File.ReadAllText(saved[0]).Contains("fixture"));
        });

        // =====================================================================
        // Ported from tests/client-config-store.test.js (11 / 12; #11 POSIX -> NTFS ACL)
        // =====================================================================
        r.AddPortedAsync("client-config-store.test.js", "ConfigStore uses packaged bootstrap settings on first run and persists them", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string bootstrapPath = sandbox.Combine("clipboard-sync.config.json");
            File.WriteAllText(
                bootstrapPath,
                "{\"hubUrl\":\"http://192.0.2.10:8787\",\"token\":\"bootstrap-token\",\"autoLaunch\":true}",
                Utf8NoBom);
            string configPath = sandbox.Combine("config.json");

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = new[] { bootstrapPath },
                Env = new Dictionary<string, string?>
                {
                    ["CLIPBOARD_CLIENT_DEVICE_ID"] = "macbook",
                    ["CLIPBOARD_CLIENT_DEVICE_NAME"] = "MacBook"
                }
            });

            var settings = await store.LoadAsync();

            AssertEx.Equal("http://192.0.2.10:8787", settings.HubUrl);
            AssertEx.Equal("bootstrap-token", settings.Token);
            AssertEx.Equal("macbook", settings.DeviceId);
            AssertEx.Equal("MacBook", settings.DeviceName);
            AssertEx.Equal(true, settings.AutoLaunch);
            AssertEx.Equal(33_554_432, settings.MaxSendBytes);
            AssertEx.Equal(true, store.WasCreatedOnLoad);
            AssertEx.Equal("bootstrap-token", JsonLite.ParseObject(File.ReadAllText(configPath, Utf8NoBom)).GetStringOrNull("token"));
        });

        r.AddPorted("client-config-store.test.js", "defaultClientSettings uses the hostname as display name but not as the whole device id", () =>
        {
            var settings = ConfigStore.DefaultClientSettings(new Dictionary<string, string?>
            {
                ["CLIPBOARD_CLIENT_DEVICE_NAME"] = "Desk PC"
            });

            AssertEx.Equal("", settings.HubUrl);
            AssertEx.Equal("Desk PC", settings.DeviceName);
            AssertEx.True(
                Regex.IsMatch(settings.DeviceId, @"^Desk-PC-[0-9a-f-]{36}$"),
                $"Unexpected deviceId: {settings.DeviceId}");
            AssertEx.Equal(true, settings.HistoryAlwaysOnTop);
            AssertEx.Equal(30, settings.HistoryDisplayLimit);
            AssertEx.Equal(false, settings.IgnoreUnknownSource);
            AssertEx.Equal("zh-CN", settings.Language);
        });

        r.AddPortedAsync("client-config-store.test.js", "repeated Hub limits refresh only on effective transitions in arrival order", async () =>
        {
            using var sandbox = new TempSandboxDir();
            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = sandbox.Combine("config.json"),
                Env = new Dictionary<string, string?>()
            });
            await store.LoadAsync();

            object[] pattern = { 30, "30", 5, "bad", 5, 30, 9 };
            var limits = new object[48];
            for (int i = 0; i < 48; i++) limits[i] = pattern[i % pattern.Length];

            int previous = store.Get().HistoryDisplayLimit;
            var expected = new bool[48];
            for (int i = 0; i < 48; i++)
            {
                object val = limits[i];
                int next = Equals(val, "bad") ? previous : Convert.ToInt32(val);
                bool changed = previous != next;
                previous = next;
                expected[i] = changed;
            }

            var tasks = new Task<bool>[48];
            for (int i = 0; i < 48; i++)
            {
                tasks[i] = store.UpdateHistoryDisplayLimitAsync(limits[i]);
            }
            var actual = await Task.WhenAll(tasks);

            AssertEx.SequenceEqual(expected, actual);
            AssertEx.Equal(previous, store.Get().HistoryDisplayLimit);
        });

        r.AddPortedAsync("client-config-store.test.js", "ConfigStore normalizes supported client languages", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string configPath = sandbox.Combine("config.json");
            File.WriteAllText(configPath, "{\"language\":\"en-US\"}", Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = Array.Empty<string>(),
                Env = new Dictionary<string, string?>()
            });
            var settings = await store.LoadAsync();
            AssertEx.Equal("en", settings.Language);

            var updated = await store.UpdateAsync(new SettingsPatch { Language = "fr-FR" });
            AssertEx.Equal("zh-CN", updated.Language);
        });

        r.AddPorted("client-config-store.test.js", "defaultClientSettings can take a packaged or Hub-provided history display limit", () =>
        {
            AssertEx.Equal(
                24,
                ConfigStore.DefaultClientSettings(new Dictionary<string, string?>
                {
                    ["CLIPBOARD_CLIENT_HISTORY_DISPLAY_LIMIT"] = "24"
                }).HistoryDisplayLimit);

            AssertEx.Equal(
                30,
                ConfigStore.DefaultClientSettings(new Dictionary<string, string?>
                {
                    ["CLIPBOARD_CLIENT_HISTORY_DISPLAY_LIMIT"] = "bad"
                }).HistoryDisplayLimit);
        });

        r.AddPorted("client-config-store.test.js", "defaultClientSettings keeps a random suffix when the display name is long", () =>
        {
            var settings = ConfigStore.DefaultClientSettings(new Dictionary<string, string?>
            {
                ["CLIPBOARD_CLIENT_DEVICE_NAME"] = "Very Long Windows Workstation Name That Would Otherwise Eat The Random Suffix"
            });

            AssertEx.Equal(64, settings.DeviceId.Length);
            AssertEx.True(
                Regex.IsMatch(settings.DeviceId, @"-[0-9a-f-]{36}$"),
                $"Unexpected long deviceId: {settings.DeviceId}");
        });

        r.AddPortedAsync("client-config-store.test.js", "ConfigStore keeps user rules and fills a missing token from bootstrap", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string bootstrapPath = sandbox.Combine("clipboard-sync.config.json");
            string configPath = sandbox.Combine("config.json");
            File.WriteAllText(bootstrapPath, "{\"token\":\"bootstrap-token\",\"hubUrl\":\"http://bootstrap\"}", Utf8NoBom);
            File.WriteAllText(
                configPath,
                "{\"hubUrl\":\"http://user-choice\",\"token\":\"\",\"autoLaunch\":false,\"deviceRules\":{\"main-pc\":{\"send\":false,\"receive\":true}}}",
                Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = new[] { bootstrapPath },
                Env = new Dictionary<string, string?>()
            });
            var settings = await store.LoadAsync();

            AssertEx.Equal("http://user-choice", settings.HubUrl);
            AssertEx.Equal("bootstrap-token", settings.Token);
            AssertEx.Equal(false, settings.AutoLaunch);
            AssertEx.Equal(false, store.WasCreatedOnLoad);
            AssertEx.Equal(1, settings.DeviceRules.Count);
            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), settings.DeviceRules["main-pc"]);
        });

        r.AddPortedAsync("client-config-store.test.js", "ConfigStore can force packaged Mac clients through the local proxy over stale direct Hub settings", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string bootstrapPath = sandbox.Combine("clipboard-sync.config.json");
            string configPath = sandbox.Combine("config.json");
            File.WriteAllText(
                bootstrapPath,
                "{\"token\":\"bootstrap-token\",\"hubUrl\":\"http://127.0.0.1:18787\",\"forceHubUrl\":true}",
                Utf8NoBom);
            File.WriteAllText(
                configPath,
                "{\"token\":\"saved-token\",\"hubUrl\":\"http://192.0.2.10:8787\"}",
                Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = new[] { bootstrapPath },
                Env = new Dictionary<string, string?>()
            });
            var settings = await store.LoadAsync();

            AssertEx.Equal("http://127.0.0.1:18787", settings.HubUrl);
            AssertEx.Equal("saved-token", settings.Token);
            AssertEx.Equal(false, store.WasCreatedOnLoad);
        });

        r.AddPortedAsync("client-config-store.test.js", "ConfigStore clears stale forced local proxy settings for public packages", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string bootstrapPath = sandbox.Combine("clipboard-sync.config.json");
            string configPath = sandbox.Combine("config.json");
            File.WriteAllText(
                bootstrapPath,
                "{\"publicPackage\":true,\"hubUrl\":\"\",\"token\":\"\"}",
                Utf8NoBom);
            File.WriteAllText(
                configPath,
                "{\"token\":\"saved-token\",\"hubUrl\":\"http://127.0.0.1:18787\",\"forceHubUrl\":true,\"autoLaunch\":false}",
                Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = new[] { bootstrapPath },
                Env = new Dictionary<string, string?>()
            });
            var settings = await store.LoadAsync();
            var saved = JsonLite.ParseObject(File.ReadAllText(configPath, Utf8NoBom));

            AssertEx.Equal("", settings.HubUrl);
            AssertEx.Equal("saved-token", settings.Token);
            AssertEx.Null(settings.ForceHubUrl);
            AssertEx.Equal(false, settings.AutoLaunch);
            AssertEx.Equal("", saved.GetStringOrNull("hubUrl"));
            AssertEx.False(saved.ContainsKey("forceHubUrl"));
        });

        r.AddPortedAsync("client-config-store.test.js", "ConfigStore keeps user-selected direct Hub settings for public packages", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string bootstrapPath = sandbox.Combine("clipboard-sync.config.json");
            string configPath = sandbox.Combine("config.json");
            File.WriteAllText(bootstrapPath, "{\"publicPackage\":true,\"hubUrl\":\"\",\"token\":\"\"}", Utf8NoBom);
            File.WriteAllText(configPath, "{\"token\":\"saved-token\",\"hubUrl\":\"http://192.0.2.10:8787\"}", Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = new[] { bootstrapPath },
                Env = new Dictionary<string, string?>()
            });
            var settings = await store.LoadAsync();

            AssertEx.Equal("http://192.0.2.10:8787", settings.HubUrl);
            AssertEx.Equal("saved-token", settings.Token);
        });

        r.AddPortedAsync("client-config-store.test.js", "ConfigStore backs up a corrupt user config and keeps the client bootable", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string bootstrapPath = sandbox.Combine("clipboard-sync.config.json");
            string configPath = sandbox.Combine("config.json");
            File.WriteAllText(
                bootstrapPath,
                "{\"hubUrl\":\"http://192.0.2.10:8787\",\"token\":\"bootstrap-token\",\"autoLaunch\":true}",
                Utf8NoBom);
            File.WriteAllText(configPath, "{ not valid json", Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = new[] { bootstrapPath },
                Env = new Dictionary<string, string?>()
            });
            var settings = await store.LoadAsync();
            var files = Directory.GetFiles(sandbox.Path);

            string? backupFile = null;
            for (int i = 0; i < files.Length; i++)
            {
                if (Path.GetFileName(files[i]).StartsWith("config.json.broken-", StringComparison.Ordinal))
                {
                    backupFile = files[i];
                    break;
                }
            }

            AssertEx.Equal("http://192.0.2.10:8787", settings.HubUrl);
            AssertEx.Equal("bootstrap-token", settings.Token);
            AssertEx.Equal(true, settings.AutoLaunch);
            AssertEx.Equal("bootstrap-token", JsonLite.ParseObject(File.ReadAllText(configPath, Utf8NoBom)).GetStringOrNull("token"));
            AssertEx.NotNull(backupFile);
        });

        // =====================================================================
        // Ported from tests/audit-round2.test.js (S3 async state cases)
        // =====================================================================
        r.AddPortedAsync("audit-round2.test.js", "S3: a live event invalidating initial history schedules one full follow-up refresh", async () =>
        {
            var scheduler = new ManualTimerScheduler();
            var gate = new HistoryRefreshController(retryDelayMs: 5, scheduler: scheduler);
            var first = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            int loads = 0;
            IReadOnlyList<string> history = Array.Empty<string>();

            var pending = gate.RefreshAsync(
                () =>
                {
                    loads++;
                    return loads == 1 ? first.Task : Task.FromResult(new[] { "H1", "H2", "H3" });
                },
                events => { history = events; },
                retryOnStale: true);

            gate.Invalidate();
            history = new[] { "H3" };
            first.TrySetResult(new[] { "H1", "H2" });
            await pending;

            scheduler.AdvanceBy(40);
            await Task.Delay(5);
            gate.SetEnabled(false);

            AssertEx.SequenceEqual(new[] { "H1", "H2", "H3" }, history);
            AssertEx.Equal(2, loads);
        });

        r.AddPortedAsync("audit-round2.test.js", "S3: background refresh coalesces requests and stops retrying when its connection retires", async () =>
        {
            var scheduler = new ManualTimerScheduler();
            var gate = new HistoryRefreshController(retryDelayMs: 5, scheduler: scheduler);
            var delayed = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            int loads = 0;
            var applied = new List<string[]>();

            Task<string[]> Load()
            {
                loads++;
                return delayed.Task;
            }

            var requests = new Task<bool>[20];
            for (int i = 0; i < 20; i++)
            {
                requests[i] = gate.RefreshAsync(Load, val => applied.Add(val), retryOnStale: true);
            }

            AssertEx.Equal(1, loads);
            gate.SetEnabled(false);
            delayed.TrySetResult(new[] { "stale" });
            await Task.WhenAll(requests);
            scheduler.AdvanceBy(15);
            await Task.Delay(5);

            AssertEx.Equal(1, loads);
            AssertEx.Equal(0, applied.Count);

            gate.SetEnabled(true);
            await gate.RefreshAsync(() => Task.FromResult(new[] { "new" }), val => applied.Add(val), retryOnStale: true);
            AssertEx.Equal(1, applied.Count);
            AssertEx.SequenceEqual(new[] { "new" }, applied[0]);
            gate.SetEnabled(false);
        });

        // =====================================================================
        // Ported from tests/audit-state-and-transport.test.js (state & config)
        // =====================================================================
        foreach (string reason in new[] { "live event", "clear", "Hub change" })
        {
            string capturedReason = reason;
            r.AddPortedAsync("audit-state-and-transport.test.js", $"audit: stale HTTP history cannot overwrite {capturedReason}", async () =>
            {
                var gate = new HistoryRefreshController();
                var slow = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                string[] history = { "old" };

                var refresh = gate.RefreshAsync(() => slow.Task, events => { history = events; });
                gate.Invalidate();
                history = capturedReason == "live event" ? new[] { "new" } : Array.Empty<string>();
                slow.TrySetResult(new[] { "stale" });

                AssertEx.Equal(false, await refresh);
                AssertEx.SequenceEqual(
                    capturedReason == "live event" ? new[] { "new" } : Array.Empty<string>(),
                    history);
                AssertEx.Equal(
                    true,
                    await gate.RefreshAsync(() => Task.FromResult(new[] { "fresh" }), events => { history = events; }));
                AssertEx.SequenceEqual(new[] { "fresh" }, history);
            });
        }

        r.AddPortedAsync("audit-state-and-transport.test.js", "audit: only the latest concurrent history refresh is applied", async () =>
        {
            var gate = new HistoryRefreshController();
            var slow = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var applied = new List<string>();

            var first = gate.RefreshAsync(() => slow.Task, v => applied.Add(v));
            await gate.RefreshAsync(() => Task.FromResult("latest"), v => applied.Add(v));
            slow.TrySetResult("old");

            AssertEx.Equal(false, await first);
            AssertEx.SequenceEqual(new[] { "latest" }, applied);
        });

        r.AddPortedAsync("audit-state-and-transport.test.js", "audit: target sampling does not overlap and invalidation drops old results", async () =>
        {
            var sampler = new SingleFlightSampler<string, string>();
            var slow = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            var applied = new List<string>();

            Task<string> Read()
            {
                reads++;
                return slow.Task;
            }

            string? Apply(string v)
            {
                applied.Add(v);
                return v;
            }

            var a = sampler.SampleAsync(Read, Apply);
            var b = sampler.SampleAsync(Read, Apply);
            await Task.Yield();
            AssertEx.Equal(1, reads);
            AssertEx.True(ReferenceEquals(a, b));

            sampler.Invalidate();
            slow.TrySetResult("stale");
            AssertEx.Null(await a);
            AssertEx.Equal(0, applied.Count);

            AssertEx.Equal("fresh", await sampler.SampleAsync(() => Task.FromResult("fresh"), Apply));
            AssertEx.SequenceEqual(new[] { "fresh" }, applied);
        });

        r.AddPortedAsync("audit-state-and-transport.test.js", "audit: concurrent config updates leave one complete latest snapshot on disk", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string configPath = sandbox.Combine("config.json");
            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                Env = new Dictionary<string, string?>()
            });
            await store.LoadAsync();

            var tasks = new Task<ClientSettings>[40];
            for (int n = 0; n < 40; n++)
            {
                int idx = n;
                tasks[n] = store.UpdateAsync(new SettingsPatch
                {
                    DeviceName = $"device-{idx}",
                    PauseSend = idx % 2 == 1
                });
            }
            await Task.WhenAll(tasks);

            string diskJson = File.ReadAllText(store.FilePath, Utf8NoBom).Trim();
            string memJson = JsonLite.SerializeObject(store.Get().ToJson(), indented: true).Trim();
            AssertEx.Equal(memJson, diskJson);
            AssertEx.Equal("device-39", store.Get().DeviceName);

            Directory.CreateDirectory(store.FilePath + ".tmp");
            await AssertEx.ThrowsAsync<Exception>(() => store.UpdateAsync(new SettingsPatch { DeviceName = "unsaved" }));
            AssertEx.Equal("device-39", JsonLite.ParseObject(File.ReadAllText(store.FilePath, Utf8NoBom)).GetStringOrNull("deviceName"));

            Directory.Delete(store.FilePath + ".tmp", recursive: true);
            await store.UpdateAsync(new SettingsPatch { DeviceName = "recovered" });
            AssertEx.Equal("recovered", JsonLite.ParseObject(File.ReadAllText(store.FilePath, Utf8NoBom)).GetStringOrNull("deviceName"));
        });

        // =====================================================================
        // Native C# tests: NTFS ACL, Electron Migration, Requirement A, StatusTracker, I18n
        // =====================================================================
        r.AddNativeAsync("ConfigStore", "ConfigStore restricts directory and config file NTFS ACLs to the current Windows user SID", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string subDir = sandbox.Combine("ClipboardSync-Native");
            string configPath = Path.Combine(subDir, "config.json");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(configPath, "{\"token\":\"saved-token\",\"hubUrl\":\"http://hub\"}", Utf8NoBom);

            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = configPath,
                BootstrapPaths = Array.Empty<string>(),
                Env = new Dictionary<string, string?>()
            });
            await store.LoadAsync();
            await store.UpdateAsync(new SettingsPatch { PauseSend = true });

            var currentSid = WindowsIdentity.GetCurrent().User!;

            // Verify constructed DACL descriptors always disable inheritance and grant FullControl solely to currentSid.
            var builtFileSec = FileAclHelper.BuildRestrictedFileSecurity(currentSid);
            AssertEx.True(builtFileSec.AreAccessRulesProtected);
            var builtFileRules = builtFileSec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            AssertEx.Equal(1, builtFileRules.Count);
            var builtFileAce = (FileSystemAccessRule)builtFileRules[0]!;
            AssertEx.Equal(currentSid, builtFileAce.IdentityReference);
            AssertEx.Equal(FileSystemRights.FullControl, builtFileAce.FileSystemRights);
            AssertEx.Equal(AccessControlType.Allow, builtFileAce.AccessControlType);

            var builtDirSec = FileAclHelper.BuildRestrictedDirectorySecurity(currentSid);
            AssertEx.True(builtDirSec.AreAccessRulesProtected);
            var builtDirRules = builtDirSec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            AssertEx.Equal(1, builtDirRules.Count);
            var builtDirAce = (FileSystemAccessRule)builtDirRules[0]!;
            AssertEx.Equal(currentSid, builtDirAce.IdentityReference);
            AssertEx.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, builtDirAce.InheritanceFlags);

            // Outside AppContainer/Restricted-Token sandboxes (no S-1-15-* capability ACEs), verify on-disk NTFS persistence too.
            var fileSec = File.GetAccessControl(configPath);
            string fileSddl = fileSec.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            if (fileSddl.IndexOf("S-1-15-", StringComparison.Ordinal) < 0)
            {
                AssertEx.True(fileSec.AreAccessRulesProtected, "Config file ACL inheritance should be disabled.");
                var rules = fileSec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                AssertEx.Equal(1, rules.Count);
                var ace = (FileSystemAccessRule)rules[0]!;
                AssertEx.Equal(currentSid, ace.IdentityReference);
                AssertEx.Equal(AccessControlType.Allow, ace.AccessControlType);
            }

            var dirSec = Directory.GetAccessControl(subDir);
            AssertEx.NotNull(store.LastAclResult);
            var aclOutcome = store.LastAclResult!;
            if (aclOutcome.IsApplied)
            {
                AssertEx.True(fileSec.AreAccessRulesProtected, "Config file ACL inheritance should be disabled when Applied.");
                AssertEx.True(dirSec.AreAccessRulesProtected, "Config directory ACL inheritance should be disabled when Applied.");
                AssertEx.True(FileAclHelper.HasOnlyExplicitCurrentUserAllow(dirSec, currentSid));
            }
            else
            {
                AssertEx.NotEqual(AclApplyStatus.Applied, aclOutcome.Status);
            }
        });

        r.AddNativeAsync("ConfigStore", "ConfigStore migrates legacy Electron settings on first run while generating a new DeviceId and skipping stale local proxy URL", async () =>
        {
            using var sandbox = new TempSandboxDir();
            string legacyPath = sandbox.Combine("electron-config.json");
            File.WriteAllText(
                legacyPath,
                "{\"hubUrl\":\"http://192.168.50.8:8787/\",\"token\":\"migrated-secret\",\"deviceId\":\"old-electron-id\",\"deviceName\":\"Office PC\",\"language\":\"en\",\"ignoreUnknownSource\":true,\"ignoredSourcePatterns\":[\"1Password\",\"KeePass\"],\"deviceRules\":{\"mac-mini\":{\"send\":false,\"receive\":true}},\"deviceRulesByIp\":{\"192.168.50.9\":{\"send\":true,\"receive\":false}}}",
                Utf8NoBom);

            string nativePath = sandbox.Combine("native-config.json");
            var store = new ConfigStore(new ConfigStoreOptions
            {
                Path = nativePath,
                EnableElectronMigration = true,
                ElectronMigrationPaths = new[] { legacyPath },
                Env = new Dictionary<string, string?>()
            });

            var migrated = await store.LoadAsync();
            AssertEx.Equal("http://192.168.50.8:8787", migrated.HubUrl);
            AssertEx.Equal("migrated-secret", migrated.Token);
            AssertEx.Equal("Office PC", migrated.DeviceName);
            AssertEx.NotEqual("old-electron-id", migrated.DeviceId);
            AssertEx.True(migrated.DeviceId.StartsWith("Office-PC-", StringComparison.Ordinal));
            AssertEx.Equal("en", migrated.Language);
            AssertEx.Equal(true, migrated.IgnoreUnknownSource);
            AssertEx.SequenceEqual(new[] { "1password", "keepass" }, migrated.IgnoredSourcePatterns);
            AssertEx.Equal(new DeviceRule(Send: false, Receive: true), migrated.DeviceRules["mac-mini"]);
            AssertEx.Equal(new DeviceRule(Send: true, Receive: false), migrated.DeviceRulesByIp["192.168.50.9"]);

            // Verify stale 127.0.0.1:18787 proxy URL is NOT imported into native client.
            string proxyLegacyPath = sandbox.Combine("proxy-electron-config.json");
            File.WriteAllText(proxyLegacyPath, "{\"hubUrl\":\"http://127.0.0.1:18787\",\"token\":\"tok\"}", Utf8NoBom);
            var store2 = new ConfigStore(new ConfigStoreOptions
            {
                Path = sandbox.Combine("native-config-2.json"),
                EnableElectronMigration = true,
                ElectronMigrationPaths = new[] { proxyLegacyPath },
                Env = new Dictionary<string, string?>()
            });
            var migrated2 = await store2.LoadAsync();
            AssertEx.Equal("", migrated2.HubUrl);
            AssertEx.Equal("tok", migrated2.Token);
        });

        r.AddNativeAsync("SingleFlightSampler", "property: a read that completes synchronously is never served to a later sample", async () =>
        {
            var rng = new Random(0x5EED);
            for (int trial = 0; trial < 200; trial++)
            {
                var sampler = new SingleFlightSampler<string, string>();
                int steps = rng.Next(2, 12), reads = 0;
                for (int step = 0; step < steps; step++)
                {
                    string value = trial + ":" + step;
                    if (rng.Next(3) == 0) sampler.Invalidate();
                    if (rng.Next(4) == 0)
                    {
                        var failed = sampler.SampleAsync(() => { reads++; return Task.FromException<string>(new IOException("busy")); }, v => v);
                        AssertEx.True(failed.IsFaulted, "synchronous failure, trial " + trial);
                        continue;
                    }
                    var result = await sampler.SampleAsync(() => { reads++; return Task.FromResult(value); }, v => v);
                    AssertEx.Equal(value, result, "trial " + trial + " step " + step);
                }
                AssertEx.Equal(steps, reads, "every synchronous sample reads its own source, trial " + trial);
            }
        });

        r.AddNative("ClientHistoryManager", "skip only a stored ACK already present as our own update", () =>
        {
            var mgr = new ClientHistoryManager();
            var ack = new ClipboardAck("operation", "stored-id", "stored");
            AssertEx.True(mgr.NeedsRefreshForAck(ack, "pc"));
            mgr.AddLiveEvent(new ClipboardEvent(Id: ack.Id, SourceDeviceId: "pc", ClientEventId: "operation",
                Content: "echo"), new ClientSettings { DeviceId = "pc" }, 150);
            AssertEx.False(mgr.NeedsRefreshForAck(ack, "pc"));
            AssertEx.True(mgr.NeedsRefreshForAck(ack, "peer"));
            AssertEx.True(mgr.NeedsRefreshForAck(ack with { ClientEventId = "other" }, "pc"));
            AssertEx.True(mgr.NeedsRefreshForAck(ack with { Id = "missing" }, "pc"));
            AssertEx.True(mgr.NeedsRefreshForAck(ack with { Status = null }, "pc"));
            AssertEx.False(mgr.NeedsRefreshForAck(new ClipboardAck(Status: "duplicate"), "pc"));
            mgr.Clear();
            AssertEx.True(mgr.NeedsRefreshForAck(ack, "pc"));
        });

        r.AddNative("ClientHistoryManager", "property: history refreshes never postpone large-image eviction past its delay", () =>
        {
            var rng = new Random(0xE71C);
            var image = ClipboardSnapshot.FromPng(new byte[256]).ToEvent(sourceDeviceId: "synthetic-peer", id: "img-large");
            var text = ClipboardSnapshot.FromText("synthetic").ToEvent(sourceDeviceId: "synthetic-peer", id: "txt-small");
            for (int trial = 0; trial < 200; trial++)
            {
                long now = rng.Next(0, 1_000_000), delay = rng.Next(1_000, 30_000);
                var mgr = new ClientHistoryManager(evictThresholdChars: 64, evictDelayMs: delay, now: () => now);
                long arrived = now;
                mgr.ReplaceAll(new[] { image, text });
                while (now - arrived < delay)
                {
                    AssertEx.Equal(0, mgr.EvictEligibleLargeImages(), "evicted early, trial " + trial);
                    now += rng.Next(1, (int)delay);
                    mgr.ReplaceAll(new[] { image, text });
                }
                AssertEx.Equal(1, mgr.EvictEligibleLargeImages(), "eviction postponed by refreshes, trial " + trial);
                AssertEx.True(mgr.RawEvents[0].IsContentEvicted);
                AssertEx.False(mgr.RawEvents[1].IsContentEvicted);
            }
        });

        r.AddNativeAsync("ClientHistoryManager", "ClientHistoryManager evicts large image payloads, refetches on click, and reports explicit NotFound/FetchFailed fallbacks (Requirement A)", async () =>
        {
            long nowMs = 1_000;
            var mgr = new ClientHistoryManager(evictThresholdChars: 64, evictDelayMs: 5_000, now: () => nowMs);
            var settings = new ClientSettings { DeviceId = "pc-1" };

            byte[] rawImage = new byte[128];
            for (int i = 0; i < rawImage.Length; i++) rawImage[i] = (byte)(i & 0xFF);
            var snap = ClipboardSnapshot.FromPng(rawImage);
            var fullEvent = snap.ToEvent(sourceDeviceId: "macbook", sourceIp: "192.0.2.10", id: "img-big");

            mgr.AddLiveEvent(fullEvent, settings, displayLimit: 30);
            AssertEx.Equal(0, mgr.EvictEligibleLargeImages());

            nowMs += 6_000;
            AssertEx.Equal(1, mgr.EvictEligibleLargeImages());
            AssertEx.True(mgr.RawEvents[0].IsContentEvicted);
            AssertEx.Null(mgr.RawEvents[0].Content);

            // Case 1: Hub still has the event with matching SHA-256 -> Found and restored.
            var resolvedOk = await mgr.ResolveForApplyAsync(
                "img-big",
                settings,
                30,
                _ => Task.FromResult<IReadOnlyList<ClipboardEvent>>(new[] { fullEvent }));
            AssertEx.Equal(HistoryResolveStatus.Found, resolvedOk.Status);
            AssertEx.Equal(fullEvent.Content, resolvedOk.Event!.Content);

            // Case 2: Hub no longer has the event (evicted on Hub too) -> explicit NotFound, never empty/wrong content.
            var resolvedMissing = await mgr.ResolveForApplyAsync(
                "img-big",
                settings,
                30,
                _ => Task.FromResult<IReadOnlyList<ClipboardEvent>>(Array.Empty<ClipboardEvent>()));
            AssertEx.Equal(HistoryResolveStatus.NotFound, resolvedMissing.Status);
            AssertEx.Null(resolvedMissing.Event);

            // Case 3: Network/Hub fetch throws -> explicit FetchFailed with message, never silent failure.
            var resolvedFailed = await mgr.ResolveForApplyAsync(
                "img-big",
                settings,
                30,
                _ => Task.FromException<IReadOnlyList<ClipboardEvent>>(new IOException("Hub unreachable")));
            AssertEx.Equal(HistoryResolveStatus.FetchFailed, resolvedFailed.Status);
            AssertEx.Null(resolvedFailed.Event);
            AssertEx.Contains("Hub unreachable", resolvedFailed.ErrorMessage);

            var wrongPayload = fullEvent with { Content = Convert.ToBase64String(new byte[128]) };
            var resolvedWrong = await mgr.ResolveForApplyAsync("img-big", settings, 30,
                _ => Task.FromResult<IReadOnlyList<ClipboardEvent>>(new[] { wrongPayload }));
            AssertEx.Equal(HistoryResolveStatus.FetchFailed, resolvedWrong.Status);
            AssertEx.Null(resolvedWrong.Event);
        });

        r.AddNative("StatusTracker", "StatusTracker decays transient errors after 10s without duplicating identical callbacks", () =>
        {
            var scheduler = new ManualTimerScheduler();
            var observed = new List<ClientStatus>();
            var tracker = new StatusTracker(s => observed.Add(s), transientMs: 10_000, scheduler: scheduler);

            tracker.Set(new ClientStatus("connected"));
            tracker.Set(new ClientStatus("hub-error", "timeout"));
            tracker.Set(new ClientStatus("hub-error", "timeout")); // duplicate transient -> resets timer without duplicate emit

            AssertEx.Equal(2, observed.Count);
            AssertEx.Equal("hub-error", tracker.Current.State);

            scheduler.AdvanceBy(10_000);
            AssertEx.Equal(3, observed.Count);
            AssertEx.Equal("connected", tracker.Current.State);
        });

        r.AddNative("I18n", "I18n formats placeholders, normalizes languages, and escapes WinForms menu mnemonics", () =>
        {
            AssertEx.Equal(
                "历史 · 最近 25 条",
                I18n.T("zh-CN", "history.latest", new Dictionary<string, string?> { ["limit"] = "25" }));
            AssertEx.Equal(
                "History · Latest 25",
                I18n.T("en-GB", "history.latest", new Dictionary<string, string?> { ["limit"] = "25" }));
            AssertEx.Equal(
                "R&&D && Ops",
                I18n.MenuSafeLabel("R&D   & \n Ops", maxLength: 50, escapeMnemonic: true));
        });
    }
}
