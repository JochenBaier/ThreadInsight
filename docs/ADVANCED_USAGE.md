# Advanced usage

## Choose the projects

**Start with Thread::Insight** enables your startup project and everything it depends on. A DLL that is only loaded with `LoadLibrary` is not among them; a bar at the top of Visual Studio names such DLLs. To see more or less, choose the projects yourself: right-click a project in Solution Explorer.

| Menu entry | What it does |
|---|---|
| **Enable Thread::Insight (including dependencies)** | this project and all projects it depends on |
| **Enable Thread::Insight (Project only)** | just this project |
| **Disable Thread::Insight …** | takes it out again, in the same two ways |

Right-click the solution to enable or disable all projects at once. **Start with Thread::Insight** then also adds a project that was unloaded at that moment.

- Solution Explorer lists the enabled projects below the solution's name.
- The next build compiles the changed projects again.
- **Start with Thread::Insight** then keeps your choice and adds no other projects. To go back to its own choice, click **Disable Thread::Insight** in the button's menu.

Fewer projects mean fewer calls and less overhead. This helps with large or very busy programs.

## Only a single DLL

Right-click the DLL's project, choose **Enable Thread::Insight (Project only)**, and click **Start with Thread::Insight**. The .exe stays as it is.

If the .exe is not in your solution, for example because you write a plugin for it:

1. Set the DLL's project as startup project and click **Start with Thread::Insight**. It builds the DLL and opens the viewer.
2. In the viewer, click **Start…** and select the .exe.

To debug it as well, enter the .exe in the DLL project's properties under **Debugging > Command**. The button then starts it with the debugger, and you can skip step 2.

### What you see

- Everything inside the DLL: its functions, its threads and its Windows calls.
- Threads of the .exe only if they call into the DLL. They are named after the DLL function they call.
- "between calls: in code without Thread::Insight" while such a thread is outside the DLL.
- A yellow bar says that the .exe itself is built without Thread::Insight. Close it, and it stays closed for this .exe until you close the viewer.

If the program does not start or does not load the DLL, see [ThreadInsightRuntime.dll was not found](#threadinsightruntimedll-was-not-found).

## Start a program from the viewer

**Start…** in the ribbon (or **File > Start program…**) starts any .exe, with arguments and a working folder, and attaches from its first call. The program runs without the debugger. Until its first call the process list shows it as "no calls yet". **Open Thread::Insight** in the menu of the **Start with Thread::Insight** button opens the viewer alone, without a build.

If the program runs no code with Thread::Insight, the viewer says so. If the program needs administrator rights, start the viewer as administrator too.

## ThreadInsightRuntime.dll was not found

Windows shows this message when the program starts, or loading a plugin fails with error 126. The build copies `ThreadInsightRuntime.dll` next to each .exe and DLL it builds with Thread::Insight. It is missing if the files are used from another folder:

- Only a DLL has Thread::Insight, and the .exe is in another folder.
- A build step or an installer copies the program or the DLL somewhere else.

What helps:

1. Start the program with **Start…** in the viewer. For most programs Windows then finds the file without a copy.
2. If that does not help, copy `ThreadInsightRuntime.dll` into the folder of the .exe. The file is next to the DLL you built, and in `%LOCALAPPDATA%\ThreadInsight\runtime`.

After an update of Thread::Insight, use **Rebuild** once and replace the files you copied yourself.

## Without the extension's menus

`Set-ThreadInsight.ps1` enables one project from the command line. The extension puts it into `%LOCALAPPDATA%\ThreadInsight\runtime`. Rebuild the project afterwards.

```powershell
& "$env:LOCALAPPDATA\ThreadInsight\runtime\Set-ThreadInsight.ps1" -Project C:\path\to\MyDll.vcxproj -Configuration Debug -Enabled $true
```
