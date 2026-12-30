# Explain a slow launch or frame

These `perf analyze` views use WinUI Profiler. They answer what the other views can't: which launch
step was slow, and where all the time of one frame went.

## Before the first query

If a query fails with the code `profiler_consent_required`, ask the user. winapp would download the
source code of WinUI Profiler from github.com/microsoft/microsoft-ui-xaml and build it, once for each
winapp version. After they agree, run the command below and repeat the query. Never run it unasked.

```powershell
winapp config set perf.profiler allow
```

`profiler_unavailable` means it is turned off or can't be built. The message says what is missing.

## Slow launch

Only a recording made with `winapp run <project> --profile <folder> --profile-mode elevated` has the
launch. Stop it before you analyze.

```powershell
winapp perf analyze .\traces\startup --view launch --json
winapp perf analyze .\traces\startup --view explain --id c11 --json
```

`launch.longestStepId` names the slowest step, and `launch.firstFrameId` the frame to explain next. In
`explain`, the rows add up to the whole frame: a step's `ms` leaves out the steps inside it, and
`inclusiveMs` has them. These are elapsed times, not CPU times.

## Slow frame

```powershell
winapp perf analyze .\traces\scroll --view explain --min-frame-ms 16.67 --json
winapp perf analyze .\traces\scroll --view explain --id c3273 --json
winapp perf analyze .\traces\scroll --view raw-events --id c3273 --family xaml --json
```

Without `--id`, `explain` lists frames (`c11`) and regions (`r262`), longest first. A region starts at
a navigation, a first load, a flyout or dialog, or a focus change, and ends with the frame after it.
`--view regions --id r262` lists what ran in it.

A frame has the same ID in `frames`, `hotspots`, and here. `f12` is a frame that only these views have.

## Elements and events

- `--view objects --filter <x:Name>` or `--type <type>` finds elements the recording mentions;
  `--view objects --id o17` lists the events of one.
- `--view raw-events` without a selection only counts events. Add `--id`, `--thread`, or a time range
  to read them, and `--filter <event name>` to stay within the byte budget.

A step in `launch.notReached`, an empty list with a reason in `limitations`, or `coverage.complete: false`
is missing evidence, not zero.
