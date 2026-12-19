// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace NekoDrop;

/// <summary>
/// Offline self-test for the multi-device drag floating window: DragWatcher
/// classification rules, FloatTarget per-device state transitions and batch
/// completion memory, drop payload extraction, and Settings persistence.
/// </summary>
static class DragFloatSelfTest
{
    public static int Run()
    {
        var failures = 0;
        void Check(bool cond, string label)
        {
            if (cond) return;
            Console.Error.WriteLine("FAIL " + label);
            failures++;
        }

        // 1. DragWatcher classification & suppression rules
        Check(DragWatcher.IsDragImageClass("SysDragImage"), "SysDragImage recognized");
        Check(DragWatcher.IsDragImageClass("DragWindow"), "DragWindow recognized");
        Check(!DragWatcher.IsDragImageClass("CabinetWClass"), "Explorer window class not a drag image");
        Check(!DragWatcher.IsDragImageClass(""), "empty class not a drag image");

        Check(DragWatcher.IsOleCaptureClass("CLIPBRDWNDCLASS"), "CLIPBRDWNDCLASS recognized");
        Check(DragWatcher.IsOleCaptureClass("OleMainThreadWndClass"), "OleMainThreadWndClass recognized");
        Check(!DragWatcher.IsOleCaptureClass("Chrome_WidgetWin_1"), "browser window class not an OLE capture");

        Check(DragWatcher.IsSuppressedNotificationState(2), "QUNS_BUSY suppressed");
        Check(DragWatcher.IsSuppressedNotificationState(3), "QUNS_RUNNING_D3D_FULL_SCREEN suppressed");
        Check(DragWatcher.IsSuppressedNotificationState(4), "QUNS_PRESENTATION_MODE suppressed");
        Check(DragWatcher.IsSuppressedNotificationState(7), "QUNS_APP suppressed");
        Check(!DragWatcher.IsSuppressedNotificationState(6), "QUNS_QUIET_TIME allowed");
        Check(DragWatcher.IsShellWindowClass("Progman") && DragWatcher.IsShellWindowClass("WorkerW"), "desktop foreground recognized");
        Check(!DragWatcher.IsShellWindowClass("Chrome_WidgetWin_1"), "app foreground not treated as desktop");
        Check(!DragWatcher.IsSuppressedNotificationState(5), "QUNS_ACCEPTS_NOTIFICATIONS allowed");
        Check(!DragWatcher.IsSuppressedNotificationState(1), "QUNS_NOT_PRESENT allowed");

        // 2. FloatTarget protocol labels & concurrent transfer state persistence
        L.Use("zh");
        var dAir = new Device { Id = "a", Name = "iPhone", Model = "iPhone16,2", Protocol = "airdrop" };
        var dMta = new Device { Id = "mta:1", Name = "OnePlus 12", Protocol = "mta2" };
        var dLs = new Device { Id = "ls:1", Name = "Linux PC", Protocol = LocalSendEngine.ProtocolName };
        var dQs = new Device { Id = "qs:1", Name = "Pixel 9", Protocol = QuickShareEngine.Protocol };
        var dHw = new Device { Id = "hw:1", Name = "Mate 70", Protocol = HuaweiShareEngine.Protocol };

        using var tAir = new FloatTarget(dAir);
        using var tMta = new FloatTarget(dMta);
        using var tLs = new FloatTarget(dLs);
        using var tQs = new FloatTarget(dQs);
        using var tHw = new FloatTarget(dHw);

        Check(tAir.ProtocolLabel == "AirDrop", "AirDrop protocol label");
        Check(tMta.ProtocolLabel == L.T("mta.tag"), "MTA protocol label");
        Check(tLs.ProtocolLabel == "LocalSend", "LocalSend protocol label");
        Check(tQs.ProtocolLabel == "Quick Share", "Quick Share protocol label");
        Check(tHw.ProtocolLabel == L.T("drag.proto.huawei"), "Huawei Share protocol label");

        Check(tAir.IsSelectable && !tAir.IsBusy && !tAir.IsBatchSent && !tAir.IsError, "initial idle target state");

        tAir.IsDragHot = true;
        Check(tAir.ExpandSubtitle == L.T("drag.dropNow"), "drag hot subtitle");
        tAir.IsDragHot = false;
        Check(tAir.ExpandSubtitle == "AirDrop", "restored protocol subtitle");

        dAir.Busy = true;
        dAir.State = "asking";
        Check(tAir.IsBusy && !tAir.IsSelectable, "asking target is busy");

        dAir.State = "sending";
        dAir.Progress = 0.5;
        dAir.ConfirmCancel = true;
        Check(tAir.StagedSubtitle == L.T("transfer.confirmCancel"), "armed cancel prompt");
        dAir.ConfirmCancel = false;

        dAir.Busy = false;
        dAir.State = "sent";
        Check(tAir.IsBatchSent && !tAir.IsSelectable, "sent state marks batch sent");

        // App.cs resets Device.State back to "" after 3.5s; FloatTarget should remember batch completion.
        dAir.State = "";
        dAir.Status = L.T("dev.ready");
        Check(tAir.IsBatchSent && tAir.StagedSubtitle == L.T("send.sent"), "batch sent persists after device reset");

        // Clearing batch sent makes target selectable again.
        tAir.BatchSent = false;
        Check(tAir.IsSelectable && !tAir.IsBatchSent, "clearing batch sent restores selectable");

        // Declined / failed clears batch sent and surfaces retry state.
        dMta.State = "declined";
        Check(tMta.IsError && !tMta.IsSelectable && !tMta.IsBatchSent, "declined sets error state");

        // 3. Drop payload extraction (files, browser MemoryStream URLs, plain URLs, rejected text)
        var fileData = new DataObject();
        fileData.SetData(DataFormats.FileDrop, new[] { @"C:\a.png", " ", @"C:\b.pdf" });
        var extractedFiles = DragFloatWindow.ExtractDropItems(fileData);
        Check(extractedFiles.Length == 2 && extractedFiles[0] == @"C:\a.png" && extractedFiles[1] == @"C:\b.pdf",
            "FileDrop filters blanks and preserves order");

        var urlData = new DataObject();
        urlData.SetData(DataFormats.UnicodeText, "https://example.com/share\0\r\nignored second line");
        var extractedUrl = DragFloatWindow.ExtractDropItems(urlData);
        Check(extractedUrl.Length == 1 && extractedUrl[0] == "https://example.com/share",
            "null-terminated UnicodeText web URL extracted");

        var chromeUrlData = new DataObject();
        chromeUrlData.SetData("UniformResourceLocatorW", new MemoryStream(Encoding.Unicode.GetBytes("https://github.com/nekodrop\0")));
        var extractedChrome = DragFloatWindow.ExtractDropItems(chromeUrlData);
        Check(extractedChrome.Length == 1 && extractedChrome[0] == "https://github.com/nekodrop",
            "Chrome/Edge UniformResourceLocatorW MemoryStream extracted");

        var mozUrlData = new DataObject();
        mozUrlData.SetData("text/x-moz-url", new MemoryStream(Encoding.Unicode.GetBytes("https://example.org/docs\nDocs Title\0")));
        var extractedMoz = DragFloatWindow.ExtractDropItems(mozUrlData);
        Check(extractedMoz.Length == 1 && extractedMoz[0] == "https://example.org/docs",
            "Firefox/Chromium text/x-moz-url MemoryStream extracted");

        var ansiUrlData = new DataObject();
        ansiUrlData.SetData("UniformResourceLocator", new MemoryStream(Encoding.UTF8.GetBytes("https://example.net/a\0")));
        var extractedAnsi = DragFloatWindow.ExtractDropItems(ansiUrlData);
        Check(extractedAnsi.Length == 1 && extractedAnsi[0] == "https://example.net/a",
            "UniformResourceLocator ANSI/UTF-8 MemoryStream extracted");

        var textData = new DataObject();
        textData.SetData(DataFormats.UnicodeText, "just plain selected text, not a link");
        Check(DragFloatWindow.ExtractDropItems(textData).Length == 0, "plain text drag rejected");

        // 4. Free positioning (no edge snapping), usable-space anchoring across sizes & strict clamping
        var (freeRatioX, freeRatioY) = Native.ComputeFreeRatioFromOrigin(480, 260, 400, 200, 0, 0, 1920, 1040);
        var (freeX, freeY) = Native.ComputeFloatPosition("custom", -1, freeRatioX, freeRatioY, 3, 400, 200, 0, 0, 1920, 1040, 14);
        Check(freeX == 480 && freeY == 260, "custom free position stays exact for same window size");

        // Regression: nudging a 400px tall card near bottom-right must keep the 46px capsule near bottom-right (not up at the card's title bar).
        var (cardRatioX, cardRatioY) = Native.ComputeFreeRatioFromOrigin(1480, 626, 416, 400, 0, 0, 1920, 1040);
        var (capsuleX, capsuleY) = Native.ComputeFloatPosition("custom", -1, cardRatioX, cardRatioY, 3, 350, 46, 0, 0, 1920, 1040, 14);
        Check(capsuleX > 1520 && capsuleY > 950 && capsuleY + 46 <= 1040,
            "capsule stays near bottom-right after nudging tall card (never jumps up to old title bar)");

        // Restoring the 400px tall card returns to the exact saved spot.
        var (restoredCardX, restoredCardY) = Native.ComputeFloatPosition("custom", -1, cardRatioX, cardRatioY, 3, 416, 400, 0, 0, 1920, 1040, 14);
        Check(restoredCardX == 1480 && restoredCardY == 626, "tall card restores pixel-exact after capsule round-trip");

        var (clampMinX, clampMinY) = Native.ClampFloatOrigin(-80, -40, 400, 200, 0, 0, 1920, 1040);
        Check(clampMinX == 0 && clampMinY == 0, "dragging past top-left clamps inside work area");

        var (clampMaxX, clampMaxY) = Native.ClampFloatOrigin(1700, 950, 400, 200, 0, 0, 1920, 1040);
        Check(clampMaxX == 1520 && clampMaxY == 840, "dragging past bottom-right clamps inside work area");

        // Small pill saved near bottom-right expands into larger card without crossing screen bounds.
        var (pillRatioX, pillRatioY) = Native.ComputeFreeRatioFromOrigin(1560, 980, 350, 46, 0, 0, 1920, 1040);
        var (expandedX, expandedY) = Native.ComputeFloatPosition("custom", -1, pillRatioX, pillRatioY, 3, 428, 380, 0, 0, 1920, 1040, 14);
        Check(expandedX >= 0 && expandedX + 428 <= 1920 && expandedY >= 0 && expandedY + 380 <= 1040,
            "expanded card near corner stays strictly inside work area");

        var (topLeft, topTop) = Native.ComputeFloatPosition("top", -1, -1, -1, 3, 400, 200, 0, 0, 1920, 1040, 14);
        Check(topTop == 14 && Math.Abs(topLeft - 760) <= 1, "top preset centers horizontally");

        var (leftX, leftY) = Native.ComputeFloatPosition("left", 0.25, -1, -1, 3, 400, 200, 0, 0, 1920, 1040, 14);
        Check(leftX == 14 && leftY > 14 && leftY < 400, "left preset respects anchor ratio");

        // 5. Topmost rules for Pin button
        Check(DragFloatWindow.ShouldBeTopmost(isDraggingStage: true, pinned: false, dragLift: false),
            "dragging stages stay topmost");
        Check(!DragFloatWindow.ShouldBeTopmost(isDraggingStage: false, pinned: false, dragLift: false),
            "staged card is NOT topmost when unpinned");
        Check(DragFloatWindow.ShouldBeTopmost(isDraggingStage: false, pinned: true, dragLift: false),
            "staged card IS topmost when pinned");
        Check(DragFloatWindow.ShouldBeTopmost(isDraggingStage: false, pinned: false, dragLift: true),
            "staged card lifts temporarily during external drag-to-append");

        // 6. Settings defaults & round-trip
        var defaults = new Settings();
        Check(defaults.DragFloatWindow, "DragFloatWindow enabled by default");
        Check(defaults.DragFloatDock == "right" && defaults.DragFloatAnchor < 0 && defaults.DragFloatX < 0 && defaults.DragFloatY < 0 && !defaults.DragFloatPinned,
            "default dock is right with unset free coordinates and unpinned state");

        var s = new Settings
        {
            DragFloatWindow = false,
            DragFloatDock = "custom",
            DragFloatX = 0.35,
            DragFloatY = 0.42,
            DragFloatPinned = true,
            DefaultDevices = DefaultDevices.Save([
                new DefaultTarget(DefaultTarget.AirDrop, "iPhone 15 Pro", "iPhone 15 Pro"),
                new DefaultTarget(DefaultTarget.LocalSend, "ls:fp-abc123", "Linux PC"),
            ]),
        };
        var json = JsonSerializer.Serialize(s);
        var loaded = JsonSerializer.Deserialize<Settings>(json);
        Check(loaded is { DragFloatWindow: false, DragFloatDock: "custom", DragFloatPinned: true }
              && Math.Abs(loaded.DragFloatX - 0.35) < 1e-6 && Math.Abs(loaded.DragFloatY - 0.42) < 1e-6
              && DefaultDevices.Load(loaded.DefaultDevices).Count == 2,
            "Settings DragFloatWindow, DragFloatDock, free X/Y, DragFloatPinned and DefaultDevices round-trip");

        // 7. DefaultTarget matching across all 5 protocols & toggle deduplication
        var defList = new List<DefaultTarget>();
        Check(DefaultDevices.Toggle(defList, dAir), "toggle adds AirDrop default device");
        Check(DefaultDevices.Toggle(defList, dLs), "toggle adds LocalSend default device");
        Check(DefaultDevices.Toggle(defList, dMta), "toggle adds MTA default device");
        Check(DefaultDevices.Toggle(defList, dQs), "toggle adds Quick Share default device");
        Check(DefaultDevices.Toggle(defList, dHw), "toggle adds Huawei Share default device");
        Check(defList.Count == 5, "all 5 protocols stored as default targets");

        var serializedDefs = DefaultDevices.Save(defList);
        var reparsedDefs = DefaultDevices.Load(serializedDefs);
        Check(reparsedDefs.Count == 5 && DefaultDevices.Contains(reparsedDefs, dAir)
              && DefaultDevices.Contains(reparsedDefs, dLs) && DefaultDevices.Contains(reparsedDefs, dMta)
              && DefaultDevices.Contains(reparsedDefs, dQs) && DefaultDevices.Contains(reparsedDefs, dHw),
            "DefaultDevices serialize/parse matches all 5 protocols");

        // A Xiaomi phone was dropped on load, so it never stayed a default device (#357).
        var dMx = new Device { Id = "mlx:192.0.2.1:42102", Name = "Xiaomi 17", Protocol = XiaomiLyraShareEngine.ProtocolName };
        var mxTarget = DefaultTarget.FromDevice(dMx);
        var mxLater = new Device { Id = "mlx:192.0.2.7:50000", Name = "Xiaomi 17", Protocol = XiaomiLyraShareEngine.ProtocolName };
        Check(DefaultDevices.Contains(DefaultDevices.Load(DefaultDevices.Save([mxTarget])), mxLater), "Xiaomi default device survives a reload and a new address");
        Check(DefaultDevices.ProtocolBlockedReason(mxTarget, new Settings { XiaomiShareOn = false }).Length > 0
              && DefaultDevices.ProtocolBlockedReason(mxTarget, new Settings { XiaomiShareOn = true }).Length == 0,
            "Xiaomi default device reports Xiaomi Share being off");

        // LocalSend matches by certificate fingerprint Id (even if display name changes), AirDrop by case-insensitive Name.
        var renamedLs = new Device { Id = "ls:1", Name = "Renamed Linux", Protocol = LocalSendEngine.ProtocolName };
        var differentLs = new Device { Id = "ls:2", Name = "Linux PC", Protocol = LocalSendEngine.ProtocolName };
        var caseAir = new Device { Id = "a-reconnected", Name = "iphone", Protocol = "airdrop" };
        Check(DefaultDevices.Contains(reparsedDefs, renamedLs), "LocalSend matches by stable Id");
        Check(!DefaultDevices.Contains(reparsedDefs, differentLs), "LocalSend does not match different fingerprint with same name");
        Check(DefaultDevices.Contains(reparsedDefs, caseAir), "AirDrop matches case-insensitively across reconnected Id");
        Check(!DefaultDevices.Toggle(defList, dAir) && defList.Count == 4, "second toggle removes default device");

        // 8. DefaultAutoDispatch: immediate online send, late arrival auto-dispatch, 12s timeout & protocol-disabled handling
        var protoSettings = new Settings { MtaOn = false, LocalSendOn = true, QuickShareOn = true, HuaweiShareOn = true };
        var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var auto = new DefaultAutoDispatch();
        var targets = new List<DefaultTarget>
        {
            new(DefaultTarget.AirDrop, "iPhone", "iPhone"),
            new(DefaultTarget.LocalSend, "ls:1", "Linux PC"),
            new(DefaultTarget.Mta, "OnePlus 12", "OnePlus 12"),
        };
        auto.Start(targets, t0, TimeSpan.FromSeconds(12));

        var liveAir = new Device { Id = "air-1", Name = "iPhone", Protocol = "airdrop" };
        var twins = new DefaultAutoDispatch();
        twins.Start([targets[0]], t0);
        var busyTwin = new Device { Id = "air-2", Name = "iPhone", Busy = true };
        Check(twins.Poll([liveAir, busyTwin], protoSettings, t0).Count == 0 && twins.Disabled.Count == 1,
            "an idle namesake cannot win by availability");
        Check(twins.Poll([liveAir], protoSettings, t0.AddSeconds(1)).Count == 0 && twins.Disabled.Count == 1,
            "a disappearing namesake cannot resolve ambiguity");
        twins.Start([targets[0]], t0);
        liveAir.MarkStale();
        Check(twins.Poll([liveAir], protoSettings, t0).Count == 0 && twins.IsWaiting, "wait for fresh discovery");
        liveAir.ClearStale();
        Check(twins.Poll([liveAir], protoSettings, t0).Count == 1, "a fresh selection can dispatch again");
        twins.Start([targets[0]], t0);
        busyTwin.MarkStale();
        Check(twins.Poll([busyTwin, liveAir], protoSettings, t0).Single() == liveAir,
            "a stale address cannot block a fresh receiver");
        var ready0 = auto.Poll([liveAir], protoSettings, t0);
        Check(ready0.Count == 1 && ready0[0].Id == "air-1", "online default device dispatches immediately");
        Check(auto.IsWaiting && auto.Pending.Count == 1 && auto.Pending[0].Key == "ls:1", "offline enabled default device enters wait queue");
        Check(auto.Disabled.Count == 1 && auto.Disabled[0].Protocol == DefaultTarget.Mta, "disabled protocol target reported without waiting");
        Check(auto.RemainingSeconds(t0.AddSeconds(3)) == 9, "countdown reports remaining seconds accurately");

        // Late-arriving LocalSend device within 12s auto-dispatches and completes wait.
        var liveLs = new Device { Id = "ls:1", Name = "Linux PC", Protocol = LocalSendEngine.ProtocolName };
        var readyLate = auto.Poll([liveAir, liveLs], protoSettings, t0.AddSeconds(4));
        Check(readyLate.Count == 1 && readyLate[0].Id == "ls:1", "late-arriving default device auto-dispatches within window");
        Check(!auto.IsWaiting && !auto.TimedOut && auto.Pending.Count == 0, "waiting ends once all enabled defaults are dispatched");

        // Timeout case when a default device stays offline past 12s.
        var autoTimeout = new DefaultAutoDispatch();
        autoTimeout.Start([new DefaultTarget(DefaultTarget.AirDrop, "Missing iPad", "Missing iPad")], t0, TimeSpan.FromSeconds(12));
        Check(autoTimeout.Poll([], protoSettings, t0.AddSeconds(5)).Count == 0 && autoTimeout.IsWaiting, "still waiting before 12s deadline");
        Check(autoTimeout.Poll([], protoSettings, t0.AddSeconds(12)).Count == 0 && !autoTimeout.IsWaiting && autoTimeout.TimedOut,
            "timeout triggers at 12s deadline");

        // All-succeeded detection (including after Device.State clears back to "").
        var autoDone = new DefaultAutoDispatch();
        var doneDev = new Device { Id = "air-ok", Name = "iPhone", Protocol = "airdrop" };
        autoDone.Start([new DefaultTarget(DefaultTarget.AirDrop, "iPhone", "iPhone")], t0, TimeSpan.FromSeconds(12));
        Check(autoDone.Poll([doneDev], protoSettings, t0).Count == 1, "single online default dispatches");
        doneDev.Busy = true;
        doneDev.State = "sending";
        Check(!autoDone.IsAllSucceeded([doneDev]), "not succeeded while sending");
        doneDev.Busy = false;
        doneDev.State = "sent";
        Check(autoDone.IsAllSucceeded([doneDev]), "succeeded when sent");
        doneDev.State = "";
        Check(autoDone.IsAllSucceeded([doneDev]), "succeeded persists after transient State reset");
        doneDev.State = "partial";
        Check(!autoDone.IsAllSucceeded([doneDev]), "partial delivery must keep the send window open");

        // StopWaiting cancels wait cleanly without triggering timeout or auto-close.
        var autoStop = new DefaultAutoDispatch();
        autoStop.Start([new DefaultTarget(DefaultTarget.AirDrop, "Offline Mac", "Offline Mac")], t0, TimeSpan.FromSeconds(12));
        autoStop.StopWaiting();
        Check(!autoStop.IsWaiting && autoStop.Cancelled && !autoStop.TimedOut, "StopWaiting exits cleanly");

        if (failures == 0) Console.WriteLine("drag float self-test: ok");
        return failures == 0 ? 0 : 1;
    }
}
