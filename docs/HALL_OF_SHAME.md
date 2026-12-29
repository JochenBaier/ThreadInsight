# Hall of Shame: diagrams that did not work

Thread::Insight should answer one question: *what are all the threads of this program doing right now?*
It took a dozen different diagrams to get to today's viewer. This page shows the ones that were dropped, and why.

Almost all of them looked good with a small program of three threads. The trouble started with a larger one. So every
picture shows the same larger example program from this repository: [`plant`](../tests/kinds/plant), a simulated plant
with about 38 threads of 26 kinds. That is still small compared with real programs.

The pictures were taken with the old versions of the viewer. Most of them show one window: look at the scroll bars to see how much is missing.

1. [Sequence diagram of the classes](#1-sequence-diagram-of-the-classes)
2. [A table of flows](#2-a-table-of-flows)
3. [Data paths](#3-data-paths)
4. [The story, one column per thread](#4-the-story-one-column-per-thread)
5. [The story, animated](#5-the-story-animated)
6. [Call trees with arrows](#6-call-trees-with-arrows)
7. [Sequence diagram of the threads](#7-sequence-diagram-of-the-threads)
8. [Call paths from left to right](#8-call-paths-from-left-to-right)
9. [Parallel stacks, split at every branch](#9-parallel-stacks-split-at-every-branch)
10. [Flame chart](#10-flame-chart)
11. [Call trees as source code](#11-call-trees-as-source-code)
12. [Maps of the threads](#12-maps-of-the-threads)

[What stayed](#what-stayed)

## 1. Sequence diagram of the classes

One lifeline per class, one arrow per called method. Arrows light up when the method is called.

![Lifelines and arrows that leave the picture on the right](images/attempts/01-classes.png)

**Why it was dropped:** it shows classes, not threads. You can't see who waits for whom. With 40 classes, most arrows
run across the whole picture and end somewhere outside it, although classes are already grouped here.

## 2. A table of flows

One row per kind of thread: what it waits for, what it then works with, and which objects it shares with other threads.

![The first six of many rows](images/attempts/02-flows.png)

**Why it was dropped:** a good summary, but only a summary, and even that is about four windows long. It does not show the calls or where a thread is now, and the
connections between threads are only names at the end of a row.

## 3. Data paths

Pick two objects, for example a queue and a file writer. The diagram shows how data gets from one to the other, and through
which threads.

![Three steps from a queue to a file writer](images/attempts/03-data-paths.png)

**Why it was dropped:** this one even stays readable, but you have to know what to ask for first.
It shows one path at a time and says nothing about all the other threads.

## 4. The story, one column per thread

Time runs down. Each block is one wake-up of a thread: why it woke up, what it did, and where it waits again. Arrows show
who woke whom.

![Two of many columns, the arrows leave the picture](images/attempts/04-story.png)

**Why it was dropped:** with three threads it reads like a story. Here the page is about ten windows wide, and the two
ends of an arrow are rarely on the screen together. The threads also wake up dozens of times a second, so a block is
gone before you have read it.

## 5. The story, animated

One fixed block per thread instead. Each chain of wake-ups is replayed in slow motion, and a dot travels along the arrow.

![Blocks in several columns, joined by long arrows](images/attempts/05-story-animated.png)

**Why it was dropped:** nice to watch, but slow motion can't keep up. Look at the grey lines below
the blocks: "517 wake-ups skipped (too fast to show all)", after only 20 seconds. What you see is no longer what happens now.

## 6. Call trees with arrows

A block per thread with its calls as a tree, and arrows from the call that signals to the call that waits.

![Many arrows on top of each other, labels unreadable](images/attempts/06-arrows.png)

**Why it was dropped:** the call trees were right, the arrows were not. They run on top of each other, cover their own
labels, and lead to blocks outside the window. The trees stayed. The arrows became **small links in the row**: click one, and
you are at the other end.

## 7. Sequence diagram of the threads

The first idea again, now with one lifeline per kind of thread. A bar is a place where the thread is woken up, an arrow is a signal.

![Four of many lifelines, one arrow leaves the picture](images/attempts/07-lifelines.png)

**Why it was dropped:** clear and tidy with a small program. Here it is more than three windows wide and mostly
empty. Programs with many short-lived threads made it worse.

## 8. Call paths from left to right

A section per kind of thread, its calls as boxes from left to right, with a new row at every branch.

![Call paths of three of 26 kinds of thread](images/attempts/08-call-paths.png)

**Why it was dropped:** boxes need far more room than lines of text. This page is about ten windows long, and even
a program with three threads did not fit into one.

## 9. Parallel stacks, split at every branch

Like the Parallel Stacks window in Visual Studio, but live: a box for the calls that threads have in common, and a new box
wherever they part. Green lines show who started whom.

![Two of many boxes](images/attempts/09-split-boxes.png)

This is the whole page, about 13 windows wide:

![A very wide and flat page with tiny boxes](images/attempts/09-split-boxes-whole-page.png)

**Why it was dropped:** this attempt lived longest. A debugger shows one moment, but a live view collects every branch the threads
ever took, so the boxes keep splitting. We tried rules for which calls deserve a box of their own, and bands per DLL and namespace.
The page still got wider with every thread.

## 10. Flame chart

The calls of each thread stacked on each other. The width of a bar is its share of the time.

![Wide bars for waiting, slivers for the work](images/attempts/10-flame-chart.png)

**Why it was dropped:** flame charts are great for finding out where CPU time goes. But most threads spend most of their time
waiting. So the widest bar says `Sleep` or `WaitForSingleObject`, and the work you want to see is a row of slivers without names.

## 11. Call trees as source code

The recorded calls, written like the code they came from, with `while`, `if` and `for`.

![The first of many pages of code](images/attempts/11-source-code.png)

**Why it was dropped:** easy to read for a programmer, but it is a long text again, here about eight windows. And it promises too much: the viewer sees
calls, not conditions, so every condition is just `(…)`. The real source code is only a click away.

## 12. Maps of the threads

By now it was clear that not everything fits on one page. So: a map of all threads at the top, and boxes only for the threads you pick.
The question was how to draw the map.

**Grid**

![Threads as a grid of boxes](images/attempts/12-map-grid.png)

**Left to right**

![One box on the left, a long column on the right](images/attempts/12-map-left-to-right.png)

**Org chart**

![Rows of threads below main](images/attempts/12-map-org-chart.png)

**Columns**

![Columns as in a file manager](images/attempts/12-map-columns.png)

**Why they were dropped:** in most programs `main` starts nearly everything, so the "tree" is one parent with a long row of
children. That needs a list, not a map. The fifth layout, a plain indented tree, won.

## What stayed

![Today's viewer with plant: the thread tree on the left, one box on the right](images/attempts/today.png)

- **A tree of the threads on the left**, like Solution Explorer. It shows all threads and what each of them is doing now.
- **Boxes only for the threads you pick.** The page grows with your question, not with the program.
- **One box per kind of thread**, however many branches its calls have and however many threads run it.
- **Lines of text instead of boxes and arrows.** Calls are an indented tree that folds.
- **Links instead of arrows.** `← Aggregator::run push()` says who woke the thread, and a click takes you there.

In short: the diagrams got simpler each time, until there was hardly a diagram left.

[How Thread::Insight works](ARCHITECTURE.md) · [User guide](GUIDE.md) · [Back to the README](../README.md)
