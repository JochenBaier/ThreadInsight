# Using the viewer

![The viewer with its regions numbered](images/guide.png)

| | Region | |
|---|---|---|
| 1 | **Process** | **Start…** starts a program. Or choose one that runs and attach. **Auto attach** takes the next one that starts. **Freeze** stops the page, not the program. **Reset** forgets everything seen so far. |
| 2 | **Function** | What you can do with the selected row. **Own box** (or a double-click) gives a function its own box. Right-click a row for more, for example **Hide class … everywhere**. |
| 3 | **Workspace** | Open or fold all boxes, show files and sockets (**I/O**), or what ran before and after `main`. |
| 4 | **Threads** | What each thread does now, and its calls per second. Click one to go to its box. The eye shows or hides the box. |
| 5 | **Libraries** | Hidden at first. Check one to see its functions. Functions and classes you hid are here too. |
| 6 | **Search** | Finds functions in all threads. |
| 7 | **Box** | All threads that start in the same function. Drag it to move it. Its menu can split it by thread. |
| 8 | **Calls** | In the order your program makes them. A purple arrow is a loop. |
| 9 | **Counts** | Calls below a row, and of the row itself. Blue: being called now. |
| 10 | **Time** | A thread is here now, for this long. |
| 11 | **Link** | The thread that ended this wait (`←`), or is woken here (`→`). Click to go there. |

The viewer has the same picture in **Help > Workspace guide**.

## What you may see in a box

| You see | It means |
|---|---|
| amber | a wait lasts much longer than usual |
| red | a thread is stuck; the box's title says why |
| `deadlock` | proven: each thread waits for a lock that the next one holds |
| `probably deadlocked` | likely, judged by who usually ends such a wait: an event has no owner |
| `blocked by a deadlock` | waits for a thread in a deadlock, but is not part of it |
| `(muted)` | called so often that calls are counted, but not recorded one by one |
| "record deeper" | deeper calls are not recorded yet; a click records them from now on |

## Keys

| Key | Action |
|---|---|
| <kbd>F12</kbd> or <kbd>Enter</kbd> | go to source |
| <kbd>→</kbd> / <kbd>←</kbd> | open / close a row |
| <kbd>Ctrl</kbd>+<kbd>C</kbd> | copy the function and its call path |
| <kbd>Ctrl</kbd>+<kbd>F</kbd>, <kbd>F3</kbd>, <kbd>Shift</kbd>+<kbd>F3</kbd> | search, next, previous |
| <kbd>Alt</kbd>+<kbd>←</kbd> / <kbd>Alt</kbd>+<kbd>→</kbd> | back / forward |

## Tips

- **At a breakpoint:** press **Reset**, then continue. You see only what happens from then on.
- **Without Visual Studio:** **Start…** starts an .exe and attaches from its first call.
- **Only some projects, or one DLL:** see [Advanced usage](ADVANCED_USAGE.md).

## Known limits

**What is shown**

- Only x64 code built by MSVC with Thread::Insight enabled, and the Windows calls it makes. Release builds are refused.
- Watched Windows calls: waits, locks, signals, thread starts, files, sockets, WinHTTP and completion ports. Not watched: `LockFileEx`, `QueueUserAPC2`, delay-loaded imports, and thread pool timers and waits. A thread that waits there looks as if it were running.
- There is no timeline: a box shows how often, how long and when last.

**Attached late**

- Only calls after the attach are seen. Who holds a lock taken before is not known, so attach before a hang, not after it.

**Busy programs**

- With millions of calls a second, new numbers come only every few seconds. A yellow notice says so. Use fewer clients, threads or requests, or enable Thread::Insight for [fewer projects](ADVANCED_USAGE.md).
- The program is not slowed down to wait for the viewer, except at its start (30 seconds at most). If calls come faster than they can be read, events are lost, and the viewer says how many.
- For some waits it is not known who ended them: a signal sent in a tight loop is muted, and readers of a shared lock are not tracked.

**Details that can be wrong**

- **Times** include the cost of recording. For functions with many small calls they are much too high.
- **Exceptions and fibers:** a call right after a caught exception or a fiber switch can be shown below the wrong function.
- **Thread pool:** all threads of the Windows thread pool are in one box, also those of private pools. One that ended within a moment can have a box of its own.
- **Rebuilt DLLs:** a DLL that is rebuilt and loaded again while the program runs is shown with its new functions. At the same address, some call counts can include those of the old build, and what was muted there stays muted.
- **C++17 lambdas** are named after the function above them in the file. In a file included twice, this can be the wrong one.

How it works inside: [ARCHITECTURE.md](ARCHITECTURE.md).
