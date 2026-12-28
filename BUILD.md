# Building Thread::Insight

From a fresh Windows PC with Visual Studio 2022 to a working `ThreadInsight.vsix`.

## 1. What you need

| | Where to get it |
|---|---|
| Visual Studio 2022 (17.14), any edition | already installed |
| Workload **Desktop development with C++** | Visual Studio Installer > Modify |
| Workload **Visual Studio extension development** | Visual Studio Installer > Modify |
| **.NET 10 SDK** (x64) | <https://dotnet.microsoft.com/download/dotnet/10.0> |
| Git | <https://git-scm.com> |

The .NET 10 SDK is needed in addition to Visual Studio: the viewer is a .NET 10 program, and Visual Studio 2022 brings .NET 9.
The NuGet packages are downloaded in the first build, so that build needs an internet connection.

## 2. Build

In a normal command prompt, in the repository's folder:

```cmd
src\ThreadInsight.Vsix\build-vsix.cmd
```

This builds the runtime, the viewer and the extension. The result is **`build\dist\ThreadInsight.vsix`**. Everything that is
built goes into the `build` folder.

To set a new version for the extension and the viewer: `src\ThreadInsight.Vsix\build-vsix.cmd 1.2.3`. Visual Studio updates an
installed extension only to a higher version.

## 3. Install

Close Visual Studio and double-click `build\dist\ThreadInsight.vsix`. Then see [Installation & usage](README.md#installation--usage).

## Building one part

| Part | Command | Result |
|---|---|---|
| Runtime (C++) | `src\ThreadInsight.Runtime\build.cmd` | `build\integration` |
| Viewer (C#) | `dotnet build src\ThreadInsight.App -c Release` | `build\bin\ThreadInsight.App\Release\net10.0-windows\ThreadInsight.exe` |

`src\ThreadInsight.sln` opens the viewer's projects in an IDE. Visual Studio 2022 cannot build .NET 10 projects, so use the
command above, or Visual Studio 2026.

## Tests

The viewer's logic, without any other program:

```cmd
dotnet run --project tests\core-checks\CoreChecks.csproj -c Release
```

The other tests start example programs with the hooks. Build the runtime and the programs in PowerShell:

```powershell
src\ThreadInsight.Runtime\build.cmd
powershell -ExecutionPolicy Bypass -File tests\kinds\Build-Programs.ps1
```

With `-BoostRoot <boost folder>` the programs that use boost::asio are built too. Then `tests\Run-AllTests.ps1` runs every suite
(about an hour), and `tests\Run-AllTests.ps1 -List` shows their names. More about the programs and checks:
[tests/kinds/README.md](tests/kinds/README.md).

## If something fails

| Message | What to do |
|---|---|
| Visual Studio 2022 with the C++ tools was not found | install the workload **Desktop development with C++** |
| The .NET 10 SDK was not found | install it, then open a new command prompt |
| `The project file cannot be opened` or `Unable to find package` | check the internet connection and that nuget.org is a package source (`dotnet nuget list source`) |
| a file in `build` cannot be written | close the viewer and programs started from this folder |
