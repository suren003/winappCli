# Explain a slow WinUI launch or frame

```powershell
winapp run . --profile .\traces\startup --profile-mode elevated --detach
# Wait until the first window is usable, then stop with the ID that run printed.
winapp perf stop CAPTURE_ID
winapp perf analyze .\traces\startup --view launch
```

This records your app from its start and lists what happened until its first frame:

```text
Launch, from process start                ms       +ms
  Process created                        0.0
  XAML init                            859.0     859.0   <- longest step
  First XAML load                      978.8     119.9
  Window creation                    1,099.3     120.5
  Root visual set                    1,282.6     183.2
  Window shown                       1,359.6      77.0
  First frame start                  1,401.7      42.2
  First layout done                  1,953.5     551.7
  Loaded events                      1,953.9       0.4
  First frame drawn                  1,993.4      39.5
Next: winapp perf analyze .\traces\startup --view explain --id c11
```

Here the first layout took 552 ms. The command in the last line shows where the time of
that first frame went:

```text
Frame c11, the first frame: 591.7 ms on UI thread 36668

Where the time went                                   ms          times
  MeasureOverride                                  440.6    74%     314
  LoadTemplateContent                               59.5    10%      44
  RenderWalk                                        20.5     3%       1
  ApplyTemplate                                     16.3     3%     315
```

Three quarters of the frame went into measuring 314 elements. A step's time leaves out the
steps inside it, so the rows add up to the whole frame. They are elapsed time on the UI
thread, not CPU time. To see which functions ran, [record them too](#find-the-functions-that-use-the-cpu).

You don't have the project of the app? Record its launch with
[`winapp perf start --launch`](winui-performance.md#record-the-launch-of-an-app-without-its-project).
To also see when your app is ready to use,
[add your own launch steps](winui-performance.md#add-your-own-launch-steps).

The recorder, its limits, markers, and time ranges are described in
[Find expensive WinUI parsing, layout, rendering, and GC context](winui-performance.md).

## Find a slow frame

```powershell
winapp perf analyze .\traces\scroll --view explain --from-marker scenario-start --to-marker scenario-end
winapp perf analyze .\traces\scroll --view explain --id c3273
```

Without `--id`, `explain` lists the longest frames and regions of any recording, also one of
an app that was already running. `--min-frame-ms 16.67` leaves out those shorter than one
frame at 60 Hz.

A **region** starts at a navigation, the first load of a window, a flyout or dialog that opens,
or a window focus change, and ends with the frame after it. It shows how long something took
that needed more than its frame:

```text
Longest frames and regions                        ms     from ms  thread  frame
  r262   WXM::InitializeForCurrentThread     1,059.0     1,012.0   36668    c11
  c11    Frame 1                               591.7     1,479.3   36668
  c1754  Frame 5                               272.1     2,537.8   36668
```

## Find the functions that use the CPU

```powershell
winapp run . --profile .\traces\startup --profile-stacks all --detach
winapp perf stop CAPTURE_ID
winapp perf analyze .\traces\startup --view explain --id c11 --symbols
```

With `--profile-stacks all`, or `--stacks all` for `perf start`, the recording also notes once per
millisecond which function each thread of your app is running. That needs your approval as
administrator; see [what is recorded](winui-performance.md#record-functions-dll-loads-and-hard-page-faults).
`explain` then shows how long the UI thread ran during the frame, and in which functions:

```text
Frame c11, the first frame: 591.7 ms on UI thread 36668
  Running on the CPU                               570.0    96%
  Not running                                       21.7     4%

Your app's functions, including what they call                    ms
  ScrollLab.PriceHistoryChart.MeasureOverride                  424.0    72%
  ScrollLab.PriceHistoryChart..ctor                             26.0     4%

Hottest functions                                                 ms
  ucrtbase.dll!sin                                             212.0    36%
  ucrtbase.dll!__remainder_piby2_fma3_bdl                       83.0    14%
  ScrollLab.PriceHistoryChart.MeasureOverride                   59.0    10%
```

One function of the app takes almost three quarters of this frame, and most of that is
calculating sines. The `cpu` view goes on from there:

```powershell
winapp perf analyze .\traces\startup --view cpu --id c11 --filter PriceHistoryChart.MeasureOverride
winapp perf analyze .\traces\startup --view cpu --id c11 --sort inclusive
winapp perf analyze .\traces\startup --view cpu --id c11 --depth 10
```

- `--filter` shows who calls a function and what it calls.
- `--sort inclusive` lists the functions first that took longest together with everything they
  call. By default, the order is the time in the function itself.
- `--depth` shows the calls as a tree. It leaves out calls that only lead to one other call, but
  not those of your app.

Without `--id`, `cpu` covers all threads and the whole recording. `--thread` or a time range
narrows it. A thread that waits doesn't run, so
[waiting](#find-out-what-the-ui-thread-waited-for) doesn't appear here. A call shorter than a
millisecond can be missing.

### Get function names

C# functions have their names in the recording. Other code needs symbol files:

| Code | What to do |
|---|---|
| Windows, WinUI, and the .NET runtime | Add `--symbols`. winapp downloads the files from Microsoft's symbol server and keeps them in `%TEMP%\symbols`. The first time can take several minutes |
| Your C++ code | Nothing, as long as the `.pdb` files are still in the folder the app was built to |
| Other C++ code | Add `--symbol-path` with the folder or symbol server that has the files. Separate several with `;` |

The names stay with the recording, so the next question doesn't need the option again. Functions
without a name are counted together and shown as their DLL, such as `DWrite.dll (no symbols)`.

## Find out what the UI thread waited for

```powershell
winapp run . --profile .\traces\startup --profile-waits --detach
winapp perf analyze .\traces\startup --view explain
winapp perf analyze .\traces\startup --view waits --id r1106
```

When `explain --id` shows that the UI thread was **not running** for much of a frame or region, it
waited. The `waits` view shows where, for how long, and for what:

```text
Region r1106, Frame::Navigating: 531.9 ms on UI thread 5676
  Running on the CPU                               152.7    29%
  Waiting                                          378.5    71%
  Ready, but no CPU was free                         0.8     0%

Where the thread waited                               ms          times
  WaitLab.OrdersPage.LoadOrders                    190.4    36%       2
    for another thread of the app, the longest one until it ran WaitLab.OrderStore.ReadAllAsync
  WaitLab.OrderCache.Totals                        105.0    20%       2
    for another thread of the app, the longest one until it ran WaitLab.OrderCache.Refresh
  WaitLab.Retry.WaitBeforeRetry                     62.8    12%       1
    for a sleep to end
```

This page took half a second to open, but the UI thread worked for less than a third of that time.
`LoadOrders` blocks the thread until a background task has read the orders, `Totals` waits for a
lock that `Refresh` holds, and `WaitBeforeRetry` sleeps. With `await` instead, the app would keep
responding.

- A wait is listed under your function that led to it. If none did, it's listed under the DLL that
  waited, such as `Microsoft.UI.Xaml.dll`.
- **until it ran** names the function in which the other thread ended the wait.
- **Ready, but no CPU was free** is time in which the UI thread could run, but other threads used
  all processors.
- `--json` also has the calls around the longest wait of each row.

`--profile-waits` records the functions and DLLs too, so the other views on this page also work. It
needs administrator approval and stops after 10 seconds unless you add `--profile-duration-sec`,
because it notes each switch between threads. For a running app, use
`winapp perf start --app MyWinUIApp --waits --output .\traces\scroll`.

The first answer about a frame, region, or time range takes some seconds. The recording keeps it.

### Find out what blocked a click

WinUI has no event for a click or a timer, so a handler that blocks the UI thread is in no frame or
region. `explain` then says when the window didn't respond, and how to look into that time:

```text
The window didn't respond from 8503 to 8846 ms. Most of that time is in no frame
or region, as when a click handler blocks the UI thread. To see what ran, use
--view cpu or --view waits with --thread 41504 --from-ms 8152 --to-ms 8946.
```

`waits` accepts a time range instead of `--id`, for any thread. In this app, the click handler called
`WaitForCache`, which waited for a lock that `RefreshCache` held:

```text
  CppWinUIApp.exe!Prices::WaitForCache              92.6    12%       1
    for another thread of the app, until it ran CppWinUIApp.exe!Prices::RefreshCache
```

## See which DLLs were loaded

```powershell
winapp perf analyze .\traces\startup --view dlls --from-ms 1100 --to-ms 1300
```

```text
DLL                                                   loaded at ms  disk reads
  Microsoft.UI.Xaml.Controls.dll                           1,145.6           0
  System.Linq.Expressions.dll                              1,154.9           0
  System.Linq.dll                                          1,181.1           0
```

A recording made with `--profile-stacks all` also has every DLL your app loaded, and when.
**Disk reads** count how often Windows had to read a part of the DLL from the disk while the app
used it. They make the first start after a restart of the computer slower than the next ones.
`--sort disk-reads` lists the DLLs with the most of them first. `--filter` finds DLLs by a part of
their path.

## Choose a view

| View | Question it answers | Options |
|---|---|---|
| `launch` | Which step of the launch took longest? Needs `run --profile-mode elevated` or `perf start --launch`, which record from the start | |
| `explain` | Which frames and regions took longest, and where did the time of one go? | `--id`, `--min-frame-ms`, `--symbols`, `--symbol-path` |
| `cpu` | Which functions used the CPU, who called them, and what did they call? Needs `--profile-stacks all` | `--id`, `--thread`, `--sort`, `--filter`, `--depth`, `--symbols`, `--symbol-path` |
| `waits` | Where did a thread wait, for how long, and for what? Needs `--profile-waits` | `--id`, `--thread`, `--symbols`, `--symbol-path` |
| `dlls` | Which DLLs were loaded, and when? Needs `--profile-stacks all` | `--filter`, `--sort disk-reads` |
| `regions` | Which operations ran in each region? | `--id` |
| `objects` | Which elements and visuals does the recording mention, and what happened to one? | `--type`, `--filter`, `--family element` or `visual`, `--id`, `--element` |
| `raw-events` | Which events were recorded, with all their fields? | `--id`, `--thread`, `--filter`, `--family xaml`, `composition`, or `other` |

All of them accept `--limit`, `--offset`, `--max-bytes`, and `--json` like the
[other views](winui-performance.md#analyze-the-recording). All except `launch` and `objects`
also accept a time range.

- A frame has the same ID here and in the other views, such as `c11`. A frame that only this
  page's views know is `f12`. Regions are `r262`, and objects are `o17`.
- `raw-events` first lists how often each event was recorded. Add `--id`, `--thread`, or a time
  range to get the events themselves.
- `objects --filter Quotes` finds elements by their `x:Name`. `--id o17` lists the events of one.
  `--element 0x22E82A10B40` finds an object by the address that `raw-events` or a debugger shows.
- A step or an event the recording doesn't have is listed as missing, not as zero.

## Allow WinUI Profiler

These views use WinUI Profiler, a tool from the
[WinUI repository](https://github.com/microsoft/microsoft-ui-xaml/tree/main/tools/WinUIProfiler).
winapp asks before the first use, then downloads its source code and builds it. That takes about
half a minute and needs Git and the .NET SDK 10.0.403 or a later 10.0 version. The other views of
`perf analyze` don't need it.

A script or agent can't answer that question. Allow it once for your account:

```powershell
winapp config set perf.profiler allow
```

`off` turns it off, and `ask` goes back to asking. Without permission, a view fails with exit
code 1 and, with `--json`, the error code `profiler_consent_required`. If the build fails or WinUI
Profiler is turned off, the error code is `profiler_unavailable`. What the build downloads and
where it stays is described in the
[security guidance](../security.md#winui-profiler).

To use a profiler you built yourself, set `WINAPP_PROFILER_DIR` to the folder with
`WinUIProfiler.Cli.exe`. winapp then never asks or builds.

## Share a recording

The first of these views reads `trace.etl` and keeps the result in the recording's `profiler`
folder. That takes a few seconds; later questions use the folder. winapp creates it again when
you delete it.

To let someone else look at a recording, send `capture.json` and the `profiler` folder without
`trace.etl`. The views on this page work on the copy, `waits` only for what you already asked
about. Look through it first: like `trace.etl`, the folder contains texts from your
app, such as labels, item names, and text typed into text boxes, and the names of the folders your
app and its DLLs were in. The answers of `waits` also name other programs the app waited for.

## Troubleshooting

| Problem | Action |
|---|---|
| `launch` says the recording doesn't have the launch | Record with `winapp run --profile <folder> --profile-mode elevated` or `winapp perf start --launch`. Attaching to a running app can't show how it started |
| A launch step is listed under "Not in this recording" | The app didn't reach it before the recording ended, or its WinUI version doesn't report it |
| `explain --id` says that a frame was already running | The recording began in the middle of that frame. Choose another one |
| `cpu` or `dlls` says that nothing was recorded | Record again with `--profile-stacks all` |
| `waits` says that the recording has no thread waits | Record again with `--profile-waits` |
| Functions are listed as "(no symbols)" or "unknown code" | See [Get function names](#get-function-names). C# code is "unknown" when the recording lost the names, or when another tool made the recording without them |
| The answer says that events are missing | The recording lost events or has more than WinUI Profiler keeps. Record a shorter scenario |
| "WinUI Profiler could not be built" | The message names what is missing. Install it and run the command again |
