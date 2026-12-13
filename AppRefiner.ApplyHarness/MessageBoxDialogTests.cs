using AppRefiner.Dialogs;

/// <summary>
/// The shared MessageBoxDialog, built (not shown) with a long message: never taller than the screen's working area, the
/// message scrolls, the buttons stay at the bottom; a short message keeps the size it always had.
/// </summary>
static class MessageBoxDialogTests
{
    static int fails;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    public static int Run()
    {
        fails = 0;
        Console.WriteLine("==== MessageBoxDialogTests");
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Core(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) Check(false, $"MessageBoxDialogTests threw {failure.GetType().Name}: {failure.Message}\n{failure.StackTrace}");
        return fails;
    }

    static void Build(Form form)
    {
        typeof(Control).GetMethod("CreateControl", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(bool) })!
            .Invoke(form, new object[] { true });
        form.PerformLayout();
        Application.DoEvents();
    }

    static List<Button> Buttons(Form form) => All(form).OfType<Button>().ToList();

    static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));

    /// <summary>A control's bounds in the form's client area.</summary>
    static Rectangle InForm(Form form, Control c) => form.RectangleToClient(c.RectangleToScreen(c.ClientRectangle));

    static string? Fault(Form form)
    {
        var client = new Rectangle(Point.Empty, form.ClientSize);
        var buttons = Buttons(form);
        if (buttons.Count == 0) return "no buttons";
        if (buttons.FirstOrDefault(b => !client.Contains(InForm(form, b))) is { } outside) return $"{outside.Text} at {InForm(form, outside)} outside {client}";
        return null;
    }

    static void Core()
    {
        // Short: as it always was (400 wide; header, the measured message, the buttons, padding).
        using (var small = new MessageBoxDialog("Apply ZZ_THING to the database now?", "Review Agent Changes", MessageBoxButtons.YesNo))
        {
            Build(small);
            Check(Math.Abs(small.ClientSize.Width - 400) <= 3 && Math.Abs(small.ClientSize.Height - ShortHeight) <= 3,
                $"a short message keeps its size ({small.ClientSize}, was 400x{ShortHeight})");
            Check(Fault(small) == null, $"a short message: the buttons are inside the dialog ({Fault(small)})");
            var label = All(small).OfType<Label>().First(l => l.Text.StartsWith("Apply ZZ_THING"));
            Check(InForm(small, label).Location == new Point(20, 50) && !(label.Parent as ScrollableControl)!.VerticalScroll.Visible,
                $"a short message: where it always was, 20 under the header, and no scroll bar ({InForm(small, label)})");
            Check(small.AcceptButton is Button { Text: "Yes" } && small.CancelButton is Button { Text: "No" }, "a short message: Enter is Yes, Escape is No");
        }

        string text = string.Join("\n", Enumerable.Range(1, 300).Select(i => $"  - line {i} of a confirmation that lists far too many changes"));
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        using (var tall = new MessageBoxDialog(text, "Review Agent Changes", MessageBoxButtons.YesNo))
        {
            Build(tall);
            Check(tall.Height <= area.Height, $"300 lines: no taller than the working area ({tall.Height} of {area.Height})");
            Check(Fault(tall) == null, $"300 lines: Yes and No inside the dialog ({Fault(tall)})");
            var scroller = All(tall).OfType<ScrollableControl>().FirstOrDefault(s => s is not Form && s.AutoScroll);
            Check(scroller != null && scroller.VerticalScroll.Visible && scroller.DisplayRectangle.Height > scroller.ClientSize.Height,
                $"300 lines: the message scrolls ({scroller?.DisplayRectangle} in {scroller?.ClientSize})");
            Check(scroller != null && !scroller.HorizontalScroll.Visible, "300 lines: no horizontal scroll bar");
            // Whatever the DPI: the label, the vertical scroll bar at the dialog's DPI and a gap fit across the panel.
            var longLabel = All(tall).OfType<Label>().First(l => l.Text.StartsWith("  - line 1 "));
            int bar = SystemInformation.GetVerticalScrollBarWidthForDpi(tall.DeviceDpi);
            // The widest the label can wrap to (a line as long as its MaximumSize), not this text's width.
            int widest = longLabel.Left + longLabel.MaximumSize.Width;
            Check(scroller != null && widest + bar + 8 <= scroller.Width,
                $"300 lines: the label at its widest ({widest}) and the scroll bar ({bar}) fit the panel ({scroller?.Width}) with a gap, so no horizontal bar at any DPI");
            // Short messages keep 400: only a capped dialog widens for its scroll bar.
            Check(tall.AcceptButton is Button { Text: "Yes" } && tall.CancelButton is Button { Text: "No" }, "300 lines: Enter is Yes, Escape is No");

            // Fitted to a smaller screen (as OnShown does for the screen it lands on): inside it, buttons still shown.
            var smallScreen = new Rectangle(100, 50, 1024, 500);
            var fit = typeof(MessageBoxDialog).GetMethod("FitToWorkingArea");
            Check(fit != null, "the dialog can be fitted to a screen's working area (FitToWorkingArea)");
            fit?.Invoke(tall, new object[] { smallScreen });
            Application.DoEvents();
            Check(smallScreen.Contains(tall.Bounds) && tall.Height < smallScreen.Height, $"fitted to a 500px working area: inside it ({tall.Bounds})");
            Check(Fault(tall) == null, $"fitted to a 500px working area: Yes and No inside the dialog ({Fault(tall)})");
            Check(scroller != null && scroller.ClientSize.Height > 100 && scroller.VerticalScroll.Visible, $"fitted: the message still has room and scrolls ({scroller?.ClientSize})");
        }
    }

    /// <summary>The short message's client height before the change (30 header + measured text + 50 buttons + 40), measured with the old dialog.</summary>
    const int ShortHeight = 138;
}
