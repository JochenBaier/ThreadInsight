# Allocation failures in the runtime

`build.cmd` builds the runtime with `/DLV_FAULT_INJECTION` into `build\fault` (never the shipped runtime) next to copies of
`shortthreads`, `burst`, `plant`, `manypairs` and `readiness` (the start checks build it and run `readiness --last-error`). The environment variable `LV_FAIL_ALLOC` makes chosen allocations fail,
each every Nth time: `state` (a thread's state), `offsets` (a slot's private part), `slot` (a private slot, when all
4,096 shared ones are taken), `ring` (the next pages of a thread's ring), `pairs` (the next step of a thread's pair
table), `index` (a thread's hash index: its first one, and a bigger one when half full), `stack` (more of a thread's
shadow stack: it starts with 128 frames committed and doubles up to 4,096), e.g.
`LV_FAIL_ALLOC=state:7,offsets:5,slot:3,ring:11`.

Run a program from `build\fault` under a viewer (`ThreadInsight.exe --wait ...`, then the program). It must run normally (exit
code 0), and the viewer must count what failed: a thread without memory as "threads not seen", an event not written as
"events lost", a pair without room as "calls not counted".

Results:

| LV_FAIL_ALLOC | program | exit | viewer |
|---|---|---|---|
| (none) | shortthreads | 0 | 0 lost, 0 not seen |
| ring:5 | plant | 0 | 216 events lost |
| state:4 | shortthreads | 0 | 142 threads not seen |
| offsets:3 | shortthreads | 0 | 10 threads not seen |
| state:7,offsets:5,slot:3,ring:11 | burst | 0 | 46 lost, 24 not seen |
| slot:2 | shortthreads --burst 4500 | (timeout) | 627 not seen, no crash |

`shortthreads --burst 4500` (more threads at once than the 4,096 slots) does not end in 120 s while a viewer records,
with or without failures (11 s without a viewer): a separate problem with
more threads than slots, not from the failures.

Each loss is told at its place: `plant` for 8 s, read by a small reader that keeps a call stack per thread and counts the
calls and returns that do not fit it (the stack empty after a loss), finds none with `ring:3`, `ring:2` and without failures.

Pair tables that grow on demand, up to 524,288 pairs per thread: `manypairs --runtime 15` (main: 409,600
pairs; a thread with 200,000 that ends, its slot taken by a small one).

| LV_FAIL_ALLOC | exit | viewer |
|---|---|---|
| (none) | 0 | 0 not counted, 0 not seen |
| pairs:3 | 0 | 393,312 calls not counted |
| index:2 | 0 | 24,584 calls not counted, 3 threads not seen (their first index failed) |
| pairs:2,index:2,offsets:3 | 0 | 533,332 calls not counted, 3 threads not seen |

Shadow stacks committed as they grow: measured with
a small program built against this runtime: a chain 200 calls deep (`dive`), at its bottom `bottom` calls `leaf` 100 times and
`Sleep` once, then `main` calls `after` (-> `leaf2`) 10 times; "late": the chain is entered while the hooks sleep and the
program wakes them itself at its bottom. It reads its own block.

| LV_FAIL_ALLOC | attached | bottom -> leaf | main -> after | calls not counted |
|---|---|---|---|---|
| (none) | from the start | 100 | 10 | 0 |
| (none) | late | 100 | 10 | 0 |
| stack:1 | from the start | 0 | 10 | 175 (the calls below the 128th frame) |
| stack:1 | late | 100 | 0 (its outer frames are missing) | 1 |
| stack:2 | from the start / late | 100 | 10 | 0 (grown at the next try) |
