// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json.Nodes;
using EncoDeck.App.Services;
using EncoDeck.Platform.Components;
using EncoDeck.Platform.Lhdc;
using EncoDeck.Platform.Updates;
using EncoDeck.Platform.Packaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace EncoDeck.App.Controls;

public sealed partial class LhdcSettings : UserControl
{
    private sealed record Choice(int Value, string Label);
    private CancellationTokenSource? _download;
    private bool _busy, _syncing, _updating;

    // What the user asked for, kept across the capability refreshes that rebuild the lists.
    private int _rate = 48000, _bits = 24, _preferredCanonical = 400;

    // True once the user has picked a format of their own. The installed profile is only the
    // starting point then, so a later refresh must not take the choice back.
    private bool _userEdited;

    // The capabilities the LHDC service negotiated with the earbud, as it published them.
    private string _capabilities = "";
    private int _mediaMtu, _maxKbps;
    private int[] _allowedRates = [];
    private int[] _allowedDepths = [];
    private Dictionary<int, int[]> _bitratesByRate = [];

    // The earbud's own Hi-Res switch, read over the control channel.
    private bool _hiResUnsupported;
    private bool? _hiResEnabled;

    // True while the earbud advertises more than the negotiated capabilities describe.
    private bool _capabilitiesStale;
    // True while the driver has not published any capability set for the earbud at all: the
    // bitrate list then shows the fallback table, not what the earbud can really do.
    private bool _capabilitiesMissing;
    // The driver is only asked to renegotiate once per device, so a driver that cannot
    // renegotiate does not restart its session over and over.
    private bool _negotiated;
    private LhdcHiResService? _hiRes;
    // True while a deployment is running, so a late progress line cannot bring the progress
    // area back after the deployment is over.
    private bool _deploying;

    /// <summary>The negotiated capability set and the format lists built from it.</summary>
    private sealed record Capabilities(string Hex, int Mtu, int MaxKbps, int[] Rates, int[] Depths, Dictionary<int, int[]> Bitrates)
    {
        public static readonly Capabilities None = new("", 0, 0, [], [], []);
        public bool Missing => Hex.Length == 0;
    }

    /// <summary>Everything one status read found out about an earbud, committed to the card at once.</summary>
    private sealed record Snapshot(string Instance, string Mode, bool Found, bool HeyMelody, Capabilities Caps, bool? HiResEnabled, bool HiResUnsupported);

    // Kept across page visits: the card shows the last known state at once and refreshes it in
    // the background, instead of starting empty and greyed out every time the page opens.
    private static LhdcDevice[]? s_devices;
    private static Snapshot? s_snapshot;
    // profile-options is a pure function of the capability set and the MTU, so its answer is
    // cached instead of starting a backend process for it on every refresh.
    private static readonly Dictionary<string, Capabilities> s_options = new(StringComparer.Ordinal);

    // Status reads run apart from the operations: they leave the format choices usable. Each
    // read takes a version, and a read that is overtaken by a newer one drops its result.
    private int _readVersion, _reads;

    // The live bitrate panel follows the values the service publishes, once a second.
    private const double HistorySeconds = 120;
    private static readonly List<(DateTime At, int Kbps)> s_history = [];
    private static int s_lastCeiling;
    private LhdcLiveStatus? _live;
    private LhdcMediaMonitor _monitor = new();
    private LhdcMediaSample? _media;
    private LhdcInstalledProfile? _installed;
    private DispatcherQueueTimer? _liveTimer;
    private bool _liveQuery;

    public LhdcSettings()
    {
        InitializeComponent();
        // The depth and the adaptive switch have no handler in the markup: they are wired up
        // here, so a change the user makes is known to the card.
        Depth.SelectionChanged += OnDepthChanged;
        Adaptive.Checked += OnAdaptiveChanged;
        Adaptive.Unchecked += OnAdaptiveChanged;
        Loaded += async (_, _) =>
        {
            // The Hi-Res switch of the earbud EncoDeck drives itself is read over EncoDeck's own
            // control channel, so the service has to exist even when the LHDC component is not
            // installed. Only the CLI branch needs the component's backend, and that branch needs
            // the component anyway.
            _hiRes = new LhdcHiResService(LhdcCompanion.IsReady ? LhdcCompanion.Backend : new LhdcBackend("", ""));
            Cancel.Content = Loc.Get("Lhdc_Cancel");
            CheckUpdates.Text = Loc.Get("Component_CheckUpdates");
            Uninstall.Text = Loc.Get("Component_Uninstall");
            ToolTipService.SetToolTip(Manage, Loc.Get("Lhdc_Manage"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Manage, Loc.Get("Lhdc_Manage"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BufferMeter, Loc.Get("Lhdc_Buffer"));
            MediaUnavailable.Text = Loc.Get("Lhdc_NoSample");
            Devices.Header = Loc.Get("Lhdc_Device");
            Rate.Header = Loc.Get("Lhdc_Rate");
            Depth.Header = Loc.Get("Lhdc_Depth");
            Bitrate.Header = Loc.Get("Lhdc_Bitrate");
            Adaptive.Content = Loc.Get("Lhdc_Adaptive");
            Apply.Content = Loc.Get("Lhdc_Apply");
            Restore.Content = Loc.Get("Lhdc_Restore");
            Refresh.Content = Loc.Get("Lhdc_Refresh");
            ApplyInstalledProfile();
            RebuildChoices();
            Status.Text = StatusText();
            Sync();
            // The live panel needs no backend process, so it starts before anything else.
            _liveTimer = DispatcherQueue.CreateTimer();
            _liveTimer.Interval = TimeSpan.FromSeconds(1);
            _liveTimer.Tick += OnLiveTick;
            _liveTimer.Start();
            OnLiveTick(_liveTimer, null!);
            if (LhdcCompanion.IsReady)
            {
                await Read(() => RefreshDevices(fromCache: true));
            }
            // At most once a day, quietly: a later component release can arrive without an app update.
            try
            {
                if (await LhdcCompanion.CheckForUpdateAsync(App.Instance.Host.Settings.Current.IncludePrereleaseUpdates, force: false) is not null && !_busy)
                {
                    Status.Text = StatusText();
                    Sync();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        };
        Unloaded += (_, _) =>
        {
            _download?.Cancel();
            _liveTimer?.Stop();
            _liveTimer = null;
            _monitor = new();
            _media = null;
            _live = null;
            LivePanel.Visibility = Visibility.Collapsed;
        };
    }

    /// <summary>The state, and which component build is installed (an app update keeps using it until a newer pin is downloaded).</summary>
    private static string StatusText()
    {
        string text = Loc.Get(LhdcCompanion.StatusKey);
        if (LhdcCompanion.Component.Installed is { } installed)
            text += Environment.NewLine + Loc.Format("Lhdc_Version", installed.Version);
        if (LhdcCompanion.UpdateTarget is { } update) text += Environment.NewLine + Loc.Format("Lhdc_UpdateAvailable", update.Version);
        return text;
    }

    private void Sync()
    {
        Download.Content = LhdcCompanion.UpdateAvailable ? Loc.Format("Lhdc_Update", LhdcCompanion.PackageMegabytes)
            : Loc.Format("Lhdc_DownloadSize", LhdcCompanion.PackageMegabytes);
        Editor.Visibility = LhdcCompanion.IsReady ? Visibility.Visible : Visibility.Collapsed;
        Download.Visibility = (LhdcCompanion.CanDownload || PackageIdentity.IsPackaged) && _download is null ? Visibility.Visible : Visibility.Collapsed;
        Download.IsEnabled = !_busy && LhdcCompanion.CanDownload;
        if (PackageIdentity.IsPackaged) Download.Content = Loc.Get("Lhdc_StoreDisabled");
        StandaloneLink.Visibility = PackageIdentity.IsPackaged ? Visibility.Visible : Visibility.Collapsed;
        bool manage = !PackageIdentity.IsPackaged && LhdcCompanion.StatusKey is "Lhdc_Ready" or "Lhdc_Missing" or "Lhdc_Unpublished";
        Summary.Visibility = LhdcCompanion.IsReady ? Visibility.Collapsed : Visibility.Visible;
        DownloadRow.Visibility = _download != null ? Visibility.Visible : Download.Visibility;
        Manage.Visibility = manage && _download is null ? Visibility.Visible : Visibility.Collapsed;
        UninstallSeparator.Visibility = Uninstall.Visibility = LhdcCompanion.IsDownloaded ? Visibility.Visible : Visibility.Collapsed;
        // A status read leaves the choices usable: only what acts on its result waits for it.
        bool reading = _reads > 0;
        Manage.IsEnabled = CheckUpdates.IsEnabled = Uninstall.IsEnabled = !_busy && !reading;
        Devices.IsEnabled = Rate.IsEnabled = Depth.IsEnabled = Bitrate.IsEnabled = Adaptive.IsEnabled = !_busy;
        Refresh.IsEnabled = !_busy && !reading;
        // The switch only reflects a state the earbud confirmed; an unknown state stays disabled.
        HiRes.IsEnabled = !_busy && !reading && _hiResEnabled.HasValue;
        Apply.IsEnabled = Restore.IsEnabled = !_busy && !reading && Devices.SelectedItem is LhdcDevice;
        Reading.IsActive = reading || _busy;
        Reading.Visibility = Reading.IsActive ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Runs one operation at a time. Its progress shows in the status line, its result or failure in the message
    /// bar; the status line returns to the component's state afterwards whatever happened.
    /// </summary>
    private async Task Operate(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        CardNotice.Hide(Notice);
        Sync();
        try { await action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { CardNotice.ShowError(Notice, ex); }
        finally
        {
            _busy = false;
            Status.Text = StatusText();
            Sync();
        }
    }

    /// <summary>
    /// Runs a status read. Unlike an operation it does not lock the card: the choices stay
    /// usable, and only the buttons that act on the result wait for it. An operation that is
    /// running reads the status itself when it is done, so a read is not started next to it.
    /// </summary>
    private async Task Read(Func<Task> read)
    {
        if (_busy) return;
        _reads++;
        CardNotice.Hide(Notice);
        Sync();
        try { await read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { CardNotice.ShowError(Notice, ex); }
        finally
        {
            _reads--;
            if (!_busy) Status.Text = StatusText();
            Sync();
        }
    }

    /// <summary>The paired earbuds the backend knows, and the one it has selected.</summary>
    private static async Task<(LhdcDevice[] Devices, string? Selected)> QueryDevicesAsync()
    {
        var targets = await LhdcCompanion.Backend.QueryAsync(null, "targets");
        var devices = (targets["devices"] as JsonArray ?? [])
            .Select(d => new LhdcDevice(Text(d, "instance") ?? "", Text(d, "name") ?? "", Text(d, "address") ?? ""))
            .Where(d => d.Instance.Length > 0).ToArray();
        return (devices, Text(targets, "selected_instance"));
    }

    /// <summary>Fills the device list; returns the instance that is selected afterwards.</summary>
    private string? ShowDevices(LhdcDevice[] devices, string? selected)
    {
        s_devices = devices;
        _syncing = true;
        try
        {
            Devices.ItemsSource = devices;
            Devices.SelectedItem = devices.FirstOrDefault(d => d.Instance.Equals(selected, StringComparison.OrdinalIgnoreCase));
        }
        finally { _syncing = false; }
        return (Devices.SelectedItem as LhdcDevice)?.Instance;
    }

    /// <summary>
    /// Reads the device list and the selected earbud's status. With <paramref name="fromCache"/>
    /// the list from the last visit is shown at once and the status read starts right away; the
    /// list is read again next to it, and the status only once more if the selection changed.
    /// </summary>
    private async Task RefreshDevices(bool fromCache = false)
    {
        string? current = (Devices.SelectedItem as LhdcDevice)?.Instance;
        if (fromCache && s_devices is { Length: > 0 } cached)
        {
            current = ShowDevices(cached, current ?? s_snapshot?.Instance);
            var list = QueryDevicesAsync();
            var status = ReadStatus();
            await Task.WhenAll(list, status);
            var (devices, selected) = list.Result;
            // The user may have picked another earbud meanwhile; that choice is kept, and its
            // own read is already running.
            string? before = (Devices.SelectedItem as LhdcDevice)?.Instance;
            string? now = ShowDevices(devices, before ?? selected);
            if (!string.Equals(now, before, StringComparison.OrdinalIgnoreCase)) await ReadStatus();
            return;
        }
        var (fresh, chosen) = await QueryDevicesAsync();
        ShowDevices(fresh, current ?? chosen);
        await ReadStatus();
    }

    private async Task RefreshDevices() => await RefreshDevices(fromCache: false);

    /// <summary>
    /// Reads the selected earbud's status. The backend queries that do not depend on each other
    /// run side by side, and the result is committed to the card in one step, so the card never
    /// shows a half-read state and a read that was overtaken by a newer one changes nothing.
    /// </summary>
    private async Task ReadStatus(bool waitForDevice = false)
    {
        int version = ++_readVersion;
        if (Devices.SelectedItem is not LhdcDevice device)
        {
            Commit(null);
            Observed.Text = Loc.Get("Lhdc_SelectDevice");
            return;
        }
        // The last state known for this earbud is shown while it is read again.
        if (s_snapshot is { } last && last.Instance == device.Instance && _capabilities.Length == 0 && _observedHead.Length == 0)
            Commit(last);
        var backend = LhdcCompanion.Backend;
        var targetTask = backend.QueryAsync(device.Instance, "target");
        var inventoryTask = backend.QueryAsync(device.Instance, "inspect");
        var audio = await backend.QueryAsync(device.Instance, "audio-status");
        var capsTask = ReadCapabilitiesAsync(device, audio);
        var target = await targetTask;
        bool found = target["found"]?.GetValue<bool>() == true;
        bool connected = target["connected"]?.GetValue<bool>() == true;
        bool heyMelody = target["hey_melody"]?.GetValue<bool>() == true;
        // The earbud EncoDeck drives itself is read over its own control channel, which needs
        // no Windows A2DP link; every other earbud goes through the upstream CLI, which needs
        // the earbud to be connected to Windows.
        var hiResTask = heyMelody && _hiRes is not null && _hiRes.CanRead(device, connected)
            ? ReadHiResAsync(device, waitForDevice) : Task.FromResult<(bool?, bool)>((null, false));
        var inventory = await inventoryTask;
        var caps = await capsTask;
        var (hiResEnabled, hiResUnsupported) = await hiResTask;
        if (version != _readVersion) return;

        var entry = (inventory["devices"] as JsonArray ?? []).FirstOrDefault(d => string.Equals(Text(d, "instance_id"), device.Instance, StringComparison.OrdinalIgnoreCase));
        string service = Text(entry, "service") ?? "";
        string mode = service == "BthA2dp" ? Loc.Get("Lhdc_WindowsMode")
            : service == "lhdc-transport" && audio["running"]?.GetValue<bool>() == true ? "LHDC V5" : Loc.Get("Lhdc_UnknownMode");
        var snapshot = new Snapshot(device.Instance, mode, found, heyMelody, caps, hiResEnabled, hiResUnsupported);
        Commit(snapshot);

        if (_capabilitiesStale && !_negotiated)
        {
            // The driver cached the capabilities from before the switch was turned on: let it
            // negotiate again so the lists show what the earbud can really do.
            _negotiated = true;
            Status.Text = Loc.Get("Lhdc_Negotiating");
            if (await RefreshCapabilitiesAsync(device, request: true))
            {
                caps = await ReadCapabilitiesAsync(device, await backend.QueryAsync(device.Instance, "audio-status"));
                if (version != _readVersion) return;
                Commit(snapshot with { Caps = caps });
            }
        }
    }

    private async Task<(bool?, bool)> ReadHiResAsync(LhdcDevice device, bool waitForDevice)
    {
        try
        {
            var state = await _hiRes!.ReadAsync(device, waitForDevice);
            // An earbud that did not answer on its control channel stays unknown.
            return state is null ? (null, false) : (state.Enabled, !state.Supported);
        }
        catch (Exception) { return (null, false); }
    }

    // The parts of the observed line: the mode, then the notes that belong to the negotiation.
    private string _observedHead = "", _observedTail = "";

    /// <summary>Shows a status read on the card. Null clears it: no earbud is selected.</summary>
    private void Commit(Snapshot? snapshot)
    {
        var caps = snapshot?.Caps ?? Capabilities.None;
        _capabilities = caps.Hex;
        _mediaMtu = caps.Mtu;
        _maxKbps = caps.MaxKbps;
        _allowedRates = caps.Rates;
        _allowedDepths = caps.Depths;
        _bitratesByRate = caps.Bitrates;
        // Without a capability set the driver has not negotiated with the earbud yet: the lists
        // that are built from it are the fallback table, not the earbud's own capabilities.
        _capabilitiesMissing = snapshot is not null && caps.Missing;
        _hiResEnabled = snapshot?.HiResEnabled;
        _hiResUnsupported = snapshot?.HiResUnsupported ?? false;
        HiResRow.Visibility = snapshot?.HeyMelody == true ? Visibility.Visible : Visibility.Collapsed;
        // An earbud with Hi-Res on advertises more than the negotiated capability set describes.
        _capabilitiesStale = _hiResEnabled == true && _maxKbps <= 400;
        ApplyInstalledProfile();
        RebuildChoices();
        UpdateHiRes();
        if (snapshot is null)
        {
            _observedHead = _observedTail = "";
            Observed.Text = "";
            RenderLive();
            return;
        }
        s_snapshot = snapshot;
        _observedHead = Loc.Format("Lhdc_Observed", snapshot.Mode);
        _observedTail = "";
        // A driver that has not negotiated with the earbud has no limit to show: say so instead
        // of letting the missing limit look like a negotiated one.
        if (_capabilitiesMissing) _observedTail += " · " + Loc.Get("Lhdc_CapabilitiesNotNegotiated");
        // A stale set only exists when there is a set at all.
        if (_capabilitiesStale && !_capabilitiesMissing) _observedTail += " · " + Loc.Get("Lhdc_NegotiatedStale");
        if (!snapshot.Found) _observedTail += " · " + Loc.Get("Lhdc_DeviceMissing");
        Observed.Text = _observedHead + _observedTail;
        // The negotiated limit is the scale of the live panel.
        RenderLive();
    }

    /// <summary>
    /// Follows what the LHDC service is playing. The values are read straight from what the
    /// service publishes, without a backend process, so the panel can follow the adaptive
    /// control every second without touching the Bluetooth stack or the device tree.
    /// </summary>
    private async void OnLiveTick(DispatcherQueueTimer sender, object args)
    {
        if (_liveQuery) return;
        _liveQuery = true;
        try
        {
            var monitor = _monitor;
            bool ready = LhdcCompanion.IsReady;
            var (live, media, installed) = await Task.Run(() =>
            {
                var status = ready ? LhdcBackend.ReadLiveStatus() : null;
                return (status, monitor.Read(status), ready ? LhdcBackend.InstalledProfile() : null);
            });
            if (sender != _liveTimer || _liveTimer is null) return;
            _media = media;
            _installed = installed;
            Record(live);
            _live = live;
            RenderLive();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally { _liveQuery = false; }
    }

    /// <summary>Adds a sample to the history; a gap of more than a few seconds starts it anew.</summary>
    private static void Record(LhdcLiveStatus? live)
    {
        DateTime now = DateTime.UtcNow;
        if (s_history.Count > 0 && (now - s_history[^1].At).TotalSeconds > 5) s_history.Clear();
        s_history.Add((now, live?.Playing == true ? live.ActiveKbps : 0));
        s_history.RemoveAll(s => (now - s.At).TotalSeconds > HistorySeconds);
        if (live?.CeilingKbps > 0) s_lastCeiling = live.CeilingKbps;
        else if (live?.Playing != true) s_lastCeiling = 0;
    }

    /// <summary>The top of the panel's scale: the negotiated limit, or what has been seen.</summary>
    private int ScaleKbps()
    {
        int top = _maxKbps > 0 ? _maxKbps : 1000;
        top = Math.Max(top, _live?.CeilingKbps ?? 0);
        foreach (var (_, kbps) in s_history) top = Math.Max(top, kbps);
        return top;
    }

    private void RenderLive()
    {
        if (!LhdcCompanion.IsReady || _live is not { } live)
        {
            LivePanel.Visibility = Visibility.Collapsed;
            return;
        }
        LivePanel.Visibility = Visibility.Visible;
        int scale = ScaleKbps();
        var installed = _installed;
        PlayingPanel.Visibility = live.Playing ? Visibility.Visible : Visibility.Collapsed;
        if (!live.Running)
        {
            SetDot("TextFillColorDisabledBrush");
            LiveState.Text = Loc.Get("Lhdc_LiveStopped");
            LiveKbps.Text = "—";
            LiveFormat.Text = "";
        }
        else if (!live.Playing)
        {
            SetDot("TextFillColorDisabledBrush");
            LiveState.Text = Loc.Get("Lhdc_LiveIdle");
            LiveKbps.Text = "—";
            // Idle, the profile the next stream starts with is the useful thing to show.
            LiveFormat.Text = installed is null ? ""
                : Loc.Format("Lhdc_LiveNext", installed.SampleRate / 1000.0, installed.Bits, installed.Kbps);
        }
        else
        {
            // The adaptive control plays a lower tier than its ceiling while the link cannot carry it.
            bool lowered = live.CeilingKbps > 0 && live.ActiveKbps < live.CeilingKbps;
            SetDot(lowered ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");
            LiveState.Text = lowered ? Loc.Format("Lhdc_LiveLowered", live.CeilingKbps) : Loc.Get("Lhdc_LivePlaying");
            LiveKbps.Text = live.ActiveKbps.ToString(System.Globalization.CultureInfo.CurrentCulture);
            LiveFormat.Text = live.SampleRate > 0 ? Loc.Format("Lhdc_LiveNowFormat", live.SampleRate / 1000.0, live.Bits) : "";
        }
        if (!live.Playing) return;
        RenderMedia(_media);

        var limits = new List<string>();
        if (live.Playing && live.CeilingKbps > 0) limits.Add(Loc.Format("Lhdc_LiveCeiling", live.CeilingKbps));
        if (installed is not null) limits.Add(Loc.Get(installed.Adaptive ? "Lhdc_LiveAdaptiveOn" : "Lhdc_LiveAdaptiveOff"));
        if (_maxKbps > 0) limits.Add(Loc.Format("Lhdc_LiveLimit", _maxKbps));
        LiveLimits.Text = string.Join(" · ", limits);

        var playing = s_history.Where(s => s.Kbps > 0).Select(s => s.Kbps).ToArray();
        int changes = 0;
        for (int i = 1; i < s_history.Count; i++)
            if (s_history[i].Kbps > 0 && s_history[i - 1].Kbps > 0 && s_history[i].Kbps != s_history[i - 1].Kbps) changes++;
        LiveRange.Text = playing.Length < 2 ? ""
            : playing.Min() == playing.Max() ? Loc.Format("Lhdc_LiveSteady", playing[0])
            : Loc.Format("Lhdc_LiveRange", playing.Min(), playing.Max(), changes);
        DrawHistory(scale);
    }

    private void RenderMedia(LhdcMediaSample? media)
    {
        bool high = media?.High == true;
        bool skipped = media?.RecentSkipMs > 0;
        BufferLabel.Text = Loc.Get(high ? "Lhdc_BufferHigh" : "Lhdc_Buffer");
        BufferValue.Text = media is null ? "—" : $"{media.QueueMs:0.#} / {media.LimitMs:0.#} ms";
        BufferMeter.Visibility = media is null ? Visibility.Collapsed : Visibility.Visible;
        MediaUnavailable.Visibility = media is null ? Visibility.Visible : Visibility.Collapsed;
        BufferMeter.Value = media is null ? 0 : media.QueueMs / media.LimitMs;
        BufferMeter.ShowPaused = high;
        SkipLabel.Text = skipped ? Loc.Format("Lhdc_RecentSkip", media!.RecentSkipMs!.Value) : Loc.Get("Lhdc_Skipped");
        SkipValue.Text = media?.SkippedMs is double ms ? $"{ms:0.##} ms" : "—";
        string color = skipped ? "SystemFillColorCriticalBrush" : high ? "SystemFillColorCautionBrush" : "";
        if (color.Length > 0) SetDot(color);
        SkipValue.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            skipped ? "SystemFillColorCriticalBrush" : "TextFillColorPrimaryBrush"];
    }

    private void SetDot(string brush) =>
        LiveDot.Fill = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[brush];

    private void OnHistorySizeChanged(object sender, SizeChangedEventArgs e) => DrawHistory(ScaleKbps());

    /// <summary>
    /// Draws the last two minutes as steps: the adaptive control switches between tiers, so a
    /// sloped line between two samples would show rates that were never played.
    /// </summary>
    private void DrawHistory(int scale)
    {
        double width = HistoryCanvas.ActualWidth, height = HistoryCanvas.ActualHeight;
        var points = new Microsoft.UI.Xaml.Media.PointCollection();
        if (width <= 0 || height <= 0 || scale <= 0 || s_history.Count == 0)
        {
            HistoryLine.Points = points;
            HistoryCeiling.Visibility = Visibility.Collapsed;
            return;
        }
        DateTime now = DateTime.UtcNow;
        double Y(int kbps) => height - 2 - (height - 4) * Math.Clamp(kbps / (double)scale, 0, 1);
        double X(DateTime at) => width * (1 - Math.Clamp((now - at).TotalSeconds / HistorySeconds, 0, 1));
        double? previous = null;
        foreach (var (at, kbps) in s_history)
        {
            double x = X(at), y = Y(kbps);
            if (previous is double last) points.Add(new Windows.Foundation.Point(x, last));
            points.Add(new Windows.Foundation.Point(x, y));
            previous = y;
        }
        if (previous is double end) points.Add(new Windows.Foundation.Point(width, end));
        HistoryLine.Points = points;
        if (s_lastCeiling > 0)
        {
            double y = Y(s_lastCeiling);
            HistoryCeiling.X1 = 0; HistoryCeiling.X2 = width;
            HistoryCeiling.Y1 = HistoryCeiling.Y2 = y;
            HistoryCeiling.Visibility = Visibility.Visible;
        }
        else HistoryCeiling.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Reads what the driver negotiated with the earbud. The service publishes the capability set
    /// it negotiated, so the lists are built from exactly what the encoder will be allowed to use.
    /// The answer only depends on the set and the MTU, so it is cached.
    /// </summary>
    private static async Task<Capabilities> ReadCapabilitiesAsync(LhdcDevice device, JsonObject audio)
    {
        string hex = audio["peer_capabilities"]?.GetValue<string>() ?? "";
        int mtu = audio["media_mtu"]?.GetValue<int>() ?? 0;
        if (hex.Length == 0) return Capabilities.None;
        string key = $"{device.Instance}|{hex}|{mtu}";
        if (s_options.TryGetValue(key, out var cached)) return cached;
        // The media MTU narrows the result: the encoder cannot split a frame, so a single frame
        // that does not fit into the negotiated payload is not offered at all. Without a known
        // MTU only the earbud's own ceiling applies.
        var options = await LhdcCompanion.Backend.ProfileOptionsAsync(device.Instance, hex, mtu);
        var rates = options["rates"]?.AsArray();
        var caps = new Capabilities(hex, mtu, options["max_kbps"]?.GetValue<int>() ?? 0,
            rates?.Select(r => r!["sample_rate"]!.GetValue<int>()).ToArray() ?? [],
            options["bits"]?.AsArray().Select(b => b!.GetValue<int>()).ToArray() ?? [],
            rates?.ToDictionary(
                r => r!["sample_rate"]!.GetValue<int>(),
                r => r!["bitrates"]?.AsArray().Select(b => b!.GetValue<int>()).ToArray() ?? []) ?? []);
        s_options[key] = caps;
        return caps;
    }

    private void UpdateHiRes()
    {
        _updating = true;
        try { HiRes.IsOn = _hiResEnabled == true; }
        finally { _updating = false; }
        HiResHint.Text = _hiResEnabled switch
        {
            true => Loc.Get("Lhdc_HiResOn"),
            false => Loc.Get("Lhdc_HiResOff"),
            // An earbud the driver has not negotiated with yet is a different case than one that
            // is simply not connected: the first one waits for a session, the second one for the
            // earbud.
            _ => _hiResUnsupported ? Loc.Get("Lhdc_HiResUnsupported")
                : _capabilitiesMissing ? Loc.Get("Lhdc_HiResNotNegotiated") : Loc.Get("Lhdc_HiResUnknown"),
        };
    }

    /// <summary>
    /// Fills the format choices with the profile the LHDC service really runs with, so the card
    /// shows what is in effect instead of a fixed default. A choice the user already made is
    /// kept: the installed profile is only the starting point.
    /// </summary>
    private void ApplyInstalledProfile()
    {
        if (_userEdited) return;
        var installed = LhdcBackend.InstalledProfile();
        if (installed is null) return;
        _rate = installed.SampleRate;
        _bits = installed.Bits;
        // The bitrate list works on canonical values: 44.1 kHz spells 240 and 480 where the other
        // rates use 256 and 500.
        _preferredCanonical = LhdcBitrates.ToCanonical(installed.SampleRate, installed.Kbps);
        _updating = true;
        try { Adaptive.IsChecked = installed.Adaptive; }
        finally { _updating = false; }
    }

    /// <summary>
    /// Rebuilds the format lists from what the earbud advertises. The lists are the earbud's own
    /// capability table, so a bitrate the earbud will not accept is never offered.
    /// </summary>
    private void RebuildChoices()
    {
        _updating = true;
        try
        {
            int[] rates = _allowedRates.Length > 0 ? _allowedRates : FallbackRates();
            if (!rates.Contains(_rate)) _rate = rates.Contains(48000) ? 48000 : rates[0];
            var rateItems = rates.Select(r => new Choice(r, $"{r / 1000.0:0.#} kHz")).ToArray();
            Rate.ItemsSource = rateItems;
            Rate.SelectedItem = rateItems.FirstOrDefault(c => c.Value == _rate);

            int[] depths = _allowedDepths.Length > 0 ? _allowedDepths : [16, 24];
            if (!depths.Contains(_bits)) _bits = depths.Contains(24) ? 24 : depths[0];
            var depthItems = depths.Select(d => new Choice(d, $"{d} bit")).ToArray();
            Depth.ItemsSource = depthItems;
            Depth.SelectedItem = depthItems.FirstOrDefault(c => c.Value == _bits);

            int[] bitrates = AllowedBitrates(_rate);
            int selected = SelectBitrate(_rate, bitrates, _preferredCanonical);
            var bitrateItems = bitrates.Select(k => new Choice(k, $"{k} kbps")).ToArray();
            Bitrate.ItemsSource = bitrateItems;
            Bitrate.SelectedItem = bitrateItems.FirstOrDefault(c => c.Value == selected);
        }
        finally { _updating = false; }
    }

    /// <summary>
    /// The rates to offer when the driver has not negotiated anything yet. Without a negotiated
    /// capability set only the earbud's Hi-Res state is known, so the choice stays inside what
    /// LHDC V5 guarantees unless the earbud has its Hi-Res switch on.
    /// </summary>
    private int[] FallbackRates() => _hiResEnabled == true ? [44100, 48000, 96000, 192000] : [44100, 48000];

    /// <summary>
    /// The bitrates to offer for a sample rate. With a negotiated capability set this is the
    /// earbud's own table; without one it is the LHDC V5 range, widened when the earbud has its
    /// Hi-Res switch on. 44.1 kHz tops out at 900 kbps because its frames no longer fit the
    /// media payload at 1000 kbps.
    /// </summary>
    private int[] AllowedBitrates(int rate)
    {
        if (_bitratesByRate.TryGetValue(rate, out var allowed) && allowed.Length > 0) return allowed;
        int[] canonical = _hiResEnabled == true
            ? rate == 44100 ? [64, 160, 192, 256, 320, 400, 500, 900] : [64, 160, 192, 256, 320, 400, 500, 900, 1000]
            : [64, 160, 192, 256, 320, 400];
        return canonical.Select(k => LhdcBitrates.ToActual(rate, k)).ToArray();
    }

    /// <summary>
    /// Picks the bitrate that matches the canonical choice. 44.1 kHz spells 240 and 480 where the
    /// other rates use 256 and 500, so both forms are compared on their canonical value.
    /// </summary>
    private static int SelectBitrate(int rate, int[] allowed, int canonical)
    {
        if (allowed.Length == 0) return 400;
        foreach (int kbps in allowed)
            if (LhdcBitrates.ToCanonical(rate, kbps) == canonical) return kbps;
        int? lower = null;
        foreach (int kbps in allowed)
        {
            int value = LhdcBitrates.ToCanonical(rate, kbps);
            if (value > canonical) continue;
            if (lower is null || value > LhdcBitrates.ToCanonical(rate, lower.Value)) lower = kbps;
        }
        if (lower is not null) return lower.Value;
        // The allowed list is never empty here, so this always finds a value.
        return allowed.MinBy(k => LhdcBitrates.ToCanonical(rate, k));
    }

    /// <summary>A string field of a backend result; null when it is missing or not a string.</summary>
    private static string? Text(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private async void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing)
        {
            _negotiated = false;
            await Read(() => ReadStatus());
        }
        Sync();
    }
    private async void OnRefresh(object sender, RoutedEventArgs e) => await Read(RefreshDevices);
    private async void OnApply(object sender, RoutedEventArgs e) => await ChangeMode(true);
    private async void OnRestore(object sender, RoutedEventArgs e) => await ChangeMode(false);

    private void OnRateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (Rate.SelectedItem is not Choice choice) return;
        int canonical = LhdcBitrates.ToCanonical(_rate, (Bitrate.SelectedItem as Choice)?.Value ?? 400);
        _rate = choice.Value;
        _preferredCanonical = canonical;
        _userEdited = true;
        RebuildChoices();
    }

    private void OnBitrateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (Bitrate.SelectedItem is Choice choice) _preferredCanonical = LhdcBitrates.ToCanonical(_rate, choice.Value);
        _userEdited = true;
    }

    private void OnDepthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (Depth.SelectedItem is Choice choice) _bits = choice.Value;
        _userEdited = true;
    }

    private void OnAdaptiveChanged(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        _userEdited = true;
    }

    /// <summary>
    /// Turns the earbud's Hi-Res switch on or off. The switch decides what the earbud advertises
    /// to Windows, so nothing above 400 kbps can be applied while it is off.
    /// </summary>
    private async void OnHiResToggled(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        bool desired = HiRes.IsOn == true;
        // The switch only moves once the earbud confirmed the new state.
        _updating = true;
        try { HiRes.IsOn = _hiResEnabled == true; }
        finally { _updating = false; }
        if (Devices.SelectedItem is not LhdcDevice device || _hiRes is null) return;
        await Operate(async () =>
        {
            var installed = LhdcBackend.InstalledProfile();
            if (!desired && installed is not null && (installed.SampleRate > 48000 || installed.Kbps > 400))
            {
                // The earbud stops advertising more than 400 kbps once the switch is off, so the
                // profile has to come down first. The step is taken here instead of asking the
                // user to apply a lower profile by hand, which is where the switch got stuck:
                // the profile could not be applied while the transport driver was missing.
                var lowered = ClampForHiResOff(installed);
                await ApplyProfileAsync(device, lowered);
                _rate = lowered.SampleRate;
                _bits = lowered.Bits;
                _preferredCanonical = LhdcBitrates.ToCanonical(lowered.SampleRate, lowered.Kbps);
                RebuildChoices();
            }
            Status.Text = Loc.Get("Lhdc_HiResBusy");
            var state = await _hiRes.SetAsync(device, desired);
            _hiResEnabled = state.Enabled;
            _hiResUnsupported = !state.Supported;
            UpdateHiRes();
            // The driver caches what the earbud advertised, so it has to negotiate again. The
            // cache is dropped whether or not the switch itself changed, so the new limits show
            // up without a manual refresh.
            try
            {
                LhdcBackend.RequestCapabilityRefresh();
                _negotiated = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // LHDC is not installed, so there is nothing to renegotiate.
            }
            bool renegotiated = await RefreshCapabilitiesAsync(device, request: false);
            await ReadStatus(waitForDevice: true);
            Status.Text = !renegotiated ? Loc.Get("Lhdc_HiResPending")
                : desired ? Loc.Get("Lhdc_HiResOn") : Loc.Get("Lhdc_HiResOff");
        });
    }

    /// <summary>
    /// Asks the driver to negotiate the earbud's capabilities again and waits for the new set.
    /// The driver caches what the earbud advertised, so a changed Hi-Res switch only shows up
    /// after the next negotiation. Returns false when the driver did not publish a new set.
    /// </summary>
    private async Task<bool> RefreshCapabilitiesAsync(LhdcDevice device, bool request)
    {
        var backend = LhdcCompanion.Backend;
        if (request)
        {
            // A failure here is reported to the user instead of being hidden behind a timeout.
            LhdcBackend.RequestCapabilityRefresh();
            _negotiated = true;
        }
        string previous = _capabilities;
        // The driver renegotiates when its session restarts, which the switch itself triggers; a
        // running stream can take a moment to give the session up.
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
            var audio = await backend.QueryAsync(device.Instance, "audio-status");
            string caps = audio["peer_capabilities"]?.GetValue<string>() ?? "";
            if (caps.Length > 0 && caps != previous) return true;
        }
        return false;
    }

    private async Task ChangeMode(bool lhdc) => await Operate(async () =>
    {
        if (Devices.SelectedItem is not LhdcDevice device) return;
        // The installed profile is the better guess than a fixed default: an empty list must not
        // quietly turn a running profile back into 400 kbps.
        var installed = LhdcBackend.InstalledProfile();
        int rate = (Rate.SelectedItem as Choice)?.Value ?? installed?.SampleRate ?? 48000;
        int bits = (Depth.SelectedItem as Choice)?.Value ?? installed?.Bits ?? 24;
        int kbps = (Bitrate.SelectedItem as Choice)?.Value ?? installed?.Kbps ?? 400;
        var profile = new LhdcProfile(rate, bits, kbps, Adaptive.IsChecked == true);
        Status.Text = Loc.Get("Lhdc_Applying");
        if (lhdc)
        {
            await ApplyProfileAsync(device, profile);
            return;
        }
        await RunDeploymentAsync(device, profile, lhdc: false);
    });

    /// <summary>
    /// Applies a profile to the selected earphone. A bitrate-only change does not need a
    /// deployment: the service re-reads the profile from the registry every second and switches
    /// over in the session that is running. Every other change goes through the deployment,
    /// which probes the earbud's own capabilities.
    /// </summary>
    private async Task ApplyProfileAsync(LhdcDevice device, LhdcProfile profile)
    {
        var backend = LhdcCompanion.Backend;
        Status.Text = Loc.Get("Lhdc_Applying");
        // A bitrate-only change does not need a deployment: the service re-reads the profile from
        // the registry every second and switches over in the session that is running.
        if (await TryApplyInPlaceAsync(device, profile, LhdcBackend.InstalledProfile()))
        {
            _capabilitiesStale = false;
            CardNotice.Show(Notice, InfoBarSeverity.Success, Loc.Get("Lhdc_Applied"));
            // A bitrate-only change leaves the mode and the negotiated capabilities as they
            // were, so there is nothing to read again: the live panel shows the new tier.
            OnLiveTick(_liveTimer!, null!);
            return;
        }
        // Local format validation first; the deployment probes the selected earbud's actual capabilities.
        if (_capabilities.Length > 0 && !_capabilitiesStale)
        {
            try { await backend.ConfigureAsync(device.Instance, _capabilities, profile); }
            catch (IOException)
            {
                // The cached capabilities may be older than the earbud's current state: read them again.
                var audio = await backend.QueryAsync(device.Instance, "audio-status");
                string fresh = audio["peer_capabilities"]?.GetValue<string>() ?? "";
                if (fresh.Length == 0 || fresh == _capabilities) throw;
                await backend.ConfigureAsync(device.Instance, fresh, profile);
            }
        }
        else
        {
            // The driver has not negotiated the earbud's capabilities (yet). The deployment
            // probes the earbud itself, so only the encoder's own table is checked here.
            await backend.QueryAsync(device.Instance, "profile-check", $"{profile.SampleRate}", $"{profile.Bits}", $"{profile.Kbps}");
        }
        await RunDeploymentAsync(device, profile, lhdc: true);
    }

    /// <summary>
    /// Runs the deployment. It takes a while: the script reports the stage it is in, so the card
    /// shows where the wait is instead of only saying that it is waiting.
    /// </summary>
    private async Task RunDeploymentAsync(LhdcDevice device, LhdcProfile profile, bool lhdc)
    {
        var backend = LhdcCompanion.Backend;
        _deploying = true;
        var progress = new Progress<LhdcDeploymentProgress>(p =>
        {
            if (!_deploying) return;
            DeployProgressPanel.Visibility = Visibility.Visible;
            DeployStage.Text = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage
                : $"{p.Detail}（{p.Elapsed.TotalSeconds:F0}s）";
        });
        try
        {
            await backend.ApplyAsync(device.Instance, lhdc, profile, progress);
        }
        finally
        {
            _deploying = false;
            DeployProgressPanel.Visibility = Visibility.Collapsed;
        }
        _capabilitiesStale = false;
        CardNotice.Show(Notice, InfoBarSeverity.Success, Loc.Get("Lhdc_Applied"));
        await ReadStatus();
    }

    /// <summary>
    /// The profile the earbud can carry while its Hi-Res switch is off: at most 48 kHz and
    /// 400 kbps. The bit depth is not part of that limit and stays as it is.
    /// </summary>
    private static LhdcProfile ClampForHiResOff(LhdcInstalledProfile installed) =>
        new(Math.Min(installed.SampleRate, 48000), installed.Bits, Math.Min(installed.Kbps, 400), installed.Adaptive);

    /// <summary>
    /// Applies a bitrate-only change without a deployment. The LHDC service re-reads the profile
    /// from the registry every second, so writing the profile is enough as long as the sample rate
    /// and the bit depth stay the same. Returns false when the change has to go through a
    /// deployment instead; the caller then does that without telling the user anything.
    /// </summary>
    private async Task<bool> TryApplyInPlaceAsync(LhdcDevice device, LhdcProfile profile, LhdcInstalledProfile? installed)
    {
        if (installed is null) return false;
        // Another sample rate or another bit depth needs the audio sub-device to be restarted and
        // the capabilities to be negotiated again, so it always needs a deployment.
        if (installed.SampleRate != profile.SampleRate || installed.Bits != profile.Bits) return false;
        var backend = LhdcCompanion.Backend;
        // The two checks do not depend on each other, so they run side by side.
        var audioTask = backend.QueryAsync(device.Instance, "audio-status");
        var transportTask = UsesLhdcTransportAsync(device);
        JsonObject audio;
        try { audio = await audioTask; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { await transportTask; return false; }
        bool onTransport = await transportTask;
        // The service has to be running for it to pick the new profile up.
        if (audio["running"]?.GetValue<bool>() != true) return false;
        // The service reports whether the current user may write the profile. A service that does
        // not say so is taken to refuse the write, and the deployment does it instead.
        if (audio["profile_editable"]?.GetValue<bool>() != true) return false;
        // The earphone has to be on the LHDC transport already. A pair that still runs on the
        // Windows A2DP driver is asking for a mode change, and writing the profile would leave it
        // on that driver.
        if (!onTransport) return false;
        try { LhdcBackend.ApplyCodecProfile(profile); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        // The service re-reads the profile every second, so the new ceiling shows up within
        // a moment. What it publishes is read in-process, so it can be checked often and the
        // card answers as soon as the service has switched. The tier the service plays is not
        // the proof on its own: with the adaptive control on it plays a lower tier than the
        // ceiling it was given, so the weaker checks only count once the service has had its
        // second to re-read the profile.
        DateTime started = DateTime.UtcNow, deadline = started.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
            var live = await Task.Run(LhdcBackend.ReadLiveStatus);
            if (live is null || !live.Running) return false;
            // The ceiling is the value the service was given: the upper limit with the
            // adaptive control on, the fixed tier with it off. Both forms fit the ceiling.
            if (live.CeilingKbps == profile.Kbps) return true;
            if (DateTime.UtcNow - started < TimeSpan.FromSeconds(1.2)) continue;
            // A fixed tier has to be the tier the service plays.
            if (!profile.Adaptive && live.ActiveKbps == profile.Kbps) return true;
            // With the adaptive control on the service may play a lower tier than the
            // ceiling it was given, so a tier at or below the new ceiling is enough.
            if (profile.Adaptive && live.ActiveKbps > 0 && live.ActiveKbps <= profile.Kbps) return true;
            // A service that is running but not playing has nothing to observe yet: the
            // profile it was given is the one the next stream starts with.
            if (live.ActiveKbps == 0 && live.CeilingKbps == 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the earphone is bound to the LHDC transport driver. The audio service reports the
    /// rate it plays, but not which driver the earphone is on.
    /// </summary>
    private async Task<bool> UsesLhdcTransportAsync(LhdcDevice device)
    {
        try
        {
            var backend = LhdcCompanion.Backend;
            var inventory = await backend.QueryAsync(device.Instance, "inspect");
            var entry = (inventory["devices"] as JsonArray ?? []).FirstOrDefault(d =>
                string.Equals(Text(d, "instance_id"), device.Instance, StringComparison.OrdinalIgnoreCase));
            return string.Equals(Text(entry, "service"), "lhdc-transport", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await Operate(async () =>
    {
        Status.Text = Loc.Get("Component_Checking");
        var outcome = await LhdcCompanion.CheckForUpdateAsync(App.Instance.Host.Settings.Current.IncludePrereleaseUpdates, force: true);
        CardNotice.Show(Notice, outcome is ComponentUpdateOutcome.Available or ComponentUpdateOutcome.UpToDate ? InfoBarSeverity.Success : InfoBarSeverity.Warning, outcome switch
        {
            ComponentUpdateOutcome.Available => Loc.Format("Component_UpdateFound", LhdcCompanion.UpdateTarget?.Version ?? LhdcCompanion.OnlineRelease?.Version),
            ComponentUpdateOutcome.UpToDate => Loc.Get("Component_UpToDate"),
            ComponentUpdateOutcome.RateLimited => Loc.Get("Component_RateLimited"),
            ComponentUpdateOutcome.Offline => Loc.Get("Component_Offline"),
            _ => Loc.Get("Component_CheckFailed"),
        });
    });

    private async void OnUninstall(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new ContentDialog
        {
            Title = Loc.Get("Lhdc_UninstallTitle"),
            Content = new TextBlock { Text = Loc.Get("Lhdc_UninstallBody"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.Get("Component_Uninstall"),
            CloseButtonText = Loc.Get("Lhdc_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await CardNotice.ShowDialogAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;
        await Operate(async () =>
        {
            await LhdcCompanion.UninstallAsync();
            Devices.ItemsSource = null;
            s_devices = null;
            s_snapshot = null;
            s_options.Clear();
            Commit(null);
            CardNotice.Show(Notice, InfoBarSeverity.Success, Loc.Get("Lhdc_Uninstalled"));
        });
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _download?.Cancel();
    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (!LhdcCompanion.CanDownload) return;
        await Operate(async () =>
        {
            using var cancellation = new CancellationTokenSource();
            _download = cancellation;
            Progress.Visibility = Cancel.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = true;
            Status.Text = Loc.Get("Lhdc_Downloading");
            Sync();
            try
            {
                var progress = new Progress<UpdateDownloadProgress>(p =>
                {
                    if (_download != cancellation) return;
                    Progress.IsIndeterminate = false;
                    Progress.Value = p.Total > 0 ? 100.0 * p.Received / p.Total : 0;
                    Status.Text = Loc.Format("Lhdc_DownloadProgress", p.Received / 1048576.0, p.Total / 1048576.0);
                });
                await LhdcCompanion.DownloadAsync(progress, cancellation.Token);
                await RefreshDevices();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                CardNotice.Show(Notice, InfoBarSeverity.Informational, Loc.Get("Lhdc_Cancelled"));
            }
            finally { _download = null; Progress.Visibility = Cancel.Visibility = Visibility.Collapsed; }
        });
    }
}
