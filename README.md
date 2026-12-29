<img src="ThreadInsight_Logo_big.png" alt="Thread::Insight" width="800" />

# Thread::Insight - Visual Studio Extension

**See what every thread of your C++ program is doing, live — where each thread is, what it waits for, who wakes it up, and which locks, files, and sockets it uses.**

<img src="docs/images/screenshot.png" alt="Thread::Insight viewer screenshot" width="1000" />

## Demo video
https://github.com/user-attachments/assets/34dbcac2-25ab-4c36-9380-32c62b0e3684

## Features

- **Live thread activity:** See what every thread is doing in real time.
- **Clickable inter-thread links:** Jump directly between threads that start, signal, or wake each other.
- **Deadlock detection:** Automatically highlights deadlocks and threads stuck waiting on locks or events.
- **Per-thread I/O:** Lists the files and sockets each thread reads from and writes to.
- **Static initialization & shutdown:** Shows global constructors and destructors that run before `main`, at shutdown, or when a DLL is loaded.
- **Non-intrusive attach:** Attach at startup or while the program is running, without pausing it.
- **Low overhead:** ~3 ns per call without the viewer, ~20–150 ns while attached.

## Requirements

| | |
|---|---|
| Windows | 10 or 11, x64 |
| Visual Studio | 2022 or 2026 with the C++ tools |
| Your program | C++ built with MSVC, x64, Debug build |
| Viewer | [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0/runtime?os=windows&arch=x64) |

Release builds are refused on purpose, so that Thread::Insight builds never reach production.

## Installation & usage

1. Install Thread::Insight from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=JochenBaier.ThreadInsight). Or download `ThreadInsight.vsix` from the [Releases](https://github.com/JochenBaier/ThreadInsight/releases) page, close Visual Studio, and double-click the file.
2. Open your C++ solution. The Thread::Insight toolbar appears. If it does not, turn on **View → Toolbars → Thread::Insight**.
3. Click **Start with Thread::Insight**. It builds your program with Thread::Insight, opens the viewer, and starts the program.
4. In the viewer, click a thread on the left to see its box.

Your project files are not changed: the switch is in the `.vcxproj.user` files. **Disable Thread::Insight** in the button's menu takes it out again.

Before you uninstall the extension, click **Disable Thread::Insight** in each solution and configuration where you used it. Otherwise those projects stay enabled.

To see only some projects, for example a single DLL, right-click them in Solution Explorer and choose **Enable Thread::Insight**: see [Advanced usage](docs/ADVANCED_USAGE.md).

The [user guide](docs/GUIDE.md) explains the boxes, colors and keys, and lists the known limits.

## How it works

The compiler switches `/Gh /GH` make every function call a small runtime, `ThreadInsightRuntime.dll`, when it starts and ends. The runtime also watches waits, locks, files and sockets. The viewer reads all this through shared memory. While no viewer is attached, this costs a few nanoseconds per call.

More, with pictures: [How Thread::Insight works](docs/ARCHITECTURE.md).

## Building from source

[BUILD.md](BUILD.md)

## Feedback

Bug reports and ideas are welcome on the [Issues](https://github.com/JochenBaier/ThreadInsight/issues) page.

## AI usage

Thread::Insight was written by Claude Opus 5.5 and 5.6.

OpenAI Codex (Astra) and Google Gemini (Neon) reviewed the source code.

I, Jochen, supervised the work: I described what I wanted, made the decisions and tested the extension by hand, including in real-world projects.

## License

[MIT](LICENSE) © 2026 Jochen Baier. Open source parts and their licenses: [THIRD-PARTY-NOTICES.txt](src/ThreadInsight.App/THIRD-PARTY-NOTICES.txt), [licenses](src/ThreadInsight.App/licenses).
