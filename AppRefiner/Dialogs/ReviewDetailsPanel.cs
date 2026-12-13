using AppRefiner.CodeAssist;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Review's details pane: the selected row's type tag, name and badge, then one headline coloured by its state
    /// (<see cref="ReviewHeadline"/>), a few lines under it, and a footer with the ticket and the links (Full plan...).
    /// Laid out by hand to its width (text wraps); <see cref="HeightFor"/> says how tall that is, so the window can size
    /// its row, and anything past the height it's given scrolls.
    /// </summary>
    public class ReviewDetailsPanel : UserControl
    {
        /// <summary>The least and most height the pane takes in review's window.</summary>
        public const int MinHeight = 84, MaxHeight = 200;

        // Review's status colours (spec 7.3), as its list uses them.
        private static readonly Color ReadyColor = Color.FromArgb(0, 128, 0);
        private static readonly Color AmberColor = Color.FromArgb(138, 83, 0);
        private static readonly Color WaitingColor = Color.FromArgb(179, 38, 30);
        private static readonly Color GreyColor = Color.FromArgb(85, 90, 96);
        private static readonly Color AppliedColor = Color.FromArgb(0, 90, 200);
        private static readonly Color TagBackColor = Color.FromArgb(232, 234, 237);

        private const TextFormatFlags Wrapped = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;
        private const TextFormatFlags OneLine = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        private const int Gap = 4, LinkGap = 12;

        private readonly Label tagLabel = new();
        private readonly Label nameLabel = new();
        private readonly Label badgeLabel = new();
        private readonly Label headlineLabel = new();
        private readonly Label linesLabel = new();
        private readonly Label footerLabel = new();
        private readonly List<LinkLabel> linkLabels = new();
        private readonly Font tagFont = new("Segoe UI", 8F, FontStyle.Regular, GraphicsUnit.Point);
        private readonly Font nameFont = new("Segoe UI", 9F, FontStyle.Bold, GraphicsUnit.Point);
        private readonly Font headlineFont = new("Segoe UI", 11F, FontStyle.Bold, GraphicsUnit.Point);
        private readonly Font linesFont = new("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        private readonly Font footerFont = new("Segoe UI", 8.5F, FontStyle.Regular, GraphicsUnit.Point);
        private int laidOutWidth = -1;
        private bool arranging;
        private int heightLimit = MaxHeight;

        /// <summary>A link under the headline was clicked.</summary>
        public event Action<HeadlineLink>? LinkClicked;

        /// <summary>What is shown, null for nothing.</summary>
        public Headline? Current { get; private set; }

        public ReviewDetailsPanel()
        {
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            BackColor = SystemColors.Window;
            BorderStyle = BorderStyle.FixedSingle;
            Padding = new Padding(8, 6, 8, 6);
            AutoScroll = true;
            // A table layout asks a control what size it wants only when it's AutoSize: GetPreferredSize answers.
            AutoSize = true;
            MinimumSize = new Size(0, MinHeight);

            // A variable's "&" is text, not a mnemonic: no label here takes one.
            foreach (var label in new[] { tagLabel, nameLabel, badgeLabel, headlineLabel, linesLabel, footerLabel })
            {
                label.AutoSize = false;
                label.UseMnemonic = false;
                label.Margin = Padding.Empty;
                label.Visible = false;
                Controls.Add(label);
            }
            tagLabel.Font = tagFont;
            tagLabel.BackColor = TagBackColor;
            tagLabel.ForeColor = Color.FromArgb(60, 64, 67);
            tagLabel.TextAlign = ContentAlignment.MiddleCenter;
            nameLabel.Font = nameFont;
            nameLabel.AutoEllipsis = true;
            nameLabel.TextAlign = ContentAlignment.MiddleLeft;
            badgeLabel.Font = linesFont;
            badgeLabel.ForeColor = GreyColor;
            badgeLabel.TextAlign = ContentAlignment.MiddleLeft;
            headlineLabel.Font = headlineFont;
            linesLabel.Font = linesFont;
            footerLabel.Font = footerFont;
            footerLabel.ForeColor = GreyColor;
            footerLabel.AutoEllipsis = true;
            ResumeLayout(false);
        }

        /// <summary>The colour a headline of <paramref name="tone"/> is shown in.</summary>
        public static Color ToneColor(HeadlineTone tone) => tone switch
        {
            HeadlineTone.Ready => ReadyColor,
            HeadlineTone.Warning or HeadlineTone.Fixing => AmberColor,
            HeadlineTone.Waiting => WaitingColor,
            HeadlineTone.Applied => AppliedColor,
            _ => GreyColor, // Working, Neutral
        };

        /// <summary>Shows <paramref name="h"/>; null clears the pane.</summary>
        public void Show(Headline? h)
        {
            Current = h;
            SuspendLayout();
            try
            {
                foreach (var link in linkLabels)
                {
                    Controls.Remove(link);
                    link.Dispose();
                }
                linkLabels.Clear();
                tagLabel.Text = h?.TypeTag ?? "";
                nameLabel.Text = h?.Name ?? "";
                badgeLabel.Text = h?.Badge ?? "";
                headlineLabel.Text = h?.Text ?? "";
                headlineLabel.ForeColor = ToneColor(h?.Tone ?? HeadlineTone.Neutral);
                linesLabel.Text = h == null ? "" : string.Join("\r\n", h.Lines);
                footerLabel.Text = h?.Footer ?? "";
                if (h != null)
                {
                    foreach (var link in h.Links)
                    {
                        var label = new LinkLabel
                        {
                            Text = link.Text,
                            Font = footerFont,
                            AutoSize = false,
                            UseMnemonic = false,
                            Margin = Padding.Empty,
                            TabStop = true,
                            Tag = link,
                            LinkBehavior = LinkBehavior.HoverUnderline,
                        };
                        label.LinkClicked += (s, e) => LinkClicked?.Invoke(link);
                        linkLabels.Add(label);
                        Controls.Add(label);
                    }
                }
                AutoScrollPosition = Point.Empty;
            }
            finally
            {
                ResumeLayout(false);
            }
            laidOutWidth = -1;
            Arrange();
            // Its height follows the headline: the window's layout gives the row that.
            Parent?.PerformLayout(this, "PreferredSize");
        }

        /// <summary>The height the content takes at <paramref name="width"/> (the control's whole width), borders and padding included.</summary>
        public int HeightFor(int width) => Arrange(Math.Max(1, width - Border.Width), apply: false) + Border.Height;

        /// <summary>The height review's window gives the pane at <paramref name="width"/>: its content's, within the least and the most.</summary>
        public int PaneHeightFor(int width) => Math.Clamp(HeightFor(width), MinHeight, HeightLimit);

        /// <summary>
        /// The most height the pane takes now: <see cref="MaxHeight"/>, or less (never under <see cref="MinHeight"/>) when
        /// the window is short and the diff under it needs the room. Past it, the pane scrolls.
        /// </summary>
        public int HeightLimit
        {
            get => heightLimit;
            set
            {
                value = Math.Clamp(value, MinHeight, MaxHeight);
                if (heightLimit == value) return;
                heightLimit = value;
                Parent?.PerformLayout(this, "PreferredSize");
            }
        }

        /// <summary>What the border takes of the control's size (not a scroll bar: the height asked for is the one that needs none).</summary>
        private Size Border => BorderStyle == BorderStyle.None ? Size.Empty : new Size(2 * SystemInformation.BorderSize.Width, 2 * SystemInformation.BorderSize.Height);

        /// <summary>
        /// As wide as it's given, as tall as its content at that width (<see cref="PaneHeightFor"/>): what sizes its row in
        /// review's window. Not cached: it changes with every headline.
        /// </summary>
        public override Size GetPreferredSize(Size proposedSize)
        {
            int width = proposedSize.Width > 1 && proposedSize.Width < short.MaxValue ? proposedSize.Width : Width;
            return new Size(width, PaneHeightFor(width));
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            Arrange();
        }

        /// <summary>
        /// Places the controls for the client width. A vertical scroll bar narrows the client area, which wraps the text
        /// again: once more settles it, and no further (so it can't go back and forth).
        /// </summary>
        private void Arrange()
        {
            if (arranging) return;
            arranging = true;
            try
            {
                for (int pass = 0; pass < 2 && laidOutWidth != ClientSize.Width; pass++)
                {
                    laidOutWidth = ClientSize.Width;
                    int bottom = Arrange(ClientSize.Width, apply: true);
                    AutoScrollMinSize = new Size(0, bottom);
                }
            }
            finally
            {
                arranging = false;
            }
        }

        private static Size Measure(string text, Font font, int width) => TextRenderer.MeasureText(text, font, new Size(Math.Max(1, width), int.MaxValue), Wrapped);

        private static Size MeasureLine(string text, Font font) => TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue), OneLine);

        /// <summary>Lays the content out in a client area <paramref name="clientWidth"/> wide and returns where it ends (bottom padding included).</summary>
        private int Arrange(int clientWidth, bool apply)
        {
            var scroll = apply ? AutoScrollPosition : Point.Empty;
            int left = Padding.Left, width = Math.Max(40, clientWidth - Padding.Horizontal);
            int y = Padding.Top;

            void Place(Control control, int x, int top, int w, int h)
            {
                if (!apply) return;
                control.Visible = true;
                control.SetBounds(x + scroll.X, top + scroll.Y, w, h);
            }
            void Hide(Control control) { if (apply) control.Visible = false; }

            // The type tag (grey fill), the name (bold), the badge (grey).
            bool hasTag = tagLabel.Text.Length > 0, hasName = nameLabel.Text.Length > 0, hasBadge = badgeLabel.Text.Length > 0;
            if (hasTag || hasName || hasBadge)
            {
                var nameSize = MeasureLine(hasName ? nameLabel.Text : "X", nameFont);
                int rowHeight = nameSize.Height + 2;
                int x = left;
                if (hasTag)
                {
                    int tagWidth = Math.Min(MeasureLine(tagLabel.Text, tagFont).Width + 10, width / 2);
                    Place(tagLabel, x, y, tagWidth, rowHeight);
                    x += tagWidth + 8;
                }
                else Hide(tagLabel);
                int badgeWidth = hasBadge ? MeasureLine(badgeLabel.Text, linesFont).Width + 4 : 0;
                if (hasName)
                {
                    int nameWidth = Math.Max(20, Math.Min(nameSize.Width + 12, left + width - x - (hasBadge ? badgeWidth + 6 : 0)));
                    Place(nameLabel, x, y, nameWidth, rowHeight);
                    x += nameWidth + 6;
                }
                else Hide(nameLabel);
                if (hasBadge) Place(badgeLabel, x, y, Math.Max(10, Math.Min(badgeWidth, left + width - x)), rowHeight);
                else Hide(badgeLabel);
                y += rowHeight + Gap;
            }
            else
            {
                Hide(tagLabel);
                Hide(nameLabel);
                Hide(badgeLabel);
            }

            if (headlineLabel.Text.Length > 0)
            {
                int h = Measure(headlineLabel.Text, headlineFont, width).Height + 2;
                Place(headlineLabel, left, y, width, h);
                y += h + Gap;
            }
            else Hide(headlineLabel);

            if (linesLabel.Text.Length > 0)
            {
                int h = Measure(linesLabel.Text, linesFont, width).Height + 2;
                Place(linesLabel, left, y, width, h);
                y += h + Gap;
            }
            else Hide(linesLabel);

            // The footer: the ticket, then the links after it; they go to a row of their own (and wrap) when they don't fit.
            bool hasFooter = footerLabel.Text.Length > 0;
            if (hasFooter || linkLabels.Count > 0)
            {
                int rowHeight = MeasureLine("X", footerFont).Height + 4;
                var linkWidths = linkLabels.Select(l => MeasureLine(l.Text, footerFont).Width + 6).ToList();
                int linksWidth = linkWidths.Sum() + LinkGap * Math.Max(0, linkWidths.Count - 1);
                int x = left;
                if (hasFooter)
                {
                    int wanted = MeasureLine(footerLabel.Text, footerFont).Width + 4;
                    bool together = linkLabels.Count > 0 && wanted + LinkGap + linksWidth <= width;
                    int footerWidth = together ? wanted : Math.Min(wanted, width);
                    Place(footerLabel, left, y, footerWidth, rowHeight);
                    if (together) x = left + footerWidth + LinkGap;
                    else if (linkLabels.Count > 0) y += rowHeight;
                }
                else Hide(footerLabel);
                for (int i = 0; i < linkLabels.Count; i++)
                {
                    int w = Math.Min(linkWidths[i], width);
                    if (x > left && x + w > left + width)
                    {
                        x = left;
                        y += rowHeight;
                    }
                    Place(linkLabels[i], x, y, w, rowHeight);
                    x += w + LinkGap;
                }
                y += rowHeight;
            }
            else Hide(footerLabel);

            return y + Padding.Bottom;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tagFont.Dispose();
                nameFont.Dispose();
                headlineFont.Dispose();
                linesFont.Dispose();
                footerFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
