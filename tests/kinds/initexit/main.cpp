// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// initexit: global objects with constructors and destructors that do something, as a program's
// start and end (before and after main), with pugixml: a configuration document, a map of data
// types read from XML by initialize_datatype_map, a settings file read at start (OS calls), and a
// log written out by a destructor at the end. main itself is short; --runtime keeps it waiting.
// --plugin: main loads plugins\filter.dll (LoadLibrary), whose global object is made then, below main.

#include "pugixml.hpp"

#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <map>
#include <string>
#include <string_view>

// As a library of headers has one (boost::asio's winsock_init_instance): a global object in the library's namespace, in each
// module that includes it.
namespace asio::detail
{
    class winsock_init
    {
    public:
        winsock_init() { startup(); }
        ~winsock_init() { cleanup(); }

    private:
        void startup() { ++m_count; }
        void cleanup() { --m_count; }
        int m_count = 0;
    };

    static const winsock_init winsock_init_instance;
}

namespace initexit
{
    // The data types of a protocol, from an XML table: a static map filled before main.
    std::map<std::string, int> initialize_datatype_map()
    {
        static const char* table =
            "<types><type name='BOOL' size='1'/><type name='INT' size='2'/><type name='DINT' size='4'/>"
            "<type name='REAL' size='4'/><type name='LREAL' size='8'/><type name='STRING' size='256'/></types>";
        pugi::xml_document doc;
        doc.load_string(table);
        std::map<std::string, int> types;
        for (auto type : doc.child("types").children("type"))
            types[type.attribute("name").as_string()] = type.attribute("size").as_int();
        return types;
    }

    const std::map<std::string, int> g_datatypes = initialize_datatype_map();

    // The configuration: a document loaded from a file next to the program (if it is there).
    class Config
    {
    public:
        Config() { load(); }
        ~Config() { m_doc.reset(); }
        int devices() const { return m_doc.child("config").child("devices").attribute("count").as_int(1); }

    private:
        void load()
        {
            wchar_t path[MAX_PATH];
            GetModuleFileNameW(nullptr, path, MAX_PATH);
            std::wstring file(path);
            file = file.substr(0, file.find_last_of(L'\\') + 1) + L"initexit.xml";
            if (!m_doc.load_file(file.c_str()))
                m_doc.load_string("<config><devices count='2'/></config>");
        }

        pugi::xml_document m_doc;
    };

    Config g_config;

    // A log kept in memory, written out by its destructor at the end (after main).
    class Log
    {
    public:
        void add(const std::string& line) { m_lines += line + "\n"; }
        ~Log() { flush(); }

    private:
        void flush()
        {
            wchar_t path[MAX_PATH];
            GetTempPathW(MAX_PATH, path);
            std::wstring file = std::wstring(path) + L"initexit.log";
            HANDLE h = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
            if (h == INVALID_HANDLE_VALUE)
                return;
            DWORD written = 0;
            WriteFile(h, m_lines.data(), static_cast<DWORD>(m_lines.size()), &written, nullptr);
            CloseHandle(h);
        }

        std::string m_lines;
    };

    Log g_log;

    // A registry of handlers: small, nothing to see (a constructor and destructor of no time).
    class Registry
    {
    public:
        Registry() { add(); }
        ~Registry() { remove(); }

    private:
        void add() { ++m_count; }
        void remove() { --m_count; }
        int m_count = 0;
    };

    Registry g_registry;
}

void loadPlugin()
{
    if (!LoadLibraryW(L"plugins\\filter.dll"))
        std::printf("plugins\\filter.dll not loaded: %lu\n", GetLastError());
}

int main(int argc, char** argv)
{
    for (int i = 1; i < argc; i++)
        if (std::string_view(argv[i]) == "--plugin")
            loadPlugin();
    double runtime = 0;
    for (int i = 1; i + 1 < argc; i++)
        if (std::string_view(argv[i]) == "--runtime")
            runtime = std::atof(argv[++i]);
    initexit::g_log.add("devices: " + std::to_string(initexit::g_config.devices()));
    initexit::g_log.add("types: " + std::to_string(initexit::g_datatypes.size()));
    std::printf("types %zu, devices %d\n", initexit::g_datatypes.size(), initexit::g_config.devices());
    Sleep(static_cast<DWORD>(runtime * 1000));
    return 0;
}
