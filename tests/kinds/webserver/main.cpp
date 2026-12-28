// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// webserver: many threads whose stacks branch on several levels, for the parallel stacks page.
// An acceptor queues a request every 80 ms (page, api, upload, report, in turn); twelve sessions
// take them and handle them, each in its own way:
//   page:   Router::route → PageRenderer::render → Template::expand → Cache::lookup (the cache lock)
//           → Template::fill (works a while)
//   api:    Router::route → ApiHandler::call → Db::query → DbConnection::execute (waits for the db)
//   upload: Router::route → UploadHandler::store → FileStore::write (WriteFile) → FileStore::sync
//   report: Router::route → ReportHandler::build → Db::query (the same as api, from another place)
//           → Formatter::format
// Two db threads answer the queries after 100..400 ms; a janitor holds the cache lock for 400 ms
// every 1.5 s (Cache::refresh), so page sessions queue up on it; a logger waits on a condition
// variable for lines. So at any time the sessions are spread over the branches, some waiting for
// the db, some for the cache lock (an arrow to the janitor), some for a request.

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace web
{
    enum class Kind { Page, Api, Upload, Report };

    struct Request
    {
        Kind kind;
        int id;
    };

    // Requests from the acceptor to the sessions (a critical section and an event).
    class RequestQueue
    {
    public:
        RequestQueue() : m_ready(CreateEventW(nullptr, FALSE, FALSE, nullptr)) { InitializeCriticalSection(&m_lock); }
        ~RequestQueue()
        {
            CloseHandle(m_ready);
            DeleteCriticalSection(&m_lock);
        }

        void push(Request r)
        {
            EnterCriticalSection(&m_lock);
            m_requests.push_back(r);
            LeaveCriticalSection(&m_lock);
            SetEvent(m_ready);
        }

        bool take(Request& r)
        {
            for (;;)
            {
                EnterCriticalSection(&m_lock);
                if (!m_requests.empty())
                {
                    r = m_requests.front();
                    m_requests.pop_front();
                    bool more = !m_requests.empty();
                    LeaveCriticalSection(&m_lock);
                    if (more)
                        SetEvent(m_ready); // the next session takes the next one
                    return true;
                }
                LeaveCriticalSection(&m_lock);
                if (WaitForSingleObject(m_ready, 500) == WAIT_TIMEOUT)
                    return false;
            }
        }

    private:
        CRITICAL_SECTION m_lock;
        HANDLE m_ready;
        std::deque<Request> m_requests;
    };

    // The database: queries wait on an event the db threads set when the answer is there.
    class Database
    {
    public:
        struct Query
        {
            HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            int cost = 0;
            ~Query() { CloseHandle(done); }
        };

        void submit(Query* q)
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_queries.push_back(q);
            }
            m_wake.notify_one();
        }

        Query* next(const std::atomic<bool>& stop)
        {
            std::unique_lock<std::mutex> lock(m_mutex);
            m_wake.wait_for(lock, std::chrono::milliseconds(500), [&] { return stop || !m_queries.empty(); });
            if (m_queries.empty())
                return nullptr;
            auto* q = m_queries.front();
            m_queries.pop_front();
            return q;
        }

    private:
        std::mutex m_mutex;
        std::condition_variable m_wake;
        std::deque<Query*> m_queries;
    };

    class DbConnection
    {
    public:
        explicit DbConnection(Database& db) : m_db(db) {}
        void execute(int cost)
        {
            Database::Query q;
            q.cost = cost;
            m_db.submit(&q);
            WaitForSingleObject(q.done, INFINITE);
        }

    private:
        Database& m_db;
    };

    class Db
    {
    public:
        explicit Db(Database& db) : m_connection(db) {}
        void query(int cost) { m_connection.execute(cost); }

    private:
        DbConnection m_connection;
    };

    // Answers the queries, one at a time per thread.
    class DbServer
    {
    public:
        explicit DbServer(Database& db) : m_db(db) {}
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
                if (auto* q = m_db.next(stop))
                {
                    plan(q->cost);
                    SetEvent(q->done);
                }
        }

    private:
        void plan(int cost) { scan(cost); }
        void scan(int cost) { std::this_thread::sleep_for(std::chrono::milliseconds(cost)); }

        Database& m_db;
    };

    // The page cache, behind one lock the janitor holds while it refreshes.
    class Cache
    {
    public:
        Cache() { InitializeCriticalSection(&m_lock); }
        ~Cache() { DeleteCriticalSection(&m_lock); }

        int lookup(int key)
        {
            EnterCriticalSection(&m_lock);
            int value = m_version + key;
            LeaveCriticalSection(&m_lock);
            return value;
        }

        void refresh()
        {
            EnterCriticalSection(&m_lock);
            rebuild();
            ++m_version;
            LeaveCriticalSection(&m_lock);
        }

    private:
        void rebuild() { std::this_thread::sleep_for(std::chrono::milliseconds(400)); }

        CRITICAL_SECTION m_lock;
        int m_version = 0;
    };

    // Lines to the log, written by the logger thread.
    class Logger
    {
    public:
        void line(std::string text)
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_lines.push_back(std::move(text));
            }
            m_wake.notify_one();
        }

        void run(const std::atomic<bool>& stop)
        {
            std::unique_lock<std::mutex> lock(m_mutex);
            while (!stop)
            {
                m_wake.wait_for(lock, std::chrono::milliseconds(500));
                while (!m_lines.empty())
                {
                    m_written += m_lines.front().size();
                    m_lines.pop_front();
                }
            }
        }

    private:
        std::mutex m_mutex;
        std::condition_variable m_wake;
        std::deque<std::string> m_lines;
        size_t m_written = 0;
    };

    class Template
    {
    public:
        explicit Template(Cache& cache) : m_cache(cache) {}
        void expand(int id)
        {
            m_cache.lookup(id);
            fill(id);
        }

    private:
        void fill(int id) { std::this_thread::sleep_for(std::chrono::milliseconds(150 + id % 5 * 40)); }
        Cache& m_cache;
    };

    class PageRenderer
    {
    public:
        explicit PageRenderer(Cache& cache) : m_template(cache) {}
        void render(int id) { m_template.expand(id); }

    private:
        Template m_template;
    };

    class ApiHandler
    {
    public:
        explicit ApiHandler(Database& db) : m_db(db) {}
        void call(int id) { m_db.query(120 + id % 4 * 60); }

    private:
        Db m_db;
    };

    class FileStore
    {
    public:
        void write(int id)
        {
            wchar_t folder[MAX_PATH], path[MAX_PATH];
            GetTempPathW(MAX_PATH, folder);
            swprintf_s(path, L"%swebserver_upload_%d.bin", folder, id % 4);
            HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY, nullptr);
            if (file != INVALID_HANDLE_VALUE)
            {
                char data[4096] = {};
                DWORD written = 0;
                WriteFile(file, data, sizeof(data), &written, nullptr);
                CloseHandle(file);
            }
            sync();
        }

    private:
        void sync() { std::this_thread::sleep_for(std::chrono::milliseconds(250)); }
    };

    class UploadHandler
    {
    public:
        void store(int id) { m_files.write(id); }

    private:
        FileStore m_files;
    };

    class Formatter
    {
    public:
        void format(int id) { std::this_thread::sleep_for(std::chrono::milliseconds(200 + id % 3 * 50)); }
    };

    class ReportHandler
    {
    public:
        explicit ReportHandler(Database& db) : m_db(db) {}
        void build(int id)
        {
            m_db.query(250);
            m_formatter.format(id);
        }

    private:
        Db m_db;
        Formatter m_formatter;
    };

    class Router
    {
    public:
        Router(Cache& cache, Database& db) : m_pages(cache), m_api(db), m_reports(db) {}
        void route(const Request& r)
        {
            switch (r.kind)
            {
            case Kind::Page: m_pages.render(r.id); break;
            case Kind::Api: m_api.call(r.id); break;
            case Kind::Upload: m_uploads.store(r.id); break;
            case Kind::Report: m_reports.build(r.id); break;
            }
        }

    private:
        PageRenderer m_pages;
        ApiHandler m_api;
        UploadHandler m_uploads;
        ReportHandler m_reports;
    };

    class Session
    {
    public:
        Session(RequestQueue& queue, Cache& cache, Database& db, Logger& log) : m_queue(queue), m_router(cache, db), m_log(log) {}

        void run(const std::atomic<bool>& stop)
        {
            Request r{};
            while (!stop)
                if (m_queue.take(r))
                    handle(r);
        }

    private:
        void handle(const Request& r)
        {
            m_router.route(r);
            m_log.line("request " + std::to_string(r.id) + " done");
        }

        RequestQueue& m_queue;
        Router m_router;
        Logger& m_log;
    };

    class Acceptor
    {
    public:
        explicit Acceptor(RequestQueue& queue) : m_queue(queue) {}
        void run(const std::atomic<bool>& stop)
        {
            for (int id = 0; !stop; ++id)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(80));
                m_queue.push(Request{ static_cast<Kind>(id % 4), id });
            }
        }

    private:
        RequestQueue& m_queue;
    };

    class Janitor
    {
    public:
        explicit Janitor(Cache& cache) : m_cache(cache) {}
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(1100));
                m_cache.refresh();
            }
        }

    private:
        Cache& m_cache;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("webserver: %.0f s, 12 sessions, 2 db threads, a janitor, a logger, an acceptor\n", runtime);

    web::RequestQueue queue;
    web::Cache cache;
    web::Database db;
    web::Logger log;
    std::vector<web::Session> sessions;
    for (int i = 0; i < 12; ++i)
        sessions.emplace_back(queue, cache, db, log);
    std::vector<web::DbServer> dbServers{ web::DbServer(db), web::DbServer(db) };
    web::Janitor janitor(cache);
    web::Acceptor acceptor(queue);

    // The db threads stop after the sessions: a session's last query still gets its answer.
    std::atomic<bool> stop{ false }, dbStop{ false };
    std::vector<std::thread> threads, dbThreads;
    for (auto& s : sessions)
        threads.emplace_back([&s, &stop] { s.run(stop); });
    for (auto& d : dbServers)
        dbThreads.emplace_back([&d, &dbStop] { d.run(dbStop); });
    threads.emplace_back([&] { janitor.run(stop); });
    threads.emplace_back([&] { log.run(stop); });
    threads.emplace_back([&] { acceptor.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : threads)
        t.join();
    dbStop = true;
    for (auto& t : dbThreads)
        t.join();
    return 0;
}
