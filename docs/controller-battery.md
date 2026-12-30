# 8BitDo battery graph

On Windows 11, connect the controller over Bluetooth in Switch Pro mode.
The **8BitDo** graph appears to the left of the phone and PC graphs. It shows
the estimated battery level, charging status and one history sample per minute.
The controller reports five levels, displayed as approximately 0%, 25%, 50%,
75% and 100%. A reading of `~75%` means three of four bars.

**Waiting** means no battery report has arrived or the last one is at least
two minutes old. The current value and bar then disappear. The history leaves
gaps for missing readings. Disconnecting removes the graph and its history.
Existing graphs keep priority if space is tight. As with the phone graphs,
the controller graph only appears on horizontal taskbars and stays out of the
Settings preview.

## Choose how the monitor reads the battery

Open **Settings → General → 8BitDo controller (Bluetooth)**. Select **Apply**
or **OK** to change modes without restarting the app.

- **Show battery graph** starts enabled. Clear it to hide the graph, stop
  listening for input and stop all battery requests.
- **Passive only** starts unchecked. With this option checked the monitor
  sends nothing to the controller. It can show the battery if a game, Steam
  or another program already causes the controller to send battery reports.
  Simple input reports alone leave the graph at **Waiting**.

In the default mode the monitor listens first. After ten seconds of continuous
neutral input it may request the battery, at most once a minute. Buttons, the
direction pad, stick movement outside a small centre tolerance, missing input,
or other report types restart the wait. A battery report from another program
also postpones the next request for one minute.

**If you notice interrupted vibration, turn on Passive only.** A Switch
device-information request includes neutral vibration data. A controller can
be vibrating while the controls sit untouched, for example during a cutscene.
The monitor cancels pending requests on activity or mode changes, but a
request already delivered to the controller cannot be recalled.

The saved options are `ControllerGraphEnabled` and `ControllerPassiveOnly`.
They are independent of the Android graph settings.

## Device support

The Windows 11 host uses one Raw Input listener for all screens. It selects
the first matching Bluetooth HID gamepad with Switch Pro IDs `057E:2009`,
an 8BitDo Bluetooth address beginning `E4:17:D8` and 362-byte Windows input
reports. Other 8BitDo models, USB, receiver and XInput modes are unverified.
No additional driver is needed.

The reader uses the battery field of [Switch reports](https://github.com/dekuNukem/Nintendo_Switch_Reverse_Engineering/blob/master/bluetooth_hid_notes.md)
`0x30`, `0x31` and successful `0x21` replies. `0x3F` only provides input
for the idle check. Button and stick values are never logged or stored in
history. The only output is a [device-information request](https://github.com/dekuNukem/Nintendo_Switch_Reverse_Engineering/blob/master/bluetooth_hid_subcommands_notes.md)
(`0x02`) through a short-lived, shared handle. It never switches report
mode, enables sensors, changes player lights or takes exclusive access.

## Verification

Build with `scripts/build.ps1`, then run the synthetic tests from the repository root.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\controller\test-controller.ps1 -Dll .\TaskbarMonitorWindows11\bin\Release\TaskbarMonitor.dll
```

These checks use simulated reports and off-screen bitmaps. They do not open
the gamepad. For a live check, leave the controller untouched for about
12 seconds, then verify a reading appears. Test a game with vibration,
including a pause or cutscene, and try **Passive only**. In simple mode,
continued play can leave the graph at **Waiting** until the next idle period.
Check that power-off removes the graph and reconnecting starts a fresh history.
