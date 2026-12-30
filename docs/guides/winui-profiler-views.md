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

## Find large textures, repeated drawing, and endless animations

An app can be busy while its screen looks still. These views show what WinUI keeps drawing. The app
needs a WinUI version newer than Windows App SDK 2.7.2. With an older one, they say what is missing.

```powershell
winapp perf analyze .\traces\album --view textures
```

```text
Textures  size          format                     KB  elements  surfaces
  t380    2048 x 1120   B8G8R8A8_UNORM          8,960         1         1
    Image Banner (o16)
  t374    1024 x 1024   B8G8R8A8_UNORM          4,096        12         3
    Image Thumbnail (o56), Image Thumbnail (o60), Image Thumbnail (o64) and 9 more
  t121    704 x 704     A8_UNORM                  484        10       424
    TextBlock Status (o20) x413, TextBlock (o36) x2, ContentPresenter (o37) x2 and 7 more
```

WinUI draws images, text, and shapes into **surfaces**. A **texture** is the graphics memory that one
or more surfaces are in. Here, `Banner` has almost 9 MB for itself, while twelve thumbnails share 4 MB.

The text `Status` got 413 surfaces in 14 seconds, although it never changed. The bar in front of it has
an animated width. That moves the text in every frame, and WinUI draws it again each time. The
animation is still running:

```powershell
winapp perf analyze .\traces\album --view animations
```

```text
1 of 2 storyboards still ran when the recording ended.

Running storyboards                        from ms      for ms  animations
  a1      LoadingPulse                     1,085.4    12,942.6           2  independent
```

A storyboard that repeats forever goes on until the app stops it, even when nobody sees it.
**independent** means that at least one of its animations runs without the UI thread. `--id a1` lists
its animations, the elements they change, and when it started, paused, or stopped.

- `textures --family surfaces` lists the elements with the most surfaces first, and `--family shared`
  the textures that several elements use.
- `textures --element o16` shows which textures an element used, and when. `--id t374` shows the same for
  one texture. A **brush** fills an element, for example with the picture of an `Image`. A **mask** gives
  text and shapes their form.
- The memory of textures is only in recordings made with `--profile-mode elevated`. The list covers the
  whole recording. A snapshot shows [the textures of one moment](#see-the-textures-of-one-moment).
- `composition` counts the visuals, brushes, and other objects that WinUI created to show the app.
  Compare two recordings to see what a change adds. `--family winui` or `--family native` lists the
  objects, and `--id n34` shows one of them.

## Compare before and after a change

Record the launch before and after you change your app, and compare the two recordings:

```powershell
winapp perf compare .\traces\before .\traces\after
```

Launch times differ from run to run, also without a change. Record each side at least three times
to tell a real difference from chance:

```powershell
winapp perf compare --before .\traces\before1 .\traces\before2 .\traces\before3 `
    --after .\traces\after1 .\traces\after2 .\traces\after3
```

```text
Launch: median 1,155.3 ms before, 940.5 ms after, 214.8 ms faster (-19%)
First frame: median 646.6 ms before, 422.2 ms after, 224.5 ms faster (-35%)

All recordings of a side, ms           lowest     median    highest        P95
  Launch before                       1,136.0    1,155.3    1,229.9    1,229.9
  Launch after                          904.7      940.5      999.1      999.1

Where the first frame's time went     before ms   after ms  change ms       %
  MeasureOverride                         521.4      231.9     -289.6    -56%
  LoadTemplateContent                      50.2       75.6      +25.4    +51%
  ApplyTemplate                            16.4       34.4      +18.0   +110%
```

Even the slowest launch after the change (999 ms) is faster than the fastest one before it
(1,136 ms). If the two ranges overlap, make more recordings before you trust the difference. The
last table lists the biggest changes first: measuring elements takes 290 ms less, and loading
templates 25 ms more. The answer also compares each launch step.

Record both sides the same way: the same mode, options, build configuration, and window size.
winapp warns when the recording options, the WinUI versions, or the apps differ.

The exit code is 0 also when the app got slower. A script can read `launch.total.changeMs` from the
`--json` answer. Exit code 1 means that a recording is incomplete or the command failed.

### Compare another frame or region

A recording of an app that was already running has no launch. For it, or for anything that happens
after the launch, name the frame or region to compare in each recording. `explain` lists their IDs:

```powershell
winapp perf analyze .\traces\scroll1 --view explain
winapp perf analyze .\traces\scroll2 --view explain
winapp perf compare .\traces\scroll1 .\traces\scroll2 --before-id c3273 --after-id c2981
```

Choose frames that did the same thing, such as opening the same page. winapp can't tell which ones
belong together.
With several recordings on each side, give one ID for each, in the order of the folders:
`--before-id c3273 c3310 --after-id c2981 c3004`.

## See which elements an app has

A recording shows what your app did. A snapshot shows what is in its window: every element
that exists at that moment, with its size, `x:Name`, and other properties. Take one before and
one after the part you look into, while the recording runs:

```powershell
winapp perf snapshot CAPTURE_ID --name before
# Scroll, open a page, ...
winapp perf snapshot CAPTURE_ID --name after
winapp perf analyze .\traces\scroll --view tree
```

`tree` shows the newest snapshot. `--id before` or `--id s1` shows another one:

```text
Snapshot s2 (after) at 9,741 ms: 704 elements

ID      Element
1       Grid  1856 x 1152
2         TextBlock "Market watch"  174 x 37.2
3         StackPanel  1792 x 32
4           Button RunScroll  159 x 32
5             ContentPresenter ContentPresenter  159 x 32
6               TextBlock "Run scrolling scenario"  134.9 x 18.6
7           TextBlock Status "Scrolling: row 145"  107.6 x 18.6
8         ListView Quotes  1792 x 994
```

These options show a part of the tree:

```powershell
winapp perf analyze .\traces\scroll --view tree --type Controls.ListViewItem
winapp perf analyze .\traces\scroll --view tree --filter Quotes
winapp perf analyze .\traces\scroll --view tree --element 17 --depth 5
```

- `--type` finds elements by a part of their type name, and the answer says how many there are.
  A list with thousands of rows should only have items for the rows near the visible ones.
- `--filter` finds elements by their `x:Name`.
- `--element` shows one element: its properties, what it is inside of, and what is inside it,
  `--depth` levels deep. Its number is only valid in this snapshot.
- `--family composition` shows the visuals that WinUI draws, instead of the elements.

A snapshot only has what exists at that moment. A list, for example, creates its items when they
come into view. The UI thread waits while a snapshot is taken, about 50 ms for 1,000 elements, so
take it before or after the part you measure, not in the middle of it.

### Take several snapshots

```powershell
winapp perf snapshot CAPTURE_ID --name idle --every 5 --count 3
winapp perf analyze .\traces\scroll --view snapshots
```

This takes three snapshots, one every 5 seconds. `snapshots` lists all of the recording:

```text
Snapshots                                   at ms  elements  visuals
  s1    before                              1,409       704      676
  s2    after                               9,741       704      687
  s3    idle                               23,250       711      689
  s4    idle-2                             28,262       711      689
  s5    idle-3                             33,273       711      689
```

If the number of elements keeps growing while the app shows the same page, it adds elements and
never removes them. A recording can have 100 snapshots.

### See the textures of one moment

When the recording has ended, `tree-resources` tells which textures the app had when a snapshot was
taken. Here, the WinUI Gallery shows its page with all controls:

```powershell
winapp perf analyze .\traces\gallery --view tree-resources --id all-controls
```

```text
Snapshot s2 (all-controls) at 36,975 ms: 71 textures, at least 22,268 KB

Textures  size          format                      KB
  t3060   1856 x 1184   R8G8B8A8_UNORM           8,584
  t2970   1568 x 1024   B8G8R8A8_UNORM           6,272
  t3057   1568 x 1024   B8G8R8A8_UNORM           6,272
  t973    1024 x 1024   B8G8R8A8_UNORM           4,096
```

The memory needs a recording made with `--profile-mode elevated`. Such a recording also has the number
of composition objects of each type, such as visuals and brushes. WinUI versions newer than Windows App
SDK 2.7.2 tell the names of these types and count what they create. With older ones, the types only
have numbers, such as `type 180`.

### Take a snapshot without a recording

```powershell
winapp perf snapshot --app MyApp --output .\tree.json
winapp perf analyze .\tree.json
```

`--app` accepts a process name, window title, or process ID. The view `tree` works on such a file.
Textures are only known for snapshots of a recording.

Snapshots work for WinUI 3 apps that are built for x64 or ARM64 and have an open window. You need
administrator rights only when the app runs as administrator.

### Compare two snapshots

```powershell
winapp perf compare .\traces\scroll\snapshots\before.json .\traces\scroll\snapshots\after.json
```

Both snapshots must be from the same run of the app. This is what opening another page changed:

```text
Elements: 1,116 before, 1,616 after
  897 added, 397 removed, 4 with other property values, 78 replaced, 637 unchanged

before  after   Element
196     196     Rectangle SelectionIndicator, in Grid (195)
                  opacity: 1 -> 0
718             ScrollViewer, in Grid (717), removed with 396 elements inside it
        718     Grid HeaderGrid, in Grid (717), added with 2 elements inside it
        721     GridView itemGridView, in Grid (717), added with 893 elements inside it
```

- `--element 721 --side after` shows one element with its properties, and what changed inside it.
  An element can have another number in each snapshot, so `--side` says which one you mean.
- `--changes added` lists every added element, also those inside another added one. It also accepts
  `removed`, `properties`, `moved`, `reordered`, `replaced`, or several of them with commas.
- **Moved** elements are inside another element than before. **Reordered** ones have another place
  among the elements next to them, such as the items of a list that scrolled.
- **Replaced** means that the same type is at the same place, but it is another object. A control,
  such as a `ListViewItem`, was then created again. WinUI also replaces the objects of other
  elements, such as a `Grid` or `TextBlock`, while they stay on the screen.
- `--family composition` compares the visuals.

For two snapshots of one recording, the answer also has the textures that came and went, and the types
of composition objects whose number changed:

```text
Textures: 34 before (20,956 KB), 71 after (22,268 KB)
  38 added, 1 removed

 before KB  after KB  Texture
                 668  t4865, 928 x 736, A8_UNORM, added
                 668  t5610, 928 x 736, A8_UNORM, added
                 644  t3072, 896 x 736, A8_UNORM, added
                 644  t3075, 896 x 736, A8_UNORM, added
        12            t3055, 8 x 1033, A8_UNORM, removed
```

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
| `textures` | Which textures are large, and which elements are drawn again and again? | `--family textures`, `surfaces`, or `shared`, `--id`, `--element` |
| `animations` | Which storyboards still ran at the end, and what did one do? | `--id` |
| `composition` | How many visuals, brushes, and other composition objects were created? | `--family winui` or `native`, `--id` |
| `raw-events` | Which events were recorded, with all their fields? | `--id`, `--thread`, `--filter`, `--family xaml`, `composition`, or `other` |
| `snapshots` | Which snapshots does the recording have, and how many elements are in each? | |
| `tree` | Which elements or visuals did the app have in a snapshot? | `--id`, `--type`, `--filter`, `--element`, `--depth`, `--family xaml` or `composition` |
| `tree-resources` | Which textures did the app have when a snapshot was taken, and how many visuals and brushes? | `--id` |

All of them accept `--limit`, `--offset`, `--max-bytes`, and `--json` like the
[other views](winui-performance.md#analyze-the-recording). `explain`, `cpu`, `waits`, `dlls`,
`regions`, and `raw-events` also accept a time range.

- A frame has the same ID here and in the other views, such as `c11`. A frame that only this
  page's views know is `f12`. Regions are `r262`, objects `o17`, textures `t374`, storyboards `a1`,
  composition objects `n34`, and snapshots `s1`.
- `raw-events` first lists how often each event was recorded. Add `--id`, `--thread`, or a time
  range to get the events themselves.
- `objects --filter Quotes` finds elements by their `x:Name`. `--id o17` lists the events of one.
  `--element 0x22E82A10B40` finds an object by the address that `raw-events` or a debugger shows.
- A step or an event the recording doesn't have is listed as missing, not as zero.

## Browse a recording yourself

```powershell
winapp perf open .\traces\scroll
```

This shows a finished recording in the desktop app of WinUI Profiler. There you can go through its
frames, elements, and events in a window, without a command for each question.

The app doesn't show what winapp adds to a recording: markers, window response times, process
counters, and snapshots. Use `perf analyze` for those.

## Allow WinUI Profiler

The commands on this page use WinUI Profiler, a tool from the
[WinUI repository](https://github.com/microsoft/microsoft-ui-xaml/tree/main/tools/WinUIProfiler).
winapp asks before the first use, then downloads its source code and builds it. That takes about
half a minute and needs Git and the .NET SDK 10.0.403 or a later 10.0 version. The other views of
`perf analyze` don't need it.

Some commands need more of WinUI Profiler, which winapp builds when you use them for the first
time:

- `perf snapshot`, and recording an app
  [with your own WinUI DLLs](winui-performance.md#see-what-your-winui-build-changes), need its C++
  parts.
- `perf open` needs its desktop app.

Each of the two takes about three minutes and also needs Windows 11, PowerShell, the Windows SDK
10.0.26100.0, and Visual Studio 2022 or 2026 (or its Build Tools) with the C++ tools for x64 and
ARM64.

A script or agent can't answer winapp's question. Allow it once for your account:

```powershell
winapp config set perf.profiler allow
```

`off` turns it off, and `ask` goes back to asking. Without permission, the command fails with exit
code 1 and, with `--json`, the error code `profiler_consent_required`. If the build fails or WinUI
Profiler is turned off, the error code is `profiler_unavailable`. What the build downloads and
where it stays is described in the
[security guidance](../security.md#winui-profiler).

To use a profiler you built yourself, set `WINAPP_PROFILER_DIR` to the folder with
`WinUIProfiler.Cli.exe`. winapp then never asks or builds. For `perf open`, copy the
folder with your `WinUIProfiler.App.exe` into it and name it `App`.

## Import a recording from another tool

```powershell
# wpr needs a terminal that runs as administrator. Start your app after this command.
wpr -start XAMLActivity -filemode
# Wait until the first window is usable.
wpr -stop .\startup.etl

winapp perf import .\startup.etl
winapp perf import .\startup.etl --app MyApp --output .\traces\startup
winapp perf analyze .\traces\startup --view launch
```

`wpr` is the Windows Performance Recorder, a part of Windows that records all programs. The first
`import` lists those that use WinUI and writes nothing:

```text
App                                PID  WinUI events  Launch    WinUI
  MyApp.exe                      50784       151,981  recorded  3.2.3.2609
  explorer.exe                   15028        31,425            2.9.2603.18001
```

The second makes a recording of one of them that `perf analyze` can use. "recorded" means that the
app started while `wpr` was running, so `launch` works on it.

- Traces from PerfView and other tools work too, if they have the events of
  `Microsoft-Windows-XAML`. If a trace has no app names, use the PID with `--app`.
- Keep it short. In a trace over 1 GB, only the views on this page work. `wpr` can reach that
  within half a minute when it also records the CPU (`-start CPU`).
- winapp measures window response times and process counters itself, so an imported recording
  doesn't have them.
- winapp leaves your file as it is and puts a full copy into the recording, `trace.etl`. It has the
  names and command lines of all programs that ran, not only of your app.

A session file that WinUI Profiler saved has only one app, so it needs no `--app`:

```powershell
winapp perf import .\session.sqlite --output .\traces\scroll
```

winapp reads it with WinUI Profiler. It also copies the trace that the session was made from, if
that is still in its place. Without the trace, only the views on this page work.

## Share a recording

The first command on this page that reads `trace.etl` keeps the result in the recording's `profiler`
folder. That takes a few seconds; later ones use the folder. winapp creates it again when you
delete it. Only an imported session file can't be created again, so keep that folder. `snapshots` and
`tree` don't need it.

To let someone else look at a recording, send `capture.json` and the folders `profiler` and
`snapshots` without `trace.etl`. The views on this page and `perf compare` work on the copy, `waits`
only for what you already asked about. Look through it first: like `trace.etl`,
the `profiler` folder contains texts from your app, such as labels, item names, and text typed into
text boxes, and the names of the folders your app and its DLLs were in. Of the other programs in the
trace it has only the one that started your app, but the answers of `waits` also name those the app
waited for. Snapshots contain the labels and item names, too.

## Troubleshooting

| Problem | Action |
|---|---|
| `launch` says the recording doesn't have the launch | Record with `winapp run --profile <folder> --profile-mode elevated` or `winapp perf start --launch`. Attaching to a running app can't show how it started |
| A launch step is listed under "Not in this recording" | The app didn't reach it before the recording ended, or its WinUI version doesn't report it |
| `explain --id` says that a frame was already running | The recording began in the middle of that frame. Choose another one |
| `cpu` or `dlls` says that nothing was recorded | Record again with `--profile-stacks all` |
| `waits` says that the recording has no thread waits | Record again with `--profile-waits` |
| `textures`, `animations`, or `composition` says that the app's WinUI version doesn't report something | Update the app to a Windows App SDK newer than 2.7.2 and record again |
| `textures` shows no memory | Record again with `--profile-mode elevated` |
| Functions are listed as "(no symbols)" or "unknown code" | See [Get function names](#get-function-names). C# code is "unknown" when the recording lost the names, or when another tool made the recording without them |
| The answer says that events are missing | The recording lost events or has more than WinUI Profiler keeps. Record a shorter scenario |
| `tree` doesn't show an element you see in your code | It didn't exist when the snapshot was taken, for example because it is on another page. Open that page and take another snapshot |
| An element's type is `IUIElementOverrides` | It is a class of your app. Give it an `x:Name` to recognize it |
| `perf compare` shows a difference although nothing changed | Launch times differ from run to run. Record each side several times and use `--before` and `--after` |
| `perf compare` says that two snapshots are from different runs | After a restart all elements are new. Take both snapshots while the same app keeps running |
| `perf snapshot` says that the app runs as administrator | Run winapp as administrator too, or start the app without administrator rights |
| "WinUI Profiler could not be built" | The message names what is missing. Install it and run the command again |
