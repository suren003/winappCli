# Explain a slow launch or frame

These `perf analyze` views, `perf snapshot`, and `perf compare` use WinUI Profiler. They answer what
the other views can't: which launch step was slow, where all the time of one frame went, which
functions used the CPU, what the UI thread waited for, what WinUI keeps drawing, which elements the
app had, and what a change made slower or faster.

## Before the first query

If a query fails with the code `profiler_consent_required`, ask the user. winapp would download the
source code of WinUI Profiler from github.com/microsoft/microsoft-ui-xaml and build it, once for each
winapp version. After they agree, run the command below and repeat the query. Never run it unasked.

```powershell
winapp config set perf.profiler allow
```

`profiler_unavailable` means it is turned off or can't be built. The message says what is missing.
The first `perf snapshot` also builds C++ parts, which takes about three minutes and needs Visual
Studio, so allow the command that long.

## Slow launch

Only a recording made with `winapp run <project> --profile <folder> --profile-mode elevated` or
`winapp perf start --launch <exe or app ID> --output <folder>` has the launch. Stop it before you analyze.
To start the app with the user's own build of WinUI, add `--profile-winui <folder>` or `--winui <folder>`; see
[what it needs](https://github.com/microsoft/WinAppCli/blob/main/docs/guides/winui-performance.md#see-what-your-winui-build-changes).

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

## Slow functions

Record with `--profile-stacks all` (`run`) or `--stacks all` (`perf start`), which shows a UAC prompt.
Then `explain --id` also returns `appFunctions` (the app's own functions with everything they call),
`hottestFunctions`, and in `cpu` how long the thread ran (`runningMs`) and how long it didn't
(`notRunningMs`).

```powershell
winapp perf analyze .\traces\startup --view explain --id c11 --symbols --json
winapp perf analyze .\traces\startup --view cpu --id c11 --sort inclusive --json
winapp perf analyze .\traces\startup --view cpu --id c11 --filter PriceHistoryChart.MeasureOverride --json
winapp perf analyze .\traces\startup --view dlls --json
```

- `--filter` returns rows of the kind `caller` and `callee`, and the function itself in `cpu.function`.
  `--depth 10` returns the calls as a tree, without those that only lead to one other call.
- C# functions and the app's own C++ functions have names. For those of Windows, WinUI, and .NET, add
  `--symbols` once per recording. It downloads files from Microsoft's symbol server, which can take
  several minutes, so allow the command that long.
- A row without `name` stands for all functions of a DLL that have no name. The module `?` is code
  outside of all DLLs, which Windows, .NET, and graphics drivers create while they run.
- `dlls` lists the DLLs in the order the app loaded them. `hardFaults` counts how often Windows read a
  part of one from the disk, which makes the first start after a restart slower. `--sort disk-reads`
  puts the highest first, and `--filter` takes a part of the path.
- These times come from one sample per millisecond. Don't draw conclusions from a few milliseconds.
  Time that a thread waits isn't in them.

## Waits

A large `cpu.notRunningMs` in `explain --id` means that the UI thread waited. Record with
`--profile-waits`, or `--waits` for `perf start`. That includes the functions, needs one UAC prompt,
and stops after 10 seconds unless you set a duration. Then ask about one frame or region:

```powershell
winapp perf analyze .\traces\startup --view waits --id r1106 --json
```

- Each row is one place where the thread waited. `name` and `module` are the app's function that led
  to it or, without one, the DLL that waited. `waitedFor` says what ended it.
- `longest` describes the longest of the row's waits: `wokenBy` is the thread and function that ended
  it, and `stack` has the calls around it, innermost first.
- `waitedFor: "another thread of the app"` means that the UI thread blocked on the app's own work, such
  as `Task.Result` or a lock. Report both functions.
- `waits.readyMs` is time in which the thread could run but all processors were busy. The app's code
  didn't wait then.
- A click or timer handler that blocks the UI thread is in no frame or region. `explain` without `--id`
  then has the time in `limitations`, with the `--thread`, `--from-ms`, and `--to-ms` to use instead of
  `--id` with `waits` and `cpu`.

## Textures, repeated drawing, and running animations

```powershell
winapp perf analyze .\traces\album --view textures --family surfaces --json
winapp perf analyze .\traces\album --view textures --json
winapp perf analyze .\traces\album --view animations --json
```

The app needs a WinUI version newer than Windows App SDK 2.7.2. If it is older, `unavailable` says so.

- `textures --family surfaces` counts the surfaces of each element, most first. Hundreds mean that WinUI
  draws the element again and again. Look for what changes or moves it, such as an animation beside it.
- `textures` lists the largest textures first, with the elements in them. `bytes` is only there with
  `--profile-mode elevated`. Don't add the sizes up; the textures may not have existed at the same time.
  For the memory at one moment, use a snapshot and `--view tree-resources`.
- `--element o20` or `--id t374` lists when an element used a texture, and `endReason` why it ended.
- `animations` lists the storyboards that still ran when the recording ended. `--id a1` returns what one
  animates and its events. The recording can't prove which storyboard keeps the UI thread busy, so
  suggest stopping it and recording again.
- `composition` counts the visuals, brushes, and other objects WinUI created. An object without a release
  isn't a leak.

## Which elements the app has

A snapshot saves the whole element tree at one moment, for example to see how many items a list has
created. Take it while the recording runs, or without a recording into a file of its own:

```powershell
winapp perf snapshot <capture-id> --name before --json
winapp perf analyze .\traces\scroll --view tree --id before --type Controls.ListViewItem --json
winapp perf snapshot --app <pid> --output .\tree.json --json
winapp perf analyze .\tree.json --view tree --json
```

- `snapshots[]` has the `id`, `elements`, `visuals`, and `timeMs` of each. `--view snapshots` lists
  those of a recording.
- `tree` returns the elements in tree order with `depth` and `parentId`, and `total` counts all that
  match. There can be thousands: use `--type`, `--filter <x:Name>`, or `--element <row id>`, which adds
  the properties in `node`, before you follow `nextOffset`.
- The numbers of the elements are only valid in their snapshot. They aren't the IDs of other views.
- `--view tree-resources` lists the textures and composition objects the app had when the snapshot was
  taken. It needs the ended recording around the snapshot, and `--profile-mode elevated` for the sizes.
  `snapshot.textureBytes` is the sum of the known ones, `texturesWithoutSize` counts the others.
- The UI thread waits about 50 ms per 1,000 elements. Take snapshots outside of the marked range.
- `--every <seconds> --count <number>` takes several. If the app closes earlier, the exit code is 1,
  the error code `partial_data`, and `snapshots[]` has those that were saved.

## Compare before and after a change

```powershell
winapp perf compare --before .\b1 .\b2 .\b3 --after .\a1 .\a2 .\a3 --json
winapp perf compare .\traces\before .\traces\after --before-id c3273 --after-id c2981 --json
winapp perf compare .\before.json .\after.json --json
```

- Without IDs it compares the launch and the first frame, so record with
  `run --profile-mode elevated`. For anything else, give one frame or region per recording, in the
  order of the folders. Find the ones of the same action with `explain`; winapp can't tell.
- `launch.total` and `interval` have the median of each side and `changeMs`, negative when the app
  got faster. `rows` lists where the time of the frame changed, biggest change first.
- Launch times differ from run to run. Record each side three times, the same way. With one each, or
  when the ranges from `minMs` to `maxMs` overlap, don't report a gain as proven.
- Report the `warnings`: other options, WinUI versions, or apps on the two sides.
- The exit code is 0 also when the app got slower. It is 1 when a recording is incomplete.
- Two snapshot files must be from the same run of the app. `changes` has the counts. In `rows`, an
  added or removed element stands for everything inside it (`inside`). `replaced` means another
  object at the same place: a control was then created again, for other types it says nothing.
  `--element <row id> --side before` or `after` shows one element. Snapshots of one recording also have
  `textures` and `composition`, which tell what came and went.

## Elements and events in the recording

- `--view objects --filter <x:Name>` or `--type <type>` finds elements the recording mentions;
  `--view objects --id o17` lists the events of one.
- `--view raw-events` without a selection only counts events. Add `--id`, `--thread`, or a time range
  to read them, and `--filter <event name>` to stay within the byte budget.

A step in `launch.notReached`, an empty list with a reason in `limitations`, or `coverage.complete: false`
is missing evidence, not zero.

## For the user to look at

```powershell
winapp perf open .\traces\scroll --json
```

This opens a finished recording in a window on the user's desktop. Run it only when they want to go
through the recording themselves; `perf analyze` answers your own questions. The first time takes about
three minutes, because winapp builds the desktop app of WinUI Profiler, which needs Visual Studio.

## Recording from another tool

```powershell
winapp perf import .\startup.etl --json
winapp perf import .\startup.etl --app 4242 --output .\traces\startup --json
```

Use this when the user already has a trace (`.etl`) from Windows Performance Recorder or PerfView, or a
session (`.sqlite`) from WinUI Profiler. The first command lists the apps in it. Import the one the user
means by its `pid`; `framework: "winui3"` tells it from parts of Windows. A session needs no `--app`.

Query only the views in the result's `views`. For a trace over 1 GB, or a session without its trace, these
are the ones on this page. `coverage.notRecorded` names what the other tool didn't record. The copy
`trace.etl` has the names and command lines of every program that ran, so never send it anywhere without
the user's consent.
