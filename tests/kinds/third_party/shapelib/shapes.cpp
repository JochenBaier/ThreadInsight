// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// shapelib: a stand-in for a library with its own worker thread (thorvg's task thread in Godot): its work has lambdas
// deep inside. Under third_party\, so ThreadInsight counts it as library code. Used by ownentry.
#include "shapes.h"

#include <windows.h>

#include <functional>
#include <vector>

namespace shapelib
{
    struct Shape
    {
        int id;
        int parent;
        double weight;
    };

    double Inherit(Shape& to, const Shape& from)
    {
        to.weight = (to.weight + from.weight) / 2;
        return to.weight;
    }

    double Resolve(std::vector<Shape>& shapes)
    {
        // Lambdas inside the work, with a function below them that makes most of the calls.
        auto find = [&](int id) -> Shape* {
            for (auto& s : shapes)
                if (s.id == id)
                    return &s;
            return nullptr;
        };
        auto inheritAll = [&]() {
            double sum = 0;
            for (auto& s : shapes)
                if (Shape* p = find(s.parent))
                    sum += Inherit(s, *p);
            return sum;
        };
        return inheritAll();
    }

    double Load(int round)
    {
        std::vector<Shape> shapes;
        for (int i = 0; i < 200; i++)
            shapes.push_back({i, (i * 7 + round) % 200, double(i)});
        return Resolve(shapes);
    }

    void Loader::Run()
    {
        int round = 0;
        while (m_running)
        {
            m_total += Load(round++);
            Sleep(20);
        }
    }

    std::thread Loader::StartFlusher()
    {
        std::function<void()> body = [this] { FlushLoop(); };
        return std::thread(body);
    }

    void Loader::FlushLoop()
    {
        while (m_running)
        {
            Flush();
            Sleep(30);
        }
    }

    int Loader::Flush()
    {
        return int(m_total) % 7;
    }
}
