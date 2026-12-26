using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using UnifiedRgb.Core;
using UnifiedRgb.Core.Automation;
using UnifiedRgb.Core.Devices;
using UnifiedRgb.Core.Sensors;
using UnifiedRgb.Core.Effects;
using UnifiedRgb.Core.Net;

namespace UnifiedRgb.App;

// Automation, night mode, PawnIO, OpenRGB lifecycle, device disable — split out of the 3,500-line MainViewModel (mechanical
// partial-class move, no behavior change).
public sealed partial class MainViewModel
{
    /// <summary>Hardware the last scan could SEE but could not fully drive.
    ///
    /// The whole point is that this is visible in the app rather than only in
    /// a log. A device that is present but held by vendor software, or that
    /// needs a driver, used to simply not appear - which reads as "UnifiedRGB
    /// does not support my mouse" when the truth is one sentence long and has
    /// a fix attached.</summary>
    public ObservableCollection<BlockedDevice> BlockedDevices { get; } = new();
    public bool HasBlockedDevices => BlockedDevices.Count > 0;

    void RefreshBlockedDevices()
    {
        BlockedDevices.Clear();
        foreach (var b in UnifiedRgb.Core.DetectionNotes.Current) BlockedDevices.Add(b);
        OnChanged(nameof(HasBlockedDevices));
    }

    /*-----------------------------------------------------*\
    | Device health: the UI-facing half of DeviceHealth.      |
    |                                                         |
    | Two sources, one list, because the user does not care   |
    | which of them a problem came from. A device we HOLD     |
    | reports through the write verdict (connected /          |
    | retrying / not responding / controlled by another app); |
    | hardware we could SEE but never open reports through    |
    | DetectionNotes, whose reasons map onto exactly the same |
    | words (BlockedDevice.Health).                           |
    |                                                         |
    | Rebuilt on a transition, never on a timer. A rig where  |
    | everything works never rebuilds this at all, which is   |
    | the point: the whole feature has to be free while it    |
    | has nothing to say.                                     |
    \*-----------------------------------------------------*/

    /// <summary>One device and what the app can honestly say about it.</summary>
    public sealed class DeviceHealthRow
    {
        public required string Name { get; init; }
        public required UnifiedRgb.Core.DeviceHealthState State { get; init; }

        /// <summary>"connected", "retrying", "not responding", "controlled by
        /// another app" - the one place those words are produced is
        /// DeviceHealth.Describe, so the badge, the log and a support bundle
        /// cannot drift apart.</summary>
        public required string StateText { get; init; }

        /// <summary>The specific thing, when there is one.</summary>
        public string? Detail { get; init; }

        /// <summary>What would fix it, or null. A status with no next step is
        /// just an accusation.</summary>
        public string? Remedy { get; init; }

        /// <summary>Worth a badge. Retrying is not: it clears itself on the
        /// next frame, and a warning that vanishes before it can be read is
        /// noise.</summary>
        public bool IsProblem => UnifiedRgb.Core.DeviceHealth.IsWorthShowing(State);

        public override string ToString()
            => Detail == null ? $"{Name}: {StateText}" : $"{Name}: {StateText} ({Detail})";
    }

    /// <summary>Every device the app knows about, with its health. Rebuilt in
    /// place on a real transition; bindable straight to an ItemsControl.</summary>
    public ObservableCollection<DeviceHealthRow> DeviceHealthRows { get; } = new();

    /// <summary>True when anything on the rig is not simply working. Drives a
    /// single badge rather than a per-row one, because the common case is zero
    /// problems and the second most common is exactly one.</summary>
    public bool AnyDeviceUnhealthy => DeviceHealthRows.Any(r => r.IsProblem);

    /// <summary>One line for the header, or empty when all is well.</summary>
    public string DeviceHealthSummary
    {
        get
        {
            var bad = DeviceHealthRows.Where(r => r.IsProblem).ToList();
            if (bad.Count == 0) return "";
            if (bad.Count == 1) return $"{bad[0].Name}: {bad[0].StateText}";
            return $"{bad.Count} devices need attention";
        }
    }

    /// <summary>Health for one device, for a per-row badge in the device list.
    /// Cheap: a dictionary probe and an uncontended lock.</summary>
    public UnifiedRgb.Core.DeviceHealthState HealthOf(IRgbDevice d)
        => UnifiedRgb.Core.DeviceHealth.Shared.StateOf(d);

    /// <summary>The same, as the words the user reads.</summary>
    public string HealthTextOf(IRgbDevice d)
        => UnifiedRgb.Core.DeviceHealth.Describe(HealthOf(d));


    /// <summary>Non-zero while a rebuild is already queued, so a burst of
    /// transitions (a dongle pulled while six devices are streaming) costs one
    /// dispatcher hop rather than six. An int through Interlocked rather than a
    /// bool: the writers are effect workers, applier lanes and SDK socket
    /// threads, and an unsynchronised read that saw a stale "queued" dropped
    /// that device's transition entirely - the badge for a device that had just
    /// died simply never appeared.</summary>
    int _healthRefreshQueued;
    int _healthRefreshRevision;

    /// <summary>Subscribe once, at construction. The handler runs on whichever
    /// thread wrote - an effect worker, an applier lane, an SDK socket - so
    /// everything it touches has to get back to the UI first.</summary>
    void HookDeviceHealth()
    {
        UnifiedRgb.Core.DeviceHealth.Shared.Changed += _ =>
        {
            Interlocked.Increment(ref _healthRefreshRevision);
            QueueDeviceHealthRefresh();
        };
    }

    void QueueDeviceHealthRefresh()
    {
        if (Interlocked.Exchange(ref _healthRefreshQueued, 1) == 1) return;
        _dispatcher.BeginInvoke(new Action(() =>
        {
            int revision = Volatile.Read(ref _healthRefreshRevision);
            bool rebuilt = false;
            try { RefreshDeviceHealth(); rebuilt = true; }
            finally
            {
                Interlocked.Exchange(ref _healthRefreshQueued, 0);
                // A worker may transition after its row was read. Keep that
                // change instead of dropping it with the in-progress refresh.
                //
                // Only after a rebuild that actually finished. Re-queuing from a
                // THROWN refresh turned one dispatcher-unhandled exception into a
                // repeating one, which is how a single bad row takes the app down
                // instead of showing up once in the log.
                if (rebuilt && Volatile.Read(ref _healthRefreshRevision) != revision) QueueDeviceHealthRefresh();
            }
        }));
    }

    /// <summary>Rebuild the rows from both sources. UI thread only.</summary>
    internal void RefreshDeviceHealth()
    {
        // An SDK client holding a device IS "controlled by another app", and
        // the bridge has no event to tell us: it tells us by calling
        // StopEffectsOn and ReleaseHold, both of which land here. Re-asking
        // every device whether it is still claimed is a handful of dictionary
        // probes, and it means a stale claim cannot survive a rebuild.
        foreach (var d in Devices)
            UnifiedRgb.Core.DeviceHealth.Shared.SetHeldByOther(
                d, _lighting.IsClientOwned(d), "an OpenRGB client");

        DeviceHealthRows.Clear();
        foreach (var d in Devices)
        {
            var state = UnifiedRgb.Core.DeviceHealth.Shared.StateOf(d);
            DeviceHealthRows.Add(new DeviceHealthRow
            {
                Name = d.Name,
                State = state,
                StateText = UnifiedRgb.Core.DeviceHealth.Describe(state),
                Detail = UnifiedRgb.Core.DeviceHealth.Shared.DetailOf(d),
                Remedy = UnifiedRgb.Core.DeviceHealth.Remedy(state),
            });
        }

        // Hardware the scan could see but never opened has no instance to key
        // health by, so it comes from the detection channel instead - the same
        // words, because BlockedDevice.Health maps those reasons onto this
        // enum rather than a parallel one being invented beside it.
        foreach (var b in BlockedDevices)
            DeviceHealthRows.Add(new DeviceHealthRow
            {
                Name = b.What,
                State = b.Health,
                StateText = UnifiedRgb.Core.DeviceHealth.Describe(b.Health),
                Detail = b.Detail,
                Remedy = b.Remedy ?? UnifiedRgb.Core.DeviceHealth.Remedy(b.Health),
            });

        OnChanged(nameof(AnyDeviceUnhealthy));
        OnChanged(nameof(DeviceHealthSummary));
    }

    /*-----------------------------------------------------*\
    | Automation primitives: capture the current lighting,   |
    | restore (frames + running effects) and lights-off.     |
    | Automation transitions ride these so ad-hoc unsaved    |
    | lighting survives a game session or a lock.            |
    \*-----------------------------------------------------*/
    public sealed class LightState
    {
        public required Dictionary<string, Rgb[]> Frames { get; init; }
        public required List<EffectAssignment> Effects { get; init; }
        public string? ProfileName { get; init; }
        public string? AppliedProfileName { get; init; }
        /// <summary>See _pickersSinceApply: the name above is the LEDs, not
        /// necessarily the panel, show or wallpaper the profile now asks for.</summary>
        public bool PickersSinceApply { get; init; }
        public SceneSequencer.Playback? ShowPlayback { get; init; }
        public string WallpaperChoice { get; init; } = NoWallpaper;
        public PumpRow PumpChoice { get; init; } = PumpNone;
        public string ShowChoice { get; init; } = NoShow;
        // Actual external state is separate from an unsaved picker choice.
        public string? ActiveWallpaper { get; init; }
        /// <summary>Unsaved-changes flag at capture time, so an override round
        /// trip doesn't quietly drop the close-time save prompt.</summary>
        public bool Dirty { get; init; }
        /// <summary>The pump screen at capture time (null = no panel). A rule's
        /// profile can bring its own screen; restoring the LEDs without this
        /// left the panel on the rule's screen after the rule ended.</summary>
        public LcdDesignerViewModel.LcdSnapshot? Screen { get; init; }
    }

    internal Func<string?> ReadWallpaperProfile = () => Services.WallpaperEngine.ActiveProfile;

    /// <summary>Whether this machine has any reason to ask Wallpaper Engine what
    /// is on screen. Reading it means a stat of config.json and, when Wallpaper
    /// Engine has just rewritten it, a parse - and CaptureState runs on the UI
    /// thread with an SDK socket thread blocked inside _ui.Invoke waiting for it.
    ///
    /// The only thing that ever CHANGES the wallpaper here is
    /// ApplyWallpaperProfile, which fires for a profile carrying one. If no
    /// profile does and the picker is on none, nothing we do can move it, so
    /// there is nothing to put back and no reason to look.</summary>
    bool WallpaperInPlay
        => !string.IsNullOrWhiteSpace(_wallpaperChoice) && _wallpaperChoice != NoWallpaper
           || Profiles.Any(p => !string.IsNullOrWhiteSpace(p.Wallpaper));
    internal Func<string?, bool> ApplyWallpaperProfile = Services.WallpaperEngine.Apply;

    public LightState CaptureState()
    {
        // The effects are always replaced now, dark or not. They used to be kept
        // from before the dark, because LightsOff stopped every channel and the
        // capture could not tell "stopped by the dark" from "switched off": an
        // effect the user picked inside a dark window was then lost on the way
        // back. LightsOff leaves every effect PENDING instead (TargetFx.HeldBase,
        // as a client hold does), so CaptureEffects is faithful in the dark too.
        _recoveryLighting.Remember(Devices, FrameFor, CaptureEffects());
        return new()
        {
            Frames = _recoveryLighting.Frames.ToDictionary(p => p.Key, p => (Rgb[])p.Value.Clone()),
            Effects = _recoveryLighting.Effects.ToList(),
            ProfileName = SelectedProfile?.Name,
            AppliedProfileName = _appliedProfile,
            PickersSinceApply = _pickersSinceApply,
            ShowPlayback = Shows.CapturePlayback(),
            WallpaperChoice = _wallpaperChoice,
            PumpChoice = _pumpChoice,
            ShowChoice = _showChoice,
            ActiveWallpaper = WallpaperInPlay ? ReadWallpaperProfile() : null,
            Dirty = _dirty,
            Screen = Lcd.SnapshotDesign(),
        };
    }

    /// <summary>Stop our effects on one device, leaving every other device
    /// running. Used when an SDK client takes a device over: two writers on one
    /// lane would just fight.</summary>
    public void StopEffectsOn(IRgbDevice device)
    {
        // A device a rescan has just replaced is not held, and nothing about it
        // is touched. The hold is keyed by instance, and one taken on the old
        // instance after the rescan cleared them would pin it (handles and all)
        // for the life of the process. The rest went wrong too: the loop below
        // matches by NAME, so it marked the new instance's running effects as
        // stopped by a client that never took it, and the health mark put the
        // old instance back into the table the rescan had just reset.
        if (!Devices.Contains(device)) return;
        // What was running is what comes back when the client lets go. The
        // channel object survives the stop, but LiveChannel drops a dead one
        // the first time anything asks, so the base colour is kept on the
        // target state where the restart (RestoreDevice) will find it.
        foreach (var fx in _targetFx.Values)
            if (fx.Channel is { } ch && ch.Device.Name == device.Name && ChoiceOf(fx).Effect != null)
                fx.HeldBase = ch.BaseColor;
        _engine.StopRange(device, 0, device.LedCount);
        // A wireless-fan bake still rendering, or its upload already queued,
        // would answer the takeover a moment later with the animation, over
        // the client's picture. The upload re-checks the claim too.
        if (device is LianLiWireless lw) _bake.Cancel(lw);
        _lighting.Hold(device);
        // The SDK bridge calls this and nothing else does, so it is the one
        // hook the app has for "a client just took this device". Saying so
        // here is what turns an invisible takeover into the "controlled by
        // another app" badge, and it costs one dictionary probe.
        UnifiedRgb.Core.DeviceHealth.Shared.SetHeldByOther(device, true, "an OpenRGB client");
    }

    /// <summary>One client let go of one device: it is no longer held, whatever
    /// other claims are still standing. Without a per-device release, a second
    /// client still holding a different device kept every released device in
    /// the held set - and RefreshDeviceHealth ORs that set, so the released device
    /// re-declared itself "controlled by another app", advising the user to
    /// close a program that had already let go, for the rest of the session.
    /// The lighting itself comes back through RestoreDevice, which the bridge
    /// calls right after this.</summary>
    public void ReleaseHold(IRgbDevice device) => ReleaseHold(device, refresh: true);

    /// <summary><paramref name="refresh"/> false for a caller releasing SEVERAL
    /// devices in a row. RefreshDeviceHealth clears the bound row collection and
    /// rebuilds it a row per device, so a loop over k held devices made the Device
    /// Health list blank and repopulate k times on the UI thread. Release them all,
    /// then refresh once.</summary>
    public void ReleaseHold(IRgbDevice device, bool refresh)
    {
        if (!_lighting.Unhold(device)) return;
        UnifiedRgb.Core.DeviceHealth.Shared.SetHeldByOther(device, false, "an OpenRGB client");
        if (refresh) RefreshDeviceHealth();
    }

    /// <summary>One device coming back from an SDK client, with nothing else on
    /// the desk touched. What comes back is the user's CURRENT intent for that
    /// device, not a snapshot from when the client arrived: the stored frame,
    /// which every profile apply and hand edit kept up to date under the claim
    /// (they write the frame and leave the hardware to the client), and every
    /// effect wanted on the device, which the claim stopped or refused to start
    /// and which waits in its target state with its base colour (HeldBase).
    ///
    /// Per device on purpose. The old whole-desk snapshot, restored when the
    /// LAST claim ended, had two ways of being wrong: a device released while
    /// another was still held kept the client's last frame until the unrelated
    /// claim let go, and the restore undid hand edits made meanwhile on devices
    /// no client had touched. A dark window or a locked session is honoured -
    /// the intent stays ready and the automation's relight brings it back - and
    /// a device another client still holds is left to that client.</summary>
    public void RestoreDevice(IRgbDevice device)
    {
        // A release of an instance a rescan has replaced (the old server's stop
        // ends the claims it still had, and the restore runs after the swap) has
        // nothing to put back: Rescan carried the lighting to the new instance,
        // and pushing here wrote to a disposed handle and stored a frame for it.
        if (!Devices.Contains(device)) return;
        if (_lighting.IsClientOwned(device)) return;
        if (LightsSuppressed) return;
        // A colour calibration is driving the hardware: pushing the statics
        // and restarting effects here painted over its reference patches. Its
        // own restore on close puts back the whole desk, this device included
        // (the claim it captured has ended by then, so it is written).
        if (Services.CalibrationAid.AnyActive) return;
        _lighting.PushFrame(device);
        if (RestartPendingEffects(device)) NotifyModeChanged();
        RequestLianRebake();
    }

    /// <summary>Start every effect waiting on this device (TargetFx.HeldBase):
    /// the ones a client's claim stopped or refused, and the ones the dark kept
    /// pending. True when any started.</summary>
    bool RestartPendingEffects(IRgbDevice device)
    {
        bool started = false;
        foreach (var fx in _targetFx.Values)
        {
            if (fx.Device != device.Name || fx.HeldBase is not { } baseColor) continue;
            fx.HeldBase = null;
            var choice = ChoiceOf(fx);
            if (choice.Effect == null || LiveChannel(fx) != null) continue;
            fx.Channel = _engine.Start(device, fx.Offset, fx.Count, FrameFor(device), ResolveEffect(fx, choice),
                                       SignedSpeed(fx), baseColor, CanvasPositions(device, fx.Offset, fx.Count));
            _lighting.NoteOtherWrite(device);
            started = true;
        }
        return started;
    }

    /// <summary>The lights are on again: anything still showing the lights-off
    /// black gets its stored frame, and every effect the dark kept pending
    /// starts. Idempotent, and a no-op after a full restore, which already
    /// painted all of it.
    ///
    /// The safety net under every way out of the dark. Each of those used to
    /// repaint only what it happened to name - a hand edit relit the one edited
    /// device, a profile the devices it listed, a restore the devices in its
    /// snapshot - and anything else kept the black with the suppression already
    /// gone, so nothing would ever relight it and the settled save then stored
    /// that black in a mouse's flash. A device a client holds is the client's.</summary>
    public void RelightLeftovers()
    {
        if (LightsSuppressed) return;
        bool started = false;
        foreach (var d in Devices)
        {
            if (_lighting.IsClientOwned(d)) continue;
            if (_lighting.IsBlackedOut(d)) _lighting.PushFrame(d);
            started |= RestartPendingEffects(d);
        }
        if (!started) return;
        NotifyModeChanged();
        RequestLianRebake();
    }

    /// <param name="honorSuppression">Kept for the callers that say so out
    /// loud (the calibration restore). The dark is honoured either way now: the
    /// write boundary enforces it, so a restore while the lights are off
    /// records the snapshot - frames, effects as pending, selection, playback -
    /// and writes nothing lit.</param>
    public void RestoreState(LightState s, bool honorSuppression = false)
    {
        bool suppressed = LightsSuppressed;
        _recoveryLighting.Restore(s.Frames, s.Effects);
        // A snapshot is THIS hardware as it stood a moment ago, so its ranges need
        // no correcting - but the remaps left over from the last profile apply do,
        // or the ad-hoc lighting we are putting back gets shifted by somebody
        // else's saved layout.
        _remap.Clear();
        _engine.StopAll();   // before the static writes (see LoadProfile)
        // Stored either way; written only where the boundary allows it (not to
        // a client's device, not in the dark).
        foreach (var d in Devices)
            if (s.Frames.TryGetValue(d.Name, out var saved)) RestoreFrame(d, saved);
        // In the dark these are recorded as pending, not started.
        RestoreEffects(s.Effects);
        // Restore the selection exactly - including "no profile selected" (an
        // app rule's profile used to stay selected over restored ad-hoc lighting).
        // A snapshot can be hours old (an automation's return point), and the
        // profile, screen or show it names may have been renamed since: every
        // name is followed to what it is called now (see RenameMap).
        string? picked = FollowProfileRename(s.ProfileName);
        SelectProfileRestored(picked is null ? null
            : Profiles.FirstOrDefault(p => p.Name == picked)
              ?? Profiles.FirstOrDefault(p => p.Name.Equals(picked, StringComparison.OrdinalIgnoreCase)));
        _wallpaperChoice = s.WallpaperChoice;
        _pumpChoice = s.PumpChoice.Screen is string screen && Lcd.FollowScreenRename(screen) is string now && now != screen
            ? new PumpRow(now, now) : s.PumpChoice;
        _showChoice = Shows.FollowShowRename(s.ShowChoice) ?? NoShow;
        RefreshPumpRows();   // so a restored pick is a row the pickers actually list
        _appliedProfile = FollowProfileRename(s.AppliedProfileName);
        _pickersSinceApply = s.PickersSinceApply;
        Shows.RestorePlayback(s.ShowPlayback);
        SetDirty(s.Dirty);
        OnChanged(nameof(WallpaperChoice));
        OnChanged(nameof(PumpChoice));
        OnChanged(nameof(ShowChoice));
        SyncWheelToSelection();
        // The screen goes back with the LEDs: the snapshot is the whole desk.
        if (!suppressed && s.Screen != null) Lcd.RestoreDesign(s.Screen);
        if (!suppressed && s.ActiveWallpaper != null) ApplyWallpaperProfile(s.ActiveWallpaper);
        // Wake the pump LCD back up (LightsOff blanked it during sleep/lock).
        if (!suppressed) SetPumpLcdOn(true);
        if (suppressed)
        {
            // Restored in the dark, the desk must END dark. Copying the frames
            // was all this did, so whatever had been lit during the dark - the
            // calibration aid's reference patch, the one restore that runs then
            // - stayed lit until the window ended. Every device but a client's
            // goes back to the black.
            foreach (var d in Devices)
                if (!_lighting.IsClientOwned(d)) _lighting.PushBlack(d);
        }
        // Lit: a device this snapshot does not name (it appeared after the
        // capture) may still be on the black.
        else RelightLeftovers();
        // ReleaseHold and rescan own claim removal. A restore can also happen
        // during an active claim, even before its first painted frame.
        RefreshDeviceHealth();
    }

    /// <summary>Stop every effect and black every device — WITHOUT touching
    /// the stored frames, so RestoreState/reapply brings it all back.</summary>
    public void LightsOff()
    {
        LightsSuppressed = true;
        // A settled-colour save still pending would otherwise run against the
        // black below; the restore on the way back restarts it.
        _persistTimer?.Stop();
        // Every running effect stays WANTED: pending on its target, exactly as
        // a client's claim leaves it (HeldBase), so a capture taken in the dark
        // still names it and the way back starts it. The channel reference
        // used to be all that remembered it, and LiveChannel drops a stopped
        // one the first time anything asks.
        foreach (var fx in _targetFx.Values)
            if (fx.Channel is { } ch && ChoiceOf(fx).Effect != null) { fx.HeldBase = ch.BaseColor; fx.Channel = null; }
        _engine.StopAll();
        // Before the black frames: a wireless-fan bake still rendering, or its
        // upload already queued, would otherwise reach the fans after them and
        // animate a desk that is meant to be dark.
        _bake.CancelInFlight();
        // A header test the Headers… dialog left lit (see BlankHeaderTest).
        if (Devices.OfType<GigabyteIt5711>().FirstOrDefault() is { } board) BlankHeaderTest(board);
        foreach (var d in Devices) _lighting.PushBlack(d);
        // The pump LCD isn't an RGB device, so blank it separately - otherwise
        // sleep/lock leaves the screen lit.
        SetPumpLcdOn(false);
    }

    internal SettingsData SettingsData => _store.Settings;

    /*--- automation settings surface ---*/
    public ObservableCollection<AutomationRule> AutoRules { get; } = new();

    /// <summary>Settings pass-through setter: assign, persist, notify — the
    /// pattern nine bindable settings repeated by hand (a no-op when unchanged).</summary>
    void SetSetting<T>(T current, T value, Action<T> assign, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        assign(value);
        _store.SaveSettings();
        OnChanged(name);
    }

    public bool LockLightsOff
    {
        get => _store.Settings.LockLightsOff;
        set => SetSetting(_store.Settings.LockLightsOff, value, v => _store.Settings.LockLightsOff = v);
    }
    /// <summary>Half-hour choices for the night window dropdowns.</summary>
    public static string[] TimeOptions { get; } =
        Enumerable.Range(0, 48).Select(i => $"{i / 2:00}:{(i % 2) * 30:00}").ToArray();

    public bool NightMode
    {
        get => _store.Settings.NightMode;
        set => SetSetting(_store.Settings.NightMode, value, v => _store.Settings.NightMode = v);
    }
    public string NightStart
    {
        get => _store.Settings.NightStart;
        set => SetSetting(_store.Settings.NightStart, value, v => _store.Settings.NightStart = v);
    }
    public string NightEnd
    {
        get => _store.Settings.NightEnd;
        set => SetSetting(_store.Settings.NightEnd, value, v => _store.Settings.NightEnd = v);
    }
    /// <summary>Night mode waits for ~10 min of inactivity instead of firing at
    /// the start time - so an evening session isn't cut off mid-use.</summary>
    public bool NightIdleOnly
    {
        get => _store.Settings.NightIdleOnly;
        set => SetSetting(_store.Settings.NightIdleOnly, value, v => _store.Settings.NightIdleOnly = v);
    }
    public bool AppSwitchEnabled
    {
        get => _store.Settings.AppSwitchEnabled;
        set => SetSetting(_store.Settings.AppSwitchEnabled, value, v => _store.Settings.AppSwitchEnabled = v);
    }

    public IReadOnlyList<string> ProfileNames => Profiles.Select(p => p.Name).ToList();

    /// <summary>Add a fully-specified rule (the dialog validates both
    /// halves — a blank rule can never exist again).</summary>
    public void AddAutoRuleExplicit(string process, string profile)
    {
        if (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(profile)) return;
        var r = new AutomationRule { Process = process.Trim(), Profile = profile };
        (_store.Settings.AutomationRules ??= new()).Add(r);
        AutoRules.Add(r);
        _store.SaveSettings();
    }

    /// <summary>Reorder a rule. Order is priority: the TOP matching rule
    /// wins when several match (the matcher returns the first hit).</summary>
    public void MoveAutoRule(AutomationRule r, int newIndex)
    {
        var list = _store.Settings.AutomationRules;
        if (list == null) return;
        int old = list.IndexOf(r);
        if (old < 0) return;
        newIndex = Math.Clamp(newIndex, 0, list.Count - 1);
        if (old == newIndex) return;
        list.RemoveAt(old);
        list.Insert(newIndex, r);
        AutoRules.Move(old, newIndex);
        _store.SaveSettings();
    }

    public void RemoveAutoRule(AutomationRule r)
    {
        _store.Settings.AutomationRules?.Remove(r);
        AutoRules.Remove(r);
        _store.SaveSettings();
    }

    public void PersistAutomation() => _store.SaveSettings();

    /*--- schedules ---*/
    public ObservableCollection<ScheduleRule> Schedules { get; } = new();

    public void AddSchedule(ScheduleRule r)
    {
        (_store.Settings.Schedules ??= new()).Add(r);
        Schedules.Add(r);
        _store.SaveSettings();
        OnChanged(nameof(ScheduleSummary));
    }

    public void RemoveSchedule(ScheduleRule r)
    {
        _store.Settings.Schedules?.Remove(r);
        Schedules.Remove(r);
        _store.SaveSettings();
        OnChanged(nameof(ScheduleSummary));
    }

    /// <summary>"Next: lights off at 23:00" for the Settings line, so the
    /// feature says what it is about to do without opening the editor.</summary>
    public string ScheduleSummary
    {
        get
        {
            var next = ScheduleRule.NextChange(_store.Settings.Schedules, DateTime.Now);
            if (next is not (DateTime when, ScheduleRule rule)) return "Nothing scheduled.";
            string what = rule.Action == ScheduleAction.LightsOff
                ? "lights off"
                : $"profile '{rule.Profile}'";
            string day = when.Date == DateTime.Today ? "today"
                : when.Date == DateTime.Today.AddDays(1) ? "tomorrow"
                : when.DayOfWeek.ToString();
            return $"Next: {what} {day} at {rule.Start}.";
        }
    }

    /// <summary>The summary is computed, so it has to be asked to refresh once
    /// the editor closes.</summary>
    public void RefreshScheduleSummary() => OnChanged(nameof(ScheduleSummary));

    /*--- sensor rules ---*/
    public ObservableCollection<SensorRule> SensorRules { get; } = new();

    public bool SensorRulesEnabled
    {
        get => _store.Settings.SensorRulesEnabled;
        set => SetSetting(_store.Settings.SensorRulesEnabled, value, v => _store.Settings.SensorRulesEnabled = v);
    }

    /*-----------------------------------------------------*\
    | OpenRGB SDK server: other software driving our lights. |
    \*-----------------------------------------------------*/

    public bool SdkServerEnabled
    {
        get => _store.Settings.SdkServerEnabled;
        set
        {
            if (_store.Settings.SdkServerEnabled == value) return;
            SetSetting(_store.Settings.SdkServerEnabled, value, v => _store.Settings.SdkServerEnabled = v);
            RestartSdkServer();
        }
    }

    public bool SdkServerLan
    {
        get => _store.Settings.SdkServerLan;
        set
        {
            if (_store.Settings.SdkServerLan == value) return;
            SetSetting(_store.Settings.SdkServerLan, value, v => _store.Settings.SdkServerLan = v);
            RestartSdkServer();   // the bind address changed
        }
    }

    /// <summary>What the settings pane shows under the toggle: where we are
    /// listening and who is connected.</summary>
    public string SdkServerStatus
    {
        get
        {
            if (!SdkServerEnabled) return "Off.";
            if (_sdkServer is not { Running: true }) return "Could not open a port.";
            string where = SdkServerLan ? "on the network" : "on this machine";
            var names = _sdkServer.ClientNames;
            string who = names.Count == 0 ? "No clients connected."
                       : names.Count == 1 ? $"Connected: {names[0]}."
                       : $"Connected: {string.Join(", ", names)}.";
            return $"Listening {where} on port {_sdkServer.Port}. {who}";
        }
    }

    void RestartSdkServer()
    {
        _sdkServer?.Dispose();
        _sdkServer = null;
        // A host per server, retired with it - after the stop, whose releases are
        // real ones and still run. One host shared by every server let a client
        // thread the old server's stop could not wait out keep calling in, and
        // since SetDevices below re-points that host at the new list, take a
        // device for a server that will never let it go again: held for the rest
        // of the session, with every static write to it refused.
        _sdkHost?.Retire();
        _sdkHost = null;
        if (!SdkServerEnabled) { OnChanged(nameof(SdkServerStatus)); return; }

        _sdkHost = new Services.OpenRgbHost(this, _lighting, System.Windows.Threading.Dispatcher.CurrentDispatcher);
        _sdkHost.SetDevices(Devices);
        var server = new UnifiedRgb.Core.Net.OpenRgbServer(_sdkHost);
        // Fired from a socket thread; the status line is a UI binding.
        server.ClientsChanged += () => _dispatcher.BeginInvoke(() => OnChanged(nameof(SdkServerStatus)));
        // With the bridge up, the default port belongs to the bundled OpenRGB,
        // so take the alternate outright rather than racing it for 6742. With
        // the bridge option on but OpenRGB NOT running (install or launch
        // failed) the ecosystem port is free and ours to use, so SDK clients
        // that expect 6742 still find us. IsServerUp probes honestly here: our
        // previous server is already disposed, so it cannot answer the probe.
        // "Up" OR "being launched": the crash-bisect relaunch loop and the
        // detector-config restart leave the port empty for seconds at a time,
        // and a Rescan the user triggers inside that window must not take it.
        bool bridgeOwnsPort = _store.Settings.UseOpenRgb && (OpenRgbManager.IsServerUp() || OpenRgbManager.Launching);
        server.Start(SdkServerLan, bridgeOwnsPort ? OpenRgbServer.AlternatePort : 0);
        _sdkServer = server;
        OnChanged(nameof(SdkServerStatus));
    }

    /// <summary>Called after every detect, including the first. Rescan unwinds
    /// the claims (DeviceListChanged) and disposes the server BEFORE the old
    /// instances go away, so from there this only brings a fresh server up on
    /// the new list when the user has it on; clients reconnect to it. The second
    /// branch serves a caller that kept the server up across a detect.</summary>
    /// <summary>After a detect: bring the SDK server back up on the new device
    /// list. Rescan has always taken the old server down by now (and retired
    /// its host, so a client thread it could not wait out cannot claim a new
    /// instance), so this is a fresh start, never an update in place.</summary>
    void SyncSdkServer()
    {
        if (SdkServerEnabled && _sdkServer == null) RestartSdkServer();
    }

    /*-----------------------------------------------------*\
    | Counter-Strike 2 game state.                           |
    \*-----------------------------------------------------*/

    UnifiedRgb.Core.Games.GsiServer? _gsi;

    public bool Cs2Enabled
    {
        get => _store.Settings.Cs2Enabled;
        set
        {
            if (_store.Settings.Cs2Enabled == value) return;
            SetSetting(_store.Settings.Cs2Enabled, value, v => _store.Settings.Cs2Enabled = v);
            if (value) StartGsi();
            else
            {
                // Take the config out too: leaving it behind means the game
                // keeps posting to a port nothing is listening on, and pays the
                // timeout on every update.
                UnifiedRgb.Core.Games.GsiConfig.ForgetCs2Folders();
                UnifiedRgb.Core.Games.GsiConfig.Uninstall();
                _gsi?.Dispose(); _gsi = null;
                UnifiedRgb.Core.Effects.Cs2Effect.Server = null;
            }
            OnChanged(nameof(Cs2Status));
        }
    }

    /// <summary>The token in the game's config. Made once and kept, so
    /// re-installing does not orphan a config written earlier.</summary>
    string GsiToken
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_store.Settings.GsiToken))
            {
                _store.Settings.GsiToken = UnifiedRgb.Core.Games.GsiServer.NewToken();
                _store.SaveSettings();
            }
            return _store.Settings.GsiToken!;
        }
    }

    public string Cs2Status
    {
        get
        {
            if (!Cs2Enabled) return "Off.";
            if (_gsi is not { Running: true }) return "Could not open a port.";
            if (_gsi.Connected)
            {
                var s = _gsi.State;
                string where = s.Playing ? $"in game, {s.Health} health" : "in game";
                return $"Connected: {where}.";
            }
            return UnifiedRgb.Core.Games.GsiConfig.Cs2CfgFolders().Count == 0
                ? "Counter-Strike 2 was not found. Install the config by hand, or install the game first."
                : "Waiting for the game. Start CS2 with the config installed.";
        }
    }

    void StartGsi()
    {
        if (!Cs2Enabled) return;
        if (_gsi is { Running: true }) return;

        var server = new UnifiedRgb.Core.Games.GsiServer();
        int port = server.Start(GsiToken);
        if (port == 0) { OnChanged(nameof(Cs2Status)); return; }

        // The listener steps to the next free port, and the game's config was
        // written with the port of the day it was installed: with 27180 taken
        // by something else at a later launch the game posted to a port nobody
        // listened on and the status blamed the game. Our own file, so it is
        // simply rewritten to the port we actually have.
        try
        {
            if (UnifiedRgb.Core.Games.GsiConfig.InstalledPort() is int installed && installed != port)
            {
                var rewritten = UnifiedRgb.Core.Games.GsiConfig.Install($"http://localhost:{port}", GsiToken, out string? err);
                UnifiedRgb.Core.Log.Info("gsi", rewritten.Count > 0
                    ? $"the game's config named port {installed}, rewritten for port {port}"
                    : $"the game's config names port {installed} but the listener is on {port} and the file could not be rewritten: {err}");
            }
        }
        catch (Exception ex) { UnifiedRgb.Core.Log.Warn("gsi", $"config port check failed: {ex.Message}"); }

        // Fired from the listener thread; the status line is a UI binding.
        server.ConnectedChanged += () => _dispatcher.BeginInvoke(() => OnChanged(nameof(Cs2Status)));
        _gsi = server;
        UnifiedRgb.Core.Effects.Cs2Effect.Server = server;
    }

    /// <summary>Write the game's config file. Returns what to show the user:
    /// the paths written, or why it could not be.</summary>
    public string InstallCs2Config()
    {
        StartGsi();
        if (_gsi is not { Running: true }) return "The listener could not open a port, so there is nothing to point the game at.";

        UnifiedRgb.Core.Games.GsiConfig.ForgetCs2Folders();   // the user may have just installed the game
        var written = UnifiedRgb.Core.Games.GsiConfig.Install(
            $"http://localhost:{_gsi.Port}", GsiToken, out string? error);
        OnChanged(nameof(Cs2Status));

        if (written.Count > 0)
            return "Installed to:" + Environment.NewLine
                 + string.Join(Environment.NewLine, written) + Environment.NewLine
                 + Environment.NewLine + "Restart CS2 if it is running.";
        return error ?? "Counter-Strike 2 was not found.";
    }

    /// <summary>The config file's contents, for the user to paste by hand when
    /// writing it failed (a locked folder, a game on a drive we cannot write).</summary>
    public string Cs2ConfigText()
    {
        StartGsi();
        int port = _gsi?.Port ?? UnifiedRgb.Core.Games.GsiServer.DefaultPort;
        return UnifiedRgb.Core.Games.GsiConfig.Build($"http://localhost:{port}", GsiToken);
    }

    /*-----------------------------------------------------*\
    | The desk canvas.                                       |
    \*-----------------------------------------------------*/

    public UnifiedRgb.Core.Effects.CanvasLayout Canvas =>
        UnifiedRgb.Core.Effects.CanvasLayout.Current ??= UnifiedRgb.Core.Effects.CanvasLayout.Load();

    public bool CanvasEnabled
    {
        get => Canvas.Enabled;
        set
        {
            if (Canvas.Enabled == value) return;
            var layout = Canvas;
            layout.Enabled = value;
            if (value) layout.AutoArrange(Devices);
            layout.Save();
            OnChanged(nameof(CanvasEnabled));
            OnChanged(nameof(CanvasStatus));
            // Everything already running was started against the old
            // coordinates, so it is restarted here. Without this the switch
            // would only affect effects applied AFTER it, which is not what
            // "render effects across the desk" says.
            //
            // (Not while the lights are deliberately off: ReapplyEffects
            // itself refuses then. See there.)
            ReapplyEffects();
        }
    }

    /// <summary>Counts the placed devices that are attached: the desk also
    /// remembers ones that are away, and those render nothing. It said "all 11"
    /// on a desk of 7 while four old mice sat in the file.</summary>
    public string CanvasStatus => Canvas.Enabled
        ? $"On. Effects render across all {Canvas.Items.Count(i => Devices.Any(d => d.Name == i.Device))} device(s) as one image."
        : "Off. Effects render per device, exactly as they always have.";

    /// <summary>The desk editor adds, moves and forgets devices without going
    /// through a property here, so Settings asks again when it closes.</summary>
    public void RefreshCanvasStatus() => OnChanged(nameof(CanvasStatus));

    /// <summary>Pick up a setup that was just imported over the top of us.
    ///
    /// This is not optional politeness. Everything the import wrote is also
    /// held in memory here, and the next routine save (a slider, a profile, a
    /// window move) would write the pre-import copy straight back over it. So
    /// the rule is: reload immediately, in the same gesture as the import.
    ///
    /// Rebuild cached collections as well as settings pass-throughs, then refresh
    /// the runtime output without taking over an SDK client or relighting a
    /// suppressed setup.</summary>
    public void ReloadAfterImport(UnifiedRgb.App.Services.ImportResult result)
    {
        if (!result.Ok) return;
        // First, so nothing that throws further down can skip it: the hub's
        // next save would otherwise put the old curves back over the import.
        if (result.FanConfigChanged) AfterFanConfigImport?.Invoke();
        if (result.ProfilesChanged) _appliedProfile = null;

        if (result.ProfilesChanged || result.SettingsChanged)
        {
            string? was = _selectedProfile?.Name;
            _store.Reload();
            Profiles.Clear();
            foreach (var p in _store.Profiles) Profiles.Add(p);
            // The selection is by reference, and every Profile object was just
            // replaced, so re-find it by name or drop it rather than leaving a
            // dangling one selected.
            SelectProfileRestored(was == null ? null
                : Profiles.FirstOrDefault(p => p.Name.Equals(was, StringComparison.OrdinalIgnoreCase)));
            // _dirty is left alone. It used to be cleared here, but an import
            // replaces files, not the lighting on the desk: unsaved edits are
            // still there, and clearing the flag let the app close without the
            // prompt that would have saved them.
            RefreshPumpRows();
            SyncPumpChoice(_selectedProfile);
            SyncWallpaperChoice(_selectedProfile);
            OnChanged(nameof(ProfileNames));
        }

        if (result.CanvasChanged)
        {
            UnifiedRgb.Core.Effects.CanvasLayout.Reload();
            SyncCanvas();
            ReapplyEffects();   // refuses in the dark: see there
        }

        if (result.ScenesChanged)
        {
            // Both sides of one file. The shows are torn down BEFORE the store is
            // replaced - a running show would otherwise keep stepping through a
            // store nobody saves any more, and its step handlers would stay
            // hooked to the old objects - and rebuilt after, against the new one.
            Shows.Reset();
            Lcd.ReloadScenes(result.CurrentScreenChanged);
            Shows.Init();
        }
        if (result.ProfilesChanged) Shows.NotifyProfilesChanged();
        if (result.ProfilesChanged || result.SettingsChanged)
        {
            AutoRules.Clear();
            foreach (var rule in _store.Settings.AutomationRules ?? new()) AutoRules.Add(rule);
            Schedules.Clear();
            foreach (var rule in _store.Settings.Schedules ?? new()) Schedules.Add(rule);
            SensorRules.Clear();
            foreach (var rule in _store.Settings.SensorRules ?? new()) SensorRules.Add(rule);
            CustomColors.Clear();
            foreach (var hex in _store.Settings.CustomColors ?? Array.Empty<string>())
                if (Rgb.TryFromHex(hex, out var color)) CustomColors.Add(color);
            _favorites = new HashSet<string>((IEnumerable<string>?)_store.Settings.FavoriteEffects ?? DefaultFavorites,
                StringComparer.OrdinalIgnoreCase);
            RefreshVisibleEffects();
            UnifiedRgb.Core.Master.Brightness = _store.Settings.MasterBrightness;
        }
        if (result.CalibrationChanged) UnifiedRgb.Core.Calibration.Reload();
        if (result.SettingsChanged || result.CalibrationChanged) RefreshCalibrationLighting();
        if (result.SettingsChanged)
        {
            // An own-machine import brings the fan preferences back (F16):
            // the wireless fans' speed calibration reaches the driver only
            // through ApplyLianSpeed, and the cooling rows (fan names, the
            // exit hand-off) rebuild only when their shape changes, so both
            // went on showing the old values until a rescan.
            ApplyLianSpeed();
            _bake.ForgetSignatures();
            RequestLianRebake();
            Cooling.SettingsReplaced();
        }

        // (The fan hub was told to re-read fan-config.json at the top: it read
        // the file once at startup and writes its own copy back, so the next
        // fan edit replaced the imported file before any restart.)

        // Null means "all of them" to WPF, which is exactly what a wholesale
        // settings replacement needs.
        OnChanged(null);
        UnifiedRgb.Core.Log.Info("import", $"reloaded after import: {string.Join(", ", result.Applied)}");
    }

    /// <summary>What re-reads fan-config.json in the running fan hub after an
    /// import replaced it. A hook rather than a direct call so the import path
    /// does not reach into the sensor hub. Pointed at the hub's config reload
    /// at startup; unset, it does nothing.</summary>
    internal static Action? AfterFanConfigImport { get; set; }

    void SyncCanvas()
    {
        var layout = UnifiedRgb.Core.Effects.CanvasLayout.Current;
        if (layout is not { Enabled: true }) return;
        int before = layout.Items.Count;
        layout.AutoArrange(Devices);
        if (layout.Items.Count != before) layout.Save();
    }

    /// <summary>What a device is showing now, for the desk editor's LED dots.</summary>
    public Rgb[] ComposedFrameFor(IRgbDevice device) => _lighting.ComposedFrame(device);

    /// <summary>The same, reusing buffers the caller owns - for the desk preview,
    /// which asks for every device 30 times a second. Pass back whatever it
    /// returned. UI thread only: the buffers are not synchronised.</summary>
    public Rgb[] ComposedFrameFor(IRgbDevice device, Rgb[]? into, List<EffectEngine.Channel>? channels)
        => _lighting.ComposedFrame(device, into, channels);

    /// <summary>Restart every running channel so a layout change takes effect
    /// without the user having to re-pick anything.
    ///
    /// Not while the lights are deliberately off, and the guard lives HERE
    /// rather than at the callers: the canvas switch had one, the import had
    /// one, and the desk editor's Commit did not, so a layout edit inside a
    /// dark window restarted every effect and left it running all night. In
    /// the dark the effects are pending (LightsOff), and the relight on the
    /// way back starts them against the new layout anyway.</summary>
    public void ReapplyEffects()
    {
        if (LightsSuppressed) return;
        var saved = CaptureEffects();
        _remap.Clear();   // captured from the live devices: the ranges are already current
        RestoreEffects(saved);
    }

    /// <summary>Where the automation should land when no rule is matching, or
    /// null to put back the lighting that was on screen when the rule started.
    /// One place decides it, so the service does not have to know the setting.</summary>
    public string? ReturnProfile =>
        _store.Settings.ReturnToStartupProfile && !string.IsNullOrWhiteSpace(_store.Settings.StartupProfile)
            ? _store.Settings.StartupProfile : null;

    public bool ReturnToStartupProfile
    {
        get => _store.Settings.ReturnToStartupProfile;
        set => SetSetting(_store.Settings.ReturnToStartupProfile, value,
                          v => _store.Settings.ReturnToStartupProfile = v);
    }

    /// <summary>Does a profile by this name still exist? The automation calls
    /// this per tick, so it must not allocate the way ProfileNames does.</summary>
    public bool HasProfile(string name)
    {
        foreach (var p in Profiles)
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Sources a rule can watch on THIS machine: the headline values
    /// always, plus whatever board temps and fans the hub has actually found.</summary>
    public IReadOnlyList<string> SensorSourceChoices
    {
        get
        {
            SensorHub.Touch();   // a closed Settings pane leaves the lists empty otherwise
            var list = new List<string>
            {
                SensorSources.CpuTemp, SensorSources.GpuTemp, SensorSources.Hottest,
                SensorSources.CpuLoad, SensorSources.GpuLoad,
            };
            foreach (var t in SensorHub.BoardTemps)
                if (!string.IsNullOrWhiteSpace(t.Name)) list.Add(SensorSources.BoardPrefix + t.Name);
            foreach (var f in SensorHub.BoardFans)
                if (!string.IsNullOrWhiteSpace(f.Name)) list.Add(SensorSources.FanPrefix + f.Name);
            // Only wireless gear that has answered: offering a battery rule for
            // a device that has no battery would just be a rule that never fires.
            foreach (var b in SensorHub.Batteries)
                if (!string.IsNullOrWhiteSpace(b.Name)) list.Add(SensorSources.BatteryPrefix + b.Name);
            return list;
        }
    }

    public void AddSensorRule(SensorRule r)
    {
        if (string.IsNullOrWhiteSpace(r.Source) || string.IsNullOrWhiteSpace(r.Profile)) return;
        (_store.Settings.SensorRules ??= new()).Add(r);
        SensorRules.Add(r);
        _store.SaveSettings();
    }

    public void RemoveSensorRule(SensorRule r)
    {
        _store.Settings.SensorRules?.Remove(r);
        SensorRules.Remove(r);
        _store.SaveSettings();
    }

    /// <summary>Reorder: the first firing rule wins, so this is the priority
    /// the user is editing.</summary>
    public void MoveSensorRule(SensorRule r, int newIndex)
    {
        var list = _store.Settings.SensorRules;
        if (list == null) return;
        int old = list.IndexOf(r);
        if (old < 0) return;
        newIndex = Math.Clamp(newIndex, 0, list.Count - 1);
        if (old == newIndex) return;
        list.RemoveAt(old);
        list.Insert(newIndex, r);
        SensorRules.Move(old, newIndex);
        _store.SaveSettings();
    }

    /// <summary>The live line from the automation watcher. Deliberately NOT
    /// exposed raw any more: every screen asks for its own topic below.
    ///
    /// The "Why the lighting changed" card used to bind this unfiltered, which
    /// made it the one surface that never got the topic treatment. Because
    /// app-rule sentences sit at the bottom of the decision chain - they are what
    /// shows whenever no schedule and no sensor rule is active - that card spent
    /// almost all of its life displaying "this window is focused, switch to
    /// another program to test your rules": testing advice for another feature,
    /// on a card whose job is the history and the pause. The history window is
    /// where "what took over and why" belongs, with timestamps.</summary>
    string _automationStatus = "";

    /*--- One status line, four screens, and only one of them wants any given
          sentence. The app-rule sentences are the fallback in the decision's
          priority chain, so they are what shows whenever no schedule and no
          sensor rule is active: bound raw, the schedules window spent its life
          explaining foreground apps, and "this window is focused, switch to
          another program to test your rules" appeared while the user was
          editing a temperature threshold. Each sentence now carries its topic
          and each screen asks for its own. ---*/
    AutomationTopic _automationTopic = AutomationTopic.None;

    /// <summary>Set the line and what it is about, together: they are one fact
    /// and updating them separately would let a screen match a stale topic
    /// against a new sentence for one notification.</summary>
    public void SetAutomationStatus(string status, AutomationTopic topic)
    {
        if (_automationStatus == status && _automationTopic == topic) return;
        _automationStatus = status;
        _automationTopic = topic;
        OnChanged(nameof(ScheduleStatus));
        OnChanged(nameof(SensorStatus));
        OnChanged(nameof(AppRuleStatus));
    }

    string StatusFor(AutomationTopic topic)
        => _automationTopic == topic || _automationTopic == AutomationTopic.All ? _automationStatus : "";

    /// <summary>The status line, but only when it is about schedules. Empty
    /// otherwise, which collapses the row rather than showing another
    /// feature's news.</summary>
    public string ScheduleStatus => StatusFor(AutomationTopic.Schedule);
    public string SensorStatus => StatusFor(AutomationTopic.Sensor);
    public string AppRuleStatus => StatusFor(AutomationTopic.App);

    /*--- Night-off must never be invisible: it looked like "no effects are
          working". The automation drives this flag; a banner with a Wake
          button shows whenever the lights are off on schedule. ---*/
    bool _nightLightsOff;
    public bool NightLightsOff
    {
        get => _nightLightsOff;
        set { if (_nightLightsOff == value) return; _nightLightsOff = value; OnChanged(); }
    }

    /// <summary>Set by the automation service; the banner button calls it.</summary>
    public Action? WakeLightsHook { get; set; }
    /// <summary>Set by the automation while the lights are deliberately off
    /// (locked session / night window). Scene sequences hold their steps so a
    /// timed profile can't relight the case at 3 AM.
    ///
    /// Enforced at the write boundary (LightingController.Suppressed): while
    /// it is set, every static push and effect start is recorded and nothing
    /// lit is written. Whoever clears it owns the repaint - the automation's
    /// restore, then RelightLeftovers for anything still dark.</summary>
    public bool LightsSuppressed
    {
        get => _lighting.Suppressed;
        set => _lighting.Suppressed = value;
    }
    public void WakeLights() => WakeLightsHook?.Invoke();

    /*--- PawnIO driver presence (a field machine lacked it: no CPU temp, no
          fans, no RAM RGB — and nothing in the UI said why) ---*/
    public bool PawnIoMissing => !UnifiedRgb.Core.Native.PawnIoInstaller.IsInstalled;
    public string PawnIoStatusText => PawnIoMissing ? "PawnIO: not installed" : "PawnIO: installed ✓";

    string _pawnIoInstallStatus = "";
    public string PawnIoInstallStatus
    {
        get => _pawnIoInstallStatus;
        set { _pawnIoInstallStatus = value; OnChanged(); }
    }

    bool _pawnIoInstalling;
    /// <summary>True while an install is in flight — drives the busy indicator
    /// and gates the button so it can't be re-clicked mid-install.</summary>
    public bool PawnIoInstalling
    {
        get => _pawnIoInstalling;
        set { _pawnIoInstalling = value; OnChanged(); OnChanged(nameof(PawnIoInstallEnabled)); }
    }
    public bool PawnIoInstallEnabled => !_pawnIoInstalling;

    /// <summary>Download + run the official PawnIO installer, then rescan so
    /// the newly unlocked sensors/devices appear without a restart.</summary>
    public async Task InstallPawnIoAsync()
    {
        if (_pawnIoInstalling) return;   // guard against re-clicks while running
        PawnIoInstalling = true;
        try
        {
            await UnifiedRgb.Core.Native.PawnIoInstaller.InstallAsync(
                s => System.Windows.Application.Current.Dispatcher.Invoke(() => PawnIoInstallStatus = s));
            OnChanged(nameof(PawnIoMissing));
            OnChanged(nameof(PawnIoStatusText));
            Cooling.NotifyPawnIoChanged();
            Lcd.NotifyPawnIoChanged();   // the "CPU temp needs PawnIO" banner clears
            if (!PawnIoMissing)
            {
                // CPU temp and the ITE board-fan fallback both need PawnIO, which
                // was absent when the sensor hub first opened - reset it so they
                // appear now instead of only after the next launch.
                UnifiedRgb.Core.Sensors.SensorHub.ResetSources();
                Rescan();
            }
        }
        finally { PawnIoInstalling = false; }
    }

    public bool UseOpenRgb
    {
        get => _store.Settings.UseOpenRgb;
        set
        {
            if (_store.Settings.UseOpenRgb == value) return;
            _store.Settings.UseOpenRgb = value;
            _store.SaveSettings();
            OnChanged();
            if (value) StartOpenRgbBridge();
            else StopOpenRgbBridge();
        }
    }

    /// <summary>The in-flight bridge teardown (completed when none). A bridge-up
    /// that follows a quick off/on toggle waits on it, so EnsureRunning can't
    /// launch a new OpenRGB while Stop is still killing the old one.</summary>
    Task _openRgbStop = Task.CompletedTask;

    /// <summary>The in-flight launch (completed when none, never faults), the
    /// detector-release restart that follows it included. An off-on toggle made
    /// while the first launch is still downloading or restarting waits for it
    /// too, so two launches never install over each other or kill each other's
    /// process.</summary>
    Task _openRgbLaunch = Task.CompletedTask;

    /// <summary>Bumped by every bridge start and stop. A start compares it after
    /// each wait: a different number means the switch moved while it waited,
    /// and whatever it was about to do belongs to a newer request.</summary>
    int _bridgeGeneration;

    /*--- The bridge's process half, as seams: the harness drives the start/stop
          race through these and never launches, kills or probes a real OpenRGB. ---*/
    internal Func<Action<string>, Task<bool>> LaunchOpenRgb = status => OpenRgbManager.EnsureRunningAsync(status);
    internal Action StopOpenRgb = () => { OpenRgbLink.Shutdown(); OpenRgbManager.Stop(); };
    internal Func<bool> OpenRgbServerUp = OpenRgbManager.IsServerUp;
    internal Func<IReadOnlyCollection<string>, Task<bool>> ReleaseNativelyDriven = OpenRgbManager.ReleaseNativelyDrivenAsync;
    Action? _bridgeRescan;
    internal Action BridgeRescan { get => _bridgeRescan ??= Rescan; set => _bridgeRescan = value; }

    /// <summary>Take the bridge down off the UI thread: OpenRgbManager.Stop runs
    /// a process snapshot, Kill and up to a 3 s WaitForExit per instance, which
    /// used to freeze the window from the property setter. Rescan follows on
    /// the dispatcher, mirroring StartOpenRgbBridge.</summary>
    async void StopOpenRgbBridge()
    {
        _bridgeGeneration++;   // a start still in flight must not finish what this undoes
        try
        {
            // Stop the effect workers BEFORE the shared socket goes away:
            // every bridged channel otherwise throws ObjectDisposedException
            // per frame (a rate-limited WARN each) until Rescan's own drain,
            // which waits behind OpenRgbManager.Stop's process teardown. The
            // stopped channels are still captured and restored by Rescan.
            _lighting.StopAndDrain();
            OpenRgbStatus = "stopping...";
            // The task never faults (its own catch), so StartOpenRgbBridge can
            // await it bare.
            var stop = StopOpenRgb;
            _openRgbStop = Task.Run(() =>
            {
                try { stop(); }
                catch (Exception ex) { Log.Error("openrgb", ex); }
            });
            await _openRgbStop;
            OpenRgbStatus = "";
            BridgeRescan();
        }
        catch (Exception ex)
        {
            Log.Error("openrgb", ex);
            OpenRgbStatus = $"OpenRGB stop failed: {ex.Message}";
        }
    }

    /// <summary>The switch moved since start number <paramref name="generation"/>
    /// began, or the bridge is off now. Every switch-off goes through the setter
    /// today, which bumps the number, so the second half is belt and braces for
    /// any future path that clears the setting directly. UI thread.</summary>
    bool BridgeStartOvertaken(int generation) => generation != _bridgeGeneration || !_store.Settings.UseOpenRgb;

    /// <summary>A start that was overtaken while it waited. The stop that
    /// overtook it ran while OpenRGB was still being downloaded or launched, so
    /// it found nothing to kill, and the launch then finished: OpenRGB was left
    /// running headless with the status reading "connected" for a bridge that
    /// was off. If the bridge is still off, take that instance down now. If it
    /// was switched back on, the newer start owns OpenRGB and nothing is touched.</summary>
    async Task AbandonBridgeStart()
    {
        if (_store.Settings.UseOpenRgb) return;
        Log.Info("openrgb", "the bridge was switched off while it was starting; stopping the OpenRGB it launched");
        var before = _openRgbStop;
        var stop = StopOpenRgb;
        var teardown = Task.Run(async () =>
        {
            await before;   // never faults
            try { stop(); }
            catch (Exception ex) { Log.Error("openrgb", ex); }
        });
        _openRgbStop = teardown;
        await teardown;
        // Our SDK server came back up while OpenRGB may have been holding the
        // default port, which put it on the alternate. With that instance gone
        // the default is free again, and that is where SDK clients look.
        if (!_store.Settings.UseOpenRgb && _sdkServer is { Port: not OpenRgbServer.DefaultPort }) RestartSdkServer();
    }

    /// <summary>Bring the bridge up off the UI thread (first run downloads
    /// ~12MB and OpenRGB's own detection takes several seconds), then rescan.
    /// Also turns off OpenRGB detectors for hardware we skipped as natively
    /// driven, so the bundled instance stops touching it at all.</summary>
    async void StartOpenRgbBridge()
    {
        int generation = ++_bridgeGeneration;
        // async void: an escaping exception is a DispatcherUnhandledException
        // dialog, so the whole flow is guarded like the other async voids.
        try
        {
            OpenRgbStatus = "starting...";
            await _openRgbStop;   // an off->on toggle: let the teardown finish first
            await _openRgbLaunch; // ...and a launch an earlier start left running
            // Every wait below is checked the same way: a start that was
            // overtaken stops what it started and says nothing.
            if (BridgeStartOvertaken(generation)) return;
            // Our own SDK server prefers the same port the bridge backend uses.
            // Sitting on 6742 it answered EnsureRunning's "is a server up?" probe
            // and no OpenRGB was ever launched; the Rescan below then stopped
            // our server and the bridge had no backend at all. Move off the port
            // first: SyncSdkServer restarts the server after the Rescan, and with
            // OpenRGB holding 6742 by then it lands on the alternate port.
            if (_sdkServer is { Port: OpenRgbServer.DefaultPort })
            {
                Log.Info("openrgb", $"moving our SDK server off port {OpenRgbServer.DefaultPort} for the bridge backend");
                _sdkServer.Dispose();
                _sdkServer = null;
            }
            var launch = LaunchOpenRgb;
            var launching = Task.Run(() => launch(
                // Progress from an overtaken start would overwrite the status of
                // the stop (or the newer start) that overtook it.
                s => _dispatcher.Invoke(() => { if (!BridgeStartOvertaken(generation)) OpenRgbStatus = s; })));
            _openRgbLaunch = launching.ContinueWith(static _ => { }, TaskScheduler.Default);
            bool ok = await launching;
            if (BridgeStartOvertaken(generation)) { await AbandonBridgeStart(); return; }
            // No backend: bring our SDK server back on its usual port (it was
            // moved aside above, and a Rescan mid-install may have restarted it
            // on the alternate) so a failed bridge does not also cost the user
            // their SDK clients.
            if (!ok) { RestartSdkServer(); return; }

            BridgeRescan();
            // A server that vanished between "up" and now = OpenRGB crashed while
            // scanning this machine's hardware. Say so honestly instead of
            // "0 extra devices", and point at the report that names the culprit.
            if (!OpenRgbServerUp())
            {
                OpenRgbStatus = "OpenRGB crashed while scanning your hardware. Hit Send in Support so we can see which device.";
                return;
            }
            int bridged = Devices.Count(d => d is OpenRgbDevice);
            OpenRgbStatus = BridgeStatusText(bridged);

            // A restart (a whole relaunch loop), so tracked like the launch:
            // an off-on toggle during it used to start a second loop beside it.
            var releasing = ReleaseNativelyDriven(OpenRgbLink.LastSkipped);
            _openRgbLaunch = releasing.ContinueWith(static _ => { }, TaskScheduler.Default);
            bool released = await releasing;
            if (BridgeStartOvertaken(generation)) { await AbandonBridgeStart(); return; }
            if (released)
            {
                BridgeRescan();
                bridged = Devices.Count(d => d is OpenRgbDevice);
                OpenRgbStatus = BridgeStatusText(bridged);
            }
        }
        catch (Exception ex)
        {
            Log.Error("openrgb", ex);
            OpenRgbStatus = $"OpenRGB bridge failed: {ex.Message}";
        }
    }

    static string BridgeStatusText(int bridged)
    {
        string s = $"connected, {bridged} extra device(s)";
        foreach (var note in OpenRgbManager.LastPolicyNotes) s += $"\n{note}";
        return s;
    }

    /*-----------------------------------------------------*\
    | Disable / enable a device. Disabled = its whole       |
    | driver family is skipped at detection, so the app     |
    | never opens or writes the hardware — other RGB        |
    | software can own it. Profiles keep its saved state.   |
    \*-----------------------------------------------------*/
    bool IsFamilyDisabled(string family) =>
        _store.Settings.DisabledDevices?.Any(e => e.Family == family) == true;

    public void DisableSelectedDevice()
    {
        var dev = SelectedDevice;
        if (dev == null || !_manager.FamilyOf.TryGetValue(dev, out var family)) return;

        var list = _store.Settings.DisabledDevices ??= new();
        // The family is the skip unit, so siblings (e.g. both RAM sticks)
        // disable together — record a row for each.
        foreach (var sib in Devices.Where(d =>
                     _manager.FamilyOf.TryGetValue(d, out var f) && f == family))
        {
            if (!list.Any(e => e.Name == sib.Name)) list.Add(new DisabledDeviceEntry { Name = sib.Name, Family = family });
        }
        _store.SaveSettings();
        Log.Info("devices", $"disabled family {family}");

        string name = dev.Name;
        Rescan();     // disposes every instance (handles released), redetects without this family
        SelectedLeftItem = AllLeftItems.FirstOrDefault(i => i.IsDisabled && i.Name == name) ?? DeviceItems.FirstOrDefault();
    }

    public void EnableSelectedDevice()
    {
        var item = SelectedLeftItem;
        if (item?.IsDisabled != true) return;
        var list = _store.Settings.DisabledDevices;
        var entry = list?.FirstOrDefault(e => e.Name == item.Name);
        if (entry == null) return;
        list!.RemoveAll(e => e.Family == entry.Family);      // siblings re-enable together
        _store.SaveSettings();
        Log.Info("devices", $"enabled family {entry.Family}");

        Rescan();
        SelectedLeftItem = AllLeftItems.FirstOrDefault(i => i.Name == item.Name) ?? DeviceItems.FirstOrDefault();
    }

    public IReadOnlyList<Rgb> Swatches { get; } = new[]
    {
        Rgb.Red, new Rgb(255,128,0), Rgb.FromHex("FFFF00"), Rgb.Green,
        Rgb.FromHex("00FFFF"), Rgb.Blue, Rgb.FromHex("8000FF"), Rgb.FromHex("FF00FF"),
        Rgb.White, Rgb.FromHex("FF6699"), Rgb.Black,
    };
}
