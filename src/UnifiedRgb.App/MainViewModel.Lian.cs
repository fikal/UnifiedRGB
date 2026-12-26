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

// Lian Li: animation baking, ARGB header config, fan editor — split out of the 3,500-line MainViewModel (mechanical
// partial-class move, no behavior change).
public sealed partial class MainViewModel
{
    /// <summary>Re-bake the wireless fans' hardware animation (debounced; see
    /// LianBakeService).</summary>
    public void RequestLianRebake() => _bake.Request();

    // Only worth showing the "Apply to" list when the device has real sub-zones.
    public bool HasMultipleTargets => Targets.Count > 1;

    /*-----------------------------------------------------*\
    | ARGB header configuration (Gigabyte board)            |
    \*-----------------------------------------------------*/
    public bool IsGigabyteSelected => SelectedDevice is GigabyteIt5711;

    /// <summary>Light a header white so the user can see which fans answer
    /// (works regardless of the header's configured state or color order).
    ///
    /// The board's running effects are paused first, kept WANTED the way the
    /// dark keeps them (TargetFx.HeldBase), and EndHeaderTest starts them again.
    /// They have to be: SetHeaderLeds leaves the board marked for re-init, so
    /// the next effect frame on ANY header re-sent the saved counts and effect
    /// mask and took the white back off within a frame. With an effect on the
    /// board, Test lit nothing anyone could see and read as a label. Paused on
    /// every press, not once: a relight while the dialog is open restarts them.
    ///
    /// The LED count is capped where the dialog caps it. This used to cut it to
    /// 64 on its own: a 100-LED strip tested short, the user "fixed" the count
    /// to match, and the saved header came out short for real.
    ///
    /// Only ONE header is ever lit by a test. Testing B after A first puts the
    /// whole board back (the same write EndHeaderTest makes), then lights B:
    /// SetHeaderLeds touches only its own header, and with the effects paused
    /// nothing else repainted A, so A stayed white while the dialog marked B
    /// as the one under test - and the user ticked the wrong header. The same
    /// when the count shrinks on one header: the LEDs past the new count are
    /// blanked first (see UndoLastTest). One key for every test on the board,
    /// so a fast run of presses lands only the last one.</summary>
    public void TestHeader(int header, int leds)
    {
        var dev = Devices.OfType<GigabyteIt5711>().FirstOrDefault();
        if (dev == null) return;
        PauseEffectsForHeaderTest(dev);
        var white = Enumerable.Repeat(Rgb.White, Math.Clamp(leds, 1, HeaderConfigDialog.MaxHeaderLeds)).ToArray();
        _applier.Post(LaneOf(dev), HeaderTestKey(dev), () =>
        {
            lock (EffectEngine.WriteGateFor(dev))   // ordered against a running effect's frames
            {
                if (_litHeader is { } lit && (lit.Header != header || lit.Leds > white.Length))
                    UndoLastTest(dev, lit);
                _lighting.NoteOtherWrite(dev);
                dev.SetHeaderLeds(header, white);
                _litHeader = new HeaderTestMark(header, white.Length);
            }
        });
    }

    static object HeaderTestKey(GigabyteIt5711 dev) => ("hdrtest", dev);

    /// <summary>What the last test lit, read and written on the board's applier
    /// lane under its write gate. Header and count only, not the instance: a
    /// Save & Rescan replaces the instance but not the board, and its LEDs are
    /// still white.</summary>
    sealed record HeaderTestMark(int Header, int Leds);
    volatile HeaderTestMark? _litHeader;

    /// <summary>Take the last test off the hardware: black on every LED it lit,
    /// then the whole board as it should look now (WriteWhatItShows: the black
    /// in the dark, a client's picture, else the user's lighting). The black
    /// comes first because the put-back only re-sends the header's CONFIGURED
    /// count: a 100-LED test on an 8-LED header left LEDs 9-100 to whatever the
    /// firmware does with LEDs past its count, which no one has checked on a
    /// board. Caller holds the write gate, on the lane.</summary>
    void UndoLastTest(GigabyteIt5711 dev, HeaderTestMark lit)
    {
        dev.SetHeaderLeds(lit.Header, new Rgb[lit.Leds]);
        _lighting.WriteWhatItShows(dev, "header test undone");
    }

    /// <summary>Black on every LED the last test lit, and forget the test. On
    /// the board's lane under its write gate, on the tests' own key: it
    /// replaces a test still queued (that test would light white after this),
    /// and it reads the mark when it runs. Nothing is written if no test lit
    /// anything. The dialog closing calls it, and so does LightsOff: the black
    /// frame covers only the header's configured count, so with the dialog
    /// open a locked PC kept LEDs a test lit past that count (or on an
    /// unticked header, the Test button's main use) white through the dark.</summary>
    void BlankHeaderTest(GigabyteIt5711 dev) =>
        _applier.Post(LaneOf(dev), HeaderTestKey(dev), () =>
        {
            lock (EffectEngine.WriteGateFor(dev))
            {
                if (_litHeader is { } lit) dev.SetHeaderLeds(lit.Header, new Rgb[lit.Leds]);
                _litHeader = null;
            }
        });

    /// <summary>Undo a header test: write the whole board again (SetHeaderLeds
    /// leaves the header marked for re-init, so this write also restores its
    /// counts/effect mask). Any running effect channel repaints its range on
    /// the next engine frame. HeaderConfigDialog calls this from the window's
    /// Closed event, so a tested header never stays white.
    ///
    /// What is written is decided on the lane when it runs (PutBack): the
    /// black in the dark, a client's picture under a claim, else the stored
    /// frame. A plain PushFrame here relit a dark desk, and under a client it
    /// was refused outright, which left the tested header white.</summary>
    public void EndHeaderTest()
    {
        var dev = Devices.OfType<GigabyteIt5711>().FirstOrDefault();
        if (dev == null) { _litHeader = null; return; }
        BlankHeaderTest(dev);   // then the put-back, posted to the end of the same lane: it lands after
        _lighting.PutBack(dev, "header test undone");
        // The effects the test paused. In the dark, or under an SDK client,
        // they stay pending: the relight or the client's release starts them,
        // exactly as for any other pending effect. After Save & Rescan there is
        // nothing pending: the rescan carried them to the new instance.
        if (!LightsSuppressed && !_lighting.IsClientOwned(dev) && RestartPendingEffects(dev))
            NotifyModeChanged();
    }

    /// <summary>Stop every effect running on the board and leave it pending
    /// on its target, as LightsOff does (HeldBase = the colour it ran with).
    /// Only RUNNING channels on this board are touched, read straight off the
    /// reference: LiveChannel would null every stopped channel in the app on
    /// the way, and CaptureEffects still records a stopped one (an effect the
    /// engine's failure breaker stopped comes back through a rescan that way).
    /// A stopped channel on the board is left as it is too: an overlapping
    /// effect may have replaced it, and marking it would bring it back.</summary>
    void PauseEffectsForHeaderTest(GigabyteIt5711 dev)
    {
        foreach (var fx in _targetFx.Values)
            if (fx.Channel is { IsRunning: true } ch && ReferenceEquals(ch.Device, dev) && ChoiceOf(fx).Effect != null)
            {
                fx.HeldBase = ch.BaseColor;
                fx.Channel = null;
            }
        // Every channel on the board, marked or not: one left running would
        // undo the test on its next frame all the same. (Every effect start
        // records its channel on a target, so in practice the two agree.)
        if (_engine.ChannelsFor(dev).Count == 0) return;
        _engine.StopRange(dev, 0, dev.LedCount);   // joins the workers: no frame lands after this
        _lighting.NoteOtherWrite(dev);
        UnifiedRgb.Core.Log.Info("lighting", $"{dev.Name}: effects paused for a header test");
    }

    /// <summary>Persist the new header layout and rebuild devices from it.</summary>
    public void ApplyHeaderConfig(HardwareConfig cfg)
    {
        cfg.Save();
        Rescan();
    }

    /*-----------------------------------------------------*\
    | Razer layout (HyperFlux V2 pad LED count, chase test) |
    \*-----------------------------------------------------*/
    void RebuildTargets()
    {
        Targets.Clear();
        if (_selected == null) { SelectedTarget = null; OnChanged(nameof(HasMultipleTargets)); OnChanged(nameof(ShowZonePicker)); return; }
        Targets.Add(new TargetItem { Name = "Entire device", Zone = null });
        if (_selected.Zones.Count > 1)
        {
            foreach (var z in _selected.Zones)
                Targets.Add(new TargetItem { Name = z.Name, Zone = z });
        }
        SelectedTarget = Targets[0];
        OnChanged(nameof(HasMultipleTargets)); OnChanged(nameof(ShowZonePicker));
    }

    void ApplyToTarget()
    {
        if (_selectionChanging) return;
        var dev = SelectedDevice;
        if (dev == null) return;
        var frame = FrameFor(dev);
        var zone = SelectedTarget?.Zone;

        // "All fans + a part" writes that part on every fan (non-contiguous, so
        // the single selected zone can't describe it). Otherwise: the selected
        // zone, or the whole device.
        var ranges = LianFanOut ? LianApplyRanges()
            : new List<(int off, int cnt)> { (zone?.Offset ?? 0, zone?.Count ?? dev.LedCount) };
        foreach (var (off, cnt) in ranges)
            for (int i = 0; i < cnt && off + i < frame.Length; i++) frame[off + i] = Current;

        // A device an SDK client holds keeps the pick as its PENDING intent:
        // the stored frame, which RestoreDevice pushes the moment the client
        // lets go. It gets no write now. The client paints the whole device
        // from its own picture on every write, so ours would interrupt it for
        // one frame and start a colour fight - the protection every profile
        // apply and effect start already had, and the picker did not. Both
        // halves of "held", as everywhere else in this file: IsClaimed turns
        // true only on the client's first painted frame, and the write
        // boundary (LightingController.PushFrame) refuses on that half too.
        if (_lighting.IsClientOwned(dev))
        {
            _engine.InvalidateBase(dev);
            UnifiedRgb.Core.Log.Occasional($"held:{dev.Name}", "lighting",
                $"{dev.Name}: an SDK client holds this device - the colour you picked comes back when it lets go");
            MarkDirty();
            return;
        }

        // Lian Li with baked effects running: a direct static write would
        // interrupt the hardware animation. Fold the new static base into the
        // bake instead.
        if (dev is LianLiWireless)
        {
            var chans = _engine.ChannelsFor(dev);
            if (chans.Count > 0 && chans.All(c => c.Effect.Bakeable))
            { RequestLianRebake(); MarkDirty(); return; }
        }

        // Write only the targeted zone(s) when the device supports it, so setting
        // one zone never disturbs an effect running on another zone. Whole-device
        // (zone == null, no fan-out) writes the full frame.
        if (dev is IZoneWritable zw && (LianFanOut || zone != null))
            foreach (var (off, cnt) in ranges) _lighting.PushZone(zw, dev, off, cnt);
        else
            _lighting.PushFrame(dev);
        RequestLianRebake();
        MarkDirty();
    }

    /*-----------------------------------------------------*\
    | Lian Li fan editor: pick a fan, click a part on the    |
    | model, edit it. Parts map onto the device's zones, so  |
    | the whole existing pipeline (wheel, effects, profiles) |
    | drives whatever part is selected.                      |
    | Parts: 0 whole fan, 1 center/inner, 2 outer ring,      |
    |        3 side glow (see LianLiFanView).                |
    \*-----------------------------------------------------*/
    public bool IsLianLiSelected => SelectedDevice is ILianFanDevice;
    ILianFanDevice? LianDev => SelectedDevice as ILianFanDevice;
    public bool ShowGenericPreview => ShowPreview && !IsLianLiSelected;
    // The editor IS the interface for this device - always visible with it,
    // regardless of which zone is selected (ShowPreview gates on zone kind).
    public bool ShowLianEditor => IsLianLiSelected && !_isLcdSelected;

    // Selection state + geometry math live in LianFanSelection (pure, no UI).
    readonly LianFanSelection _lianSel = new();

    public IReadOnlyList<LianPartButton> LianParts => LianFanSelection.Parts(LianDev);
    public (int Center, int Outer, int Side, bool SideInOuter) LianFanPartCounts => LianFanSelection.PartCounts(LianDev);

    // The fan pills + clickable model replace the Zone dropdown here.
    public bool ShowZonePicker => HasMultipleTargets && !IsLianLiSelected;

    public List<string> LianFanNames { get; private set; } = new();

    public int LianFan
    {
        get => _lianSel.Fan;
        set
        {
            if (value < 0) return;   // ListBox clears to -1 while All-fans scope is active
            _lianSel.Fan = value;    // pick a single fan; keep the current part
            _lianSel.PendingChoice = null;   // fan switches never spread modes
            if (SelectedDevice is ILianFanDevice dev) UpdateLianTarget(dev);
            OnChanged(nameof(LianFan)); OnChanged(nameof(LianSelectionLabel));
        }
    }

    /// <summary>Model click: in Custom Pattern mode a click on a segment of
    /// the CURRENT target paints that LED (like the keyboard preview) instead
    /// of re-targeting - re-targeting mid-pattern yanked the pills back to
    /// the new part's mode (Static) and read as losing the pattern.</summary>
    /// <summary>Model click = select that piece, ALWAYS. If the user picked a
    /// mode just before (mode-first flow), it carries onto the clicked part.</summary>
    public void LianClicked(int part, int led) => SelectLianPart(part, carryPending: true);

    /// <summary>User-defined fan groups (from the Arrange fans dialog): each
    /// is its own effect canvas spanning just its fans.</summary>
    public List<string> LianGroupNames => (SelectedDevice as LianLiWireless)?.Zones
        .Where(z => z.Name.StartsWith("Group ", StringComparison.Ordinal)).Select(z => z.Name).ToList() ?? new();
    public bool HasLianGroups => LianGroupNames.Count > 0;

    /// <summary>Arrange only matters with 2+ fans to order.</summary>
    // Arrange (re-order + group) is a wireless feature; the wired chain is fixed.
    public bool ShowArrangeFans => SelectedDevice is LianLiWireless && LianFanNames.Count > 1;

    /*--- Chroma sync: opt-in install of the interop shim (Wallpaper Engine /
          Chroma games -> UnifiedRGB). Gear-safe; backs up a real Razer SDK ---*/
    public bool ChromaShimAvailable => UnifiedRgb.Core.Net.ChromaShimInstaller.ShimAvailable;
    string _chromaStatus = "";
    public string ChromaSyncStatus { get => _chromaStatus; set { _chromaStatus = value; OnChanged(); } }
    public bool ChromaSyncEnabled
    {
        get => UnifiedRgb.Core.Net.ChromaShimInstaller.Installed;
        set
        {
            var err = value ? UnifiedRgb.Core.Net.ChromaShimInstaller.Install()
                            : UnifiedRgb.Core.Net.ChromaShimInstaller.Uninstall();
            ChromaSyncStatus = err ?? (value
                ? "Enabled. Restart Wallpaper Engine to connect."
                : "Disabled.");
            OnChanged();
        }
    }

    public void SelectLianGroup(string name)
    {
        if (SelectedDevice is not LianLiWireless) return;
        var t = Targets.FirstOrDefault(x => x.Zone != null && x.Zone.Name == name);
        if (t != null)
        {
            bool was = _selectionChanging;
            _selectionChanging = true;            // sync-only: never repaint on select
            try { SelectedTarget = t; }
            finally { _selectionChanging = was; }
        }
        CarryPendingChoice();
    }

    /// <summary>Mode brush (mode-first flow): if the user picked an EFFECT just
    /// before, carry it onto the part they just selected so a mode can be
    /// painted across parts. Never carries a color, and never brushes Static -
    /// selecting a part must not repaint it.</summary>
    void CarryPendingChoice()
    {
        var pending = _lianSel.PendingChoice;
        if (pending?.Effect != null && !ReferenceEquals(ChoiceOf(CurrentFx()), pending))
        {
            CurrentFx().Choice = pending;
            NotifyModeChanged();
            ApplyFx();
        }
    }

    public void SelectLianPart(int part, bool carryPending = false)
    {
        if (SelectedDevice is not ILianFanDevice dev) return;
        // "All fans" (-1) sets only the FAN scope and keeps the current part;
        // a part (0..N) sets only the part and keeps the fan scope.
        if (part == -1) _lianSel.Fan = -1;
        else if (part >= 0) _lianSel.Part = part;
        UpdateLianTarget(dev);
        OnChanged(nameof(LianFan)); OnChanged(nameof(LianSelectionLabel));
        if (carryPending) CarryPendingChoice();
    }

    /// <summary>Point SelectedTarget at the representative zone for the current
    /// fan-scope × part (fan 0 stands in when the scope is "all"), so the wheel
    /// and mode selector show that selection's state. Sync-only: guarded so it
    /// never writes hardware (the wheel round-trip would otherwise repaint).</summary>
    void UpdateLianTarget(ILianFanDevice dev)
    {
        var rep = _lianSel.RepresentativeRange(dev);
        var t = rep is var (off, cnt) && rep != null
            ? Targets.FirstOrDefault(x => x.Zone != null && x.Zone.Offset == off && x.Zone.Count == cnt)
            : Targets.FirstOrDefault(x => x.Zone == null);          // all fans + whole = whole device
        if (t != null)
        {
            bool was = _selectionChanging;
            _selectionChanging = true;
            try { SelectedTarget = t; }
            finally { _selectionChanging = was; }
        }
    }

    List<(int off, int cnt)> LianApplyRanges()
        => LianDev is { } dev ? _lianSel.ApplyRanges(dev) : new();

    bool LianFanOut => IsLianLiSelected && _lianSel.FanOut;

    public string LianSelectionLabel => _lianSel.Label(LianDev);

    /// <summary>Live per-fan LED slice + which part is selected (kept in sync
    /// with the target both ways). Works for wireless (44 LEDs, 3 parts) and the
    /// wired hub (20 LEDs, 2 parts) via ILianFanDevice.</summary>
    public (Rgb[] Colors, int SelectedPart) LianLiView()
    {
        if (SelectedDevice is not ILianFanDevice lf || SelectedDevice is not IRgbDevice dev)
            return (Array.Empty<Rgb>(), -1);
        int per = lf.LianLedsPerFan;

        // Zone picked from the dropdown for a different fan: follow it - but NOT
        // while the All-fans scope is active (Fan < 0), or the representative
        // fan-0 zone would silently collapse the scope back to a single fan.
        var z = SelectedTarget?.Zone;
        if (z != null && _lianSel.Fan >= 0)
        {
            int f = z.Offset / per;
            if (f != _lianSel.Fan && f < LianFanNames.Count)
            { _lianSel.Fan = f; OnChanged(nameof(LianFan)); }
        }

        // All fans: draw fan 0 as the representative (the selected part still
        // highlights, and it applies to every fan).
        int viewFan = _lianSel.Fan < 0 ? 0 : _lianSel.Fan;
        var frame = ComposedFrame(dev);
        var slice = new Rgb[per];
        int b = viewFan * per;
        for (int i = 0; i < per && b + i < frame.Length; i++) slice[i] = frame[b + i];

        // Highlight the selected part on the drawn fan. Derived from the part
        // selection so it's correct even in all-fans mode (where the zone points at fan 0).
        int sel = _lianSel.Part >= 0 && _lianSel.Part <= lf.LianFanParts.Count ? _lianSel.Part : -1;
        return (slice, sel);
    }

    /// <summary>The preview's geometry cache. Its own object because those
    /// seven fields were only ever read and written together, and because the
    /// contract it keeps - same instances until the selection changes - is
    /// worth being able to test on its own. See TargetPreview.</summary>
    readonly TargetPreview _preview = new();

    /// <summary>Live view of the selected target for the preview: per-LED colors
    /// (with any running effect composited over its range), positions normalized
    /// to the target's bounds, plus the render style and layout aspect.</summary>
    public (Rgb[] Colors, LedPos[] Pos, PreviewStyle Style, double Aspect, LedRect[]? Rects) CurrentTargetView()
    {
        var dev = SelectedDevice;
        if (dev == null || _isLcdSelected) return TargetPreview.Empty;
        return _preview.Of(dev, SelectedTarget?.Zone, ComposedFrame(dev));
    }

    /// <summary>Click-to-paint one LED of the selected target with the current color.</summary>
    public void PaintLed(int i) => SetLed(i, Current);

    /// <summary>Right-click clears one LED (off/black).</summary>
    public void ClearLed(int i) => SetLed(i, Rgb.Black);

    void SetLed(int i, Rgb color)
    {
        var dev = SelectedDevice;
        if (dev == null) return;
        var zone = SelectedTarget?.Zone;
        int off = zone?.Offset ?? 0;
        int count = zone?.Count ?? dev.LedCount;
        if (i < 0 || i >= count) return;

        // An effect is animating this LED: a static write would only blink
        // (overwritten next frame), so send nothing.
        int abs = off + i;
        if (_engine.ChannelsFor(dev).Any(ch => abs >= ch.Offset && abs < ch.Offset + ch.Count)) return;

        var frame = FrameFor(dev);
        if (off + i < frame.Length) frame[off + i] = color;
        if (dev is IZoneWritable zw && zone != null) _lighting.PushZone(zw, dev, off, count);
        else _lighting.PushFrame(dev);
        MarkDirty();
    }
}
