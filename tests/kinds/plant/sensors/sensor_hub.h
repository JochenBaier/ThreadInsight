// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"

#include <condition_variable>
#include <deque>
#include <functional>
#include <future>
#include <mutex>
#include <shared_mutex>
#include <stop_token>
#include <thread>
#include <vector>

namespace plant::sensors
{
    struct Sample
    {
        int sensor = 0;
        double value = 0;
    };

    // The samples of all sensors: std::mutex and std::condition_variable.
    class SampleQueue
    {
    public:
        void push(Sample sample);
        bool pop(Sample& sample, std::stop_token stop);

    private:
        std::mutex m_mutex;
        std::condition_variable m_ready;
        std::deque<Sample> m_samples;
    };

    // The latest value per sensor: written by the aggregator, read by the HMI (std::shared_mutex).
    class LatestValues
    {
    public:
        static constexpr int Count = 4;
        void update(int sensor, double value);
        std::vector<double> snapshot() const;

    private:
        mutable std::shared_mutex m_mutex;
        double m_values[Count] = {};
    };

    // A sensor thread: every 10 ms a sample from its ADC.
    class Sensor
    {
    public:
        Sensor(int id, SampleQueue& queue) : m_id(id), m_queue(queue) {}
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        double acquire();

        int m_id;
        SampleQueue& m_queue;
        unsigned m_count = 0;
        std::jthread m_thread;
    };

    // The analog-digital converter of a sensor: conversion and calibration.
    class Adc
    {
    public:
        static double convert(int channel, unsigned raw);

    private:
        static double calibrate(int channel, double volts);
    };

    // Collects the samples: latest values, and a batch of 20 for the processing pipeline, whose
    // result (a std::future) it waits for before it hands over the next batch.
    class Aggregator
    {
    public:
        using BatchSink = std::function<std::future<double>(std::vector<double>)>;
        Aggregator(SampleQueue& queue, LatestValues& values, BatchSink sink) : m_queue(queue), m_values(values), m_sink(std::move(sink)) {}
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        void handOver();

        SampleQueue& m_queue;
        LatestValues& m_values;
        BatchSink m_sink;
        std::vector<double> m_batch;
        std::future<double> m_pending;
        double m_lastResult = 0;
        std::jthread m_thread;
    };
}
