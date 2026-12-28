# How Thread::Insight works

An overview for new readers of the code. The names in brackets are files and functions to search for.

Colours in the pictures: **blue** is your program, **green** is shared memory, **orange** is the viewer.

## Overview

![Your program with the runtime writes to shared memory, the viewer reads it](images/arch-overview.svg)

Thread::Insight has two parts:

- **The runtime**, `ThreadInsightRuntime.dll` (C++ and assembler, `src/ThreadInsight.Runtime`). The program loads it. It writes down
  which functions each thread calls and which Windows functions it waits in.
- **The viewer**, `ThreadInsight.exe` (C#, WPF, .NET 10, `src/ThreadInsight.*`). It reads that data and shows it.

The program is compiled with the MSVC switches `/Gh /GH`: every function then calls `_penter` at its start and
`_pexit` at its end, and the runtime provides both.

The two parts share named memory and a few named events, nothing else. The memory has three blocks
(layout: `lv_shared.h`; the viewer's side: `SharedBlock.cs`, `OsCalls.cs`):

| Block | What is in it |
|---|---|
| `Local\ThreadInsight_<pid>` | a header and 4,096 thread slots, each with its **pair table** |
| `Local\ThreadInsight_<pid>_events` | an **event ring** for each slot |
| `Local\ThreadInsight_<pid>_os` | the **OS block**: names, locks, thread starts, and what the viewer tells the runtime |

The blocks are large, but only address space is reserved. Memory is taken when a thread needs it.

## The runtime

### One call

![What happens at a function's entry and exit](images/arch-call.svg)

Every call is **counted** in the pair table. Only some calls are also **recorded** as events, because events take more
time and room. A call is not recorded when

- it is deeper than the **recording depth**, which the viewer sets (Windows calls are recorded at any depth), or
- its function is **muted**, because it is called too often.

The most frequent case is handled in assembler (`lv_hooks.asm`), the rest in `lv_on_enter` and `lv_on_exit`
(`lv_runtime.cpp`).

### Each thread

![Private memory and shared memory of a thread](images/arch-thread.svg)

A thread writes only to its own stack, table and ring, so threads do not wait for each other in the hooks.

- **Shadow stack** (`ThreadState`): the calls that run now. The top frame is the caller of the next call.
- **Pair table** (`Edge`): one line for each pair of caller and callee.
- **Event ring** (`Event`): single calls with their time.
- **Slot** (`ThreadSlot`): a thread takes one at its first hooked call. When the thread has ended, another one can use
  the slot; its **generation** tells the two apart. If more than 4,096 threads run at once, the others are not shown,
  and the viewer says how many.

### The event ring

![Reading and writing the ring, and what happens when it is full](images/arch-ring.svg)

One thread writes and one viewer reads, so no lock is needed (`record`, `SharedBlock.ReadEvents`). After copying events,
the viewer checks that they were not overwritten meanwhile.

Events can be lost when a program makes far more calls than the viewer can read. The counts in the pair table stay
right.

### Windows calls

![Import tables lead to the hooks, the hooks fill the OS block](images/arch-os.svg)

Files, sockets, waits, locks, signals and thread starts are Windows functions without `_penter`. The runtime
changes the import tables, so that calls to them go through its own functions (`lv_os.cpp`). This is done for the .exe,
the DLLs in its folder, every other DLL with hooks, the C and C++ runtime and Qt.

### Asleep and awake

Without a viewer the hooks sleep: they return at once. A small thread of the runtime (`watch_viewer`) looks five times a
second whether a viewer is there.

- **Attach to a running program:** the hooks wake up, and each thread rebuilds its shadow stack from its real stack
  at its next hooked call.
- **Start under a waiting viewer:** the program records from its first call and waits at that call until the viewer
  is ready.

## The viewer

### Threads and data flow

![Drain thread, poll thread and UI thread](images/arch-viewer.svg)

- **Drain thread** (`LiveSession.DrainLoop`): empties the rings often, so that they do not overflow. When the queue is
  full, it stops reading until there is room.
- **Poll thread** (`LiveSession.cs`, `LiveModel.Update`): makes one update after the other. It also decides what
  the runtime records: it mutes functions that are called very often, and sets the recording depth to the deepest wait
  plus 3.
- **UI thread** (`MainWindow.xaml.cs`): shows the newest snapshot. Between two pages it only updates the numbers.

### From events to a box

![Events become stacks, stacks become one call tree](images/arch-trees.svg)

| Step | Code |
|---|---|
| Names of functions, from the .pdb files | `SymbolResolver.cs`, `FunctionInfo.cs` |
| Which threads belong together (their **kind**) | `FlowAnalysis.cs` |
| Stacks, waits and who woke whom | `Story.cs`, `Wakes.cs`, `WaitGraph.cs` |
| Call trees | `CallTree.cs`, `TreeReuse.cs` |
| Files and sockets | `IoTree.cs`, `OsCalls.cs` |
| Boxes, thread tree | `ParallelStacksView.cs`, `ThreadOverview.cs` |

## Folders

| Folder | Content |
|---|---|
| `src/ThreadInsight.Runtime` | the runtime and its `build.cmd` |
| `src/integration` | what a project needs for the hooks (`ThreadInsight.targets`, `Set-ThreadInsight.ps1`) |
| `src/ThreadInsight.Core` | the viewer: reading and analysis, no window |
| `src/ThreadInsight.Diagram` | the viewer: the pages |
| `src/ThreadInsight.App` | the viewer: window, settings, command line |
| `src/ThreadInsight.Vsix` | the Visual Studio extension: turns the hooks on, builds, starts viewer and program |
| `tests` | example programs and checks; `Run-AllTests.ps1` runs everything |
| `docs` | this description, pictures and the demo video |

How to use the viewer, and its known limits: [GUIDE.md](GUIDE.md). How to build it: [BUILD.md](../BUILD.md).

## Words used in the code

| Word | Meaning |
|---|---|
| pair, edge | one caller and callee, with count and time |
| event | the start or end of one recorded call |
| slot, generation | a thread's place in shared memory, and which thread has it |
| muted | calls are counted but not recorded |
| kind | all threads that start in the same function; one box |
| story | what the events tell: stacks, waits, who woke whom |
| snapshot | the result of one update, for the window |
| box, row | what the page draws for a kind and for a call |
