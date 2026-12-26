using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UnifiedRgb.Core;

namespace UnifiedRgb.App;

/// <summary>Configure which motherboard ARGB headers host addressable devices
/// (fans/strips): per header — enabled, name, LED count, wire color order —
/// with a Test button that lights the header white so the user can see which
/// physical fans respond. Saves to hardware.json and rebuilds devices.</summary>
public sealed class HeaderConfigDialog
{
    /// <summary>One limit for Test and Save. They disagreed (64 vs 256): a
    /// 100-LED strip tested short, the user "fixed" the count to match, and the
    /// saved device came out short for real.</summary>
    internal const int MaxHeaderLeds = 256;

    /// <summary>The LED box as a count, the same for Test and Save. A box that
    /// does not parse tested 12 LEDs and saved 8.</summary>
    static int LedsOf(string text) => int.TryParse(text, out int n) ? Math.Clamp(n, 1, MaxHeaderLeds) : 8;

    static readonly string[] Orders = { "GRB", "RGB", "BGR", "RBG", "GBR", "BRG" };

    /// <summary>Builds the dialog on the shared Dialogs shell and shows it
    /// modally over a blurred owner.</summary>
    public static void Show(Window owner, MainViewModel vm)
    {
        var cfg = HardwareConfig.Load();
        Window win = null!;
        (win, var body) = Dialogs.MakeDialog(owner, onEscape: () => win.Close());
        win.Topmost = false;   // an owned config dialog; only the close prompts float
        body.MinWidth = 470;

        var fgMain = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6));
        var fgDim = new SolidColorBrush(Color.FromRgb(0xA8, 0xAC, 0xB8));
        var boxBg = new SolidColorBrush(Color.FromRgb(0x26, 0x29, 0x32));

        TextBox Tb(string text, double width) => new()
        {
            Text = text, Width = width, Padding = new Thickness(6, 6, 6, 6),
            Background = boxBg, Foreground = fgMain, BorderThickness = new Thickness(0),
            CaretBrush = fgMain, VerticalAlignment = VerticalAlignment.Center,
        };

        var rows = new List<(CheckBox On, TextBox Name, TextBox Leds, ComboBox Order, CheckBox Strip)>();
        var grid = new StackPanel();

        // Test reads as a button: a hover shade like the dialog's own buttons,
        // and the header under test stays in the accent colour until another
        // is tested or the dialog closes. It had neither, so a press that
        // changed nothing on screen looked like a click on a label.
        var testNormal = Color.FromRgb(0x3A, 0x3D, 0x48);
        var testHover = Color.FromRgb(0x4A, 0x4E, 0x5C);
        var testLit = Color.FromRgb(0x4C, 0x6F, 0xFF);
        Border? litTest = null;
        void PaintTest(Border b, bool hover)
            => b.Background = new SolidColorBrush(ReferenceEquals(b, litTest) ? testLit : hover ? testHover : testNormal);

        for (int header = 1; header <= 4; header++)
        {
            var existing = cfg.GigabyteArgbHeaders.FirstOrDefault(h => h.Header == header);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };

            var on = new CheckBox
            {
                Content = $"Header {header}", IsChecked = existing != null, Width = 92,
                Foreground = fgMain, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            };
            var name = Tb(existing?.Name ?? $"Fans (Header {header})", 190);
            name.Margin = new Thickness(8, 0, 0, 0);
            var leds = Tb((existing?.Leds ?? 8).ToString(), 46);
            leds.Margin = new Thickness(8, 0, 0, 0);
            var order = new ComboBox
            {
                // Case-insensitive like the device's NormalizeOrder: a hand-edited
                // "rgb" must pre-select RGB, or Save would silently rewrite it to GRB.
                ItemsSource = Orders, SelectedItem = existing?.ColorOrder?.Trim().ToUpperInvariant() is string o && Orders.Contains(o) ? o : "GRB",
                Width = 68, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            };

            int h = header;
            var test = new Border
            {
                Background = new SolidColorBrush(testNormal), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(10, 0, 0, 0), Cursor = Cursors.Hand,
                Child = new TextBlock { Text = "Test", Foreground = fgMain },
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Light header {header} white",
            };
            test.MouseEnter += (_, _) => PaintTest(test, true);
            test.MouseLeave += (_, _) => PaintTest(test, false);
            test.PreviewMouseLeftButtonDown += (_, e2) =>
            {
                e2.Handled = true;
                var previous = litTest;
                litTest = test;
                if (previous != null && !ReferenceEquals(previous, test)) PaintTest(previous, false);
                PaintTest(test, true);
                vm.TestHeader(h, LedsOf(leds.Text));
            };

            var strip = new CheckBox
            {
                Content = "Strip", IsChecked = existing?.Strip == true, Margin = new Thickness(10, 0, 0, 0),
                Foreground = fgMain, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "A straight run (GPU ribbon, light bar) instead of fan rings - effects then travel end to end instead of mirroring around its middle.",
            };

            row.Children.Add(on); row.Children.Add(name); row.Children.Add(leds); row.Children.Add(order); row.Children.Add(strip); row.Children.Add(test);
            grid.Children.Add(row);
            rows.Add((on, name, leds, order, strip));
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(Dialogs.Btn("Cancel", false, () => win.Close()));
        buttons.Children.Add(Dialogs.Btn("Save & Rescan", true, () =>
        {
            // Only the header list is edited here; every other section of
            // hardware.json (Razer LED counts, exit behaviours, anything added
            // later) rides along untouched - see WithGigabyteHeaders.
            var headers = new List<ArgbHeaderConfig>();
            for (int i = 0; i < rows.Count; i++)
            {
                var (on, name, leds, order, strip) = rows[i];
                if (on.IsChecked != true) continue;
                headers.Add(new ArgbHeaderConfig
                {
                    Header = i + 1,
                    Name = string.IsNullOrWhiteSpace(name.Text) ? $"ARGB Header {i + 1}" : name.Text.Trim(),
                    Leds = LedsOf(leds.Text),
                    ColorOrder = order.SelectedItem as string ?? "GRB",
                    Strip = strip.IsChecked == true,
                });
            }
            vm.ApplyHeaderConfig(HardwareConfig.Load().WithGigabyteHeaders(headers));
            win.Close();
        }));

        body.Children.Add(new TextBlock { Text = "ARGB Headers", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = fgMain });
        body.Children.Add(new TextBlock
        {
            Text = "Check the headers that have addressable fans/strips. 'Test' lights that header white so you can see which fans respond.",
            Foreground = fgDim, Margin = new Thickness(0, 6, 0, 10), TextWrapping = TextWrapping.Wrap, MaxWidth = 470,
        });
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        head.Children.Add(new TextBlock { Text = "", Width = 100 });
        head.Children.Add(new TextBlock { Text = "Name", Width = 198, Foreground = fgDim, FontSize = 11 });
        head.Children.Add(new TextBlock { Text = "LEDs", Width = 54, Foreground = fgDim, FontSize = 11 });
        head.Children.Add(new TextBlock { Text = "Order", Foreground = fgDim, FontSize = 11 });
        body.Children.Add(head);
        body.Children.Add(grid);
        body.Children.Add(buttons);

        // Every close path (Cancel, the X button, Save before its Rescan)
        // repaints the header from the static frame: with no effect channel
        // covering it nothing else would, and the Test's white ring stayed up.
        win.Closed += (_, _) => vm.EndHeaderTest();
        Dialogs.ShowBlurred(owner, win);
    }
}
