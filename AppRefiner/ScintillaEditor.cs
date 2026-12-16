using AppRefiner.Database;
using AppRefiner.Dialogs;
using AppRefiner.Linters;
using AppRefiner.Stylers;
using PeopleCodeParser.SelfHosted;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeTypeInfo.Functions;
using PeopleCodeTypeInfo.Types;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SelfHostedLexer = PeopleCodeParser.SelfHosted.Lexing.PeopleCodeLexer;

namespace AppRefiner
{
    /// <summary>
    /// Represents a bookmark in the editor with position and visual indicator information
    /// </summary>
    public struct Bookmark
    {
        /// <summary>
        /// Character position in the document where the bookmark was placed
        /// </summary>
        public int Position { get; set; }

        /// <summary>
        /// The first visible line at the time the bookmark was placed (for viewport restoration)
        /// </summary>
        public int FirstVisibleLine { get; set; }

        /// <summary>
        /// The visual indicator associated with this bookmark
        /// </summary>
        public Indicator BookmarkIndicator { get; set; }
    }

    public enum EditorType
    {
        PeopleCode, HTML, SQL, CSS, Other
    }

    public class SearchState
    {
        public string LastSearchTerm { get; set; } = string.Empty;
        public string LastReplaceText { get; set; } = string.Empty;
        public bool MatchCase { get; set; } = false;
        public bool WholeWord { get; set; } = false;
        public bool WordStart { get; set; } = false;
        public bool UseRegex { get; set; } = false;
        public bool UsePosixRegex { get; set; } = false;
        public bool UseCxx11Regex { get; set; } = false;
        public bool WrapSearch { get; set; } = true;
        public bool SearchInSelection { get; set; } = false;
        public bool SearchInMethod { get; set; } = false;
        public int SelectionStart { get; set; } = -1;
        public int SelectionEnd { get; set; } = -1;
        public int LastMatchPosition { get; set; } = -1;
        public int LastSearchFlags { get; set; } = 0;

        // Search history (limited to last 10 searches)
        public List<string> SearchHistory { get; set; } = new();
        public List<string> ReplaceHistory { get; set; } = new();

        // Helper properties
        public bool HasValidSearch => !string.IsNullOrEmpty(LastSearchTerm);
        public bool HasValidSelection => SelectionStart >= 0 && SelectionEnd >= 0 && SelectionStart < SelectionEnd;

        // Helper method to update search history
        public void UpdateSearchHistory(string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return;

            // Remove if already exists
            SearchHistory.Remove(term);
            // Add to front
            SearchHistory.Insert(0, term);
            // Limit to 10 items
            if (SearchHistory.Count > 10)
                SearchHistory.RemoveAt(10);
        }

        // Helper method to update replace history
        public void UpdateReplaceHistory(string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return;

            // Remove if already exists
            ReplaceHistory.Remove(term);
            // Add to front
            ReplaceHistory.Insert(0, term);
            // Limit to 10 items
            if (ReplaceHistory.Count > 10)
                ReplaceHistory.RemoveAt(10);
        }

        // Helper method to set selection range
        public void SetSelectionRange(int start, int end)
        {
            SelectionStart = start;
            SelectionEnd = end;
        }

        // Helper method to clear selection range
        public void ClearSelectionRange()
        {
            SelectionStart = -1;
            SelectionEnd = -1;
        }
    }

    public delegate void CaptionChangedEventHandler(object sender, CaptionChangedEventArgs e);

    public class CaptionChangedEventArgs : EventArgs
    {
        public string? OldCaption { get; }
        public string? NewCaption { get; }

        public CaptionChangedEventArgs(string? oldCaption, string? newCaption)
        {
            OldCaption = oldCaption;
            NewCaption = newCaption;
        }
    }

    /// <summary>
    /// A cached event mapping annotation, kept so it can be re-applied after an
    /// annotation-clearing pass. Top-anchored annotations keep their absolute line;
    /// bottom-anchored ones are re-applied to whatever the last line currently is.
    /// </summary>
    public record EventMapAnnotation(int Line, string Text, bool IsBottomAnchored);

    /// <summary>What a program held before <see cref="Source"/> (the feature, as its marks name it) replaced its text.</summary>
    public sealed record ExternalChangeBaseline(string Text, string Source);

    public class ScintillaEditor
    {
        // Note: P/Invoke declarations moved to WinApi.cs for centralized access

        // Lock object for thread-safe indicator operations
        internal readonly object IndicatorLock = new object();

        public IntPtr hWnd;
        public EventMapInfo? EventMapInfo = null;

        /// <summary>
        /// Event mapping annotations currently applied to this editor. ClearAnnotations
        /// wipes every annotation in the document, so content-change passes re-apply
        /// these afterward; cleared when the editor is reused for a different program.
        /// </summary>
        public readonly List<EventMapAnnotation> EventMapAnnotations = new();
        public string ClassPath = string.Empty;
        private string? _caption = null;
        public bool ExpectingSavePoint { get; set; }
        public event CaptionChangedEventHandler? CaptionChanged;
        public IntPtr ResultsListView;
        public BetterFindDialog? ActiveSearchDialog;
        public ProgramNode? FunctionCallTipProgram;
        public bool FunctionCallTipActive;
        public int FunctionCallStartPosition;
        public FunctionCallNode? FunctionCallNode;

        protected virtual void OnCaptionChanged(CaptionChangedEventArgs e)
        {
            CaptionChanged?.Invoke(this, e);
        }

        public bool HasCaptionEventHander
        {
            get
            {
                return CaptionChanged != null;
            }
        }

        public string? Caption
        {
            get
            {
                return _caption;
            }
            set
            {
                string? previousCaption = _caption; // Capture the caption *before* any change

                // Determine if the caption will actually change.
                bool hasChanged = false;
                if (previousCaption == null)
                {
                    if (value != null)
                    {
                        hasChanged = true;
                    }
                }
                else // previousCaption is not null
                {
                    if (value == null || !previousCaption.Equals(value))
                    {
                        hasChanged = true;
                    }
                }

                _caption = value; // Update the internal field

                // All the logic that depends on the new caption value
                if (_caption != null)
                {
                    if (_caption.Contains("PeopleCode"))
                    {
                        Type = EditorType.PeopleCode;
                    }
                    else if (_caption.Contains("(HTML)"))
                    {
                        Type = EditorType.HTML;
                    }
                    else if (_caption.Contains("(SQL Definition)"))
                    {
                        Type = EditorType.SQL;
                    }
                    else
                    {
                        Type = _caption.Contains("(StyleSheet)") ? EditorType.CSS : EditorType.Other;
                    }
                    DetermineRelativeFilePath();
                    SetEventMapInfo();
                    SetClassPath();

                }

                // If the caption has actually changed, raise the event *after* all other logic.
                if (hasChanged)
                {
                    // Editor now holds a different program — its event mapping annotations
                    // no longer apply and must not be re-applied by content-change passes.
                    EventMapAnnotations.Clear();
                    OnCaptionChanged(new CaptionChangedEventArgs(previousCaption, _caption));
                }
            }
        }
        public bool Initialized = false;
        public bool FoldingEnabled = false;
        public bool HasLexilla => AppDesignerProcess.HasLexilla;

        public EditorType Type;

        // Note: All memory buffer tracking has been removed and is now managed by MemoryManager
        // at the process level. Shared buffers are automatically cleaned up when the process exits.

        // Self-hosted parser cached fields
        private int selfHostedContentHash;
        private ProgramNode? selfHostedParsedProgram;
        private List<Token>? selfHostedTokens;
        private bool selfHostedParseSuccessful = true;

        public string? ContentString = null;

        /// <summary>
        /// What each program shown in this editor held before a feature replaced its text from outside the editor (a
        /// plugin applying a change), keyed by <see cref="CaptionKey"/> of the caption (a record's PeopleCode window
        /// shows one event at a time). <see cref="Stylers.ExternalChangeStyler"/> highlights what differs from it.
        /// Kept through saves; the feature that set an entry clears it (<see cref="ClearExternalChanges"/>).
        /// </summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, ExternalChangeBaseline> ExternalChangeBaselines { get; } = new();

        /// <summary>
        /// Records <paramref name="before"/> as what the program now shown held before <paramref name="source"/> replaced
        /// its text, unless an earlier change already recorded one (the marks show everything changed since the first).
        /// </summary>
        public void RecordExternalChange(string before, string source) =>
            ExternalChangeBaselines.TryAdd(CaptionKey(Caption), new ExternalChangeBaseline(before, source));

        /// <summary>The baseline for the program now shown, or null.</summary>
        public ExternalChangeBaseline? CurrentExternalChange() =>
            ExternalChangeBaselines.TryGetValue(CaptionKey(Caption), out var baseline) ? baseline : null;

        /// <summary>Forgets the baselines <paramref name="source"/> recorded, so their marks go at the next restyle.</summary>
        public void ClearExternalChanges(string source)
        {
            foreach (var entry in ExternalChangeBaselines)
                if (entry.Value.Source == source) ExternalChangeBaselines.TryRemove(entry.Key, out _);
        }

        /// <summary>The caption without App Designer's modified marker.</summary>
        public static string CaptionKey(string? caption) => (caption ?? string.Empty).Trim().TrimEnd('*').TrimEnd();

        /// <summary>
        /// True when the document may have changed since <see cref="ContentString"/> was last
        /// read. Set by the WM_AR_DOC_MODIFIED handler (the hook posts it on every text
        /// change, including AppRefiner's own remote edits); cleared when content is re-read.
        /// Starts true so the first access always reads. Only touched on the UI thread.
        /// </summary>
        public bool ContentDirty { get; private set; } = true;

        /// <summary>
        /// Monotonic counter incremented on every document modification notification.
        /// Captured by async consumers (styler pass) to detect content changes without
        /// re-reading the document.
        /// </summary>
        public int ContentVersion { get; private set; }

        /// <summary>
        /// Marks the cached content as stale. Called when the hook reports a text change.
        /// </summary>
        public void MarkContentDirty()
        {
            ContentDirty = true;
            unchecked { ContentVersion++; }
        }

        /// <summary>
        /// Number of times the entire document content has been replaced (full-document
        /// delete detected by the hook, e.g. App Designer rewriting the editor during a
        /// save). Display-side artifacts like inlay hints are destroyed by such a
        /// replacement even when their recomputed values are identical — consumers that
        /// cache "already sent" state must invalidate on this counter.
        /// </summary>
        public int DocumentResetCount { get; private set; }

        public void MarkDocumentReset()
        {
            unchecked { DocumentResetCount++; }
        }
        public bool AnnotationsInitialized { get; set; } = false;
        public bool IsDarkMode { get; set; } = false;
        public IntPtr AnnotationStyleOffset = IntPtr.Zero;
        public IDataManager? DataManager = null;

        /// <summary>
        /// Index of the margin currently repurposed to display statement numbers in place of
        /// line numbers (-1 if not currently repurposed). Needed so the margin can be switched
        /// back to <c>SC_MARGIN_NUMBER</c> when the "show statement numbers" tweak is turned off.
        /// </summary>
        public int StatementNumberMarginIndex { get; set; } = -1;

        /// <summary>
        /// Gets whether the last parse operation was successful (no syntax errors)
        /// </summary>
        public bool IsParseSuccessful => selfHostedParseSuccessful;

        /// <summary>
        /// Gets whether the last self-hosted parse operation was successful (no syntax errors)
        /// </summary>
        public bool IsSelfHostedParseSuccessful => selfHostedParseSuccessful;

        // Relative path to the file in the Snapshot database
        public string? RelativePath { get; set; }

        public Dictionary<int, List<Report>> LineToReports = new();

        public Dictionary<uint, int> ColorToHighlighterMap = new();
        public Dictionary<uint, int> ColorToSquiggleMap = new();
        public Dictionary<uint, int> ColorToTextColorMap = new();
        public Dictionary<uint, int> ColorToUnderlineMap = new();
        public int NextIndicatorNumber = 0;

        /// <summary>
        /// Stores the currently active indicators in the editor
        /// </summary>
        public List<Indicator> ActiveIndicators { get; set; } = new List<Indicator>();

        /// <summary>
        /// Search state for this editor instance
        /// </summary>
        public SearchState SearchState { get; set; } = new SearchState();

        /// <summary>
        /// Stores context data for the currently executing QuickFix.
        /// Set before refactor instantiation, read by refactor constructor.
        /// </summary>
        public object? QuickFixContext { get; set; }

        /// <summary>
        /// Autocomplete context types for routing SCN_AUTOCSELECTION notifications
        /// </summary>
        public enum AutoCompleteContext
        {
            None = 0,
            AppPackage = 1,
            Variable = 2,
            ObjectMembers = 3,
            SystemVariables = 4,
            FunctionCallTip = 5,
            FunctionNames = 6,
            DefinitionName = 7,
            AnnotationType = 8
        }

        /// <summary>
        /// Tracks the current autocomplete context for SCN_AUTOCSELECTION routing
        /// </summary>
        public AutoCompleteContext ActiveAutoCompleteContext { get; set; } = AutoCompleteContext.None;

        /// <summary>
        /// Keyword, escaped prefix and truncation flag of the last definition-name popup shown,
        /// so a longer prefix can reuse the open list instead of querying again. UI thread only.
        /// </summary>
        public (string Keyword, string Prefix, bool Truncated)? LastDefinitionSuggestion { get; set; }

        /// <summary>
        /// Stores the search-related indicators created by the "Mark All" feature
        /// </summary>
        public List<Indicator> SearchIndicators { get; set; } = new List<Indicator>();

        /// <summary>
        /// Stores the bookmark indicators for this editor
        /// </summary>
        public List<Indicator> BookmarkIndicators { get; set; } = new List<Indicator>();

        /// <summary>
        /// Stack of bookmarks for navigation (LIFO - most recent bookmark first)
        /// </summary>
        public Stack<Bookmark> BookmarkStack { get; set; } = new Stack<Bookmark>();

        /* static var to capture total time spent parsing */
        public static Stopwatch TotalParseTime { get; set; } = new Stopwatch();

        public List<List<int>> CollapsedFoldPaths { get; set; } = [];

        public IReadOnlyList<ParseError> ParserErrors { get; set; } = [];
        public AppDesignerProcess AppDesignerProcess { get; set; }

        public bool ParameterNamesEnabled { get; set; }
        /// <summary>
        /// Gets the self-hosted parsed program, with caching support.
        /// </summary>
        /// <param name="forceReparse">Force a new parse regardless of content hash</param>
        /// <returns>The parsed program node, or null if parsing failed</returns>
        public ProgramNode? GetParsedProgram(bool forceReparse = false)
        {
            // Zero-copy fast path: the hook reports every text change via WM_AR_DOC_MODIFIED,
            // so when the content is not dirty the cached parse is still valid — no need for
            // a full cross-process document read just to hash-check it
            if (!forceReparse && !ContentDirty && selfHostedParsedProgram != null && ContentString != null)
            {
                return selfHostedParsedProgram;
            }

            // Ensure we have the current content
            ContentString = ScintillaManager.GetScintillaText(this);
            ContentDirty = false;

            // Calculate hash of current content
            int newHash = ContentString?.GetHashCode() ?? 0;
            Debug.Log($"Self-hosted parser - New content hash: {newHash}");

            // If content hasn't changed and we have a cached parse tree, return it
            if (!forceReparse && newHash == selfHostedContentHash && selfHostedParsedProgram != null)
            {
                return selfHostedParsedProgram;
            }

            // Content has changed or we don't have a cached parse tree, parse it
            var currentStart = TotalParseTime.Elapsed;
            TotalParseTime.Start();

            try
            {
                // Use the self-hosted parser



                SelfHostedLexer selfHostedLexer = new(ContentString ?? string.Empty);
                var tokens = selfHostedLexer.TokenizeAll();
                /* TODO: data manager support for getting current tools release */
                var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                selfHostedParsedProgram = parser.ParseProgram();
                this.ParserErrors = parser.Errors;
                selfHostedParseSuccessful = true;
                selfHostedContentHash = newHash;

                Debug.Log("Self-hosted parse completed successfully");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error during self-hosted parse");
                selfHostedParseSuccessful = false;
                selfHostedParsedProgram = null;
            }

            TotalParseTime.Stop();
            Debug.Log($"Self-hosted parse time: {TotalParseTime.Elapsed - currentStart}");
            Debug.Log($"Total parse time: {TotalParseTime.Elapsed}");

            // Clean up resources
            GC.Collect();

            return selfHostedParsedProgram;
        }

        /// <summary>
        /// Gets the self-hosted parsed program along with tokens, for refactoring operations
        /// </summary>
        /// <param name="forceReparse">Force a new parse regardless of content hash</param>
        /// <returns>A tuple containing the program node and token stream, or null if parsing failed</returns>
        public (ProgramNode? Program, List<Token>? Tokens) GetParsedProgramWithTokens(bool forceReparse = false)
        {
            // Zero-copy fast path — see GetParsedProgram
            if (!forceReparse && !ContentDirty && selfHostedParsedProgram != null && selfHostedTokens != null && ContentString != null)
            {
                return (selfHostedParsedProgram, selfHostedTokens);
            }

            // Ensure we have the current content
            ContentString = ScintillaManager.GetScintillaText(this);
            ContentDirty = false;

            // Calculate hash of current content
            int newHash = ContentString?.GetHashCode() ?? 0;
            Debug.Log($"Self-hosted parser (with tokens) - New content hash: {newHash}");

            // If content hasn't changed and we have a cached parse tree, return it
            if (!forceReparse && newHash == selfHostedContentHash && selfHostedParsedProgram != null && selfHostedTokens != null)
            {
                return (selfHostedParsedProgram, selfHostedTokens);
            }

            // Content has changed or we don't have a cached parse tree, parse it
            var currentStart = TotalParseTime.Elapsed;
            TotalParseTime.Start();

            try
            {
                // Use the self-hosted parser
                SelfHostedLexer selfHostedLexer = new(ContentString ?? string.Empty);
                var tokens = selfHostedLexer.TokenizeAll();
                /* TODO: data manager support for getting current tools release */
                var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                selfHostedParsedProgram = parser.ParseProgram();
                this.ParserErrors = parser.Errors;
                selfHostedTokens = tokens;
                selfHostedParseSuccessful = true;
                selfHostedContentHash = newHash;

                Debug.Log($"Self-hosted parser (with tokens) - Parse successful: {selfHostedParseSuccessful}");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error during self-hosted parse (with tokens)");
                selfHostedParseSuccessful = false;
                selfHostedParsedProgram = null;
                selfHostedTokens = null;
            }

            TotalParseTime.Stop();
            Debug.Log($"Total parse time (with tokens): {TotalParseTime.Elapsed}");

            // Clean up resources
            GC.Collect();

            return (selfHostedParsedProgram, selfHostedTokens);
        }

        /// <summary>
        /// Gets a highlighter number for the specified BGRA color.
        /// If the color doesn't exist in the dictionary, it creates a new highlighter.
        /// </summary>
        /// <param name="color">The BGRA color value</param>
        /// <returns>The highlighter number</returns>
        public int GetHighlighter(uint color)
        {
            if (ColorToHighlighterMap.TryGetValue(color, out int value))
            {
                return value;
            }
            else
            {
                return ScintillaManager.CreateHighlighter(this, color);
            }
        }

        /// <summary>
        /// Gets a squiggle indicator number for the specified BGRA color.
        /// If the color doesn't exist in the dictionary, it creates a new squiggle.
        /// </summary>
        /// <param name="color">The BGRA color value</param>
        /// <returns>The squiggle indicator number</returns>
        public int GetSquiggle(uint color)
        {
            if (ColorToSquiggleMap.TryGetValue(color, out int value))
            {
                return value;
            }
            else
            {
                return ScintillaManager.CreateSquiggle(this, color);
            }
        }

        /// <summary>
        /// Gets a text color indicator number for the specified BGRA color.
        /// If the color doesn't exist in the dictionary, it creates a new text color indicator.
        /// </summary>
        /// <param name="color">The BGRA color value</param>
        /// <returns>The text color indicator number</returns>
        public int GetTextColor(uint color)
        {
            if (ColorToTextColorMap.TryGetValue(color, out int value))
            {
                return value;
            }
            else
            {
                return ScintillaManager.CreateTextColor(this, color);
            }
        }

        /// <summary>
        /// Gets a thick underline indicator number for the specified BGRA color, creating it if needed.
        /// </summary>
        public int GetUnderline(uint color)
        {
            return ColorToUnderlineMap.TryGetValue(color, out int value)
                ? value
                : ScintillaManager.CreateUnderline(this, color);
        }

        public ScintillaEditor(AppDesignerProcess appProc, IntPtr hWnd, string caption)
        {
            this.hWnd = hWnd;

            // Must be assigned before Caption: the setter's path derivation reads
            // AppDesignerProcess.DBName
            AppDesignerProcess = appProc;
            Caption = caption;
            ParameterNamesEnabled = Properties.Settings.Default.showParamNames;
        }

        public IntPtr SendMessage(int Msg, IntPtr wParam, IntPtr lParam)
        {
            //Debug.Log($"Sending message {Msg} to {hWnd:X} - {wParam:X} -- {lParam:X}");
            return WinApi.SendMessage(hWnd, Msg, wParam, lParam);
        }

        public void SetLinterReports(List<Report> reports)
        {
            /* clear out any old lists and then clear the dictionary */
            foreach (var list in LineToReports.Values)
            {
                list.Clear();
            }
            LineToReports.Clear();

            /* for each report, add it to the editor's LineToReports dictionary */
            foreach (var report in reports)
            {
                if (!LineToReports.ContainsKey(report.Line))
                {
                    LineToReports[report.Line] = new List<Report>();
                }
                LineToReports[report.Line].Add(report);
            }
        }

        public bool IsValid()
        {
            return WinApi.IsWindow(hWnd);
        }


        private void SetClassPath()
        {
            if (this.Caption == null) return;
            if (this.Caption.EndsWith("(Application Package PeopleCode)"))
            {
                var parts = this.Caption.Replace(" (Application Package PeopleCode)", "").Split('.', StringSplitOptions.None);
                ClassPath = string.Join(":", parts.SkipLast(1));
            }
            else
            {
                ClassPath = string.Empty;
            }
        }
        private void SetEventMapInfo()
        {
            if (this.Caption == null) return;


            if (this.Caption.EndsWith("(Component PeopleCode)"))
            {
                var info = new EventMapInfo();
                var parts = this.Caption.Replace(" (Component PeopleCode)", "").Split('.', StringSplitOptions.None);
                if (parts.Length == 3)
                {
                    info.Type = EventMapType.Component;
                    info.Component = parts[0];
                    info.Segment = parts[1];
                    info.ComponentEvent = EventMapInfo.EventToXlat(parts[2]);
                }
                else if (parts.Length == 4)
                {
                    info.Type = EventMapType.ComponentRecord;
                    info.Component = parts[0];
                    info.Segment = parts[1];
                    info.Record = parts[2];
                    info.ComponentRecordEvent = EventMapInfo.EventToXlat(parts[3]);
                }
                else if (parts.Length == 5)
                {
                    info.Type = EventMapType.ComponentRecordField;
                    info.Component = parts[0];
                    info.Segment = parts[1];
                    info.Record = parts[2];
                    info.Field = parts[3];
                    info.ComponentRecordEvent = EventMapInfo.EventToXlat(parts[4]);
                }
                this.EventMapInfo = info;
            }
            else if (this.Caption.EndsWith(" (Page PeopleCode)"))
            {
                var info = new EventMapInfo();
                var parts = this.Caption.Replace(" (Page PeopleCode)", "").Split('.', StringSplitOptions.None);
                if (parts.Length == 2)
                {
                    info.Type = EventMapType.Page;
                    info.Page = parts[0];
                    info.ComponentRecordEvent = EventMapInfo.EventToXlat(parts[1]);
                }
                this.EventMapInfo = info;
            }
            else
            {
                this.EventMapInfo = null;
            }
        }

        /// <summary>
        /// Determines the relative file path for an editor based on its window hierarchy and caption
        /// </summary>
        /// <param name="editor">The editor to determine the relative path for</param>
        private void DetermineRelativeFilePath()
        {
            try
            {
                // Start with the editor's handle
                IntPtr hwnd = this.hWnd;

                // Get the grandparent window to examine its caption
                IntPtr parentHwnd = WinApi.GetParent(hwnd);
                if (parentHwnd != IntPtr.Zero)
                {
                    IntPtr grandparentHwnd = WinApi.GetParent(parentHwnd);
                    if (grandparentHwnd != IntPtr.Zero)
                    {
                        StringBuilder caption = new(512);
                        WinApi.GetWindowText(grandparentHwnd, caption, caption.Capacity);
                        string windowTitle = caption.ToString().Trim();

                        Debug.Log($"Editor grandparent window title: {windowTitle}");

                        // Determine editor type and generate appropriate relative path
                        string? relativePath = DetermineRelativePathFromCaption(windowTitle, AppDesignerProcess.DBName);

                        if (!string.IsNullOrEmpty(relativePath))
                        {
                            this.RelativePath = relativePath;
                            Debug.Log($"Set editor RelativePath to: {relativePath}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error determining relative path: {ex.Message}");
            }
        }

        /// <summary>
        /// Determines the relative file path based on the window caption and database name
        /// </summary>
        /// <param name="caption">The window caption</param>
        /// <param name="dbName">The database name</param>
        /// <returns>The relative file path or null if can't be determined</returns>
        private string? DetermineRelativePathFromCaption(string caption, string? dbName)
        {
            // This handles specific parsing logic for different PeopleCode editor types
            // as indicated by the (type) suffix in the caption

            if (string.IsNullOrEmpty(caption))
                return null;

            Debug.Log($"Determining path from caption: {caption}");

            // Check for PeopleCode type in caption - usually appears as (PeopleCode) or some other type suffix
            int typeStartIndex = caption.LastIndexOf('(');
            int typeEndIndex = caption.LastIndexOf(')');

            if (typeStartIndex >= 0 && typeEndIndex > typeStartIndex)
            {
                string editorType = caption.Substring(typeStartIndex + 1, typeEndIndex - typeStartIndex - 1);
                string captionWithoutType = caption.Substring(0, typeStartIndex).Trim();

                Debug.Log($"Editor type: {editorType}, Caption without type: {captionWithoutType}");

                // Different logic based on editor type
                switch (editorType)
                {
                    case "App Engine Program PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "app_engine");
                    case "Application Package PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "app_package");
                    case "Component Interface PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "comp_intfc");
                    case "Menu PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "menu");
                    case "Message PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "message");
                    case "Page PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "page");
                    case "Record PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "record");
                    case "Component PeopleCode":
                        return DeterminePeopleCodePath(captionWithoutType, dbName, "component");

                    case "SQL Definition":
                        return DetermineSqlDefinitionPath(captionWithoutType, dbName);

                    case "HTML":
                        return DetermineHtmlPath(captionWithoutType, dbName);

                    case "StyleSheet":
                    case "Style Sheet":
                        return DetermineStyleSheetPath(captionWithoutType, dbName);

                    default:
                        // If it contains "PeopleCode" anywhere, treat it as PeopleCode
                        if (editorType.Contains("PeopleCode"))
                        {
                            return DeterminePeopleCodePath(captionWithoutType, dbName, "peoplecode");
                        }

                        // Generic handling for unknown types
                        return $"unknown/{editorType.ToLower().Replace(" ", "_")}/{captionWithoutType.Replace(" ", "_").ToLower()}.txt";
                }
            }

            // No recognized type in caption
            return null;
        }

        /// <summary>
        /// Determines the relative file path for PeopleCode based on editor caption
        /// </summary>
        private string? DeterminePeopleCodePath(string captionWithoutType, string? dbName, string relativeRoot)
        {
            // DB name should always be present at this point, but default if not
            string db = dbName ?? "unknown_db";

            // Clean up the caption
            captionWithoutType = captionWithoutType.Trim();

            // PeopleCode paths follow a specific format
            string pcPath = $"{db.ToLower()}/peoplecode/{relativeRoot}/{captionWithoutType.Replace(".", "/")}.pcode";

            Debug.Log($"PeopleCode path: {pcPath}");

            return pcPath;
        }

        /// <summary>
        /// Determines the relative file path for SQL definitions
        /// </summary>
        private string? DetermineSqlDefinitionPath(string captionWithoutType, string? dbName)
        {
            // DB name should always be present at this point, but default if not
            string db = dbName ?? "unknown_db";

            // Clean up the caption
            captionWithoutType = captionWithoutType.Trim();

            // SQL objects use a specific suffix format like .0 or .2
            string sqlType = "sql_object";

            // NAME.TYPE (.0, .1, .2...), or NAME.TYPE.MARKET.DBTYPE.EFFDT when opened from the Results list
            var (sqlName, typeText) = EditorCaptions.SplitSqlCaption(captionWithoutType);
            if (sqlName != captionWithoutType && int.TryParse(typeText, out int sqlTypeNumber))
            {
                sqlType = sqlTypeNumber switch
                {
                    0 => "sql_object",
                    2 => "sql_view",
                    _ => $"sql_type_{sqlTypeNumber}",
                };
                captionWithoutType = sqlName;
            }

            // Build the full path
            string fullPath = $"{db.ToLower()}/sql/{sqlType}/{captionWithoutType}.sql";

            Debug.Log($"SQL path: {fullPath}");

            return fullPath;
        }

        /// <summary>
        /// Determines the relative file path for an HTML editor
        /// </summary>
        private string? DetermineHtmlPath(string captionWithoutType, string? dbName)
        {
            // DB name should always be present at this point, but default if not
            string db = dbName ?? "unknown_db";

            // HTML paths follow a specific format
            string htmlPath = $"{db.ToLower()}/html/{captionWithoutType.Replace(".", "/")}.html";

            Debug.Log($"HTML path: {htmlPath}");

            return htmlPath;
        }

        /// <summary>
        /// Determines the relative file path for a stylesheet editor
        /// </summary>
        private string? DetermineStyleSheetPath(string captionWithoutType, string? dbName)
        {
            // DB name should always be present at this point, but default if not
            string db = dbName ?? "unknown_db";

            // Stylesheet paths follow a specific format
            string cssPath = $"{db.ToLower()}/stylesheet/{captionWithoutType.Replace(".", "/")}.css";

            Debug.Log($"Stylesheet path: {cssPath}");

            return cssPath;
        }

        public void Cleanup()
        {
            // Memory cleanup is now handled by MemoryManager at the process level
            // No need to manually free individual buffers - all shared buffers are managed centrally

            // Just clear local cached state
            Caption = null;
            ContentString = null;
        }

    }
    
}
