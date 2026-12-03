using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClipboardSync.Core;

public sealed record ClientSettings
{
    public const string DefaultHubUrl = "";
    public const int DefaultMaxSendBytes = 33_554_432;
    public const int DefaultHistoryDisplayLimit = 30;

    public string HubUrl { get; init; } = DefaultHubUrl;
    public string Token { get; init; } = string.Empty;
    public string DeviceId { get; init; } = "device";
    public string DeviceName { get; init; } = "device";
    public bool AutoLaunch { get; init; } = true;
    public bool PauseSend { get; init; }
    public bool PauseReceive { get; init; }
    public bool HistoryAlwaysOnTop { get; init; } = true;
    public int HistoryDisplayLimit { get; init; } = DefaultHistoryDisplayLimit;
    public string Language { get; init; } = I18n.DefaultLanguage;
    public bool IgnoreUnknownSource { get; init; }
    public IReadOnlyList<string> IgnoredSourcePatterns { get; init; } = Array.Empty<string>();
    public int MaxSendBytes { get; init; } = DefaultMaxSendBytes;
    public IReadOnlyDictionary<string, DeviceRule> DeviceRules { get; init; } = new Dictionary<string, DeviceRule>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, DeviceRule> DeviceRulesByIp { get; init; } = new Dictionary<string, DeviceRule>(StringComparer.Ordinal);
    public bool? ForceHubUrl { get; init; }

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        obj.Set("hubUrl", JsonValue.FromString(HubUrl));
        obj.Set("token", JsonValue.FromString(Token));
        obj.Set("deviceId", JsonValue.FromString(DeviceId));
        obj.Set("deviceName", JsonValue.FromString(DeviceName));
        obj.Set("autoLaunch", JsonValue.FromBool(AutoLaunch));
        obj.Set("pauseSend", JsonValue.FromBool(PauseSend));
        obj.Set("pauseReceive", JsonValue.FromBool(PauseReceive));
        obj.Set("historyAlwaysOnTop", JsonValue.FromBool(HistoryAlwaysOnTop));
        obj.Set("historyDisplayLimit", JsonValue.FromNumber(HistoryDisplayLimit));
        obj.Set("language", JsonValue.FromString(Language));
        obj.Set("ignoreUnknownSource", JsonValue.FromBool(IgnoreUnknownSource));
        var patterns = new List<JsonValue>(IgnoredSourcePatterns.Count);
        for (int i = 0; i < IgnoredSourcePatterns.Count; i++)
        {
            patterns.Add(JsonValue.FromString(IgnoredSourcePatterns[i]));
        }
        obj.Set("ignoredSourcePatterns", JsonValue.FromArray(patterns));
        obj.Set("maxSendBytes", JsonValue.FromNumber(MaxSendBytes));
        obj.Set("deviceRules", JsonValue.FromObject(RulesToJson(DeviceRules)));
        obj.Set("deviceRulesByIp", JsonValue.FromObject(RulesToJson(DeviceRulesByIp)));
        if (ForceHubUrl.HasValue)
        {
            obj.Set("forceHubUrl", JsonValue.FromBool(ForceHubUrl.Value));
        }
        return obj;
    }

    internal static JsonObject RulesToJson(IReadOnlyDictionary<string, DeviceRule>? rules)
    {
        var obj = new JsonObject();
        if (rules != null)
        {
            foreach (var kv in rules)
            {
                if (kv.Value != null)
                {
                    obj.Set(kv.Key, JsonValue.FromObject(kv.Value.ToJson()));
                }
            }
        }
        return obj;
    }

    internal static Dictionary<string, DeviceRule> ParseRules(JsonObject? obj)
    {
        var result = new Dictionary<string, DeviceRule>(StringComparer.Ordinal);
        if (obj == null)
        {
            return result;
        }
        foreach (var kv in obj.Entries)
        {
            var rule = DeviceRule.FromJson(kv.Value);
            if (rule != null)
            {
                result[kv.Key] = rule;
            }
        }
        return result;
    }
}

public sealed class SettingsPatch
{
    public Optional<string> HubUrl { get; set; }
    public Optional<string?> Token { get; set; }
    public Optional<string> DeviceId { get; set; }
    public Optional<string> DeviceName { get; set; }
    public Optional<bool> AutoLaunch { get; set; }
    public Optional<bool> PauseSend { get; set; }
    public Optional<bool> PauseReceive { get; set; }
    public Optional<bool> HistoryAlwaysOnTop { get; set; }
    public Optional<object?> HistoryDisplayLimit { get; set; }
    public Optional<string> Language { get; set; }
    public Optional<bool> IgnoreUnknownSource { get; set; }
    public Optional<IReadOnlyList<string>> IgnoredSourcePatterns { get; set; }
    public Optional<string> IgnoredSourcePatternsText { get; set; }
    public Optional<int?> MaxSendBytes { get; set; }
    public Optional<IReadOnlyDictionary<string, DeviceRule>> DeviceRules { get; set; }
    public Optional<IReadOnlyDictionary<string, DeviceRule>> DeviceRulesByIp { get; set; }

    public SettingsPatch Clone()
    {
        var copy = (SettingsPatch)MemberwiseClone();
        if (IgnoredSourcePatterns.HasValue && IgnoredSourcePatterns.Value != null)
            copy.IgnoredSourcePatterns = new List<string>(IgnoredSourcePatterns.Value);
        if (DeviceRules.HasValue && DeviceRules.Value != null)
            copy.DeviceRules = ClipboardPolicy.CloneRules(DeviceRules.Value);
        if (DeviceRulesByIp.HasValue && DeviceRulesByIp.Value != null)
            copy.DeviceRulesByIp = ClipboardPolicy.CloneRules(DeviceRulesByIp.Value);
        return copy;
    }

    public bool ChangesSyncPolicy =>
        PauseSend.HasValue
        || PauseReceive.HasValue
        || DeviceRules.HasValue
        || DeviceRulesByIp.HasValue
        || IgnoreUnknownSource.HasValue
        || IgnoredSourcePatterns.HasValue
        || IgnoredSourcePatternsText.HasValue
        || MaxSendBytes.HasValue
        || HubUrl.HasValue
        || Token.HasValue
        || DeviceId.HasValue;
}

public readonly struct Optional<T>
{
    public Optional(T value)
    {
        HasValue = true;
        Value = value;
    }

    public bool HasValue { get; }
    public T Value { get; }

    public static implicit operator Optional<T>(T value) => new(value);
}

public enum AclApplyStatus
{
    Applied,
    DegradedUnsupportedFileSystem,
    DegradedAccessDenied,
    DegradedUnverified
}

public sealed record FileAclResult(AclApplyStatus Status, string? Detail = null)
{
    public bool IsApplied => Status == AclApplyStatus.Applied;
}

public interface IFileAclService
{
    FileAclResult RestrictDirectoryToCurrentUser(string directoryPath);
    FileStream CreateRestrictedWriteStream(string filePath, out FileAclResult creationAclResult);
    FileAclResult RestrictFileToCurrentUser(string filePath);
}

public sealed class WindowsFileAclService : IFileAclService
{
    public static readonly WindowsFileAclService Instance = new();

    public FileAclResult RestrictDirectoryToCurrentUser(string directoryPath)
    {
        var sid = WindowsIdentity.GetCurrent().User;
        if (sid == null)
        {
            return new FileAclResult(AclApplyStatus.DegradedUnverified, "Current WindowsIdentity has no user SID.");
        }

        var security = FileAclHelper.BuildRestrictedDirectorySecurity(sid);
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                Directory.CreateDirectory(directoryPath, security);
            }
            var initial = Directory.GetAccessControl(directoryPath);
            if (initial.AreAccessRulesProtected && FileAclHelper.HasOnlyExplicitCurrentUserAllow(initial, sid))
            {
                return new FileAclResult(AclApplyStatus.Applied);
            }

            Directory.SetAccessControl(directoryPath, security);
            var verify = Directory.GetAccessControl(directoryPath);
            if (!verify.AreAccessRulesProtected || !FileAclHelper.HasOnlyExplicitCurrentUserAllow(verify, sid))
            {
                return new FileAclResult(AclApplyStatus.DegradedUnverified, "Directory DACL protection was not retained by OS/sandbox.");
            }
            return new FileAclResult(AclApplyStatus.Applied);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is PrivilegeNotHeldException)
        {
            if (!Directory.Exists(directoryPath))
            {
                Directory.CreateDirectory(directoryPath);
            }
            return new FileAclResult(AclApplyStatus.DegradedAccessDenied, ex.Message);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException || ex is NotSupportedException || ex is InvalidOperationException)
        {
            if (!Directory.Exists(directoryPath))
            {
                Directory.CreateDirectory(directoryPath);
            }
            return new FileAclResult(AclApplyStatus.DegradedUnsupportedFileSystem, ex.Message);
        }
    }

    public FileStream CreateRestrictedWriteStream(string filePath, out FileAclResult creationAclResult)
    {
        var sid = WindowsIdentity.GetCurrent().User;
        if (sid != null)
        {
            var security = FileAclHelper.BuildRestrictedFileSecurity(sid);
            try
            {
                var stream = new FileStream(
                    filePath,
                    FileMode.Create,
                    FileSystemRights.FullControl,
                    FileShare.None,
                    4096,
                    FileOptions.None,
                    security);
                creationAclResult = new FileAclResult(AclApplyStatus.Applied);
                return stream;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is PrivilegeNotHeldException)
            {
                creationAclResult = new FileAclResult(AclApplyStatus.DegradedAccessDenied, ex.Message);
                return new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException || ex is NotSupportedException || ex is InvalidOperationException || ex is ArgumentException)
            {
                creationAclResult = new FileAclResult(AclApplyStatus.DegradedUnsupportedFileSystem, ex.Message);
                return new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            }
        }

        creationAclResult = new FileAclResult(AclApplyStatus.DegradedUnverified, "Current WindowsIdentity has no user SID.");
        return new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
    }

    public FileAclResult RestrictFileToCurrentUser(string filePath)
    {
        var sid = WindowsIdentity.GetCurrent().User;
        if (sid == null)
        {
            return new FileAclResult(AclApplyStatus.DegradedUnverified, "Current WindowsIdentity has no user SID.");
        }
        if (!File.Exists(filePath))
        {
            return new FileAclResult(AclApplyStatus.DegradedUnverified, "Target file does not exist.");
        }

        var security = FileAclHelper.BuildRestrictedFileSecurity(sid);
        try
        {
            var initial = File.GetAccessControl(filePath);
            if (initial.AreAccessRulesProtected && FileAclHelper.HasOnlyExplicitCurrentUserAllow(initial, sid))
            {
                return new FileAclResult(AclApplyStatus.Applied);
            }

            File.SetAccessControl(filePath, security);
            var verify = File.GetAccessControl(filePath);
            if (!verify.AreAccessRulesProtected || !FileAclHelper.HasOnlyExplicitCurrentUserAllow(verify, sid))
            {
                return new FileAclResult(AclApplyStatus.DegradedUnverified, "File DACL protection was not retained by OS/sandbox.");
            }
            return new FileAclResult(AclApplyStatus.Applied);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is PrivilegeNotHeldException)
        {
            return new FileAclResult(AclApplyStatus.DegradedAccessDenied, ex.Message);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException || ex is NotSupportedException || ex is InvalidOperationException)
        {
            return new FileAclResult(AclApplyStatus.DegradedUnsupportedFileSystem, ex.Message);
        }
    }
}

public static class FileAclHelper
{
    public static DirectorySecurity BuildRestrictedDirectorySecurity(SecurityIdentifier sid)
    {
        if (sid == null) throw new ArgumentNullException(nameof(sid));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    public static FileSecurity BuildRestrictedFileSecurity(SecurityIdentifier sid)
    {
        if (sid == null) throw new ArgumentNullException(nameof(sid));
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    public static bool HasOnlyExplicitCurrentUserAllow(CommonObjectSecurity security, SecurityIdentifier expectedSid)
    {
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (rules.Count != 1)
        {
            return false;
        }
        var ace = (FileSystemAccessRule)rules[0]!;
        return Equals(ace.IdentityReference, expectedSid)
            && ace.AccessControlType == AccessControlType.Allow
            && (ace.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl;
    }

    public static FileAclResult RestrictDirectoryToCurrentUser(string directoryPath) =>
        WindowsFileAclService.Instance.RestrictDirectoryToCurrentUser(directoryPath);

    public static FileAclResult RestrictFileToCurrentUser(string filePath) =>
        WindowsFileAclService.Instance.RestrictFileToCurrentUser(filePath);
}

public sealed class ConfigStoreOptions
{
    public string? Path { get; init; }
    public IReadOnlyList<string>? BootstrapPaths { get; init; }
    public IReadOnlyList<string>? ElectronMigrationPaths { get; init; }
    public IReadOnlyDictionary<string, string?>? Env { get; init; }
    public string? HostName { get; init; }
    public Func<long>? Now { get; init; }
    public bool EnableElectronMigration { get; init; }
    public IFileAclService? AclService { get; init; }
    public Action<FileAclResult>? OnAclFallback { get; init; }
}

/// <summary>
/// Port of src/client/config-store.js and ElectronConfigImporter.
/// </summary>
public sealed class ConfigStore
{
    private static readonly Regex PositiveIntRegex = new(@"^[1-9]\d*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _path;
    private readonly IReadOnlyList<string> _bootstrapPaths;
    private readonly IReadOnlyList<string> _electronMigrationPaths;
    private readonly bool _enableElectronMigration;
    private readonly Func<long> _now;
    private readonly IFileAclService _aclService;
    private readonly Action<FileAclResult>? _onAclFallback;
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private ClientSettings _settings;
    private bool _createdOnLoad;
    private string? _persistedContent;
    private FileAclResult? _lastAclResult;
    private bool _reportedAclFallback;

    public ConfigStore(ConfigStoreOptions? options = null)
    {
        options ??= new ConfigStoreOptions();
        _path = options.Path ?? DefaultNativeConfigPath();
        _bootstrapPaths = options.BootstrapPaths ?? Array.Empty<string>();
        _electronMigrationPaths = options.ElectronMigrationPaths ?? Array.Empty<string>();
        _enableElectronMigration = options.EnableElectronMigration;
        _now = options.Now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _aclService = options.AclService ?? WindowsFileAclService.Instance;
        _onAclFallback = options.OnAclFallback;
        _settings = DefaultClientSettings(options.Env, options.HostName);
    }

    public string FilePath => _path;
    public bool WasCreatedOnLoad => _createdOnLoad;
    public FileAclResult? LastAclResult => _lastAclResult;
    public bool HasAclFallback => _reportedAclFallback;
    public Func<ClientSettings, Task>? SaveOverride { get; set; }

    public ClientSettings Get() => _settings;

    public static string DefaultNativeConfigPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return System.IO.Path.Combine(appData, "ClipboardSync-Native", "config.json");
    }

    public static IReadOnlyList<string> DefaultBootstrapPaths(string baseDir) => new[]
    {
        System.IO.Path.Combine(baseDir, "clipboard-sync.config.json"),
        System.IO.Path.Combine(baseDir, "resources", "clipboard-sync.config.json"),
        System.IO.Path.Combine(baseDir, ".client-bootstrap.json")
    };

    public static IReadOnlyList<string> DefaultElectronMigrationPaths(string appDataDir) => new[]
    {
        System.IO.Path.Combine(appDataDir, "Clipboard Sync", "config.json"),
        System.IO.Path.Combine(appDataDir, "clipboard-hub", "config.json"),
        System.IO.Path.Combine(appDataDir, "ClipboardSync", "config.json")
    };

    public static int NormalizeHistoryDisplayLimit(object? value, int fallback = ClientSettings.DefaultHistoryDisplayLimit)
    {
        if (value == null)
        {
            return fallback;
        }
        string raw = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        if (raw.Length == 0 || !PositiveIntRegex.IsMatch(raw))
        {
            return fallback;
        }
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
        {
            return fallback;
        }
        return parsed;
    }

    public static ClientSettings DefaultClientSettings(
        IReadOnlyDictionary<string, string?>? env = null,
        string? hostNameOverride = null)
    {
        string? GetEnv(string key) =>
            env != null ? (env.TryGetValue(key, out var v) ? v : null) : Environment.GetEnvironmentVariable(key);

        string hostname = !string.IsNullOrWhiteSpace(hostNameOverride) ? hostNameOverride! : Environment.MachineName;
        string? rawDeviceName = GetEnv("CLIPBOARD_CLIENT_DEVICE_NAME");
        string deviceName = string.IsNullOrEmpty(rawDeviceName) ? hostname : rawDeviceName!;
        string? explicitId = GetEnv("CLIPBOARD_CLIENT_DEVICE_ID");
        string deviceId = !string.IsNullOrEmpty(explicitId)
            ? DeviceIdentity.SanitizeId(explicitId)
            : DeviceIdentity.RandomIdFor(deviceName);

        return new ClientSettings
        {
            HubUrl = GetEnv("CLIPBOARD_CLIENT_HUB_URL") ?? ClientSettings.DefaultHubUrl,
            Token = GetEnv("CLIPBOARD_CLIENT_TOKEN") ?? string.Empty,
            DeviceId = DeviceIdentity.SanitizeId(deviceId),
            DeviceName = deviceName,
            AutoLaunch = true,
            PauseSend = false,
            PauseReceive = false,
            HistoryAlwaysOnTop = true,
            HistoryDisplayLimit = NormalizeHistoryDisplayLimit(GetEnv("CLIPBOARD_CLIENT_HISTORY_DISPLAY_LIMIT")),
            Language = I18n.NormalizeLanguage(GetEnv("CLIPBOARD_CLIENT_LANGUAGE")),
            IgnoreUnknownSource = false,
            IgnoredSourcePatterns = SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(GetEnv("CLIPBOARD_CLIENT_IGNORED_SOURCES") ?? string.Empty),
            MaxSendBytes = ClientSettings.DefaultMaxSendBytes,
            DeviceRules = new Dictionary<string, DeviceRule>(StringComparer.Ordinal),
            DeviceRulesByIp = new Dictionary<string, DeviceRule>(StringComparer.Ordinal)
        };
    }

    public async Task<ClientSettings> LoadAsync()
    {
        var bootstrap = LoadBootstrapObject();
        string? bootstrapHubUrl = bootstrap.GetStringOrNull("hubUrl");
        bool forceBootstrapHubUrl = bootstrap.GetBoolOrNull("forceHubUrl") == true && !string.IsNullOrEmpty(bootstrapHubUrl);
        bool publicPackage = bootstrap.GetBoolOrNull("publicPackage") == true;
        string? bootstrapToken = bootstrap.GetStringOrNull("token");
        bool shouldSave = false;

        _settings = ApplyJsonOverlay(_settings, bootstrap, isBootstrap: true);

        bool loadedUserConfig = false;
        if (File.Exists(_path))
        {
            try
            {
                string content = File.ReadAllText(_path, Utf8NoBom);
                var parsed = JsonLite.ParseObject(content);
                _settings = ApplyJsonOverlay(_settings, parsed, isBootstrap: false);
                if (forceBootstrapHubUrl)
                {
                    _settings = _settings with { HubUrl = bootstrapHubUrl! };
                }
                if (publicPackage && _settings.ForceHubUrl == true)
                {
                    if (IsStaleMacLocalProxyUrl(_settings.HubUrl))
                    {
                        _settings = _settings with { HubUrl = bootstrapHubUrl ?? ClientSettings.DefaultHubUrl };
                    }
                    _settings = _settings with { ForceHubUrl = null };
                    shouldSave = true;
                }
                loadedUserConfig = true;
            }
            catch (Exception ex) when (ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
            {
                BackupCorruptConfig();
            }
        }

        _createdOnLoad = !loadedUserConfig;

        if (_createdOnLoad && _enableElectronMigration)
        {
            var migrated = TryMigrateFromElectron(_settings, _electronMigrationPaths);
            if (migrated != null)
            {
                _settings = migrated;
                shouldSave = true;
            }
        }

        _settings = _settings with
        {
            IgnoredSourcePatterns = SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(_settings.IgnoredSourcePatterns),
            HistoryDisplayLimit = NormalizeHistoryDisplayLimit(_settings.HistoryDisplayLimit),
            Language = I18n.NormalizeLanguage(_settings.Language)
        };

        if (!loadedUserConfig || !string.IsNullOrEmpty(bootstrapToken) || shouldSave)
        {
            await SaveAsync(_settings).ConfigureAwait(false);
        }
        else
        {
            // Tighten existing user config file DACL on load even when no content rewrite is needed.
            RecordAclOutcome(_aclService.RestrictFileToCurrentUser(_path));
        }

        return _settings;
    }

    public async Task<bool> UpdateHistoryDisplayLimitAsync(object? value)
    {
        int previous = 0;
        var updated = await UpdateAsync(current =>
        {
            previous = current.HistoryDisplayLimit;
            return new SettingsPatch { HistoryDisplayLimit = new Optional<object?>(value) };
        }).ConfigureAwait(false);
        return previous != updated.HistoryDisplayLimit;
    }

    public Task<ClientSettings> UpdateAsync(SettingsPatch patch)
    {
        if (patch == null) throw new ArgumentNullException(nameof(patch));
        var snapshot = patch.Clone();
        return UpdateAsync(_ => snapshot);
    }

    public async Task<ClientSettings> UpdateAsync(Func<ClientSettings, SettingsPatch> mutator)
    {
        if (mutator == null) throw new ArgumentNullException(nameof(mutator));
        await _updateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var patch = mutator(_settings);
            var next = BuildPatchedSettings(_settings, patch);
            await SaveAsync(next).ConfigureAwait(false);
            _settings = next;
            return _settings;
        }
        finally
        {
            _updateGate.Release();
        }
    }

    public async Task SaveAsync(ClientSettings? settings = null)
    {
        var target = settings ?? _settings;
        if (SaveOverride != null)
        {
            await SaveOverride(target).ConfigureAwait(false);
            return;
        }

        string content = JsonLite.SerializeObject(target.ToJson(), indented: true) + "\n";
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (string.Equals(content, _persistedContent, StringComparison.Ordinal))
            {
                return;
            }

            string? dir = System.IO.Path.GetDirectoryName(_path);
            FileAclResult? dirAcl = null;
            if (!string.IsNullOrEmpty(dir))
            {
                dirAcl = _aclService.RestrictDirectoryToCurrentUser(dir!);
            }

            string tempPath = _path + ".tmp";
            FileAclResult tempCreationAcl;
            using (var fs = _aclService.CreateRestrictedWriteStream(tempPath, out tempCreationAcl))
            {
                byte[] bytes = Utf8NoBom.GetBytes(content);
                await fs.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
            if (!tempCreationAcl.IsApplied)
            {
                _aclService.RestrictFileToCurrentUser(tempPath);
            }

            if (File.Exists(_path))
            {
                File.Replace(tempPath, _path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, _path);
            }
            var finalFileAcl = _aclService.RestrictFileToCurrentUser(_path);
            RecordAclOutcome(
                !finalFileAcl.IsApplied ? finalFileAcl
                : (dirAcl != null && !dirAcl.IsApplied) ? dirAcl
                : finalFileAcl);
            _persistedContent = content;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public static ClientSettings? TryMigrateFromElectron(
        ClientSettings baseSettings,
        IReadOnlyList<string> candidatePaths)
    {
        if (candidatePaths == null || candidatePaths.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < candidatePaths.Count; i++)
        {
            string candidate = candidatePaths[i];
            if (!File.Exists(candidate)) continue;
            try
            {
                string raw = File.ReadAllText(candidate, Utf8NoBom);
                var obj = JsonLite.ParseObject(raw);
                return MergeElectronObject(baseSettings, obj);
            }
            catch
            {
                // Skip unreadable or corrupt legacy config and try next fallback.
            }
        }
        return null;
    }

    public static ClientSettings MergeElectronObject(ClientSettings baseSettings, JsonObject obj)
    {
        var next = baseSettings;

        string? rawHubUrl = obj.GetStringOrNull("hubUrl");
        if (!string.IsNullOrWhiteSpace(rawHubUrl) && !IsStaleMacLocalProxyUrl(rawHubUrl!))
        {
            try
            {
                next = next with { HubUrl = HubEndpoints.NormalizeHubUrl(rawHubUrl) };
            }
            catch
            {
                // Ignore invalid legacy hubUrl.
            }
        }

        string? rawToken = obj.GetStringOrNull("token");
        if (!string.IsNullOrEmpty(rawToken))
        {
            next = next with { Token = rawToken! };
        }

        string? rawName = obj.GetStringOrNull("deviceName");
        if (!string.IsNullOrEmpty(rawName))
        {
            string cleanedName = DeviceIdentity.SanitizeName(rawName);
            if (cleanedName.Length > 0)
            {
                // Keep a freshly generated native DeviceId, never reusing the legacy Electron DeviceId.
                next = next with
                {
                    DeviceName = cleanedName,
                    DeviceId = DeviceIdentity.RandomIdFor(cleanedName)
                };
            }
        }

        if (obj.GetStringOrNull("language") is string lang)
        {
            next = next with { Language = I18n.NormalizeLanguage(lang) };
        }
        if (obj.GetBoolOrNull("pauseSend") is bool pauseSend)
        {
            next = next with { PauseSend = pauseSend };
        }
        if (obj.GetBoolOrNull("pauseReceive") is bool pauseReceive)
        {
            next = next with { PauseReceive = pauseReceive };
        }
        if (obj.GetBoolOrNull("autoLaunch") is bool autoLaunch)
        {
            next = next with { AutoLaunch = autoLaunch };
        }
        if (obj.GetBoolOrNull("historyAlwaysOnTop") is bool top)
        {
            next = next with { HistoryAlwaysOnTop = top };
        }
        if (obj.GetIntOrNull("historyDisplayLimit") is int limit && limit > 0)
        {
            next = next with { HistoryDisplayLimit = limit };
        }
        if (obj.GetIntOrNull("maxSendBytes") is int maxBytes && maxBytes > 0)
        {
            next = next with { MaxSendBytes = maxBytes };
        }
        if (obj.GetBoolOrNull("ignoreUnknownSource") is bool ignoreUnknown)
        {
            next = next with { IgnoreUnknownSource = ignoreUnknown };
        }
        if (obj.TryGetValue("ignoredSourcePatterns", out var patternsVal))
        {
            next = next with { IgnoredSourcePatterns = ExtractPatterns(patternsVal) };
        }
        if (obj.GetObjectOrNull("deviceRules") is JsonObject rulesObj)
        {
            next = next with { DeviceRules = ClientSettings.ParseRules(rulesObj) };
        }
        if (obj.GetObjectOrNull("deviceRulesByIp") is JsonObject rulesByIpObj)
        {
            next = next with { DeviceRulesByIp = ClientSettings.ParseRules(rulesByIpObj) };
        }

        return next;
    }

    private void BackupCorruptConfig()
    {
        string backupPath = $"{_path}.broken-{_now()}";
        try
        {
            if (File.Exists(_path))
            {
                File.Move(_path, backupPath);
                RecordAclOutcome(_aclService.RestrictFileToCurrentUser(backupPath));
            }
        }
        catch (FileNotFoundException)
        {
        }
    }

    private void RecordAclOutcome(FileAclResult result)
    {
        _lastAclResult = result;
        if (!result.IsApplied && !_reportedAclFallback)
        {
            _reportedAclFallback = true;
            try { _onAclFallback?.Invoke(result); } catch { }
        }
    }

    private JsonObject LoadBootstrapObject()
    {
        for (int i = 0; i < _bootstrapPaths.Count; i++)
        {
            string bp = _bootstrapPaths[i];
            if (!File.Exists(bp)) continue;
            string raw = File.ReadAllText(bp, Utf8NoBom);
            return JsonLite.ParseObject(raw);
        }
        return new JsonObject();
    }

    private static ClientSettings ApplyJsonOverlay(ClientSettings current, JsonObject overlay, bool isBootstrap)
    {
        string hubUrl = overlay.TryGetValue("hubUrl", out var hubVal) && hubVal.Kind == JsonKind.String
            ? hubVal.AsString()
            : current.HubUrl;

        string? parsedToken = overlay.GetStringOrNull("token");
        string token = isBootstrap
            ? (parsedToken ?? current.Token)
            : (!string.IsNullOrEmpty(parsedToken) ? parsedToken! : current.Token);

        string deviceId = overlay.GetStringOrNull("deviceId") is string id && id.Length > 0
            ? DeviceIdentity.SanitizeId(id)
            : current.DeviceId;

        string deviceName = overlay.GetStringOrNull("deviceName") is string name && name.Length > 0
            ? name
            : current.DeviceName;

        bool autoLaunch = overlay.GetBoolOrNull("autoLaunch") ?? current.AutoLaunch;
        bool pauseSend = overlay.GetBoolOrNull("pauseSend") ?? current.PauseSend;
        bool pauseReceive = overlay.GetBoolOrNull("pauseReceive") ?? current.PauseReceive;
        bool historyTop = overlay.GetBoolOrNull("historyAlwaysOnTop") ?? current.HistoryAlwaysOnTop;

        object? limitRaw = overlay.TryGetValue("historyDisplayLimit", out var limVal)
            ? (limVal.Kind == JsonKind.Number ? limVal.RawNumber() : limVal.Kind == JsonKind.String ? limVal.AsString() : null)
            : null;
        int limit = limitRaw != null
            ? NormalizeHistoryDisplayLimit(limitRaw, current.HistoryDisplayLimit)
            : current.HistoryDisplayLimit;

        string language = overlay.GetStringOrNull("language") is string lang
            ? I18n.NormalizeLanguage(lang)
            : current.Language;

        bool ignoreUnknown = overlay.GetBoolOrNull("ignoreUnknownSource") ?? current.IgnoreUnknownSource;
        IReadOnlyList<string> patterns = overlay.TryGetValue("ignoredSourcePatterns", out var patVal)
            ? ExtractPatterns(patVal)
            : current.IgnoredSourcePatterns;

        int maxSendBytes = overlay.GetIntOrNull("maxSendBytes") is int mb && mb > 0
            ? mb
            : current.MaxSendBytes;

        var rules = overlay.GetObjectOrNull("deviceRules") is JsonObject ro
            ? ClientSettings.ParseRules(ro)
            : (isBootstrap ? ClipboardPolicy.CloneRules(current.DeviceRules) : new Dictionary<string, DeviceRule>(StringComparer.Ordinal));

        var rulesByIp = overlay.GetObjectOrNull("deviceRulesByIp") is JsonObject rbo
            ? ClientSettings.ParseRules(rbo)
            : (isBootstrap ? ClipboardPolicy.CloneRules(current.DeviceRulesByIp) : new Dictionary<string, DeviceRule>(StringComparer.Ordinal));

        bool? forceHubUrl = overlay.TryGetValue("forceHubUrl", out var forceVal) && forceVal.Kind == JsonKind.Boolean
            ? forceVal.AsBoolean()
            : (isBootstrap ? current.ForceHubUrl : current.ForceHubUrl);

        if (!isBootstrap && !overlay.ContainsKey("forceHubUrl"))
        {
            // Only keep forceHubUrl on user config if explicitly persisted in user config or forced by bootstrap.
            forceHubUrl = overlay.GetBoolOrNull("forceHubUrl");
        }

        return current with
        {
            HubUrl = hubUrl,
            Token = token,
            DeviceId = deviceId,
            DeviceName = deviceName,
            AutoLaunch = autoLaunch,
            PauseSend = pauseSend,
            PauseReceive = pauseReceive,
            HistoryAlwaysOnTop = historyTop,
            HistoryDisplayLimit = limit,
            Language = language,
            IgnoreUnknownSource = ignoreUnknown,
            IgnoredSourcePatterns = patterns,
            MaxSendBytes = maxSendBytes,
            DeviceRules = rules,
            DeviceRulesByIp = rulesByIp,
            ForceHubUrl = forceHubUrl
        };
    }

    private static ClientSettings BuildPatchedSettings(ClientSettings current, SettingsPatch patch)
    {
        IReadOnlyList<string> patterns = current.IgnoredSourcePatterns;
        if (patch.IgnoredSourcePatterns.HasValue)
        {
            patterns = SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(patch.IgnoredSourcePatterns.Value);
        }
        else if (patch.IgnoredSourcePatternsText.HasValue)
        {
            patterns = SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(patch.IgnoredSourcePatternsText.Value);
        }

        int displayLimit = patch.HistoryDisplayLimit.HasValue
            ? NormalizeHistoryDisplayLimit(patch.HistoryDisplayLimit.Value, current.HistoryDisplayLimit)
            : current.HistoryDisplayLimit;

        string language = patch.Language.HasValue
            ? I18n.NormalizeLanguage(patch.Language.Value)
            : current.Language;

        string token = patch.Token.HasValue
            ? (patch.Token.Value ?? current.Token)
            : current.Token;

        int maxSendBytes = patch.MaxSendBytes.HasValue && patch.MaxSendBytes.Value.HasValue
            ? patch.MaxSendBytes.Value.Value
            : current.MaxSendBytes;

        var rules = patch.DeviceRules.HasValue && patch.DeviceRules.Value != null
            ? ClipboardPolicy.CloneRules(patch.DeviceRules.Value)
            : ClipboardPolicy.CloneRules(current.DeviceRules);

        var rulesByIp = patch.DeviceRulesByIp.HasValue && patch.DeviceRulesByIp.Value != null
            ? ClipboardPolicy.CloneRules(patch.DeviceRulesByIp.Value)
            : ClipboardPolicy.CloneRules(current.DeviceRulesByIp);

        return current with
        {
            HubUrl = patch.HubUrl.HasValue ? patch.HubUrl.Value : current.HubUrl,
            Token = token,
            DeviceId = patch.DeviceId.HasValue ? patch.DeviceId.Value : current.DeviceId,
            DeviceName = patch.DeviceName.HasValue ? patch.DeviceName.Value : current.DeviceName,
            AutoLaunch = patch.AutoLaunch.HasValue ? patch.AutoLaunch.Value : current.AutoLaunch,
            PauseSend = patch.PauseSend.HasValue ? patch.PauseSend.Value : current.PauseSend,
            PauseReceive = patch.PauseReceive.HasValue ? patch.PauseReceive.Value : current.PauseReceive,
            HistoryAlwaysOnTop = patch.HistoryAlwaysOnTop.HasValue ? patch.HistoryAlwaysOnTop.Value : current.HistoryAlwaysOnTop,
            HistoryDisplayLimit = displayLimit,
            Language = language,
            IgnoreUnknownSource = patch.IgnoreUnknownSource.HasValue ? patch.IgnoreUnknownSource.Value : current.IgnoreUnknownSource,
            IgnoredSourcePatterns = patterns,
            MaxSendBytes = maxSendBytes,
            DeviceRules = rules,
            DeviceRulesByIp = rulesByIp
        };
    }

    private static List<string> ExtractPatterns(JsonValue val)
    {
        if (val.Kind == JsonKind.String)
        {
            return SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(val.AsString());
        }
        if (val.Kind == JsonKind.Array)
        {
            var arr = val.AsArray();
            var raw = new List<string?>(arr.Count);
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i].Kind == JsonKind.String) raw.Add(arr[i].AsString());
            }
            return SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(raw);
        }
        return new List<string>();
    }

    public static bool IsStaleMacLocalProxyUrl(string? value)
    {
        if (string.IsNullOrEmpty(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (uri.Port != 18787)
        {
            return false;
        }
        string host = uri.Host.ToLowerInvariant();
        return host is "127.0.0.1" or "localhost" or "::1" or "[::1]";
    }
}

public sealed record SettingsUpdateResult(
    ClientSettings Settings,
    ClientStatus Status,
    bool SettingsSaved);

/// <summary>
/// Port of electron-main.js settings / rule update orchestration.
/// Serializes updates, validates Hub URLs, coordinates SyncService policy &amp; Hub restarts.
/// </summary>
public sealed class ClientSettingsCoordinator
{
    private readonly ConfigStore _configStore;
    private readonly Func<IHubClient?> _hubProvider;
    private readonly Func<ClipboardSyncService?> _syncProvider;
    private readonly Func<IReadOnlyList<Device>> _devicesProvider;
    private readonly HistoryRefreshController _historyRefresh;
    private readonly Action<ClientStatus> _setStatus;
    private readonly Func<ClientStatus> _getStatus;
    private readonly Action _onClearHistoryAndCaches;
    private readonly Action _onBroadcastState;
    private readonly Action<ClientSettings> _onApplyLoginItem;
    private readonly Action _onApplyHistoryAlwaysOnTop;
    private readonly Func<Task<ClientSettings?>> _syncHubConnectionSettings;

    private readonly SemaphoreSlim _queue = new(1, 1);
    private long _connectionChangeRevision;

    public ClientSettingsCoordinator(
        ConfigStore configStore,
        Func<IHubClient?> hubProvider,
        Func<ClipboardSyncService?> syncProvider,
        Func<IReadOnlyList<Device>> devicesProvider,
        HistoryRefreshController historyRefresh,
        Action<ClientStatus> setStatus,
        Func<ClientStatus> getStatus,
        Action? onClearHistoryAndCaches = null,
        Action? onBroadcastState = null,
        Action<ClientSettings>? onApplyLoginItem = null,
        Action? onApplyHistoryAlwaysOnTop = null,
        Func<Task<ClientSettings?>>? syncHubConnectionSettings = null)
    {
        _configStore = configStore;
        _hubProvider = hubProvider;
        _syncProvider = syncProvider;
        _devicesProvider = devicesProvider;
        _historyRefresh = historyRefresh;
        _setStatus = setStatus;
        _getStatus = getStatus;
        _onClearHistoryAndCaches = onClearHistoryAndCaches ?? (() => { });
        _onBroadcastState = onBroadcastState ?? (() => { });
        _onApplyLoginItem = onApplyLoginItem ?? (_ => { });
        _onApplyHistoryAlwaysOnTop = onApplyHistoryAlwaysOnTop ?? (() => { });
        _syncHubConnectionSettings = syncHubConnectionSettings ?? (() => Task.FromResult<ClientSettings?>(_configStore.Get()));
    }

    public Task<SettingsUpdateResult> UpdateSettingsAsync(SettingsPatch patch)
    {
        var cloned = patch.Clone();
        return EnqueueAsync(() => ApplySettingsPatchAsync(cloned));
    }

    public Task<SettingsUpdateResult> UpdateSettingsAsync(Func<ClientSettings, SettingsPatch> patchFactory)
    {
        return EnqueueAsync(() => ApplySettingsPatchAsync(patchFactory(_configStore.Get())));
    }

    public async Task<SettingsUpdateResult> UpdateRuleAsync(string deviceIdOrIp, RuleColumn column, bool checkedValue)
    {
        return await UpdateSettingsAsync(settings =>
        {
            var patch = ClipboardPolicy.UpdateDeviceRule(settings, _devicesProvider(), deviceIdOrIp, column, checkedValue);
            return new SettingsPatch
            {
                DeviceRules = patch.DeviceRules,
                DeviceRulesByIp = patch.DeviceRulesByIp
            };
        }).ConfigureAwait(false);
    }

    public async Task HandleDevicesAsync(IReadOnlyList<Device> nextDevices)
    {
        try
        {
            await _configStore.UpdateAsync(settings => new SettingsPatch
            {
                DeviceRules = ClipboardPolicy.MergeDeviceRules(settings.DeviceRules, settings.DeviceRulesByIp, nextDevices),
                DeviceRulesByIp = ClipboardPolicy.MergeDeviceRulesByIp(settings.DeviceRulesByIp, nextDevices, settings.DeviceRules)
            });
            _hubProvider()?.SendReceiverPolicy(_configStore.Get());
            _onBroadcastState();
        }
        catch (Exception ex)
        {
            _setStatus(new ClientStatus("config-error", ex.Message));
        }
    }

    private async Task<SettingsUpdateResult> EnqueueAsync(Func<Task<SettingsUpdateResult>> action)
    {
        await _queue.WaitAsync();
        try
        {
            return await action();
        }
        finally
        {
            _queue.Release();
        }
    }

    private async Task<SettingsUpdateResult> ApplySettingsPatchAsync(SettingsPatch normalizedPatch)
    {
        if (normalizedPatch.HubUrl.HasValue)
        {
            try
            {
                normalizedPatch.HubUrl = HubEndpoints.NormalizeHubUrl(normalizedPatch.HubUrl.Value);
            }
            catch (Exception ex)
            {
                var status = new ClientStatus("invalid-hub-url", ex.Message);
                _setStatus(status);
                return new SettingsUpdateResult(_configStore.Get(), _getStatus(), SettingsSaved: false);
            }
        }

        var previousSettings = _configStore.Get();
        ClientSettings settings;
        try
        {
            settings = await _configStore.UpdateAsync(normalizedPatch);
        }
        catch (Exception ex)
        {
            var status = new ClientStatus("config-error", ex.Message);
            _setStatus(status);
            return new SettingsUpdateResult(_configStore.Get(), _getStatus(), SettingsSaved: false);
        }

        var syncService = _syncProvider();
        var hub = _hubProvider();

        if (normalizedPatch.ChangesSyncPolicy)
        {
            syncService?.UpdatePolicy(settings);
        }

        _historyRefresh.Invalidate();

        bool identityChanged = settings.Token != previousSettings.Token
            || settings.HubUrl != previousSettings.HubUrl
            || settings.DeviceId != previousSettings.DeviceId;
        bool connectionChanged = identityChanged || settings.DeviceName != previousSettings.DeviceName;
        long revision = connectionChanged ? ++_connectionChangeRevision : _connectionChangeRevision;

        if (connectionChanged)
        {
            _historyRefresh.SetEnabled(false);
            hub?.Stop();
            if (identityChanged)
            {
                syncService?.Stop();
                _onClearHistoryAndCaches();
            }
            _onBroadcastState();
        }

        if (normalizedPatch.HistoryAlwaysOnTop.HasValue)
        {
            _onApplyHistoryAlwaysOnTop();
        }

        _onApplyLoginItem(settings);
        hub?.SendReceiverPolicy(settings);
        _onBroadcastState();

        if (connectionChanged && revision == _connectionChangeRevision)
        {
            var connectedSettings = await _syncHubConnectionSettings();
            if (connectedSettings != null && revision == _connectionChangeRevision)
            {
                hub = _hubProvider();
                syncService = _syncProvider();
                hub?.Start();
                if (identityChanged || syncService?.IsStopped == true)
                {
                    syncService?.Start();
                }
            }
        }

        return new SettingsUpdateResult(_configStore.Get(), _getStatus(), SettingsSaved: true);
    }
}
