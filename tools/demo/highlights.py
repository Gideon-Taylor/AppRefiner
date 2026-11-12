"""AppRefiner 1.4.0 highlight reel: a one-minute cut for social posts.

Usage:
    python highlights.py [--speed 1.0] [--no-overlay] [--seed N] [--out DIR]

Same setup as demo.py: open an EMPTY PeopleCode editor (nothing is ever saved), start recording, run
this, then click into the editor. Needs a database connection for the record name suggestions, and
the Len type extension enabled (it is by default).

Unlike demo.py, it builds one program without clearing between features, and its bubbles are
larger and shorter so they read on a phone. It ends by declaring a FUNCLIB function through a
quick fix: set DECLARE_NAME and DECLARE_CALL below to a function in your database.

Hold F12 to stop at any time.
"""
from __future__ import annotations

import argparse
import random
import time
from pathlib import Path

import ctypes
from ctypes import wintypes

from demo import (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, SCI_GETLENGTH, SCI_GOTOPOS, VK_ESCAPE,
                  VK_DOWN, VK_RETURN, Aborted, Demo, _mouse, _send, class_name, user32, window_pid)

# A delivered FUNCLIB function the last section calls before it's declared. Leave the name empty
# to skip that section.
DECLARE_NAME = "openPortalRegistry"
DECLARE_CALL = "Local ApiObject &portal = openPortalRegistry(%Portal);"

BUBBLE_SCALE = 1.25
CAPTION_SCALE = 1.5
WM_GETTEXT = 0x000D
EnumChildProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)


LB_GETITEMHEIGHT = 0x01A1
LB_GETCOUNT = 0x018B


def children(parent):
    """(hwnd, class name, text) for every child window of parent, at any depth."""
    found = []

    def visit(hwnd, _):
        buf = ctypes.create_unicode_buffer(256)
        user32.SendMessageW(hwnd, WM_GETTEXT, 256, ctypes.addressof(buf))
        found.append((hwnd, class_name(hwnd), buf.value))
        return True

    user32.EnumChildWindows(parent, EnumChildProc(visit), 0)
    return found


def child_with_text(parent, text: str):
    """The child window of parent whose text is exactly text, or None (listing what is there)."""
    kids = children(parent)
    for hwnd, _, t in kids:
        if t == text:
            return hwnd
    print(f"  (no '{text}' control; found {[t for _, _, t in kids if t]})")
    return None


def child_with_class(parent, fragment: str):
    """The first visible child whose class name contains fragment (WinForms classes carry it
    inside a longer name, such as WindowsForms10.LISTBOX.app...)."""
    for hwnd, cls, _ in children(parent):
        if fragment in cls.upper() and user32.IsWindowVisible(hwnd):
            return hwnd
    return None


def window_rect(hwnd):
    r = wintypes.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    return (r.left, r.top, r.right, r.bottom)


class Reel(Demo):
    def say(self, text, *args, scale: float = BUBBLE_SCALE, **kwargs):
        super().say(text, *args, scale=scale, **kwargs)

    def to_end(self):
        self.send(SCI_GOTOPOS, self.send(SCI_GETLENGTH))

    def _open_own_dialog(self, vk: int, ctrl=True, shift=False):
        """Presses a hotkey that opens an AppRefiner dialog and returns the dialog, or None if
        none opened (so nothing meant for it is ever typed into the editor)."""
        self.mouse_away()
        self.key(vk, ctrl=ctrl, shift=shift)
        end = time.perf_counter() + 4
        while window_pid(user32.GetForegroundWindow()) == self.pid and time.perf_counter() < end:
            time.sleep(0.05)
        fg = user32.GetForegroundWindow()
        if window_pid(fg) == self.pid:
            return None
        self.sleep(0.6)
        return fg

    def _type_into_dialog(self, text: str):
        for ch in text:
            self.check()
            self._char(ch)
            self._keystroke_delay(ch)
            self.sleep(0.06)

    def _back_to_editor(self, what: str):
        end = time.perf_counter() + 3
        while window_pid(user32.GetForegroundWindow()) != self.pid and time.perf_counter() < end:
            time.sleep(0.05)
        if window_pid(user32.GetForegroundWindow()) != self.pid:
            raise Aborted(f"App Designer didn't get focus back after {what}")

    def click_at(self, x, y):
        self.glide_to(x, y)
        _send(_mouse(flags=MOUSEEVENTF_LEFTDOWN), _mouse(flags=MOUSEEVENTF_LEFTUP))
        self.sleep(0.4)

    def click_control(self, dialog, text: str):
        """Clicks the control in dialog labelled text, the way a person would. Checkboxes are
        clicked on their box, near the left edge."""
        hwnd = child_with_text(dialog, text)
        if hwnd:
            l, t, r, b = window_rect(hwnd)
            boxy = "BUTTON" in class_name(hwnd).upper() and (r - l) > 3 * (b - t)
            self.click_at(l + 8 if boxy else (l + r) // 2, (t + b) // 2)

    def better_find_tour(self, query: str):
        """Opens Better Find with Ctrl+F, points out its options, then runs query as a regular
        expression with Find All and jumps to the first result."""
        dialog = self._open_own_dialog(ord("F"))
        if not dialog:
            print("  (Better Find didn't open)")
            return
        # Type first: the Find box has focus now, and clicking an option would take it away
        self._type_into_dialog(query)
        self.sleep(0.4)

        def rect_of(text):
            h = child_with_text(dialog, text)
            return window_rect(h) if h else None

        options = [r for r in map(rect_of, ("Match case", "Whole word", "Word start", "Regular expression")) if r]
        regex = rect_of("Regular expression")
        if regex:
            self.say("Regular expressions, whole words, word starts, match case.", title="Better Find",
                     rect=regex, rects=options, hold=1.6)
            self.click_control(dialog, "Regular expression")
            self.sleep(1.0)
        scope = rect_of("Scope")
        if scope:
            self.say("Search the whole program, the selection, or just the current method.", rect=scope,
                     hold=2.6)
        buttons = [r for r in map(rect_of, ("Count", "Mark All", "Find All")) if r]
        find_all = rect_of("Find All")
        if find_all:
            self.say("Count the matches, mark them all, or list every one.", rect=find_all, rects=buttons,
                     hold=2.0)
            self.unsay()
            self.click_control(dialog, "Find All")
            self.sleep(0.8)
        results = child_with_class(dialog, "LISTBOX")
        if results:
            # Find All already selects the first result, so show clicking a couple of the others
            count = user32.SendMessageW(results, LB_GETCOUNT, 0, 0)
            item_h = max(14, user32.SendMessageW(results, LB_GETITEMHEIGHT, 0, 0))

            def item_rect(i):
                # Read the list's position again each time: the dialog moves out of the way of the match
                l, t, r, _ = window_rect(results)
                top = t + 2 + item_h * i
                return (l + 2, top, r - 2, top + item_h)

            picks = [i for i in (1, 2) if i < count] or [0]
            self.say("Click a result to jump to it.", rect=item_rect(picks[0]), hold=1.2)
            self.unsay()  # the bubble would be left behind when the dialog moves
            for i in picks:
                l, t, r, b = item_rect(i)
                self.click_at((l + r) // 2, (t + b) // 2)
                self.sleep(1.8)
        self.unsay()
        self.key(VK_ESCAPE)
        self._back_to_editor("Better Find")
        self.to_end()


def declare_function(d: Reel, name: str, call: str):
    d.type("\n\n" + call, pause_after=1.2)
    d.say("A function that isn't declared won't compile…", title="Declare Function", at=name)
    d.hover(name, hold=2.0)
    d.mouse_away()
    d.unsay()
    d.quick_fix(name, linger=2.4, say="…so Ctrl+. finds it in your database.")
    # If the function cache didn't know it, the fix offered was "Search for function…", which
    # opens the Declare Function dialog already searching for it: take its first result
    end = time.perf_counter() + 1.0
    while window_pid(user32.GetForegroundWindow()) == d.pid and time.perf_counter() < end:
        time.sleep(0.05)
    if window_pid(user32.GetForegroundWindow()) != d.pid:
        d.sleep(1.8)
        d.key(VK_DOWN)
        d.sleep(0.8)
        d.key(VK_RETURN)
        d._back_to_editor("Declare Function")
        d.sleep(0.8)
    d.say("The Declare Function line is written for you.", at="Declare Function", hold=2.8)
    d.unsay()
    d.to_end()


def reel(d: Reel):
    # Type checking
    d.type('Local string &greeting = "Hello";\n')
    d.type("Local number &count = &gr{eeting};", pause_after=1.2)
    d.say("Type errors show up as you type, not when you save.", title="Type checking",
          at="Local number &count = &greeting;")
    d.hover("&greeting", nth=2, hold=2.2)
    d.mouse_away()
    d.unsay()

    # Type extensions fix it: &greeting.Len becomes Len(&greeting)
    d.goto_end_of("&greeting", nth=2)
    d.mouse_away()
    d.type(".", pause_after=0.2)
    d.say("Type extensions add members PeopleCode doesn't have…", title="Type extensions", at="&greeting.")
    d.pick("Len", linger=0.9)
    d.sleep(0.8)
    d.say("…and write the real PeopleCode for you. Fixed.", at="Len(&greeting)", hold=2.6)
    d.unsay()
    d.to_end()

    # Suggestions: definition names, members, signature help
    d.type("\n\nLocal Rowset &rs = CreateRowset(Record.P", pause_after=0.2)
    d.say("Record names come straight from your database.", title="Suggestions", at="Record.")
    d.pick("SOPRDEFN", linger=1.0)
    d.type(");\n&rs.", pause_after=0.2)
    d.say("So do the members of every type.", at="&rs.")
    d.pick("Fi", linger=0.9)
    d.type("(", pause_after=0.3)
    d.say("…and the parameters of every call.", at="Fill", hold=0.6)
    d.drop_hilite()
    d.type('"WHERE OPRID = :1", %OperatorI{d});', pause_after=0.6)
    d.unsay()

    # Quick fix and rename
    d.type("\n&rs.GetR{ow}(1);", pause_after=1.2)
    d.say("App Designer won't compile a discarded result…", title="Quick fixes", at="GetRow", hold=1.8)
    d.unsay()
    d.quick_fix("GetRow", linger=2.8, say="…so Ctrl+. offers a fix.")
    d.say("The result goes into a new local, already typed.", at="&_", hold=2.0)
    d.unsay()
    d.say("Ctrl+Shift+R renames a variable everywhere it's used.", title="Refactoring", at="&rs",
          every=True, hold=2.4)
    d.rename("&rs", "&operators")
    d.say("Every use is now &operators.", at="&operators", every=True, hold=2.0)
    d.unsay()

    # Better Find
    d.better_find_tour("Local [A-Za-z]+ &")

    if DECLARE_NAME:
        declare_function(d, DECLARE_NAME, DECLARE_CALL)
    d.sleep(0.6)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--speed", type=float, default=1.0, help="pause multiplier: 0.5 is twice as fast")
    ap.add_argument("--no-overlay", action="store_true", help="record a clean take (cue sheet still written)")
    ap.add_argument("--out", default=str(Path(__file__).with_name("out") / "highlights"),
                    help="where cues.csv and bubble PNGs go")
    ap.add_argument("--seed", type=int, default=7, help="typing-rhythm seed, so takes match")
    args = ap.parse_args()

    random.seed(args.seed)
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    d = Reel(args.speed, not args.no_overlay, out)
    d.attach()
    try:
        d.say("Modern IDE features inside PeopleSoft Application Designer.",
              title="AppRefiner 1.4.0 is out", center=True, scale=CAPTION_SCALE, hold=3.2)
        d.unsay()
        d.veil_down()
        reel(d)
        d.veil_up()
        d.say("Free and open source. github.com/Gideon-Taylor/AppRefiner",
              title="Get AppRefiner 1.4.0", center=True, scale=CAPTION_SCALE)
        d.sleep(6)
        # Fade the card out over the still-white editor, and hold the white so the take can end on it
        d.unsay()
        d.sleep(0.6)
        print("Done. Stop the recording now; the white veil lifts in 3 seconds.")
        time.sleep(3)
    except Aborted as e:
        print(f"Stopped: {e}")
    finally:
        d.overlay.clear()
        d.write_cues()
        time.sleep(0.4)


if __name__ == "__main__":
    main()
