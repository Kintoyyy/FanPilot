<p align="center">
  <img src="docs/banner.png" alt="FanPilot: fan control for ThinkPads with broken or noisy fans" width="100%">
</p>

**FanPilot lets you set a ThinkPad's fan speed by hand on Windows.** It's made for laptops whose fan rattles, grinds or is failing: slow the fan down or stop it, keep the CPU cooler so you need it less, and let a failsafe step in if things get hot.

It's a modern take on [TPFanControl](#credits): one small C# app with a background service, a dashboard and a desktop widget.

> [!WARNING]
> **Turning a fan down makes the laptop hotter, and you do this at your own risk.** The failsafe hands the fan back to the BIOS when it gets too hot, but it can't cool anything if the fan is dead. Treat FanPilot as a way to keep working until you replace the fan.

## Features

- **Manual fan control:** Auto, levels 0–7 (0 = off) or Max.
- **Heat failsafe:** at 85 °C (adjustable) the BIOS takes the fan back, and your level returns once it's 10 °C cooler. The BIOS also gets the fan back if the sensors stop answering or the service is stopped.
- **Less heat to begin with:** turn off turbo boost or cap the CPU's top speed.
- **3-hour graph** of temperature and fan speed, plus every sensor the laptop reports.
- **Desktop widget:** temperatures, fan, CPU, battery, RAM, disks, Wi-Fi/LAN, pings, WSL distros and Hyper-V VMs. It sits under your windows and scales to the screen.
- **Battery mode:** one click applies power-saving settings and offers to close power-hungry apps. Turning it off puts everything back.
- **Runs as a service:** starts with Windows, and your setting sticks with the window closed.

<p align="center">
  <img src="docs/dashboard.png" alt="FanPilot dashboard with temperature and fan gauges, a 3-hour graph, sensors and fan level buttons" width="46%">
  &nbsp;&nbsp;
  <img src="docs/widget.png" alt="FanPilot desktop widget with fan, battery, network, WSL and Hyper-V status" width="36%">
  <br><sub>Screenshots use sample data.</sub>
</p>

## Will it work on my ThinkPad?

It has only been tested on a **ThinkPad T14 Gen 5 (Intel) with Windows 11**. It uses the same embedded controller registers as TPFanControl, so models that work with TPFanControl may work too, but that's untested. Only one fan is controlled.

## Install

1. **Get the TVicPort driver.** FanPilot needs `TVicPort64.sys` and `TVicPort.dll`, which the original [TPFanControl](https://sourceforge.net/projects/tp4xfancontrol/) installs. They aren't included here because their licence doesn't allow it.
2. **Close TPFanControl** and stop it from starting with Windows, so the two don't fight over the fan.
3. **Download the zip** from the [latest release](https://github.com/Kintoyyy/FanPilot/releases/latest) and extract it.
4. **Open `FanPilot.exe`**, click **Install service** and accept the admin prompt. Windows may warn about an unknown publisher, because the app isn't signed.

FanPilot keeps its own copy of the driver, so you can remove TPFanControl afterwards.

**To uninstall**, which also returns the fan to the BIOS:

```powershell
Start-Process "${env:ProgramFiles(x86)}\FanPilot\FanPilot.exe" --uninstall -Verb RunAs
```

If battery mode is on, turn it off first so your power settings are restored.

### Build it yourself

It takes a few seconds and uses the C# compiler that comes with Windows:

```powershell
git clone https://github.com/Kintoyyy/FanPilot.git
cd FanPilot
.\build.cmd
Start-Process bin\FanPilot.exe --install -Verb RunAs
```

## Good to know

- **The driver gives low-level hardware access.** TVicPort is an old kernel driver, and some security tools may flag it. Only install it if you're comfortable with that.
- **Anyone signed in to the PC can change the fan level.** Only valid levels are accepted, and the failsafe still applies.
- **Max runs the fan flat out**, faster than level 7.

## How it works

The service talks to the ThinkPad's embedded controller (EC) through ports `0x62` and `0x66`:

| Register | Meaning |
|---|---|
| `0x2F` | Fan mode: `0`–`7` = level, `0x40` = max, `0x80` = BIOS auto |
| `0x84`, `0x85` | Fan speed in RPM (low byte, high byte) |
| `0x78`–`0x7F`, `0xC0`–`0xC3` | Temperatures in °C |

The dashboard runs without admin rights and talks to the service over a named pipe. All the code is in [`FanPilot.cs`](FanPilot.cs).

`bin\selftest.exe` runs the logic checks. `bin\selftest.exe live` also drives the real fan for a few seconds, so run it before installing.

## Credits

- **[TPFanControl](https://sourceforge.net/projects/tp4xfancontrol/)** and everyone who worked on it. FanPilot started by reverse engineering it, and wouldn't exist without it. Its authors placed it in the public domain; the source is kept at [ThinkPad-Forum/TPFanControl](https://github.com/ThinkPad-Forum/TPFanControl).
- **[TVicPort](https://www.entechtaiwan.com/dev/port/index.shtm)** by EnTech Taiwan, the port driver both programs use. Free for personal, non-commercial use.

If you'd like a longer-established option or have a dual-fan ThinkPad, try [TPFanCtrl2](https://github.com/Shuzhengz/TPFanCtrl2).

## Licence

FanPilot is released under the [MIT Licence](LICENSE). That covers FanPilot's own code, not the TVicPort driver, which has EnTech's terms.

FanPilot isn't affiliated with Lenovo. ThinkPad is a trademark of Lenovo.
