#include "HookManager.h"
#include "MinimapOverlay.h"
#include "MinimapManager.h"
#include "ComboBoxButton.h"
#include "AppMenu.h"
#include "SqlProxyIpc.h"
#include "ProjectState.h"
#include <winver.h>  // For version info APIs (GetFileVersionInfo, etc.)

#pragma comment(lib, "version.lib")  // Link version.lib for file version APIs

// Global variables
HHOOK g_getMsgHook = NULL;
HHOOK g_keyboardHook = NULL;
HMODULE g_hModule = NULL;
bool g_enableAutoPairing = false;  // Flag to control auto-pairing feature
unsigned int g_enabledShortcuts = SHORTCUT_NONE;  // Bit field to control which shortcuts are enabled
HWND g_lastEditorHwnd = NULL;      // Track the last editor HWND that received SCN_CHARADDED
HMODULE g_dllSelfReference = NULL; // Self-reference to prevent DLL unloading
HWND g_callbackWindow = NULL;      // Store callback window for keyboard hook

// Clipboard tracking for paste detection
DWORD g_lastClipboardSequence = 0;
DWORD g_lastSeenClipboardSequence = 0;  // Track the last sequence we processed
bool g_hasUnprocessedCopy = false;      // Track if there's an unprocessed copy operation

// Per-thread open target buffer for Results list interception
const int OPEN_TARGET_BUFFER_SIZE = 0x100;  // 256 characters max
thread_local wchar_t g_openTargetBuffer[OPEN_TARGET_BUFFER_SIZE] = { 0 };

// Registry of subclasses installed by this DLL (see HookManager.h). Per-process,
// single-threaded (remote UI thread), so no locking is required.
static std::vector<SubclassEntry> g_installedSubclasses;

// Set once TearDownAndUnload has run in this process. After this, GetMsgHook drops
// every AR control message so a late subclass request cannot re-install a subclass
// after the self-reference has been freed.
static bool g_detached = false;

void RegisterSubclass(HWND hwnd, SUBCLASSPROC proc, UINT_PTR id) {
    for (const auto& e : g_installedSubclasses) {
        if (e.hwnd == hwnd && e.id == id) {
            return; // already recorded
        }
    }
    g_installedSubclasses.push_back({ hwnd, proc, id });
}

void UnregisterSubclass(HWND hwnd, UINT_PTR id) {
    for (auto it = g_installedSubclasses.begin(); it != g_installedSubclasses.end(); ++it) {
        if (it->hwnd == hwnd && it->id == id) {
            g_installedSubclasses.erase(it);
            return;
        }
    }
}

void RemoveAllSubclasses() {
    // Copy first: RemoveWindowSubclass triggers no reentrancy here, but a subclass
    // proc's WM_NCDESTROY path could call UnregisterSubclass; iterate a snapshot.
    std::vector<SubclassEntry> snapshot = g_installedSubclasses;
    for (const auto& e : snapshot) {
        if (e.hwnd && IsWindow(e.hwnd)) {
            RemoveWindowSubclass(e.hwnd, e.proc, e.id);
        }
    }
    g_installedSubclasses.clear();
}

std::vector<HWND> GetRegisteredSubclassWindows(UINT_PTR id) {
    std::vector<HWND> windows;
    for (const auto& e : g_installedSubclasses) {
        if (e.id == id) {
            windows.push_back(e.hwnd);
        }
    }
    return windows;
}

std::vector<HWND> GetRegisteredScintillaEditors() {
    return GetRegisteredSubclassWindows(SCINTILLA_SUBCLASS_ID);
}

void TearDownAndUnload() {
    g_detached = true;
    OutputDebugStringA("TearDownAndUnload: beginning hook DLL teardown\n");

    // 0. Stop SQL proxy session (closes pipe handles, fails pending work) before UI teardown.
    ArSqlProxy::Shutdown();
    ArProjectState::Shutdown();

    // 1. Disable minimaps on every registered Scintilla editor (destroys minimap child windows).
    for (HWND sci : GetRegisteredScintillaEditors()) {
        if (sci && IsWindow(sci)) {
            MinimapManager::DisableMinimap(sci);
        }
    }
    MinimapManager::UnregisterWindowClass();

    // 2. Destroy all combo buttons and unregister the combo-button window class.
    ComboBoxButton::CleanupAll();

    AppMenu::Uninstall();

    // 3. Remove every subclass this DLL installed (includes the main window subclass
    //    currently executing; removing a subclass from within its own proc is allowed).
    RemoveAllSubclasses();

    // 4. Release the self-reference pin taken in DllMain.
    if (g_dllSelfReference != NULL) {
        FreeLibrary(g_dllSelfReference);
        g_dllSelfReference = NULL;
        OutputDebugStringA("TearDownAndUnload: released DLL self-reference\n");
    }

    OutputDebugStringA("TearDownAndUnload: complete\n");
}

static void InvalidateMinimapForScintilla(HWND scintillaHwnd);

// ASCII identifier character test ([A-Za-z0-9_]). Deliberately not isalnum: that takes
// the C locale and is undefined for negative chars (UTF-8 continuation bytes).
static bool IsAsciiIdentChar(int c) {
    return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
}

// Reads the text on the current line that precedes currentPos, at most maxChars bytes,
// into buffer (which must hold maxChars + 1). Never reads across the line start.
// Returns the number of bytes read; *startsAtLineStart says whether buffer[0] is the
// first character of the line (false when the read was capped at maxChars).
static int GetLineTextBeforePos(HWND hwnd, int currentPos, char* buffer, int maxChars, bool* startsAtLineStart) {
    buffer[0] = '\0';
    *startsAtLineStart = true;
    if (currentPos <= 0) return 0;

    int line = (int)SendMessage(hwnd, SCI_LINEFROMPOSITION, currentPos, 0);
    int lineStart = (int)SendMessage(hwnd, SCI_POSITIONFROMLINE, line, 0);
    if (lineStart < 0 || lineStart > currentPos) return 0;

    int start = currentPos - maxChars;
    if (start <= lineStart) {
        start = lineStart;
    } else {
        *startsAtLineStart = false;
    }

    int length = currentPos - start;
    if (length <= 0) return 0;

    Sci_TextRange tr;
    tr.chrg.cpMin = start;
    tr.chrg.cpMax = currentPos;
    tr.lpstrText = buffer;
    SendMessage(hwnd, SCI_GETTEXTRANGE, 0, (LPARAM)&tr);
    buffer[length] = '\0';
    return length;
}

// Definition-reference keywords that take a definition name after the dot (Field.X,
// SQL.X, ...). MUST match the keys of IDataManager.DefinitionNameSource
// (AppRefiner/Database/IDataManager.cs), aliases included.
static const char* const g_definitionKeywords[] = {
    "Record", "Field", "Page", "Panel", "Component", "PanelGroup", "CompIntfc", "HTML",
    "Image", "StyleSheet", "SQL", "MenuName", "Message", "FileLayout", "Node", "Operation"
};

// True when text (length bytes, the line text before the cursor) ends in
// <keyword>.<ident> with at least one ident char, and the keyword is not itself
// preceded by an identifier char, '.', '&', '%' or ':'.
static bool EndsWithDefinitionReference(const char* text, int length, bool startsAtLineStart) {
    int i = length;
    while (i > 0 && IsAsciiIdentChar((unsigned char)text[i - 1])) i--;
    if (i == length) return false;           // no identifier chars after the dot
    if (i == 0 || text[i - 1] != '.') return false;

    int keywordEnd = i - 1;                  // index of the '.'
    int keywordStart = keywordEnd;
    while (keywordStart > 0 && IsAsciiIdentChar((unsigned char)text[keywordStart - 1])) keywordStart--;
    int keywordLength = keywordEnd - keywordStart;
    if (keywordLength <= 0) return false;

    if (keywordStart > 0) {
        char before = text[keywordStart - 1];
        if (before == '.' || before == '&' || before == '%' || before == ':') return false;
        // (an identifier char cannot precede keywordStart: the scan above consumed them all)
    } else if (!startsAtLineStart) {
        return false;                        // read was capped; can't see what precedes the keyword
    }

    for (const char* keyword : g_definitionKeywords) {
        if ((int)strlen(keyword) == keywordLength && _strnicmp(text + keywordStart, keyword, keywordLength) == 0) {
            return true;
        }
    }
    return false;
}

// True when text (the line text before the cursor) ends in "/*", optional whitespace,
// then "as " (case-insensitive), i.e. matches /\*\s*as $/i.
static bool EndsWithAnnotationStart(const char* text, int length) {
    if (length < 5) return false;            // shortest match is "/*as "
    if (text[length - 1] != ' ') return false;
    if (tolower((unsigned char)text[length - 3]) != 'a' || tolower((unsigned char)text[length - 2]) != 's') return false;

    int j = length - 4;                      // char before "as"
    while (j >= 0 && (text[j] == ' ' || text[j] == '\t')) j--;
    return j >= 1 && text[j] == '*' && text[j - 1] == '/';
}

// Function to handle Scintilla notifications
void HandleScintillaNotification(HWND hwnd, SCNotification* scn, HWND callbackWindow) {
    if (!scn || !hwnd || !IsWindow(hwnd)) return;
    
    try {
        char debugMsg[256];
        
        /* Check if we are deleting the entire document */
        if (scn->nmhdr.code == SCN_MODIFIED) {
            MinimapOverlay::InvalidateCache();

            // Notify AppRefiner that document content changed so it can invalidate its
            // per-editor content/parse caches. Posted (async, tiny) — the receiver just
            // flips a dirty flag. Covers both user typing and AppRefiner's own remote
            // edits, since the subclassed parent sees every WM_NOTIFY.
            if (scn->modificationType & (SC_MOD_INSERTTEXT | SC_MOD_DELETETEXT)) {
                if (callbackWindow && IsWindow(callbackWindow)) {
                    PostMessage(callbackWindow, WM_AR_DOC_MODIFIED, (WPARAM)AR_PACK_HWND(hwnd, 0), 0);
                }
            }

            if (scn->modificationType == (SC_MOD_BEFOREDELETE | SC_PERFORMED_USER)) {
				sprintf_s(debugMsg, "SCN_MODIFIED: SC_MOD_BEFOREDELETE detected\n");
				OutputDebugStringA(debugMsg);
                /* Get document length */
                int docLength = SendMessage(scn->nmhdr.hwndFrom, SCI_GETLENGTH, 0, 0);
				sprintf_s(debugMsg, "Document length: %d\n", docLength);
				OutputDebugStringA(debugMsg);

				sprintf_s(debugMsg, "Delete length: %p, position: %p\n", scn->length, scn->position);
				OutputDebugStringA(debugMsg);
                /* are we about to delete the entire thing (ie, position == 0 and length == doc length */
                if (scn->position == 0 && scn->length == docLength) {
                    // Notify the callback window about the deletion
					sprintf_s(debugMsg, "Sending WM_AR_BEFORE_DELETE_ALL message to callback window: %p\n", callbackWindow);
                    SendMessage(callbackWindow, WM_AR_BEFORE_DELETE_ALL, (WPARAM)AR_PACK_HWND(hwnd, 0), (LPARAM)docLength);
                }
            }

        }

        if (scn->nmhdr.code == SCN_MARGINCLICK) {
			// Check if the margin clicked is the one we are interested in
            sprintf_s(debugMsg, "Margin Click: %d Position:%p\n", scn->margin, scn->position); 
			if (scn->margin == 2) {
				// Notify EditorManager about the margin click event
                // Send the app package suggest message with current position as wParam
                SendMessage(callbackWindow, WM_AR_FOLD_MARGIN_CLICK, scn->position, (LPARAM)AR_PACK_HWND(hwnd, 0));
			}
        }

        // Handle paste operations specifically
        if (scn->nmhdr.code == SCN_MODIFIED &&
            /* only trigger for > 3 characters so that normal typing and pressing enter don't trigger */
            (scn->modificationType & SC_MOD_INSERTCHECK) && scn->length > 3) {
                sprintf_s(debugMsg, "Detected Insert Check: length=%d, position=%d\n", scn->length, scn->position);
                OutputDebugStringA(debugMsg);

                /* Get current document length */
				int docLength = SendMessage(scn->nmhdr.hwndFrom, SCI_GETLENGTH, 0, 0);
                sprintf_s(debugMsg, "Current doc length: length=%d\n", docLength);
                OutputDebugStringA(debugMsg);

                /* only send if document has content in it right now. this stops "save" from triggering when App Designer inserts the formatted content. */
                if (docLength > 0) {
                    sprintf_s(debugMsg, "Sending Insert Check to callback...\n");
                    OutputDebugStringA(debugMsg);

                    /* allocate size_t[3] on the stack */
					size_t insertCheckData[3] = { scn->position, scn->length, (size_t)scn->text }; // wParam = position, lParam = length, reserved for future use

                    SendMessage(callbackWindow, WM_AR_INSERT_CHECK, (WPARAM) &insertCheckData, (LPARAM)AR_PACK_HWND(hwnd, 0));
				} 
                
        }

        // Handle typing events for EditorManager
        if (scn->nmhdr.code == SCN_CHARADDED ||
            (scn->nmhdr.code == SCN_MODIFIED &&
             ((scn->modificationType & SC_MOD_INSERTTEXT) ||
              (scn->modificationType & SC_MOD_DELETETEXT)))) {

            // Check if this is a backspace-specific deletion
            bool isBackspace = (scn->nmhdr.code == SCN_MODIFIED) &&
                              (scn->modificationType & SC_MOD_DELETETEXT) &&
                              (scn->modificationType & SC_PERFORMED_USER) &&
                              (scn->length == 1);  // Single character deletion

            if (isBackspace) {
                // Handle backspace-specific logic with shorter debounce
                EditorManager::HandleBackspaceDeletion(hwnd, callbackWindow);
            }

            // Always notify about general text change event (typing pause)
            EditorManager::HandleTextChangeEvent(hwnd, callbackWindow);
        }
        
        if (scn->nmhdr.code == SCN_CHARADDED) {
            // Check if this is a different editor HWND
            if (g_lastEditorHwnd != hwnd) {
                // Reset the auto-pair tracker when switching between editors
                g_autoPairTracker.reset();
                // Update the last editor HWND
                g_lastEditorHwnd = hwnd;
            }
            
            // Check for colon character to trigger app package auto-suggest
            if (scn->ch == ':' && callbackWindow && IsWindow(callbackWindow)) {
                // Get the current position
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);

                // Debug: Get autocompletion settings
                bool autoHide = SendMessage(hwnd, SCI_AUTOCGETAUTOHIDE, 0, 0) != 0;
                int separator = SendMessage(hwnd, SCI_AUTOCGETSEPARATOR, 0, 0);
                char debugMsg[256];
                sprintf_s(debugMsg, "Autocompletion settings - AutoHide: %s, Separator: '%c' (%d)\n",
                          autoHide ? "true" : "false", (char)separator, separator);
                OutputDebugStringA(debugMsg);

                // Post (not Send): may run SQL via AppRefiner's SAM proxy, which needs this
                // UI thread free to process WM_AR_SQLPROXY_PUMP. SendMessage would deadlock.
                PostMessage(callbackWindow, WM_AR_APP_PACKAGE_SUGGEST, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, 0));
            }

            // Check for ampersand character to trigger variable auto-suggest
            if (scn->ch == '&' && callbackWindow && IsWindow(callbackWindow)) {
                // Get the current position
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);

                // Check what character comes after the & to avoid triggering when adding & to existing variable names
                // Only trigger autocomplete if followed by whitespace, symbol, or end of document
                int nextCharValue = SendMessage(hwnd, SCI_GETCHARAT, currentPos, 0);

                // Check if next character is whitespace, common symbol, or end of document
                // This handles the case where user is prefixing an existing identifier (e.g., changing "x" to "&x")
                bool shouldTriggerAutocomplete = (nextCharValue <= 0) ||  // End of document or invalid
                                                nextCharValue == ' ' ||   // Space
                                                nextCharValue == '\t' ||  // Tab
                                                nextCharValue == '\r' ||  // Carriage return
                                                nextCharValue == '\n' ||  // Line feed
                                                nextCharValue == '(' ||   // Common symbols
                                                nextCharValue == ')' ||
                                                nextCharValue == '{' ||
                                                nextCharValue == '}' ||
                                                nextCharValue == '[' ||
                                                nextCharValue == ']' ||
                                                nextCharValue == ';' ||
                                                nextCharValue == ',' ||
                                                nextCharValue == '=' ||
                                                nextCharValue == '+' ||
                                                nextCharValue == '-' ||
                                                nextCharValue == '*' ||
                                                nextCharValue == '/' ||
                                                nextCharValue == '<' ||
                                                nextCharValue == '>' ||
                                                nextCharValue == '|' ||
                                                nextCharValue == '"' ||
                                                nextCharValue == '&';

                if (shouldTriggerAutocomplete) {
                    // Next character is whitespace, symbol, or we're at end of document - show autocomplete
                    char debugMsg[256];
                    sprintf_s(debugMsg, "Ampersand detected, triggering variable suggestions at position %d (next char code: %d)\n",
                             currentPos, nextCharValue);
                    OutputDebugStringA(debugMsg);

                    // Post (not Send): handler may hit type resolution / SQL proxy.
                    PostMessage(callbackWindow, WM_AR_VARIABLE_SUGGEST, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, 0));
                } else {
                    // User is adding & to an existing identifier, don't trigger autocomplete
                    char debugMsg[256];
                    sprintf_s(debugMsg, "Ampersand detected but followed by non-symbol character (code: %d), skipping autocomplete\n", nextCharValue);
                    OutputDebugStringA(debugMsg);
                }
            }
            
            // Verify the window is still valid before proceeding
            if (IsWindow(hwnd)) {
                // Handle auto-pairing first
                HandleAutoPairing(hwnd, scn);

                // Verify window is still valid
                if (IsWindow(hwnd)) {
                    // Then handle auto-indentation
                    HandlePeopleCodeAutoIndentation(hwnd, scn);
                }
            }

            // Check for opening parenthesis to handle auto-pairing and create shorthand
            if (scn->ch == '(' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);
                bool isShorthand = false;

                // First check if this was preceded by "create" to handle create shorthand
                const char* createKeyword = "create";
                int keywordLength = 6; // "create" length

                // Check if we have enough characters before the current position
                if (currentPos >= keywordLength) {
                    // Get the characters before the current position
                    char buffer[7] = { 0 }; // "create" + null terminator
                    Sci_TextRange tr;
                    tr.chrg.cpMin = currentPos - keywordLength - 1;
                    tr.chrg.cpMax = currentPos - 1; // -1 because current position is after the '('
                    tr.lpstrText = buffer;

                    SendMessage(hwnd, SCI_GETTEXTRANGE, 0, (LPARAM)&tr);

                    // Convert to lowercase for case-insensitive comparison
                    for (int i = 0; i < keywordLength; i++) {
                        buffer[i] = tolower(buffer[i]);
                    }

                    // Check if the text matches "create"
                    if (strcmp(buffer, createKeyword) == 0) {
                        char debugMsg[100];
                        sprintf_s(debugMsg, "Detected 'create(' pattern at position %d\n", currentPos);
                        OutputDebugStringA(debugMsg);

                        // If auto-pairing is disabled, insert the closing parenthesis
                        if (!g_enableAutoPairing) {
                            // Insert closing parenthesis at current position
                            SendMessage(hwnd, SCI_INSERTTEXT, currentPos, (LPARAM)")");
                            sprintf_s(debugMsg, "Auto-pairing disabled: inserted closing ')' for create( at position %d\n", currentPos);
                            OutputDebugStringA(debugMsg);
                        }

                        // Send the create shorthand message with auto-pairing status as wParam
                        // and current position as lParam
                        SendMessage(callbackWindow, WM_AR_CREATE_SHORTHAND, (WPARAM)AR_PACK_HWND(hwnd, g_enableAutoPairing), (LPARAM)currentPos);
                        isShorthand = true;
                    }
                }

                // Check for MsgBox shorthand detection (only if not already a shorthand)
                if (!isShorthand) {
                    const char* msgboxKeyword = "msgbox";
                    int msgboxKeywordLength = 6; // "msgbox" length

                    // Check if we have enough characters before the current position
                    if (currentPos >= msgboxKeywordLength) {
                        // Get the characters before the current position
                        char msgboxBuffer[7] = { 0 }; // "msgbox" + null terminator
                        Sci_TextRange msgboxTr;
                        msgboxTr.chrg.cpMin = currentPos - msgboxKeywordLength - 1;
                        msgboxTr.chrg.cpMax = currentPos - 1; // -1 because current position is after the '('
                        msgboxTr.lpstrText = msgboxBuffer;

                        SendMessage(hwnd, SCI_GETTEXTRANGE, 0, (LPARAM)&msgboxTr);

                        // Convert to lowercase for case-insensitive comparison
                        for (int i = 0; i < msgboxKeywordLength; i++) {
                            msgboxBuffer[i] = tolower(msgboxBuffer[i]);
                        }

                        // Check if the text matches "msgbox"
                        if (strcmp(msgboxBuffer, msgboxKeyword) == 0) {
                            char debugMsg[100];
                            sprintf_s(debugMsg, "Detected 'MsgBox(' pattern at position %d\n", currentPos);
                            OutputDebugStringA(debugMsg);

                            // If auto-pairing is disabled, insert the closing parenthesis
                            if (!g_enableAutoPairing) {
                                // Insert closing parenthesis at current position
                                SendMessage(hwnd, SCI_INSERTTEXT, currentPos, (LPARAM)")");
                                sprintf_s(debugMsg, "Auto-pairing disabled: inserted closing ')' for MsgBox( at position %d\n", currentPos);
                                OutputDebugStringA(debugMsg);
                            }

                            // Send the MsgBox shorthand message with auto-pairing status as wParam
                            // and current position as lParam
                            SendMessage(callbackWindow, WM_AR_MSGBOX_SHORTHAND, (WPARAM)AR_PACK_HWND(hwnd, g_enableAutoPairing), (LPARAM)currentPos);
                            isShorthand = true;
                        }
                    }
                }

                // If not a shorthand, post function call tip (may resolve types via SQL proxy).
                if (!isShorthand) {
                    PostMessage(callbackWindow, WM_AR_FUNCTION_CALL_TIP, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, '('));
                }
            }

            // Check for closing parenthesis for function call tips
            if (scn->ch == ')' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);
                PostMessage(callbackWindow, WM_AR_FUNCTION_CALL_TIP, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, ')'));
            }

            // Check for comma for function call tips (parameter navigation)
            if (scn->ch == ',' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);
                PostMessage(callbackWindow, WM_AR_FUNCTION_CALL_TIP, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, ','));
            }

            // Check for dot character to trigger object member suggestions
            if (scn->ch == '.' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);

                // Check next character to avoid triggering when adding '.' mid-identifier
                int nextCharValue = SendMessage(hwnd, SCI_GETCHARAT, currentPos, 0);

                // Check if next character is whitespace, common symbol, or end of document
                bool shouldTriggerAutocomplete = (nextCharValue <= 0) ||  // End of document or invalid
                    nextCharValue == ' ' ||   // Space
                    nextCharValue == '\t' ||  // Tab
                    nextCharValue == '\r' ||  // Carriage return
                    nextCharValue == '\n' ||  // Newline
                    nextCharValue == '(' ||   // Opening parenthesis
                    nextCharValue == ')' ||   // Closing parenthesis
                    nextCharValue == '[' ||   // Opening bracket
                    nextCharValue == ']' ||   // Closing bracket
                    nextCharValue == ',' ||   // Comma
                    nextCharValue == ';' ||   // Semicolon
                    nextCharValue == '=' ||   // Equals
                    nextCharValue == '&' ||   // Ampersand
                    nextCharValue == '.' ||   // Dot (chained member access)
					nextCharValue == '}' ||   // closing interpolation brace
					nextCharValue == '"' ||   // Double quote (could be the end of an interpolated string)
                    nextCharValue == '%';     // Percent

                if (shouldTriggerAutocomplete) {
                    // Post (not Send): member resolve often hits the SQL proxy.
                    PostMessage(callbackWindow, WM_AR_OBJECT_MEMBERS, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, 0));
                }
            }

            // Identifier character after <keyword>. (Field.E, SQL.X, ...) triggers definition-name
            // suggestions. Fires on every identifier char typed; AppRefiner decides whether to
            // re-query and does the real context checks (strings, comments).
            if (IsAsciiIdentChar(scn->ch) && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);
                char lineText[65] = { 0 };
                bool startsAtLineStart = true;
                int lineTextLength = GetLineTextBeforePos(hwnd, currentPos, lineText, 64, &startsAtLineStart);

                if (EndsWithDefinitionReference(lineText, lineTextLength, startsAtLineStart)) {
                    sprintf_s(debugMsg, "Definition reference detected, triggering definition-name suggestions at position %d\n", currentPos);
                    OutputDebugStringA(debugMsg);

                    // Post (not Send): the handler queries the database (possibly via the SQL proxy).
                    PostMessage(callbackWindow, WM_AR_DEFINITION_SUGGEST, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, 0));
                }
            }

            // Space after "/* as" triggers annotation-type suggestions.
            if (scn->ch == ' ' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);
                char lineText[65] = { 0 };
                bool startsAtLineStart = true;
                int lineTextLength = GetLineTextBeforePos(hwnd, currentPos, lineText, 64, &startsAtLineStart);

                if (EndsWithAnnotationStart(lineText, lineTextLength)) {
                    sprintf_s(debugMsg, "Annotation start detected, triggering annotation-type suggestions at position %d\n", currentPos);
                    OutputDebugStringA(debugMsg);

                    PostMessage(callbackWindow, WM_AR_ANNOTATION_SUGGEST, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, 0));
                }
            }

            // Check for percent character to trigger system variable suggestions
            if (scn->ch == '%' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);

                // Check next character to avoid triggering when adding '%' mid-identifier
                int nextCharValue = SendMessage(hwnd, SCI_GETCHARAT, currentPos, 0);

                // Check if next character is whitespace, common symbol, or end of document
                bool shouldTriggerAutocomplete = (nextCharValue <= 0) ||  // End of document or invalid
                    nextCharValue == ' ' ||   // Space
                    nextCharValue == '\t' ||  // Tab
                    nextCharValue == '\r' ||  // Carriage return
                    nextCharValue == '\n' ||  // Newline
                    nextCharValue == '(' ||   // Opening parenthesis
                    nextCharValue == ')' ||   // Closing parenthesis
                    nextCharValue == '[' ||   // Opening bracket
                    nextCharValue == ']' ||   // Closing bracket
                    nextCharValue == ',' ||   // Comma
                    nextCharValue == ';' ||   // Semicolon
                    nextCharValue == '=' ||   // Equals
                    nextCharValue == '&' ||   // Ampersand
                    nextCharValue == '.' ||   // Dot
                    nextCharValue == '%';     // Percent

                if (shouldTriggerAutocomplete) {
                    PostMessage(callbackWindow, WM_AR_SYSTEM_VARIABLE_SUGGEST, (WPARAM)currentPos, (LPARAM)AR_PACK_HWND(hwnd, 0));
                }
            }

            // Check for += shorthand
            if (scn->ch == '=' && callbackWindow && IsWindow(callbackWindow)) {
                int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0); // Position after '='

                // currentPos is 0-indexed. We need at least two characters for "+="
                // If currentPos is 1 (meaning '=' is at index 0), currentPos - 2 is invalid.
                // If currentPos is 2 (meaning '=' is at index 1), currentPos - 2 is 0 (valid for '+').
                if (currentPos >= 2) { 
                    char charBeforeEquals = (char)SendMessage(hwnd, SCI_GETCHARAT, currentPos - 2, 0); // Get char at pos of expected '+'

                    /* Support += -= and |= */
                    if (charBeforeEquals == '+' || charBeforeEquals == '-' || charBeforeEquals == '|') {
                        char debugMsg[100];
                        sprintf_s(debugMsg, "Detected '+=' pattern at position %d (char: '%c')\n", currentPos, scn->ch);
                        OutputDebugStringA(debugMsg);

                        // Send the concat shorthand message
                        // WM_AR_CONCAT_SHORTHAND would need to be defined in Common.h or similar
                        SendMessage(callbackWindow, WM_AR_CONCAT_SHORTHAND, (WPARAM)AR_PACK_HWND(hwnd, charBeforeEquals), (LPARAM)currentPos);
                    }
                }
            }

        }
        else if (scn->nmhdr.code == SCN_DWELLSTART) {
            if (callbackWindow && IsWindow(callbackWindow)) {
                // Get the Scintilla editor handle
                HWND scintillaHwnd = scn->nmhdr.hwndFrom;
                
                // Get the line number from the position
                int line = -1;
                if (scintillaHwnd && IsWindow(scintillaHwnd)) {
                    // Use Scintilla message to get line from position
                    line = SendMessage(scintillaHwnd, SCI_LINEFROMPOSITION, scn->position, 0);
                    // Line is 0-based from Scintilla, convert to 1-based for our API
                    line++;
                }
                
                // Post (not Send): tooltip path often queries catalog SQL via the SAM proxy.
                // SendMessage would hold this UI thread while the proxy waits for PUMP → deadlock.
                PostMessage(callbackWindow, WM_SCN_DWELL_START, (WPARAM)scn->position, (LPARAM)AR_PACK_HWND(hwnd, line));
            }
        } 
        else if (scn->nmhdr.code == SCN_DWELLEND) {
            if (callbackWindow && IsWindow(callbackWindow)) {
                PostMessage(callbackWindow, WM_SCN_DWELL_END, (WPARAM)scn->position, (LPARAM)AR_PACK_HWND(hwnd, 0));
            }
        }
        else if (scn->nmhdr.code == SCN_SAVEPOINTREACHED) {
            if (callbackWindow && IsWindow(callbackWindow)) {
                SendMessage(callbackWindow, WM_SCN_SAVEPOINT_REACHED, (WPARAM)AR_PACK_HWND(hwnd, 0), (LPARAM)0);
            }
        }
        else if (scn->nmhdr.code == SCN_USERLISTSELECTION) {
            if (callbackWindow && IsWindow(callbackWindow)) {
                // Output debug info
                char debugMsg[256];
				sprintf_s(debugMsg, "User list selection: %s\n", scn->text ? scn->text : "NULL");
				OutputDebugStringA(debugMsg);

                // Check if this is an app package completion (listType == 1)
                if (scn->listType == 1 && hwnd && IsWindow(hwnd)) {
                    // Get the current position
                    int currentPos = SendMessage(hwnd, SCI_GETCURRENTPOS, 0, 0);

                    // Get the position where the autocompletion list was opened
                    int startPos = SendMessage(hwnd, SCI_AUTOCPOSSTART, 0, 0);

                    // If we found position to select (should be valid if we're handling a selection)
                    if (startPos >= 0 && startPos < currentPos) {
                        // Select the text that will be replaced
                        SendMessage(hwnd, SCI_SETSEL, startPos, currentPos);

                        char debugMsg[100];
                        sprintf_s(debugMsg, "App package completion: selecting from pos %d to %d\n", startPos, currentPos);
                        OutputDebugStringA(debugMsg);
                    }
                }

                // Forward the user list selection to the callback window
                SendMessage(callbackWindow, WM_SCN_USERLIST_SELECTION, (WPARAM)AR_PACK_HWND(hwnd, scn->listType), (LPARAM)scn->text);
            }
        }
        else if (scn->nmhdr.code == SCN_AUTOCSELECTION) {
            if (callbackWindow && IsWindow(callbackWindow)) {
                // Output debug info
                char debugMsg[256];
                sprintf_s(debugMsg, "Autocomplete selection: %s\n", scn->text ? scn->text : "NULL");
                OutputDebugStringA(debugMsg);

                // Forward the autocomplete selection to the callback window
                // Note: scn->text contains the selected item text
                // scn->position is the start position of the word being completed;
                // the callback uses it to remove the typed prefix without rescanning the document
                SendMessage(callbackWindow, WM_SCN_AUTOCSELECTION, (WPARAM)AR_PACK_HWND(hwnd, scn->position), (LPARAM)scn->text);
            }
        }
        else if (scn->nmhdr.code == SCN_AUTOCCOMPLETED) {
            if (callbackWindow && IsWindow(callbackWindow)) {
                // Output debug info
                OutputDebugStringA("Autocomplete completed\n");

                // Forward the autocomplete completed notification to the callback window
                SendMessage(callbackWindow, WM_SCN_AUTOCCOMPLETED, (WPARAM)AR_PACK_HWND(hwnd, 0), (LPARAM)0);
            }
        }

        // Handle cursor position changes (SCN_UPDATEUI with SC_UPDATE_SELECTION)
        if (scn->nmhdr.code == SCN_UPDATEUI) {
            // Check if the update is related to selection/cursor position
            if (scn->updated & SC_UPDATE_SELECTION) {
                // Notify EditorManager about cursor position change event
                EditorManager::HandleCursorPositionChangeEvent(hwnd, callbackWindow);
            }
            InvalidateMinimapForScintilla(hwnd);
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in HandleScintillaNotification: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in HandleScintillaNotification");
    }
}

// Global variables for minimap drag state (needed by MinimapManager)
HWND g_minimapDragHwnd = NULL;
bool g_isMinimapDragging = false;

static void InvalidateMinimapForScintilla(HWND scintillaHwnd) {
    if (!scintillaHwnd) {
        return;
    }

    HWND minimapHwnd = MinimapManager::GetMinimapWindow(scintillaHwnd);
    if (minimapHwnd && IsWindow(minimapHwnd)) {
        InvalidateRect(minimapHwnd, NULL, FALSE);
    }
}

// Minimap window procedure - used by MinimapManager
LRESULT CALLBACK MinimapWindowProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam) {
    // Note: Cleanup is now handled by MinimapManager::DisableMinimap()
    if (uMsg == WM_NCDESTROY) {
        return DefWindowProc(hWnd, uMsg, wParam, lParam);
    }

    HWND scintillaHwnd = (HWND)GetWindowLongPtr(hWnd, GWLP_USERDATA);
    if (uMsg == WM_ERASEBKGND) {
        return 1;
    }
    if (uMsg == WM_PAINT) {
        MinimapOverlay::HandlePaint(hWnd, scintillaHwnd, wParam, lParam);
        return 0;
    }
    if (uMsg == WM_MOUSEWHEEL) {
        if (scintillaHwnd && IsWindow(scintillaHwnd)) {
            POINT pt;
            GetCursorPos(&pt);
            LPARAM wheelPos = MAKELPARAM(pt.x, pt.y);
            return SendMessage(scintillaHwnd, WM_MOUSEWHEEL, wParam, wheelPos);
        }
        return 0;
    }
    if (uMsg == WM_LBUTTONDOWN) {
        SetCapture(hWnd);
        g_minimapDragHwnd = hWnd;
        g_isMinimapDragging = true;
        return MinimapOverlay::HandleLeftButtonDown(hWnd, scintillaHwnd, wParam, lParam);
    }
    if (uMsg == WM_LBUTTONUP) {
        if (g_isMinimapDragging && g_minimapDragHwnd == hWnd) {
            g_isMinimapDragging = false;
            g_minimapDragHwnd = NULL;
            ReleaseCapture();
        }
        return 0;
    }
    if (uMsg == WM_MOUSEMOVE) {
        if (g_isMinimapDragging && g_minimapDragHwnd == hWnd) {
            MinimapOverlay::HandleLeftButtonDown(hWnd, scintillaHwnd, wParam, lParam);
        }
        MinimapOverlay::HandleMouseMove(hWnd, wParam, lParam);
    } else if (uMsg == WM_MOUSELEAVE) {
        MinimapOverlay::HandleMouseLeave(hWnd, wParam, lParam);
    }

    return DefWindowProc(hWnd, uMsg, wParam, lParam);
}

// Layout minimap if enabled (called on resize and after toggle)
// Non-static so MinimapManager can call it
void LayoutMinimapIfEnabled(HWND parentHwnd) {
    if (!parentHwnd) {
        return;
    }

    HWND scintillaHwnd = FindWindowExA(parentHwnd, NULL, "Scintilla", NULL);
    if (!scintillaHwnd || !IsWindow(scintillaHwnd)) {
        return;
    }

    // Only layout if minimap is enabled
    if (MinimapManager::IsMinimapEnabled(scintillaHwnd)) {
        HWND minimapHwnd = MinimapManager::GetMinimapWindow(scintillaHwnd);
        if (minimapHwnd && IsWindow(minimapHwnd)) {
            RECT parentRect;
            GetClientRect(parentHwnd, &parentRect);
            int parentWidth = parentRect.right;
            int parentHeight = parentRect.bottom;
            int minimapWidth = MinimapOverlay::GetWidth();
            int editorWidth = parentWidth - minimapWidth;
            if (editorWidth < 1) editorWidth = 1;

            SetWindowPos(scintillaHwnd, NULL, 0, 0, editorWidth, parentHeight, SWP_NOZORDER | SWP_NOACTIVATE);
            SetWindowPos(minimapHwnd, NULL, editorWidth, 0, minimapWidth, parentHeight, SWP_NOZORDER | SWP_NOACTIVATE);
        }
    } else {
        // Minimap disabled - ensure editor is full width
        RECT parentRect;
        GetClientRect(parentHwnd, &parentRect);
        SetWindowPos(scintillaHwnd, NULL, 0, 0, parentRect.right, parentRect.bottom, SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

// Subclass procedure for handling window messages
LRESULT CALLBACK SubclassProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR dwRefData) {
    try {
        // Handle WM_NCDESTROY message to remove subclassing and release references
        if (uMsg == WM_NCDESTROY) {
            OutputDebugStringA("Window being destroyed, removing subclass");
            UnregisterSubclass(hWnd, SUBCLASS_ID);
            RemoveWindowSubclass(hWnd, SubclassProc, SUBCLASS_ID);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }
        
        // Get the callback window from dwRefData
        HWND callbackWindow = (HWND)dwRefData;

        if (uMsg == WM_SIZE) {
            LayoutMinimapIfEnabled(hWnd);
        }

        // Check for WM_NOTIFY messages
        if (uMsg == WM_NOTIFY) {
            // Get the NMHDR structure
            NMHDR* nmhdr = (NMHDR*)lParam;
            if (!nmhdr) {
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }
            
            // Validate hwndFrom
            if (!nmhdr->hwndFrom || !IsWindow(nmhdr->hwndFrom)) {
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            // Check if this is a Scintilla control
            char className[256] = { 0 };
            if (GetClassNameA(nmhdr->hwndFrom, className, sizeof(className)) > 0) {
                // Check if it's a Scintilla control (class name starts with "Scintilla")
                if (strncmp(className, "Scintilla", 9) == 0) {
                    // It's a Scintilla control, so we can treat lParam as SCNotification
                    SCNotification* scn = (SCNotification*)lParam;                    

                    // Process the Scintilla notification with the callback window
                    HandleScintillaNotification(nmhdr->hwndFrom, scn, callbackWindow);
                }
            }
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in SubclassProc: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in SubclassProc");
    }

    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
}

// Scintilla editor subclass procedure for handling escape key and key combinations
LRESULT CALLBACK ScintillaSubclassProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR dwRefData) {
    try {
        // Handle WM_NCDESTROY message to remove subclassing
        if (uMsg == WM_NCDESTROY) {
            UnregisterSubclass(hWnd, SCINTILLA_SUBCLASS_ID);
            RemoveWindowSubclass(hWnd, ScintillaSubclassProc, SCINTILLA_SUBCLASS_ID);

            // Tell AppRefiner this editor is gone. The out-of-process WinEvent destroy
            // notification is not reliably delivered for editor closes, so this in-process
            // signal is the authoritative eviction trigger. Posted (not sent) so window
            // destruction is never blocked on the receiver.
            HWND callbackWindow = (HWND)dwRefData;
            if (callbackWindow && IsWindow(callbackWindow)) {
                PostMessage(callbackWindow, WM_AR_EDITOR_DESTROYED, (WPARAM)AR_PACK_HWND(hWnd, 0), 0);
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        // Handle WM_ERASEBKGND to prevent flicker in minimap area
        if (uMsg == WM_ERASEBKGND) {
            // Fall through to default processing
        }

        // Handle WM_PAINT to draw minimap-style overlay on right side
        if (uMsg == WM_PAINT) {
            // Let Scintilla paint first
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (uMsg == WM_VSCROLL || uMsg == WM_MOUSEWHEEL || uMsg == WM_HSCROLL) {
            LRESULT result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            InvalidateMinimapForScintilla(hWnd);
            return result;
        }

        // Handle WM_LBUTTONDOWN to detect clicks in minimap overlay
        if (uMsg == WM_LBUTTONDOWN) {
            // Fall through to default processing
        }

        if (uMsg == WM_SIZE) {
            HWND parentHwnd = GetParent(hWnd);
            LayoutMinimapIfEnabled(parentHwnd);
        }

        // Get the callback window from dwRefData
        HWND callbackWindow = (HWND)dwRefData;

        // Handle escape key on WM_KEYUP to dismiss UserList and CallTips
        if (uMsg == WM_KEYUP && wParam == VK_ESCAPE) {
            // Check if autocomplete or call tip is active
            LRESULT autoActive = SendMessage(hWnd, SCI_AUTOCACTIVE, 0, 0);
            LRESULT callTipActive = SendMessage(hWnd, SCI_CALLTIPACTIVE, 0, 0);

            if (autoActive || callTipActive) {
                // Cancel both if active (handles edge case of both being active)
                if (autoActive) {
                    SendMessage(hWnd, SCI_AUTOCCANCEL, 0, 0);
                }
                if (callTipActive) {
                    SendMessage(hWnd, SCI_CALLTIPCANCEL, 0, 0);
                }

                // Return 0 to prevent Esc from propagating
                return 0;
            }
        }

        // Handle key combinations with modifier keys on WM_KEYUP
        if ((uMsg == WM_KEYUP || uMsg == WM_SYSKEYUP) && callbackWindow && IsWindow(callbackWindow)) {
            // Check for modifier keys
            bool hasCtrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool hasShift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
            bool hasAlt = (GetKeyState(VK_MENU) & 0x8000) != 0;
            
            // Only forward if at least one modifier key is pressed
            if (hasCtrl || hasShift || hasAlt) {
                // Pack modifier flags into high word of wParam, virtual key code in low word
                WPARAM modifierFlags = 0;
                if (hasCtrl) modifierFlags |= 0x10000;  // Ctrl = bit 16
                if (hasShift) modifierFlags |= 0x20000; // Shift = bit 17
                if (hasAlt) modifierFlags |= 0x40000;   // Alt = bit 18
                
                WPARAM combinedParam = modifierFlags | (wParam & 0xFFFF);
                
                // Forward the key combination to C# application
                SendMessage(callbackWindow, WM_AR_KEY_COMBINATION, combinedParam, 0);
            }
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in ScintillaSubclassProc: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in ScintillaSubclassProc");
    }

    // Call default subclass procedure for all other messages
    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
}

// Main window subclass procedure for handling keyboard shortcuts
// Signed-in operator ID, copied out of pssys for WM_AR_GET_OPRID. Hook-owned so AppRefiner can
// read it with ReadProcessMemory after SendMessage returns.
static wchar_t g_opridBuffer[OPRID_BUFFER_CHARS];

// pssys.dll's UpmGetUserId (exported by name in 8.60-8.62): returns the current session's user
// ID from a static buffer inside pssys (overwritten on every call), or "" with no session.
// Must run on App Designer's UI thread.
using PFN_UpmGetUserId = wchar_t* (*)();

// Kept free of C++ objects so the SEH guard is allowed here.
static const wchar_t* CallUpmGetUserId(PFN_UpmGetUserId fn) {
    __try {
        return fn();
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

static LRESULT HandleGetOprid() {
    g_opridBuffer[0] = L'\0';

    HMODULE sys = GetModuleHandleW(L"pssys.dll");
    if (!sys) {
        OutputDebugStringA("GetOprid: pssys.dll not loaded\n");
        return 0;
    }
    auto fn = reinterpret_cast<PFN_UpmGetUserId>(GetProcAddress(sys, "?UpmGetUserId@@YAPEA_WXZ"));
    if (!fn) {
        OutputDebugStringA("GetOprid: UpmGetUserId export not found\n");
        return 0;
    }

    const wchar_t* id = CallUpmGetUserId(fn);
    if (!id) {
        OutputDebugStringA("GetOprid: UpmGetUserId returned null or faulted\n");
        return 0;
    }
    // Copy straight away: the pssys buffer is shared. Truncates safely past 31 chars.
    wcsncpy_s(g_opridBuffer, id, _TRUNCATE);
    if (g_opridBuffer[0] == L'\0') {
        return 0; // no signed-in session yet
    }
    return reinterpret_cast<LRESULT>(g_opridBuffer);
}

LRESULT CALLBACK MainWindowSubclassProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR dwRefData) {
    try {
        // App Designer is closing normally - a crash or a kill never destroys the window through
        // its procedure. Tell AppRefiner, so project recovery doesn't take the exit for a crash
        // (pside's exit code can't tell: it returns 3 from a normal close, hook or not - verified on 8.61).
        if (uMsg == WM_DESTROY) {
            HWND callback = reinterpret_cast<HWND>(dwRefData);
            if (callback && IsWindow(callback))
                PostMessage(callback, WM_AR_APP_CLOSED, static_cast<WPARAM>(GetCurrentProcessId()), reinterpret_cast<LPARAM>(hWnd));
        }

        // Handle WM_NCDESTROY message to remove subclassing
        if (uMsg == WM_NCDESTROY) {
            UnregisterSubclass(hWnd, MAIN_WINDOW_SUBCLASS_ID);
            RemoveWindowSubclass(hWnd, MainWindowSubclassProc, MAIN_WINDOW_SUBCLASS_ID);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        // Handle detach/unload request from AppRefiner (sent on AppRefiner close)
        if (uMsg == WM_AR_DETACH) {
            OutputDebugStringA("MainWindowSubclassProc: WM_AR_DETACH received\n");
            if (ArProjectState::IsOperationRunning()) {
                // An Insert/Open call is further up this stack (its dialog is pumping
                // messages); unloading now would return into freed code. Stay loaded.
                OutputDebugStringA("MainWindowSubclassProc: detach refused, project operation running\n");
                return 0;
            }
            TearDownAndUnload();
            return 1; // handled; do not call DefSubclassProc (this proc was just removed)
        }

        LRESULT menuResult = 0;
        if (AppMenu::HandleMainWindowMessage(hWnd, uMsg, wParam, lParam, &menuResult)) {
            return menuResult;
        }

        // SQL proxy attach: synchronous so AppRefiner can use SendMessage and get a return value.
        // wParam = AttachInfo* in this process, lParam = byte size.
        // SAM work is scheduled later via PostThreadMessage(WM_AR_SQLPROXY_PUMP) → GetMsgHook.
        if (uMsg == WM_AR_SQLPROXY_ATTACH) {
            const ArSqlProxy::AttachInfo* attach =
                reinterpret_cast<const ArSqlProxy::AttachInfo*>(wParam);
            const uint32_t cb = static_cast<uint32_t>(lParam);
            const BOOL ok = ArSqlProxy::HandleAttach(attach, cb);
            return ok ? 1 : 0;
        }

        // Live project state: must run here (App Designer's UI thread) because the project
        // document isn't synchronized and the MFC module-state lookup is per-thread.
        if (uMsg == WM_AR_GET_PROJECT_STATE) {
            return ArProjectState::HandleRequest(wParam);
        }
        if (uMsg == WM_AR_GET_OPEN_DEFINITIONS) {
            return ArProjectState::HandleOpenDefinitions(wParam);
        }
        // Signed-in OPRID: pssys keeps it in a shared static buffer, so this must run here.
        if (uMsg == WM_AR_GET_OPRID) {
            return HandleGetOprid();
        }
        // Project operations: the request is queued and run from a posted message, because
        // Insert/Open can show App Designer dialogs (see ProjectState.h).
        if (uMsg == WM_AR_PROJECT_OP) {
            return ArProjectState::HandleOpRequest(hWnd, wParam, lParam);
        }
        if (uMsg == WM_AR_PROJECT_OP_RUN) {
            return ArProjectState::HandleOpRun();
        }
        if (uMsg == WM_AR_PROJECT_OP_RESULT) {
            return ArProjectState::HandleOpResult(wParam);
        }
        // Project change notification: install/remove the hook, and forward its
        // (internal, posted) notifications to AppRefiner.
        if (uMsg == WM_AR_PROJECT_WATCH) {
            return ArProjectState::HandleWatch(hWnd, wParam, lParam);
        }
        if (uMsg == WM_AR_PROJECT_CHANGED_INTERNAL) {
            return ArProjectState::HandleChangeNotification(hWnd, wParam);
        }

        // Get the callback window from dwRefData
        HWND callbackWindow = (HWND)dwRefData;

        // Handle WM_AR_SET_OPEN_TARGET message for Results list interception
        if (uMsg == WM_AR_SET_OPEN_TARGET) {
            // wParam contains a pointer to the wide string in the remote process buffer
            // lParam contains the character count
            wchar_t* remoteWideString = (wchar_t*)wParam;
            int characterCount = (int)lParam;
            
            // Safety check: ensure character count doesn't exceed buffer size
            if (characterCount > 0 && characterCount < OPEN_TARGET_BUFFER_SIZE && remoteWideString) {
                // Clear the buffer first
                memset(g_openTargetBuffer, 0, sizeof(g_openTargetBuffer));
                
                // Copy the string to our thread-local buffer
                wcsncpy_s(g_openTargetBuffer, OPEN_TARGET_BUFFER_SIZE, remoteWideString, characterCount);
                g_openTargetBuffer[characterCount] = L'\0';
                
                char debugMsg[300];
                sprintf_s(debugMsg, "Open target set: %d characters copied to buffer\n", characterCount);
                OutputDebugStringA(debugMsg);
                
                // Return 1 to indicate success
                return 1;
            } else {
                // Invalid input - clear the buffer
                memset(g_openTargetBuffer, 0, sizeof(g_openTargetBuffer));
                OutputDebugStringA("Invalid open target parameters - buffer cleared");
                
                // Return 0 to indicate failure
                return 0;
            }
        }

        // Handle WM_SET_MAIN_WINDOW_SHORTCUTS message for setting shortcut flags
        if (uMsg == WM_SET_MAIN_WINDOW_SHORTCUTS) {
            g_enabledShortcuts = (unsigned int)wParam;
            char debugMsg[256];
            sprintf_s(debugMsg, "Main window shortcuts set to: %u (CommandPalette: %s, Open: %s, Search: %s, LineSelection: %s)\n", 
                      g_enabledShortcuts,
                      (g_enabledShortcuts & SHORTCUT_COMMAND_PALETTE) ? "On" : "Off",
                      (g_enabledShortcuts & SHORTCUT_OPEN) ? "On" : "Off",
                      (g_enabledShortcuts & SHORTCUT_SEARCH) ? "On" : "Off",
                      (g_enabledShortcuts & SHORTCUT_LINE_SELECTION) ? "On" : "Off");
            OutputDebugStringA(debugMsg);
            
            // Return 1 to indicate success
            return 1;
        }

        // Handle WM_TOGGLE_AUTO_PAIRING message for toggling auto-pairing feature
        if (uMsg == WM_TOGGLE_AUTO_PAIRING) {
            g_enableAutoPairing = (wParam != 0);
            char debugMsg[100];
            sprintf_s(debugMsg, "Auto-pairing %s\n", g_enableAutoPairing ? "enabled" : "disabled");
            OutputDebugStringA(debugMsg);
            
            // Return 1 to indicate success
            return 1;
        }

        // Only process if any shortcuts are enabled
        if (g_enabledShortcuts == SHORTCUT_NONE) {
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        // Handle WM_COMMAND messages (generated by accelerator keys)
        if (uMsg == WM_COMMAND && callbackWindow && IsWindow(callbackWindow)) {
            WORD commandId = LOWORD(wParam);
            
            // Check for common Find/Replace command IDs that MFC applications use
            // These are typical command IDs used by MFC for Find/Replace
            bool shouldIntercept = false;
            char commandType = 0;
            
            // Common MFC command IDs for Find/Replace - only intercept if SHORTCUT_SEARCH is enabled
            if ((g_enabledShortcuts & SHORTCUT_SEARCH) && 
                (commandId == 57636 || commandId == 0xE110)) { // ID_EDIT_FIND variants
                shouldIntercept = true;
                commandType = 'F';
            } else if ((g_enabledShortcuts & SHORTCUT_SEARCH) && 
                      (commandId == 57637 || commandId == 0xE111)) { // ID_EDIT_REPLACE variants
                shouldIntercept = true;
                commandType = 'H';
            } else if ((g_enabledShortcuts & SHORTCUT_SEARCH) && 
                      (commandId == 57638 || commandId == 0xE112)) { // ID_EDIT_REPEAT variants (F3)
                shouldIntercept = true;
                commandType = VK_F3;
            }
            
            if (shouldIntercept) {
                // Convert to our key combination format
                WPARAM modifierFlags = 0;
                if (commandType == 'F' || commandType == 'H') {
                    modifierFlags |= 0x10000; // Ctrl modifier
                }
                
                WPARAM combinedParam = modifierFlags | commandType;
                
                // Forward to C# application
                SendMessage(callbackWindow, WM_AR_KEY_COMBINATION, combinedParam, 3); // lParam = 3 indicates WM_COMMAND source
                
                char debugMsg[100];
                sprintf_s(debugMsg, "WM_COMMAND intercepted: CommandId=%d, converted to key=%c\n", commandId, commandType);
                OutputDebugStringA(debugMsg);
                
                // Return 0 to indicate we handled the message
                return 0;
            }
        }

        // Handle keyboard shortcuts on WM_KEYDOWN and WM_SYSKEYDOWN
        if ((uMsg == WM_KEYDOWN || uMsg == WM_SYSKEYDOWN) && callbackWindow && IsWindow(callbackWindow)) {
            // Check for modifier keys
            bool hasCtrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool hasShift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
            bool hasAlt = (GetKeyState(VK_MENU) & 0x8000) != 0;
            
            // Check for specific shortcuts we want to intercept
            bool shouldIntercept = false;
            
            if ((g_enabledShortcuts & SHORTCUT_SEARCH) && hasCtrl && !hasAlt && wParam == 'F') {
                // Ctrl+F
                shouldIntercept = true;
            } else if ((g_enabledShortcuts & SHORTCUT_SEARCH) && hasCtrl && !hasAlt && wParam == 'H') {
                // Ctrl+H
                shouldIntercept = true;
            } else if ((g_enabledShortcuts & SHORTCUT_SEARCH) && !hasCtrl && !hasAlt && wParam == VK_F3) {
                // F3 (with or without Shift for Find Next/Previous)
                shouldIntercept = true;
            } else if ((g_enabledShortcuts & SHORTCUT_OPEN) && hasCtrl && !hasAlt && wParam == 'O') {
                // Ctrl+O
                shouldIntercept = true;
            } else if ((g_enabledShortcuts & SHORTCUT_COMMAND_PALETTE) && hasCtrl && hasShift && !hasAlt && wParam == 'P') {
                // Ctrl+Shift+P
                shouldIntercept = true;
            }
            
            if (shouldIntercept) {
                // Pack modifier flags into high word of wParam, virtual key code in low word
                WPARAM modifierFlags = 0;
                if (hasCtrl) modifierFlags |= 0x10000;  // Ctrl = bit 16
                if (hasShift) modifierFlags |= 0x20000; // Shift = bit 17
                if (hasAlt) modifierFlags |= 0x40000;   // Alt = bit 18
                
                WPARAM combinedParam = modifierFlags | (wParam & 0xFFFF);
                
                // Forward the key combination to C# application
                SendMessage(callbackWindow, WM_AR_KEY_COMBINATION, combinedParam, 1); // lParam = 1 indicates main window source
                
                char debugMsg[100];
                sprintf_s(debugMsg, "Main window shortcut intercepted: %c (modifiers: %s%s%s)\n", 
                          (char)wParam, 
                          hasCtrl ? "Ctrl " : "",
                          hasShift ? "Shift " : "",
                          hasAlt ? "Alt " : "");
                OutputDebugStringA(debugMsg);
                
                // Return 0 to indicate we handled the message and prevent further processing
                return 0;
            }
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in MainWindowSubclassProc: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in MainWindowSubclassProc");
    }

    // Call default subclass procedure for all other messages
    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
}

// Results list view subclass procedure for intercepting item text requests
LRESULT CALLBACK ResultsListSubclassProc(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR dwRefData) {
    try {
        // Handle WM_NCDESTROY message to remove subclassing
        if (uMsg == WM_NCDESTROY) {
            UnregisterSubclass(hWnd, RESULTS_LIST_SUBCLASS_ID);
            RemoveWindowSubclass(hWnd, ResultsListSubclassProc, RESULTS_LIST_SUBCLASS_ID);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        // Intercept LVM_GETITEMTEXTW (0x1073)
        if (uMsg == 0x1073) { // LVM_GETITEMTEXTW
            LVITEMW* lvItem = (LVITEMW*)lParam;
            
            // Restrict handling to iSubItem == 1 as specified
            if (lvItem && lvItem->iSubItem == 1) {
                // Check if open target buffer contains a non-empty string
                if (g_openTargetBuffer[0] != L'\0') {
                    int bufferLength = wcslen(g_openTargetBuffer);
                    
                    // Copy up to min(bufferLength, cchTextMax - 1) characters
                    int copyLength = min(bufferLength, lvItem->cchTextMax - 1);
                    
                    if (copyLength > 0 && lvItem->pszText) {
                        wcsncpy_s(lvItem->pszText, lvItem->cchTextMax, g_openTargetBuffer, copyLength);
                        lvItem->pszText[copyLength] = L'\0';
                    } else if (lvItem->pszText && lvItem->cchTextMax > 0) {
                        lvItem->pszText[0] = L'\0';
                        copyLength = 0;
                    }
                    
                    // Clear the open target buffer immediately after use
                    memset(g_openTargetBuffer, 0, sizeof(g_openTargetBuffer));
                    
                    char debugMsg[200];
                    sprintf_s(debugMsg, "LVM_GETITEMTEXTW intercepted: iSubItem=%d, returned %d characters\n", 
                              lvItem->iSubItem, copyLength);
                    OutputDebugStringA(debugMsg);
                    
                    // Return the number of characters written, excluding terminator
                    return copyLength;
                } else {
                    // Buffer is empty, return empty string
                    if (lvItem->pszText && lvItem->cchTextMax > 0) {
                        lvItem->pszText[0] = L'\0';
                    }
                    return 0;
                }
            }
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in ResultsListSubclassProc: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in ResultsListSubclassProc");
    }

    // Call default subclass procedure for all other messages
    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
}

// Keyboard hook procedure - for intercepting keyboard messages before MFC processing
LRESULT CALLBACK KeyboardHook(int nCode, WPARAM wParam, LPARAM lParam) {
    // Always call the next hook if code is less than zero
    if (nCode < 0) {
        return CallNextHookEx(g_keyboardHook, nCode, wParam, lParam);
    }
    
    try {
        // Only process if any shortcuts are enabled and we have a callback window
        if (g_enabledShortcuts == SHORTCUT_NONE || !g_callbackWindow || !IsWindow(g_callbackWindow)) {
            return CallNextHookEx(g_keyboardHook, nCode, wParam, lParam);
        }

        // HC_ACTION means we should process the keystroke
        if (nCode == HC_ACTION) {
            // wParam contains the virtual key code
            // lParam contains key data (bit 31 = 0 for key down, 1 for key up)
            bool keyDown = (lParam & 0x80000000) == 0;
            
            // Only process key down events
            if (keyDown) {
                // Check for modifier keys
                bool hasCtrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
                bool hasShift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
                bool hasAlt = (GetKeyState(VK_MENU) & 0x8000) != 0;
                
                // Check for specific shortcuts we want to intercept
                bool shouldIntercept = false;
                
                if ((g_enabledShortcuts & SHORTCUT_SEARCH) && hasCtrl && !hasAlt && wParam == 'F') {
                    // Ctrl+F
                    shouldIntercept = true;
                } else if ((g_enabledShortcuts & SHORTCUT_SEARCH) && hasCtrl && !hasAlt && wParam == 'H') {
                    // Ctrl+H
                    shouldIntercept = true;
                } else if ((g_enabledShortcuts & SHORTCUT_SEARCH) && !hasCtrl && !hasAlt && wParam == VK_F3) {
                    // F3 (with or without Shift for Find Next/Previous)
                    shouldIntercept = true;
                } else if ((g_enabledShortcuts & SHORTCUT_OPEN) && hasCtrl && !hasAlt && wParam == 'O') {
                    // Ctrl+O
                    shouldIntercept = true;
                }
                else if (!hasCtrl && !hasAlt && wParam == VK_F12) {
                    // F12 for "go to definition" (always intercept if any shortcuts are enabled)
                    shouldIntercept = true;
                }
                else if ((g_enabledShortcuts & SHORTCUT_COMMAND_PALETTE) && hasCtrl && hasShift && wParam == 'P') {
                    // Ctrl Shift P is for opening the command palette
                    shouldIntercept = true;
                }
                else if ((g_enabledShortcuts & SHORTCUT_LINE_SELECTION) && hasShift && !hasCtrl && !hasAlt && (wParam == VK_UP || wParam == VK_DOWN)) {
                    // Shift + Up/Down arrow for line selection extension in Scintilla
                    HWND focusedWindow = GetFocus();
                    
                    if (focusedWindow && IsWindow(focusedWindow)) {
                        char className[256] = { 0 };
                        char windowTitle[256] = { 0 };
                        GetClassNameA(focusedWindow, className, sizeof(className));
                        GetWindowTextA(focusedWindow, windowTitle, sizeof(windowTitle));
                        
                        char debugMsg[512];
                        sprintf_s(debugMsg, "Shift+%s detected - Focused HWND: %p, Title: '%s', Class: '%s'\n",
                                  wParam == VK_UP ? "Up" : "Down",
                                  focusedWindow, 
                                  windowTitle[0] ? windowTitle : "(no title)",
                                  className);
                        OutputDebugStringA(debugMsg);
                        
                        // Check if it's a Scintilla control
                        if (strncmp(className, "Scintilla", 9) == 0) {
                            // Send the appropriate Scintilla message
                            UINT sciMessage = (wParam == VK_UP) ? SCI_LINEUPEXTEND : SCI_LINEDOWNEXTEND;
                            SendMessage(focusedWindow, sciMessage, 0, 0);
                            
                            sprintf_s(debugMsg, "Sent %s to Scintilla HWND: %p\n",
                                      wParam == VK_UP ? "SCI_LINEUPEXTEND" : "SCI_LINEDOWNEXTEND",
                                      focusedWindow);
                            OutputDebugStringA(debugMsg);
                            
                            // Intercept this keystroke to prevent default handling
                            shouldIntercept = true;
                        } else {
                            sprintf_s(debugMsg, "Not a Scintilla window - no message sent\n");
                            OutputDebugStringA(debugMsg);
                        }
                    } else {
                        OutputDebugStringA("No valid focused window found\n");
                    }
                }
                else if (hasCtrl && wParam == ' ') {
					// Ctrl+Space for triggering autocomplete
                    shouldIntercept = true;
                }

                
                if (shouldIntercept) {
                    // Pack modifier flags into high word of wParam, virtual key code in low word
                    WPARAM modifierFlags = 0;
                    if (hasCtrl) modifierFlags |= 0x10000;  // Ctrl = bit 16
                    if (hasShift) modifierFlags |= 0x20000; // Shift = bit 17
                    if (hasAlt) modifierFlags |= 0x40000;   // Alt = bit 18
                    
                    WPARAM combinedParam = modifierFlags | (wParam & 0xFFFF);
                    
                    // Forward the key combination to C# application
                    SendMessage(g_callbackWindow, WM_AR_KEY_COMBINATION, combinedParam, 2); // lParam = 2 indicates keyboard hook source
                    
                    char debugMsg[100];
                    sprintf_s(debugMsg, "Keyboard hook intercepted: %c (modifiers: %s%s%s)\n", 
                              (char)wParam, 
                              hasCtrl ? "Ctrl " : "",
                              hasShift ? "Shift " : "",
                              hasAlt ? "Alt " : "");
                    OutputDebugStringA(debugMsg);
                    
                    // Return 1 to suppress the keystroke
                    return 1;
                }
            }
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in KeyboardHook: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in KeyboardHook");
    }

    return CallNextHookEx(g_keyboardHook, nCode, wParam, lParam);
}

// GetMessage hook procedure - for thread messages
LRESULT CALLBACK GetMsgHook(int nCode, WPARAM wParam, LPARAM lParam) {
    // Always call the next hook if code is less than zero
    if (nCode < 0) {
        return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
    }
    
    try {
        MSG* msg = (MSG*)lParam;
        if (!msg) {
            return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
        }

        // Diagnostic: log every sighting of one of our custom thread messages, peek or
        // removal, BEFORE the PM_REMOVE gate. If a request is posted but this line never
        // appears, the message was never retrieved by this thread's message loop at all;
        // if it appears only with PM_NOREMOVE, something peeks but never removes it.
        if (msg->message >= WM_TOGGLE_AUTO_PAIRING && msg->message <= WM_AR_SQLPROXY_PUMP) {
            char sightingMsg[160];
            sprintf_s(sightingMsg, "GetMsgHook: saw msg 0x%X (WM_USER+%u) wParam=0x%p lParam=0x%p mode=%s\n",
                      msg->message, msg->message - WM_USER,
                      (void*)msg->wParam, (void*)msg->lParam,
                      wParam == PM_REMOVE ? "PM_REMOVE" : "PM_NOREMOVE");
            OutputDebugStringA(sightingMsg);
        }

        // WH_GETMESSAGE fires for PM_NOREMOVE peeks as well as actual removals. Only act
        // on removal: on a peek the queued message is untouched (setting msg->message =
        // WM_NULL only edits the caller's copy), so every one-shot request below would
        // otherwise be processed a second time when the message is finally removed.
        if (wParam != PM_REMOVE) {
            return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
        }

        // Once this process has been detached (TearDownAndUnload ran), refuse every AR
        // control message so a late/queued subclass request cannot re-install a subclass
        // after the DLL self-reference was freed.
        if (g_detached && msg->message >= WM_TOGGLE_AUTO_PAIRING && msg->message <= WM_AR_SQLPROXY_PUMP) {
            msg->message = WM_NULL;
            return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
        }

        // SQL proxy: attach via PostThreadMessage (SendMessage path is MainWindowSubclassProc).
        if (msg->message == WM_AR_SQLPROXY_ATTACH) {
            const ArSqlProxy::AttachInfo* attach =
                reinterpret_cast<const ArSqlProxy::AttachInfo*>(msg->wParam);
            const uint32_t cb = static_cast<uint32_t>(msg->lParam);
            ArSqlProxy::HandleAttach(attach, cb);
            msg->message = WM_NULL;
            return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
        }

        // SQL proxy: PostThreadMessage wake-up — drain private work queue only.
        // Never trust wParam/lParam for SQL (pipe is the only request ingress).
        if (msg->message == WM_AR_SQLPROXY_PUMP) {
            ArSqlProxy::HandlePump();
            msg->message = WM_NULL;
            return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
        }

        // Check if this is our message to subclass a window
        if (msg->message == WM_SUBCLASS_SCINTILLA_PARENT_WINDOW) {
            HWND hWndToSubclass = (HWND)msg->wParam;
            HWND callbackWindow = (HWND)msg->lParam;
            DWORD ackFlags = 0;
            HWND scintillaChild = NULL;

            if (hWndToSubclass && IsWindow(hWndToSubclass)) {
                // Subclass the parent window, passing callbackWindow as dwRefData
                if (SetWindowSubclass(hWndToSubclass, SubclassProc, SUBCLASS_ID, (DWORD_PTR)callbackWindow)) {
                    ackFlags |= AR_SUB_ACK_PARENT_SUBCLASSED;
                    RegisterSubclass(hWndToSubclass, SubclassProc, SUBCLASS_ID);
                }

                // Now find the child Scintilla editor window
                scintillaChild = FindWindowExA(hWndToSubclass, NULL, "Scintilla", NULL);
                if (scintillaChild && IsWindow(scintillaChild)) {
                    ackFlags |= AR_SUB_ACK_SCI_FOUND_DIRECT;
                } else {
                    // If direct child search fails, try recursive search
                    struct FindScintillaData {
                        HWND scintillaHwnd;
                    } findData = { NULL };

                    // Enumerate child windows to find Scintilla editor
                    EnumChildWindows(hWndToSubclass, [](HWND hWnd, LPARAM lParam) -> BOOL {
                        FindScintillaData* data = (FindScintillaData*)lParam;
                        char className[256] = { 0 };
                        if (GetClassNameA(hWnd, className, sizeof(className)) > 0) {
                            if (strncmp(className, "Scintilla", 9) == 0) {
                                data->scintillaHwnd = hWnd;
                                return FALSE; // Stop enumeration
                            }
                        }
                        return TRUE; // Continue enumeration
                    }, (LPARAM)&findData);

                    scintillaChild = findData.scintillaHwnd;
                    if (scintillaChild && IsWindow(scintillaChild)) {
                        ackFlags |= AR_SUB_ACK_SCI_FOUND_RECURSIVE;
                    } else {
                        scintillaChild = NULL;
                    }
                }

                if (scintillaChild) {
                    ackFlags |= ComboBoxButton::Setup(scintillaChild, callbackWindow);
                    if (SetWindowSubclass(scintillaChild, ScintillaSubclassProc, SCINTILLA_SUBCLASS_ID, (DWORD_PTR)callbackWindow)) {
                        ackFlags |= AR_SUB_ACK_SCI_SUBCLASSED;
                        RegisterSubclass(scintillaChild, ScintillaSubclassProc, SCINTILLA_SUBCLASS_ID);
                    }
                }

                // Note: Minimap is not automatically enabled - user must click the button to enable it
            } else {
                ackFlags |= AR_SUB_ACK_INVALID_PARENT;
                OutputDebugStringA("Invalid window handle for subclassing");
            }

            // Report what happened back to AppRefiner so incomplete setups are visible
            // (and retryable) instead of failing silently
            if (callbackWindow && IsWindow(callbackWindow)) {
                char ackDebug[128];
                sprintf_s(ackDebug, "WM_SUBCLASS_SCINTILLA_PARENT_WINDOW: parent=0x%p scintilla=0x%p flags=0x%04X\n",
                          hWndToSubclass, scintillaChild, ackFlags);
                OutputDebugStringA(ackDebug);
                SendMessage(callbackWindow, WM_AR_SUBCLASS_ACK,
                            (WPARAM)AR_PACK_HWND(scintillaChild, ackFlags), (LPARAM)hWndToSubclass);
            }

            // Mark the message as handled
            msg->message = WM_NULL;
        }
        // Check if this is our message to subclass main window
        else if (msg->message == WM_SUBCLASS_MAIN_WINDOW) {
            HWND hMainWindow = (HWND)msg->wParam;
            HWND callbackWindow = (HWND)msg->lParam;
            
            if (hMainWindow && IsWindow(hMainWindow)) {
                // Store the callback window for keyboard hook
                g_callbackWindow = callbackWindow;
                
                // Subclass the main window, passing callbackWindow as dwRefData
                if (SetWindowSubclass(hMainWindow, MainWindowSubclassProc, MAIN_WINDOW_SUBCLASS_ID, (DWORD_PTR)callbackWindow)) {
                    RegisterSubclass(hMainWindow, MainWindowSubclassProc, MAIN_WINDOW_SUBCLASS_ID);
                    AppMenu::Install(hMainWindow, callbackWindow);
                }

                char debugMsg[100];
                sprintf_s(debugMsg, "Main window subclassed: HWND=%p, Callback=%p\n", hMainWindow, callbackWindow);
                OutputDebugStringA(debugMsg);
            } else {
                OutputDebugStringA("Invalid main window handle for subclassing");
            }

            // Mark the message as handled
            msg->message = WM_NULL;
        }
        // Check if this is our message to subclass Results list view
        else if (msg->message == WM_AR_SUBCLASS_RESULTS_LIST) {
            HWND hResultsListView = (HWND)msg->wParam;
            HWND callbackWindow = (HWND)msg->lParam;
            
            if (hResultsListView && IsWindow(hResultsListView)) {
                // Subclass the Results list view
                if (SetWindowSubclass(hResultsListView, ResultsListSubclassProc, RESULTS_LIST_SUBCLASS_ID, (DWORD_PTR)callbackWindow)) {
                    RegisterSubclass(hResultsListView, ResultsListSubclassProc, RESULTS_LIST_SUBCLASS_ID);
                }

                char debugMsg[200];
                sprintf_s(debugMsg, "Results list view subclassed: HWND=%p, Callback=%p\n", hResultsListView, callbackWindow);
                OutputDebugStringA(debugMsg);
            } else {
                OutputDebugStringA("Invalid Results list view handle for subclassing");
            }

            // Mark the message as handled
            msg->message = WM_NULL;
        }
        // Check if this is our message to load Scintilla DLL
        else if (msg->message == WM_LOAD_SCINTILLA_DLL) {
            wchar_t* dllPath = (wchar_t*)msg->wParam;
            int charCount = (int)msg->lParam;

            char debugMsg[500];

            // Validate parameters
            if (!dllPath || charCount <= 0 || charCount > 512) {
                sprintf_s(debugMsg, "WM_LOAD_SCINTILLA_DLL: Invalid parameters (path=%p, count=%d)\n",
                          dllPath, charCount);
                OutputDebugStringA(debugMsg);
                msg->message = WM_NULL;
                return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
            }

            HWND callbackWindow = g_callbackWindow;
            if (!callbackWindow || !IsWindow(callbackWindow)) {
                OutputDebugStringA("WM_LOAD_SCINTILLA_DLL: No valid callback window\n");
                msg->message = WM_NULL;
                return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
            }

            // dllPath is now a directory path (e.g., "C:\Temp\ScintillaMods\")
            // We'll append the version and the DLL name to construct the final path
            wchar_t finalDllPath[MAX_PATH];
            finalDllPath[0] = L'\0';

            // Check which Scintilla DLL is loaded (newer versions use Scintilla.dll, older use SciLexer.dll)
            const wchar_t* scintillaDllName = nullptr;
            HMODULE hScintilla = GetModuleHandleW(L"Scintilla.dll");
            if (hScintilla != NULL) {
                scintillaDllName = L"Scintilla.dll";
            } else {
                hScintilla = GetModuleHandleW(L"SciLexer.dll");
                if (hScintilla != NULL) {
                    scintillaDllName = L"SciLexer.dll";
                }
            }

            if (hScintilla != NULL) {
                sprintf_s(debugMsg, "%S is already loaded at 0x%p\n", scintillaDllName, hScintilla);
                OutputDebugStringA(debugMsg);

                // Get the file path of the loaded DLL
                wchar_t loadedDllPath[MAX_PATH];
                DWORD pathLen = GetModuleFileNameW(hScintilla, loadedDllPath, MAX_PATH);
                if (pathLen == 0 || pathLen >= MAX_PATH) {
                    sprintf_s(debugMsg, "Failed to get loaded %S path\n", scintillaDllName);
                    OutputDebugStringA(debugMsg);
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_LOAD_FAILED, (WPARAM)GetLastError(), 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                // Debug log the loaded DLL path
                char loadedPathDebug[MAX_PATH];
                WideCharToMultiByte(CP_ACP, 0, loadedDllPath, -1, loadedPathDebug, MAX_PATH, NULL, NULL);
                sprintf_s(debugMsg, "Loaded %S path: %s\n", scintillaDllName, loadedPathDebug);
                OutputDebugStringA(debugMsg);

                // Get file version information
                DWORD versionInfoSize = GetFileVersionInfoSizeW(loadedDllPath, NULL);
                if (versionInfoSize == 0) {
                    OutputDebugStringA("Failed to get version info size\n");
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_LOAD_FAILED, (WPARAM)GetLastError(), 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                // Allocate buffer for version info
                std::vector<BYTE> versionInfoBuffer(versionInfoSize);
                if (!GetFileVersionInfoW(loadedDllPath, 0, versionInfoSize, versionInfoBuffer.data())) {
                    OutputDebugStringA("Failed to get version info\n");
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_LOAD_FAILED, (WPARAM)GetLastError(), 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                // Query version value
                VS_FIXEDFILEINFO* fixedInfo = nullptr;
                UINT fixedInfoLen = 0;
                if (!VerQueryValueW(versionInfoBuffer.data(), L"\\", (LPVOID*)&fixedInfo, &fixedInfoLen)) {
                    OutputDebugStringA("Failed to query version value\n");
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_LOAD_FAILED, (WPARAM)GetLastError(), 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                // Extract version numbers
                WORD majorVer = HIWORD(fixedInfo->dwFileVersionMS);
                WORD minorVer = LOWORD(fixedInfo->dwFileVersionMS);
                WORD buildVer = HIWORD(fixedInfo->dwFileVersionLS);
                WORD revisionVer = LOWORD(fixedInfo->dwFileVersionLS);

                sprintf_s(debugMsg, "Loaded %S version: %d.%d.%d.%d\n",
                         scintillaDllName, majorVer, minorVer, buildVer, revisionVer);
                OutputDebugStringA(debugMsg);

                // Construct final DLL path: <directory>\<version>\<DLL name>
                // First, copy the directory path and ensure it ends with a backslash
                wcsncpy_s(finalDllPath, MAX_PATH, dllPath, charCount);
                finalDllPath[min(charCount, MAX_PATH - 1)] = L'\0';

                // Add trailing backslash if not present
                size_t len = wcslen(finalDllPath);
                if (len > 0 && finalDllPath[len - 1] != L'\\') {
                    wcscat_s(finalDllPath, MAX_PATH, L"\\");
                }

                // Append version string and DLL name
                wchar_t versionStr[50];
                swprintf_s(versionStr, 50, L"%d.%d.%d.%d", majorVer, minorVer, buildVer, revisionVer);
                wcscat_s(finalDllPath, MAX_PATH, versionStr);
                wcscat_s(finalDllPath, MAX_PATH, L"\\");
                wcscat_s(finalDllPath, MAX_PATH, scintillaDllName);

                // Debug log the constructed path
                char finalPathDebug[MAX_PATH];
                WideCharToMultiByte(CP_ACP, 0, finalDllPath, -1, finalPathDebug, MAX_PATH, NULL, NULL);
                sprintf_s(debugMsg, "Constructed version-specific DLL path: %s\n", finalPathDebug);
                OutputDebugStringA(debugMsg);

                // Check if the loaded DLL is already from the requested directory (already replaced)
                if (_wcsicmp(loadedDllPath, finalDllPath) == 0) {
                    sprintf_s(debugMsg, "%S is already loaded from the requested location - no replacement needed\n", scintillaDllName);
                    OutputDebugStringA(debugMsg);
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_ALREADY_LOADED, (WPARAM)hScintilla, 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                // Different DLL - proceed with replacement
                sprintf_s(debugMsg, "Loaded DLL differs from requested DLL - proceeding with replacement\n");
                OutputDebugStringA(debugMsg);

                // Check if the target DLL file exists before unloading current DLL
                DWORD fileAttrib = GetFileAttributesW(finalDllPath);
                if (fileAttrib == INVALID_FILE_ATTRIBUTES || (fileAttrib & FILE_ATTRIBUTE_DIRECTORY)) {
                    // File doesn't exist or is a directory
                    char fileNotFoundDebug[MAX_PATH];
                    WideCharToMultiByte(CP_ACP, 0, finalDllPath, -1, fileNotFoundDebug, MAX_PATH, NULL, NULL);
                    sprintf_s(debugMsg, "Target %S not found at: %s (version %d.%d.%d.%d)\n",
                             scintillaDllName, fileNotFoundDebug, majorVer, minorVer, buildVer, revisionVer);
                    OutputDebugStringA(debugMsg);

                    // Pack version into wParam/lParam: wParam = (major << 16) | minor, lParam = (build << 16) | revision
                    WPARAM versionWParam = ((WPARAM)majorVer << 16) | (WPARAM)minorVer;
                    LPARAM versionLParam = ((LPARAM)buildVer << 16) | (LPARAM)revisionVer;

                    SendMessage(callbackWindow, WM_AR_SCINTILLA_NOT_FOUND, versionWParam, versionLParam);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                sprintf_s(debugMsg, "Target DLL file exists - proceeding with unload/load\n");
                OutputDebugStringA(debugMsg);

                // Try to unregister the Scintilla window class
                // This will fail if there are any Scintilla windows still in use
                OutputDebugStringA("Attempting to unregister Scintilla window class\n");

                BOOL unregisterResult = UnregisterClassW(L"Scintilla", (HINSTANCE)hScintilla);

                if (!unregisterResult) {
                    DWORD error = GetLastError();
                    sprintf_s(debugMsg, "UnregisterClass failed with error %lu - Scintilla windows are in use\n", error);
                    OutputDebugStringA(debugMsg);
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_IN_USE, 0, 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                // Successfully unregistered - safe to unload the old DLL
                OutputDebugStringA("Successfully unregistered Scintilla class - attempting to unload old DLL\n");

                // Unload the old DLL by calling FreeLibrary until it's actually unloaded
                // The DLL may have multiple reference counts, so we need to loop
                const int MAX_UNLOAD_ATTEMPTS = 20;
                int unloadAttempts = 0;
                bool unloaded = false;

                while (!unloaded && unloadAttempts < MAX_UNLOAD_ATTEMPTS) {
                    FreeLibrary(hScintilla);
                    unloadAttempts++;

                    // Check if unloaded - use the detected DLL name
                    HMODULE checkHandle = GetModuleHandleW(scintillaDllName);
                    if (checkHandle == NULL) {
                        unloaded = true;
                        sprintf_s(debugMsg, "Successfully unloaded old %S after %d FreeLibrary call(s)\n", scintillaDllName, unloadAttempts);
                        OutputDebugStringA(debugMsg);
                    }
                }

                if (!unloaded) {
                    sprintf_s(debugMsg, "Failed to unload old %S after %d attempts - may have high ref count\n", scintillaDllName, MAX_UNLOAD_ATTEMPTS);
                    OutputDebugStringA(debugMsg);
                    SendMessage(callbackWindow, WM_AR_SCINTILLA_IN_USE, 0, 0);
                    msg->message = WM_NULL;
                    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
                }

                OutputDebugStringA("Old DLL unloaded - proceeding to load new DLL\n");
            }
            else {
                // Neither Scintilla.dll nor SciLexer.dll is loaded
                // Default to Scintilla.dll (the more modern version)
                OutputDebugStringA("Neither Scintilla.dll nor SciLexer.dll currently loaded - no version detection possible\n");
                OutputDebugStringA("Defaulting to Scintilla.dll for loading\n");
                scintillaDllName = L"Scintilla.dll";

                // Use the provided path directly (assume it's already complete or has default structure)
                wcsncpy_s(finalDllPath, MAX_PATH, dllPath, charCount);
                finalDllPath[min(charCount, MAX_PATH - 1)] = L'\0';
            }

            // Debug log the final path
            char finalPathDebug[MAX_PATH];
            WideCharToMultiByte(CP_ACP, 0, finalDllPath, -1, finalPathDebug, MAX_PATH, NULL, NULL);
            sprintf_s(debugMsg, "Attempting to load %S from: %s\n", scintillaDllName, finalPathDebug);
            OutputDebugStringA(debugMsg);

            // Attempt to load with LOAD_WITH_ALTERED_SEARCH_PATH (0x00000008)
            hScintilla = LoadLibraryExW(finalDllPath, NULL, 0x00000008);

            if (hScintilla != NULL) {
                sprintf_s(debugMsg, "%S loaded successfully at 0x%p\n", scintillaDllName, hScintilla);
                OutputDebugStringA(debugMsg);
                SendMessage(callbackWindow, WM_AR_SCINTILLA_LOAD_SUCCESS, (WPARAM)hScintilla, 0);
            } else {
                DWORD errorCode = GetLastError();
                sprintf_s(debugMsg, "Failed to load %S, error code: %lu\n", scintillaDllName, errorCode);
                OutputDebugStringA(debugMsg);
                SendMessage(callbackWindow, WM_AR_SCINTILLA_LOAD_FAILED, (WPARAM)errorCode, 0);
            }

            msg->message = WM_NULL;
        }
        // Handle minimap toggle from AppRefiner
        else if (msg->message == WM_AR_SET_MINIMAP) {
            HWND scintillaHwnd = (HWND)msg->wParam;
            bool desiredState = (msg->lParam != 0);

            if (scintillaHwnd && IsWindow(scintillaHwnd)) {
                bool currentState = MinimapManager::IsMinimapEnabled(scintillaHwnd);

                if (desiredState != currentState) {
                    if (desiredState) {
                        MinimapManager::EnableMinimap(scintillaHwnd, g_callbackWindow);
                    } else {
                        MinimapManager::DisableMinimap(scintillaHwnd);
                    }
                }

                // Sync the checkbox on the combo button so the context menu reflects the state
                ComboBoxButton::SyncCheckboxState(scintillaHwnd, IDM_MINIMAP, desiredState);

                char debugMsg[256];
                sprintf_s(debugMsg, "WM_AR_SET_MINIMAP: %s for Scintilla 0x%p",
                         desiredState ? "enabled" : "disabled", scintillaHwnd);
                OutputDebugStringA(debugMsg);
            }

            msg->message = WM_NULL;
        }
        // Handle param names toggle from AppRefiner
        // The actual inlay hint toggle is performed on the C# side; this just syncs the checkbox.
        else if (msg->message == WM_AR_SET_PARAM_NAMES) {
            HWND scintillaHwnd = (HWND)msg->wParam;
            bool desiredState = (msg->lParam != 0);

            if (scintillaHwnd && IsWindow(scintillaHwnd)) {
                ComboBoxButton::SyncCheckboxState(scintillaHwnd, IDM_PARAM_NAMES, desiredState);

                char debugMsg[256];
                sprintf_s(debugMsg, "WM_AR_SET_PARAM_NAMES: %s for Scintilla 0x%p",
                         desiredState ? "enabled" : "disabled", scintillaHwnd);
                OutputDebugStringA(debugMsg);
            }

            msg->message = WM_NULL;
        }
    }
    catch (const std::exception& e) {
        char errorMsg[256];
        sprintf_s(errorMsg, "Exception in GetMsgHook: %s", e.what());
        OutputDebugStringA(errorMsg);
    }
    catch (...) {
        OutputDebugStringA("Unknown exception in GetMsgHook");
    }

    return CallNextHookEx(g_getMsgHook, nCode, wParam, lParam);
}

// Export functions
extern "C" {
    __declspec(dllexport) HHOOK SetHook(DWORD threadId) {
        // Set only the GetMessage hook for the specified thread
        g_getMsgHook = SetWindowsHookEx(WH_GETMESSAGE, GetMsgHook, g_hModule, threadId);

        // Return the hook handle
        return g_getMsgHook;
    }

    __declspec(dllexport) HHOOK SetKeyboardHook(DWORD threadId) {
        // Set the keyboard hook for the specified thread
        g_keyboardHook = SetWindowsHookEx(WH_KEYBOARD, KeyboardHook, g_hModule, threadId);

        // Return the hook handle
        return g_keyboardHook;
    }

    __declspec(dllexport) BOOL Unhook() {
        BOOL result = TRUE;

        if (g_getMsgHook != NULL) {
            result = UnhookWindowsHookEx(g_getMsgHook);
            g_getMsgHook = NULL;
        }

        return result;
    }

    __declspec(dllexport) BOOL UnhookKeyboard() {
        BOOL result = TRUE;

        if (g_keyboardHook != NULL) {
            result = UnhookWindowsHookEx(g_keyboardHook);
            g_keyboardHook = NULL;
        }

        return result;
    }
    
    __declspec(dllexport) BOOL UnsubclassWindow(HWND hWnd) {
        if (!hWnd || !IsWindow(hWnd)) return FALSE;

        UnregisterSubclass(hWnd, SUBCLASS_ID);
        BOOL result = RemoveWindowSubclass(hWnd, SubclassProc, SUBCLASS_ID);
        return result;
    }
}
