// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// printlib.dll: a printer library with a C API, built on boost::asio and completely asynchronous
// (HandleConnect, HandleWrite, HandleRead, HandleTimer). Each printer has one io_context thread that
// serves a ring buffer of print jobs and a TCP socket to the printer (here: printersim.exe), and a
// timer every 100 ms that fails jobs without an answer in time. The API calls put a job into the
// ring (guarded by semaphores: at most kRingSize jobs), wake the io_context, which sends all waiting
// jobs, and wait for the job's answer.
#pragma once
#ifdef PRINTLIB_EXPORTS
#define PRINTLIB_API __declspec(dllexport)
#else
#define PRINTLIB_API __declspec(dllimport)
#endif

#ifdef __cplusplus
extern "C" {
#endif
// Opens a printer: its io_context thread and its connection (127.0.0.1, port from the
// environment variable PRINTLIB_PORT, default 47130). Returns the printer number, < 0: error.
PRINTLIB_API int Print_Open(void);
// Starts a document. Returns the document number, < 0: error.
PRINTLIB_API int Print_StartDocument(int printerNr);
// Print one item into the document. Returns the printer's answer, < 0: error (-2: timeout).
PRINTLIB_API int Print_Text(int document);
PRINTLIB_API int Print_Image(int document);
PRINTLIB_API int Print_Table(int document);
PRINTLIB_API int Print_Label(int document);
PRINTLIB_API int Print_Close(int printerNr);
// The program's C callbacks: function pointers in a struct, set through the API. The
// printer's io_context thread calls onPrinted for every answer from the printer (from HandleRead).
typedef struct Print_Handlers
{
    void (*onPrinted)(int printerNr, int value, void* context);
    void* context;
} Print_Handlers;
PRINTLIB_API int Print_SetHandlers(int printerNr, const Print_Handlers* handlers);
#ifdef __cplusplus
}
#endif
