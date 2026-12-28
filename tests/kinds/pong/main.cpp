// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// pong: a small game of Pong, the example of ThreadInsight's README. Four threads:
//
//   the UI thread (wWinMain)   the window; a timer redraws the court about 60 times a second (Renderer::draw, GDI),
//                              as big as the window is: the window can be resized, the game stays the same
//   the game thread (Game::run) moves the ball 125 times a second, then wakes both players (SetEvent) and waits
//                              until both have moved (WaitForMultipleObjects)
//   two player threads         both run Player::run: wait for the game's tick (WaitForSingleObject), think, move the
//                              paddle, tell the game (SetEvent). Both play the same way to win points: work out where
//                              the ball will arrive, bounces included, and meet it with the part of the paddle that
//                              sends it furthest from the other paddle. One thread function, two threads: one box with
//                              both, or each in a box of its own (the box's Threads menu).
//
// All of them share the court under one lock (Court, a CRITICAL_SECTION). The threads name themselves
// (SetThreadDescription): "game", "left player", "right player"; the window shows the players' thread ids.
//
//   pong [--runtime <seconds>]   (default: until the window is closed)

#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>

namespace pong
{
    constexpr int kWidth = 480, kHeight = 288;               // the court; the window shows it in any size
    constexpr double kPaddleHeight = 50, kPaddleWidth = 8, kBallSize = 8, kPaddleInset = 16;
    constexpr double kStep = 1.0 / 125;                      // seconds per game step
    constexpr double kStartSpeed = 200, kMaxSpeed = 490;     // the ball, pixels per second
    constexpr int kLeft = 0, kRight = 1;

    struct State
    {
        double ballX = kWidth / 2.0, ballY = kHeight / 2.0, velX = 0, velY = 0;
        double paddle[2] = { kHeight / 2.0, kHeight / 2.0 }; // the paddles' centres
        int score[2] = {};
        int rally = 0;                                       // returns in this rally
    };

    // The court: what all threads share, under one lock.
    class Court
    {
    public:
        Court() { InitializeCriticalSection(&m_lock); }
        ~Court() { DeleteCriticalSection(&m_lock); }

        State read()
        {
            EnterCriticalSection(&m_lock);
            State copy = m_state;
            LeaveCriticalSection(&m_lock);
            return copy;
        }

        void lock() { EnterCriticalSection(&m_lock); }
        void unlock() { LeaveCriticalSection(&m_lock); }
        State& state() { return m_state; } // only between lock() and unlock()

    private:
        CRITICAL_SECTION m_lock;
        State m_state;
    };

    // The x of a paddle's face (where the ball meets it).
    double faceOf(int side) { return side == kLeft ? kPaddleInset + kPaddleWidth : kWidth - kPaddleInset - kPaddleWidth; }

    // A player: one thread, its own paddle. Both players play the same way.
    class Player
    {
    public:
        Player(Court& court, int side, double speed) : m_court(court), m_side(side), m_speed(speed)
        {
            m_tick = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            m_moved = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        }

        void run()
        {
            SetThreadDescription(GetCurrentThread(), m_side == kLeft ? L"left player" : L"right player");
            m_threadId = GetCurrentThreadId();
            for (;;)
            {
                WaitForSingleObject(m_tick, INFINITE);
                if (m_stop)
                    break;
                think();
                SetEvent(m_moved);
            }
        }

        void stop()
        {
            m_stop = true;
            SetEvent(m_tick);
        }

        HANDLE tick() const { return m_tick; }
        HANDLE moved() const { return m_moved; }
        DWORD threadId() const { return m_threadId; } // 0 until its thread runs

    private:
        // The ball coming: meet it where it arrives, aimed; going away: back to the middle.
        void think()
        {
            State s = m_court.read();
            bool coming = m_side == kLeft ? s.velX < 0 : s.velX > 0;
            double target = coming ? aimShot(s, predictArrival(s)) : kHeight / 2.0;
            movePaddle(target);
        }

        // Where the ball will cross this paddle's line.
        double predictArrival(const State& s) { return flyTo(faceOf(m_side), s.ballX, s.ballY, s.velX, s.velY); }

        // Where a ball from (x, y) crosses the line at lineX: flown to each wall it bounces off on the way.
        static double flyTo(double lineX, double x, double y, double vx, double vy)
        {
            for (int bounces = 0; bounces < 8; ++bounces)
            {
                double toLine = (lineX - x) / vx;
                double toWall = vy > 0 ? (kHeight - kBallSize / 2 - y) / vy : vy < 0 ? (kBallSize / 2 - y) / vy : 1e9;
                if (toLine <= toWall)
                    return y + vy * toLine;
                bounceOffWall(x, y, vx, vy, toWall);
            }
            return y;
        }

        static void bounceOffWall(double& x, double& y, double vx, double& vy, double seconds)
        {
            x += vx * seconds;
            y += vy * seconds;
            vy = -vy;
        }

        // Where to put the paddle to win the point: of the spots on the paddle the ball can hit (each sends it back at
        // another angle, as Game::returnBall does), the one whose ball the other paddle is furthest from reaching: how
        // far it has to go, less how far it gets (as fast as this one) until the ball is there.
        double aimShot(const State& s, double arrival)
        {
            int other = m_side == kLeft ? kRight : kLeft;
            double speed = std::sqrt(s.velX * s.velX + s.velY * s.velY) * 1.06;
            if (speed > kMaxSpeed)
                speed = kMaxSpeed;
            double bestOff = 0, bestMiss = -1e9;
            for (int i = -4; i <= 4; ++i)
            {
                double off = i * 0.2; // -0.8 .. 0.8 of half the paddle
                double seconds = 0;
                double there = shotArrival(arrival, off, speed, seconds);
                double miss = std::abs(there - s.paddle[other]) - kPaddleHeight / 2 - m_speed * seconds;
                if (miss > bestMiss)
                {
                    bestMiss = miss;
                    bestOff = off;
                }
            }
            return arrival - bestOff * kPaddleHeight / 2;
        }

        // Where the ball arrives at the other paddle when it hits this one at off (-1 .. 1 of half the paddle), and after
        // how many seconds.
        double shotArrival(double arrival, double off, double speed, double& seconds)
        {
            double angle = off * 0.9;
            double vx = (m_side == kLeft ? 1 : -1) * speed * std::cos(angle), vy = speed * std::sin(angle);
            double from = faceOf(m_side), to = faceOf(m_side == kLeft ? kRight : kLeft);
            seconds = (to - from) / vx;
            return flyTo(to, from, arrival, vx, vy);
        }

        void movePaddle(double target)
        {
            m_court.lock();
            double& y = m_court.state().paddle[m_side];
            double most = m_speed * kStep;
            double move = target - y;
            y += move > most ? most : move < -most ? -most : move;
            y = clamp(y, kPaddleHeight / 2, kHeight - kPaddleHeight / 2);
            m_court.unlock();
        }

        static double clamp(double v, double lo, double hi) { return v < lo ? lo : v > hi ? hi : v; }

        Court& m_court;
        const int m_side;
        const double m_speed;
        HANDLE m_tick, m_moved;
        std::atomic<DWORD> m_threadId{ 0 };
        volatile bool m_stop = false;
    };

    // The game: moves the ball, scores, and gives each player its turn.
    class Game
    {
    public:
        Game(Court& court, Player& left, Player& right) : m_court(court), m_left(left), m_right(right)
        {
            m_court.lock();
            serve(m_court.state(), kLeft);
            m_court.unlock();
        }

        void run()
        {
            SetThreadDescription(GetCurrentThread(), L"game");
            HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (timer == nullptr)
                timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
            LARGE_INTEGER due;
            due.QuadPart = -static_cast<LONGLONG>(kStep * 1e7);
            SetWaitableTimer(timer, &due, static_cast<LONG>(kStep * 1000), nullptr, nullptr, FALSE);
            while (!m_stop)
            {
                WaitForSingleObject(timer, INFINITE);
                step();
                playersMove();
            }
            CloseHandle(timer);
        }

        void stop() { m_stop = true; }

    private:
        void step()
        {
            m_court.lock();
            State& s = m_court.state();
            moveBall(s);
            bounceOffWalls(s);
            if (s.velX < 0 && hitsPaddle(s, kLeft))
                returnBall(s, kLeft);
            else if (s.velX > 0 && hitsPaddle(s, kRight))
                returnBall(s, kRight);
            else if (s.ballX < -kBallSize)
                scorePoint(s, kRight);
            else if (s.ballX > kWidth + kBallSize)
                scorePoint(s, kLeft);
            m_court.unlock();
        }

        // Both players' turn: each is woken, the game goes on when both have moved.
        void playersMove()
        {
            SetEvent(m_left.tick());
            SetEvent(m_right.tick());
            HANDLE moved[2] = { m_left.moved(), m_right.moved() };
            WaitForMultipleObjects(2, moved, TRUE, 1000);
        }

        static void moveBall(State& s)
        {
            s.ballX += s.velX * kStep;
            s.ballY += s.velY * kStep;
        }

        static void bounceOffWalls(State& s)
        {
            if (s.ballY < kBallSize / 2 && s.velY < 0 || s.ballY > kHeight - kBallSize / 2 && s.velY > 0)
                s.velY = -s.velY;
        }

        static bool hitsPaddle(const State& s, int side)
        {
            double face = side == kLeft ? kPaddleInset + kPaddleWidth : kWidth - kPaddleInset - kPaddleWidth;
            bool atFace = side == kLeft ? s.ballX - kBallSize / 2 <= face && s.ballX >= kPaddleInset
                                        : s.ballX + kBallSize / 2 >= face && s.ballX <= kWidth - kPaddleInset;
            return atFace && std::abs(s.ballY - s.paddle[side]) <= (kPaddleHeight + kBallSize) / 2;
        }

        // Back the other way, faster each return, steeper the further from the paddle's centre it hit.
        static void returnBall(State& s, int side)
        {
            double off = (s.ballY - s.paddle[side]) / (kPaddleHeight / 2); // -1 .. 1
            double speed = std::sqrt(s.velX * s.velX + s.velY * s.velY) * 1.06;
            if (speed > kMaxSpeed)
                speed = kMaxSpeed;
            double angle = off * 0.9; // up to about 50 degrees
            s.velX = (side == kLeft ? 1 : -1) * speed * std::cos(angle);
            s.velY = speed * std::sin(angle);
            s.rally++;
        }

        void scorePoint(State& s, int side)
        {
            s.score[side]++;
            serve(s, side == kLeft ? kRight : kLeft);
        }

        // From the centre towards the side that lost the point, at a slant that changes from serve to serve.
        void serve(State& s, int towards)
        {
            m_serves++;
            double angle = ((m_serves * 37) % 60 - 30) * 3.14159265 / 180;
            s.ballX = kWidth / 2.0;
            s.ballY = kHeight / 2.0;
            s.velX = (towards == kLeft ? -1 : 1) * kStartSpeed * std::cos(angle);
            s.velY = kStartSpeed * std::sin(angle);
            s.rally = 0;
        }

        Court& m_court;
        Player& m_left;
        Player& m_right;
        int m_serves = 0;
        volatile bool m_stop = false;
    };

    // Draws the court into the window, through a bitmap (no flicker). GDI scales it: it draws in kUnit-ths of the court's
    // units (the ball moves smoothly also in a big window), on the part of the window the court takes. In a window
    // smaller than at the start the texts keep their size (shorter ones if need be), and score, ball and paddles shrink less
    // than the court.
    class Renderer
    {
    public:
        Renderer(Court& court, const Player& left, const Player& right) : m_court(court), m_players{ &left, &right }
        {
        }

        // dpi: the screen's scaling, 96 at 100 %.
        void draw(HDC target, int width, int height, int dpi)
        {
            State s = m_court.read();
            HDC dc = CreateCompatibleDC(target);
            HBITMAP bitmap = CreateCompatibleBitmap(target, width, height);
            HGDIOBJ old = SelectObject(dc, bitmap);
            // The court as big as fits, in the middle; white around it (a maximized window).
            RECT all = { 0, 0, width, height };
            FillRect(dc, &all, static_cast<HBRUSH>(GetStockObject(WHITE_BRUSH)));
            const bool wide = width * kHeight > height * kWidth;
            const int courtWidth = wide ? height * kWidth / kHeight : width, courtHeight = wide ? height : width * kHeight / kWidth;
            // How much smaller than at the start the court is: what the texts are drawn larger by, and at most 1.6 the others
            // (a ball much larger than the game's would run into the paddles).
            m_textGrow = std::fmax(1, kWidth * (dpi / 96.0) / std::fmax(1, courtWidth));
            m_grow = std::fmin(1.6, m_textGrow);
            SetMapMode(dc, MM_ANISOTROPIC);
            SetWindowExtEx(dc, kWidth * kUnit, kHeight * kUnit, nullptr);
            SetViewportExtEx(dc, courtWidth, courtHeight, nullptr);
            SetViewportOrgEx(dc, (width - courtWidth) / 2, (height - courtHeight) / 2, nullptr);
            drawCourt(dc);
            drawScore(dc, s);
            drawPaddle(dc, kLeft, s.paddle[kLeft]);
            drawPaddle(dc, kRight, s.paddle[kRight]);
            drawBall(dc, s);
            SetMapMode(dc, MM_TEXT);
            SetViewportOrgEx(dc, 0, 0, nullptr);
            BitBlt(target, 0, 0, width, height, dc, 0, 0, SRCCOPY);
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }

    private:
        static constexpr int kUnit = 16;

        static void fill(HDC dc, double left, double top, double right, double bottom, COLORREF color)
        {
            RECT r = { static_cast<int>(left * kUnit), static_cast<int>(top * kUnit), static_cast<int>(right * kUnit), static_cast<int>(bottom * kUnit) };
            HBRUSH brush = CreateSolidBrush(color);
            FillRect(dc, &r, brush);
            DeleteObject(brush);
        }

        // A font so many of the court's units high.
        static HFONT font(double height, int weight)
        {
            return CreateFontW(-static_cast<int>(height * kUnit), 0, 0, 0, weight, FALSE, FALSE, FALSE, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS,
                CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY, DEFAULT_PITCH, L"Segoe UI");
        }

        void drawCourt(HDC dc)
        {
            // ThreadInsight's light colours: white, its lines' grey.
            fill(dc, 0, 0, kWidth, kHeight, kLine);
            fill(dc, 1, 1, kWidth - 1, kHeight - 1, RGB(255, 255, 255));
            for (int y = 6; y < kHeight; y += 18) // the net
                fill(dc, kWidth / 2.0 - 1, y, kWidth / 2.0 + 1, y + 9, kLine);
        }

        void drawScore(HDC dc, const State& s)
        {
            SetBkMode(dc, TRANSPARENT);
            HFONT scoreFont = font(40 * m_grow, FW_SEMIBOLD);
            HGDIOBJ oldFont = SelectObject(dc, scoreFont);
            SetTextColor(dc, kLine);
            wchar_t text[16];
            RECT left = { 0, 10 * kUnit, (kWidth / 2 - 24) * kUnit, kHeight * kUnit };
            RECT right = { (kWidth / 2 + 24) * kUnit, 10 * kUnit, kWidth * kUnit, kHeight * kUnit };
            swprintf_s(text, L"%d", s.score[kLeft]);
            DrawTextW(dc, text, -1, &left, DT_RIGHT | DT_SINGLELINE);
            swprintf_s(text, L"%d", s.score[kRight]);
            DrawTextW(dc, text, -1, &right, DT_LEFT | DT_SINGLELINE);
            HFONT labelFont = font(12 * m_textGrow, FW_NORMAL);
            SelectObject(dc, labelFont);
            drawLabel(dc, kLeft);
            drawLabel(dc, kRight);
            SelectObject(dc, oldFont);
            DeleteObject(scoreFont);
            DeleteObject(labelFont);
        }

        // "left player . T 1234" in the player's corner; the longest form that leaves the other half to the other player.
        void drawLabel(HDC dc, int side)
        {
            const wchar_t* const names[2][3] = { { L"left player \u00B7 ", L"left \u00B7 ", L"" }, { L"right player \u00B7 ", L"right \u00B7 ", L"" } };
            wchar_t label[48];
            for (const wchar_t* name : names[side])
            {
                swprintf_s(label, L"%sT %lu", name, m_players[side]->threadId());
                RECT size = {};
                DrawTextW(dc, label, -1, &size, DT_CALCRECT | DT_SINGLELINE);
                if (size.right <= (kWidth / 2 - 16) * kUnit)
                    break;
            }
            RECT corner = { 10 * kUnit, 0, (kWidth - 10) * kUnit, (kHeight - 5) * kUnit };
            SetTextColor(dc, kColor[side]);
            DrawTextW(dc, label, -1, &corner, (side == kLeft ? DT_LEFT : DT_RIGHT) | DT_BOTTOM | DT_SINGLELINE);
        }

        void drawPaddle(HDC dc, int side, double centre)
        {
            double width = kPaddleWidth * m_grow; // its face stays where the ball meets it
            double x = side == kLeft ? faceOf(side) - width : faceOf(side);
            double top = centre - kPaddleHeight / 2;
            fill(dc, x, top, x + width, top + kPaddleHeight, kColor[side]);
        }

        void drawBall(HDC dc, const State& s)
        {
            int half = static_cast<int>(kBallSize / 2 * kUnit * m_grow);
            int x = static_cast<int>(s.ballX * kUnit), y = static_cast<int>(s.ballY * kUnit);
            HBRUSH brush = CreateSolidBrush(RGB(0x20, 0x21, 0x24)); // ThreadInsight's text
            HGDIOBJ oldBrush = SelectObject(dc, brush);
            HGDIOBJ oldPen = SelectObject(dc, GetStockObject(NULL_PEN));
            Ellipse(dc, x - half, y - half, x + half + kUnit, y + half + kUnit);
            SelectObject(dc, oldPen);
            SelectObject(dc, oldBrush);
            DeleteObject(brush);
        }

        // ThreadInsight's light theme: its accent blue, its orange, its lines' grey.
        static constexpr COLORREF kColor[2] = { RGB(0x00, 0x78, 0xD4), RGB(0xA8, 0x54, 0x00) };
        static constexpr COLORREF kLine = RGB(0xC4, 0xC9, 0xD2);
        Court& m_court;
        const Player* m_players[2];
        double m_grow = 1, m_textGrow = 1;
    };

    Renderer* g_renderer;
    constexpr UINT_PTR kRedraw = 1, kEnd = 2;

    // The window's new frame while an edge or a corner is dragged: as high as the court is for its width; dragged at the top or
    // the bottom, as wide as it is for its height.
    void keepShape(HWND window, WPARAM edge, RECT& frame)
    {
        RECT outer, client;
        GetWindowRect(window, &outer);
        GetClientRect(window, &client);
        const int borderX = outer.right - outer.left - client.right, borderY = outer.bottom - outer.top - client.bottom;
        if (edge == WMSZ_TOP || edge == WMSZ_BOTTOM)
        {
            frame.right = frame.left + borderX + (frame.bottom - frame.top - borderY) * kWidth / kHeight;
            return;
        }
        const int height = borderY + (frame.right - frame.left - borderX) * kHeight / kWidth;
        if (edge == WMSZ_TOPLEFT || edge == WMSZ_TOPRIGHT)
            frame.top = frame.bottom - height;
        else
            frame.bottom = frame.top + height;
    }

    LRESULT CALLBACK windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
        case WM_TIMER:
            if (wParam == kEnd)
                DestroyWindow(window);
            else
                InvalidateRect(window, nullptr, FALSE);
            return 0;
        case WM_ERASEBKGND:
            return 1; // all of it is drawn
        case WM_PAINT:
        {
            PAINTSTRUCT paint;
            HDC dc = BeginPaint(window, &paint);
            RECT client;
            GetClientRect(window, &client);
            if (client.right > 0 && client.bottom > 0)
                g_renderer->draw(dc, client.right, client.bottom, static_cast<int>(GetDpiForWindow(window)));
            EndPaint(window, &paint);
            return 0;
        }
        case WM_SIZING: // dragged: the window keeps the court's shape
            keepShape(window, wParam, *reinterpret_cast<RECT*>(lParam));
            return TRUE;
        case WM_GETMINMAXINFO:
        {
            const int dpi = static_cast<int>(GetDpiForWindow(window));
            reinterpret_cast<MINMAXINFO*>(lParam)->ptMinTrackSize = { 180 * dpi / 96, 140 * dpi / 96 };
            return 0;
        }
        case WM_DPICHANGED: // moved to a screen with another scaling: the size Windows suggests
        {
            const RECT& to = *reinterpret_cast<RECT*>(lParam);
            SetWindowPos(window, nullptr, to.left, to.top, to.right - to.left, to.bottom - to.top, SWP_NOZORDER | SWP_NOACTIVATE);
            return 0;
        }
        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    double runtimeSeconds()
    {
        // A Unicode program (wWinMain): only the wide arguments are there (__argv is null).
        for (int i = 1; i + 1 < __argc; ++i)
            if (std::wstring_view(__wargv[i]) == L"--runtime")
                return _wtof(__wargv[i + 1]);
        return 0;
    }
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR, int show)
{
    using namespace pong;
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); // sharp on a scaled screen
    Court court;
    Player left(court, kLeft, 90);
    Player right(court, kRight, 90);
    Game game(court, left, right);
    Renderer renderer(court, left, right);
    g_renderer = &renderer;

    WNDCLASSW cls = {};
    cls.lpfnWndProc = windowProc;
    cls.hInstance = instance;
    cls.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    cls.lpszClassName = L"ThreadInsightPong";
    RegisterClassW(&cls);
    DWORD style = WS_OVERLAPPEDWINDOW;
    const int dpi = static_cast<int>(GetDpiForSystem());
    RECT frame = { 0, 0, kWidth * dpi / 96, kHeight * dpi / 96 };
    AdjustWindowRectExForDpi(&frame, style, FALSE, 0, dpi);
    // Always on top: the game stays in view beside its threads (a click in the viewer does not cover it).
    HWND window = CreateWindowExW(WS_EX_TOPMOST, cls.lpszClassName, L"Pong - a Thread::Insight example", style, CW_USEDEFAULT, CW_USEDEFAULT,
        frame.right - frame.left, frame.bottom - frame.top, nullptr, nullptr, instance, nullptr);
    ShowWindow(window, show);
    SetTimer(window, kRedraw, 15, nullptr);
    if (double runtime = runtimeSeconds(); runtime > 0)
        SetTimer(window, kEnd, static_cast<UINT>(runtime * 1000), nullptr);

    std::thread leftThread(&Player::run, &left);
    std::thread rightThread(&Player::run, &right);
    std::thread gameThread(&Game::run, &game);

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0)
    {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    game.stop();
    gameThread.join();
    left.stop();
    right.stop();
    leftThread.join();
    rightThread.join();
    return 0;
}
