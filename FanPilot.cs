// FanPilot - manual fan control for ThinkPads.
//
// Reverse-engineered from TPFanControl: it drives the embedded controller (EC) over the ACPI EC ports
// 0x62 (data) / 0x66 (command/status) through the TVicPort driver (TVicPort64.sys + the 32-bit
// C:\Windows\system\TVicPort.dll), so this must be built x86. Build with build.cmd. --install keeps its own copy
// of both files, so removing TPFanControl doesn't take the driver away.
//
// EC map: 0x2F fan mode (0-7 = level, 0x40 = max/disengaged, 0x80 = BIOS auto)
//         0x84/0x85 fan RPM (lo/hi), 0x78-0x7F and 0xC0-0xC3 temperatures in C (0x80 = no sensor)
//
//   FanPilot.exe              dashboard; talks to the service over the \\.\pipe\FanPilot named pipe
//   FanPilot.exe --service    the auto-start Windows service that owns the fan
//   FanPilot.exe --install    (admin) copy to Program Files, register + start the service, desktop shortcut
//   FanPilot.exe --uninstall  (admin) undo all of that; the fan goes back to BIOS auto
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("FanPilot")]
[assembly: System.Reflection.AssemblyProduct("FanPilot")]
[assembly: System.Reflection.AssemblyVersion("1.0.0")]
[assembly: System.Reflection.AssemblyCopyright("Copyright © 2026 Kent Rato. MIT License.")]

static class EC
{
    [DllImport("TVicPort.dll")] static extern int OpenTVicPort();
    [DllImport("TVicPort.dll")] static extern byte ReadPort(ushort port);
    [DllImport("TVicPort.dll")] static extern void WritePort(ushort port, byte value);

    const ushort DATA = 0x62, CMD = 0x66;
    const byte OBF = 0x01, IBF = 0x02;
    public const byte FAN = 0x2F, MAX = 0x40, AUTO = 0x80;
    public static readonly byte[] TempRegs = { 0x78, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7E, 0x7F, 0xC0, 0xC1, 0xC2, 0xC3 };

    // Same name TPFanControl uses, so the two never interleave EC transactions.
    static readonly Mutex Lock = new Mutex(false, "Access_Thinkpad_EC");

    public static bool Open()
    {
        try { return OpenTVicPort() != 0; }
        catch (DllNotFoundException) { return false; }
    }

    static bool WaitFor(byte bit, bool set)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 100)
        {
            if (((ReadPort(CMD) & bit) != 0) == set) return true;
            Thread.Sleep(0);
        }
        return false;
    }

    static T Locked<T>(Func<T> f, T failed)
    {
        try { if (!Lock.WaitOne(250)) return failed; }
        catch (AbandonedMutexException) { } // previous owner died holding it; we own it now
        try { return f(); }
        finally { Lock.ReleaseMutex(); }
    }

    public static int Read(byte addr)
    {
        return Locked(() =>
        {
            if (!WaitFor(IBF, false)) return -1;
            if ((ReadPort(CMD) & OBF) != 0) ReadPort(DATA); // drain a stale byte
            WritePort(CMD, 0x80);
            if (!WaitFor(IBF, false)) return -1;
            WritePort(DATA, addr);
            if (!WaitFor(OBF, true)) return -1;
            return (int)ReadPort(DATA);
        }, -1);
    }

    static bool Write(byte addr, byte value)
    {
        return Locked(() =>
        {
            if (!WaitFor(IBF, false)) return false;
            WritePort(CMD, 0x81);
            if (!WaitFor(IBF, false)) return false;
            WritePort(DATA, addr);
            if (!WaitFor(IBF, false)) return false;
            WritePort(DATA, value);
            return WaitFor(IBF, false);
        }, false);
    }

    // Windows' own ACPI driver uses the same ports, so a transaction can get clobbered: verify and retry.
    public static bool SetFan(byte mode)
    {
        for (int i = 0; i < 3; i++)
            if (Write(FAN, mode) && Matches(Read(FAN), mode)) return true;
        return false;
    }

    public static bool Matches(int reg, byte mode)
    {
        if (reg < 0) return false;
        if (mode == AUTO) return (reg & AUTO) != 0;
        if (mode == MAX) return (reg & (AUTO | MAX)) == MAX;
        return reg == mode;
    }

    public static string Describe(int reg)
    {
        if (reg < 0) return "unknown";
        if ((reg & AUTO) != 0) return "auto";
        if ((reg & MAX) != 0) return "max";
        return "level " + (reg & 7);
    }

    public static int Rpm()
    {
        int lo = Read(0x84), hi = Read(0x85), v = lo | hi << 8;
        return lo < 0 || hi < 0 || v == 0xFFFF ? -1 : v; // 0xFFFF shows up briefly after a mode switch
    }
}

// CPU limits live in the active Windows power plan (plugged in and on battery). Users may change their own plan.
static class Power
{
    public static readonly Guid MaxState = new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec"), // maximum processor state, %
        Boost = new Guid("be337238-0d82-4146-a960-4f3749d470c7");                          // turbo boost mode, 0 = off
    public static readonly Guid Processor = new Guid("54533251-82be-4824-96c1-47b60b740d00"),
        SaverGroup = new Guid("de830923-a562-41af-a086-e3a2c6bad2da"), SaverAt = new Guid("e69653ca-cf7f-4f05-aa73-cb833fa90ad4"), // energy saver turns on at this %
        WifiGroup = new Guid("19cbb8fa-5279-450e-9fac-8a3d5fedd0c1"), WifiSaving = new Guid("12bbebe6-58d6-4636-95bb-3217ef867c1a"), // 0-3, 3 = max saving
        SaverDim = new Guid("13d09884-f74e-474a-a852-b6bde8ad03a8"),      // % of normal brightness while energy saver is on
        Display = new Guid("7516b95f-f776-4464-8c53-06167f40cc99"), DisplayOff = new Guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e"), // seconds
        Sleep = new Guid("238c9fa8-0aad-41ed-83f4-97be242c8f20"), SleepAfter = new Guid("29f6c1db-86da-48c5-9fdb-f2b67b1f44da"),
        Media = new Guid("9596fb26-9850-41fd-ac3e-f7c3c00afd4b"), VideoPlayback = new Guid("34c7b99f-9a6d-4b3c-8dc7-b6693b78cef4"), // 2 = optimize for power
        DimAfter = new Guid("17aaa29b-8b43-4b94-aafe-35f64daaf1ee"), DimLevel = new Guid("f1fbfde2-a960-4165-9f88-50667911ce96"),   // seconds, %
        Cooling = new Guid("94d3a615-a899-4ac5-ae2b-e4d8f634367f"),                                                                // 0 = passive: slow the CPU before the fan
        Hetero = new Guid("93b8b6dc-0698-4d1c-9ee4-0644e900c85d"), HeteroShort = new Guid("bae08b81-2d5e-4688-ad6a-13243356654b"), // 4 = prefer efficient cores
        NoSub = new Guid("fea3413e-7e05-4911-9a71-700331f1c294"), StandbyNet = new Guid("f15576e8-98b7-4186-b944-eafa664402d9"),    // 0 = no network while asleep
        Graphics = new Guid("44f3beca-a7c0-460e-9df2-bb8b99e0cba6"), GraphicsPlan = new Guid("3619c3f2-afb2-4afc-b0e9-e7fef372de36"), // Intel: 0 = max battery life
        Desktop = new Guid("0d7dbae2-4294-402a-ba8e-26777e8488cd"), Slideshow = new Guid("309dce9b-bef4-4119-9921-a851fb12f0f4");   // 1 = paused

    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")] static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    static Guid Active()
    {
        IntPtr p;
        if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return Guid.Empty;
        var g = (Guid)Marshal.PtrToStructure(p, typeof(Guid));
        LocalFree(p);
        return g;
    }

    public static int Get(Guid setting)
    {
        Guid scheme = Active(), sub = Processor;
        uint v;
        return PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out v) == 0 ? (int)v : -1;
    }

    public static bool Set(Guid setting, int value)
    {
        Guid scheme = Active(), sub = Processor;
        return PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value) == 0
            && PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value) == 0
            && PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0; // re-activating the plan applies it now
    }

    // On-battery values only
    public static int GetDC(Guid sub, Guid setting)
    {
        Guid scheme = Active();
        uint v;
        return PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out v) == 0 ? (int)v : -1;
    }

    public static bool SetDC(Guid sub, Guid setting, int value)
    {
        Guid scheme = Active();
        return PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value) == 0
            && PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
    }
}

// Battery mode: changes only the on-battery (DC) power settings, so plugged-in performance is untouched.
// The old values are kept in HKCU and put back when it's turned off.
static class Saver
{
    // name, subgroup, setting, battery-mode value, and which way saves power: '<' lower, '>' higher, 't' shorter timeout (0 = never),
    // '=' just ours. Not here on purpose: the CPU's efficiency bias (EPP) and "hibernate after", which Lenovo's thermal
    // service and Smart Standby keep rewriting on their own.
    // A setting that's already stricter than ours is left alone.
    public static readonly Tuple<string, Guid, Guid, int, char>[] Settings = {
        Tuple.Create("Turbo", Power.Processor, Power.Boost, 0, '<'),                 // no turbo boost
        Tuple.Create("CpuMax", Power.Processor, Power.MaxState, 80, '<'),            // CPU capped at 80%
        Tuple.Create("Hetero", Power.Processor, Power.Hetero, 4, '='),               // work goes to the efficient cores first
        Tuple.Create("HeteroShort", Power.Processor, Power.HeteroShort, 4, '='),
        Tuple.Create("Cooling", Power.Processor, Power.Cooling, 0, '<'),             // passive cooling
        Tuple.Create("Graphics", Power.Graphics, Power.GraphicsPlan, 0, '<'),        // Intel graphics: maximum battery life
        Tuple.Create("SaverAt", Power.SaverGroup, Power.SaverAt, 100, '>'),          // Windows energy saver whenever unplugged
        Tuple.Create("SaverDim", Power.SaverGroup, Power.SaverDim, 50, '<'),         // ...which runs the screen at 50% of your brightness
        Tuple.Create("DimAfter", Power.Display, Power.DimAfter, 30, 't'),            // screen dims after 30 s...
        Tuple.Create("DimLevel", Power.Display, Power.DimLevel, 20, '<'),            // ...to 20%
        Tuple.Create("ScreenOff", Power.Display, Power.DisplayOff, 60, 't'),         // screen off after 1 min
        Tuple.Create("Slideshow", Power.Desktop, Power.Slideshow, 1, '>'),           // wallpaper slideshow paused
        Tuple.Create("StandbyNet", Power.NoSub, Power.StandbyNet, 0, '<'),           // no network while asleep
        Tuple.Create("Sleep", Power.Sleep, Power.SleepAfter, 120, 't'),              // sleep after 2 min
        Tuple.Create("Video", Power.Media, Power.VideoPlayback, 2, '>'),             // video playback optimized for battery
        Tuple.Create("Wifi", Power.WifiGroup, Power.WifiSaving, 3, '>'),             // Wi-Fi maximum power saving
    };

    public static int Target(char rule, int ours, int old)
    {
        if (rule == '=') return ours;
        if (rule == '>') return Math.Max(old, ours);
        if (rule == 't' && old == 0) return ours; // was "never"
        return Math.Min(old, ours);
    }

    public static string Key = MainForm.PrefsKey; // the self-test uses its own

    public static bool On
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue("BatteryMode") as int? == 1; }
    }

    // Each original is saved once, so running this again (e.g. after an update adds settings) only adds the new ones.
    public static void Apply()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Key))
        {
            foreach (var s in Settings)
            {
                if (k.GetValue("Saved" + s.Item1) != null) continue; // already ours
                int old = Power.GetDC(s.Item2, s.Item3);
                if (old < 0) continue; // setting doesn't exist on this PC
                k.SetValue("Saved" + s.Item1, old);
                Power.SetDC(s.Item2, s.Item3, Target(s.Item5, s.Item4, old));
            }
            k.SetValue("BatteryMode", 1);
        }
    }

    // Remember what was closed, to reopen it when battery mode goes off
    public static void Closed(IEnumerable<App> apps)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Key))
        {
            var list = (k.GetValue("ClosedApps") as string[] ?? new string[0]).Concat(apps.Where(a => a.Path != null).Select(a => a.Path));
            k.SetValue("ClosedApps", list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), RegistryValueKind.MultiString);
        }
    }

    // Puts every setting back; returns the apps to reopen
    public static string[] Restore()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(Key))
        {
            foreach (var s in Settings)
            {
                object old = k.GetValue("Saved" + s.Item1);
                if (old is int) Power.SetDC(s.Item2, s.Item3, (int)old);
                k.DeleteValue("Saved" + s.Item1, false);
            }
            var apps = k.GetValue("ClosedApps") as string[] ?? new string[0];
            k.DeleteValue("ClosedApps", false);
            k.SetValue("BatteryMode", 0);
            return apps;
        }
    }

    // ---- power-hungry apps ----

    public class App
    {
        public string Name, Title, Path;
        public double Cpu; // % of the whole CPU
        public readonly List<IntPtr> Windows = new List<IntPtr>();
        public override string ToString() { return Title + "   " + Cpu.ToString("0.#") + "% CPU"; }
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    // The shell and Windows' own UI hosts, which have windows but aren't apps you'd close
    static readonly string[] Keep = { "explorer", "FanPilot", "ApplicationFrameHost", "TextInputHost", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SystemSettings", "LockApp" };

    // Apps with a taskbar window, by CPU use over a short sample (helper processes count toward their app)
    public static List<App> HeavyApps(int sampleMs)
    {
        var windows = new Dictionary<int, List<IntPtr>>();
        EnumWindows((h, l) =>
        {
            int pid;
            if (IsWindowVisible(h) && GetWindow(h, 4) == IntPtr.Zero && GetWindowTextLength(h) > 0 && (GetWindowLong(h, -20) & 0x80) == 0) // unowned, titled, not a tool window
            {
                GetWindowThreadProcessId(h, out pid);
                if (!windows.ContainsKey(pid)) windows[pid] = new List<IntPtr>();
                windows[pid].Add(h);
            }
            return true;
        }, IntPtr.Zero);

        int session = Process.GetCurrentProcess().SessionId;
        var procs = Process.GetProcesses().Where(p => p.SessionId == session).ToList();
        var before = new Dictionary<int, TimeSpan>();
        foreach (var p in procs) try { before[p.Id] = p.TotalProcessorTime; } catch (Win32Exception) { } catch (InvalidOperationException) { } // protected, or exited
        Thread.Sleep(sampleMs);

        var apps = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in procs)
            using (p)
            {
                TimeSpan t0, t1;
                if (!before.TryGetValue(p.Id, out t0)) continue;
                try { t1 = p.TotalProcessorTime; } catch (Win32Exception) { continue; } catch (InvalidOperationException) { continue; }
                App a;
                if (!apps.TryGetValue(p.ProcessName, out a)) apps[p.ProcessName] = a = new App { Name = p.ProcessName, Title = p.ProcessName };
                a.Cpu += (t1 - t0).TotalMilliseconds / sampleMs / Environment.ProcessorCount * 100;
                List<IntPtr> w;
                if (windows.TryGetValue(p.Id, out w))
                {
                    a.Windows.AddRange(w);
                    a.Path = a.Path ?? ImagePath(p.Id);
                    a.Title = Describe(a.Path) ?? a.Title;
                }
            }
        return apps.Values.Where(a => a.Windows.Count > 0 && !Keep.Contains(a.Name, StringComparer.OrdinalIgnoreCase)).OrderByDescending(a => a.Cpu).ToList();
    }

    static string ImagePath(int pid) // works across 32/64-bit, unlike Process.MainModule
    {
        IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    static string Describe(string path) // "Google Chrome" rather than "chrome"
    {
        if (path == null) return null;
        try
        {
            string d = FileVersionInfo.GetVersionInfo(path).FileDescription;
            return string.IsNullOrWhiteSpace(d) ? null : d.Trim();
        }
        catch (FileNotFoundException) { return null; }
    }

    // Same as clicking X on each of its windows, so it can still ask to save. Apps that live in the tray may keep running there.
    public static void Close(App a)
    {
        foreach (var h in a.Windows) PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
    }
}

// The fan loop. Runs inside the service; the dashboard only ever talks to it through the pipe.
class Controller
{
    public const string PipeName = "FanPilot";
    public const int BucketSec = 20, HistoryLen = 3 * 3600 / BucketSec; // 3 hours of 20-second peaks
    const string RegKey = @"SOFTWARE\FanPilot"; // HKLM: only admins/SYSTEM can write it

    readonly object gate = new object();
    readonly int[] temps = new int[EC.TempRegs.Length];
    readonly List<int> histT = new List<int>(), histR = new List<int>();
    public const int Cooldown = 10; // after a failsafe trip, the user's level comes back this far below the limit
    byte pick = EC.AUTO;            // what the user chose
    bool tripped, stopped;          // tripped: the BIOS has the fan for now (too hot, or the EC stopped answering)
    int failsafe = 85, fan = -1, rpm = -1, maxT = -1, errors, peakT = -1, peakR = -1;
    DateTime bucketEnd;
    string msg = "";
    System.Threading.Timer timer;

    public static bool IsMode(int v) { return v >= 0 && v <= 7 || v == EC.MAX || v == EC.AUTO; }

    // Hysteresis: trip at the limit, release only once it's Cooldown degrees cooler (unknown temp never releases).
    public static bool Trip(bool tripped, int maxT, int failsafe)
    {
        return tripped ? !(maxT >= 0 && maxT <= failsafe - Cooldown) : maxT >= failsafe;
    }

    public void Start()
    {
        if (!EC.Open()) throw new InvalidOperationException("Couldn't open the TVicPort driver. Install FanPilot again to repair it.");
        Load();
        EC.SetFan(pick);
        timer = new System.Threading.Timer(_ => { lock (gate) Tick(); }, null, 0, 2000);
        new Thread(Serve) { IsBackground = true }.Start();
    }

    public void Stop()
    {
        lock (gate) { stopped = true; EC.SetFan(EC.AUTO); } // stopped also keeps a late tick from re-applying a level
        if (timer != null) timer.Dispose();
    }

    void Tick()
    {
        if (stopped) return;
        fan = EC.Read(EC.FAN);
        maxT = -1; rpm = -1;
        for (int i = 0; i < temps.Length; i++)
        {
            int t = fan < 0 ? -1 : EC.Read(EC.TempRegs[i]); // skip the rest if the EC isn't answering
            temps[i] = t >= 20 && t < 128 ? t : -1;            // 0x80 / 0x00 / tiny values mean "no sensor"
            maxT = Math.Max(maxT, temps[i]);
        }
        if (fan >= 0) rpm = EC.Rpm();

        errors = fan < 0 || maxT < 0 ? errors + 1 : 0;

        // Auto and Max never need rescuing; a manual level hands over to the BIOS when hot or blind.
        bool trip = pick <= 7 && (errors >= 10 || Trip(tripped, maxT, failsafe));
        if (trip != tripped)
        {
            tripped = trip;
            EC.SetFan(trip ? EC.AUTO : pick);
            msg = !trip ? string.Format("Cooled to {0}°C - back to your setting.", maxT)
                : errors >= 10 ? "Lost contact with the embedded controller - the BIOS has the fan."
                : string.Format("Failsafe: {0}°C - the BIOS has the fan until it cools to {1}°C.", maxT, failsafe - Cooldown);
        }
        else if (!tripped && pick != EC.AUTO && fan >= 0 && !EC.Matches(fan, pick))
            EC.SetFan(pick); // the BIOS or another tool changed it (also happens after sleep)

        peakT = Math.Max(peakT, maxT); peakR = Math.Max(peakR, rpm);
        if (DateTime.UtcNow >= bucketEnd)
        {
            histT.Add(peakT); histR.Add(peakR);
            if (histT.Count > HistoryLen) { histT.RemoveAt(0); histR.RemoveAt(0); }
            peakT = peakR = -1;
            bucketEnd = DateTime.UtcNow.AddSeconds(BucketSec);
        }
    }

    // Pipe input is untrusted: only these two commands, range-checked. Anything else just returns status.
    string Handle(string cmd)
    {
        var p = cmd.Trim().Split(' ');
        int v;
        lock (gate)
        {
            if (p.Length == 2 && int.TryParse(p[1], out v))
            {
                if (p[0] == "mode" && IsMode(v))
                {
                    pick = (byte)v;
                    tripped = false; // a fresh choice gets a fresh chance; the next tick re-trips if it's still hot
                    msg = EC.SetFan(pick) ? "" : "The embedded controller didn't accept that - retrying.";
                    Save();
                    Tick();
                }
                if (p[0] == "failsafe" && v >= 60 && v <= 100) { failsafe = v; Save(); }
            }
            var sb = new StringBuilder();
            sb.AppendFormat("fan={0}\nwant={1}\npick={2}\ntripped={3}\nfailsafe={4}\nrpm={5}\nmsg={6}\ntemps=",
                fan, tripped ? EC.AUTO : pick, pick, tripped ? 1 : 0, failsafe, rpm, msg);
            for (int i = 0; i < temps.Length; i++)
                if (temps[i] >= 0) sb.AppendFormat("{0:X2}:{1},", EC.TempRegs[i], temps[i]);
            sb.Append("\nhist=");
            for (int i = 0; i < histT.Count; i++) sb.AppendFormat("{0}:{1},", histT[i], histR[i]);
            return sb.Append('\n').ToString();
        }
    }

    void Serve()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
        while (true)
        {
            try
            {
                using (var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256, 65536, sec))
                {
                    pipe.WaitForConnection();
                    // A client that stalls (never writes, never reads) gets cut off instead of blocking everyone else.
                    using (new System.Threading.Timer(_ => pipe.Dispose(), null, 2000, Timeout.Infinite))
                    {
                        var buf = new char[64]; // commands are tiny; never take more than this from a client
                        int n = new StreamReader(pipe).Read(buf, 0, buf.Length);
                        var w = new StreamWriter(pipe);
                        w.Write(Handle(new string(buf, 0, n)));
                        w.Flush(); // the reply fits in the 64 KB out-buffer, so this doesn't wait on the client
                    }
                }
            }
            catch (Exception) { Thread.Sleep(500); } // client vanished mid-request, or the pipe name is taken
        }
    }

    public static string Ask(string cmd)
    {
        try
        {
            using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
            {
                p.Connect(300);
                var w = new StreamWriter(p);
                w.Write(cmd + "\n");
                w.Flush();
                return new StreamReader(p).ReadToEnd();
            }
        }
        catch (System.TimeoutException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    void Load()
    {
        using (var k = Registry.LocalMachine.OpenSubKey(RegKey))
        {
            if (k == null) return;
            object m = k.GetValue("Mode"), f = k.GetValue("Failsafe");
            if (m is int && IsMode((int)m)) pick = (byte)(int)m;
            if (f is int && (int)f >= 60 && (int)f <= 100) failsafe = (int)f;
        }
    }

    void Save()
    {
        try
        {
            using (var k = Registry.LocalMachine.CreateSubKey(RegKey))
            {
                k.SetValue("Mode", (int)pick);
                k.SetValue("Failsafe", failsafe);
            }
        }
        catch (UnauthorizedAccessException) { } // only the service (SYSTEM) persists; a test run just forgets
        catch (System.Security.SecurityException) { }
    }
}

class FanService : ServiceBase
{
    readonly Controller ctl = new Controller();
    public FanService() { ServiceName = "FanPilot"; CanShutdown = true; }
    protected override void OnStart(string[] args) { ctl.Start(); }
    protected override void OnStop() { ctl.Stop(); }
    protected override void OnShutdown() { ctl.Stop(); }
}

static class Setup
{
    const string Name = "FanPilot", Driver = "TVICPORT";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Name);
    static readonly string Exe = Path.Combine(Dir, "FanPilot.exe");
    static readonly string Link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "FanPilot.lnk");

    static int Sc(string args)
    {
        using (var p = Process.Start(new ProcessStartInfo("sc.exe", args) { CreateNoWindow = true, UseShellExecute = false }))
        {
            p.WaitForExit();
            return p.ExitCode;
        }
    }

    // The service runs as SYSTEM, so its exe must live somewhere only admins can write (Program Files).
    public static void Install()
    {
        try
        {
            Sc("stop " + Name);
            // Close running dashboards so the new version takes over. Session 0 is the service: never kill it,
            // it hands the fan back to the BIOS as it stops.
            bool reopen = false;
            foreach (var p in Process.GetProcessesByName(Name))
                using (p)
                    if (p.Id != Process.GetCurrentProcess().Id && p.SessionId != 0)
                        try { p.Kill(); p.WaitForExit(3000); reopen = true; }
                        catch (Win32Exception) { } catch (InvalidOperationException) { } // already gone
            Directory.CreateDirectory(Dir);
            string self = Path.GetFullPath(Application.ExecutablePath);
            if (!self.Equals(Exe, StringComparison.OrdinalIgnoreCase))
                for (int i = 0; ; i++)
                {
                    try { File.Copy(self, Exe, true); break; }
                    catch (IOException)
                    {
                        if (i == 20) throw;
                        // A running exe (the tray app, or the service still exiting) can't be overwritten but can be renamed;
                        // the old process keeps running from the renamed file. The next install or uninstall cleans it up.
                        try { File.Delete(Exe + ".old"); File.Move(Exe, Exe + ".old"); }
                        catch (IOException) { } catch (UnauthorizedAccessException) { }
                        Thread.Sleep(500);
                    }
                }
            // Own copy of the driver and its DLL. Never overwritten: the driver file is locked while it's loaded.
            // Sysnative: we're 32-bit, and System32\drivers would send us to SysWOW64.
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows), sys = Path.Combine(Dir, "TVicPort64.sys"), dll = Path.Combine(Dir, "TVicPort.dll");
            if (!File.Exists(sys)) File.Copy(Path.Combine(win, @"Sysnative\drivers\TVicPort64.sys"), sys);
            if (!File.Exists(dll)) File.Copy(Path.Combine(win, @"System\TVicPort.dll"), dll);
            // The DLL starts the service called TVICPORT. Left alone it registers a 32-bit TVICPORT.SYS that doesn't exist here.
            string drv = Driver + " type= kernel start= demand binPath= \"" + sys + "\"";
            if (Sc("create " + drv) == 1073) Sc("config " + drv);

            string cfg = Name + " binPath= \"\\\"" + Exe + "\\\" --service\" start= auto DisplayName= \"FanPilot fan control\"";
            if (Sc("create " + cfg) == 1073) Sc("config " + cfg); // 1073: already installed
            Sc("description " + Name + " \"ThinkPad fan control. Hands the fan back to the BIOS when stopped.\"");
            Sc("failure " + Name + " reset= 86400 actions= restart/5000/restart/5000/restart/5000");
            int rc = Sc("start " + Driver);
            if (rc == 0 || rc == 1056) rc = Sc("start " + Name); // 1056: already running

            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic lnk = shell.CreateShortcut(Link);
            lnk.TargetPath = Exe;
            lnk.WorkingDirectory = Dir;
            lnk.IconLocation = Exe + ",0";
            lnk.Description = "ThinkPad fan control";
            lnk.Save();
            if (reopen) Process.Start("explorer.exe", "\"" + Exe + "\""); // via Explorer so it runs as the user, not elevated

            MessageBox.Show(rc == 0
                ? "FanPilot is installed and running. It starts automatically with Windows.\n\nOpen the dashboard from the FanPilot shortcut on your desktop."
                : "Installed, but the service didn't start (sc error " + rc + ").", "FanPilot");
        }
        catch (Exception e) { MessageBox.Show("Install failed:\n" + e.Message, "FanPilot", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    public static void Uninstall()
    {
        Sc("stop " + Name); // the service hands the fan back to the BIOS as it stops
        Sc("delete " + Name);
        Sc("stop " + Driver); // its file goes away with our folder
        Sc("delete " + Driver);
        File.Delete(Link);
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue(Name, false);
        Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\FanPilot", false);
        MessageBox.Show("FanPilot is removed. The fan is back under BIOS control.", "FanPilot");
        // An exe can't delete itself: let cmd remove the folder once we and the dashboard have exited.
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"" + Dir + "\"") { CreateNoWindow = true, UseShellExecute = false });
    }
}

static class Art
{
    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // The app icon: four swept fan blades on a blue-teal tile. Also used to generate FanPilot.ico.
    public static void Logo(Graphics g, RectangleF r)
    {
        var mode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = r.Width;
        using (var tile = Round(r, s * 0.25f))
        using (var br = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y - 1, s + 2, s + 2), Color.FromArgb(76, 141, 255), Color.FromArgb(45, 212, 191), 45f))
            g.FillPath(br, tile);
        var state = g.Save();
        g.TranslateTransform(r.X + s / 2, r.Y + s / 2);
        using (var blade = new GraphicsPath())
        using (var white = new SolidBrush(Color.FromArgb(245, 255, 255, 255)))
        {
            blade.AddBezier(0, 0, -s * 0.20f, -s * 0.06f, -s * 0.17f, -s * 0.34f, s * 0.05f, -s * 0.36f);
            blade.AddBezier(s * 0.05f, -s * 0.36f, s * 0.17f, -s * 0.30f, s * 0.12f, -s * 0.10f, 0, 0);
            for (int i = 0; i < 4; i++) { g.FillPath(white, blade); g.RotateTransform(90); }
            g.FillEllipse(white, -s * 0.10f, -s * 0.10f, s * 0.20f, s * 0.20f);
        }
        using (var hub = new SolidBrush(Color.FromArgb(60, 170, 230)))
            g.FillEllipse(hub, -s * 0.045f, -s * 0.045f, s * 0.09f, s * 0.09f);
        g.Restore(state);
        g.SmoothingMode = mode;
    }
}

class MainForm : Form
{
    static Color C(int rgb) { return Color.FromArgb(255, Color.FromArgb(rgb)); }
    static readonly Color Bg = C(0x111115), Surface = C(0x1A1A20), Stroke = C(0x2A2A33), Fg = C(0xEDEDF2), Dim = C(0x8B8B99),
        Faint = C(0x5E5E6A), Accent = C(0x4C8DFF), Teal = C(0x2DD4BF), Cool = C(0x46C896), Warm = C(0xF5A623), Hot = C(0xF0505A);
    static readonly int[] Modes = { EC.AUTO, 0, 1, 2, 3, 4, 5, 6, 7, EC.MAX };
    const int W = 480, M = 20, TitleH = 44;
    internal const string PrefsKey = @"Software\FanPilot";
    const StringAlignment Near = StringAlignment.Near, Center = StringAlignment.Center, Far = StringAlignment.Far;

    static Font F(float px, string family = "Segoe UI") { return new Font(family, px, GraphicsUnit.Pixel); }
    readonly Font fTitle = F(12.5f, "Segoe UI Semibold"), fGlyph = F(10f, "Segoe MDL2 Assets"), fModel = F(21f, "Segoe UI Semibold"),
        fBody = F(12.5f), fSmall = F(11.5f), fStrong = F(11f, "Segoe UI Semibold"), fRing = F(28f, "Segoe UI Semibold"),
        fTile = F(19f, "Segoe UI Semibold"), fSeg = F(13f, "Segoe UI Semibold");
    static readonly StringFormat SF = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip };

    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 2000 };
    readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
    readonly List<KeyValuePair<string, int>> sensors = new List<KeyValuePair<string, int>>();
    readonly List<int> histT = new List<int>(), histR = new List<int>();
    readonly string model, cpuName;
    readonly float k;
    bool online, rival, startHidden, exiting, hinted, trayAtLogin, tripped, pinned, saverBusy;
    bool saverOn = Saver.On;
    Widget widget;
    int fan = -1, pick = EC.AUTO, cpuMax = -1, boost = -1, failsafe = 85, rpm = -1, maxT = -1, cpuT = -1, load = -1, rpmScale = 3000;
    long lastIdle, lastTotal;
    string msg = "", power = "", iconKey;
    PointF mouse = new PointF(-1, -1);
    IntPtr iconHandle;

    [StructLayout(LayoutKind.Sequential)] struct Margins { public int L, R, T, B; }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public MainForm(bool hidden)
    {
        startHidden = hidden;
        k = DeviceDpi / 96f;
        const string bios = @"HARDWARE\DESCRIPTION\System\BIOS";
        model = Reg(bios, "SystemVersion") ?? Reg(bios, "SystemProductName") ?? Environment.MachineName;
        cpuName = Regex.Replace(Regex.Replace(Reg(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString") ?? "", @"\((R|TM|C)\)", ""), @"\s+", " ").Trim();
        using (var key = Registry.CurrentUser.OpenSubKey(Setup.RunKey)) trayAtLogin = key != null && key.GetValue("FanPilot") != null;

        Text = "FanPilot";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg;
        KeyPreview = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        ClientSize = new Size((int)(W * k), (int)(700 * k));
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (ArgumentException) { }

        var menu = new ContextMenuStrip();
        foreach (int m in Modes)
        {
            var item = new ToolStripMenuItem(m == EC.AUTO ? "Auto (BIOS)" : m == EC.MAX ? "Max" : "Level " + m) { Tag = m };
            item.Click += (s, e) => Send("mode " + m);
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open FanPilot", null, (s, e) => ShowFromTray());
        var pinItem = new ToolStripMenuItem("Pin stats to desktop", null, (s, e) => SetPinned(!pinned));
        menu.Items.Add(pinItem);
        menu.Items.Add("Uninstall service...", null, (s, e) => { if (RunElevated("--uninstall")) { exiting = true; Close(); } });
        menu.Items.Add("Exit (the service keeps running)", null, (s, e) => { exiting = true; Close(); });
        menu.Opening += (s, e) =>
        {
            pinItem.Checked = pinned;
            foreach (var it in menu.Items.OfType<ToolStripMenuItem>())
                if (it.Tag is int) { it.Checked = online && (int)it.Tag == pick; it.Enabled = online; }
        };
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        tray.Visible = true;

        using (var rk = Registry.CurrentUser.OpenSubKey(PrefsKey)) pinned = rk != null && rk.GetValue("Pinned") as int? == 1;
        if (saverOn) Saver.Apply(); // picks up settings a newer version added
        timer.Tick += (s, e) => Poll();
        timer.Start();
        Poll();
    }

    static string Reg(string path, string name)
    {
        using (var key = Registry.LocalMachine.OpenSubKey(path))
            return key == null ? null : key.GetValue(name) as string;
    }

    // ---- data ----

    void Poll()
    {
        Apply(Controller.Ask("status"));
        long idle, kern, user;
        if (GetSystemTimes(out idle, out kern, out user))
        {
            long total = kern + user; // kernel time includes idle time
            if (lastTotal != 0 && total > lastTotal) load = (int)Math.Round(100 * (1 - (idle - lastIdle) / (double)(total - lastTotal)));
            lastIdle = idle; lastTotal = total;
        }
        var ps = SystemInformation.PowerStatus;
        power = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0 ? "" :
            string.Format("battery {0:0}%{1}", ps.BatteryLifePercent * 100, ps.PowerLineStatus == PowerLineStatus.Online ? ", plugged in" : "");
        var procs = Process.GetProcessesByName("TPFanControl");
        rival = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        ReadCpu();
        if (pinned && widget != null && !widget.IsHandleCreated) { widget.Dispose(); widget = null; } // Explorer restarted and took its owned windows along
        if (pinned) ShowWidget();
    }

    void Send(string cmd) { Apply(Controller.Ask(cmd)); }

    void Apply(string s)
    {
        online = s != null;
        if (online) Parse(s);
        UpdateTray();
        Invalidate();
        if (widget != null) widget.Invalidate();
    }

    void Parse(string s)
    {
        foreach (var line in s.Split('\n'))
        {
            int eq = line.IndexOf('='), v;
            if (eq < 0) continue;
            string key = line.Substring(0, eq), val = line.Substring(eq + 1);
            if (key == "temps" || key == "hist")
            {
                if (key == "temps") sensors.Clear(); else { histT.Clear(); histR.Clear(); }
                foreach (var item in val.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = item.Split(':');
                    int a, b;
                    if (p.Length != 2 || !int.TryParse(p[1], out b)) continue;
                    if (key == "temps") sensors.Add(new KeyValuePair<string, int>(p[0] == "78" ? "CPU" : "EC " + p[0], b));
                    else if (int.TryParse(p[0], out a)) { histT.Add(a); histR.Add(b); }
                }
            }
            else if (key == "msg") msg = val;
            else if (int.TryParse(val, out v))
            {
                if (key == "fan") fan = v;
                if (key == "pick") pick = v;
                if (key == "tripped") tripped = v == 1;
                if (key == "failsafe") failsafe = v;
                if (key == "rpm") rpm = v;
            }
        }
        maxT = sensors.Count == 0 ? -1 : sensors.Max(x => x.Value);
        cpuT = sensors.Where(x => x.Key == "CPU").Select(x => x.Value).DefaultIfEmpty(maxT).First();
        int topR = Math.Max(rpm, histR.Count == 0 ? 0 : histR.Max());
        rpmScale = Math.Max(3000, (topR + 499) / 500 * 500);
    }

    // ---- actions ----

    bool RunElevated(string args)
    {
        try
        {
            using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, args) { Verb = "runas", UseShellExecute = true }))
                p.WaitForExit();
            Poll();
            return true;
        }
        catch (Win32Exception) { return false; } // UAC prompt declined
    }

    void ReadCpu()
    {
        cpuMax = Power.Get(Power.MaxState);
        boost = Power.Get(Power.Boost);
        Invalidate();
    }

    void ToggleBoost()
    {
        if (boost > 0)
        {
            Pref("BoostOn", boost); // Windows' own value, to restore later
            Power.Set(Power.Boost, 0);
        }
        else
            using (var rk = Registry.CurrentUser.OpenSubKey(PrefsKey))
            {
                object v = rk == null ? null : rk.GetValue("BoostOn");
                Power.Set(Power.Boost, v is int && (int)v >= 1 && (int)v <= 6 ? (int)v : 2); // 2 = Windows' default "aggressive"
            }
        ReadCpu();
    }

    void SetCpuMax(int v)
    {
        if (v >= 30 && v <= 100) Power.Set(Power.MaxState, v);
        ReadCpu();
    }

    void ToggleTrayAtLogin()
    {
        trayAtLogin = !trayAtLogin;
        using (var key = Registry.CurrentUser.CreateSubKey(Setup.RunKey))
            if (trayAtLogin) key.SetValue("FanPilot", "\"" + Application.ExecutablePath + "\" --tray");
            else key.DeleteValue("FanPilot", false);
        Invalidate();
    }

    internal static void Pref(string name, int value)
    {
        using (var rk = Registry.CurrentUser.CreateSubKey(PrefsKey)) rk.SetValue(name, value);
    }

    void SetPinned(bool on)
    {
        pinned = on;
        Pref("Pinned", on ? 1 : 0);
        if (on && !trayAtLogin) ToggleTrayAtLogin(); // the widget lives in this tray app, so the app has to start at login too
        if (on) ShowWidget();
        else if (widget != null) widget.Close();
        Invalidate();
    }

    // ---- battery mode ----

    async void ToggleSaver()
    {
        if (saverBusy) return;
        saverBusy = true;
        try
        {
            if (saverOn)
            {
                foreach (var path in Saver.Restore())
                    if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)).Length == 0) // not already back (or still in the tray)
                        try { Process.Start(path); } catch (Win32Exception) { } // e.g. Store apps can't be started from their exe
            }
            else
            {
                if (widget != null) widget.Cursor = Cursors.WaitCursor;
                var apps = await Task.Run(() => Saver.HeavyApps(1500)); // measure without freezing the UI
                if (widget != null) widget.Cursor = Cursors.Default;
                var close = ConfirmSaver(apps);
                if (close == null) return;
                Saver.Apply();
                Saver.Closed(close);
                foreach (var a in close) Saver.Close(a);
            }
            saverOn = Saver.On;
            ReadCpu();
            if (widget != null) widget.Invalidate();
        }
        finally { saverBusy = false; }
    }

    // What battery mode changes, and which apps to close. Returns the apps to close, or null if cancelled.
    static List<Saver.App> ConfirmSaver(List<Saver.App> apps)
    {
        CheckedListBox list;
        using (var f = SaverDialog(apps, out list))
            return f.ShowDialog() == DialogResult.OK ? list.CheckedItems.Cast<Saver.App>().ToList() : null;
    }

    public static Form SaverDialog(List<Saver.App> apps, out CheckedListBox list)
    {
        const int Wd = 400;
        var f = new Form { Text = "Battery mode", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen, TopMost = true, BackColor = Bg, ForeColor = Fg,
            Font = new Font("Segoe UI", 9.5f), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(18) };
        {
            f.HandleCreated += (s, e) => Dwm(f.Handle, 20, 1); // dark title bar
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Location = new Point(18, 18) };
            flow.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(Wd, 0), Margin = new Padding(0, 0, 0, 12), Text =
                "While on battery:\n" +
                "  \u2022  Turbo boost off, CPU capped at 80%, efficient cores first\n" +
                "  \u2022  Windows Energy saver always on, screen at 50% brightness\n" +
                "  \u2022  Screen dims after 30 s, turns off after 1 min\n" +
                "  \u2022  Sleep after 2 min, no network while asleep\n" +
                "  \u2022  Graphics, video and Wi-Fi set for battery life\n\n" +
                "Plugged-in performance isn't changed, and settings you've made stricter are kept. " +
                "Turning battery mode off puts every setting back and reopens the apps it closed." });
            var hint = apps.Count == 0 ? "No open apps are using noticeable power right now."
                : "Close these apps too? Each closes like clicking X, so it can still ask you to save.";
            flow.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(Wd, 0), ForeColor = Dim, Margin = new Padding(0, 0, 0, 6), Text = hint });
            list = new CheckedListBox { CheckOnClick = true, BorderStyle = BorderStyle.None, BackColor = Surface, ForeColor = Fg, Width = Wd,
                IntegralHeight = false, Height = Math.Min(8, Math.Max(1, apps.Count)) * 22 + 8, Margin = new Padding(0, 0, 0, 14), Visible = apps.Count > 0 };
            foreach (var a in apps.Take(12)) list.Items.Add(a, a.Cpu >= 2); // the heavy ones start ticked
            flow.Controls.Add(list);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Width = Wd, AutoSize = true, Margin = Padding.Empty };
            var ok = new Button { Text = "Turn on battery mode", DialogResult = DialogResult.OK, FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White, AutoSize = true, Padding = new Padding(10, 3, 10, 3) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.Flat, BackColor = Surface, ForeColor = Fg, AutoSize = true, Padding = new Padding(10, 3, 10, 3) };
            ok.FlatAppearance.BorderSize = 0;
            cancel.FlatAppearance.BorderColor = Stroke;
            buttons.Controls.Add(ok);
            buttons.Controls.Add(cancel);
            flow.Controls.Add(buttons);
            f.Controls.Add(flow);
            f.AcceptButton = ok;
            f.CancelButton = cancel;
        }
        return f;
    }

    void ShowWidget()
    {
        if (widget != null) return;
        widget = new Widget(this);
        widget.FormClosed += (s, e) => { widget = null; if (e.CloseReason == CloseReason.UserClosing && !exiting && pinned) SetPinned(false); };
        widget.Show();
    }

    void CloseOrHide()
    {
        if (!trayAtLogin && !pinned) { exiting = true; Close(); return; }
        Hide();
        if (!hinted)
        {
            hinted = true;
            tray.ShowBalloonTip(3000, "FanPilot", "Still in the tray. The service controls the fan either way.", ToolTipIcon.Info);
        }
    }

    void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    // ---- painting (everything is drawn in 96-dpi units and scaled by k) ----

    Color TempColor(int t) { return t < 0 ? Dim : t >= failsafe - 5 ? Hot : t >= 70 ? Warm : Cool; }

    static float Frac(int v, int lo, int hi) { return v < 0 ? 0 : Math.Max(0, Math.Min(1, (v - lo) / (float)(hi - lo))); }

    static void Draw(Graphics g, string s, Font f, Color c, float x, float y, StringAlignment h = Near, StringAlignment v = Near)
    {
        SF.Alignment = h;
        SF.LineAlignment = v;
        using (var b = new SolidBrush(c)) g.DrawString(s, f, b, x, y, SF);
    }

    static void Fill(Graphics g, RectangleF r, float rad, Color c)
    {
        using (var path = Art.Round(r, rad))
        using (var b = new SolidBrush(c))
            g.FillPath(b, path);
    }

    static void Card(Graphics g, RectangleF r)
    {
        using (var path = Art.Round(r, 12))
        using (var b = new SolidBrush(Surface))
        using (var p = new Pen(Stroke))
        {
            g.FillPath(b, path);
            g.DrawPath(p, path);
        }
    }

    bool Hit(RectangleF r, Action a)
    {
        hits.Add(new KeyValuePair<RectangleF, Action>(r, a));
        return r.Contains(mouse);
    }

    int HitIndex(PointF p)
    {
        for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Key.Contains(p)) return i;
        return -1;
    }

    void TitleButton(Graphics g, RectangleF r, string glyph, bool close, Action a, Color? tint = null)
    {
        bool hov = Hit(r, a);
        if (hov) using (var b = new SolidBrush(close ? Color.FromArgb(196, 43, 28) : Color.FromArgb(22, 255, 255, 255))) g.FillRectangle(b, r);
        Draw(g, glyph, fGlyph, hov && close ? Color.White : tint ?? Dim, r.X + r.Width / 2, r.Y + r.Height / 2, Center, Center);
    }

    void Toggle(Graphics g, RectangleF row, string label, bool on, bool enabled, Action a)
    {
        if (enabled) Hit(row, a);
        Draw(g, label, fBody, enabled ? Fg : Faint, row.X, row.Y + row.Height / 2, Near, Center);
        var sw = new RectangleF(row.Right - 40, row.Y + row.Height / 2 - 11, 40, 22);
        Fill(g, sw, 11, on ? Accent : Stroke);
        using (var knob = new SolidBrush(enabled ? Color.White : Faint))
            g.FillEllipse(knob, on ? sw.Right - 19 : sw.X + 3, sw.Y + 3, 16, 16);
    }

    void Stepper(Graphics g, float x, float y, string value, Color c, Action<int> step)
    {
        foreach (int d in new[] { -1, 1 })
        {
            var r = new RectangleF(d < 0 ? x : x + 84, y, 28, 28);
            bool hov = Hit(r, () => step(d));
            Fill(g, r, 8, Color.FromArgb(hov ? 34 : 12, 255, 255, 255));
            Draw(g, d < 0 ? "−" : "+", fSeg, Fg, r.X + 14, r.Y + 14, Center, Center);
        }
        Draw(g, value, fSeg, c, x + 56, y + 14, Center, Center);
    }

    void Ring(Graphics g, float cx, float cy, float r, float frac, Color c, string big, string unit)
    {
        var rect = new RectangleF(cx - r, cy - r, 2 * r, 2 * r);
        using (var track = new Pen(Color.FromArgb(16, 255, 255, 255), 9) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(track, rect, 135, 270);
        if (frac > 0)
            using (var p = new Pen(c, 9) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(p, rect, 135, Math.Max(1, 270 * frac));
        Draw(g, big, fRing, Fg, cx, cy - 3, Center, Center);
        Draw(g, unit, fSmall, Dim, cx, cy + 22, Center, Center);
    }

    float Legend(Graphics g, float right, float y, Color c, string label)
    {
        float w = g.MeasureString(label, fSmall, PointF.Empty, SF).Width;
        Draw(g, label, fSmall, Dim, right, y, Far);
        using (var b = new SolidBrush(c)) g.FillEllipse(b, right - w - 12, y + 3, 7, 7);
        return right - w - 12;
    }

    static void Series(Graphics g, RectangleF plot, List<int> v, int lo, int hi, Color c, bool area)
    {
        float step = plot.Width / Controller.HistoryLen;
        var pts = new List<PointF>();
        for (int i = 0; i < v.Count; i++)
            if (v[i] >= 0) pts.Add(new PointF(plot.Right - (v.Count - 1 - i) * step, plot.Bottom - Frac(v[i], lo, hi) * plot.Height));
        if (pts.Count < 2) return;
        if (area)
            using (var path = new GraphicsPath())
            using (var br = new LinearGradientBrush(RectangleF.Inflate(plot, 0, 1), Color.FromArgb(70, c), Color.FromArgb(0, c), 90f))
            {
                path.AddLines(pts.ToArray());
                path.AddLine(pts[pts.Count - 1].X, plot.Bottom, pts[0].X, plot.Bottom);
                g.FillPath(br, path);
            }
        using (var pen = new Pen(c, area ? 2f : 1.5f) { LineJoin = LineJoin.Round })
            g.DrawLines(pen, pts.ToArray());
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias; // grid-fitting squashes letter spacing with typographic layout
        g.ScaleTransform(k, k);
        hits.Clear();

        // Title bar (drag anywhere on it that isn't a button)
        Art.Logo(g, new RectangleF(16, 12, 20, 20));
        Draw(g, "FanPilot", fTitle, Fg, 44, 22, Near, Center);
        TitleButton(g, new RectangleF(W - 138, 0, 46, TitleH), pinned ? "\uE841" : "\uE718", false, () => SetPinned(!pinned), pinned ? Accent : (Color?)null); // pin stats to desktop
        TitleButton(g, new RectangleF(W - 92, 0, 46, TitleH), "\uE921", false, () => WindowState = FormWindowState.Minimized);
        TitleButton(g, new RectangleF(W - 46, 0, 46, TitleH), "\uE8BB", true, CloseOrHide);

        // This machine
        float y = 58;
        Draw(g, model, fModel, Fg, M, y);
        Draw(g, cpuName + (power == "" ? "" : "  ·  " + power), fBody, Dim, M, y + 31);
        string pill = !online ? "OFFLINE" : tripped ? "FAILSAFE" : pick == EC.AUTO ? "AUTO" : pick == EC.MAX ? "MAX" : "LEVEL " + pick;
        float pw = g.MeasureString(pill, fStrong, PointF.Empty, SF).Width + 22;
        var pr = new RectangleF(W - M - pw, y + 3, pw, 24);
        Color pc = !online ? Warm : tripped ? Hot : Accent;
        Fill(g, pr, 12, Color.FromArgb(40, pc));
        Draw(g, pill, fStrong, pc, pr.X + pr.Width / 2, pr.Y + pr.Height / 2, Center, Center);

        // CPU and fan gauges
        y = 112;
        float cw = (W - 2 * M - 12) / 2f, ch = 156;
        var c1 = new RectangleF(M, y, cw, ch);
        var c2 = new RectangleF(M + cw + 12, y, cw, ch);
        Card(g, c1);
        Card(g, c2);
        Ring(g, c1.X + cw / 2, y + 70, 50, Frac(cpuT, 30, 100), TempColor(cpuT), cpuT < 0 ? "--" : cpuT + "°", "CPU");
        Draw(g, load < 0 ? "CPU load --" : "CPU load " + load + "%", fBody, Dim, c1.X + cw / 2, y + ch - 20, Center, Center);
        Ring(g, c2.X + cw / 2, y + 70, 50, Frac(rpm, 0, rpmScale), Accent, rpm < 0 ? "--" : rpm.ToString("N0"), "RPM");
        Draw(g, "fan " + EC.Describe(online ? fan : -1), fBody, Dim, c2.X + cw / 2, y + ch - 20, Center, Center);

        // 3-hour history: one 20-second peak per point, plus the live reading
        y += ch + 12;
        var gc = new RectangleF(M, y, W - 2 * M, 150);
        Card(g, gc);
        Draw(g, "Last 3 hours", fStrong, Dim, gc.X + 14, gc.Y + 13);
        float lx = Legend(g, gc.Right - 14, gc.Y + 12, Accent, "fan rpm");
        Legend(g, lx - 14, gc.Y + 12, Teal, "hottest °C");
        var plot = new RectangleF(gc.X + 38, gc.Y + 38, gc.Width - 52, gc.Height - 64);
        using (var grid = new Pen(Color.FromArgb(14, 255, 255, 255)))
            foreach (int t in new[] { 40, 60, 80 })
            {
                float gy = plot.Bottom - Frac(t, 30, 100) * plot.Height;
                g.DrawLine(grid, plot.Left, gy, plot.Right, gy);
                Draw(g, t + "°", fSmall, Faint, plot.Left - 8, gy, Far, Center);
            }
        float fy = plot.Bottom - Frac(failsafe, 30, 100) * plot.Height;
        using (var p = new Pen(Color.FromArgb(150, Hot)) { DashStyle = DashStyle.Dash })
            g.DrawLine(p, plot.Left, fy, plot.Right, fy);
        for (int h = 0; h <= 3; h++)
            Draw(g, h == 0 ? "now" : "-" + h + "h", fSmall, Faint, plot.Right - h * plot.Width / 3, plot.Bottom + 9, h == 0 ? Far : h == 3 ? Near : Center);
        Series(g, plot, new List<int>(histR) { online ? rpm : -1 }, 0, rpmScale, Accent, false);
        Series(g, plot, new List<int>(histT) { online ? maxT : -1 }, 30, 100, Teal, true);

        // Every sensor that reports
        y = gc.Bottom + 18;
        Draw(g, "SENSORS", fStrong, Faint, M, y);
        y += 20;
        float tw = (W - 2 * M - 3 * 8) / 4f, th = 54;
        for (int i = 0; i < sensors.Count; i++)
        {
            var r = new RectangleF(M + i % 4 * (tw + 8), y + i / 4 * (th + 8), tw, th);
            Card(g, r);
            Draw(g, sensors[i].Key, fSmall, Dim, r.X + 13, r.Y + 10);
            Draw(g, sensors[i].Value + "°", fTile, TempColor(sensors[i].Value), r.X + 13, r.Y + 26);
        }
        if (sensors.Count == 0) Draw(g, "No readings", fBody, Faint, M, y + 4);
        y += Math.Max(1, (sensors.Count + 3) / 4) * (th + 8) + 10;

        // CPU heat. These live in the Windows power plan, so they work with or without the service.
        Draw(g, "CPU", fStrong, Faint, M, y);
        Draw(g, "less heat = less fan", fSmall, Faint, W - M, y, Far);
        y += 20;
        float hw = (W - 2 * M - 12) / 2f;
        var cl = new RectangleF(M, y, hw, 50);
        var cr = new RectangleF(M + hw + 12, y, hw, 50);
        Card(g, cl);
        Card(g, cr);
        Toggle(g, RectangleF.Inflate(cl, -14, 0), "Turbo boost", boost > 0, boost >= 0, ToggleBoost);
        Draw(g, "Max speed", fBody, Fg, cr.X + 14, cr.Y + 25, Near, Center);
        Stepper(g, cr.Right - 14 - 112, cr.Y + 11, cpuMax < 0 ? "--" : cpuMax + "%", Fg, d => SetCpuMax(cpuMax + 5 * d));
        y += 50 + 18;

        // Fan control
        Draw(g, "FAN CONTROL", fStrong, Faint, M, y);
        Draw(g, "keys 0-7 · A · M", fSmall, Faint, W - M, y, Far);
        y += 20;
        var seg = new RectangleF(M, y, W - 2 * M, 46);
        Card(g, seg);
        float unit = (seg.Width - 8) / 11f, x = seg.X + 4;
        foreach (int m in Modes)
        {
            float sw = (m == EC.AUTO || m == EC.MAX ? 1.5f : 1f) * unit;
            var r = new RectangleF(x, seg.Y + 4, sw, seg.Height - 8);
            bool hov = Hit(r, () => Send("mode " + m)), sel = online && m == pick;
            if (sel) Fill(g, r, 8, Accent);
            else if (hov) Fill(g, r, 8, Color.FromArgb(18, 255, 255, 255));
            Draw(g, m == EC.AUTO ? "Auto" : m == EC.MAX ? "Max" : m.ToString(), fSeg, sel ? Color.White : online ? Fg : Faint,
                r.X + r.Width / 2, r.Y + r.Height / 2, Center, Center);
            x += sw;
        }
        y += seg.Height + 18;

        // Failsafe stepper and tray toggle
        Draw(g, "Failsafe", fBody, Fg, M, y + 14, Near, Center);
        Stepper(g, M + 64, y, failsafe + "°C", Hot, d => Send("failsafe " + (failsafe + d)));
        Toggle(g, new RectangleF(W - M - 170, y, 170, 28), "Tray icon at login", trayAtLogin, true, ToggleTrayAtLogin);
        y += 28 + 18;

        // Status line
        string line;
        if (!online) line = "The FanPilot service isn't running.";
        else if (rival) line = "TPFanControl is running and will fight FanPilot - exit it.";
        else line = msg;
        if (line != "")
        {
            Draw(g, "\uE7BA", fGlyph, Warm, M, y + 10, Near, Center);
            Draw(g, line, fSmall, Warm, M + 18, y + 10, Near, Center);
        }
        else Draw(g, "Runs as a Windows service - this window can be closed anytime.", fSmall, Faint, M, y + 10, Near, Center);
        if (!online)
        {
            var b = new RectangleF(W - M - 118, y - 3, 118, 26);
            bool hov = Hit(b, () => RunElevated("--install"));
            Fill(g, b, 13, hov ? Color.FromArgb(100, 160, 255) : Accent);
            Draw(g, "Install service", fStrong, Color.White, b.X + b.Width / 2, b.Y + b.Height / 2, Center, Center);
        }
        y += 20 + 16;

        int need = (int)Math.Ceiling(y * k); // grow or shrink to fit however many sensor rows there are
        if (need != ClientSize.Height) BeginInvoke((Action)(() => ClientSize = new Size(ClientSize.Width, need)));
    }

    void UpdateTray()
    {
        tray.Text = !online ? "FanPilot - service not running" : string.Format("FanPilot · {0} · {1} · fan {2}",
            maxT < 0 ? "--" : maxT + "°C", rpm < 0 ? "--" : rpm + " rpm", EC.Describe(fan));
        int t = online ? maxT : -1;
        Color c = TempColor(t);
        string text = t < 0 ? "?" : t.ToString();
        string key = text + c.ToArgb();
        if (key == iconKey) return;
        iconKey = key;
        int s = SystemInformation.SmallIconSize.Width;
        using (var bmp = new Bitmap(s, s))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Fill(g, new RectangleF(0, 0, s - 1, s - 1), s / 4f, c);
            using (var f = new Font("Segoe UI", s * (text.Length > 2 ? 0.5f : 0.66f), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = Center, LineAlignment = Center })
            using (var br = new SolidBrush(Bg))
                g.DrawString(text, f, br, new RectangleF(0, 1, s, s), sf);
            IntPtr h = bmp.GetHicon();
            tray.Icon = Icon.FromHandle(h);
            if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
            iconHandle = h;
        }
    }

    // ---- input ----

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = new PointF(e.X / k, e.Y / k);
        bool changed = HitIndex(p) != HitIndex(mouse);
        mouse = p;
        Cursor = HitIndex(p) >= 0 ? Cursors.Hand : Cursors.Default;
        if (changed) Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        mouse = new PointF(-1, -1);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        var p = new PointF(e.X / k, e.Y / k);
        if (e.Button == MouseButtons.Left && p.Y < TitleH && HitIndex(p) < 0)
        {
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN on HTCAPTION: native drag + snap
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        int i = HitIndex(new PointF(e.X / k, e.Y / k));
        if (e.Button == MouseButtons.Left && i >= 0) hits[i].Value();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var kc = e.KeyCode;
        if (kc >= Keys.D0 && kc <= Keys.D7) Send("mode " + (kc - Keys.D0));
        else if (kc >= Keys.NumPad0 && kc <= Keys.NumPad7) Send("mode " + (kc - Keys.NumPad0));
        else if (kc == Keys.A) Send("mode " + EC.AUTO);
        else if (kc == Keys.M) Send("mode " + EC.MAX);
        else if (kc == Keys.Escape) CloseOrHide();
    }

    // ---- window plumbing ----

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= 0x20000 | 0x80000; // WS_MINIMIZEBOX | WS_SYSMENU: taskbar click minimizes, Alt+Space menu
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Frame(Handle);
    }

    static void Frame(IntPtr h)
    {
        Dwm(h, 2, 2);  // DWMWA_NCRENDERING_POLICY = enabled: a borderless window still gets the system shadow
        var m = new Margins { L = 1, R = 1, T = 1, B = 1 };
        DwmExtendFrameIntoClientArea(h, ref m);
        Dwm(h, 33, 2); // DWMWA_WINDOW_CORNER_PREFERENCE = round (Windows 11)
        Dwm(h, 34, ColorTranslator.ToWin32(Stroke)); // DWMWA_BORDER_COLOR
        Dwm(h, 20, 1); // DWMWA_USE_IMMERSIVE_DARK_MODE for the system menu
    }

    static void Dwm(IntPtr h, int attr, int value) { DwmSetWindowAttribute(h, attr, ref value, 4); }

    protected override void SetVisibleCore(bool value)
    {
        if (startHidden) { startHidden = false; value = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !exiting && (trayAtLogin || pinned)) { e.Cancel = true; CloseOrHide(); return; }
        timer.Stop();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); tray.Dispose(); }
        base.Dispose(disposing);
    }

    // ---- desktop widget: quick stats on the desktop, under other windows, out of the taskbar and Alt+Tab ----

    public class Widget : Form
    {
        const int WW = 260, WH = 446;
        const float L = 16, R = WW - 16;
        static readonly string[] PingHosts = { "8.8.8.8", "1.1.1.1", "google.com" }; // some networks block the first two
        readonly MainForm m;
        float k; // scale, from Place()
        readonly ToolStripMenuItem onTop = new ToolStripMenuItem("Keep above other windows");
        RectangleF saverBtn;
        PointF mouse = new PointF(-1, -1);
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 2000 };
        readonly int[] pingMs = PingHosts.Select(h => -2).ToArray(); // -2 = not checked yet, -1 = no reply
        readonly bool[] pinging = new bool[PingHosts.Length];
        DateTime nextPing;
        readonly List<Tuple<string, long, long>> disks = new List<Tuple<string, long, long>>(); // name, used, total bytes
        ulong ramUsed, ramTotal;
        float batPct = -1; // -1 = no battery
        string batText = "";
        string lastNetId;
        readonly List<string[]> nets = new List<string[]>(); // label, value, "1" if it carries the internet traffic
        List<string[]> vms = new List<string[]>(); // from Vms()
        bool vmsBusy;
        DateTime nextVms;
        double rx = -1, tx = -1;
        long lastRx, lastTx;
        DateTime lastNetAt;

        [StructLayout(LayoutKind.Sequential)] class MemStatus { public uint len = 64, load; public ulong total, avail, pageTotal, pageAvail, virtTotal, virtAvail, extAvail; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MemStatus s);

        [StructLayout(LayoutKind.Sequential)] struct WindowPos { public IntPtr hwnd, after; public int x, y, cx, cy, flags; }
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern IntPtr SetWindowLong(IntPtr h, int index, IntPtr value);

        public Widget(MainForm owner)
        {
            m = owner;
            Text = "FanPilot stats";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            MinimizeBox = MaximizeBox = ControlBox = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Bg;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Bounds = Place(Screen.PrimaryScreen.WorkingArea, m.k, WH, out k);
            using (var rk = Registry.CurrentUser.OpenSubKey(PrefsKey))
                if (rk != null) onTop.Checked = TopMost = rk.GetValue("WidgetOnTop") as int? == 1;
            onTop.Click += (s, e) => { onTop.Checked = !onTop.Checked; TopMost = onTop.Checked; Pref("WidgetOnTop", TopMost ? 1 : 0); };
            ContextMenuStrip = new ContextMenuStrip();
            ContextMenuStrip.Items.AddRange(new ToolStripItem[] {
                new ToolStripMenuItem("Open FanPilot", null, (s, e) => m.ShowFromTray()),
                onTop,
                new ToolStripMenuItem("Unpin from desktop", null, (s, e) => m.SetPinned(false)) });
            timer.Tick += (s, e) => { Sample(); Invalidate(); };
            timer.Start();
            Sample();
        }

        // Top-right corner, the same share of the height on every screen (1200 px, the laptop's own, = 100%). Never smaller
        // than Windows' display scaling asks for, unless that wouldn't fit. dpi and scale: 1 = 100%; content: unscaled height.
        public static Rectangle Place(Rectangle screen, float dpi, float content, out float scale)
        {
            const int Gap = 24;
            scale = Math.Min(Math.Max(dpi, screen.Height / 1200f), screen.Height / (content + 2 * Gap));
            int w = (int)(WW * scale), gap = (int)(Gap * scale);
            return new Rectangle(screen.Right - w - gap, screen.Top + gap, w, (int)Math.Ceiling(content * scale));
        }

        // ---- stats (fan and CPU come from the dashboard's own poll) ----

        void Sample()
        {
            var mem = new MemStatus();
            if (GlobalMemoryStatusEx(mem)) { ramTotal = mem.total; ramUsed = mem.total - mem.avail; }

            var ps = SystemInformation.PowerStatus;
            batPct = (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0 || ps.BatteryLifePercent > 1 ? -1 : ps.BatteryLifePercent;
            batText = ps.PowerLineStatus == PowerLineStatus.Online ? ((ps.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0 ? "charging" : "plugged in")
                : TimeLeft(ps.BatteryLifeRemaining); // Windows only estimates time left while discharging

            disks.Clear();
            foreach (var d in DriveInfo.GetDrives())
                try { if (d.DriveType == DriveType.Fixed && d.IsReady && d.TotalSize > 0) disks.Add(Tuple.Create(d.Name.TrimEnd('\\'), d.TotalSize - d.TotalFreeSpace, d.TotalSize)); }
                catch (IOException) { } catch (UnauthorizedAccessException) { } // drive went away mid-read

            // The interface with the default route; real Wi-Fi/Ethernet wins over virtual adapters.
            var all = NetworkInterface.GetAllNetworkInterfaces();
            var ni = all
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel
                    && n.GetIPProperties().GatewayAddresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.Equals(IPAddress.Any)))
                .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1)
                .FirstOrDefault();
            if ((ni == null ? null : ni.Id) != lastNetId) nextPing = DateTime.MinValue; // new network (or just signed in): check now
            if (ni == null) { lastNetId = null; rx = tx = -1; }
            else
            {
                var st = ni.GetIPStatistics();
                var now = DateTime.UtcNow;
                double sec = (now - lastNetAt).TotalSeconds;
                if (ni.Id == lastNetId && sec > 0.5) { rx = Math.Max(0, (st.BytesReceived - lastRx) / sec); tx = Math.Max(0, (st.BytesSent - lastTx) / sec); }
                else if (ni.Id != lastNetId) rx = tx = -1;
                lastNetId = ni.Id; lastRx = st.BytesReceived; lastTx = st.BytesSent; lastNetAt = now;
            }

            // One row per Wi-Fi / LAN card. A card bridged into a Hyper-V switch has no IP of its own:
            // the IP sits on the virtual adapter that shares its MAC address.
            nets.Clear();
            var cards = Cards().OrderBy(c => c.Wifi ? 0 : 1).ToList();
            foreach (var c in cards)
            {
                string label = c.Wifi ? "WI-FI" : "LAN", value = "not connected";
                bool active = false;
                if (c.Connected)
                {
                    var mac = new PhysicalAddress(c.Mac);
                    var carrier = all.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && n.GetPhysicalAddress().Equals(mac) && IPv4(n) != null);
                    value = (carrier == null ? "no IP" : IPv4(carrier)) + (c.Speed > 0 ? "  ·  " + Link(c.Speed) : "");
                    active = carrier != null && ni != null && carrier.Id == ni.Id;
                }
                if (cards.Count(x => x.Wifi == c.Wifi) > 1) label = c.Name.ToUpper(); // e.g. laptop port + dock: use their names
                nets.Add(new[] { label, value, active ? "1" : "" });
            }

            if (DateTime.UtcNow >= nextPing)
            {
                nextPing = DateTime.UtcNow + PingWait(pingMs);
                for (int i = 0; i < PingHosts.Length; i++) PingHost(i);
            }
            if (DateTime.UtcNow >= nextVms && !vmsBusy) SampleVms();
        }

        async void SampleVms()
        {
            vmsBusy = true;
            vms = await Task.Run(() => Vms());
            nextVms = DateTime.UtcNow.AddSeconds(30);
            vmsBusy = false;
            if (!IsDisposed) Invalidate();
        }

        // WSL and Hyper-V as rows: name, status, "1" if running or "h" for a section heading. Only looks: never starts
        // a distro or keeps one awake. Slow (WMI), so not on the UI thread.
        public static List<string[]> Vms()
        {
            var rows = new List<string[]>();

            var distros = new List<string>();
            using (var lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss"))
                foreach (var id in lxss == null ? new string[0] : lxss.GetSubKeyNames())
                    using (var d = lxss.OpenSubKey(id))
                        if (d != null && d.GetValue("DistributionName") is string) distros.Add((string)d.GetValue("DistributionName"));
            // All distros share one VM, and Windows only records when that VM started, not each distro.
            // shortcut: WSL 1 distros have no VM and always show as stopped, list them separately if you ever use one
            var vm = Wmi(@"root\cimv2", "SELECT CreationDate FROM Win32_Process WHERE Name = 'vmmemWSL'");
            bool on = vm != null && vm.Count > 0;
            rows.Add(new[] { "WSL", distros.Count == 0 ? "no distros" : !on ? "not running"
                : "up " + Span((long)(DateTime.Now - ManagementDateTimeConverter.ToDateTime((string)vm[0]["CreationDate"])).TotalSeconds), "h" });
            var running = on ? RunningDistros() : new string[0];
            foreach (var d in distros.OrderBy(d => d))
            {
                bool up = running != null && running.Contains(d, StringComparer.OrdinalIgnoreCase);
                rows.Add(new[] { d, running == null ? "unknown" : up ? "running" : "stopped", up ? "1" : "" });
            }

            // The host itself is in this list too (its Name isn't a GUID); without it we weren't allowed to look.
            var hv = Wmi(@"root\virtualization\v2", "SELECT Name, ElementName, EnabledState, OnTimeInMilliseconds FROM Msvm_ComputerSystem");
            Guid g;
            var guests = hv == null ? null : hv.Where(o => Guid.TryParse((string)o["Name"], out g)).OrderBy(o => (string)o["ElementName"]).ToList();
            rows.Add(new[] { "HYPER-V", hv == null || hv.Count == 0 ? "not available" : guests.Count == 0 ? "no VMs" : "", "h" });
            foreach (var o in guests ?? new List<ManagementBaseObject>())
            {
                int state = Convert.ToInt32(o["EnabledState"]);
                rows.Add(new[] { (string)o["ElementName"], VmState(state, Convert.ToInt64(o["OnTimeInMilliseconds"]) / 1000), state == 2 ? "1" : "" });
            }
            return rows;
        }

        static List<ManagementBaseObject> Wmi(string scope, string query) // null = no such namespace or no access
        {
            try { using (var s = new ManagementObjectSearcher(scope, query)) using (var r = s.Get()) return r.Cast<ManagementBaseObject>().ToList(); }
            catch (ManagementException) { return null; } catch (UnauthorizedAccessException) { return null; } catch (COMException) { return null; }
        }

        static string[] RunningDistros() // null = WSL didn't answer
        {
            // Sysnative: we're 32-bit, and wsl.exe only exists in the real System32.
            var si = new ProcessStartInfo(Environment.ExpandEnvironmentVariables(@"%WINDIR%\Sysnative\wsl.exe"), "--list --running --quiet")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
            si.EnvironmentVariables["WSL_UTF8"] = "1";
            try
            {
                using (var p = Process.Start(si))
                {
                    if (!p.WaitForExit(5000)) { p.Kill(); return null; }
                    return p.StandardOutput.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToArray();
                }
            }
            catch (Win32Exception) { return null; }
            catch (InvalidOperationException) { return null; } // exited just as we gave up on it
        }

        public static string VmState(int state, long upSec) // Msvm_ComputerSystem.EnabledState
        {
            switch (state)
            {
                case 2: return "up " + Span(upSec);
                case 3: return "off";
                case 4: case 32774: return "stopping";
                case 6: case 32769: return "saved";
                case 9: case 32768: return "paused";
                case 10: case 32770: return "starting";
                default: return "state " + state;
            }
        }

        // All failing = just woke up or still connecting: look again soon. Some failing = this network blocks them: no hurry.
        public static TimeSpan PingWait(int[] ms)
        {
            return ms.All(v => v == -1) ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(10);
        }

        async void PingHost(int i)
        {
            if (pinging[i]) return; // previous one still waiting
            pinging[i] = true;
            try
            {
                using (var p = new Ping())
                {
                    var r = await p.SendPingAsync(PingHosts[i], 1500);
                    pingMs[i] = r.Status == IPStatus.Success ? (int)r.RoundtripTime : -1;
                }
            }
            catch (PingException) { pingMs[i] = -1; } // no network at all
            finally { pinging[i] = false; }
            nextPing = DateTime.UtcNow + PingWait(pingMs);
            if (!IsDisposed) Invalidate();
        }

        public class Card { public string Name; public bool Wifi, Connected; public byte[] Mac; public long Speed; }

        [DllImport("iphlpapi.dll")] static extern int GetIfTable2(out IntPtr table);
        [DllImport("iphlpapi.dll")] static extern void FreeMibTable(IntPtr table);

        // Real Wi-Fi / Ethernet hardware from the OS interface table. .NET only lists adapters with an IP stack,
        // and a card bridged into Hyper-V has none. Offsets are MIB_IF_ROW2's from netioapi.h (1352 bytes a row).
        public static List<Card> Cards()
        {
            var list = new List<Card>();
            IntPtr t;
            if (GetIfTable2(out t) != 0) return list;
            try
            {
                int count = Marshal.ReadInt32(t);
                for (int i = 0; i < count; i++)
                {
                    IntPtr r = t + 8 + i * 1352;
                    int type = Marshal.ReadInt32(r, 1128);   // 6 = Ethernet, 71 = 802.11
                    byte flags = Marshal.ReadByte(r, 1152);  // bit 0 hardware, bit 1 filter, bit 2 connector present
                    if ((flags & 7) != 5 || (type != 6 && type != 71) || Marshal.ReadInt32(r, 1156) == 6) continue; // oper status 6 = not present
                    var mac = new byte[Math.Min(32, Marshal.ReadInt32(r, 1056))];
                    Marshal.Copy(r + 1060, mac, 0, mac.Length);
                    list.Add(new Card { Name = Marshal.PtrToStringUni(r + 28), Wifi = type == 71, Mac = mac,
                        Connected = Marshal.ReadInt32(r, 1164) == 1, Speed = Marshal.ReadInt64(r, 1200) }); // media connected, receive link speed
                }
            }
            finally { FreeMibTable(t); }
            return list;
        }

        static string IPv4(NetworkInterface n)
        {
            var a = n.GetIPProperties().UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
            return a == null ? null : a.Address.ToString();
        }

        public static string Rate(double bytesPerSec)
        {
            return bytesPerSec < 0 ? "--" : bytesPerSec >= 1 << 20 ? string.Format("{0:0.0} MB/s", bytesPerSec / (1 << 20)) : string.Format("{0:0} KB/s", bytesPerSec / 1024);
        }

        public static string Link(long bitsPerSec)
        {
            return bitsPerSec >= 1000000000 ? string.Format("{0:0.#} Gbps", bitsPerSec / 1e9) : string.Format("{0:0} Mbps", bitsPerSec / 1e6);
        }

        public static string TimeLeft(int seconds)
        {
            if (seconds < 0) return "estimating...";
            return Span(seconds) + " left";
        }

        public static string Span(long sec)
        {
            long d = sec / 86400, h = sec % 86400 / 3600, min = sec % 3600 / 60;
            return d > 0 ? d + "d " + h + "h" : h > 0 ? h + "h " + min + "m" : min + "m";
        }

        static string Gb(double bytes)
        {
            double gb = bytes / (1 << 30);
            return gb >= 100 ? gb.ToString("0") : gb.ToString("0.0");
        }

        // label + percent, a value on the right, and a thin bar underneath
        void Bar(Graphics g, ref float y, string label, float frac, string value, Color c)
        {
            Draw(g, label, m.fStrong, Faint, L, y);
            if (frac >= 0) Draw(g, (int)Math.Round(frac * 100) + "%", m.fStrong, Dim, L + g.MeasureString(label, m.fStrong, PointF.Empty, SF).Width + 6, y);
            Draw(g, value, m.fSmall, Fg, R, y, Far);
            var track = new RectangleF(L, y + 19, R - L, 4);
            Fill(g, track, 2, Color.FromArgb(16, 255, 255, 255));
            if (frac > 0) Fill(g, new RectangleF(L, track.Y, Math.Max(4, track.Width * Math.Min(1, frac)), 4), 2, c);
            y += 34;
        }

        void Usage(Graphics g, ref float y, string label, double used, double total) // fuller = worse
        {
            float frac = total > 0 ? (float)(used / total) : -1;
            Bar(g, ref y, label, frac, total > 0 ? Gb(used) + " / " + Gb(total) + " GB" : "--", frac >= 0.95f ? Hot : frac >= 0.85f ? Warm : Accent);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: no taskbar button, not in Alt+Tab
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Frame(Handle);
        }

        protected override void OnShown(EventArgs e) // not OnHandleCreated: WinForms sets its own hidden owner after that
        {
            base.OnShown(e);
            SetWindowLong(Handle, -8, GetShellWindow()); // GWL_HWNDPARENT: owned by the desktop, so Win+D leaves it up
        }

        protected override void WndProc(ref Message msg)
        {
            if (msg.Msg == 0x46 && !onTop.Checked) // WM_WINDOWPOSCHANGING: whatever tries to raise it, keep it at the bottom
            {
                var wp = (WindowPos)Marshal.PtrToStructure(msg.LParam, typeof(WindowPos));
                if ((wp.flags & 0x4) == 0) { wp.after = (IntPtr)1; Marshal.StructureToPtr(wp, msg.LParam, false); } // no SWP_NOZORDER -> HWND_BOTTOM
            }
            base.WndProc(ref msg);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e) // fixed in place: no dragging
        {
            if (e.Button == MouseButtons.Left && !saverBtn.Contains(mouse)) m.ShowFromTray();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && saverBtn.Contains(new PointF(e.X / k, e.Y / k))) m.ToggleSaver();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var p = new PointF(e.X / k, e.Y / k);
            bool changed = saverBtn.Contains(p) != saverBtn.Contains(mouse);
            mouse = p;
            if (changed) { Cursor = saverBtn.Contains(p) ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            mouse = new PointF(-1, -1);
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.ScaleTransform(k, k);
            bool on = m.online;
            const float Mid = WW / 2f + 4;

            Draw(g, "CPU", m.fStrong, Faint, L, 14);
            Draw(g, on && m.cpuT >= 0 ? m.cpuT + "°" : "--", m.fRing, m.TempColor(on ? m.cpuT : -1), L - 2, 28);
            Draw(g, ("Fan · " + (on ? EC.Describe(m.fan) : "--")).ToUpper(), m.fStrong, Faint, Mid, 14);
            string rpm = on && m.rpm >= 0 ? string.Format("{0:N0}", m.rpm) : "--";
            Draw(g, rpm, m.fRing, Fg, Mid - 2, 28);
            if (rpm != "--") Draw(g, "rpm", m.fSmall, Dim, Mid + g.MeasureString(rpm, m.fRing, PointF.Empty, SF).Width + 2, 47);

            // last 3 hours, same colors as the dashboard graph
            var plot = new RectangleF(L, 76, R - L, 22);
            using (var base_ = new Pen(Color.FromArgb(20, 255, 255, 255))) g.DrawLine(base_, plot.Left, plot.Bottom, plot.Right, plot.Bottom);
            Series(g, plot, new List<int>(m.histR) { on ? m.rpm : -1 }, 0, m.rpmScale, Accent, false);
            Series(g, plot, new List<int>(m.histT) { on ? m.maxT : -1 }, 30, 100, Teal, true);

            string warn = !on ? "Service not running" : m.tripped ? "Failsafe - fan back on auto" : m.rival ? "TPFanControl is running" : null;
            if (warn != null) Draw(g, warn, m.fSmall, on && m.tripped ? Hot : Warm, L, 112, Near, Center);
            else
            {
                Draw(g, on && m.maxT >= 0 ? "hottest " + m.maxT + "°" : "hottest --", m.fSmall, Dim, L, 112, Near, Center);
                Draw(g, "failsafe " + m.failsafe + "°", m.fSmall, Dim, R, 112, Far, Center);
            }

            float y = 128;
            using (var line = new Pen(Stroke)) g.DrawLine(line, L, y, R, y);
            y += 12;
            float cpu = m.load < 0 ? -1 : m.load / 100f;
            Bar(g, ref y, "CPU", cpu, m.cpuName.Replace("Intel ", "").Replace("AMD ", ""), cpu >= 0.95f ? Hot : cpu >= 0.85f ? Warm : Accent);
            if (batPct >= 0) Bar(g, ref y, "BATTERY", batPct, batText, batPct <= 0.15f ? Hot : batPct <= 0.3f ? Warm : Cool);
            Usage(g, ref y, "RAM", ramUsed, ramTotal);
            foreach (var d in disks) Usage(g, ref y, "DISK " + d.Item1, d.Item2, d.Item3);

            foreach (var n in nets) // the one carrying the traffic is brighter
            {
                Draw(g, n[0], m.fStrong, Faint, L, y);
                Draw(g, n[1], m.fSmall, n[2] == "1" ? Fg : Dim, R, y, Far);
                y += 18;
            }
            if (nets.Count == 0) { Draw(g, "NETWORK", m.fStrong, Faint, L, y); Draw(g, "no adapters", m.fSmall, Dim, R, y, Far); y += 18; }
            if (lastNetId != null)
            {
                Draw(g, "\u2193 " + Rate(rx), m.fSmall, Fg, L, y);
                Draw(g, "\u2191 " + Rate(tx), m.fSmall, Fg, Mid, y);
                y += 24;
            }
            else y += 6;

            for (int i = 0; i < PingHosts.Length; i++)
            {
                int ms = pingMs[i];
                Draw(g, "PING " + PingHosts[i], m.fStrong, Faint, L, y);
                Draw(g, ms == -2 ? "..." : ms < 0 ? "no reply" : ms + " ms", m.fStrong, ms == -2 ? Faint : ms < 0 || ms >= 150 ? Hot : ms >= 60 ? Warm : Cool, R, y, Far);
                y += 20;
            }

            // shortcut: one row per VM, a couple dozen would shrink the widget to fit until it is hard to read, add scrolling then
            foreach (var v in vms)
            {
                bool head = v[2] == "h";
                if (head) y += 6;
                Draw(g, v[0].Length > 24 ? v[0].Substring(0, 23) + "\u2026" : v[0], head ? m.fStrong : m.fSmall, head ? Faint : v[2] == "1" ? Fg : Dim, head ? L : L + 10, y);
                Draw(g, v[1], m.fSmall, v[2] == "1" ? Cool : Dim, R, y, Far);
                y += 18;
            }

            y += 8;
            saverBtn = new RectangleF(L, y, R - L, 32);
            bool hov = saverBtn.Contains(mouse);
            if (m.saverOn) Fill(g, saverBtn, 16, Color.FromArgb(hov ? 70 : 40, Cool));
            else Fill(g, saverBtn, 16, hov ? Color.FromArgb(100, 160, 255) : Accent);
            Draw(g, m.saverBusy && !m.saverOn ? "Checking apps..." : m.saverOn ? "Battery mode on  \u00b7  turn off" : "Maximize battery life",
                m.fStrong, m.saverOn ? Cool : Color.White, saverBtn.X + saverBtn.Width / 2, saverBtn.Y + saverBtn.Height / 2, Center, Center);
            y += 32 + 14;

            // Every repaint (2 s), so docking, a new resolution or an extra row all sort themselves out.
            float fit;
            var place = Place(Screen.PrimaryScreen.WorkingArea, m.k, y, out fit);
            if (place != Bounds) BeginInvoke((Action)(() => { k = fit; Bounds = place; }));
        }
    }
}

static class Gui
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    public static void Run(bool tray)
    {
        bool first;
        using (new Mutex(true, "FanPilot.Dashboard", out first))
        {
            if (!first) return; // shortcut: a second launch just exits instead of surfacing the running window
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(tray));
        }
    }
}

static class Program
{
    // Keep WinForms out of this method so the service process never loads it.
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--service"))
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) => EC.SetFan(EC.AUTO); // never leave the fan on a manual level
            ServiceBase.Run(new FanService());
        }
        else if (args.Contains("--install")) Setup.Install();
        else if (args.Contains("--uninstall")) Setup.Uninstall();
        else Gui.Run(args.Contains("--tray"));
    }
}
