// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// deepshort: a program that runs a few ms and makes its calls deep in the stack, as an asio program's
// callback at 20+ levels: main descends 24 levels (Dispatcher::descend), then Handler::onTimer calls a pure
// virtual function (Job::run, done by PrintJob::run) and Timer::schedule. The viewer raises the recording
// depth only once it has read the program, and that is after its end: with the runtime's old start depth
// of 16 the calls below onTimer were never recorded (the page showed it without calls, no "record deeper").

//   deepshort --signals   waits for a line, then SetEvent at the end of 4,056 to 4,095 calls of Dispatcher::signal in each
//                         other (the deepest one at the runtime's greatest depth), waits for a line

#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace deepshort
{
    struct Job
    {
        virtual ~Job() = default;
        virtual int run(int x) = 0;
    };

    struct PrintJob : Job
    {
        int run(int x) override { return format(x) + 1; }
        int format(int x) { return x * 3; }
    };

    struct Timer
    {
        int due = 0;
        void schedule(int ms) { due += ms; arm(); }
        void arm() { ++due; }
    };

    struct Handler
    {
        Job& job;
        Timer timer;
        int onTimer(int x)
        {
            int r = job.run(x); // a pure virtual function
            timer.schedule(10);
            return r + timer.due;
        }
    };

    struct Dispatcher
    {
        Handler& handler;
        // A level of the stack each: the handler is called 24 levels below main (and its calls one deeper).
        __declspec(noinline) int descend(int level, int x)
        {
            if (level == 0)
                return handler.onTimer(x);
            return descend(level - 1, x + 1) + 1;
        }
        __declspec(noinline) static int signal(int more, HANDLE event)
        {
            return more == 0 ? SetEvent(event) : signal(more - 1, event) + 1;
        }
    };
}

int main(int argc, char** argv)
{
    if (argc > 1 && strcmp(argv[1], "--signals") == 0)
    {
        const HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        puts("ready");
        fflush(stdout);
        getchar();
        for (int calls = 4056; calls <= 4095; ++calls)
            deepshort::Dispatcher::signal(calls - 1, event);
        puts("done");
        fflush(stdout);
        getchar();
        return 0;
    }
    int levels = 24;
    for (int i = 1; i + 1 < argc; ++i)
        if (strcmp(argv[i], "--levels") == 0)
            levels = atoi(argv[i + 1]);
    deepshort::PrintJob job;
    deepshort::Handler handler{ job, {} };
    deepshort::Dispatcher dispatcher{ handler };
    int sum = 0;
    for (int round = 0; round < 4; ++round)
        sum += dispatcher.descend(levels, round);
    printf("deepshort: %d\n", sum);
    return 0;
}
