using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.UI;

internal sealed class AppController : ApplicationContext
{
    private readonly ConfigStore _config;
    private readonly WindowsFormsSynchronizationContext _ui;
    private readonly ThreadPoolTimerScheduler _scheduler;
    private readonly HttpHubRestClient _rest = new();
    private readonly HubClient _hub;
    private readonly ClipboardSyncService _sync;
    private readonly ClientSettingsCoordinator _settings;
    private readonly StatusTracker _status;
    private readonly HistoryRefreshController _refresh;
    private readonly ClientHistoryManager _history = new();
    private readonly ThumbnailCache _thumbnails;
    private readonly ForegroundSampler _foreground;
    private readonly SingleFlightSampler<ForegroundTargetInfo?, ForegroundTargetInfo> _capture = new();
    private readonly DirectPaster _paster = new();
    private readonly MemoryTrimmer _memory;
    private readonly PowerAndNetworkMonitor _power;
    private readonly AutoLaunchManager _autoLaunch;
    private readonly TrayMenuController _tray;
    private readonly ClipboardMessageWindow _messageWindow;
    private readonly HiddenWindowLifetime _settingsLifetime, _historyLifetime;
    private readonly ITimerHandle _sampleTimer, _evictionTimer;
    private readonly int _pid = Process.GetCurrentProcess().Id;

    private IReadOnlyList<Device> _devices = Array.Empty<Device>();
    private IReadOnlyList<SourceSuggestion> _sources = Array.Empty<SourceSuggestion>();
    private SettingsForm? _settingsForm;
    private HistoryForm? _historyForm;
    private ForegroundTargetInfo? _pasteTarget;
    private ThemePalette _palette = ThemePalette.Read();
    private ITimerHandle? _blurTimer;
    private long _historyRevision, _historyScope, _applyRequest;
    private bool _closing, _webpMissing, _popupRequested;

    public AppController(ConfigStore config, WindowsFormsSynchronizationContext ui, bool allowAutoLaunch)
    {
        _config = config;
        _ui = ui;

        _scheduler = new ThreadPoolTimerScheduler(ui);
        _status = new StatusTracker(_ => Broadcast(), scheduler: _scheduler);
        _refresh = new HistoryRefreshController(scheduler: _scheduler);
        _refresh.SetEnabled(false);
        _memory = new MemoryTrimmer(scheduler: _scheduler);
        _foreground = new ForegroundSampler(new ForegroundSamplerOptions { Scheduler = _scheduler });
        _settingsLifetime = new HiddenWindowLifetime(_scheduler);
        _historyLifetime = new HiddenWindowLifetime(_scheduler);
        var decoder = new NotifyingDecoder(WebpUnavailable);
        _thumbnails = new ThumbnailCache(decoder: decoder);
        _autoLaunch = new AutoLaunchManager(isDisabledByEnv: () =>
            !allowAutoLaunch || Environment.GetEnvironmentVariable("CLIPBOARD_SYNC_DISABLE_AUTO_LAUNCH") == "1");

        _hub = new HubClient(config.Get, new HubClientOptions
        {
            TransportFactory = new ClientWebSocketTransportFactory(new ClientWebSocketTransportOptions { CallbackContext = ui }),
            RestClient = _rest,
            Scheduler = _scheduler
        });
        _sync = new ClipboardSyncService(new ClipboardSyncServiceOptions
        {
            Clipboard = new WindowsClipboardAdapter(decoder),
            Hub = _hub,
            Scheduler = _scheduler,
            LoopGuard = new ClipboardLoopGuard(),
            SettingsProvider = config.Get,
            DevicesProvider = () => _devices,
            SourceProvider = _ => _foreground.ReadClipboardSourceAsync(),
            OnSourceObserved = RememberSource,
            OnError = ClipboardError
        });

        _settings = new ClientSettingsCoordinator(config, () => _closing ? null : _hub,
            () => _closing ? null : _sync, () => _devices, _refresh, _status.Set, () => CurrentStatus,
            onClearHistoryAndCaches: ResetConnectionState, onBroadcastState: OnSettingsChanged);

        _power = new PowerAndNetworkMonitor(_ => Post(() => _hub.ReconnectNow()), _scheduler);

        _tray = new TrayMenuController(() => (_config.Get(), CurrentStatus), ToggleSettings,
            entry => _ = RunTrayActionAsync(entry));
        _messageWindow = new ClipboardMessageWindow(() => _ = _sync.PollLocalClipboard(), UpdateTheme);
        _hub.OnStatus += OnHubStatus;
        _hub.OnDevices += devices => _ = OnDevicesAsync(devices);
        _hub.OnConfig += config => _ = OnConfigAsync(config);
        _hub.OnClipboard += OnClipboard;
        _hub.OnAck += ack =>
        {
            if (_history.NeedsRefreshForAck(ack, _config.Get().DeviceId)) _ = RefreshHistoryAsync();
        };
        _hub.OnHistoryCleared += ResetHistoryCache;

        _foreground.Start();
        _sampleTimer = _scheduler.SchedulePeriodic(1_000, () => _ = CapturePasteTargetAsync());
        _evictionTimer = _scheduler.SchedulePeriodic(5_000, EvictLargeImages);
        _power.Start();
        StartSync();
        // Keep the Run entry in step with the setting; this also retires the Electron client's entry.
        ApplyAutoLaunch(config.Get());
        if (config.WasCreatedOnLoad) Post(ShowSettings);
    }

    public ClientStatus CurrentStatus
    {
        get
        {
            var status = _status.Current;
            string language = _config.Get().Language;
            string detail = status.Message ?? "";
            if (_config.HasAclFallback) detail = StatusText.Join(detail, I18n.T(language, "status.aclFallback"));
            if (_webpMissing) detail = StatusText.Join(detail, I18n.T(language, "status.webpCodecMissing"));
            return status with { Message = detail.Length == 0 ? null : detail };
        }
    }

    public void ActivateFromSecondInstance() => Post(ShowSettings);

    private void Post(Action action) => _ui.Post(_ => { if (!_closing) action(); }, null);

    private void StartSync()
    {
        _status.Set(new ClientStatus("starting"));
        _sync.Start();
        _hub.Start();
    }

    private async Task RunTrayActionAsync(TrayEntry entry)
    {
        if (_closing) return;
        switch (entry.Action)
        {
            case TrayAction.Settings: ShowSettings(); break;
            case TrayAction.History: ShowHistory(); break;
            case TrayAction.Quit: ExitThread(); break;
            case TrayAction.PauseSend: await UpdateAsync(new() { PauseSend = !entry.Checked }); break;
            case TrayAction.PauseReceive: await UpdateAsync(new() { PauseReceive = !entry.Checked }); break;
            case TrayAction.AutoLaunch: await UpdateAsync(new() { AutoLaunch = !entry.Checked }); break;
            case TrayAction.Language: await UpdateAsync(new() { Language = entry.Value ?? I18n.DefaultLanguage }); break;
        }
    }

    private string T(string key) => I18n.T(_config.Get().Language, key);

    private void ApplyAutoLaunch(ClientSettings settings)
    {
        try { _autoLaunch.Apply(settings.AutoLaunch, Application.ExecutablePath); }
        catch (Exception) { _status.Set(new ClientStatus("config-error", T("status.autoLaunchFailed"))); }
    }

    public async Task<SettingsUpdateResult> UpdateAsync(SettingsPatch patch)
    {
        var result = await _settings.UpdateSettingsAsync(patch);
        if (!_closing && result.SettingsSaved && patch.AutoLaunch.HasValue) ApplyAutoLaunch(result.Settings);
        return result;
    }

    internal DeviceBinding Candidate(string path) => DeviceBinding.FromFile(path, _config.Get(), true);

    internal async Task JoinAsync(DeviceBinding pair)
    {
        var pending = DeviceBinding.ProfilePath + ".new";
        pair.Save(pending);
        if (System.IO.File.Exists(DeviceBinding.ProfilePath))
            System.IO.File.Replace(pending, DeviceBinding.ProfilePath, null);
        else System.IO.File.Move(pending, DeviceBinding.ProfilePath);
        _hub.Stop();
        _sync.Stop();
        try
        {
            await _config.UpdateAsync(new SettingsPatch { HubUrl = pair.Origin, Token = "" });
            DeviceBinding.Activate(pair);
            ResetConnectionState();
        }
        finally { if (!_closing) StartSync(); }
    }

    public Task<SettingsUpdateResult> UpdateRuleAsync(string key, RuleColumn column, bool enabled) =>
        _settings.UpdateRuleAsync(key, column, enabled);

    private void OnSettingsChanged()
    {
        _historyRevision++;
        Broadcast();
    }

    private void ResetConnectionState()
    {
        _devices = Array.Empty<Device>();
        ResetHistoryCache();
    }

    private void OnHubStatus(ClientStatus status)
    {
        if (_closing) return;
        if (status.State == "connected") _refresh.SetEnabled(true);
        else if (status.State is "disconnected" or "connection-error" or "invalid-hub-url" or "duplicate-device")
            _refresh.SetEnabled(false);
        _refresh.Invalidate();
        _status.Set(status);
        if (status.State == "connected") _ = RefreshHistoryAsync();
    }

    private async Task OnDevicesAsync(IReadOnlyList<Device> devices)
    {
        if (_closing) return;
        _devices = devices;
        await _settings.HandleDevicesAsync(devices);
    }

    private async Task OnConfigAsync(HubConfig config)
    {
        if (_closing) return;
        try
        {
            if (await _config.UpdateHistoryDisplayLimitAsync(config.HistoryDisplayLimit))
            {
                _refresh.Invalidate();
                OnSettingsChanged();
                await RefreshHistoryAsync();
            }
        }
        catch (Exception) { if (!_closing) _status.Set(new ClientStatus("config-error", T("connection.saveFailed"))); }
    }

    private void OnClipboard(ClipboardEvent evt)
    {
        if (_closing || string.IsNullOrEmpty(evt.Id)) return;
        _refresh.Invalidate();
        _history.AddLiveEvent(evt, _config.Get(), _config.Get().HistoryDisplayLimit);
        _memory.NotifyPayloadProcessed(evt.ByteLength ?? evt.Content?.Length ?? 0);
        HistoryChanged();
    }

    private void HistoryChanged()
    {
        _historyRevision++;
        Broadcast();
    }

    private LocalHistory LocalList => new(System.IO.Path.GetDirectoryName(_config.FilePath)!, _config.Get());

    public bool ClearDeviceHistory()
    {
        if (_closing) return false;
        var settings = _config.Get();
        var last = ClipboardPolicy.FilterVisibleHistory(_history.RawEvents, settings, 1).FirstOrDefault();
        if (last == null) return true;
        try { LocalList.ClearThrough(last); }
        catch (Exception) { return false; }
        ResetHistoryCache();
        return true;
    }

    private void ResetHistoryCache()
    {
        _refresh.Invalidate();
        _historyScope++;
        _history.Clear();
        _thumbnails.Clear();
        HistoryChanged();
    }

    private Task<bool> RefreshHistoryAsync()
    {
        if (_closing) return Task.FromResult(false);
        return _refresh.RefreshAsync(() => _hub.FetchHistoryAsync(_config.Get().HistoryDisplayLimit), events =>
        {
            try { _history.ReplaceAll(LocalList.Visible(events)); }
            catch (Exception)
            {
                _status.Set(new ClientStatus("config-error", T("history.markerFailed")));
                return;
            }
            if (events.Count != 0) _memory.NotifyPayloadProcessed(events.Max(evt => evt.ByteLength ?? evt.Content?.Length ?? 0));
            HistoryChanged();
        }, retryOnStale: true);
    }

    public async Task RefreshAsync()
    {
        if (_closing) return;
        try { await _hub.RefreshDevicesAsync(); }
        catch (Exception) { if (!_closing) _status.Set(new ClientStatus("hub-error")); }
        await RefreshHistoryAsync();
    }

    public async Task<bool> DeleteSharedHistoryAsync()
    {
        if (_closing) return false;
        _refresh.Invalidate();
        long revision = _refresh.Revision;
        long scope = _historyScope;
        try
        {
            await _hub.ClearHistoryAsync();
            if (_closing) return false;
            if (revision == _refresh.Revision) ResetHistoryCache();
            else if (scope == _historyScope) await RefreshHistoryAsync();
            return true;
        }
        catch (Exception)
        {
            if (!_closing) _status.Set(new ClientStatus("hub-error", T("history.clearFailed")));
            return false;
        }
    }

    public async Task<string> ApplyHistoryAsync(string id)
    {
        if (_closing) return "history.notFound";
        long request = ++_applyRequest, scope = _historyScope;
        bool current() => !_closing && request == _applyRequest && scope == _historyScope;
        var settings = _config.Get();
        var resolved = await _history.ResolveForApplyAsync(id, settings, settings.HistoryDisplayLimit, async limit =>
        {
            var evt = await _hub.FetchHistoryEventByIdAsync(id, Math.Max(limit, 150));
            return evt == null ? Array.Empty<ClipboardEvent>() : new[] { evt };
        });
        if (!current()) return "history.notFound";
        if (resolved.Status == HistoryResolveStatus.FetchFailed) return "history.fetchFailed";
        if (resolved.Event == null || HistorySelection.ForSelection(_history.RawEvents, _config.Get(),
            id, _config.Get().HistoryDisplayLimit) == null) return "history.notFound";

        var evt = resolved.Event;
        var operation = _sync.BeginHistoryWrite(evt);
        _memory.NotifyPayloadProcessed(evt.ByteLength ?? evt.Content?.Length ?? 0);
        if (!await operation.Completion)
            return evt.ContentType == "image/webp" && _webpMissing ? "status.webpCodecMissing" : "status.clipboardError";
        bool mayPaste() => current() && _sync.IsWriteCurrent(operation, confirm: true);
        if (PasteTargetMemory.IsRecentPasteTarget(_pasteTarget) && mayPaste() &&
            await _paster.TryPasteAsync(_pasteTarget, mayPaste, operation.Controller.Token) == DirectPasteOutcome.Succeeded)
            return "history.pasted";
        if (mayPaste())
        {
            var target = await CapturePasteTargetAsync();
            if (PasteTargetMemory.IsRecentPasteTarget(target) && mayPaste() &&
                await _paster.TryPasteAsync(target, mayPaste, operation.Controller.Token) == DirectPasteOutcome.Succeeded)
                return "history.pasted";
        }
        return "history.copied";
    }

    public void HistoryBlurred()
    {
        _blurTimer?.Cancel();
        if (!_closing) _blurTimer = _scheduler.ScheduleOnce(120, () => _ = CapturePasteTargetAsync());
    }

    private async Task<ForegroundTargetInfo?> CapturePasteTargetAsync()
    {
        if (_closing) return null;
        try
        {
            var target = await _capture.SampleAsync(_foreground.RequestForegroundTargetAsync, candidate => candidate);
            if (_closing) return null;
            var action = PasteTargetMemory.GetAction(target, _pid);
            _pasteTarget = PasteTargetMemory.NextMemory(_pasteTarget, target, _pid);
            return action == PasteTargetAction.Update ? _pasteTarget : null;
        }
        catch (Exception) { return null; }
    }

    private void RememberSource(ObservedClipboardSourceEvent observed)
    {
        var sources = SourceSuggestionBuilder.MergeRecent(_sources, observed.Source);
        if (_sources.SequenceEqual(sources)) return;
        _sources = sources;
        Broadcast();
    }

    private void ClipboardError(Exception error)
    {
        if (error is CodecUnavailableException) WebpUnavailable();
        else _status.Set(new ClientStatus("clipboard-error"));
    }

    private void WebpUnavailable()
    {
        if (_webpMissing) return;
        _webpMissing = true;
        Post(Broadcast);
    }

    public Bitmap? GetThumbnail(ClipboardEvent evt) =>
        _webpMissing && evt.ContentType == "image/webp" ? null : _thumbnails.GetOrCreate(evt);

    private void EvictLargeImages()
    {
        _thumbnails.EnsureMinimumCapacity(_config.Get().HistoryDisplayLimit);
        if (_history.EvictEligibleLargeImages(evt => GetThumbnail(evt)) == 0) return;
        _memory.NotifyWindowDestroyed();
        HistoryChanged();
    }

    private void UpdateTheme()
    {
        if (_closing) return;
        var palette = ThemePalette.Read();
        if (palette == _palette) return;
        _palette = palette;
        _tray.ApplyTheme(palette);
        _settingsForm?.SetTheme(palette);
        _historyForm?.SetTheme(palette);
    }

    private void Broadcast()
    {
        if (_closing) return;
        var settings = _config.Get();
        _settingsForm?.Render(settings, CurrentStatus, _devices, _sources);
        if (_historyForm != null)
        {
            var events = ClipboardPolicy.FilterVisibleHistory(_history.RawEvents, settings, settings.HistoryDisplayLimit);
            _thumbnails.EnsureMinimumCapacity(events.Count);
            _historyForm.Render(settings, _historyRevision, events);
        }
    }

    private void ToggleSettings()
    {
        // A tray click also deactivates a foreground popup. Remember the state at
        // deactivation through that click so it behaves as a toggle.
        if (_settingsForm?.Visible == true || _popupRequested)
        {
            _popupRequested = false;
            _settingsForm?.Hide();
        }
        else ShowSettings();
    }

    private void ShowSettings()
    {
        if (_closing) return;
        if (_settingsForm == null)
        {
            var form = new SettingsForm(this);
            _settingsForm = form;
            form.VisibleChanged += (_, _) =>
            {
                if (_closing) return;
                if (form.Visible) _settingsLifetime.Cancel();
                else
                {
                    _popupRequested = true;
                    Post(() => _popupRequested = false);
                    _settingsLifetime.Hidden(() =>
                    {
                        _settingsForm = null;
                        form.Dispose();
                        _memory.NotifyWindowDestroyed();
                    });
                }
            };
        }
        Broadcast();
        _settingsForm.ShowNearTray();
        _ = RefreshHistoryAsync();
    }

    public void ShowHistory()
    {
        if (_closing) return;
        _ = CapturePasteTargetAsync();
        if (_historyForm == null)
        {
            var form = new HistoryForm(this);
            _historyForm = form;
            form.VisibleChanged += (_, _) =>
            {
                if (_closing) return;
                if (form.Visible) _historyLifetime.Cancel();
                else _historyLifetime.Hidden(() =>
                {
                    _historyForm = null;
                    form.Dispose();
                    _memory.NotifyWindowDestroyed();
                });
            };
        }
        Broadcast();
        // Explicit navigation should not wait for the popup's focus-loss delay.
        _settingsForm?.Hide();
        _historyForm.ShowWindow();
        _ = RefreshHistoryAsync();
    }

    protected override void ExitThreadCore()
    {
        _closing = true;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing = true;
            _messageWindow.Dispose();
            _settingsLifetime.Dispose();
            _historyLifetime.Dispose();
            _blurTimer?.Cancel();
            _sampleTimer.Dispose();
            _evictionTimer.Dispose();
            _capture.Invalidate();
            _foreground.Dispose();
            _power.Dispose();
            _refresh.SetEnabled(false);
            _status.Dispose();
            _sync.Stop();
            _hub.Stop();
            _rest.Dispose();
            _settingsForm?.Dispose();
            _historyForm?.Dispose();
            _tray.Dispose();
            _thumbnails.Dispose();
            _memory.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class NotifyingDecoder(Action missing) : IWicDecodeBackend
    {
        public WicDecodedImage DecodeToBgra(byte[] bytes, string type) => Decode(() => WicDecoder.Default.DecodeToBgra(bytes, type));
        public Bitmap DecodeToArgbBitmap(byte[] bytes, string type) => Decode(() => WicDecoder.Default.DecodeToArgbBitmap(bytes, type));
        public Bitmap DecodeScaledThumbnail(byte[] bytes, string type, int edge) =>
            Decode(() => WicDecoder.Default.DecodeScaledThumbnail(bytes, type, edge));

        private T Decode<T>(Func<T> decode)
        {
            try { return decode(); }
            catch (CodecUnavailableException) { missing(); throw; }
        }
    }
}
