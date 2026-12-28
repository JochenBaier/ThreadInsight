// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#define PRINTLIB_EXPORTS
#include "printlib.h"

#include <boost/asio.hpp>
#include <boost/bind/bind.hpp>

#include <windows.h>

#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace print
{
    using boost::asio::ip::tcp;
    using Clock = std::chrono::steady_clock;

    // The library's settings: a global object whose constructor (own code) reads printlib.ini while the
    // DLL loads, on the thread that loads it (the main thread, before main).
    class Settings
    {
    public:
        Settings() { Load(); }
        int TimeoutMs() const { return m_timeoutMs; }

    private:
        void Load()
        {
            std::wstring path = Folder() + L"printlib.ini";
            m_timeoutMs = ReadNumber(path, 500);
            // The font table of the printer: many small calls while the DLL loads (more than main
            // makes in a while: main mostly sleeps).
            for (int i = 0; i < 20000; ++i)
                m_table[i % 64] += Register(i);
        }
        static int Register(int i) { return i * 7 % 13; }
        int m_table[64] = {};
        static std::wstring Folder()
        {
            wchar_t name[MAX_PATH] = L"";
            HMODULE self = nullptr;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&Settings::Folder), &self);
            GetModuleFileNameW(self, name, MAX_PATH);
            std::wstring folder = name;
            return folder.substr(0, folder.find_last_of(L'\\') + 1);
        }
        static int ReadNumber(const std::wstring& path, int fallback)
        {
            HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
            if (file == INVALID_HANDLE_VALUE)
                return fallback;
            char text[32] = {};
            DWORD read = 0;
            ReadFile(file, text, sizeof(text) - 1, &read, nullptr);
            CloseHandle(file);
            return read > 0 ? std::atoi(text) : fallback;
        }
        int m_timeoutMs = 500;
    };
    // Made by a start function the C runtime calls before main, put into its initializer table
    // directly (.CRT$XCU, as registration macros do): a plain own function, no "dynamic initializer".
    Settings* g_settings = nullptr;
    void __cdecl InitPrintLib() { g_settings = new Settings(); }
#pragma section(".CRT$XCU", read)
    __declspec(allocate(".CRT$XCU")) void(__cdecl* g_initPrintLib)() = InitPrintLib;

    struct Job
    {
        int id = 0;
        std::string request;   // "17 TEXT\n"
        int result = -1;
        Clock::time_point deadline;
        HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        ~Job() { CloseHandle(done); }
    };

    // The jobs from the API calls to the io_context: a ring buffer whose free and used slots two
    // semaphores count (a full ring makes the caller wait).
    class SpoolRing
    {
    public:
        static constexpr int kRingSize = 64;

        bool Push(std::shared_ptr<Job> job)
        {
            if (WaitForSingleObject(m_free, 1000) != WAIT_OBJECT_0)
                return false;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_slots[m_tail++ % kRingSize] = std::move(job);
            }
            ReleaseSemaphore(m_used, 1, nullptr);
            return true;
        }

        std::shared_ptr<Job> Pop()
        {
            if (WaitForSingleObject(m_used, 0) != WAIT_OBJECT_0)
                return nullptr;
            std::shared_ptr<Job> job;
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                job = std::move(m_slots[m_head++ % kRingSize]);
            }
            ReleaseSemaphore(m_free, 1, nullptr);
            return job;
        }

    private:
        HANDLE m_free = CreateSemaphoreW(nullptr, kRingSize, kRingSize, nullptr);
        HANDLE m_used = CreateSemaphoreW(nullptr, 0, kRingSize, nullptr);
        std::mutex m_mutex;
        std::array<std::shared_ptr<Job>, kRingSize> m_slots;
        unsigned m_head = 0, m_tail = 0;
    };

    // A printer: the io_context and its thread, the socket to the printer, the job ring, the timeout timer.
    // The library tells its user about each finished write through a handler passed as a parameter,
    // whose virtual methods it calls: HandleWrite → OnWritten → Dispatch →
    // Forwarder::Notify → Listener::Notify → Sink::Notify, five own levels below the asio
    // handler, one call each. The sink counts the write and accounts its bytes; IObserver is its second
    // base class, so the call goes through the compiler's thunk that adjusts `this`.
    struct Event
    {
        int kind;
        std::size_t bytes;
    };
    struct IObserver
    {
        virtual void Notify(const Event& e) = 0;
        virtual ~IObserver() = default;
    };
    struct IStats
    {
        virtual void Account(std::size_t bytes) = 0;
        virtual ~IStats() = default;
    };
    struct Sink : IStats, IObserver
    {
        void Notify(const Event& e) override
        {
            Count(e);
            Account(e.bytes);
        }
        void Account(std::size_t bytes) override { m_bytes += bytes; }
        void Count(const Event& e) { m_events += e.kind; }
        long long m_events = 0;
        std::size_t m_bytes = 0;
    };
    struct Listener : IObserver
    {
        explicit Listener(IObserver& next) : m_next(next) {}
        void Notify(const Event& e) override { m_next.Notify(e); }
        IObserver& m_next;
    };
    struct Forwarder : IObserver
    {
        explicit Forwarder(IObserver& next) : m_next(next) {}
        void Notify(const Event& e) override { m_next.Notify(e); }
        IObserver& m_next;
    };

    class Printer
    {
    public:
        // Everything asynchronous, with named handlers bound by boost::bind: the connect
        // (HandleConnect), the writes (HandleWrite), the reads (HandleRead), the timeout timer
        // (HandleTimer).
        explicit Printer(int port)
            : m_work(boost::asio::make_work_guard(m_io)), m_socket(m_io), m_timer(m_io),
              m_endpoint(boost::asio::ip::make_address("127.0.0.1"), static_cast<unsigned short>(port))
        {
            m_socket.async_connect(m_endpoint, boost::bind(&Printer::HandleConnect, this, boost::asio::placeholders::error));
            StartTimer();
            StartPoll();
            m_thread = std::thread([this] { Run(); });
        }

        ~Printer()
        {
            m_work.reset();
            m_io.stop();
            if (m_thread.joinable())
                m_thread.join();
        }

        // An API call: the job into the ring, the io_context woken, then the answer awaited.
        int Call(const char* command)
        {
            auto job = std::make_shared<Job>();
            job->id = ++m_nextId;
            job->request = std::to_string(job->id) + " " + command + "\n";
            job->deadline = Clock::now() + std::chrono::milliseconds(500);
            if (!PutJob(job))
                return -1;
            return WaitForJob(*job);
        }

    private:
        bool PutJob(const std::shared_ptr<Job>& job)
        {
            if (!m_ring.Push(job))
                return false;
            boost::asio::post(m_io, [this] { ProcessJobs(); }); // wakes the io_context
            return true;
        }

        static int WaitForJob(Job& job)
        {
            if (WaitForSingleObject(job.done, 2000) != WAIT_OBJECT_0)
                return -2;
            return job.result;
        }

        // The io_context thread (named).
        void Run()
        {
            SetThreadDescription(GetCurrentThread(), L"PrinterIo");
            Loop();
        }

        // Own frames between the thread's entry and io_context::run: the handlers are
        // still the event loop's.
        void Loop()
        {
            for (bool again = true; again;)
                again = RunIo();
        }
        bool RunIo()
        {
            m_io.run();
            return false;
        }

        // On the io thread: all waiting jobs out to the printer.
        void ProcessJobs()
        {
            while (auto job = m_ring.Pop())
            {
                m_pending[job->id] = job;
                m_outbox += job->request;
            }
            Write();
        }

        // Connected (or not: again in 500 ms); then reading, and the jobs that came meanwhile out.
        void HandleConnect(const boost::system::error_code& ec)
        {
            if (ec)
            {
                m_socket.close();
                m_retry.expires_after(std::chrono::milliseconds(500));
                m_retry.async_wait([this](const boost::system::error_code& e) {
                    if (!e)
                        m_socket.async_connect(m_endpoint, boost::bind(&Printer::HandleConnect, this, boost::asio::placeholders::error));
                });
                return;
            }
            m_connected = true;
            m_since = Clock::now();
            StartRead();
            Write();
        }

        void Write()
        {
            if (m_writing || m_outbox.empty() || !m_connected)
                return;
            m_writing = true;
            m_sending = std::move(m_outbox);
            m_outbox.clear();
            boost::asio::async_write(m_socket, boost::asio::buffer(m_sending),
                boost::bind(&Printer::HandleWrite, this, boost::asio::placeholders::error, boost::asio::placeholders::bytes_transferred));
        }

        void HandleWrite(const boost::system::error_code& ec, std::size_t bytes)
        {
            m_writing = false;
            m_sending.clear();
            OnWritten(bytes);
            if (!ec)
                Write(); // what came while writing
        }

        void OnWritten(std::size_t bytes) { Dispatch(m_forwarder, Event{ 1, bytes }); }
        void Dispatch(IObserver& handler, const Event& e) { handler.Notify(e); }
        Sink m_sink;
        Listener m_listener{ m_sink };
        Forwarder m_forwarder{ m_listener };

        void StartRead()
        {
            boost::asio::async_read_until(m_socket, m_input, '\n',
                boost::bind(&Printer::HandleRead, this, boost::asio::placeholders::error, boost::asio::placeholders::bytes_transferred));
        }

        void HandleRead(const boost::system::error_code& ec, std::size_t)
        {
            if (ec)
                return;
            std::istream in(&m_input);
            std::string line;
            std::getline(in, line);
            // The printer's first answers (its first 3 s) are checked as its identification too, then never
            // again: a handler's call kept as a place from then (its frames' counts of then) beside the
            // ones made all the time. Every row of such a handler said "< 1 % of the calls".
            if (Clock::now() - m_since < std::chrono::seconds(3))
                CheckIdent(line);
            OnAnswer(line);
            // The program's C callback (a function pointer in a struct it set through the API).
            if (m_handlers.onPrinted)
                m_handlers.onPrinted(m_number, static_cast<int>(line.size()), m_handlers.context);
            StartRead();
        }

    public:
        void SetHandlers(int printerNr, const Print_Handlers& handlers)
        {
            m_number = printerNr;
            m_handlers = handlers;
        }

    private:
        Print_Handlers m_handlers{};
        int m_number = 0;
    public:

        // "17 4711": the answer to job 17.
        // The answer's data decoded: a decoder whose way depends on the data, four levels of
        // four ways each (341 small functions, 256 ways through them), inside HandleRead. The
        // parallel stacks page froze on such handlers (each way is a place).
        template <int Level, int Index>
        struct Decoder
        {
            static int Run(int bits)
            {
                if constexpr (Level == 4)
                    return Index;
                else
                    switch ((bits >> (2 * Level)) & 3)
                    {
                    case 0: return Decoder<Level + 1, 4 * Index>::Run(bits);
                    case 1: return Decoder<Level + 1, 4 * Index + 1>::Run(bits);
                    case 2: return Decoder<Level + 1, 4 * Index + 2>::Run(bits);
                    default: return Decoder<Level + 1, 4 * Index + 3>::Run(bits);
                    }
            }
        };

        void CheckIdent(const std::string& line) { m_ident += line.size(); }
        std::size_t m_ident = 0;
        Clock::time_point m_since;

        static int Validate(int value) { return value >= 0 ? 1 : 0; }
        static int Scale(int value) { return value / 10; }
        int Store(int value) { m_last = value; return 0; }
        int m_last = 0;

        int Decode(int value)
        {
            int sum = 0;
            for (int i = 0; i < 16; ++i)
                sum += Decoder<0, 0>::Run(value * 31 + i * 97);
            return sum;
        }

        void OnAnswer(const std::string& line)
        {
            int id = 0, value = 0;
            if (sscanf_s(line.c_str(), "%d %d", &id, &value) != 2)
                return;
            m_decoded += Decode(value);
            // Small checks made only for some answers (a handler's getters and checks,
            // each in 50-85 % of its calls): rows of its box with their share, not a box each. Validate in 75 %: at 86 %
            // (id % 7) it was at the viewer's 80 % line, a step without its share once all calls were recorded.
            if (id % 4 != 0)
                m_decoded += Validate(value);
            if (id % 3 != 0)
                m_decoded += Scale(value);
            if (id % 2 == 0)
                m_decoded += Store(value);
            auto it = m_pending.find(id);
            if (it != m_pending.end())
                Finish(it->second, value);
        }

        void Finish(std::shared_ptr<Job> job, int result)
        {
            job->result = result;
            m_pending.erase(job->id);
            SetEvent(job->done);
        }

        // A poll cycle (a timer handler with three levels of several
        // calls each): every 50 ms HandlePoll locks and unlocks through short chains, Update reads
        // the state through a dozen small getters and checks (some only in some cycles), and in two
        // of three cycles SendRequests builds a request frame through chains two and three deep and
        // writes it to the printer; about once in a hundred cycles it also wakes the user (SetEvent).
        struct Buffer
        {
            void Reserve(std::size_t n) { if (m_data.capacity() < m_data.size() + n) m_data.reserve(m_data.size() + n + 64); }
            void Append(const std::string& text) { Reserve(text.size()); m_data += text; }
            std::string m_data;
        };
        struct Convert
        {
            static int Round(double v) { return static_cast<int>(v + 0.5); }
            static int Clamp(double v) { return Round(v < 0 ? 0 : v > 1000 ? 1000 : v); }
            static int ToRaw(double v) { return Clamp(v * 10); }
        };
        struct Guard
        {
            static void Enter(std::mutex& m) { MutexLock(m); }
            static void MutexLock(std::mutex& m) { m.lock(); }
            static void Leave(std::mutex& m) { MutexUnlock(m); }
            static void MutexUnlock(std::mutex& m) { m.unlock(); }
        };

        void StartPoll()
        {
            m_poll.expires_after(std::chrono::milliseconds(50));
            m_poll.async_wait(boost::bind(&Printer::HandlePoll, this, boost::asio::placeholders::error));
        }

        void HandlePoll(const boost::system::error_code& ec)
        {
            if (ec)
                return;
            ++m_cycle;
            Guard::Enter(m_state);
            Update();
            Guard::Leave(m_state);
            Housekeeping();
            StartPoll();
        }

        int GetMode() { return m_mode; }
        int GetFlags() { return m_flags; }
        int GetLimit() { return m_limit; }
        bool IsReady() { return m_connected; }
        int ConfigFind(int key) { return key * 3 % 17; }
        int ConfigGet(int key) { return ConfigFind(key); }
        int ScaleValue(int v) { return v * 2; }
        int Checksum(int v) { return v ^ 0x5a; }
        int Pack(int v) { return v & 0xff; }
        int Swap(int v) { return ((v & 0xff) << 8) | ((v >> 8) & 0xff); }
        int Filter(int v) { return v > m_limit ? m_limit : v; }

        void Update()
        {
            int v = GetMode() + GetFlags() + GetLimit() + (IsReady() ? 1 : 0);
            v += ConfigGet(m_cycle % 5);
            v += ConfigFind(m_cycle % 7);
            if (m_cycle % 3 != 0)
                v += ScaleValue(v);
            if (m_cycle % 4 != 0)
                v += Convert::ToRaw(v / 7.0);
            v = Swap(Pack(Checksum(v)));
            if (m_cycle % 7 != 0)
                v = Filter(v);
            m_value = v;
            if (m_cycle % 3 != 0)
                SendRequests();
        }

        void FrameBegin(Buffer& b) { b.Append("STATUS "); } // no id: the printer does not answer it
        void HeaderWrite(Buffer& b) { b.Reserve(8); }
        void BodyWrite(Buffer& b) { b.Append(std::to_string(Convert::ToRaw(m_value))); }
        void CrcAdd(Buffer& b) { b.Reserve(2); }
        void Seal(Buffer& b) { b.m_data.push_back(10); } // the line's end
        void Transmit(const Buffer& b)
        {
            m_outbox += b.m_data;
            Write();
        }
        void NotifyUser() { SetEvent(m_notify); }

        void SendRequests()
        {
            Buffer frame;
            FrameBegin(frame);
            HeaderWrite(frame);
            BodyWrite(frame);
            CrcAdd(frame);
            Seal(frame);
            if (IsReady())
                Transmit(frame);
            if (m_cycle % 101 == 0)
                NotifyUser();
        }

        void Trim() { if (m_outbox.size() > 4096) m_outbox.clear(); }
        void CountCycle() { ++m_cycles; }
        void Housekeeping()
        {
            Trim();
            CountCycle();
        }

        // Every 100 ms: jobs without an answer in time fail.
        void StartTimer()
        {
            m_timer.expires_after(std::chrono::milliseconds(100));
            m_timer.async_wait(boost::bind(&Printer::HandleTimer, this, boost::asio::placeholders::error));
        }

        void HandleTimer(const boost::system::error_code& ec)
        {
            if (ec)
                return;
            CheckTimeouts();
            StartTimer();
        }

        void CheckTimeouts()
        {
            auto now = Clock::now();
            std::vector<std::shared_ptr<Job>> late;
            for (auto& [id, job] : m_pending)
                if (job->deadline < now)
                    late.push_back(job);
            for (auto& job : late)
                Finish(job, -2);
        }

        boost::asio::io_context m_io;
        boost::asio::executor_work_guard<boost::asio::io_context::executor_type> m_work;
        tcp::socket m_socket;
        boost::asio::steady_timer m_timer;
        boost::asio::steady_timer m_retry{ m_io }; // connect again
        boost::asio::steady_timer m_poll{ m_io };  // the poll cycle
        std::mutex m_state;
        int m_cycle = 0, m_mode = 2, m_flags = 5, m_limit = 900, m_value = 0;
        long long m_cycles = 0;
        HANDLE m_notify = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        tcp::endpoint m_endpoint;
        std::string m_sending; // the write in progress
        boost::asio::streambuf m_input;
        bool m_connected = false;
        bool m_writing = false;
        std::string m_outbox;
        std::map<int, std::shared_ptr<Job>> m_pending; // the io thread's only
        long long m_decoded = 0;
        SpoolRing m_ring;
        std::atomic<int> m_nextId{ 0 };
        std::thread m_thread; // last: starts when the rest is ready
    };

    std::mutex g_mutex;
    std::map<int, std::unique_ptr<Printer>> g_printers;
    std::map<int, int> g_documents; // document -> printer
    int g_nextPrinter = 0, g_nextDocument = 0;

    Printer* PrinterOfLocked(int printerNr) // g_mutex held
    {
        auto it = g_printers.find(printerNr);
        return it != g_printers.end() ? it->second.get() : nullptr;
    }

    Printer* PrinterOf(int printerNr)
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        return PrinterOfLocked(printerNr);
    }

    Printer* PrinterOfDocument(int document)
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        auto it = g_documents.find(document);
        return it != g_documents.end() ? PrinterOfLocked(it->second) : nullptr;
    }

    int Print(int document, const char* command)
    {
        Printer* printer = PrinterOfDocument(document);
        return printer ? printer->Call(command) : -1;
    }
}

extern "C" int Print_Open(void)
{
    char text[16] = {};
    int port = GetEnvironmentVariableA("PRINTLIB_PORT", text, sizeof(text)) > 0 ? std::atoi(text) : 47130;
    auto printer = std::make_unique<print::Printer>(port); // connects asynchronously: jobs wait meanwhile
    std::lock_guard<std::mutex> lock(print::g_mutex);
    int printerNr = ++print::g_nextPrinter;
    print::g_printers[printerNr] = std::move(printer);
    return printerNr;
}

extern "C" int Print_StartDocument(int printerNr)
{
    print::Printer* printer = print::PrinterOf(printerNr);
    if (!printer || printer->Call("BEGIN") < 0)
        return -1;
    std::lock_guard<std::mutex> lock(print::g_mutex);
    int document = ++print::g_nextDocument;
    print::g_documents[document] = printerNr;
    return document;
}

extern "C" int Print_SetHandlers(int printerNr, const Print_Handlers* handlers)
{
    print::Printer* printer = print::PrinterOf(printerNr);
    if (!printer || !handlers)
        return -1;
    printer->SetHandlers(printerNr, *handlers); // set before the connect: no answer comes earlier
    return 0;
}

extern "C" int Print_Text(int document) { return print::Print(document, "TEXT"); }
extern "C" int Print_Image(int document) { return print::Print(document, "IMAGE"); }
extern "C" int Print_Table(int document) { return print::Print(document, "TABLE"); }
extern "C" int Print_Label(int document) { return print::Print(document, "LABEL"); }

extern "C" int Print_Close(int printerNr)
{
    print::Printer* printer = print::PrinterOf(printerNr);
    return printer ? printer->Call("END") : -1;
}
