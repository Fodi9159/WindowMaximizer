# WindowMaximizer

A small Windows tray app that remembers whether each window was **closed maximized**
and re-maximizes it the next time it opens, and remembers the **position/size**
of windows closed normal. Works for classic Win32 windows
(Notepad, Explorer, Chrome, ...) and UWP apps (Calculator, Settings, ...).

Windows closed maximized reopen maximized; windows closed normal reopen with
their saved position/size. A window that is **minimized from maximized** still counts as
maximized, and a new window of an app that has **no close record of its own**
opens maximized when a sibling of that window is currently maximized (or
minimized from maximized). An explicit record always wins: a window last closed
normal reopens normal even while a sibling stays maximized, so a window you
changed from maximized to normal never pops back to maximized.

Once a window is maximized, it **stays maximized** through minimize + reopen,
no time limit: re-activating it (reopening the folder, or the window being
restored) brings it back maximized no matter how long ago the maximize was.
That includes the shell re-showing a folder window that is already open:
re-opening a folder from the desktop re-uses its maximized window and sets it
back to normal, so the app puts it back maximized.

A restore you make yourself stays. The app recognizes a caption button or
double-click, a drag, Win+Down, Alt+Space, the taskbar/system menu, or any
input on the window itself, and a window you restored is never put back. A
demote with no input on the window (the shell re-applying a stored placement)
is put back while the app still holds a maximize intent for that window and
the app did not restore its normal bounds itself.

The **Open re-assert window** (2 seconds by default) is the only grace for a
fresh open: an app that demotes itself while starting (LuaTools/WPF does this
on show) is put back with no attempt limit, as are apps whose shortcut opens
them maximized directly. A Restore you pick in that window is left alone. The
close record itself never expires, so every future reopen still comes back
maximized. A manual maximize does not enable this.

**State is remembered per window**, not per app: each Explorer folder keeps its
own state (two folders can differ, one maximized, one normal), and every UWP
app is separate. On a **display change** (resolution change, monitor
plugged/unplugged), windows that were maximized are re-maximized against the
new work area, since Windows shrinks them; minimized windows are left alone.

## Usage

Run `WindowMaximizer.exe`. It lives in the system tray (no console window).
Keep it running; it must be alive while windows open and close to record and
restore state. Right-click the tray icon for the menu:

- **Start with Windows (elevated)**: on by default, so the app starts at
  sign-in. Unchecking it is remembered as an explicit opt-out; later starts
  never turn it back on. Check it again to re-enable. Creates a scheduled task (`WindowMaximizer`, logon
  trigger, highest privileges) that starts the app **as administrator with no
  UAC prompt**. See below for why that matters.
- **Timers...**: opens a dialog for every polling interval, settle delay and
  timeout (all in milliseconds). Applies immediately.
- **Theme**: System (default, follows Windows), Light, or Dark.
- **Exit**: closes the app.

### Elevated windows (e.g. Task Manager)

On Windows 11, Task Manager runs at a higher privilege level, and Windows
silently refuses window changes from non-admin apps. WindowMaximizer always runs
as administrator (the manifest requires it), so it can restore elevated windows.
If a restore is still blocked you'll get a tray notification; this applies to any
window of an elevated process.

Auto-start is implemented as a scheduled task with `RunLevel=HighestAvailable`,
so at sign-in the app is already elevated, so no UAC prompt, no need to manually
restart as admin. (The task replaces the old `HKCU\...\Run` value; enabling
removes the legacy value, and disabling deletes the task.) Checking and healing
the task reads its XML file directly, so startup does not spawn `schtasks.exe`;
the tool is only used to create or delete the task.

Headless autostart control (same code path as the menu):

```
WindowMaximizer.exe --autostart on|off     # exit code 0 = ok
WindowMaximizer.exe --autostart query      # exit code 0 = enabled, 1 = disabled
```

Activity is logged to `WindowMaximizer.log` in `%LOCALAPPDATA%` (falls back to
the exe's folder if that isn't writable). At 2 MB the log is rotated to
`WindowMaximizer.log.old`; one old file is kept. `--verbose` logs every
window every poll plus a periodic heartbeat with window count, watcher-pass
time and managed-heap size.

### Timers

Right-click the tray icon and choose **Timers...** to edit every timing value in
one dialog. All values are milliseconds, stored as DWORDs under
`HKCU\Software\WindowMaximizer`, and re-read once a second, so changes apply
without a restart. The dialog clamps each value to a safe range and has a
**Defaults** button. **Apply** saves and keeps the dialog open; **OK** saves and
closes; **Cancel** closes without saving (anything already applied stays).

| Setting | Default | What it controls |
| --- | ---: | --- |
| Single-window settle | 150 | Wait before placing a lone window. `0` writes immediately. |
| Multi-window settle | 500 | Wait while the process has several windows open. `0` writes immediately. |
| Candidate recheck | 100 | Recheck rate for a just-opened window while it settles. Short for ordinary windows; only a window that renames gets the long title-settle window. |
| Fast placement poll | 200 | Placement poll while a maximized window exists. |
| Full pass poll | 250 | Full-pass rate while a reopen, close or restore is pending. |
| Fallback safety poll | 2000 | Idle safety-net poll for events the shell hook misses. |
| No-poll candidate recheck | 100 | Recheck rate for a just-opened window when every other poll is off. |
| Window text read | 300 | `SendMessageTimeout` limit for reading a window title. |
| Restore warning delay | 15000 | How long a window may refuse to maximize before a one-time warning. Restores keep retrying either way. |
| Restore retry gap | 1000 | Minimum gap between attempts to restore a window that refuses. |
| Explorer folder lookup | 250 | How long to wait for Explorer's shell location before using its title. |
| Explorer lookup retry | 30000 | Delay before retrying the fast lookup after two timeouts. |
| Open re-assert window | 2000 | How long after an automatic open restore an app self-demote is put back. |
| User restore click window | 1500 | How long a caption/taskbar Restore click suppresses the startup re-assert. |
| Un-maximize commit | 650 | How long a normal reading must last before it counts as a real restore. |
| Maximize history | 2500 | How long a recent maximize can decide the close state and fast polling. |
| Reappear grace | 2000 | How long a re-shown window is watched for a self-demote. |
| Title settle | 5000 | How long a window that renames on open may settle into its final title, such as Explorer's generic title becoming the folder name. |
| Reopen grace | 5000 | How long after a close a re-show counts as a reopen. |
| Close group settle | 1000 | Quiet time before a close group is written. |
| Close group maximum | 3000 | Maximum time a close group waits for sibling closes. |
| State cleanup | 10000 | How often stale per-window bookkeeping is pruned. |
| Close record age | 30 days | How long an app's close state is kept without a new close. |

Each row has an **On** checkbox. Uncheck it to ignore that timer while testing:
settle and grace values act as `0` (immediate or disabled), a disabled poll
falls back to the next slower poll, the text timeout drops to no wait, the
restore warning is never shown (retries continue), the no-poll candidate recheck stops, Explorer lookup
skips the fast path and waits for the title, and state cleanup never prunes.
Turning off Explorer lookup retry keeps the fast path off until restart. The state is
stored as `<Name>Enabled` (DWORD `0`/`1`) beside each value. **Defaults**
re-enables every row as well as restoring the default values. The dialog uses
two columns so every row fits on a normal screen.

The two settle values exist because an app can still be building its native
window when Windows first reports it. A process with one visible window gets
the short base, so a normal open still feels immediate. Once the process has
more than one visible window it is rearranging itself (moving a tab to a new
window, opening a split, creating a stack of dialogs), and every window of that
process gets the multi-window delay. The ONLYOFFICE "Unpin tab to window" case
is a multi-window transition: it makes several short-lived windows, and writing
placement into one of them used to blank the page.

Window records are pruned once a minute: one unused for **Close record age**
days (default 30) is deleted, together with its position and stamp. Every app
tracks when its records were last written, so a record still in use stays.
Records written by an older version carry no stamp; the first time that app
closes a window it gets one, and the record ages out like the rest from then on.

The registry names are `SettleMs`, `BaseSettleMs`, `CandidatePollMs`, and so on;
the dialog writes them. A one-run override for the multi-window settle is
`WindowMaximizer.exe --settle 250`.

## How it works

- **Event-driven detection with a polling safety net.** Two narrow
  `SetWinEventHook` registrations wake the watcher the moment a window is
  created/shown/hidden/destroyed or toggles maximize/minimize, so restores react
  within milliseconds. Focus, resize and other events in the middle of that
  range are not subscribed to at all. On a move event an on-screen top-level
  window is checked with one small flag; its full position is read only when
  that flag changes, so dragging costs far less. Repeated renames of one
  window wake the watcher at most every 200 ms, with a trailing wake for the
  final title. A window that is already settled does not wake the watcher
  when a tab or media title changes. A fallback poll (2 s by default) catches any events Windows drops
  under load. Idle CPU is ~0.03% of total CPU (measured), and ~0.06% while a
  window is renamed 20 times a second. The fast placement poll only runs for a
  couple of seconds after a maximize or an open-restore, not whenever any
  window happens to be maximized, and the low-level mouse/keyboard hooks that
  spot a user Restore gesture are installed only during that same short grace.
- On each wake it enumerates top-level windows (visible, not cloaked, not owned,
  not tool windows, not on the ignored-class list) and reads each window's
  placement (`GetWindowPlacement`). The class name is read once per window and
  reused by both the filter and the state key.
- When a window disappears, its last state is recorded in the registry:
  `HKCU\Software\WindowMaximizer` (one DWORD per window key
  `<exe>|<pathHash>|<class>|<title>`, or `<exe>|<pathHash>|<class>` when the
  window has no title). The short path hash separates two programs that share
  an exe name (for example two portable builds); records written before it
  existed are moved to the path-aware key the first time a matching window is
  seen, so two same-named executables stop sharing one record after the upgrade.
  A normal close also records its position/size (`left,top,right,bottom` string
  under the SHA-1 of `<key>|bounds`), restored with `SetWindowPlacement` on the
  next open (skipped when off-screen after a monitor change; a minimized window
  keeps its minimized state). Each titled window gets its own key so two Explorer folders or two Chrome
  windows keep separate state. Per-launch GUID suffixes in window classes are
  stripped first (WPF's `HwndWrapper[App;;<guid>]`, Avalonia's
  `Avalonia-<guid>`), so apps whose class changes on every launch still match
  their record. Registry value names are SHA-1 hex digests of
  the key string (registry value names cannot contain backslashes). State
  survives app restarts.
- **Same-title windows are disambiguated per instance**: the first window of a
  given key is stored under the plain key, the second under `|#2`, the third
  under `|#3`, and so on, so two windows titled "Untitled - Notepad" (or two
  windows that momentarily share a title) each keep their own state, so closing
  the first maximized doesn't make the second reopen maximized. Instance slots
  are freed when their window closes, so a new window of the same key takes
  over the freed slot (the one that was closed maximized, if any).
- The class key is **never** used as a fallback for a titled window: it is
  shared by every window of that class (two Explorer folders, or two Steam
  dialogs), so falling back to it would merge per-window states back together.
  Untitled windows use the class key (which is their key anyway).
- **Title changes do not lose state.** Browsers, terminals and editors change
  their title during a window's life. Each titled window also has a
  title-independent record, used only when its title-derived key has no record.
  An exact record always wins, so an explicit normal close still reopens normal.
  Explorer folders and UWP apps have no title-independent record, because their
  titles tell separate windows apart.
- When a window appears whose key was recorded as closed-maximized, it is
  maximized via `SetWindowPlacement` (no focus steal); when recorded as
  closed-normal with saved bounds, its position/size is restored. A restore a
  window refuses is retried until it sticks. After the restore warning delay, a
  one-time tray notification says the window may run elevated, and retries
  continue. Windows that
  are already open when the app starts are left alone; their record is applied
  the next time they open.
- Closes are grouped per key (an app like Win11 Notepad owns several visible
  windows at once), and a short "recently maximized" history covers UWP's
  teardown animation, which briefly reverts the frame to normal on close. The
  close state is read from the window's own placement in its hide/destroy event,
  not only from the last poll, so a maximize followed by a close before the next
  poll still records as maximized. A maximized close is written to the registry
  at once (the group flush only refines it), so exiting or logging off right after
  the close cannot lose it. When Windows ends the session, the pending close
  groups are flushed before the session closes.
- Window text is read with `SendMessageTimeout` (never `GetWindowText`, which
  blocks forever on a hung window), so a hung window anywhere on the system
  can never block the watcher. Each window's title is then cached until that
  window renames itself (a name-change event), so a poll only reads titles
  that changed instead of asking every open app for its title on every pass.
  The rename counter is per window: one chatty app does not invalidate the
  titles of every other window. (Explorer first shows a generic "File Explorer"
  title, then the folder name; a window whose key changes is re-evaluated
  against the new key so the restore isn't missed.)
- A window is left alone for a settle delay after it first appears on screen: a
  placement write while the app is still building its native window can leave the
  window blank. A lone window gets a short 150 ms base; once its process has more
  than one visible window (a tab moved to a new window, a split, a dialog stack),
  every window of that process gets the configured delay (500 ms by default). The
  rule is the same for every app and toolkit (Win32, Explorer, UWP, WinForms, WPF,
  Electron/Chromium, Qt), so no app-specific special case is needed. The restore is
  applied on a later pass; a single-window open only pays the short base, while a
  multi-window transition pays the longer wait. ONLYOFFICE's "Unpin tab to window"
  used to open a blank window because of this race.
- A `WM_DISPLAYCHANGE` message filter wakes the watcher on display changes
  (resolution, monitor plug/unplug) to re-maximize shrunk windows.
- When the last live window of an app closes, the app also updates the `Run`
  setting of the first matching shortcut it can find, so that launcher opens
  the app in the same state. If two shortcuts point at different programs with
  the same exe name, it skips the update rather than guessing. Dialogs,
  Explorer and UWP host windows are never used for this, and an app with other
  windows still open keeps its shortcut unchanged.

## Build

Requires the .NET 10 SDK:

```
cd WindowMaximizer
dotnet build -c Release
```

The exe lands at `WindowMaximizer/bin/Release/net10.0-windows/WindowMaximizer.exe`.

To build, check and put it into use in one step, run `deploy.cmd`. It stops
the scheduled task (the running app is elevated, so `Stop-Process` is refused
and the exe stays locked), builds, runs the checks, starts the task again and
fails unless the new process started after the new exe was written.

Run the unit checks with:

```
dotnet run --project WindowMaximizer.Tests/WindowMaximizer.Tests.csproj -c Release
```

With the tray app running, this closes and reopens a temp Explorer folder twice
and checks maximized then normal restore. It also tests LuaTools when installed
and not already running. It only closes the windows it opens.

```
powershell -ExecutionPolicy Bypass -File test-path-aware.ps1
```

The icon (`app.ico`, 16/24/32/48/256 px) is embedded in the exe and used as the
tray icon.
