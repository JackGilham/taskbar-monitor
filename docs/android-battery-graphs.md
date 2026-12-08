# Android battery graphs

Each Android phone connected to the PC over USB gets its own graph to the left
of the PC graphs. Up to five phones are shown. The oldest connection sits next
to the PC graphs, and newer ones stack further left. A sixth phone is not shown
until one of the five is disconnected; there is no overflow panel. The graphs
appear on every enabled horizontal taskbar.

Each graph shows:

- a history, one sample every 30 seconds, newest on the right, with gaps where
  no reading was available. It plots the 0–100 battery percentage by default,
  or the charge rate (see [Settings](#settings)). It starts at the phone's
  first reading, so it never opens with a gap. Like the PC graphs' plots, it
  fills the graph: until there is a sample for every pixel column, each sample
  is drawn wider;
- the percentage and charge rate, for example `76%  +940 mA`;
- the charging status, for example `Charging`;
- the phone model, for example `Pixel 8 Pro`, shortened with an ellipsis if it
  does not fit.

The charge rate is the signed net battery current: `+` means current is flowing
into the battery and `−` means the battery is discharging. A `—` marks a value
the phone does not currently supply.

## Full and basic readings

USB debugging gives full readings. Without it, the graph shows what the phone's
current USB mode exposes to Windows. Wireless debugging is not supported, and
network and emulator ADB transports are ignored.

| Phone state | Percentage | Status line | Rate |
| --- | --- | --- | --- |
| USB debugging on and this PC authorized, any USB mode | Yes | Charging, Discharging, Not charging or Full | Yes |
| USB debugging off, File transfer or Photo transfer | Yes | USB debug off | — |
| USB debugging on, PC not yet authorized | In File or Photo transfer | Unauthorized | — |
| Platform-Tools missing or ADB server unavailable | In File or Photo transfer | No ADB | — |
| Listed by ADB, but battery reads fail or time out | In File or Photo transfer | ADB error | — |

A phone in charging-only mode with USB debugging off exposes neither an ADB nor
a WPD interface, so Windows offers nothing to identify it by and it is not
shown. A graph that was already showing shows Reconnecting, then is removed
after 10 seconds, losing its history.

In Photo transfer mode, Android identifies itself to Windows as a camera. A phone
that is first connected in Photo transfer mode with USB debugging off is
therefore not shown. It is shown if it was identified as a phone earlier in the
session, or once it is switched to File transfer.

Other status lines:

- **Reconnecting**: the phone left USB within the last 10 seconds, typically
  while it re-enumerates after a USB mode change, or it has arrived again and
  ADB has not yet shown that it is the same phone (up to 15 seconds). It keeps
  its position.
- **ADB offline**: the ADB server lists the phone as offline.
- **Ambiguous ID**: another connected device reports the same USB serial, or the
  serial is spelled like an emulator or network ADB transport, so ADB readings
  cannot be attributed safely.
- **Simulated**: `dumpsys battery set` or `unplug` is in effect on the phone, so
  the charging status and percentage are withheld.
- **No data**: the phone is known, but no reading has arrived yet.

## How it works

**Discovery.** Windows Plug and Play reports the ADB and Windows Portable
Devices (WPD) interfaces of each USB device. Each interface is walked up to its
USB device node. A phone's identity is its USB vendor ID and serial, which stay
the same when a USB mode change alters the product ID. Connection order comes
from Windows' `DEVPKEY_Device_LastArrivalDate`, so phones connected before the
app starts are ordered too. A phone that is disconnected for more than 10 seconds
loses its graph and returns as the newest when reconnected. If discovery itself
fails, the known phones keep their positions and their readings expire as usual.

**New arrivals.** Windows cannot tell a USB mode change from another device
with the same vendor ID and serial: both show as a new arrival of that USB
identity. The graph keeps its position, but its history, model and readings
are kept only if ADB shows that it is the same phone. The first ADB reading
after the arrival must report the same Android boot ID as the readings before
it. Until then the graph shows Reconnecting without the earlier history or
model, and nothing else is applied. A matching boot ID shows them again. A
different boot ID means another device, which gets a fresh graph in its own
arrival position. If no ADB reading confirms the phone within 15 seconds, or
the phone was never read over ADB, the graph keeps its position and starts a
fresh history.

**ADB.** The app talks to the local ADB server on `127.0.0.1:5037`, or the
port in `ANDROID_ADB_SERVER_PORT`. It selects each phone by its USB serial, so
results cannot move to another phone after a server restart. Emulator, network
and wireless transport names are never matched to a USB phone. On Windows, the
server's device list does not say which transports are USB, so this relies on
those names. One shell command per read returns the model, `dumpsys battery`,
`cmd battery get current_now`, `/sys/class/power_supply/battery/current_now`
and the boot ID from `/proc/sys/kernel/random/boot_id`. The model in the ADB
server's device list is not used, because it is not confirmed to come from the
same USB device.

If an ADB read fails, the charging status and rate are withdrawn at once and
the status line shows `ADB error`; the last percentage stays until it expires.
In File or Photo transfer mode the graph then shows the WPD percentage, and ADB
is still tried every poll.

If a phone with an ADB interface is connected and nothing listens on the ADB
port, the app runs `adb start-server` in the background, at most once a
minute. A server that listens but does not answer is left alone. The app never
stops or restarts a running server.

**Charge rate.** The `cmd battery` value is preferred because Android reports it
in a fixed unit and sign. It is the value Android's battery service last
received from the battery hardware, so it can lag the live current by up to
about a minute. The sysfs value is used when the `cmd` value is missing or
invalid. Graphs are sized for a rate of up to four digits, so a value that
would round to 10,000 mA or more is rejected.

**WPD.** In File transfer and Photo transfer modes, the app reads the model,
battery level and device type from the phone's WPD device object, opened
read-only, by its interface path. A device seen only through WPD must report a generic, phone or PIM
device type, so cameras and media players do not take a slot. A device that
reports no type is read up to six times, then left out until its USB mode
changes or it is reconnected. The WPD power
source property is not used: Android's MTP responder does not supply it, and a
Pixel 7 reports battery power while charging from the same USB port.

**Polling.** A background thread polls every 5 seconds. Each phone is read
separately with an 8-second deadline. A read that is still blocked is not
started again, and a read that finishes after the deadline is never used. A
result is used only if the phone and its data source are unchanged when it
completes.

ADB routes a read by serial and WPD by interface path, so a device that
replaces the phone during a read would answer it. The USB devices are therefore
listed again once the reads end. A result is used only if the same USB device,
with the same Windows arrival time, still has that serial or interface path. A
disconnect and reconnect during the read discards it, as does a missing arrival
time or a failed listing. Readings expire after 20 seconds without a
successful read. Only the five visible phones are polled. A device seen only
through WPD is read once to check its device type.

## Layout

Graph width comes from the widest possible text at the current font and DPI,
such as `100%  −9999 mA`, so it does not change as readings change. Phone
graphs take the left of the control. With the control on the right of the
taskbar, the PC graphs stay where they are and phone graphs extend to the left;
with it on the left, the PC graphs move right to make room. The whole control
is limited to half the taskbar width, less the notification area when the
control is on the right. Phone graphs that do not fit are dropped, newest first,
so from the far left. The PC graphs are not affected. Phone graphs are not
shown on vertical taskbars or in the Settings preview.

## Settings

**What the graphs show.** In the Settings dialog, under General → Android
phones, choose what every phone's graph plots. The setting is saved as
`AndroidGraphMode` in `config.json`.

- **Battery percentage** (the default, `0`): 0–100%.
- **Charge rate** (`1`): the charge or discharge rate, depending on the phone's
  current regime. While the phone is charging, full height is the largest
  charging rate in view. While it is discharging, full height is the largest
  discharging rate in view. Samples from the other regime are drawn empty. The
  regime follows the sign of the current rate. Without one, the newest non-zero
  rate in view decides. With basic readings there is no rate, so the graph is
  empty.

Both histories are always recorded, so switching takes effect with the existing
history as soon as you press Apply or OK. The value, status and model lines are
the same in both modes.

The other settings have no Settings dialog controls. Edit
`%LOCALAPPDATA%\Programs\taskbar-monitor\config.json` while the app is closed:

- `AndroidGraphsEnabled`: `true` by default. `false` hides the graphs and stops
  polling.
- `AdbPath`: empty by default. Set it to the full path of `adb.exe` to use that
  copy only. It must be a full path to an existing file named `adb.exe`,
  starting with a drive letter and backslash (`C:\…`) or a UNC share.
  Environment variables such as `%LOCALAPPDATA%` are expanded.
  When empty, the app looks in `%ANDROID_HOME%\platform-tools`,
  `%ANDROID_SDK_ROOT%\platform-tools`, `%LOCALAPPDATA%\Android\Sdk\platform-tools`
  and `PATH`, in that order. The path is used only to start a server that is
  not already running.

Older configuration files without these fields use the defaults.

## Limitations

- Current sign and units follow Android's documented convention (microamps,
  positive into the battery). A phone whose firmware deviates shows a wrong
  sign or scale. Only the Pixel 7 has been checked.
- A USB device without a serial number is tracked by its Windows instance ID.
  It cannot be matched to ADB, so it gets basic readings only, and it returns as
  the newest phone if moved to another USB port.
- Two connected devices with the same vendor ID and serial share one graph with
  no readings. When one of them leaves, the other starts a fresh graph without
  the shared graph's history. Two devices from different vendors with the same
  serial each get a graph, with WPD readings only.
- Without USB debugging, nothing shows that a phone back after a USB mode change
  is the same phone, so its graph keeps its position but starts a fresh history.
  For the same reason, a device that replaces another with the same vendor ID
  and serial within 10 seconds takes over its position (with a fresh history)
  unless ADB reports a different boot ID.
- A phone that takes longer than 10 seconds to re-enumerate after a USB mode
  change is treated as disconnected and returns as the newest phone.

## Validation

Build with `scripts/build.ps1`, then run from the repository root with Windows
PowerShell 5.1:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\android\test-android.ps1 -Dll .\TaskbarMonitorWindows11\bin\Release\TaskbarMonitor.dll
```

The checks use fake USB, ADB and WPD sources and ADB output fixtures in
`tests\android\fixtures`; they do not touch real devices or settings. They
cover battery dump parsing (charging, discharging, not charging, full,
simulated, missing or malformed fields, unsupported current, truncated output),
device list parsing including emulator, network and unauthorized transports,
ordering with six phones, promotion and replugging, mode changes between full
and basic readings, File and Photo transfer classification, authorization
delay, missing or unresponsive ADB and server start backoff, failing ADB reads,
blocked and late reads, serial conflicts, boot ID continuity after a mode
change, a same-serial replacement with and without an observed gap, ADB and WPD
reads across a reconnect, discovery failures, history and expiry including no
leading gap, the rate history, the four-digit rate limit, graph sizing at 96
and 144 DPI, slot placement, the plot filling its graph, charge rate scaling by
regime, and settings including the graph mode. A loopback fake of the
ADB server checks the client's protocol handling, including a server restart.

On 7 December 2026, the checks passed alongside the strict Release build and the
existing temperature and monitor-selection checks. A Pixel 7 on Android 17 was
then checked live through the real discovery, ADB and WPD code:

- Charging only with USB debugging: full readings (about 70%, Charging, about
  +1,100 mA). A full poll took 90–220 ms.
- Switching to File transfer, then Photo transfer, then back to charging only:
  one graph throughout, with continuous history. Each mode change was a new USB
  arrival, and the boot ID confirmed the same phone each time. With ADB
  withheld, WPD supplied the percentage in both transfer modes while the phone
  was locked, the graph fell back to identity only in charging-only mode, and
  each mode change kept the graph's position with a fresh history. The phone
  reported the WPD phone type in File transfer and the camera type in Photo
  transfer.

Not yet checked live: USB debugging turned off on the phone, the authorization
prompt, a discharging phone, more than one phone, an Explorer restart and the
installed app on the real taskbar.
