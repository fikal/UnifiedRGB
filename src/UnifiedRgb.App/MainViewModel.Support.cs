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
using UnifiedRgb.Core.Devices;
using UnifiedRgb.Core.Effects;
using UnifiedRgb.Core.Net;

namespace UnifiedRgb.App;

// Auto-update + the support bundle — split out of the 3,500-line MainViewModel (mechanical
// partial-class move, no behavior change).
public sealed partial class MainViewModel
{
    /*-----------------------------------------------------*\
    | Auto-update: check the feed at startup; the title bar |
    | shows an install badge when a newer build exists.     |
    \*-----------------------------------------------------*/
    bool _updateAvailable;
    public bool UpdateAvailable { get => _updateAvailable; set { _updateAvailable = value; OnChanged(); } }

    string _updateText = "";
    public string UpdateText { get => _updateText; set { _updateText = value; OnChanged(); } }

    /// <summary>How far the update download is, 0..1, or null for no bar: the
    /// title-bar badge fills with it.</summary>
    double? _updateProgress;
    public double? UpdateProgress
    {
        get => _updateProgress;
        set { _updateProgress = value; OnChanged(); OnChanged(nameof(UpdateProgressScale)); }
    }
    /// <summary>The fill's width as a scale, 0 when there is no bar.</summary>
    public double UpdateProgressScale => _updateProgress ?? 0;

    /// <summary>An install is running: the badge shows it and ignores clicks.</summary>
    bool _updateBusy;
    public bool UpdateBusy { get => _updateBusy; set { _updateBusy = value; OnChanged(); } }

    Services.UpdateService? _updateService;
    Services.UpdateService Updates => _updateService ??= new Services.UpdateService(
        t => UpdateText = t, a => UpdateAvailable = a,
        p => UpdateProgress = p, b => UpdateBusy = b);

    async void CheckForUpdate()
    {
        try { await Updates.CheckAsync(_store.Settings.GithubUpdateCheck); }
        catch (Exception ex) { Log.Error("update", ex); }
    }

    /// <summary>Settings toggle for the startup GitHub release check.</summary>
    public bool GithubUpdateCheck
    {
        get => _store.Settings.GithubUpdateCheck;
        set => SetSetting(_store.Settings.GithubUpdateCheck, value, v => _store.Settings.GithubUpdateCheck = v);
    }

    /// <summary>Where releases live, built from the repo constant the update
    /// check itself uses. Typed into the XAML it would be a second copy of the
    /// repo name, free to drift the day the repo moves, and wrong in the one
    /// place somebody goes when the automatic check is off.
    ///
    /// An INSTANCE property although nothing about it varies per instance: a
    /// plain {Binding} resolves its path against the DataContext object, so a
    /// static would simply never be found - and a binding that finds nothing
    /// fails silently, which here would be a link with no address on it.</summary>
    public string ReleasesUrl => $"https://github.com/{UnifiedRgb.Core.UpdateClient.GitHubRepo}/releases";

    /// <summary>The same without the scheme, which is how a link should read.</summary>
    public string ReleasesLabel => $"github.com/{UnifiedRgb.Core.UpdateClient.GitHubRepo}/releases";

    public async void InstallUpdate()
    {
        try { await Updates.InstallAsync(); }
        catch (Exception ex) { Log.Error("update", ex); UpdateText = $"update failed: {ex.Message}"; }
    }

    Services.SupportService? _supportService;
    Services.SupportService Support => _supportService ??= new Services.SupportService();

    /// <summary>One-shot support send: full hardware survey + session log +
    /// note, bundled into one report (see SupportService).</summary>
    /// <summary>What the app is doing, for the diagnostic bundle. The report
    /// beside it is a hardware survey: it says a keyboard exists, never what
    /// color the keyboard was told to be. Every "my lighting is wrong" thread
    /// needs this half, and it did not exist.
    ///
    /// Runs on the UI thread, so it reads collections directly.</summary>
    public string DescribeState()
    {
        var sb = new System.Text.StringBuilder();
        void Say(string line = "") => sb.AppendLine(line);

        Say($"profile: {SelectedProfile?.Name ?? "(none selected)"}"
            + (_dirty ? "  (unsaved changes)" : ""));
        Say($"startup profile: {_store.Settings.StartupProfile ?? "(none)"}");
        Say($"master brightness: {MasterBrightness:P0}");
        Say($"lights suppressed: {LightsSuppressed}");
        Say($"desk canvas: {(Canvas.Enabled ? $"on, {Canvas.Items.Count} device(s) placed" : "off")}");
        Say();

        Say("devices and what they are showing:");
        foreach (var d in Devices)
        {
            var channels = _engine.ChannelsFor(d);
            string what = channels.Count == 0
                ? "static"
                : string.Join(", ", channels.Select(c =>
                    $"{c.Effect.Name} on [{c.Offset}..{c.Offset + c.Count})"
                    + $" speed {c.Speed:0.##}{(c.Canvas ? " desk-mapped" : "")}"));
            var frame = _lighting.ComposedFrame(d);
            string first = frame.Length > 0 ? frame[0].ToHex() : "------";
            // "#000000" on a device nothing has written to is OUR zeroed default,
            // not the colour on the user's desk - say which, or a report reads as
            // "the app blacked my headset" when the app never touched it.
            string note = _lighting.HasBeenWritten(d) ? "" : "   (nothing written to it yet; this is our default, not what it is showing)";
            Say($"  {d.Name} ({d.Vendor}, {d.Type}, {d.LedCount} LEDs): {what}; led0 #{first}{note}");
        }
        Say();

        // How each device is ANSWERING, which the list above does not say: a
        // device can be enumerated, be assigned an effect, and be refusing every
        // frame we send it. That is the exact shape of most "my lighting is
        // wrong" reports and the bundle carried nothing about it.
        Say("how devices are answering:");
        var health = UnifiedRgb.Core.DeviceHealth.Shared;
        foreach (var d in Devices)
        {
            int refusals = health.RefusalsOf(d);
            Say($"  {d.Name}: {UnifiedRgb.Core.DeviceHealth.Describe(health.StateOf(d))}"
                + (health.DetailOf(d) is string why ? $" ({why})" : "")
                + (refusals > 0 ? $"; {refusals} refused frame(s) in a row" : ""));
        }
        // And anything health knows about that is not in the list any more. A
        // device that went away mid-session leaves its last state behind, and
        // that state is usually the answer.
        var known = new HashSet<IRgbDevice>(Devices);
        foreach (var r in health.Snapshot())
        {
            if (known.Contains(r.Device)) continue;
            Say($"  {r.Device.Name} (no longer listed): {UnifiedRgb.Core.DeviceHealth.Describe(r.State)}"
                + (r.Detail is string d2 ? $" ({d2})" : ""));
        }
        Say();

        // The motherboard's ARGB header setup. Without it a board's LED total
        // was the only clue to what the user had ticked in Headers..., and a
        // setup carried over from an old board looked like a working one.
        // Both halves: what the file asks for, and the zones the board actually
        // built from it - the driver drops a header the board does not have, a
        // count out of range and a duplicate, so the two can differ.
        foreach (var board in Devices.OfType<GigabyteIt5711>())
        {
            var headers = HardwareConfig.Load().GigabyteArgbHeaders;
            Say("motherboard ARGB headers in use (hardware.json)"
                + (HardwareConfig.RunningOnDefaults ? " - BUILT-IN DEFAULTS this session: no file, or it could not be read" : "")
                + (HardwareConfig.InUseNotSaved ? " - NOT SAVED (saves blocked, or the last save failed): the file on disk may differ" : "")
                + (headers.Count == 0 ? ": none ticked" : ":"));
            foreach (var h in headers.OrderBy(h => h.Header))
                Say($"  header {h.Header}: {h.Leds} LED(s), {h.ColorOrder}{(h.Strip ? ", strip" : "")}, named '{h.Name}'");
            Say($"  zones {board.Name} is driving:");
            foreach (var z in board.Zones)
                Say($"    {z.Name}: {z.Count} LED(s), {(z.IsFan ? "per-LED" : "one colour")}");
            Say();
        }

        // The devices we could see and could NOT use. This is the half of the
        // picture a bundle never carried: "not detected" was indistinguishable
        // from "held by Synapse" and from "needs administrator", and answering
        // that question has taken days of back and forth more than once.
        var blocked = UnifiedRgb.Core.DetectionNotes.Current;
        Say($"seen but not usable: {(blocked.Count == 0 ? "nothing" : blocked.Count + " item(s)")}");
        foreach (var b in blocked)
        {
            Say($"  {b.What} [{b.Family}]: {b.ReasonText}");
            Say($"      {b.Detail}");
            if (b.Remedy != null) Say($"      fix: {b.Remedy}");
        }
        Say();

        Say("automation:");
        Say($"  by app: {(_store.Settings.AppSwitchEnabled ? "on" : "off")}, "
            + $"{_store.Settings.AutomationRules?.Count ?? 0} rule(s)");
        Say($"  by sensor: {(_store.Settings.SensorRulesEnabled ? "on" : "off")}, "
            + $"{_store.Settings.SensorRules?.Count ?? 0} rule(s)");
        Say($"  schedules: {_store.Settings.Schedules?.Count ?? 0}");
        Say($"  return to startup profile: {_store.Settings.ReturnToStartupProfile}");
        Say($"  lights off when locked: {_store.Settings.LockLightsOff}");
        Say();

        Say("integrations:");
        Say($"  OpenRGB bridge: {(_store.Settings.UseOpenRgb ? "on" : "off")} - {OpenRgbStatus}");
        Say($"  SDK server: {SdkServerStatus}");
        Say($"  CS2 game state: {Cs2Status}");
        Say($"  Chroma sync: {(ChromaSyncEnabled ? "on" : "off")} - {ChromaSyncStatus}");
        Say($"  disabled device families: "
            + ((_store.Settings.DisabledDevices?.Count ?? 0) == 0
               ? "none"
               : string.Join(", ", _store.Settings.DisabledDevices!.Select(e => e.Name))));

        return sb.ToString();
    }

    public async void SendToSupport()
    {
        UploadStatus = "collecting hardware report (~15s)...";
        try
        {
            var (ok, msg) = await Support.SendBundleAsync(SupportNote, s => UploadStatus = s, DescribeState);
            UploadStatus = msg;
            if (ok) SupportNote = "";
        }
        catch (Exception ex)
        {
            Log.Error("support", ex);
            UploadStatus = $"could not save the report: {ex.Message}";
        }
    }

    /// <summary>Speed lives in the main column for preset effects; the custom
    /// pattern hosts its own speed control in the pattern column.</summary>
    public bool ShowSpeedInMain => IsEffectRunning && !IsCustomPattern
        && (ChoiceOf(CurrentFx()).Effect?.HasSpeed ?? true);
    // Direction rides alongside speed: any animated preset can run in reverse
    // (Custom Pattern keeps its own PatternReverse toggle).
    public bool ShowDirection => ShowSpeedInMain;

    // Palette effects (Taichi) pick their colors from the target's palette, so
    // the palette editor shows in the main effect panel instead of the wheel
    // driving a single base color.
    public bool ShowEffectPalette => IsEffectRunning && ChoiceOf(CurrentFx()).Effect is IPaletteEffect;

    /// <summary>Audio effects react to the music's own tempo, so the slider
    /// controls sensitivity there, not speed — label it honestly.</summary>
    public string SpeedLabel => ChoiceOf(CurrentFx()).Effect switch
    {
        AudioBars or AudioPulse => "Punch",
        TempGlow => "Pulse",
        _ => "Speed",
    };

    /// <summary>The slider's tooltip follows the label: the sound sentence was
    /// showing for Rainbow Wave and Breathing too.</summary>
    public string SpeedHint => ChoiceOf(CurrentFx()).Effect switch
    {
        AudioBars or AudioPulse => "How hard the lights react to sound. Low = only the peaks, high = always moving.",
        TempGlow => "How quickly the glow pulses.",
        _ => "How fast the effect moves. Reverse flips its direction.",
    };

    /// <summary>Preview only where it's meaningful: the keyboard replica and
    /// fan-zone discs. Generic dot scatter (mobo/mouse) adds nothing.</summary>
    public bool ShowPreview => !_isLcdSelected &&
        (SelectedTarget?.Zone?.IsFan == true || SelectedDevice?.Type == DeviceType.Keyboard);

    /// <summary>Color controls matter for static mode, base-color-tinted effects,
    /// and the custom pattern (palette picking) — not for rainbow generators.</summary>
    public bool ShowColorControls =>
        IsStaticMode
        // Palette effects (Taichi, Gradient, Confetti…) get their colors from the
        // palette strip + pop-up picker instead - the big inline wheel would just
        // duplicate it and bury the palette at the bottom of a busy column.
        || (ChoiceOf(CurrentFx()).Effect is { UsesBaseColor: true } and not IPaletteEffect)
        || IsCustomPattern
        || (IsKeyRipple && RippleOf(CurrentFx()).Color != PatternColor.Rainbow);   // Solid tints, Gradient feeds the palette
    public bool IsEffectRunning => ChoiceOf(CurrentFx()).Effect != null;
    public bool IsCustomPattern => ChoiceOf(CurrentFx()).Effect is PatternEffect;

    // Speed/direction write every range of the selection (one per fan under
    // "All fans + part"); fan 0 alone used to change and the stack desynced.
    public double EffectSpeed
    {
        get => CurrentFx().Speed;
        set
        {
            foreach (var fx in CurrentFxSet())
            {
                fx.Speed = value;
                if (fx.Channel != null) fx.Channel.Speed = SignedSpeed(fx);
            }
            RequestLianRebake();
            MarkDirty();
            OnChanged();
        }
    }

    /// <summary>Reverse the direction of the current effect (all effects).</summary>
    public bool EffectReverse
    {
        get => CurrentFx().Reverse;
        set
        {
            foreach (var fx in CurrentFxSet())
            {
                fx.Reverse = value;
                if (fx.Channel != null) fx.Channel.Speed = SignedSpeed(fx);
            }
            RequestLianRebake();
            MarkDirty();
            OnChanged();
        }
    }
}
