// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// plant: see common.h for what each part shows. Options:
//   --runtime <s>               how long it runs (default 60)
//   --child-stall-after <s>     the child process stops answering on the pipe: RemoteCalc hangs
//                               in ReadFile ("no data from pipe \\.\pipe\plant_<pid>")
//   --lock-inversion-after <s>  the storage archiver and compactor deadlock on two CRITICAL_SECTIONs
//   --mutex-inversion-after <s> the storage indexer and cleaner deadlock on two std::mutex
//   --lock-bench                measures an uncontended lock with and without ThreadInsight's hook, ends
//   --job-threads <n>           n short-lived threads per job batch, batches overlapping (many threads)
//   --end-after <s> <how>       ends the program early: exit42, crash (access violation), abort,
//                               throw (an unhandled C++ exception on a thread)
// The child process (started by the program itself) runs the same program with --child <pid>.

#include "common.h"
#include "api/api_calls.h"
#include "jobs/jobs.h"
#include "control/scheduler.h"
#include "hmi/display.h"
#include "ipc/remote.h"
#include "net/beacon.h"
#include "processing/pipeline.h"
#include "sensors/sensor_hub.h"
#include "storage/recorder.h"
#include "util/signals.h"

#include <cstdlib>
#include <memory>
#include <stdexcept>
#include <string_view>
#include <vector>

#pragma comment(lib, "ws2_32.lib")

namespace
{
    void parse(int argc, char** argv)
    {
        auto& o = plant::g_options;
        for (int i = 1; i < argc; ++i)
        {
            std::string_view a = argv[i];
            bool value = i + 1 < argc;
            if (a == "--child" && value)
            {
                o.child = true;
                o.parentPid = std::strtoul(argv[++i], nullptr, 10);
            }
            else if (a == "--runtime" && value)
                o.runtime = std::atof(argv[++i]);
            else if (a == "--child-stall-after" && value)
                o.childStallAfter = std::atof(argv[++i]);
            else if (a == "--lock-inversion-after" && value)
                o.lockInversionAfter = std::atof(argv[++i]);
            else if (a == "--mutex-inversion-after" && value)
                o.mutexInversionAfter = std::atof(argv[++i]);
            else if (a == "--lock-bench")
                o.lockBench = true;
            else if (a == "--job-threads" && value)
                o.jobThreads = static_cast<unsigned>(std::atoi(argv[++i]));
            else if (a == "--end-after" && i + 2 < argc)
            {
                o.endAfter = std::atof(argv[++i]);
                o.endHow = argv[++i];
            }
        }
    }
}

int main(int argc, char** argv)
{
    using namespace plant;
    parse(argc, argv);
    if (g_options.child)
        return ipc::child::childMain();
    if (g_options.lockBench)
        return util::lockBench();
    // A test program: no dialogs when it ends badly ("abort() has been called", error reporting).
    _set_abort_behavior(0, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);

    WSADATA wsa;
    WSAStartup(MAKEWORD(2, 2), &wsa);
    std::printf("plant: pid %lu, %.0f s\n", GetCurrentProcessId(), g_options.runtime);

    util::Heartbeat heartbeat;
    util::Watchdog watchdog(heartbeat);
    util::ConfigWatcher config;
    util::ApcWorker maintenance;
    util::Supervisor supervisor;
    control::WorkerPool pool;
    control::Scheduler scheduler(pool, heartbeat, maintenance, config);

    storage::Recorder recorder(supervisor.recorderAlive());
    storage::Archive archive;
    storage::Catalog catalog;
    processing::Pipeline pipeline(recorder, supervisor.pipelineAlive());
    sensors::SampleQueue samples;
    sensors::LatestValues latest;
    std::vector<std::unique_ptr<sensors::Sensor>> sensorThreads;
    for (int i = 0; i < 3; ++i)
        sensorThreads.push_back(std::make_unique<sensors::Sensor>(i, samples));
    sensors::Aggregator aggregator(samples, latest, [&pipeline](std::vector<double> batch) { return pipeline.push(std::move(batch)); });

    hmi::AlarmPanel alarms;
    hmi::Display display(latest, alarms.resetEvent());
    ipc::ChildProcess child;
    ipc::RemoteCalc remote;
    ipc::Telemetry telemetry;
    ipc::LogCollector logs;
    net::Beacon beacon;
    api::ApiTester apiTester;
    jobs::JobStarter jobStarter;

    // Start everything; the HMI first, so the pipeline can post to it.
    DWORD alarmThread = alarms.start();
    pipeline.connectHmi(display.start(), alarmThread);
    watchdog.start();
    config.start();
    maintenance.start();
    supervisor.start();
    recorder.start();
    archive.start();
    catalog.start();
    pipeline.start();
    aggregator.start();
    for (auto& sensor : sensorThreads)
        sensor->start();
    scheduler.start();
    logs.start();
    telemetry.start();
    child.spawn();
    remote.start();
    beacon.start();
    apiTester.start();
    jobStarter.start();

    if (g_options.endAfter > 0)
    {
        Sleep(static_cast<DWORD>(g_options.endAfter * 1000));
        std::printf("plant: ending (%s)\n", g_options.endHow.c_str());
        std::fflush(stdout);
        if (g_options.endHow == "exit42")
            ExitProcess(42);
        if (g_options.endHow == "abort")
            std::abort();
        if (g_options.endHow == "throw")
            std::thread([] { throw std::runtime_error("plant: unhandled"); }).join();
        if (g_options.endHow == "crash")
        {
            volatile int* nowhere = nullptr;
            *nowhere = 1;
        }
    }
    Sleep(static_cast<DWORD>(g_options.runtime * 1000));
    std::printf("plant: done\n");
    std::fflush(stdout);
    // Many threads wait for good (barrier, message loops, the child): end the process.
    ExitProcess(0);
}
