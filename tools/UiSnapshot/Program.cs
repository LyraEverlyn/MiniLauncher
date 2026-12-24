using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiniLauncher.Services;
using MiniWorldLauncher;

namespace MiniLauncher.UiSnapshot;

/// <summary>
/// Renders the launcher's windows and tray menu to PNG files, and fails if any text or button is cut off by the
/// window. The windows are never shown, so nothing is updated, checked or launched.
/// Usage: UiSnapshot [output folder]
/// </summary>
internal static class Program
{
    private static readonly List<string> Problems = [];
    private static string _out = "";

    [STAThread]
    private static int Main(string[] args)
    {
        _out = Directory.CreateDirectory(args.Length > 0 ? args[0] : "ui-snapshots").FullName;
        Application.ResourceAssembly = typeof(App).Assembly;
        new App().InitializeComponent();

        var window = new MainWindow();
        Render("1-home", window.Root, 960, 540);

        Click(window.KillSwitchCheckBox);
        Render("2-home-rescue-mode", window.Root, 960, 540);
        Click(window.KillSwitchCheckBox);

        Click(window.ProtectionButton);
        Render("3-protection", window.Root, 960, 540);

        Click(window.NetFilterCheckBox);
        Expect(!window.OfficialOnlyCheckBox.IsEnabled && !window.TelemetryBlockCheckBox.IsEnabled
            && !window.InviteBlockCheckBox.IsEnabled && !window.FriendListCheckBox.IsEnabled,
            "switches that need the network filter are locked while it is off");
        Render("4-protection-filter-off", window.Root, 960, 540);
        Click(window.NetFilterCheckBox);
        Expect(window.OfficialOnlyCheckBox.IsEnabled, "the switches unlock with the network filter");

        // The switches must read and write the same saved settings as the tray menu.
        bool official = LockdownSettings.OfficialOnlyOn;
        Click(window.OfficialOnlyCheckBox);
        Expect(LockdownSettings.OfficialOnlyOn == !official, "the official-only switch is saved");
        Click(window.OfficialOnlyCheckBox);
        Expect(LockdownSettings.OfficialOnlyOn == official, "the official-only switch is restored");
        bool invite = LockdownSettings.InviteBlockOn;
        Click(window.InviteBlockCheckBox);
        Expect(LockdownSettings.InviteBlockOn == !invite, "the invite switch is saved");
        Click(window.InviteBlockCheckBox);

        Click(window.BackButton);
        Expect(window.HomePage.Visibility == Visibility.Visible, "Back returns to the home page");

        var log = new LogWindow();
        log.LogBox.Text = $"=== MiniLauncher v{AppInfo.Version} launch ===\r\nOfficial servers only: ON\r\n";
        Render("5-log", (FrameworkElement)log.Content, 780, 440, log.Background);

        using (var proxy = new GameProxy(HostFilter.Default(), _ => { }) { OfficialOnly = true, BlockInviteChannel = true, AllowFriendList = true })
        using (var tray = new FirewallTray([], proxy, _ => { }))
        {
            tray.Menu.CreateControl();
            tray.Menu.PerformLayout();
            using var bitmap = new System.Drawing.Bitmap(tray.Menu.Width, tray.Menu.Height);
            tray.Menu.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height));
            bitmap.Save(Path.Combine(_out, "6-tray-menu.png"));
        }

        foreach (string p in Problems) Console.WriteLine("PROBLEM " + p);
        Console.WriteLine($"{(Problems.Count == 0 ? "OK" : "FAILED")}, images in {_out}");
        return Problems.Count == 0 ? 0 : 1;
    }

    private static void Expect(bool ok, string what)
    {
        if (!ok) Problems.Add("not true: " + what);
    }

    private static void Click(ButtonBase button)
    {
        if (button is ToggleButton toggle) toggle.IsChecked = toggle.IsChecked != true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void Render(string name, FrameworkElement root, double width, double height, Brush? background = null)
    {
        const double scale = 2;
        var size = new Size(width, height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        CheckFits(name, root, new Rect(size));

        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen())
            if (background != null) dc.DrawRectangle(background, null, new Rect(size));
        var image = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        image.Render(backdrop);
        image.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(_out, name + ".png"));
        png.Save(file);
    }

    // Every visible text and button must lie inside the window and have the room it asked for.
    private static void CheckFits(string name, FrameworkElement root, Rect bounds)
    {
        var controls = new List<(string Label, Rect Box)>();
        Walk(root);
        for (int i = 0; i < controls.Count; i++)
            for (int j = i + 1; j < controls.Count; j++)
            {
                var overlap = Rect.Intersect(controls[i].Box, controls[j].Box);
                if (!overlap.IsEmpty && overlap.Width > 1 && overlap.Height > 1)
                    Problems.Add($"{name}: \"{controls[i].Label}\" overlaps \"{controls[j].Label}\"");
            }

        void Walk(DependencyObject node)
        {
            if (node is UIElement { Visibility: not Visibility.Visible }) return;
            if (node is FrameworkElement e and (TextBlock or ButtonBase) && e.ActualWidth > 0 && e.TemplatedParent is not ScrollBar)
            {
                var box = e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
                string label = e is TextBlock t ? t.Text : $"{e.Name} {(e as ContentControl)?.Content}";
                if (!Rect.Inflate(bounds, 0.5, 0.5).Contains(box)) Problems.Add($"{name}: \"{label}\" is outside the window");
                if (LayoutInformation.GetLayoutClip(e) != null) Problems.Add($"{name}: \"{label}\" is cut off");
                if (e is ButtonBase) controls.Add((label, box));
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Walk(VisualTreeHelper.GetChild(node, i));
        }
    }
}
