#include "AppMenu.h"
#include "HookManager.h"
#include <algorithm>

namespace
{
    const UINT QUERY_TIMEOUT_MS = 250;
    const DWORD MAX_COPYDATA_BYTES = 128 * 1024;
    const int MAX_ITEMS = 1000;
    const wchar_t FIELD_SEPARATOR = L'\x1F';

    struct Item
    {
        UINT id;
        bool alwaysEnabled;
    };

    HWND g_mainWindow = NULL;
    HWND g_menuCallback = NULL;
    HWND g_mdiClient = NULL;

    HMENU g_bar = NULL;             // bar the popup currently sits on
    HMENU g_popup = NULL;
    std::vector<HMENU> g_submenus;
    std::vector<Item> g_items;

    std::wstring g_contents;        // what g_popup was built from
    std::wstring g_pendingContents; // arrived while a menu was open
    bool g_hasPendingContents = false;
    bool g_inMenuLoop = false;

    bool CallbackAlive()
    {
        return g_menuCallback && IsWindow(g_menuCallback);
    }

    HWND ActiveMdiChild()
    {
        return g_mdiClient && IsWindow(g_mdiClient)
            ? (HWND)SendMessageW(g_mdiClient, WM_MDIGETACTIVE, 0, 0)
            : NULL;
    }

    bool IsOurMenu(HMENU menu)
    {
        return menu && (menu == g_popup
            || std::find(g_submenus.begin(), g_submenus.end(), menu) != g_submenus.end());
    }

    int FindPopup(HMENU bar)
    {
        const int count = GetMenuItemCount(bar);
        for (int i = 0; i < count; i++) {
            if (GetSubMenu(bar, i) == g_popup) return i;
        }
        return -1;
    }

    // Just before Help. A maximized MDI child adds its own items at both ends of the bar,
    // so the position is searched for rather than counted from an end.
    int InsertPosition(HMENU bar)
    {
        const int count = GetMenuItemCount(bar);
        int afterLastPopup = 0;
        for (int i = 0; i < count; i++) {
            wchar_t text[64] = { 0 };
            GetMenuStringW(bar, i, text, 64, MF_BYPOSITION);
            if (wcscmp(text, L"&Help") == 0 || wcscmp(text, L"Help") == 0) return i;
            if (GetSubMenu(bar, i)) afterLastPopup = i + 1;
        }
        return afterLastPopup;
    }

    std::vector<std::wstring> Split(const std::wstring& text, wchar_t separator)
    {
        std::vector<std::wstring> parts;
        size_t start = 0;
        for (;;) {
            const size_t end = text.find(separator, start);
            if (end == std::wstring::npos) {
                parts.push_back(text.substr(start));
                return parts;
            }
            parts.push_back(text.substr(start, end - start));
            start = end + 1;
        }
    }

    // One line per entry, children following their submenu at depth + 1:
    //   kind (I = item, S = submenu, - = separator) | depth | id | always enabled (0/1) | text
    void BuildPopup()
    {
        g_submenus.clear();
        g_items.clear();
        g_popup = NULL;
        if (g_contents.empty()) return;

        g_popup = CreatePopupMenu();
        std::vector<HMENU> open(1, g_popup); // open[d] receives entries of depth d
        int count = 0;

        for (const std::wstring& line : Split(g_contents, L'\n')) {
            const std::vector<std::wstring> fields = Split(line, FIELD_SEPARATOR);
            if (fields.size() != 5 || fields[0].size() != 1 || ++count > MAX_ITEMS) continue;

            const size_t depth = (size_t)_wtoi(fields[1].c_str());
            if (depth >= open.size()) continue;
            open.resize(depth + 1);
            HMENU parent = open[depth];

            if (fields[0][0] == L'-') {
                AppendMenuW(parent, MF_SEPARATOR, 0, NULL);
            } else if (fields[0][0] == L'S') {
                HMENU submenu = CreatePopupMenu();
                AppendMenuW(parent, MF_POPUP | MF_STRING, (UINT_PTR)submenu, fields[4].c_str());
                g_submenus.push_back(submenu);
                open.push_back(submenu);
            } else if (fields[0][0] == L'I') {
                const UINT id = (UINT)_wtoi(fields[2].c_str());
                if (id < IDM_AR_MENU_FIRST || id > IDM_AR_MENU_LAST) continue;
                AppendMenuW(parent, MF_STRING | MF_GRAYED, id, fields[4].c_str());
                g_items.push_back({ id, fields[3] == L"1" });
            }
        }
    }

    void Detach()
    {
        if (g_bar && IsMenu(g_bar) && g_popup) {
            const int pos = FindPopup(g_bar);
            if (pos >= 0) {
                RemoveMenu(g_bar, pos, MF_BYPOSITION); // keeps the popup alive, unlike DeleteMenu
                if (IsWindow(g_mainWindow) && GetMenu(g_mainWindow) == g_bar) DrawMenuBar(g_mainWindow);
            }
        }
        g_bar = NULL;
    }

    void DestroyPopup()
    {
        Detach();
        if (g_popup && IsMenu(g_popup)) DestroyMenu(g_popup); // takes the submenus with it
        g_popup = NULL;
        g_submenus.clear();
        g_items.clear();
    }

    LRESULT CALLBACK MdiClientSubclassProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam,
                                           UINT_PTR uIdSubclass, DWORD_PTR dwRefData);

    void EnsureMdiClientSubclassed()
    {
        if (g_mdiClient && IsWindow(g_mdiClient)) return;
        g_mdiClient = FindWindowExW(g_mainWindow, NULL, L"MDIClient", NULL);
        if (g_mdiClient && SetWindowSubclass(g_mdiClient, MdiClientSubclassProc, MDI_CLIENT_SUBCLASS_ID, 0)) {
            RegisterSubclass(g_mdiClient, MdiClientSubclassProc, MDI_CLIENT_SUBCLASS_ID);
        }
    }

    // Puts the popup on the current bar if it is not there already.
    void EnsureAttached()
    {
        if (!CallbackAlive()) {
            Detach(); // AppRefiner died without cleaning up: do not leave a dead menu behind
            return;
        }

        EnsureMdiClientSubclassed();

        HMENU bar = GetMenu(g_mainWindow);
        if (!bar) return;

        // Destroying a bar destroys the popups on it, so ours may have gone with one.
        if (!g_popup || !IsMenu(g_popup)) {
            g_bar = NULL;
            BuildPopup();
        }
        if (!g_popup || (g_bar == bar && FindPopup(bar) >= 0)) return;

        Detach();
        if (InsertMenuW(bar, InsertPosition(bar), MF_BYPOSITION | MF_POPUP | MF_STRING,
                        (UINT_PTR)g_popup, L"&AppRefiner")) {
            g_bar = bar;
            DrawMenuBar(g_mainWindow);
        }
    }

    void ApplyContents(const std::wstring& contents)
    {
        DestroyPopup();
        g_contents = contents;
        EnsureAttached();
    }

    // Greys everything that needs AppRefiner's say-so, then asks. The answer arrives as a
    // nested WM_COPYDATA before the query returns; if AppRefiner is too busy to reply in
    // time, only the always-enabled items stay usable.
    void RefreshStates()
    {
        const bool alive = CallbackAlive();
        for (const Item& item : g_items) {
            EnableMenuItem(g_popup, item.id,
                           MF_BYCOMMAND | (alive && item.alwaysEnabled ? MF_ENABLED : MF_GRAYED));
        }
        if (alive) {
            DWORD_PTR ignored = 0;
            SendMessageTimeoutW(g_menuCallback, WM_AR_MENU_QUERY, (WPARAM)g_mainWindow,
                                (LPARAM)ActiveMdiChild(), SMTO_ABORTIFHUNG, QUERY_TIMEOUT_MS, &ignored);
        }
    }

    // Space-separated IDs of the enabled items. IDs from older contents match nothing.
    void ApplyStates(const std::wstring& enabledIds)
    {
        if (!g_popup) return;
        for (const std::wstring& part : Split(enabledIds, L' ')) {
            const UINT id = (UINT)_wtoi(part.c_str());
            if (id >= IDM_AR_MENU_FIRST && id <= IDM_AR_MENU_LAST) {
                EnableMenuItem(g_popup, id, MF_BYCOMMAND | MF_ENABLED);
            }
        }
    }

    bool HandleCopyData(HWND sender, const COPYDATASTRUCT* data, LRESULT* result)
    {
        if (!data || (data->dwData != AR_MENU_COPYDATA_CONTENTS && data->dwData != AR_MENU_COPYDATA_STATES)) {
            return false; // App Designer's own
        }

        *result = FALSE;
        if (!sender || sender != g_menuCallback || data->cbData > MAX_COPYDATA_BYTES
            || data->cbData % sizeof(wchar_t) != 0 || (data->cbData > 0 && !data->lpData)) {
            OutputDebugStringA("AppMenu: rejected WM_COPYDATA\n");
            return true;
        }

        std::wstring text;
        if (data->cbData > 0) {
            text.assign((const wchar_t*)data->lpData, data->cbData / sizeof(wchar_t));
        }

        if (data->dwData == AR_MENU_COPYDATA_STATES) {
            ApplyStates(text);
        } else if (g_inMenuLoop) {
            g_pendingContents = text; // never rebuild a menu that may be on screen
            g_hasPendingContents = true;
        } else {
            ApplyContents(text);
        }
        *result = TRUE;
        return true;
    }

    LRESULT CALLBACK MdiClientSubclassProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam,
                                           UINT_PTR uIdSubclass, DWORD_PTR)
    {
        if (uMsg == WM_NCDESTROY) {
            UnregisterSubclass(hWnd, uIdSubclass);
            RemoveWindowSubclass(hWnd, MdiClientSubclassProc, uIdSubclass);
            if (hWnd == g_mdiClient) g_mdiClient = NULL;
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        const LRESULT result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
        switch (uMsg) {
            case WM_MDISETMENU:
            case WM_MDIREFRESHMENU:
            case WM_MDIACTIVATE:
            case WM_MDIDESTROY:
                EnsureAttached();
                break;
        }
        return result;
    }
}

void AppMenu::Install(HWND mainWindow, HWND callbackWindow)
{
    g_mainWindow = mainWindow;
    g_menuCallback = callbackWindow;
    EnsureMdiClientSubclassed();
    if (CallbackAlive()) {
        PostMessageW(g_menuCallback, WM_AR_MENU_READY, 0, (LPARAM)g_mainWindow);
    }
}

void AppMenu::Uninstall()
{
    DestroyPopup();
    g_contents.clear();
    g_pendingContents.clear();
    g_hasPendingContents = false;
    g_menuCallback = NULL;
}

bool AppMenu::HandleMainWindowMessage(HWND mainWindow, UINT uMsg, WPARAM wParam, LPARAM lParam, LRESULT* result)
{
    *result = 0;
    if (mainWindow != g_mainWindow) return false;

    switch (uMsg) {
        case WM_COPYDATA:
            return HandleCopyData((HWND)wParam, (const COPYDATASTRUCT*)lParam, result);

        case WM_INITMENU:
            // Safety net in case a bar was swapped without the MDI client seeing it
            if (CallbackAlive()) EnsureAttached();
            return false;

        case WM_ENTERMENULOOP:
            g_inMenuLoop = true;
            return false;

        case WM_EXITMENULOOP:
            g_inMenuLoop = false;
            // Not in WM_INITMENU: removing an item while the bar is being tracked is unsafe.
            if (!CallbackAlive()) Detach();
            // Posted, so the old popup is not destroyed while Windows is still closing it
            else if (g_hasPendingContents) PostMessageW(mainWindow, WM_AR_MENU_APPLY_PENDING, 0, 0);
            return false;

        case WM_AR_MENU_APPLY_PENDING:
            if (g_hasPendingContents && !g_inMenuLoop) {
                const std::wstring contents = g_pendingContents;
                g_pendingContents.clear();
                g_hasPendingContents = false;
                ApplyContents(contents);
            }
            return true;

        case WM_INITMENUPOPUP:
            if (!IsOurMenu((HMENU)wParam)) return false;
            if ((HMENU)wParam == g_popup) RefreshStates();
            return true;

        case WM_MENUSELECT:
            // MFC would look our IDs up as status bar text
            return IsOurMenu((HMENU)lParam);

        case WM_COMMAND: {
            const UINT id = LOWORD(wParam);
            if (lParam != 0 || HIWORD(wParam) != 0 || id < IDM_AR_MENU_FIRST || id > IDM_AR_MENU_LAST) {
                return false;
            }
            if (CallbackAlive()) {
                // App Designer is in the foreground; let AppRefiner's window or dialog take over
                DWORD processId = 0;
                GetWindowThreadProcessId(g_menuCallback, &processId);
                AllowSetForegroundWindow(processId);
                // Posted, so a dialog opened by the command cannot block App Designer in here
                PostMessageW(g_menuCallback, WM_AR_MENU_COMMAND, id,
                             (LPARAM)AR_PACK_HWND(mainWindow, (UINT_PTR)ActiveMdiChild()));
            }
            return true;
        }
    }
    return false;
}
