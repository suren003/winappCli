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
thread, not CPU time.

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

## Choose a view

| View | Question it answers | Options |
|---|---|---|
| `launch` | Which step of the launch took longest? Needs `--profile-mode elevated`, which records from the start | |
| `explain` | Which frames and regions took longest, and where did the time of one go? | `--id`, `--min-frame-ms` |
| `regions` | Which operations ran in each region? | `--id` |
| `objects` | Which elements and visuals does the recording mention, and what happened to one? | `--type`, `--filter`, `--family element` or `visual`, `--id`, `--element` |
| `raw-events` | Which events were recorded, with all their fields? | `--id`, `--thread`, `--filter`, `--family xaml`, `composition`, or `other` |

All of them accept `--limit`, `--offset`, `--max-bytes`, and `--json` like the
[other views](winui-performance.md#analyze-the-recording). `explain`, `regions`, and `raw-events`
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
`trace.etl`. All views on this page work on the copy. Look through it first: like `trace.etl`,
the folder contains texts from your app, such as labels, item names, and text typed into
text boxes.

## Troubleshooting

| Problem | Action |
|---|---|
| `launch` says the recording doesn't have the launch | Record with `winapp run --profile <folder> --profile-mode elevated`. Attaching to a running app can't show how it started |
| A launch step is listed under "Not in this recording" | The app didn't reach it before the recording ended, or its WinUI version doesn't report it |
| `explain --id` says that a frame was already running | The recording began in the middle of that frame. Choose another one |
| The answer says that events are missing | The recording lost events or has more than WinUI Profiler keeps. Record a shorter scenario |
| "WinUI Profiler could not be built" | The message names what is missing. Install it and run the command again |
