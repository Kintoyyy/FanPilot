// selftest.exe             - logic checks only
// selftest.exe live        - runs the fan loop in-process and drives the real fan through the pipe:
//                            level 4, max, bad input, then back to auto (~6 s of noise). Run it before installing.
// selftest.exe shot x.png  - the dashboard and desktop widget rendered to x.png / x-widget.png
//                            (talks to the installed service if it's running, else runs the loop in-process)
// selftest.exe icon x.ico  - writes the app icon (used by build.cmd)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class SelfTest
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();

    static bool Below(IntPtr a, IntPtr b) // is a anywhere under b in the z-order?
    {
        for (IntPtr h = GetWindow(b, 2); h != IntPtr.Zero; h = GetWindow(h, 2)) if (h == a) return true; // GW_HWNDNEXT
        return false;
    }

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) Environment.ExitCode = 1;
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "icon") { WriteIcon(args[1]); return; }

        Check(EC.Matches(0x80, EC.AUTO) && EC.Matches(0x83, EC.AUTO) && !EC.Matches(-1, EC.AUTO) && !EC.Matches(3, EC.AUTO), "auto readback");
        Check(EC.Matches(0x40, EC.MAX) && !EC.Matches(0xC0, EC.MAX) && !EC.Matches(7, EC.MAX), "max readback");
        Check(EC.Matches(3, 3) && !EC.Matches(4, 3) && !EC.Matches(-1, 0), "level readback");
        Check(EC.Describe(0x80) == "auto" && EC.Describe(0x40) == "max" && EC.Describe(5) == "level 5" && EC.Describe(-1) == "unknown", "describe");
        Check(Controller.IsMode(0) && Controller.IsMode(7) && Controller.IsMode(0x40) && Controller.IsMode(0x80) && !Controller.IsMode(8) && !Controller.IsMode(-1) && !Controller.IsMode(0xC0), "mode validation");
        Check(Controller.HistoryLen * Controller.BucketSec == 3 * 3600, "history spans 3 hours");
        Check(!Controller.Trip(false, 84, 85) && Controller.Trip(false, 85, 85), "failsafe trips at the limit");
        Check(Controller.Trip(true, 80, 85) && !Controller.Trip(true, 75, 85), "failsafe releases only 10 degrees cooler");
        Check(Controller.Trip(true, -1, 85), "failsafe never releases on an unknown temperature");
        Check(MainForm.Widget.Rate(-1) == "--" && MainForm.Widget.Rate(2048).EndsWith(" KB/s") && MainForm.Widget.Rate(3 << 20).EndsWith(" MB/s"), "network rate units");
        Check(MainForm.Widget.Link(866700000) == "867 Mbps" && MainForm.Widget.Link(2500000000).EndsWith(" Gbps"), "link speed units");
        Check(MainForm.Widget.TimeLeft(9660) == "2h 41m left" && MainForm.Widget.TimeLeft(300) == "5m left" && MainForm.Widget.TimeLeft(-1) == "estimating...", "battery time left");
        Check(MainForm.Widget.VmState(2, 3 * 86400 + 4 * 3600 + 59) == "up 3d 4h" && MainForm.Widget.VmState(2, 7500) == "up 2h 5m" && MainForm.Widget.VmState(2, 30) == "up 0m"
            && MainForm.Widget.VmState(3, 0) == "off" && MainForm.Widget.VmState(6, 0) == "saved" && MainForm.Widget.VmState(32768, 9) == "paused" && MainForm.Widget.VmState(32773, 0) == "state 32773", "VM state and uptime");
        foreach (var s in new[] { new Size(1920, 1200), new Size(3440, 1440), new Size(3840, 2160), new Size(1920, 1080), new Size(1366, 768) })
            foreach (float dpi in new[] { 1f, 1.5f })
                foreach (float content in new[] { 446f, 650f, 1500f })
                {
                    float scale;
                    var screen = new Rectangle(-1920, 40, s.Width, s.Height); // not at 0,0: a screen can sit anywhere
                    var r = MainForm.Widget.Place(screen, dpi, content, out scale);
                    if (!screen.Contains(r) || screen.Right - r.Right > 60) Check(false, "widget in the corner, all on screen: " + s + " x" + dpi + " content " + content + " -> " + r);
                }
        Check(MainForm.Widget.PingWait(new[] { -1, -1, -1 }).TotalSeconds == 30 && MainForm.Widget.PingWait(new[] { -1, -1, 13 }).TotalMinutes == 10 && MainForm.Widget.PingWait(new[] { -2, -2, -2 }).TotalMinutes == 10, "pings retry soon only when all of them fail");
        float k1, k2;
        Check(MainForm.Widget.Place(new Rectangle(0, 0, 1920, 1200), 1, 600, out k1) == new Rectangle(1636, 24, 260, 600) && k1 == 1, "widget keeps its size on the laptop screen");
        Check(MainForm.Widget.Place(new Rectangle(0, 0, 3440, 1440), 1, 600, out k2).Right == 3440 - 28 && Math.Abs(k2 - 1.2f) < 0.001, "widget grows 20% and moves to the corner on the ultrawide");
        Check(Saver.Target('t', 60, 0) == 60 && Saver.Target('t', 60, 30) == 30 && Saver.Target('t', 60, 180) == 60, "battery mode shortens timeouts, never lengthens them");
        Check(Saver.Target('<', 80, 100) == 80 && Saver.Target('<', 80, 70) == 70 && Saver.Target('>', 3, 2) == 3 && Saver.Target('>', 100, 30) == 100, "battery mode keeps stricter settings");
        if (args.Length == 0) return;

        if (args[0] == "saver") // changes the real on-battery power settings for a moment, then puts them back
        {
            Saver.Key = @"Software\FanPilotTest"; // own saved values, so a battery mode you have on stays untouched
            var before = Saver.Settings.Select(x => Power.GetDC(x.Item2, x.Item3)).ToArray();
            Saver.Apply();
            var during = Saver.Settings.Select(x => Power.GetDC(x.Item2, x.Item3)).ToArray();
            Check(Saver.On && Saver.Settings.Select((x, i) => before[i] < 0 || during[i] == Saver.Target(x.Item5, x.Item4, before[i])).All(b => b), "battery mode applies: " + string.Join(", ", Saver.Settings.Select((x, i) => x.Item1 + " " + before[i] + "->" + during[i])));
            Saver.Closed(new[] { new Saver.App { Path = @"C:\x\a.exe" } });
            var reopen = Saver.Restore();
            Check(reopen.Length == 1 && reopen[0] == @"C:\x\a.exe", "battery mode off hands back the closed apps to reopen");
            Check(!Saver.On && Saver.Settings.Select(x => Power.GetDC(x.Item2, x.Item3)).SequenceEqual(before), "battery mode off restores the originals");
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(Saver.Key, false);
            var apps = Saver.HeavyApps(1500);
            Check(apps.Count > 0 && apps.All(a => a.Windows.Count > 0), "finds open apps: " + string.Join(" | ", apps.Take(6)));
            return;
        }

        if (args[0] == "live")
        {
            int max0 = Power.Get(Power.MaxState), boost0 = Power.Get(Power.Boost);
            Check(max0 > 0 && boost0 >= 0, "read CPU max " + max0 + "%, turbo mode " + boost0);
            Check(Power.Set(Power.MaxState, 80) && Power.Get(Power.MaxState) == 80, "CPU max speed set to 80%");
            Check(Power.Set(Power.Boost, 0) && Power.Get(Power.Boost) == 0, "turbo boost off");
            Power.Set(Power.MaxState, max0);
            Power.Set(Power.Boost, boost0);
            Check(Power.Get(Power.MaxState) == max0 && Power.Get(Power.Boost) == boost0, "original CPU settings restored");
        }

        Controller ctl = null;
        if (args[0] == "live" || Controller.Ask("status") == null)
        {
            Check(Controller.Ask("status") == null, "no FanPilot service already running (would clash with this test)");
            ctl = new Controller();
            ctl.Start();
        }
        Check(Controller.Ask("status") != null, "pipe answers");

        if (args[0] == "live")
        {
            Check(Controller.Ask("mode 4").Contains("want=4\n"), "mode 4 via pipe");
            Thread.Sleep(3000);
            int r4 = EC.Rpm();
            Check(r4 > 1000, "fan spins at level 4 (" + r4 + " rpm)");
            Check(Controller.Ask("mode 64").Contains("want=64\n"), "max via pipe");
            Thread.Sleep(3000);
            int rMax = Enumerable.Range(0, 5).Max(_ => { Thread.Sleep(200); return EC.Rpm(); }); // skip the brief 0xFFFF after a mode switch
            Check(rMax > 1000, "fan spins at max (" + rMax + " rpm)"); // not compared to level 4: TPFanControl, if running, keeps resetting it
            Check(Controller.Ask("mode 99").Contains("want=64\n"), "rejects an invalid mode");
            Check(Controller.Ask("failsafe 5").Contains("failsafe=85\n"), "rejects an invalid failsafe");
            Controller.Ask(new string('x', 5000));
            Check(Controller.Ask("status") != null, "still answers after an oversized request");
            using (var silent = new System.IO.Pipes.NamedPipeClientStream(".", Controller.PipeName, System.IO.Pipes.PipeDirection.InOut))
            {
                silent.Connect(1000);
                Thread.Sleep(3000);
                Check(Controller.Ask("status") != null, "a stalled client doesn't block the pipe");
            }
            ctl.Stop();
            Check(EC.Matches(EC.Read(EC.FAN), EC.AUTO), "stopping hands the fan back to auto");
        }

        if (args[0] == "shot")
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Saver.Key = @"Software\FanPilotTest"; // the dashboard re-applies battery mode on start: keep it off your real settings
            var f = new MainForm(false) { TopMost = true };
            f.Show();
            var w = new MainForm.Widget(f);
            w.Show();
            var other = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000) };
            other.Show();
            for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(100); }
            var cards = MainForm.Widget.Cards();
            Check(cards.Any(c => c.Wifi) && cards.All(c => c.Mac.Length == 6), "network cards: " + string.Join(", ", cards.Select(c => c.Name + (c.Connected ? " up " : " down ") + BitConverter.ToString(c.Mac) + " " + c.Speed / 1000000 + " Mbps")));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var vms = MainForm.Widget.Vms();
            Check(vms.Count(v => v[2] == "h") == 2, "VMs in " + clock.ElapsedMilliseconds + " ms: " + string.Join(", ", vms.Select(v => v[0] + "=" + v[1])));
            var area = Screen.PrimaryScreen.WorkingArea;
            Check(area.Contains(w.Bounds) && area.Right - w.Right < 60, "widget on this screen: " + w.Bounds + " of " + area);
            w.Bounds = new Rectangle(50, 50, 260, 400); // as if the screen had just changed under it
            for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(100); }
            Check(area.Right - w.Right < 60 && w.Height > 400, "widget puts itself back: " + w.Bounds);
            Check(GetWindow(w.Handle, 4) == GetShellWindow(), "widget is owned by the desktop window"); // GW_OWNER
            w.Activate(); // what a click does
            Application.DoEvents();
            Check(Below(w.Handle, other.Handle), "widget stays under normal windows when clicked");
            foreach (var pair in new[] { Tuple.Create((Form)f, args[1]), Tuple.Create((Form)w, Path.ChangeExtension(args[1], null) + "-widget.png") })
                using (var bmp = new Bitmap(pair.Item1.Width, pair.Item1.Height)) // the window's own pixels; DWM shadow/corners aren't included
                {
                    pair.Item1.DrawToBitmap(bmp, new Rectangle(Point.Empty, pair.Item1.Size));
                    bmp.Save(pair.Item2);
                }
            CheckedListBox picks;
            var apps = Saver.HeavyApps(500);
            if (apps.Count > 0) apps[0].Cpu = 7.5; // so the preview shows a ticked one
            var dlg = MainForm.SaverDialog(apps, out picks);
            dlg.Show();
            Application.DoEvents();
            using (var bmp = new Bitmap(dlg.Width, dlg.Height))
            {
                dlg.DrawToBitmap(bmp, new Rectangle(Point.Empty, dlg.Size));
                bmp.Save(Path.ChangeExtension(args[1], null) + "-saver.png");
            }
            dlg.Dispose();
            other.Dispose();
            w.Dispose();
            f.Dispose();
            if (ctl != null) ctl.Stop();
        }
    }

    // .ico with 32-bit DIB frames for the small sizes and a PNG frame for 256 px.
    static void WriteIcon(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var frames = new List<byte[]>();
        foreach (int s in sizes)
            using (var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) Art.Logo(g, new RectangleF(0, 0, s, s));
                var ms = new MemoryStream();
                if (s == 256) bmp.Save(ms, ImageFormat.Png);
                else
                {
                    var w = new BinaryWriter(ms);
                    w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
                    for (int i = 0; i < 6; i++) w.Write(0);
                    for (int y = s - 1; y >= 0; y--)
                        for (int x = 0; x < s; x++) { var c = bmp.GetPixel(x, y); w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A); }
                    w.Write(new byte[(s + 31) / 32 * 4 * s]); // AND mask, unused with 32-bit alpha
                }
                frames.Add(ms.ToArray());
            }
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                byte d = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                w.Write(d); w.Write(d); w.Write((byte)0); w.Write((byte)0);
                w.Write((short)1); w.Write((short)32); w.Write(frames[i].Length); w.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var fr in frames) w.Write(fr);
        }
        using (var big = new Bitmap(256, 256))
        {
            using (var g = Graphics.FromImage(big)) Art.Logo(g, new RectangleF(0, 0, 256, 256));
            big.Save(Path.ChangeExtension(path, ".png"));
        }
    }
}
