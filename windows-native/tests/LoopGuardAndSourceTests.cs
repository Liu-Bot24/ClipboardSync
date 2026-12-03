using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public static class LoopGuardAndSourceTests
{
    public static void Register(TestRegistry r)
    {
        // =====================================================================
        // Ported from tests/client-loop-guard.test.js (3 / 3)
        // =====================================================================
        r.AddPorted("client-loop-guard.test.js", "ClipboardLoopGuard suppresses a recently applied remote clipboard hash once", () =>
        {
            long now = 1_000;
            var guard = new ClipboardLoopGuard(suppressMs: 2_000, now: () => now);
            guard.MarkApplied("abc");

            AssertEx.Equal(true, guard.ShouldSuppress("abc"));
            AssertEx.Equal(false, guard.ShouldSuppress("abc"));
        });

        r.AddPorted("client-loop-guard.test.js", "ClipboardLoopGuard does not suppress different or expired hashes", () =>
        {
            long now = 1_000;
            var guard = new ClipboardLoopGuard(suppressMs: 2_000, now: () => now);
            guard.MarkApplied("abc");
            AssertEx.Equal(false, guard.ShouldSuppress("def"));

            now = 4_001;
            AssertEx.Equal(false, guard.ShouldSuppress("abc"));
        });

        r.AddPorted("client-loop-guard.test.js", "ClipboardLoopGuard prunes expired applied hashes while marking new writes", () =>
        {
            long now = 1_000;
            var guard = new ClipboardLoopGuard(suppressMs: 2_000, now: () => now);
            guard.MarkApplied("abc");
            guard.MarkApplied("def");

            now = 4_001;
            guard.MarkApplied("ghi");

            AssertEx.Equal(1, guard.AppliedCount);
            AssertEx.Equal(false, guard.ShouldSuppress("abc"));
            AssertEx.Equal(false, guard.ShouldSuppress("def"));
            AssertEx.Equal(true, guard.ShouldSuppress("ghi"));
            AssertEx.Equal(0, guard.AppliedCount);
        });

        // =====================================================================
        // Ported from tests/client-source-ignore.test.js (5 / 5)
        // =====================================================================
        r.AddPorted("client-source-ignore.test.js", "normalizeIgnoredSourcePatterns accepts arrays and newline text", () =>
        {
            AssertEx.SequenceEqual(
                new[] { "voice input", "chrome" },
                SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(new[] { " Voice Input ", "", "chrome" }));
            AssertEx.SequenceEqual(
                new[] { "voice input", "chrome.exe" },
                SourceIgnorePolicy.NormalizeIgnoredSourcePatterns("Voice Input\n\nChrome.exe"));
        });

        r.AddPorted("client-source-ignore.test.js", "sourceMatchesIgnoredPatterns matches process, app, bundle, and title text case-insensitively", () =>
        {
            var source = new ClipboardSourceInfo(
                ProcessName: "VoiceInputHelper",
                AppName: "Dictation Bar",
                BundleId: "com.example.Dictation",
                Title: "Recognizing speech");

            AssertEx.Equal(true, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "voiceinput" }));
            AssertEx.Equal(true, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "dictation bar" }));
            AssertEx.Equal(true, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "com.example.dictation" }));
            AssertEx.Equal(true, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "recognizing" }));
            AssertEx.Equal(false, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "photoshop" }));
        });

        r.AddPorted("client-source-ignore.test.js", "sourceMatchesIgnoredPatterns ignores foreground paste targets when matching source rules", () =>
        {
            var source = new ClipboardSourceInfo(
                ProcessName: "LightningDictation",
                Title: "dictation clipboard writer");

            AssertEx.Equal(true, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "lightningdictation" }));
            AssertEx.Equal(false, SourceIgnorePolicy.SourceMatchesIgnoredPatterns(source, new[] { "feishu" }));
        });

        r.AddPorted("client-source-ignore.test.js", "shouldIgnoreLocalClipboardSource is disabled by default", () =>
        {
            var source = new ClipboardSourceInfo(ProcessName: "VoiceInputHelper");
            AssertEx.Equal(false, SourceIgnorePolicy.ShouldIgnoreLocalClipboardSource(source, new ClientSettings()));
            AssertEx.Equal(true, SourceIgnorePolicy.ShouldIgnoreLocalClipboardSource(
                source,
                new ClientSettings { IgnoredSourcePatterns = new[] { "voiceinput" } }));
        });

        r.AddPorted("client-source-ignore.test.js", "shouldIgnoreLocalClipboardSource treats empty owner objects as unknown sources", () =>
        {
            var emptyWindowsOwner = new ClipboardSourceInfo(
                Platform: "win32",
                OwnerHwnd: 0,
                OwnerPid: 0,
                ProcessName: "",
                Title: "");

            AssertEx.Equal(true, SourceIgnorePolicy.ShouldIgnoreLocalClipboardSource(
                emptyWindowsOwner,
                new ClientSettings { IgnoreUnknownSource = true }));
            AssertEx.Equal(false, SourceIgnorePolicy.ShouldIgnoreLocalClipboardSource(
                emptyWindowsOwner,
                new ClientSettings { IgnoreUnknownSource = false }));
        });

        // =====================================================================
        // Ported from tests/paste-target-memory.test.js (Windows & cross-platform cases)
        // =====================================================================
        r.AddPorted("paste-target-memory.test.js", "pasteTargetMemoryAction updates editable external targets", () =>
        {
            AssertEx.Equal(
                PasteTargetAction.Update,
                PasteTargetMemory.GetAction(new ForegroundTargetInfo(Hwnd: 12345, Pid: 200, ClassName: "Edit", CanPaste: true), ownPid: 100));
            AssertEx.Equal(
                PasteTargetAction.Update,
                PasteTargetMemory.GetAction(new ForegroundTargetInfo(Hwnd: 12345, Pid: 200, ClassName: "Edit", CanPaste: null), ownPid: 100));
        });

        r.AddPorted("paste-target-memory.test.js", "pasteTargetMemoryAction keeps Windows ordinary frontmost windows with unknown pasteability", () =>
        {
            AssertEx.Equal(
                PasteTargetAction.Update,
                PasteTargetMemory.GetAction(
                    new ForegroundTargetInfo(Hwnd: 12345, Pid: 200, CanPaste: null, ClassName: "Chrome_WidgetWin_1"),
                    ownPid: 100,
                    isWindows: true));
        });

        r.AddPorted("paste-target-memory.test.js", "pasteTargetMemoryAction keeps remembered target when Windows shell or own app takes focus", () =>
        {
            AssertEx.Equal(
                PasteTargetAction.Keep,
                PasteTargetMemory.GetAction(
                    new ForegroundTargetInfo(Hwnd: 12345, Pid: 200, ClassName: "Shell_TrayWnd", ProcessName: "explorer"),
                    ownPid: 100,
                    isWindows: true));
            AssertEx.Equal(
                PasteTargetAction.Keep,
                PasteTargetMemory.GetAction(
                    new ForegroundTargetInfo(Hwnd: 23456, Pid: 100, ClassName: "Chrome_WidgetWin_1", ProcessName: "ClipboardSync"),
                    ownPid: 100,
                    isWindows: true));
        });

        r.AddPorted("paste-target-memory.test.js", "nextPasteTargetMemory preserves input target through menu focus and clears explicit non-paste targets", () =>
        {
            var remembered = PasteTargetMemory.NextMemory(
                null,
                new ForegroundTargetInfo(Hwnd: 12345, Pid: 200, ClassName: "Chrome_WidgetWin_1"),
                ownPid: 100,
                now: () => 1_000,
                isWindows: true);
            AssertEx.NotNull(remembered);
            AssertEx.Equal(12345L, remembered!.Hwnd);
            AssertEx.Equal(1_000L, remembered.CapturedAt);

            var kept = PasteTargetMemory.NextMemory(
                remembered,
                new ForegroundTargetInfo(Hwnd: 99999, Pid: 300, ClassName: "Shell_TrayWnd"),
                ownPid: 100,
                now: () => 2_000,
                isWindows: true);
            AssertEx.Equal(remembered, kept);

            var cleared = PasteTargetMemory.NextMemory(
                remembered,
                new ForegroundTargetInfo(Hwnd: 55555, Pid: 400, ClassName: "Static", CanPaste: false),
                ownPid: 100,
                now: () => 3_000,
                isWindows: true);
            AssertEx.Null(cleared);
        });

        // Native tests for PasteTarget TTL & SourceSuggestionBuilder
        r.AddNative("PasteTargetMemory", "IsRecentPasteTarget enforces 30s TTL and rejects invalid handles", () =>
        {
            var target = new ForegroundTargetInfo(Hwnd: 100, Pid: 200, CapturedAt: 1_000);
            AssertEx.True(PasteTargetMemory.IsRecentPasteTarget(target, now: () => 31_000));
            AssertEx.False(PasteTargetMemory.IsRecentPasteTarget(target, now: () => 31_001));
            AssertEx.False(PasteTargetMemory.IsUsablePasteTarget(new ForegroundTargetInfo(Hwnd: 0, Pid: 200), ownPid: 100));
        });

        r.AddNative("SourceSuggestionBuilder", "SourceSuggestionBuilder deduplicates recent sources up to 8 items", () =>
        {
            var recent = SourceSuggestionBuilder.MergeRecent(null, new ClipboardSourceInfo(ProcessName: "Code", Title: "Program.cs"));
            AssertEx.Equal(1, recent.Count);
            AssertEx.Equal("Code", recent[0].Pattern);
            AssertEx.Equal("窗口：Program.cs", recent[0].Detail);

            for (int i = 0; i < 10; i++)
            {
                recent = SourceSuggestionBuilder.MergeRecent(recent, new ClipboardSourceInfo(ProcessName: $"App{i}"));
            }
            AssertEx.Equal(8, recent.Count);
            AssertEx.Equal("App9", recent[0].Pattern);
        });
    }
}
