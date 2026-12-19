// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Forms = System.Windows.Forms;

namespace NekoDrop;

/// <summary>
/// View-model wrapper around a nearby <see cref="Device"/> for the drag floating window,
/// keeping multi-device selection, batch completion memory, and drag-hover state separate
/// from the shared <see cref="Device"/> model.
/// </summary>
public sealed class FloatTarget : Observable, IDisposable
{
    public Device Device { get; }
    bool _selected, _dragHot, _batchSent;

    public FloatTarget(Device device)
    {
        Device = device;
        Device.PropertyChanged += OnDeviceChanged;
    }

    public string Id => Device.Id;
    public string Name => Device.Name;
    public string Glyph => Device.Glyph;
    public string Status => Device.Status;
    public double Progress => Device.Progress;
    public string State => Device.State;
    public bool Busy => Device.Busy;
    public bool ConfirmCancel => Device.ConfirmCancel;
    public bool CanCancel => Device.CanCancel;
    public bool IsDefault => Device.IsDefault;

    public string ProtocolLabel => Device.Protocol switch
    {
        "mta2" => L.T("mta.tag"),
        LocalSendEngine.ProtocolName => "LocalSend",
        QuickShareEngine.Protocol => "Quick Share",
        HuaweiShareEngine.Protocol => L.T("drag.proto.huawei"),
        _ when PluginHost.IsPluginProtocol(Device.Protocol) =>
            (App.Instance as App)?.Plugins.ForProtocol(Device.Protocol)?.Manifest.DisplayName ?? Device.Protocol["plugin:".Length..],
        _ => "AirDrop",
    };

    public bool Selected
    {
        get => _selected;
        set { Set(ref _selected, value); }
    }

    public bool IsDragHot
    {
        get => _dragHot;
        set { Set(ref _dragHot, value); Raise(nameof(ExpandSubtitle)); }
    }

    /// <summary>Remembers that this device already succeeded for the current staged file batch.</summary>
    public bool BatchSent
    {
        get => _batchSent;
        set
        {
            Set(ref _batchSent, value);
            Raise(nameof(IsBatchSent));
            Raise(nameof(IsSelectable));
            Raise(nameof(StagedSubtitle));
        }
    }

    public bool IsBusy => Device.Busy || Device.State is "asking" or "sending" or "finishing";
    public bool IsBatchSent => !IsBusy && (Device.State == "sent" || _batchSent);
    public bool IsError => !IsBusy && Device.State is "declined" or "failed" or "partial";
    public bool IsSelectable => !IsBusy && !IsBatchSent && !IsError;

    public string ExpandSubtitle => _dragHot ? L.T("drag.dropNow") : ProtocolLabel;

    public string StagedSubtitle
    {
        get
        {
            if (Device.ConfirmCancel) return L.T("transfer.confirmCancel");
            if (IsBatchSent) return L.T("send.sent");
            return Device.Status;
        }
    }

    public string ToolTipText => $"{Name} · {ProtocolLabel}\n{StagedSubtitle}";

    void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Device.State == "sent") _batchSent = true;
        else if (Device.State is "asking" or "sending" or "declined" or "failed" or "partial") _batchSent = false;

        Raise(nameof(Name));
        Raise(nameof(Glyph));
        Raise(nameof(Status));
        Raise(nameof(Progress));
        Raise(nameof(State));
        Raise(nameof(Busy));
        Raise(nameof(ConfirmCancel));
        Raise(nameof(CanCancel));
        Raise(nameof(IsDefault));
        Raise(nameof(ProtocolLabel));
        Raise(nameof(IsBusy));
        Raise(nameof(IsBatchSent));
        Raise(nameof(IsError));
        Raise(nameof(IsSelectable));
        Raise(nameof(ExpandSubtitle));
        Raise(nameof(StagedSubtitle));
        Raise(nameof(ToolTipText));
    }

    public void Dispose() => Device.PropertyChanged -= OnDeviceChanged;
}

/// <summary>One staged file or web URL chip inside the floating window.</summary>
public sealed record StagedItem(string Path, string Name, bool Invalid);

/// <summary>
/// Progressive three-stage drag-and-drop floating window supporting both 1-to-1
/// direct drops and 1-to-N concurrent multi-device sending:
/// Stage 1 (Peek Pill) -> Stage 2 (Hover-Expanded Dual-Zone Card) -> Stage 3 (Staged Multi-Device Dispatch).
/// </summary>
public partial class DragFloatWindow : Window
{
    enum FloatStage { Hidden, Pill, Expand, Staged }
    enum CtaAction { None, Send, Retry, Done }

    static App A => App.Instance;

    readonly ObservableCollection<FloatTarget> _targets = [];
    readonly ObservableCollection<FloatTarget> _expandTargets = [];
    readonly ObservableCollection<StagedItem> _stagedItems = [];
    readonly List<string> _stagedFiles = [];
    readonly HashSet<string> _batchDispatched = new(StringComparer.Ordinal);
    readonly DefaultAutoDispatch _defaultAuto = new();

    readonly System.Windows.Threading.DispatcherTimer _hoverExpandTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly System.Windows.Threading.DispatcherTimer _leaveTimer = new() { Interval = TimeSpan.FromMilliseconds(280) };
    readonly System.Windows.Threading.DispatcherTimer _dragEndTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    readonly System.Windows.Threading.DispatcherTimer _autoCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(3500) };
    readonly System.Windows.Threading.DispatcherTimer _armTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly System.Windows.Threading.DispatcherTimer _defaultWaitTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    FloatStage _stage = FloatStage.Hidden;
    CtaAction _ctaAction = CtaAction.None;
    System.Drawing.Point _anchorScreenPoint;
    bool _subscribed;
    bool _pinned;
    bool _dragLiftTopmost;
    bool _chipsOpen;
    bool _spinning;
    bool _snapshotMode;
    bool _repositioning;
    bool _pillPressed;
    bool _pillDragged;
    Point _pillDownPoint;
    HwndSource? _hwndSource;
    Device? _armed;

    /// <summary>True while expanded or staged (discovery should run and service stays awake).</summary>
    public bool IsLooking => IsVisible && _stage is FloatStage.Expand or FloatStage.Staged;

    /// <summary>True while showing the staged multi-device dispatch view.</summary>
    public bool IsStagedVisible => IsVisible && _stage == FloatStage.Staged;

    /// <summary>True while the staged view lists this device, with the state of its send.</summary>
    public bool ShowsSendTo(string deviceId) => IsStagedVisible && _targets.Any(t => t.Id == deviceId);

    public DragFloatWindow()
    {
        InitializeComponent();
        _pinned = A.Settings.DragFloatPinned;
        ExpandDeviceList.ItemsSource = _expandTargets;
        StagedDeviceList.ItemsSource = _targets;
        StagedChipsList.ItemsSource = _stagedItems;

        _hoverExpandTimer.Tick += (_, _) =>
        {
            _hoverExpandTimer.Stop();
            if (_stage == FloatStage.Pill) EnterExpand();
        };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            if (_stage != FloatStage.Expand || IsCursorInsideWindow()) return;
            if (Native.AnyDragButtonDown()) EnterPill(keepAnchor: true);
            else ShutImmediate();
        };
        _dragEndTimer.Tick += (_, _) =>
        {
            _dragEndTimer.Stop();
            if (_stage is FloatStage.Pill or FloatStage.Expand && !Native.AnyDragButtonDown())
                ShutImmediate();
        };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            if (_stage == FloatStage.Staged && !_pinned && !IsMouseOver && IsBatchCompletelySent())
                ShutAnimated();
        };
        _armTimer.Tick += (_, _) => DisarmCancel();
        _defaultWaitTimer.Tick += (_, _) => PollDefaultAutoSend();

        SourceInitialized += (_, _) =>
        {
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProc);
            Native.SetFloatingExStyle(this, noActivate: _stage != FloatStage.Staged);
            ApplyTopmost();
            Reposition();
        };
        SizeChanged += (_, _) =>
        {
            if (!_snapshotMode && !_repositioning && IsVisible) Reposition();
        };
        MouseEnter += (_, _) => _autoCloseTimer.Stop();
        MouseLeave += (_, _) => CheckAutoDismiss();
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += (_, _) =>
        {
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            StopAllTimers();
            DisarmCancel();
            UnsubscribeModel();
            ClearTargets();
        };
    }

    // --------------------------------------------------------- public triggers

    /// <summary>Shows the Stage 1 compact peek pill without waking On-Demand Wi-Fi.</summary>
    public void ShowPeek()
    {
        if (_stage == FloatStage.Staged && IsVisible)
        {
            // Temporarily lift above the drag source so the user can drop additional files to append,
            // even when the Stage 3 card is currently unpinned behind another window.
            _dragLiftTopmost = true;
            ApplyTopmost();
            return;
        }
        _dragEndTimer.Stop();
        _leaveTimer.Stop();
        _autoCloseTimer.Stop();
        _anchorScreenPoint = Forms.Cursor.Position;
        SubscribeModel();
        SyncTargets();
        EnterPill(keepAnchor: false);
    }

    /// <summary>Called when the user releases the mouse button during an external drag.</summary>
    public void OnGlobalDragEnded()
    {
        _hoverExpandTimer.Stop();
        if (_dragLiftTopmost)
        {
            _dragLiftTopmost = false;
            ApplyTopmost();
        }
        if (_stage is FloatStage.Pill or FloatStage.Expand)
        {
            // Short grace window so WPF's Drop handler runs first if the user dropped onto us.
            _dragEndTimer.Stop();
            _dragEndTimer.Start();
        }
    }

    /// <summary>Immediately hides the floating window and stops discovery when idle.</summary>
    public void ShutImmediate()
    {
        var wasLooking = IsLooking;
        StopAllTimers();
        DisarmCancel();
        _stage = FloatStage.Hidden;
        _dragLiftTopmost = false;
        _chipsOpen = false;
        _stagedFiles.Clear();
        _stagedItems.Clear();
        _batchDispatched.Clear();
        _defaultAuto.Reset();
        SpinWaiting(false);
        ApplyTopmost();
        if (IsVisible) Hide();
        UnsubscribeModel();
        if (wasLooking) A.NotifyFloatClosed();
    }

    void ShutAnimated()
    {
        if (!IsVisible) { ShutImmediate(); return; }
        Motion.FadeOut(MotionHost, SlideOffset(12), ShutImmediate, 150);
    }

    /// <summary>Re-docks the floating window immediately after the user changes its dock edge in Settings.</summary>
    public void ApplyDockFromSettings()
    {
        if (!IsVisible || _snapshotMode) return;
        UpdateLayout();
        Reposition();
    }

    /// <summary>Refreshes theme-dependent brand visuals, shadows and framed styling after switching themes.</summary>
    public void RefreshThemeVisuals()
    {
        var theme = Theme.Current;
        PillAirMark.Visibility = theme.UseCatMark ? Visibility.Collapsed : Visibility.Visible;
        CardAirMark.Visibility = theme.UseCatMark ? Visibility.Collapsed : Visibility.Visible;
        PillShadow.Opacity = 0.16 * theme.ShadowScale;
        CardShadow.Opacity = 0.20 * theme.ShadowScale;
        PillPanel.SetResourceReference(Border.BackgroundProperty, "FloatPillBg");
        CardPanel.SetResourceReference(Border.BackgroundProperty, "FloatCardBg");
        PillIconDisc.SetResourceReference(System.Windows.Shapes.Shape.StrokeThicknessProperty, "SkinOutlineStroke");
        PillBadge.SetResourceReference(Border.BorderThicknessProperty, "SkinOutline");
        UpdatePinVisual();
    }

    /// <summary>Builds a detached preview instance in a given stage for --snapshot.</summary>
    public static DragFloatWindow ForSnapshot(string stage)
    {
        var w = new DragFloatWindow { _snapshotMode = true };
        w.SubscribeModel();
        w.SyncTargets();
        switch (stage)
        {
            case "pill":
                w.ApplyStageVisuals(FloatStage.Pill);
                break;
            case "expand":
                w.ApplyStageVisuals(FloatStage.Expand);
                break;
            case "staged-pinned":
                w.SetStagedFiles(A.Model.Files.Count > 0 ? A.Model.Files : [@"C:\Users\me\Pictures\IMG_2048.HEIC", @"C:\Users\me\Documents\Plan.pdf"], append: false);
                foreach (var t in w._targets.Where(x => x.IsSelectable).Take(2)) t.Selected = true;
                w._pinned = true;
                w.ApplyStageVisuals(FloatStage.Staged);
                break;
            default:
                w.SetStagedFiles(A.Model.Files.Count > 0 ? A.Model.Files : [@"C:\Users\me\Pictures\IMG_2048.HEIC", @"C:\Users\me\Documents\Plan.pdf"], append: false);
                foreach (var t in w._targets.Where(x => x.IsSelectable).Take(2)) t.Selected = true;
                w._pinned = false;
                w.ApplyStageVisuals(FloatStage.Staged);
                break;
        }
        return w;
    }

    // --------------------------------------------------------- stage transitions

    void EnterPill(bool keepAnchor)
    {
        var wasLooking = IsLooking;
        _hoverExpandTimer.Stop();
        _leaveTimer.Stop();
        _dragLiftTopmost = false;
        if (!keepAnchor) _anchorScreenPoint = Forms.Cursor.Position;
        ApplyStageVisuals(FloatStage.Pill);
        ApplyTopmost();
        if (!IsVisible)
        {
            Show();
            Motion.FadeIn(MotionHost, SlideOffset(10), 180);
        }
        Native.SetFloatingExStyle(this, noActivate: true);
        UpdateLayout();
        Reposition();
        if (wasLooking) A.NotifyFloatClosed();
    }

    void EnterExpand()
    {
        _hoverExpandTimer.Stop();
        _dragEndTimer.Stop();
        _dragLiftTopmost = false;
        ApplyStageVisuals(FloatStage.Expand);
        ApplyTopmost();
        if (!IsVisible) Show();
        Native.SetFloatingExStyle(this, noActivate: true);
        UpdateLayout();
        Reposition();
        Motion.FadeIn(CardHost, 8, 170);
        // Only wake the radio / start discovery once the pointer explicitly enters the pill.
        A.StartLookingForFloat();
    }

    void EnterStaged(bool autoPreselect = true)
    {
        _hoverExpandTimer.Stop();
        _leaveTimer.Stop();
        _dragEndTimer.Stop();
        _dragLiftTopmost = false;
        if (!_snapshotMode) _pinned = A.Settings.DragFloatPinned;
        ApplyStageVisuals(FloatStage.Staged);
        if (!IsVisible) Show();
        Native.SetFloatingExStyle(this, noActivate: false);
        ApplyTopmost();
        UpdateLayout();
        Reposition();
        Activate();
        A.StartLookingForFloat();
        // Auto-select online default devices (or single idle device) when staging manually.
        if (autoPreselect) AutoPreselectSingleTarget();
        RefreshStagedUi();
    }

    void ApplyStageVisuals(FloatStage stage)
    {
        _stage = stage;
        PillHost.Visibility = stage == FloatStage.Pill ? Visibility.Visible : Visibility.Collapsed;
        CardHost.Visibility = stage is FloatStage.Expand or FloatStage.Staged ? Visibility.Visible : Visibility.Collapsed;
        ExpandBody.Visibility = stage == FloatStage.Expand ? Visibility.Visible : Visibility.Collapsed;
        StagedBody.Visibility = stage == FloatStage.Staged ? Visibility.Visible : Visibility.Collapsed;
        PinButton.Visibility = stage == FloatStage.Staged ? Visibility.Visible : Visibility.Collapsed;
        AppendHintBadge.Visibility = Visibility.Collapsed;

        SetPillHighlight(false);
        SetStageZoneHighlight(false);
        RefreshThemeVisuals();
        RefreshAllUi();
    }

    internal static bool ShouldBeTopmost(bool isDraggingStage, bool pinned, bool dragLift) =>
        isDraggingStage || pinned || dragLift;

    void ApplyTopmost()
    {
        if (_snapshotMode) return;
        var want = ShouldBeTopmost(_stage is FloatStage.Pill or FloatStage.Expand, _pinned, _dragLiftTopmost);
        if (Topmost != want) Topmost = want;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOVING && !_snapshotMode)
            Native.ClampMovingRect(lParam);
        return IntPtr.Zero;
    }

    void Reposition()
    {
        if (_snapshotMode) return;
        Native.DockFloat(this, _anchorScreenPoint, A.Settings.DragFloatDock, A.Settings.DragFloatAnchor,
            A.Settings.DragFloatX, A.Settings.DragFloatY);
    }

    static double SlideOffset(double amount) => A.Settings.DragFloatDock switch
    {
        "top" => -amount,
        "bottom" => amount,
        "custom" => A.Settings.DragFloatY is >= 0 and < 0.5 ? -amount : amount,
        _ => A.Settings.DragFloatAnchor is >= 0 and < 0.5 ? -amount : (Native.TaskbarEdgeAtCursor() == 1 ? -amount : amount),
    };

    // --------------------------------------------------------- model sync

    void SubscribeModel()
    {
        if (_subscribed) return;
        _subscribed = true;
        A.Model.Devices.CollectionChanged += OnDevicesChanged;
        A.Model.PropertyChanged += OnModelChanged;
        A.DefaultTargetsChanged += OnDefaultTargetsChanged;
    }

    void UnsubscribeModel()
    {
        if (!_subscribed) return;
        _subscribed = false;
        A.Model.Devices.CollectionChanged -= OnDevicesChanged;
        A.Model.PropertyChanged -= OnModelChanged;
        A.DefaultTargetsChanged -= OnDefaultTargetsChanged;
    }

    void OnDefaultTargetsChanged()
    {
        SyncTargets();
        RefreshAllUi();
    }

    void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncTargets();
        if (_stage == FloatStage.Staged)
        {
            if (_defaultAuto.IsWaiting) PollDefaultAutoSend();
            else AutoPreselectSingleTarget();
        }
        RefreshAllUi();
        CheckAutoDismiss();
    }

    void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppModel.Air) or nameof(AppModel.Detail) or nameof(AppModel.Looking)
            or nameof(AppModel.DiscoveryBeaconUnavailable) or nameof(AppModel.ContactsOnly)
            or nameof(AppModel.MtaOn) or nameof(AppModel.LocalSendOn) or nameof(AppModel.XiaomiOn))
        {
            RefreshAllUi();
        }
    }

    void SyncTargets()
    {
        var live = A.Model.Devices.Where(d => !d.ForAsk).ToList();
        var liveIds = live.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        for (var i = _targets.Count - 1; i >= 0; i--)
        {
            if (liveIds.Contains(_targets[i].Id)) continue;
            var gone = _targets[i];
            gone.PropertyChanged -= OnTargetChanged;
            gone.Dispose();
            _targets.RemoveAt(i);
        }

        foreach (var d in live)
        {
            if (_targets.Any(t => t.Id == d.Id)) continue;
            var t = new FloatTarget(d);
            t.PropertyChanged += OnTargetChanged;
            _targets.Add(t);
        }

        // Keep default devices at the front of the grid while preserving relative order.
        var ordered = _targets.OrderByDescending(t => t.IsDefault).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var cur = _targets.IndexOf(ordered[i]);
            if (cur != i && cur >= 0) _targets.Move(cur, i);
        }

        _expandTargets.Clear();
        foreach (var t in _targets.Take(6)) _expandTargets.Add(t);
    }

    void ClearTargets()
    {
        foreach (var t in _targets)
        {
            t.PropertyChanged -= OnTargetChanged;
            t.Dispose();
        }
        _targets.Clear();
        _expandTargets.Clear();
    }

    void OnTargetChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FloatTarget.State) or nameof(FloatTarget.Busy)
            or nameof(FloatTarget.Selected) or nameof(FloatTarget.IsBatchSent)
            or nameof(FloatTarget.ConfirmCancel))
        {
            RefreshStagedUi();
            CheckAutoDismiss();
        }
    }

    void AutoPreselectSingleTarget()
    {
        if (_batchDispatched.Count > 0 || _defaultAuto.SessionActive || _targets.Any(t => t.Selected)) return;
        var idle = _targets.Where(t => t.IsSelectable).ToList();
        var defaults = idle.Where(t => t.IsDefault).ToList();
        if (defaults.Count > 0)
        {
            foreach (var d in defaults) d.Selected = true;
            return;
        }
        if (idle.Count == 1) idle[0].Selected = true;
    }

    // --------------------------------------------------------- UI refresh

    void RefreshAllUi()
    {
        RefreshPillUi();
        RefreshExpandUi();
        RefreshStagedUi();
    }

    void RefreshPillUi()
    {
        var defaults = A.DefaultTargets;
        PillTitleText.Text = defaults.Count switch
        {
            0 => L.T("drag.pill"),
            1 => L.F("drag.pillDefaultOne", defaults[0].Name),
            _ => L.F("drag.pillDefaultMany", defaults.Count),
        };
        var count = _targets.Count;
        if (count > 0)
        {
            PillBadgeText.Text = L.F("drag.onlineCount", count);
            PillBadge.SetResourceReference(Border.BackgroundProperty, "AccentSubtle");
            PillBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            PillBadge.Visibility = Visibility.Visible;
        }
        else if (A.Model.Air == "standby")
        {
            PillBadgeText.Text = L.T("drag.standbyTag");
            PillBadge.SetResourceReference(Border.BackgroundProperty, "CardHover");
            PillBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
            PillBadge.Visibility = Visibility.Visible;
        }
        else
        {
            PillBadge.Visibility = Visibility.Collapsed;
        }
    }

    void RefreshExpandUi()
    {
        var count = _targets.Count;
        var air = A.Model.Air;
        ExpandCountText.Text = count > 0
            ? L.F("drag.nearbyCount", count)
            : air is "starting" or "standby" ? L.T("drag.wakingShort") : L.T("drag.scanningShort");

        ExpandDeviceList.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ExpandEmptyCard.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var shouldSpin = false;
        if (count == 0)
        {
            var blocked = IsAirBlocked();
            if (blocked)
            {
                ExpandEmptyTitle.Text = BlockedSummary(air).Title;
                ExpandEmptySub.Text = L.T("drag.stageAnyway");
            }
            else if (air is "starting" or "standby")
            {
                shouldSpin = _stage == FloatStage.Expand;
                ExpandEmptyTitle.Text = L.T("drag.wakingTitle");
                ExpandEmptySub.Text = L.T("drag.stageAnyway");
            }
            else
            {
                shouldSpin = _stage == FloatStage.Expand;
                ExpandEmptyTitle.Text = L.T("radar.looking");
                ExpandEmptySub.Text = A.Model.ContactsOnly > 0 ? L.T("radar.contactsOnly")
                    : A.Model.DiscoveryBeaconUnavailable ? L.T("radar.noBeacon") : L.T("drag.stageAnyway");
            }
        }
        ExpandSpinnerHost.Visibility = shouldSpin ? Visibility.Visible : Visibility.Collapsed;
        SpinWaiting(shouldSpin || (_stage == FloatStage.Staged && _targets.Count == 0 && !IsAirBlocked()));
    }

    void RefreshStagedUi()
    {
        // Staged file summary
        var count = _stagedFiles.Count;
        if (count == 0)
        {
            StagedGlyph.Text = "\uE8A5";
            StagedSummaryText.Text = L.T("pick.files");
            StagedMetaText.Text = "";
        }
        else
        {
            var allUrls = _stagedFiles.All(SendRules.IsSendableUrl);
            StagedGlyph.Text = allUrls ? "\uE71B" : "\uE8A5";
            var first = SendRules.Name(_stagedFiles[0]);
            StagedSummaryText.Text = count == 1 ? first : L.F("send.summary", first, count, count - 1);
            var bytes = allUrls ? 0 : SumFileBytes(_stagedFiles);
            var detail = allUrls ? L.T("drag.linksTag") : bytes > 0 ? FormatSize(bytes) : "";
            var toggleText = L.T(_chipsOpen ? "drag.hideChips" : "drag.showChips");
            StagedMetaText.Text = detail.Length > 0
                ? $"{L.F("done.items", count)} · {detail} · {toggleText}"
                : $"{L.F("done.items", count)} · {toggleText}";
        }
        StagedChipsHost.Visibility = _chipsOpen && count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Inline SendRules validation (skipped for synthetic --snapshot paths that do not exist on disk).
        var problem = _snapshotMode ? null : SendRules.Check(_stagedFiles);
        if (problem is not null)
        {
            StagedWarningText.Text = problem.Lead;
            StripInvalidButton.Visibility = problem.Kind is SendProblemKind.Folder or SendProblemKind.Missing or SendProblemKind.NotRegular
                ? Visibility.Visible : Visibility.Collapsed;
            StagedWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            StagedWarningBanner.Visibility = Visibility.Collapsed;
        }

        // Device counts & selection state
        var selectable = _targets.Where(t => t.IsSelectable).ToList();
        var selected = selectable.Where(t => t.Selected).ToList();
        var busyCount = _targets.Count(t => t.IsBusy);
        var failed = _targets.Where(t => t.IsError).ToList();
        var sentCount = _targets.Count(t => t.IsBatchSent);

        SelectedCountText.Text = L.F("drag.selectedRatio", selected.Count, _targets.Count);
        var allSelected = selectable.Count > 0 && selected.Count == selectable.Count;
        SelectAllButton.Visibility = selectable.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectAllButton.Content = L.T(allSelected ? "drag.unselectAll" : "drag.selectAll");

        // Device grid vs empty/blocked card
        var hasDevices = _targets.Count > 0;
        StagedDeviceScroll.Visibility = hasDevices ? Visibility.Visible : Visibility.Collapsed;
        StagedEmptyCard.Visibility = hasDevices ? Visibility.Collapsed : Visibility.Visible;
        if (!hasDevices)
        {
            var air = A.Model.Air;
            if (IsAirBlocked())
            {
                var b = BlockedSummary(air);
                StagedEmptyGlyph.Text = b.Glyph;
                StagedEmptyGlyph.SetResourceReference(TextBlock.ForegroundProperty, b.Brush);
                StagedEmptyGlyph.Visibility = Visibility.Visible;
                StagedSpinnerHost.Visibility = Visibility.Collapsed;
                StagedEmptyTitle.Text = b.Title;
                StagedEmptySub.Text = b.Sub;
                StagedEmptyAction.Content = b.Action;
                StagedEmptyAction.Visibility = Visibility.Visible;
            }
            else if (air == "standby")
            {
                StagedEmptyGlyph.Visibility = Visibility.Collapsed;
                StagedSpinnerHost.Visibility = Visibility.Visible;
                StagedEmptyTitle.Text = L.T("drag.wakingTitle");
                StagedEmptySub.Text = L.T("radar.standby");
                StagedEmptyAction.Content = L.T("radar.wake");
                StagedEmptyAction.Visibility = Visibility.Visible;
            }
            else
            {
                StagedEmptyGlyph.Visibility = Visibility.Collapsed;
                StagedSpinnerHost.Visibility = Visibility.Visible;
                StagedEmptyTitle.Text = air == "starting" ? L.T("drag.wakingTitle") : L.T("radar.looking");
                StagedEmptySub.Text = A.Model.ContactsOnly > 0 ? L.T("radar.contactsOnly")
                    : A.Model.DiscoveryBeaconUnavailable ? L.T("radar.noBeacon") : L.T("radar.lookingHint");
                StagedEmptyAction.Visibility = Visibility.Collapsed;
            }
        }
        SpinWaiting((_stage == FloatStage.Expand && _targets.Count == 0 && !IsAirBlocked())
                    || (_stage == FloatStage.Staged && _targets.Count == 0 && !IsAirBlocked()));

        // Primary CTA button
        if (count == 0)
        {
            _ctaAction = CtaAction.None;
            PrimarySendButton.IsEnabled = false;
            PrimarySendButton.Content = L.T("pick.files");
        }
        else if (problem is not null)
        {
            _ctaAction = CtaAction.None;
            PrimarySendButton.IsEnabled = false;
            PrimarySendButton.Content = L.T("drag.fixFilesFirst");
        }
        else if (selected.Count > 0)
        {
            _ctaAction = CtaAction.Send;
            PrimarySendButton.IsEnabled = true;
            PrimarySendButton.Content = busyCount > 0 || sentCount > 0
                ? L.F("drag.sendMore", selected.Count)
                : selected.Count == 1
                    ? L.F("drag.sendOne", selected[0].Name)
                    : L.F("drag.sendMany", selected.Count);
        }
        else if (busyCount > 0)
        {
            _ctaAction = CtaAction.None;
            PrimarySendButton.IsEnabled = false;
            PrimarySendButton.Content = L.F("drag.sendingMany", busyCount);
        }
        else if (failed.Count > 0)
        {
            _ctaAction = CtaAction.Retry;
            PrimarySendButton.IsEnabled = true;
            PrimarySendButton.Content = L.F("drag.retryFailed", failed.Count);
        }
        else if (sentCount > 0)
        {
            _ctaAction = CtaAction.Done;
            PrimarySendButton.IsEnabled = true;
            PrimarySendButton.Content = L.F("drag.allDone", sentCount);
        }
        else
        {
            _ctaAction = CtaAction.None;
            PrimarySendButton.IsEnabled = false;
            PrimarySendButton.Content = L.T("drag.pickDeviceFirst");
        }
        RefreshDefaultAutoBanner();
    }

    void BeginDefaultAutoSend()
    {
        if (_stagedFiles.Count == 0 || A.DefaultTargets.Count == 0) return;
        if (SendRules.Check(_stagedFiles) is not null)
        {
            _defaultAuto.Reset();
            RefreshStagedUi();
            return;
        }
        foreach (var t in _targets) t.Selected = false;
        _defaultAuto.Start(A.DefaultTargets, DateTime.UtcNow);
        _defaultWaitTimer.Stop();
        _defaultWaitTimer.Start();
        PollDefaultAutoSend();
    }

    void PollDefaultAutoSend()
    {
        if (!_defaultAuto.SessionActive)
        {
            _defaultWaitTimer.Stop();
            RefreshDefaultAutoBanner();
            return;
        }
        var readyDevices = _defaultAuto.Poll(A.Model.Devices, A.Settings, DateTime.UtcNow);
        if (readyDevices.Count > 0)
        {
            SyncTargets();
            var readyTargets = readyDevices
                .Select(d => _targets.FirstOrDefault(t => t.Id == d.Id))
                .OfType<FloatTarget>()
                .ToList();
            if (readyTargets.Count > 0) DispatchTo(readyTargets);
        }
        if (!_defaultAuto.IsWaiting) _defaultWaitTimer.Stop();
        RefreshDefaultAutoBanner();
        CheckAutoDismiss();
    }

    void RefreshDefaultAutoBanner()
    {
        if (!_defaultAuto.SessionActive)
        {
            DefaultAutoBanner.Visibility = Visibility.Collapsed;
            return;
        }
        if (_defaultAuto.IsWaiting)
        {
            var names = string.Join("、", _defaultAuto.Pending.Select(t => t.Name));
            var sec = _defaultAuto.RemainingSeconds(DateTime.UtcNow);
            DefaultAutoBanner.SetResourceReference(Border.BackgroundProperty, "AccentSubtle");
            DefaultAutoBanner.SetResourceReference(Border.BorderBrushProperty, "Accent");
            DefaultAutoIcon.Text = "\uE735";
            DefaultAutoIcon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            DefaultAutoText.Text = _defaultAuto.DispatchedDeviceIds.Count > 0
                ? L.F("def.waitingPartial", _defaultAuto.DispatchedDeviceIds.Count, _defaultAuto.Pending.Count, sec, names)
                : L.F("def.waiting", _defaultAuto.Pending.Count, sec, names);
            DefaultAutoAction.Content = L.T("def.stopWait");
            DefaultAutoBanner.Visibility = Visibility.Visible;
            return;
        }
        if (_defaultAuto.TimedOut && _defaultAuto.Pending.Count > 0)
        {
            var names = string.Join("、", _defaultAuto.Pending.Select(t => t.Name));
            DefaultAutoBanner.SetResourceReference(Border.BackgroundProperty, "WarnBg");
            DefaultAutoBanner.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
            DefaultAutoIcon.Text = "\uE7BA";
            DefaultAutoIcon.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            DefaultAutoText.Text = L.F("def.timeout", names);
            DefaultAutoAction.Content = L.T("def.dismiss");
            DefaultAutoBanner.Visibility = Visibility.Visible;
            return;
        }
        if (_defaultAuto.Disabled.Count > 0)
        {
            var reasons = string.Join("；", _defaultAuto.Disabled.Select(t => _defaultAuto.BlockedReason(t, A.Settings)));
            DefaultAutoBanner.SetResourceReference(Border.BackgroundProperty, "WarnBg");
            DefaultAutoBanner.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
            DefaultAutoIcon.Text = "\uE7BA";
            DefaultAutoIcon.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            DefaultAutoText.Text = reasons;
            DefaultAutoAction.Content = L.T("def.dismiss");
            DefaultAutoBanner.Visibility = Visibility.Visible;
            return;
        }
        DefaultAutoBanner.Visibility = Visibility.Collapsed;
    }

    void DefaultAutoAction_Click(object sender, RoutedEventArgs e)
    {
        if (_defaultAuto.IsWaiting)
        {
            _defaultAuto.StopWaiting();
            _defaultWaitTimer.Stop();
        }
        else
        {
            _defaultAuto.Reset();
        }
        RefreshDefaultAutoBanner();
        CheckAutoDismiss();
    }

    void DeviceTile_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not FloatTarget target) return;
        var menu = A.CreateDeviceContextMenu(target.Device);
        menu.PlacementTarget = fe;
        menu.IsOpen = true;
        e.Handled = true;
    }

    static bool IsAirBlocked()
    {
        var lanActive = A.Model.MtaOn || A.Model.LocalSendOn || A.Model.XiaomiOn ||
                        A.Settings.QuickShareOn || A.Settings.HuaweiShareOn;
        return !lanActive && A.Model.Air is "off" or "error" or "service_stopped" or "no_adapter";
    }

    static (string Glyph, string Brush, string Title, string Sub, string Action) BlockedSummary(string air) => air switch
    {
        "off" => ("\uE7E8", "Text3", L.T("status.off"), L.T("radar.offHint"), L.T("radar.turnOn")),
        "error" => ("\uE783", "Error", L.T("status.error"), A.Model.Detail, L.T("radar.retry")),
        "service_stopped" => ("\uE783", "Error", L.T("status.noService"), L.T("radar.serviceHint"), L.T("radar.startService")),
        _ => ("\uE701", "Warn", L.T("radar.noCard"), L.T("radar.noCardHint"), L.T("radar.chooseCard")),
    };

    void SpinWaiting(bool on)
    {
        if (on == _spinning) return;
        _spinning = on;
        foreach (var spinner in new[] { ExpandSpinner, StagedSpinner })
        {
            if (spinner.RenderTransform is not RotateTransform turn) continue;
            turn.BeginAnimation(RotateTransform.AngleProperty, on && !Motion.Reduced
                ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.5)) { RepeatBehavior = RepeatBehavior.Forever }
                : null);
        }
    }

    // --------------------------------------------------------- drag & drop events

    void Pill_DragEnter(object sender, DragEventArgs e)
    {
        if (!HasDropPayload(e.Data))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            ShutImmediate();
            return;
        }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        SetPillHighlight(true);
        _hoverExpandTimer.Stop();
        _hoverExpandTimer.Start();
    }

    void Pill_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasDropPayload(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Pill_DragLeave(object sender, DragEventArgs e)
    {
        _hoverExpandTimer.Stop();
        SetPillHighlight(false);
    }

    void Pill_Drop(object sender, DragEventArgs e)
    {
        _hoverExpandTimer.Stop();
        SetPillHighlight(false);
        e.Handled = true;
        var items = ExtractDropItems(e.Data);
        if (items.Length == 0) return;
        SetStagedFiles(items, append: false);
        if (A.DefaultTargets.Count > 0)
        {
            EnterStaged(autoPreselect: false);
            BeginDefaultAutoSend();
        }
        else
        {
            EnterStaged(autoPreselect: true);
        }
    }

    void Pill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _pillPressed = true;
        _pillDragged = false;
        _pillDownPoint = e.GetPosition(this);
    }

    void Pill_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pillPressed || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _pillDownPoint.X) < 6 && Math.Abs(pos.Y - _pillDownPoint.Y) < 6) return;
        _pillPressed = false;
        _pillDragged = true;
        BeginRepositionDrag();
    }

    void Pill_Click(object sender, MouseButtonEventArgs e)
    {
        _pillPressed = false;
        if (_pillDragged) { _pillDragged = false; return; }
        EnterExpand();
    }

    void Card_DragEnter(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        var ok = HasDropPayload(e.Data);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (_stage == FloatStage.Staged && ok) AppendHintBadge.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    void Card_DragOver(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        e.Effects = HasDropPayload(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Card_DragLeave(object sender, DragEventArgs e)
    {
        AppendHintBadge.Visibility = Visibility.Collapsed;
        if (_stage == FloatStage.Expand)
        {
            _leaveTimer.Stop();
            _leaveTimer.Start();
        }
    }

    void Card_Drop(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        AppendHintBadge.Visibility = Visibility.Collapsed;
        e.Handled = true;
        var items = ExtractDropItems(e.Data);
        if (items.Length == 0)
        {
            if (_dragLiftTopmost) { _dragLiftTopmost = false; ApplyTopmost(); }
            return;
        }
        SetStagedFiles(items, append: _stage == FloatStage.Staged);
        if (_stage != FloatStage.Staged) EnterStaged();
        else
        {
            _dragLiftTopmost = false;
            ApplyTopmost();
            Activate();
            RefreshStagedUi();
        }
    }

    void ExpandTile_DragEnter(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        var ok = HasDropPayload(e.Data) && (sender as FrameworkElement)?.Tag is FloatTarget { IsBusy: false };
        if ((sender as FrameworkElement)?.Tag is FloatTarget t) t.IsDragHot = ok;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void ExpandTile_DragOver(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        var ok = HasDropPayload(e.Data) && (sender as FrameworkElement)?.Tag is FloatTarget { IsBusy: false };
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void ExpandTile_DragLeave(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FloatTarget t) t.IsDragHot = false;
    }

    void ExpandTile_Drop(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is not FloatTarget target) return;
        target.IsDragHot = false;
        var items = ExtractDropItems(e.Data);
        if (items.Length == 0) return;

        // 1-step direct send to this device, while keeping files staged for optional follow-up devices.
        SetStagedFiles(items, append: false);
        foreach (var t in _targets) t.Selected = false;
        EnterStaged();
        if (SendRules.Check(_stagedFiles) is null && !target.IsBusy)
            DispatchTo([target]);
    }

    void ExpandTile_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not FloatTarget target) return;
        foreach (var t in _targets) t.Selected = ReferenceEquals(t, target);
        EnterStaged();
    }

    void StageZone_DragEnter(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        var ok = HasDropPayload(e.Data);
        SetStageZoneHighlight(ok);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void StageZone_DragOver(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        e.Effects = HasDropPayload(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void StageZone_DragLeave(object sender, DragEventArgs e) => SetStageZoneHighlight(false);

    void StageZone_Drop(object sender, DragEventArgs e)
    {
        _leaveTimer.Stop();
        SetStageZoneHighlight(false);
        e.Handled = true;
        var items = ExtractDropItems(e.Data);
        if (items.Length == 0) return;
        SetStagedFiles(items, append: false);
        EnterStaged();
    }

    void StageZone_Click(object sender, MouseButtonEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.T("pick.files") };
        if (Native.ShowDialog(this, dlg, dlg.Title) != true || dlg.FileNames.Length == 0) return;
        SetStagedFiles(dlg.FileNames, append: false);
        EnterStaged();
    }

    // --------------------------------------------------------- stage 3 actions

    void StagedTile_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not FloatTarget target) return;
        _autoCloseTimer.Stop();

        if (target.CanCancel)
        {
            if (target.ConfirmCancel)
            {
                DisarmCancel();
                A.CancelTransfer(target.Device);
            }
            else
            {
                ArmCancel(target.Device);
            }
            return;
        }
        DisarmCancel();

        if (target.IsError)
        {
            if (SendRules.Check(_stagedFiles) is null && _stagedFiles.Count > 0)
                DispatchTo([target]);
            return;
        }

        if (target.IsBatchSent)
        {
            target.BatchSent = false;
            target.Selected = true;
            RefreshStagedUi();
            return;
        }

        if (target.IsSelectable)
        {
            target.Selected = !target.Selected;
            RefreshStagedUi();
        }
    }

    void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var selectable = _targets.Where(t => t.IsSelectable).ToList();
        var targetState = selectable.Any(t => !t.Selected);
        foreach (var t in selectable) t.Selected = targetState;
        RefreshStagedUi();
    }

    void PrimarySend_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        switch (_ctaAction)
        {
            case CtaAction.Send:
                var chosen = _targets.Where(t => t.Selected && t.IsSelectable).ToList();
                if (chosen.Count > 0) DispatchTo(chosen);
                break;
            case CtaAction.Retry:
                var failed = _targets.Where(t => t.IsError).ToList();
                if (failed.Count > 0) DispatchTo(failed);
                break;
            case CtaAction.Done:
                ShutAnimated();
                break;
        }
    }

    void DispatchTo(IReadOnlyList<FloatTarget> targets)
    {
        if (_stagedFiles.Count == 0 || targets.Count == 0) return;
        var devices = targets.Select(t => t.Device).ToList();
        if (!A.SendFilesTo(devices, _stagedFiles)) return;
        foreach (var t in targets)
        {
            t.Selected = false;
            t.BatchSent = false;
            _batchDispatched.Add(t.Id);
        }
        RefreshStagedUi();
    }

    void ToggleChips_Click(object sender, MouseButtonEventArgs e)
    {
        _chipsOpen = !_chipsOpen;
        RefreshStagedUi();
    }

    void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.T("pick.files") };
        if (Native.ShowDialog(this, dlg, dlg.Title) != true || dlg.FileNames.Length == 0) return;
        SetStagedFiles(dlg.FileNames, append: true);
        RefreshStagedUi();
    }

    void ClearFiles_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        _defaultWaitTimer.Stop();
        _defaultAuto.Reset();
        _stagedFiles.Clear();
        _stagedItems.Clear();
        _batchDispatched.Clear();
        foreach (var t in _targets) { t.Selected = false; t.BatchSent = false; }
        EnterExpand();
    }

    void RemoveStagedFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        _stagedFiles.Remove(path);
        RebuildStagedItems();
        if (_stagedFiles.Count == 0) EnterExpand();
        else RefreshStagedUi();
    }

    void StripInvalid_Click(object sender, RoutedEventArgs e)
    {
        _stagedFiles.RemoveAll(IsInvalidPath);
        RebuildStagedItems();
        if (_stagedFiles.Count == 0) EnterExpand();
        else RefreshStagedUi();
    }

    void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        switch (A.Model.Air)
        {
            case "off": A.QuickModes.Select("concurrent"); break;
            case "error": A.Service.Wake(retry: true); break;
            case "service_stopped": App.StartService(); break;
            case "standby": A.StartLookingForFloat(); break;
            default: A.ShowSettings("hardware"); break;
        }
    }

    void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        if (_stagedFiles.Count > 0)
        {
            A.Model.Files.Clear();
            foreach (var f in _stagedFiles) A.Model.Files.Add(f);
        }
        ShutImmediate();
        A.ShowWindow();
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        _dragLiftTopmost = false;
        if (!_snapshotMode)
        {
            A.Settings.DragFloatPinned = _pinned;
            A.Settings.Save();
        }
        if (_pinned) _autoCloseTimer.Stop();
        ApplyTopmost();
        UpdatePinVisual();
        CheckAutoDismiss();
    }

    void Settings_Click(object sender, RoutedEventArgs e) => A.ShowSettings("general");
    void Close_Click(object sender, RoutedEventArgs e) => ShutAnimated();

    void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (e.OriginalSource is DependencyObject dep && FindAncestor<Button>(dep) is not null) return;
        BeginRepositionDrag();
    }

    void BeginRepositionDrag()
    {
        _repositioning = true;
        try
        {
            var before = Native.GetWindowOrigin(this);
            DragMove();
            var after = Native.GetWindowOrigin(this);
            if (before is { } b && after is { } a && Math.Abs(a.Left - b.Left) <= 3 && Math.Abs(a.Top - b.Top) <= 3)
                return;
            var (x, y, center) = Native.CaptureFreeFloatPosition(this);
            if (x >= 0 && y >= 0)
            {
                A.Settings.DragFloatDock = "custom";
                A.Settings.DragFloatX = x;
                A.Settings.DragFloatY = y;
                A.Settings.Save();
                _anchorScreenPoint = center;
            }
        }
        catch (InvalidOperationException) { }
        finally { _repositioning = false; }
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_armed is not null) DisarmCancel();
            else ShutAnimated();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _stage == FloatStage.Staged && PrimarySendButton.IsEnabled)
        {
            PrimarySend_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && _stage == FloatStage.Staged)
        {
            var items = ClipboardData.ExtractClipboard();
            if (items.Length > 0)
            {
                SetStagedFiles(items, append: true);
                e.Handled = true;
            }
        }
    }

    // --------------------------------------------------------- helpers

    void SetStagedFiles(IEnumerable<string> items, bool append)
    {
        if (!append)
        {
            _defaultWaitTimer.Stop();
            _defaultAuto.Reset();
            _stagedFiles.Clear();
            _batchDispatched.Clear();
            foreach (var t in _targets) t.BatchSent = false;
        }
        foreach (var item in items)
            if (!_stagedFiles.Contains(item, StringComparer.OrdinalIgnoreCase))
                _stagedFiles.Add(item);
        RebuildStagedItems();
    }

    void RebuildStagedItems()
    {
        _stagedItems.Clear();
        foreach (var path in _stagedFiles)
            _stagedItems.Add(new StagedItem(path, SendRules.Name(path), !_snapshotMode && IsInvalidPath(path)));
    }

    static bool IsInvalidPath(string path) =>
        !SendRules.IsSendableUrl(path) && (Directory.Exists(path) || !File.Exists(path));

    void SetPillHighlight(bool hot)
    {
        var useCat = Theme.Current.UseCatMark;
        PillPanel.SetResourceReference(Border.BorderBrushProperty, hot ? "Accent" : "BorderStrong");
        PillHotOverlay.Visibility = hot ? Visibility.Visible : Visibility.Collapsed;
        // CatMark draws dark fur on framed themes, so keep its disc light when hovered.
        PillIconDisc.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            useCat ? (hot ? "DialogSurface" : "AccentSubtle") : (hot ? "Accent" : "AccentSubtle"));
        PillIconDisc.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
            useCat && hot ? "Accent" : "Frame");
        PillAirMark.SetResourceReference(AirDropMark.BrushProperty, hot ? "OnAccent" : "Accent");
    }

    void SetStageZoneHighlight(bool hot)
    {
        StageDropOutline.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, hot ? "Accent" : "BorderStrong");
        StageDropOutline.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, hot ? "AccentSubtle" : "Card");
        StageDropTitle.Text = L.T(hot ? "drag.stageZoneHot" : "drag.stageZone");
        StageDropTitle.SetResourceReference(TextBlock.ForegroundProperty, hot ? "Accent" : "Text");
    }

    void UpdatePinVisual()
    {
        // Unpinned: slanted outline pushpin (\uE718) on transparent surface;
        // Pinned: upright solid-filled pushpin in OnAccent on solid Accent pill (with ink step in Manga skins).
        PinGlyph.Visibility = _pinned ? Visibility.Collapsed : Visibility.Visible;
        PinnedIcon.Visibility = _pinned ? Visibility.Visible : Visibility.Collapsed;
        var theme = Theme.Current;
        PinMangaStep.Visibility = _pinned && theme.ShowSkinStep && _stage == FloatStage.Staged ? Visibility.Visible : Visibility.Collapsed;
        if (_pinned)
        {
            PinButton.SetResourceReference(BackgroundProperty, "Accent");
            PinButton.SetResourceReference(BorderBrushProperty, theme.FramedCards ? "Frame" : "Accent");
            PinButton.SetResourceReference(BorderThicknessProperty, "SkinLine");
        }
        else
        {
            PinButton.ClearValue(BackgroundProperty);
            PinButton.ClearValue(BorderBrushProperty);
            PinButton.ClearValue(BorderThicknessProperty);
        }
        PinGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Text2");
        var tip = L.T(_pinned ? "drag.unpin" : "drag.pin");
        PinButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(PinButton, tip);
    }

    void ArmCancel(Device d)
    {
        if (_armed is not null && !ReferenceEquals(_armed, d)) _armed.ConfirmCancel = false;
        _armed = d;
        d.ConfirmCancel = true;
        _armTimer.Stop();
        _armTimer.Start();
    }

    void DisarmCancel()
    {
        _armTimer.Stop();
        if (_armed is null) return;
        _armed.ConfirmCancel = false;
        _armed = null;
    }

    bool IsBatchCompletelySent()
    {
        if (_defaultAuto.IsWaiting) return false;
        if (_batchDispatched.Count == 0) return false;
        var anyBusy = _targets.Any(t => t.IsBusy);
        var anyError = _targets.Any(t => t.IsError);
        var anySent = _targets.Any(t => t.IsBatchSent);
        return !anyBusy && !anyError && anySent;
    }

    void CheckAutoDismiss()
    {
        if (_stage != FloatStage.Staged || _pinned || IsMouseOver)
        {
            _autoCloseTimer.Stop();
            return;
        }
        if (IsBatchCompletelySent())
        {
            if (!_autoCloseTimer.IsEnabled) _autoCloseTimer.Start();
        }
        else
        {
            _autoCloseTimer.Stop();
        }
    }

    bool IsCursorInsideWindow()
    {
        if (!IsVisible) return false;
        var src = PresentationSource.FromVisual(this);
        var fromDevice = src?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var pt = fromDevice.Transform(new Point(Forms.Cursor.Position.X, Forms.Cursor.Position.Y));
        return pt.X >= Left && pt.X <= Left + ActualWidth && pt.Y >= Top && pt.Y <= Top + ActualHeight;
    }

    void StopAllTimers()
    {
        _hoverExpandTimer.Stop();
        _leaveTimer.Stop();
        _dragEndTimer.Stop();
        _autoCloseTimer.Stop();
        _armTimer.Stop();
        _defaultWaitTimer.Stop();
    }

    static bool HasDropPayload(IDataObject data) => DropData.CanDrop(data);

    internal static string[] ExtractDropItems(IDataObject data) => DropData.ExtractForSend(data);

    static long SumFileBytes(IEnumerable<string> paths)
    {
        long total = 0;
        foreach (var p in paths)
        {
            try { if (File.Exists(p)) total += new FileInfo(p).Length; }
            catch (Exception) { }
        }
        return total;
    }

    static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" :
        bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB" :
        bytes >= 1L << 10 ? $"{bytes / 1024.0:0} KB" : $"{bytes} B";

    static T? FindAncestor<T>(DependencyObject? cur) where T : DependencyObject
    {
        while (cur is not null)
        {
            if (cur is T match) return match;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }
}
