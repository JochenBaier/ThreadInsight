# Core regression checks

Run on Windows with the .NET 10 SDK:

```powershell
dotnet run -c Release --project tests/core-checks/CoreChecks.csproj
```

Release, as the viewer ships: in a Debug build the check with 4,096 nested calls runs out of stack.

These checks use private named memory mappings with the runtime's layout. They exercise
slot reuse without launching the viewer or loading target-process symbols. A fixture can
hold `taking` at 1, resume publication, and overrun a small ring before the next read.

Coverage includes deferred event reads and loss accounting, real and synthetic generation
markers, recording restarts, concurrent pair-table reuse, preservation of cached/final
counts, unavailable-slot call rates and per-slot activity, recovery after consecutive unavailable
reads (both hot functions and library mute candidates), recent object sharing, delayed
old-generation events, current-stack visibility (including legacy generation-zero recordings),
and module invalidation across an observed unload gap. Failed checks return a nonzero exit code.

The application-level suite remains in `../kinds/check/Run-Checks.ps1`. Pass `-Hidden` to
launch its viewer and test programs without requesting visible windows.
