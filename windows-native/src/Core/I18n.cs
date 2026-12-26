using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipboardSync.Core;

public sealed record LanguageOption(string Code, string Label);

public static class I18n
{
    public const string DefaultLanguage = "zh-CN";

    public static readonly IReadOnlyList<LanguageOption> SupportedLanguages = new[]
    {
        new LanguageOption("zh-CN", "简体中文"),
        new LanguageOption("en", "English")
    };

    private static readonly Regex PlaceholderRegex = new(@"\{([A-Za-z0-9_]+)\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, Dictionary<string, string>> Messages = new(StringComparer.Ordinal)
    {
        ["zh-CN"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app.sharedClipboard"] = "共享剪贴板",
            ["app.mainWindow"] = "主窗口",
            ["status.connected"] = "已连接",
            ["status.disconnected"] = "已断开",
            ["status.invalidHubUrl"] = "Hub 地址无效",
            ["status.duplicateDevice"] = "设备重复",
            ["status.connectionError"] = "连接错误",
            ["status.clipboardError"] = "剪贴板错误",
            ["status.hubError"] = "服务器错误",
            ["status.configError"] = "设置错误",
            ["status.starting"] = "连接中",
            ["status.webpCodecMissing"] = "系统缺少 WebP 图片扩展",
            ["status.aclFallback"] = "无法将配置文件访问权限限制为当前用户",
            ["status.autoLaunchFailed"] = "无法更新开机启动设置",
            ["action.history"] = "历史",
            ["action.refresh"] = "刷新",
            ["action.save"] = "保存",
            ["action.quit"] = "退出",
            ["action.add"] = "加入",
            ["action.ignore"] = "忽略",
            ["settings.pauseSend"] = "暂停发送",
            ["settings.pauseReceive"] = "暂停接收",
            ["settings.autoLaunch"] = "开机启动",
            ["settings.alwaysOnTop"] = "总在最前",
            ["connection.section"] = "连接",
            ["connection.server"] = "服务器",
            ["connection.token"] = "令牌（可选）",
            ["connection.tokenConfigured"] = "已配置，留空不改",
            ["connection.saveFailed"] = "设置未保存，请检查后重试",
            ["connection.tokenEmpty"] = "未配置，可留空",
            ["ignore.section"] = "忽略",
            ["ignore.unknownSource"] = "忽略未知复制来源",
            ["ignore.unsupported"] = "当前平台暂不支持识别复制来源，来源筛选不会生效。",
            ["ignore.recentSources"] = "最近复制来源",
            ["ignore.noRecentSources"] = "暂无最近复制来源",
            ["ignore.rules"] = "规则",
            ["ignore.rulesPlaceholder"] = "可手动填写，一行一个",
            ["ignore.unknownSourceLabel"] = "未知复制来源",
            ["ignore.unknownSourceDetail"] = "系统没有提供写入剪贴板的进程",
            ["devices.noOtherDevices"] = "暂无其他设备",
            ["devices.unknownIp"] = "未知 IP",
            ["devices.send"] = "发送",
            ["devices.receive"] = "接收",
            ["devices.sendMixed"] = "部分设备已关闭发送",
            ["devices.receiveMixed"] = "部分设备已关闭接收",
            ["history.section"] = "历史",
            ["history.mainWindow"] = "主窗口",
            ["history.latest"] = "历史 · 最近 {limit} 条",
            ["history.none"] = "暂无历史",
            ["history.notFound"] = "未找到历史",
            ["history.fetchFailed"] = "获取原图失败",
            ["history.pasted"] = "已粘贴",
            ["history.permissionRequired"] = "需要辅助功能权限",
            ["history.copied"] = "已写入剪贴板",
            ["history.clearFailed"] = "清除失败",
            ["history.markerFailed"] = "无法读取本机清空记录，未载入历史",
            ["history.clear"] = "清空",
            ["history.clearDevice"] = "清空本机记录",
            ["history.confirmDevice"] = "只清空这台电脑的历史列表？NAS 和其他设备上的历史会保留，当前剪贴板不变。",
            ["history.localCleared"] = "已清空本机记录",
            ["history.more"] = "更多操作",
            ["history.clearGlobal"] = "删除 NAS 上所有设备的共享历史…",
            ["history.confirmGlobal"] = "确定要永久删除 NAS 上所有设备的共享历史吗？所有设备都会失去这些记录，无法撤销。各设备当前的剪贴板不变。",
            ["history.cleared"] = "已删除 NAS 上的共享历史",
            ["history.image"] = "图片",
            ["history.imageAlt"] = "图片剪贴板预览",
            ["history.emptyText"] = "(空文本)",
            ["menu.statusPrefix"] = "状态：",
            ["menu.deviceSettings"] = "收发设置",
            ["menu.language"] = "语言"
        },
        ["en"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app.sharedClipboard"] = "Shared Clipboard",
            ["app.mainWindow"] = "Main Window",
            ["status.connected"] = "Connected",
            ["status.disconnected"] = "Disconnected",
            ["status.invalidHubUrl"] = "Invalid Hub URL",
            ["status.duplicateDevice"] = "Duplicate device",
            ["status.connectionError"] = "Connection error",
            ["status.clipboardError"] = "Clipboard error",
            ["status.hubError"] = "Server error",
            ["status.configError"] = "Settings error",
            ["status.starting"] = "Connecting",
            ["status.webpCodecMissing"] = "WebP Image Extensions not installed",
            ["status.aclFallback"] = "Could not restrict config file access to the current user",
            ["status.autoLaunchFailed"] = "Could not update Launch at Login",
            ["action.history"] = "History",
            ["action.refresh"] = "Refresh",
            ["action.save"] = "Save",
            ["action.quit"] = "Quit",
            ["action.add"] = "Add",
            ["action.ignore"] = "Ignore",
            ["settings.pauseSend"] = "Pause Sending",
            ["settings.pauseReceive"] = "Pause Receiving",
            ["settings.autoLaunch"] = "Launch at Login",
            ["settings.alwaysOnTop"] = "Always on Top",
            ["connection.section"] = "Connection",
            ["connection.server"] = "Server",
            ["connection.token"] = "Token (optional)",
            ["connection.tokenConfigured"] = "Configured; leave blank to keep",
            ["connection.saveFailed"] = "Settings were not saved. Check them and try again.",
            ["connection.tokenEmpty"] = "Not configured; can be empty",
            ["ignore.section"] = "Ignore",
            ["ignore.unknownSource"] = "Ignore Unknown Copy Sources",
            ["ignore.unsupported"] = "Copy source detection is not available on this platform. Source filters are inactive.",
            ["ignore.recentSources"] = "Recent Copy Sources",
            ["ignore.noRecentSources"] = "No recent copy sources",
            ["ignore.rules"] = "Rules",
            ["ignore.rulesPlaceholder"] = "One app, process, or window title per line",
            ["ignore.unknownSourceLabel"] = "Unknown copy source",
            ["ignore.unknownSourceDetail"] = "The system did not expose the clipboard writer process",
            ["devices.noOtherDevices"] = "No other devices",
            ["devices.unknownIp"] = "Unknown IP",
            ["devices.send"] = "Send",
            ["devices.receive"] = "Receive",
            ["devices.sendMixed"] = "Some devices have sending disabled",
            ["devices.receiveMixed"] = "Some devices have receiving disabled",
            ["history.section"] = "History",
            ["history.mainWindow"] = "Main Window",
            ["history.latest"] = "History · Latest {limit}",
            ["history.none"] = "No history",
            ["history.notFound"] = "History item not found",
            ["history.fetchFailed"] = "Failed to fetch image from Hub",
            ["history.pasted"] = "Pasted",
            ["history.permissionRequired"] = "Accessibility permission required",
            ["history.copied"] = "Copied to clipboard",
            ["history.clearFailed"] = "Clear failed",
            ["history.markerFailed"] = "Could not read the local clear marker. History was not loaded.",
            ["history.clear"] = "Clear",
            ["history.clearDevice"] = "Clear on This Device",
            ["history.confirmDevice"] = "Clear the list on this computer? History on the NAS and other devices will be kept. Your clipboard won't change.",
            ["history.localCleared"] = "Cleared on this device",
            ["history.more"] = "More Actions",
            ["history.clearGlobal"] = "Delete All Devices’ Shared History on the NAS…",
            ["history.confirmGlobal"] = "Permanently delete the shared history on the NAS for all devices? This cannot be undone. Current clipboard contents won't change.",
            ["history.cleared"] = "Shared history deleted from the NAS",
            ["history.image"] = "Image",
            ["history.imageAlt"] = "Image clipboard preview",
            ["history.emptyText"] = "(empty text)",
            ["menu.statusPrefix"] = "Status: ",
            ["menu.deviceSettings"] = "Send / Receive Settings",
            ["menu.language"] = "Language"
        }
    };

    public static string NormalizeLanguage(string? value)
    {
        var raw = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (raw == "en" || raw.StartsWith("en-", StringComparison.Ordinal))
        {
            return "en";
        }
        if (raw == "zh" || raw == "zh-cn" || raw.StartsWith("zh-hans", StringComparison.Ordinal))
        {
            return "zh-CN";
        }
        return DefaultLanguage;
    }

    public static string T(string? language, string key, IReadOnlyDictionary<string, string?>? parameters = null)
    {
        var normalized = NormalizeLanguage(language);
        if (!Messages.TryGetValue(normalized, out var table) || !table.TryGetValue(key, out var template))
        {
            if (!Messages[DefaultLanguage].TryGetValue(key, out template))
            {
                template = key;
            }
        }

        if (parameters == null || parameters.Count == 0)
        {
            return PlaceholderRegex.Replace(template, string.Empty);
        }

        return PlaceholderRegex.Replace(template, match =>
        {
            var paramKey = match.Groups[1].Value;
            return parameters.TryGetValue(paramKey, out var val) && val != null ? val : string.Empty;
        });
    }

    public static string MenuSafeLabel(string? value, int maxLength = 96, bool escapeMnemonic = false)
    {
        var compact = CollapseWhitespace(value ?? string.Empty);
        if (compact.Length > maxLength)
        {
            compact = compact.Substring(0, Math.Max(0, maxLength - 1)) + "…";
        }
        return escapeMnemonic ? compact.Replace("&", "&&") : compact;
    }

    internal static string CollapseWhitespace(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }
        var sb = new StringBuilder(input.Length);
        bool inWs = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsWhiteSpace(c))
            {
                inWs = true;
            }
            else
            {
                if (inWs && sb.Length > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(c);
                inWs = false;
            }
        }
        return sb.ToString();
    }
}
