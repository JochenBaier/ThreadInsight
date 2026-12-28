# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

cmake_minimum_required(VERSION 3.20)
project(kinds LANGUAGES C CXX)

# Test programs of different kinds for ThreadInsight: CPU bound, file writing, a single-threaded
# event loop, a GUI. Each stops after --runtime <seconds>.

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
add_compile_definitions(WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
add_compile_options(/W4 /permissive- /utf-8)
include_directories(common)

add_executable(cpu_pool cpu_pool/main.cpp cpu_pool/renderer.cpp cpu_pool/pool.cpp cpu_pool/simulation.cpp)
add_executable(file_writer file_writer/main.cpp file_writer/acquisition.cpp file_writer/csv_sink.cpp file_writer/stats.cpp)
add_executable(event_loop event_loop/main.cpp event_loop/event_loop.cpp event_loop/echo_server.cpp event_loop/load_client.cpp)
target_link_libraries(event_loop PRIVATE ws2_32)
add_executable(gui_app WIN32 gui_app/main.cpp gui_app/main_window.cpp gui_app/prime_worker.cpp)
add_executable(iocp_app iocp_app/main.cpp iocp_app/pricing.cpp)
target_include_directories(iocp_app PRIVATE third_party/miniasio)
add_executable(mail_loop mail_loop/main.cpp)
target_link_libraries(mail_loop PRIVATE ws2_32)
add_executable(pingpong pingpong/main.cpp)
add_executable(chat_iocp chat_iocp/main.cpp)
add_executable(burst burst/main.cpp)
# lateburst: a thread started seconds after the program's start, with a start burst of its own.
add_executable(lateburst lateburst/main.cpp)
# longstart: seconds of a global object's work before main, while the thread of a library (stationlib.dll) already runs.
add_library(stationlib SHARED longstart/stationlib.cpp)
add_executable(longstart longstart/main.cpp)
target_link_libraries(longstart PRIVATE stationlib)
# frameapp: the same program below a framework's WinMain without hooks (as MFC's): what main will be called is not known before.
add_library(frame STATIC longstart/frame.cpp)
add_executable(frameapp WIN32 longstart/main.cpp)
target_compile_definitions(frameapp PRIVATE FRAMEWORK)
target_link_libraries(frameapp PRIVATE frame stationlib)
# wideburst: a start burst through 4,096 different functions, none hot enough to be muted.
add_executable(wideburst wideburst/main.cpp)
# quickexit: main over in a moment, a worker thread ended before it, global objects, a slow exit.
add_executable(quickexit quickexit/main.cpp)
# deepshort: a few ms, its calls 25 levels deep (recorded only when the runtime starts deep enough).
add_executable(deepshort deepshort/main.cpp)
target_link_options(deepshort PRIVATE /STACK:8388608) # --signals: 4,096 calls deep
# initexit: global objects that do something before and after main, with pugixml (third_party/pugixml, MIT).
add_executable(initexit initexit/main.cpp third_party/pugixml/pugixml.cpp)
target_include_directories(initexit PRIVATE third_party/pugixml)
# staticio: global objects doing file I/O before and after main, two threads reading and writing files while it runs.
add_executable(staticio staticio/main.cpp)
# fulltree: one function calling more different functions than a tree node may have (the box says "tree full").
add_executable(fulltree fulltree/main.cpp)
add_library(quickdll SHARED quickexit/quickdll.cpp)
set_property(TARGET quickdll PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
target_link_libraries(quickexit PRIVATE quickdll)
# pipeline: three threads with several levels of own calls before each wait (threads over time).
add_executable(pipeline pipeline/main.cpp)
# ringbuffer: the smallest data flow, a producer and a consumer around a ring buffer.
add_executable(ringbuffer ringbuffer/main.cpp)
# stacks: threads of one kind in three places at once, for the parallel stacks page.
add_executable(stacks stacks/main.cpp)
# webserver: 17 threads whose stacks branch on several levels (sessions, db, cache lock).
add_executable(webserver webserver/main.cpp)
# jobqueue: a print queue (Spooler::Submit) with a semaphore-guarded ring buffer and a job wait.
add_executable(jobqueue jobqueue/main.cpp)
# loops: a function in a loop with a loop of its own (loop arrows).
add_executable(loops loops/main.cpp)
# shortthreads: a thread per connection, thousands of short-lived threads a minute.
add_executable(shortthreads shortthreads/main.cpp)
# starters: threads that start another one and end.
add_executable(starters starters/main.cpp)
# manythreads: a thread per connection, 700 (or --threads n) at once; 4200: more than the runtime's 4096 slots.
add_executable(manythreads manythreads/main.cpp)
# modules: an exe and a database client dll (dbclient), threads in both, one named.
add_library(dbclient SHARED modules/dbclient.cpp)
add_executable(modules modules/main.cpp)
target_link_libraries(modules PRIVATE dbclient)
# legacy: starts its thread while it loads; delay-loaded by modules --legacy (the first poller loads it).
add_library(legacy SHARED modules/legacy.cpp)
target_link_libraries(modules PRIVATE legacy delayimp)
target_link_options(modules PRIVATE /DELAYLOAD:legacy.dll)
# plugin: loaded and unloaded at run time by modules --plugin (not linked).
add_library(plugin SHARED modules/plugin.cpp)
add_dependencies(modules plugin)
# plugin2: loaded every other time instead of plugin; both at one fixed base (the second where the first was).
add_library(plugin2 SHARED modules/plugin2.cpp)
add_dependencies(modules plugin2)
target_link_options(plugin PRIVATE /DYNAMICBASE:NO /BASE:0x200000000)
target_link_options(plugin2 PRIVATE /DYNAMICBASE:NO /BASE:0x200000000)
# pluginv2: another build of plugin.dll (v2\plugin.dll: the same name and base, other code), loaded between them.
add_library(pluginv2 SHARED modules/plugin_v2.cpp)
set_target_properties(pluginv2 PROPERTIES OUTPUT_NAME plugin RUNTIME_OUTPUT_DIRECTORY_DEBUG ${CMAKE_BINARY_DIR}/Debug/v2
    RUNTIME_OUTPUT_DIRECTORY_RELEASE ${CMAKE_BINARY_DIR}/Release/v2)
target_link_options(pluginv2 PRIVATE /DYNAMICBASE:NO /BASE:0x200000000)
add_dependencies(modules pluginv2)
# plainhost: an exe WITHOUT ThreadInsight that loads a plugin with hooks from a folder of its own (plugins\filter.dll).
add_library(filter SHARED plainhost/filter.cpp)
set_target_properties(filter PROPERTIES RUNTIME_OUTPUT_DIRECTORY_DEBUG ${CMAKE_BINARY_DIR}/Debug/plugins
    RUNTIME_OUTPUT_DIRECTORY_RELEASE ${CMAKE_BINARY_DIR}/Release/plugins)
add_executable(plainhost plainhost/main.cpp)
add_dependencies(plainhost filter)
add_dependencies(initexit filter)
# oddheaders: DLLs with a hidden, erased or short header, loaded at run time (copies of feedasync.dll).
add_executable(oddheaders oddheaders/main.cpp)
add_dependencies(oddheaders feedasync)
# callbacks: a C library (feedasync, built WITHOUT ThreadInsight: third-party) calls the program's
# C callbacks on its own thread or the thread pool's.
add_library(feedasync SHARED callbacks/feedasync.cpp)
add_executable(callbacks callbacks/main.cpp callbacks/on_article.c)
target_link_libraries(callbacks PRIVATE feedasync)
target_link_libraries(chat_iocp PRIVATE ws2_32)
# plant: many folders and namespaces, deep calls, the thread and process APIs of C++ and Windows.
add_executable(plant plant/main.cpp plant/control/scheduler.cpp plant/control/worker_pool.cpp plant/control/planning/cycle_planner.cpp
    plant/sensors/sensor_hub.cpp plant/processing/pipeline.cpp plant/processing/filters.cpp plant/processing/analysis.cpp
    plant/storage/recorder.cpp plant/ipc/remote.cpp plant/hmi/display.cpp plant/net/beacon.cpp plant/util/signals.cpp plant/util/math.cpp plant/util/callbacks.cpp plant/api/api_calls.cpp plant/jobs/jobs.cpp)
target_link_libraries(plant PRIVATE ws2_32 synchronization)

# Real boost::asio, if a boost folder is given: -DBOOST_ROOT=<folder with boost/asio.hpp>
# (header-only, nothing of boost has to be built).
if(BOOST_ROOT)
    add_executable(asio_app asio_app/main.cpp asio_app/server.cpp)
    target_include_directories(asio_app PRIVATE ${BOOST_ROOT})
    target_compile_definitions(asio_app PRIVATE BOOST_ALL_NO_LIB _WIN32_WINNT=0x0A00)
    target_compile_options(asio_app PRIVATE /bigobj)
    target_link_libraries(asio_app PRIVATE ws2_32 mswsock)
    # printqueue: a printer library dll with a C API and an asio io_context thread per printer,
    # printapp calling it from its clerk threads, printersim as the printer (a TCP server, without ThreadInsight).
    add_library(printlib SHARED printqueue/printlib.cpp)
    target_include_directories(printlib PRIVATE ${BOOST_ROOT})
    target_compile_definitions(printlib PRIVATE BOOST_ALL_NO_LIB _WIN32_WINNT=0x0A00)
    target_compile_options(printlib PRIVATE /bigobj)
    target_link_libraries(printlib PRIVATE ws2_32 mswsock)
    # Its settings: read while the dll loads, before main.
    file(GENERATE OUTPUT "$<TARGET_FILE_DIR:printlib>/printlib.ini" CONTENT "500\n")
    add_executable(printapp printqueue/main.cpp)
    target_link_libraries(printapp PRIVATE printlib)
    add_executable(printersim printqueue/printersim.cpp)
    target_link_libraries(printersim PRIVATE ws2_32)
    add_dependencies(printapp printersim)
    # asio_pool: one io_context run by three threads, a strand, posted work, a loopback connection.
    add_executable(asio_pool asio_pool/main.cpp)
    target_include_directories(asio_pool PRIVATE ${BOOST_ROOT})
    target_compile_definitions(asio_pool PRIVATE BOOST_ALL_NO_LIB _WIN32_WINNT=0x0A00)
    target_compile_options(asio_pool PRIVATE /bigobj)
    target_link_libraries(asio_pool PRIVATE ws2_32 mswsock)
endif()
# patterns: common C++ threading patterns (task pool and futures, std::async, jthread, shared_mutex,
# sleep_until, an async logger, a library callback thread feeding a worker queue).
add_executable(patterns patterns/main.cpp)
# flood: more call events than the viewer processes, from functions too rare to be muted (600
# template instances on 3 threads): the viewer must stay responsive.
add_executable(flood flood/main.cpp)
target_compile_options(flood PRIVATE /bigobj)
# peers: workers that wake each other, then idle (not a deadlock).
add_executable(peers peers/main.cpp)
# longcall: one long CPU-bound call (busy while it runs).
add_executable(longcall longcall/main.cpp)
# endcounts: short threads with a hot (muted) function: its calls counted after the threads ended.
add_executable(endcounts endcounts/main.cpp)
# mutedplace: a muted function called once at a thread's start and all the time in its loop: the count
# at the start's place stays.
add_executable(mutedplace mutedplace/main.cpp)
# checkmacro: a tiny muted function called first in each function (by a macro): its row is the first there.
add_executable(checkmacro checkmacro/main.cpp)
# ownentry: an own entry point before the C runtime's (/ENTRY, like Godot's ShimMainCRTStartup), a thread whose work has
# lambdas deep inside (like thorvg's SVG loader).
add_executable(ownentry ownentry/main.cpp ownentry/entry.c third_party/shapelib/shapes.cpp)
target_include_directories(ownentry PRIVATE third_party/shapelib)
target_link_options(ownentry PRIVATE /ENTRY:OwnEntryStartup)
# manypairs: threads with far more caller -> callee pairs than the runtime's table held before (32,768; Godot's main
# thread has 195,000): the table and its index grow on demand; a slot of a big thread reused by a small one.
add_executable(manypairs manypairs/main.cpp)
# callcounts: every call count known from the source and checked exactly: deep chains, recursion, one callee from three
# callers, a muted function, threads that end.
add_executable(callcounts callcounts/main.cpp)
# exceptions: calls left by a C++ exception, a Windows exception or a longjmp, every count known from the source.
add_executable(exceptions exceptions/main.cpp exceptions/blocks.cpp)
set_source_files_properties(exceptions/blocks.cpp PROPERTIES COMPILE_OPTIONS "/std:c++17;/Zc:lambda-") # a lambda's name differs there
# poolcatch: what the program's functions throw on the Windows thread pool is caught by a library without hooks (quietpool).
add_library(quietpool STATIC poolcatch/quiet.cpp)
add_executable(poolcatch poolcatch/main.cpp)
target_link_libraries(poolcatch PRIVATE quietpool)
# deepcatch: the same, then the library calls back deeper on the stack (quietdeep).
add_library(quietdeep STATIC deepcatch/quiet.cpp)
add_executable(deepcatch deepcatch/main.cpp)
target_link_libraries(deepcatch PRIVATE quietdeep)
# fibers: a thread whose work runs on fibers, switched in the middle of calls, some deleted meanwhile.
add_executable(fibers fibers/main.cpp)
# threadnames: what threads and functions are called: a thread's lambda whose functions take turns, a class in main, copies
# of one name; one file as most C++17 programs are compiled.
add_executable(threadnames threadnames/main.cpp threadnames/old.cpp threadnames/names.cpp)
set_source_files_properties(threadnames/old.cpp PROPERTIES COMPILE_OPTIONS "/std:c++17;/Zc:lambda-")
# callorder: every count and the order of the calls known from the source: calls made only now and then, a check that is
# called first everywhere and too often to be recorded.
add_executable(callorder callorder/main.cpp)
# pong: a small game of Pong, the README's example: a UI thread, a game thread, two player threads of one function.
add_executable(pong WIN32 pong/main.cpp)
# signals: signals in tight loops (muted, counted exactly) beside threads that hand work to each other.
add_executable(signals signals/main.cpp)
# vectorargs: whole AVX registers as arguments; checks its own results.
add_executable(vectorargs vectorargs/main.cpp)
target_compile_options(vectorargs PRIVATE /arch:AVX2)
# manyfiles: 3,000 files open at once; compares the time of its writes itself.
add_executable(manyfiles manyfiles/main.cpp)
# syncwaits: a mutex handed on (ReleaseMutex), SignalObjectAndWait, a periodic waitable timer, APCs to an alertable SleepEx.
add_executable(syncwaits syncwaits/main.cpp)
# waitresults: waits that time out, that one of several objects ends, abandoned ones; it prints how many of each at its end.
add_executable(waitresults waitresults/main.cpp)
# readiness: which socket or object ended a wait, compared with the runtime's events by tests/start-checks.
add_executable(readiness readiness/main.cpp)
target_link_libraries(readiness PRIVATE ws2_32)
# pools: work given to the Windows thread pool (work objects, one-time callbacks, QueueUserWorkItem, a timer) from own
# threads, and work objects made and closed far more often than the runtime has places for their wrappers.
add_executable(pools pools/main.cpp)
# harmless: calls the hooks once changed (socket addresses, the lock table); exit code 0 if they do what they should.
add_executable(harmless harmless/main.cpp)
# deadlocks: a ring of 12 threads, a lock that was handed on, and a busy pool that only looks like a deadlock.
add_executable(deadlocks deadlocks/main.cpp)

# With "Just My Code", as Visual Studio's Debug projects (CMake leaves it out): each function starts with code without a line.
foreach(app threadnames jobqueue staticio)
  target_compile_options(${app} PRIVATE $<$<CONFIG:Debug>:/JMC>)
endforeach()
