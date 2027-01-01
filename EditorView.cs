using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Rendering;
namespace Nexus;

/// <summary>Editor tabs for the files of one repository, built on AvalonEdit.</summary>
public class EditorView : DockPanel
{
    class Doc { public string Path = ""; public TextEditor Editor = new(); public DateTime Stamp; public Button Tab = new(); }

    readonly List<Doc> docs = new();
    readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal };
    readonly ContentControl host = new();
    readonly TextBox find = new() { Width = 150 }, replace = new() { Width = 150 }, line = new() { Width = 60 };
    readonly WrapPanel bar = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
    readonly CheckBox auto = new() { Content = "Автозбереження", VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock info = new() { Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    Doc? current;
    public string Root = "";
    public bool Wide { get; private set; }
    public event Action? WideChanged;
    readonly Button widen = new() { Content = "⛶  Розгорнути", ToolTip = "F11", Margin = new Thickness(8, 0, 12, 0), Padding = new Thickness(10, 5, 10, 5) };
    readonly TextBlock hint = new() { Text = "Двічі клацніть файл у дереві, щоб відкрити його.\nCtrl+S — зберегти · Ctrl+F — пошук · F11 — на все вікно", TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = .6, LineHeight = 24 };

    void ToggleWide() { Wide = !Wide; widen.Content = Localization.T(Wide ? "⛶  Згорнути" : "⛶  Розгорнути"); WideChanged?.Invoke(); }

    public EditorView()
    {
        void Label(string s) => bar.Children.Add(new TextBlock { Text = s, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        void Act(string s, Action a) { var b = new Button { Content = s, Margin = new Thickness(6, 0, 6, 0) }; b.Click += (_, _) => a(); bar.Children.Add(b); }
        Label("Знайти"); bar.Children.Add(find); Act("Далі", () => Next());
        Label("Замінити на"); bar.Children.Add(replace); Act("Замінити", Replace); Act("Замінити все", ReplaceAll);
        Label("Рядок"); bar.Children.Add(line);
        find.KeyDown += (_, e) => { if (e.Key == Key.Enter) Next(); };
        line.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || current?.Editor is not { } ed || !int.TryParse(line.Text, out var n)) return;
            n = Math.Clamp(n, 1, ed.Document.LineCount);
            ed.CaretOffset = ed.Document.GetLineByNumber(n).Offset; ed.ScrollToLine(n); ed.Focus();
        };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        widen.Click += (_, _) => ToggleWide();
        SetDock(widen, Dock.Right); head.Children.Add(widen);
        SetDock(auto, Dock.Right); head.Children.Add(auto);
        head.Children.Add(new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        SetDock(head, Dock.Top); SetDock(bar, Dock.Top); SetDock(info, Dock.Bottom);
        Children.Add(head); Children.Add(bar); Children.Add(info);
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(4, 8, 4, 4), Child = new Grid { Children = { hint, host } } };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        Children.Add(card);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F11) { ToggleWide(); e.Handled = true; return; }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.S) { if (current != null) Save(current, true); }
            else if (e.Key is Key.F or Key.H or Key.G) { bar.Visibility = Visibility.Visible; var box = e.Key == Key.G ? line : find; box.Focus(); box.SelectAll(); }
            else return;
            e.Handled = true;
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) bar.Visibility = Visibility.Collapsed; };
        timer.Tick += (_, _) => { if (auto.IsChecked == true) foreach (var d in docs.Where(d => d.Editor.IsModified).ToList()) Save(d, false); };
        timer.Start();
        Localization.Apply(this);
    }

    public void Open(string path)
    {
        try
        {
            path = FileOps.Guard(Root, path);
            if (docs.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } open) { Select(open); return; }
            if (!File.Exists(path)) return;
            var size = new FileInfo(path).Length;
            if (size > 5_000_000) { info.Text = Localization.T("Файл завеликий для редактора (понад 5 МБ)."); return; }
            var bytes = File.ReadAllBytes(path);
            var bom = bytes.Length > 1 && (bytes[0] == 0xFF || bytes[0] == 0xFE || bytes[0] == 0xEF);
            var readOnly = false;
            if (!bom)
            {
                if (Array.IndexOf(bytes, (byte)0) >= 0) { info.Text = Localization.T("Двійковий файл."); return; }
                try { new UTF8Encoding(false, true).GetString(bytes); } catch (DecoderFallbackException) { readOnly = true; }
            }
            var ed = new TextEditor { ShowLineNumbers = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13, IsReadOnly = readOnly, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            ed.SetResourceReference(Control.BackgroundProperty, "Surface");
            ed.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
            ed.Load(new MemoryStream(bytes));
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".ts" or ".tsx" or ".jsx" or ".mjs" or ".cjs") ext = ".js";
            if (size < 1_000_000 && HighlightingManager.Instance.GetDefinitionByExtension(ext) is { } syntax)
                ed.TextArea.TextView.LineTransformers.Add(new ThemedColorizer(syntax));
            ed.TextArea.TextView.BackgroundRenderers.Add(new Brackets(ed));
            ed.TextArea.Caret.PositionChanged += (_, _) => ed.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
            var doc = new Doc { Path = path, Editor = ed, Stamp = File.GetLastWriteTimeUtc(path) };
            var x = new Button { Content = "✕", Margin = new Thickness(8, 0, 0, 0) };
            x.SetResourceReference(StyleProperty, "TabClose");
            x.Click += (_, a) => { a.Handled = true; Close(doc); };
            doc.Tab.SetResourceReference(StyleProperty, "TabChip");
            doc.Tab.ToolTip = path;
            doc.Tab.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { VerticalAlignment = VerticalAlignment.Center }, x } };
            doc.Tab.Click += (_, _) => Select(doc);
            doc.Tab.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) Close(doc); };
            var menu = new ContextMenu();
            var close = new MenuItem { Header = Localization.T("Закрити") };
            close.Click += (_, _) => Close(doc);
            menu.Items.Add(close);
            doc.Tab.ContextMenu = menu;
            ed.TextChanged += (_, _) => Title(doc);
            docs.Add(doc); tabs.Children.Add(doc.Tab); Title(doc); Select(doc);
            if (readOnly) info.Text = Localization.T("Файл не в UTF-8: відкрито лише для читання.");
        }
        catch (Exception ex) { info.Text = ex.Message; }
    }

    void Title(Doc d) => ((TextBlock)((StackPanel)d.Tab.Content).Children[0]).Text = (d.Editor.IsModified ? "● " : "") + System.IO.Path.GetFileName(d.Path);

    void Select(Doc d)
    {
        current = d; host.Content = d.Editor; info.Text = ""; hint.Visibility = Visibility.Collapsed;
        foreach (var other in docs) other.Tab.Tag = other == d ? "on" : null;
        // Pick up changes made by Git or another program, but never over unsaved text.
        if (!d.Editor.IsModified && File.Exists(d.Path) && File.GetLastWriteTimeUtc(d.Path) != d.Stamp)
        {
            try { d.Editor.Load(d.Path); d.Stamp = File.GetLastWriteTimeUtc(d.Path); Title(d); }
            catch (IOException ex) { info.Text = ex.Message; }
        }
        Motion.Enter(d.Editor, 0, 10);
    }

    void Save(Doc d, bool ask)
    {
        if (d.Editor.IsReadOnly) return;
        try
        {
            FileOps.Guard(Root, d.Path);
            var changed = !File.Exists(d.Path) || File.GetLastWriteTimeUtc(d.Path) != d.Stamp;
            if (changed && (!ask || !Dialog.Confirm(Window.GetWindow(this), "Файл змінено поза редактором", "Записати ваш варіант поверх? Зміни на диску буде втрачено.", "Записати")))
            { info.Text = Localization.T("Файл змінено поза редактором, не збережено."); return; }
            d.Editor.Save(d.Path);
            d.Stamp = File.GetLastWriteTimeUtc(d.Path);
            Title(d); info.Text = "";
        }
        catch (Exception ex) { info.Text = ex.Message; }
    }

    void Close(Doc d)
    {
        if (d.Editor.IsModified && !Dialog.Confirm(Window.GetWindow(this), "Закрити без збереження?", d.Path, "Не зберігати")) return;
        docs.Remove(d); tabs.Children.Remove(d.Tab);
        if (current != d) return;
        current = null; host.Content = null; hint.Visibility = Visibility.Visible;
        if (docs.Count > 0) Select(docs[^1]);
    }

    public bool HasOpenFile => docs.Count > 0;
    public bool HasUnsaved => docs.Any(d => d.Editor.IsModified);

    /// <summary>False when the person wants to go back and save.</summary>
    public bool CanClose()
    {
        var unsaved = docs.Where(d => d.Editor.IsModified).ToList();
        if (unsaved.Count == 0) return true;
        if (!Dialog.Confirm(Window.GetWindow(this) ?? Application.Current.MainWindow, "Є незбережені файли", string.Join("\n", unsaved.Select(d => d.Path)), "Не зберігати")) return false;
        foreach (var d in unsaved) d.Editor.IsModified = false;
        return true;
    }

    /// <summary>For views dropped without a question: unsaved text goes to the backup folder.</summary>
    public void Backup()
    {
        timer.Stop();
        var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXUS", "backups", "editor", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var n = 0;
        foreach (var d in docs.Where(d => d.Editor.IsModified))
        {
            try { Directory.CreateDirectory(dir); d.Editor.Save(System.IO.Path.Combine(dir, $"{n++}-{System.IO.Path.GetFileName(d.Path)}")); }
            catch (IOException) { }
        }
    }

    bool Next()
    {
        if (current?.Editor is not { } ed || find.Text.Length == 0) return false;
        var at = ed.Text.IndexOf(find.Text, ed.SelectionStart + ed.SelectionLength, StringComparison.OrdinalIgnoreCase);
        if (at < 0) at = ed.Text.IndexOf(find.Text, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        ed.Select(at, find.Text.Length); ed.ScrollToLine(ed.Document.GetLineByOffset(at).LineNumber);
        return true;
    }

    void Replace()
    {
        if (current?.Editor is { IsReadOnly: false } ed && ed.SelectedText.Equals(find.Text, StringComparison.OrdinalIgnoreCase) && find.Text.Length > 0)
            ed.SelectedText = replace.Text;
        Next();
    }

    void ReplaceAll()
    {
        if (current?.Editor is not { IsReadOnly: false } ed || find.Text.Length == 0) return;
        using (ed.Document.RunUpdate())
            for (var at = ed.Text.IndexOf(find.Text, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = ed.Text.IndexOf(find.Text, at + replace.Text.Length, StringComparison.OrdinalIgnoreCase))
                ed.Document.Replace(at, find.Text.Length, replace.Text);
    }

    /// <summary>The built-in colours are made for white paper; lighten them on a dark theme.</summary>
    class ThemedColorizer : HighlightingColorizer
    {
        public ThemedColorizer(IHighlightingDefinition d) : base(d) { }
        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            if (Application.Current.Resources["Surface"] is SolidColorBrush { Color: var bg } && bg.R + bg.G + bg.B < 380
                && color.Foreground?.GetBrush(null!) is SolidColorBrush { Color: var c })
            {
                static byte L(byte v) => (byte)(v + (255 - v) * .5);
                color = color.Clone();
                color.Foreground = new SimpleHighlightingBrush(Color.FromRgb(L(c.R), L(c.G), L(c.B)));
            }
            base.ApplyColorToElement(element, color);
        }
    }

    /// <summary>Marks the bracket next to the caret and its pair.</summary>
    class Brackets : IBackgroundRenderer
    {
        readonly TextEditor ed;
        public Brackets(TextEditor editor) => ed = editor;
        public KnownLayer Layer => KnownLayer.Selection;
        public void Draw(TextView view, DrawingContext dc)
        {
            const string open = "([{", close = ")]}";
            var doc = ed.Document;
            var at = ed.CaretOffset - 1;
            if (at < 0 || at >= doc.TextLength) return;
            var c = doc.GetCharAt(at);
            var o = open.IndexOf(c); var k = close.IndexOf(c);
            if (o < 0 && k < 0) return;
            var step = o >= 0 ? 1 : -1;
            var pair = o >= 0 ? close[o] : open[k];
            for (int i = at, depth = 0, seen = 0; i >= 0 && i < doc.TextLength && seen < 20_000; i += step, seen++)
            {
                var x = doc.GetCharAt(i);
                if (x == c) depth++;
                else if (x == pair && --depth == 0) { Mark(view, dc, at); Mark(view, dc, i); return; }
            }
        }
        static void Mark(TextView view, DrawingContext dc, int offset)
        {
            foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(view, new ICSharpCode.AvalonEdit.Document.TextSegment { StartOffset = offset, Length = 1 }))
                dc.DrawRectangle(null, new Pen(Brushes.Goldenrod, 1), r);
        }
    }
}
