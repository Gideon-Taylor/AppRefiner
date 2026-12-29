#pragma once

#include "Common.h"

// The "AppRefiner" menu on App Designer's own menu bar.
//
// AppRefiner owns the contents: it sends them with WM_COPYDATA, answers a query for which
// items are enabled each time the menu opens, and receives the ID of a clicked item.
//
// App Designer (MFC MDI) swaps in a different menu bar per editor type, so there is one
// popup that is moved to whichever bar is live. Everything here runs on the remote UI thread.
namespace AppMenu
{
    // Starts tracking the main window and tells AppRefiner to send the menu contents.
    // Called again with a new callback window when AppRefiner restarts.
    void Install(HWND mainWindow, HWND callbackWindow);

    // Takes the menu off the bar and destroys it.
    void Uninstall();

    // Offers a main-window message to the menu. Returns true when the message was ours, with
    // *result set; it must then not reach MFC, which would grey out our items.
    bool HandleMainWindowMessage(HWND mainWindow, UINT uMsg, WPARAM wParam, LPARAM lParam, LRESULT* result);
}
