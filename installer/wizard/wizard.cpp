// Setplecs setup wizard: user interface embedded in the MSI (MsiEmbeddedUI table).
//
// Windows Installer extracts this DLL and calls it like this, in its own process and as the user who installs:
//   InitializeEmbeddedUI  → before starting. The window is shown and waits for the user to decide; the choice is
//                           passed to the engine as properties (INSTALLFOLDER, DESKTOPSHORTCUT, REMOVE, REINSTALL).
//   EmbeddedUIHandler     → progress, errors and questions during the installation.
//   ShutdownEmbeddedUI    → at the end. The result is shown and it waits for the window to be closed.
//
// It installs nothing by itself: Windows Installer does everything. With /qn or /qb it is not loaded, and if it cannot
// open its window it returns the UI level it received and the MSI uses the classic dialogs (msi/wix5/SetplecsUI.wxs).
//
// The whole window is drawn with GDI+ on a bitmap. Buttons and texts are real Windows controls
// (keyboard, focus, screen reader) that copy their piece of that bitmap.

#ifndef UNICODE
#define UNICODE
#define _UNICODE
#endif
#define NOMINMAX
#include <windows.h>
#include <windowsx.h>
#include <dwmapi.h>
#include <msi.h>
#include <msiquery.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <tlhelp32.h>

#include <algorithm>
using std::max;
using std::min;
#include <gdiplus.h>

#include <atomic>
#include <functional>
#include <memory>
#include <string>
#include <vector>

#include "resources.h"

using namespace Gdiplus;
using std::wstring;

namespace
{
constexpr int WIDTH = 680, HEIGHT = 480, BAR = 44, FOOTER = 330;
constexpr UINT WM_PAGE = WM_APP + 1, WM_FINISH = WM_APP + 2;
constexpr UINT_PTR TIMER = 1;

enum class Page { Welcome, Options, Update, Maintenance, ConfirmRemove, Newer, AppOpen, Progress, Question, Final };
enum class Mode { Install, Update, Repair, Remove };
enum class Icon { None, Folder, Screen, Repair, Trash };
enum class Style { Text, Headline, Title, Pill, Round, Bar, Check };

struct Control
{
    Style style;
    RectF area;
    wstring text;
    std::function<void()> action;
    HWND window = nullptr;
    WNDPROC original = nullptr;
    bool hover = false, pressed = false, focus = false;
    float size = 15;
    Color color = Color(255, 255, 255, 255);
    StringAlignment alignment = StringAlignmentNear;
};

HINSTANCE g_module;
HANDLE g_thread, g_decided, g_answered;
HWND g_window;
std::atomic<bool> g_ready{false}, g_quit{false}, g_canceled{false}, g_installing{false};

// Package data and user choice. Written by the window thread before signaling the engine thread.
Mode g_mode = Mode::Install;
Page g_page = Page::Welcome, g_return = Page::Welcome;
wstring g_product, g_version, g_previous, g_folder, g_folderNotice;
bool g_desktop = true, g_stillOpen = false;

// Progress (written by the engine thread).
std::atomic<int> g_goal{0};
float g_shown = 0;
int g_stage = 0, g_from = 0, g_to = 0;
long long g_total = 0, g_done = 0;
bool g_backwards = false;
CRITICAL_SECTION g_lock;
wstring g_detail, g_error;

// Current question from the engine.
struct Choice { wstring text; int value; };
struct { wstring title, text; Choice primary, second, third; } g_question;
int g_answer = 0;

// Result.
bool g_success = false;

std::vector<std::unique_ptr<Control>> g_controls;
std::unique_ptr<PrivateFontCollection> g_fonts[3]; // Onest regular, semibold and bold
std::unique_ptr<Bitmap> g_backdrop, g_scene;
UINT g_dpi = 96;
bool g_keyboard = false;

float Scale() { return g_dpi / 96.0f; }
Color Argb(BYTE a, DWORD rgb) { return Color(a, BYTE(rgb >> 16), BYTE(rgb >> 8), BYTE(rgb)); }

// Language: Spanish if the user's Windows is in Spanish, English otherwise.
const wchar_t* Tr(const wchar_t* english, const wchar_t* spanish)
{
    static const bool isSpanish = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_SPANISH;
    return isSpanish ? spanish : english;
}

// ───────────────────────────── Drawing ─────────────────────────────

void RoundedRectangle(GraphicsPath& p, const RectF& r, float radius)
{
    const float d = std::min(radius * 2, std::min(r.Width, r.Height));
    p.AddArc(r.X, r.Y, d, d, 180, 90);
    p.AddArc(r.GetRight() - d, r.Y, d, d, 270, 90);
    p.AddArc(r.GetRight() - d, r.GetBottom() - d, d, d, 0, 90);
    p.AddArc(r.X, r.GetBottom() - d, d, d, 90, 90);
    p.CloseFigure();
}

void Glow(Graphics& g, float cx, float cy, float rx, float ry, Color center)
{
    GraphicsPath p;
    p.AddEllipse(cx - rx, cy - ry, rx * 2, ry * 2);
    PathGradientBrush b(&p);
    b.SetCenterPoint(PointF(cx, cy));
    b.SetCenterColor(center);
    Color edge(0, center.GetR(), center.GetG(), center.GetB());
    INT n = 1;
    b.SetSurroundColors(&edge, &n);
    g.FillPath(&b, &p);
}

// Soft shadow: concentric, almost transparent layers.
void Shadow(Graphics& g, const RectF& r, float radius, float spread, float drop, BYTE strength)
{
    const int layers = 16;
    for (int i = layers; i >= 1; --i)
    {
        const float e = spread * i / layers;
        GraphicsPath p;
        RoundedRectangle(p, RectF(r.X - e, r.Y - e + drop, r.Width + e * 2, r.Height + e * 2), radius + e);
        SolidBrush b(Argb(BYTE(std::max(1, strength / layers)), 0));
        g.FillPath(&b, &p);
    }
}

void Strokes(Graphics& g, Icon icon, const RectF& r)
{
    const auto state = g.Save();
    g.TranslateTransform(r.X, r.Y);
    g.ScaleTransform(r.Width / 24, r.Height / 24);
    Pen pen(Color(255, 255, 255, 255), 2);
    pen.SetLineCap(LineCapRound, LineCapRound, DashCapRound);
    pen.SetLineJoin(LineJoinRound);
    GraphicsPath p;
    switch (icon)
    {
    case Icon::Folder:
    {
        const PointF c[] = {{2, 19}, {2, 4}, {9, 4}, {11.5f, 7}, {22, 7}, {22, 19}};
        p.AddPolygon(c, 6);
        break;
    }
    case Icon::Screen:
        RoundedRectangle(p, RectF(3, 4, 18, 12), 2);
        p.StartFigure(); p.AddLine(8.f, 20.f, 16.f, 20.f);
        p.StartFigure(); p.AddLine(12.f, 16.f, 12.f, 20.f);
        break;
    case Icon::Repair: // copy again: circular arrow
        p.AddArc(4.f, 4.f, 16.f, 16.f, -20, 290);
        p.StartFigure(); p.AddLine(20.f, 4.f, 19.6f, 9.2f); p.AddLine(19.6f, 9.2f, 14.4f, 8.8f);
        break;
    case Icon::Trash:
        p.AddLine(4.f, 7.f, 20.f, 7.f);
        p.StartFigure(); p.AddLine(9.f, 7.f, 9.f, 4.f); p.AddLine(9.f, 4.f, 15.f, 4.f); p.AddLine(15.f, 4.f, 15.f, 7.f);
        p.StartFigure(); p.AddLine(6.f, 7.f, 7.f, 20.f); p.AddLine(7.f, 20.f, 17.f, 20.f); p.AddLine(17.f, 20.f, 18.f, 7.f);
        p.StartFigure(); p.AddLine(10.f, 11.f, 10.f, 16.f);
        p.StartFigure(); p.AddLine(14.f, 11.f, 14.f, 16.f);
        break;
    default: break;
    }
    g.DrawPath(&pen, &p);
    g.Restore(state);
}

void Tile(Graphics& g, const RectF& r, float radius, DWORD top, DWORD bottom)
{
    GraphicsPath p;
    RoundedRectangle(p, r, radius);
    LinearGradientBrush b(PointF(r.X + r.Width * 0.3f, r.Y - 1), PointF(r.X + r.Width * 0.7f, r.GetBottom() + 1), Argb(255, top), Argb(255, bottom));
    b.SetWrapMode(WrapModeTileFlipXY);
    g.FillPath(&b, &p);
    const auto state = g.Save();
    g.SetClip(&p, CombineModeIntersect);
    LinearGradientBrush gloss(RectF(r.X, r.Y - 1, r.Width, r.Height * 0.5f + 2), Color(84, 255, 255, 255), Color(0, 255, 255, 255), LinearGradientModeVertical);
    g.FillRectangle(&gloss, RectF(r.X, r.Y, r.Width, r.Height * 0.5f));
    g.Restore(state);
    RectF inner = r;
    inner.Inflate(-0.5f, -0.5f);
    GraphicsPath q;
    RoundedRectangle(q, inner, radius);
    LinearGradientBrush rim(RectF(r.X, r.Y - 1, r.Width, r.Height + 2), Color(150, 255, 255, 255), Color(30, 0, 0, 0), LinearGradientModeVertical);
    Pen pen(&rim, 1);
    g.DrawPath(&pen, &q);
}

// The S of the brand: same shape as I.Brand in Themes/Theme.xaml.
void Logo(Graphics& g, const RectF& r, float radius)
{
    Tile(g, r, radius, 0xFF9D84, 0xD8362F);
    static const PointF s[] = {{84, 50}, {209, 50}, {209, 88}, {97, 90}, {74, 109}, {180, 107}, {209, 136}, {209, 170}, {172, 207},
                               {48, 207}, {48, 169}, {160, 167}, {181, 146}, {76, 147}, {48, 120}, {48, 84}};
    const float k = r.Width * 0.60f / 161, x = r.X + (r.Width - 161 * k) / 2, y = r.Y + (r.Height - 157 * k) / 2;
    PointF t[16];
    for (int i = 0; i < 16; ++i) t[i] = PointF(x + (s[i].X - 48) * k, y + (s[i].Y - 50) * k);
    SolidBrush white(Color(255, 255, 255, 255));
    g.FillPolygon(&white, t, 16);
}

std::unique_ptr<Font> MakeFont(float size, int weight)
{
    // Onest is inside the DLL, one collection per weight; if it could not be loaded, Segoe UI.
    const auto& fonts = g_fonts[weight == 700 ? 2 : weight == 600 ? 1 : 0];
    FontFamily family;
    INT n = 0;
    if (fonts && fonts->GetFamilies(1, &family, &n) == Ok && n == 1)
        for (const int style : {weight == 700 ? FontStyleBold : FontStyleRegular, weight == 700 ? FontStyleRegular : FontStyleBold})
            if (family.IsStyleAvailable(style))
            {
                auto f = std::make_unique<Font>(&family, size, style, UnitPixel);
                if (f->GetLastStatus() == Ok) return f;
            }
    return std::make_unique<Font>(L"Segoe UI", size, weight >= 600 ? FontStyleBold : FontStyleRegular, UnitPixel);
}

RectF Write(Graphics& g, const wstring& text, RectF area, float size, int weight, Color color, StringAlignment h, StringAlignment v, bool path = false)
{
    const auto font = MakeFont(size, weight);
    StringFormat f(StringFormat::GenericTypographic());
    f.SetAlignment(h);
    f.SetLineAlignment(v);
    f.SetFormatFlags(path ? StringFormatFlagsNoWrap : 0);
    f.SetTrimming(path ? StringTrimmingEllipsisPath : StringTrimmingWord);
    SolidBrush b(color);
    if (color.GetA()) g.DrawString(text.c_str(), -1, font.get(), area, &f, &b);
    RectF measured;
    g.MeasureString(text.c_str(), -1, font.get(), RectF(area.X, area.Y, area.Width, 1000), &f, &measured);
    return measured;
}

float TextHeight(const wstring& text, float width, float size, int weight)
{
    Bitmap b(1, 1, PixelFormat32bppPARGB);
    Graphics g(&b);
    return Write(g, text, RectF(0, 0, width, 1000), size, weight, Color(0, 0, 0, 0), StringAlignmentNear, StringAlignmentNear).Height;
}

void Prepare(Graphics& g)
{
    g.SetSmoothingMode(SmoothingModeAntiAlias);
    g.SetPixelOffsetMode(PixelOffsetModeHalf);
    g.SetTextRenderingHint(TextRenderingHintAntiAlias);
    g.ScaleTransform(Scale(), Scale());
}

void CreateBackdrop()
{
    const int w = MulDiv(WIDTH, g_dpi, 96), h = MulDiv(HEIGHT, g_dpi, 96);
    g_backdrop = std::make_unique<Bitmap>(w, h, PixelFormat32bppPARGB);
    g_scene = std::make_unique<Bitmap>(w, h, PixelFormat32bppPARGB);
    Graphics g(g_backdrop.get());
    Prepare(g);
    LinearGradientBrush base(PointF(130, 0), PointF(550, 480), Argb(255, 0x6E1530), Argb(255, 0x3A0B1C));
    const Color colors[] = {Argb(255, 0x6E1530), Argb(255, 0x84203A), Argb(255, 0x3A0B1C)};
    const REAL stops[] = {0, 0.45f, 1};
    base.SetInterpolationColors(colors, stops, 3);
    base.SetWrapMode(WrapModeTileFlipXY);
    g.FillRectangle(&base, -1, -1, WIDTH + 2, HEIGHT + 2);
    Glow(g, 40, 480, 330, 290, Argb(140, 0x961A60));
    Glow(g, 558, 28, 370, 290, Argb(153, 0xF0583F));
    Logo(g, RectF(16, 12, 20, 20), 6);
}

bool WithLogo()
{
    return g_page != Page::Options && g_page != Page::Maintenance;
}

void Row(Graphics& g, float y, Icon icon, DWORD c1, DWORD c2, const wchar_t* title, const wstring& detail, bool path)
{
    const RectF r(48, y, WIDTH - 96, 76);
    GraphicsPath p;
    RoundedRectangle(p, RectF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), 18);
    SolidBrush b(Color(61, 0, 0, 0));
    g.FillPath(&b, &p);
    Pen pen(Color(36, 255, 255, 255), 1);
    g.DrawPath(&pen, &p);
    Tile(g, RectF(r.X + 16, r.Y + 16, 44, 44), 14, c1, c2);
    Strokes(g, icon, RectF(r.X + 27, r.Y + 27, 22, 22));
    const float width = r.Width - 74 - 146;
    if (detail.empty())
        Write(g, title, RectF(r.X + 74, r.Y, width, r.Height), 15, 600, Color(255, 255, 255, 255), StringAlignmentNear, StringAlignmentCenter);
    else
    {
        Write(g, title, RectF(r.X + 74, r.Y + 17, width, 22), 15, 600, Color(255, 255, 255, 255), StringAlignmentNear, StringAlignmentNear);
        Write(g, detail, RectF(r.X + 74, r.Y + 39, width, 20), 13, 400, Argb(255, 0xFFE4DF), StringAlignmentNear, StringAlignmentNear, path);
    }
}

void DrawControl(Graphics& g, Control& c)
{
    const bool enabled = IsWindowEnabled(c.window);
    switch (c.style)
    {
    case Style::Headline: Write(g, c.text, c.area, c.size, 700, c.color, c.alignment, StringAlignmentNear); return;
    case Style::Title: Write(g, c.text, c.area, c.size, 600, c.color, c.alignment, StringAlignmentCenter); return;
    case Style::Text: Write(g, c.text, c.area, c.size, 400, c.color, c.alignment, c.alignment == StringAlignmentFar ? StringAlignmentCenter : StringAlignmentNear); return;
    case Style::Bar:
    {
        if (c.hover || c.pressed)
        {
            SolidBrush b(Color(c.pressed ? 60 : 36, 255, 255, 255));
            g.FillRectangle(&b, c.area);
        }
        Pen pen(Color(255, 255, 255, 255), 1.4f);
        pen.SetLineCap(LineCapRound, LineCapRound, DashCapRound);
        const float x = c.area.X + c.area.Width / 2, y = c.area.Y + c.area.Height / 2;
        if (c.text == Tr(L"Minimize", L"Minimizar")) g.DrawLine(&pen, x - 5, y, x + 5, y);
        else { g.DrawLine(&pen, x - 5, y - 5, x + 5, y + 5); g.DrawLine(&pen, x + 5, y - 5, x - 5, y + 5); }
        break;
    }
    case Style::Pill:
    {
        GraphicsPath p;
        RoundedRectangle(p, RectF(c.area.X + 0.5f, c.area.Y + 0.5f, c.area.Width - 1, c.area.Height - 1), 99);
        SolidBrush b(c.pressed ? Color(110, 0, 0, 0) : c.hover ? Color(46, 255, 255, 255) : Color(69, 0, 0, 0));
        g.FillPath(&b, &p);
        Pen pen(Color(64, 255, 255, 255), 1);
        g.DrawPath(&pen, &p);
        Write(g, c.text, c.area, 14, 600, Color(enabled ? 255 : 130, 255, 255, 255), StringAlignmentCenter, StringAlignmentCenter);
        break;
    }
    case Style::Round:
    {
        SolidBrush halo(Color(c.hover ? 40 : 26, 255, 255, 255));
        RectF h = c.area;
        h.Inflate(9, 9);
        g.FillEllipse(&halo, h);
        LinearGradientBrush b(PointF(c.area.X + 40, c.area.Y - 1), PointF(c.area.X + 66, c.area.GetBottom() + 1), Argb(255, c.hover ? 0xE65440 : 0xD8432F), Argb(255, c.hover ? 0xAE2850 : 0x9C1C40));
        g.FillEllipse(&b, c.area);
        GraphicsPath p;
        p.AddEllipse(c.area);
        const auto state = g.Save();
        g.SetClip(&p, CombineModeIntersect);
        Glow(g, c.area.X + c.area.Width / 2, c.area.Y, 78, 52, Color(c.pressed ? 20 : 80, 255, 255, 255));
        g.Restore(state);
        RectF d = c.area;
        d.Inflate(-1, -1);
        Pen pen(Color(191, 255, 255, 255), 2);
        g.DrawEllipse(&pen, d);
        Write(g, c.text, c.area, 17, 700, Color(255, 255, 255, 255), StringAlignmentCenter, StringAlignmentCenter);
        break;
    }
    case Style::Check:
    {
        const RectF q(c.area.GetRight() - 41, c.area.Y + 25, 26, 26);
        GraphicsPath p;
        RoundedRectangle(p, q, 8);
        SolidBrush b(g_desktop ? Color(255, 255, 255, 255) : Color(69, 0, 0, 0));
        g.FillPath(&b, &p);
        Pen edge(Color(c.hover ? 255 : 160, 255, 255, 255), 1.5f);
        g.DrawPath(&edge, &p);
        if (g_desktop)
        {
            Pen pen(Argb(255, 0x9C1C40), 3);
            pen.SetLineCap(LineCapRound, LineCapRound, DashCapRound);
            pen.SetLineJoin(LineJoinRound);
            const PointF t[] = {{q.X + 7, q.Y + 13.5f}, {q.X + 11.5f, q.Y + 18}, {q.X + 19.5f, q.Y + 8.5f}};
            g.DrawLines(&pen, t, 3);
        }
        break;
    }
    }
    if (c.focus && g_keyboard)
    {
        Pen pen(Color(255, 255, 255, 255), 2.5f);
        RectF r = c.area;
        if (c.style == Style::Round) { r.Inflate(6, 6); g.DrawEllipse(&pen, r); }
        else
        {
            const bool bar = c.style == Style::Bar;
            r.Inflate(bar ? -5.f : 4.f, bar ? -5.f : 4.f);
            GraphicsPath p;
            RoundedRectangle(p, r, bar ? 6.f : c.style == Style::Check ? 21.f : 99.f);
            g.DrawPath(&pen, &p);
        }
    }
}

void DrawProgress(Graphics& g)
{
    const RectF r(WIDTH / 2.f - 52, 335 + 4, 104, 104);
    SolidBrush b(Color(64, 0, 0, 0));
    g.FillEllipse(&b, r);
    Pen track(Color(51, 255, 255, 255), 7), arc(Color(255, 255, 255, 255), 7);
    arc.SetLineCap(LineCapRound, LineCapRound, DashCapRound);
    g.DrawEllipse(&track, r);
    if (g_shown > 0.5f) g.DrawArc(&arc, r, -90, 3.6f * g_shown);
    Write(g, std::to_wstring(int(g_shown)) + L" %", r, 24, 700, Color(255, 255, 255, 255), StringAlignmentCenter, StringAlignmentCenter);
}

void Draw()
{
    if (!g_scene) return;
    {
        Graphics g(g_scene.get());
        g.SetCompositingMode(CompositingModeSourceCopy);
        g.DrawImage(g_backdrop.get(), RectF(0, 0, REAL(g_scene->GetWidth()), REAL(g_scene->GetHeight())), 0, 0, REAL(g_scene->GetWidth()), REAL(g_scene->GetHeight()), UnitPixel);
        g.SetCompositingMode(CompositingModeSourceOver);
        Prepare(g);
        if (WithLogo())
        {
            const RectF r(455, 105, 164, 164);
            Glow(g, r.X + 82, r.Y + 82, 125, 125, Argb(120, 0xFFAA82));
            Shadow(g, r, 44, 24, 20, 110);
            Logo(g, r, 44);
            if (g_page == Page::Final && g_success && g_mode != Mode::Remove)
            {
                const RectF v(577, 227, 60, 60);
                Shadow(g, v, 30, 12, 6, 100);
                Tile(g, v, 30, 0x6FF0CF, 0x118A80);
                Pen pen(Color(255, 255, 255, 255), 4.5f);
                pen.SetLineCap(LineCapRound, LineCapRound, DashCapRound);
                pen.SetLineJoin(LineJoinRound);
                const PointF t[] = {{595, 258}, {604, 267}, {620, 248}};
                g.DrawLines(&pen, t, 3);
            }
        }
        if (g_page == Page::Options)
        {
            Row(g, 132, Icon::Folder, 0xFFCB70, 0xD0661C, Tr(L"Folder", L"Carpeta"), g_folder, true);
            Row(g, 220, Icon::Screen, 0x8ACCFF, 0x2F5FE6, Tr(L"Desktop shortcut", L"Acceso directo en el escritorio"), L"", false);
        }
        if (g_page == Page::Maintenance)
        {
            Row(g, 170, Icon::Repair, 0x8ACCFF, 0x2F5FE6, Tr(L"Repair", L"Reparar"), Tr(L"Copies the application files again.", L"Vuelve a copiar los archivos de la aplicación."), false);
            Row(g, 258, Icon::Trash, 0xFF9CCB, 0xC23A8A, Tr(L"Uninstall", L"Desinstalar"), Tr(L"Your connections and passwords are kept.", L"Tus conexiones y contraseñas se conservan."), false);
        }
        if (g_page == Page::Progress) DrawProgress(g);
        for (auto& c : g_controls) DrawControl(g, *c);
    }
    RedrawWindow(g_window, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_NOERASE);
}

void Blit(HDC target, const RECT& r, int x, int y)
{
    if (!g_scene) return;
    Graphics g(target);
    g.SetCompositingMode(CompositingModeSourceCopy);
    g.DrawImage(g_scene.get(), r.left, r.top, x, y, r.right - r.left, r.bottom - r.top, UnitPixel);
}

// ───────────────────────────── Controls ─────────────────────────────

RECT Pixels(const RectF& r)
{
    const float e = Scale();
    return {LONG(r.X * e), LONG(r.Y * e), LONG(r.GetRight() * e + 0.5f), LONG(r.GetBottom() * e + 0.5f)};
}

LRESULT CALLBACK ControlProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    auto* c = reinterpret_cast<Control*>(GetWindowLongPtrW(h, GWLP_USERDATA));
    switch (m)
    {
    case WM_ERASEBKGND: return 1;
    case WM_MOUSEMOVE:
        if (!c->hover)
        {
            c->hover = true;
            TRACKMOUSEEVENT t{sizeof t, TME_LEAVE, h, 0};
            TrackMouseEvent(&t);
            Draw();
        }
        break;
    case WM_MOUSELEAVE: c->hover = false; Draw(); break;
    case WM_SETCURSOR: SetCursor(LoadCursor(nullptr, IDC_HAND)); return TRUE;
    }
    return CallWindowProcW(c->original, h, m, w, l);
}

Control& Add(Style style, RectF area, const wstring& text, std::function<void()> action = {}, const wchar_t* name = nullptr)
{
    auto c = std::make_unique<Control>();
    c->style = style;
    c->area = area;
    c->text = text;
    c->action = std::move(action);
    const bool button = style >= Style::Pill;
    const RECT r = Pixels(area);
    // Those in the title bar are left out of the tab order, as in any window; Esc closes.
    const DWORD tab = button && style != Style::Bar ? WS_TABSTOP : 0;
    c->window = CreateWindowExW(0, button ? L"BUTTON" : L"STATIC", name ? name : text.c_str(),
                                 WS_CHILD | WS_VISIBLE | (button ? BS_OWNERDRAW : SS_OWNERDRAW) | tab, r.left, r.top, r.right - r.left, r.bottom - r.top, g_window,
                                 reinterpret_cast<HMENU>(INT_PTR(100 + g_controls.size())), g_module, nullptr);
    if (button)
    {
        SetWindowLongPtrW(c->window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(c.get()));
        c->original = reinterpret_cast<WNDPROC>(SetWindowLongPtrW(c->window, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(ControlProc)));
    }
    g_controls.push_back(std::move(c));
    return *g_controls.back();
}

void GoTo(Page p);

void Decide(Mode mode);

void Finish()
{
    g_quit = true;
    DestroyWindow(g_window);
}

// Close, Esc or “Cancel”: before starting, leave without touching anything; during, ask the engine to roll back.
void Cancel()
{
    if (g_page == Page::Final) { Finish(); return; }
    g_canceled = true;
    if (!g_installing) { SetEvent(g_decided); Finish(); return; }
    if (g_page == Page::Question)
    {
        g_answer = IDCANCEL;
        SetEvent(g_answered);
    }
    GoTo(Page::Progress);
}

void Answer(int value)
{
    g_answer = value;
    if (value == IDCANCEL || value == IDABORT) g_canceled = true;
    GoTo(Page::Progress);
    SetEvent(g_answered);
}

wstring ExePath()
{
    wstring r = g_folder;
    if (!r.empty() && r.back() != L'\\') r += L'\\';
    return r + L"Setplecs.exe";
}

// Is a Setplecs running from the folder about to change? The user is asked to close it; it is never closed by force.
bool IsSetplecsOpen()
{
    const wstring exe = ExePath();
    const HANDLE list = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (list == INVALID_HANDLE_VALUE) return false;
    PROCESSENTRY32W e{};
    e.dwSize = sizeof e;
    bool open = false;
    for (BOOL more = Process32FirstW(list, &e); more && !open; more = Process32NextW(list, &e))
    {
        if (lstrcmpiW(e.szExeFile, L"Setplecs.exe") != 0) continue;
        if (const HANDLE p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, e.th32ProcessID))
        {
            wchar_t path[1024];
            DWORD n = ARRAYSIZE(path);
            open = QueryFullProcessImageNameW(p, 0, path, &n) && lstrcmpiW(path, exe.c_str()) == 0;
            CloseHandle(p);
        }
    }
    CloseHandle(list);
    return open;
}

void OpenSetplecs()
{
    const wstring exe = ExePath();
    ShellExecuteW(g_window, L"open", exe.c_str(), nullptr, g_folder.c_str(), SW_SHOWNORMAL);
    Finish();
}

wstring LocalFolder()
{
    wstring r;
    PWSTR p = nullptr;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &p))) r = p;
    CoTaskMemFree(p);
    return r;
}

// Checked by creating (and deleting) an empty file in the folder, or in the first parent that exists.
bool CanWrite(wstring path)
{
    while (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES)
    {
        const auto i = path.find_last_of(L'\\');
        if (i == wstring::npos || i < 2) return false;
        path.resize(i);
        if (path.size() == 2) path += L'\\';
        if (path.size() == 3 && GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES) return false;
    }
    if (path.back() != L'\\') path += L'\\';
    path += L"setplecs-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount()) + L".tmp";
    const HANDLE f = CreateFileW(path.c_str(), GENERIC_WRITE | DELETE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
    if (f == INVALID_HANDLE_VALUE) return false;
    CloseHandle(f);
    return true;
}

void ChooseFolder()
{
    IFileOpenDialog* d = nullptr;
    if (FAILED(CoCreateInstance(CLSID_FileOpenDialog, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&d)))) return;
    DWORD o = 0;
    d->GetOptions(&o);
    d->SetOptions(o | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
    d->SetTitle(Tr(L"Choose where to install Setplecs", L"Elige dónde instalar Setplecs"));
    if (SUCCEEDED(d->Show(g_window)))
    {
        IShellItem* i = nullptr;
        PWSTR p = nullptr;
        if (SUCCEEDED(d->GetResult(&i)) && SUCCEEDED(i->GetDisplayName(SIGDN_FILESYSPATH, &p)))
        {
            wstring r = p;
            while (r.size() > 3 && r.back() == L'\\') r.pop_back();
            // Always in a folder of its own, so that uninstalling does not mix it with other files.
            const auto cut = r.find_last_of(L'\\');
            if (lstrcmpiW(r.substr(cut + 1).c_str(), L"Setplecs") != 0) r += r.back() == L'\\' ? L"Setplecs" : L"\\Setplecs";
            if (lstrcmpiW(r.c_str(), (LocalFolder() + L"\\Setplecs").c_str()) == 0) g_folderNotice = Tr(L"Setplecs keeps your data there. Choose another folder.", L"Ahí guarda Setplecs tus datos. Elige otra carpeta.");
            else if (!CanWrite(r)) g_folderNotice = Tr(L"You do not have permission to write to that folder. Choose another one.", L"No tienes permiso para escribir en esa carpeta. Elige otra.");
            else { g_folder = r; g_folderNotice.clear(); }
        }
        CoTaskMemFree(p);
        if (i) i->Release();
    }
    d->Release();
    GoTo(Page::Options);
}

// Headline and text on the left, vertically centered.
void Cover(const wstring& headline, const wstring& text)
{
    const float width = 372, size = headline.size() > 20 ? 30 : 34, font = text.size() > 170 ? 13.5f : 15;
    const float a = TextHeight(headline, width, size, 700), b = TextHeight(text, width, font, 400);
    const float y = std::max(52.f, BAR + (FOOTER - BAR - a - 12 - b) / 2);
    Add(Style::Headline, RectF(48, y, width, a + 6), headline).size = size;
    auto& t = Add(Style::Text, RectF(48, y + a + 12, width, std::min(b + 6, FOOTER - y - a - 12)), text);
    t.size = font;
    t.color = Argb(255, 0xFFE4DF);
}

void Pill(float x, float y, const wchar_t* text, std::function<void()> action, bool right = false, const wchar_t* name = nullptr)
{
    Bitmap b(1, 1, PixelFormat32bppPARGB);
    Graphics g(&b);
    const float w = Write(g, text, RectF(0, 0, 400, 40), 14, 600, Color(0, 0, 0, 0), StringAlignmentNear, StringAlignmentNear).Width + 48;
    Add(Style::Pill, RectF(right ? x - w : x, y, w, 44), text, std::move(action), name);
}

void Round(const wstring& text, std::function<void()> action)
{
    auto& c = Add(Style::Round, RectF(WIDTH / 2.f - 56, 335, 112, 112), text, std::move(action));
    SetFocus(c.window);
}

void Note(const wstring& text, bool right)
{
    auto& c = Add(Style::Text, right ? RectF(420, 371, 236, 40) : RectF(24, 381, 240, 40), text);
    c.size = 13;
    c.color = Argb(255, 0xFFD6D0);
    if (right) c.alignment = StringAlignmentFar;
}

void GoTo(Page p)
{
    if (!g_window) return;
    g_page = p;
    SetFocus(g_window);
    for (auto& c : g_controls) DestroyWindow(c->window);
    g_controls.clear();

    auto& bar = Add(Style::Title, RectF(45, 0, 400, BAR), Tr(L"Setplecs installer", L"Instalador de Setplecs"));
    bar.size = 13;
    const float footer = 369;
    switch (p)
    {
    case Page::Welcome:
        Cover(Tr(L"Install Setplecs", L"Instala Setplecs"), Tr(L"It is installed only for your user, without administrator permissions.", L"Se instala solo para tu usuario, sin permisos de administrador."));
        Pill(24, footer, Tr(L"Options", L"Opciones"), [] { GoTo(Page::Options); });
        Round(Tr(L"Install", L"Instalar"), [] { Decide(Mode::Install); });
        Note(Tr(L"Version ", L"Versión ") + g_version, true);
        break;
    case Page::Options:
        Add(Style::Headline, RectF(48, 84, 580, 36), Tr(L"Installation options", L"Opciones de instalación")).size = 26;
        Pill(WIDTH - 48 - 14, 148, Tr(L"Change…", L"Cambiar…"), ChooseFolder, true, (Tr(L"Change the folder. Now: ", L"Cambiar la carpeta. Ahora: ") + g_folder).c_str());
        Add(Style::Check, RectF(48, 220, WIDTH - 96, 76), L"", [] { g_desktop = !g_desktop; GoTo(Page::Options); },
                g_desktop ? Tr(L"Desktop shortcut: yes", L"Acceso directo en el escritorio: sí") : Tr(L"Desktop shortcut: no", L"Acceso directo en el escritorio: no"));
        if (!g_folderNotice.empty()) Add(Style::Text, RectF(48, 303, 580, 22), g_folderNotice).size = 13.5f;
        Pill(24, footer, Tr(L"Back", L"Atrás"), [] { GoTo(Page::Welcome); });
        Round(Tr(L"Install", L"Instalar"), [] { Decide(Mode::Install); });
        break;
    case Page::Update:
        Cover(Tr(L"Update Setplecs", L"Actualiza Setplecs"), Tr(L"Your connections, passwords and settings stay as they are.", L"Tus conexiones, contraseñas y ajustes se quedan como están."));
        Note(g_previous == g_version ? Tr(L"Reinstalling ", L"Se vuelve a instalar la ") + g_version : Tr(L"From ", L"De la ") + g_previous + Tr(L" to ", L" a la ") + g_version, false);
        Round(Tr(L"Update", L"Actualizar"), [] { Decide(Mode::Update); });
        break;
    case Page::Newer:
        Cover(Tr(L"You already have a newer version", L"Ya tienes una versión más reciente"), Tr(L"Version ", L"Está instalada la ") + g_previous + Tr(L" is installed and this installer is for ", L" y este instalador es de la ") + g_version + Tr(L". To go back, first uninstall the current one from Settings.", L". Para volver atrás, desinstala antes la actual desde Configuración."));
        Round(Tr(L"Close", L"Cerrar"), Cancel);
        break;
    case Page::Maintenance:
        Add(Style::Headline, RectF(48, 112, 580, 36), Tr(L"Setplecs is already on this PC", L"Setplecs ya está en este equipo")).size = 26;
        Pill(WIDTH - 48 - 14, 186, Tr(L"Repair", L"Reparar"), [] { Decide(Mode::Repair); }, true);
        Pill(WIDTH - 48 - 14, 274, Tr(L"Uninstall", L"Desinstalar"), [] { GoTo(Page::ConfirmRemove); }, true);
        Pill(24, 400, Tr(L"Close", L"Cerrar"), Cancel);
        break;
    case Page::ConfirmRemove:
        Cover(Tr(L"Uninstall Setplecs?", L"¿Desinstalar Setplecs?"), Tr(L"The application and its shortcuts are removed. Your connections and passwords are kept.", L"Se quitan la aplicación y sus accesos directos. Tus conexiones y contraseñas se conservan."));
        Pill(24, footer, Tr(L"Back", L"Atrás"), [] { GoTo(Page::Maintenance); });
        Round(Tr(L"Uninstall", L"Desinstalar"), [] { Decide(Mode::Remove); });
        break;
    case Page::AppOpen:
        Cover(Tr(L"Close Setplecs to continue", L"Cierra Setplecs para seguir"), g_stillOpen ? Tr(L"It is still open. Close all its windows and press “Continue” again.", L"Sigue abierto. Cierra todas sus ventanas y vuelve a pulsar «Seguir».")
                                                               : Tr(L"It is open on this PC. End your sessions, close it and press “Continue”.", L"Está abierto en este equipo. Termina tus sesiones, ciérralo y pulsa «Seguir»."));
        Pill(24, footer, Tr(L"Back", L"Atrás"), [] { GoTo(g_return); });
        Round(Tr(L"Continue", L"Seguir"), [] { Decide(g_mode); });
        break;
    case Page::Progress:
    {
        EnterCriticalSection(&g_lock);
        const wstring detail = g_detail;
        LeaveCriticalSection(&g_lock);
        static const wchar_t* titles[] = {Tr(L"Installing Setplecs…", L"Instalando Setplecs…"), Tr(L"Updating Setplecs…", L"Actualizando Setplecs…"), Tr(L"Repairing Setplecs…", L"Reparando Setplecs…"), Tr(L"Uninstalling Setplecs…", L"Desinstalando Setplecs…")};
        Cover(g_canceled ? Tr(L"Canceling…", L"Cancelando…") : titles[int(g_mode)], g_canceled ? Tr(L"Everything is being put back as it was.", L"Se está dejando todo como estaba.") : detail);
        if (!g_canceled) Pill(24, footer, Tr(L"Cancel", L"Cancelar"), Cancel);
        break;
    }
    case Page::Question:
        Cover(g_question.title, g_question.text);
        if (!g_question.second.text.empty()) Pill(24, footer, g_question.second.text.c_str(), [] { Answer(g_question.second.value); });
        if (!g_question.third.text.empty()) Pill(WIDTH - 24, footer, g_question.third.text.c_str(), [] { Answer(g_question.third.value); }, true);
        Round(g_question.primary.text, [] { Answer(g_question.primary.value); });
        break;
    case Page::Final:
        if (g_success && g_mode == Mode::Remove)
        {
            Cover(Tr(L"Setplecs has been uninstalled", L"Setplecs se ha desinstalado"), Tr(L"Your connections and passwords are still on this PC in case you install it again.", L"Tus conexiones y contraseñas siguen en este equipo por si vuelves a instalarlo."));
            Round(Tr(L"Close", L"Cerrar"), Finish);
        }
        else if (g_success)
        {
            static const wchar_t* titles[] = {Tr(L"Setplecs is installed", L"Setplecs ya está instalado"), Tr(L"Setplecs is up to date", L"Setplecs está al día"), Tr(L"Setplecs is repaired", L"Setplecs está reparado")};
            Cover(titles[int(g_mode)], g_mode == Mode::Update ? Tr(L"You now have version ", L"Ya tienes la versión ") + g_version + Tr(L", with all your connections and settings.", L", con tus conexiones y ajustes de siempre.")
                                          : g_mode == Mode::Repair ? Tr(L"The application files have been copied again.", L"Se han vuelto a copiar los archivos de la aplicación.")
                                          : g_mode == Mode::Install && g_desktop ? Tr(L"You will find it in the Start menu and on the desktop.", L"Lo tienes en el menú Inicio y en el escritorio.")
                                                                                    : Tr(L"You will find it in the Start menu.", L"Lo tienes en el menú Inicio."));
            Pill(24, footer, Tr(L"Close", L"Cerrar"), Finish);
            Round(Tr(L"Open", L"Abrir"), OpenSetplecs);
        }
        else
        {
            const bool canceled = g_canceled && g_error.empty();
            static const wchar_t* failures[] = {Tr(L"It could not be installed", L"No se ha podido instalar"), Tr(L"It could not be updated", L"No se ha podido actualizar"), Tr(L"It could not be repaired", L"No se ha podido reparar"), Tr(L"It could not be uninstalled", L"No se ha podido desinstalar")};
            Cover(canceled ? Tr(L"Canceled", L"Cancelado") : failures[int(g_mode)], canceled ? Tr(L"Nothing has changed on your PC.", L"No se ha cambiado nada en tu equipo.")
                                                                    : g_error.empty() ? Tr(L"Windows Installer gave no further details. Nothing has changed on your PC.", L"Windows Installer no ha dado más detalles. No se ha cambiado nada en tu equipo.") : g_error);
            Round(Tr(L"Close", L"Cerrar"), Finish);
        }
        break;
    }
    Add(Style::Bar, RectF(WIDTH - 92, 0, 46, BAR), Tr(L"Minimize", L"Minimizar"), [] { ShowWindow(g_window, SW_MINIMIZE); });
    Add(Style::Bar, RectF(WIDTH - 46, 0, 46, BAR), Tr(L"Close", L"Cerrar"), Cancel);
    if (GetFocus() == g_window)
        if (const HWND h = GetNextDlgTabItem(g_window, nullptr, FALSE)) SetFocus(h);
    Draw();
}

void Decide(Mode mode)
{
    if (g_page != Page::AppOpen) { g_return = g_page; g_stillOpen = false; }
    else g_stillOpen = true;
    g_mode = mode;
    if (mode == Mode::Install && !CanWrite(g_folder))
    {
        g_folderNotice = Tr(L"You do not have permission to write to that folder. Choose another one.", L"No tienes permiso para escribir en esa carpeta. Elige otra.");
        GoTo(Page::Options);
        return;
    }
    if (IsSetplecsOpen()) { GoTo(Page::AppOpen); return; }
    g_installing = true;
    g_detail = Tr(L"Preparing…", L"Preparando…");
    GoTo(Page::Progress);
    SetTimer(g_window, TIMER, 33, nullptr);
    SetEvent(g_decided);
}

// ───────────────────────────── Window ─────────────────────────────

LRESULT CALLBACK WindowProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    switch (m)
    {
    case WM_ERASEBKGND: return 1;
    case WM_PAINT:
    {
        PAINTSTRUCT ps;
        const HDC dc = BeginPaint(h, &ps);
        Blit(dc, ps.rcPaint, ps.rcPaint.left, ps.rcPaint.top);
        EndPaint(h, &ps);
        return 0;
    }
    case WM_DRAWITEM:
    {
        const auto* d = reinterpret_cast<const DRAWITEMSTRUCT*>(l);
        for (auto& c : g_controls)
        {
            if (c->window != d->hwndItem) continue;
            const bool pressed = d->itemState & ODS_SELECTED, focus = d->itemState & ODS_FOCUS;
            if (d->CtlType == ODT_BUTTON && (pressed != c->pressed || focus != c->focus))
            {
                c->pressed = pressed;
                c->focus = focus;
                Draw();
            }
            const RECT r = Pixels(c->area);
            Blit(d->hDC, d->rcItem, r.left, r.top);
            break;
        }
        return TRUE;
    }
    case WM_COMMAND:
        if (HIWORD(w) == BN_CLICKED && l)
            for (auto& c : g_controls)
                if (c->window == reinterpret_cast<HWND>(l) && c->action)
                {
                    const auto action = c->action; // the page may change and destroy the control
                    action();
                    break;
                }
        return 0;
    case WM_NCHITTEST:
    {
        POINT p{GET_X_LPARAM(l), GET_Y_LPARAM(l)};
        ScreenToClient(h, &p);
        return p.y < MulDiv(BAR, g_dpi, 96) ? HTCAPTION : HTCLIENT;
    }
    case WM_TIMER:
    {
        if (g_page != Page::Progress) return 0;
        const float before = g_shown;
        g_shown += (g_goal - g_shown) * 0.18f;
        EnterCriticalSection(&g_lock);
        const wstring detail = g_detail;
        LeaveCriticalSection(&g_lock);
        bool changed = int(before * 4) != int(g_shown * 4);
        for (auto& c : g_controls)
            if (!g_canceled && c->style == Style::Text && c->text != detail)
            {
                c->text = detail;
                SetWindowTextW(c->window, detail.c_str());
                changed = true;
            }
        if (changed) Draw();
        return 0;
    }
    case WM_PAGE: GoTo(Page(w)); return 0;
    case WM_FINISH: Finish(); return 0;
    case WM_CLOSE: Cancel(); return 0;
    case WM_DPICHANGED:
    {
        g_dpi = HIWORD(w);
        const auto* r = reinterpret_cast<const RECT*>(l);
        SetWindowPos(h, nullptr, r->left, r->top, MulDiv(WIDTH, g_dpi, 96), MulDiv(HEIGHT, g_dpi, 96), SWP_NOZORDER | SWP_NOACTIVATE);
        CreateBackdrop();
        GoTo(g_page);
        return 0;
    }
    case WM_DESTROY:
        g_window = nullptr;
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

void LoadFonts()
{
    constexpr int ids[] = {IDR_ONEST_REGULAR, IDR_ONEST_SEMIBOLD, IDR_ONEST_BOLD};
    for (int i = 0; i < 3; ++i)
        if (const HRSRC r = FindResourceW(g_module, MAKEINTRESOURCEW(ids[i]), RT_RCDATA))
        {
            g_fonts[i] = std::make_unique<PrivateFontCollection>();
            g_fonts[i]->AddMemoryFont(LockResource(LoadResource(g_module, r)), SizeofResource(g_module, r));
        }
}

DWORD WINAPI WindowThread(void*)
{
    // Sharp at any scale; it does not exist before Windows 10 1703, where Windows scales the window.
    const HMODULE user = GetModuleHandleW(L"user32.dll");
    using FnContext = HANDLE(WINAPI*)(HANDLE);
    using FnDpi = UINT(WINAPI*)(HWND);
    if (const auto f = reinterpret_cast<FnContext>(reinterpret_cast<void*>(GetProcAddress(user, "SetThreadDpiAwarenessContext")))) f(HANDLE(-4));

    const HRESULT com = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
    GdiplusStartupInput input;
    ULONG_PTR gdi = 0;
    if (GdiplusStartup(&gdi, &input, nullptr) == Ok)
    {
        LoadFonts();
        WNDCLASSEXW c{};
        c.cbSize = sizeof c;
        c.style = CS_DROPSHADOW;
        c.lpfnWndProc = WindowProc;
        c.hInstance = g_module;
        c.hCursor = LoadCursor(nullptr, IDC_ARROW);
        c.hIcon = LoadIconW(g_module, MAKEINTRESOURCEW(IDI_SETPLECS));
        c.lpszClassName = L"SetplecsWizard";
        RegisterClassExW(&c);
        g_window = CreateWindowExW(WS_EX_APPWINDOW, c.lpszClassName, Tr(L"Setplecs installer", L"Instalador de Setplecs"), WS_POPUP | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN,
                                    CW_USEDEFAULT, 0, WIDTH, HEIGHT, nullptr, nullptr, g_module, nullptr);
        if (g_window)
        {
            if (const auto f = reinterpret_cast<FnDpi>(reinterpret_cast<void*>(GetProcAddress(user, "GetDpiForWindow")))) g_dpi = std::max(96u, f(g_window));
            const DWORD rounded = 2; // DWMWCP_ROUND, Windows 11
            DwmSetWindowAttribute(g_window, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, &rounded, sizeof rounded);
            POINT mouse;
            GetCursorPos(&mouse);
            MONITORINFO mi{};
            mi.cbSize = sizeof mi;
            GetMonitorInfoW(MonitorFromPoint(mouse, MONITOR_DEFAULTTOPRIMARY), &mi);
            const int w = MulDiv(WIDTH, g_dpi, 96), h = MulDiv(HEIGHT, g_dpi, 96);
            SetWindowPos(g_window, nullptr, (mi.rcWork.left + mi.rcWork.right - w) / 2, (mi.rcWork.top + mi.rcWork.bottom - h) / 2, w, h, SWP_NOZORDER);
            CreateBackdrop();
            GoTo(g_page);
            ShowWindow(g_window, SW_SHOWNORMAL);
            SetForegroundWindow(g_window);
            g_ready = true;
            SetEvent(g_answered);

            MSG m;
            while (GetMessageW(&m, nullptr, 0, 0) > 0)
            {
                const bool ours = g_window && (m.hwnd == g_window || IsChild(g_window, m.hwnd));
                if (ours && m.message == WM_KEYDOWN)
                {
                    if (!g_keyboard && (m.wParam == VK_TAB || m.wParam == VK_UP || m.wParam == VK_DOWN)) { g_keyboard = true; Draw(); }
                    if (m.wParam == VK_ESCAPE) { Cancel(); continue; }
                    if (m.wParam == VK_RETURN) { if (m.hwnd != g_window) SendMessageW(m.hwnd, BM_CLICK, 0, 0); continue; }
                }
                if (ours && IsDialogMessageW(g_window, &m)) continue;
                TranslateMessage(&m);
                DispatchMessageW(&m);
            }
        }
        UnregisterClassW(L"SetplecsWizard", g_module);
        g_controls.clear();
        g_backdrop.reset();
        g_scene.reset();
        for (auto& f : g_fonts) f.reset();
        GdiplusShutdown(gdi);
    }
    if (SUCCEEDED(com)) CoUninitialize();
    g_quit = true;
    // If it never opened or was closed without deciding, nobody must be left waiting.
    SetEvent(g_answered);
    SetEvent(g_decided);
    return 0;
}

// ───────────────────────────── Windows Installer ─────────────────────────────

wstring Property(MSIHANDLE h, const wchar_t* name)
{
    DWORD n = 0;
    wchar_t empty[1] = L"";
    if (MsiGetPropertyW(h, name, empty, &n) != ERROR_MORE_DATA) return L"";
    wstring r(++n, L'\0');
    if (MsiGetPropertyW(h, name, r.data(), &n) != ERROR_SUCCESS) return L"";
    r.resize(n);
    return r;
}

wstring RegistryValue(const wchar_t* value)
{
    wchar_t b[1024];
    DWORD n = sizeof b;
    return RegGetValueW(HKEY_CURRENT_USER, L"Software\\Setplecs\\Instalacion", value, RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, b, &n) == ERROR_SUCCESS ? b : L"";
}

int Compare(const wstring& a, const wstring& b)
{
    int x[3]{}, y[3]{};
    swscanf(a.c_str(), L"%d.%d.%d", x, x + 1, x + 2);
    swscanf(b.c_str(), L"%d.%d.%d", y, y + 1, y + 2);
    for (int i = 0; i < 3; ++i)
        if (x[i] != y[i]) return x[i] < y[i] ? -1 : 1;
    return 0;
}

wstring InstalledVersion(const wstring& family)
{
    wchar_t code[39];
    for (DWORD i = 0; MsiEnumRelatedProductsW(family.c_str(), 0, i, code) == ERROR_SUCCESS; ++i)
    {
        wchar_t v[64];
        DWORD n = ARRAYSIZE(v);
        if (MsiGetProductInfoW(code, INSTALLPROPERTY_VERSIONSTRING, v, &n) == ERROR_SUCCESS) return v;
    }
    return L"";
}

wstring Field(MSIHANDLE r, UINT i)
{
    DWORD n = 0;
    wchar_t empty[1] = L"";
    if (MsiRecordGetStringW(r, i, empty, &n) != ERROR_MORE_DATA) return L"";
    wstring s(++n, L'\0');
    MsiRecordGetStringW(r, i, s.data(), &n);
    s.resize(n);
    return s;
}

wstring MessageText(MSIHANDLE r)
{
    DWORD n = 0;
    wchar_t empty[1] = L"";
    if (!r || MsiFormatRecordW(0, r, empty, &n) != ERROR_MORE_DATA) return L"";
    wstring s(++n, L'\0');
    MsiFormatRecordW(0, r, s.data(), &n);
    s.resize(n);
    while (!s.empty() && iswspace(s.back())) s.pop_back();
    return s;
}

int Ask(const wstring& title, const wstring& text, Choice primary, Choice second = {}, Choice third = {})
{
    if (g_quit || !g_window) return 0;
    g_question = {title, text, std::move(primary), std::move(second), std::move(third)};
    ResetEvent(g_answered);
    PostMessageW(g_window, WM_PAGE, WPARAM(Page::Question), 0);
    WaitForSingleObject(g_answered, INFINITE);
    return g_answer;
}

// The engine reports in stages (preparing the script, removing the previous version, copying…), each with its total.
// Each stage takes a share of what is left, so the percentage never goes back.
void Progress(MSIHANDLE r)
{
    switch (MsiRecordGetInteger(r, 1))
    {
    case 0:
        g_total = std::max(0, MsiRecordGetInteger(r, 2));
        g_backwards = MsiRecordGetInteger(r, 3) == 1;
        g_done = g_backwards ? g_total : 0;
        g_from = g_goal;
        g_to = g_stage++ == 0 ? 8 : g_from + (99 - g_from) * (g_mode == Mode::Update && g_stage < 4 ? 45 : 90) / 100;
        break;
    case 2:
        g_done += g_backwards ? -MsiRecordGetInteger(r, 2) : MsiRecordGetInteger(r, 2);
        if (g_total > 0)
        {
            const long long done = std::clamp(g_backwards ? g_total - g_done : g_done, 0LL, g_total);
            g_goal = std::max(g_goal.load(), int(g_from + (g_to - g_from) * done / g_total));
        }
        break;
    case 3: g_total += std::max(0, MsiRecordGetInteger(r, 2)); break;
    }
}

void Action(const wstring& name)
{
    static const struct { const wchar_t *action, *text; } texts[] = {
        {L"CostInitialize", Tr(L"Preparing…", L"Preparando…")},
        {L"RemoveExistingProducts", Tr(L"Removing the previous version. Your data is not touched.", L"Quitando la versión anterior. Tus datos no se tocan.")},
        {L"RemoveFiles", Tr(L"Removing the application files.", L"Quitando los archivos de la aplicación.")},
        {L"InstallFiles", Tr(L"Copying the application files.", L"Copiando los archivos de la aplicación.")},
        {L"CreateShortcuts", Tr(L"Creating the shortcuts.", L"Creando los accesos directos.")},
        {L"RegisterProduct", Tr(L"Finishing…", L"Terminando…")},
    };
    for (const auto& t : texts)
        if (name == t.action)
        {
            EnterCriticalSection(&g_lock);
            g_detail = t.text;
            LeaveCriticalSection(&g_lock);
        }
}

int InUse(MSIHANDLE r, bool restart)
{
    // The record brings pairs of program name and process number.
    wstring names;
    for (UINT i = 1, n = r ? MsiRecordGetFieldCount(r) : 0; i <= n; ++i)
    {
        const wstring s = Field(r, i);
        if (s.empty() || s.find_first_not_of(L"0123456789") == wstring::npos || names.find(s) != wstring::npos) continue;
        names += (names.empty() ? L"" : L", ") + s;
    }
    const wstring who = names.empty() ? Tr(L"A program is using Setplecs files.", L"Hay un programa que usa archivos de Setplecs.") : Tr(L"Using Setplecs files: ", L"Usan archivos de Setplecs: ") + names + L".";
    return restart ? Ask(Tr(L"Some programs are open", L"Hay programas abiertos"), who + Tr(L" If you press “Continue”, Windows will close them.", L" Si pulsas «Seguir», Windows los cerrará."), {Tr(L"Continue", L"Seguir"), IDOK}, {Tr(L"Cancel", L"Cancelar"), IDCANCEL})
                    : Ask(Tr(L"Some programs are open", L"Hay programas abiertos"), who + Tr(L" Close them and press “Retry”.", L" Ciérralos y pulsa «Reintentar»."), {Tr(L"Retry", L"Reintentar"), IDRETRY}, {Tr(L"Cancel", L"Cancelar"), IDCANCEL}, {Tr(L"Ignore", L"Omitir"), IDIGNORE});
}

int Alert(UINT buttons, const wstring& text)
{
    const wstring t = text.empty() ? Tr(L"Windows Installer needs an answer to continue.", L"Windows Installer necesita una respuesta para seguir.") : text;
    switch (buttons & MB_TYPEMASK)
    {
    case MB_ABORTRETRYIGNORE: return Ask(Tr(L"Something went wrong", L"Algo ha fallado"), t, {Tr(L"Retry", L"Reintentar"), IDRETRY}, {Tr(L"Cancel", L"Cancelar"), IDABORT}, {Tr(L"Ignore", L"Omitir"), IDIGNORE});
    case MB_RETRYCANCEL: return Ask(Tr(L"Something went wrong", L"Algo ha fallado"), t, {Tr(L"Retry", L"Reintentar"), IDRETRY}, {Tr(L"Cancel", L"Cancelar"), IDCANCEL});
    case MB_OKCANCEL: return Ask(Tr(L"Before continuing", L"Antes de seguir"), t, {Tr(L"Continue", L"Seguir"), IDOK}, {Tr(L"Cancel", L"Cancelar"), IDCANCEL});
    case MB_YESNO: return Ask(Tr(L"Before continuing", L"Antes de seguir"), t, {Tr(L"Yes", L"Sí"), IDYES}, {Tr(L"No", L"No"), IDNO});
    case MB_YESNOCANCEL: return Ask(Tr(L"Before continuing", L"Antes de seguir"), t, {Tr(L"Yes", L"Sí"), IDYES}, {Tr(L"No", L"No"), IDNO}, {Tr(L"Cancel", L"Cancelar"), IDCANCEL});
    }
    return IDOK;
}
} // namespace

extern "C" __declspec(dllexport) UINT __stdcall InitializeEmbeddedUI(MSIHANDLE install, LPCWSTR, LPDWORD level)
{
    const DWORD received = *level & 0xF;
    // Only in full interactive installations (double-click). Everything else, with the Windows Installer interface.
    if (received != INSTALLUILEVEL_FULL || !Property(install, L"REMOVE").empty() || !Property(install, L"REINSTALL").empty()) return received;

    g_product = Property(install, L"ProductCode");
    g_version = Property(install, L"ProductVersion");
    g_folder = Property(install, L"INSTALLFOLDER");
    const wstring previous = RegistryValue(L"Carpeta"); // the registry names date from the first versions: do not change them
    if (g_folder.empty()) g_folder = previous.empty() ? LocalFolder() + L"\\Programs\\Setplecs" : previous;
    while (g_folder.size() > 3 && g_folder.back() == L'\\') g_folder.pop_back();
    g_desktop = Property(install, L"DESKTOPSHORTCUT") == L"1";
    if (MsiQueryProductStateW(g_product.c_str()) == INSTALLSTATE_DEFAULT) g_page = Page::Maintenance;
    else
    {
        g_previous = InstalledVersion(Property(install, L"UpgradeCode"));
        if (!g_previous.empty()) g_page = Compare(g_previous, g_version) > 0 ? Page::Newer : Page::Update;
    }

    InitializeCriticalSection(&g_lock);
    g_decided = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_answered = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_thread = CreateThread(nullptr, 0, WindowThread, nullptr, 0, nullptr);
    if (!g_thread) return received;
    WaitForSingleObject(g_answered, INFINITE);
    if (!g_ready) return received;
    WaitForSingleObject(g_decided, INFINITE);

    if (!g_canceled)
    {
        switch (g_mode)
        {
        case Mode::Install:
            MsiSetPropertyW(install, L"WIZARD", L"1"); // the choice prevails over what is remembered from another installation
            MsiSetPropertyW(install, L"INSTALLFOLDER", (g_folder + L"\\").c_str());
            MsiSetPropertyW(install, L"DESKTOPSHORTCUT", g_desktop ? L"1" : L"0");
            break;
        case Mode::Update: break; // the MSI itself recovers the folder and the desktop shortcut
        case Mode::Repair:
            MsiSetPropertyW(install, L"REINSTALL", L"ALL");
            MsiSetPropertyW(install, L"REINSTALLMODE", L"amus");
            break;
        case Mode::Remove: MsiSetPropertyW(install, L"REMOVE", L"ALL"); break;
        }
    }
    // “Canceled” cannot be returned here: it goes on without windows and cancels at the first message from the engine.
    *level = INSTALLUILEVEL_NONE | INSTALLUILEVEL_SOURCERESONLY;
    return ERROR_SUCCESS;
}

extern "C" __declspec(dllexport) int __stdcall EmbeddedUIHandler(UINT type, MSIHANDLE record)
{
    const auto message = INSTALLMESSAGE(type & 0xFF000000);
    if (message == INSTALLMESSAGE_RESOLVESOURCE) return 0;
    if (!g_installing) return IDCANCEL;
    switch (message)
    {
    case INSTALLMESSAGE_PROGRESS:
        if (record) Progress(record);
        return g_canceled ? IDCANCEL : IDOK;
    case INSTALLMESSAGE_ACTIONSTART:
        if (record) { Action(Field(record, 1)); Action(Field(record, 2)); }
        return g_canceled ? IDCANCEL : IDOK;
    case INSTALLMESSAGE_ACTIONDATA: return g_canceled ? IDCANCEL : IDOK;
    case INSTALLMESSAGE_RMFILESINUSE: return InUse(record, true);
    case INSTALLMESSAGE_FILESINUSE: return InUse(record, false);
    case INSTALLMESSAGE_OUTOFDISKSPACE:
        g_error = Tr(L"There is not enough disk space. Free up some space and try again.", L"No hay espacio suficiente en el disco. Libera espacio y vuelve a intentarlo.");
        return IDCANCEL;
    case INSTALLMESSAGE_ERROR:
    case INSTALLMESSAGE_FATALEXIT:
    {
        const wstring text = MessageText(record);
        if (type & MB_TYPEMASK)
        {
            const int r = Alert(type, text);
            if (r == IDCANCEL || r == IDABORT) g_error.clear();
            return r;
        }
        if (!text.empty() && !g_canceled) g_error = text;
        return IDOK;
    }
    case INSTALLMESSAGE_WARNING:
    case INSTALLMESSAGE_USER: return type & MB_TYPEMASK ? Alert(type, MessageText(record)) : IDOK;
    default: return IDOK;
    }
}

extern "C" __declspec(dllexport) DWORD __stdcall ShutdownEmbeddedUI()
{
    if (g_installing && !g_quit)
    {
        const auto state = MsiQueryProductStateW(g_product.c_str());
        g_success = g_mode == Mode::Remove ? state != INSTALLSTATE_DEFAULT : state == INSTALLSTATE_DEFAULT && (g_mode != Mode::Repair || (g_error.empty() && !g_canceled));
        if (g_success) { g_goal = 100; Sleep(350); }
        PostMessageW(g_window, WM_PAGE, WPARAM(Page::Final), 0);
    }
    if (g_thread)
    {
        WaitForSingleObject(g_thread, INFINITE);
        CloseHandle(g_thread);
        g_thread = nullptr;
    }
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}
