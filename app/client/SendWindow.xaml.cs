// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NekoDrop;

/// <summary>
/// The window "用 nekodrop 发送" opens, like the Windows share sheet: the
/// files on top, nearby AirDrop receivers below; a click sends, and each
/// receiver shows its own progress. When default devices are configured,
/// right-click send and the global hotkey automatically dispatch to them
/// (with a 12-second discovery wait) and auto-close once every transfer succeeds.
/// </summary>
public partial class SendWindow : Window
{
    static App A => App.Instance;
    readonly DefaultAutoDispatch _defaultAuto = new();
    readonly System.Windows.Threading.DispatcherTimer _defaultWaitTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly System.Windows.Threading.DispatcherTimer _autoCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    readonly HashSet<Device> _observedDevices = [];

    public SendWindow()
    {
        InitializeComponent();
        DataContext = A.Model;
        Native.Chrome(this);
        Radar.Compact = true;
        HintText.Text = L.T("send.hint") + (A.Settings.Hotkey ? " · " + Hotkey.Show(A.Settings.HotkeyKeys).Replace(" ", "") : "");
        _defaultWaitTimer.Tick += (_, _) => PollDefaultAutoSend();
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            if (!IsMouseOver && CanAutoClose()) Close();
        };
        A.Model.Files.CollectionChanged += OnChanged;
        A.Model.Devices.CollectionChanged += OnDevicesChanged;
        foreach (var d in A.Model.Devices) WatchDevice(d);
        MouseEnter += (_, _) => _autoCloseTimer.Stop();
        MouseLeave += (_, _) => CheckAutoClose();
        Closed += (_, _) =>
        {
            _defaultWaitTimer.Stop();
            _autoCloseTimer.Stop();
            _defaultAuto.Reset();
            A.Model.Files.CollectionChanged -= OnChanged;
            A.Model.Devices.CollectionChanged -= OnDevicesChanged;
            foreach (var d in _observedDevices.ToList()) UnwatchDevice(d);
            // A closed panel ends the staged batch. Sending copies the paths
            // before dispatch, so clearing here cannot interrupt an active
            // transfer; keeping a multi-device batch only while the panel is
            // open avoids silently resending yesterday's first file.
            A.Model.Files.Clear();
        };
        DragOver += (_, e) => { e.Effects = DropData.CanDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) =>
        {
            foreach (var p in DropData.ExtractForSend(e.Data)) if (!A.Model.Files.Contains(p)) A.Model.Files.Add(p);
        };
        RefreshThemeVisuals();
        Refresh();
        Activated += (_, _) => RefreshPaste();
        PreviewKeyDown += OnPreviewKeyDown;
        RefreshPaste();
    }

    void RefreshPaste() => PasteButton.IsEnabled = ClipboardData.CanPaste();

    void Paste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard();

    void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.V || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control) return;
        if (System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (PasteFromClipboard()) e.Handled = true;
    }

    bool PasteFromClipboard()
    {
        var items = ClipboardData.ExtractClipboard();
        if (items.Length == 0) { RefreshPaste(); return false; }
        foreach (var p in items) if (!A.Model.Files.Contains(p)) A.Model.Files.Add(p);
        RefreshPaste();
        return true;
    }

    void WatchDevice(Device d)
    {
        if (!_observedDevices.Add(d)) return;
        d.PropertyChanged += OnDeviceChanged;
    }

    void UnwatchDevice(Device d)
    {
        if (!_observedDevices.Remove(d)) return;
        d.PropertyChanged -= OnDeviceChanged;
    }

    void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (Device d in e.OldItems) UnwatchDevice(d);
        if (e.NewItems is not null)
            foreach (Device d in e.NewItems) WatchDevice(d);
        if (_defaultAuto.IsWaiting) PollDefaultAutoSend();
        CheckAutoClose();
    }

    void OnDeviceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Device.State) or nameof(Device.Busy))
        {
            _defaultAuto.ObserveDevices(A.Model.Devices);
            if (_defaultAuto.IsWaiting) PollDefaultAutoSend();
            RefreshDefaultAutoBanner();
            CheckAutoClose();
        }
    }

    /// <summary>Starts auto-sending current files to all configured default devices (up to 12s wait for offline ones).</summary>
    public void BeginDefaultAutoSend()
    {
        _autoCloseTimer.Stop();
        var files = A.Model.Files.ToList();
        if (files.Count == 0 || A.DefaultTargets.Count == 0) return;
        if (SendRules.Check(files) is { } problem)
        {
            App.ShowSendError(problem);
            return;
        }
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
        var files = A.Model.Files.ToList();
        if (files.Count == 0)
        {
            _defaultAuto.Reset();
            _defaultWaitTimer.Stop();
            RefreshDefaultAutoBanner();
            return;
        }
        var ready = _defaultAuto.Poll(A.Model.Devices, A.Settings, DateTime.UtcNow);
        if (ready.Count > 0) A.SendFilesTo(ready, files);
        if (!_defaultAuto.IsWaiting) _defaultWaitTimer.Stop();
        RefreshDefaultAutoBanner();
        CheckAutoClose();
    }

    bool CanAutoClose() =>
        _defaultAuto.IsAllSucceeded(A.Model.Devices) && !A.Model.Devices.Any(d => d.Busy);

    void CheckAutoClose()
    {
        if (!IsVisible || IsMouseOver)
        {
            _autoCloseTimer.Stop();
            return;
        }
        if (CanAutoClose())
        {
            if (!_autoCloseTimer.IsEnabled) _autoCloseTimer.Start();
        }
        else
        {
            _autoCloseTimer.Stop();
        }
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
        _autoCloseTimer.Stop();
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
    }

    public void RefreshThemeVisuals()
    {
        SendAirMark.Visibility = Theme.Current.UseCatMark ? Visibility.Collapsed : Visibility.Visible;
        Radar.RefreshThemeVisuals();
    }

    void OnChanged(object? s, NotifyCollectionChangedEventArgs e) => Refresh();

    public void Refresh()
    {
        var files = A.Model.Files;
        CountText.Text = files.Count.ToString();
        ClearButton.Visibility = files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (files.Count == 0) { SummaryText.Text = L.T("pick.files"); SummaryText.ToolTip = null; return; }
        var first = SendRules.Name(files[0]);
        SummaryText.Text = files.Count == 1 ? first : L.F("send.summary", first, files.Count, files.Count - 1);
        if (files.All(SendRules.IsSendableUrl))
        {
            SummaryText.ToolTip = files.Count == 1 ? files[0] : string.Join("\n", files);
            return;
        }
        long bytes = 0;
        foreach (var f in files)
        {
            try
            {
                if (File.Exists(f)) bytes += new FileInfo(f).Length;
                else if (Directory.Exists(f))
                    bytes += new DirectoryInfo(f).EnumerateFiles("*", SearchOption.AllDirectories).Sum(x => x.Length);
            }
            catch (Exception) { }
        }
        SummaryText.ToolTip = $"{L.F("done.items", files.Count)} · {Size(bytes)}";
    }

    static string Size(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" :
        b >= 1L << 20 ? $"{b / (double)(1L << 20):0.0} MB" :
        b >= 1L << 10 ? $"{b / 1024.0:0} KB" : $"{b} B";

    void More_Click(object sender, RoutedEventArgs e) => A.ShowWindow();
    void Clear_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        _defaultWaitTimer.Stop();
        _defaultAuto.Reset();
        RefreshDefaultAutoBanner();
        A.Model.Files.Clear();
    }
    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
