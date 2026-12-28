# Build integration

What a C++ project needs to be built with the hooks. The Visual Studio extension brings these files along, installs them to
`%LOCALAPPDATA%\ThreadInsight\runtime` and switches the hooks on and off. `..\ThreadInsight.Runtime\build.cmd` puts them into
`build\integration`, together with the runtime.

| File | Purpose |
|---|---|
| `ThreadInsight.targets` | adds `/Gh /GH` to every C++ file, links the runtime and copies `ThreadInsightRuntime.dll` next to the program. Does nothing unless `ThreadInsightEnabled` is `true` |
| `Set-ThreadInsight.ps1` | switches the hooks on or off without the extension. The test programs use it |
| `ThreadInsightRuntime.dll`, `.lib`, `.pdb` | the runtime (built from `..\ThreadInsight.Runtime`) |
| `ThreadInsightNoHooks.lib` | empty hooks, put into every static library built with the hooks (see below) |

## How the hooks are switched on

The switch is two properties in the project's `.vcxproj.user` file, so the project file stays untouched:
`ThreadInsightEnabled=true` and the import of `ThreadInsight.targets` (`ForceImportAfterCppTargets`). A project that sets this
import itself keeps it: a third property, `ThreadInsightThenImport`, hands its file on to `ThreadInsight.targets`. The same
goes for an import in the `.vcxproj.user` file itself: it is put back when the hooks are switched off.

The extension sets them for the startup project and the C++ projects it depends on. **Disable Thread::Insight** removes them,
and so does the script with `-Enabled $false`.

- **CMake:** a new CMake run rewrites the `.vcxproj` files but not the `.user` files, so the hooks stay on. A new build folder
  has none: switch them on again there.
- **By hand:** `Set-ThreadInsight.ps1 -Project <path>\*.vcxproj -Configuration Debug -Enabled $true`, then rebuild. Visual
  Studio's up-to-date check does not notice the change.

## Which builds are allowed

- **Debug builds only**, so that the hooks never reach production. Any other build stops with error `THREADINSIGHT001`.
  Debug means: `UseDebugLibraries` is true, or the configuration has `Debug` or `DebInfo` in its name (`RelWithDebInfo`). For a
  measurement in a Release build, set the MSBuild property `ThreadInsightAllowRelease=true`.
- **x64 only.** Other platforms stop with error `THREADINSIGHT002`.
- **Microsoft's compiler only.** Clang (`ClangCL`) has no `/Gh /GH`: such a project builds without hooks, with warning
  `THREADINSIGHT003`.

## Static libraries

A static library with hooks can be linked by any program. It brings empty hooks along (`ThreadInsightNoHooks.lib`), so a
program without the runtime links and runs too. Not covered: a program that links the `.obj` files of another project. It
needs `ThreadInsightLinkOnly=true`, which links the runtime without hooking the program's own code.

## What the hooks cost

Without a viewer the hooks sleep: they check a flag and return. Measured with nearly empty functions, Release, one thread:

| Build | ns per call |
|---|---|
| no hooks | 1.9 |
| empty hooks | 4.2 |
| hooks asleep | 4.9 |

So the hooks can stay in a Debug build. When a viewer attaches, they wake up within 200 ms; when it is gone, they sleep again.
A program that no viewer looks at needs about 2 MB more memory.

## Tested with

The programs in `..\..\tests\kinds`, and these open-source programs: asio, cpp-httplib, LevelDB, spdlog, Eigen, SQLite, 7-Zip,
Taskflow, Qt, gRPC, ZeroMQ, MariaDB and Godot.
