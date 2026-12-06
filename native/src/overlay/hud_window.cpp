#include "overlay/hud_window.hpp"

#include <chrono>

#ifdef _WIN32
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <Windows.h>
#  ifndef WDA_EXCLUDEFROMCAPTURE
#    define WDA_EXCLUDEFROMCAPTURE 0x00000011
#  endif
#endif

namespace gamerx::overlay {

#ifdef _WIN32
namespace {

constexpr UINT kMsgUpdate = WM_APP + 1;
constexpr UINT kMsgVisibility = WM_APP + 2;

std::wstring utf8_to_wide(const std::string& s) {
    if (s.empty()) {
        return {};
    }
    int len = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    if (len <= 0) {
        return {};
    }
    std::wstring out(static_cast<size_t>(len), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), len);
    return out;
}

struct HudPaintState {
    std::mutex* mu = nullptr;
    std::string* headline = nullptr;
    std::string* detail = nullptr;
};

LRESULT CALLBACK hud_wnd_proc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    auto* state = reinterpret_cast<HudPaintState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    switch (msg) {
        case WM_NCCREATE: {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
            return TRUE;
        }
        case WM_MOUSEACTIVATE:
            return MA_NOACTIVATE;
        case kMsgUpdate:
            InvalidateRect(hwnd, nullptr, TRUE);
            return 0;
        case kMsgVisibility:
            ShowWindow(hwnd, wParam ? SW_SHOWNOACTIVATE : SW_HIDE);
            if (wParam) {
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                             SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                InvalidateRect(hwnd, nullptr, TRUE);
            }
            return 0;
        case WM_PAINT: {
            PAINTSTRUCT ps{};
            HDC hdc = BeginPaint(hwnd, &ps);
            RECT rc{};
            GetClientRect(hwnd, &rc);

            HBRUSH bg = CreateSolidBrush(RGB(17, 20, 28));
            FillRect(hdc, &rc, bg);
            DeleteObject(bg);

            HPEN border = CreatePen(PS_SOLID, 1, RGB(79, 140, 255));
            HGDIOBJ old_pen = SelectObject(hdc, border);
            HGDIOBJ old_brush = SelectObject(hdc, GetStockObject(NULL_BRUSH));
            Rectangle(hdc, rc.left, rc.top, rc.right, rc.bottom);
            SelectObject(hdc, old_brush);
            SelectObject(hdc, old_pen);
            DeleteObject(border);

            SetBkMode(hdc, TRANSPARENT);
            HFONT font = CreateFontW(
                -15, 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE,
                DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                CLEARTYPE_QUALITY, DEFAULT_PITCH | FF_SWISS, L"Segoe UI");
            HGDIOBJ old_font = SelectObject(hdc, font);

            std::string h_copy, d_copy;
            if (state && state->mu) {
                std::lock_guard<std::mutex> lock(*state->mu);
                h_copy = *state->headline;
                d_copy = *state->detail;
            }

            std::wstring wh = utf8_to_wide(h_copy);
            std::wstring wd = utf8_to_wide(d_copy);

            RECT r1 = {12, 10, rc.right - 12, 34};
            SetTextColor(hdc, RGB(120, 185, 255));
            DrawTextW(hdc, wh.c_str(), -1, &r1, DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);

            RECT r2 = {12, 38, rc.right - 12, rc.bottom - 10};
            SetTextColor(hdc, RGB(230, 236, 244));
            DrawTextW(hdc, wd.c_str(), -1, &r2, DT_LEFT | DT_WORDBREAK | DT_END_ELLIPSIS);

            SelectObject(hdc, old_font);
            DeleteObject(font);
            EndPaint(hwnd, &ps);
            return 0;
        }
        default:
            return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}

}  // namespace

HudWindow::~HudWindow() {
    shutdown();
}

void HudWindow::ensure_started() {
    if (started_.exchange(true, std::memory_order_acq_rel)) {
        return;
    }
    std::atomic<bool> ready{false};
    thread_ = std::thread([this, &ready] {
        thread_id_ = GetCurrentThreadId();
        HINSTANCE hinst = GetModuleHandleW(nullptr);
        const wchar_t* cls_name = L"GamerXNativeHudClass";
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.lpfnWndProc = hud_wnd_proc;
        wc.hInstance = hinst;
        wc.lpszClassName = cls_name;
        RegisterClassExW(&wc);

        HudPaintState paint_state{&text_mu_, &headline_, &detail_};
        DWORD ex_style = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE |
                         WS_EX_TRANSPARENT | WS_EX_TOPMOST;
        HWND hwnd = CreateWindowExW(
            ex_style, cls_name, L"gamerX HUD", WS_POPUP,
            24, 24, 420, 110, nullptr, nullptr, hinst, &paint_state);
        if (hwnd) {
            SetLayeredWindowAttributes(hwnd, 0, 220, LWA_ALPHA);
            // Exclude HUD from DXGI capture so the model never sees overlay text.
            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            hwnd_ = hwnd;
        }
        ready.store(true, std::memory_order_release);

        MSG msg{};
        while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if (hwnd) {
            DestroyWindow(hwnd);
        }
        hwnd_ = nullptr;
    });

    while (!ready.load(std::memory_order_acquire)) {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
}

void HudWindow::set_visible(bool visible) {
    ensure_started();
    visible_.store(visible, std::memory_order_release);
    if (hwnd_) {
        PostMessageW(static_cast<HWND>(hwnd_), kMsgVisibility, visible ? 1 : 0, 0);
    }
}

void HudWindow::update_text(const std::string& headline, const std::string& detail) {
    {
        std::lock_guard<std::mutex> lock(text_mu_);
        headline_ = headline;
        detail_ = detail;
    }
    if (hwnd_ && visible_.load(std::memory_order_acquire)) {
        PostMessageW(static_cast<HWND>(hwnd_), kMsgUpdate, 0, 0);
    }
}

void HudWindow::shutdown() {
    if (!started_.exchange(false, std::memory_order_acq_rel)) {
        return;
    }
    visible_.store(false, std::memory_order_release);
    if (thread_id_ != 0) {
        PostThreadMessageW(thread_id_, WM_QUIT, 0, 0);
    }
    if (thread_.joinable()) {
        thread_.join();
    }
    thread_id_ = 0;
}
#else
HudWindow::~HudWindow() {}
void HudWindow::set_visible(bool) {}
void HudWindow::update_text(const std::string&, const std::string&) {}
void HudWindow::shutdown() {}
#endif

}  // namespace gamerx::overlay
