# taskbar-monitor

This personal fork preserves the CPU and GPU temperature extension developed on
8 November 2026, on top of upstream v0.5.4. CPU temperature comes from
LibreHardwareMonitor's local web server; GPU temperature comes from Windows
D3DKMT. See [temperature maintenance notes](docs/temperature-maintenance.md)
for the source history, setup, build and validation commands, and upgrade guidance.

The fork also preserves per-screen selections across display-name changes and
retries taskbar attachment during startup. See [monitor selection](docs/monitor-selection.md).

It also shows a battery graph for each Android phone connected over USB, up to
five phones, with the model, percentage, charging status and charge rate. See
[Android battery graphs](docs/android-battery-graphs.md).

On Windows 11, the [8BitDo battery graph](docs/controller-battery.md) shows
the approximate charge of a Bluetooth controller in Switch Pro mode. Select
**Settings → General → 8BitDo controller (Bluetooth) → Passive only** to listen
without sending any requests to the controller.

DeskBand with monitoring charts (CPU and memory) for Windows

This app shows some cool graphs displaying CPU and memory usage on the taskbar (as a Desk Band).


![Example 1](media/demo.png)

This project was made using the  [CS DeskBand](https://github.com/dsafa/CSDeskBand) library.

## Install instructions
                
To install the taskbar-monitor, first make sure you have <a href="https://dotnet.microsoft.com/download/dotnet-framework/net472" target="_blank" rel="noreferrer">.NET Framework 4.7.2 runtime</a> installed on your computer. If you use Windows 10 1803 April 2018 or later, it is already installed on your computer. 

Then, download the **TaskbarMonitorInstaller.exe** installer and run it.</p>

<p>It needs administrator rights to run, as it installs on your PROGRAM FILES (x86) folder.
The reason for this is that this tool registers itself for all users, so the dll files should be accessible for
    all users on the computer.</p>

## Uninstall
To uninstall it, just use the uninstaller from the "Add or Remove Programs" list.
